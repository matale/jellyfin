namespace Jellyfin.Api.Models.MediaInfoDtos;

/// <summary>
/// The state of a cached transcode.
/// </summary>
public enum CachedTranscodeState
{
    /// <summary>
    /// Part of the video is available and nothing more is planned.
    /// </summary>
    Partial = 0,

    /// <summary>
    /// The transcode is waiting for its turn.
    /// </summary>
    Queued = 1,

    /// <summary>
    /// The video is being transcoded.
    /// </summary>
    Transcoding = 2,

    /// <summary>
    /// The whole video is available.
    /// </summary>
    Ready = 3
}
