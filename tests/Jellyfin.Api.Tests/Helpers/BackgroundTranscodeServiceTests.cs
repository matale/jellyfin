using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using Jellyfin.Api.Helpers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers;

public class BackgroundTranscodeServiceTests
{
    [Fact]
    public async Task ExecuteAsync_ServerIsStarting_WaitsForStartup()
    {
        var isStarted = false;
        var hasPolled = new TaskCompletionSource();
        var hasUpdated = new TaskCompletionSource();
        var fixture = new Fixture().Customize(new AutoMoqCustomization());
        var host = fixture.Freeze<Mock<IServerApplicationHost>>();
        host.SetupGet(x => x.CoreStartupHasCompleted)
            .Returns(() => Volatile.Read(ref isStarted))
            .Callback(() => hasPolled.TrySetResult());
        var cache = fixture.Freeze<Mock<ITranscodeCache>>();
        cache.Setup(x => x.EndStaleSessions()).Callback(() => hasUpdated.TrySetResult());
        using var service = fixture.Create<BackgroundTranscodeService>();
        var timeout = TimeSpan.FromSeconds(30);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await hasPolled.Task.WaitAsync(timeout, TestContext.Current.CancellationToken);
        cache.Verify(x => x.GetEntries(), Times.Never);
        Assert.False(hasUpdated.Task.IsCompleted);

        Volatile.Write(ref isStarted, true);
        await hasUpdated.Task.WaitAsync(timeout, TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Update_OtherVideoIsWatched_ReplacesBackgroundJob()
    {
        var watched = new CachedTranscode { Id = "watched", PendingFrom = 0, PendingSinceUtc = DateTime.UnixEpoch.AddDays(1) };
        var other = new CachedTranscode { Id = "other", PendingFrom = 0, PendingSinceUtc = DateTime.UnixEpoch };
        var job = new TranscodingJob(NullLogger<TranscodingJob>.Instance)
        {
            IsBackground = true,
            CachedRun = new CachedTranscodeRun { Entry = other }
        };
        var (service, cache, manager) = CreateService([watched, other], [job]);
        using (service)
        {
            var stopped = new List<TranscodingJob>();
            manager.Setup(x => x.StopCachedJobs(It.IsAny<Func<TranscodingJob, bool>>()))
                .Callback((Func<TranscodingJob, bool> predicate) =>
                {
                    if (predicate(job))
                    {
                        stopped.Add(job);
                    }
                })
                .Returns(Task.CompletedTask);
            cache.Setup(x => x.HasUnfinishedRun(other)).Returns(true);

            await service.Update(TestContext.Current.CancellationToken);
            Assert.Empty(stopped);

            cache.Setup(x => x.IsWatched(watched)).Returns(true);
            await service.Update(TestContext.Current.CancellationToken);
            Assert.Equal([job], stopped);
        }
    }

    [Fact]
    public async Task Update_FfmpegIsStillStopping_DoesNotStartAgain()
    {
        var entry = new CachedTranscode { Id = "entry", PendingFrom = 0 };
        var (service, cache, _) = CreateService([entry], []);
        using (service)
        {
            cache.Setup(x => x.HasUnfinishedRun(entry)).Returns(true);
            await service.Update(TestContext.Current.CancellationToken);
            cache.Verify(x => x.GetNextPendingSegment(entry), Times.Never);

            cache.Setup(x => x.HasUnfinishedRun(entry)).Returns(false);
            cache.Setup(x => x.GetNextPendingSegment(entry)).Returns((int?)null);
            await service.Update(TestContext.Current.CancellationToken);
            cache.Verify(x => x.ClearPending(entry), Times.Once);
        }
    }

    private static (BackgroundTranscodeService Service, Mock<ITranscodeCache> Cache, Mock<ITranscodeManager> Manager) CreateService(
        CachedTranscode[] entries,
        TranscodingJob[] jobs)
    {
        var fixture = new Fixture().Customize(new AutoMoqCustomization());
        var cache = fixture.Freeze<Mock<ITranscodeCache>>();
        cache.SetupGet(x => x.IsEnabled).Returns(true);
        cache.SetupGet(x => x.RootPath).Returns(System.IO.Path.GetTempPath());
        cache.Setup(x => x.EnforceLimits()).Returns(true);
        cache.Setup(x => x.GetEntries()).Returns(entries);
        cache.Setup(x => x.GetNextPendingSegment(It.IsAny<CachedTranscode>())).Returns(0);
        var manager = fixture.Freeze<Mock<ITranscodeManager>>();
        manager.Setup(x => x.GetCachedJobs()).Returns(jobs);
        return (fixture.Create<BackgroundTranscodeService>(), cache, manager);
    }
}
