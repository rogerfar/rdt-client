using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using AllDebridNET;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using ProviderFile = AllDebridNET.File;
using Download = RdtClient.Data.Models.Data.Download;
using DownloadClient = RdtClient.Data.Enums.DownloadClient;

namespace RdtClient.Service.Test.Regression;

public class ProviderPathPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkRefresh_InfersSourceIdentityOnlyForAnExistingManagedPlan(Boolean managed)
    {
        var settings = new TestSettings();
        settings.Current.Provider.Provider = Provider.AllDebrid;

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            RdId = "1",
            RdName = "Pack",
            RdFiles = JsonSerializer.Serialize(new[]
            {
                new DebridClientFile
                {
                    Path = "Disc/video.mkv",
                    Bytes = 100,
                    Selected = true
                }
            })
        };

        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            TorrentId = torrent.TorrentId,
            Torrent = torrent,
            FileName = "video.mkv",
            Path = "https://example.invalid/old",
            RetryCount = 1
        };

        if (managed)
        {
            torrent.LocalPathPlan = LocalPathHelper.SerializePlan(new()
            {
                Version = 1,
                Client = DownloadClient.Aria2c,
                Directory = "Pack",
                DownloadRoot = @"C:\Downloads",
                MappedRoot = @"C:\Downloads",
                Aria2Root = @"C:\Downloads",
                Files = new()
                {
                    [download.DownloadId] = new()
                    {
                        OriginalFileName = "video.mkv",
                        RelativePath = "Pack/video.mkv"
                    }
                }
            });
        }

        var client = new Mock<IAllDebridNETClient>();
        var factory = new Mock<IAllDebridNetClientFactory>();
        factory.Setup(item => item.GetClient()).Returns(client.Object);
        var filter = new Mock<IDownloadableFileFilter>();
        filter.Setup(item => item.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(true);

        client.Setup(item => item.Magnet.FilesAsync(1, It.IsAny<CancellationToken>()))
              .ReturnsAsync(new List<ProviderFile>
              {
                  new()
                  {
                      FolderOrFileName = "video.mkv",
                      Size = 100,
                      DownloadLink = "https://example.invalid/replacement"
                  }
              });

        // Stop at the next external boundary so the test observes the service's refresh
        // decision without issuing an actual unrestricted-download request.
        client.SetupGet(item => item.Links).Throws(new InvalidOperationException("Reached unrestrict boundary"));
        var adapter = new AllDebridDebridClient(Mock.Of<ILogger<AllDebridDebridClient>>(), factory.Object, filter.Object);
        var downloads = new Mock<IDownloads>();
        downloads.Setup(item => item.GetById(download.DownloadId)).ReturnsAsync(download);

        var service = new Torrents(Mock.Of<ILogger<Torrents>>(),
                                   null!,
                                   downloads.Object,
                                   null!,
                                   new MockFileSystem(),
                                   null!,
                                   adapter,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   settings,
                                   new TorrentRunnerState());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UnrestrictLink(download.DownloadId));

        Assert.Equal("Reached unrestrict boundary", exception.Message);
        Assert.Equal(managed ? "Disc/video.mkv" : null, download.ProviderPath);
        downloads.Verify(item => item.UpdatePath(download.DownloadId, "https://example.invalid/replacement"), managed ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task Upgrade_AddsNullableIdentity_AndKeepsExistingDownloadAndFrozenPlan()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<DataContext>().UseSqlite(connection).Options;
        var torrentId = Guid.NewGuid();
        var downloadId = Guid.NewGuid();
        var added = DateTimeOffset.UtcNow;

        var plan = LocalPathHelper.SerializePlan(new()
        {
            Version = 1,
            Client = DownloadClient.Aria2c,
            Directory = "OldPack",
            DownloadRoot = @"C:\Downloads",
            MappedRoot = @"C:\Downloads",
            Aria2Root = @"C:\Downloads",
            Files = new()
            {
                [downloadId] = new()
                {
                    RelativePath = "OldPack/video.mkv",
                    OriginalFileName = "video.mkv"
                }
            }
        });

        await using (var context = new DataContext(options))
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261128120000_Torrents_Add_LocalPathPlan");

            await context.Database.ExecuteSqlAsync($"""
                                                               INSERT INTO Torrents (
                                                                   TorrentId, Hash, DownloadAction, FinishedAction, FinishedActionDelay,
                                                                   HostDownloadAction, DownloadMinSize, DownloadClient, Added, Type, IsFile,
                                                                   RetryCount, DownloadRetryAttempts, TorrentRetryAttempts, DeleteOnError, Lifetime,
                                                                   RdName, RdStatus, LocalPathOptions, LocalPathPlan
                                                               ) VALUES (
                                                                   {torrentId}, {"old-identity"}, 0, 0, 0, 0, 0, {(Int32)DownloadClient.Aria2c}, {added},
                                                                   {(Int32)DownloadType.Torrent}, 0, 0, 0, 0, 0, 0, {"OldPack"}, 0, 2, {plan}
                                                               );
                                                               """);

            await context.Database.ExecuteSqlAsync($"""
                                                               INSERT INTO Downloads (DownloadId, TorrentId, Path, Added, RetryCount, FileName)
                                                               VALUES ({downloadId}, {torrentId}, {"https://example.invalid/old"}, {added}, 0, {"video.mkv"});
                                                               """);

            await migrator.MigrateAsync();
        }

        await using var read = new DataContext(options);
        var loaded = await new DownloadData(read).GetById(downloadId);
        Assert.NotNull(loaded);
        Assert.Null(loaded.ProviderPath);
        Assert.Equal("video.mkv", loaded.FileName);
        Assert.Equal("https://example.invalid/old", loaded.Path);
        Assert.Equal(plan, loaded.Torrent!.LocalPathPlan);
        Assert.Equal("OldPack/video.mkv", LocalPathHelper.GetPlan(loaded.Torrent)!.Files[downloadId].RelativePath);
        Assert.False(read.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task AllDebridTree_DuplicateNames_RoundTripsIdentity_ThroughPlanApiRetryAndCleanup()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<DataContext>().UseSqlite(connection).Options;
        var settings = new TestSettings();
        settings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "rdt-identities", Guid.NewGuid().ToString("N"));
        settings.Current.DownloadClient.MappedPath = "";
        settings.Current.DownloadClient.Aria2cDownloadPath = "/aria2/downloads";

        var inventory = new[]
        {
            new DebridClientFile
            {
                Path = "Disc1/video.mkv",
                Bytes = 100,
                Selected = true,
                DownloadLink = "https://example.invalid/one"
            },
            new DebridClientFile
            {
                Path = "Disc2/video.mkv",
                Bytes = 200,
                Selected = true,
                DownloadLink = "https://example.invalid/two"
            }
        };

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "identity-roundtrip",
            RdId = "1",
            RdName = "Pack",
            Type = DownloadType.Torrent,
            DownloadClient = DownloadClient.Aria2c,
            LocalPathOptions = LocalPathHelper.StripIndexerPrefix,
            RdFiles = JsonSerializer.Serialize(inventory),
            Added = DateTimeOffset.UtcNow
        };

        var client = new Mock<IAllDebridNETClient>();
        var factory = new Mock<IAllDebridNetClientFactory>();
        factory.Setup(item => item.GetClient()).Returns(client.Object);
        var filter = new Mock<IDownloadableFileFilter>();
        filter.Setup(item => item.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(true);

        client.Setup(item => item.Magnet.FilesAsync(1, It.IsAny<CancellationToken>()))
              .ReturnsAsync(inventory.Reverse()
                                     .Select(file => new ProviderFile
                                     {
                                         FolderOrFileName = file.Path.Split('/')[0],
                                         SubNodes =
                                         [
                                             new()
                                             {
                                                 FolderOrFileName = "video.mkv",
                                                 Size = file.Bytes,
                                                 DownloadLink = file.DownloadLink
                                             }
                                         ]
                                     })
                                     .ToList());

        var adapter = new AllDebridDebridClient(Mock.Of<ILogger<AllDebridDebridClient>>(), factory.Object, filter.Object);
        var infos = await adapter.GetDownloadInfos(torrent);
        Assert.Equal(2, infos!.Count);
        Assert.All(infos, info => Assert.Equal("video.mkv", info.FileName));
        Assert.Contains(infos, info => ProviderFileIdentity.PathEquals(info.ProviderPath!, "Disc1/video.mkv"));
        Assert.Contains(infos, info => ProviderFileIdentity.PathEquals(info.ProviderPath!, "Disc2/video.mkv"));

        await using (var write = new DataContext(options))
        {
            await write.Database.MigrateAsync();
            write.Torrents.Add(torrent);
            await write.SaveChangesAsync();
            var downloads = new DownloadData(write);

            foreach (var info in infos)
            {
                Assert.Equal(DownloadAddResult.Added, await downloads.TryAddForTorrent(torrent.TorrentId, info));
            }
        }

        await using (var planContext = new DataContext(options))
        {
            torrent = (await new TorrentData(planContext).GetById(torrent.TorrentId))!;
            var fileSystem = new MockFileSystem();

            foreach (var download in torrent.Downloads)
            {
                Assert.NotNull(download.ProviderPath);
                var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings.Current.DownloadClient, [], fileSystem)!;
                torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);
                await new TorrentData(planContext).UpdateLocalPathPlan(torrent.TorrentId, torrent.LocalPathPlan);
            }
        }

        await using var read = new DataContext(options);
        torrent = (await new TorrentData(read).GetById(torrent.TorrentId))!;
        var persisted = LocalPathHelper.GetPlan(torrent)!;
        var fs = new MockFileSystem();

        foreach (var download in torrent.Downloads)
        {
            var source = ProviderFileIdentity.NormalizePath(download.ProviderPath!);
            Assert.Equal("Pack/" + source, persisted.Files[download.DownloadId].RelativePath);
            Assert.Equal(source, persisted.Files[download.DownloadId].ProviderPath);
            Assert.Equal("/aria2/downloads/Pack/" + source, LocalPathHelper.GetRemoteFilePath(persisted, download.DownloadId));
            LocalPathHelper.PrepareFile(persisted, download.DownloadId, fs);
            fs.AddFile(LocalPathHelper.GetFilePath(persisted, download.DownloadId), new(source));
        }

        var runner = new TorrentRunnerState();
        var torrents = new Mock<Torrents>(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, settings, runner);
        torrents.Setup(service => service.GetByHash(torrent.Hash)).ReturnsAsync(torrent);
        var api = new QBittorrent(Mock.Of<ILogger<QBittorrent>>(), settings, null!, torrents.Object, null!, runner, new PremiumizeProgressTracker());
        var files = await api.TorrentFileContents(torrent.Hash);
        Assert.Equal("Pack/Disc1/video.mkv", files![0].Name);
        Assert.Equal(100, files[0].Size);
        Assert.Equal("Pack/Disc2/video.mkv", files[1].Name);
        Assert.Equal(200, files[1].Size);

        var retried = torrent.Downloads.First();
        var before = torrent.LocalPathPlan;
        await new DownloadData(read).Reset(retried.DownloadId);
        await new DownloadData(read).UpdatePath(retried.DownloadId, "https://example.invalid/refreshed");

        await using (var retryContext = new DataContext(options))
        {
            var restored = (await new DownloadData(retryContext).GetById(retried.DownloadId))!;
            Assert.Equal(retried.ProviderPath, restored.ProviderPath);
            Assert.Equal(before, restored.Torrent!.LocalPathPlan);
            var same = LocalPathHelper.CreateOrExtendPlan(restored.Torrent, restored, settings.Current.DownloadClient, [], fs)!;
            Assert.Equal(persisted.Files[restored.DownloadId].RelativePath, same.Files[restored.DownloadId].RelativePath);
        }

        var unrelated = Path.Combine(persisted.DownloadRoot, "sentinel.txt");
        fs.AddFile(unrelated, new("unrelated"));
        LocalPathHelper.DeleteFiles(persisted, fs);
        Assert.Equal([unrelated], fs.AllFiles);
    }
}
