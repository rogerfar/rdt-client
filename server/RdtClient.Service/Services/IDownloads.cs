using RdtClient.Data.Data;
using RdtClient.Data.Models.Data;

namespace RdtClient.Service.Services;

public interface IDownloads
{
    Task<List<Download>> GetForTorrent(Guid torrentId);
    Task<Download?> GetById(Guid downloadId);
    Task<Download?> Get(Guid torrentId, String path);
    Task<DownloadAddResult> TryAddForTorrent(Guid torrentId, DownloadInfo downloadInfo);
    Task ExpandLink(Guid downloadId, IList<DownloadInfo> links);
    Task QueueWebDownloadCheck(Guid downloadId, Int32 webDownloadId, DateTimeOffset checkAt);
    Task ClearWebDownloadId(Guid downloadId, Int32 webDownloadId);
    Task UpdateUnrestrictedLink(Guid downloadId, String unrestrictedLink);
    Task UpdatePath(Guid downloadId, String path);
    Task UpdateFileName(Guid downloadId, String fileName);
    Task UpdateDownloadStarted(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateDownloadFinished(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateUnpackingQueued(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateUnpackingStarted(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateUnpackingFinished(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateCompleted(Guid downloadId, DateTimeOffset? dateTime);
    Task UpdateError(Guid downloadId, String? error);
    Task UpdateLastError(Guid downloadId, String? lastError);
    Task UpdateSize(Guid downloadId, Int64 size);
    Task UpdateRetryCount(Guid downloadId, Int32 retryCount);
    Task UpdateRemoteId(Guid downloadId, String remoteId);
    Task DeleteForTorrent(Guid torrentId);
    Task Reset(Guid downloadId, DateTimeOffset? downloadQueued = null);
    Task<String?> SwitchToNextMirror(Guid downloadId);
}
