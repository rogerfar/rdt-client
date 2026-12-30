using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class DdlReleaseNameTest
{
    private const String ProtectedLink = "https://dl-protect.link/abc123";

    private readonly Mock<ITorrentData> _torrentData = new();

    private Torrents CreateTorrents()
    {
        return new(new Mock<ILogger<Torrents>>().Object,
                   _torrentData.Object,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   new TestSettings(),
                   new TorrentRunnerState());
    }

    private Torrent PastedLinks(String link, String rdName)
    {
        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Type = DownloadType.Ddl,
            IsFile = true,
            RdName = rdName
        };

        _torrentData.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);
        _torrentData.Setup(m => m.GetPayloadContent(torrent.TorrentId)).ReturnsAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(link)));

        return torrent;
    }

    private static Download File(String fileName)
    {
        return new()
        {
            DownloadId = Guid.NewGuid(),
            FileName = fileName
        };
    }

    [Theory]
    [InlineData(ProtectedLink, "dl-protect")]
    [InlineData("https://1fichier.com/?abc123", "1fichier")]
    public async Task NamesTheItemAfterTheFileWhenOnlyTheHostNamedIt(String link, String host)
    {
        var torrent = PastedLinks(link, host);
        var download = File("Movie.2026.1080p-GRP.mkv");
        download.Torrent = new() { RdName = host };

        await CreateTorrents().UseFileNameAsReleaseName(torrent, download);

        Assert.Equal("Movie.2026.1080p-GRP", torrent.RdName);
        Assert.Equal("Movie.2026.1080p-GRP", download.Torrent.RdName);
        _torrentData.Verify(m => m.UpdateRdName(torrent.TorrentId, "Movie.2026.1080p-GRP"), Times.Once);
    }

    [Fact]
    public async Task KeepsATypedName()
    {
        var torrent = PastedLinks(ProtectedLink, "My Movie");

        await CreateTorrents().UseFileNameAsReleaseName(torrent, File("Movie.2026.mkv"));

        AssertKept(torrent, "My Movie");
    }

    [Fact]
    public async Task KeepsTheTitleOfAPost()
    {
        var torrent = PastedLinks(ProtectedLink, "dl-protect");
        torrent.IsFile = false;

        await CreateTorrents().UseFileNameAsReleaseName(torrent, File("Movie.2026.mkv"));

        AssertKept(torrent, "dl-protect");
    }

    [Fact]
    public async Task KeepsTheNameOnceADownloadHasStarted()
    {
        var torrent = PastedLinks(ProtectedLink, "dl-protect");
        torrent.Downloads = [new() { DownloadStarted = DateTimeOffset.UtcNow }];

        await CreateTorrents().UseFileNameAsReleaseName(torrent, File("Movie.2026.mkv"));

        AssertKept(torrent, "dl-protect");
    }

    [Fact]
    public async Task KeepsTheNameWhenNoSourceNamesTheFile()
    {
        var torrent = PastedLinks(ProtectedLink, "dl-protect");
        var download = File("");
        download.FileName = $"dl-{download.DownloadId:N}";

        await CreateTorrents().UseFileNameAsReleaseName(torrent, download);

        AssertKept(torrent, "dl-protect");
    }

    [Fact]
    public async Task OnlyTheFirstFileNamesTheItem()
    {
        var torrent = PastedLinks(ProtectedLink, "dl-protect");
        var torrents = CreateTorrents();

        await torrents.UseFileNameAsReleaseName(torrent, File("Show.S01E01.mkv"));
        await torrents.UseFileNameAsReleaseName(torrent, File("Show.S01E02.mkv"));

        Assert.Equal("Show.S01E01", torrent.RdName);
        _torrentData.Verify(m => m.UpdateRdName(It.IsAny<Guid>(), It.IsAny<String>()), Times.Once);
    }

    [Fact]
    public async Task AFailedRenameDoesNotThrow()
    {
        var torrent = PastedLinks(ProtectedLink, "dl-protect");
        _torrentData.Setup(m => m.UpdateRdName(torrent.TorrentId, It.IsAny<String>())).ThrowsAsync(new InvalidOperationException("database is locked"));

        await CreateTorrents().UseFileNameAsReleaseName(torrent, File("Movie.2026.mkv"));

        Assert.Equal("dl-protect", torrent.RdName);
    }

    private void AssertKept(Torrent torrent, String name)
    {
        Assert.Equal(name, torrent.RdName);
        _torrentData.Verify(m => m.UpdateRdName(It.IsAny<Guid>(), It.IsAny<String>()), Times.Never);
    }
}
