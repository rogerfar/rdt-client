using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Test.Services;

public class TorrentsDeleteTest
{
    [Fact]
    public async Task Delete_WhenProviderDeleteFails_LogsWarningAndStillDeletesLocally()
    {
        var settings = new TestSettings();
        settings.Current.Provider.Provider = Provider.RealDebrid;

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "hash-1",
            RdName = "Torrent 1",
            RdId = "provider-id",
            Type = DownloadType.Torrent,
            Downloads = []
        };

        var providerError = new Exception("Provider unavailable");

        var clientMock = new Mock<RealDebridDebridClient>(Mock.Of<ILogger<RealDebridDebridClient>>(),
                                                          Mock.Of<IHttpClientFactory>(),
                                                          Mock.Of<IDownloadableFileFilter>(),
                                                          settings);

        clientMock.As<IDebridClient>().Setup(m => m.Delete(torrent)).ThrowsAsync(providerError);

        var torrentDataMock = new Mock<ITorrentData>();
        torrentDataMock.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);

        var loggerMock = new Mock<ILogger<Torrents>>();

        var torrents = new Torrents(loggerMock.Object,
                                    torrentDataMock.Object,
                                    Mock.Of<IDownloads>(),
                                    null!,
                                    new MockFileSystem(),
                                    null!,
                                    null!,
                                    null!,
                                    clientMock.Object,
                                    null!,
                                    null!,
                                    null!,
                                    settings,
                                    new TorrentRunnerState());

        await torrents.Delete(torrent.TorrentId, true, true, false);

        torrentDataMock.Verify(m => m.Delete(torrent.TorrentId), Times.Once);

        loggerMock.Verify(m => m.Log(LogLevel.Warning,
                                     It.IsAny<EventId>(),
                                     It.IsAny<It.IsAnyType>(),
                                     providerError,
                                     It.IsAny<Func<It.IsAnyType, Exception?, String>>()),
                          Times.Once);
    }
}
