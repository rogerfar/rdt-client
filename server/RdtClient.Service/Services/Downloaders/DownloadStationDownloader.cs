using System.IO.Abstractions;
using System.Runtime.InteropServices;
using RdtClient.Service.Helpers;
using Serilog;
using Synology.Api.Client;
using Synology.Api.Client.Apis.DownloadStation.Info.Models;
using Synology.Api.Client.Apis.DownloadStation.Task.Models;
using Synology.Api.Client.Exceptions;

namespace RdtClient.Service.Services.Downloaders;

internal class DelayProvider : IDelayProvider
{
    public Task Delay(Int32 delay)
    {
        return Task.Delay(delay);
    }
}

public class DownloadStationDownloader : IDownloader
{
    private const Int32 RetryCount = 5;
    private const Int32 DownloadedPollLimit = 10;
    private static readonly SemaphoreSlim ReconciliationLock = new(1, 1);

    private static readonly Lazy<LinuxSyscall> RenameSyscall = new(() =>
                                                                       Marshal.GetDelegateForFunctionPointer<LinuxSyscall>(NativeLibrary.GetExport(NativeLibrary
                                                                                     .GetMainProgramHandle(),
                                                                                 "syscall")));

    private readonly IDelayProvider _delayProvider;
    private readonly String _filePath;
    private readonly IFileSystem _fileSystem;

    private readonly ILogger _logger;
    private readonly Func<Task<ISynologyClient>> _reacquireClient;
    private readonly String? _remotePath;

    private readonly String _uri;

    private String? _gid;
    private Int32 _downloadedPolls;
    private Boolean _observedCleanDestination;
    private Boolean _restoredFile;

    // The Synology client is shared across downloads and can be swapped out by WithSessionRetry after a session
    // expires, so it is not readonly.
    private ISynologyClient _synologyClient;

    public DownloadStationDownloader(String? gid,
                                     String uri,
                                     String? remotePath,
                                     String filePath,
                                     String downloadPath,
                                     ISynologyClient synologyClient,
                                     IDelayProvider? delayProvider = null,
                                     IFileSystem? fileSystem = null,
                                     Func<Task<ISynologyClient>>? reacquireClient = null)
    {
        _logger = Log.ForContext<DownloadStationDownloader>();
        _logger.Debug($"Instantiated new DownloadStation Downloader for URI {uri} to filePath {filePath} (remote {remotePath}) and downloadPath {downloadPath} and GID {gid}");

        _gid = gid;
        _filePath = filePath;
        _uri = uri;
        _remotePath = remotePath;
        _synologyClient = synologyClient;
        _delayProvider = delayProvider ?? new DelayProvider();
        _fileSystem = fileSystem ?? new FileSystem();

        // When the caller doesn't supply a way to re-authenticate (e.g. unit tests with a mock client), session
        // retry just reuses the current client.
        _reacquireClient = reacquireClient ?? (() => Task.FromResult(_synologyClient));
    }

    public event EventHandler<DownloadCompleteEventArgs>? DownloadComplete;
    public event EventHandler<DownloadProgressEventArgs>? DownloadProgress;

    internal Boolean PreventRetry { get; private set; }

    public async Task Cancel()
    {
        // Resolve the gid from the task list in case a task was created but its id was never persisted (orphan cleanup).
        _gid ??= await GetGidFromUri();

        if (_gid == null)
        {
            return;
        }

        _logger.Debug($"Remove download {_uri} {_gid} from Synology DownloadStation");

        var gid = _gid;

        try
        {
            await WithSessionRetry(c => c.DownloadStationApi()
                                         .TaskEndpoint()
                                         .DeleteAsync(new()
                                         {
                                             Ids =
                                             [
                                                 gid
                                             ],
                                             ForceComplete = false
                                         }));
        }
        catch (Exception ex)
        {
            // The Synology DELETE response can itself fail to deserialize; don't let cleanup throw.
            _logger.Debug($"Failed to remove DownloadStation task {_gid}: {ex.Message}");
        }
    }

    public async Task<String> Download()
    {
        if (PreventRetry)
        {
            throw new IOException("DownloadStation finalization requires manual review before retrying.");
        }

        var path = Path.GetDirectoryName(_remotePath)?.Replace('\\', '/') ?? throw new($"Invalid file path {_filePath}");

        if (!path.StartsWith('/'))
        {
            path = '/' + path;
        }

        _logger.Debug($"Starting download of {_uri}, writing to path: {path}");

        if (_fileSystem.File.Exists(_filePath) || _fileSystem.Directory.Exists(_filePath))
        {
            PreventRetry = true;

            throw new IOException("The expected DownloadStation path is already occupied. Verify the existing file before retrying.");
        }

        if (_gid != null)
        {
            var task = await GetTask();

            if (task != null)
            {
                // A task for this download already exists in DownloadStation; adopt it instead of throwing.
                // Throwing here permanently bricks every retry that reuses the gid: the caller Cancel()s first,
                // but the DownloadStation delete response fails to deserialize so the task is not actually
                // removed, and the next Download() then errors with "already added" forever.
                _logger.Debug($"Download with ID {_gid} already exists in DownloadStation; reusing it");

                return _gid;
            }
        }

        var retryCount = 0;

        while (retryCount < RetryCount)
        {
            _gid = await GetGidFromUri();

            if (_gid != null)
            {
                _logger.Debug($"Download with ID {_gid} found in DownloadStation");

                return _gid;
            }

            try
            {
                // DownloadStation will not create the destination folder for a direct-file task, so create it first.
                // `path` is the share-relative destination folder with a leading slash, e.g. /Media/Downloads/Torrents/<name>.
                await EnsureRemoteFolderExists(path);
                var cleanDestination = ObserveCleanDestination();

                var createResult = await WithSessionRetry(c => c.DownloadStationApi()
                                                                .TaskEndpoint()
                                                                .CreateAsync(new(_uri, path[1..])));

                var createdIds = createResult.TaskId?.ToArray();
                _gid = createdIds?.FirstOrDefault();
                _observedCleanDestination = cleanDestination && createdIds is [var createdId] && !String.IsNullOrWhiteSpace(createdId);
                _logger.Debug($"Added download to DownloadStation, received ID {_gid}");

                // Only fall back to a list lookup when create returned no id; GetGidFromUri is guarded so it can't erase a known id.
                _gid ??= await GetGidFromUri();

                if (_gid != null)
                {
                    _logger.Debug($"Download with ID {_gid} found in DownloadStation");

                    return _gid;
                }

                retryCount++;
                _logger.Error($"Task not found in DownloadStation after a successful create. Retrying {retryCount}/{RetryCount}");
                await _delayProvider.Delay(retryCount * 1000);
            }
            catch (Exception e)
            {
                retryCount++;
                _logger.Error($"Error starting download: {e.Message}. Retrying {retryCount}/{RetryCount}");
                await _delayProvider.Delay(retryCount * 1000);
            }
        }

        throw new($"Unable to download file");
    }

    public async Task Pause()
    {
        _logger.Debug($"Pausing download {_uri} {_gid}");

        if (_gid == null)
        {
            return;
        }

        try
        {
            await _synologyClient.DownloadStationApi().TaskEndpoint().PauseAsync(_gid);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Failed to pause DownloadStation task {_gid}: {ex.Message}");
        }
    }

    public async Task Resume()
    {
        _logger.Debug($"Resuming download {_uri} {_gid}");

        if (_gid == null)
        {
            return;
        }

        try
        {
            await _synologyClient.DownloadStationApi().TaskEndpoint().ResumeAsync(_gid);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Failed to resume DownloadStation task {_gid}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Runs a Synology API call, and if DownloadStation reports a session error (e.g. error 119 "SID not found",
    ///     106 timeout, 107 duplicate login) drops the shared session, re-authenticates once and retries. With a single
    ///     shared login these are rare, but a session can still expire between downloads.
    /// </summary>
    private async Task<T> WithSessionRetry<T>(Func<ISynologyClient, Task<T>> op)
    {
        try
        {
            return await op(_synologyClient);
        }
        catch (SynologyApiException ex) when (ex.ErrorCode is 119 or 106 or 107)
        {
            _logger.Debug($"DownloadStation session error {ex.ErrorCode} ({ex.ErrorDescription}); re-authenticating and retrying once");

            await SynologyClientProvider.InvalidateAsync(_synologyClient);
            _synologyClient = await _reacquireClient();

            return await op(_synologyClient);
        }
    }

    public static async Task<DownloadStationDownloader> Init(String? gid, String uri, String filePath, String downloadPath, String? category)
    {
        if (Settings.Get.DownloadClient.DownloadStationUrl == null)
        {
            throw new("No URL specified for Synology download station");
        }

        if (Settings.Get.DownloadClient.DownloadStationUsername == null || Settings.Get.DownloadClient.DownloadStationPassword == null)
        {
            throw new("No username/password specified for Synology download station");
        }

        var url = Settings.Get.DownloadClient.DownloadStationUrl!;
        var username = Settings.Get.DownloadClient.DownloadStationUsername!;
        var password = Settings.Get.DownloadClient.DownloadStationPassword!;

        ISynologyClient synologyClient;

        try
        {
            // One authenticated client is shared across all downloads. Logging in per download made DSM invalidate
            // older sessions under high file-count concurrency, surfacing as error 119 "SID not found".
            synologyClient = await SynologyClientProvider.GetClientAsync(url, username, password);
        }
        catch (Exception ex)
        {
            throw new($"DownloadStation login failed for user '{username}': {ex.Message}. " +
                      $"If 2-step verification is enabled on this Synology account, use a dedicated service account without 2FA.");
        }

        String? remotePath = null;
        String? rootPath;

        if (!String.IsNullOrWhiteSpace(Settings.Get.DownloadClient.DownloadStationDownloadPath))
        {
            rootPath = Settings.Get.DownloadClient.DownloadStationDownloadPath;

            // DownloadStation resolves a per-account default destination and leaves every task in "Waiting" if the
            // account has none. Make sure this account has one (set to the configured root) so downloads can start.
            await EnsureDefaultDestination(synologyClient, rootPath);
        }
        else
        {
            var config = await synologyClient.DownloadStationApi().InfoEndpoint().GetConfigAsync();
            rootPath = config.DefaultDestination;
        }

        if (rootPath != null)
        {
            if (String.IsNullOrWhiteSpace(category))
            {
                remotePath = Path.Combine(rootPath, downloadPath).Replace('\\', '/');
            }
            else
            {
                remotePath = Path.Combine(rootPath, category, downloadPath).Replace('\\', '/');
            }
        }

        // Re-acquire reads the credentials fresh from settings (not the values captured above) so that editing and
        // saving the DownloadStation URL/credentials takes effect live: an in-flight download that has to re-authenticate
        // converges on the current settings instead of flipping the shared session back to stale credentials.
        return new(gid,
                   uri,
                   remotePath,
                   filePath,
                   downloadPath,
                   synologyClient,
                   reacquireClient: () => SynologyClientProvider.GetClientAsync(Settings.Get.DownloadClient.DownloadStationUrl!,
                                                                                Settings.Get.DownloadClient.DownloadStationUsername!,
                                                                                Settings.Get.DownloadClient.DownloadStationPassword!));
    }

    /// <summary>
    ///     DownloadStation resolves a per-account "default destination"; without one it leaves every task in "Waiting"
    ///     (DSM logs "Failed to get default download destination of user"). Set it for this account when it has none,
    ///     best-effort and preserving the other server settings, so downloads start without a manual setup step.
    /// </summary>
    private static async Task EnsureDefaultDestination(ISynologyClient synologyClient, String destination)
    {
        var logger = Log.ForContext<DownloadStationDownloader>();

        try
        {
            var config = await synologyClient.DownloadStationApi().InfoEndpoint().GetConfigAsync();

            if (!String.IsNullOrWhiteSpace(config.DefaultDestination))
            {
                return;
            }

            // Re-send the existing config unchanged except for the default destination, so nothing else is reset.
            var updated = new DownloadStationServerConfig(config.BtMaxDownloadSpeed,
                                                          config.BtMaxUploadSpeed,
                                                          config.EmulEnable,
                                                          config.EmulMaxDownloadSpeed,
                                                          config.EmulMaxUploadSpeed,
                                                          config.FtpMaxDownloadSpeed,
                                                          config.HttpMaxDownloadSpeed,
                                                          config.NzbMaxDownloadSpeed,
                                                          config.UnzipServiceEnable,
                                                          destination,
                                                          config.EmulDefaultDestination);

            await synologyClient.DownloadStationApi().InfoEndpoint().SetServerConfigAsync(updated);

            logger.Information($"Set the DownloadStation default destination to '{destination}' for this account (it had none).");
        }
        catch (Exception ex)
        {
            logger.Warning($"Could not set the DownloadStation default destination automatically ({ex.Message}). " +
                           $"If downloads stay in 'Waiting', sign into Download Station as this account and set a Default destination " +
                           $"under Settings -> BT/HTTP/FTP/NZB -> Location.");
        }
    }

    /// <summary>
    ///     Ensures the destination folder exists on the Synology before a task is created. DownloadStation does not create
    ///     the destination for a direct-file download task, so a missing folder yields "Destination does not exist".
    /// </summary>
    private async Task EnsureRemoteFolderExists(String folderPath)
    {
        try
        {
            await WithSessionRetry(c => c.FileStationApi()
                                         .CreateFolderEndpoint()
                                         .CreateAsync([folderPath], true));

            _logger.Debug($"Ensured DownloadStation destination folder exists: {folderPath}");
        }
        catch (SynologyApiException ex)
        {
            // With force_parent (createParentFolders), creating a folder that already exists returns success, so an
            // exception here means the folder could NOT be created — most commonly because the Synology account lacks
            // File Station permission or write access to the destination. Surface it clearly: the task create below
            // will then fail with "Destination does not exist", and this warning explains why.
            _logger.Warning($"Could not create the DownloadStation destination folder '{folderPath}' " +
                            $"(File Station error {ex.ErrorCode}: {ex.ErrorDescription}). The Synology account must have " +
                            $"File Station permission with read/write access to that path.");
        }
    }

    private async Task<String?> GetGidFromUri()
    {
        try
        {
            var tasks = await WithSessionRetry(c => c.DownloadStationApi().TaskEndpoint().ListAsync());

            return tasks.Task?.FirstOrDefault(t => t.Additional?.Detail?.Uri == _uri)?.Id;
        }
        catch (Exception ex)
        {
            // The task-list response can fail to deserialize when a task carries a non-string error_detail;
            // treat that as "not found" instead of aborting the whole download.
            _logger.Debug($"Failed to list DownloadStation tasks for {_uri}: {ex.Message}");

            return null;
        }
    }

    public async Task Update()
    {
        if (PreventRetry)
        {
            return;
        }

        if (_gid == null)
        {
            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = "Task not found"
                                     });

            return;
        }

        var task = await GetTask();

        if (task == null)
        {
            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = "Task not found"
                                     });

            return;
        }

        // DownloadStation reports failures via status_extra.error_detail (the status enum has no error member),
        // and stalls awaiting input on CaptchaNeeded. Surface both instead of polling progress forever.
        if (!String.IsNullOrWhiteSpace(task.StatusExtra?.ErrorDetail) || task.Status == DownloadStationTaskStatus.CaptchaNeeded)
        {
            var detail = !String.IsNullOrWhiteSpace(task.StatusExtra?.ErrorDetail) ? task.StatusExtra!.ErrorDetail : task.Status.ToString();

            await Cancel();

            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = $"DownloadStation error: {detail}"
                                     });

            return;
        }

        if (IsComplete(task) && (!IsHttpTask(task) || CanReconcile(task) || _fileSystem.File.Exists(_filePath)))
        {
            await CompleteWhenFileExists(task);

            return;
        }

        if (IsHttpTask(task) && task.Status == DownloadStationTaskStatus.Downloaded)
        {
            if (++_downloadedPolls >= DownloadedPollLimit)
            {
                ReportFinalizationError("DownloadStation remained in Downloaded without the expected file. Verify the task and destination before retrying.");

                return;
            }
        }
        else
        {
            _downloadedPolls = 0;
        }

        DownloadProgress?.Invoke(this,
                                 new()
                                 {
                                     BytesDone = task.Additional?.Transfer?.SizeDownloaded ?? 0,
                                     BytesTotal = task.Size,
                                     Speed = task.Additional?.Transfer?.SpeedDownload ?? 0
                                 });
    }

    /// <summary>
    ///     A DownloadStation task is done downloading in several terminal states (it is not always <c>Finished</c> — a
    ///     completed torrent settles into <c>Seeding</c>/<c>Downloaded</c>). Also treat fully-transferred tasks as complete.
    /// </summary>
    private static Boolean IsComplete(DownloadStationTask task)
    {
        if (task.Status is DownloadStationTaskStatus.Finished
            or DownloadStationTaskStatus.Downloaded
            or DownloadStationTaskStatus.Seeding
            or DownloadStationTaskStatus.PreSeeding)
        {
            return true;
        }

        return task.Size > 0 && (task.Additional?.Transfer?.SizeDownloaded ?? 0) >= task.Size;
    }

    /// <summary>
    ///     DownloadStation finishing only means the file is on the Synology; verify it is visible at the container path
    ///     (the bind-mounted location rdt-client unpacks/imports from) before signalling success, mirroring the Aria2c
    ///     downloader. A missing file means the path mapping is wrong, which is otherwise a silent import failure.
    /// </summary>
    private async Task CompleteWhenFileExists(DownloadStationTask task)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (_fileSystem.File.Exists(_filePath))
            {
                DownloadComplete?.Invoke(this, new());

                return;
            }

            if (CanReconcile(task))
            {
                var (completed, error) = await TryReconcileFile(task);

                if (completed || error != null)
                {
                    if (error != null)
                    {
                        ReportFinalizationError(error);
                    }
                    else
                    {
                        DownloadComplete?.Invoke(this, new());
                    }

                    return;
                }
            }

            await _delayProvider.Delay(attempt * 1000);
        }

        var missingFileError = $"DownloadStation reported the download finished, but no file was found at {_filePath} " +
                               $"(expected Synology path: {_remotePath}). Check that the Download path, the DownloadStation Download Path, " +
                               "and the container bind mount all point at the same folder.";

        if (CanReconcile(task))
        {
            ReportFinalizationError(missingFileError);
        }
        else
        {
            DownloadComplete?.Invoke(this,
                                     new()
                                     {
                                         Error = missingFileError
                                     });
        }
    }

    private void ReportFinalizationError(String error)
    {
        PreventRetry = true;
        _logger.Warning("DownloadStation could not finalize task {TaskId}: {Reason}", _gid, error);

        DownloadComplete?.Invoke(this,
                                 new()
                                 {
                                     Error = error
                                 });
    }

    private Boolean ObserveCleanDestination()
    {
        try
        {
            var folder = _fileSystem.Path.GetDirectoryName(_filePath);
            var name = _fileSystem.Path.GetFileName(_filePath);
            var normalizedName = NormalizeName(name);

            return name != normalizedName && folder != null && _fileSystem.Directory.Exists(folder) && !HasLinkedDirectory(folder) &&
                   !_fileSystem.Directory.EnumerateFileSystemEntries(folder)
                               .Any(path =>
                                        String.Equals(NormalizeName(_fileSystem.Path.GetFileName(path)), normalizedName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unobservable directory cannot provide a baseline for a later rename.
            return false;
        }
    }

    private static Boolean IsHttpTask(DownloadStationTask task) =>
        String.Equals(task.Type, "http", StringComparison.OrdinalIgnoreCase) ||
        String.Equals(task.Type, "https", StringComparison.OrdinalIgnoreCase);

    // The transfer counter and intermediate statuses do not prove that DSM has finalized the output.
    private static Boolean CanReconcile(DownloadStationTask task) =>
        IsHttpTask(task) && task.Status == DownloadStationTaskStatus.Finished;

    private async Task<(Boolean Completed, String? Error)> TryReconcileFile(DownloadStationTask task)
    {
        await ReconciliationLock.WaitAsync();

        try
        {
            if (_fileSystem.File.Exists(_filePath))
            {
                return _restoredFile ? (true, null) : (false, "The expected filename became occupied before the move.");
            }

            if (!_fileSystem.Path.IsPathFullyQualified(_filePath) || _filePath.Split('/', '\\').Any(part => part is "." or ".."))
            {
                return (false, "The expected local path is invalid.");
            }

            var target = _fileSystem.Path.GetFullPath(_filePath);
            var folder = _fileSystem.Path.GetDirectoryName(target);
            var expectedName = _fileSystem.Path.GetFileName(target);
            var destination = NormalizeDestination(Path.GetDirectoryName(_remotePath));

            if (folder == null || !IsSafeFileName(expectedName))
            {
                return (false, "The expected local path is invalid.");
            }

            if (destination == null || NormalizeDestination(task.Additional?.Detail?.Destination) != destination)
            {
                return (false, "The task destination does not match the configured DownloadStation path. Check the path mapping and bind mount.");
            }

            var sourceName = GetReportedFileName(task, expectedName);

            if (sourceName == null)
            {
                return (false, "The task does not identify a unique filename with a known size.");
            }

            if (!_fileSystem.Directory.Exists(folder))
            {
                return (false, null);
            }

            var source = _fileSystem.Path.Combine(folder, sourceName);

            if (!_observedCleanDestination && _fileSystem.File.Exists(source))
            {
                return (false, "Cannot establish ownership of an existing DownloadStation file. Verify it manually before retrying.");
            }

            var fileError = CheckSource(folder, source, task.Size, out var ready);

            if (!ready)
            {
                return (false, fileError);
            }

            DownloadStationTaskListResponse listing;

            try
            {
                listing = await WithSessionRetry(c => c.DownloadStationApi().TaskEndpoint().ListAsync());
            }
            catch (Exception)
            {
                // API exceptions can include request URLs and session details.
                return (false, "Could not verify filename ownership against the DownloadStation task list.");
            }

            var tasks = listing?.Task?.ToArray();
            var normalizedName = NormalizeName(expectedName);

            if (tasks == null || listing!.Offset != 0 || listing.Total != tasks.Length ||
                tasks.Any(entry => entry == null || String.IsNullOrWhiteSpace(entry.Id)) ||
                tasks.Where(entry => entry.Id == _gid).ToArray() is not [var confirmed] || !CanReconcile(confirmed) ||
                confirmed.Size != task.Size || NormalizeDestination(confirmed.Additional?.Detail?.Destination) != destination ||
                GetReportedFileName(confirmed, expectedName) != sourceName ||
                tasks.Any(other => other.Id != _gid && CouldClaimFile(other, destination, normalizedName)))
            {
                return (false, "The task list did not confirm exclusive ownership of the downloaded filename.");
            }

            fileError = CheckSource(folder, source, task.Size, out ready);

            if (!ready)
            {
                return (false, fileError);
            }

            if (_fileSystem.File.Exists(target) || _fileSystem.Directory.Exists(target))
            {
                return (false, "The expected filename became occupied before the move.");
            }

            MoveWithoutOverwrite(source, target);
            _restoredFile = true;
            _logger.Information("Restored the expected DownloadStation filename for task {TaskId} ({Size} bytes)", _gid, task.Size);

            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "Permission denied while checking or moving the DownloadStation file.");
        }
        catch (IOException)
        {
            return (false, "Could not check or move the DownloadStation file without overwriting the destination.");
        }
        catch (ArgumentException)
        {
            return (false, "The filename or download path is invalid for the local filesystem.");
        }
        catch (Exception ex) when (ex is NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return (false, "An atomic move without overwriting is unavailable on this system.");
        }
        finally
        {
            ReconciliationLock.Release();
        }
    }

    private void MoveWithoutOverwrite(String source, String target)
    {
        if (_fileSystem is not FileSystem)
        {
            _fileSystem.File.Move(source, target, overwrite: false);

            return;
        }

        // File.Move on Unix can use a separate existence check before rename, or fall back to copying.
        if (OperatingSystem.IsLinux())
        {
            const Int32 atFdcwd = -100;
            const UInt32 renameNoReplace = 1;

            // Alpine's musl does not expose a renameat2 wrapper. Use the Linux syscall on supported ABIs.
            var renameAt2 = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 316,
                Architecture.X86 => 353,
                Architecture.Arm64 => 276,
                Architecture.Arm => 382,
                _ => throw new PlatformNotSupportedException()
            };

            if (RenameSyscall.Value(renameAt2, atFdcwd, source, atFdcwd, target, renameNoReplace) == 0)
            {
                return;
            }

            var error = Marshal.GetLastPInvokeError();

            if (error is 1 or 13) // EPERM or EACCES
            {
                throw new UnauthorizedAccessException();
            }

            if (error is 22 or 38 or 95) // EINVAL, ENOSYS or EOPNOTSUPP
            {
                throw new PlatformNotSupportedException();
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            // Zero flags prohibit both replacement and copying across volumes.
            if (MoveFileEx(source, target, 0))
            {
                return;
            }

            if (Marshal.GetLastPInvokeError() == 5) // ERROR_ACCESS_DENIED
            {
                throw new UnauthorizedAccessException();
            }
        }
        else
        {
            throw new PlatformNotSupportedException();
        }

        throw new IOException();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate IntPtr LinuxSyscall(IntPtr number,
                                         Int32 sourceDirectory,
                                         [MarshalAs(UnmanagedType.LPUTF8Str)] String source,
                                         Int32 targetDirectory,
                                         [MarshalAs(UnmanagedType.LPUTF8Str)] String target,
                                         UInt32 flags);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern Boolean MoveFileEx(String source, String target, UInt32 flags);

    private String? GetReportedFileName(DownloadStationTask task, String expectedName)
    {
        var uri = task.Additional?.Detail?.Uri;

        if (task.Id != _gid || task.Size <= 0 || uri != _uri ||
            !String.IsNullOrWhiteSpace(task.StatusExtra?.ErrorDetail) ||
            task.Additional?.Transfer is { SizeDownloaded: > 0 } transfer && transfer.SizeDownloaded != task.Size)
        {
            return null;
        }

        var name = task.Title == expectedName ? null : task.Title;

        if (task.Additional?.File?.ToArray() is { Length: > 0 } files)
        {
            if (files is not [var file] || file == null || String.IsNullOrEmpty(file.Filename) ||
                file.Size != task.Size || file.SizeDownloaded != task.Size)
            {
                return null;
            }

            if (file.Filename != expectedName)
            {
                if (!String.IsNullOrEmpty(name) && name != file.Filename)
                {
                    return null;
                }

                name = file.Filename;
            }
        }

        if (String.IsNullOrEmpty(name) || !IsSafeFileName(name) || name.Length != expectedName.Length)
        {
            return null;
        }

        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] != expectedName[i] && name[i] != NormalizeCharacter(expectedName[i]))
            {
                return null;
            }
        }

        return name;
    }

    private static Boolean CouldClaimFile(DownloadStationTask task, String destination, String normalizedName)
    {
        var otherDestination = NormalizeDestination(task.Additional?.Detail?.Destination);

        if (otherDestination != null && !String.Equals(otherDestination, destination, StringComparison.OrdinalIgnoreCase) &&
            (IsHttpTask(task) || !destination.StartsWith(otherDestination + '/', StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var files = task.Additional?.File?.Select(file => file?.Filename).ToArray();

        if (!IsHttpTask(task) && (files == null || files.Length == 0 || files.Any(String.IsNullOrWhiteSpace)))
        {
            return true;
        }

        var names = (files ?? []).Append(task.Title);

        var basenames = names.Where(name => !String.IsNullOrWhiteSpace(name))
                             .Select(name => name!.Split('/', '\\')[^1])
                             .ToArray();

        // A competing task can still be writing, or may not report its final size yet.
        return basenames.Length == 0 || basenames.Any(name =>
                                                          String.Equals(NormalizeName(name), normalizedName, StringComparison.OrdinalIgnoreCase));
    }

    private Boolean HasLinkedDirectory(String folder)
    {
        for (var directory = _fileSystem.DirectoryInfo.New(folder); directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private String? CheckSource(String folder, String source, Int64 size, out Boolean ready)
    {
        ready = false;

        if (HasLinkedDirectory(folder))
        {
            return "The local download directory or one of its parents is a symbolic link or reparse point.";
        }

        var file = _fileSystem.FileInfo.New(source);

        if (!file.Exists)
        {
            return null;
        }

        if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            return "The reported source is not a regular file.";
        }

        ready = file.Length == size;

        return ready ? null : "The reported source does not have the exact task size.";
    }

    private static String? NormalizeDestination(String? path)
    {
        var value = path?.Replace('\\', '/').Trim('/');

        return String.IsNullOrEmpty(value) || value.Split('/').Any(part => !IsSafeFileName(part)) ? null : value;
    }

    private static Boolean IsSafeFileName(String name) =>
        !String.IsNullOrWhiteSpace(name) && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(c => Char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
        !IsWindowsDeviceName(name.Split('.')[0].TrimEnd().ToUpperInvariant());

    private static Boolean IsWindowsDeviceName(String stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
        "123456789¹²³".Contains(stem[3]);

    private static Char NormalizeCharacter(Char c) => c is ' ' or '(' or ')' or '[' or ']' ? '_' : c;

    private static String NormalizeName(String name) => new(name.Select(NormalizeCharacter).ToArray());

    private async Task<DownloadStationTask?> GetTask()
    {
        try
        {
            var gid = _gid;

            if (gid == null)
            {
                return null;
            }

            return await WithSessionRetry(c => c.DownloadStationApi().TaskEndpoint().GetInfoAsync(gid));
        }
        catch (Exception ex)
        {
            // GetInfo can throw on an empty/absent task or on the #723 error_detail deserialization; treat as "no task".
            _logger.Debug($"Failed to get DownloadStation task {_gid}: {ex.Message}");

            return null;
        }
    }
}
