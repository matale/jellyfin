using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Api.Helpers;

/// <summary>
/// Continues cached transcodes in the background, one at a time and only while no client is waiting for a transcode.
/// </summary>
public sealed class BackgroundTranscodeService : BackgroundService
{
    private const long MinFreeSpace = 5L * 1024 * 1024 * 1024;

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _limitInterval = TimeSpan.FromMinutes(1);

    private readonly IServerApplicationHost _applicationHost;
    private readonly ITranscodeCache _cache;
    private readonly ITranscodeManager _transcodeManager;
    private readonly CachedHlsTranscoder _transcoder;
    private readonly ILogger<BackgroundTranscodeService> _logger;

    private bool _hasRoom;
    private DateTime _lastLimitCheck;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundTranscodeService"/> class.
    /// </summary>
    /// <param name="applicationHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
    /// <param name="cache">Instance of the <see cref="ITranscodeCache"/> interface.</param>
    /// <param name="transcodeManager">Instance of the <see cref="ITranscodeManager"/> interface.</param>
    /// <param name="transcoder">Instance of <see cref="CachedHlsTranscoder"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{BackgroundTranscodeService}"/> interface.</param>
    public BackgroundTranscodeService(
        IServerApplicationHost applicationHost,
        ITranscodeCache cache,
        ITranscodeManager transcodeManager,
        CachedHlsTranscoder transcoder,
        ILogger<BackgroundTranscodeService> logger)
    {
        _applicationHost = applicationHost;
        _cache = cache;
        _transcodeManager = transcodeManager;
        _transcoder = transcoder;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // FFmpeg would otherwise keep running without the server
        await _transcodeManager.StopCachedJobs(_ => true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, stoppingToken).ConfigureAwait(false);

                // The capabilities of FFmpeg are detected during startup. Without them the command line is different,
                // which looks as if the settings had changed.
                if (_applicationHost.CoreStartupHasCompleted)
                {
                    await Update(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating background transcodes");
            }
        }
    }

    /// <summary>
    /// Stops transcodes that aren't needed anymore and starts the next one.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal async Task Update(CancellationToken cancellationToken)
    {
        _cache.EndStaleSessions();
        await _transcodeManager.StopCachedJobs(j => _cache.HasReachedCachedSegments(j.CachedRun!)).ConfigureAwait(false);

        var background = _transcodeManager.GetCachedJobs().Where(j => j.IsBackground).ToArray();

        // What is being watched comes first, so that the client doesn't have to wait once it has played the cached part
        var pending = _cache.GetEntries()
            .Where(e => e.PendingFrom is not null)
            .OrderByDescending(_cache.IsWatched)
            .ThenBy(e => e.PendingSinceUtc)
            .ToArray();
        if (background.Length == 0 && pending.Length == 0)
        {
            return;
        }

        if (!_cache.IsEnabled || _transcodeManager.HasForegroundVideoEncode() || !HasRoom())
        {
            await _transcodeManager.StopCachedJobs(j => j.IsBackground).ConfigureAwait(false);
            return;
        }

        var current = background.FirstOrDefault(j => j.CachedRun!.Entry!.PendingFrom is not null);
        if (current is not null
            && !_cache.IsWatched(current.CachedRun!.Entry!)
            && pending.Any(e => _cache.IsWatched(e) && _cache.GetNextPendingSegment(e) is not null))
        {
            current = null;
        }

        await _transcodeManager.StopCachedJobs(j => j.IsBackground && j != current).ConfigureAwait(false);
        if (current is not null)
        {
            return;
        }

        if (pending.Any(_cache.HasUnfinishedRun))
        {
            // FFmpeg is still shutting down. Its segments only count once that is done.
            return;
        }

        foreach (var entry in pending)
        {
            if (_cache.GetNextPendingSegment(entry) is not { } segment)
            {
                _logger.LogInformation("Nothing left to transcode for {Id} of item {ItemId}", entry.Id, entry.ItemId);
                _cache.ClearPending(entry);
                continue;
            }

            try
            {
                _logger.LogInformation("Transcoding item {ItemId} in the background from segment {Segment}", entry.ItemId, segment);
                await _transcoder.StartBackgroundRun(entry, segment, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error starting background transcode of item {ItemId}", entry.ItemId);
                _cache.ReportFailure(entry);
            }

            return;
        }
    }

    private bool HasRoom()
    {
        if (DateTime.UtcNow - _lastLimitCheck >= _limitInterval)
        {
            _lastLimitCheck = DateTime.UtcNow;
            _hasRoom = _cache.EnforceLimits();
            if (new DriveInfo(_cache.RootPath).AvailableFreeSpace < MinFreeSpace)
            {
                _logger.LogWarning("Not transcoding in the background, as {Path} is nearly full", _cache.RootPath);
                _hasRoom = false;
            }
        }

        return _hasRoom;
    }
}
