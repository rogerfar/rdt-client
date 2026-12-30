using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using Download = RdtClient.Data.Models.Data.Download;

namespace RdtClient.Data.Data;

public class DownloadData(DataContext dataContext, ILogger<DownloadData>? logger = null)
{
    public async Task<List<Download>> GetForTorrent(Guid torrentId)
    {
        return await dataContext.Downloads
                                .AsNoTracking()
                                .Where(m => m.TorrentId == torrentId)
                                .ToListAsync();
    }

    public async Task<Download?> GetById(Guid downloadId)
    {
        return await dataContext.Downloads
                                .Include(m => m.Torrent)
                                .AsNoTracking()
                                .FirstOrDefaultAsync(m => m.DownloadId == downloadId);
    }

    public async Task<Download?> Get(Guid torrentId, String path)
    {
        return await dataContext.Downloads
                                .Include(m => m.Torrent)
                                .AsNoTracking()
                                .FirstOrDefaultAsync(m => m.TorrentId == torrentId && m.Path == path);
    }

    public async Task<DownloadAddResult> TryAddForTorrent(Guid torrentId, DownloadInfo downloadInfo)
    {
        if (String.IsNullOrWhiteSpace(downloadInfo.RestrictedLink))
        {
            logger?.LogDebug("Skipped download creation because the restricted link was blank. TorrentId: {torrentId}", torrentId);

            return DownloadAddResult.InvalidInput;
        }

        if (!await dataContext.Torrents.AsNoTracking().AnyAsync(m => m.TorrentId == torrentId))
        {
            logger?.LogDebug("Skipped download creation because the torrent no longer exists. TorrentId: {torrentId}, Path: {path}", torrentId, downloadInfo.RestrictedLink);

            return DownloadAddResult.TorrentMissing;
        }

        if (await dataContext.Downloads.AsNoTracking().AnyAsync(m => m.TorrentId == torrentId && m.Path == downloadInfo.RestrictedLink))
        {
            logger?.LogDebug("Skipped download creation because it already exists. TorrentId: {torrentId}, Path: {path}", torrentId, downloadInfo.RestrictedLink);

            return DownloadAddResult.AlreadyExists;
        }

        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            TorrentId = torrentId,
            FileName = downloadInfo.FileName,
            ProviderPath = downloadInfo.ProviderPath,
            Path = downloadInfo.RestrictedLink,
            Mirrors = downloadInfo.Mirrors,
            Added = DateTimeOffset.UtcNow,
            DownloadQueued = DateTimeOffset.UtcNow,
            RetryCount = 0
        };

        await dataContext.Downloads.AddAsync(download);

        try
        {
            await dataContext.SaveChangesAsync();

            return DownloadAddResult.Added;
        }

        // These shouldn't be possible any longer, but added for safety and until confirmed.
        catch (DbUpdateException ex)
        {
            dataContext.Entry(download).State = EntityState.Detached;

            if (IsDuplicateDownloadViolation(ex))
            {
                logger?.LogDebug("Skipped download creation after a concurrent duplicate insert. TorrentId: {torrentId}, Path: {path}", torrentId, downloadInfo.RestrictedLink);

                return DownloadAddResult.AlreadyExists;
            }

            if (IsForeignKeyViolation(ex) && !await dataContext.Torrents.AsNoTracking().AnyAsync(m => m.TorrentId == torrentId))
            {
                logger?.LogDebug("Skipped download creation after the torrent was deleted concurrently. TorrentId: {torrentId}, Path: {path}",
                                 torrentId,
                                 downloadInfo.RestrictedLink);

                return DownloadAddResult.TorrentMissing;
            }

            throw;
        }
    }

    /// <summary>
    ///     Replaces a download whose link turned out to hold several files (protected or folder link) by one download per
    ///     link, in a single save. Links another download of the item already has, as its link or a mirror, are skipped; if
    ///     none are left, the download is removed.
    /// </summary>
    public async Task ExpandLink(Guid downloadId, IList<DownloadInfo> links)
    {
        var download = await dataContext.Downloads.FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (download == null)
        {
            return;
        }

        var others = await dataContext.Downloads
                                      .Where(m => m.TorrentId == download.TorrentId && m.DownloadId != downloadId)
                                      .Select(m => new
                                      {
                                          m.Path,
                                          m.Mirrors
                                      })
                                      .ToListAsync();

        var taken = others.SelectMany(m => SplitMirrors(m.Mirrors).Prepend(m.Path)).ToHashSet(StringComparer.Ordinal);
        var added = new List<(String Path, String? Mirrors, DownloadInfo Info)>();

        foreach (var link in links)
        {
            if (String.IsNullOrWhiteSpace(link.RestrictedLink) || !taken.Add(link.RestrictedLink))
            {
                continue;
            }

            var mirrors = SplitMirrors(link.Mirrors).Where(taken.Add).ToList();

            added.Add((link.RestrictedLink, mirrors.Count > 0 ? String.Join('\n', mirrors) : null, link));
        }

        if (added.Count == 0)
        {
            // Never leave the item without downloads.
            if (others.Count > 0)
            {
                dataContext.Downloads.Remove(download);
                await dataContext.SaveChangesAsync();
                await UpdateTotalSize(download.TorrentId);
            }

            return;
        }

        download.Path = added[0].Path;
        download.Mirrors = added[0].Mirrors;
        download.FileName = null;
        download.Size = null;
        download.RemoteId = null;
        download.RetryCount = 0;
        download.LastError = null;

        await dataContext.Downloads.AddRangeAsync(added.Skip(1)
                                                       .Select(m => new Download
                                                       {
                                                           DownloadId = Guid.NewGuid(),
                                                           TorrentId = download.TorrentId,
                                                           FileName = m.Info.FileName,
                                                           ProviderPath = m.Info.ProviderPath,
                                                           Path = m.Path,
                                                           Mirrors = m.Mirrors,
                                                           Added = DateTimeOffset.UtcNow,
                                                           DownloadQueued = DateTimeOffset.UtcNow,
                                                           RetryCount = 0
                                                       }));

        await dataContext.SaveChangesAsync();
        await UpdateTotalSize(download.TorrentId);
    }

    public async Task QueueWebDownloadCheck(Guid downloadId, Int32 webDownloadId, DateTimeOffset checkAt)
    {
        var download = await dataContext.Downloads.FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (download == null)
        {
            return;
        }

        download.TorBoxWebDownloadId = webDownloadId;
        download.DownloadQueued = checkAt;

        await dataContext.SaveChangesAsync();
    }

    public async Task ClearWebDownloadId(Guid downloadId, Int32 webDownloadId)
    {
        var download = await dataContext.Downloads.FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (download?.TorBoxWebDownloadId == webDownloadId)
        {
            download.TorBoxWebDownloadId = null;
            await dataContext.SaveChangesAsync();
        }
    }

    public async Task UpdateUnrestrictedLink(Guid downloadId, String unrestrictedLink)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.Link = unrestrictedLink;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateFileName(Guid downloadId, String fileName)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.FileName = fileName;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdatePath(Guid downloadId, String path)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.Path = path;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateDownloadStarted(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.DownloadStarted = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateDownloadFinished(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.DownloadFinished = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateUnpackingQueued(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.UnpackingQueued = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateUnpackingStarted(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.UnpackingStarted = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateUnpackingFinished(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.UnpackingFinished = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateCompleted(Guid downloadId, DateTimeOffset? dateTime)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.Completed = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateError(Guid downloadId, String? error)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.Error = error;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateSize(Guid downloadId, Int64 size)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.Size = size;

        await dataContext.SaveChangesAsync();
        await UpdateTotalSize(dbDownload.TorrentId);
    }

    public async Task UpdateLastError(Guid downloadId, String? lastError)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.LastError = lastError;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRetryCount(Guid downloadId, Int32 retryCount)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.RetryCount = retryCount;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRemoteId(Guid downloadId, String remoteId)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId);

        if (dbDownload == null)
        {
            return;
        }

        dbDownload.RemoteId = remoteId;

        await dataContext.SaveChangesAsync();
    }

    public async Task DeleteForTorrent(Guid torrentId)
    {
        var downloads = await dataContext.Downloads
                                         .Where(m => m.TorrentId == torrentId)
                                         .ToListAsync();

        dataContext.Downloads.RemoveRange(downloads);

        await dataContext.SaveChangesAsync();
        await UpdateTotalSize(torrentId);
    }

    public async Task Reset(Guid downloadId, DateTimeOffset? downloadQueued = null)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId)
                         ?? throw new($"Cannot find download with ID {downloadId}");

        dbDownload.RetryCount = 0;
        dbDownload.Link = null;
        dbDownload.Added = DateTimeOffset.UtcNow;
        dbDownload.DownloadQueued = downloadQueued ?? DateTimeOffset.UtcNow;
        dbDownload.DownloadStarted = null;
        dbDownload.DownloadFinished = null;
        dbDownload.UnpackingQueued = null;
        dbDownload.UnpackingStarted = null;
        dbDownload.UnpackingFinished = null;
        dbDownload.Completed = null;
        dbDownload.Error = null;

        await dataContext.SaveChangesAsync();
    }

    /// <summary>
    ///     Moves the download to its next mirror and queues it again. Returns the new link, or null when no mirror is left.
    /// </summary>
    public async Task<String?> SwitchToNextMirror(Guid downloadId)
    {
        var dbDownload = await dataContext.Downloads
                                          .FirstOrDefaultAsync(m => m.DownloadId == downloadId)
                         ?? throw new($"Cannot find download with ID {downloadId}");

        var mirrors = SplitMirrors(dbDownload.Mirrors);

        if (mirrors.Length == 0)
        {
            return null;
        }

        dbDownload.Path = mirrors[0];
        dbDownload.Mirrors = mirrors.Length > 1 ? String.Join('\n', mirrors.Skip(1)) : null;
        dbDownload.FileName = null;
        dbDownload.Size = null;
        dbDownload.RemoteId = null;
        dbDownload.TorBoxWebDownloadId = null;

        await dataContext.SaveChangesAsync();

        await Reset(downloadId);
        await UpdateTotalSize(dbDownload.TorrentId);

        return mirrors[0];
    }

    /// <summary>
    ///     Direct downloads have no provider torrent to report a size: the item's size is that of its downloads known so far.
    /// </summary>
    private async Task UpdateTotalSize(Guid torrentId)
    {
        var torrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (torrent?.Type != DownloadType.Ddl)
        {
            return;
        }

        var total = await dataContext.Downloads.Where(m => m.TorrentId == torrentId).SumAsync(m => m.Size);

        torrent.RdSize = total > 0 ? total : null;

        await dataContext.SaveChangesAsync();
    }

    private static String[] SplitMirrors(String? mirrors)
    {
        return (mirrors ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static Boolean IsDuplicateDownloadViolation(DbUpdateException exception)
    {
        var sqliteException = exception.InnerException as SqliteException;

        return sqliteException?.SqliteExtendedErrorCode == 2067
               || sqliteException?.Message.Contains("UNIQUE constraint failed: Downloads.TorrentId, Downloads.Path", StringComparison.Ordinal) == true;
    }

    private static Boolean IsForeignKeyViolation(DbUpdateException exception)
    {
        var sqliteException = exception.InnerException as SqliteException;

        return sqliteException?.SqliteExtendedErrorCode == 787
               || sqliteException?.Message.Contains("FOREIGN KEY constraint failed", StringComparison.Ordinal) == true;
    }
}
