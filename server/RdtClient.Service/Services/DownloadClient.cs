using System.IO.Abstractions;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Services.Downloaders;

namespace RdtClient.Service.Services;

public class DownloadClient(Download download, Torrent torrent, String destinationPath, String? category)
{
    private static Int64 _totalBytesDownloadedThisSession;
    private static readonly Lock TotalBytesDownloadedLock = new();

    public IDownloader? Downloader;

    public Data.Enums.DownloadClient Type { get; private set; } = torrent.DownloadClient;

    public Boolean Finished { get; private set; }

    public String? Error { get; private set; }

    internal Boolean CanRetry => Downloader is not DownloadStationDownloader { PreventRetry: true };

    public Int64 Speed { get; private set; }
    public Int64 BytesTotal { get; private set; }
    public Int64 BytesDone { get; private set; }

    /// <summary>
    ///     Size of the downloaded file on disk once the download completed. Unlike <see cref="BytesTotal" /> it is known
    ///     even when the server sent no Content-Length.
    /// </summary>
    public Int64 FileSize { get; private set; }

    private Int64 LastBytesDone { get; set; }

    public async Task<String> Start()
    {
        BytesDone = 0;
        BytesTotal = 0;
        Speed = 0;

        try
        {
            Type = torrent.DownloadClient;

            if (download.Link == null)
            {
                throw new($"Invalid download link");
            }

            var localPlan = LocalPathHelper.GetPlan(torrent);

            if (torrent.LocalPathOptions != 0 && localPlan == null)
            {
                throw new InvalidOperationException("The local download path must be persisted before starting the downloader.");
            }

            var filePath = DownloadHelper.GetDownloadPath(destinationPath, torrent, download);
            var downloadPath = DownloadHelper.GetDownloadPath(torrent, download);

            if (torrent.ClientKind == Provider.AllDebrid && Type == Data.Enums.DownloadClient.Symlink)
            {
                downloadPath = AllDebridDebridClient.GetSymlinkPath(torrent, download);
            }

            if (torrent.ClientKind == Provider.DebridLink && Type == Data.Enums.DownloadClient.Symlink)
            {
                downloadPath = DebridLinkClient.GetSymlinkPath(torrent, download);
            }

            if (torrent.ClientKind == Provider.HIGHWAY && Type == Data.Enums.DownloadClient.Symlink)
            {
                downloadPath = HighwayDebridClient.GetSymlinkPath(torrent, download);
            }

            if (filePath == null || downloadPath == null)
            {
                throw new("Invalid download path");
            }

            if (localPlan != null)
            {
                // A saved assignment is not enough to claim an unrelated file that appeared later.
                LocalPathHelper.PrepareFile(localPlan, download.DownloadId, new FileSystem());
            }
            else if (Type is not (Data.Enums.DownloadClient.Symlink or Data.Enums.DownloadClient.DownloadStation))
            {
                await FileHelper.Delete(filePath);
            }

            Downloader = Type switch
            {
                Data.Enums.DownloadClient.Bezzad => new BezzadDownloader(download.Link, filePath),
                Data.Enums.DownloadClient.Aria2c => new Aria2cDownloader(download.RemoteId,
                                                                         download.Link,
                                                                         filePath,
                                                                         downloadPath,
                                                                         category,
                                                                         localPlan == null ? null : LocalPathHelper.GetRemoteFilePath(localPlan, download.DownloadId)),
                Data.Enums.DownloadClient.Symlink => new SymlinkDownloader(download.Link, filePath, downloadPath, torrent.ClientKind),
                Data.Enums.DownloadClient.DownloadStation => await DownloadStationDownloader.Init(download.RemoteId, download.Link, filePath, downloadPath, category),
                _ => throw new($"Unknown download client {Type}")
            };

            var expectedFileSize = Type == Data.Enums.DownloadClient.Bezzad
                ? DownloadHelper.GetExpectedFileSize(torrent, download)
                : null;

            // Some providers hand back a dynamically generated, streamed download (e.g. HIGHWAY's on-the-fly
            // folder ZIP) without a Content-Length header, so the downloader can never report a real total and
            // progress gets stuck at 0%. When this is the torrent's only download it represents the whole
            // transfer, so the provider's own reported total size is a good stand-in.
            var fallbackBytesTotal = torrent.Downloads.Count == 1 ? torrent.RdSize ?? 0 : 0;

            Downloader.DownloadComplete += (_, args) =>
            {
                Error ??= args.Error;

                if (Error == null && filePath != null && File.Exists(filePath))
                {
                    FileSize = new FileInfo(filePath).Length;
                }

                Finished = true;

                if (Error == null && expectedFileSize is > 0)
                {
                    Error = ValidateDownloadedFileSize(filePath, expectedFileSize.Value);
                }
            };

            Downloader.DownloadProgress += (_, args) =>
            {
                Speed = args.Speed;
                BytesDone = args.BytesDone;
                BytesTotal = args.BytesTotal > 0 ? args.BytesTotal : fallbackBytesTotal;

                // A resumed download reports the bytes already on disk in BytesDone; count only new ones.
                var bytesAdded = args.BytesAdded ?? BytesDone - LastBytesDone;

                LastBytesDone = BytesDone;

                AddToTotalBytesDownloadedThisSession(bytesAdded);
            };

            var result = await Downloader.Download();

            return result;
        }
        catch (Exception ex)
        {
            if (Downloader != null && CanRetry)
            {
                await Downloader.Cancel();
            }

            Error = ex.Message;
            Finished = true;

            throw new($"An unexpected error occurred preparing download {download.Link} for torrent {torrent.RdName}: {ex.Message}");
        }
    }

    private static String? ValidateDownloadedFileSize(String? filePath, Int64 expectedFileSize)
    {
        if (String.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            var fileInfo = new FileInfo(filePath);

            if (!fileInfo.Exists)
            {
                return $"Downloaded file was not found at {filePath} after the download reported success.";
            }

            var tolerance = Math.Max(64 * 1024, (Int64)(expectedFileSize * 0.01));

            if (Math.Abs(fileInfo.Length - expectedFileSize) > tolerance)
            {
                return $"Downloaded file size ({fileInfo.Length:N0} bytes) is outside the expected range " +
                       $"({expectedFileSize:N0} bytes ±{tolerance:N0}).";
            }
        }
        catch (Exception ex)
        {
            return $"Failed to verify the size of the downloaded file at {filePath}: {ex.Message}";
        }

        return null;
    }

    public async Task Cancel()
    {
        Finished = true;
        Error = null;

        if (Downloader == null)
        {
            return;
        }

        await Downloader.Cancel();
    }

    public async Task Pause()
    {
        if (Downloader == null)
        {
            return;
        }

        await Downloader.Pause();
    }

    public async Task Resume()
    {
        if (Downloader == null)
        {
            return;
        }

        await Downloader.Resume();
    }

    public static Int64 GetTotalBytesDownloadedThisSession()
    {
        lock (TotalBytesDownloadedLock)
        {
            return _totalBytesDownloadedThisSession;
        }
    }

    private static void AddToTotalBytesDownloadedThisSession(Int64 bytes)
    {
        lock (TotalBytesDownloadedLock)
        {
            _totalBytesDownloadedThisSession += bytes;
        }
    }
}
