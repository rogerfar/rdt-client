using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.DebridClient;

namespace RdtClient.Data.Models.Data;

public class Torrent
{
    private IList<DebridClientFile> _filesCache = [];
    private Boolean _filesCacheInitialized;
    private String? _rdFiles;

    [Key]
    public Guid TorrentId { get; set; }

    public String Hash { get; set; } = null!;

    public String? Category { get; set; }

    public TorrentDownloadAction DownloadAction { get; set; }
    public TorrentFinishedAction FinishedAction { get; set; }
    public Int32 FinishedActionDelay { get; set; }
    public TorrentHostDownloadAction HostDownloadAction { get; set; }
    public Int32 DownloadMinSize { get; set; }
    public String? IncludeRegex { get; set; }
    public String? ExcludeRegex { get; set; }
    public String? DownloadManualFiles { get; set; }
    public DownloadClient DownloadClient { get; set; }

    // Snapshotted for new jobs only. Zero/null preserve the legacy layout.
    public Int32 LocalPathOptions { get; set; }
    public String? LocalPathPlan { get; set; }

    public DateTimeOffset Added { get; set; }
    public DateTimeOffset? FilesSelected { get; set; }
    public DateTimeOffset? Completed { get; set; }
    public DateTimeOffset? Retry { get; set; }

    public DownloadType Type { get; set; }
    public Boolean IsFile { get; set; }

    public Int32? Priority { get; set; }
    public Int32 RetryCount { get; set; }
    public Int32 DownloadRetryAttempts { get; set; }
    public Int32 TorrentRetryAttempts { get; set; }
    public Int32 DeleteOnError { get; set; }
    public Int32 Lifetime { get; set; }

    public String? Error { get; set; }

    /// <summary>
    ///     Direct downloads only: hoster links of the hosts not in use, one per line. The item moves to them when the debrid
    ///     service rejects the current host.
    /// </summary>
    public String? DdlFallbackLinks { get; set; }

    [InverseProperty("Torrent")]
    public IList<Download> Downloads { get; set; } = [];

    [InverseProperty(nameof(TorrentPayload.Torrent))]
    public TorrentPayload? Payload { get; set; }

    public Provider? ClientKind { get; set; }

    /// <summary>
    ///     A <see cref="Internal.ProviderFailoverState" /> as JSON: the providers this torrent was tried on.
    /// </summary>
    public String? ProviderFailover { get; set; }

    /// <summary>
    ///     When the torrent was added to its current provider.
    /// </summary>
    public DateTimeOffset? ProviderAdded { get; set; }

    /// <summary>
    ///     When the progress on the provider last changed, to detect a stalled torrent.
    /// </summary>
    public DateTimeOffset? RdProgressChanged { get; set; }

    public String? RdId { get; set; }
    public String? RdName { get; set; }
    public Int64? RdSize { get; set; }
    public String? RdHost { get; set; }
    public Int64? RdSplit { get; set; }
    public Int64? RdProgress { get; set; }
    public TorrentStatus? RdStatus { get; set; }
    public String? RdStatusRaw { get; set; }
    public DateTimeOffset? RdAdded { get; set; }
    public DateTimeOffset? RdEnded { get; set; }
    public Int64? RdSpeed { get; set; }
    public Int64? RdSeeders { get; set; }

    public String? RdFiles
    {
        get => _rdFiles;
        set
        {
            if (_rdFiles == value)
            {
                return;
            }

            _rdFiles = value;
            _filesCache = [];
            _filesCacheInitialized = false;
        }
    }

    [NotMapped]
    public IList<DebridClientFile> Files
    {
        get
        {
            if (_filesCacheInitialized)
            {
                return _filesCache;
            }

            _filesCacheInitialized = true;

            if (String.IsNullOrWhiteSpace(RdFiles))
            {
                _filesCache = [];

                return _filesCache;
            }

            try
            {
                _filesCache = JsonSerializer.Deserialize<List<DebridClientFile>>(RdFiles) ?? [];
            }
            catch
            {
                _filesCache = [];
            }

            return _filesCache;
        }
    }

    [NotMapped]
    public IList<String> ManualFiles
    {
        get
        {
            if (String.IsNullOrWhiteSpace(DownloadManualFiles))
            {
                return [];
            }

            return DownloadManualFiles.Split(",");
        }
    }
}
