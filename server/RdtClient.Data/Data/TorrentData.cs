using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;

namespace RdtClient.Data.Data;

public class TorrentData(DataContext dataContext, ILogger<TorrentData>? logger = null) : ITorrentData
{
    public async Task<IList<Torrent>> Get()
    {
        var torrents = await BuildTorrentQuery(false)
                             .OrderBy(m => m.Priority ?? 9999)
                             .ToListAsync();

        return torrents.OrderBy(m => m.Priority ?? 9999)
                       .ThenBy(m => m.Added)
                       .ToList();
    }

    public async Task<Torrent?> GetById(Guid torrentId)
    {
        var dbTorrent = await BuildTorrentQuery(true)
            .FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return null;
        }

        foreach (var file in dbTorrent.Downloads)
        {
            file.Torrent = null;
        }

        return dbTorrent;
    }

    public async Task<Torrent?> GetByHash(String hash)
    {
        hash = hash.ToLower();

        var dbTorrent = await BuildTorrentQuery(false)
            .FirstOrDefaultAsync(m => m.Hash == hash);

        if (dbTorrent == null)
        {
            return null;
        }

        foreach (var file in dbTorrent.Downloads)
        {
            file.Torrent = null;
        }

        return dbTorrent;
    }

    public async Task<String?> GetPayloadContent(Guid torrentId)
    {
        return await dataContext.TorrentPayloads
                                .AsNoTracking()
                                .Where(m => m.TorrentId == torrentId)
                                .Select(m => m.Content)
                                .FirstOrDefaultAsync();
    }

    public async Task<Torrent> Add(String? rdId,
                                   String hash,
                                   String? fileOrMagnetContents,
                                   Boolean isFile,
                                   DownloadType downloadType,
                                   DownloadClient downloadClient,
                                   Torrent torrent)
    {
        // A pinned torrent keeps its provider. Anything else, including a retry, starts again from the top of the list.
        var pinned = ProviderFailoverState.Parse(torrent.ProviderFailover).Pinned;

        var newTorrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Added = DateTimeOffset.UtcNow,
            RdId = rdId,
            Hash = hash.ToLower(),
            Category = torrent.Category,
            HostDownloadAction = torrent.HostDownloadAction,
            FinishedActionDelay = torrent.FinishedActionDelay,
            DownloadAction = torrent.DownloadAction,
            FinishedAction = torrent.FinishedAction,
            DownloadMinSize = torrent.DownloadMinSize,
            IncludeRegex = torrent.IncludeRegex,
            ExcludeRegex = torrent.ExcludeRegex,
            DownloadManualFiles = torrent.DownloadManualFiles,
            DownloadClient = downloadClient,
            LocalPathOptions = torrent.LocalPathOptions,
            Type = downloadType,
            IsFile = isFile,
            Priority = torrent.Priority,
            TorrentRetryAttempts = torrent.TorrentRetryAttempts,
            DownloadRetryAttempts = torrent.DownloadRetryAttempts,
            DeleteOnError = torrent.DeleteOnError,
            Lifetime = torrent.Lifetime,
            RdStatus = torrent.RdStatus,
            RdName = torrent.RdName,
            ClientKind = pinned ? torrent.ClientKind : null,
            ProviderFailover = pinned ? torrent.ProviderFailover : null,
            Payload = String.IsNullOrWhiteSpace(fileOrMagnetContents)
                ? null
                : new()
                {
                    Content = fileOrMagnetContents
                }
        };

        await dataContext.Torrents.AddAsync(newTorrent);

        await dataContext.SaveChangesAsync();

        return newTorrent;
    }

    public async Task UpdateLocalPathPlan(Guid torrentId, String plan)
    {
        var torrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId)
                      ?? throw new InvalidOperationException("Cannot assign a local path to a deleted torrent.");

        torrent.LocalPathPlan = plan;
        await dataContext.SaveChangesAsync();
    }

    public async Task UseLegacyLocalPaths(Guid torrentId)
    {
        var torrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId)
                      ?? throw new InvalidOperationException("Cannot update a deleted torrent.");

        if (torrent.LocalPathPlan != null)
        {
            throw new InvalidOperationException("An assigned local path cannot be discarded.");
        }

        torrent.LocalPathOptions = 0;
        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRdData(Torrent torrent)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        // The torrent moved to another provider, or was reset, after this copy was read: its provider data is out of date.
        if (dbTorrent.RdId != torrent.RdId)
        {
            return;
        }

        dbTorrent.ClientKind = torrent.ClientKind;
        dbTorrent.RdName = torrent.RdName;
        dbTorrent.RdSize = torrent.RdSize;
        dbTorrent.RdHost = torrent.RdHost;
        dbTorrent.RdSplit = torrent.RdSplit;
        dbTorrent.RdProgress = torrent.RdProgress;
        dbTorrent.RdStatus = torrent.RdStatus;
        dbTorrent.RdStatusRaw = torrent.RdStatusRaw;
        dbTorrent.RdAdded = torrent.RdAdded;
        dbTorrent.RdEnded = torrent.RdEnded;
        dbTorrent.RdSpeed = torrent.RdSpeed;
        dbTorrent.RdSeeders = torrent.RdSeeders;
        dbTorrent.RdFiles = torrent.RdFiles;
        dbTorrent.RdProgressChanged = torrent.RdProgressChanged;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRdId(Torrent torrent, String rdId)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.RdId = rdId;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateProviderAdded(Guid torrentId, Provider provider, String? failover, DateTimeOffset added)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.ClientKind = provider;
        dbTorrent.ProviderFailover = failover;
        dbTorrent.ProviderAdded = added;
        dbTorrent.RdProgressChanged = added;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateProviderFailover(Guid torrentId, String? failover)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.ProviderFailover = failover;

        await dataContext.SaveChangesAsync();
    }

    public async Task MoveToProvider(Guid torrentId, Provider provider, String? failover)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        // Reset to queued so the runner adds it to the new provider. RdName stays so the list still shows a name.
        dbTorrent.ClientKind = provider;
        dbTorrent.ProviderFailover = failover;
        dbTorrent.ProviderAdded = null;
        dbTorrent.RdProgressChanged = null;
        dbTorrent.RdId = null;
        dbTorrent.RdSize = null;
        dbTorrent.RdHost = null;
        dbTorrent.RdSplit = null;
        dbTorrent.RdProgress = null;
        dbTorrent.RdStatus = TorrentStatus.Queued;
        dbTorrent.RdStatusRaw = null;
        dbTorrent.RdAdded = null;
        dbTorrent.RdEnded = null;
        dbTorrent.RdSpeed = null;
        dbTorrent.RdSeeders = null;
        dbTorrent.RdFiles = null;
        dbTorrent.FilesSelected = null;
        dbTorrent.Error = null;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateHash(Torrent torrent, String hash)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Hash = hash.ToLower();

        await dataContext.SaveChangesAsync();
    }

    public async Task Update(Torrent torrent)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.DownloadClient = torrent.DownloadClient;
        dbTorrent.HostDownloadAction = torrent.HostDownloadAction;
        dbTorrent.Category = torrent.Category;
        dbTorrent.Priority = torrent.Priority;
        dbTorrent.DownloadRetryAttempts = torrent.DownloadRetryAttempts;
        dbTorrent.TorrentRetryAttempts = torrent.TorrentRetryAttempts;
        dbTorrent.DeleteOnError = torrent.DeleteOnError;
        dbTorrent.Lifetime = torrent.Lifetime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateCategory(Guid torrentId, String? category)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Category = category;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateComplete(Guid torrentId, String? error, DateTimeOffset? datetime, Boolean retry)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        if (String.IsNullOrWhiteSpace(error))
        {
            var downloads = await dataContext.Downloads.AsNoTracking().Where(m => m.TorrentId == torrentId).ToListAsync();
            var downloadWithErrors = downloads.Where(m => !String.IsNullOrWhiteSpace(m.Error)).ToList();

            if (downloadWithErrors.Count > 0)
            {
                error = $"{downloadWithErrors.Count}/{downloads.Count} downloads failed with errors";
            }
        }

        // A direct download re-added by a retry waits for links that nothing sends again (the indexer bridge only sends
        // them on grab), and its parts already went through every mirror. Fail it right away so the *arr can move on.
        if (!String.IsNullOrWhiteSpace(error) && retry && dbTorrent.Type != DownloadType.Ddl)
        {
            if (dbTorrent.RetryCount < dbTorrent.TorrentRetryAttempts)
            {
                dbTorrent.RetryCount += 1;
                dbTorrent.Retry = DateTime.UtcNow;
            }
        }

        dbTorrent.Completed = datetime;
        dbTorrent.Error = error;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateFilesSelected(Guid torrentId, DateTimeOffset datetime)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.FilesSelected = datetime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateDdlFallbackLinks(Guid torrentId, String? links)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.DdlFallbackLinks = links;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdatePriority(Guid torrentId, Int32? priority)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Priority = priority;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRetry(Guid torrentId, DateTimeOffset? dateTime, Int32 retryCount)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.RetryCount = retryCount;
        dbTorrent.Retry = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateError(Guid torrentId, String error)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Error = error;

        await dataContext.SaveChangesAsync();
    }

    public async Task Delete(Guid torrentId)
    {
        await using var transaction = await dataContext.Database.BeginTransactionAsync();

        await dataContext.Downloads
                         .Where(m => m.TorrentId == torrentId)
                         .ExecuteDeleteAsync();

        await dataContext.TorrentPayloads
                         .Where(m => m.TorrentId == torrentId)
                         .ExecuteDeleteAsync();

        var deletedTorrents = await dataContext.Torrents
                                               .Where(m => m.TorrentId == torrentId)
                                               .ExecuteDeleteAsync();

        await transaction.CommitAsync();

        if (deletedTorrents == 0)
        {
            logger?.LogDebug("Skipped torrent graph deletion because the torrent was not found. TorrentId: {torrentId}", torrentId);
        }
    }

    private IQueryable<Torrent> BuildTorrentQuery(Boolean includePayload)
    {
        var query = dataContext.Torrents
                               .AsNoTracking()
                               .AsSplitQuery()
                               .Include(m => m.Downloads)
                               .AsQueryable();

        if (includePayload)
        {
            query = query.Include(m => m.Payload);
        }

        return query;
    }
}
