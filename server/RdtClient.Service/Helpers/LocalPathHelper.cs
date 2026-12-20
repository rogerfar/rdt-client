using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;

namespace RdtClient.Service.Helpers;

/// <summary>
/// Plans opt-in local names separately from provider metadata. The caller serializes
/// assignment under a lock and persists it BEFORE creating files or starting RPC work.
/// </summary>
public static class LocalPathHelper
{
    public const Int32 FlattenSingleFile = 1;
    public const Int32 StripIndexerPrefix = 2;
    public const String OwnerSuffix = ".rdt-owner";
    private const String AriaSuffix = ".aria2";

    // The Bezzad downloader keeps a partial file next to the target so a stopped download can resume.
    private const String BezzadSuffix = ".download";
    private const Int32 NewWindowsPathLimit = 240;
    private const Int32 PosixPathLimit = 4095;
    private const Int32 PreferredDirectoryLength = 32;
    private const Int32 HashSuffixLength = 11;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex IndexerPrefix = new(@"^(?:www\.)?uindex\.org\s+-\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WindowsDrive = new(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);
    private static readonly Regex ArchiveExtension = new(@"\.(?:zip|rar|7z|tar|gz|bz2|xz|iso|r\d\d|\d{3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Int32 GetOptions(DbSettingsDownloadClient settings) =>
        (settings.CreateSubfolderForSingleFile ? 0 : FlattenSingleFile) | (settings.StripIndexerPrefix ? StripIndexerPrefix : 0);

    public static LocalPathPlan? GetPlan(Torrent torrent)
    {
        if (torrent.LocalPathPlan == null)
        {
            return null;
        }

        var plan = JsonSerializer.Deserialize<LocalPathPlan>(torrent.LocalPathPlan)
                   ?? throw new InvalidOperationException("Invalid saved local path plan. Refusing to guess file ownership.");

        ValidatePlan(plan);

        return plan;
    }

    public static String SerializePlan(LocalPathPlan plan)
    {
        ValidatePlan(plan);

        return JsonSerializer.Serialize(plan);
    }

    public static LocalPathPlan? CreateOrExtendPlan(Torrent torrent,
                                                    Download download,
                                                    DbSettingsDownloadClient settings,
                                                    IEnumerable<Torrent> allTorrents,
                                                    IFileSystem fileSystem)
    {
        var plan = GetPlan(torrent);

        if (plan?.Files.ContainsKey(download.DownloadId) == true)
        {
            var assignedProviderPath = plan.Files[download.DownloadId].ProviderPath;

            if (assignedProviderPath != null && download.ProviderPath != null &&
                !ProviderFileIdentity.PathEquals(assignedProviderPath, download.ProviderPath))
            {
                throw new InvalidOperationException("The provider file identity changed for an assigned download. Refusing to reuse another file's local path.");
            }

            if (plan.Client != torrent.DownloadClient)
            {
                throw new InvalidOperationException("This job already owns a local path for a different downloader. Finish or remove it before changing downloader.");
            }

            var refreshedName = download.FileName ?? DownloadHelper.GetFileName(download);

            if (refreshedName != null && ArchiveExtension.IsMatch(refreshedName) ||
                torrent.Files.Any(f => ArchiveExtension.IsMatch(f.Path)) ||
                plan.Directory == null && (torrent.Files.Count != 1 || torrent.Downloads.Count != 1))
            {
                throw new InvalidOperationException("The provider changed the file inventory of an assigned download. Refusing to reuse its local path.");
            }

            return plan;
        }

        if (torrent.LocalPathOptions == 0 || torrent.Type != DownloadType.Torrent ||
            torrent.DownloadClient is not (DownloadClient.Bezzad or DownloadClient.Aria2c))
        {
            return null;
        }

        var originalName = download.FileName ?? DownloadHelper.GetFileName(download);

        if (String.IsNullOrWhiteSpace(originalName) || torrent.Files.Count == 0 ||
            ArchiveExtension.IsMatch(originalName) || torrent.Files.Any(f => ArchiveExtension.IsMatch(f.Path)))
        {
            if (plan != null)
            {
                throw new InvalidOperationException("The provider changed an assigned file layout. Refusing to unpack into a shared download folder.");
            }

            return null;
        }

        ValidateComponent(originalName);

        var providerPath = ProviderFileIdentity.ResolvePath(torrent, download)
                           ?? throw new InvalidOperationException("Cannot uniquely identify this download in the provider file inventory. Refusing to guess its parent directory.");

        ValidateRelative(providerPath);
        var strip = (torrent.LocalPathOptions & StripIndexerPrefix) != 0;
        var fileName = CleanComponent(strip ? IndexerPrefix.Replace(originalName, "") : originalName);
        var flat = (torrent.LocalPathOptions & FlattenSingleFile) != 0 && torrent.Files.Count == 1 && torrent.Downloads.Count == 1;
        var others = allTorrents.Where(t => t.TorrentId != torrent.TorrentId).ToList();

        if (plan == null)
        {
            var localRoot = AddCategory(settings.DownloadPath, torrent.Category);

            plan = new()
            {
                Version = 2,
                Client = torrent.DownloadClient,
                DownloadRoot = localRoot,
                MappedRoot = AddCategory(String.IsNullOrWhiteSpace(settings.MappedPath) ? settings.DownloadPath : settings.MappedPath, torrent.Category),
                Aria2Root = AddCategory(String.IsNullOrWhiteSpace(settings.Aria2cDownloadPath) ? settings.DownloadPath : settings.Aria2cDownloadPath, torrent.Category)
            };

            if (!flat)
            {
                if (String.IsNullOrWhiteSpace(torrent.RdName))
                {
                    throw new InvalidOperationException("A torrent name is required to create an isolated download directory.");
                }

                ValidateComponent(torrent.RdName);
                var directory = CleanComponent(strip ? IndexerPrefix.Replace(torrent.RdName, "") : torrent.RdName);

                // Allocate the wrapper and all known nested paths together. A long filename
                // must not exhaust the wrapper budget before the filename can be shortened.
                var knownPaths = torrent.Files.Select(f => GetNestedPath(torrent, f.Path, strip)).Append(fileName).ToArray();
                var budget = GetDirectoryBudget(directory, GetRelativeBudget(plan), GetComponentBudget(plan), knownPaths);
                directory = Fit(directory, budget, torrent.TorrentId.ToString("N"), false);

                var candidate = directory;

                for (var attempt = 0; DirectoryTaken(plan, candidate, others, settings, fileSystem); attempt++)
                {
                    if (attempt >= 100)
                    {
                        throw new IOException("Unable to reserve a unique local download directory.");
                    }

                    candidate = Fit(AddSuffix(directory, torrent.TorrentId, attempt, false), budget, $"{torrent.TorrentId:N}-{attempt}", false);
                }

                plan.Directory = candidate;
            }
        }
        else if (plan.Directory == null)
        {
            throw new InvalidOperationException("A single-file job gained another file. Refusing to share its assigned flat path.");
        }

        var nestedName = plan.Directory == null ? fileName : GetNestedPath(torrent, providerPath, strip);
        var subDirectory = RelativeParent(nestedName);
        var leaf = LastComponent(nestedName);

        if (plan.Version >= 2 && plan.Directory != null)
        {
            var knownPaths = torrent.Files.Select(f => GetNestedPath(torrent, f.Path, strip)).Append(nestedName).ToArray();
            ExtendDirectoryPaths(plan, knownPaths, torrent.TorrentId, fileSystem);

            if (subDirectory.Length > 0)
            {
                subDirectory = plan.DirectoryPaths[subDirectory];
            }
        }

        var relativeParent = String.Join('/',
                                         new[]
                                         {
                                             plan.Directory, subDirectory
                                         }.Where(p => !String.IsNullOrEmpty(p)));

        var budgetForFile = GetRelativeBudget(plan)
                            .Subtract(relativeParent.Length == 0 ? "" : relativeParent + "/")
                            .Intersect(GetComponentBudget(plan).Subtract(OwnerSuffix));

        leaf = Fit(leaf, budgetForFile, download.DownloadId.ToString("N"), true);

        var candidateFile = leaf;
        String relativePath;

        for (var attempt = 0;; attempt++)
        {
            relativePath = String.IsNullOrEmpty(relativeParent) ? candidateFile : relativeParent + "/" + candidateFile;

            if (!FileTaken(plan, relativePath, download.DownloadId, others, settings, fileSystem))
            {
                break;
            }

            if (attempt >= 100)
            {
                throw new IOException("Unable to reserve a unique local filename.");
            }

            candidateFile = Fit(AddSuffix(leaf, download.DownloadId, attempt, true), budgetForFile, $"{download.DownloadId:N}-{attempt}", true);
        }

        plan.Files.Add(download.DownloadId,
                       new()
                       {
                           RelativePath = relativePath,
                           OriginalFileName = originalName,
                           ProviderPath = providerPath
                       });

        ValidatePlan(plan);

        return plan;
    }

    public static String GetFilePath(LocalPathPlan plan, Guid downloadId)
    {
        ValidatePlan(plan);

        return Join(plan.DownloadRoot, plan.Files[downloadId].RelativePath);
    }

    public static String GetRemoteFilePath(LocalPathPlan plan, Guid downloadId)
    {
        ValidatePlan(plan);

        return Join(plan.Aria2Root, plan.Files[downloadId].RelativePath);
    }

    public static String GetContentPath(LocalPathPlan plan) => ContentPath(plan, plan.DownloadRoot);
    public static String GetMappedContentPath(LocalPathPlan plan) => ContentPath(plan, plan.MappedRoot);

    private static String ContentPath(LocalPathPlan plan, String root)
    {
        ValidatePlan(plan);

        return Join(root, plan.Directory ?? plan.Files.Single().Value.RelativePath);
    }

    /// <summary>Atomically marks ownership. Existing unowned data is never adopted or deleted.</summary>
    public static void PrepareFile(LocalPathPlan plan, Guid downloadId, IFileSystem fileSystem)
    {
        var path = GetFilePath(plan, downloadId);
        AssertNoReparsePoints(plan.DownloadRoot, path, fileSystem);
        var marker = path + OwnerSuffix;
        AssertNoReparsePoints(plan.DownloadRoot, marker, fileSystem);
        AssertNoReparsePoints(plan.DownloadRoot, path + AriaSuffix, fileSystem);

        if (fileSystem.File.Exists(marker))
        {
            AssertOwner(marker, downloadId, fileSystem);

            return;
        }

        if (Exists(path, fileSystem) || Exists(path + AriaSuffix, fileSystem) || Exists(marker, fileSystem))
        {
            throw new IOException("The planned download path is occupied by an unowned file. It will not be overwritten.");
        }

        fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(path)!);
        using var stream = fileSystem.FileStream.New(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(downloadId.ToString("N"));
    }

    /// <summary>Deletes only assigned, marked files. Never recursively deletes a shared or owned directory.</summary>
    public static void DeleteFiles(LocalPathPlan plan, IFileSystem fileSystem, Guid? onlyDownloadId = null)
    {
        ValidatePlan(plan);
        var entries = onlyDownloadId.HasValue ? plan.Files.Where(p => p.Key == onlyDownloadId.Value) : plan.Files;

        foreach (var (id, _) in entries)
        {
            var path = GetFilePath(plan, id);
            var marker = path + OwnerSuffix;

            foreach (var candidate in new[]
            {
                path, marker, path + AriaSuffix, path + BezzadSuffix
            })
            {
                AssertNoReparsePoints(plan.DownloadRoot, candidate, fileSystem);
            }

            if (!fileSystem.File.Exists(marker))
            {
                if (Exists(path, fileSystem) || Exists(path + AriaSuffix, fileSystem))
                {
                    throw new IOException("Refusing to delete a download without its ownership marker.");
                }

                continue;
            }

            AssertOwner(marker, id, fileSystem);
            fileSystem.File.Delete(path);
            fileSystem.File.Delete(path + AriaSuffix);
            fileSystem.File.Delete(path + BezzadSuffix);

            if (onlyDownloadId.HasValue)
            {
                continue; // Keep the reservation for a retry.
            }

            fileSystem.File.Delete(marker);

            var directory = fileSystem.Path.GetDirectoryName(path);

            while (!String.IsNullOrEmpty(directory) && !PathComparer.Equals(Normalize(directory), Normalize(plan.DownloadRoot)) &&
                   fileSystem.Directory.Exists(directory) && !fileSystem.Directory.EnumerateFileSystemEntries(directory).Any())
            {
                fileSystem.Directory.Delete(directory, false);
                directory = fileSystem.Path.GetDirectoryName(directory);
            }
        }
    }

    private static void AssertOwner(String marker, Guid id, IFileSystem fs)
    {
        if (!String.Equals(fs.File.ReadAllText(marker), id.ToString("N"), StringComparison.Ordinal))
        {
            throw new IOException("The download path belongs to another job. Refusing to overwrite or delete it.");
        }
    }

    private static String GetNestedPath(Torrent torrent, String providerPath, Boolean strip)
    {
        // Some providers use a single leading separator for the torrent-internal root.
        // This is metadata, not an absolute host path. Drive/UNC and traversal remain invalid.
        if ((providerPath.StartsWith('/') || providerPath.StartsWith('\\')) &&
            !providerPath.StartsWith("//") && !providerPath.StartsWith(@"\\"))
        {
            providerPath = providerPath[1..];
        }

        ValidateRelative(providerPath);
        var parts = providerPath.Replace('\\', '/').Split('/');

        if (parts.Length > 1 && String.Equals(parts[0], torrent.RdName, StringComparison.OrdinalIgnoreCase))
        {
            parts = parts[1..];
        }

        return String.Join('/', parts.Select(p => CleanComponent(strip ? IndexerPrefix.Replace(p, "") : p)));
    }

    private static Boolean DirectoryTaken(LocalPathPlan plan, String directory, IList<Torrent> others, DbSettingsDownloadClient settings, IFileSystem fs)
    {
        if (Exists(Join(plan.DownloadRoot, directory), fs))
        {
            return true;
        }

        foreach (var other in others)
        {
            var otherPlan = GetPlan(other);

            if (otherPlan != null)
            {
                foreach (var pair in RootPairs(plan, otherPlan))
                {
                    var candidate = Normalize(Join(pair.Item1, directory));

                    if (otherPlan.Directory != null && Overlaps(candidate, Normalize(Join(pair.Item2, otherPlan.Directory))))
                    {
                        return true;
                    }

                    if (otherPlan.Files.Values.SelectMany(f => ReservedPaths(pair.Item2, f.RelativePath)).Any(p => Overlaps(candidate, p)))
                    {
                        return true;
                    }
                }
            }
            else if (!String.IsNullOrWhiteSpace(other.RdName))
            {
                var legacy = Join(AddCategory(settings.DownloadPath, other.Category), DownloadHelper.RemoveInvalidPathChars(other.RdName));

                if (Overlaps(Normalize(Join(plan.DownloadRoot, directory)), Normalize(legacy)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Boolean FileTaken(LocalPathPlan plan, String relative, Guid id, IList<Torrent> others, DbSettingsDownloadClient settings, IFileSystem fs)
    {
        var local = Join(plan.DownloadRoot, relative);

        if (new[]
        {
            local, local + OwnerSuffix, local + AriaSuffix
        }.Any(p => Exists(p, fs)))
        {
            return true;
        }

        var candidateLocalPaths = ReservedPaths(plan.DownloadRoot, relative).ToArray();

        // A data/control filename cannot occupy a parent directory reserved by a later
        // file in the same torrent. Being a child of that directory is, of course, valid.
        if (plan.Directory != null && plan.DirectoryPaths.Values
                                          .Select(p => Normalize(Join(plan.DownloadRoot, plan.Directory + "/" + p)))
                                          .Any(p => candidateLocalPaths.Any(c => PathComparer.Equals(c, p) || p.StartsWith(c + "/", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (plan.Files.Where(p => p.Key != id)
                .SelectMany(p => ReservedPaths(plan.DownloadRoot, p.Value.RelativePath))
                .Any(p => candidateLocalPaths.Any(c => Overlaps(c, p))))
        {
            return true;
        }

        foreach (var other in others.Select(GetPlan).Where(p => p != null))
        {
            foreach (var (root, otherRoot) in RootPairs(plan, other!))
            {
                var candidates = ReservedPaths(root, relative).ToArray();

                if (other!.Directory != null && candidates.Any(c => Overlaps(c, Normalize(Join(otherRoot, other.Directory)))))
                {
                    return true;
                }

                if (other.Files.Values.SelectMany(f => ReservedPaths(otherRoot, f.RelativePath)).Any(p => candidates.Any(c => Overlaps(c, p))))
                {
                    return true;
                }
            }
        }

        foreach (var other in others.Where(t => t.LocalPathPlan == null && !String.IsNullOrWhiteSpace(t.RdName)))
        {
            var legacyDirectory = Join(AddCategory(settings.DownloadPath, other.Category), DownloadHelper.RemoveInvalidPathChars(other.RdName!));

            if (candidateLocalPaths.Any(c => Overlaps(c, Normalize(legacyDirectory))))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<(String, String)> RootPairs(LocalPathPlan a, LocalPathPlan b)
    {
        yield return (a.DownloadRoot, b.DownloadRoot);
        yield return (a.MappedRoot, b.MappedRoot);
        yield return (a.Aria2Root, b.Aria2Root);
    }

    private static IEnumerable<String> ReservedPaths(String root, String relative)
    {
        var path = Normalize(Join(root, relative));

        yield return path;
        yield return path + OwnerSuffix;
        yield return path + AriaSuffix;
    }

    private static Boolean Overlaps(String a, String b) => PathComparer.Equals(a, b) || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) ||
                                                           b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);

    private static Boolean Exists(String path, IFileSystem fs)
    {
        if (fs.File.Exists(path) || fs.Directory.Exists(path))
        {
            return true;
        }

        var parent = fs.Path.GetDirectoryName(path);

        // Preserve Windows case-insensitive collision safety even on a Linux host with a Windows aria2 mount.
        return parent != null && fs.Directory.Exists(parent) && fs.Directory.EnumerateFileSystemEntries(parent)
                                                                  .Any(p => PathComparer.Equals(Normalize(p), Normalize(path)));
    }

    /// <summary>
    /// Windows limits count UTF-16 code units; POSIX limits count encoded UTF-8 bytes.
    /// Keep both constraints when roots address different operating systems.
    /// </summary>
    private readonly record struct PathBudget(Int32 Characters, Int32 Bytes)
    {
        public Boolean Fits(String path) => path.Length <= Characters && Encoding.UTF8.GetByteCount(path) <= Bytes;
        public PathBudget Subtract(String path) => new(Characters - path.Length, Bytes - Encoding.UTF8.GetByteCount(path));
        public PathBudget Intersect(PathBudget other) => new(Math.Min(Characters, other.Characters), Math.Min(Bytes, other.Bytes));
    }

    private static PathBudget GetRelativeBudget(LocalPathPlan plan)
    {
        var windowsRoots = new[]
            {
                plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
            }.Where(IsWindowsRoot)
             .ToList();

        if (plan.Version == 1)
        {
            // Existing files and control files must remain readable at their saved paths.
            var characters = windowsRoots.Count == 0
                ? PosixPathLimit - plan.DownloadRoot.Length - 1 - OwnerSuffix.Length
                : windowsRoots.Min(r => 259 - r.TrimEnd('\\', '/').Length - 1 - OwnerSuffix.Length);

            return new(characters, Int32.MaxValue);
        }

        var budget = new PathBudget(Int32.MaxValue, Int32.MaxValue);

        foreach (var root in new[]
        {
            plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
        })
        {
            var prefix = root.TrimEnd('\\', '/') + "/" + OwnerSuffix;

            budget = budget.Intersect(IsWindowsRoot(root)
                                          ? new(NewWindowsPathLimit - prefix.Length, Int32.MaxValue)
                                          : new(Int32.MaxValue, PosixPathLimit - Encoding.UTF8.GetByteCount(prefix)));
        }

        return budget;
    }

    private static PathBudget GetComponentBudget(LocalPathPlan plan) =>
        new(255,
            plan.Version >= 2 && new[]
            {
                plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
            }.Any(root => !IsWindowsRoot(root))
                ? 255
                : Int32.MaxValue);

    private static Int32 MinimumComponentLength(String name, Boolean extension, Boolean bytes)
    {
        var ext = extension ? Path.GetExtension(name) : "";
        var firstCharacterLength = Char.IsHighSurrogate(name[0]) && name.Length > 1 && Char.IsLowSurrogate(name[1]) ? 2 : 1;

        return bytes
            ? Math.Min(Encoding.UTF8.GetByteCount(name), Encoding.UTF8.GetByteCount(name[..firstCharacterLength]) + HashSuffixLength + Encoding.UTF8.GetByteCount(ext))
            : Math.Min(name.Length, firstCharacterLength + HashSuffixLength + ext.Length);
    }

    private static Int32 MinimumNestedLength(String path, Boolean bytes)
    {
        var parts = path.Split('/');

        return parts.Select((p, i) => MinimumComponentLength(p, i == parts.Length - 1, bytes)).Sum() + parts.Length - 1;
    }

    private static PathBudget GetDirectoryBudget(String directory, PathBudget available, PathBudget componentBudget, IReadOnlyCollection<String> descendants)
    {
        // Preserve the full leaf where possible. If that cannot fit, retain a useful
        // directory prefix and leave enough space to shorten every known descendant.
        // Even a one-character name may need a hash suffix after a collision. This is
        // capacity, not a minimum actual name length: names that fit stay unchanged.
        Int32 Limit(Int32 capacity, Boolean bytes)
        {
            var longest = descendants.Max(p => bytes ? Encoding.UTF8.GetByteCount(p) : p.Length);
            var minimum = descendants.Max(p => MinimumNestedLength(p, bytes));
            var preferred = Math.Max(capacity - longest - 1, PreferredDirectoryLength);

            return Math.Min(preferred, capacity - minimum - 1);
        }

        var budget = new PathBudget(Limit(available.Characters, false), Limit(available.Bytes, true)).Intersect(componentBudget);

        if (budget.Characters < MinimumComponentLength(directory, false, false) || budget.Bytes < MinimumComponentLength(directory, false, true))
        {
            throw new
                PathTooLongException("The download roots and nested directories leave no room for a safe filename and control files. Use a shorter root or a shallower file layout.");
        }

        return budget;
    }

    private static void ExtendDirectoryPaths(LocalPathPlan plan, IEnumerable<String> knownPaths, Guid torrentId, IFileSystem fs)
    {
        var paths = knownPaths.Distinct(StringComparer.Ordinal).ToArray();
        var parents = new HashSet<String>(StringComparer.Ordinal);

        foreach (var path in paths)
        {
            for (var parent = RelativeParent(path); parent.Length > 0; parent = RelativeParent(parent))
            {
                parents.Add(parent);
            }
        }

        // Parents precede children, independent of provider/download enumeration order.
        foreach (var source in parents.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
        {
            if (plan.DirectoryPaths.ContainsKey(source))
            {
                continue;
            }

            var sourceParent = RelativeParent(source);
            var localParent = sourceParent.Length == 0 ? "" : plan.DirectoryPaths[sourceParent];
            var available = GetRelativeBudget(plan).Subtract(plan.Directory + "/" + (localParent.Length == 0 ? "" : localParent + "/"));
            var descendants = paths.Where(p => p.StartsWith(source + "/", StringComparison.Ordinal)).Select(p => p[(source.Length + 1)..]).ToArray();
            var name = LastComponent(source);
            var budget = GetDirectoryBudget(name, available, GetComponentBudget(plan), descendants);
            var identity = $"{torrentId:N}/{source}";
            var component = Fit(name, budget, identity, false);
            var candidate = localParent.Length == 0 ? component : localParent + "/" + component;

            for (var attempt = 0; NestedDirectoryTaken(plan, candidate, fs); attempt++)
            {
                if (attempt >= 100)
                {
                    throw new IOException("Unable to reserve a unique nested download directory.");
                }

                component = Fit(AddSuffix(name, torrentId, attempt, false), budget, identity + "-" + attempt, false);
                candidate = localParent.Length == 0 ? component : localParent + "/" + component;
            }

            plan.DirectoryPaths.Add(source, candidate);
        }
    }

    private static Boolean NestedDirectoryTaken(LocalPathPlan plan, String relative, IFileSystem fs)
    {
        if (plan.DirectoryPaths.Values.Any(p => PathComparer.Equals(p, relative)))
        {
            return true;
        }

        var candidate = Normalize(Join(plan.DownloadRoot, plan.Directory + "/" + relative));

        if (Exists(candidate, fs))
        {
            return true;
        }

        return plan.Files.Values.SelectMany(f => ReservedPaths(plan.DownloadRoot, f.RelativePath)).Any(p => Overlaps(candidate, p));
    }

    private static String Fit(String name, PathBudget budget, String identity, Boolean extension)
    {
        if (budget.Fits(name))
        {
            return name;
        }

        var ext = extension ? Path.GetExtension(name) : "";
        var suffix = "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity + name)))[..10].ToLowerInvariant();
        var prefixBudget = budget.Subtract(suffix + ext);
        var keep = 0;
        var bytes = 0;

        // Retain whole Unicode scalars, satisfying UTF-16 and UTF-8 limits together.
        foreach (var rune in name[..^ext.Length].EnumerateRunes())
        {
            if (keep + rune.Utf16SequenceLength > prefixBudget.Characters || bytes + rune.Utf8SequenceLength > prefixBudget.Bytes)
            {
                break;
            }

            keep += rune.Utf16SequenceLength;
            bytes += rune.Utf8SequenceLength;
        }

        if (keep < 1)
        {
            throw new PathTooLongException("The configured download roots leave no room for a safe filename and control files. Use a shorter root.");
        }

        return name[..keep].TrimEnd(' ', '.') + suffix + ext;
    }

    private static String AddSuffix(String name, Guid id, Int32 attempt, Boolean extension)
    {
        var ext = extension ? Path.GetExtension(name) : "";
        var stem = extension ? name[..^ext.Length] : name;

        return stem + "~" + id.ToString("N")[..12] + (attempt == 0 ? "" : "-" + attempt) + ext;
    }

    private static String CleanComponent(String value)
    {
        ValidateComponent(value);
        var result = String.Concat(value.Where(c => c >= ' ' && !"<>:\"|?*".Contains(c))).TrimEnd(' ', '.');

        if (String.IsNullOrWhiteSpace(result))
        {
            throw new IOException("A local path component is empty after removing invalid characters.");
        }

        var stem = result.Split('.')[0];

        if (Regex.IsMatch(stem, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            result = "_" + result;
        }

        return result;
    }

    private static void ValidateComponent(String component)
    {
        if (String.IsNullOrWhiteSpace(component) || component is "." or ".." || component.IndexOfAny(['/', '\\', '\0']) >= 0 || component.Contains(':'))
        {
            throw new IOException("Unsafe local path component in provider metadata.");
        }
    }

    private static void ValidateRelative(String path)
    {
        if (String.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.StartsWith('\\'))
        {
            throw new IOException("Expected a relative local path.");
        }

        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            ValidateComponent(part);

            if (part.EndsWith(' ') || part.EndsWith('.'))
            {
                throw new IOException("Noncanonical Windows path component.");
            }
        }
    }

    private static void ValidatePlan(LocalPathPlan plan)
    {
        if (plan.Version is not (1 or 2) || plan.Files == null || plan.DirectoryPaths == null)
        {
            throw new InvalidOperationException("Unsupported local path plan version.");
        }

        if (plan.Version == 1)
        {
            foreach (var root in new[]
            {
                plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
            })
            {
                ValidateRoot(root);
            }
        }

        if (plan.Version >= 2)
        {
            foreach (var root in new[]
            {
                plan.DownloadRoot, plan.MappedRoot, plan.Aria2Root
            })
            {
                ValidateNewRoot(root);
            }

            if (plan.Directory == null && plan.DirectoryPaths.Count > 0)
            {
                throw new IOException("A flat download cannot own nested directories.");
            }

            var parents = new HashSet<String>(PathComparer);

            foreach (var (source, local) in plan.DirectoryPaths)
            {
                ValidateRelative(source);
                ValidateRelative(local);

                if (!parents.Add(local))
                {
                    throw new IOException("Duplicate nested directory in local path plan.");
                }

                var sourceParent = RelativeParent(source);
                var expectedParent = sourceParent.Length == 0 ? "" : plan.DirectoryPaths.GetValueOrDefault(sourceParent);

                if (expectedParent == null || !String.Equals(RelativeParent(local), expectedParent, StringComparison.Ordinal))
                {
                    throw new IOException("Nested directory escapes its saved parent.");
                }

                if (local.Split('/').Any(p => !GetComponentBudget(plan).Fits(p)) ||
                    !GetRelativeBudget(plan).Subtract("/").Fits(plan.Directory + "/" + local))
                {
                    throw new PathTooLongException("Saved nested directory exceeds the supported path budget.");
                }
            }
        }

        if (plan.Directory != null)
        {
            ValidateComponent(plan.Directory);

            if (plan.Version >= 2 && !GetComponentBudget(plan).Fits(plan.Directory))
            {
                throw new PathTooLongException("Saved torrent directory exceeds the supported component budget.");
            }
        }

        if (plan.Directory == null && plan.Files.Count != 1)
        {
            throw new IOException("Flat download plans must own exactly one file.");
        }

        var names = new HashSet<String>(PathComparer);

        foreach (var file in plan.Files.Values)
        {
            ValidateRelative(file.RelativePath);

            if (!names.Add(file.RelativePath.Replace('\\', '/')))
            {
                throw new IOException("Duplicate file ownership in local path plan.");
            }

            if (plan.Directory == null && RelativeParent(file.RelativePath).Length != 0)
            {
                throw new IOException("A flat download must be a direct child of the category folder.");
            }

            if (plan.Directory != null && !file.RelativePath.Replace('\\', '/').StartsWith(plan.Directory + "/", StringComparison.Ordinal))
            {
                throw new IOException("Download path escapes its assigned directory.");
            }

            if (!GetRelativeBudget(plan).Fits(file.RelativePath) || file.RelativePath.Split('/', '\\').Any(p => !GetComponentBudget(plan).Fits(p)) ||
                plan.Version >= 2 && !GetComponentBudget(plan).Fits(LastComponent(file.RelativePath) + OwnerSuffix))
            {
                throw new PathTooLongException("Saved download path exceeds the supported path budget.");
            }
        }
    }

    private static Boolean IsWindowsRoot(String path) => WindowsDrive.IsMatch(path) || path.StartsWith(@"\\") || path.StartsWith("//");

    private static void ValidateRoot(String root)
    {
        // Unix roots are valid on a Windows host too, e.g. an aria2 path inside a Linux container. The settings validator accepts them.
        if (String.IsNullOrWhiteSpace(root) || (!IsWindowsRoot(root) && !root.StartsWith('/') && !Path.IsPathFullyQualified(root)) || root.Contains('\0'))
        {
            throw new IOException("Download roots must be absolute paths.");
        }

        var parts = root.Replace('\\', '/').Split('/');

        if (parts.Any(p => p is "." or ".."))
        {
            throw new IOException("Download roots must not contain traversal components.");
        }

        if (IsWindowsRoot(root) && parts.Any(p => p.EndsWith(' ') || p.EndsWith('.')))
        {
            throw new IOException("Windows roots must not contain trailing-space or trailing-dot components.");
        }
    }

    private static String AddCategory(String root, String? category)
    {
        ValidateNewRoot(root);

        if (String.IsNullOrWhiteSpace(category))
        {
            return root.TrimEnd('\\', '/') + (root.Length == 3 && WindowsDrive.IsMatch(root) ? "\\" : root == "/" ? "/" : "");
        }

        ValidateRelative(category);

        return Join(root, category);
    }

    private static void ValidateNewRoot(String root)
    {
        try
        {
            DownloadPathSettingsValidator.ValidateRoot(root, "Download root");
        }
        catch (System.ComponentModel.DataAnnotations.ValidationException ex)
        {
            throw new IOException(ex.Message, ex);
        }

        if (!IsWindowsRoot(root) && (Encoding.UTF8.GetByteCount(root) > PosixPathLimit ||
                                     root.Split('/', '\\').Any(part => Encoding.UTF8.GetByteCount(part) > 255)))
        {
            throw new PathTooLongException("A POSIX download root exceeds the supported UTF-8 byte budget. Use a shorter root.");
        }
    }

    private static String Join(String root, String relative)
    {
        var separator = IsWindowsRoot(root) ? '\\' : '/';

        return root.TrimEnd('\\', '/') + separator + relative.Replace('\\', separator).Replace('/', separator);
    }

    private static String Normalize(String path) => path.Replace('\\', '/').TrimEnd('/');
    private static String LastComponent(String path) => path.Replace('\\', '/').Split('/').Last();

    private static String RelativeParent(String path)
    {
        path = path.Replace('\\', '/');
        var last = path.LastIndexOf('/');

        return last < 0 ? "" : path[..last];
    }

    private static void AssertNoReparsePoints(String root, String path, IFileSystem fs)
    {
        var normalizedRoot = Normalize(root);
        var normalizedPath = Normalize(path);

        if (!normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Path escapes the download root.");
        }

        var relative = normalizedPath[(normalizedRoot.Length + 1)..];
        var current = root;
        AssertNotReparsePoint(current, fs);

        foreach (var part in relative.Split('/'))
        {
            current = Join(current, part);
            AssertNotReparsePoint(current, fs);
        }
    }

    private static void AssertNotReparsePoint(String path, IFileSystem fs)
    {
        try
        {
            // GetAttributes also catches dangling links that File.Exists would miss.
            if ((fs.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Refusing to access a symbolic link or junction in a managed download path.");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
