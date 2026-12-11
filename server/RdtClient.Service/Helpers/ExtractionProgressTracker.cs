using SharpCompress.Common;

namespace RdtClient.Service.Helpers;

/// <summary>
///     SharpCompress reports progress per entry (bytes of the current entry). This aggregates those reports into a single
///     overall 0-100 percentage across all entries of an archive. The result never goes down and never exceeds 100.
/// </summary>
public class ExtractionProgressTracker(Int64 totalBytes) : IProgress<ProgressReport>
{
    private readonly Object _lock = new();

    private String? _currentEntry;
    private Int64 _currentEntryBytes;
    private Int64 _completedBytes;
    private Int32 _percentage;

    public Int32 Percentage
    {
        get
        {
            lock (_lock)
            {
                return _percentage;
            }
        }
    }

    public Int64 TotalBytes => totalBytes;

    /// <summary>
    ///     Bytes extracted so far, for callers that show sizes instead of a percentage.
    /// </summary>
    public Int64 BytesDone
    {
        get
        {
            lock (_lock)
            {
                return _percentage == 100 ? totalBytes : Math.Min(_completedBytes + _currentEntryBytes, totalBytes);
            }
        }
    }

    public event Action<Int32>? Changed;

    public void Report(ProgressReport value)
    {
        Int32 newPercentage;

        lock (_lock)
        {
            if (_currentEntry != null && !String.Equals(_currentEntry, value.EntryPath, StringComparison.Ordinal))
            {
                // Moved on to the next entry, so the previous one is done. Prefer the known size of that entry.
                _completedBytes += _currentEntryBytes;
                _currentEntryBytes = 0;
            }

            _currentEntry = value.EntryPath;
            _currentEntryBytes = Math.Max(0, value.BytesTransferred);

            if (totalBytes <= 0)
            {
                return;
            }

            var percentage = (Int32) Math.Floor((_completedBytes + _currentEntryBytes) * 100.0 / totalBytes);

            percentage = Math.Clamp(percentage, 0, 100);

            if (percentage <= _percentage)
            {
                return;
            }

            _percentage = percentage;
            newPercentage = percentage;
        }

        Changed?.Invoke(newPercentage);
    }

    public void Complete()
    {
        lock (_lock)
        {
            _percentage = 100;
        }

        Changed?.Invoke(100);
    }
}
