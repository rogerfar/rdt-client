using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace RdtClient.Data.Models.Data;

public class Download
{
    [Key]
    public Guid DownloadId { get; set; }

    public Guid TorrentId { get; set; }

    [ForeignKey("TorrentId")]
    public Torrent? Torrent { get; set; }

    public String Path { get; set; } = null!;
    public String? Link { get; set; }

    public DateTimeOffset Added { get; set; }
    public DateTimeOffset? DownloadQueued { get; set; }
    public DateTimeOffset? DownloadStarted { get; set; }
    public DateTimeOffset? DownloadFinished { get; set; }
    public DateTimeOffset? UnpackingQueued { get; set; }
    public DateTimeOffset? UnpackingStarted { get; set; }
    public DateTimeOffset? UnpackingFinished { get; set; }
    public DateTimeOffset? Completed { get; set; }

    public Int32 RetryCount { get; set; }

    /// <summary>
    ///     The file size: for direct downloads the one the debrid service reports when unlocking the link, if any, then the
    ///     real one once the download finished. A set size does not mean the download is done.
    /// </summary>
    public Int64? Size { get; set; }

    public String? Error { get; set; }

    /// <summary>
    ///     The error that sent the download back to the queue (retry or mirror switch). Unlike <see cref="Error" /> it does not
    ///     fail the download; it only tells the UI why the download is still queued.
    /// </summary>
    public String? LastError { get; set; }

    public String? RemoteId { get; set; }

    // One provider job per hoster link, independent of the local downloader's RemoteId.
    public Int32? TorBoxWebDownloadId { get; set; }

    public String? FileName { get; set; }

    /// <summary>The provider's torrent-relative path, independent of expiring download links.</summary>
    public String? ProviderPath { get; set; }

    /// <summary>
    ///     Direct downloads only: the same file on other hosts, one link per line, tried in order when
    ///     <see cref="Path" /> can't be unrestricted or downloaded.
    /// </summary>
    public String? Mirrors { get; set; }

    [NotMapped]
    public Int64 BytesTotal { get; set; }

    [NotMapped]
    public Int64 BytesDone { get; set; }

    [NotMapped]
    public Int64 Speed { get; set; }
}

/// <summary>
///     Used to create <see cref="Download" />s
/// </summary>
public class DownloadInfo
{
    /// <summary>
    ///     The name of the file. Should not include directory.
    ///     If the filename is not known, set tn null and `GetFileName` will be called with the unrestricted link.
    /// </summary>
    public required String? FileName;

    /// <summary>
    ///     The full path inside the provider's torrent inventory, preserving case and parent directories.
    ///     Leave null when the provider cannot associate a link with an inventory entry.
    /// </summary>
    public String? ProviderPath;

    /// <summary>
    ///     The restricted link to download this download. If the debrid serice in question does not have restricted links, use
    ///     either a fake or the unrestricted link
    /// </summary>
    public required String RestrictedLink;

    /// <summary>
    ///     Alternative restricted links for the same file, one per line. See <see cref="Download.Mirrors" />.
    /// </summary>
    public String? Mirrors;
}
