using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using RdtClient.Data.Enums;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class RealDebridDebridClientTest
{
    private const String FolderLink = "https://safelinking.net/p/abc123";

    private readonly TestSettings _settings = new();
    private readonly FakeHandler _handler = new();

    public RealDebridDebridClientTest()
    {
        _settings.Current.Provider.ApiKey = "test-api-key";

        RealDebridDebridClient.FilePatterns.Reset();
        RealDebridDebridClient.FolderPatterns.Reset();
    }

    private RealDebridDebridClient CreateClient()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(m => m.CreateClient(It.IsAny<String>())).Returns(() => new HttpClient(_handler, false));

        return new(Mock.Of<ILogger<RealDebridDebridClient>>(), factory.Object, Mock.Of<IDownloadableFileFilter>(), _settings);
    }

    [Fact]
    public async Task ResolveLink_FolderLink_ReturnsOneHostWithMirrors()
    {
        _handler.FolderLinks =
        [
            "https://rapidgator.net/file/1/movie.mkv.html",
            "https://nitroflare.com/view/2/movie.mkv"
        ];

        var parts = await CreateClient().ResolveLink(FolderLink);

        var part = Assert.Single(parts!);
        Assert.Equal("https://rapidgator.net/file/1/movie.mkv.html", part.Link);
        Assert.Equal(["https://nitroflare.com/view/2/movie.mkv"], part.Mirrors);
    }

    [Fact]
    public async Task ResolveLink_HosterLink_ReturnsNull()
    {
        Assert.Null(await CreateClient().ResolveLink("https://rapidgator.net/file/1/movie.mkv.html"));

        Assert.DoesNotContain(_handler.Paths, p => p.EndsWith("unrestrict/folder"));
    }

    [Fact]
    public async Task ResolveLink_EmptyFolder_Throws()
    {
        var exception = await Assert.ThrowsAsync<Exception>(() => CreateClient().ResolveLink(FolderLink));

        Assert.Equal("Real-Debrid found no links behind the folder link", exception.Message);
    }

    [Fact]
    public async Task ResolveLink_LinkAlsoPublishedAsAFile_ReturnsNull()
    {
        _handler.FilePatterns = [@"/safelinking\.net\/p\//"];
        _handler.FolderLinks = ["https://rapidgator.net/file/1/movie.mkv.html"];

        Assert.Null(await CreateClient().ResolveLink(FolderLink));

        Assert.DoesNotContain(_handler.Paths, p => p.EndsWith("unrestrict/folder"));
    }

    [Fact]
    public async Task ResolveLink_FileListUnavailable_ReturnsNull()
    {
        _handler.FilePatterns = null;
        _handler.FolderLinks = ["https://rapidgator.net/file/1/movie.mkv.html"];

        Assert.Null(await CreateClient().ResolveLink(FolderLink));

        Assert.DoesNotContain(_handler.Paths, p => p.EndsWith("unrestrict/folder"));
    }

    [Fact]
    public async Task ResolveLink_FolderListsItself_ReturnsNull()
    {
        _handler.FolderLinks = ["https://rapidgator.net/file/1/movie.mkv.html", FolderLink];

        Assert.Null(await CreateClient().ResolveLink(FolderLink));
    }

    [Theory]
    [InlineData(1234, 1234L)]
    [InlineData(0, null)]
    public async Task UnrestrictWithFileName_ReturnsSizeWhenReportedAndNoName(Int64 reported, Int64? expected)
    {
        _handler.FileSize = reported;

        var result = await ((IDebridClient)CreateClient()).UnrestrictWithFileName(new() { Type = DownloadType.Ddl }, "https://rapidgator.net/file/1/movie.mkv.html");

        Assert.Equal(("https://cdn.example.test/movie.mkv", (String?)null, expected), result);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        // Null answers with something that is not a list.
        public List<String>? FilePatterns { get; set; } = [@"/rapidgator\.net\/file\//"];
        public List<String> FolderLinks { get; set; } = [];
        public List<String> Paths { get; } = [];
        public Int64 FileSize { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);

            var body = path switch
            {
                _ when path.EndsWith("time/iso") => "2026-12-30T12:00:00+01:00",
                _ when path.EndsWith("hosts/regex") => FilePatterns == null ? "not json" : JsonConvert.SerializeObject(FilePatterns),
                _ when path.EndsWith("hosts/regexFolder") => JsonConvert.SerializeObject(new[]
                {
                    @"/(http|https):\/\/(\w+\.)?safelinking\.net\/p\/[a-z0-9]+/"
                }),
                _ when path.EndsWith("unrestrict/link") => $$"""{"download":"https://cdn.example.test/movie.mkv","filename":"movie.mkv","filesize":{{FileSize}}}""",
                _ when path.EndsWith("unrestrict/folder") => JsonConvert.SerializeObject(FolderLinks),
                _ => throw new InvalidOperationException($"Unexpected request: {path}")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
