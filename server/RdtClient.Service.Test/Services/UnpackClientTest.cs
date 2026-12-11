using System.IO.Compression;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class UnpackClientTest : IDisposable
{
    private const String TorrentName = "My.Torrent";

    private readonly String _root = Path.Combine(Path.GetTempPath(), "rdt-unpack-" + Guid.NewGuid().ToString("N"));

    public UnpackClientTest()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // ignore
        }
    }

    private static Byte[] RandomBytes(Int32 size)
    {
        var bytes = new Byte[size];
        new Random(size).NextBytes(bytes);

        return bytes;
    }

    private String CreateZip(String fileName, params (String Name, Byte[] Content)[] entries)
    {
        var dir = Path.Combine(_root, TorrentName);
        Directory.CreateDirectory(dir);

        var zipPath = Path.Combine(dir, fileName);

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(content);
        }

        return zipPath;
    }

    private UnpackClient CreateClient(String fileName, Provider? provider = null, String hash = "", DownloadType type = DownloadType.Torrent)
    {
        var torrent = new Torrent
        {
            RdName = TorrentName,
            ClientKind = provider,
            Hash = hash,
            Type = type
        };

        var download = new Download
        {
            Torrent = torrent,
            Link = $"https://example.com/{fileName}",
            FileName = fileName
        };

        return new(download, _root);
    }

    private static async Task WaitUntilFinished(UnpackClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (!client.Finished && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(client.Finished, "Unpack did not finish in time");
    }

    [Fact]
    public async Task Start_Zip_ExtractsFilesReportsFullProgressAndDeletesArchive()
    {
        var content1 = RandomBytes(150_000);
        var content2 = RandomBytes(300_000);

        var zipPath = CreateZip("archive.zip", ("a.bin", content1), ("sub/b.bin", content2));

        var client = CreateClient("archive.zip");

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(100, client.Progess);

        // Entries are not prefixed with the torrent name, so they land in a folder with that name.
        var extractDir = Path.Combine(_root, TorrentName);

        Assert.Equal(content1, await File.ReadAllBytesAsync(Path.Combine(extractDir, "a.bin")));
        Assert.Equal(content2, await File.ReadAllBytesAsync(Path.Combine(extractDir, "sub", "b.bin")));
        Assert.False(File.Exists(zipPath));
    }

    [Fact]
    public async Task Start_ZipWithTorrentNamePrefix_ExtractsIntoDestination()
    {
        var content = RandomBytes(10_000);

        CreateZip("archive.zip", ($"{TorrentName}/a.bin", content));

        var client = CreateClient("archive.zip");

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(100, client.Progess);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root, TorrentName, "a.bin")));
    }

    [Fact]
    public async Task Start_Zip_ReportsTheBytesExtracted()
    {
        CreateZip("archive.zip", ("movie.mkv", RandomBytes(3 * 1024 * 1024 + 17)), ("Subs/en.srt", RandomBytes(1000)));

        var client = CreateClient("archive.zip");

        Assert.Equal(0, client.BytesTotal);

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(3 * 1024 * 1024 + 17 + 1000, client.BytesTotal);
        Assert.Equal(client.BytesTotal, client.BytesDone);
    }

    [Fact]
    public async Task Start_ZipWithEntryOutsideTheDestination_SetsErrorAndWritesNothingOutside()
    {
        CreateZip("archive.zip", ("ok.txt", RandomBytes(10)), ("../../escaped.txt", RandomBytes(10)));

        var client = CreateClient("archive.zip");

        client.Start();
        await WaitUntilFinished(client);

        Assert.NotNull(client.Error);
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_root, TorrentName, "../../escaped.txt"))));
    }

    [Fact]
    public async Task Start_DirectDownloadMultiPartRar_DeletesEveryVolume()
    {
        // The other volumes of a direct download are downloads of their own, which nothing else removes.
        var dir = Path.Combine(_root, TorrentName);
        ZipFile.ExtractToDirectory(TestData("split-rar.zip"), dir);

        var first = Path.Combine(dir, "split.rar");
        var second = Path.Combine(dir, "split.r00");

        Assert.True(File.Exists(first) && File.Exists(second));

        var client = CreateClient("split.rar", type: DownloadType.Ddl);

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(await File.ReadAllBytesAsync(TestData("payload.bin")), await File.ReadAllBytesAsync(Path.Combine(_root, TorrentName, "payload.bin")));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    private static String TestData(String name)
    {
        return Path.Combine(AppContext.BaseDirectory, "TestData", "Unpack", name);
    }

    private String CopyFixture(String fixture, String targetFileName)
    {
        var dir = Path.Combine(_root, TorrentName);
        Directory.CreateDirectory(dir);

        var target = Path.Combine(dir, targetFileName);
        File.Copy(TestData(fixture), target);

        return target;
    }

    [Fact]
    public async Task Start_Rar_ExtractsFileAndReportsFullProgress()
    {
        var archivePath = CopyFixture("single.rar", "single.rar");

        var client = CreateClient("single.rar");

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(100, client.Progess);
        Assert.Equal(await File.ReadAllBytesAsync(TestData("payload.bin")), await File.ReadAllBytesAsync(Path.Combine(_root, TorrentName, "payload.bin")));
        Assert.False(File.Exists(archivePath));
    }

    [Fact]
    public async Task Start_ZipContainingSplitRar_ExtractsInnerVolumesAndCleansUpTempDirectory()
    {
        // The outer zip holds split.rar + split.r00, which is the layout that triggers the temp directory flow.
        var archivePath = CopyFixture("split-rar.zip", "split-rar.zip");

        var client = CreateClient("split-rar.zip");

        client.Start();
        await WaitUntilFinished(client);

        var extractDir = Path.Combine(_root, TorrentName);

        Assert.Null(client.Error);
        Assert.Equal(100, client.Progess);
        Assert.Equal(await File.ReadAllBytesAsync(TestData("payload.bin")), await File.ReadAllBytesAsync(Path.Combine(extractDir, "payload.bin")));
        Assert.False(File.Exists(archivePath));
        Assert.Empty(Directory.GetDirectories(extractDir));
    }

    [Fact]
    public async Task Start_TorBoxZipWithHashDirectory_MovesContentsOutOfHashDirectory()
    {
        const String hash = "abc123hash";

        var content1 = RandomBytes(5_000);
        var content2 = RandomBytes(7_000);

        CreateZip("archive.zip", ($"{hash}/Inner/a.bin", content1), ($"{hash}/Inner/sub/b.bin", content2));

        var client = CreateClient("archive.zip", Provider.TorBox, hash);

        client.Start();
        await WaitUntilFinished(client);

        var extractDir = Path.Combine(_root, TorrentName);

        Assert.Null(client.Error);
        Assert.Equal(100, client.Progess);
        Assert.Equal(content1, await File.ReadAllBytesAsync(Path.Combine(extractDir, "a.bin")));
        Assert.Equal(content2, await File.ReadAllBytesAsync(Path.Combine(extractDir, "sub", "b.bin")));
        Assert.False(Directory.Exists(Path.Combine(extractDir, hash)));
    }

    [Fact]
    public async Task Start_ArchiveDoesNotExist_FinishesWithoutErrorOrProgress()
    {
        var client = CreateClient("missing.zip");

        client.Start();
        await WaitUntilFinished(client);

        Assert.Null(client.Error);
        Assert.Equal(0, client.Progess);
    }

    [Fact]
    public async Task Start_CorruptArchive_SetsErrorAndFinishes()
    {
        var dir = Path.Combine(_root, TorrentName);
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, "bad.zip"), RandomBytes(2_000));

        var client = CreateClient("bad.zip");

        client.Start();
        await WaitUntilFinished(client);

        Assert.NotNull(client.Error);
        Assert.NotEqual(100, client.Progess);
    }

    [Fact]
    public void Start_TorrentWithoutName_SetsErrorAndFinishes()
    {
        var download = new Download
        {
            Torrent = new(),
            Link = "https://example.com/a.zip",
            FileName = "a.zip"
        };

        var client = new UnpackClient(download, _root);

        client.Start();

        Assert.True(client.Finished);
        Assert.NotNull(client.Error);
    }

    [Fact]
    public void Constructor_DownloadWithoutTorrent_Throws()
    {
        Assert.ThrowsAny<Exception>(() => new UnpackClient(new(), _root));
    }

    [Fact]
    public async Task Cancel_BeforeStart_DoesNotExtract()
    {
        var zipPath = CreateZip("archive.zip", ("a.bin", RandomBytes(10_000)));

        var client = CreateClient("archive.zip");

        client.Cancel();
        client.Start();

        await Task.Delay(300);

        Assert.True(File.Exists(zipPath));
        Assert.Equal(0, client.Progess);
    }
}
