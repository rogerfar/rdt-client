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

namespace RdtClient.Service.Test.Services;

public class ProviderFileIdentityTests
{
    [Fact]
    public async Task DuplicateBasenames_KeepProviderParents_AndApiReportsAssignedPaths()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");
        var plan = AssignAll(fixture);

        Assert.Equal(plan.Directory + "/Disc1/video.mkv", plan.Files[fixture.Torrent.Downloads[0].DownloadId].RelativePath);
        Assert.Equal(plan.Directory + "/Disc2/video.mkv", plan.Files[fixture.Torrent.Downloads[1].DownloadId].RelativePath);
        await AssertApiAssignments(fixture, plan);
    }

    [Fact]
    public async Task CaseDistinctBasenames_UseExactProviderIdentity_InApi()
    {
        var fixture = CreateFixture("Video.mkv", "video.mkv");

        fixture.Torrent.RdFiles = JsonSerializer.Serialize(fixture.Torrent.Files.Select(file => new DebridClientFile
        {
            Path = file.Path,
            Bytes = file.Bytes,
            Selected = true
        }));

        var plan = AssignAll(fixture);

        Assert.NotEqual(plan.Files[fixture.Torrent.Downloads[0].DownloadId].RelativePath.ToUpperInvariant(),
                        plan.Files[fixture.Torrent.Downloads[1].DownloadId].RelativePath.ToUpperInvariant());

        await AssertApiAssignments(fixture, plan);
    }

    [Fact]
    public void AmbiguousBasenames_WithoutProviderIdentity_FailBeforeAssigning()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");

        fixture.Torrent.RdFiles = JsonSerializer.Serialize(fixture.Torrent.Files.Select(file => new DebridClientFile
        {
            Path = file.Path,
            Bytes = file.Bytes,
            Selected = true
        }));

        Assert.Throws<InvalidOperationException>(() => LocalPathHelper.CreateOrExtendPlan(fixture.Torrent,
                                                                                          fixture.Torrent.Downloads[0],
                                                                                          fixture.Settings.Current.DownloadClient,
                                                                                          [],
                                                                                          fixture.FileSystem));

        Assert.Null(fixture.Torrent.LocalPathPlan);
        Assert.Empty(fixture.FileSystem.AllFiles);
    }

    [Fact]
    public async Task PersistedIdentity_WorksAfterUrlsChangeAndInventoryIsReordered()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");

        foreach (var download in fixture.Torrent.Downloads)
        {
            download.ProviderPath = ProviderFileIdentity.ResolvePath(fixture.Torrent, download);
        }

        fixture.Torrent.RdFiles = JsonSerializer.Serialize(fixture.Torrent.Files.Reverse()
                                                                  .Select(file => new DebridClientFile
                                                                  {
                                                                      Path = file.Path,
                                                                      Bytes = file.Bytes,
                                                                      Selected = true,
                                                                      DownloadLink = file.DownloadLink + "-refreshed"
                                                                  }));

        var plan = AssignAll(fixture);
        fixture.Torrent.RdFiles = JsonSerializer.Serialize(fixture.Torrent.Files.Reverse());
        await AssertApiAssignments(fixture, plan);
        Assert.EndsWith("/Disc1/video.mkv", plan.Files[fixture.Torrent.Downloads[0].DownloadId].RelativePath);
        Assert.EndsWith("/Disc2/video.mkv", plan.Files[fixture.Torrent.Downloads[1].DownloadId].RelativePath);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FrozenPlanWithoutSourceIdentity_ReportsItsExistingPaths_WithoutReassignment(Int32 version)
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");

        var oldPlan = new LocalPathPlan
        {
            Version = version,
            Client = RdtClient.Data.Enums.DownloadClient.Aria2c,
            Directory = "OldPack",
            DownloadRoot = fixture.Settings.Current.DownloadClient.DownloadPath,
            MappedRoot = fixture.Settings.Current.DownloadClient.DownloadPath,
            Aria2Root = fixture.Settings.Current.DownloadClient.DownloadPath,
            Files = fixture.Torrent.Downloads.Select((download, index) => new
                           {
                               download.DownloadId,
                               File = new LocalPathFile
                               {
                                   OriginalFileName = "video.mkv",
                                   RelativePath = $"OldPack/video-{index}.mkv"
                               }
                           })
                           .ToDictionary(item => item.DownloadId, item => item.File)
        };

        fixture.Torrent.LocalPathPlan = LocalPathHelper.SerializePlan(oldPlan);
        var before = fixture.Torrent.LocalPathPlan;

        var plan = AssignAll(fixture);

        Assert.Equal(before, fixture.Torrent.LocalPathPlan);
        await AssertApiAssignments(fixture, plan);
    }

    [Fact]
    public void AssignedDownload_WithDifferentProviderIdentity_IsRejectedWithoutMovingFiles()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");
        AssignAll(fixture);
        var before = fixture.Torrent.LocalPathPlan;
        fixture.Torrent.Downloads[0].ProviderPath = "Disc2/video.mkv";

        Assert.Throws<InvalidOperationException>(() => AssignAll(fixture));
        Assert.Equal(before, fixture.Torrent.LocalPathPlan);
    }

    [Fact]
    public async Task PartiallyAssignedInventory_ReportsOnlyTheKnownAssignment()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");
        var plan = LocalPathHelper.CreateOrExtendPlan(fixture.Torrent, fixture.Torrent.Downloads[1], fixture.Settings.Current.DownloadClient, [], fixture.FileSystem)!;
        fixture.Torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);

        var files = await CreateQbittorrent(fixture).TorrentFileContents(fixture.Torrent.Hash);

        Assert.Equal("Disc1/video.mkv", files![0].Name);
        Assert.Equal(plan.Files[fixture.Torrent.Downloads[1].DownloadId].RelativePath, files[1].Name);
    }

    [Fact]
    public async Task OldPlanWithoutLoadedDownloads_StillReportsAnUnambiguousSavedFilename()
    {
        var fixture = CreateFixture("Disc/video.mkv");
        var plan = AssignAll(fixture);
        var assigned = Assert.Single(plan.Files).Value;
        assigned.ProviderPath = null;
        fixture.Torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);
        fixture.Torrent.Downloads.Clear();

        var files = await CreateQbittorrent(fixture).TorrentFileContents(fixture.Torrent.Hash);

        Assert.Equal(assigned.RelativePath, Assert.Single(files!).Name);
    }

    [Fact]
    public async Task OldAmbiguousPlanAfterLinkChurn_RemainsFrozen_WithoutInventingAnApiMapping()
    {
        var fixture = CreateFixture("Disc1/video.mkv", "Disc2/video.mkv");
        var plan = AssignAll(fixture);

        foreach (var file in plan.Files.Values)
        {
            file.ProviderPath = null;
        }

        fixture.Torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);
        var before = fixture.Torrent.LocalPathPlan;

        fixture.Torrent.RdFiles = JsonSerializer.Serialize(fixture.Torrent.Files.Select(file => new DebridClientFile
        {
            Path = file.Path,
            Bytes = file.Bytes,
            Selected = true,
            DownloadLink = file.DownloadLink + "-changed"
        }));

        AssignAll(fixture);
        var files = await CreateQbittorrent(fixture).TorrentFileContents(fixture.Torrent.Hash);

        Assert.Equal(before, fixture.Torrent.LocalPathPlan);
        Assert.Equal("Disc1/video.mkv", files![0].Name);
        Assert.Equal("Disc2/video.mkv", files[1].Name);
    }

    private static LocalPathPlan AssignAll(Fixture fixture)
    {
        LocalPathPlan? plan = null;

        foreach (var download in fixture.Torrent.Downloads)
        {
            plan = LocalPathHelper.CreateOrExtendPlan(fixture.Torrent, download, fixture.Settings.Current.DownloadClient, [], fixture.FileSystem);
            fixture.Torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan!);
        }

        return plan!;
    }

    private static async Task AssertApiAssignments(Fixture fixture, LocalPathPlan plan)
    {
        var files = await CreateQbittorrent(fixture).TorrentFileContents(fixture.Torrent.Hash);

        for (var index = 0; index < fixture.Torrent.Downloads.Count; index++)
        {
            var assignment = plan.Files[fixture.Torrent.Downloads[index].DownloadId];
            Assert.Equal(index, files![index].Index);
            Assert.Equal(assignment.RelativePath, files[index].Name);
            Assert.Equal(index + 1, files[index].Size);
        }
    }

    private static QBittorrent CreateQbittorrent(Fixture fixture)
    {
        var runner = new TorrentRunnerState();
        var torrents = new Mock<Torrents>(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, fixture.Settings, runner);
        torrents.Setup(service => service.GetByHash(fixture.Torrent.Hash)).ReturnsAsync(fixture.Torrent);

        return new(Mock.Of<ILogger<QBittorrent>>(), fixture.Settings, null!, torrents.Object, null!, runner, new PremiumizeProgressTracker());
    }

    private static Fixture CreateFixture(params String[] paths)
    {
        var settings = new TestSettings();
        settings.Current.DownloadClient.DownloadPath = Path.Combine(Path.GetTempPath(), "rdt-identities", Guid.NewGuid().ToString("N"));
        settings.Current.DownloadClient.MappedPath = "";
        settings.Current.DownloadClient.Aria2cDownloadPath = "";

        var files = paths.Select((path, index) => new DebridClientFile
                         {
                             Path = path,
                             Bytes = index + 1,
                             Selected = true,
                             DownloadLink = $"https://example.invalid/restricted/{index}"
                         })
                         .ToList();

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            RdName = "Pack",
            Type = DownloadType.Torrent,
            DownloadClient = RdtClient.Data.Enums.DownloadClient.Aria2c,
            LocalPathOptions = LocalPathHelper.StripIndexerPrefix,
            RdFiles = JsonSerializer.Serialize(files)
        };

        torrent.Downloads = files.Select(file => new Download
                                 {
                                     DownloadId = Guid.NewGuid(),
                                     TorrentId = torrent.TorrentId,
                                     Torrent = torrent,
                                     FileName = Path.GetFileName(file.Path),
                                     Path = file.DownloadLink!
                                 })
                                 .ToList();

        return new(torrent, settings, new());
    }

    private sealed record Fixture(Torrent Torrent, TestSettings Settings, MockFileSystem FileSystem);
}
