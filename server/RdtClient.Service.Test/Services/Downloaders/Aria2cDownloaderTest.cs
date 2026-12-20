using System.Net;
using System.Text;
using System.Text.Json;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;
using RdtClient.Service.Services.Downloaders;

namespace RdtClient.Service.Test.Services.Downloaders;

public class Aria2cDownloaderTest : IDisposable
{
    private const String FileName = "Percy.Jackson.S03E03.2160p.DV+HDR.mkv";
    private const String DownloadUri = "https://download.example.invalid/episode";
    private const String RpcUrl = "http://aria2.example.invalid/jsonrpc";
    private const String RpcSecret = "test-only-secret";
    private const String Gid = "0123456789abcdef";

    private readonly DbSettingsDownloadClient _settings = Settings.Get.DownloadClient;
    private readonly String _originalUrl;
    private readonly String _originalSecret;
    private readonly String? _originalRemoteRoot;

    public Aria2cDownloaderTest()
    {
        // The assembly disables parallelization because several downloader settings are static.
        _originalUrl = _settings.Aria2cUrl;
        _originalSecret = _settings.Aria2cSecret;
        _originalRemoteRoot = _settings.Aria2cDownloadPath;
        _settings.Aria2cUrl = RpcUrl;
        _settings.Aria2cSecret = RpcSecret;
    }

    [Theory]
    [InlineData(@"M:\original-downloads\tv-sonarr", "M:/original-downloads/tv-sonarr")]
    [InlineData("/original-downloads/tv-sonarr", "/original-downloads/tv-sonarr")]
    public async Task Download_AssignedRemotePath_EmitsExactSavedPathAndOwnershipOptions(String savedRoot, String expectedDirectory)
    {
        var localFile = Path.Combine(Path.GetTempPath(), "rdt-aria2-tests", "tv-sonarr", FileName);
        _settings.Aria2cDownloadPath = Path.Combine(Path.GetTempPath(), "current-settings-root");
        using var handler = new Aria2RpcHandler();
        using var httpClient = new HttpClient(handler);

        var downloader = new Aria2cDownloader(null,
                                              DownloadUri,
                                              localFile,
                                              Path.Combine("Old.Release.Folder", FileName),
                                              "changed-category",
                                              savedRoot + "/" + FileName,
                                              httpClient);

        var gid = await downloader.Download();

        Assert.Equal(Gid, gid);
        var parameters = AssertAddUriRequest(handler);
        var options = parameters[2];
        Assert.Equal(5, options.EnumerateObject().Count());
        Assert.Equal(expectedDirectory, options.GetProperty("dir").GetString());
        Assert.Equal(FileName, options.GetProperty("out").GetString());
        Assert.Equal("false", options.GetProperty("auto-file-renaming").GetString());
        Assert.Equal("false", options.GetProperty("allow-overwrite").GetString());
        Assert.Equal("true", options.GetProperty("continue").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_LegacyPath_PreservesDirectoryAndDefaultAriaOptions(Boolean hasRemoteRoot)
    {
        var localFile = Path.Combine(Path.GetTempPath(), "rdt-aria2-tests", "tv-sonarr", "Release.Folder", FileName);
        var remoteRoot = Path.Combine(Path.GetTempPath(), "legacy-aria2-root");
        _settings.Aria2cDownloadPath = hasRemoteRoot ? remoteRoot : null;
        using var handler = new Aria2RpcHandler();
        using var httpClient = new HttpClient(handler);

        var downloader = new Aria2cDownloader(null,
                                              DownloadUri,
                                              localFile,
                                              Path.Combine("Release.Folder", FileName),
                                              "tv-sonarr",
                                              httpClient: httpClient);

        var gid = await downloader.Download();

        Assert.Equal(Gid, gid);
        var parameters = AssertAddUriRequest(handler);
        var options = parameters[2];

        var expectedDirectory = hasRemoteRoot
            ? Path.Combine(remoteRoot, "tv-sonarr", "Release.Folder")
            : Path.GetDirectoryName(localFile)!;

        Assert.Equal(expectedDirectory.Replace('\\', '/'), options.GetProperty("dir").GetString());
        Assert.Equal(FileName, options.GetProperty("out").GetString());

        Assert.Equal(new[]
                     {
                         "dir", "out"
                     },
                     options.EnumerateObject().Select(option => option.Name).OrderBy(name => name));
    }

    [Fact]
    public async Task Download_ExistingGid_ReusesTaskWithoutAddingAnotherUri()
    {
        var localFile = Path.Combine(Path.GetTempPath(), "rdt-aria2-tests", "tv-sonarr", FileName);
        using var handler = new Aria2RpcHandler();
        using var httpClient = new HttpClient(handler);

        var downloader = new Aria2cDownloader(Gid,
                                              DownloadUri,
                                              localFile,
                                              FileName,
                                              "tv-sonarr",
                                              "/original-downloads/tv-sonarr/" + FileName,
                                              httpClient);

        var gid = await downloader.Download();

        Assert.Equal(Gid, gid);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("aria2.tellStatus", request.GetProperty("method").GetString());
        Assert.Equal("token:" + RpcSecret, request.GetProperty("params")[0].GetString());
        Assert.Equal(Gid, request.GetProperty("params")[1].GetString());
    }

    public void Dispose()
    {
        _settings.Aria2cUrl = _originalUrl;
        _settings.Aria2cSecret = _originalSecret;
        _settings.Aria2cDownloadPath = _originalRemoteRoot;
    }

    private static JsonElement AssertAddUriRequest(Aria2RpcHandler handler)
    {
        var request = Assert.Single(handler.Requests, request => request.GetProperty("method").GetString() == "aria2.addUri");
        Assert.Equal("2.0", request.GetProperty("jsonrpc").GetString());
        var parameters = request.GetProperty("params");
        Assert.Equal(3, parameters.GetArrayLength());
        Assert.Equal("token:" + RpcSecret, parameters[0].GetString());
        Assert.Equal(DownloadUri, Assert.Single(parameters[1].EnumerateArray()).GetString());
        Assert.Contains(handler.Requests, item => item.GetProperty("method").GetString() == "aria2.tellStatus");

        return parameters;
    }

    private sealed class Aria2RpcHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(RpcUrl, request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

            var response = body.RootElement.ValueKind == JsonValueKind.Array
                ? body.RootElement.EnumerateArray().Select(Respond).ToArray()
                : Respond(body.RootElement);

            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json")
            };
        }

        private Object Respond(JsonElement request)
        {
            Requests.Add(request.Clone());
            var method = request.GetProperty("method").GetString();

            Object result = method switch
            {
                "aria2.tellActive" or "aria2.tellWaiting" or "aria2.tellStopped" => Array.Empty<Object>(),
                "system.multicall" => request.GetProperty("params")[0]
                                             .EnumerateArray()
                                             .Select(_ => new Object[]
                                             {
                                                 Array.Empty<Object>()
                                             })
                                             .ToArray(),
                "aria2.addUri" => Gid,
                "aria2.tellStatus" => new
                {
                    gid = Gid,
                    status = "active",
                    totalLength = "100",
                    completedLength = "0",
                    downloadSpeed = "0",
                    files = Array.Empty<Object>()
                },
                _ => throw new InvalidOperationException($"Unexpected aria2 JSON-RPC method: {method}")
            };

            return new
            {
                jsonrpc = "2.0",
                id = request.GetProperty("id").Clone(),
                result
            };
        }
    }
}
