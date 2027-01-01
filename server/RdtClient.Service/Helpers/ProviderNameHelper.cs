using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services;

namespace RdtClient.Service.Helpers;

/// <summary>
///     Decides whether the name reported by the debrid provider replaces the torrent's current name.
/// </summary>
public static class ProviderNameHelper
{
    /// <summary>
    ///     Applies the provider's name to the torrent, unless "Keep original torrent name" is enabled
    ///     and the torrent already has a name from when it was added.
    /// </summary>
    public static void Apply(Torrent torrent, String? providerName)
    {
        Apply(torrent, providerName, Settings.Get.Provider.KeepOriginalTorrentName);
    }

    public static void Apply(Torrent torrent, String? providerName, Boolean keepOriginalName)
    {
        if (String.IsNullOrWhiteSpace(providerName))
        {
            return;
        }

        if (ShouldKeepOriginalName(torrent, keepOriginalName))
        {
            return;
        }

        torrent.RdName = providerName;
    }

    public static Boolean ShouldKeepOriginalName(Torrent torrent, Boolean keepOriginalName)
    {
        return keepOriginalName
               && torrent.Type == DownloadType.Torrent
               && !String.IsNullOrWhiteSpace(torrent.RdName);
    }
}
