using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using Jellyfin.Api.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.MediaEncoding.Transcoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers;

public sealed class CachedHlsTranscoderTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("jellyfin-cached-hls-");
    private readonly IFixture _fixture = new Fixture().Customize(new AutoMoqCustomization());
    private readonly Movie _item = new() { Id = Guid.NewGuid() };
    private readonly EncodingOptions _options;
    private readonly MediaSourceInfo _source;
    private readonly Mock<ITranscodeManager> _manager = new();
    private readonly List<StreamState> _started = [];
    private readonly TranscodeCache _cache;
    private readonly CachedHlsTranscoder _transcoder;

    public CachedHlsTranscoderTests()
    {
        _options = new EncodingOptions { TranscodingTempPath = _directory.FullName };
        var configuration = new Mock<IServerConfigurationManager>();
        configuration.Setup(x => x.GetConfiguration("encoding")).Returns(_options);
        configuration.SetupGet(x => x.CommonApplicationPaths).Returns(Mock.Of<IApplicationPaths>());
        _fixture.Inject(configuration.Object);

        var path = Path.Combine(_directory.FullName, "input.mkv");
        File.WriteAllText(path, "video");
        _source = new MediaSourceInfo
        {
            Id = _item.Id.ToString("N"),
            Path = path,
            Container = "mkv",
            Protocol = MediaProtocol.File,
            VideoType = VideoType.VideoFile,
            RunTimeTicks = TimeSpan.FromMinutes(2).Ticks,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Index = 0, Width = 1920, Height = 1080, BitRate = 5_000_000, RealFrameRate = 24, AverageFrameRate = 24 },
                new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Index = 1, Channels = 2, SampleRate = 48000, BitRate = 128000 },
                new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Index = 2, Channels = 2, SampleRate = 48000, BitRate = 128000 }
            ]
        };
        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetItemById<BaseItem>(_item.Id)).Returns(_item);
        _fixture.Inject(library.Object);
        var sources = new Mock<IMediaSourceManager>();
        sources.Setup(x => x.GetPlaybackMediaSources(_item, null, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { _source });
        _fixture.Inject(sources.Object);
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(x => x.EncoderVersion).Returns(new Version(7, 1));
        encoder.Setup(x => x.SupportsEncoder(It.IsAny<string>())).Returns(true);
        encoder.Setup(x => x.CanEncodeToAudioCodec(It.IsAny<string>())).Returns(true);
        encoder.Setup(x => x.GetInputPathArgument(It.IsAny<EncodingJobInfo>())).Returns("file:input");
        encoder.Setup(x => x.GetTimeParameter(It.IsAny<long>())).Returns((long ticks) => ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _fixture.Inject(encoder.Object);
        _fixture.Inject(_fixture.Create<EncodingHelper>());

        _cache = new TranscodeCache(NullLogger<TranscodeCache>.Instance, configuration.Object);
        _fixture.Inject<ITranscodeCache>(_cache);
        _manager.Setup(x => x.LockAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Mock.Of<IDisposable>());
        _manager.Setup(x => x.StartFfMpeg(It.IsAny<StreamState>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<TranscodingJobType>(), It.IsAny<CancellationTokenSource>(), null))
            .Callback((StreamState state, string _, string _, Guid _, TranscodingJobType _, CancellationTokenSource _, string? _) =>
            {
                // Two complete segments and the one being written
                _started.Add(state);
                var run = state.CachedRun!;
                for (var i = run.Start; i < run.Start + 3; i++)
                {
                    File.WriteAllText(_cache.GetSegmentPath(run, i), "segment");
                }
            })
            .ReturnsAsync((TranscodingJob)null!);
        _fixture.Inject(_manager.Object);
        _transcoder = _fixture.Create<CachedHlsTranscoder>();
    }

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task Entry_SameSettingsInAnotherPlaySession_IsShared()
    {
        var (_, first) = await Open("session1", string.Empty);
        var (_, second) = await Open("session2", string.Empty);

        Assert.Same(first, second);
        Assert.Null(first.Request.PlaySessionId);
        Assert.DoesNotContain("secret", await File.ReadAllTextAsync(Path.Combine(_cache.RootPath, first.Id, "entry.json"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entry_BitrateAboveSource_DoesNotMatter()
    {
        var (_, first) = await Open("session1", "&videoBitRate=140000000");
        var (_, second) = await Open("session2", "&videoBitRate=312345678");

        Assert.Same(first, second);
    }

    [Theory]
    [InlineData("&audioStreamIndex=2")]
    [InlineData("&videoBitRate=2000000")]
    [InlineData("&maxWidth=1280")]
    [InlineData("&segmentLength=6")]
    public async Task Entry_OtherOutput_IsSeparate(string parameters)
    {
        var (_, first) = await Open("session1", string.Empty);
        var (_, second) = await Open("session2", parameters);

        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task Entry_SourceOrSettingsChanged_IsSeparate()
    {
        var (_, first) = await Open("session1", string.Empty);
        _options.H264Crf = 30;
        var (_, second) = await Open("session2", string.Empty);
        await File.WriteAllTextAsync(_source.Path, "other video", TestContext.Current.CancellationToken);
        var (_, third) = await Open("session3", string.Empty);

        Assert.NotSame(first, second);
        Assert.NotSame(second, third);
    }

    [Fact]
    public async Task IsEligible_OnlyForLocalVideoEncodes()
    {
        var (state, _) = await Open("session", string.Empty);
        Assert.True(_transcoder.IsEligible(state));

        state.OutputVideoCodec = "copy";
        Assert.False(_transcoder.IsEligible(state));
        state.OutputVideoCodec = "h264";

        state.InputProtocol = MediaProtocol.Http;
        Assert.False(_transcoder.IsEligible(state));
        state.InputProtocol = MediaProtocol.File;

        _options.EnableTranscodeCache = false;
        Assert.False(_transcoder.IsEligible(state));
    }

    [Fact]
    public async Task GetSegment_StartsOnlyForMissingSegments()
    {
        var (state, entry) = await Open("session1", string.Empty);
        await GetSegment(state, entry, 0);
        await GetSegment(state, entry, 1);
        var run = Assert.Single(_started).CachedRun!;
        _cache.CompleteRun(run, false);

        // Coming back later
        var (second, _) = await Open("session2", string.Empty);
        await GetSegment(second, entry, 0);
        await GetSegment(second, entry, 1);
        Assert.Single(_started);
        Assert.NotNull(entry.PendingFrom);

        await GetSegment(second, entry, 2);
        Assert.Equal(2, _started.Count);
        Assert.Equal(2, _started[1].CachedRun!.Start);
        Assert.Equal(2 * entry.SegmentTicks, _started[1].Request.StartTimeTicks);
    }

    [Fact]
    public async Task GetSegment_CloseToEnd_StartsEarlyEnoughForSeeking()
    {
        var (state, entry) = await Open("session1", string.Empty);
        Assert.Equal(39, entry.FinalSegment);

        await GetSegment(state, entry, 39);

        // FFmpeg clamps to 115s, which is within segment 38
        Assert.Equal(38, Assert.Single(_started).CachedRun!.Start);
    }

    [Fact]
    public async Task StartBackgroundRun_RestoresRequest()
    {
        var (_, entry) = await Open("session1", "&videoBitRate=2000000&maxWidth=1280");
        _cache.Prepare(entry, "device", 0);

        await _transcoder.StartBackgroundRun(entry, 4, TestContext.Current.CancellationToken);

        var state = Assert.Single(_started);
        Assert.True(state.IsBackground);
        Assert.Same(entry, state.CachedRun!.Entry);
        Assert.Equal(4, state.CachedRun.Start);
    }

    [Fact]
    public async Task StartBackgroundRun_SourceChanged_DropsWork()
    {
        var (_, entry) = await Open("session1", string.Empty);
        _cache.Prepare(entry, "device", 0);
        await File.WriteAllTextAsync(_source.Path, "other video", TestContext.Current.CancellationToken);

        await _transcoder.StartBackgroundRun(entry, 4, TestContext.Current.CancellationToken);

        Assert.Empty(_started);
        Assert.Null(entry.PendingFrom);
    }

    [Fact]
    public void GetSignature_IgnoresSessionAndBitrate()
    {
        const string Common = "MediaSourceId=1&AudioStreamIndex=1";
        var signature = CachedHlsTranscoder.GetSignature("?DeviceId=a&VideoBitrate=1&PlaySessionId=a&ApiKey=a&AudioCodec=aac,mp3&" + Common);

        Assert.Equal(signature, CachedHlsTranscoder.GetSignature(Common + "&videobitrate=2&playSessionId=b&AudioCodec=aac&runtimeTicks=5"));
        Assert.NotEqual(signature, CachedHlsTranscoder.GetSignature("MediaSourceId=1&AudioStreamIndex=2"));
    }

    private Task<string> GetSegment(StreamState state, CachedTranscode entry, int segment)
        => _transcoder.GetSegment(state, entry, segment, Guid.Empty, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private async Task<(StreamState State, CachedTranscode Entry)> Open(string playSessionId, string parameters)
    {
        var query = "?videoCodec=h264&playSessionId=" + playSessionId + "&api_key=secret" + parameters;
        var context = new DefaultHttpContext();
        context.Request.Path = "/Videos/1/hls1/main/0.ts";
        context.Request.QueryString = new QueryString(query);
        var values = QueryHelpers.ParseQuery(query);
        int? GetInt(string key) => values.TryGetValue(key, out var value) ? int.Parse(value!, System.Globalization.CultureInfo.InvariantCulture) : null;

        var request = new VideoRequestDto
        {
            Id = _item.Id,
            Container = "ts",
            SegmentContainer = "ts",
            VideoCodec = "h264",
            AudioCodec = "aac",
            AudioStreamIndex = GetInt("audioStreamIndex") ?? 1,
            VideoBitRate = GetInt("videoBitRate") ?? 100_000_000,
            MaxWidth = GetInt("maxWidth"),
            SegmentLength = GetInt("segmentLength") ?? 3,
            DeviceId = "device",
            PlaySessionId = playSessionId
        };
        var original = _transcoder.CloneRequest(request, context.Request.Query);
        var state = await StreamingHelpers.GetStreamingState(
            request,
            context,
            _fixture.Create<IMediaSourceManager>(),
            _fixture.Create<IUserManager>(),
            _fixture.Create<ILibraryManager>(),
            _fixture.Create<IServerConfigurationManager>(),
            _fixture.Create<IMediaEncoder>(),
            _fixture.Create<EncodingHelper>(),
            _manager.Object,
            TranscodingJobType.Hls,
            TestContext.Current.CancellationToken);
        return (state, _transcoder.GetOrAddEntry(state, original!, CachedHlsTranscoder.GetSignature(query), Guid.Empty));
    }
}
