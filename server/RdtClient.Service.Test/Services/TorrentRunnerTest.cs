using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class TorrentRunnerTest
{
    [Fact]
    public async Task Tick_ShouldNotRequeueCompletedErrorTorrent()
    {
        var testSettings = new TestSettings();
        var runnerState = new TorrentRunnerState();

        testSettings.Current.Provider.ApiKey = "test-api-key";
        testSettings.Current.Provider.Provider = Provider.RealDebrid;
        testSettings.Current.Provider.MaxParallelDownloads = 1;
        testSettings.Current.DownloadClient.DownloadPath = "/downloads";

        var erroredTorrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "hash-1",
            RdName = "Torrent 1",
            Payload = new()
            {
                Content = "magnet:?xt=urn:btih:hash-1"
            },
            Type = DownloadType.Torrent,
            RdStatus = TorrentStatus.Queued,
            DeleteOnError = 10,
            Error = "Could not add to provider: Infringing file",
            Completed = DateTimeOffset.UtcNow.AddMinutes(-5),
            Downloads = new List<Download>()
        };

        var torrentDataMock = new Mock<ITorrentData>(MockBehavior.Strict);

        torrentDataMock.Setup(m => m.Get())
                       .ReturnsAsync(new List<Torrent>
                       {
                           erroredTorrent
                       });

        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(),
                                    torrentDataMock.Object,
                                    Mock.Of<IDownloads>(),
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    testSettings,
                                    runnerState);

        var torrentRunner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(),
                                              torrents,
                                              new(null!),
                                              new(null!, torrents, new PremiumizeProgressTracker()),
                                              Mock.Of<IHttpClientFactory>(),
                                              new RateLimitCoordinator(),
                                              testSettings,
                                              runnerState);

        await torrentRunner.Tick();

        torrentDataMock.Verify(m => m.UpdateComplete(It.IsAny<Guid>(),
                                                     It.IsAny<String?>(),
                                                     It.IsAny<DateTimeOffset?>(),
                                                     It.IsAny<Boolean>()),
                               Times.Never);
    }

    [Fact]
    public async Task Tick_WhenNothingIsDownloadedToHost_ShouldRunTorrentCompleteCommand()
    {
        var testSettings = new TestSettings();
        var runnerState = new TorrentRunnerState();
        var mocks = new Mocks();

        testSettings.Current.Provider.ApiKey = "test-api-key";
        testSettings.Current.Provider.Provider = Provider.TorBox;
        testSettings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "downloads");
        testSettings.Current.General.RunOnTorrentCompleteFileName = "/bin/echo";
        testSettings.Current.General.RunOnTorrentCompleteArguments = "%N %L %F %R %D %C %Z %I";

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "hash-1",
            Category = "movies",
            RdName = "Torrent 1",
            RdSize = 100,
            Type = DownloadType.Torrent,
            RdStatus = TorrentStatus.Finished,
            HostDownloadAction = TorrentHostDownloadAction.DownloadNone,
            FilesSelected = DateTimeOffset.UtcNow,
            Downloads = new List<Download>()
        };

        mocks.TorrentDataMock.Setup(m => m.Get()).ReturnsAsync(new List<Torrent> { torrent });
        mocks.TorrentDataMock.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);
        mocks.DownloadsMock.Setup(m => m.GetForTorrent(torrent.TorrentId)).ReturnsAsync(new List<Download>());
        mocks.ProcessMock.Setup(p => p.WaitForExit(It.IsAny<Int32>())).Returns(true);

        var torrents = new Torrents(mocks.TorrentsLoggerMock.Object,
                                    mocks.TorrentDataMock.Object,
                                    mocks.DownloadsMock.Object,
                                    mocks.ProcessFactoryMock.Object,
                                    new MockFileSystem(),
                                    mocks.EnricherMock.Object,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    null!,
                                    testSettings,
                                    runnerState);

        var torrentRunner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(),
                                              torrents,
                                              new(null!),
                                              new(null!, torrents, new PremiumizeProgressTracker()),
                                              Mock.Of<IHttpClientFactory>(),
                                              new RateLimitCoordinator(),
                                              testSettings,
                                              runnerState);

        await torrentRunner.Tick();

        var downloadPath = Path.Combine(testSettings.Current.DownloadClient.DownloadPath, "movies");
        var torrentPath = Path.Combine(downloadPath, "Torrent 1");

        mocks.TorrentDataMock.Verify(m => m.UpdateComplete(torrent.TorrentId, null, It.IsAny<DateTimeOffset?>(), true), Times.Once);
        mocks.ProcessMock.Verify(p => p.Start(), Times.Once);

        Assert.Equal($"\"Torrent 1\" \"movies\" \"{torrentPath}\" \"{downloadPath}\" \"{torrentPath}\" 0 100 hash-1",
                     mocks.ProcessMock.Object.StartInfo.Arguments);
    }

    [Fact]
    public void GetLifetimeElapsed_NonTorBox_IsSinceAdded()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-5), RdAdded = now.AddHours(-3), RdStatusRaw = "queued", Type = DownloadType.Torrent };

        Assert.Equal(TimeSpan.FromHours(5), TorrentRunner.GetLifetimeElapsed(torrent, Provider.RealDebrid, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxQueued_HasNotStarted()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-5), RdAdded = now.AddHours(-5), RdStatusRaw = "queued", Type = DownloadType.Torrent };

        Assert.Equal(TimeSpan.Zero, TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxStartedAfterQueueing_IsSinceProviderCreated()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-5), RdAdded = now.AddMinutes(-10), RdStatusRaw = "downloading", Type = DownloadType.Torrent };

        Assert.Equal(TimeSpan.FromMinutes(10), TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxProviderCreatedBeforeAdded_IsSinceAdded()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-1), RdAdded = now.AddDays(-3), RdStatusRaw = "downloading", Type = DownloadType.Torrent };

        Assert.Equal(TimeSpan.FromHours(1), TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxRotated_AddsEarlierSlotTime()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-9), RdAdded = now.AddMinutes(-15), RdStatusRaw = "downloading", Type = DownloadType.Torrent, SlotSeconds = 1800 };

        Assert.Equal(TimeSpan.FromMinutes(45), TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxRotatedAndQueued_IsEarlierSlotTime()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-9), RdAdded = now.AddMinutes(-15), RdStatusRaw = "queued", Type = DownloadType.Torrent, SlotSeconds = 1800 };

        Assert.Equal(TimeSpan.FromMinutes(30), TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }

    [Fact]
    public void GetLifetimeElapsed_TorBoxUsenet_IsSinceAdded()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { Added = now.AddHours(-5), RdAdded = now.AddHours(-3), RdStatusRaw = "queued", Type = DownloadType.Nzb };

        Assert.Equal(TimeSpan.FromHours(5), TorrentRunner.GetLifetimeElapsed(torrent, Provider.TorBox, now));
    }
}
