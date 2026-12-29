using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using TorBoxNET;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Services.DebridClients;

public class TorBoxDebridClient(
    ILogger<TorBoxDebridClient> logger,
    IHttpClientFactory httpClientFactory,
    IDownloadableFileFilter fileFilter,
    IRateLimitCoordinator coordinator,
    ISettings settings)
    : IDebridClient
{
    private const String TorBoxApiHost = "api.torbox.app";

    private readonly Dictionary<String, Int32> _queuedIds = new(StringComparer.OrdinalIgnoreCase);

    private TimeSpan? _offset;

    public Boolean SupportsDirectDownloads => true;
    public Boolean SupportsHosterDiscovery => true;

    public async Task<DebridClientHosters> GetHosters(String apiKey, String? apiHostname, CancellationToken cancellationToken)
    {
        var root = await HosterDiscovery.GetJson(httpClientFactory, apiKey, $"https://{TorBoxApiHost}/v1/api/webdl/hosters", GetHosterError, cancellationToken);

        if (HosterDiscovery.GetProperty(root, "data") is not { ValueKind: JsonValueKind.Array } data)
        {
            throw HosterDiscovery.InvalidResponse();
        }

        var result = new DebridClientHosters
        {
            AccountSpecific = true
        };

        foreach (var host in data.EnumerateArray())
        {
            if (HosterDiscovery.GetString(host, "name") is { } name)
            {
                result.Hosters.Add(MapHoster(name, host));
            }
        }

        return result;
    }

    private static HosterDiscoveryError? GetHosterError(JsonElement root)
    {
        if (HosterDiscovery.GetBoolean(root, "success") != false)
        {
            return null;
        }

        return HosterDiscovery.GetString(root, "error") switch
        {
            "BAD_TOKEN" or "NO_AUTH" or "AUTH_ERROR" => HosterDiscoveryError.AuthenticationFailed,
            "PLAN_RESTRICTED_FEATURE" => HosterDiscoveryError.AccessDenied,
            "RATE_LIMIT" => HosterDiscoveryError.RateLimited,
            _ => HosterDiscoveryError.Unavailable
        };
    }

    private static DebridClientHoster MapHoster(String name, JsonElement host)
    {
        var links = GetQuota(host, "daily_link_limit", "daily_link_used");
        var bandwidth = GetQuota(host, "daily_bandwidth_limit", "daily_bandwidth_used");
        var maxFileSize = HosterDiscovery.GetInt64(host, "per_link_size_limit");

        Boolean? quotaSufficient = null;

        if (links.Sufficient == false || bandwidth.Sufficient == false)
        {
            quotaSufficient = false;
        }
        else if (links.Sufficient == true && bandwidth.Sufficient == true)
        {
            quotaSufficient = true;
        }

        return new()
        {
            Name = name,
            Type = HosterDiscovery.GetString(host, "type"),
            Domains = HosterDiscovery.GetDomains(host, "domains"),
            Operational = HosterDiscovery.GetBoolean(host, "status"),
            Note = HosterDiscovery.GetString(host, "note"),
            QuotaSufficient = quotaSufficient,
            LinksRemaining = links.Remaining,
            TrafficRemainingBytes = bandwidth.Remaining,
            MaxFileSizeBytes = maxFileSize > 0 ? maxFileSize : null
        };
    }

    private static (Int64? Remaining, Boolean? Sufficient) GetQuota(JsonElement host, String limitName, String usedName)
    {
        var limit = HosterDiscovery.GetInt64(host, limitName);

        // A limit of 0 means unlimited.
        if (limit == 0)
        {
            return (null, true);
        }

        var used = HosterDiscovery.GetInt64(host, usedName);

        if (limit == null || used == null)
        {
            return (null, null);
        }

        var remaining = Math.Max(0, limit.Value - used.Value);

        return (remaining, remaining > 0);
    }

    public async Task<IList<DebridClientTorrent>> GetDownloads()
    {
        var results = new List<DebridClientTorrent>();

        var currentTorrents = await GetCurrentTorrents();

        if (currentTorrents != null)
        {
            results.AddRange(currentTorrents.Select(Map));
        }

        var queuedTorrents = await GetQueuedTorrents();

        if (queuedTorrents != null)
        {
            results.AddRange(queuedTorrents.Select(MapQueued));
        }

        var currentNzbs = await GetCurrentUsenet();

        if (currentNzbs != null)
        {
            results.AddRange(currentNzbs.Select(Map));
        }

        var queuedNzbs = await GetQueuedUsenet();

        if (queuedNzbs != null)
        {
            results.AddRange(queuedNzbs.Select(Map));
        }

        return results;
    }

    public async Task<DebridClientUser> GetUser()
    {
        var user = await HandleErrors(() => GetClient().User.GetAsync(false));

        return new()
        {
            Username = user.Data!.Email,
            Expiration = user.Data!.Plan != 0 ? user.Data!.PremiumExpiresAt!.Value : null
        };
    }

    public async Task<String> AddTorrentMagnet(String magnetLink)
    {
        return await HandleAddTorrentErrors(async asQueued =>
                                            {
                                                var user = await GetClient().User.GetAsync(true);

                                                var result = await GetClient(DiConfig.TORBOX_CLIENT_SLOW)
                                                                   .Torrents.AddMagnetAsync(magnetLink,
                                                                                            user.Data?.Settings?.SeedTorrents ?? 3,
                                                                                            Settings.Get.Provider.PreferZippedDownloads,
                                                                                            as_queued: asQueued);

                                                return GetAddedTorrentId(result.Data) ?? throw new InvalidOperationException("TorBox API did not return torrent ID.");
                                            },
                                            () => MonoTorrent.MagnetLink.Parse(magnetLink).InfoHashes.V1OrV2.ToHex());
    }

    public async Task<String> AddTorrentFile(Byte[] bytes)
    {
        return await HandleAddTorrentErrors(async asQueued =>
                                            {
                                                var user = await GetClient().User.GetAsync(true);

                                                var result = await GetClient(DiConfig.TORBOX_CLIENT_SLOW)
                                                                   .Torrents.AddFileAsync(bytes,
                                                                                          user.Data?.Settings?.SeedTorrents ?? 3,
                                                                                          Settings.Get.Provider.PreferZippedDownloads,
                                                                                          as_queued: asQueued);

                                                return GetAddedTorrentId(result.Data) ?? throw new InvalidOperationException("TorBox API did not return torrent ID");
                                            },
                                            () => MonoTorrent.Torrent.Load(bytes).InfoHashes.V1OrV2.ToHex());
    }

    public async Task<String> AddNzbLink(String nzbLink)
    {
        return await HandleAddUsenetErrors(async asQueued =>
        {
            var result = await GetClient(DiConfig.TORBOX_CLIENT_SLOW).Usenet.AddLinkAsync(nzbLink, as_queued: asQueued);

            return await GetAddedUsenetHash(result.Data!);
        });
    }

    public virtual async Task<String> AddNzbFile(Byte[] bytes, String? name)
    {
        return await HandleAddUsenetErrors(async asQueued =>
        {
            var result = await GetClient(DiConfig.TORBOX_CLIENT_SLOW).Usenet.AddFileAsync(bytes, name: name, as_queued: asQueued);

            return await GetAddedUsenetHash(result.Data!);
        });
    }

    public async Task<IList<DebridClientAvailableFile>> GetAvailableFiles(String hash)
    {
        var availability = await GetTorrentAvailability(hash);

        if (availability.Data != null && availability.Data.Count > 0)
        {
            return (availability.Data[0]?.Files ?? []).Select(file => new DebridClientAvailableFile
                                                      {
                                                          Filename = file.Name,
                                                          Filesize = file.Size
                                                      })
                                                      .ToList();
        }

        var usenetAvailability = await GetUsenetAvailability(hash);

        if (usenetAvailability.Data != null && usenetAvailability.Data.Count > 0)
        {
            return (usenetAvailability.Data[0]?.Files ?? []).Select(file => new DebridClientAvailableFile
                                                            {
                                                                Filename = file.Name,
                                                                Filesize = file.Size
                                                            })
                                                            .ToList();
        }

        return [];
    }

    /// <inheritdoc />
    public Task<Int32?> SelectFiles(Torrent torrent)
    {
        if (torrent.Files.Count == 0)
        {
            return Task.FromResult<Int32?>(null);
        }

        return Task.FromResult<Int32?>(torrent.Files.Count);
    }

    public async Task Delete(Torrent torrent)
    {
        if (torrent.RdId == null)
        {
            return;
        }

        await HandleErrors(async () =>
        {
            if (torrent.Type == DownloadType.Nzb)
            {
                await GetClient().Usenet.ControlAsync(torrent.RdId, "delete");
            }
            else if (Int32.TryParse(torrent.RdId, out var torrentId))
            {
                await GetClient().Torrents.ControlByIdAsync(torrentId, "delete");
            }
            else
            {
                var info = await GetClient().Torrents.GetHashInfoAsync(torrent.RdId, true);

                if (info == null)
                {
                    return;
                }

                if (info.DownloadState == "queued")
                {
                    var response = await ControlQueued(info.Id, "delete");

                    if (response.Success != true)
                    {
                        throw new TorBoxException(response.Error, response.Detail);
                    }
                }
                else
                {
                    await GetClient().Torrents.ControlByIdAsync(info.Id, "delete");
                }
            }
        });
    }

    public async Task DeleteWebDownload(Int32 webId)
    {
        try
        {
            await HandleErrors(async () =>
            {
                var response = await GetClient().WebDownloads.ControlByIdAsync(webId, "delete");

                if (response.Success == false || response.Error != null)
                {
                    throw new TorBoxException(response.Error, response.Detail);
                }
            });
        }
        catch (TorBoxException ex) when (IsNotFound(ex))
        {
            // Already removed from the account.
        }
    }

    public Task<Int32> AddWebDownload(String link)
    {
        return HandleErrors(async () =>
        {
            var result = await GetClient(DiConfig.TORBOX_CLIENT_SLOW).WebDownloads.AddLinkAsync(link);

            if (result.Success == false || result.Error != null || result.Data?.WebDownloadId == null)
            {
                throw new TorBoxException(result.Error, result.Detail ?? "TorBox did not return a web download ID.");
            }

            return result.Data.WebDownloadId.Value;
        });
    }

    public async Task<(String Link, String? FileName)?> GetWebDownloadLink(Int32 webId)
    {
        try
        {
            return await HandleErrors<(String Link, String? FileName)?>(GetLink);
        }
        catch (TorBoxException ex) when (IsNotFound(ex))
        {
            throw new WebDownloadFailedException($"TorBox web download {webId} was not found.", ex);
        }

        async Task<(String Link, String? FileName)?> GetLink()
        {
            var web = GetClient().WebDownloads;
            var item = await web.GetIdInfoAsync(webId, skipCache: true)
                       ?? throw new InvalidOperationException($"TorBox web download {webId} was not found.");

            var state = item.DownloadState?.ToLowerInvariant();

            if (!String.IsNullOrWhiteSpace(item.Error) || state is "error" or "missing" or "expired" or "reported missing" ||
                state?.StartsWith("failed", StringComparison.Ordinal) == true)
            {
                throw new WebDownloadFailedException($"TorBox web download {webId}: {state} {item.Error}");
            }

            if (!item.DownloadPresent)
            {
                return null;
            }

            if (item.Files is not { Count: > 0 })
            {
                throw new InvalidOperationException($"TorBox web download {webId} has no files.");
            }

            // A hoster link maps to one local download. Keep every file if the link resolved to a folder.
            var zip = item.Files.Count > 1;
            var file = item.Files[0];
            var result = await web.RequestDownloadAsync(webId, zip ? 0 : file.Id, zip);

            if (result.Success == false || result.Error != null || String.IsNullOrWhiteSpace(result.Data))
            {
                throw new TorBoxException(result.Error, result.Detail ?? "TorBox did not return a web download URL.");
            }

            var name = zip ? $"{item.Name}.zip" : String.IsNullOrWhiteSpace(file.ShortName) ? file.Name : file.ShortName;

            return (result.Data, name);
        }
    }

    public async Task<String> Unrestrict(Torrent torrent, String link)
    {
        if (String.IsNullOrWhiteSpace(link))
        {
            throw new ArgumentException("Link cannot be null or empty", nameof(link));
        }

        var segments = link.Split('/');

        if (segments is not [_, _, _, _, var torrentIdStr, var fileIdStrOrZip])
        {
            throw new ArgumentException($"Invalid link format: {link}", nameof(link));
        }

        var zipped = fileIdStrOrZip == "zip";
        var fileIdStr = zipped ? "0" : fileIdStrOrZip;

        if (!Int32.TryParse(torrentIdStr, out var torrentId))
        {
            throw new ArgumentException($"Invalid torrent ID in link segment 4: {torrentIdStr}", nameof(link));
        }

        if (!Int32.TryParse(fileIdStr, out var fileId))
        {
            throw new ArgumentException($"Invalid file ID in link segment 5: {fileId}", nameof(link));
        }

        Response<String> result;

        if (torrent.Type == DownloadType.Nzb)
        {
            result = await HandleErrors(() => GetClient().Usenet.RequestDownloadAsync(torrentId, fileId, zipped));
        }
        else
        {
            result = await HandleErrors(() => GetClient().Torrents.RequestDownloadAsync(torrentId, fileId, zipped));
        }

        if (result.Error != null)
        {
            throw new($"Unrestrict returned an invalid download: {result.Error}");
        }

        return result.Data!;
    }

    public async Task<Torrent> UpdateData(Torrent torrent, DebridClientTorrent? torrentClientTorrent)
    {
        try
        {
            if (torrent.RdId == null)
            {
                return torrent;
            }

            var rdTorrent = torrentClientTorrent ?? await GetInfo(torrent.RdId, torrent.Type) ?? throw new($"Resource not found");

            if (!String.IsNullOrWhiteSpace(rdTorrent.Filename))
            {
                torrent.RdName = rdTorrent.Filename;
            }

            if (!String.IsNullOrWhiteSpace(rdTorrent.OriginalFilename))
            {
                torrent.RdName = rdTorrent.OriginalFilename;
            }

            if (rdTorrent.Bytes > 0)
            {
                torrent.RdSize = rdTorrent.Bytes;
            }
            else if (rdTorrent.OriginalBytes > 0)
            {
                torrent.RdSize = rdTorrent.OriginalBytes;
            }

            if (rdTorrent.Files != null)
            {
                torrent.RdFiles = JsonConvert.SerializeObject(rdTorrent.Files);
            }

            torrent.ClientKind = Provider.TorBox;
            torrent.RdHost = rdTorrent.Host;
            torrent.RdSplit = rdTorrent.Split;
            torrent.RdProgress = rdTorrent.Progress;
            torrent.RdAdded = rdTorrent.Added;
            torrent.RdEnded = rdTorrent.Ended;
            torrent.RdSpeed = rdTorrent.Speed;
            torrent.RdSeeders = rdTorrent.Seeders;
            torrent.RdStatusRaw = rdTorrent.Status;

            if (rdTorrent.Host == "True")
            {
                torrent.RdStatus = TorrentStatus.Finished;
            }
            else
            {
                logger.LogTrace("Updating status for {TorrentName} from {OldStatus} to {NewStatus}", torrent.RdName, torrent.RdStatus, rdTorrent.Status);

                torrent.RdStatus = rdTorrent.Status switch
                {
                    "allocating" => TorrentStatus.Processing,
                    "metaDL" => TorrentStatus.Processing,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("queued", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Processing,
                    "completed" => TorrentStatus.Downloading,
                    "processing" => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("paused", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("stalled", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("downloading", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("checking", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("waiting", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("direct unpack", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("repair", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("verifying", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Downloading,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("uploading", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Uploading,
                    "cached" => TorrentStatus.Finished,
                    "missing" => TorrentStatus.Error, // NZB missing parts
                    "error" => TorrentStatus.Error,
                    _ when rdTorrent.Status != null && rdTorrent.Status.StartsWith("failed", StringComparison.OrdinalIgnoreCase) => TorrentStatus.Error,
                    _ => LogUnmappedStatus(rdTorrent.Status, torrent)
                };

                if (rdTorrent.Status == "queued" && torrent.Type == DownloadType.Torrent && !settings.Current.Provider.TorBoxSlotRotation)
                {
                    await StartQueued(rdTorrent.Id, torrent);
                }
            }
        }
        catch (Exception ex)
        {
            if (ex.Message == "Resource not found" && torrent.Type == DownloadType.Torrent && !Int32.TryParse(torrent.RdId, out _))
            {
                // Tracked by hash because TorBox queued it; its lists can lag behind that, so it is still queued.
                torrent.RdStatus = TorrentStatus.Processing;
                torrent.RdStatusRaw = "queued";
            }
            else if (ex.Message == "Resource not found")
            {
                torrent.RdStatusRaw = "deleted";
            }
            else
            {
                throw;
            }
        }

        return torrent;
    }

    public async Task<IList<DownloadInfo>?> GetDownloadInfos(Torrent torrent)
    {
        Int32? id;

        if (torrent.Type == DownloadType.Nzb)
        {
            if (torrent.RdId == null)
            {
                return null;
            }

            var usenets = await HandleErrors(() => GetClient().Usenet.GetCurrentAsync(true));
            var usenet = usenets?.FirstOrDefault(m => m.Hash == torrent.RdId);
            id = (Int32?)usenet?.Id;
        }
        else
        {
            if (!Int32.TryParse(torrent.RdId, out var torrentId))
            {
                return null;
            }

            id = torrentId;
        }

        if (id == null)
        {
            return null;
        }

        var downloadableFiles = torrent.Files.Where(file => fileFilter.IsDownloadable(torrent, file.Path, file.Bytes)).ToList();

        if (downloadableFiles.Count == torrent.Files.Count && torrent.DownloadClient != Data.Enums.DownloadClient.Symlink && settings.Current.Provider.PreferZippedDownloads)
        {
            logger.LogDebug("Downloading files from TorBox as a zip.");

            return
            [
                new()
                {
                    RestrictedLink = $"https://torbox.app/fakedl/{id}/zip",
                    FileName = $"{torrent.RdName}.zip"
                }
            ];
        }

        logger.LogDebug("Downloading files from TorBox individually.");

        return downloadableFiles.Select(file => new DownloadInfo
                                {
                                    RestrictedLink = $"https://torbox.app/fakedl/{id}/{file.Id}",
                                    ProviderPath = file.Path,
                                    FileName = Path.GetFileName(file.Path)
                                })
                                .ToList();
    }

    /// <inheritdoc />
    public Task<String> GetFileName(Download download)
    {
        // FileName is set in GetDownlaadInfos
        Debug.Assert(download.FileName != null);

        return Task.FromResult(download.FileName);
    }

    protected virtual ITorBoxNetClient GetClient(String clientId = DiConfig.TORBOX_CLIENT)
    {
        try
        {
            var apiKey = settings.Current.Provider.ApiKey;

            if (String.IsNullOrWhiteSpace(apiKey))
            {
                throw new("TorBox API Key not set in the settings");
            }

            var httpClient = httpClientFactory.CreateClient(clientId);
            var torBoxNetClient = new TorBoxNetClient(null, httpClient, 5);
            torBoxNetClient.UseApiAuthentication(apiKey);

            // Get the server time to fix up the timezones on results
            if (_offset == null)
            {
                var serverTime = DateTimeOffset.UtcNow;
                _offset = serverTime.Offset;
            }

            return torBoxNetClient;
        }
        catch (AggregateException ae)
        {
            foreach (var inner in ae.InnerExceptions)
            {
                logger.LogError(inner, $"The connection to TorBox has failed: {inner.Message}");
            }

            throw;
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            logger.LogError(ex, $"The connection to TorBox has timed out: {ex.Message}");

            throw;
        }
        catch (TaskCanceledException ex)
        {
            logger.LogError(ex, $"The connection to TorBox has timed out: {ex.Message}");

            throw;
        }
    }

    protected virtual async Task<IEnumerable<TorrentInfoResult>?> GetCurrentTorrents()
    {
        return await HandleErrors(() => GetClient().Torrents.GetCurrentAsync(true));
    }

    protected virtual async Task<IEnumerable<TorrentInfoResult>?> GetQueuedTorrents()
    {
        return await HandleErrors(() => GetClient().Torrents.GetQueuedAsync(true));
    }

    protected virtual async Task<IEnumerable<UsenetInfoResult>?> GetCurrentUsenet()
    {
        return await HandleErrors(() => GetClient().Usenet.GetCurrentAsync(true));
    }

    protected virtual async Task<IEnumerable<UsenetInfoResult>?> GetQueuedUsenet()
    {
        return await HandleErrors(() => GetClient().Usenet.GetQueuedAsync(true));
    }

    protected virtual async Task<Response<List<AvailableTorrent?>>> GetTorrentAvailability(String hash)
    {
        return await HandleErrors(() => GetClient().Torrents.GetAvailabilityAsync(hash, true));
    }

    protected virtual async Task<Response<List<AvailableUsenet?>>> GetUsenetAvailability(String hash)
    {
        return await HandleErrors(() => GetClient().Usenet.GetAvailabilityAsync(hash, true));
    }

    /// <summary>
    ///     Sends a delete or start operation for a queued TorBox download.
    /// </summary>
    /// <returns>The TorBox response, whose Error is set when TorBox refused the operation.</returns>
    protected virtual async Task<Response> ControlQueued(Int32 queuedId, String operation)
    {
        var httpClient = httpClientFactory.CreateClient(DiConfig.TORBOX_CLIENT);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{TorBoxApiHost}/v1/api/queued/controlqueued");

        request.Headers.Authorization = new("Bearer", settings.Current.Provider.ApiKey);

        request.Content = new StringContent(JsonConvert.SerializeObject(new
                                            {
                                                queued_id = queuedId,
                                                operation
                                            }),
                                            Encoding.UTF8,
                                            "application/json");

        using var response = await httpClient.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();

        return JsonConvert.DeserializeObject<Response>(body) ?? throw new($"TorBox returned HTTP {(Int32)response.StatusCode} for queued/controlqueued");
    }

    /// <summary>
    ///     Queued TorBox downloads have a queued_id that is replaced by a new torrent_id once TorBox starts them, so they are
    ///     identified by hash until then.
    /// </summary>
    private DebridClientTorrent MapQueued(TorrentInfoResult torrent)
    {
        var hash = torrent.Hash.ToLowerInvariant();

        _queuedIds[hash] = torrent.Id;

        var result = Map(torrent);
        result.Id = hash;

        return result;
    }

    /// <summary>
    ///     TorBox does not start queued downloads by itself, so ask it to start one; it refuses while all active slots are in use.
    /// </summary>
    /// <returns>Started, Full when all active slots are in use, or Skipped when it is not known as queued or TorBox refused.</returns>
    public async Task<QueuedStartResult> StartQueued(String hash, Torrent torrent)
    {
        if (!_queuedIds.TryGetValue(hash, out var queuedId))
        {
            return QueuedStartResult.Skipped;
        }

        try
        {
            var response = await ControlQueued(queuedId, "start");

            if (response.Success == true)
            {
                _queuedIds.Remove(hash);
                logger.LogInformation("Started queued TorBox download {TorrentName} ({Hash})", torrent.RdName, hash);

                return QueuedStartResult.Started;
            }

            logger.LogDebug("TorBox did not start queued download {Hash}: {Error} {Detail}", hash, response.Error, response.Detail);

            return response.Detail?.Contains("active download limit", StringComparison.OrdinalIgnoreCase) == true ? QueuedStartResult.Full : QueuedStartResult.Skipped;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not start queued TorBox download {Hash}", hash);

            return QueuedStartResult.Skipped;
        }
    }

    /// <summary>
    ///     Frees the active slot of a torrent by deleting it and adding it again at the end of the TorBox queue. TorBox does not
    ///     keep the partial download.
    /// </summary>
    /// <returns>The id the queued download is tracked by.</returns>
    public async Task<String> Requeue(Torrent torrent, String payloadContent)
    {
        if (!Int32.TryParse(torrent.RdId, out var torrentId))
        {
            throw new InvalidOperationException($"Torrent {torrent.Hash} is not an active TorBox download");
        }

        var hash = torrent.Hash.ToLowerInvariant();

        try
        {
            await HandleErrors(() => GetClient().Torrents.ControlByIdAsync(torrentId, "delete"));
        }
        catch (TorBoxException ex)
        {
            if (!IsNotFound(ex) && await IsListed(hash))
            {
                throw;
            }

            logger.LogDebug("TorBox delete of {Hash} returned {Error}, but the download is gone", hash, ex.Error);
        }

        try
        {
            var user = await GetClient().User.GetAsync(true);
            var seed = user.Data?.Settings?.SeedTorrents ?? 3;
            var allowZip = Settings.Get.Provider.PreferZippedDownloads;

            var result = await HandleErrors(() => torrent.IsFile
                                                ? GetClient(DiConfig.TORBOX_CLIENT_SLOW).Torrents.AddFileAsync(Convert.FromBase64String(payloadContent), seed, allowZip: allowZip, as_queued: true)
                                                : GetClient(DiConfig.TORBOX_CLIENT_SLOW).Torrents.AddMagnetAsync(payloadContent, seed, allowZip: allowZip, as_queued: true));

            return GetAddedTorrentId(result.Data) ?? hash;
        }
        catch (TorBoxException ex) when (IsAlreadyQueued(ex))
        {
            return hash;
        }
    }

    private static String? GetAddedTorrentId(TorrentAddResult? result)
    {
        return result?.TorrentId?.ToString() ?? result?.Hash?.ToLowerInvariant();
    }

    /// <summary>
    ///     For cached NZBs TorBox can return a hash that differs from the hash of the download it created, so look the hash up by
    ///     id. The NZB has been added at this point, so a failed lookup must not fail the add; retrying would add it again.
    /// </summary>
    private async Task<String> GetAddedUsenetHash(UsenetAddResult result)
    {
        if (result.UsenetDownloadId == null)
        {
            return result.Hash!;
        }

        try
        {
            var usenet = await HandleErrors(() => GetClient().Usenet.GetIdInfoAsync(result.UsenetDownloadId.Value, true));

            if (!String.IsNullOrWhiteSpace(usenet?.Hash))
            {
                return usenet.Hash;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not look up the hash of TorBox usenet download {UsenetDownloadId}", result.UsenetDownloadId);
        }

        return result.Hash!;
    }

    private DebridClientTorrent Map(TorrentInfoResult torrent)
    {
        var name = GetTorrentName(torrent);

        return new()
        {
            Id = torrent.Id.ToString(),
            Filename = name,
            OriginalFilename = name,
            Hash = torrent.Hash,
            Bytes = torrent.Size,
            OriginalBytes = torrent.Size,
            Host = torrent.DownloadPresent.ToString(),
            Split = 0,
            Progress = (Int64)(torrent.Progress * 100.0),
            Status = torrent.DownloadState,
            Type = DownloadType.Torrent,
            Added = ChangeTimeZone(torrent.CreatedAt)!.Value,
            Files = (torrent.Files ?? []).Select(m => new DebridClientFile
                                         {
                                             Path = String.Join("/", m.Name.Split('/').Skip(1)),
                                             Bytes = m.Size,
                                             Id = m.Id,
                                             Selected = true
                                         })
                                         .ToList(),
            Links = [],

            // TorBox does not return updated_at for queued downloads. Converting the unset DateTime to a DateTimeOffset
            // throws when the server's time zone is ahead of UTC.
            Ended = torrent.UpdatedAt == default ? null : ChangeTimeZone(torrent.UpdatedAt),
            Speed = torrent.DownloadSpeed,
            Seeders = torrent.Seeds
        };
    }

    /// <summary>
    ///     TorBox sometimes names a torrent after one of its files, for a season pack that is a single episode. Use the root
    ///     folder of the torrent in that case.
    /// </summary>
    private static String GetTorrentName(TorrentInfoResult torrent)
    {
        if (torrent.Files is not { Count: > 1 })
        {
            return torrent.Name;
        }

        var namesake = torrent.Files
                              .Select(m => m.Name.Split('/'))
                              .FirstOrDefault(m => m.Length > 1 && m[^1].Equals(torrent.Name, StringComparison.OrdinalIgnoreCase));

        return namesake?[0] ?? torrent.Name;
    }

    private DebridClientTorrent Map(UsenetInfoResult usenet)
    {
        return new()
        {
            Id = usenet.Hash,
            Filename = usenet.Name,
            OriginalFilename = usenet.Name,
            Hash = usenet.Hash,
            Bytes = usenet.Size,
            OriginalBytes = usenet.Size,
            Host = usenet.DownloadPresent.ToString(),
            Split = 0,
            Progress = (Int64)(usenet.Progress * 100.0),
            Status = usenet.DownloadState,
            Type = DownloadType.Nzb,
            Added = ChangeTimeZone(usenet.CreatedAt)!.Value,
            Files = (usenet.Files ?? []).Select(m => new DebridClientFile
                                        {
                                            Path = String.Join("/", m.Name.Split('/').Skip(1)),
                                            Bytes = m.Size,
                                            Id = m.Id,
                                            Selected = true
                                        })
                                        .ToList(),
            Links = [],
            Ended = ChangeTimeZone(usenet.UpdatedAt),
            Speed = usenet.DownloadSpeed,
            Seeders = 0
        };
    }

    private async Task<T> HandleErrors<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (RateLimitException)
        {
            throw;
        }
        catch (Exception ex) when (ex.InnerException is RateLimitException rateLimitException)
        {
            throw rateLimitException;
        }
        catch (TorBoxException ex) when (IsRateLimit(ex))
        {
            coordinator.UpdateCooldown(TorBoxApiHost, TimeSpan.FromMinutes(2));

            throw new RateLimitException(ex.Message, TimeSpan.FromMinutes(2));
        }
        catch (Exception ex) when (ex.Message.Contains("slow_down", StringComparison.OrdinalIgnoreCase))
        {
            coordinator.UpdateCooldown(TorBoxApiHost, TimeSpan.FromMinutes(2));

            throw new RateLimitException(ex.Message, TimeSpan.FromMinutes(2));
        }
    }

    private async Task HandleErrors(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RateLimitException)
        {
            throw;
        }
        catch (Exception ex) when (ex.InnerException is RateLimitException rateLimitException)
        {
            throw rateLimitException;
        }
        catch (TorBoxException ex) when (IsRateLimit(ex))
        {
            coordinator.UpdateCooldown(TorBoxApiHost, TimeSpan.FromMinutes(2));

            throw new RateLimitException(ex.Message, TimeSpan.FromMinutes(2));
        }
        catch (Exception ex) when (ex.Message.Contains("slow_down", StringComparison.OrdinalIgnoreCase))
        {
            coordinator.UpdateCooldown(TorBoxApiHost, TimeSpan.FromMinutes(2));

            throw new RateLimitException(ex.Message, TimeSpan.FromMinutes(2));
        }
    }

    private async Task<String> HandleAddTorrentErrors(Func<Boolean, Task<String>> action, Func<String> getHash)
    {
        try
        {
            return await HandleErrors(() => action(false));
        }
        catch (TorBoxException ex) when (IsAlreadyQueued(ex))
        {
            var hash = getHash().ToLowerInvariant();

            logger.LogInformation("Torrent {Hash} is already queued on TorBox, tracking the queued download", hash);

            return hash;
        }
    }

    private static Boolean IsAlreadyQueued(TorBoxException exception)
    {
        return exception.Error.Equals("DIFF_ISSUE", StringComparison.OrdinalIgnoreCase)
               && exception.ErrorDetail?.Contains("already queued", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static Boolean IsNotFound(TorBoxException exception)
    {
        return exception.Error.Equals("ITEM_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     TorBox can report an error for a delete that it carried out, so look the download up again.
    /// </summary>
    protected virtual async Task<Boolean> IsListed(String hash)
    {
        try
        {
            return await GetClient().Torrents.GetHashInfoAsync(hash, true) != null;
        }
        catch (TorBoxException ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    private static Boolean IsRateLimit(TorBoxException exception)
    {
        return exception.Error.Equals("RATE_LIMIT", StringComparison.OrdinalIgnoreCase)
               || exception.Error.Equals("RATE_LIMIT_EXCEEDED", StringComparison.OrdinalIgnoreCase)
               || exception.Error.Equals("ACTIVE_LIMIT", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<String> HandleAddUsenetErrors(Func<Boolean, Task<String>> action)
    {
        return await HandleErrors(() => action(false));
    }

    private DateTimeOffset? ChangeTimeZone(DateTimeOffset? dateTimeOffset)
    {
        if (_offset == null)
        {
            return dateTimeOffset;
        }

        return dateTimeOffset?.Subtract(_offset.Value).ToOffset(_offset.Value);
    }

    private async Task<DebridClientTorrent?> GetInfo(String id, DownloadType type)
    {
        return await HandleErrors(async () =>
        {
            if (type == DownloadType.Nzb)
            {
                var usenet = await GetClient().Usenet.GetHashInfoAsync(id, true);

                if (usenet != null)
                {
                    return Map(usenet);
                }
            }
            else if (Int32.TryParse(id, out var torrentId))
            {
                var result = await GetClient().Torrents.GetIdInfoAsync(torrentId, true);

                if (result != null)
                {
                    return Map(result);
                }
            }
            else
            {
                var result = await GetClient().Torrents.GetHashInfoAsync(id, true);

                if (result != null)
                {
                    return result.DownloadState == "queued" ? MapQueued(result) : Map(result);
                }
            }

            return null;
        });
    }

    public static void MoveHashDirContents(String extractPath, Torrent torrent)
    {
        var hashDir = Path.Combine(extractPath, torrent.Hash);

        if (Directory.Exists(hashDir))
        {
            var innerFolder = Directory.GetDirectories(hashDir)[0];

            var moveDir = extractPath;

            if (!extractPath.EndsWith(torrent.RdName!))
            {
                moveDir = hashDir;
            }

            foreach (var file in Directory.GetFiles(innerFolder))
            {
                var destFile = Path.Combine(moveDir, Path.GetFileName(file));
                File.Move(file, destFile);
            }

            foreach (var dir in Directory.GetDirectories(innerFolder))
            {
                var destDir = Path.Combine(moveDir, Path.GetFileName(dir));
                Directory.Move(dir, destDir);
            }

            if (!extractPath.Contains(torrent.RdName!))
            {
                Directory.Delete(innerFolder, true);
            }
            else
            {
                Directory.Delete(hashDir, true);
            }
        }
    }

    private TorrentStatus LogUnmappedStatus(String? status, Torrent torrent)
    {
        if (!String.IsNullOrWhiteSpace(status))
        {
            logger.LogInformation("TorBoxDebridClient encountered an unmapped status: {Status} for torrent {TorrentName} with previous status {PreviousStatus}",
                                  status,
                                  torrent.RdName,
                                  torrent.RdStatus);
        }

        // Once TorBox has acknowledged the torrent, an unknown provider-side status should not fall all the way back to
        // the local queue state. Treat it as provider-side processing so the UI does not incorrectly show
        // "Not Yet Added to Provider" while TorBox is already handling it.
        return torrent.RdStatus is null or TorrentStatus.Queued ? TorrentStatus.Processing : torrent.RdStatus.Value;
    }

    private void Log(String message, Torrent? torrent = null)
    {
        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogDebug(message);
    }
}

public enum QueuedStartResult
{
    Started,
    Full,
    Skipped
}
