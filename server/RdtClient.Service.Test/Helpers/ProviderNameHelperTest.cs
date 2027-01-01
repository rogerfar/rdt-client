using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class ProviderNameHelperTest
{
    private const String ReleaseTitle = "[Anime Time] The Apothecary Diaries - S03E10 [1080p][HEVC 10bit x265][AAC][Dual-Audio] [Multi Sub] [Weekly]";
    private const String ProviderName = "The Apothecary Diaries - S03E10 - The Western Capital.mkv";

    [Fact]
    public void Apply_WhenOptionDisabled_UsesProviderName()
    {
        var torrent = new Torrent { Type = DownloadType.Torrent, RdName = ReleaseTitle };

        ProviderNameHelper.Apply(torrent, ProviderName, false);

        Assert.Equal(ProviderName, torrent.RdName);
    }

    [Fact]
    public void Apply_WhenOptionEnabled_KeepsOriginalTorrentName()
    {
        var torrent = new Torrent { Type = DownloadType.Torrent, RdName = ReleaseTitle };

        ProviderNameHelper.Apply(torrent, ProviderName, true);

        Assert.Equal(ReleaseTitle, torrent.RdName);
    }

    [Fact]
    public void Apply_WhenOptionEnabledAndNoOriginalName_UsesProviderName()
    {
        var torrent = new Torrent { Type = DownloadType.Torrent, RdName = null };

        ProviderNameHelper.Apply(torrent, ProviderName, true);

        Assert.Equal(ProviderName, torrent.RdName);
    }

    [Fact]
    public void Apply_WhenOptionEnabledForNzb_UsesProviderName()
    {
        var torrent = new Torrent { Type = DownloadType.Nzb, RdName = "Unknown NZB" };

        ProviderNameHelper.Apply(torrent, ProviderName, true);

        Assert.Equal(ProviderName, torrent.RdName);
    }

    [Fact]
    public void Apply_WithEmptyProviderName_KeepsCurrentName()
    {
        var torrent = new Torrent { Type = DownloadType.Torrent, RdName = ReleaseTitle };

        ProviderNameHelper.Apply(torrent, "  ", false);

        Assert.Equal(ReleaseTitle, torrent.RdName);
    }
}
