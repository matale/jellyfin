using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.MediaEncoding.Transcoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.MediaEncoding.Tests.Transcoding;

public sealed class TranscodeCacheTests : IDisposable
{
    private const string Session = "session";
    private const string Device = "device";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("jellyfin-transcode-cache-");
    private readonly EncodingOptions _options;
    private readonly IServerConfigurationManager _configuration;
    private readonly ManualTime _time = new();
    private readonly TranscodeCache _cache;

    public TranscodeCacheTests()
    {
        _options = new EncodingOptions { TranscodingTempPath = _directory.FullName };
        var configuration = new Mock<IServerConfigurationManager>();
        configuration.Setup(x => x.GetConfiguration("encoding")).Returns(_options);
        configuration.SetupGet(x => x.CommonApplicationPaths).Returns(Mock.Of<IApplicationPaths>());
        _configuration = configuration.Object;
        _cache = CreateCache();
    }

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public void FindSegment_RunningTranscode_IgnoresSegmentBeingWritten()
    {
        var entry = AddEntry();
        AddRun(entry, 0, 3, finish: false);

        Assert.NotNull(_cache.FindSegment(entry, 2));
        Assert.Null(_cache.FindSegment(entry, 3));
    }

    [Fact]
    public void CompleteRun_Stopped_DropsTruncatedSegment()
    {
        var entry = AddEntry();
        var run = AddRun(entry, 0, 3);

        Assert.Equal(2, run.End);
        Assert.False(File.Exists(_cache.GetSegmentPath(run, 3)));
        Assert.NotNull(_cache.FindSegment(entry, 2));
        Assert.Null(_cache.FindSegment(entry, 3));
        Assert.Null(entry.LastSegment);
    }

    [Fact]
    public void CompleteRun_ReachedEnd_KeepsLastSegment()
    {
        var entry = AddEntry();
        AddRun(entry, 0, 8, reachedEnd: true);

        Assert.Equal(8, entry.LastSegment);
        Assert.NotNull(_cache.FindSegment(entry, 8));
        Assert.Equal(100, _cache.GetCompletionPercentage(entry));
    }

    [Fact]
    public void CompleteRun_WithoutUsableOutput_RemovesRun()
    {
        var entry = AddEntry();
        var run = AddRun(entry, 4, 4);

        Assert.Empty(entry.Runs);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_cache.GetPlaylistPath(run))));
    }

    [Fact]
    public void Prepare_FillsFromPositionThenGapsBeforeIt()
    {
        var entry = AddEntry();
        AddRun(entry, 2, 4); // covers 2-3
        _cache.Prepare(entry, Device, 2 * entry.SegmentTicks);
        Assert.Equal(4, _cache.GetNextPendingSegment(entry));

        AddRun(entry, 4, 9, reachedEnd: true);
        Assert.Equal(0, _cache.GetNextPendingSegment(entry));

        AddRun(entry, 0, 3); // covers 0-2
        Assert.Null(_cache.GetNextPendingSegment(entry));
    }

    [Fact]
    public void RequestAhead_FollowsClient()
    {
        var entry = AddEntry();
        AddRun(entry, 5, 7); // covers 5-6
        _cache.RequestAhead(entry, 1);
        Assert.Equal(1, _cache.GetNextPendingSegment(entry));

        _cache.RequestAhead(entry, 5);
        Assert.Equal(7, _cache.GetNextPendingSegment(entry));
    }

    [Fact]
    public void IsWatched_OnlyWhilePlaying()
    {
        var entry = AddEntry();
        Assert.False(_cache.IsWatched(entry));

        _cache.TouchSession(Session, Device, entry, 0);
        Assert.True(_cache.IsWatched(entry));

        _cache.EndSession(Session, null, true);
        Assert.False(_cache.IsWatched(entry));
    }

    [Fact]
    public void HasReachedCachedSegments_OnlyOnceOverlapping()
    {
        var entry = AddEntry(20);
        AddRun(entry, 10, 19, reachedEnd: true);
        var run = AddRun(entry, 5, 9, finish: false);
        Assert.False(_cache.HasReachedCachedSegments(run));

        WriteSegments(run, 10, 10);
        Assert.True(_cache.HasReachedCachedSegments(run));
    }

    [Fact]
    public void EndSession_ContinuesFromPositionOnly()
    {
        var entry = AddEntry();
        _cache.TouchSession(Session, Device, entry, 3);
        _cache.EndSession(Session, 4 * entry.SegmentTicks, true);

        Assert.Equal(4, _cache.GetNextPendingSegment(entry));
        Assert.False(_cache.HasSession(Session));
    }

    [Fact]
    public void EndSession_NearlyWatched_DoesNotContinue()
    {
        var entry = AddEntry();
        _cache.TouchSession(Session, Device, entry, 3);
        _cache.RequestAhead(entry, 3);
        _cache.EndSession(Session, 9 * entry.SegmentTicks, true);

        Assert.Null(entry.PendingFrom);
    }

    [Fact]
    public void CancelSession_StreamChanged_DoesNotContinue()
    {
        var entry = AddEntry();
        _cache.TouchSession(Session, Device, entry, 3);
        _cache.RequestAhead(entry, 3);
        _cache.CancelSession(Session);
        Assert.Null(entry.PendingFrom);

        _time.Now += TimeSpan.FromMinutes(5);
        _cache.EndStaleSessions();
        Assert.Null(entry.PendingFrom);
        Assert.False(_cache.HasSession(Session));
    }

    [Fact]
    public void CancelSession_KeepsPreparedWork()
    {
        var entry = AddEntry();
        _cache.Prepare(entry, Device, 0);
        _cache.TouchSession(Session, Device, entry, 3);
        _cache.CancelSession(Session);

        Assert.NotNull(entry.PendingFrom);
    }

    [Fact]
    public void EndStaleSessions_ClientDisappeared_Continues()
    {
        var entry = AddEntry();
        _cache.TouchSession(Session, Device, entry, 3);
        _time.Now += TimeSpan.FromMinutes(1);
        _cache.PingSession(Session);
        _time.Now += TimeSpan.FromMinutes(1);
        _cache.EndStaleSessions();
        Assert.Null(entry.PendingFrom);

        _time.Now += TimeSpan.FromMinutes(1);
        _cache.EndStaleSessions();
        Assert.Equal(3, entry.PendingFrom);
    }

    [Fact]
    public void Failures_StopBackgroundWorkEventually()
    {
        var entry = AddEntry();
        _cache.Prepare(entry, Device, 0);
        for (var i = 0; i < 3; i++)
        {
            Assert.NotNull(_cache.GetNextPendingSegment(entry));
            _cache.ReportFailure(entry);
        }

        Assert.Null(entry.PendingFrom);
    }

    [Fact]
    public void Restart_KeepsSegmentsAndPendingWork()
    {
        var entry = AddEntry();
        AddRun(entry, 0, 2);
        AddRun(entry, 5, 8, finish: false);
        _cache.Prepare(entry, Device, 0);

        var reloaded = CreateCache();
        var loaded = Assert.Single(reloaded.GetEntries());

        Assert.NotNull(reloaded.FindSegment(loaded, 1));
        Assert.NotNull(reloaded.FindSegment(loaded, 7));
        Assert.Null(reloaded.FindSegment(loaded, 8)); // Was being written
        Assert.Equal(2, reloaded.GetNextPendingSegment(loaded));
        Assert.Equal("h264", loaded.Request.VideoCodec);
    }

    [Fact]
    public void Restart_UnreadableManifest_IsDiscarded()
    {
        var entry = AddEntry();
        File.WriteAllText(Path.Combine(_cache.RootPath, entry.Id, "entry.json"), "{");

        Assert.Empty(CreateCache().GetEntries());
        Assert.False(Directory.Exists(Path.Combine(_cache.RootPath, entry.Id)));
    }

    [Fact]
    public void EnforceLimits_DeletesExpiredEntriesNotInUse()
    {
        var unused = AddEntry();
        var watched = AddEntry();
        var running = AddEntry();
        AddRun(running, 0, 3, finish: false);

        _time.Now += TimeSpan.FromDays(6.9);
        Assert.True(_cache.EnforceLimits());
        Assert.Equal(3, _cache.GetEntries().Count);

        _cache.TouchSession(Session, Device, watched, 0);
        _time.Now += TimeSpan.FromDays(0.2);
        _cache.EnforceLimits();

        Assert.Equal([watched, running], _cache.GetEntries());
        Assert.False(Directory.Exists(Path.Combine(_cache.RootPath, unused.Id)));
    }

    [Fact]
    public void EnforceLimits_SizeExceeded_DeletesLeastRecentlyUsedFirst()
    {
        _options.TranscodeCacheMaxSizeGb = 1;
        var entries = new List<CachedTranscode>();
        for (var i = 0; i < 3; i++)
        {
            var entry = AddEntry();
            var run = AddRun(entry, 0, 1);

            // Sparse file, so nothing is really written
            using var file = File.OpenWrite(_cache.GetSegmentPath(run, 0));
            file.SetLength(400L * 1024 * 1024);
            entries.Add(entry);
            _time.Now += TimeSpan.FromMinutes(10);
        }

        _cache.TouchSession(Session, Device, entries[0], 0);
        Assert.True(_cache.EnforceLimits());
        Assert.Equal([entries[0], entries[2]], _cache.GetEntries());

        _options.TranscodeCacheMaxSizeGb = 0;
        Assert.True(_cache.EnforceLimits());
    }

    [Theory]
    [InlineData(10_000_000, 8_000_000)]
    [InlineData(8_000_000, 8_000_000)]
    [InlineData(7_999_999, null)] // The connection may be too slow for it
    [InlineData(20_000_000, null)] // The quality would be noticeably worse
    public void FindReusableVideoBitrate_OnlyWithinRange(int requested, int? expected)
    {
        var entry = AddEntry();
        AddRun(entry, 0, 3);

        Assert.Equal(expected, _cache.FindReusableVideoBitrate(entry.ItemId, "signature", requested));
        Assert.Null(_cache.FindReusableVideoBitrate(entry.ItemId, "other", requested));
    }

    [Fact]
    public async Task Manager_PlaybackStopped_ContinuesCachedJobAndDeletesOther()
    {
        var entry = AddEntry();
        var run = AddRun(entry, 0, 3, finish: false);
        var otherPath = Path.Combine(_directory.FullName, "other.m3u8");
        await File.WriteAllTextAsync(otherPath, string.Empty, TestContext.Current.CancellationToken);

        // A leftover from an earlier server process
        using var manager = CreateManager();
        Assert.False(File.Exists(otherPath));
        Assert.True(File.Exists(_cache.GetSegmentPath(run, 0)));

        await File.WriteAllTextAsync(otherPath, string.Empty, TestContext.Current.CancellationToken);
        using var cached = CreateJob(_cache.GetPlaylistPath(run), run);
        using var other = CreateJob(otherPath, null);
        other.HasExited = true;
        GetJobs(manager).AddRange([cached, other]);
        _cache.TouchSession(Session, Device, entry, 2);

        await manager.OnPlaybackStopped(Device, Session, 2 * entry.SegmentTicks);

        Assert.Same(cached, Assert.Single(GetJobs(manager)));
        Assert.True(cached.IsBackground);
        Assert.False(cached.IsStopRequested);
        Assert.False(manager.HasForegroundVideoEncode());
        Assert.Equal(2, entry.PendingFrom);
        Assert.False(File.Exists(otherPath));

        // Coming back takes over the same job
        manager.AdoptCachedJob(run, "session2", Device);
        Assert.False(cached.IsBackground);
        Assert.Same(cached, manager.GetTranscodingJob("session2"));
        cached.HasExited = true;
    }

    [Fact]
    public async Task Manager_PlaybackStopped_HandsJobOverToOtherViewer()
    {
        var entry = AddEntry();
        var run = AddRun(entry, 0, 3, finish: false);
        using var manager = CreateManager();
        using var job = CreateJob(_cache.GetPlaylistPath(run), run);
        GetJobs(manager).Add(job);
        foreach (var session in new[] { Session, "session2" })
        {
            _cache.TouchSession(session, session + Device, entry, 2);
            _cache.SetSessionRun(session, run);
        }

        await manager.OnPlaybackStopped(Device, Session, null);

        Assert.False(job.IsBackground);
        Assert.Equal("session2", job.PlaySessionId);
        job.HasExited = true;
    }

    private static List<TranscodingJob> GetJobs(TranscodeManager manager)
        => (List<TranscodingJob>)typeof(TranscodeManager)
            .GetField("_activeTranscodingJobs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

    private static TranscodingJob CreateJob(string path, CachedTranscodeRun? run)
        => new(NullLogger<TranscodingJob>.Instance)
        {
            Type = TranscodingJobType.Hls,
            Path = path,
            PlaySessionId = Session,
            DeviceId = Device,
            CachedRun = run,
            IsVideoEncode = true
        };

    private TranscodeCache CreateCache()
        => new(NullLogger<TranscodeCache>.Instance, _configuration, _time);

    private TranscodeManager CreateManager()
    {
        var fixture = new Fixture().Customize(new AutoMoqCustomization());
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.Setup(x => x.GetFilePaths(_directory.FullName, It.IsAny<bool>()))
            .Returns((string path, bool recursive) => Directory.GetFiles(path, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly));
        fileSystem.Setup(x => x.DeleteFile(It.IsAny<string>())).Callback((string path) => File.Delete(path));
        fixture.Inject(fileSystem.Object);
        fixture.Inject(_configuration);
        fixture.Inject<ILoggerFactory>(NullLoggerFactory.Instance);
        fixture.Inject<ITranscodeCache>(_cache);
        return fixture.Create<TranscodeManager>();
    }

    private CachedTranscode AddEntry(int segments = 10)
    {
        var id = Guid.NewGuid();
        return _cache.GetOrAddEntry(id.ToString("N"), () => new CachedTranscode
        {
            ItemId = id,
            Request = new VideoRequestDto { Id = id, VideoCodec = "h264", VideoBitRate = 8_000_000 },
            Signature = "signature",
            SegmentExtension = ".ts",
            SegmentTicks = TimeSpan.FromSeconds(3).Ticks,
            RunTimeTicks = TimeSpan.FromSeconds(3 * segments).Ticks
        });
    }

    private CachedTranscodeRun AddRun(CachedTranscode entry, int first, int last, bool finish = true, bool reachedEnd = false)
    {
        var run = _cache.AddRun(entry, first);
        WriteSegments(run, first, last);
        if (finish)
        {
            _cache.CompleteRun(run, reachedEnd);
        }

        return run;
    }

    private void WriteSegments(CachedTranscodeRun run, int first, int last)
    {
        foreach (var segment in Enumerable.Range(first, last - first + 1))
        {
            File.WriteAllText(_cache.GetSegmentPath(run, segment), "segment");
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
