namespace Jellyfin.Api.Models.MediaInfoDtos;

/// <summary>
/// A cached transcode.
/// </summary>
public class CachedTranscodeDto
{
    /// <summary>
    /// Gets or sets the id.
    /// </summary>
    public required string Id { get; set; }

    /// <summary>
    /// Gets or sets the media source id.
    /// </summary>
    public string? MediaSourceId { get; set; }

    /// <summary>
    /// Gets or sets the audio stream index.
    /// </summary>
    public int? AudioStreamIndex { get; set; }

    /// <summary>
    /// Gets or sets the index of the subtitle stream, if it is part of the video.
    /// </summary>
    public int? SubtitleStreamIndex { get; set; }

    /// <summary>
    /// Gets or sets the state.
    /// </summary>
    public CachedTranscodeState State { get; set; }

    /// <summary>
    /// Gets or sets the share of the video that is available.
    /// </summary>
    public double CompletionPercentage { get; set; }
}
