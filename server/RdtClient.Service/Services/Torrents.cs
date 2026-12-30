using System.Globalization;
using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.BackgroundServices;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Wrappers;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Services;

public class Torrents(
    ILogger<Torrents> logger,
    ITorrentData torrentData,
    IDownloads downloads,
    IProcessFactory processFactory,
    IFileSystem fileSystem,
    IEnricher enricher,
    AllDebridDebridClient allDebridDebridClient,
    PremiumizeDebridClient premiumizeDebridClient,
    RealDebridDebridClient realDebridDebridClient,
    DebridLinkClient debridLinkClient,
    TorBoxDebridClient torBoxDebridClient,
    HighwayDebridClient highwayDebridClient,
    ISettings settings,
    ITorrentRunnerState runnerState)
{
    private static readonly SemaphoreSlim RealDebridUpdateLock = new(1, 1);

    private static readonly SemaphoreSlim TorrentResetLock = new(1, 1);

    // Path reservations are shared across torrents, not just downloads within one torrent.
    private static readonly SemaphoreSlim LocalPathLock = new(1, 1);

    // Adding links and switching hosts check the item's downloads, then replace them: two submissions at once would both
    // see an empty item and add two link sets that download into the same file names.
    private static readonly SemaphoreSlim DdlLinksLock = new(1, 1);

    private static readonly TimeSpan TorBoxListingGracePeriod = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    private static DateTimeOffset? _rotationObservingSince;

    private IDebridClient DebridClient
    {
        get
        {
            return settings.Current.Provider.Provider switch
            {
                Provider.Premiumize => premiumizeDebridClient,
                Provider.RealDebrid => realDebridDebridClient,
                Provider.AllDebrid => allDebridDebridClient,
                Provider.DebridLink => debridLinkClient,
                Provider.TorBox => torBoxDebridClient,
                Provider.HIGHWAY => highwayDebridClient,
                _ => throw new("Invalid Provider")
            };
        }
    }

    public virtual (Int64 Speed, Int64 BytesTotal, Int64 BytesDone) GetDownloadStats(Guid downloadId)
    {
        return runnerState.GetStats(downloadId);
    }

    public virtual async Task<IList<Torrent>> Get()
    {
        var torrents = await torrentData.Get();

        return torrents;
    }

    public virtual async Task<Torrent?> GetByHash(String hash)
    {
        var torrent = await torrentData.GetByHash(hash);

        if (torrent != null)
        {
            await UpdateTorrentClientData(torrent);
        }

        return torrent;
    }

    public virtual async Task PrepareLocalPath(Torrent torrent, Download download)
    {
        if (torrent.LocalPathOptions == 0 && String.IsNullOrWhiteSpace(torrent.LocalPathPlan))
        {
            return;
        }

        await LocalPathLock.WaitAsync();

        try
        {
            // Another download from this torrent may have reserved its path since the runner's snapshot.
            var current = await torrentData.GetById(torrent.TorrentId)
                          ?? throw new InvalidOperationException("Cannot prepare a local path for a deleted torrent.");

            torrent.LocalPathOptions = current.LocalPathOptions;
            torrent.LocalPathPlan = current.LocalPathPlan;

            var plan = LocalPathHelper.CreateOrExtendPlan(torrent,
                                                          download,
                                                          settings.Current.DownloadClient,
                                                          await torrentData.Get(),
                                                          fileSystem);

            if (plan == null)
            {
                // Unsupported downloaders/archives keep their original layout. Persist this decision
                // so a missing plan cannot later be mistaken for an unclaimed managed download.
                await torrentData.UseLegacyLocalPaths(torrent.TorrentId);
                torrent.LocalPathOptions = 0;

                return;
            }

            var serializedPlan = LocalPathHelper.SerializePlan(plan);

            if (!String.Equals(serializedPlan, torrent.LocalPathPlan, StringComparison.Ordinal))
            {
                // Persist the ownership claim before any downloader creates or replaces a file.
                await torrentData.UpdateLocalPathPlan(torrent.TorrentId, serializedPlan);
                torrent.LocalPathPlan = serializedPlan;
            }
        }
        finally
        {
            LocalPathLock.Release();
        }
    }

    public async Task UpdateCategory(String hash, String? category)
    {
        var torrent = await torrentData.GetByHash(hash);

        if (torrent == null)
        {
            return;
        }

        Log($"Update category to {category}", torrent);

        await torrentData.UpdateCategory(torrent.TorrentId, category);
    }

    public virtual async Task<Torrent> AddNzbLinkToDebridQueue(String nzbLink, Torrent torrent)
    {
        torrent.RdStatus = TorrentStatus.Queued;

        try
        {
            var uri = new Uri(nzbLink);
            var lastSegment = uri.Segments.LastOrDefault()?.TrimEnd('/');
            torrent.RdName = !String.IsNullOrWhiteSpace(lastSegment) ? lastSegment : "Unknown NZB";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ex.Message}, trying to parse {nzbLink}", ex.Message, nzbLink);

            throw new($"{ex.Message}, trying to parse {nzbLink}");
        }

        var nzbHash = ComputeMd5Hash(nzbLink);
        var nzbNewTorrent = await AddQueued(nzbHash, nzbLink, false, DownloadType.Nzb, torrent);
        Log($"Adding {nzbLink} with hash {nzbHash} (nzb link) to queue");

        await CopyAddedTorrent(nzbNewTorrent);

        return nzbNewTorrent;
    }

    public virtual async Task<Torrent> AddNzbFileToDebridQueue(Byte[] bytes, String? fileName, Torrent torrent)
    {
        torrent.RdName = fileName ?? "Unknown NZB";
        torrent.RdStatus = TorrentStatus.Queued;

        try
        {
            using var stream = new MemoryStream(bytes);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null
            };

            using var reader = XmlReader.Create(stream, settings);
            var doc = XDocument.Load(reader);
            var nzbNamespace = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

            var title = doc.Root?
                           .Elements(nzbNamespace + "head")
                           .Elements(nzbNamespace + "meta")
                           .FirstOrDefault(x => x.Attribute("type")?.Value == "name")
                           ?
                           .Value;

            if (String.IsNullOrWhiteSpace(title))
            {
                title = doc.Root?
                           .Elements(nzbNamespace + "head")
                           .Elements(nzbNamespace + "meta")
                           .FirstOrDefault(x => x.Attribute("type")?.Value == "title")
                           ?
                           .Value;
            }

            if (!String.IsNullOrWhiteSpace(title))
            {
                torrent.RdName = title.Trim();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ex.Message}, trying to parse NZB file contents", ex.Message);

            throw new($"{ex.Message}, trying to parse NZB file contents");
        }

        var nzbHash = ComputeMd5HashFromBytes(bytes);
        var nzbFileAsBase64 = Convert.ToBase64String(bytes);
        var nzbNewTorrent = await AddQueued(nzbHash, nzbFileAsBase64, true, DownloadType.Nzb, torrent);
        Log($"Adding {nzbHash} (nzb file) to queue", nzbNewTorrent);

        await CopyAddedTorrent(nzbNewTorrent);

        return nzbNewTorrent;
    }

    public virtual async Task<Torrent> AddDdlToDebridQueue(String postUrl, String title, Torrent torrent)
    {
        var hash = DirectDownloadHelper.Hash(postUrl);
        var existing = await torrentData.GetByHash(hash);

        if (existing != null)
        {
            return existing;
        }

        torrent.RdName = title;
        torrent.RdStatus = TorrentStatus.Queued;

        var newTorrent = await AddQueued(hash, postUrl, false, DownloadType.Ddl, torrent);

        Log($"Adding {postUrl} (direct download) to queue, waiting for links", newTorrent);

        try
        {
            await DirectDownloadHelper.NotifyWaiting(Settings.Get.General.DdlWaitingWebhook, title, postUrl);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send the direct-download waiting notification: {Message}", ex.Message);
        }

        await CopyAddedTorrent(newTorrent);

        return newTorrent;
    }

    /// <summary>
    ///     Adds a direct-download item straight from pasted hoster links, without a post or an indexer. The links are its
    ///     payload, stored like a file so a retry adds them again instead of waiting for links nobody sends.
    /// </summary>
    public virtual async Task<Torrent> AddDdlLinksToDebridQueue(String linksText, String? name, Torrent torrent)
    {
        var parts = DirectDownloadHelper.PlanParts(linksText, Settings.Get.General.DdlHostPreference);

        if (parts.Count == 0)
        {
            throw new("No links found in the submitted text");
        }

        var hash = DirectDownloadHelper.LinksHash(linksText);

        if (await torrentData.GetByHash(hash) != null)
        {
            throw new("These links were already added");
        }

        torrent.RdName = String.IsNullOrWhiteSpace(name) ? DirectDownloadHelper.ReleaseName(parts[0].Link) : name.Trim();
        torrent.RdStatus = TorrentStatus.Queued;

        var newTorrent = await AddQueued(hash, Convert.ToBase64String(Encoding.UTF8.GetBytes(linksText)), true, DownloadType.Ddl, torrent);

        Log($"Adding {torrent.RdName} (direct download) from pasted links", newTorrent);

        await AddDdlLinks(newTorrent.TorrentId, linksText);

        await CopyAddedTorrent(newTorrent);

        return newTorrent;
    }

    public virtual async Task<Torrent?> GetDdlByPostUrl(String postUrl)
    {
        var torrent = await torrentData.GetByHash(DirectDownloadHelper.Hash(postUrl));

        return torrent?.Type == DownloadType.Ddl ? torrent : null;
    }

    public virtual async Task<Int32> AddDdlLinks(Guid torrentId, String linksText)
    {
        await DdlLinksLock.WaitAsync();

        try
        {
            return await AddDdlLinksLocked(torrentId, linksText);
        }
        finally
        {
            DdlLinksLock.Release();
        }
    }

    private async Task<Int32> AddDdlLinksLocked(Guid torrentId, String linksText)
    {
        var torrent = await torrentData.GetById(torrentId) ?? throw new($"Torrent {torrentId} not found");

        if (torrent.Type != DownloadType.Ddl)
        {
            throw new("This item is not a direct download");
        }

        if (torrent.Downloads.Count > 0 || torrent.Completed != null)
        {
            throw new("Links were already added to this item");
        }

        var parts = DirectDownloadHelper.PlanParts(linksText, Settings.Get.General.DdlHostPreference);

        if (parts.Count == 0)
        {
            throw new("No links found in the submitted text");
        }

        foreach (var part in parts)
        {
            await downloads.TryAddForTorrent(torrent.TorrentId,
                                             new()
                                             {
                                                 FileName = null,
                                                 RestrictedLink = part.Link,
                                                 Mirrors = part.Mirrors.Count > 0 ? String.Join('\n', part.Mirrors) : null
                                             });
        }

        await torrentData.UpdateDdlFallbackLinks(torrent.TorrentId, DirectDownloadHelper.FallbackLinks(linksText, Settings.Get.General.DdlHostPreference));

        var now = DateTimeOffset.UtcNow;

        torrent.RdStatus = TorrentStatus.Finished;
        torrent.RdStatusRaw = "links added";
        torrent.RdProgress = 100;
        torrent.RdAdded = now;
        torrent.RdEnded = now;

        await torrentData.UpdateRdData(torrent);
        await torrentData.UpdateFilesSelected(torrent.TorrentId, now);

        Log($"Added {parts.Count} direct-download links ({parts.Sum(p => p.Mirrors.Count)} mirrors)", torrent);

        return parts.Count;
    }

    /// <summary>
    ///     Replaces the downloads of a direct-download item with the links of its next fallback host. Only done before any
    ///     download has started, so files of two packagings never mix. Returns the new host, or null when it cannot switch.
    /// </summary>
    public virtual async Task<String?> SwitchDdlHost(Guid torrentId)
    {
        await DdlLinksLock.WaitAsync();

        try
        {
            return await SwitchDdlHostLocked(torrentId);
        }
        finally
        {
            DdlLinksLock.Release();
        }
    }

    private async Task<String?> SwitchDdlHostLocked(Guid torrentId)
    {
        var torrent = await torrentData.GetById(torrentId);

        if (torrent?.Type != DownloadType.Ddl || String.IsNullOrWhiteSpace(torrent.DdlFallbackLinks) || torrent.Downloads.Any(m => m.DownloadStarted != null))
        {
            return null;
        }

        var hostPreference = Settings.Get.General.DdlHostPreference;
        var parts = DirectDownloadHelper.PlanParts(torrent.DdlFallbackLinks, hostPreference);

        if (parts.Count == 0)
        {
            return null;
        }

        await DeleteWebDownloads(torrent, keepDownloads: false);
        await downloads.DeleteForTorrent(torrentId);

        foreach (var part in parts)
        {
            await downloads.TryAddForTorrent(torrentId,
                                             new()
                                             {
                                                 FileName = null,
                                                 RestrictedLink = part.Link,
                                                 Mirrors = part.Mirrors.Count > 0 ? String.Join('\n', part.Mirrors) : null
                                             });
        }

        await torrentData.UpdateDdlFallbackLinks(torrentId, DirectDownloadHelper.FallbackLinks(torrent.DdlFallbackLinks, hostPreference));

        var host = DirectDownloadHelper.HostOf(parts[0].Link);

        Log($"Switched direct download to {host} ({parts.Count} links)", torrent);

        return host;
    }

    public async Task<String> UseLinkFileName(Guid downloadId, String unrestrictedLink, String restrictedLink, String? providerFileName)
    {
        var fileName = DirectDownloadHelper.FileNameFromLinks(unrestrictedLink, restrictedLink, providerFileName);

        if (fileName == null)
        {
            // No source names the file. A generic endpoint name ("dl") would be shared by every part and each would
            // overwrite the last, so the part gets a name of its own.
            fileName = $"{DirectDownloadHelper.FileNameFromLink(unrestrictedLink)}-{downloadId:N}";

            logger.LogWarning("No file name found for {restrictedLink}, saving it as {fileName}", restrictedLink, fileName);
        }

        await downloads.UpdateFileName(downloadId, fileName);

        return fileName;
    }

    /// <summary>
    ///     Pasted links without a name are listed under the host name when no link names a file. Once the debrid service
    ///     reports the file name, the item takes it, as long as no download has started in the old folder.
    /// </summary>
    public virtual async Task UseFileNameAsReleaseName(Torrent torrent, Download download)
    {
        if (torrent is not { Type: DownloadType.Ddl, IsFile: true } || download.FileName == null)
        {
            return;
        }

        // The stand-in name UseLinkFileName makes up when no source names the file.
        if (download.FileName.EndsWith($"-{download.DownloadId:N}", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var name = DirectDownloadHelper.ReleaseNameFromFile(download.FileName);
            var current = await torrentData.GetById(torrent.TorrentId);

            if (name == null || current?.RdName == null || current.RdName == name || current.Downloads.Any(m => m.DownloadStarted != null))
            {
                return;
            }

            var payloadContent = await GetPayloadContent(current);

            if (payloadContent == null || !DirectDownloadHelper.IsHostName(current.RdName, Encoding.UTF8.GetString(Convert.FromBase64String(payloadContent))))
            {
                return;
            }

            await torrentData.UpdateRdName(torrent.TorrentId, name);

            torrent.RdName = name;

            if (download.Torrent != null)
            {
                download.Torrent.RdName = name;
            }

            Log($"Renamed direct download from {current.RdName} to {name}", download, torrent);
        }
        catch (Exception ex)
        {
            // The name is cosmetic, the download carries on under the old one.
            logger.LogWarning(ex, "Could not rename the direct download after {fileName}: {Message}", download.FileName, ex.Message);
        }
    }

    public virtual async Task<Torrent> AddMagnetToDebridQueue(String magnetLink, Torrent torrent)
    {
        var enriched = await enricher.EnrichMagnetLink(magnetLink);
        MagnetLink magnet;

        try
        {
            magnet = MagnetLink.Parse(magnetLink);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ex.Message}, trying to parse {magnetLink}", ex.Message, magnetLink);

            throw new($"{ex.Message}, trying to parse {magnetLink}");
        }

        if (!String.IsNullOrWhiteSpace(settings.Current.General.BannedTrackers))
        {
            var bannedTrackers = settings.Current.General.BannedTrackers.Split(',');

            foreach (var bannedTracker in bannedTrackers)
            {
                var bannedTrackerCompare = bannedTracker.Trim().ToLower();

                if (String.IsNullOrWhiteSpace(bannedTrackerCompare))
                {
                    continue;
                }

                if (magnet.AnnounceUrls != null)
                {
                    var bannedUrls = magnet.AnnounceUrls.Where(m => m.Trim().ToLower().Contains(bannedTrackerCompare)).ToList();

                    if (bannedUrls.Count > 0)
                    {
                        var bannedUrlsString = String.Join(", ", bannedUrls);

                        throw new($"Cannot add torrent, the torrent contains banned trackers: {bannedUrlsString}.");
                    }
                }
            }
        }

        torrent.RdStatus = TorrentStatus.Queued;
        torrent.RdName = magnet.Name;

        var hash = magnet.InfoHashes.V1OrV2.ToHex();
        var newTorrent = await AddQueued(hash, enriched, false, DownloadType.Torrent, torrent);

        Log($"Adding {hash} (magnet link) to queue", newTorrent);
        await CopyAddedTorrent(newTorrent);

        return newTorrent;
    }

    public virtual async Task<Torrent> AddFileToDebridQueue(Byte[] bytes, Torrent torrent)
    {
        var enriched = await enricher.EnrichTorrentBytes(bytes);

        String fileAsBase64;

        TorrentFileInfo monoTorrent;

        if (enriched.SequenceEqual(bytes))
        {
            fileAsBase64 = Convert.ToBase64String(bytes);
            logger.LogDebug($"bytes {bytes}");
        }
        else
        {
            fileAsBase64 = Convert.ToBase64String(enriched);
            logger.LogDebug($"enriched bytes {enriched}");
        }

        try
        {
            monoTorrent = await TorrentFileHelper.Read(bytes);
        }
        catch (Exception ex)
        {
            throw new($"{ex.Message}, trying to parse {fileAsBase64}");
        }

        if (!String.IsNullOrWhiteSpace(settings.Current.General.BannedTrackers))
        {
            var bannedTrackers = settings.Current.General.BannedTrackers.Split(',');

            foreach (var bannedTracker in bannedTrackers)
            {
                var bannedTrackerCompare = bannedTracker.Trim().ToLower();

                if (String.IsNullOrWhiteSpace(bannedTrackerCompare))
                {
                    continue;
                }

                if (!String.IsNullOrWhiteSpace(monoTorrent.Source) && monoTorrent.Source.Contains(bannedTracker))
                {
                    throw new($"Cannot add torrent, the torrent source '{monoTorrent.Source}' is a banned tracker.");
                }

                if (monoTorrent.AnnounceUrls.Count > 0)
                {
                    var bannedUrls = monoTorrent.AnnounceUrls.Where(m => m.Trim().ToLower().Contains(bannedTrackerCompare)).ToList();

                    if (bannedUrls.Count > 0)
                    {
                        var bannedUrlsString = String.Join(", ", bannedUrls);

                        throw new($"Cannot add torrent, the torrent contains banned trackers: {bannedUrlsString}.");
                    }
                }
            }
        }

        torrent.RdStatus = TorrentStatus.Queued;
        torrent.RdName = monoTorrent.Name;

        var hash = monoTorrent.InfoHash;

        var newTorrent = await AddQueued(hash, fileAsBase64, true, DownloadType.Torrent, torrent);

        Log($"Adding {hash} (torrent file) to queue", newTorrent);

        await CopyAddedTorrent(newTorrent);

        return newTorrent;
    }

    private async Task CopyAddedTorrent(Torrent torrent)
    {
        if (String.IsNullOrWhiteSpace(settings.Current.General.CopyAddedTorrents) || String.IsNullOrWhiteSpace(torrent.RdName))
        {
            return;
        }

        try
        {
            if (!fileSystem.Directory.Exists(settings.Current.General.CopyAddedTorrents))
            {
                fileSystem.Directory.CreateDirectory(settings.Current.General.CopyAddedTorrents);
            }

            var extension = torrent.Type switch
            {
                DownloadType.Nzb => ".nzb",
                DownloadType.Torrent => torrent.IsFile ? ".torrent" : ".magnet",
                DownloadType.Ddl => ".url",
                _ => throw new ArgumentException("Unexpected DownloadType")
            };

            var copyFileName = Path.Combine(settings.Current.General.CopyAddedTorrents, FileHelper.RemoveInvalidFileNameChars(torrent.RdName));

            if (!copyFileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                copyFileName += extension;
            }

            if (fileSystem.File.Exists(copyFileName))
            {
                fileSystem.File.Delete(copyFileName);
            }

            var payloadContent = await GetPayloadContent(torrent);

            if (String.IsNullOrWhiteSpace(payloadContent))
            {
                return;
            }

            if (torrent.IsFile)
            {
                var bytes = Convert.FromBase64String(payloadContent);
                await fileSystem.File.WriteAllBytesAsync(copyFileName, bytes);
            }
            else
            {
                await fileSystem.File.WriteAllTextAsync(copyFileName, payloadContent);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"Unable to create torrent blackhole directory: {settings.Current.General.CopyAddedTorrents}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Adds torrent in database to debrid provider and updates database accordingly.
    /// </summary>
    /// <param name="torrent">The torrent from the database to upload to the debrid provider</param>
    /// <returns>Updated torrent</returns>
    /// <exception cref="Exception">When RdId is not null or the stored source payload is missing.</exception>
    public async Task DequeueFromDebridQueue(Torrent torrent)
    {
        if (torrent.RdId != null)
        {
            throw new("Torrent already added to debrid provider, cannot dequeue");
        }

        var payloadContent = await GetPayloadContent(torrent);

        if (payloadContent == null)
        {
            throw new("Torrent has no torrent file or magnet link");
        }

        logger.LogDebug("Adding {hash} to debrid provider {torrentInfo}", torrent.Hash, torrent.ToLog());

        await RealDebridUpdateLock.WaitAsync();

        try
        {
            String id;

            if (torrent.Type == DownloadType.Nzb)
            {
                id = torrent.IsFile
                    ? await DebridClient.AddNzbFile(Convert.FromBase64String(payloadContent), torrent.RdName)
                    : await DebridClient.AddNzbLink(payloadContent);
            }
            else
            {
                id = torrent.IsFile
                    ? await DebridClient.AddTorrentFile(Convert.FromBase64String(payloadContent))
                    : await DebridClient.AddTorrentMagnet(payloadContent);
            }

            await torrentData.UpdateRdId(torrent, id);

            await UpdateTorrentClientData(torrent);
        }
        finally
        {
            RealDebridUpdateLock.Release();
        }
    }

    public virtual async Task<IList<DebridClientAvailableFile>> GetAvailableFiles(String hash)
    {
        var result = await DebridClient.GetAvailableFiles(hash);

        return result;
    }

    public async Task<Boolean> SelectFiles(Guid torrentId)
    {
        var torrent = await GetById(torrentId);

        if (torrent == null)
        {
            return true;
        }

        var selected = await DebridClient.SelectFiles(torrent);

        if (selected == null)
        {
            logger.LogWarning("File list not yet available from the debrid provider, retrying file selection next cycle {torrentInfo}", torrent.ToLog());

            return false;
        }

        if (selected == 0)
        {
            await MarkAllFilesExcluded(torrent);
        }

        return true;
    }

    public async Task CreateDownloads(Guid torrentId)
    {
        var torrent = await GetById(torrentId);

        if (torrent == null)
        {
            return;
        }

        var downloadInfos = await DebridClient.GetDownloadInfos(torrent);

        if (downloadInfos == null)
        {
            return;
        }

        if (downloadInfos.Count == 0)
        {
            await MarkAllFilesExcluded(torrent);

            return;
        }

        foreach (var downloadInfo in downloadInfos)
        {
            var addResult = await downloads.TryAddForTorrent(torrent.TorrentId, downloadInfo);

            switch (addResult)
            {
                case DownloadAddResult.Added:
                case DownloadAddResult.AlreadyExists:
                    continue;
                case DownloadAddResult.TorrentMissing:
                    logger.LogDebug("Stopping download creation because the torrent was deleted concurrently. TorrentId: {torrentId}", torrent.TorrentId);

                    return;
                case DownloadAddResult.InvalidInput:
                    logger.LogDebug("Skipping download creation because the provider returned an invalid download link. TorrentId: {torrentId}", torrent.TorrentId);

                    continue;
                default:
                    throw new ArgumentOutOfRangeException(nameof(addResult), addResult, null);
            }
        }
    }

    /// <summary>
    ///     Logs a message to the console, sets the error on the torrent and ensures it is not retried.
    /// </summary>
    /// <param name="torrent">The torrent to mark as "All files excluded"</param>
    private async Task MarkAllFilesExcluded(Torrent torrent)
    {
        logger.LogInformation("All files excluded by filters (IncludeRegex: {includeRegex}, ExcludeRegex: {excludeRegex}, DownloadMinSize: {downloadMinSize}) {torrentInfo}",
                              torrent.IncludeRegex,
                              torrent.ExcludeRegex,
                              torrent.DownloadMinSize,
                              torrent.ToLog());

        await torrentData.UpdateRetry(torrent.TorrentId, null, torrent.TorrentRetryAttempts);
        await torrentData.UpdateComplete(torrent.TorrentId, "All files excluded", DateTimeOffset.Now, false);
    }

    public virtual async Task Delete(Guid torrentId, Boolean deleteData, Boolean deleteRdTorrent, Boolean deleteLocalFiles)
    {
        var torrent = await GetById(torrentId);

        if (torrent == null)
        {
            return;
        }

        var localPathPlan = LocalPathHelper.GetPlan(torrent);

        Log($"Deleting", torrent);

        await UpdateComplete(torrentId, "Torrent deleted", DateTimeOffset.UtcNow, false);

        foreach (var download in torrent.Downloads)
        {
            var retry = 10;

            while (runnerState.ActiveDownloadClients.TryGetValue(download.DownloadId, out var downloadClient))
            {
                Log($"Cancelling download", download, torrent);

                await downloadClient.Cancel();

                await Task.Delay(500);

                retry++;

                if (retry > 5)
                {
                    break;
                }
            }

            retry = 10;

            while (runnerState.ActiveUnpackClients.TryGetValue(download.DownloadId, out var unpackClient))
            {
                Log($"Cancelling unpack", download, torrent);

                unpackClient.Cancel();

                await Task.Delay(500);

                retry++;

                if (retry > 10)
                {
                    break;
                }
            }
        }

        if (deleteLocalFiles && localPathPlan != null)
        {
            // Retain the persisted ownership plan if cleanup refuses an unowned/reparse path
            // or encounters an I/O error, so the failed cleanup can be retried safely.
            Log("Deleting files owned by the saved local path plan", torrent);
            LocalPathHelper.DeleteFiles(localPathPlan, fileSystem);
        }

        if (deleteRdTorrent && torrent.Type == DownloadType.Ddl)
        {
            await DeleteWebDownloads(torrent, keepDownloads: !deleteData);
        }

        if (deleteData)
        {
            Log($"Deleting RdtClient data", torrent);

            await torrentData.Delete(torrentId);
        }

        if (deleteRdTorrent && torrent.RdId != null)
        {
            Log($"Deleting RealDebrid Torrent", torrent);

            try
            {
                await DebridClient.Delete(torrent);
            }
            catch
            {
                // ignored
            }
        }

        if (deleteLocalFiles && localPathPlan == null && torrent.LocalPathOptions == 0 && !String.IsNullOrWhiteSpace(torrent.RdName))
        {
            var downloadPath = DownloadPath(torrent, settings.Current);
            downloadPath = Path.Combine(downloadPath, torrent.RdName);

            Log($"Deleting local files in {downloadPath}", torrent);

            if (Directory.Exists(downloadPath))
            {
                var retry = 0;

                while (true)
                {
                    try
                    {
                        Directory.Delete(downloadPath, true);

                        break;
                    }
                    catch
                    {
                        retry++;

                        if (retry >= 3)
                        {
                            throw;
                        }

                        await Task.Delay(1000);
                    }
                }
            }
        }
    }

    private async Task DeleteWebDownloads(Torrent torrent, Boolean keepDownloads)
    {
        if (settings.Current.Provider.Provider != Provider.TorBox)
        {
            return;
        }

        foreach (var job in torrent.Downloads.Where(m => m.TorBoxWebDownloadId.HasValue).GroupBy(m => m.TorBoxWebDownloadId!.Value))
        {
            if (await TryDeleteWebDownload(job.Key) && keepDownloads)
            {
                foreach (var download in job)
                {
                    await downloads.ClearWebDownloadId(download.DownloadId, job.Key);
                }
            }
        }
    }

    public async Task DiscardFailedWebDownload(Download download)
    {
        if (download.TorBoxWebDownloadId is not { } webId || settings.Current.Provider.Provider != Provider.TorBox)
        {
            return;
        }

        await TryDeleteWebDownload(webId);
        await downloads.ClearWebDownloadId(download.DownloadId, webId);
        download.TorBoxWebDownloadId = null;
    }

    private async Task<Boolean> TryDeleteWebDownload(Int32 webId)
    {
        try
        {
            await torBoxDebridClient.DeleteWebDownload(webId);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete TorBox web download {WebId}", webId);

            return false;
        }
    }

    public async Task<String?> SwitchToNextMirror(Download download)
    {
        var webId = download.TorBoxWebDownloadId;
        var mirror = await downloads.SwitchToNextMirror(download.DownloadId);

        if (mirror != null && webId != null && settings.Current.Provider.Provider == Provider.TorBox)
        {
            await TryDeleteWebDownload(webId.Value);
        }

        return mirror;
    }

    public async Task<(String? Link, String? FileName, Int64? Size)> UnrestrictLink(Guid downloadId)
    {
        var download = await downloads.GetById(downloadId) ?? throw new($"Download with ID {downloadId} not found");

        Log("Unrestricting link", download, download.Torrent);

        if (download.Torrent!.Type == DownloadType.Ddl && DebridClient is TorBoxDebridClient torBox)
        {
            // TorBox fetches each hoster link first. Poll on later ticks without spending retries or switching mirrors.
            if (download.TorBoxWebDownloadId is not { } webId)
            {
                webId = await torBox.AddWebDownload(download.Path);
            }
            else if (await torBox.GetWebDownloadLink(webId) is { } ready)
            {
                await downloads.UpdateUnrestrictedLink(downloadId, ready.Link);

                return ready;
            }

            await downloads.QueueWebDownloadCheck(downloadId, webId, DateTimeOffset.UtcNow.AddSeconds(15));

            return (null, null, null);
        }

        String? resolvedLink = null;

        if (download.Torrent.Type == DownloadType.Ddl && await DebridClient.ResolveLink(download.Path) is { } parts)
        {
            if (parts is [{ Mirrors.Count: 0 } part])
            {
                // Not saved as the path: the provider's converted links may expire, so a retry resolves the original again.
                resolvedLink = part.Link;
            }
            else
            {
                await downloads.ExpandLink(downloadId,
                                           parts.Select(p => new DownloadInfo
                                                {
                                                    FileName = null,
                                                    RestrictedLink = p.Link,
                                                    Mirrors = p.Mirrors.Count > 0 ? String.Join('\n', p.Mirrors) : null
                                                })
                                                .ToList());

                Log($"Protected or folder link resolved to {parts.Count} downloads", download.Torrent);

                // The runner picks up the new downloads on its next tick.
                return (null, null, null);
            }
        }

        if (download.RetryCount > 0 && download.Torrent.Type != DownloadType.Ddl)
        {
            var refreshedPath = await TryRefreshDownloadPath(download);

            if (refreshedPath != null)
            {
                await downloads.UpdatePath(downloadId, refreshedPath);
                download.Path = refreshedPath;
            }
        }

        var (unrestrictedLink, fileName, size) = await DebridClient.UnrestrictWithFileName(download.Torrent!, resolvedLink ?? download.Path);

        await downloads.UpdateUnrestrictedLink(downloadId, unrestrictedLink);

        return (unrestrictedLink, fileName, size);
    }

    private async Task<String?> TryRefreshDownloadPath(Download download)
    {
        if (download.Torrent == null)
        {
            return null;
        }

        var downloadInfos = await DebridClient.GetDownloadInfos(download.Torrent);

        if (downloadInfos == null || downloadInfos.Count == 0)
        {
            Log("No download infos returned while refreshing path", download, download.Torrent);

            return null;
        }

        // Plans also record the source identity for downloads that predate the nullable
        // download column. Use it without changing their frozen destination on retry.
        var plan = LocalPathHelper.GetPlan(download.Torrent);

        if (download.ProviderPath == null && plan != null)
        {
            download.ProviderPath = plan.Files.GetValueOrDefault(download.DownloadId)?.ProviderPath
                                    ?? ProviderFileIdentity.ResolvePath(download.Torrent, download);
        }

        var matched = DownloadLinkMatcher.Match(downloadInfos, download);

        if (matched == null)
        {
            Log("Could not match download to refreshed provider link", download, download.Torrent);

            return null;
        }

        if (String.Equals(matched.RestrictedLink, download.Path, StringComparison.Ordinal))
        {
            return null;
        }

        Log("Refreshed download path from provider", download, download.Torrent);

        return matched.RestrictedLink;
    }

    public async Task<String> RetrieveFileName(Guid downloadId)
    {
        var download = await downloads.GetById(downloadId) ?? throw new($"Download with ID {downloadId} not found");

        Log($"Retrieving filename for", download, download.Torrent!);

        var fileName = await DebridClient.GetFileName(download);

        await downloads.UpdateFileName(downloadId, fileName);

        return fileName;
    }

    public async Task<Profile> GetProfile()
    {
        var user = await DebridClient.GetUser();

        var profile = new Profile
        {
            Provider = Enum.GetName(settings.Current.Provider.Provider),
            UserName = user.Username,
            Expiration = user.Expiration,
            Premium = user.Premium || user.Expiration.HasValue,
            CurrentVersion = UpdateChecker.CurrentVersion,
            LatestVersion = UpdateChecker.LatestVersion,
            IsInsecure = UpdateChecker.IsInsecure,
            DisableUpdateNotification = settings.Current.General.DisableUpdateNotifications
        };

        return profile;
    }

    public async Task UpdateRdData()
    {
        await RealDebridUpdateLock.WaitAsync();

        var torrents = await Get();

        try
        {
            var rdTorrents = await DebridClient.GetDownloads();
            var torrentsByRdId = CreateTorrentLookupByRdId(torrents);
            var providerTorrentsById = CreateProviderTorrentLookupById(rdTorrents);

            foreach (var rdTorrent in rdTorrents)
            {
                torrentsByRdId.TryGetValue(rdTorrent.Id, out var torrent);

                // TorBox migration from storing torrent hash in RdId to torrent ids.
                if (torrent == null
                    && Settings.Get.Provider.Provider == Provider.TorBox
                    && rdTorrent.Type == DownloadType.Torrent
                    && !String.IsNullOrWhiteSpace(rdTorrent.Hash)
                    && !String.IsNullOrWhiteSpace(rdTorrent.Id))
                {
                    torrent = torrents.FirstOrDefault(localTorrent => localTorrent is { Type: DownloadType.Torrent, ClientKind: null or Provider.TorBox }
                                                                      && !String.IsNullOrWhiteSpace(localTorrent.Hash)
                                                                      && !String.IsNullOrWhiteSpace(localTorrent.RdId)
                                                                      && localTorrent.RdId.Equals(localTorrent.Hash, StringComparison.OrdinalIgnoreCase)
                                                                      && localTorrent.Hash.Equals(rdTorrent.Hash, StringComparison.OrdinalIgnoreCase)
                                                                      && !IsRotatedOutCopy(localTorrent, rdTorrent));

                    if (torrent != null)
                    {
                        if (!String.IsNullOrWhiteSpace(torrent.RdId))
                        {
                            torrentsByRdId.Remove(torrent.RdId);
                        }

                        await torrentData.UpdateRdId(torrent, rdTorrent.Id);
                        torrent.RdId = rdTorrent.Id;
                        torrent.ClientKind = Provider.TorBox;
                        torrentsByRdId[rdTorrent.Id] = torrent;

                        logger.LogInformation("Migrated TorBox torrent RdId from hash to torrent id for {TorrentName} ({Hash}) -> {RdId}",
                                              torrent.RdName ?? rdTorrent.Filename,
                                              rdTorrent.Hash,
                                              rdTorrent.Id);
                    }
                }

                // HIGHWAY promotes a queued spool reference (32-hex id) to a numeric transfer id once a slot frees.
                if (torrent == null
                    && Settings.Get.Provider.Provider == Provider.HIGHWAY
                    && !String.IsNullOrWhiteSpace(rdTorrent.Id)
                    && Int64.TryParse(rdTorrent.Id, out _)
                    && !String.IsNullOrWhiteSpace(rdTorrent.Filename))
                {
                    torrent = torrents.FirstOrDefault(localTorrent => localTorrent.ClientKind is null or Provider.HIGHWAY
                                                                      && localTorrent.Type == rdTorrent.Type
                                                                      && !String.IsNullOrWhiteSpace(localTorrent.RdId)
                                                                      && localTorrent.RdId.Length == 32
                                                                      && localTorrent.RdId.All(Uri.IsHexDigit)
                                                                      && String.Equals(localTorrent.RdName, rdTorrent.Filename, StringComparison.OrdinalIgnoreCase));

                    if (torrent != null)
                    {
                        torrentsByRdId.Remove(torrent.RdId!);

                        await torrentData.UpdateRdId(torrent, rdTorrent.Id);
                        torrent.RdId = rdTorrent.Id;
                        torrent.ClientKind = Provider.HIGHWAY;
                        torrentsByRdId[rdTorrent.Id] = torrent;

                        logger.LogInformation("Promoted HIGHWAY spool reference to transfer id for {TorrentName} -> {RdId}",
                                              torrent.RdName ?? rdTorrent.Filename,
                                              rdTorrent.Id);
                    }
                }

                // Auto import torrents only torrents that have their files selected
                if (torrent == null && settings.Current.Provider.AutoImport)
                {
                    var newTorrent = new Torrent
                    {
                        Category = settings.Current.Provider.Default.Category,
                        DownloadClient = settings.Current.DownloadClient.Client,
                        LocalPathOptions = LocalPathHelper.GetOptions(settings.Current.DownloadClient),
                        DownloadAction =
                            settings.Current.Provider.Default.OnlyDownloadAvailableFiles ? TorrentDownloadAction.DownloadAvailableFiles : TorrentDownloadAction.DownloadAll,
                        HostDownloadAction = settings.Current.Provider.Default.HostDownloadAction,
                        FinishedActionDelay = settings.Current.Provider.Default.FinishedActionDelay,
                        FinishedAction = settings.Current.Provider.Default.FinishedAction,
                        DownloadMinSize = settings.Current.Provider.Default.MinFileSize,
                        IncludeRegex = settings.Current.Provider.Default.IncludeRegex,
                        ExcludeRegex = settings.Current.Provider.Default.ExcludeRegex,
                        TorrentRetryAttempts = settings.Current.Provider.Default.TorrentRetryAttempts,
                        DownloadRetryAttempts = settings.Current.Provider.Default.DownloadRetryAttempts,
                        DeleteOnError = settings.Current.Provider.Default.DeleteOnError,
                        Lifetime = settings.Current.Provider.Default.TorrentLifetime,
                        Priority = settings.Current.Provider.Default.Priority > 0 ? settings.Current.Provider.Default.Priority : null,
                        RdId = rdTorrent.Id
                    };

                    if (newTorrent.RdStatus == TorrentStatus.WaitingForFileSelection)
                    {
                        continue;
                    }

                    torrent = await torrentData.Add(rdTorrent.Id, rdTorrent.Hash, null, false, DownloadType.Torrent, settings.Current.DownloadClient.Client, newTorrent);
                    torrentsByRdId[rdTorrent.Id] = torrent;
                    torrents.Add(torrent);

                    await UpdateTorrentClientData(torrent, rdTorrent);
                }
                else if (torrent != null)
                {
                    await UpdateTorrentClientData(torrent, rdTorrent);
                }
            }

            foreach (var torrent in torrents.Where(m => m.Type != DownloadType.Ddl))
            {
                var rdTorrent = torrent.RdId != null && providerTorrentsById.TryGetValue(torrent.RdId, out var providerTorrent) ? providerTorrent : null;

                if (rdTorrent == null
                    && settings.Current.Provider.AutoDelete
                    && torrent.RdStatus != TorrentStatus.Queued
                    && torrent.RdStatus != TorrentStatus.Finished
                    && !IsAwaitingTorBoxListing(torrent)
                    && !IsReleasedTorBoxSlot(torrent))
                {
                    await Delete(torrent.TorrentId, true, false, true);
                }
            }

            if (settings.Current.Provider is { Provider: Provider.TorBox, TorBoxSlotRotation: true })
            {
                await RotateTorBoxSlots(torrents);
            }
        }
        finally
        {
            RealDebridUpdateLock.Release();
        }
    }

    /// <summary>
    ///     Slot rotation deletes failed torrents from TorBox; the torrent keeps its error until DeleteOnError removes it.
    /// </summary>
    private Boolean IsReleasedTorBoxSlot(Torrent torrent)
    {
        return settings.Current.Provider is { Provider: Provider.TorBox, TorBoxSlotRotation: true } && torrent is { Completed: not null, Error: not null };
    }

    /// <summary>
    ///     TorBox's lists can still show the download a torrent was rotated out of; it was created before the torrent was queued again.
    /// </summary>
    private static Boolean IsRotatedOutCopy(Torrent torrent, DebridClientTorrent rdTorrent)
    {
        return torrent.Rotations > 0 && rdTorrent.Added < torrent.RdAdded;
    }

    /// <summary>
    ///     Starts waiting TorBox torrents in rotation order and, when all slots are in use, moves one torrent that stopped making
    ///     progress back into the queue so the next sync can start a waiting torrent in its slot.
    /// </summary>
    private async Task RotateTorBoxSlots(IList<Torrent> torrents)
    {
        _rotationObservingSince ??= DateTimeOffset.UtcNow;

        foreach (var failed in torrents.Where(TorBoxSlotRotation.IsFailedInSlot))
        {
            try
            {
                await torBoxDebridClient.Delete(failed);

                logger.LogInformation("Deleted failed torrent {TorrentName} ({Hash}) from TorBox to free its slot: {Error}", failed.RdName, failed.Hash, failed.Error);

                failed.RdStatusRaw = "deleted";

                await torrentData.UpdateRdData(failed);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete failed torrent {TorrentName} ({Hash}) from TorBox", failed.RdName, failed.Hash);
            }
        }

        var waiting = TorBoxSlotRotation.OrderWaiting(torrents);

        if (waiting.Count == 0)
        {
            return;
        }

        var full = false;

        foreach (var torrent in waiting)
        {
            var result = await torBoxDebridClient.StartQueued(torrent.RdId!, torrent);

            if (result == QueuedStartResult.Full)
            {
                full = true;

                break;
            }
        }

        if (!full)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var rotateOut = TorBoxSlotRotation.SelectRotateOut(torrents, settings.Current.Provider, _rotationObservingSince.Value, now);

        if (rotateOut == null)
        {
            return;
        }

        var payloadContent = await GetPayloadContent(rotateOut);

        if (payloadContent == null)
        {
            return;
        }

        try
        {
            var newRdId = await torBoxDebridClient.Requeue(rotateOut, payloadContent);

            logger.LogInformation("Rotated {TorrentName} ({Hash}) out of its TorBox slot after {SlotMinutes:F0} minutes in slots, {Waiting} torrents waiting",
                                  rotateOut.RdName,
                                  rotateOut.Hash,
                                  TorBoxSlotRotation.GetSlotTime(rotateOut, now).TotalMinutes,
                                  waiting.Count);

            TorBoxSlotRotation.MarkRotatedOut(rotateOut, newRdId, now);

            await torrentData.UpdateRdId(rotateOut, newRdId);
            await torrentData.UpdateRdData(rotateOut);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not rotate {TorrentName} ({Hash}) out of its TorBox slot", rotateOut.RdName, rotateOut.Hash);
        }
    }

    public async Task RetryTorrent(Guid torrentId, Int32 retryCount)
    {
        await TorrentResetLock.WaitAsync();

        try
        {
            var torrent = await torrentData.GetById(torrentId);

            if (torrent?.Retry == null)
            {
                return;
            }

            Log($"Retrying Torrent", torrent);

            await UpdateComplete(torrent.TorrentId, "Retrying Torrent", DateTimeOffset.UtcNow, false);
            await UpdateRetry(torrent.TorrentId, null, 0);

            foreach (var download in torrent.Downloads)
            {
                await downloads.UpdateError(download.DownloadId, null);
                await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);
            }

            foreach (var download in torrent.Downloads)
            {
                while (runnerState.ActiveDownloadClients.TryRemove(download.DownloadId, out var downloadClient))
                {
                    await downloadClient.Cancel();

                    await Task.Delay(100);
                }

                while (runnerState.ActiveUnpackClients.TryRemove(download.DownloadId, out var unpackClient))
                {
                    unpackClient.Cancel();

                    await Task.Delay(100);
                }
            }

            await Delete(torrentId, true, true, true);

            var payloadContent = await GetPayloadContent(torrent);

            if (String.IsNullOrWhiteSpace(payloadContent))
            {
                throw new($"Cannot re-add this torrent, original magnet or file not found");
            }

            Torrent newTorrent;

            if (torrent.Type == DownloadType.Ddl && torrent.IsFile)
            {
                newTorrent = await AddDdlLinksToDebridQueue(Encoding.UTF8.GetString(Convert.FromBase64String(payloadContent)), torrent.RdName, torrent);
            }
            else if (torrent.Type == DownloadType.Ddl)
            {
                newTorrent = await AddDdlToDebridQueue(payloadContent, torrent.RdName ?? payloadContent, torrent);
            }
            else if (torrent.Type == DownloadType.Nzb)
            {
                if (torrent.IsFile)
                {
                    var bytes = Convert.FromBase64String(payloadContent);

                    newTorrent = await AddNzbFileToDebridQueue(bytes, torrent.RdName, torrent);
                }
                else
                {
                    newTorrent = await AddNzbLinkToDebridQueue(payloadContent, torrent);
                }
            }
            else
            {
                if (torrent.IsFile)
                {
                    var bytes = Convert.FromBase64String(payloadContent);

                    newTorrent = await AddFileToDebridQueue(bytes, torrent);
                }
                else
                {
                    newTorrent = await AddMagnetToDebridQueue(payloadContent, torrent);
                }
            }

            await torrentData.UpdateRetry(newTorrent.TorrentId, null, retryCount);
        }
        finally
        {
            TorrentResetLock.Release();
        }
    }

    public async Task RetryDownload(Guid downloadId)
    {
        var download = await downloads.GetById(downloadId);

        if (download == null)
        {
            return;
        }

        Log($"Retrying Download", download, download.Torrent);

        while (runnerState.ActiveDownloadClients.TryRemove(download.DownloadId, out var downloadClient))
        {
            await downloadClient.Cancel();

            await Task.Delay(100);
        }

        while (runnerState.ActiveUnpackClients.TryRemove(download.DownloadId, out var unpackClient))
        {
            unpackClient.Cancel();

            await Task.Delay(100);
        }

        var localPathPlan = LocalPathHelper.GetPlan(download.Torrent!);

        if (localPathPlan != null)
        {
            LocalPathHelper.DeleteFiles(localPathPlan, fileSystem, download.DownloadId);
        }
        else if (download.Torrent!.LocalPathOptions == 0 && download.Torrent!.DownloadClient != Data.Enums.DownloadClient.DownloadStation)
        {
            var downloadPath = DownloadPath(download.Torrent!, settings.Current);
            var filePath = DownloadHelper.GetDownloadPath(downloadPath, download.Torrent!, download);

            if (filePath != null)
            {
                Log($"Deleting {filePath}", download, download.Torrent);
                await FileHelper.Delete(filePath);
            }
        }

        Log($"Resetting", download, download.Torrent);

        await downloads.Reset(downloadId);

        await torrentData.UpdateComplete(download.TorrentId, null, null, false);
    }

    public async Task UpdateComplete(Guid torrentId, String? error, DateTimeOffset datetime, Boolean retry)
    {
        await torrentData.UpdateComplete(torrentId, error, datetime, retry);
    }

    public async Task UpdateFilesSelected(Guid torrentId, DateTimeOffset datetime)
    {
        await torrentData.UpdateFilesSelected(torrentId, datetime);
    }

    public async Task<Boolean> UpdateFileSelection(String hash, IReadOnlyCollection<Int32> fileIds, Boolean selected)
    {
        if (fileIds.Count == 0)
        {
            return false;
        }

        var torrent = await torrentData.GetByHash(hash);

        if (torrent == null)
        {
            return false;
        }

        var files = torrent.Files.ToList();

        if (files.Count == 0)
        {
            return false;
        }

        foreach (var fileId in fileIds)
        {
            if (fileId < 0 || fileId >= files.Count)
            {
                continue;
            }

            files[fileId].Selected = selected;
        }

        torrent.RdFiles = JsonSerializer.Serialize(files, JsonSerializerOptions);
        await torrentData.UpdateRdData(torrent);

        return true;
    }

    public async Task UpdatePriority(String hash, Int32 priority)
    {
        var torrent = await torrentData.GetByHash(hash);

        if (torrent == null)
        {
            return;
        }

        await torrentData.UpdatePriority(torrent.TorrentId, priority);
    }

    public async Task UpdateRetry(Guid torrentId, DateTimeOffset? datetime, Int32 retry)
    {
        await torrentData.UpdateRetry(torrentId, datetime, retry);
    }

    public async Task UpdateError(Guid torrentId, String error)
    {
        await torrentData.UpdateError(torrentId, error);
    }

    public async Task<Torrent?> GetById(Guid torrentId)
    {
        var torrent = await torrentData.GetById(torrentId);

        if (torrent == null)
        {
            return null;
        }

        await UpdateTorrentClientData(torrent);

        return torrent;
    }

    private static String DownloadPath(Torrent torrent, DbSettings settings)
    {
        var settingDownloadPath = settings.DownloadClient.DownloadPath;

        if (!String.IsNullOrWhiteSpace(torrent.Category))
        {
            settingDownloadPath = Path.Combine(settingDownloadPath, torrent.Category);
        }

        return settingDownloadPath;
    }

    private async Task<String?> GetPayloadContent(Torrent torrent)
    {
        if (!String.IsNullOrWhiteSpace(torrent.Payload?.Content))
        {
            return torrent.Payload.Content;
        }

        return await torrentData.GetPayloadContent(torrent.TorrentId);
    }

    private async Task<Torrent> AddQueued(String infoHash,
                                          String fileOrMagnetContents,
                                          Boolean isFile,
                                          DownloadType downloadType,
                                          Torrent torrent)
    {
        var existingTorrent = await torrentData.GetByHash(infoHash);

        if (existingTorrent != null)
        {
            return existingTorrent;
        }

        torrent.LocalPathOptions = LocalPathHelper.GetOptions(settings.Current.DownloadClient);
        torrent.LocalPathPlan = null;

        var newTorrent = await torrentData.Add(null,
                                               infoHash,
                                               fileOrMagnetContents,
                                               isFile,
                                               downloadType,
                                               torrent.DownloadClient,
                                               torrent);

        return newTorrent;
    }

    public async Task Update(Torrent torrent)
    {
        await torrentData.Update(torrent);
    }

    public async Task RunTorrentComplete(Guid torrentId, DbSettings? runSettings = null)
    {
        runSettings ??= settings.Current;

        if (String.IsNullOrWhiteSpace(runSettings.General.RunOnTorrentCompleteFileName))
        {
            return;
        }

        var torrent = await torrentData.GetById(torrentId) ?? throw new($"Cannot find Torrent with ID {torrentId}");

        var downloadsForTorrent = await downloads.GetForTorrent(torrentId);

        var fileName = runSettings.General.RunOnTorrentCompleteFileName;
        var arguments = runSettings.General.RunOnTorrentCompleteArguments ?? "";

        Log($"Parsing external program {fileName} with arguments {arguments}", torrent);

        var localPathPlan = LocalPathHelper.GetPlan(torrent);
        String downloadPath;
        String torrentPath;
        String filePath;

        if (localPathPlan != null)
        {
            downloadPath = localPathPlan.DownloadRoot;
            filePath = LocalPathHelper.GetContentPath(localPathPlan);
            torrentPath = localPathPlan.Directory == null ? downloadPath : filePath;
        }
        else
        {
            downloadPath = DownloadPath(torrent, runSettings);
            torrentPath = Path.Combine(downloadPath, torrent.RdName ?? "Unknown");
            filePath = torrentPath;

            // Without downloads there is no directory on the host.
            if (downloadsForTorrent.Count > 0)
            {
                var files = fileSystem.Directory.GetFiles(filePath);

                if (files.Length == 1)
                {
                    filePath = Path.Combine(torrentPath, files[0]);
                }
            }
        }

        arguments = arguments.Replace("%N", $"\"{torrent.RdName}\"");
        arguments = arguments.Replace("%L", $"\"{torrent.Category}\"");
        arguments = arguments.Replace("%F", $"\"{filePath}\"");
        arguments = arguments.Replace("%R", $"\"{downloadPath}\"");
        arguments = arguments.Replace("%D", $"\"{torrentPath}\"");
        arguments = arguments.Replace("%C", downloadsForTorrent.Count.ToString(CultureInfo.InvariantCulture).Replace(",", "").Replace(".", ""));
        arguments = arguments.Replace("%Z", torrent.RdSize?.ToString(CultureInfo.InvariantCulture).Replace(",", "").Replace(".", ""));
        arguments = arguments.Replace("%I", torrent.Hash);

        Log($"Executing external program {fileName} with arguments {arguments}", torrent);

        var errorSb = new StringBuilder();
        var outputSb = new StringBuilder();

        using var process = processFactory.NewProcess();

        process.StartInfo.FileName = fileName;
        process.StartInfo.Arguments = arguments;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;

        process.OutputDataReceived += (_, data) =>
        {
            if (data == null)
            {
                return;
            }

            outputSb.AppendLine(data.Trim());
        };

        process.ErrorDataReceived += (_, data) =>
        {
            if (data == null)
            {
                return;
            }

            errorSb.AppendLine(data.Trim());
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var exited = process.WaitForExit(60000 * 10);

        var errors = errorSb.ToString();
        var output = outputSb.ToString();

        if (errors.Length > 0)
        {
            Log($"External application exited with errors: {errors}", torrent);
        }

        if (output.Length > 0)
        {
            Log($"External application exited with output: {output}", torrent);
        }

        if (!exited)
        {
            Log("External application after a 60 second timeout", torrent);
        }
    }

    private async Task UpdateTorrentClientData(Torrent torrent, DebridClientTorrent? torrentClientTorrent = null)
    {
        if (torrent.Type == DownloadType.Ddl)
        {
            return;
        }

        try
        {
            var originalTorrent = CaptureRdState(torrent);

            await DebridClient.UpdateData(torrent, torrentClientTorrent);

            if (settings.Current.Provider is { Provider: Provider.TorBox, TorBoxSlotRotation: true })
            {
                TorBoxSlotRotation.Observe(torrent, originalTorrent.RdProgress, settings.Current.Provider, DateTimeOffset.UtcNow);
            }

            var newTorrent = CaptureRdState(torrent);

            if (originalTorrent != newTorrent)
            {
                await torrentData.UpdateRdData(torrent);
            }
        }
        catch (Exception)
        {
            // ignored
        }
    }

    /// <summary>
    ///     TorBox's list endpoints can lag behind adds and starts by minutes, so a TorBox torrent that is still tracked by hash, or
    ///     was created on TorBox recently, being absent from the lists does not mean it was deleted.
    /// </summary>
    private Boolean IsAwaitingTorBoxListing(Torrent torrent)
    {
        if (settings.Current.Provider.Provider != Provider.TorBox || torrent.Type != DownloadType.Torrent || String.IsNullOrWhiteSpace(torrent.RdId))
        {
            return false;
        }

        if (torrent.RdId.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return torrent.RdAdded == null || torrent.RdAdded > DateTimeOffset.UtcNow - TorBoxListingGracePeriod;
    }

    private static Dictionary<String, Torrent> CreateTorrentLookupByRdId(IEnumerable<Torrent> torrents)
    {
        var lookup = new Dictionary<String, Torrent>(StringComparer.Ordinal);

        foreach (var torrent in torrents)
        {
            if (!String.IsNullOrWhiteSpace(torrent.RdId))
            {
                lookup[torrent.RdId] = torrent;
            }
        }

        return lookup;
    }

    private static Dictionary<String, DebridClientTorrent> CreateProviderTorrentLookupById(IEnumerable<DebridClientTorrent> torrents)
    {
        var lookup = new Dictionary<String, DebridClientTorrent>(StringComparer.Ordinal);

        foreach (var torrent in torrents)
        {
            if (!String.IsNullOrWhiteSpace(torrent.Id))
            {
                lookup[torrent.Id] = torrent;
            }
        }

        return lookup;
    }

    private static TorrentRdState CaptureRdState(Torrent torrent)
    {
        return new(torrent.RdName,
                   torrent.RdSize,
                   torrent.RdHost,
                   torrent.RdSplit,
                   torrent.RdProgress,
                   torrent.RdStatus,
                   torrent.RdStatusRaw,
                   torrent.RdAdded,
                   torrent.RdEnded,
                   torrent.RdSpeed,
                   torrent.RdSeeders,
                   torrent.RdFiles,
                   torrent.ClientKind,
                   torrent.SlotSeconds,
                   torrent.FastSeenAt,
                   torrent.LastProgressAt,
                   torrent.Rotations);
    }

    private void Log(String message, Download? download, Torrent? torrent)
    {
        if (download != null)
        {
            message = $"{message} {download.ToLog()}";
        }

        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogDebug(message);
    }

    private void Log(String message, Torrent? torrent = null)
    {
        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogDebug(message);
    }

    private static String ComputeSha1Hash(String input)
    {
        using var sha1 = SHA1.Create();
        var bytes = Encoding.UTF8.GetBytes(input);
        var hashBytes = sha1.ComputeHash(bytes);

        return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
    }

    private static String ComputeMd5Hash(String input)
    {
        using var md5 = MD5.Create();
        var bytes = Encoding.UTF8.GetBytes(input);
        var hashBytes = md5.ComputeHash(bytes);

        return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
    }

    private static String ComputeMd5HashFromBytes(Byte[] bytes)
    {
        using var md5 = MD5.Create();
        var hashBytes = md5.ComputeHash(bytes);

        return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
    }

    private readonly record struct TorrentRdState(
        String? RdName,
        Int64? RdSize,
        String? RdHost,
        Int64? RdSplit,
        Int64? RdProgress,
        TorrentStatus? RdStatus,
        String? RdStatusRaw,
        DateTimeOffset? RdAdded,
        DateTimeOffset? RdEnded,
        Int64? RdSpeed,
        Int64? RdSeeders,
        String? RdFiles,
        Provider? ClientKind,
        Int64 SlotSeconds,
        DateTimeOffset? FastSeenAt,
        DateTimeOffset? LastProgressAt,
        Int32 Rotations);
}
