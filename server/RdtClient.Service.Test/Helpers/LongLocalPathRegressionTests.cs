using System.IO.Abstractions.TestingHelpers;
using System.Text;
using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

/// <summary>
/// Regressions for the experimental.2 allocator. These exercise path planning and
/// ownership without transferring media or depending on the host's MAX_PATH setting.
/// </summary>
public class LongLocalPathRegressionTests
{
    private const Int32 NewWindowsPathLimit = 240;
    private const String Category = "tv-sonarr-test";
    private const String IndexerPrefix = "www.UIndex.org    -    ";
    private static readonly String PhysicalRoot = Path.Combine(Path.GetTempPath(), "rdt-long-path-tests", "downloads");

    [Theory]
    [InlineData(400)]
    [InlineData(500)]
    public void MultiFile_OriginalPathOf400Or500Characters_ShortensDirectoryAndFilenameTogether(Int32 originalLength)
    {
        var settings = Settings();
        var filename = new String('F', 220) + ".mkv";
        var originalRoot = settings.MappedPath + "\\" + Category;
        var directoryLength = originalLength - originalRoot.Length - IndexerPrefix.Length - filename.Length - 2;
        var directory = new String('D', directoryLength);
        var torrent = Torrent(IndexerPrefix + directory, filename, filename + ".nfo");
        var downloads = torrent.Files.Select(f => Download(torrent, Leaf(f.Path))).ToArray();
        var fs = new MockFileSystem();

        LocalPathPlan? plan = null;

        foreach (var download in downloads)
        {
            plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
            Assert.NotNull(plan);
            torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);
        }

        Assert.NotNull(plan);
        Assert.Equal(originalLength, (originalRoot + "\\" + torrent.RdName + "\\" + filename).Length);
        Assert.Equal(2, plan.Version);
        Assert.NotNull(plan.Directory);
        Assert.True(plan.Directory.Length < directory.Length);
        Assert.Equal(IndexerPrefix + directory, torrent.RdName);
        Assert.Equal(2, plan.Files.Count);

        foreach (var download in downloads)
        {
            var assigned = plan.Files[download.DownloadId];
            Assert.Equal(download.FileName, assigned.OriginalFileName);
            Assert.True(Leaf(assigned.RelativePath).Length < download.FileName!.Length);
            Assert.Equal(Path.GetExtension(download.FileName), Path.GetExtension(assigned.RelativePath));
            Assert.StartsWith(plan.Directory + "/", assigned.RelativePath);
            AssertWindowsPathsFit(plan, download.DownloadId);
        }

        Assert.Empty(fs.AllFiles);
    }

    [Fact]
    public void MultiFile_LongSharedNestedParent_RemainsSharedAfterSaveAndExtension()
    {
        var nested = "Season " + new String('S', 170) + "/Subtitles " + new String('T', 120);
        var longName = new String('E', 180) + ".mkv";
        var shortName = "English.srt";
        var torrent = Torrent(new('D', 120), nested + "/" + longName, nested + "/" + shortName);
        var first = Download(torrent, longName);
        var second = Download(torrent, shortName);
        var fs = new MockFileSystem();
        var settings = Settings();

        var initial = LocalPathHelper.CreateOrExtendPlan(torrent, first, settings, [], fs);
        Assert.NotNull(initial);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(initial);
        var extended = LocalPathHelper.CreateOrExtendPlan(torrent, second, settings, [], fs);

        Assert.NotNull(extended);
        var firstPath = extended.Files[first.DownloadId].RelativePath;
        var secondPath = extended.Files[second.DownloadId].RelativePath;
        Assert.Equal(Parent(firstPath), Parent(secondPath));
        Assert.Equal(initial.Files[first.DownloadId].RelativePath, firstPath);
        Assert.NotEqual(extended.Directory, Parent(firstPath));
        Assert.Equal(4, firstPath.Split('/').Length);
        Assert.Equal("English.srt", Leaf(secondPath));
        AssertWindowsPathsFit(extended, first.DownloadId);
        AssertWindowsPathsFit(extended, second.DownloadId);
    }

    [Fact]
    public void MultiFile_ShortFileStartsBeforeLongFile_StillReservesEnoughSpaceForWholeInventory()
    {
        var longName = new String('F', 250) + ".mkv";
        var torrent = Torrent(new('D', 200), "readme.txt", longName);
        var shortDownload = Download(torrent, "readme.txt");
        var longDownload = Download(torrent, longName);
        var settings = Settings();
        var fs = new MockFileSystem();

        var initial = LocalPathHelper.CreateOrExtendPlan(torrent, shortDownload, settings, [], fs);
        Assert.NotNull(initial);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(initial);
        var final = LocalPathHelper.CreateOrExtendPlan(torrent, longDownload, settings, [], fs);

        Assert.NotNull(final);
        Assert.Equal(initial.Directory, final.Directory);
        Assert.Equal(initial.Files[shortDownload.DownloadId].RelativePath, final.Files[shortDownload.DownloadId].RelativePath);
        Assert.Equal("readme.txt", Leaf(final.Files[shortDownload.DownloadId].RelativePath));
        AssertWindowsPathsFit(final, shortDownload.DownloadId);
        AssertWindowsPathsFit(final, longDownload.DownloadId);
    }

    [Theory]
    [InlineData("mapped")]
    [InlineData("aria2")]
    public void LongestWindowsRoot_ControlsBothDataAndSidecarBudget(String longestRoot)
    {
        var settings = Settings();
        var longRoot = @"R:\" + new String('R', 90) + @"\incoming";

        if (longestRoot == "mapped")
        {
            settings.MappedPath = longRoot;
            settings.Aria2cDownloadPath = "/srv/aria/downloads";
        }
        else
        {
            settings.Aria2cDownloadPath = longRoot;
        }

        var name = new String('N', 260) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Null(plan.Directory);
        AssertWindowsPathsFit(plan, download.DownloadId);
        Assert.Equal(".mkv", Path.GetExtension(plan.Files[download.DownloadId].RelativePath));

        if (longestRoot == "mapped")
        {
            // Remote POSIX paths retain their syntax even when RDT runs on Windows.
            Assert.Equal("/srv/aria/downloads/" + Category + "/" + plan.Files[download.DownloadId].RelativePath,
                         LocalPathHelper.GetRemoteFilePath(plan, download.DownloadId));
        }
    }

    [Fact]
    public void UnicodeShortening_PreservesWellFormedUtf16AndExtension()
    {
        var name = String.Concat(Enumerable.Repeat("ไทย中文😀", 45)) + ".mkv";
        var directory = String.Concat(Enumerable.Repeat("Σειρά😀", 30));
        var torrent = Torrent(directory, name, "English.srt");
        var download = Download(torrent, name);
        var settings = Settings();
        var fs = new MockFileSystem();

        var first = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        var repeat = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(first);
        Assert.NotNull(repeat);
        Assert.Equal(first.Files[download.DownloadId].RelativePath, repeat.Files[download.DownloadId].RelativePath);
        Assert.Equal(".mkv", Path.GetExtension(first.Files[download.DownloadId].RelativePath));
        var strictUnicode = new UnicodeEncoding(false, false, true);

        foreach (var component in first.Files[download.DownloadId].RelativePath.Split('/'))
        {
            Assert.NotEmpty(strictUnicode.GetBytes(component));
            Assert.DoesNotContain('\uFFFD', component);
        }

        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(first);
        Assert.Equal(first.Files[download.DownloadId].RelativePath, LocalPathHelper.GetPlan(torrent)!.Files[download.DownloadId].RelativePath);
        AssertWindowsPathsFit(first, download.DownloadId);
    }

    [Theory]
    [InlineData(".aria2")]
    [InlineData(".rdt-owner")]
    public void ShortenedFlatName_CollidingControlFile_IsLeftUntouchedAndAlternativeIsStable(String occupiedSuffix)
    {
        var name = new String('F', 260) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var settings = Settings();
        var fs = new MockFileSystem();
        var original = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        Assert.NotNull(original);
        var occupied = LocalPathHelper.GetFilePath(original, download.DownloadId) + occupiedSuffix;
        fs.AddFile(occupied, new("Existing unrelated control file"));

        var alternative = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        var repeat = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(alternative);
        Assert.NotNull(repeat);
        Assert.NotEqual(original.Files[download.DownloadId].RelativePath, alternative.Files[download.DownloadId].RelativePath);
        Assert.Equal(alternative.Files[download.DownloadId].RelativePath, repeat.Files[download.DownloadId].RelativePath);
        Assert.Equal("Existing unrelated control file", fs.File.ReadAllText(occupied));
        Assert.Single(fs.AllFiles);
        AssertWindowsPathsFit(alternative, download.DownloadId);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".aria2")]
    public void NestedParent_ReservedBeforeItsFileStarts_CannotBeOccupiedBySiblingDataOrControl(String parentSuffix)
    {
        var parentName = "Episode.mkv" + parentSuffix;
        var torrent = Torrent("Pack", "Episode.mkv", parentName + "/English.srt");
        var data = Download(torrent, "Episode.mkv");
        var nested = Download(torrent, "English.srt");
        var fs = new MockFileSystem();
        var settings = Settings();

        var first = LocalPathHelper.CreateOrExtendPlan(torrent, data, settings, [], fs);
        Assert.NotNull(first);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(first);
        var final = LocalPathHelper.CreateOrExtendPlan(torrent, nested, settings, [], fs);

        Assert.NotNull(final);
        var dataPath = LocalPathHelper.GetFilePath(final, data.DownloadId);
        var nestedPath = LocalPathHelper.GetFilePath(final, nested.DownloadId);
        var nestedParent = Path.GetDirectoryName(nestedPath)!;
        Assert.Equal(parentName, Path.GetFileName(nestedParent));

        Assert.DoesNotContain(nestedParent,
                              new[]
                              {
                                  dataPath, dataPath + ".aria2", dataPath + LocalPathHelper.OwnerSuffix
                              });

        LocalPathHelper.PrepareFile(final, data.DownloadId, fs);
        LocalPathHelper.PrepareFile(final, nested.DownloadId, fs);
        fs.AddFile(dataPath, new("Video"));
        fs.AddFile(nestedPath, new("Nested subtitle"));
        LocalPathHelper.DeleteFiles(final, fs, data.DownloadId);
        Assert.Equal("Nested subtitle", fs.File.ReadAllText(nestedPath));
        Assert.True(fs.Directory.Exists(nestedParent));
        AssertWindowsPathsFit(final, data.DownloadId);
        AssertWindowsPathsFit(final, nested.DownloadId);
    }

    [Fact]
    public void OneCharacterWrapper_WithLongFilenameAndExistingDirectory_HasSpaceForUniqueAlternative()
    {
        var filename = new String('F', 240) + ".mkv";
        var torrent = Torrent("A", filename, "English.srt");
        var download = Download(torrent, filename);
        var fs = new MockFileSystem();
        var settings = Settings();
        var sentinel = Path.Combine(settings.DownloadPath, Category, "A", "unrelated.txt");
        fs.AddFile(sentinel, new("Existing folder is not ours"));

        var first = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        var repeat = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(first);
        Assert.NotNull(repeat);
        Assert.NotEqual("A", first.Directory);
        Assert.Equal(first.Directory, repeat.Directory);
        Assert.Equal(first.Files[download.DownloadId].RelativePath, repeat.Files[download.DownloadId].RelativePath);
        Assert.Equal("Existing folder is not ours", fs.File.ReadAllText(sentinel));
        Assert.Single(fs.AllFiles);
        AssertWindowsPathsFit(first, download.DownloadId);
    }

    [Fact]
    public void LaterInventoryAddsParentNamedLikeExistingData_RenamesOnlyNewParent()
    {
        var torrent = Torrent("Pack", "Extras", "Episode.mkv");
        var existing = Download(torrent, "Extras");
        var fs = new MockFileSystem();
        var settings = Settings();
        var initial = LocalPathHelper.CreateOrExtendPlan(torrent, existing, settings, [], fs);
        Assert.NotNull(initial);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(initial);
        LocalPathHelper.PrepareFile(initial, existing.DownloadId, fs);
        var existingPath = LocalPathHelper.GetFilePath(initial, existing.DownloadId);
        fs.AddFile(existingPath, new("Existing owned data"));

        torrent.RdFiles = JsonSerializer.Serialize(new[]
        {
            new DebridClientFile
            {
                Id = 1,
                Path = "Extras",
                Selected = true
            },
            new DebridClientFile
            {
                Id = 2,
                Path = "Episode.mkv",
                Selected = true
            },
            new DebridClientFile
            {
                Id = 3,
                Path = "Extras/bonus.mkv",
                Selected = true
            }
        });

        var added = Download(torrent, "bonus.mkv");

        var extended = LocalPathHelper.CreateOrExtendPlan(torrent, added, settings, [], fs);

        Assert.NotNull(extended);
        var addedPath = LocalPathHelper.GetFilePath(extended, added.DownloadId);
        Assert.Equal(existingPath, LocalPathHelper.GetFilePath(extended, existing.DownloadId));
        Assert.NotEqual(existingPath, Path.GetDirectoryName(addedPath));
        Assert.Equal("Existing owned data", fs.File.ReadAllText(existingPath));
        LocalPathHelper.PrepareFile(extended, added.DownloadId, fs);
        fs.AddFile(addedPath, new("New nested file"));
        LocalPathHelper.DeleteFiles(extended, fs, added.DownloadId);
        Assert.Equal("Existing owned data", fs.File.ReadAllText(existingPath));
        AssertWindowsPathsFit(extended, existing.DownloadId);
        AssertWindowsPathsFit(extended, added.DownloadId);
    }

    [Fact]
    public void CaseOnlyNestedParents_WithSameLongChildDirectory_ReceiveDistinctStableWindowsPaths()
    {
        var nested = new String('N', 160);
        var firstName = new String('F', 170) + ".mkv";
        var secondName = new String('S', 170) + ".mkv";
        var torrent = Torrent("Pack", "A/" + nested + "/" + firstName, "a/" + nested + "/" + secondName);
        var firstDownload = Download(torrent, firstName);
        var secondDownload = Download(torrent, secondName);
        var fs = new MockFileSystem();
        var settings = Settings();
        var first = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, settings, [], fs);
        Assert.NotNull(first);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(first);

        var final = LocalPathHelper.CreateOrExtendPlan(torrent, secondDownload, settings, [], fs);

        Assert.NotNull(final);
        Assert.Equal(first.Files[firstDownload.DownloadId].RelativePath, final.Files[firstDownload.DownloadId].RelativePath);
        Assert.False(String.Equals(final.DirectoryPaths["A"], final.DirectoryPaths["a"], StringComparison.OrdinalIgnoreCase));

        Assert.False(String.Equals(Parent(final.Files[firstDownload.DownloadId].RelativePath),
                                   Parent(final.Files[secondDownload.DownloadId].RelativePath),
                                   StringComparison.OrdinalIgnoreCase));

        AssertWindowsPathsFit(final, firstDownload.DownloadId);
        AssertWindowsPathsFit(final, secondDownload.DownloadId);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(final);

        Assert.Equal(final.Files[secondDownload.DownloadId].RelativePath,
                     LocalPathHelper.GetPlan(torrent)!.Files[secondDownload.DownloadId].RelativePath);
    }

    [Fact]
    public void LegacyVersionOne_259CharacterOwnerPath_RestoresAndRetriesWithoutRelocating()
    {
        var settings = Settings();

        // Keep the mapped root as the longest Windows root, independent of the CI
        // runner's temporary-directory length. This path belongs only to MockFileSystem.
        if (OperatingSystem.IsWindows())
        {
            settings.DownloadPath = @"C:\D";
        }

        var mappedRoot = settings.MappedPath + "\\" + Category;
        var legacyName = new String('L', 249 - mappedRoot.Length - 1 - ".mkv".Length) + ".mkv";
        var torrent = Torrent("Legacy", legacyName);
        var download = Download(torrent, legacyName);

        var plan = new LocalPathPlan
        {
            Version = 1,
            Client = DownloadClient.Aria2c,
            DownloadRoot = Path.Combine(settings.DownloadPath, Category),
            MappedRoot = mappedRoot,
            Aria2Root = mappedRoot,
            Directory = null,
            Files = new()
            {
                [download.DownloadId] = new()
                {
                    RelativePath = legacyName,
                    OriginalFileName = legacyName
                }
            }
        };

        // Use the actual experimental.1 shape, which has no DirectoryPaths property.
        var serialized = JsonSerializer.Serialize(new
        {
            plan.Version,
            plan.Client,
            plan.DownloadRoot,
            plan.MappedRoot,
            plan.Aria2Root,
            plan.Directory,
            plan.Files
        });

        torrent.LocalPathPlan = serialized;
        var fs = new MockFileSystem();
        LocalPathHelper.PrepareFile(plan, download.DownloadId, fs);
        var originalPath = LocalPathHelper.GetFilePath(plan, download.DownloadId);
        fs.AddFile(originalPath, new("Existing partial bytes"));
        fs.AddFile(originalPath + ".aria2", new("Existing resume state"));
        settings.MappedPath = @"Z:\changed";
        settings.DownloadPath = Path.Combine(Path.GetTempPath(), "changed-root");

        var restored = LocalPathHelper.GetPlan(torrent);
        var retry = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(restored);
        Assert.NotNull(retry);
        Assert.Equal(259, LocalPathHelper.GetMappedContentPath(restored).Length + LocalPathHelper.OwnerSuffix.Length);
        Assert.Equal(1, retry.Version);
        Assert.Equal(JsonSerializer.Serialize(plan), LocalPathHelper.SerializePlan(retry));
        Assert.Empty(retry.DirectoryPaths);
        Assert.Equal(originalPath, LocalPathHelper.GetFilePath(retry, download.DownloadId));
        Assert.Equal("Existing partial bytes", fs.File.ReadAllText(originalPath));
        Assert.Equal("Existing resume state", fs.File.ReadAllText(originalPath + ".aria2"));
    }

    [Fact]
    public void LongMultiFilePlan_RestartAndRetryKeepAssignmentsAndCleanupPreservesSiblingData()
    {
        var filename = new String('F', 235) + ".mkv";
        var torrent = Torrent(new('D', 180), filename, "English.srt");
        var firstDownload = Download(torrent, filename);
        var secondDownload = Download(torrent, "English.srt");
        var settings = Settings();
        var fs = new MockFileSystem();
        var first = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, settings, [], fs);
        Assert.NotNull(first);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(first);
        var planned = LocalPathHelper.CreateOrExtendPlan(torrent, secondDownload, settings, [], fs);
        Assert.NotNull(planned);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(planned);
        var firstPath = LocalPathHelper.GetFilePath(planned, firstDownload.DownloadId);
        var secondPath = LocalPathHelper.GetFilePath(planned, secondDownload.DownloadId);
        LocalPathHelper.PrepareFile(planned, firstDownload.DownloadId, fs);
        LocalPathHelper.PrepareFile(planned, secondDownload.DownloadId, fs);
        fs.AddFile(firstPath, new("Partial video"));
        fs.AddFile(firstPath + ".aria2", new("Resume state"));
        fs.AddFile(secondPath, new("Completed subtitle"));
        var sentinel = Path.Combine(planned.DownloadRoot, "another-job.mkv");
        fs.AddFile(sentinel, new("Another job must survive"));

        var restored = LocalPathHelper.GetPlan(torrent);
        Assert.NotNull(restored);
        LocalPathHelper.PrepareFile(restored, firstDownload.DownloadId, fs);
        Assert.Equal("Partial video", fs.File.ReadAllText(firstPath));
        Assert.Equal("Resume state", fs.File.ReadAllText(firstPath + ".aria2"));

        LocalPathHelper.DeleteFiles(restored, fs, firstDownload.DownloadId);
        Assert.False(fs.File.Exists(firstPath));
        Assert.False(fs.File.Exists(firstPath + ".aria2"));
        Assert.True(fs.File.Exists(firstPath + LocalPathHelper.OwnerSuffix));
        Assert.Equal("Completed subtitle", fs.File.ReadAllText(secondPath));
        settings.DownloadPath = Path.Combine(Path.GetTempPath(), "new-settings-after-restart");
        var retried = LocalPathHelper.CreateOrExtendPlan(torrent, firstDownload, settings, [], fs);
        Assert.NotNull(retried);
        Assert.Equal(firstPath, LocalPathHelper.GetFilePath(retried, firstDownload.DownloadId));
        LocalPathHelper.PrepareFile(retried, firstDownload.DownloadId, fs);
        fs.AddFile(firstPath, new("Retried complete video"));

        LocalPathHelper.DeleteFiles(retried, fs);

        Assert.Equal("Another job must survive", fs.File.ReadAllText(sentinel));
        Assert.Equal([sentinel], fs.AllFiles.ToArray());
        Assert.True(fs.Directory.Exists(planned.DownloadRoot));
    }

    [Fact]
    public void ImpossibleWindowsRoot_ThrowsBeforeAnyFilesystemOrPlanMutation()
    {
        var settings = Settings();
        settings.MappedPath = @"M:\" + new String('R', 230);
        var torrent = Torrent("Pack", "Episode.mkv", "English.srt");
        var download = Download(torrent, "Episode.mkv");
        var fs = new MockFileSystem();
        var existingDirectories = fs.AllDirectories.ToArray();

        Assert.Throws<PathTooLongException>(() => LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs));

        Assert.Null(torrent.LocalPathPlan);
        Assert.Empty(fs.AllFiles);
        Assert.Equal(existingDirectories, fs.AllDirectories.ToArray());
    }

    private static void AssertWindowsPathsFit(LocalPathPlan plan, Guid downloadId)
    {
        var relative = plan.Files[downloadId].RelativePath;

        foreach (var root in new[]
        {
            plan.MappedRoot, plan.Aria2Root
        })
        {
            var data = root.TrimEnd('\\', '/') + "\\" + relative;
            Assert.InRange(data.Length + LocalPathHelper.OwnerSuffix.Length, 1, NewWindowsPathLimit);
            Assert.InRange(data.Length + ".aria2".Length, 1, NewWindowsPathLimit);
        }

        Assert.All(relative.Split('/'), component => Assert.InRange(component.Length, 1, 255));
        Assert.InRange(Leaf(relative).Length + LocalPathHelper.OwnerSuffix.Length, 1, 255);
    }

    private static DbSettingsDownloadClient Settings() => new()
    {
        Client = DownloadClient.Aria2c,
        DownloadPath = PhysicalRoot,
        MappedPath = @"M:\A-longer-mapped-root-for-the-path-budget-regression-tests",
        Aria2cDownloadPath = @"R:\aria-downloads",
        CreateSubfolderForSingleFile = false,
        StripIndexerPrefix = true
    };

    private static Torrent Torrent(String name, params String[] fileNames) => new()
    {
        TorrentId = Guid.NewGuid(),
        Hash = Guid.NewGuid().ToString("N"),
        RdName = name,
        Category = Category,
        Type = DownloadType.Torrent,
        DownloadClient = DownloadClient.Aria2c,
        ClientKind = Provider.AllDebrid,
        LocalPathOptions = LocalPathHelper.FlattenSingleFile | LocalPathHelper.StripIndexerPrefix,
        RdFiles = JsonSerializer.Serialize(fileNames.Select((path, index) => new DebridClientFile
        {
            Id = index + 1,
            Path = path,
            Selected = true,
            Bytes = 1024
        }))
    };

    private static Download Download(Torrent torrent, String name)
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

    private static String Leaf(String path) => path.Replace('\\', '/').Split('/').Last();
    private static String Parent(String path) => path[..path.LastIndexOf('/')];
}
