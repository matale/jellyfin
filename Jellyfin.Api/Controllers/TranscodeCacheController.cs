using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Api.Attributes;
using Jellyfin.Api.Constants;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.Helpers;
using Jellyfin.Api.Models.MediaInfoDtos;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Api.Controllers;

/// <summary>
/// Transcode cache controller.
/// </summary>
[Route("Videos/{itemId}/TranscodeCache")]
[Authorize]
public class TranscodeCacheController : BaseJellyfinApiController
{
    private readonly ITranscodeCache _transcodeCache;
    private readonly ITranscodeManager _transcodeManager;
    private readonly CachedHlsTranscoder _transcoder;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly EncodingHelper _encodingHelper;

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeCacheController"/> class.
    /// </summary>
    /// <param name="transcodeCache">Instance of the <see cref="ITranscodeCache"/> interface.</param>
    /// <param name="transcodeManager">Instance of the <see cref="ITranscodeManager"/> interface.</param>
    /// <param name="transcoder">Instance of <see cref="CachedHlsTranscoder"/>.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="mediaSourceManager">Instance of the <see cref="IMediaSourceManager"/> interface.</param>
    /// <param name="serverConfigurationManager">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="mediaEncoder">Instance of the <see cref="IMediaEncoder"/> interface.</param>
    /// <param name="encodingHelper">Instance of <see cref="EncodingHelper"/>.</param>
    public TranscodeCacheController(
        ITranscodeCache transcodeCache,
        ITranscodeManager transcodeManager,
        CachedHlsTranscoder transcoder,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IMediaSourceManager mediaSourceManager,
        IServerConfigurationManager serverConfigurationManager,
        IMediaEncoder mediaEncoder,
        EncodingHelper encodingHelper)
    {
        _transcodeCache = transcodeCache;
        _transcodeManager = transcodeManager;
        _transcoder = transcoder;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _mediaSourceManager = mediaSourceManager;
        _serverConfigurationManager = serverConfigurationManager;
        _mediaEncoder = mediaEncoder;
        _encodingHelper = encodingHelper;
    }

    /// <summary>
    /// Gets the cached transcodes of a video.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="deviceId">Optional. Only return transcodes requested by this device.</param>
    /// <response code="200">Cached transcodes returned.</response>
    /// <response code="404">Item not found.</response>
    /// <returns>The cached transcodes.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<TranscodeCacheInfoDto> GetCachedTranscodes([FromRoute, Required] Guid itemId, [FromQuery] string? deviceId)
    {
        if (!CanAccess(itemId))
        {
            return NotFound();
        }

        return new TranscodeCacheInfoDto
        {
            IsEnabled = _transcodeCache.IsEnabled,
            Items = _transcodeCache.GetEntries()
                .Where(e => e.ItemId.Equals(itemId) && (string.IsNullOrEmpty(deviceId) || e.DeviceIds.Contains(deviceId)))
                .OrderByDescending(e => e.LastUsedUtc)
                .Select(ToDto)
                .ToArray()
        };
    }

    /// <summary>
    /// Transcodes a video in the background, so it can be played later. Takes the parameters of the transcoding url.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="static">Optional. If true, the original file will be streamed statically without any encoding. Use either no url extension or the original file extension. true/false.</param>
    /// <param name="params">The streaming parameters.</param>
    /// <param name="tag">The tag.</param>
    /// <param name="deviceProfileId">Optional. The dlna device profile id to utilize.</param>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="segmentContainer">The segment container.</param>
    /// <param name="segmentLength">The desired segment length.</param>
    /// <param name="minSegments">The minimum number of segments.</param>
    /// <param name="mediaSourceId">The media version id, if playing an alternate version.</param>
    /// <param name="deviceId">The device id of the client requesting. Used to stop encoding processes when needed.</param>
    /// <param name="audioCodec">Optional. Specify an audio codec to encode to, e.g. mp3.</param>
    /// <param name="enableAutoStreamCopy">Whether or not to allow automatic stream copy if requested values match the original source. Defaults to true.</param>
    /// <param name="allowVideoStreamCopy">Whether or not to allow copying of the video stream url.</param>
    /// <param name="allowAudioStreamCopy">Whether or not to allow copying of the audio stream url.</param>
    /// <param name="audioSampleRate">Optional. Specify a specific audio sample rate, e.g. 44100.</param>
    /// <param name="maxAudioBitDepth">Optional. The maximum audio bit depth.</param>
    /// <param name="audioBitRate">Optional. Specify an audio bitrate to encode to, e.g. 128000. If omitted this will be left to encoder defaults.</param>
    /// <param name="audioChannels">Optional. Specify a specific number of audio channels to encode to, e.g. 2.</param>
    /// <param name="maxAudioChannels">Optional. Specify a maximum number of audio channels to encode to, e.g. 2.</param>
    /// <param name="profile">Optional. Specify a specific an encoder profile (varies by encoder), e.g. main, baseline, high.</param>
    /// <param name="level">Optional. Specify a level for the encoder profile (varies by encoder), e.g. 3, 3.1.</param>
    /// <param name="framerate">Optional. A specific video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="maxFramerate">Optional. A specific maximum video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="copyTimestamps">Whether or not to copy timestamps when transcoding with an offset. Defaults to false.</param>
    /// <param name="startTimeTicks">Optional. Specify a starting offset, in ticks. 1 tick = 10000 ms.</param>
    /// <param name="width">Optional. The fixed horizontal resolution of the encoded video.</param>
    /// <param name="height">Optional. The fixed vertical resolution of the encoded video.</param>
    /// <param name="maxWidth">Optional. The maximum horizontal resolution of the encoded video.</param>
    /// <param name="maxHeight">Optional. The maximum vertical resolution of the encoded video.</param>
    /// <param name="videoBitRate">Optional. Specify a video bitrate to encode to, e.g. 500000. If omitted this will be left to encoder defaults.</param>
    /// <param name="subtitleStreamIndex">Optional. The index of the subtitle stream to use. If omitted no subtitles will be used.</param>
    /// <param name="subtitleMethod">Optional. Specify the subtitle delivery method.</param>
    /// <param name="maxRefFrames">Optional.</param>
    /// <param name="maxVideoBitDepth">Optional. The maximum video bit depth.</param>
    /// <param name="requireAvc">Optional. Whether to require avc.</param>
    /// <param name="deInterlace">Optional. Whether to deinterlace the video.</param>
    /// <param name="requireNonAnamorphic">Optional. Whether to require a non anamorphic stream.</param>
    /// <param name="transcodingMaxAudioChannels">Optional. The maximum number of audio channels to transcode.</param>
    /// <param name="cpuCoreLimit">Optional. The limit of how many cpu cores to use.</param>
    /// <param name="liveStreamId">The live stream id.</param>
    /// <param name="enableMpegtsM2TsMode">Optional. Whether to enable the MpegtsM2Ts mode.</param>
    /// <param name="videoCodec">Optional. Specify a video codec to encode to, e.g. h264.</param>
    /// <param name="subtitleCodec">Optional. Specify a subtitle codec to encode to.</param>
    /// <param name="transcodeReasons">Optional. The transcoding reason.</param>
    /// <param name="audioStreamIndex">Optional. The index of the audio stream to use. If omitted the first audio stream will be used.</param>
    /// <param name="videoStreamIndex">Optional. The index of the video stream to use. If omitted the first video stream will be used.</param>
    /// <param name="context">Optional. The <see cref="EncodingContext"/>.</param>
    /// <param name="streamOptions">Optional. The streaming options.</param>
    /// <param name="enableAudioVbrEncoding">Optional. Whether to enable Audio Encoding.</param>
    /// <param name="alwaysBurnInSubtitleWhenTranscoding">Whether to always burn in subtitles when transcoding.</param>
    /// <response code="200">Transcode queued.</response>
    /// <response code="400">The stream can't be cached.</response>
    /// <response code="403">User isn't allowed to transcode videos.</response>
    /// <response code="404">Item not found.</response>
    /// <returns>The cached transcode.</returns>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CachedTranscodeDto>> PrepareTranscode(
        [FromRoute, Required] Guid itemId,
        [FromQuery] bool? @static,
        [FromQuery] string? @params,
        [FromQuery] string? tag,
        [FromQuery, ParameterObsolete] string? deviceProfileId,
        [FromQuery] string? playSessionId,
        [FromQuery][RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? segmentContainer,
        [FromQuery] int? segmentLength,
        [FromQuery] int? minSegments,
        [FromQuery] string? mediaSourceId,
        [FromQuery] string? deviceId,
        [FromQuery][RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? audioCodec,
        [FromQuery] bool? enableAutoStreamCopy,
        [FromQuery] bool? allowVideoStreamCopy,
        [FromQuery] bool? allowAudioStreamCopy,
        [FromQuery] int? audioSampleRate,
        [FromQuery] int? maxAudioBitDepth,
        [FromQuery] int? audioBitRate,
        [FromQuery] int? audioChannels,
        [FromQuery] int? maxAudioChannels,
        [FromQuery] string? profile,
        [FromQuery][RegularExpression(EncodingHelper.LevelValidationRegexStr)] string? level,
        [FromQuery] float? framerate,
        [FromQuery] float? maxFramerate,
        [FromQuery] bool? copyTimestamps,
        [FromQuery] long? startTimeTicks,
        [FromQuery] int? width,
        [FromQuery] int? height,
        [FromQuery] int? maxWidth,
        [FromQuery] int? maxHeight,
        [FromQuery] int? videoBitRate,
        [FromQuery] int? subtitleStreamIndex,
        [FromQuery] SubtitleDeliveryMethod? subtitleMethod,
        [FromQuery] int? maxRefFrames,
        [FromQuery] int? maxVideoBitDepth,
        [FromQuery] bool? requireAvc,
        [FromQuery] bool? deInterlace,
        [FromQuery] bool? requireNonAnamorphic,
        [FromQuery] int? transcodingMaxAudioChannels,
        [FromQuery] int? cpuCoreLimit,
        [FromQuery] string? liveStreamId,
        [FromQuery] bool? enableMpegtsM2TsMode,
        [FromQuery][RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? videoCodec,
        [FromQuery][RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? subtitleCodec,
        [FromQuery] string? transcodeReasons,
        [FromQuery] int? audioStreamIndex,
        [FromQuery] int? videoStreamIndex,
        [FromQuery] EncodingContext? context,
        [FromQuery] Dictionary<string, string> streamOptions,
        [FromQuery] bool enableAudioVbrEncoding = true,
        [FromQuery] bool alwaysBurnInSubtitleWhenTranscoding = false)
    {
        if (!CanAccess(itemId))
        {
            return NotFound();
        }

        var userId = User.GetUserId();
        if (_userManager.GetUserById(userId) is { } user && !user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding))
        {
            return Forbid();
        }

        var streamingRequest = new VideoRequestDto
        {
            Id = itemId,
            Container = EncodingHelper.GetSegmentFileExtension(segmentContainer).TrimStart('.'),
            Static = @static ?? false,
            Params = @params,
            Tag = tag,
            PlaySessionId = playSessionId,
            SegmentContainer = segmentContainer,
            SegmentLength = segmentLength,
            MinSegments = minSegments,
            MediaSourceId = mediaSourceId,
            DeviceId = deviceId,
            AudioCodec = audioCodec,
            EnableAutoStreamCopy = enableAutoStreamCopy ?? true,
            AllowAudioStreamCopy = allowAudioStreamCopy ?? true,
            AllowVideoStreamCopy = allowVideoStreamCopy ?? true,
            AudioSampleRate = audioSampleRate,
            MaxAudioChannels = maxAudioChannels,
            AudioBitRate = audioBitRate,
            MaxAudioBitDepth = maxAudioBitDepth,
            AudioChannels = audioChannels,
            Profile = profile,
            Level = level,
            Framerate = framerate,
            MaxFramerate = maxFramerate,
            CopyTimestamps = copyTimestamps ?? false,
            StartTimeTicks = null,
            Width = width,
            Height = height,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            VideoBitRate = videoBitRate,
            SubtitleStreamIndex = subtitleStreamIndex,
            SubtitleMethod = subtitleMethod ?? SubtitleDeliveryMethod.External,
            MaxRefFrames = maxRefFrames,
            MaxVideoBitDepth = maxVideoBitDepth,
            RequireAvc = requireAvc ?? false,
            DeInterlace = deInterlace ?? false,
            RequireNonAnamorphic = requireNonAnamorphic ?? false,
            TranscodingMaxAudioChannels = transcodingMaxAudioChannels,
            CpuCoreLimit = cpuCoreLimit,
            LiveStreamId = liveStreamId,
            EnableMpegtsM2TsMode = enableMpegtsM2TsMode ?? false,
            VideoCodec = videoCodec,
            SubtitleCodec = subtitleCodec,
            TranscodeReasons = transcodeReasons,
            AudioStreamIndex = audioStreamIndex,
            VideoStreamIndex = videoStreamIndex,
            Context = context ?? EncodingContext.Streaming,
            StreamOptions = streamOptions,
            EnableAudioVbrEncoding = enableAudioVbrEncoding,
            AlwaysBurnInSubtitleWhenTranscoding = alwaysBurnInSubtitleWhenTranscoding
        };

        // Playback goes through the master playlist, which narrows the audio codecs down to the one that is used
        using (var masterState = await GetState(streamingRequest).ConfigureAwait(false))
        {
            streamingRequest.AudioCodec = masterState.OutputAudioCodec;
        }

        streamingRequest.VideoCodec = videoCodec;
        streamingRequest.MaxWidth = maxWidth;
        streamingRequest.MaxHeight = maxHeight;

        var originalRequest = _transcoder.CloneRequest(streamingRequest, Request.Query);
        using var state = await GetState(streamingRequest).ConfigureAwait(false);
        if (originalRequest is null || !_transcoder.IsEligible(state))
        {
            return BadRequest("This stream can't be cached.");
        }

        var entry = _transcoder.GetOrAddEntry(
            state,
            originalRequest,
            CachedHlsTranscoder.GetSignature(Request.QueryString.ToString()),
            userId);
        _transcodeCache.Prepare(entry, deviceId, startTimeTicks ?? 0);
        return ToDto(entry);
    }

    /// <summary>
    /// Stops transcoding a video in the background. Finished segments are kept.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="id">The id of the cached transcode.</param>
    /// <response code="204">Transcode stopped.</response>
    /// <response code="403">The transcode was requested by someone else.</response>
    /// <response code="404">Transcode not found.</response>
    /// <returns>A <see cref="NoContentResult"/>.</returns>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> CancelTranscode([FromRoute, Required] Guid itemId, [FromRoute, Required] string id)
    {
        var entry = _transcodeCache.GetEntry(id);
        if (entry is null || !entry.ItemId.Equals(itemId) || !CanAccess(itemId))
        {
            return NotFound();
        }

        if (!User.IsInRole(UserRoles.Administrator)
            && !entry.UserId.Equals(User.GetUserId())
            && !(User.GetDeviceId() is { } deviceId && entry.DeviceIds.Contains(deviceId)))
        {
            return Forbid();
        }

        _transcodeCache.ClearPending(entry);
        await _transcodeManager.StopCachedJobs(j => j.IsBackground && j.CachedRun!.Entry == entry).ConfigureAwait(false);
        return NoContent();
    }

    private bool CanAccess(Guid itemId)
    {
        var userId = User.GetUserId();
        return userId.IsEmpty()
            ? _libraryManager.GetItemById<Video>(itemId) is not null
            : _libraryManager.GetItemById<Video>(itemId, userId) is not null;
    }

    private Task<StreamState> GetState(VideoRequestDto request)
    {
        request.StreamOptions = StreamingHelpers.ParseStreamOptions(Request.Query);
        return StreamingHelpers.GetStreamingState(
            request,
            "main." + request.Container,
            Request.Headers.UserAgent,
            User.GetUserId(),
            _mediaSourceManager,
            _userManager,
            _libraryManager,
            _serverConfigurationManager,
            _mediaEncoder,
            _encodingHelper,
            _transcodeManager,
            TranscodingJobType.Hls,
            HttpContext.RequestAborted);
    }

    private CachedTranscodeDto ToDto(CachedTranscode entry)
    {
        var percentage = _transcodeCache.GetCompletionPercentage(entry);
        var state = percentage >= 100
            ? CachedTranscodeState.Ready
            : entry.PendingFrom is null
                ? CachedTranscodeState.Partial
                : _transcodeManager.GetCachedJobs().Any(j => j.CachedRun!.Entry == entry)
                    ? CachedTranscodeState.Transcoding
                    : CachedTranscodeState.Queued;

        return new CachedTranscodeDto
        {
            Id = entry.Id,
            MediaSourceId = entry.Request.MediaSourceId,
            AudioStreamIndex = entry.Request.AudioStreamIndex,
            SubtitleStreamIndex = entry.Request.SubtitleStreamIndex,
            State = state,
            CompletionPercentage = percentage
        };
    }
}
