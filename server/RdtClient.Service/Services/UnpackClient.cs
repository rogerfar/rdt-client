using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.DebridClients;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace RdtClient.Service.Services;

public class UnpackClient(Download download, String destinationPath)
{
    private readonly CancellationTokenSource _cancellationTokenSource = new();

    private readonly Torrent _torrent = download.Torrent ?? throw new($"Torrent is null");
    public Boolean Finished { get; private set; }

    public String? Error { get; private set; }

    public Int32 Progess { get; private set; }

    private volatile ExtractionProgressTracker? _tracker;

    /// <summary>
    ///     Uncompressed size of the archive being extracted, 0 until it is opened.
    /// </summary>
    public Int64 BytesTotal => _tracker?.TotalBytes ?? 0;

    public Int64 BytesDone => _tracker?.BytesDone ?? 0;

    public void Start()
    {
        Progess = 0;

        try
        {
            var filePath = DownloadHelper.GetDownloadPath(destinationPath, _torrent, download) ?? throw new("Invalid download path");

            Task.Run(async delegate
            {
                if (!_cancellationTokenSource.IsCancellationRequested)
                {
                    await Unpack(filePath, _cancellationTokenSource.Token);
                }
            });
        }
        catch (Exception ex)
        {
            Error = $"An unexpected error occurred preparing download {download.Link} for torrent {_torrent.RdName}: {ex.Message}";
            Finished = true;
        }
    }

    public void Cancel()
    {
        _cancellationTokenSource.Cancel();
    }

    private async Task Unpack(String filePath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var extractPath = destinationPath;
            String? extractPathTemp = null;

            var archiveEntries = await GetArchiveFiles(filePath);

            if (!archiveEntries.Any(m => m.StartsWith(_torrent.RdName + @"\")) && !archiveEntries.Any(m => m.StartsWith(_torrent.RdName + "/")))
            {
                extractPath = Path.Combine(destinationPath, _torrent.RdName!);
            }

            if (archiveEntries.Any(m => m.Contains(".r00")))
            {
                extractPathTemp = Path.Combine(extractPath, Guid.NewGuid().ToString());

                if (!Directory.Exists(extractPathTemp))
                {
                    Directory.CreateDirectory(extractPathTemp);
                }
            }

            List<String> parts;

            if (extractPathTemp != null)
            {
                parts = Extract(filePath, extractPathTemp, cancellationToken);

                await FileHelper.Delete(filePath);

                var rarFiles = Directory.GetFiles(extractPathTemp, "*.r00", SearchOption.TopDirectoryOnly);

                foreach (var rarFile in rarFiles)
                {
                    var mainRarFile = Path.ChangeExtension(rarFile, ".rar");

                    if (File.Exists(mainRarFile))
                    {
                        Extract(mainRarFile, extractPath, cancellationToken);
                    }

                    await FileHelper.DeleteDirectory(extractPathTemp);
                }
            }
            else
            {
                parts = Extract(filePath, extractPath, cancellationToken);

                await FileHelper.Delete(filePath);
            }

            // A direct download's other volumes (.part2.rar...) are separate downloads nothing else deletes.
            if (_torrent.Type == DownloadType.Ddl)
            {
                foreach (var part in parts)
                {
                    await FileHelper.Delete(part);
                }
            }

            if (_torrent.ClientKind == Provider.TorBox)
            {
                TorBoxDebridClient.MoveHashDirContents(extractPath, _torrent);
            }
        }
        catch (Exception ex)
        {
            Error = $"An unexpected error occurred unpacking {download.Link} for torrent {_torrent.RdName}: {ex.Message}";
        }
        finally
        {
            Finished = true;
        }
    }

    private static async Task<IList<String>> GetArchiveFiles(String filePath)
    {
        await using Stream stream = File.OpenRead(filePath);

        using var archive = ArchiveFactory.OpenArchive(stream);

        return archive.Entries
                      .Where(entry => !entry.IsDirectory)
                      .Select(m => m.Key!)
                      .ToList();
    }

    private List<String> Extract(String filePath, String extractPath, CancellationToken cancellationToken)
    {
        var parts = ArchiveFactory.GetFileParts(filePath).Select(m => new FileInfo(m)).ToList();

        using (var archive = ArchiveFactory.OpenArchive(parts))
        {
            var totalBytes = archive.Entries.Where(m => !m.IsDirectory).Sum(m => m.Size);

            var tracker = new ExtractionProgressTracker(totalBytes);

            _tracker = tracker;

            tracker.Changed += percentage =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Progess = percentage;
            };

            var options = new ExtractionOptions
            {
                ExtractFullPath = true,
                Overwrite = true
            };

            cancellationToken.ThrowIfCancellationRequested();

            archive.WriteToDirectory(extractPath, options, tracker);

            tracker.Complete();
        }

        GC.Collect();

        return parts.Select(m => m.FullName).ToList();
    }
}
