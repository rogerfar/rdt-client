using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using RdtClient.Data.Enums;

// ReSharper disable AutoPropertyCanBeMadeGetOnly.Global

namespace RdtClient.Data.Models.Internal;

public class DbSettings
{
    [DisplayName("General")]
    [Description("")]
    public DbSettingsGeneral General { get; set; } = new();

    [DisplayName("Download Client")]
    [Description("")]
    public DbSettingsDownloadClient DownloadClient { get; set; } = new();

    [DisplayName("Provider")]
    [Description("")]
    public DbSettingsProvider Provider { get; set; } = new();

    [DisplayName("qBittorrent / *darr")]
    [Description("The following settings only apply when a torrent gets added through the qbittorrent API, usually Radarr or Sonarr.")]
    public DbSettingsIntegrations Integrations { get; set; } = new();

    [DisplayName("GUI Defaults")]
    [Description("Settings used when adding a torrent through the web interface.")]
    public DbSettingsGui Gui { get; set; } = new();

    [DisplayName("Watch")]
    [Description("The following settings only apply when a torrent gets through the watch folder.")]
    public DbSettingsWatch Watch { get; set; } = new();
}

public class DbSettingsGeneral
{
    [DisplayName("Log level")]
    [Description("Recommended level is Warning, set to Debug to get the most info.")]
    public LogLevel LogLevel { get; set; } = LogLevel.Error;

    [DisplayName("Maximum parallel downloads")]
    [Description("Maximum amount of torrents that get downloaded to your host at the same time.")]
    public Int32 DownloadLimit { get; set; } = 2;

    [DisplayName("Maximum unpack processes")]
    [Description("Maximum amount of downloads that get unpacked on your host at the same time. Set to 0 to disable unpacking.")]
    public Int32 UnpackLimit { get; set; } = 1;

    [DisplayName("Downloads paused")]
    [Description("When enabled, no new downloads to your host are started and active Bezzad downloads are stopped. Stopped Bezzad downloads continue from where they were when downloads are resumed. Downloads from other download clients that are already running are left to finish. Can also be switched with the pause button in the navbar.")]
    public Boolean DownloadsPaused { get; set; } = false;

    [DisplayName("Keep downloads paused after a restart")]
    [Description("When enabled, downloads stay paused when RDT-Client restarts. When disabled, a restart resumes them.")]
    public Boolean KeepDownloadsPausedAfterRestart { get; set; } = true;

    [DisplayName("Categories")]
    [Description("Expose these categories through the QBittorrent API. Define multiple categories by separating them with a comma.")]
    public String? Categories { get; set; } = null;

    [DisplayName("Run external program on torrent completion")]
    [Description("Path to the executable to run when the torrent and all downloads are finished. No arguments should be passed here.When running in Docker, this command will run on your docker instance!")]
    public String? RunOnTorrentCompleteFileName { get; set; } = null;

    [DisplayName("External program arguments")]
    [Description(@"When the executable above is executed, use these parameters.
Supports the following parameters:
%N: Torrent name
%L: Category
%F: Content path (same as root path for multifile torrent)
%R: Root path (first torrent subdirectory path)
%D: Save path
%C: Number of files
%Z: Torrent size (bytes)
%I: Info hash")]
    public String? RunOnTorrentCompleteArguments { get; set; } = null;

    [DisplayName("Authentication Type")]
    [Description("How to authenticate with the client. WARNING: when set to None anyone with access to the URL can use the client without any credentials.")]
    public AuthenticationType AuthenticationType { get; set; } = AuthenticationType.UserNamePassword;

    [DisplayName("Copy added torrent files")]
    [Description("When a torrent file or magnet is added, create a copy in this directory.")]
    public String? CopyAddedTorrents { get; set; } = null;

    [DisplayName("Direct download waiting webhook")]
    [Description("Discord-compatible webhook URL called when a direct-download item is added and is waiting for its hoster links.")]
    public String? DdlWaitingWebhook { get; set; } = null;

    [DisplayName("Direct download host preference")]
    [Description("Comma-separated hosts, most preferred first (e.g. nitroflare,rapidgator). When a post lists several mirrors, the host with the most parts is kept; this order breaks ties. Leave empty to use the DDL_HOST_PREFERENCE environment variable, or else rapidgator,nitroflare,ddownload,1fichier,katfile,fikper.")]
    public String? DdlHostPreference { get; set; } = null;

    [DisplayName("Tracker enrichment list")]
    [Description("Optional. Specify the URL of a tracker list file to be appended to magnet links and torrent files.")]
    public String? TrackerEnrichmentList { get; set; } = null;

    [DisplayName("Tracker enrichment cache expiration")]
    [Description("The time in minutes to cache the tracker list. Set to 0 to disable caching.")]
    public Int32 TrackerEnrichmentCacheExpiration { get; set; } = 60;

    [DisplayName("Banned Trackers")]
    [Description("Torrents that come from these trackers will not be allowed, this is a failsafe if you are accidentally downloading from private trackers. Will compare by keyword. Define multiple trackers by separating them with a comma.")]
    public String? BannedTrackers { get; set; } = null;

    [DisplayName("Disable update notifications")]
    [Description("Ignore update notifications. You will still be notified if the version you are running has a security vulnerability.")]
    public Boolean DisableUpdateNotifications { get; set; } = false;
}

public class DbSettingsDownloadClient
{
    [DisplayName("Download client")]
    [Description(@"Select which download client to use, see the
<a href=""https://github.com/rogerfar/rdt-client/"" target=""_blank"">README</a> for the various options.")]
    public DownloadClient Client { get; set; } = DownloadClient.Bezzad;

    [DisplayName("Download path")]
    [Description("Path in the docker container to download files to (i.e. /data/downloads), or a local path when using as a service.")]
    public String DownloadPath { get; set; } = "/data/downloads";

    [DisplayName("Mapped path")]
    [Description("Path where files are downloaded to on your host (i.e. D:\\Downloads). This path is used for *arr to find your downloads.")]
    public String MappedPath { get; set; } = @"C:\Downloads";

    [DisplayName("Create subfolder for single-file downloads")]
    [Description("When disabled, new single-file, non-archive torrents downloaded with Bezzad or Aria2c are saved directly in the category folder. Existing jobs, multi-file torrents, archives and other downloaders keep their layout. Filename collisions receive a unique suffix.")]
    public Boolean CreateSubfolderForSingleFile { get; set; } = true;

    [DisplayName("Strip indexer prefix from local paths")]
    [Description("Remove the leading www.UIndex.org - prefix from local file and folder names for new non-archive torrents downloaded with Bezzad or Aria2c. Provider names and metadata are preserved. Existing jobs keep their layout.")]
    public Boolean StripIndexerPrefix { get; set; } = false;

    [DisplayName("Download speed (in MB/s) (only used for the Bezzad Downloader)")]
    [Description("Maximum download speed in MB/s. By default this is applied per concurrent download (not a global limit), so the effective total ceiling is this value multiplied by the 'Maximum parallel downloads' setting: for example, 40 with 2 parallel downloads is roughly 80 MB/s total. Enable 'Share download speed across all downloads' below to make it a total limit instead. When set to 0 unlimited speed is used.")]
    public Int32 MaxSpeed { get; set; } = 0;

    [DisplayName("Share download speed across all downloads (only used for the Bezzad Downloader)")]
    [Description("When enabled, the download speed above is a total for all active downloads combined, split evenly between them and rebalanced as downloads start and finish. When disabled, each download gets the full speed above.")]
    public Boolean MaxSpeedShared { get; set; } = false;

    [DisplayName("Download speed slider maximum (in MB/s) (only used for the Bezzad Downloader)")]
    [Description("Upper bound of the download speed slider shown on the Torrents page when the Bezzad Downloader is selected. Set this to roughly your line speed.")]
    public Int32 MaxSpeedSliderMax { get; set; } = 100;

    [DisplayName("Parallel connections per download (only used for the Bezzad Downloader)")]
    [Description("Maximum amount of parallel threads that are used to download a single file to your host. If set to 0 no parallel downloading will be done.")]
    public Int32 ParallelCount { get; set; } = 8;

    [DisplayName("Chunk Count")]
    [Description("Split the downloaded file in this amount of chunks.")]
    public Int32 ChunkCount { get; set; } = 0;

    [DisplayName("Buffer Size")]
    [Description("Buffersize in bytes for the internal downloader, used to read data and write it to disk.")]
    public Int32 BufferSize { get; set; } = 4 * 1024 * 1024;

    [DisplayName("Connection Timeout (only used for the Bezzad Downloader)")]
    [Description("Timeout in milliseconds before the downloader times out.")]
    public Int32 Timeout { get; set; } = 5000;

    [DisplayName("Proxy Server (only used for the Bezzad Downloader)")]
    [Description("Address of a proxy server to download through (only used for the Bezzad Downloader).")]
    public String? ProxyServer { get; set; } = null;

    [DisplayName("Bind to specific IP (Bezzad only)")]
    [Description("When enabled, Bezzad will bind outbound connections to the IP address below.")]
    public Boolean BindToSpecificIp { get; set; } = false;

    [DisplayName("Bind IP address (Bezzad only)")]
    [Description("Local IP address to bind Bezzad downloads to. Must be assigned to an active network adapter on this host.")]
    public String? BindIpAddress { get; set; } = null;

    [DisplayName("Aria2c URL (only used for the Aria2c Downloader)")]
    [Description(@"This is the URL to your Aria2c instance. It must end in /jsonrpc. A common URL is
http://127.0.0.1:6800/jsonrpc.")]
    public String Aria2cUrl { get; set; } = "http://127.0.0.1:6800/jsonrpc";

    [DisplayName("Aria2c Secret (only used for the Aria2c Downloader)")]
    [Description("The secret of your Aria2c instance. Optional.")]
    public String Aria2cSecret { get; set; } = "mysecret123";

    [DisplayName("Aria2c Download Path")]
    [Description("The root path to download the file to on the Aria2c host, if empty use the Download path setting.")]
    public String? Aria2cDownloadPath { get; set; } = null;

    [DisplayName("Rclone mount path (only used for the Symlink Downloader)")]
    [Description("Path where Rclone is mounted. Required for Symlink Downloader. Suffix this path with a * to search subdirectories too.")]
    public String RcloneMountPath { get; set; } = "/mnt/rd/";

    [DisplayName("Synology DownloadStation URL")]
    [Description("The URL to the Synology DownloadStation. A common URL is http://127.0.0.1:5000")]
    public String DownloadStationUrl { get; set; } = "http://127.0.0.1:5000";

    [DisplayName("Synology DownloadStation Username")]
    [Description("The username to use when connecting to the Synology DownloadStation. The account needs Download Station and File Station permissions (so the per-download destination folder can be created).")]
    public String? DownloadStationUsername { get; set; } = null;

    [DisplayName("Synology DownloadStation Password")]
    [Description("The password to use when connecting to the Synology DownloadStation.")]
    public String? DownloadStationPassword { get; set; } = null;

    [DisplayName("Synology Download Station Download Path")]
    [Description("The root path to download the file on the Synology DownloadStation host, if empty the default DownloadStation path is used.")]
    public String? DownloadStationDownloadPath { get; set; } = null;

    [DisplayName("Minimum free disk space (GB) (Bezzad only)")]
    [Description("Minimum free disk space in GB. Bezzad downloads will pause when space falls below this value and will resume only when double this space is available. Set to 0 to disable.")]
    public Int32 MinimumFreeSpaceGB { get; set; } = 0;

    [DisplayName("Disk space check interval (minutes)")]
    [Description("How often to check available disk space, in minutes.")]
    public Int32 DiskSpaceCheckIntervalMinutes { get; set; } = 5;

    [DisplayName("Log level")]
    [Description("Only set when trying to debug a download client, can generate a lot of logs.")]
    public DownloadClientLogLevel LogLevel { get; set; } = DownloadClientLogLevel.None;
}

public class DbSettingsProvider
{
    [DisplayName("Provider")]
    [Description(@"The following 4 providers are supported:
<a href=""https://real-debrid.com/?id=1348683"" target=""_blank"" rel=""noopener"">https://real-debrid.com</a>
<a href=""https://alldebrid.com/?uid=2v91l&lang=en"" target=""_blank"" rel=""noopener"">https://alldebrid.com</a>
<a href=""https://www.premiumize.me/"" target=""_blank"" rel=""noopener"">https://www.premiumize.me/</a>
<a href=""https://debrid-link.com/"" target=""_blank"" rel=""noopener"">https://debrid-link.com/</a>
<a href=""https://torbox.app/"" target=""_blank"" rel=""noopener"">https://torbox.app/</a>
<a href=""https://high-way.me/"" target=""_blank"" rel=""noopener"">https://high-way.me/</a>")]
    public Provider Provider { get; set; } = Provider.RealDebrid;

    [DisplayName("API Key")]
    [Description(@"You can find your API key here:
<a href=""https://real-debrid.com/apitoken"" target=""_blank"" rel=""noopener"">https://real-debrid.com/apitoken</a>
or
<a href=""https://alldebrid.com/apikeys/"" target=""_blank"" rel=""noopener"">https://alldebrid.com/apikeys/</a>
or
<a href=""https://www.premiumize.me/account/"" target=""_blank"" rel=""noopener"">https://www.premiumize.me/account/</a>
or
<a href=""https://torbox.app/settings/"" target=""_blank"" rel=""noopener"">https://torbox.app/settings/</a>
or
<a href=""https://debrid-link.com/webapp/apikey"" target=""_blank"" rel=""noopener"">https://debrid-link.com/webapp/apikey</a>
For HIGHWAY, log in to your HIGHWAY Center and create a token under ""Sitzungen"" &rarr; ""API-Token erstellen"".")]
    public String ApiKey { get; set; } = "";

    /// <summary>
    ///     API hostname to use <b>for Real Debrid only</b>
    /// </summary>
    [DisplayName("API Hostname (RD only)")]
    [Description("Use this instead of the normal hostname for Real Debrid API requests. Only used by Real Debrid. Leave blank to use default.")]
    public String? ApiHostname { get; set; }

    [DisplayName("Automatically import and process torrents added to provider")]
    [Description("When selected, import downloads that are not added through RealDebridClient but have been directly added to your debrid provider.")]
    public Boolean AutoImport { get; set; } = false;

    [DisplayName("Automatically delete downloads removed from provider")]
    [Description("When selected, cancel and delete downloads that have been removed from your debrid provider.")]
    public Boolean AutoDelete { get; set; } = false;

    [DisplayName("Connection Timeout")]
    [Description("Timeout in seconds to make a connection to the provider. Increase if you experience timeouts in the logs.")]
    public Int32 Timeout { get; set; } = 10;

    [DisplayName("Check Interval")]
    [Description("The interval to check the torrents info on the providers API. Minumum is 3 seconds. When there are no active downloads this limit is increased * 3.")]
    public Int32 CheckInterval { get; set; } = 10;

    [DisplayName("Max parallel downloads")]
    [Description("Limits the number of torrents that will be sent for downloading on the debrid provider at the same time. If set to 0, all downloads will be sent immediately without queuing.")]
    public Int32 MaxParallelDownloads { get; set; } = 0;

    [DisplayName("Prefer zipped downloads")]
    [Description("Torbox only. When selected, rdt-client will try to download the entire torrent as a .zip from TorBox and unpack it instead of downloading each file individually.")]
    public Boolean PreferZippedDownloads { get; set; } = false;

    [DisplayName("Auto Import Defaults")]
    public DbSettingsDefaultsWithCategory Default { get; set; } = new();

    [DisplayName("Failover")]
    public DbSettingsProviderFailover Failover { get; set; } = new();

    // Edited through the provider list on the settings page, not shown as settings of their own.
    public DbSettingsProviderAccounts Additional { get; set; } = new();

    /// <summary>
    ///     The providers with an API key, primary first, then the others by priority.
    /// </summary>
    public IList<Provider> GetEnabledProviders()
    {
        var result = new List<Provider>();

        if (!String.IsNullOrWhiteSpace(ApiKey))
        {
            result.Add(Provider);
        }

        var additional = Additional.GetAll()
                                   .Where(m => m.Provider != Provider && m.Account.Priority > 0 && !String.IsNullOrWhiteSpace(m.Account.ApiKey))
                                   .OrderBy(m => m.Account.Priority)
                                   .ThenBy(m => (Int32)m.Provider)
                                   .Select(m => m.Provider);

        result.AddRange(additional);

        return result;
    }

    /// <summary>
    ///     Also returns the key of a provider whose priority is 0, so torrents still on it can finish.
    /// </summary>
    public String GetApiKey(Provider provider)
    {
        if (provider == Provider)
        {
            return ApiKey;
        }

        return Additional.Get(provider).ApiKey;
    }
}

public class DbSettingsProviderFailover
{
    [DisplayName("Try the next provider when a torrent is not cached")]
    [Description("If a provider hasn't finished a torrent within the cache check timeout, the torrent is removed there and added to the next provider. If none of them has it cached, it downloads on the first provider in the list.")]
    public Boolean NotCached { get; set; } = true;

    [DisplayName("Cache check timeout")]
    [Description("How many seconds a provider gets to finish a newly added torrent before it counts as not cached.")]
    public Int32 CacheCheckTimeout { get; set; } = 60;

    [DisplayName("Stall timeout")]
    [Description("Move a torrent to the next provider after this many minutes without progress. A provider error moves it right away. Set to 0 to disable.")]
    public Int32 StallTimeout { get; set; } = 30;
}

public class DbSettingsProviderAccount
{
    public String ApiKey { get; set; } = "";

    /// <summary>
    ///     1 is tried first after the primary provider. 0 turns the provider off.
    /// </summary>
    public Int32 Priority { get; set; } = 0;
}

public class DbSettingsProviderAccounts
{
    public DbSettingsProviderAccount RealDebrid { get; set; } = new();

    public DbSettingsProviderAccount AllDebrid { get; set; } = new();

    public DbSettingsProviderAccount Premiumize { get; set; } = new();

    public DbSettingsProviderAccount TorBox { get; set; } = new();

    public DbSettingsProviderAccount DebridLink { get; set; } = new();

    public DbSettingsProviderAccount HIGHWAY { get; set; } = new();

    public DbSettingsProviderAccount Get(Provider provider)
    {
        return provider switch
        {
            Provider.RealDebrid => RealDebrid,
            Provider.AllDebrid => AllDebrid,
            Provider.Premiumize => Premiumize,
            Provider.TorBox => TorBox,
            Provider.DebridLink => DebridLink,
            Provider.HIGHWAY => HIGHWAY,
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };
    }

    public IEnumerable<(Provider Provider, DbSettingsProviderAccount Account)> GetAll()
    {
        return Enum.GetValues<Provider>().Select(m => (m, Get(m)));
    }
}

public class DbSettingsIntegrations
{
    public DbSettingsDefaultsWithCategory Default { get; set; } = new();
}

public class DbSettingsGui
{
    public DbSettingsDefaultsWithCategory Default { get; set; } = new();
}

public class DbSettingsWatch
{
    [DisplayName("Watch Path")]
    [Description("Watch this path for .torrent or .magnet files. When a file is found it will be automatically imported.")]
    public String? Path { get; set; } = null;

    [DisplayName("Error Path")]
    [Description("When an error occurs the torrent file is moved to this directory. When unset it will be moved to /error in the watchpath.")]
    public String? ErrorPath { get; set; } = null;

    [DisplayName("Processed Path")]
    [Description("When a torrent file is added succesfully it will be moved to this directory. When unset it will be moved to /processed in the watchpath.")]
    public String? ProcessedPath { get; set; } = null;

    [DisplayName("Check  Interval")]
    [Description("Time in seconds to check the folder for new files.")]
    [Range(10, Int32.MaxValue, ErrorMessage = "Interval must be at least 10 seconds.")]
    public Int32 Interval { get; set; } = 60;

    [DisplayName("Import Defaults")]
    public DbSettingsDefaultsWithCategory Default { get; set; } = new();
}

public class DbSettingsDefaultsWithCategory : DbSettingsDefaults
{
    [DisplayName("Post Torrent Download Action")]
    [Description("When a torrent is finished downloading on your debrid provider, perform this action. Use this setting if you only want to add files to your debrid provider but not download them to the host.")]
    public TorrentHostDownloadAction HostDownloadAction { get; set; }

    [DisplayName("Category")]
    [Description("When a torrent is imported assign it this category.")]
    public String? Category { get; set; } = null;

    [DisplayName("Post Download Action")]
    [Description("When all files are downloaded from the provider to the host, perform this action. Does not apply when using the symlink downloader.")]
    public TorrentFinishedAction FinishedAction { get; set; } = TorrentFinishedAction.RemoveAllTorrents;

    [DisplayName("Finished Action Delay")]
    [Description("When all files are downloaded from the provider to the host, wait this many minutes before performing the action above.")]
    public Int32 FinishedActionDelay { get; set; } = 0;
}

public class DbSettingsDefaults
{
    [DisplayName("Only download available files on debrid provider")]
    [Description("When selected, it will only download files in the torrent that have been download by Real-Debrid. You can use this in combination with the Min File size setting above.")]
    public Boolean OnlyDownloadAvailableFiles { get; set; } = true;

    [DisplayName("Minimum file size to download")]
    [Description("Files that are smaller than this setting are skipped and not downloaded. When set to 0 all files are downloaded. When downloading from Radarr or Sonarr it's recommended to keep this setting at atleast a few MB to avoid the debrid provider having to re-download the torrent.")]
    public Int32 MinFileSize { get; set; } = 0;

    [DisplayName("Include files")]
    [Description("Select only the files that are matching this regular expression. Only use this setting OR the Exclude files setting, not both.")]
    public String? IncludeRegex { get; set; }

    [DisplayName("Exclude files")]
    [Description("Ignore files that are matching this regular expression. Only use this setting OR the Include files setting, not both.")]
    public String? ExcludeRegex { get; set; }

    [DisplayName("Automatic retry torrent")]
    [Description("When a single download has failed multiple times (see setting above) or when the torrent itself received an error it will retry the full torrent this many times before marking it failed.")]
    public Int32 TorrentRetryAttempts { get; set; } = 1;

    [DisplayName("Automatic retry downloads")]
    [Description("When a single download fails it will retry it this many times before marking it as failed.")]
    public Int32 DownloadRetryAttempts { get; set; } = 3;

    [DisplayName("Delete download when in error")]
    [Description("When a download has been in error for this many minutes, delete it from the provider and the client. 0 to disable.")]
    public Int32 DeleteOnError { get; set; } = 0;

    [DisplayName("Torrent maximum lifetime")]
    [Description("The maximum lifetime of a torrent in minutes. When this time has passed, mark the torrent as error. If the torrent is completed and has downloads, the lifetime setting will not apply. 0 to disable.")]
    public Int32 TorrentLifetime { get; set; } = 0;

    [DisplayName("Priority")]
    [Description("Set the priority of a torrent, 1 = highest, 0 = disabled.")]
    public Int32 Priority { get; set; } = 0;
}
