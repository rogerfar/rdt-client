using System.Net;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services.DebridClients;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class DeepbridDebridClientTest
{
    private sealed class Handler(String json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer example", request.Headers.Authorization?.ToString());
            Assert.Equal("www.deepbrid.com", request.RequestUri?.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private static DeepbridDebridClient Create(String json)
    {
        var settings = new TestSettings();
        settings.Current.Provider.ApiKey = "example";
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<String>())).Returns(() => new HttpClient(new Handler(json)));
        return new(factory.Object, settings);
    }

    [Fact]
    public async Task GetDownloads_NumberedEntries_MapsProgressSpeedAndFailure()
    {
        var client = Create("""
            {
              "1":{"id":"4","filename":"linux.iso","progress":42,"speed":"2.5 MB/s","status":"downloading"},
              "2":{"id":"5","error":1,"status":"error","message":"Unavailable"}
            }
            """);
        var items = await client.GetDownloads();
        Assert.Equal(2, items.Count);
        var torrent = await client.UpdateData(new Torrent(), items[0]);
        Assert.Equal(42, torrent.RdProgress);
        Assert.Equal(2621440, torrent.RdSpeed);
        Assert.Equal(TorrentStatus.Downloading, torrent.RdStatus);
        var failed = await client.UpdateData(new Torrent(), items[1]);
        Assert.Equal(TorrentStatus.Error, failed.RdStatus);
        Assert.Equal("Unavailable", failed.Error);
    }

    [Fact]
    public async Task GetDownloads_NoData_ReturnsEmptyList()
    {
        Assert.Empty(await Create("""{"error":1,"message":"No data"}""").GetDownloads());
    }

    [Fact]
    public async Task GetDownloads_FreeAccount_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create("""{"error":2,"message":"Premium required"}""").GetDownloads());
    }

    [Fact]
    public async Task SelectFiles_NoInventory_AllowsTransferToProceed()
    {
        Assert.Equal(1, await Create("{}").SelectFiles(new Torrent()));
    }

    [Fact]
    public async Task UpdateData_Downloaded_CompletesTorrent()
    {
        var client = Create("""{"id":"7","status":"downloaded","links":["https://www.deepbrid.com/mytorrents?file=a"]}""");
        var torrent = await client.UpdateData(new Torrent { RdId = "7" }, null);
        Assert.Equal(100, torrent.RdProgress);
        Assert.Equal(TorrentStatus.Finished, torrent.RdStatus);
        Assert.NotNull(torrent.RdEnded);
        Assert.Single((await client.GetDownloadInfos(torrent))!);
    }
}
