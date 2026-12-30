using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Aria2NET;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Services.Downloaders;

namespace RdtClient.Service.Services;

public class TorrentRunner(
    ILogger<TorrentRunner> logger,
    Torrents torrents,
    Downloads downloads,
    RemoteService remoteService,
    IHttpClientFactory httpClientFactory,
    IRateLimitCoordinator coordinator,
    ISettings settings,
    ITorrentRunnerState runnerState)
{
    public static readonly ITorrentRunnerState SharedState = new TorrentRunnerState();

    private DateTimeOffset? _lastNextAllowedAt;

    public static ConcurrentDictionary<Guid, DownloadClient> ActiveDownloadClients => SharedState.ActiveDownloadClients;

    public static ConcurrentDictionary<Guid, UnpackClient> ActiveUnpackClients => SharedState.ActiveUnpackClients;

    public static Boolean IsPausedForLowDiskSpace
    {
        get => SharedState.IsPausedForLowDiskSpace;
        set => SharedState.IsPausedForLowDiskSpace = value;
    }

    public static (Int64 Speed, Int64 BytesTotal, Int64 BytesDone) GetStats(Guid downloadId)
    {
        return SharedState.GetStats(downloadId);
    }

    public async Task Initialize()
    {
        Log("Initializing TorrentRunner");

        var settingsCopy = JsonSerializer.Deserialize<DbSettings>(JsonSerializer.Serialize(settings.Current));

        if (settingsCopy != null)
        {
            settingsCopy.Provider.ApiKey = "*****";
            settingsCopy.DownloadClient.Aria2cSecret = "*****";
            settingsCopy.DownloadClient.DownloadStationPassword = "*****";

            Log(JsonSerializer.Serialize(settingsCopy));
        }

        if (settings.Current.General.DownloadsPaused && !settings.Current.General.KeepDownloadsPausedAfterRestart)
        {
            Log("Downloads were paused, resuming them because 'Keep downloads paused after a restart' is disabled");

            await settings.Update("General:DownloadsPaused", false);
        }
        else if (settings.Current.General.DownloadsPaused)
        {
            Log("Downloads are paused, no downloads will be started until they are resumed");
        }

        // When starting up reset any pending downloads or unpackings so that they are restarted.
        var allTorrents = await torrents.Get();

        allTorrents = allTorrents.Where(m => m.Completed == null).ToList();

        Log($"Found {allTorrents.Count} not completed torrents");

        foreach (var torrent in allTorrents)
        {
            foreach (var download in torrent.Downloads)
            {
                if (download.DownloadQueued != null && download.DownloadStarted != null && download.DownloadFinished == null && download.Error == null)
                {
                    Log("Resetting download status", download, torrent);

                    await downloads.UpdateDownloadStarted(download.DownloadId, null);
                }

                if (download.UnpackingQueued != null && download.UnpackingStarted != null && download.UnpackingFinished == null && download.Error == null)
                {
                    Log("Resetting unpack status", download, torrent);

                    await downloads.UpdateUnpackingStarted(download.DownloadId, null);
                }
            }
        }

        Log("TorrentRunner Initialized");
    }

    public async Task Tick()
    {
        if (String.IsNullOrWhiteSpace(settings.Current.Provider.ApiKey))
        {
            Log($"No RealDebridApiKey set in settings");

            return;
        }

        var settingDownloadLimit = settings.Current.General.DownloadLimit;

        if (settingDownloadLimit < 1)
        {
            settingDownloadLimit = 1;
        }

        var settingUnpackLimit = settings.Current.General.UnpackLimit;

        if (settingUnpackLimit < 0)
        {
            settingUnpackLimit = 0;
        }

        var settingDownloadPath = settings.Current.DownloadClient.DownloadPath;

        if (String.IsNullOrWhiteSpace(settingDownloadPath))
        {
            logger.LogError("No DownloadPath set in settings");

            return;
        }

        var sw = new Stopwatch();
        sw.Start();

        var currentNextAllowedAt = coordinator.GetMaxNextAllowedAt();

        if (currentNextAllowedAt != _lastNextAllowedAt)
        {
            if (currentNextAllowedAt == null || currentNextAllowedAt <= DateTimeOffset.UtcNow)
            {
                if (_lastNextAllowedAt > DateTimeOffset.UtcNow)
                {
                    Log("Rate-limit cooldown expired, resuming dequeuing");

                    await remoteService.UpdateRateLimitStatus(new()
                    {
                        NextDequeueTime = null,
                        SecondsRemaining = 0
                    });
                }
            }

            _lastNextAllowedAt = currentNextAllowedAt;
        }

        if (!runnerState.ActiveDownloadClients.IsEmpty || !runnerState.ActiveUnpackClients.IsEmpty)
        {
            Log($"TorrentRunner Tick Start, {runnerState.ActiveDownloadClients.Count} active downloads, {runnerState.ActiveUnpackClients.Count} active unpacks");
        }

        if (runnerState.ActiveDownloadClients.Any(m => m.Value.Type == Data.Enums.DownloadClient.Aria2c))
        {
            Log("Updating Aria2 status");

            var httpClient = httpClientFactory.CreateClient();
            httpClient.Timeout = TimeSpan.FromSeconds(10);

            var aria2NetClient = new Aria2NetClient(settings.Current.DownloadClient.Aria2cUrl, settings.Current.DownloadClient.Aria2cSecret, httpClient, 1);

            var allDownloads = await aria2NetClient.TellAllAsync();

            Log($"Found {allDownloads.Count} Aria2 downloads");

            foreach (var activeDownload in runnerState.ActiveDownloadClients)
            {
                if (activeDownload.Value.Downloader is Aria2cDownloader aria2Downloader)
                {
                    await aria2Downloader.Update(allDownloads);
                }
            }

            Log("Finished updating Aria2 status");
        }

        if (runnerState.ActiveDownloadClients.Any(m => m.Value.Type == Data.Enums.DownloadClient.DownloadStation))
        {
            Log("Updating DownloadStation status");

            foreach (var activeDownload in runnerState.ActiveDownloadClients)
            {
                if (activeDownload.Value.Downloader is DownloadStationDownloader downloadStationDownloader)
                {
                    await downloadStationDownloader.Update();
                }
            }
        }

        if (settings.Current.General.DownloadsPaused)
        {
            await StopActiveBezzadDownloadsForPause();
        }

        // Check if any torrents are finished downloading to the host, remove them from the active download list.
        var completedActiveDownloads = runnerState.ActiveDownloadClients.Where(m => m.Value.Finished).ToList();

        if (completedActiveDownloads.Count > 0)
        {
            Log($"Processing {completedActiveDownloads.Count} completed downloads");

            foreach (var (downloadId, downloadClient) in completedActiveDownloads)
            {
                var download = await downloads.GetById(downloadId);

                if (download == null)
                {
                    runnerState.ActiveDownloadClients.TryRemove(downloadId, out _);

                    Log($"Download with ID {downloadId} not found! Removed from download queue");

                    continue;
                }

                Log("Processing download", download, download.Torrent);

                if (!String.IsNullOrWhiteSpace(downloadClient.Error))
                {
                    // Retry the download if an error is encountered.
                    LogError($"Download reported an error: {downloadClient.Error}", download, download.Torrent);

                    await downloads.UpdateLastError(downloadId, DescribeError(download, download.Torrent!, downloadClient.Error));

                    Log($"Download retry count {download.RetryCount}/{download.Torrent!.DownloadRetryAttempts}, torrent retry count {download.Torrent.RetryCount}/{download.Torrent.TorrentRetryAttempts}",
                        download,
                        download.Torrent);

                    var isDdl = download.Torrent.Type == DownloadType.Ddl;
                    var temporary = isDdl && DirectDownloadHelper.IsTemporaryError(downloadClient.Error);

                    if (downloadClient.CanRetry && download.RetryCount < RetryAttempts(download.Torrent, temporary))
                    {
                        // Direct downloads wait between attempts: retrying at once hits the same overloaded debrid server again.
                        DateTimeOffset? retryAt = isDdl ? DateTimeOffset.UtcNow.Add(GetDownloadLinkRetryDelay(download.RetryCount + 1, temporary)) : null;

                        Log($"Retrying download{(retryAt != null ? $" at {retryAt:u}" : "")}", download, download.Torrent);

                        await downloads.Reset(downloadId, retryAt);
                        await downloads.UpdateRetryCount(downloadId, download.RetryCount + 1);
                    }
                    else if (downloadClient.CanRetry && download.Torrent.Type == DownloadType.Ddl && await torrents.SwitchToNextMirror(download) is { } mirror)
                    {
                        Log($"Retrying download from mirror {mirror}", download, download.Torrent);
                    }
                    else
                    {
                        Log($"Not retrying download", download, download.Torrent);

                        await downloads.UpdateError(downloadId, downloadClient.Error);
                        await downloads.UpdateCompleted(downloadId, DateTimeOffset.UtcNow);
                    }
                }
                else
                {
                    Log($"Download finished successfully", download, download.Torrent);

                    var size = downloadClient.FileSize > 0 ? downloadClient.FileSize : downloadClient.BytesTotal;

                    if (size > 0)
                    {
                        await downloads.UpdateSize(downloadId, size);
                    }

                    await downloads.UpdateDownloadFinished(downloadId, DateTimeOffset.UtcNow);
                    await downloads.UpdateUnpackingQueued(downloadId, DateTimeOffset.UtcNow);
                }

                runnerState.ActiveDownloadClients.TryRemove(downloadId, out _);

                Log($"Removed from ActiveDownloadClients", download, download.Torrent);
            }
        }

        // Check if any torrents are finished unpacking, remove them from the active unpack list.
        var completedUnpacks = runnerState.ActiveUnpackClients.Where(m => m.Value.Finished).ToList();

        if (completedUnpacks.Count > 0)
        {
            Log($"Processing {completedUnpacks.Count} completed unpacks");

            foreach (var (downloadId, unpackClient) in completedUnpacks)
            {
                var download = await downloads.GetById(downloadId);

                if (download == null)
                {
                    runnerState.ActiveUnpackClients.TryRemove(downloadId, out _);

                    Log($"Download with ID {downloadId} not found! Removed from unpack queue");

                    continue;
                }

                if (unpackClient.Error != null)
                {
                    Log($"Unpack reported an error: {unpackClient.Error}", download, download.Torrent);

                    await downloads.UpdateError(downloadId, unpackClient.Error);
                }
                else
                {
                    Log($"Unpack finished successfully", download, download.Torrent);

                    await downloads.UpdateUnpackingFinished(downloadId, DateTimeOffset.UtcNow);
                }

                await downloads.UpdateCompleted(downloadId, DateTimeOffset.UtcNow);

                runnerState.ActiveUnpackClients.TryRemove(downloadId, out _);

                Log($"Removed from ActiveUnpackClients", download, download.Torrent);
            }
        }

        var allTorrents = await torrents.Get();
        var downloadsById = allTorrents.SelectMany(m => m.Downloads).ToDictionary(m => m.DownloadId, m => m);

        // Check for deleted torrents that are stuck in the ActiveDownloads or ActiveUnpacks
        foreach (var activeDownload in runnerState.ActiveDownloadClients)
        {
            if (!downloadsById.ContainsKey(activeDownload.Key))
            {
                await activeDownload.Value.Cancel();
                runnerState.ActiveDownloadClients.TryRemove(activeDownload.Key, out _);

                break;
            }
        }

        foreach (var activeUnpacks in runnerState.ActiveUnpackClients)
        {
            if (!downloadsById.ContainsKey(activeUnpacks.Key))
            {
                activeUnpacks.Value.Cancel();
                runnerState.ActiveUnpackClients.TryRemove(activeUnpacks.Key, out _);

                break;
            }
        }

        // Process torrent retries
        foreach (var torrent in allTorrents.Where(m => m.Retry != null))
        {
            try
            {
                Log($"Retrying torrent {torrent.RetryCount}/{torrent.TorrentRetryAttempts}", torrent);

                if (torrent.RetryCount > torrent.TorrentRetryAttempts)
                {
                    await torrents.UpdateRetry(torrent.TorrentId, null, torrent.RetryCount);
                    Log($"Torrent reach max retry count");

                    continue;
                }

                await torrents.RetryTorrent(torrent.TorrentId, torrent.RetryCount);
            }
            catch (Exception ex)
            {
                await torrents.UpdateRetry(torrent.TorrentId, null, torrent.RetryCount);
                await torrents.UpdateError(torrent.TorrentId, ex.Message);
            }
        }

        // Process torrent errors
        foreach (var torrent in allTorrents.Where(m => m.Error != null && m.DeleteOnError > 0))
        {
            if (torrent.Completed == null)
            {
                continue;
            }

            if (torrent.Completed.Value.AddMinutes(torrent.DeleteOnError) > DateTime.UtcNow)
            {
                continue;
            }

            Log($"Removing torrent because it has been {torrent.DeleteOnError} minutes in the error state", torrent);

            await torrents.Delete(torrent.TorrentId, true, true, true);
        }

        // Process torrent lifetime
        foreach (var torrent in allTorrents.Where(m => m.Downloads.Count == 0 && m.Completed == null && m.Lifetime > 0))
        {
            if (GetLifetimeElapsed(torrent, settings.Current.Provider.Provider, DateTimeOffset.UtcNow) < TimeSpan.FromMinutes(torrent.Lifetime))
            {
                continue;
            }

            Log($"Torrent has reached its {torrent.Lifetime} minutes lifetime, marking as error", torrent);

            await torrents.UpdateRetry(torrent.TorrentId, null, torrent.TorrentRetryAttempts);
            await torrents.UpdateComplete(torrent.TorrentId, $"Torrent lifetime of {torrent.Lifetime} minutes reached", DateTimeOffset.UtcNow, false);
        }

        // Process torrents in DebridQueue
        var torrentsToAddToProvider = allTorrents.Where(m => m.Completed == null &&
                                                             m.Error == null &&
                                                             m.RdId == null &&
                                                             m.RdAdded == null &&
                                                             m.RdStatus == TorrentStatus.Queued &&
                                                             m.Type != DownloadType.Ddl)
                                                 .ToList();

        if (torrentsToAddToProvider.Count != 0)
        {
            var nextAllowedAt = coordinator.GetMaxNextAllowedAt();

            if (nextAllowedAt > DateTimeOffset.UtcNow)
            {
                logger.LogDebug($"Dequeuing torrents is paused until {nextAllowedAt}, {nextAllowedAt - DateTimeOffset.Now} remaining");
            }
            else
            {
                var downloadingTorrentsCount = allTorrents.Count(m => m.RdStatus is not (TorrentStatus.Queued or TorrentStatus.Finished or TorrentStatus.Error));

                var maxParallelDownloads = settings.Current.Provider.MaxParallelDownloads;

                logger.LogDebug("Currently downloading {downloadingTorrentCount}/{maxParallelDownloads} torrents, {queuedCount} queued.",
                                downloadingTorrentsCount,
                                maxParallelDownloads,
                                torrentsToAddToProvider.Count);

                var dequeueCount = maxParallelDownloads == 0 ? torrentsToAddToProvider.Count : maxParallelDownloads - downloadingTorrentsCount;

                foreach (var torrent in torrentsToAddToProvider.Take(dequeueCount))
                {
                    try
                    {
                        await torrents.DequeueFromDebridQueue(torrent);
                    }
                    catch (RateLimitException ex)
                    {
                        await SetRateLimit(ex.RetryAfter, ex.Message);

                        break;
                    }
                    catch (Exception ex)
                    {
                        await torrents.UpdateComplete(torrent.TorrentId, $"Could not add to provider: {ex.Message}", DateTimeOffset.Now, true);
                        logger.LogWarning(ex, "Could not dequeue torrent {torrentId}", torrent.TorrentId);
                    }
                }
            }
        }

        allTorrents = await torrents.Get();

        var completeTorrents = allTorrents.Where(m => m.Completed != null);
        var torrentsToDelete = completeTorrents.Where(m => DateTimeOffset.UtcNow >= m.Completed?.AddMinutes(m.FinishedActionDelay) && m.Error == null);

        foreach (var torrent in torrentsToDelete)
        {
            if (torrent.DownloadClient == Data.Enums.DownloadClient.Symlink)
            {
                switch (torrent.FinishedAction)
                {
                    case TorrentFinishedAction.RemoveAllTorrents:
                        Log($"Force setting FinishedAction to RemoveClient as download client is Symlink and FinishedAction is RemoveAllTorrents", torrent);
                        torrent.FinishedAction = TorrentFinishedAction.RemoveClient;

                        break;
                    case TorrentFinishedAction.RemoveRealDebrid:
                        Log($"Force setting FinishedAction to TorrentFinishedAction.None as download client is Symlink and FinishedAction is RemoveRealDebrid", torrent);
                        torrent.FinishedAction = TorrentFinishedAction.None;

                        break;
                }
            }

            switch (torrent.FinishedAction)
            {
                case TorrentFinishedAction.RemoveAllTorrents:
                    Log($"Removing torrents from debrid provider and RDT-Client, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, true, true, false);

                    break;
                case TorrentFinishedAction.RemoveRealDebrid:
                    Log($"Removing torrents from debrid provider, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, false, true, false);

                    break;
                case TorrentFinishedAction.RemoveClient:
                    Log($"Removing torrents from client, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, true, false, false);

                    break;
                case TorrentFinishedAction.None:
                    Log($"Not removing torrents or files", torrent);

                    break;
                default:
                    Log($"Invalid torrent FinishedAction {torrent.FinishedAction}", torrent);

                    break;
            }
        }

        var incompleteTorrents = allTorrents.Where(m => m.Completed == null).ToList();

        if (incompleteTorrents.Count > 0)
        {
            Log($"Processing {allTorrents.Count} torrents");
        }

        foreach (var torrent in incompleteTorrents)
        {
            try
            {
                // Check if there are any downloads that are queued and can be started.
                var queuedDownloads = torrent.Downloads
                                             .Where(m => m.Completed == null
                                                         && m.DownloadQueued != null
                                                         && m.DownloadQueued <= DateTimeOffset.UtcNow
                                                         && m.DownloadStarted == null
                                                         && m.Error == null)
                                             .OrderBy(m => m.DownloadQueued)
                                             .ToList();

                Log($"Currently {queuedDownloads.Count} queued downloads and {runnerState.ActiveDownloadClients.Count} total active downloads", torrent);

                foreach (var download in queuedDownloads)
                {
                    Log($"Processing to download", download, torrent);

                    // Break rather than return, so queued unpacks below still run while downloads are paused.
                    if (settings.Current.General.DownloadsPaused)
                    {
                        Log($"Not starting download because downloads are paused", download, torrent);

                        break;
                    }

                    if (runnerState.ActiveDownloadClients.Count >= settingDownloadLimit && torrent.DownloadClient != Data.Enums.DownloadClient.Symlink)
                    {
                        Log($"Not starting download because there are already the max number of downloads active", download, torrent);

                        return;
                    }

                    if (runnerState.IsPausedForLowDiskSpace && torrent.DownloadClient == Data.Enums.DownloadClient.Bezzad)
                    {
                        logger.LogInformation($"Not starting Bezzad download because of low disk space {download.ToLog()} {torrent.ToLog()}");

                        return;
                    }

                    if (runnerState.ActiveDownloadClients.ContainsKey(download.DownloadId))
                    {
                        Log($"Not starting download because this download is already active", download, torrent);

                        return;
                    }

                    try
                    {
                        if (download.Link == null)
                        {
                            if (torrent.Type == DownloadType.Ddl && currentNextAllowedAt > DateTimeOffset.UtcNow)
                            {
                                continue;
                            }

                            Log($"Unrestricting links", download, torrent);

                            var (downloadLink, providerFileName, size) = await torrents.UnrestrictLink(download.DownloadId);

                            if (downloadLink == null)
                            {
                                continue;
                            }

                            download.Link = downloadLink;

                            if (torrent.Type == DownloadType.Ddl && size != null)
                            {
                                await SaveSize(torrent, download, size.Value);
                            }

                            if (download.FileName == null)
                            {
                                var fileName = torrent.Type == DownloadType.Ddl
                                    ? await torrents.UseLinkFileName(download.DownloadId, downloadLink, download.Path, providerFileName)
                                    : await torrents.RetrieveFileName(download.DownloadId);

                                download.FileName = fileName;
                            }

                            await torrents.UseFileNameAsReleaseName(torrent, download);
                        }
                    }
                    catch (RateLimitException ex) when (torrent.Type == DownloadType.Ddl)
                    {
                        await SetRateLimit(ex.RetryAfter, ex.Message);

                        return;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Cannot unrestrict link: {ex.Message}", ex.Message);

                        await downloads.UpdateLastError(download.DownloadId, DescribeError(download, torrent, ex.Message));

                        if (ex is WebDownloadFailedException)
                        {
                            await torrents.DiscardFailedWebDownload(download);
                        }

                        var temporary = torrent.Type == DownloadType.Ddl && DirectDownloadHelper.IsTemporaryError(ex.Message);
                        // Retry polling or URL generation on the existing job before abandoning it for a mirror.
                        var retryWebJob = download.TorBoxWebDownloadId != null && download.RetryCount < RetryAttempts(torrent, temporary);

                        // Too many downloads at once on this host clears as the others finish, so the part waits for its
                        // turn on the same host instead of moving to a mirror on a host that may work worse.
                        var hostBusy = torrent.Type == DownloadType.Ddl && DirectDownloadHelper.IsHostBusy(ex.Message);
                        var terminal = torrent.Type == DownloadType.Ddl && DirectDownloadHelper.IsTerminalDebridLinkError(ex.Message);

                        // The debrid service may refuse one host (LINK_HOST_NOT_SUPPORTED) but accept the same file elsewhere.
                        if (torrent.Type == DownloadType.Ddl && !terminal && !hostBusy && !retryWebJob && await torrents.SwitchToNextMirror(download) is { } mirror)
                        {
                            Log($"Switching to mirror {mirror}", download, torrent);
                        }
                        else if (torrent.Type == DownloadType.Ddl &&
                                 !terminal &&
                                 !hostBusy &&
                                 !retryWebJob &&
                                 DirectDownloadHelper.IsHostRejection(ex.Message) &&
                                 await torrents.SwitchDdlHost(torrent.TorrentId) is { } host)
                        {
                            Log($"Debrid service rejected the host, switched the item to {host}", download, torrent);
                        }
                        else if (!terminal && download.RetryCount < RetryAttempts(torrent, temporary))
                        {
                            var retryCount = download.RetryCount + 1;
                            var retryDelay = torrent.Type == DownloadType.Ddl && DirectDownloadHelper.IsProviderCooldown(ex.Message)
                                ? TimeSpan.FromHours(1)
                                : GetDownloadLinkRetryDelay(retryCount, temporary);
                            var retryAt = DateTimeOffset.UtcNow.Add(retryDelay);

                            Log($"Retrying download link generation {retryCount}/{RetryAttempts(torrent, temporary)} at {retryAt:u}", download, torrent);

                            await downloads.Reset(download.DownloadId, retryAt);
                            await downloads.UpdateRetryCount(download.DownloadId, retryCount);
                        }
                        else
                        {
                            await downloads.UpdateError(download.DownloadId, ex.Message);
                            await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);
                            download.Error = ex.Message;
                            download.Completed = DateTimeOffset.UtcNow;
                        }

                        return;
                    }

                    try
                    {
                        // Persist the destination before exposing it to a downloader or a future retry.
                        await torrents.PrepareLocalPath(torrent, download);
                    }
                    catch (Exception ex)
                    {
                        LogError($"Cannot assign a safe local download path: {ex.Message}", download, torrent);
                        await downloads.UpdateError(download.DownloadId, ex.Message);
                        await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);
                        download.Error = ex.Message;
                        download.Completed = DateTimeOffset.UtcNow;

                        continue;
                    }

                    Log($"Marking download as started", download, torrent);

                    download.DownloadStarted = DateTime.UtcNow;
                    await downloads.UpdateDownloadStarted(download.DownloadId, download.DownloadStarted);

                    var downloadPath = settingDownloadPath;

                    if (!String.IsNullOrWhiteSpace(torrent.Category))
                    {
                        downloadPath = Path.Combine(downloadPath, torrent.Category);
                    }

                    Log($"Setting download path to {downloadPath}", download, torrent);

                    // Start the download process
                    var downloadClient = new DownloadClient(download, torrent, downloadPath, torrent.Category);

                    if (runnerState.ActiveDownloadClients.TryAdd(download.DownloadId, downloadClient))
                    {
                        Log($"Starting download", download, torrent);

                        try
                        {
                            var remoteId = await downloadClient.Start();

                            if (String.IsNullOrWhiteSpace(remoteId))
                            {
                                throw new($"No remote ID received from download client");
                            }

                            Log($"Received ID {remoteId}", download, torrent);

                            if (download.RemoteId != remoteId)
                            {
                                await downloads.UpdateRemoteId(download.DownloadId, remoteId);
                            }

                            if (runnerState.IsPausedForLowDiskSpace && downloadClient.Type == Data.Enums.DownloadClient.Bezzad)
                            {
                                logger.LogInformation($"Pausing new Bezzad download due to low disk space {download.ToLog()} {torrent.ToLog()}");
                                await downloadClient.Pause();
                            }
                        }
                        catch (Exception ex)
                        {
                            LogError($"Unable to start download: {ex.Message}", download, torrent);

                            continue;
                        }

                        Log($"Started download", download, torrent);
                    }
                }

                // Check if there are any unpacks that are queued and can be started.
                var queuedUnpacks = torrent.Downloads
                                           .Where(m => m.Completed == null && m.UnpackingQueued != null && m.UnpackingStarted == null && m.Error == null)
                                           .OrderBy(m => m.DownloadQueued)
                                           .ToList();

                foreach (var download in queuedUnpacks)
                {
                    Log($"Starting unpack", download, torrent);

                    if (download.Link == null)
                    {
                        Log($"No download link found", download, torrent);

                        await downloads.UpdateError(download.DownloadId, "Download Link cannot be null");
                        await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);

                        continue;
                    }

                    // Check if the unpacking process is even needed
                    var uri = new Uri(download.Link);

                    var extension = Path.GetExtension(download.FileName);

                    var isDdl = torrent.Type == DownloadType.Ddl;

                    if ((extension != ".rar" && extension != ".zip") ||
                        torrent.DownloadClient == Data.Enums.DownloadClient.Symlink ||
                        settingUnpackLimit == 0 ||
                        (isDdl && DirectDownloadHelper.IsSecondaryArchiveVolume(download.FileName)))
                    {
                        Log($"No need to unpack, setting it as unpacked", download, torrent);

                        download.UnpackingStarted = DateTimeOffset.UtcNow;
                        download.UnpackingFinished = DateTimeOffset.UtcNow;
                        download.Completed = DateTimeOffset.UtcNow;

                        await downloads.UpdateUnpackingStarted(download.DownloadId, download.UnpackingStarted);
                        await downloads.UpdateUnpackingFinished(download.DownloadId, download.UnpackingFinished);
                        await downloads.UpdateCompleted(download.DownloadId, download.Completed);

                        continue;
                    }

                    // A failed volume has used up its mirrors; extracting without it can only fail, so fail the item instead.
                    var failedVolumes = torrent.Downloads.Where(m => isDdl && m.DownloadId != download.DownloadId && m.Error != null).ToList();

                    if (failedVolumes.Count > 0)
                    {
                        var error = $"Not unpacking, archive volumes failed: {String.Join(", ", failedVolumes.Select(m => m.FileName ?? m.Path))}";

                        LogError(error, download, torrent);

                        await downloads.UpdateError(download.DownloadId, error);
                        await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);

                        continue;
                    }

                    // Direct downloads are split into archive volumes; the first one can only be extracted once every part is on disk.
                    if (isDdl && torrent.Downloads.Any(m => m.DownloadId != download.DownloadId && m.DownloadFinished == null && m.Error == null))
                    {
                        Log($"Not starting unpack, waiting for the other archive volumes to finish downloading", download, torrent);

                        continue;
                    }

                    // Check if we have reached the download limit, if so queue the download, but don't start it.
                    if (runnerState.ActiveUnpackClients.Count >= settingUnpackLimit)
                    {
                        Log($"Not starting unpack because there are already the max number of unpacks active", download, torrent);

                        continue;
                    }

                    if (runnerState.ActiveUnpackClients.ContainsKey(download.DownloadId))
                    {
                        Log($"Not starting unpack because this download is already active", download, torrent);

                        continue;
                    }

                    download.UnpackingStarted = DateTimeOffset.UtcNow;
                    await downloads.UpdateUnpackingStarted(download.DownloadId, download.UnpackingStarted);

                    var downloadPath = settingDownloadPath;

                    if (!String.IsNullOrWhiteSpace(torrent.Category))
                    {
                        downloadPath = Path.Combine(downloadPath, torrent.Category);
                    }

                    Log($"Setting unpack path to {downloadPath}", download, torrent);

                    // Start the unpacking process
                    var unpackClient = new UnpackClient(download, downloadPath);

                    if (runnerState.ActiveUnpackClients.TryAdd(download.DownloadId, unpackClient))
                    {
                        Log($"Starting unpack", download, torrent);

                        unpackClient.Start();
                    }
                }

                Log("Processing", torrent);

                // If torrent is erroring out on the debrid side.
                if (torrent.RdStatus == TorrentStatus.Error)
                {
                    Log($"Torrent reported an error: {torrent.RdStatusRaw}", torrent);
                    Log($"Torrent retry count {torrent.RetryCount}/{torrent.TorrentRetryAttempts}", torrent);

                    Log($"Received provider error: {torrent.RdStatusRaw}, not processing further", torrent);

                    await torrents.UpdateComplete(torrent.TorrentId, $"Debrid error: {torrent.RdStatusRaw}.", DateTimeOffset.UtcNow, true);

                    continue;
                }

                // Debrid provider is waiting for file selection, select which files to download.
                if ((torrent.RdStatus == TorrentStatus.WaitingForFileSelection || torrent.RdStatus == TorrentStatus.Finished) &&
                    torrent.FilesSelected == null &&
                    torrent.Downloads.Count == 0)
                {
                    Log($"Selecting files", torrent);

                    var filesSelected = await torrents.SelectFiles(torrent.TorrentId);

                    if (filesSelected)
                    {
                        await torrents.UpdateFilesSelected(torrent.TorrentId, DateTime.UtcNow);
                    }
                }

                // Debrid provider finished downloading the torrent, process the file to host.
                if (torrent.RdStatus == TorrentStatus.Finished)
                {
                    // The files are selected but there are no downloads yet, check if debrid provider has generated links yet.
                    if (torrent.Downloads.Count == 0 && torrent.FilesSelected != null)
                    {
                        Log($"Creating downloads", torrent);

                        if (torrent.HostDownloadAction == TorrentHostDownloadAction.DownloadAll)
                        {
                            await torrents.CreateDownloads(torrent.TorrentId);
                        }
                    }
                }

                // Check if torrent is complete, or if we don't want to download any files to the host.
                if (torrent.Downloads.Count > 0 ||
                    (torrent.RdStatus == TorrentStatus.Finished && torrent.HostDownloadAction == TorrentHostDownloadAction.DownloadNone))
                {
                    var completeCount = torrent.Downloads.Count(m => m.Completed != null);

                    var completePerc = 0;

                    var totalDownloadBytes = torrent.Downloads.Sum(m => runnerState.GetStats(m.DownloadId).BytesTotal);
                    var totalDoneBytes = torrent.Downloads.Sum(m => runnerState.GetStats(m.DownloadId).BytesDone);

                    if (totalDownloadBytes > 0)
                    {
                        completePerc = (Int32)(((Double)totalDoneBytes / totalDownloadBytes) * 100);
                    }

                    if (completeCount == torrent.Downloads.Count)
                    {
                        Log($"All downloads complete, marking torrent as complete", torrent);

                        await torrents.UpdateComplete(torrent.TorrentId, null, DateTimeOffset.UtcNow, true);

                        try
                        {
                            await torrents.RunTorrentComplete(torrent.TorrentId);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex.Message, "Unable to run post process: {Message}", ex.Message);
                        }
                    }
                    else
                    {
                        Log($"Waiting for downloads to complete. {completeCount}/{torrent.Downloads.Count} complete ({completePerc}%)", torrent);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex.Message, "Torrent processing result in an unexpected exception: {Message}", ex.Message);
                await torrents.UpdateComplete(torrent.TorrentId, $"Runner error: {ex.Message}", DateTimeOffset.UtcNow, true);
            }
        }

        sw.Stop();

        if (sw.ElapsedMilliseconds > 1000)
        {
            Log($"TorrentRunner Tick End (took {sw.ElapsedMilliseconds}ms)");
        }
    }

    public async Task SetRateLimit(TimeSpan retryAfter, String message)
    {
        coordinator.UpdateCooldown("General", retryAfter);
        var nextDequeueTime = coordinator.GetMaxNextAllowedAt();
        var now = DateTimeOffset.UtcNow;
        var secondsRemaining = nextDequeueTime.HasValue ? (nextDequeueTime.Value - now).TotalSeconds : 0;

        Log($"Rate-limit reached, pausing dequeuing for {retryAfter.TotalMinutes} minutes (until {nextDequeueTime}): {message}");

        _lastNextAllowedAt = nextDequeueTime;

        await remoteService.UpdateRateLimitStatus(new()
        {
            NextDequeueTime = nextDequeueTime,
            SecondsRemaining = secondsRemaining
        });
    }

    /// <summary>
    ///     Direct downloads can move between hosts, so the error names the host it came from.
    /// </summary>
    private static String DescribeError(Download download, Torrent torrent, String error)
    {
        return torrent.Type == DownloadType.Ddl && Uri.IsWellFormedUriString(download.Path, UriKind.Absolute)
            ? $"{DirectDownloadHelper.HostOf(download.Path)}: {error}"
            : error;
    }

    private static Int32 RetryAttempts(Torrent torrent, Boolean temporary)
    {
        return DirectDownloadHelper.RetryAttempts(torrent.DownloadRetryAttempts, temporary);
    }

    private static TimeSpan GetDownloadLinkRetryDelay(Int32 retryCount, Boolean temporary = false)
    {
        if (temporary)
        {
            return TimeSpan.FromMinutes(retryCount switch
            {
                <= 1 => 1,
                2 => 2,
                3 => 5,
                4 => 10,
                _ => 15
            });
        }

        var seconds = retryCount switch
        {
            <= 1 => 15,
            2 => 30,
            3 => 60,
            _ => 120
        };

        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    ///     Stops the active Bezzad downloads and puts them back in the queue, so they continue from their partial
    ///     .download file once downloads are resumed. Other download clients are left to finish.
    /// </summary>
    private async Task StopActiveBezzadDownloadsForPause()
    {
        foreach (var (downloadId, downloadClient) in runnerState.ActiveDownloadClients.ToList())
        {
            // A finished download is left to the completion handling below, so its result is not lost.
            if (downloadClient.Type != Data.Enums.DownloadClient.Bezzad || downloadClient.Finished)
            {
                continue;
            }

            // Remove it first: a cancelled DownloadClient reports Finished without an error, which the
            // completion handling would otherwise treat as a successful download.
            if (!runnerState.ActiveDownloadClients.TryRemove(downloadId, out _))
            {
                continue;
            }

            await downloadClient.Cancel();
            await downloads.UpdateDownloadStarted(downloadId, null);

            Log($"Stopped download {downloadId} because downloads are paused, it will continue when they are resumed");
        }
    }

    /// <summary>
    ///     TorBox holds downloads in its own queue while all active slots are in use, so a TorBox torrent's lifetime only runs
    ///     while it is in an active slot, summed over every time it had one.
    /// </summary>
    public static TimeSpan GetLifetimeElapsed(Torrent torrent, Provider provider, DateTimeOffset now)
    {
        if (provider != Provider.TorBox || torrent.Type != DownloadType.Torrent)
        {
            return now - torrent.Added;
        }

        return TorBoxSlotRotation.GetSlotTime(torrent, now);
    }

    private async Task SaveSize(Torrent torrent, Download download, Int64 size)
    {
        try
        {
            await downloads.UpdateSize(download.DownloadId, size);

            download.Size = size;
            torrent.RdSize = torrent.Downloads.Sum(m => m.Size);
        }
        catch (Exception ex)
        {
            // The size is only informative, the download carries on without it.
            logger.LogWarning(ex, "Could not save the size of the download: {Message}", ex.Message);
        }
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

    private void LogError(String message, Download? download, Torrent? torrent)
    {
        if (download != null)
        {
            message = $"{message} {download.ToLog()}";
        }

        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogError(message);
    }
}
