using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class LocalPathHelperTest
{
    private const String Category = "tv-sonarr";
    private const String IndexerPrefix = "www.UIndex.org    -    ";
    private const String OwnerSuffix = ".rdt-owner";
    private static readonly String DownloadRoot = Path.Combine(Path.GetTempPath(), "rdt-path-tests", "downloads");

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 3)]
    public void GetOptions_SnapshotsBothIndependentSettings(Boolean createSubfolder, Boolean stripPrefix, Int32 expected)
    {
        var settings = Settings();
        settings.CreateSubfolderForSingleFile = createSubfolder;
        settings.StripIndexerPrefix = stripPrefix;

        Assert.Equal(expected, LocalPathHelper.GetOptions(settings));
    }

    [Fact]
    public void CreateOrExtendPlan_LegacySnapshot_DoesNotApplyNewGlobalSettings()
    {
        var torrent = Torrent();
        torrent.LocalPathOptions = 0;
        var download = Download(torrent);
        var fs = new MockFileSystem();

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);

        Assert.Null(plan);
        Assert.Empty(fs.AllFiles);
    }

    [Theory]
    [InlineData(DownloadClient.Aria2c)]
    [InlineData(DownloadClient.Bezzad)]
    public void CreateOrExtendPlan_SingleFileWithDifferentDisplayName_UsesFlatFilename(DownloadClient client)
    {
        var torrent = Torrent(IndexerPrefix + "Display.Name", "Actual.Name.mkv");
        torrent.DownloadClient = client;
        var download = Download(torrent, "Actual.Name.mkv");
        var settings = Settings();
        var fs = new MockFileSystem();
        var directoriesBefore = fs.AllDirectories.ToArray();

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(plan);
        Assert.Null(plan.Directory);
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Actual.Name.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
        Assert.Equal("Actual.Name.mkv", plan.Files[download.DownloadId].OriginalFileName);
        Assert.Equal("Actual.Name.mkv", plan.Files[download.DownloadId].RelativePath);
        Assert.Equal(IndexerPrefix + "Display.Name", torrent.RdName);
        Assert.Equal("Actual.Name.mkv", download.FileName);
        Assert.Equal(directoriesBefore, fs.AllDirectories);
        Assert.Empty(fs.AllFiles);
    }

    [Fact]
    public void CreateOrExtendPlan_SingleNestedProviderFile_DoesNotReintroduceWrapper()
    {
        var torrent = Torrent("Display.Name", "Display.Name/Season 01/Actual.Name.mkv");
        var download = Download(torrent, "Actual.Name.mkv");

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Null(plan.Directory);
        Assert.Equal("Actual.Name.mkv", plan.Files[download.DownloadId].RelativePath);
    }

    [Fact]
    public void CreateOrExtendPlan_MultiFileWithOneSelectedFile_PreservesDirectoryAndNestedStructure()
    {
        var torrent = Torrent(IndexerPrefix + "Season.Pack", "Season 01/Episode.mkv", "Season 01/Other.mkv");

        torrent.RdFiles = JsonSerializer.Serialize(new[]
        {
            new DebridClientFile
            {
                Id = 1,
                Path = "Season 01/Episode.mkv",
                Selected = true
            },
            new DebridClientFile
            {
                Id = 2,
                Path = "Season 01/Other.mkv",
                Selected = false
            }
        });

        var download = Download(torrent, "Episode.mkv");

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.NotNull(plan.Directory);
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Season.Pack", "Season 01", "Episode.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
        Assert.Equal(IndexerPrefix + "Season.Pack", torrent.RdName);
    }

    [Fact]
    public void CreateOrExtendPlan_MultiFileProviderInternalRoot_PreservesRelativeHierarchy()
    {
        var torrent = Torrent("Season.Pack", "/Season.Pack/Season 01/Episode.mkv", "/Season.Pack/Season 01/Other.mkv");
        var download = Download(torrent);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Season.Pack", "Season 01", "Episode.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
    }

    [Theory]
    [InlineData(DownloadClient.Symlink)]
    [InlineData(DownloadClient.DownloadStation)]
    public void CreateOrExtendPlan_UnsupportedDownloader_RetainsLegacyLayout(DownloadClient client)
    {
        var torrent = Torrent();
        torrent.DownloadClient = client;
        var fs = new MockFileSystem();

        Assert.Null(LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent), Settings(), [], fs));
        Assert.Empty(fs.AllFiles);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not-json")]
    public void CreateOrExtendPlan_UnknownInventory_RetainsLegacyLayout(String? inventory)
    {
        var torrent = Torrent();
        torrent.RdFiles = inventory;

        Assert.Null(LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent), Settings(), [], new MockFileSystem()));
    }

    [Fact]
    public void CreateOrExtendPlan_Nzb_RetainsLegacyLayout()
    {
        var torrent = Torrent();
        torrent.Type = DownloadType.Nzb;

        Assert.Null(LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent), Settings(), [], new MockFileSystem()));
    }

    [Theory]
    [InlineData("Release.rar")]
    [InlineData("Release.zip")]
    [InlineData("Release.7z")]
    public void CreateOrExtendPlan_Archive_RetainsLegacyLayout(String name)
    {
        var torrent = Torrent("Archive", name);
        var fs = new MockFileSystem();

        Assert.Null(LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent, name), Settings(), [], fs));
        Assert.Empty(fs.AllFiles);
    }

    [Theory]
    [InlineData("www.UIndex.org    -    Release.mkv", "Release.mkv")]
    [InlineData("WWW.UINDEX.ORG - Release.mkv", "Release.mkv")]
    [InlineData("[ReleaseGroup] Release.mkv", "[ReleaseGroup] Release.mkv")]
    [InlineData("Show - Part One-GROUP.mkv", "Show - Part One-GROUP.mkv")]
    [InlineData("Show www.UIndex.org - Part One.mkv", "Show www.UIndex.org - Part One.mkv")]
    public void CreateOrExtendPlan_StripsOnlyKnownAnchoredPrefix(String originalName, String expectedName)
    {
        var torrent = Torrent("Torrent display name", originalName);
        var download = Download(torrent, originalName);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(expectedName, plan.Files[download.DownloadId].RelativePath);
        Assert.Equal(originalName, plan.Files[download.DownloadId].OriginalFileName);
        Assert.Equal(originalName, download.FileName);
        Assert.Equal(originalName, torrent.Files[0].Path);
    }

    [Fact]
    public void CreateOrExtendPlan_PrefixOptionOff_PreservesFilename()
    {
        var name = IndexerPrefix + "Release.mkv";
        var torrent = Torrent("Display name", name);
        torrent.LocalPathOptions = 1;
        var download = Download(torrent, name);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(name, plan.Files[download.DownloadId].RelativePath);
    }

    [Fact]
    public void CreateOrExtendPlan_PrefixOnlyOption_KeepsIsolatedCleanDirectory()
    {
        var torrent = Torrent(IndexerPrefix + "Release", IndexerPrefix + "Release.mkv");
        torrent.LocalPathOptions = 2;
        var download = Download(torrent, IndexerPrefix + "Release.mkv");

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal("Release", plan.Directory);
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Release", "Release.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
    }

    [Fact]
    public void CreateOrExtendPlan_CleanedDirectoryAlreadyExists_DoesNotAdoptUnrelatedDirectory()
    {
        var torrent = Torrent(IndexerPrefix + "Release", "Episode.mkv", "Other.mkv");
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var unrelated = Path.Combine(DownloadRoot, Category, "Release", "unrelated.txt");
        fs.AddFile(unrelated, new("Another download"));

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);

        Assert.NotNull(plan);
        Assert.NotNull(plan.Directory);
        Assert.NotEqual("Release", plan.Directory);
        Assert.Equal("Another download", fs.File.ReadAllText(unrelated));
    }

    [Fact]
    public void CreateOrExtendPlan_ThreeConfiguredRoots_UseIdenticalRelativeFilename()
    {
        var torrent = Torrent("Display", "Actual.mkv");
        var download = Download(torrent, "Actual.mkv");
        var settings = Settings();
        settings.MappedPath = @"M:\D";
        settings.Aria2cDownloadPath = @"R:\aria-downloads";

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Actual.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
        Assert.Equal("M:/D/tv-sonarr/Actual.mkv", Normalize(LocalPathHelper.GetMappedContentPath(plan)));
        Assert.Equal("R:/aria-downloads/tv-sonarr/Actual.mkv", Normalize(LocalPathHelper.GetRemoteFilePath(plan, download.DownloadId)));
        Assert.Equal(LocalPathHelper.GetFilePath(plan, download.DownloadId), LocalPathHelper.GetContentPath(plan));
        Assert.False(LocalPathHelper.GetMappedContentPath(plan).EndsWith('/') || LocalPathHelper.GetMappedContentPath(plan).EndsWith('\\'));
    }

    [Fact]
    public void CreateOrExtendPlan_EmptyAriaOverride_InheritsPhysicalDownloadRoot()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var settings = Settings();
        settings.Aria2cDownloadPath = "";

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(Normalize(LocalPathHelper.GetFilePath(plan, download.DownloadId)), Normalize(LocalPathHelper.GetRemoteFilePath(plan, download.DownloadId)));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("aria2")]
    [InlineData("owner")]
    public void CreateOrExtendPlan_ExistingNameOrSidecar_ChoosesDeterministicUnusedFilename(String conflict)
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var occupied = Path.Combine(DownloadRoot, Category, "Episode.mkv");

        if (conflict == "directory")
        {
            fs.AddDirectory(occupied);
        }
        else
        {
            var suffix = conflict == "aria2" ? ".aria2" : conflict == "owner" ? OwnerSuffix : "";
            fs.AddFile(occupied + suffix, new("Unrelated job"));
        }

        var first = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        var second = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);

        Assert.NotNull(first);
        Assert.NotNull(second);
        var actual = LocalPathHelper.GetFilePath(first, download.DownloadId);
        Assert.NotEqual(occupied, actual);
        Assert.Equal(actual, LocalPathHelper.GetFilePath(second, download.DownloadId));
        Assert.Equal(".mkv", Path.GetExtension(actual));
        Assert.Null(first.Directory);
    }

    [Fact]
    public void CreateOrExtendPlan_AnotherPersistedWindowsPlan_ReservesCaseInsensitiveNameBeforeFileExists()
    {
        var settings = Settings();
        settings.MappedPath = @"M:\D";
        var firstTorrent = Torrent("First", "Episode.mkv");
        var firstDownload = Download(firstTorrent);
        var fs = new MockFileSystem();
        var firstPlan = LocalPathHelper.CreateOrExtendPlan(firstTorrent, firstDownload, settings, [], fs);
        Assert.NotNull(firstPlan);
        firstTorrent.LocalPathPlan = LocalPathHelper.SerializePlan(firstPlan);
        var secondTorrent = Torrent("Second", "episode.mkv");
        var secondDownload = Download(secondTorrent, "episode.mkv");

        var secondPlan = LocalPathHelper.CreateOrExtendPlan(secondTorrent, secondDownload, settings, [firstTorrent], fs);

        Assert.NotNull(secondPlan);

        Assert.False(String.Equals(LocalPathHelper.GetFilePath(firstPlan, firstDownload.DownloadId),
                                   LocalPathHelper.GetFilePath(secondPlan, secondDownload.DownloadId),
                                   StringComparison.OrdinalIgnoreCase));

        Assert.Empty(fs.AllFiles);
    }

    [Fact]
    public void CreateOrExtendPlan_PendingLegacyDirectory_CannotBeAssignedAsFlatFilename()
    {
        var legacy = Torrent("Episode.mkv", "Another.mkv");
        legacy.LocalPathOptions = 0;
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [legacy], fs);

        Assert.NotNull(plan);
        Assert.NotEqual(Path.Combine(DownloadRoot, Category, "Episode.mkv"), LocalPathHelper.GetFilePath(plan, download.DownloadId));
        Assert.Empty(fs.AllFiles);
    }

    [Theory]
    [InlineData(".aria2", false)]
    [InlineData(".rdt-owner", false)]
    [InlineData(".aria2", true)]
    [InlineData(".rdt-owner", true)]
    public void CreateOrExtendPlan_AnotherPlanControlPath_CannotBecomeASecondDataFile(String suffix, Boolean reverseOrder)
    {
        var firstName = reverseOrder ? "Episode.mkv" + suffix : "Episode.mkv";
        var secondName = reverseOrder ? "Episode.mkv" : "Episode.mkv" + suffix;
        var firstTorrent = Torrent("First", firstName);
        var firstDownload = Download(firstTorrent, firstName);
        var fs = new MockFileSystem();
        var firstPlan = LocalPathHelper.CreateOrExtendPlan(firstTorrent, firstDownload, Settings(), [], fs);
        Assert.NotNull(firstPlan);
        firstTorrent.LocalPathPlan = LocalPathHelper.SerializePlan(firstPlan);
        var secondTorrent = Torrent("Second", secondName);
        var secondDownload = Download(secondTorrent, secondName);

        var secondPlan = LocalPathHelper.CreateOrExtendPlan(secondTorrent, secondDownload, Settings(), [firstTorrent], fs);

        Assert.NotNull(secondPlan);
        var firstPath = LocalPathHelper.GetFilePath(firstPlan, firstDownload.DownloadId);
        var secondPath = LocalPathHelper.GetFilePath(secondPlan, secondDownload.DownloadId);

        var firstReservedPaths = new[]
        {
            firstPath, firstPath + ".aria2", firstPath + OwnerSuffix
        };

        var secondReservedPaths = new[]
        {
            secondPath, secondPath + ".aria2", secondPath + OwnerSuffix
        };

        Assert.Empty(firstReservedPaths.Intersect(secondReservedPaths, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(fs.AllFiles);
    }

    [Theory]
    [InlineData(".aria2")]
    [InlineData(".rdt-owner")]
    public void CreateOrExtendPlan_SameTorrentControlPath_CannotBecomeASecondDataFile(String suffix)
    {
        var torrent = Torrent("Pack", "Episode.mkv", "Episode.mkv" + suffix);
        var firstDownload = Download(torrent, "Episode.mkv");
        var fs = new MockFileSystem();
        var firstPlan = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, Settings(), [], fs);
        Assert.NotNull(firstPlan);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(firstPlan);
        var secondDownload = Download(torrent, "Episode.mkv" + suffix);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, secondDownload, Settings(), [], fs);

        Assert.NotNull(plan);
        var firstPath = LocalPathHelper.GetFilePath(plan, firstDownload.DownloadId);
        var secondPath = LocalPathHelper.GetFilePath(plan, secondDownload.DownloadId);

        var firstReservedPaths = new[]
        {
            firstPath, firstPath + ".aria2", firstPath + OwnerSuffix
        };

        var secondReservedPaths = new[]
        {
            secondPath, secondPath + ".aria2", secondPath + OwnerSuffix
        };

        Assert.Empty(firstReservedPaths.Intersect(secondReservedPaths, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(fs.AllFiles);
    }

    [Fact]
    public void CreateOrExtendPlan_PersistedJob_RetryKeepsPathsWhenGlobalSettingsAndMetadataChange()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var settings = Settings();
        var fs = new MockFileSystem();
        var original = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        Assert.NotNull(original);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(original);
        LocalPathHelper.PrepareFile(original, download.DownloadId, fs);
        fs.AddFile(LocalPathHelper.GetFilePath(original, download.DownloadId), new("Partial download"));
        settings.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");
        settings.MappedPath = @"Z:\changed";
        settings.Aria2cDownloadPath = @"Y:\changed";
        settings.CreateSubfolderForSingleFile = true;
        settings.StripIndexerPrefix = false;
        torrent.LocalPathOptions = 0;
        torrent.RdName = "Provider changed the display name";
        torrent.Category = "changed-category";
        download.FileName = "Provider changed the filename.mkv";

        var restored = LocalPathHelper.GetPlan(torrent);
        var retry = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [torrent], fs);

        Assert.NotNull(restored);
        Assert.NotNull(retry);
        Assert.Equal(LocalPathHelper.GetFilePath(original, download.DownloadId), LocalPathHelper.GetFilePath(retry, download.DownloadId));
        Assert.Equal(LocalPathHelper.GetMappedContentPath(original), LocalPathHelper.GetMappedContentPath(retry));
        Assert.Equal(LocalPathHelper.GetRemoteFilePath(original, download.DownloadId), LocalPathHelper.GetRemoteFilePath(retry, download.DownloadId));
        Assert.Equal("Episode.mkv", retry.Files[download.DownloadId].OriginalFileName);
        Assert.Equal(LocalPathHelper.GetContentPath(original), LocalPathHelper.GetContentPath(restored));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("multiple")]
    public void CreateOrExtendPlan_PersistedFlatJob_RejectsUnsafeInventoryChange(String change)
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        var serialized = LocalPathHelper.SerializePlan(plan);
        torrent.LocalPathPlan = serialized;
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var ownedPath = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(ownedPath, new("Existing partial file"));

        if (change == "archive")
        {
            download.FileName = "Episode.rar";

            torrent.RdFiles = JsonSerializer.Serialize(new[]
            {
                new DebridClientFile
                {
                    Path = "Episode.rar",
                    Selected = true
                }
            });
        }
        else
        {
            torrent.RdFiles = JsonSerializer.Serialize(new[]
            {
                new DebridClientFile
                {
                    Path = "Episode.mkv",
                    Selected = true
                },
                new DebridClientFile
                {
                    Path = "Another.mkv",
                    Selected = true
                }
            });
        }

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs));

        Assert.Equal(serialized, torrent.LocalPathPlan);
        Assert.Equal("Existing partial file", fs.File.ReadAllText(ownedPath));
        Assert.Equal(download.DownloadId.ToString("N"), fs.File.ReadAllText(ownedPath + OwnerSuffix));
    }

    [Fact]
    public void CreateOrExtendPlan_AdditionalFile_PreservesExistingManifestRootsAndDirectory()
    {
        var torrent = Torrent(IndexerPrefix + "Season.Pack", "Season 01/First.mkv", "Season 02/Second.mkv");
        var firstDownload = Download(torrent, "First.mkv");
        var settings = Settings();
        var fs = new MockFileSystem();
        var initial = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, settings, [], fs);
        Assert.NotNull(initial);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(initial);
        settings.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");
        settings.MappedPath = @"Z:\changed";
        settings.Aria2cDownloadPath = @"Y:\changed";
        var secondDownload = Download(torrent, "Second.mkv");

        var extended = LocalPathHelper.CreateOrExtendPlan(torrent, secondDownload, settings, [torrent], fs);

        Assert.NotNull(extended);
        Assert.Equal(2, extended.Files.Count);
        Assert.Equal(initial.Directory, extended.Directory);
        Assert.Equal(initial.DownloadRoot, extended.DownloadRoot);
        Assert.Equal(initial.MappedRoot, extended.MappedRoot);
        Assert.Equal(initial.Aria2Root, extended.Aria2Root);
        Assert.Equal(LocalPathHelper.GetFilePath(initial, firstDownload.DownloadId), LocalPathHelper.GetFilePath(extended, firstDownload.DownloadId));
        Assert.Equal(Path.Combine(DownloadRoot, Category, "Season.Pack", "Season 02", "Second.mkv"), LocalPathHelper.GetFilePath(extended, secondDownload.DownloadId));
    }

    [Fact]
    public void CreateOrExtendPlan_LongDuplicatedRelease_ReducesExamplePathTo134Characters()
    {
        var releaseName = new String('A', 115);
        var torrent = Torrent(IndexerPrefix + releaseName, releaseName + ".mkv");
        var download = Download(torrent, releaseName + ".mkv");
        var settings = Settings();
        settings.MappedPath = @"M:\D";

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(134, LocalPathHelper.GetMappedContentPath(plan).Length);
        Assert.Equal(releaseName + ".mkv", plan.Files[download.DownloadId].RelativePath);
    }

    [Fact]
    public void CreateOrExtendPlan_LongWindowsFilename_ReservesControlFileBudgetAndPreservesExtension()
    {
        var name = new String('A', 260) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var settings = Settings();
        settings.MappedPath = @"M:\D";
        settings.Aria2cDownloadPath = @"R:\LongerRemoteDownloadDirectory";

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());
        var repeat = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.NotNull(repeat);
        var remote = LocalPathHelper.GetRemoteFilePath(plan, download.DownloadId);
        Assert.True(remote.Length + OwnerSuffix.Length < 260, remote);
        Assert.True(LocalPathHelper.GetMappedContentPath(plan).Length + OwnerSuffix.Length < 260);
        Assert.Equal(".mkv", Path.GetExtension(remote));
        Assert.Equal(plan.Files[download.DownloadId].RelativePath, repeat.Files[download.DownloadId].RelativePath);
        Assert.NotEqual(name, plan.Files[download.DownloadId].RelativePath);
    }

    [Fact]
    public void CreateOrExtendPlan_LongWindowsDirectory_CompactsDirectoryAsWellAsFile()
    {
        var directory = new String('D', 190);
        var filename = new String('F', 170) + ".mkv";
        var torrent = Torrent(IndexerPrefix + directory, filename, "Second.mkv");
        var download = Download(torrent, filename);
        var settings = Settings();
        settings.MappedPath = @"M:\D";
        settings.Aria2cDownloadPath = @"R:\downloads";

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.NotNull(plan.Directory);
        Assert.True(LocalPathHelper.GetRemoteFilePath(plan, download.DownloadId).Length + OwnerSuffix.Length < 260);
        Assert.True(LocalPathHelper.GetMappedContentPath(plan).Length < 260);
        Assert.Equal(".mkv", Path.GetExtension(LocalPathHelper.GetFilePath(plan, download.DownloadId)));
    }

    [Fact]
    public void PrepareFile_CreatesOwnershipMarker_AndAllowsRetryForSameDownload()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);

        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path, new("Partial file"));
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);

        Assert.Equal(download.DownloadId.ToString("N"), fs.File.ReadAllText(path + OwnerSuffix));
        Assert.Equal("Partial file", fs.File.ReadAllText(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".aria2")]
    public void PrepareFile_ConflictAfterPlanning_RefusesUnownedData(String suffix)
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path + suffix, new("Unrelated file"));

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.PrepareFile(plan, download.DownloadId, fs));

        Assert.Equal("Unrelated file", fs.File.ReadAllText(path + suffix));
        Assert.False(fs.File.Exists(path + OwnerSuffix));
    }

    [Fact]
    public void PrepareFile_AnotherOwnerMarker_RefusesToTakeOwnership()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        var marker = LocalPathHelper.GetFilePath(plan, download.DownloadId) + OwnerSuffix;
        var otherOwner = Guid.NewGuid().ToString("N");
        fs.AddFile(marker, new(otherOwner));

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.PrepareFile(plan, download.DownloadId, fs));
        Assert.Equal(otherOwner, fs.File.ReadAllText(marker));
    }

    [Fact]
    public void DeleteFiles_FlatMode_RemovesOnlyOwnedFileAndKnownSidecars()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path, new("Completed episode"));
        fs.AddFile(path + ".aria2", new("Owned download control file"));
        var sibling = Path.Combine(DownloadRoot, Category, "AnotherJob.mkv");
        fs.AddFile(sibling, new("Another job"));
        fs.AddFile(path + ".keep", new("Unmanaged sidecar"));

        LocalPathHelper.DeleteFiles(plan, fs);

        Assert.False(fs.File.Exists(path));
        Assert.False(fs.File.Exists(path + ".aria2"));
        Assert.False(fs.File.Exists(path + OwnerSuffix));
        Assert.Equal("Another job", fs.File.ReadAllText(sibling));
        Assert.Equal("Unmanaged sidecar", fs.File.ReadAllText(path + ".keep"));
        Assert.True(fs.Directory.Exists(Path.Combine(DownloadRoot, Category)));
    }

    [Fact]
    public void DeleteFiles_StoppedBezzadDownload_RemovesPartialFileAndEmptyDirectory()
    {
        var torrent = Torrent("Display.Name", "Episode.mkv", "Episode.srt");
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        Assert.NotNull(plan.Directory);
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path + ".download", new("Partial Bezzad download"));

        LocalPathHelper.DeleteFiles(plan, fs);

        Assert.False(fs.File.Exists(path + ".download"));
        Assert.False(fs.Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public void DeleteFiles_SingleDownloadRetry_KeepsOwnershipReservation()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path, new("Failed partial episode"));
        fs.AddFile(path + ".aria2", new("Partial state"));

        LocalPathHelper.DeleteFiles(plan, fs, download.DownloadId);

        Assert.False(fs.File.Exists(path));
        Assert.False(fs.File.Exists(path + ".aria2"));
        Assert.Equal(download.DownloadId.ToString("N"), fs.File.ReadAllText(path + OwnerSuffix));
    }

    [Fact]
    public void DeleteFiles_RetryOneFileInMultiFileTorrent_PreservesOtherDownloadsAndUnknownFiles()
    {
        var torrent = Torrent("Season.Pack", "Season 01/First.mkv", "Season 01/Second.mkv");
        var firstDownload = Download(torrent, "First.mkv");
        var settings = Settings();
        var fs = new MockFileSystem();
        var firstPlan = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, settings, [], fs);
        Assert.NotNull(firstPlan);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(firstPlan);
        var secondDownload = Download(torrent, "Second.mkv");
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, secondDownload, settings, [torrent], fs);
        Assert.NotNull(plan);
        LocalPathHelper.PrepareFile(plan, firstDownload.DownloadId, fs);
        LocalPathHelper.PrepareFile(plan, secondDownload.DownloadId, fs);
        var firstPath = LocalPathHelper.GetFilePath(plan, firstDownload.DownloadId);
        var secondPath = LocalPathHelper.GetFilePath(plan, secondDownload.DownloadId);
        fs.AddFile(firstPath, new("Failed partial"));
        fs.AddFile(secondPath, new("Completed sibling"));
        var unknownPath = Path.Combine(Path.GetDirectoryName(secondPath)!, "keep.txt");
        fs.AddFile(unknownPath, new("User file"));

        LocalPathHelper.DeleteFiles(plan, fs, firstDownload.DownloadId);

        Assert.False(fs.File.Exists(firstPath));
        Assert.True(fs.File.Exists(firstPath + OwnerSuffix));
        Assert.Equal("Completed sibling", fs.File.ReadAllText(secondPath));
        Assert.True(fs.File.Exists(secondPath + OwnerSuffix));
        Assert.Equal("User file", fs.File.ReadAllText(unknownPath));

        LocalPathHelper.DeleteFiles(plan, fs);

        Assert.False(fs.File.Exists(secondPath));
        Assert.False(fs.File.Exists(secondPath + OwnerSuffix));
        Assert.Equal("User file", fs.File.ReadAllText(unknownPath));
        Assert.True(fs.Directory.Exists(Path.GetDirectoryName(unknownPath)!));
    }

    [Fact]
    public void DeleteFiles_UnownedOrForeignFile_DoesNotDeleteIt()
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        var path = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(path, new("Not owned by this download"));

        try
        {
            LocalPathHelper.DeleteFiles(plan, fs);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Either an explicit refusal or skipping an unowned file is safe.
        }

        Assert.Equal("Not owned by this download", fs.File.ReadAllText(path));
    }

    [Theory]
    [InlineData("../outside.mkv")]
    [InlineData("..\\outside.mkv")]
    [InlineData("C:\\outside.mkv")]
    [InlineData("/outside.mkv")]
    public void DeleteFiles_TamperedRelativePath_CannotEscapeCategoryRoot(String unsafeRelativePath)
    {
        var torrent = Torrent();
        var download = Download(torrent);
        var fs = new MockFileSystem();
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(), [], fs);
        Assert.NotNull(plan);
        plan.Files[download.DownloadId].RelativePath = unsafeRelativePath;
        var outside = Path.Combine(DownloadRoot, "outside.mkv");
        fs.AddFile(outside, new("Must survive"));
        fs.AddFile(outside + OwnerSuffix, new(download.DownloadId.ToString("N")));

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.DeleteFiles(plan, fs));

        Assert.Equal("Must survive", fs.File.ReadAllText(outside));
        Assert.True(fs.File.Exists(outside + OwnerSuffix));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("C:\\elsewhere")]
    [InlineData(". ")]
    [InlineData(".. ")]
    [InlineData("tv-sonarr.")]
    [InlineData("tv-sonarr ")]
    public void CreateOrExtendPlan_UnsafeCategory_RejectsBeforeFilesystemMutation(String category)
    {
        var torrent = Torrent();
        torrent.Category = category;
        var fs = new MockFileSystem();

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent), Settings(), [], fs));
        Assert.Empty(fs.AllFiles);
    }

    [LocalPathSymlinkTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrepareAndDeleteFiles_RealSymlinkInRootOrParent_RefuseAndKeepOutsideData(Boolean rootIsSymlink)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "rdt-path-symlink-test-" + Guid.NewGuid().ToString("N"));
        String? link = null;
        Directory.CreateDirectory(workspace);

        try
        {
            var settings = Settings();
            settings.DownloadPath = Path.Combine(workspace, "downloads");
            settings.MappedPath = settings.DownloadPath;
            var torrent = rootIsSymlink ? Torrent() : Torrent("Pack", "Episode.mkv", "Other.mkv");
            var download = Download(torrent);
            var fs = new FileSystem();
            var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
            Assert.NotNull(plan);
            var managedFile = LocalPathHelper.GetFilePath(plan, download.DownloadId);
            link = rootIsSymlink ? plan.DownloadRoot : Path.GetDirectoryName(managedFile)!;
            var outside = Path.Combine(workspace, "outside");
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            Directory.CreateSymbolicLink(link, outside);
            var outsideFile = Path.Combine(outside, "Episode.mkv");
            File.WriteAllText(outsideFile, "Outside data must survive");
            File.WriteAllText(outsideFile + OwnerSuffix, download.DownloadId.ToString("N"));

            Assert.Throws<IOException>(() => LocalPathHelper.PrepareFile(plan, download.DownloadId, fs));
            Assert.Throws<IOException>(() => LocalPathHelper.DeleteFiles(plan, fs));

            Assert.Equal("Outside data must survive", File.ReadAllText(outsideFile));
            Assert.True(File.Exists(outsideFile + OwnerSuffix));
        }
        finally
        {
            if (link != null && new DirectoryInfo(link).LinkTarget != null)
            {
                Directory.Delete(link);
            }

            Directory.Delete(workspace, true);
        }
    }

    [LocalPathSymlinkTheory]
    [InlineData("data")]
    [InlineData("owner")]
    public void PrepareAndDeleteFiles_DanglingSymlink_RefuseWithoutFollowingIt(String linkKind)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "rdt-path-dangling-test-" + Guid.NewGuid().ToString("N"));
        String? link = null;
        Directory.CreateDirectory(workspace);

        try
        {
            var settings = Settings();
            settings.DownloadPath = Path.Combine(workspace, "downloads");
            settings.MappedPath = settings.DownloadPath;
            var torrent = Torrent();
            var download = Download(torrent);
            var fs = new FileSystem();
            var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
            Assert.NotNull(plan);
            var managedFile = LocalPathHelper.GetFilePath(plan, download.DownloadId);
            Directory.CreateDirectory(plan.DownloadRoot);
            link = managedFile + (linkKind == "owner" ? OwnerSuffix : "");
            var missingTarget = Path.Combine(workspace, "outside", "missing.mkv");
            File.CreateSymbolicLink(link, missingTarget);

            Assert.Throws<IOException>(() => LocalPathHelper.PrepareFile(plan, download.DownloadId, fs));
            Assert.Throws<IOException>(() => LocalPathHelper.DeleteFiles(plan, fs));

            Assert.Equal(missingTarget, new FileInfo(link).LinkTarget);
            Assert.False(File.Exists(missingTarget));
        }
        finally
        {
            if (link != null)
            {
                File.Delete(link);
            }

            Directory.Delete(workspace, true);
        }
    }

    [Theory]
    [InlineData("../outside.mkv")]
    [InlineData("..\\outside.mkv")]
    [InlineData("C:\\outside.mkv")]
    [InlineData("/outside.mkv")]
    public void CreateOrExtendPlan_UnsafeFilename_RejectsBeforeFilesystemMutation(String filename)
    {
        var torrent = Torrent("Display", filename);
        var fs = new MockFileSystem();

        Assert.ThrowsAny<Exception>(() => LocalPathHelper.CreateOrExtendPlan(torrent, Download(torrent, filename), Settings(), [], fs));
        Assert.Empty(fs.AllFiles);
    }

    private static DbSettingsDownloadClient Settings()
    {
        return new()
        {
            Client = DownloadClient.Aria2c,
            DownloadPath = DownloadRoot,
            MappedPath = DownloadRoot,
            Aria2cDownloadPath = null,
            CreateSubfolderForSingleFile = false,
            StripIndexerPrefix = true
        };
    }

    private static Torrent Torrent(String name = "Display.Name", params String[] fileNames)
    {
        if (fileNames.Length == 0)
        {
            fileNames = ["Episode.mkv"];
        }

        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            RdName = name,
            Category = Category,
            Type = DownloadType.Torrent,
            DownloadClient = DownloadClient.Aria2c,
            ClientKind = Provider.AllDebrid,
            LocalPathOptions = 3,
            RdFiles = JsonSerializer.Serialize(fileNames.Select((fileName, index) => new DebridClientFile
            {
                Id = index + 1,
                Path = fileName,
                Bytes = 1024,
                Selected = true
            }))
        };
    }

    private static Download Download(Torrent torrent, String name = "Episode.mkv")
    {
        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            TorrentId = torrent.TorrentId,
            Torrent = torrent,
            FileName = name,
            Link = "https://example.invalid/download/" + Uri.EscapeDataString(name),
            Path = "https://example.invalid/restricted/" + Uri.EscapeDataString(name)
        };

        torrent.Downloads.Add(download);

        return download;
    }

    private static String Normalize(String value) => value.Replace('\\', '/');
}

// These exercise real Unix filesystem links in addition to the portable MockFileSystem tests.
// Windows junction/symlink behavior needs a privileged Windows test environment.
public sealed class LocalPathSymlinkTheoryAttribute : TheoryAttribute
{
    public LocalPathSymlinkTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Real symlink creation requires a privileged Windows environment; these cases run on Unix.";
        }
    }
}
