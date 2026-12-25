using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtDownloaderKind = RdtClient.Data.Enums.DownloadClient;

namespace RdtClient.Service.Test.Services;

public class ManagedLocalPathsIntegrationTests
{
    [Fact]
    public async Task TorrentInfo_UsesSavedMappedFile_AfterSettingsAndProviderNameChange()
    {
        var fixture = CreateFixture();
        var expectedContentPath = LocalPathHelper.GetMappedContentPath(fixture.Plan);
        var expectedSavePath = fixture.Plan.MappedRoot;

        fixture.Settings.Current.DownloadClient.MappedPath = Path.Combine(Path.GetTempPath(), "different-root");
        fixture.Torrent.RdName = "Changed provider display name";
        fixture.Torrent.Category = "changed-category";

        var client = CreateQbittorrent(fixture);
        var info = Assert.Single(await client.TorrentInfo());
        var properties = await client.TorrentProperties(fixture.Torrent.Hash);

        Assert.Equal(expectedContentPath, info.ContentPath);
        Assert.Equal(expectedSavePath, info.SavePath);
        Assert.Equal(expectedSavePath, properties!.SavePath);
        Assert.Equal("Changed provider display name", info.Name);
        Assert.NotNull(info.ContentPath);
        Assert.EndsWith("Episode.mkv", info.ContentPath);
        Assert.False(info.ContentPath.EndsWith('/') || info.ContentPath.EndsWith('\\'));
    }

    [Fact]
    public async Task TorrentFileContents_ReportsSavedRelativePath_WithoutChangingFileIndex()
    {
        var fixture = CreateFixture(flat: false);
        var client = CreateQbittorrent(fixture);

        var files = await client.TorrentFileContents(fixture.Torrent.Hash);
        var file = Assert.Single(files!);

        Assert.Equal(0, file.Index);
        Assert.Equal(fixture.Plan.Files[fixture.Download.DownloadId].RelativePath.Replace('\\', '/'), file.Name);
        Assert.Equal(100, file.Size);
    }

    [Fact]
    public async Task Delete_FlatDownload_LeavesCategoryAndOtherFilesIntact()
    {
        var fixture = CreateFixture();
        var ownedFile = LocalPathHelper.GetFilePath(fixture.Plan, fixture.Download.DownloadId);
        var siblingFile = Path.Combine(fixture.Plan.DownloadRoot, "Other.Episode.mkv");
        LocalPathHelper.PrepareFile(fixture.Plan, fixture.Download.DownloadId, fixture.FileSystem);
        fixture.FileSystem.AddFile(ownedFile, new("owned"));
        fixture.FileSystem.AddFile(siblingFile, new("unrelated"));

        await fixture.Service.Delete(fixture.Torrent.TorrentId, true, false, true);

        Assert.False(fixture.FileSystem.File.Exists(ownedFile));
        Assert.True(fixture.FileSystem.File.Exists(siblingFile));
        Assert.True(fixture.FileSystem.Directory.Exists(fixture.Plan.DownloadRoot));
        fixture.Mocks.TorrentDataMock.Verify(m => m.Delete(fixture.Torrent.TorrentId), Times.Once);
    }

    [Fact]
    public async Task Delete_WhenOwnershipMarkerIsForeign_KeepsFileAndPersistedPlan()
    {
        var fixture = CreateFixture();
        var ownedFile = LocalPathHelper.GetFilePath(fixture.Plan, fixture.Download.DownloadId);
        LocalPathHelper.PrepareFile(fixture.Plan, fixture.Download.DownloadId, fixture.FileSystem);
        fixture.FileSystem.AddFile(ownedFile, new("do not delete"));
        fixture.FileSystem.File.WriteAllText(ownedFile + LocalPathHelper.OwnerSuffix, Guid.NewGuid().ToString("N"));
        var savedPlan = fixture.Torrent.LocalPathPlan;

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.Delete(fixture.Torrent.TorrentId, true, false, true));

        Assert.True(fixture.FileSystem.File.Exists(ownedFile));
        Assert.Equal("do not delete", fixture.FileSystem.File.ReadAllText(ownedFile));
        Assert.Equal(savedPlan, fixture.Torrent.LocalPathPlan);
        fixture.Mocks.TorrentDataMock.Verify(m => m.Delete(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RetryDownload_UsesSavedPath_AfterGlobalRootChanges()
    {
        var fixture = CreateFixture();
        var ownedFile = LocalPathHelper.GetFilePath(fixture.Plan, fixture.Download.DownloadId);
        var siblingFile = Path.Combine(fixture.Plan.DownloadRoot, "Other.Episode.mkv");
        LocalPathHelper.PrepareFile(fixture.Plan, fixture.Download.DownloadId, fixture.FileSystem);
        fixture.FileSystem.AddFile(ownedFile, new("incomplete"));
        fixture.FileSystem.AddFile(siblingFile, new("unrelated"));
        fixture.Settings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");
        var savedPlan = fixture.Torrent.LocalPathPlan;

        await fixture.Service.RetryDownload(fixture.Download.DownloadId);

        Assert.False(fixture.FileSystem.File.Exists(ownedFile));
        Assert.True(fixture.FileSystem.File.Exists(siblingFile));
        Assert.Equal(savedPlan, fixture.Torrent.LocalPathPlan);
        fixture.Mocks.DownloadsMock.Verify(m => m.Reset(fixture.Download.DownloadId), Times.Once);
    }

    [Fact]
    public async Task RunTorrentComplete_FlatDownload_UsesOwnedFileAndFrozenRoots()
    {
        var fixture = CreateFixture();
        var ownedFile = LocalPathHelper.GetFilePath(fixture.Plan, fixture.Download.DownloadId);
        fixture.FileSystem.AddFile(ownedFile, new("owned"));
        fixture.FileSystem.AddFile(Path.Combine(fixture.Plan.DownloadRoot, "Other.Episode.mkv"), new("unrelated"));
        fixture.Settings.Current.General.RunOnTorrentCompleteFileName = "postprocess";
        fixture.Settings.Current.General.RunOnTorrentCompleteArguments = "%F %D %R";
        fixture.Settings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");

        await fixture.Service.RunTorrentComplete(fixture.Torrent.TorrentId);

        Assert.Equal($"\"{ownedFile}\" \"{fixture.Plan.DownloadRoot}\" \"{fixture.Plan.DownloadRoot}\"",
                     fixture.Mocks.ProcessMock.Object.StartInfo.Arguments);
    }

    [Fact]
    public async Task PrepareLocalPath_ReusesPersistedPlan_AfterSettingsChange()
    {
        var fixture = CreateFixture();
        var persistedPlan = fixture.Torrent.LocalPathPlan;

        var staleTorrent = new Torrent
        {
            TorrentId = fixture.Torrent.TorrentId,
            LocalPathOptions = 3,
            RdName = fixture.Torrent.RdName,
            Hash = fixture.Torrent.Hash,
            Type = DownloadType.Torrent,
            DownloadClient = RdtDownloaderKind.Aria2c,
            RdFiles = fixture.Torrent.RdFiles,
            Downloads = [fixture.Download]
        };

        fixture.Settings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");

        await fixture.Service.PrepareLocalPath(staleTorrent, fixture.Download);

        Assert.Equal(persistedPlan, staleTorrent.LocalPathPlan);
        fixture.Mocks.TorrentDataMock.Verify(m => m.UpdateLocalPathPlan(It.IsAny<Guid>(), It.IsAny<String>()), Times.Never);
    }

    [Fact]
    public async Task PrepareLocalPath_DoesNotExposeUnpersistedOwnership_WhenSaveFails()
    {
        var fixture = CreateFixture();
        fixture.Torrent.LocalPathPlan = null;

        fixture.Mocks.TorrentDataMock.Setup(m => m.UpdateLocalPathPlan(It.IsAny<Guid>(), It.IsAny<String>()))
               .ThrowsAsync(new InvalidOperationException("Database write failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PrepareLocalPath(fixture.Torrent, fixture.Download));

        Assert.Null(fixture.Torrent.LocalPathPlan);
        Assert.Empty(fixture.FileSystem.AllFiles);
    }

    [Fact]
    public async Task Delete_UnplannedManagedTorrent_DoesNotDeleteMatchingLegacyDirectory()
    {
        var fixture = CreateFixture();
        fixture.Torrent.LocalPathPlan = null;

        var existingFile = Path.Combine(fixture.Settings.Current.DownloadClient.DownloadPath,
                                        fixture.Torrent.Category!,
                                        fixture.Torrent.RdName!,
                                        fixture.Download.FileName!);

        Directory.CreateDirectory(Path.GetDirectoryName(existingFile)!);
        await File.WriteAllTextAsync(existingFile, "another job's file");

        try
        {
            await fixture.Service.Delete(fixture.Torrent.TorrentId, true, false, true);

            Assert.True(File.Exists(existingFile));
            fixture.Mocks.TorrentDataMock.Verify(m => m.Delete(fixture.Torrent.TorrentId), Times.Once);
        }
        finally
        {
            Directory.Delete(fixture.Settings.Current.DownloadClient.DownloadPath, true);
        }
    }

    [Fact]
    public async Task RetryDownload_UnplannedManagedTorrent_DoesNotDeleteMatchingLegacyFile()
    {
        var fixture = CreateFixture();
        fixture.Torrent.LocalPathPlan = null;

        var existingFile = Path.Combine(fixture.Settings.Current.DownloadClient.DownloadPath,
                                        fixture.Torrent.Category!,
                                        fixture.Torrent.RdName!,
                                        fixture.Download.FileName!);

        Directory.CreateDirectory(Path.GetDirectoryName(existingFile)!);
        await File.WriteAllTextAsync(existingFile, "another job's file");

        try
        {
            await fixture.Service.RetryDownload(fixture.Download.DownloadId);

            Assert.True(File.Exists(existingFile));
            fixture.Mocks.DownloadsMock.Verify(m => m.Reset(fixture.Download.DownloadId), Times.Once);
        }
        finally
        {
            Directory.Delete(fixture.Settings.Current.DownloadClient.DownloadPath, true);
        }
    }

    [Fact]
    public async Task PrepareLocalPath_UnsupportedArchive_PersistsLegacyDecision()
    {
        var fixture = CreateFixture();
        fixture.Torrent.LocalPathPlan = null;
        fixture.Download.FileName = "Archive.zip";
        fixture.Download.Link = "https://example.invalid/Archive.zip";

        fixture.Torrent.RdFiles = JsonSerializer.Serialize(new[]
        {
            new DebridClientFile
            {
                Path = "Archive.zip",
                Bytes = 100,
                Selected = true
            }
        });

        await fixture.Service.PrepareLocalPath(fixture.Torrent, fixture.Download);

        Assert.Equal(0, fixture.Torrent.LocalPathOptions);
        Assert.Null(fixture.Torrent.LocalPathPlan);
        fixture.Mocks.TorrentDataMock.Verify(m => m.UseLegacyLocalPaths(fixture.Torrent.TorrentId), Times.Once);
        fixture.Mocks.TorrentDataMock.Verify(m => m.UpdateLocalPathPlan(It.IsAny<Guid>(), It.IsAny<String>()), Times.Never);
    }

    private static QBittorrent CreateQbittorrent(Fixture fixture)
    {
        var runnerState = new TorrentRunnerState();
        var torrentsMock = new Mock<Torrents>(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, fixture.Settings, runnerState);

        torrentsMock.Setup(m => m.Get())
                    .ReturnsAsync(new List<Torrent>
                    {
                        fixture.Torrent
                    });

        torrentsMock.Setup(m => m.GetByHash(fixture.Torrent.Hash)).ReturnsAsync(fixture.Torrent);

        return new(Mock.Of<ILogger<QBittorrent>>(), fixture.Settings, null!, torrentsMock.Object, null!, runnerState, new PremiumizeProgressTracker());
    }

    private static Fixture CreateFixture(Boolean flat = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "rdt-managed-tests", Guid.NewGuid().ToString("N"));
        var settings = new TestSettings();
        settings.Current.DownloadClient.DownloadPath = Path.Combine(root, "downloads");
        settings.Current.DownloadClient.MappedPath = Path.Combine(root, "mapped");
        settings.Current.DownloadClient.Aria2cDownloadPath = Path.Combine(root, "aria2");

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "0123456789012345678901234567890123456789",
            Category = "tv-sonarr",
            RdName = "www.UIndex.org    -    Example.Episode",
            LocalPathOptions = flat ? 3 : 2,
            Type = DownloadType.Torrent,
            DownloadClient = RdtDownloaderKind.Aria2c,
            ClientKind = Provider.AllDebrid,
            RdFiles = JsonSerializer.Serialize(new[]
            {
                new DebridClientFile
                {
                    Path = "Episode.mkv",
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
            FileName = "Episode.mkv",
            Path = "https://example.invalid/download",
            Link = "https://example.invalid/Episode.mkv"
        };

        torrent.Downloads.Add(download);
        var fileSystem = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings.Current.DownloadClient, [], fileSystem)!;
        Assert.NotNull(plan);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);

        var mocks = new Mocks();
        mocks.TorrentDataMock.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);

        mocks.TorrentDataMock.Setup(m => m.Get())
             .ReturnsAsync(new List<Torrent>
             {
                 torrent
             });

        mocks.DownloadsMock.Setup(m => m.GetById(download.DownloadId)).ReturnsAsync(download);

        mocks.DownloadsMock.Setup(m => m.GetForTorrent(torrent.TorrentId))
             .ReturnsAsync(new List<Download>
             {
                 download
             });

        mocks.ProcessMock.Setup(m => m.WaitForExit(It.IsAny<Int32>())).Returns(true);

        var service = new Torrents(mocks.TorrentsLoggerMock.Object,
                                   mocks.TorrentDataMock.Object,
                                   mocks.DownloadsMock.Object,
                                   mocks.ProcessFactoryMock.Object,
                                   fileSystem,
                                   mocks.EnricherMock.Object,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   null!,
                                   settings,
                                   new TorrentRunnerState());

        return new(torrent, download, plan, settings, fileSystem, mocks, service);
    }

    private sealed record Fixture(
        Torrent Torrent,
        Download Download,
        LocalPathPlan Plan,
        TestSettings Settings,
        MockFileSystem FileSystem,
        Mocks Mocks,
        Torrents Service);
}
