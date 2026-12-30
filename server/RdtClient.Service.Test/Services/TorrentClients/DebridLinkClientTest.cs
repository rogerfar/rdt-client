using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class DebridLinkClientTest
{
    private const String HosterLink = "https://files.example.test/file/123?a=1&b=2";
    private const String DirectLink = "https://cdn.example.test/download/456";
    private readonly TestSettings _settings = new();
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock = new();
    private readonly Mock<IDownloadableFileFilter> _fileFilterMock = new();
    private readonly Mock<ILogger<DebridLinkClient>> _loggerMock = new();

    public DebridLinkClientTest()
    {
        _settings.Current.Provider.ApiKey = "test-api-key";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrestrictWithFileName_DdlSingleFile_ReturnsUnlockedUrlAndName(Boolean array)
    {
        const String file = """{"id":"file-id","name":"test.zip","downloadUrl":"https://cdn.example.test/download/456"}""";
        var value = array ? $"[{file}]" : file;
        var handler = new RecordingHttpMessageHandler($$"""{"success":true,"value":{{value}}}""");
        var client = CreateClient(handler);

        var result = await client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink);

        Assert.Equal(DirectLink, result.Link);
        Assert.Equal("test.zip", result.FileName);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("https://debrid-link.fr/api/v2/downloader/add", handler.Url);
        Assert.Equal("Bearer test-api-key", handler.Authorization);
        Assert.Equal("application/x-www-form-urlencoded", handler.ContentType);
        Assert.Equal("url=https%3A%2F%2Ffiles.example.test%2Ffile%2F123%3Fa%3D1%26b%3D2&password=", handler.RequestBody);
    }

    [Fact]
    public async Task UnrestrictLink_DdlWithDebridLinkProvider_PersistsUnlockedUrlAndProviderFileName()
    {
        var handler = new RecordingHttpMessageHandler("""{"success":true,"value":{"name":"test.zip","downloadUrl":"https://cdn.example.test/download/456"}}""");
        var client = CreateClient(handler);
        _settings.Current.Provider.Provider = Provider.DebridLink;
        var torrent = new Torrent { TorrentId = Guid.NewGuid(), Type = DownloadType.Ddl };
        var download = new Download { DownloadId = Guid.NewGuid(), TorrentId = torrent.TorrentId, Torrent = torrent, Path = HosterLink };
        var downloads = new Mock<IDownloads>();
        downloads.Setup(m => m.GetById(download.DownloadId)).ReturnsAsync(download);
        var torrents = new Torrents(new Mock<ILogger<Torrents>>().Object, new Mock<ITorrentData>().Object, downloads.Object,
                                    null!, null!, null!, null!, null!, null!, client, null!, null!, _settings, new TorrentRunnerState());

        var (link, name, _) = await torrents.UnrestrictLink(download.DownloadId);
        var fileName = await torrents.UseLinkFileName(download.DownloadId, link!, HosterLink, name);

        Assert.Equal(DirectLink, link);
        Assert.Equal("test.zip", fileName);
        downloads.Verify(m => m.UpdateUnrestrictedLink(download.DownloadId, DirectLink), Times.Once);
        downloads.Verify(m => m.UpdateFileName(download.DownloadId, "test.zip"), Times.Once);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData(",\"size\":1234", 1234L)]
    [InlineData(",\"size\":0", null)]
    [InlineData("", null)]
    public async Task UnrestrictWithFileName_Ddl_ReturnsSizeWhenReported(String size, Int64? expected)
    {
        var client = CreateClient(new($$"""{"success":true,"value":{"downloadUrl":"https://cdn.example.test/download/456"{{size}} } }"""));

        Assert.Equal(expected, (await client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink)).Size);
    }

    [Fact]
    public async Task Unrestrict_Ddl_UsesDownloader()
    {
        var handler = new RecordingHttpMessageHandler("""{"success":true,"value":{"downloadUrl":"https://cdn.example.test/download/456"}}""");
        var client = CreateClient(handler);

        Assert.Equal(DirectLink, await client.Unrestrict(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task UnrestrictWithFileName_DdlWithoutName_ReturnsNullForExistingFilenameFallback()
    {
        var client = CreateClient(new("""{"success":true,"value":{"downloadUrl":"https://cdn.example.test/download/456"}}"""));
        Assert.Equal((DirectLink, (String?)null, (Int64?)null), await client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
    }

    [Fact]
    public async Task UnrestrictWithFileName_Http429WithoutProviderCode_UsesCooldown()
    {
        var client = CreateClient(new("rate limited", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<Exception>(() => client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Equal("Debrid-Link downloader: floodDetected", ex.Message);
    }

    [Fact]
    public async Task UnrestrictWithFileName_Seedbox_PassesThroughWithoutCallingApi()
    {
        var handler = new RecordingHttpMessageHandler("{}");
        var client = CreateClient(handler);
        var torrent = new Torrent { Type = DownloadType.Torrent };

        Assert.Equal((DirectLink, (String?)null, (Int64?)null), await client.UnrestrictWithFileName(torrent, DirectLink));
        Assert.Equal(DirectLink, await client.Unrestrict(torrent, DirectLink));
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"downloadUrl\":\"\"}")]
    [InlineData("{\"downloadUrl\":\"ftp://example.test/a\"}")]
    [InlineData("{\"downloadUrl\":\"https://user:pass@example.test/a\"}")]
    [InlineData("{\"expired\":true,\"downloadUrl\":\"https://example.test/a\"}")]
    public async Task UnrestrictWithFileName_InvalidOrExpiredLink_Throws(String value)
    {
        var client = CreateClient(new($$"""{"success":true,"value":{{value}}}"""));
        var ex = await Assert.ThrowsAsync<Exception>(() => client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Equal("Debrid-Link returned an invalid download link", ex.Message);
    }

    [Fact]
    public async Task UnrestrictWithFileName_MultipleFiles_RejectsRatherThanDiscardingFiles()
    {
        var client = CreateClient(new("""{"success":true,"value":[{"downloadUrl":"https://example.test/a"},{"downloadUrl":"https://example.test/b"}]}"""));
        var ex = await Assert.ThrowsAsync<Exception>(() => client.UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Contains("multiple files", ex.Message);
    }

    [Theory]
    [InlineData("hostNotValid")]
    [InlineData("maintenanceHost")]
    [InlineData("floodDetected")]
    [InlineData("badToken")]
    [InlineData("infringingFile")]
    public async Task UnrestrictWithFileName_ProviderError_PreservesDocumentedCode(String code)
    {
        var handler = new RecordingHttpMessageHandler($$"""{"success":false,"error":"{{code}}"}""", HttpStatusCode.BadRequest);
        var ex = await Assert.ThrowsAsync<Exception>(() => CreateClient(handler).UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Equal($"Debrid-Link downloader: {code}", ex.Message);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task UnrestrictWithFileName_MalformedResponse_DoesNotExposePrivateLink()
    {
        var handler = new RecordingHttpMessageHandler("invalid response https://example.test/private-token");
        var ex = await Assert.ThrowsAsync<Exception>(() => CreateClient(handler).UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, HosterLink));
        Assert.Equal("Debrid-Link downloader returned an invalid response", ex.Message);
        Assert.Null(ex.InnerException);
    }

    private DebridLinkClient CreateClient(RecordingHttpMessageHandler handler)
    {
        _httpClientFactoryMock.Setup(m => m.CreateClient(It.IsAny<String>())).Returns(new HttpClient(handler));
        return new(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _settings);
    }

    private class RecordingHttpMessageHandler(String json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Int32 RequestCount { get; private set; }
        public HttpMethod? Method { get; private set; }
        public String? Url { get; private set; }
        public String? Authorization { get; private set; }
        public String? ContentType { get; private set; }
        public String? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Method = request.Method;
            Url = request.RequestUri?.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            RequestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
