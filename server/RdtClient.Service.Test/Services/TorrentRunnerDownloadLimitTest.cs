using System.IO.Abstractions.TestingHelpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Test.Services;

public class TorrentRunnerDownloadLimitTest : IAsyncLifetime
{
    private const String QueuedMagnet = "magnet:?xt=urn:btih:queued";

    private readonly String _databasePath = Path.Combine(Path.GetTempPath(), $"rdt-client-limit-{Guid.NewGuid():N}.sqlite");
    private readonly Mock<IDebridClient> _debridClient;
    private readonly RealDebridDebridClient _realDebridClient;
    private readonly TorrentRunnerState _runnerState = new();
    private readonly TestSettings _settings = new();

    private DataContext _context = null!;

    public TorrentRunnerDownloadLimitTest()
    {
        var clientMock = new Mock<RealDebridDebridClient>(Mock.Of<ILogger<RealDebridDebridClient>>(),
                                                          Mock.Of<IHttpClientFactory>(),
                                                          Mock.Of<IDownloadableFileFilter>(),
                                                          _settings);

        _debridClient = clientMock.As<IDebridClient>();
        _debridClient.Setup(m => m.AddTorrentMagnet(QueuedMagnet)).ReturnsAsync("queued-id");
        _realDebridClient = clientMock.Object;
    }

    public async Task InitializeAsync()
    {
        _settings.Current.Provider.ApiKey = "test-api-key";
        _settings.Current.Provider.Provider = Provider.RealDebrid;
        _settings.Current.Provider.MaxParallelDownloads = 1;
        _settings.Current.DownloadClient.DownloadPath = "/downloads";

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            ForeignKeys = true
        }.ToString();

        _context = new(new DbContextOptionsBuilder<DataContext>().UseSqlite(connectionString).Options);
        await _context.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();

        SqliteConnection.ClearAllPools();
        File.Delete(_databasePath);
    }

    [Fact]
    public async Task Tick_AfterDeletingDownloadingTorrentFromProviderOnly_SendsNextTorrent()
    {
        var downloading = await SeedDownloadingAsync();
        await SeedQueuedAsync();
        var (torrents, torrentRunner) = CreateServices();

        await torrents.Delete(downloading.TorrentId, false, true, false);
        _context.ChangeTracker.Clear();
        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(QueuedMagnet), Times.Once);
    }

    [Fact]
    public async Task Tick_WhenProviderDeleteFails_TorrentStillCounts()
    {
        var downloading = await SeedDownloadingAsync();
        await SeedQueuedAsync();
        var (torrents, torrentRunner) = CreateServices();
        _debridClient.Setup(m => m.Delete(It.IsAny<Torrent>())).ThrowsAsync(new Exception("Provider unavailable"));

        await torrents.Delete(downloading.TorrentId, false, true, false);
        _context.ChangeTracker.Clear();
        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(It.IsAny<String>()), Times.Never);
    }

    [Fact]
    public async Task Tick_FailedTorrentAlreadyDeletedFromProvider_DoesNotCount()
    {
        // The state TorBox slot rotation leaves a failed torrent in after deleting it to free its slot.
        await SeedDownloadingAsync(rdStatusRaw: "deleted", error: "Torrent lifetime of 60 minutes reached");
        await SeedQueuedAsync();
        var (_, torrentRunner) = CreateServices();

        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(QueuedMagnet), Times.Once);
    }

    [Fact]
    public async Task Tick_FailedTorrentStillOnProvider_Counts()
    {
        await SeedDownloadingAsync(error: "Torrent lifetime of 60 minutes reached");
        await SeedQueuedAsync();
        var (_, torrentRunner) = CreateServices();

        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(It.IsAny<String>()), Times.Never);
    }

    [Fact]
    public async Task UpdateRdData_ListStillShowsDeletedTorrent_DoesNotCountAgain()
    {
        var downloading = await SeedDownloadingAsync();
        await SeedQueuedAsync();
        var (torrents, torrentRunner) = CreateServices();
        _debridClient.Setup(m => m.GetDownloads()).ReturnsAsync([new() { Id = "downloading-id", Filename = "x", Status = "downloading" }]);
        _debridClient.Setup(m => m.UpdateData(It.IsAny<Torrent>(), It.IsAny<DebridClientTorrent?>()))
                     .Callback<Torrent, DebridClientTorrent?>((t, d) => { if (d != null) { t.RdStatusRaw = d.Status; t.RdStatus = TorrentStatus.Downloading; } })
                     .ReturnsAsync((Torrent t, DebridClientTorrent? d) => t);

        await torrents.Delete(downloading.TorrentId, false, true, false);
        _context.ChangeTracker.Clear();
        await torrents.UpdateRdData(); // the list still shows it
        _context.ChangeTracker.Clear();
        _debridClient.Setup(m => m.GetDownloads()).ReturnsAsync([]);
        await torrents.UpdateRdData(); // the list no longer shows it
        _context.ChangeTracker.Clear();
        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(QueuedMagnet), Times.Once);
    }

    [Fact]
    public async Task Delete_WhileProviderSyncIsRunning_DoesNotCountAgain()
    {
        var downloading = await SeedDownloadingAsync();
        await SeedQueuedAsync();
        var (torrents, torrentRunner) = CreateServices();
        ProviderReportsProgress();

        await using var deleteContext = new DataContext(new DbContextOptionsBuilder<DataContext>().UseSqlite($"Data Source={_databasePath}").Options);
        var (deletingTorrents, _) = CreateServices(deleteContext);
        var delete = Task.CompletedTask;

        _debridClient.Setup(m => m.GetDownloads())
                     .Returns(async () =>
                     {
                         delete = deletingTorrents.Delete(downloading.TorrentId, false, true, false);
                         await Task.WhenAny(delete, Task.Delay(500));

                         return [new() { Id = "downloading-id", Filename = "x", Status = "downloading" }];
                     });

        await torrents.UpdateRdData();
        await delete;
        _context.ChangeTracker.Clear();
        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(QueuedMagnet), Times.Once);
    }

    [Fact]
    public async Task GetByHash_ProviderStillShowsDeletedTorrent_DoesNotCountAgain()
    {
        var downloading = await SeedDownloadingAsync();
        await SeedQueuedAsync();
        var (torrents, torrentRunner) = CreateServices();
        ProviderReportsProgress();

        await torrents.Delete(downloading.TorrentId, false, true, false);
        _context.ChangeTracker.Clear();
        await torrents.GetByHash(downloading.Hash);
        _context.ChangeTracker.Clear();
        await torrentRunner.Tick();

        _debridClient.Verify(m => m.AddTorrentMagnet(QueuedMagnet), Times.Once);
    }

    private void ProviderReportsProgress()
    {
        _debridClient.Setup(m => m.UpdateData(It.IsAny<Torrent>(), It.IsAny<DebridClientTorrent?>()))
                     .Callback<Torrent, DebridClientTorrent?>((t, _) =>
                     {
                         t.RdStatusRaw = "downloading";
                         t.RdStatus = TorrentStatus.Downloading;
                         t.RdProgress = (t.RdProgress ?? 0) + 1;
                     })
                     .ReturnsAsync((Torrent t, DebridClientTorrent? _) => t);
    }

    private async Task<Torrent> SeedDownloadingAsync(String rdStatusRaw = "downloading", String? error = null)
    {
        return await SeedAsync(new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = "downloading",
            Added = DateTimeOffset.UtcNow.AddHours(-1),
            Type = DownloadType.Torrent,
            RdId = "downloading-id",
            RdAdded = DateTimeOffset.UtcNow.AddHours(-1),
            RdStatus = TorrentStatus.Downloading,
            RdStatusRaw = rdStatusRaw,
            Completed = error == null ? null : DateTimeOffset.UtcNow,
            Error = error
        });
    }

    private async Task SeedQueuedAsync()
    {
        await SeedAsync(new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = "queued",
            Added = DateTimeOffset.UtcNow,
            Type = DownloadType.Torrent,
            RdStatus = TorrentStatus.Queued,
            Payload = new()
            {
                Content = QueuedMagnet
            }
        });
    }

    private async Task<Torrent> SeedAsync(Torrent torrent)
    {
        _context.Torrents.Add(torrent);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        return torrent;
    }

    private (Torrents, TorrentRunner) CreateServices(DataContext? context = null)
    {
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(),
                                    new TorrentData(context ?? _context),
                                    Mock.Of<IDownloads>(),
                                    null!,
                                    new MockFileSystem(),
                                    null!,
                                    null!,
                                    null!,
                                    _realDebridClient,
                                    null!,
                                    null!,
                                    null!,
                                    _settings,
                                    _runnerState);

        var torrentRunner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(),
                                              torrents,
                                              new(null!),
                                              new(null!, torrents, new PremiumizeProgressTracker()),
                                              Mock.Of<IHttpClientFactory>(),
                                              new RateLimitCoordinator(),
                                              _settings,
                                              _runnerState);

        return (torrents, torrentRunner);
    }
}
