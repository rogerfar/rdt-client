using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class PosixLocalPathRegressionTests
{
    [Fact]
    public void FlatCjkFilename_ReservesOwnerBytes_AndCreatesRealMarkerOnPosix()
    {
        var root = Path.Combine(Path.GetTempPath(), "rdt-utf8-" + Guid.NewGuid().ToString("N"));
        var name = new String('中', 81) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var settings = Settings(root);

        // A POSIX mapped root exercises byte planning even on the Windows test runner.
        settings.MappedPath = "/downloads";
        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(247, Encoding.UTF8.GetByteCount(name));
        Assert.Equal(257, Encoding.UTF8.GetByteCount(name + LocalPathHelper.OwnerSuffix));
        Assert.NotEqual(name, plan.Files[download.DownloadId].RelativePath);
        AssertPathsFit(plan);

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            LocalPathHelper.PrepareFile(plan, download.DownloadId, new FileSystem());
            var marker = LocalPathHelper.GetFilePath(plan, download.DownloadId) + LocalPathHelper.OwnerSuffix;
            Assert.Equal(download.DownloadId.ToString("N"), File.ReadAllText(marker));
            LocalPathHelper.DeleteFiles(plan, new FileSystem());
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void UnicodeWrapperAndNestedParent_RespectByteCaps_AndRemainSharedAfterExtension()
    {
        var parent = String.Concat(Enumerable.Repeat("😀", 90));
        var name = new String('界', 100) + ".mkv";
        var torrent = Torrent(new('中', 100), parent + "/" + name, parent + "/English.srt");
        var first = Download(torrent, name);
        var second = Download(torrent, "English.srt");
        var fs = new MockFileSystem();
        var settings = Settings("/downloads");

        var initial = LocalPathHelper.CreateOrExtendPlan(torrent, first, settings, [], fs);
        Assert.NotNull(initial);
        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(initial);
        var extended = LocalPathHelper.CreateOrExtendPlan(torrent, second, settings, [], fs);

        Assert.NotNull(extended);
        Assert.NotEqual(torrent.RdName, extended.Directory);
        Assert.NotEqual(parent, extended.DirectoryPaths[parent]);
        Assert.Equal(initial.Files[first.DownloadId].RelativePath, extended.Files[first.DownloadId].RelativePath);
        Assert.Equal(Parent(extended.Files[first.DownloadId].RelativePath), Parent(extended.Files[second.DownloadId].RelativePath));
        Assert.Equal(3, extended.Files[first.DownloadId].RelativePath.Split('/').Length);
        AssertPathsFit(extended);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("mapped")]
    [InlineData("aria2")]
    public void LongestPosixRoot_ControlsFullByteBudget_AlongsideWindowsCharacterBudget(String rootKind)
    {
        // Every root component fits NAME_MAX, but the complete root consumes 3,856 bytes.
        var posixRoot = "/" + String.Join('/', Enumerable.Repeat(new String('中', 80), 16));
        var settings = Settings(@"C:\Downloads");
        settings.MappedPath = @"M:\Downloads";
        settings.Aria2cDownloadPath = @"R:\Downloads";
        SetRoot(settings, rootKind, posixRoot);
        var name = new String('界', 80) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.True(Encoding.UTF8.GetByteCount(posixRoot + "/" + name + LocalPathHelper.OwnerSuffix) > 4095);
        Assert.NotEqual(name, plan.Files[download.DownloadId].RelativePath);
        AssertPathsFit(plan);
    }

    [Fact]
    public void LongPosixRoot_JointlyBudgetsWrapperNestedParentsAndLeafInBytes()
    {
        var root = "/" + String.Join('/', Enumerable.Repeat(new String('中', 80), 16));
        var parent = String.Concat(Enumerable.Repeat("😀", 90));
        var name = new String('界', 100) + ".mkv";
        var torrent = Torrent(new('中', 100), parent + "/" + name, parent + "/English.srt");
        var download = Download(torrent, name);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(root), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.Equal(3, plan.Files[download.DownloadId].RelativePath.Split('/').Length);
        AssertPathsFit(plan);
        Assert.Equal(".mkv", Path.GetExtension(plan.Files[download.DownloadId].RelativePath));
    }

    [Fact]
    public void SupplementaryCharactersAndUnicodeExtension_ArePreservedAtScalarBoundaries()
    {
        var name = String.Concat(Enumerable.Repeat("😀", 100)) + ".字幕";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);

        var plan = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings("/downloads"), [], new MockFileSystem());

        Assert.NotNull(plan);
        Assert.NotEqual(name, plan.Files[download.DownloadId].RelativePath);
        Assert.EndsWith(".字幕", plan.Files[download.DownloadId].RelativePath);
        AssertPathsFit(plan);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".aria2")]
    [InlineData(".rdt-owner")]
    public void ByteSizedCollisionSuffix_StaysWithinComponentBudget_AndDoesNotTouchExistingFile(String occupiedSuffix)
    {
        var name = new String('中', 80) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var settings = Settings("/downloads");
        var fs = new MockFileSystem();
        var original = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        Assert.NotNull(original);
        var occupied = LocalPathHelper.GetFilePath(original, download.DownloadId) + occupiedSuffix;
        fs.AddFile(occupied, new("unrelated"));

        var alternative = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);
        var repeated = LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs);

        Assert.NotNull(alternative);
        Assert.NotNull(repeated);
        Assert.NotEqual(name, alternative.Files[download.DownloadId].RelativePath);
        Assert.Equal(alternative.Files[download.DownloadId].RelativePath, repeated.Files[download.DownloadId].RelativePath);
        AssertPathsFit(alternative);
        LocalPathHelper.PrepareFile(alternative, download.DownloadId, fs);
        LocalPathHelper.DeleteFiles(alternative, fs);
        Assert.Equal("unrelated", fs.File.ReadAllText(occupied));

        // MockFileSystem roots "/downloads" on the current drive when the tests run on Windows.
        Assert.Equal([fs.Path.GetFullPath(occupied)], fs.AllFiles.ToArray());
    }

    [Theory]
    [InlineData("download")]
    [InlineData("mapped")]
    [InlineData("aria2")]
    public void InvalidPosixRootComponent_IsRejectedBeforeFilesystemMutation(String rootKind)
    {
        var settings = Settings("/downloads");
        SetRoot(settings, rootKind, "/" + new String('中', 86));
        var torrent = Torrent("Display", "Episode.mkv");
        var download = Download(torrent, "Episode.mkv");
        var fs = new MockFileSystem();
        var directories = fs.AllDirectories.ToArray();

        Assert.Throws<PathTooLongException>(() => LocalPathHelper.CreateOrExtendPlan(torrent, download, settings, [], fs));

        Assert.Null(torrent.LocalPathPlan);
        Assert.Empty(fs.AllFiles);
        Assert.Equal(directories, fs.AllDirectories.ToArray());
    }

    [Fact]
    public void VersionOneFrozenPosixAssignment_PreservesLegacyCharacterOnlyValidation()
    {
        var name = new String('中', 81) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var plan = SavedPlan(download, name, 1);

        torrent.LocalPathPlan = LocalPathHelper.SerializePlan(plan);
        var restored = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings("/different"), [], new MockFileSystem());

        Assert.NotNull(restored);
        Assert.Equal("/downloads/" + name, LocalPathHelper.GetFilePath(restored, download.DownloadId));
        Assert.Equal(name, restored.Files[download.DownloadId].RelativePath);
        Assert.Equal(1, restored.Version);
    }

    [Fact]
    public void VersionTwoFrozenAssignment_RejectsInvalidBytesWithoutReassigning()
    {
        var name = new String('中', 81) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var plan = SavedPlan(download, name, 2);
        torrent.LocalPathPlan = JsonSerializer.Serialize(plan);
        var original = torrent.LocalPathPlan;
        var fs = new MockFileSystem();

        Assert.Throws<PathTooLongException>(() => LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings("/different"), [], fs));

        Assert.Equal(original, torrent.LocalPathPlan);
        Assert.Empty(fs.AllFiles);
    }

    [Fact]
    public void VersionTwoValidFrozenAssignment_IsReusedAfterSettingsChange()
    {
        var name = new String('中', 80) + ".mkv";
        var torrent = Torrent("Display", name);
        var download = Download(torrent, name);
        var plan = SavedPlan(download, name, 2);
        torrent.LocalPathPlan = JsonSerializer.Serialize(plan);

        var restored = LocalPathHelper.CreateOrExtendPlan(torrent, download, Settings(@"M:\changed"), [], new MockFileSystem());

        Assert.NotNull(restored);
        Assert.Equal(name, restored.Files[download.DownloadId].RelativePath);
        Assert.Equal("/downloads", restored.DownloadRoot);
        AssertPathsFit(restored);
    }

    private static void AssertPathsFit(LocalPathPlan plan)
    {
        var utf16 = new UnicodeEncoding(false, false, true);

        foreach (var file in plan.Files.Values)
        {
            var parts = file.RelativePath.Split('/');
            Assert.All(parts, part => Assert.NotEmpty(utf16.GetBytes(part)));

            foreach (var root in new[]
            {
                plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
            })
            {
                var path = root.TrimEnd('/', '\\') + "/" + file.RelativePath;
                var windows = root.StartsWith(@"\\") || root.StartsWith("//") || root.Length > 1 && root[1] == ':';

                foreach (var suffix in new[]
                {
                    "", ".aria2", LocalPathHelper.OwnerSuffix
                })
                {
                    if (windows)
                    {
                        Assert.InRange((path + suffix).Length, 1, 240);
                        Assert.All(parts, part => Assert.InRange(part.Length, 1, 255));
                        Assert.InRange((parts[^1] + suffix).Length, 1, 255);
                    }
                    else
                    {
                        Assert.InRange(Encoding.UTF8.GetByteCount(path + suffix), 1, 4095);
                        Assert.All(parts, part => Assert.InRange(Encoding.UTF8.GetByteCount(part), 1, 255));
                        Assert.InRange(Encoding.UTF8.GetByteCount(parts[^1] + suffix), 1, 255);
                    }
                }
            }
        }
    }

    private static LocalPathPlan SavedPlan(Download download, String name, Int32 version) => new()
    {
        Version = version,
        Client = DownloadClient.Aria2c,
        DownloadRoot = "/downloads",
        MappedRoot = "/downloads",
        Aria2Root = "/downloads",
        Files = new()
        {
            [download.DownloadId] = new()
            {
                RelativePath = name,
                OriginalFileName = name
            }
        }
    };

    private static void SetRoot(DbSettingsDownloadClient settings, String kind, String root)
    {
        switch (kind)
        {
            case "download":
                settings.DownloadPath = root;

                break;
            case "mapped":
                settings.MappedPath = root;

                break;
            case "aria2":
                settings.Aria2cDownloadPath = root;

                break;
        }
    }

    private static DbSettingsDownloadClient Settings(String root) => new()
    {
        Client = DownloadClient.Aria2c,
        DownloadPath = root,
        MappedPath = root,
        Aria2cDownloadPath = root,
        CreateSubfolderForSingleFile = false,
        StripIndexerPrefix = true
    };

    private static Torrent Torrent(String name, params String[] files) => new()
    {
        TorrentId = Guid.NewGuid(),
        RdName = name,
        Type = DownloadType.Torrent,
        DownloadClient = DownloadClient.Aria2c,
        LocalPathOptions = LocalPathHelper.FlattenSingleFile | LocalPathHelper.StripIndexerPrefix,
        RdFiles = JsonSerializer.Serialize(files.Select((path, index) => new DebridClientFile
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
            Link = "https://example.invalid/" + Uri.EscapeDataString(name),
            Path = "https://example.invalid/restricted/" + Uri.EscapeDataString(name)
        };

        torrent.Downloads.Add(download);

        return download;
    }

    private static String Parent(String path) => path[..path.LastIndexOf('/')];
}
