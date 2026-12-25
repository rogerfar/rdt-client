using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;

namespace RdtClient.Service.Services.DebridClients;

public class DeepbridDebridClient(IHttpClientFactory factory, ISettings settings) : IDebridClient
{
    private async Task<JsonElement> Send(HttpMethod method, String path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, "https://www.deepbrid.com/api/v1/" + path) { Content = content };
        request.Headers.Authorization = new("Bearer", settings.Current.Provider.ApiKey);
        request.Headers.Accept.ParseAdd("application/json");
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (result.TryGetProperty("error", out var error) && error.GetInt32() != 0
            && !(path == "torrents/info" && error.GetInt32() == 1)
            && !result.TryGetProperty("status", out _))
        {
            throw new InvalidOperationException("Deepbrid: " + result.GetProperty("message").GetString());
        }

        return result;
    }

    public async Task<DebridClientUser> GetUser()
    {
        var user = await Send(HttpMethod.Get, "user");
        return new()
        {
            Username = user.GetProperty("username").GetString(),
            Premium = user.GetProperty("type").GetString() == "premium"
        };
    }

    private async Task<String> Add(HttpContent content)
    {
        var result = await Send(HttpMethod.Post, "torrents/add", content);
        return ReadId(result);
    }

    private static String ReadId(JsonElement result)
    {
        var id = result.GetProperty("id").ToString();
        return Int64.TryParse(id, out var value) && value > 0 ? id : throw new InvalidOperationException("Invalid Deepbrid torrent id.");
    }

    public Task<String> AddTorrentMagnet(String magnetLink)
    {
        return Add(new FormUrlEncodedContent(new Dictionary<String, String> { ["magnet"] = magnetLink }));
    }

    public Task<String> AddTorrentFile(Byte[] bytes)
    {
        return Add(new MultipartFormDataContent { { new ByteArrayContent(bytes), "torrent_file", "upload.torrent" } });
    }

    public Task<String> AddNzbLink(String nzbLink) => throw new NotSupportedException();
    public Task<String> AddNzbFile(Byte[] bytes, String? name) => throw new NotSupportedException();
    public Task<IList<DebridClientAvailableFile>> GetAvailableFiles(String hash) => Task.FromResult<IList<DebridClientAvailableFile>>([]);
    // Deepbrid selects the entire torrent automatically and exposes links only after completion.
    public Task<Int32?> SelectFiles(Torrent torrent) => Task.FromResult<Int32?>(Math.Max(1, torrent.Files.Count));

    public async Task Delete(Torrent torrent)
    {
        await Send(HttpMethod.Delete, "torrents/delete/" + Int64.Parse(torrent.RdId!));
    }

    private static DebridClientTorrent Map(JsonElement item)
    {
        var data = item.Deserialize<DeepbridTorrent>(JsonSerializerOptions.Web)!;
        var finished = data.Status == "downloaded";
        return new()
        {
            Id = ReadId(item),
            Filename = data.Filename,
            Status = data.Status,
            Message = data.Message,
            Progress = finished ? 100 : Math.Clamp(data.Progress, 0, 100),
            Seeders = data.Seeders,
            Speed = finished ? 0 : ParseSpeed(data.Speed),
            Links = data.Links,
            Ended = finished ? DateTimeOffset.UtcNow : null
        };
    }

    private static Int64 ParseSpeed(String speed)
    {
        var parts = speed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !Double.TryParse(parts[0].Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            return 0;
        }

        var multiplier = parts[1].ToUpperInvariant() switch
        {
            "GB/S" or "GIB/S" => 1073741824,
            "MB/S" or "MIB/S" => 1048576,
            "KB/S" or "KIB/S" => 1024,
            _ => 1
        };
        return (Int64)(value * multiplier);
    }

    public async Task<IList<DebridClientTorrent>> GetDownloads()
    {
        var result = await Send(HttpMethod.Get, "torrents/info");
        if (result.TryGetProperty("error", out var error) && error.GetInt32() == 1)
        {
            return [];
        }

        return result.EnumerateObject().Where(entry => Int32.TryParse(entry.Name, out _)).Select(entry => Map(entry.Value)).ToList();
    }

    private async Task<DebridClientTorrent> GetInfo(Torrent torrent)
    {
        return Map(await Send(HttpMethod.Get, "torrents/info?id=" + Int64.Parse(torrent.RdId!)));
    }

    public async Task<Torrent> UpdateData(Torrent torrent, DebridClientTorrent? torrentClientTorrent)
    {
        var item = torrentClientTorrent ?? await GetInfo(torrent);
        torrent.ClientKind = Provider.Deepbrid;
        if (!String.IsNullOrWhiteSpace(item.Filename))
        {
            torrent.RdName = item.Filename;
        }

        torrent.RdAdded ??= DateTimeOffset.UtcNow;
        torrent.RdEnded ??= item.Ended;
        torrent.RdProgress = item.Progress;
        torrent.RdSpeed = item.Speed;
        torrent.RdSeeders = item.Seeders;
        torrent.RdStatusRaw = item.Status;
        torrent.RdStatus = item.Status switch
        {
            "downloaded" => TorrentStatus.Finished,
            "downloading" or "compressing" or "uploading" => TorrentStatus.Downloading,
            "error" or "dead" or "magnet_error" or "magnet_failure" or "virus" => TorrentStatus.Error,
            _ => TorrentStatus.Processing
        };
        if (torrent.RdStatus == TorrentStatus.Error)
        {
            torrent.Error = item.Message ?? $"Deepbrid: {item.Status}";
        }

        return torrent;
    }

    public async Task<IList<DownloadInfo>?> GetDownloadInfos(Torrent torrent)
    {
        var item = await GetInfo(torrent);
        if (item.Links is not { Count: > 0 })
        {
            return null;
        }

        return item.Links.Select(link => new DownloadInfo { RestrictedLink = link, FileName = null }).ToList();
    }

    // Deepbrid rotates signed links. Match the stable file token when a download is retried.
    public async Task<String> Unrestrict(Torrent torrent, String link)
    {
        var token = FileToken(link);
        var item = await GetInfo(torrent);
        return item.Links?.FirstOrDefault(candidate => FileToken(candidate) == token)
               ?? throw new InvalidOperationException("Deepbrid file is no longer available.");
    }

    private static String FileToken(String link)
    {
        return System.Web.HttpUtility.ParseQueryString(new Uri(link).Query)["file"]
               ?? throw new InvalidOperationException("Missing Deepbrid file token.");
    }

    public async Task<String> GetFileName(Download download)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(download.Link, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var disposition = response.Content.Headers.ContentDisposition;
        var name = disposition?.FileNameStar ?? disposition?.FileName;
        return Path.GetFileName(name?.Trim('"').Replace('\\', '/')) ?? throw new InvalidOperationException("Missing Deepbrid file name.");
    }

    private sealed class DeepbridTorrent
    {
        public String Filename { get; set; } = "";
        public String Status { get; set; } = "";
        public String? Message { get; set; }
        public Int64 Progress { get; set; }
        public Int64 Seeders { get; set; }
        public String Speed { get; set; } = "";
        public List<String>? Links { get; set; }
    }
}
