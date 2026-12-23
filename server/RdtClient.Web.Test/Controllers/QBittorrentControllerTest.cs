using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Models.QBittorrent;
using RdtClient.Service.Services;
using RdtClient.Web.Controllers;

namespace RdtClient.Web.Test.Controllers;

public class QBittorrentControllerTest
{
    private readonly QBittorrentController _controller;
    private readonly Mock<QBittorrent> _qBittorrentMock;
    private readonly TestSettings _settings;
    private readonly Mock<Torrents> _torrentsMock;

    public QBittorrentControllerTest()
    {
        _settings = new();
        _qBittorrentMock = new(new Mock<ILogger<QBittorrent>>().Object, _settings, null!, null!, null!, new TorrentRunnerState(), new PremiumizeProgressTracker());
        _torrentsMock = new(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, _settings, new TorrentRunnerState());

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
}
