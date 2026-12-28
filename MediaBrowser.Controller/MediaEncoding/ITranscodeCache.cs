using System;
using System.Collections.Generic;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Keeps the segments of video transcodes so they can be continued and served again later.
/// </summary>
public interface ITranscodeCache
{
    /// <summary>
    /// Gets a value indicating whether caching is enabled.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Gets the directory containing the cached transcodes.
    /// </summary>
    string RootPath { get; }

    /// <summary>
    /// Gets all entries.
    /// </summary>
    /// <returns>A snapshot of the entries.</returns>
    IReadOnlyList<CachedTranscode> GetEntries();

    /// <summary>
    /// Gets an entry.
    /// </summary>
    /// <param name="id">The entry id.</param>
    /// <returns>The entry, or <c>null</c>.</returns>
    CachedTranscode? GetEntry(string id);

    /// <summary>
    /// Gets an entry, adding it if needed.
    /// </summary>
    /// <param name="id">The entry id.</param>
    /// <param name="factory">Creates the entry.</param>
    /// <returns>The entry.</returns>
    CachedTranscode GetOrAddEntry(string id, Func<CachedTranscode> factory);

    /// <summary>
    /// Records that a play session requested a segment.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="deviceId">The device id.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="segment">The segment index.</param>
    void TouchSession(string playSessionId, string? deviceId, CachedTranscode entry, int segment);

    /// <summary>
    /// Records that a play session is still alive.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    void PingSession(string playSessionId);

    /// <summary>
    /// Gets a value indicating whether the play session is served from the cache.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    /// <returns><c>true</c> if the session is known.</returns>
    bool HasSession(string playSessionId);

    /// <summary>
    /// Sets the run a play session is reading from.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="run">The run.</param>
    void SetSessionRun(string playSessionId, CachedTranscodeRun run);

    /// <summary>
    /// Finds another live play session reading from a run.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="exceptPlaySessionId">The play session to ignore.</param>
    /// <returns>The play session and device id, or <c>null</c>.</returns>
    (string PlaySessionId, string? DeviceId)? GetOtherSession(CachedTranscodeRun run, string? exceptPlaySessionId);

    /// <summary>
    /// Marks a play session as abandoned by its client in favor of another stream, so its transcode isn't continued.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    void CancelSession(string playSessionId);

    /// <summary>
    /// Ends a play session and queues the rest of the video, unless it was cancelled or nearly watched to the end.
    /// </summary>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="positionTicks">The playback position, if known.</param>
    /// <param name="explicitStop">Whether the client reported the stop, as opposed to having disappeared.</param>
    void EndSession(string playSessionId, long? positionTicks, bool explicitStop);

    /// <summary>
    /// Ends all play sessions whose clients have disappeared.
    /// </summary>
    void EndStaleSessions();

    /// <summary>
    /// Adds a run to an entry.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="start">The first segment index.</param>
    /// <returns>The run.</returns>
    CachedTranscodeRun AddRun(CachedTranscode entry, int start);

    /// <summary>
    /// Completes a run once its FFmpeg process is gone.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="reachedEnd">Whether FFmpeg reached the end of the input. Otherwise the last segment is dropped, as it may be truncated.</param>
    void CompleteRun(CachedTranscodeRun run, bool reachedEnd);

    /// <summary>
    /// Gets the playlist path of a run.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <returns>The path.</returns>
    string GetPlaylistPath(CachedTranscodeRun run);

    /// <summary>
    /// Gets the path of a segment within a run, whether or not it exists.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="segment">The segment index.</param>
    /// <returns>The path.</returns>
    string GetSegmentPath(CachedTranscodeRun run, int segment);

    /// <summary>
    /// Finds a segment that is completely written.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="segment">The segment index, or -1 for the fMP4 init file.</param>
    /// <returns>The path, or <c>null</c>.</returns>
    string? FindSegment(CachedTranscode entry, int segment);

    /// <summary>
    /// Finds a running transcode that will produce a segment soon.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="segment">The segment index, or -1 for the fMP4 init file.</param>
    /// <param name="maxGap">How many segments the transcode may be behind.</param>
    /// <returns>The run, or <c>null</c>.</returns>
    CachedTranscodeRun? FindActiveRun(CachedTranscode entry, int segment, int maxGap);

    /// <summary>
    /// Gets a value indicating whether a run has reached segments that another run already has.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <returns><c>true</c> if the run is redundant from here on.</returns>
    bool HasReachedCachedSegments(CachedTranscodeRun run);

    /// <summary>
    /// Gets a value indicating whether a client is currently playing an entry.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns><c>true</c> if there is such a client.</returns>
    bool IsWatched(CachedTranscode entry);

    /// <summary>
    /// Gets a value indicating whether FFmpeg is still writing to an entry, or has only just been stopped.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns><c>true</c> if there is an unfinished run.</returns>
    bool HasUnfinishedRun(CachedTranscode entry);

    /// <summary>
    /// Gets the first segment the background work still has to produce.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The segment index, or <c>null</c> if there is nothing to do.</returns>
    int? GetNextPendingSegment(CachedTranscode entry);

    /// <summary>
    /// Requests the segments following the position of a client to be encoded in the background.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="segment">The segment index.</param>
    void RequestAhead(CachedTranscode entry, int segment);

    /// <summary>
    /// Requests the whole video to be encoded in the background.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="deviceId">The requesting device.</param>
    /// <param name="startTicks">The position to start with.</param>
    void Prepare(CachedTranscode entry, string? deviceId, long startTicks);

    /// <summary>
    /// Drops the pending background work of an entry, keeping its segments.
    /// </summary>
    /// <param name="entry">The entry.</param>
    void ClearPending(CachedTranscode entry);

    /// <summary>
    /// Records that a background run failed. The pending work is dropped after a few attempts.
    /// </summary>
    /// <param name="entry">The entry.</param>
    void ReportFailure(CachedTranscode entry);

    /// <summary>
    /// Gets the share of the video that is cached.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The percentage.</returns>
    double GetCompletionPercentage(CachedTranscode entry);

    /// <summary>
    /// Finds the bitrate of a cached transcode that is close enough to be used instead of a new one.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="signature">The request signature.</param>
    /// <param name="videoBitrate">The requested bitrate.</param>
    /// <returns>The bitrate, or <c>null</c>.</returns>
    int? FindReusableVideoBitrate(Guid itemId, string signature, int videoBitrate);

    /// <summary>
    /// Deletes expired entries, then the least recently used ones until the size limit is met. Entries in use are kept.
    /// </summary>
    /// <returns><c>true</c> if there is room for more segments.</returns>
    bool EnforceLimits();
}
