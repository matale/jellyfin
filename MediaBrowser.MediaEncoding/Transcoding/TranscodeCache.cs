using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.MediaEncoding.Transcoding;

/// <inheritdoc />
public sealed class TranscodeCache : ITranscodeCache
{
    private const string ManifestName = "entry.json";
    private const string SegmentPrefix = "main";
    private const int MaxFailures = 3;

    /// <summary>
    /// Overlapping another run is only worth stopping for if it saves at least this many segments.
    /// </summary>
    private const int MinOverlap = 5;

    /// <summary>
    /// A transcode isn't continued if the user stopped this close to the end.
    /// </summary>
    private const double NearlyWatched = 0.9;

    /// <summary>
    /// A cached transcode may be this much below the requested bitrate to be used instead of a new one.
    /// </summary>
    private const double MinReusableBitrate = 0.6;

    private static readonly TimeSpan _sessionTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan _saveInterval = TimeSpan.FromMinutes(1);

    private readonly ILogger<TranscodeCache> _logger;
    private readonly IServerConfigurationManager _configurationManager;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, CachedTranscode> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeCache"/> class.
    /// </summary>
    /// <param name="logger">The <see cref="ILogger{TranscodeCache}"/>.</param>
    /// <param name="configurationManager">The <see cref="IServerConfigurationManager"/>.</param>
    public TranscodeCache(ILogger<TranscodeCache> logger, IServerConfigurationManager configurationManager)
        : this(logger, configurationManager, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeCache"/> class.
    /// </summary>
    /// <param name="logger">The <see cref="ILogger{TranscodeCache}"/>.</param>
    /// <param name="configurationManager">The <see cref="IServerConfigurationManager"/>.</param>
    /// <param name="timeProvider">The <see cref="TimeProvider"/>.</param>
    internal TranscodeCache(ILogger<TranscodeCache> logger, IServerConfigurationManager configurationManager, TimeProvider timeProvider)
    {
        _logger = logger;
        _configurationManager = configurationManager;
        _timeProvider = timeProvider;
        RootPath = Path.GetFullPath(Path.Combine(configurationManager.GetTranscodePath(), "persistent"));
        LoadEntries();
    }

    /// <inheritdoc />
    public bool IsEnabled => Options.EnableTranscodeCache;

    /// <inheritdoc />
    public string RootPath { get; }

    private EncodingOptions Options => _configurationManager.GetEncodingOptions();

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public IReadOnlyList<CachedTranscode> GetEntries()
    {
        lock (_lock)
        {
            return _entries.Values.ToArray();
        }
    }

    /// <inheritdoc />
    public CachedTranscode? GetEntry(string id)
    {
        lock (_lock)
        {
            return _entries.GetValueOrDefault(id);
        }
    }

    /// <inheritdoc />
    public CachedTranscode GetOrAddEntry(string id, Func<CachedTranscode> factory)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var entry))
            {
                entry = factory();
                entry.Id = id;
                entry.LastUsedUtc = UtcNow;
                Directory.CreateDirectory(GetEntryPath(entry));
                _entries.Add(id, entry);
                Save(entry);
            }

            return entry;
        }
    }

    /// <inheritdoc />
    public void TouchSession(string playSessionId, string? deviceId, CachedTranscode entry, int segment)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(playSessionId, out var session) || session.Entry != entry)
            {
                session = new Session(entry, deviceId);
                _sessions[playSessionId] = session;

                if (!string.IsNullOrEmpty(deviceId))
                {
                    AddDevice(entry, deviceId);

                    // The device switched to other settings, so the rest of its previous stream isn't needed anymore
                    foreach (var other in _entries.Values)
                    {
                        if (other != entry
                            && other.ItemId.Equals(entry.ItemId)
                            && !other.IsPrepared
                            && other.PendingFrom is not null
                            && other.DeviceIds.Count == 1
                            && other.DeviceIds.Contains(deviceId))
                        {
                            other.PendingFrom = null;
                            Save(other);
                        }
                    }
                }
            }

            session.LastSeenUtc = UtcNow;
            session.IsCancelled = false;
            if (segment >= 0)
            {
                session.LastSegment = segment;
            }

            MarkUsed(entry);
        }
    }

    /// <inheritdoc />
    public void PingSession(string playSessionId)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(playSessionId, out var session) && !session.IsCancelled)
            {
                session.LastSeenUtc = UtcNow;
                MarkUsed(session.Entry);
            }
        }
    }

    /// <inheritdoc />
    public bool HasSession(string playSessionId)
    {
        lock (_lock)
        {
            return _sessions.ContainsKey(playSessionId);
        }
    }

    /// <inheritdoc />
    public void SetSessionRun(string playSessionId, CachedTranscodeRun run)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(playSessionId, out var session))
            {
                session.Run = run;
            }
        }
    }

    /// <inheritdoc />
    public (string PlaySessionId, string? DeviceId)? GetOtherSession(CachedTranscodeRun run, string? exceptPlaySessionId)
    {
        lock (_lock)
        {
            foreach (var (id, session) in _sessions)
            {
                if (session.Run == run
                    && !session.IsCancelled
                    && !string.Equals(id, exceptPlaySessionId, StringComparison.OrdinalIgnoreCase)
                    && !IsStale(session))
                {
                    return (id, session.DeviceId);
                }
            }

            return null;
        }
    }

    /// <inheritdoc />
    public void CancelSession(string playSessionId)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(playSessionId, out var session))
            {
                return;
            }

            session.IsCancelled = true;
            var entry = session.Entry;
            if (!entry.IsPrepared
                && entry.PendingFrom is not null
                && !_sessions.Values.Any(s => s.Entry == entry && !s.IsCancelled))
            {
                entry.PendingFrom = null;
                Save(entry);
            }
        }
    }

    /// <inheritdoc />
    public void EndSession(string playSessionId, long? positionTicks, bool explicitStop)
    {
        lock (_lock)
        {
            if (!_sessions.Remove(playSessionId, out var session) || (session.IsCancelled && !explicitStop))
            {
                return;
            }

            var entry = session.Entry;
            var segment = positionTicks > 0
                ? (int)Math.Min(positionTicks.Value / entry.SegmentTicks, int.MaxValue)
                : session.LastSegment;

            if (segment >= entry.FinalSegment * NearlyWatched)
            {
                if (!entry.IsPrepared)
                {
                    entry.PendingFrom = null;
                }

                Save(entry);
                return;
            }

            SetPending(entry, segment);
        }
    }

    /// <inheritdoc />
    public void EndStaleSessions()
    {
        string[] stale;
        lock (_lock)
        {
            stale = _sessions.Where(s => IsStale(s.Value)).Select(s => s.Key).ToArray();
        }

        foreach (var id in stale)
        {
            EndSession(id, null, false);
        }
    }

    /// <inheritdoc />
    public CachedTranscodeRun AddRun(CachedTranscode entry, int start)
    {
        lock (_lock)
        {
            var run = new CachedTranscodeRun
            {
                Id = "run-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                Start = start,
                Entry = entry
            };
            Directory.CreateDirectory(GetRunPath(run));

            entry.Runs.Add(run);
            Save(entry);
            return run;
        }
    }

    /// <inheritdoc />
    public void CompleteRun(CachedTranscodeRun run, bool reachedEnd)
    {
        lock (_lock)
        {
            if (run.IsFinished)
            {
                return;
            }

            var entry = run.Entry!;
            FinalizeRun(run, reachedEnd);
            if (run.End >= run.Start)
            {
                entry.FailureCount = 0;
                if (reachedEnd)
                {
                    entry.LastSegment ??= run.End;
                }
            }
            else
            {
                if (reachedEnd)
                {
                    // Nothing came out of it although nobody stopped it, so don't try forever
                    entry.FailureCount++;
                }

                RemoveRun(run);
            }

            if (_entries.ContainsKey(entry.Id))
            {
                Save(entry);
            }
        }
    }

    /// <inheritdoc />
    public string GetPlaylistPath(CachedTranscodeRun run)
        => Path.Combine(GetRunPath(run), SegmentPrefix + ".m3u8");

    /// <inheritdoc />
    public string GetSegmentPath(CachedTranscodeRun run, int segment)
        => Path.Combine(GetRunPath(run), SegmentPrefix + segment.ToString(CultureInfo.InvariantCulture) + run.Entry!.SegmentExtension);

    /// <inheritdoc />
    public string? FindSegment(CachedTranscode entry, int segment)
    {
        foreach (var run in GetRuns(entry))
        {
            if (segment != -1 && segment < run.Start)
            {
                continue;
            }

            // FFmpeg is done with a file once it has started the following one
            var isComplete = run.IsFinished
                ? segment <= run.End
                : File.Exists(GetSegmentPath(run, segment == -1 ? run.Start : segment + 1));
            var path = GetSegmentPath(run, segment);
            if (isComplete && File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public CachedTranscodeRun? FindActiveRun(CachedTranscode entry, int segment, int maxGap)
        => GetRuns(entry).FirstOrDefault(run => !run.IsFinished
            && (segment == -1 || (segment >= run.Start && segment - GetCurrentSegment(run) <= maxGap)));

    /// <inheritdoc />
    public bool HasReachedCachedSegments(CachedTranscodeRun run)
    {
        if (run.IsFinished)
        {
            return false;
        }

        var current = GetCurrentSegment(run);
        if (current <= run.Start)
        {
            return false;
        }

        // Only the segment being written is lost by stopping now, so that one has to be covered as well
        return GetRuns(run.Entry!).Any(other => other != run
            && other.IsFinished
            && other.Start <= current
            && (other.End >= run.Entry!.FinalSegment || other.End - current >= MinOverlap)
            && other.End >= current);
    }

    /// <inheritdoc />
    public bool IsWatched(CachedTranscode entry)
    {
        lock (_lock)
        {
            return _sessions.Values.Any(s => s.Entry == entry && !s.IsCancelled && !IsStale(s));
        }
    }

    /// <inheritdoc />
    public bool HasUnfinishedRun(CachedTranscode entry)
        => GetRuns(entry).Any(r => !r.IsFinished);

    /// <inheritdoc />
    public int? GetNextPendingSegment(CachedTranscode entry)
    {
        lock (_lock)
        {
            if (entry.PendingFrom is not { } from || entry.FailureCount >= MaxFailures)
            {
                return null;
            }

            var next = GetFirstMissing(entry, from);
            if (next is null && entry.IsPrepared)
            {
                next = GetFirstMissing(entry, 0);
            }

            return next;
        }
    }

    /// <inheritdoc />
    public void RequestAhead(CachedTranscode entry, int segment)
    {
        lock (_lock)
        {
            // Follow the client, so that what it needs next is encoded first
            if (segment >= 0 && entry.PendingFrom != segment && GetFirstMissing(entry, segment) is not null)
            {
                SetPending(entry, segment);
            }
        }
    }

    /// <inheritdoc />
    public void Prepare(CachedTranscode entry, string? deviceId, long startTicks)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(deviceId))
            {
                AddDevice(entry, deviceId);
            }

            entry.IsPrepared = true;
            entry.FailureCount = 0;
            entry.LastUsedUtc = UtcNow;
            SetPending(entry, (int)Math.Clamp(startTicks / entry.SegmentTicks, 0, entry.FinalSegment));
        }
    }

    /// <inheritdoc />
    public void ClearPending(CachedTranscode entry)
    {
        lock (_lock)
        {
            if (entry.PendingFrom is null)
            {
                return;
            }

            entry.PendingFrom = null;
            if (GetFirstMissing(entry, 0) is not null)
            {
                entry.IsPrepared = false;
            }

            Save(entry);
        }
    }

    /// <inheritdoc />
    public void ReportFailure(CachedTranscode entry)
    {
        lock (_lock)
        {
            entry.FailureCount++;
            if (entry.FailureCount >= MaxFailures)
            {
                _logger.LogWarning("Giving up on background transcode {Id} of item {ItemId}", entry.Id, entry.ItemId);
                ClearPending(entry);
            }
        }
    }

    /// <inheritdoc />
    public double GetCompletionPercentage(CachedTranscode entry)
    {
        var final = entry.FinalSegment;
        var covered = new bool[final + 1];
        foreach (var run in GetRuns(entry))
        {
            var end = Math.Min(run.IsFinished ? run.End : GetCurrentSegment(run) - 1, final);
            for (var i = run.Start; i <= end; i++)
            {
                covered[i] = true;
            }
        }

        return 100.0 * covered.Count(c => c) / covered.Length;
    }

    /// <inheritdoc />
    public int? FindReusableVideoBitrate(Guid itemId, string signature, int videoBitrate)
    {
        if (!IsEnabled)
        {
            return null;
        }

        lock (_lock)
        {
            return _entries.Values
                .Where(e => e.ItemId.Equals(itemId)
                    && e.Runs.Count > 0
                    && string.Equals(e.Signature, signature, StringComparison.Ordinal)
                    && e.Request.VideoBitRate <= videoBitrate
                    && e.Request.VideoBitRate >= videoBitrate * MinReusableBitrate)
                .Max(e => e.Request.VideoBitRate);
        }
    }

    /// <inheritdoc />
    public bool EnforceLimits()
    {
        lock (_lock)
        {
            var options = Options;
            var oldest = UtcNow.AddDays(-Math.Max(options.TranscodeCacheRetentionDays, 1));
            foreach (var entry in _entries.Values.Where(e => e.LastUsedUtc < oldest && !IsInUse(e)).ToArray())
            {
                _logger.LogInformation("Deleting expired transcode {Id} of item {ItemId}", entry.Id, entry.ItemId);
                DeleteEntry(entry);
            }

            if (options.TranscodeCacheMaxSizeGb <= 0)
            {
                return true;
            }

            var limit = options.TranscodeCacheMaxSizeGb * 1024L * 1024 * 1024;
            var sizes = _entries.Values.ToDictionary(e => e, GetSize);
            var total = sizes.Values.Sum();
            foreach (var entry in sizes.Keys.Where(e => !IsInUse(e)).OrderBy(e => e.LastUsedUtc).ToArray())
            {
                if (total < limit)
                {
                    break;
                }

                _logger.LogInformation("Deleting transcode {Id} of item {ItemId} to stay within {Limit} GB", entry.Id, entry.ItemId, options.TranscodeCacheMaxSizeGb);
                DeleteEntry(entry);
                total -= sizes[entry];
            }

            return total < limit;
        }
    }

    private static void AddDevice(CachedTranscode entry, string deviceId)
    {
        if (!entry.DeviceIds.Contains(deviceId))
        {
            entry.DeviceIds.Add(deviceId);
        }
    }

    private static int? GetFirstMissing(CachedTranscode entry, int from)
    {
        // The output of running transcodes doesn't count until they are done
        var final = entry.FinalSegment;
        var segment = from;
        while (segment <= final)
        {
            var covering = entry.Runs.Where(r => r.IsFinished && r.Start <= segment && r.End >= segment).ToArray();
            if (covering.Length == 0)
            {
                return segment;
            }

            segment = covering.Max(r => r.End) + 1;
        }

        return null;
    }

    private CachedTranscodeRun[] GetRuns(CachedTranscode entry)
    {
        lock (_lock)
        {
            return entry.Runs.ToArray();
        }
    }

    private int GetCurrentSegment(CachedTranscodeRun run)
        => GetSegmentIndexes(run).DefaultIfEmpty(run.Start).Max();

    private List<int> GetSegmentIndexes(CachedTranscodeRun run)
    {
        var result = new List<int>();
        var directory = GetRunPath(run);
        if (!Directory.Exists(directory))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(directory, SegmentPrefix + "*" + run.Entry!.SegmentExtension))
        {
            var name = Path.GetFileNameWithoutExtension(file.AsSpan())[SegmentPrefix.Length..];
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                result.Add(index);
            }
        }

        return result;
    }

    private void FinalizeRun(CachedTranscodeRun run, bool reachedEnd)
    {
        var indexes = GetSegmentIndexes(run).ToHashSet();
        var end = run.Start - 1;
        while (indexes.Contains(end + 1))
        {
            end++;
        }

        if (!reachedEnd && end >= run.Start)
        {
            TryDelete(() => File.Delete(GetSegmentPath(run, end)), run.Id);
            end--;
        }

        run.End = end;
        run.IsFinished = true;
    }

    private void RemoveRun(CachedTranscodeRun run)
    {
        run.Entry!.Runs.Remove(run);
        TryDelete(() => Directory.Delete(GetRunPath(run), true), run.Id);
    }

    private void SetPending(CachedTranscode entry, int segment)
    {
        if (entry.PendingFrom is null)
        {
            entry.PendingSinceUtc = UtcNow;
        }

        entry.PendingFrom = Math.Max(segment, 0);
        Save(entry);
    }

    private bool IsStale(Session session)
        => UtcNow - session.LastSeenUtc > _sessionTimeout;

    private bool IsInUse(CachedTranscode entry)
        => entry.Runs.Any(r => !r.IsFinished) || _sessions.Values.Any(s => s.Entry == entry && !IsStale(s));

    private void MarkUsed(CachedTranscode entry)
    {
        entry.LastUsedUtc = UtcNow;
        if (entry.LastUsedUtc - entry.LastSavedUtc > _saveInterval)
        {
            Save(entry);
        }
    }

    private string GetEntryPath(CachedTranscode entry)
        => Path.Combine(RootPath, entry.Id);

    private string GetRunPath(CachedTranscodeRun run)
        => Path.Combine(GetEntryPath(run.Entry!), run.Id);

    private long GetSize(CachedTranscode entry)
    {
        try
        {
            return new DirectoryInfo(GetEntryPath(entry)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch (IOException)
        {
            // Files can disappear while they are being enumerated
            return 0;
        }
    }

    private void DeleteEntry(CachedTranscode entry)
    {
        _entries.Remove(entry.Id);
        foreach (var id in _sessions.Where(s => s.Value.Entry == entry).Select(s => s.Key).ToArray())
        {
            _sessions.Remove(id);
        }

        TryDelete(() => Directory.Delete(GetEntryPath(entry), true), entry.Id);
    }

    private void TryDelete(Action delete, string id)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Error deleting cached transcode files of {Id}", id);
        }
    }

    private void Save(CachedTranscode entry)
    {
        var path = Path.Combine(GetEntryPath(entry), ManifestName);
        try
        {
            // Never leave a half written manifest behind
            var tempPath = path + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(entry));
            File.Move(tempPath, path, true);
            entry.LastSavedUtc = UtcNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Error saving {Path}", path);
        }
    }

    private void LoadEntries()
    {
        if (!Directory.Exists(RootPath))
        {
            return;
        }

        foreach (var directory in Directory.GetDirectories(RootPath))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _))
            {
                continue;
            }

            CachedTranscode? entry = null;
            try
            {
                entry = JsonSerializer.Deserialize<CachedTranscode>(File.ReadAllBytes(Path.Combine(directory, ManifestName)));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Discarding unreadable cached transcode {Path}", directory);
            }

            if (entry is null || entry.SegmentTicks <= 0 || !string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(() => Directory.Delete(directory, true), id);
                continue;
            }

            foreach (var run in entry.Runs.ToArray())
            {
                run.Entry = entry;
                if (!run.IsFinished)
                {
                    // The server went away while this was being written
                    FinalizeRun(run, false);
                }

                if (run.End < run.Start)
                {
                    RemoveRun(run);
                }
            }

            _entries[entry.Id] = entry;
            Save(entry);
        }
    }

    private sealed class Session(CachedTranscode entry, string? deviceId)
    {
        public CachedTranscode Entry { get; } = entry;

        public string? DeviceId { get; } = deviceId;

        public CachedTranscodeRun? Run { get; set; }

        public DateTime LastSeenUtc { get; set; }

        public int LastSegment { get; set; }

        public bool IsCancelled { get; set; }
    }
}
