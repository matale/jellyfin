using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Extensions;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Api.Helpers;

/// <summary>
/// Serves HLS segments from the <see cref="ITranscodeCache"/>, transcoding the ones that are missing.
/// </summary>
public class CachedHlsTranscoder
{
    private const TranscodingJobType JobType = TranscodingJobType.Hls;
    private const int MaxAttempts = 3;

    /// <summary>
    /// A transcode that is further behind than this is not worth waiting for. Same as for uncached transcodes.
    /// </summary>
    private const int MaxGapSeconds = 24;

    /// <summary>
    /// FFmpeg never seeks closer to the end than this, see <see cref="EncodingHelper.GetFastSeekCommandLineParameter"/>.
    /// </summary>
    private static readonly long _minDistanceToEnd = TimeSpan.FromSeconds(5).Ticks;

    private static readonly HashSet<string> _sessionParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "PlaySessionId",
        "DeviceId",
        "ApiKey",
        "api_key",
        "RuntimeTicks",
        "ActualSegmentLengthTicks",
        "StartTimeTicks",
        "TranscodeReasons"
    };

    private static readonly HashSet<string> _signatureExclusions = new(_sessionParameters, StringComparer.OrdinalIgnoreCase)
    {
        "VideoBitrate",

        // The master playlist replaces the list of codecs by the one that is used
        "AudioCodec"
    };

    private readonly ITranscodeCache _cache;
    private readonly ITranscodeManager _transcodeManager;
    private readonly HlsCommandLineBuilder _commandLineBuilder;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly EncodingHelper _encodingHelper;
    private readonly ILogger<CachedHlsTranscoder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedHlsTranscoder"/> class.
    /// </summary>
    /// <param name="cache">Instance of the <see cref="ITranscodeCache"/> interface.</param>
    /// <param name="transcodeManager">Instance of the <see cref="ITranscodeManager"/> interface.</param>
    /// <param name="commandLineBuilder">Instance of <see cref="HlsCommandLineBuilder"/>.</param>
    /// <param name="mediaSourceManager">Instance of the <see cref="IMediaSourceManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="serverConfigurationManager">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="mediaEncoder">Instance of the <see cref="IMediaEncoder"/> interface.</param>
    /// <param name="encodingHelper">Instance of <see cref="EncodingHelper"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{CachedHlsTranscoder}"/> interface.</param>
    public CachedHlsTranscoder(
        ITranscodeCache cache,
        ITranscodeManager transcodeManager,
        HlsCommandLineBuilder commandLineBuilder,
        IMediaSourceManager mediaSourceManager,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IServerConfigurationManager serverConfigurationManager,
        IMediaEncoder mediaEncoder,
        EncodingHelper encodingHelper,
        ILogger<CachedHlsTranscoder> logger)
    {
        _cache = cache;
        _transcodeManager = transcodeManager;
        _commandLineBuilder = commandLineBuilder;
        _mediaSourceManager = mediaSourceManager;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _serverConfigurationManager = serverConfigurationManager;
        _mediaEncoder = mediaEncoder;
        _encodingHelper = encodingHelper;
        _logger = logger;
    }

    /// <summary>
    /// Gets a signature of the request parameters, ignoring the bitrate and those specific to a play session.
    /// </summary>
    /// <param name="queryString">The query string.</param>
    /// <returns>The signature.</returns>
    public static string GetSignature(string queryString)
    {
        var parameters = QueryHelpers.ParseQuery(queryString)
            .Where(p => !_signatureExclusions.Contains(p.Key))
            .Select(p => p.Key.ToUpperInvariant() + "=" + p.Value)
            .Order(StringComparer.Ordinal);
        return string.Join('&', parameters).GetMD5().ToString("N", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Copies a request before it is resolved, leaving out everything specific to the play session.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="query">The query it was created from.</param>
    /// <returns>The copy, or <c>null</c> if the request can't be cached.</returns>
    public VideoRequestDto? CloneRequest(StreamingRequestDto request, IQueryCollection query)
    {
        if (!_cache.IsEnabled || request is not VideoRequestDto videoRequest || !string.IsNullOrWhiteSpace(request.Params))
        {
            return null;
        }

        var clone = CloneRequest(videoRequest);
        clone.PlaySessionId = null;
        clone.DeviceId = null;
        clone.StartTimeTicks = null;
        clone.CurrentRuntimeTicks = 0;
        clone.ActualSegmentLengthTicks = 0;
        clone.StreamOptions = StreamingHelpers.ParseStreamOptions(query)
            .Where(o => !_sessionParameters.Contains(o.Key))
            .ToDictionary(o => o.Key, o => o.Value);
        return clone;
    }

    /// <summary>
    /// Determines whether the output of a stream can be cached.
    /// </summary>
    /// <param name="state">The <see cref="StreamState"/>.</param>
    /// <returns><c>true</c> if it can.</returns>
    public bool IsEligible(StreamState state)
        => _cache.IsEnabled
            && state.VideoRequest is not null
            && state.VideoStream is not null
            && !EncodingHelper.IsCopyCodec(state.OutputVideoCodec)
            && state.InputProtocol == MediaProtocol.File
            && state.VideoType == VideoType.VideoFile
            && state.IsoType is null
            && state.RunTimeTicks > 0
            && !state.MediaSource.IsInfiniteStream
            && !state.MediaSource.RequiresOpening
            && string.IsNullOrEmpty(state.Request.LiveStreamId)
            && string.IsNullOrEmpty(state.MediaSource.LiveStreamId)
            && File.Exists(state.MediaPath);

    /// <summary>
    /// Gets the cache entry for a stream, creating it if needed.
    /// </summary>
    /// <param name="state">The <see cref="StreamState"/>.</param>
    /// <param name="originalRequest">The request before it was resolved.</param>
    /// <param name="signature">The request signature.</param>
    /// <param name="userId">The user id.</param>
    /// <returns>The entry.</returns>
    public CachedTranscode GetOrAddEntry(StreamState state, VideoRequestDto originalRequest, string signature, Guid userId)
        => _cache.GetOrAddEntry(GetEntryId(state), () => new CachedTranscode
        {
            ItemId = state.Request.Id,
            UserId = userId,
            Request = originalRequest,
            UserAgent = state.UserAgent,
            Signature = signature,
            SegmentExtension = EncodingHelper.GetSegmentFileExtension(state.Request.SegmentContainer),
            SegmentTicks = StreamingHelpers.GetSegmentLengthMs(state) * TimeSpan.TicksPerMillisecond,
            RunTimeTicks = state.RunTimeTicks!.Value
        });

    /// <summary>
    /// Gets a segment, waiting for it to be transcoded if needed.
    /// </summary>
    /// <param name="state">The <see cref="StreamState"/>.</param>
    /// <param name="entry">The cache entry.</param>
    /// <param name="segment">The segment index, or -1 for the fMP4 init file.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The path of the segment.</returns>
    public async Task<string> GetSegment(StreamState state, CachedTranscode entry, int segment, Guid userId, CancellationToken cancellationToken)
    {
        var deviceId = state.Request.DeviceId;
        var playSessionId = state.Request.PlaySessionId;
        if (string.IsNullOrWhiteSpace(playSessionId))
        {
            playSessionId = string.IsNullOrWhiteSpace(deviceId) ? entry.Id : deviceId;
        }

        _cache.TouchSession(playSessionId, deviceId, entry, segment);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            CachedTranscodeRun? run = null;
            var path = _cache.FindSegment(entry, segment);
            if (path is null)
            {
                using (await _transcodeManager.LockAsync(entry.Id, cancellationToken).ConfigureAwait(false))
                {
                    path = _cache.FindSegment(entry, segment);
                    if (path is null)
                    {
                        run = _cache.FindActiveRun(entry, segment, MaxGapSeconds / state.SegmentLength)
                            ?? await StartForegroundRun(state, entry, Math.Max(segment, 0), playSessionId, userId).ConfigureAwait(false);
                        _cache.SetSessionRun(playSessionId, run);
                        _transcodeManager.AdoptCachedJob(run, playSessionId, deviceId);
                    }
                }
            }

            while (path is null && run?.IsFinished == false)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                path = _cache.FindSegment(entry, segment);
            }

            path ??= _cache.FindSegment(entry, segment);
            if (path is not null)
            {
                // Get ahead of the client while it is playing what is there already
                _cache.RequestAhead(entry, segment);
                return path;
            }

            _logger.LogDebug("Transcode of segment {Segment} ended before it was available, attempt {Attempt}", segment, attempt + 1);
        }

        throw new ResourceNotFoundException($"Segment {segment} could not be transcoded.");
    }

    /// <summary>
    /// Starts to transcode the next pending segments of an entry without a client.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="segment">The first segment index.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="Task"/> that completes once FFmpeg is running.</returns>
    public async Task StartBackgroundRun(CachedTranscode entry, int segment, CancellationToken cancellationToken)
    {
        var state = await StreamingHelpers.GetStreamingState(
            CloneRequest(entry.Request),
            "main" + entry.SegmentExtension,
            entry.UserAgent,
            entry.UserId,
            _mediaSourceManager,
            _userManager,
            _libraryManager,
            _serverConfigurationManager,
            _mediaEncoder,
            _encodingHelper,
            _transcodeManager,
            JobType,
            cancellationToken).ConfigureAwait(false);

        if (!IsEligible(state) || !string.Equals(GetEntryId(state), entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Not continuing transcode {Id}, as the file or the encoding settings have changed", entry.Id);
            state.Dispose();
            _cache.ClearPending(entry);
            return;
        }

        using (await _transcodeManager.LockAsync(entry.Id, cancellationToken).ConfigureAwait(false))
        {
            // A client may have come first
            if (_transcodeManager.HasForegroundVideoEncode())
            {
                state.Dispose();
                return;
            }

            state.IsBackground = true;
            await StartRun(state, entry, segment, entry.UserId).ConfigureAwait(false);
        }
    }

    private static VideoRequestDto CloneRequest(VideoRequestDto request)
        => JsonSerializer.Deserialize<VideoRequestDto>(JsonSerializer.SerializeToUtf8Bytes(request))!;

    private async Task<CachedTranscodeRun> StartForegroundRun(StreamState state, CachedTranscode entry, int segment, string playSessionId, Guid userId)
    {
        // The client has moved on from whatever it was waiting for before
        await _transcodeManager.StopCachedJobs(j => !j.IsBackground
            && string.Equals(j.PlaySessionId, playSessionId, StringComparison.OrdinalIgnoreCase)
            && _cache.GetOtherSession(j.CachedRun!, playSessionId) is null).ConfigureAwait(false);

        return await StartRun(state, entry, segment, userId).ConfigureAwait(false);
    }

    private async Task<CachedTranscodeRun> StartRun(StreamState state, CachedTranscode entry, int segment, Guid userId)
    {
        if (segment <= entry.FinalSegment)
        {
            // Start early enough for the position to match the segment index
            segment = (int)Math.Clamp((entry.RunTimeTicks - _minDistanceToEnd) / entry.SegmentTicks, 0, segment);
        }

        var run = _cache.AddRun(entry, segment);
        var playlistPath = _cache.GetPlaylistPath(run);
        state.Request.StartTimeTicks = segment == 0 ? null : segment * entry.SegmentTicks;
        state.CachedRun = run;
        state.WaitForPath = _cache.GetSegmentPath(run, segment);

        // The FFmpeg process must outlive the request. The job disposes the token source.
        var cancellationTokenSource = new CancellationTokenSource();
        try
        {
            await _transcodeManager.StartFfMpeg(
                state,
                playlistPath,
                _commandLineBuilder.GetCommandLineArguments(playlistPath, state, false, segment),
                userId,
                JobType,
                cancellationTokenSource).ConfigureAwait(false);
        }
        catch
        {
            // Make sure that nothing is left running which nobody knows about
            await _transcodeManager.StopCachedJobs(j => j.CachedRun == run).ConfigureAwait(false);
            _cache.CompleteRun(run, false);
            state.Dispose();
            throw;
        }

        return run;
    }

    /// <summary>
    /// The command line covers all settings that influence the output, so it identifies it.
    /// </summary>
    private string GetEntryId(StreamState state)
    {
        var arguments = _commandLineBuilder.GetCommandLineArguments(Path.Combine("cache", "main.m3u8"), state, false, 0);
        var file = new FileInfo(state.MediaPath);
        var key = string.Join(
            '|',
            arguments,
            state.Request.Id.ToString("N", CultureInfo.InvariantCulture),
            state.MediaSource.Id,
            file.Length.ToString(CultureInfo.InvariantCulture),
            file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            _mediaEncoder.EncoderVersion?.ToString());
        return key.GetMD5().ToString("N", CultureInfo.InvariantCulture);
    }
}
