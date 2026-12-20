using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;

namespace RdtClient.Service.Helpers;

/// <summary>Correlates provider inventory entries without treating a basename or list position as a file ID.</summary>
public static class ProviderFileIdentity
{
    public static String NormalizePath(String path)
    {
        path = path.Replace('\\', '/');

        // Providers may prefix the torrent-internal root with a single separator.
        return path.StartsWith('/') && !path.StartsWith("//") ? path[1..] : path;
    }

    public static Boolean PathEquals(String first, String second) =>
        String.Equals(NormalizePath(first), NormalizePath(second), StringComparison.Ordinal);

    public static String? ResolvePath(Torrent torrent, Download download)
    {
        if (!String.IsNullOrWhiteSpace(download.ProviderPath))
        {
            return NormalizePath(download.ProviderPath);
        }

        var linkMatches = torrent.Files.Where(file => !String.IsNullOrWhiteSpace(file.DownloadLink) &&
                                                      String.Equals(file.DownloadLink, download.Path, StringComparison.Ordinal))
                                 .ToList();

        if (linkMatches.Count > 0)
        {
            return SinglePath(linkMatches);
        }

        return ResolvePathByFileName(torrent, download.FileName ?? DownloadHelper.GetFileName(download));
    }

    public static String? ResolvePathByFileName(Torrent torrent, String? fileName)
    {
        if (String.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        // Exact case matters: Video.mkv and video.mkv can be separate provider entries.
        var exactMatches = torrent.Files.Where(file => String.Equals(BaseName(file.Path), fileName, StringComparison.Ordinal)).ToList();

        if (exactMatches.Count > 0)
        {
            return SinglePath(exactMatches);
        }

        return SinglePath(torrent.Files.Where(file => String.Equals(BaseName(file.Path), fileName, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private static String BaseName(String path) => path.Replace('\\', '/').Split('/').Last();

    private static String? SinglePath(IList<DebridClientFile> matches) => matches.Count == 1 ? NormalizePath(matches[0].Path) : null;
}
