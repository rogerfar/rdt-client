using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Web.Controllers;

namespace RdtClient.Web.Test.Controllers;

public class TorrentsControllerMagnetTest
{
    private const String Hash = "E8B8642C37D3D7E6F7D0540B7153A9E47379682F";
    private const String ValidMagnetLink = $"magnet:?xt=urn:btih:{Hash}&dn=test";

    private readonly TorrentsController _controller;
    private readonly Mock<Torrents> _torrentsMock;

    public TorrentsControllerMagnetTest()
    {
        _torrentsMock = new(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new TestSettings(), new TorrentRunnerState());
        _controller = new(Mock.Of<ILogger<TorrentsController>>(), _torrentsMock.Object, null!, Mock.Of<IRateLimitCoordinator>(), new PremiumizeProgressTracker());
    }

    public static TheoryData<String> InvalidMagnetLinks =>
    [
        Hash,
        "https://example.com/test.torrent",
        "magnet:?dn=test"
    ];

    [Theory]
    [MemberData(nameof(InvalidMagnetLinks))]
    public async Task CheckFilesMagnet_InvalidMagnetLink_ReturnsBadRequest(String magnetLink)
    {
        // Act
        var result = await _controller.CheckFilesMagnet(new()
        {
            MagnetLink = magnetLink
        });

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Invalid magnet link", badRequest.Value);
        _torrentsMock.Verify(t => t.GetAvailableFiles(It.IsAny<String>()), Times.Never);
    }

    [Fact]
    public async Task CheckFilesMagnet_ValidMagnetLink_ReturnsAvailableFiles()
    {
        // Arrange
        IList<DebridClientAvailableFile> files =
        [
            new()
            {
                Filename = "test.mkv"
            }
        ];

        _torrentsMock.Setup(t => t.GetAvailableFiles(Hash)).ReturnsAsync(files);

        // Act
        var result = await _controller.CheckFilesMagnet(new()
        {
            MagnetLink = ValidMagnetLink
        });

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Same(files, ok.Value);
    }

    [Theory]
    [MemberData(nameof(InvalidMagnetLinks))]
    public async Task VerifyRegex_InvalidMagnetLink_ReturnsBadRequest(String magnetLink)
    {
        // Act
        var result = await _controller.VerifyRegex(null,
                                                   new()
                                                   {
                                                       MagnetLink = magnetLink,
                                                       IncludeRegex = "mkv"
                                                   });

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Invalid magnet link", badRequest.Value);
        _torrentsMock.Verify(t => t.GetAvailableFiles(It.IsAny<String>()), Times.Never);
    }

    [Fact]
    public async Task VerifyRegex_ValidMagnetLink_ReturnsOk()
    {
        // Arrange
        _torrentsMock.Setup(t => t.GetAvailableFiles(Hash)).ReturnsAsync([]);

        // Act
        var result = await _controller.VerifyRegex(null,
                                                   new()
                                                   {
                                                       MagnetLink = ValidMagnetLink,
                                                       IncludeRegex = "mkv"
                                                   });

        // Assert
        Assert.IsType<OkObjectResult>(result);
        _torrentsMock.Verify(t => t.GetAvailableFiles(Hash), Times.Once);
    }

    [Theory]
    [MemberData(nameof(InvalidMagnetLinks))]
    public async Task UploadMagnet_InvalidMagnetLink_ReturnsBadRequest(String magnetLink)
    {
        // Act
        var result = await _controller.UploadMagnet(new()
        {
            MagnetLink = magnetLink,
            Torrent = new()
        });

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Invalid magnet link", badRequest.Value);
        _torrentsMock.Verify(t => t.AddMagnetToDebridQueue(It.IsAny<String>(), It.IsAny<Torrent>()), Times.Never);
    }

    [Fact]
    public async Task UploadMagnet_ValidMagnetLink_ReturnsOk()
    {
        // Arrange
        var torrent = new Torrent();

        // Act
        var result = await _controller.UploadMagnet(new()
        {
            MagnetLink = ValidMagnetLink,
            Torrent = torrent
        });

        // Assert
        Assert.IsType<OkResult>(result);
        _torrentsMock.Verify(t => t.AddMagnetToDebridQueue(ValidMagnetLink, torrent), Times.Once);
    }
}
