using System.Text.Json.Serialization;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// The output of a single FFmpeg process within a <see cref="CachedTranscode"/>.
/// </summary>
public sealed class CachedTranscodeRun
{
    private volatile bool _isFinished;

    /// <summary>
    /// Gets or sets the run id, which is also the name of its directory.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the first segment index of the run.
    /// </summary>
    public int Start { get; set; }

    /// <summary>
    /// Gets or sets the last complete segment index. Only meaningful once the run is finished.
    /// </summary>
    public int End { get; set; } = -1;

    /// <summary>
    /// Gets or sets a value indicating whether the FFmpeg process is done with this run.
    /// </summary>
    public bool IsFinished
    {
        get => _isFinished;
        set => _isFinished = value;
    }

    /// <summary>
    /// Gets or sets the entry owning this run.
    /// </summary>
    [JsonIgnore]
    public CachedTranscode? Entry { get; set; }
}
