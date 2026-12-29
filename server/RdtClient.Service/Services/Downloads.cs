using RdtClient.Data.Data;
using RdtClient.Data.Models.Data;
using Download = RdtClient.Data.Models.Data.Download;

namespace RdtClient.Service.Services;

public class Downloads(DownloadData downloadData) : IDownloads
{
    public async Task<List<Download>> GetForTorrent(Guid torrentId)
    {
        return await downloadData.GetForTorrent(torrentId);
    }

    public async Task<Download?> GetById(Guid downloadId)
    {
        return await downloadData.GetById(downloadId);
    }

    public async Task<Download?> Get(Guid torrentId, String path)
    {
        return await downloadData.Get(torrentId, path);
    }

    public async Task<DownloadAddResult> TryAddForTorrent(Guid torrentId, DownloadInfo downloadInfo)
    {
        return await downloadData.TryAddForTorrent(torrentId, downloadInfo);
    }

    public Task ExpandLink(Guid downloadId, IList<DownloadInfo> links)
    {
        return downloadData.ExpandLink(downloadId, links);
    }

    public Task QueueWebDownloadCheck(Guid downloadId, Int32 webDownloadId, DateTimeOffset checkAt)
    {
        return downloadData.QueueWebDownloadCheck(downloadId, webDownloadId, checkAt);
    }

    public Task ClearWebDownloadId(Guid downloadId, Int32 webDownloadId)
    {
        return downloadData.ClearWebDownloadId(downloadId, webDownloadId);
    }

    public async Task UpdateUnrestrictedLink(Guid downloadId, String unrestrictedLink)
    {
        await downloadData.UpdateUnrestrictedLink(downloadId, unrestrictedLink);
    }

    public async Task UpdatePath(Guid downloadId, String path)
    {
        await downloadData.UpdatePath(downloadId, path);
    }

    public async Task UpdateFileName(Guid downloadId, String fileName)
    {
        await downloadData.UpdateFileName(downloadId, fileName);
    }

    public async Task UpdateDownloadStarted(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateDownloadStarted(downloadId, dateTime);
    }

    public async Task UpdateDownloadFinished(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateDownloadFinished(downloadId, dateTime);
    }

    public async Task UpdateUnpackingQueued(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateUnpackingQueued(downloadId, dateTime);
    }

    public async Task UpdateUnpackingStarted(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateUnpackingStarted(downloadId, dateTime);
    }

    public async Task UpdateUnpackingFinished(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateUnpackingFinished(downloadId, dateTime);
    }

    public async Task UpdateCompleted(Guid downloadId, DateTimeOffset? dateTime)
    {
        await downloadData.UpdateCompleted(downloadId, dateTime);
    }

    public async Task UpdateError(Guid downloadId, String? error)
    {
        await downloadData.UpdateError(downloadId, error);
    }

    public async Task UpdateSize(Guid downloadId, Int64 size)
    {
        await downloadData.UpdateSize(downloadId, size);
    }

    public async Task UpdateLastError(Guid downloadId, String? lastError)
    {
        await downloadData.UpdateLastError(downloadId, lastError);
    }

    public async Task UpdateRetryCount(Guid downloadId, Int32 retryCount)
    {
        await downloadData.UpdateRetryCount(downloadId, retryCount);
    }

    public async Task UpdateRemoteId(Guid downloadId, String remoteId)
    {
        await downloadData.UpdateRemoteId(downloadId, remoteId);
    }

    public async Task DeleteForTorrent(Guid torrentId)
    {
        await downloadData.DeleteForTorrent(torrentId);
    }

    public async Task Reset(Guid downloadId, DateTimeOffset? downloadQueued = null)
    {
        await downloadData.Reset(downloadId, downloadQueued);
    }

    public async Task<String?> SwitchToNextMirror(Guid downloadId)
    {
        return await downloadData.SwitchToNextMirror(downloadId);
    }
}
