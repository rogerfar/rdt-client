using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;

namespace RdtClient.Data.Data;

public interface ITorrentData
{
    Task<IList<Torrent>> Get();
    Task<Torrent?> GetById(Guid torrentId);
    Task<Torrent?> GetByHash(String hash);
    Task<String?> GetPayloadContent(Guid torrentId);

    Task<Torrent> Add(String? rdId,
                      String hash,
                      String? fileOrMagnetContents,
                      Boolean isFile,
                      DownloadType downloadType,
                      DownloadClient downloadClient,
                      Torrent torrent);

    Task UpdateRdData(Torrent torrent);
    Task UpdateRdId(Torrent torrent, String rdId);
    Task UpdateRdName(Guid torrentId, String name);
    Task UpdateHash(Torrent torrent, String hash);
    Task Update(Torrent torrent);
    Task UpdateLocalPathPlan(Guid torrentId, String plan);
    Task UseLegacyLocalPaths(Guid torrentId);
    Task UpdateCategory(Guid torrentId, String? category);
    Task UpdateComplete(Guid torrentId, String? error, DateTimeOffset? datetime, Boolean retry);
    Task UpdateFilesSelected(Guid torrentId, DateTimeOffset datetime);
    Task UpdatePriority(Guid torrentId, Int32? priority);
    Task UpdateDdlFallbackLinks(Guid torrentId, String? links);
    Task UpdateRetry(Guid torrentId, DateTimeOffset? dateTime, Int32 retryCount);
    Task UpdateError(Guid torrentId, String error);
    Task Delete(Guid torrentId);
}
