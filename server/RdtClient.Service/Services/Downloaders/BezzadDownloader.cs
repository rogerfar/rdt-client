using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Downloader;
using RdtClient.Service.Helpers;
using Serilog;

namespace RdtClient.Service.Services.Downloaders;

public class BezzadDownloader : IDownloader
{
    private const Int32 BindRetryDelayMilliseconds = 1000;

    // Reads from the network rarely fill more than this, and each queued read holds a whole block in
    // memory, so bigger blocks cost memory without making downloads faster.
    private const Int32 MaxBufferBlockSize = 64 * 1024;

    // Downloads that are currently transferring (started, not paused, not finished). Used to split
    // the speed limit between them when DownloadClient:MaxSpeedShared is enabled.
    private static readonly ConcurrentDictionary<BezzadDownloader, Byte> ActiveDownloaders = new();

    // Guards the registry, the finished flag and every limit assignment, so a download that finishes
    // while it is being resumed cannot be registered again, and a timer refresh cannot overwrite a
    // rebalance with a share worked out from an older count.
    private static readonly Lock RegistryLock = new();

    private readonly IDelayProvider _delayProvider;

    private readonly DownloadConfiguration _downloadConfiguration;
    private readonly DownloadService _downloadService;
    private readonly String _filePath;
    private readonly ILogger _logger;
    private readonly String _uri;

    private Boolean _finished;

    public BezzadDownloader(String uri, String filePath)
        : this(uri, filePath, null)
    {
    }

    internal BezzadDownloader(String uri, String filePath, IDelayProvider? delayProvider)
    {
        _logger = Log.ForContext<BezzadDownloader>();
        _logger.Debug($"Instantiated new Bezzad Downloader for URI {uri} to filePath {filePath}");

        _uri = uri;
        _filePath = filePath;
        _delayProvider = delayProvider ?? new DefaultDelayProvider();

        // For all options, see https://github.com/bezzad/Downloader
        _downloadConfiguration = new()
        {
            MaxTryAgainOnFailure = 5,
            RangeDownload = false,
            ClearPackageOnCompletionWithFailure = true,

            // Keep resume metadata at the end of the partial .download file (written at most once a
            // second), so a download that was stopped, or interrupted by a restart, continues from
            // where it was instead of starting over. Failed downloads are still cleared above.
            EnableAutoResumeDownload = true,
            CheckDiskSizeBeforeDownload = false,
            MaximumMemoryBufferBytes = 1024 * 1024 * 10,
            CustomHttpMessageHandlerFactory = CreateHttpMessageHandler,
            RequestConfiguration =
            {
                Accept = "*/*",
                UserAgent = $"rdt-client",
                ProtocolVersion = HttpVersion.Version11,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                KeepAlive = true
            }
        };

        SetSettings();

        _downloadService = new(_downloadConfiguration);

        _downloadService.DownloadProgressChanged += (_, args) =>
        {
            if (DownloadProgress == null)
            {
                return;
            }

            DownloadProgress.Invoke(this,
                                    new()
                                    {
                                        Speed = (Int64)args.BytesPerSecondSpeed,
                                        BytesDone = args.ReceivedBytesSize,
                                        BytesTotal = args.TotalBytesToReceive,
                                        BytesAdded = args.ProgressedByteSize
                                    });
        };

        _downloadService.DownloadFileCompleted += (_, args) =>
        {
            String? error = null;

            if (args.Cancelled)
            {
                error = $"The download was cancelled";
            }
            else if (args.Error != null)
            {
                error = args.Error.Message;
            }

            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = error
                                     });

            MarkFinished();
        };
    }

    public static Int32 ActiveCount => ActiveDownloaders.Count;

    /// <summary>The speed limit currently applied to this download in bytes per second, 0 when unlimited.</summary>
    public Int64 CurrentMaxBytesPerSecond => _downloadConfiguration.MaximumBytesPerSecond;

    /// <summary>
    ///     Bytes per second for one download. 0 means unlimited. When shared, the total is split evenly
    ///     between the active downloads; a download that is not active yet is counted as one more.
    /// </summary>
    public static Int64 CalculateMaxBytesPerSecond(Int32 maxSpeedMegabytes, Boolean shared, Int32 activeCount)
    {
        if (maxSpeedMegabytes <= 0)
        {
            return 0;
        }

        var total = (Int64)maxSpeedMegabytes * 1024 * 1024;

        if (!shared || activeCount <= 1)
        {
            return total;
        }

        return Math.Max(1, total / activeCount);
    }

    /// <summary>The size in bytes of the blocks currently used to read and write this download.</summary>
    public Int32 CurrentBufferBlockSize => _downloadConfiguration.BufferBlockSize;

    /// <summary>
    ///     Block size in bytes for the buffer size setting, limited to 64 KB. 0 or less uses the maximum.
    /// </summary>
    public static Int32 CalculateBufferBlockSize(Int32 bufferSize)
    {
        return bufferSize <= 0 ? MaxBufferBlockSize : Math.Min(bufferSize, MaxBufferBlockSize);
    }

    public event EventHandler<DownloadCompleteEventArgs>? DownloadComplete;
    public event EventHandler<DownloadProgressEventArgs>? DownloadProgress;

    public Task<String> Download()
    {
        _logger.Debug($"Starting download of {_uri}, writing to path: {_filePath}");

        Register();

        _ = RunDownloadAsync();
        _ = StartTimer();

        return Task.FromResult(Guid.NewGuid().ToString());
    }

    public async Task Cancel()
    {
        _logger.Debug($"Cancelling download {_uri}");

        // Marks it finished and hands its share of a shared speed limit back to the other downloads.
        MarkFinished();

        // Wait for the download to stop and its .download file to be flushed and closed, so a resume
        // straight after (pause then resume) does not open the file while the old writer still has it.
        await _downloadService.CancelTaskAsync();
    }

    public Task Pause()
    {
        _logger.Debug($"Pausing download {_uri}");
        _downloadService.Pause();
        Unregister();

        return Task.CompletedTask;
    }

    public Task Resume()
    {
        _logger.Debug($"Resuming download {_uri}");

        Register();

        _downloadService.Resume();

        return Task.CompletedTask;
    }

    private void Register()
    {
        lock (RegistryLock)
        {
            // A finished download never comes back, even when Resume races its completion.
            if (!_finished && ActiveDownloaders.TryAdd(this, 0))
            {
                RebalanceActive();
            }
        }
    }

    private void Unregister()
    {
        lock (RegistryLock)
        {
            if (ActiveDownloaders.TryRemove(this, out _))
            {
                RebalanceActive();
            }
        }
    }

    private void MarkFinished()
    {
        lock (RegistryLock)
        {
            _finished = true;

            if (ActiveDownloaders.TryRemove(this, out _))
            {
                RebalanceActive();
            }
        }
    }

    // Re-apply the speed limit on every active download straight away, so the shared total holds as
    // soon as a download starts, pauses or finishes rather than on each download's next 5 second refresh.
    // Callers hold RegistryLock.
    private static void RebalanceActive()
    {
        foreach (var downloader in ActiveDownloaders.Keys)
        {
            downloader.ApplySpeedLimitLocked();
        }
    }

    private void ApplySpeedLimit()
    {
        lock (RegistryLock)
        {
            ApplySpeedLimitLocked();
        }
    }

    private void ApplySpeedLimitLocked()
    {
        var shared = Settings.Get.DownloadClient.MaxSpeedShared;
        var activeCount = ActiveDownloaders.Count;

        // Not registered yet (constructor) or paused: count this download as the next one to start.
        if (!ActiveDownloaders.ContainsKey(this))
        {
            activeCount++;
        }

        _downloadConfiguration.MaximumBytesPerSecond = CalculateMaxBytesPerSecond(Settings.Get.DownloadClient.MaxSpeed, shared, activeCount);
    }

    private SocketsHttpHandler CreateHttpMessageHandler()
    {
        var proxy = CreateProxy();

        var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = proxy != null
        };

        if (Settings.Get.DownloadClient.BindToSpecificIp)
        {
            handler.ConnectCallback = ConnectCallback;
        }

        return handler;
    }

    private async ValueTask<Stream> ConnectCallback(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bindIpAddress = GetBindIpAddress();

            if (bindIpAddress == null)
            {
                _logger.Warning("Bezzad bind-to-IP is enabled but the configured IP address is invalid or empty. Retrying.");
                await _delayProvider.Delay(BindRetryDelayMilliseconds);

                continue;
            }

            try
            {
                return await ConnectWithBindingAsync(context, bindIpAddress, cancellationToken);
            }
            catch (SocketException ex)
            {
                _logger.Warning(ex, "Unable to bind Bezzad download to IP {BindIpAddress} for {Uri}. Retrying.", bindIpAddress, _uri);
            }
            catch (HttpRequestException ex)
            {
                _logger.Warning(ex, "Unable to bind Bezzad download to IP {BindIpAddress} for {Uri}. Retrying.", bindIpAddress, _uri);
            }

            await _delayProvider.Delay(BindRetryDelayMilliseconds);
        }
    }

    private static WebProxy? CreateProxy()
    {
        var settingProxyServer = Settings.Get.DownloadClient.ProxyServer;

        if (String.IsNullOrWhiteSpace(settingProxyServer))
        {
            return null;
        }

        return new(new Uri(settingProxyServer), false);
    }

    private async Task RunDownloadAsync()
    {
        try
        {
            await _downloadService.DownloadFileTaskAsync(_uri, _filePath);
        }
        catch (OperationCanceledException) when (_finished)
        {
        }
        catch (Exception ex)
        {
            if (_finished)
            {
                return;
            }

            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = ex.Message
                                     });

            MarkFinished();
        }
    }

    private async ValueTask<Stream> ConnectWithBindingAsync(SocketsHttpConnectionContext context, IPAddress bindIpAddress, CancellationToken cancellationToken)
    {
        var remoteAddresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host);

        var compatibleRemoteAddresses = remoteAddresses.Where(m => m.AddressFamily == bindIpAddress.AddressFamily).ToArray();

        if (compatibleRemoteAddresses.Length == 0)
        {
            throw new SocketException((Int32)SocketError.HostNotFound);
        }

        Exception? lastError = null;

        foreach (var remoteAddress in compatibleRemoteAddresses)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await ConnectToRemoteAddressAsync(remoteAddress, context.DnsEndPoint.Port, bindIpAddress, cancellationToken);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException($"Unable to connect to {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port}");
    }

    private static async ValueTask<Stream> ConnectToRemoteAddressAsync(IPAddress remoteAddress, Int32 remotePort, IPAddress? bindIpAddress, CancellationToken cancellationToken)
    {
        var socket = new Socket(remoteAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            if (bindIpAddress != null)
            {
                socket.Bind(new IPEndPoint(bindIpAddress, 0));
            }

            await socket.ConnectAsync(new IPEndPoint(remoteAddress, remotePort), cancellationToken);

            return new NetworkStream(socket, true);
        }
        catch
        {
            socket.Dispose();

            throw;
        }
    }

    private IPAddress? GetBindIpAddress()
    {
        return BindIpAddressHelper.TryResolve(Settings.Get.DownloadClient.BindToSpecificIp,
                                              Settings.Get.DownloadClient.BindIpAddress);
    }

    private void SetSettings()
    {
        ApplySpeedLimit();

        var settingDownloadTimeout = Settings.Get.DownloadClient.Timeout;

        if (settingDownloadTimeout <= 0)
        {
            settingDownloadTimeout = 1000;
        }

        var settingParallelCount = Settings.Get.DownloadClient.ParallelCount;

        if (settingParallelCount <= 0)
        {
            settingParallelCount = 4;
        }

        if (Settings.Get.DownloadClient.ChunkCount <= 0)
        {
            _downloadConfiguration.ChunkCount = 8;
        }
        else
        {
            _downloadConfiguration.ChunkCount = Settings.Get.DownloadClient.ChunkCount;
        }

        _downloadConfiguration.ParallelDownload = settingParallelCount > 1;
        _downloadConfiguration.ParallelCount = settingParallelCount;
        _downloadConfiguration.BlockTimeout = settingDownloadTimeout;

        // Without this the Downloader library uses blocks of 1 KB, which limits the speed of fast downloads.
        _downloadConfiguration.BufferBlockSize = CalculateBufferBlockSize(Settings.Get.DownloadClient.BufferSize);

        // Bind-to-IP connect retries can run indefinitely; HttpClientTimeout must not cut them off.
        _downloadConfiguration.HttpClientTimeout = Settings.Get.DownloadClient.BindToSpecificIp ? Int32.MaxValue : settingDownloadTimeout;
    }

    private async Task StartTimer()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync())
        {
            if (_finished)
            {
                return;
            }

            SetSettings();
        }
    }

    private sealed class DefaultDelayProvider : IDelayProvider
    {
        public Task Delay(Int32 milliseconds)
        {
            return Task.Delay(milliseconds);
        }
    }
}
