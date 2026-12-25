using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.QBittorrent;
using RdtClient.Service.Services;
using RdtClient.Web.Controllers;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Web.Test.Controllers;

public class QBittorrentControllerTest
{
    private readonly QBittorrentController _controller;
    private readonly Mock<QBittorrent> _qBittorrentMock;
    private readonly TestSettings _settings;
    private readonly Mock<ITorrentData> _torrentDataMock;
    private readonly Mock<Torrents> _torrentsMock;

    public QBittorrentControllerTest()
    {
        _settings = new();
        _torrentDataMock = new();
        _torrentsMock = new(null!, _torrentDataMock.Object, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, _settings, new TorrentRunnerState());
        _qBittorrentMock = new(new Mock<ILogger<QBittorrent>>().Object, _settings, null!, _torrentsMock.Object, null!, new TorrentRunnerState(), new PremiumizeProgressTracker());

        _controller = new(new Mock<ILogger<QBittorrentController>>().Object,
                          _qBittorrentMock.Object,
                          new Mock<IHttpClientFactory>().Object,
                          _settings,
                          _torrentsMock.Object);

        _controller.ControllerContext = new()
        {
            HttpContext = new DefaultHttpContext()
        };
    }

    [Theory]
    [InlineData("http", "", "/", false)]
    [InlineData("https", "/rdt", "/rdt", true)]
    public async Task AuthLoginPost_AuthenticationDisabled_ReturnsSessionCookie(String scheme, String pathBase, String path, Boolean secure)
    {
        _settings.Current.General.AuthenticationType = RdtClient.Data.Enums.AuthenticationType.None;
        _controller.Request.Scheme = scheme;
        _controller.Request.PathBase = pathBase;

        var result = await _controller.AuthLoginPost(new());

        Assert.Equal("Ok.", Assert.IsType<ContentResult>(result).Content);
        var cookie = Assert.Single(_controller.Response.GetTypedHeaders().SetCookie);
        Assert.Equal("SID", cookie.Name.ToString());
        Assert.False(String.IsNullOrEmpty(cookie.Value.ToString()));
        Assert.True(cookie.HttpOnly);
        Assert.Equal(secure, cookie.Secure);
        Assert.Equal(path, cookie.Path.ToString());
        Assert.Null(cookie.Expires);
        Assert.False(_controller.User.Identity?.IsAuthenticated == true);
    }

    [Fact]
    public async Task AuthLogin_AuthenticationReEnabled_RejectsAnonymousSidWithoutCredentials()
    {
        _settings.Current.General.AuthenticationType = RdtClient.Data.Enums.AuthenticationType.None;
        await _controller.AuthLogin(new());
        var cookie = Assert.Single(_controller.Response.GetTypedHeaders().SetCookie);

        _settings.Current.General.AuthenticationType = RdtClient.Data.Enums.AuthenticationType.UserNamePassword;
        _controller.ControllerContext.HttpContext = new DefaultHttpContext();
        _controller.Request.Headers.Cookie = $"SID={cookie.Value}";

        var result = await _controller.AuthLogin(new());

        Assert.Equal("Fails.", Assert.IsType<ContentResult>(result).Content);
        Assert.False(_controller.Response.Headers.ContainsKey("Set-Cookie"));
    }

    [Fact]
    public async Task TorrentsInfo_FilterAll_DoesNotFilterOutResults()
    {
        // Arrange
        _qBittorrentMock.Setup(q => q.TorrentInfo())
                        .ReturnsAsync(new List<TorrentInfo>
                        {
                            new()
                            {
                                Hash = "hash1",
                                State = "pausedUP",
                                Progress = 1f
                            }
                        });

        // Act
        var result = await _controller.TorrentsInfo(new()
        {
            Filter = "all",
            Hashes = "hash1"
        });

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsAssignableFrom<IList<TorrentInfo>>(okResult.Value);
        Assert.Single(payload);
        Assert.Equal("hash1", payload[0].Hash);
    }

    [Fact]
    public async Task TorrentsInfo_FilterCompleted_MatchesPausedUploadTorrents()
    {
        // Arrange
        _qBittorrentMock.Setup(q => q.TorrentInfo())
                        .ReturnsAsync(new List<TorrentInfo>
                        {
                            new()
                            {
                                Hash = "hash1",
                                State = "pausedUP",
                                Progress = 1f
                            },
                            new()
                            {
                                Hash = "hash2",
                                State = "downloading",
                                Progress = 0.4f
                            }
                        });

        // Act
        var result = await _controller.TorrentsInfo(new()
        {
            Filter = "completed"
        });

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsAssignableFrom<IList<TorrentInfo>>(okResult.Value);
        Assert.Single(payload);
        Assert.Equal("hash1", payload[0].Hash);
    }

    [Fact]
    public async Task TorrentsAdd_TorrentStaysQueued_ReturnsOkAfterWaitLimit()
    {
        // Arrange
        _controller.AddWaitLimit = TimeSpan.FromMilliseconds(100);
        SetupMagnet("magnet:?xt=1");

        // Act
        var result = await _controller.TorrentsAdd(new()
                                      {
                                          Urls = "magnet:?xt=1"
                                      })
                                      .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.IsType<OkResult>(result);
    }

    [Fact]
    public async Task TorrentsAdd_ClientDisconnects_StopsWaitingAndAddsTheOtherTorrents()
    {
        // Arrange
        using var requestAborted = new CancellationTokenSource();
        _controller.HttpContext.RequestAborted = requestAborted.Token;

        var first = SetupMagnet("magnet:?xt=1");
        SetupMagnet("magnet:?xt=2");

        _torrentDataMock.Setup(t => t.GetById(first.TorrentId)).Callback(() => requestAborted.Cancel()).ReturnsAsync(first);

        // Act
        await _controller.TorrentsAdd(new()
                         {
                             Urls = "magnet:?xt=1\nmagnet:?xt=2"
                         })
                         .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        _torrentDataMock.Verify(t => t.GetById(first.TorrentId), Times.Once);
        _torrentsMock.Verify(t => t.AddMagnetToDebridQueue("magnet:?xt=2", It.IsAny<Torrent>()), Times.Once);
    }

    [Fact]
    public async Task TorrentsAdd_QueuedTorrentFails_ReturnsFails()
    {
        // Arrange
        var torrent = SetupMagnet("magnet:?xt=1");

        _torrentDataMock.SetupSequence(t => t.GetById(torrent.TorrentId))
                        .ReturnsAsync(torrent)
                        .ReturnsAsync(new Torrent
                        {
                            TorrentId = torrent.TorrentId,
                            RdStatus = TorrentStatus.Error
                        });

        // Act
        var result = await _controller.TorrentsAdd(new()
        {
            Urls = "magnet:?xt=1"
        });

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result);
        Assert.Equal("Fails.", okResult.Value);
    }

    [Fact]
    public async Task TorrentsAddPost_FileAndUrlStayQueued_ShareOneWaitLimit()
    {
        // Arrange
        _controller.AddWaitLimit = TimeSpan.FromMilliseconds(1500);

        var fileTorrent = SetupTorrent();
        _torrentsMock.Setup(t => t.AddFileToDebridQueue(It.IsAny<Byte[]>(), It.IsAny<Torrent>())).ReturnsAsync(fileTorrent);

        var urlTorrent = SetupMagnet("magnet:?xt=1");

        _controller.Request.Form = new FormCollection(null,
                                                      new FormFileCollection
                                                      {
                                                          new FormFile(new MemoryStream([1]), 0, 1, "torrents", "test.torrent")
                                                      });

        // Act
        var result = await _controller.TorrentsAddPost(new()
                                      {
                                          Urls = "magnet:?xt=1"
                                      })
                                      .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.IsType<OkResult>(result);

        // The file used up the limit, so the magnet is checked once and not waited for.
        _torrentDataMock.Verify(t => t.GetById(urlTorrent.TorrentId), Times.Once);
    }

    private Torrent SetupMagnet(String magnetLink)
    {
        var torrent = SetupTorrent();

        _torrentsMock.Setup(t => t.AddMagnetToDebridQueue(magnetLink, It.IsAny<Torrent>())).ReturnsAsync(torrent);

        return torrent;
    }

    private Torrent SetupTorrent()
    {
        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            RdStatus = TorrentStatus.Queued
        };

        _torrentDataMock.Setup(t => t.GetById(torrent.TorrentId)).ReturnsAsync(torrent);

        return torrent;
    }
}
