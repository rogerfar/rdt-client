using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Regression;

public class LocalPathPlanDataTests : IAsyncLifetime
{
    private const String PreviousMigration = "20260528163000_MoveSourcePayloadToPayloadTable";
    private const String LocalPathMigration = "20261128120000_Torrents_Add_LocalPathPlan";
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=True");

    public Task InitializeAsync() => _connection.OpenAsync();

    public Task DisposeAsync() => _connection.DisposeAsync().AsTask();

    [Fact]
    public async Task Migrate_ExistingTorrentRetainsState_AndUsesLegacyLocalPaths()
    {
        var torrentId = Guid.NewGuid();
        var downloadId = Guid.NewGuid();
        var added = new DateTimeOffset(2026, 11, 21, 14, 43, 53, TimeSpan.FromHours(2));
        var completed = added.AddMinutes(10);
        const String name = "www.UIndex.org    -    Existing.Episode";
        const String providerFiles = "[{\"Path\":\"Existing.Episode.mkv\",\"Bytes\":12345,\"Selected\":true}]";
        const String payload = "magnet:?xt=urn:btih:legacy-layout-hash";
        const String restrictedLink = "https://example.invalid/restricted/existing";

        await using (var migrationContext = CreateContext())
        {
            var migrator = migrationContext.GetService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigration);

            var oldColumns = await GetTorrentColumns(migrationContext);
            Assert.DoesNotContain("LocalPathOptions", oldColumns);
            Assert.DoesNotContain("LocalPathPlan", oldColumns);

            // Insert through the previous schema: the current EF model already includes the new columns.
            await migrationContext.Database.ExecuteSqlAsync($"""
                                                                        INSERT INTO Torrents (
                                                                            TorrentId, Hash, Category, DownloadAction, FinishedAction, FinishedActionDelay,
                                                                            HostDownloadAction, DownloadMinSize, DownloadClient, Added, Completed, Type, IsFile,
                                                                            RetryCount, DownloadRetryAttempts, TorrentRetryAttempts, DeleteOnError, Lifetime,
                                                                            RdName, ClientKind, RdStatus, RdFiles, Error
                                                                        ) VALUES (
                                                                            {torrentId}, {"legacy-layout-hash"}, {"tv-sonarr"}, {(Int32)TorrentDownloadAction.DownloadAll},
                                                                            {(Int32)TorrentFinishedAction.None}, 0, {(Int32)TorrentHostDownloadAction.DownloadAll},
                                                                            0, {(Int32)DownloadClient.Aria2c}, {added}, {completed}, {(Int32)DownloadType.Torrent},
                                                                            0, 2, 3, 4, 0, 0, {name}, {(Int32)Provider.AllDebrid}, {(Int32)TorrentStatus.Finished},
                                                                            {providerFiles}, {"original error"}
                                                                        );
                                                                        """);

            await migrationContext.Database.ExecuteSqlAsync($"""
                                                                        INSERT INTO TorrentPayloads (TorrentId, Content) VALUES ({torrentId}, {payload});
                                                                        """);

            await migrationContext.Database.ExecuteSqlAsync($"""
                                                                        INSERT INTO Downloads (DownloadId, TorrentId, Path, Added, Completed, RetryCount, FileName)
                                                                        VALUES ({downloadId}, {torrentId}, {restrictedLink}, {added}, {completed}, 1, {"Existing.Episode.mkv"});
                                                                        """);

            await migrator.MigrateAsync(LocalPathMigration);
            Assert.Contains(LocalPathMigration, await migrationContext.Database.GetAppliedMigrationsAsync());

            // The current model may include later additive download metadata columns.
            await migrator.MigrateAsync();
        }

        await using var readContext = CreateContext();
        var torrent = await new TorrentData(readContext).GetById(torrentId);
        Assert.NotNull(torrent);
        Assert.Equal(0, torrent.LocalPathOptions);
        Assert.Null(torrent.LocalPathPlan);
        Assert.Null(LocalPathHelper.GetPlan(torrent));
        Assert.Equal("legacy-layout-hash", torrent.Hash);
        Assert.Equal("tv-sonarr", torrent.Category);
        Assert.Equal(DownloadClient.Aria2c, torrent.DownloadClient);
        Assert.Equal(Provider.AllDebrid, torrent.ClientKind);
        Assert.Equal(TorrentStatus.Finished, torrent.RdStatus);
        Assert.Equal(name, torrent.RdName);
        Assert.Equal(providerFiles, torrent.RdFiles);
        Assert.Equal(added, torrent.Added);
        Assert.Equal(completed, torrent.Completed);
        Assert.Equal(2, torrent.RetryCount);
        Assert.Equal(3, torrent.DownloadRetryAttempts);
        Assert.Equal(4, torrent.TorrentRetryAttempts);
        Assert.Equal("original error", torrent.Error);
        Assert.Equal(payload, torrent.Payload?.Content);

        var download = Assert.Single(torrent.Downloads);
        Assert.Equal(downloadId, download.DownloadId);
        Assert.Equal(restrictedLink, download.Path);
        Assert.Equal("Existing.Episode.mkv", download.FileName);
        Assert.Equal(completed, download.Completed);
        Assert.Equal(1, download.RetryCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAndUpdatePlan_RoundTripsOptionsAndCompleteJson_AcrossContexts(Boolean flat)
    {
        var plan = CreatePlan(Guid.NewGuid(), flat);
        var serializedPlan = LocalPathHelper.SerializePlan(plan);
        var options = LocalPathHelper.StripIndexerPrefix | (flat ? LocalPathHelper.FlattenSingleFile : 0);
        Guid torrentId;

        await using (var writeContext = CreateContext())
        {
            await writeContext.Database.MigrateAsync();
            var torrentData = new TorrentData(writeContext);

            var torrent = await torrentData.Add("provider-id",
                                                "layout-hash",
                                                "magnet:?xt=urn:btih:layout-hash",
                                                false,
                                                DownloadType.Torrent,
                                                DownloadClient.Aria2c,
                                                new()
                                                {
                                                    Category = "tv-sonarr",
                                                    RdName = "www.UIndex.org - Original Provider Name",
                                                    LocalPathOptions = options
                                                });

            torrentId = torrent.TorrentId;
            await torrentData.UpdateLocalPathPlan(torrentId, serializedPlan);
        }

        await using var readContext = CreateContext();
        var torrentDataReader = new TorrentData(readContext);
        var reloaded = await torrentDataReader.GetById(torrentId);
        Assert.NotNull(reloaded);
        Assert.Equal(options, reloaded.LocalPathOptions);
        Assert.Equal(serializedPlan, reloaded.LocalPathPlan);
        Assert.Equal("www.UIndex.org - Original Provider Name", reloaded.RdName);
        Assert.Equal("tv-sonarr", reloaded.Category);

        var reloadedPlan = LocalPathHelper.GetPlan(reloaded);
        Assert.NotNull(reloadedPlan);
        Assert.Equal(plan.Version, reloadedPlan.Version);
        Assert.Equal(plan.Client, reloadedPlan.Client);
        Assert.Equal(plan.DownloadRoot, reloadedPlan.DownloadRoot);
        Assert.Equal(plan.MappedRoot, reloadedPlan.MappedRoot);
        Assert.Equal(plan.Aria2Root, reloadedPlan.Aria2Root);
        Assert.Equal(plan.Directory, reloadedPlan.Directory);
        Assert.Equal(plan.Files.Count, reloadedPlan.Files.Count);

        foreach (var (downloadId, file) in plan.Files)
        {
            Assert.True(reloadedPlan.Files.TryGetValue(downloadId, out var reloadedFile));
            Assert.Equal(file.RelativePath, reloadedFile.RelativePath);
            Assert.Equal(file.OriginalFileName, reloadedFile.OriginalFileName);
        }

        var listed = Assert.Single(await torrentDataReader.Get());
        Assert.Equal(options, listed.LocalPathOptions);
        Assert.Equal(serializedPlan, listed.LocalPathPlan);
    }

    [Fact]
    public async Task ResetDownload_PreservesTorrentPlanAndFileAssignment()
    {
        var torrentId = Guid.NewGuid();
        var downloadId = Guid.NewGuid();
        var plan = CreatePlan(downloadId, true);
        var serializedPlan = LocalPathHelper.SerializePlan(plan);
        var added = new DateTimeOffset(2026, 11, 21, 14, 43, 53, TimeSpan.FromHours(2));
        var queued = added.AddDays(1);
        const String restrictedLink = "https://example.invalid/restricted/retry";

        await using (var writeContext = CreateContext())
        {
            await writeContext.Database.MigrateAsync();

            writeContext.Torrents.Add(new()
            {
                TorrentId = torrentId,
                Hash = "retry-layout-hash",
                Added = added,
                Type = DownloadType.Torrent,
                DownloadClient = DownloadClient.Aria2c,
                LocalPathOptions = LocalPathHelper.FlattenSingleFile | LocalPathHelper.StripIndexerPrefix,
                LocalPathPlan = serializedPlan,
                Downloads =
                [
                    new()
                    {
                        DownloadId = downloadId,
                        TorrentId = torrentId,
                        Path = restrictedLink,
                        FileName = plan.Files[downloadId].OriginalFileName,
                        Link = "https://example.invalid/expired-direct-link",
                        Added = added,
                        DownloadQueued = added,
                        DownloadStarted = added.AddSeconds(1),
                        DownloadFinished = added.AddMinutes(1),
                        Completed = added.AddMinutes(2),
                        RetryCount = 3,
                        Error = "Download aborted"
                    }
                ]
            });

            await writeContext.SaveChangesAsync();
        }

        await using (var resetContext = CreateContext())
        {
            await new DownloadData(resetContext).Reset(downloadId, queued);
        }

        await using var readContext = CreateContext();
        var download = await new DownloadData(readContext).GetById(downloadId);
        Assert.NotNull(download);
        Assert.Equal(downloadId, download.DownloadId);
        Assert.Equal(restrictedLink, download.Path);
        Assert.Equal(plan.Files[downloadId].OriginalFileName, download.FileName);
        Assert.Equal(queued, download.DownloadQueued);
        Assert.Equal(0, download.RetryCount);
        Assert.Null(download.Link);
        Assert.Null(download.DownloadStarted);
        Assert.Null(download.DownloadFinished);
        Assert.Null(download.Completed);
        Assert.Null(download.Error);
        Assert.NotNull(download.Torrent);
        Assert.Equal(LocalPathHelper.FlattenSingleFile | LocalPathHelper.StripIndexerPrefix, download.Torrent.LocalPathOptions);
        Assert.Equal(serializedPlan, download.Torrent.LocalPathPlan);
        var reloadedPlan = LocalPathHelper.GetPlan(download.Torrent);
        Assert.NotNull(reloadedPlan);
        Assert.Equal(plan.Files[downloadId].RelativePath, reloadedPlan.Files[downloadId].RelativePath);
        Assert.Equal(plan.DownloadRoot, reloadedPlan.DownloadRoot);
    }

    [Fact]
    public void MigrationSnapshot_MatchesCurrentDataModel()
    {
        using var context = CreateContext();
        Assert.False(context.Database.HasPendingModelChanges());
    }

    private DataContext CreateContext() => new(new DbContextOptionsBuilder<DataContext>().UseSqlite(_connection).Options);

    private static async Task<IList<String>> GetTorrentColumns(DataContext context)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA table_info('Torrents');";
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<String>();

        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static LocalPathPlan CreatePlan(Guid downloadId, Boolean flat)
    {
        var plan = new LocalPathPlan
        {
            Version = 1,
            Client = DownloadClient.Aria2c,
            DownloadRoot = @"M:\RDT-Downloads\tv-sonarr",
            MappedRoot = @"Z:\Mapped Downloads\tv-sonarr",
            Aria2Root = "/aria2/tv-sonarr",
            Directory = flat ? null : "Season.03",
            Files = new()
            {
                [downloadId] = new()
                {
                    RelativePath = flat ? "Επεισόδιο.S03E01.mkv" : "Season.03/Επεισόδιο.S03E01.mkv",
                    OriginalFileName = "www.UIndex.org - Επεισόδιο.S03E01.mkv"
                }
            }
        };

        if (!flat)
        {
            plan.Files.Add(Guid.NewGuid(),
                           new()
                           {
                               RelativePath = "Season.03/Subtitles/Επεισόδιο.S03E01.el.srt",
                               OriginalFileName = "Επεισόδιο.S03E01.el.srt"
                           });
        }

        return plan;
    }
}
