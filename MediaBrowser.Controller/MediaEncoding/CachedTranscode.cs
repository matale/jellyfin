#pragma warning disable CA1002, CA2227 // Serialized to the manifest

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MediaBrowser.Controller.Streaming;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// A video transcode whose segments are kept on disk. All changes go through <see cref="ITranscodeCache"/>.
/// </summary>
public sealed class CachedTranscode
{
    /// <summary>
    /// Gets or sets the id, a hash of everything that influences the encoded output.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item id.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the user on whose behalf the transcode runs.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the request needed to restart the transcode without a client.
    /// </summary>
    public VideoRequestDto Request { get; set; } = new();

    /// <summary>
    /// Gets or sets the user agent of the original request.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// Gets or sets the request parameters, without bitrate and session specific values.
    /// </summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the segment file extension, including the dot.
    /// </summary>
    public string SegmentExtension { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the segment duration in ticks.
    /// </summary>
    public long SegmentTicks { get; set; }

    /// <summary>
    /// Gets or sets the runtime in ticks.
    /// </summary>
    public long RunTimeTicks { get; set; }

    /// <summary>
    /// Gets or sets the index of the last segment FFmpeg really produced, once known.
    /// </summary>
    public int? LastSegment { get; set; }

    /// <summary>
    /// Gets or sets the devices that requested this transcode.
    /// </summary>
    public List<string> DeviceIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the time the transcode was last used.
    /// </summary>
    public DateTime LastUsedUtc { get; set; }

    /// <summary>
    /// Gets or sets the segment from which encoding should continue in the background, or <c>null</c> if there is no pending work.
    /// </summary>
    public int? PendingFrom { get; set; }

    /// <summary>
    /// Gets or sets the time the background work was requested.
    /// </summary>
    public DateTime PendingSinceUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the whole video was explicitly requested.
    /// </summary>
    public bool IsPrepared { get; set; }

    /// <summary>
    /// Gets or sets the runs.
    /// </summary>
    public List<CachedTranscodeRun> Runs { get; set; } = [];

    /// <summary>
    /// Gets or sets the number of failures since the last successful run.
    /// </summary>
    [JsonIgnore]
    public int FailureCount { get; set; }

    /// <summary>
    /// Gets or sets the time the manifest was last written.
    /// </summary>
    [JsonIgnore]
    public DateTime LastSavedUtc { get; set; }

    /// <summary>
    /// Gets the index of the last segment.
    /// </summary>
    [JsonIgnore]
    public int FinalSegment => LastSegment
        ?? (SegmentTicks <= 0 ? 0 : (int)Math.Max(0, ((RunTimeTicks + SegmentTicks - 1) / SegmentTicks) - 1));
}
