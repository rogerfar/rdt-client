using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;

namespace RdtClient.Service.Helpers;

/// <summary>Checks path syntax without accessing local or remote filesystems.</summary>
public static class DownloadPathSettingsValidator
{
    private const String Prefix = "DownloadClient:";
    private static readonly Regex DrivePrefix = new(@"^[A-Za-z]:", RegexOptions.CultureInvariant);
    private static readonly Regex EmbeddedDrive = new(@"[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);

    private static readonly Regex ReservedWindowsName = new(@"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
                                                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Validate the whole proposed batch before any values are written. Legacy relative paths
    /// remain accepted while the managed layout is off; unrelated edits do not revalidate old values.
    /// </summary>
    public static void ValidateUpdates(IList<SettingProperty> updates, DbSettingsDownloadClient current)
    {
        String? Value(String name, String? previous) => updates.FirstOrDefault(s => s.Key == Prefix + name) is { } setting
            ? setting.Value?.ToString()
            : previous;

        Boolean BooleanValue(String name, Boolean previous)
        {
            var value = Value(name, previous.ToString());

            // SettingData resets null Boolean values to false; malformed non-null values retain the cache value.
            return value == null ? false : Boolean.TryParse(value, out var parsed) ? parsed : previous;
        }

        var downloadPath = Value(nameof(current.DownloadPath), current.DownloadPath);
        var mappedPath = Value(nameof(current.MappedPath), current.MappedPath);
        var aria2Path = Value(nameof(current.Aria2cDownloadPath), current.Aria2cDownloadPath);

        // Match SettingData's null-to-zero enum coercion before deciding whether managed paths are enabled.
        var client = Enum.TryParse<DownloadClient>(Value(nameof(current.Client), current.Client.ToString()) ?? "0", out var parsedClient) ? parsedClient : current.Client;
        var subfolder = BooleanValue(nameof(current.CreateSubfolderForSingleFile), current.CreateSubfolderForSingleFile);
        var stripPrefix = BooleanValue(nameof(current.StripIndexerPrefix), current.StripIndexerPrefix);
        var downloadChanged = downloadPath != current.DownloadPath;
        var mappedChanged = mappedPath != current.MappedPath;
        var aria2Changed = aria2Path != current.Aria2cDownloadPath;
        var layoutChanged = client != current.Client || subfolder != current.CreateSubfolderForSingleFile || stripPrefix != current.StripIndexerPrefix;

        if (!downloadChanged && !mappedChanged && !aria2Changed && !layoutChanged)
        {
            return;
        }

        // Catch an accidental second drive prefix even when the short-path options are off.
        if (downloadChanged)
        {
            ValidateRoot(downloadPath, "Download path", requireAbsolute: false);
        }

        if (mappedChanged)
        {
            ValidateRoot(mappedPath, "Mapped path", requireAbsolute: false, allowEmpty: true);
        }

        if (aria2Changed)
        {
            ValidateRoot(aria2Path, "Aria2c Download Path", requireAbsolute: false, allowEmpty: true);
        }

        var managedLayout = client is DownloadClient.Bezzad or DownloadClient.Aria2c && (!subfolder || stripPrefix);

        if (!managedLayout)
        {
            return;
        }

        ValidateRoot(downloadPath, "Download path");
        ValidateRoot(mappedPath, "Mapped path", allowEmpty: true);
        ValidateRoot(aria2Path, "Aria2c Download Path", allowEmpty: true);
    }

    /// <summary>
    /// Accepts normal Windows drive/UNC and Unix roots independently of the server OS.
    /// Optional blank mapped/aria2 paths inherit the download path. This does not check access.
    /// </summary>
    public static void ValidateRoot(String? path, String label, Boolean requireAbsolute = true, Boolean allowEmpty = false)
    {
        [DoesNotReturn]
        void Invalid(String reason) => throw new ValidationException($"{label}: {reason}");

        if (path?.Any(Char.IsControl) == true)
        {
            Invalid("control characters are not allowed.");
        }

        if (String.IsNullOrWhiteSpace(path))
        {
            if (allowEmpty)
            {
                return;
            }

            Invalid("enter a download directory.");
        }

        // Keep the supplied value intact: silently trimming or normalizing could point at a different directory.
        var drive = DrivePrefix.IsMatch(path);
        var unc = path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
        var unix = !unc && path.StartsWith('/');
        var windows = drive || unc || !unix && path.Contains('\\');
        String remainder;

        if (drive)
        {
            if (path.Length < 3 || path[2] is not ('/' or '\\'))
            {
                Invalid(@"use an absolute drive path such as C:\Downloads, not a drive-relative path.");
            }

            remainder = path[3..];
        }
        else if (unc)
        {
            remainder = path[2..];
            var uncParts = remainder.Replace('\\', '/').Split('/');

            if (uncParts.Length < 2 || String.IsNullOrEmpty(uncParts[0]) || String.IsNullOrEmpty(uncParts[1]))
            {
                Invalid(@"a UNC path must include both server and share, such as \\server\share.");
            }
        }
        else
        {
            if (requireAbsolute && !unix)
            {
                Invalid(@"use an absolute Windows drive, UNC, or Unix path (for example C:\Downloads, \\server\share, or /data/downloads).");
            }

            remainder = unix ? path[1..] : path;
        }

        if (EmbeddedDrive.IsMatch(remainder))
        {
            Invalid("more than one path appears to have been pasted into this field; remove the extra drive path.");
        }

        // Backslashes are separators in RDT's portable path handling, even on a Unix host.
        var parts = remainder.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                Invalid("'.' and '..' directory segments are not allowed.");
            }

            if (!windows)
            {
                continue;
            }

            if (part.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0)
            {
                Invalid("a Windows directory name contains an invalid character.");
            }

            if (part.EndsWith('.') || part.EndsWith(' '))
            {
                Invalid("Windows directory names cannot end with a dot or space.");
            }

            if (ReservedWindowsName.IsMatch(part))
            {
                Invalid("a Windows directory name is reserved by the operating system.");
            }

            if (part.Length > 255)
            {
                Invalid("a Windows directory name is longer than 255 characters.");
            }
        }
    }
}
