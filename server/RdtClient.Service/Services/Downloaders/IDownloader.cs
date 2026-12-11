namespace RdtClient.Service.Services.Downloaders;

public class DownloadCompleteEventArgs
{
    public String? Error { get; set; }
}

public class DownloadProgressEventArgs
{
    public Int64 Speed { get; set; }
    public Int64 BytesDone { get; set; }
    public Int64 BytesTotal { get; set; }

    /// <summary>
    ///     Bytes transferred since the previous progress event, when the downloader knows it. BytesDone can
    ///     include bytes restored from a partial file on resume, which were not downloaded this time.
    /// </summary>
    public Int64? BytesAdded { get; set; }
}

public interface IDownloader
{
    event EventHandler<DownloadCompleteEventArgs>? DownloadComplete;
    event EventHandler<DownloadProgressEventArgs>? DownloadProgress;
    Task<String> Download();
    Task Cancel();
    Task Pause();
    Task Resume();
}
