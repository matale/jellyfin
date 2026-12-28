using System;
using System.Collections.Generic;

namespace Jellyfin.Api.Models.MediaInfoDtos;

/// <summary>
/// The cached transcodes of an item.
/// </summary>
public class TranscodeCacheInfoDto
{
    /// <summary>
    /// Gets or sets a value indicating whether transcodes can be cached.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Gets or sets the cached transcodes, most recently used first.
    /// </summary>
    public IReadOnlyList<CachedTranscodeDto> Items { get; set; } = Array.Empty<CachedTranscodeDto>();
}
