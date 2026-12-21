using System.Collections.Concurrent;
using RdtClient.Data.Enums;

namespace RdtClient.Service.Services;

public interface ITorrentRunnerState
{
    ConcurrentDictionary<Guid, DownloadClient> ActiveDownloadClients { get; }

    ConcurrentDictionary<Guid, UnpackClient> ActiveUnpackClients { get; }

    Boolean IsPausedForLowDiskSpace { get; set; }

    /// <summary>
    ///     When each provider's download list was last read, taken from the start of the request. Failover only judges a
    ///     torrent on data that is newer than its deadline.
    /// </summary>
    ConcurrentDictionary<Provider, DateTimeOffset> ProviderPolled { get; }

    /// <summary>
    ///     Providers that are not polled until the given time because they reported a rate limit.
    /// </summary>
    ConcurrentDictionary<Provider, DateTimeOffset> ProviderPollPausedUntil { get; }

    (Int64 Speed, Int64 BytesTotal, Int64 BytesDone) GetStats(Guid downloadId);

    void Clear();
}

public class TorrentRunnerState : ITorrentRunnerState
{
    public ConcurrentDictionary<Guid, DownloadClient> ActiveDownloadClients { get; } = new();

    public ConcurrentDictionary<Guid, UnpackClient> ActiveUnpackClients { get; } = new();

    public Boolean IsPausedForLowDiskSpace { get; set; }

    public ConcurrentDictionary<Provider, DateTimeOffset> ProviderPolled { get; } = new();

    public ConcurrentDictionary<Provider, DateTimeOffset> ProviderPollPausedUntil { get; } = new();

    public (Int64 Speed, Int64 BytesTotal, Int64 BytesDone) GetStats(Guid downloadId)
    {
        if (ActiveDownloadClients.TryGetValue(downloadId, out var downloadClient))
        {
            return (downloadClient.Speed, downloadClient.BytesTotal, downloadClient.BytesDone);
        }

        if (ActiveUnpackClients.TryGetValue(downloadId, out var unpackClient))
        {
            return (0, unpackClient.BytesTotal, unpackClient.BytesDone);
        }

        return (0, 0, 0);
    }

    public void Clear()
    {
        ActiveDownloadClients.Clear();
        ActiveUnpackClients.Clear();
        IsPausedForLowDiskSpace = false;
        ProviderPolled.Clear();
        ProviderPollPausedUntil.Clear();
    }
}
