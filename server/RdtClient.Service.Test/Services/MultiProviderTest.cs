using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Wrappers;
using TorrentsService = RdtClient.Service.Services.Torrents;

namespace RdtClient.Service.Test.Services;

internal sealed class MultiProviderTorrents(ITorrentData torrentData, ISettings settings, IReadOnlyDictionary<Provider, Mock<IDebridClient>> clients)
    : TorrentsService(new Mock<ILogger<TorrentsService>>().Object,
                      torrentData,
                      new Mock<IDownloads>().Object,
                      new Mock<IProcessFactory>().Object,
                      new MockFileSystem(),
                      new Mock<IEnricher>().Object,
                      null!,
                      null!,
                      null!,
                      null!,
                      null!,
                      null!,
                      settings,
                      new TorrentRunnerState())
{
    protected override IDebridClient DebridClientFor(Provider provider)
    {
        return clients[provider].Object;
    }
}

public class MultiProviderTest
{
    private readonly Dictionary<Provider, Mock<IDebridClient>> _clients = new();
    private readonly TestSettings _settings = new();
    private readonly Mock<ITorrentData> _torrentData = new();

    public MultiProviderTest()
    {
        foreach (var provider in Enum.GetValues<Provider>())
        {
            var client = new Mock<IDebridClient>();
            client.Setup(m => m.SupportsCacheCheck).Returns(false);
            client.Setup(m => m.GetDownloads()).ReturnsAsync([]);
            client.Setup(m => m.UpdateData(It.IsAny<Torrent>(), It.IsAny<DebridClientTorrent?>())).ReturnsAsync((Torrent t, DebridClientTorrent? _) => t);
            _clients[provider] = client;
        }

        // RealDebrid primary, then TorBox, then AllDebrid.
        _settings.Current.Provider.Provider = Provider.RealDebrid;
        _settings.Current.Provider.ApiKey = "rd-key";
        _settings.Current.Provider.Additional.AllDebrid.ApiKey = "ad-key";
        _settings.Current.Provider.Additional.AllDebrid.Priority = 2;
        _settings.Current.Provider.Additional.TorBox.ApiKey = "tb-key";
        _settings.Current.Provider.Additional.TorBox.Priority = 1;
        _settings.Current.Provider.Failover.CacheCheckTimeout = 60;
        _settings.Current.Provider.Failover.StallTimeout = 30;
    }

    private MultiProviderTorrents CreateTorrents()
    {
        return new(_torrentData.Object, _settings, _clients);
    }

    private static Torrent OnProvider(Provider provider, TorrentStatus status, ProviderFailoverState? state = null, Int32 addedSecondsAgo = 120)
    {
        var added = DateTimeOffset.UtcNow.AddSeconds(-addedSecondsAgo);

        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = "dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c",
            Type = DownloadType.Torrent,
            ClientKind = provider,
            ProviderFailover = state?.Serialize(),
            ProviderAdded = added,
            RdProgressChanged = added,
            RdId = "1",
            RdStatus = status,
            Downloads = []
        };
    }

    [Fact]
    public void GetEnabledProviders_WithAdditionalProviders_ReturnsPrimaryFirstThenByPriority()
    {
        _settings.Current.Provider.Additional.Premiumize.ApiKey = "pm-key"; // no priority: disabled
        _settings.Current.Provider.Additional.DebridLink.Priority = 3; // no key: disabled
        _settings.Current.Provider.Additional.RealDebrid.Priority = 5; // the primary, listed once

        var result = _settings.Current.Provider.GetEnabledProviders();

        Assert.Equal([Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid], result);
    }

    [Fact]
    public void GetEnabledProviders_WithoutPrimaryKey_SkipsPrimary()
    {
        _settings.Current.Provider.ApiKey = "";

        var result = _settings.Current.Provider.GetEnabledProviders();

        Assert.Equal([Provider.TorBox, Provider.AllDebrid], result);
    }

    [Fact]
    public void GetApiKey_ForEachProvider_ReturnsItsOwnKey()
    {
        Assert.Equal("rd-key", _settings.Current.Provider.GetApiKey(Provider.RealDebrid));
        Assert.Equal("tb-key", _settings.Current.Provider.GetApiKey(Provider.TorBox));
        Assert.Equal("ad-key", _settings.Current.Provider.GetApiKey(Provider.AllDebrid));
        Assert.Equal("", _settings.Current.Provider.GetApiKey(Provider.Premiumize));
    }

    [Fact]
    public void Next_WhenNothingCached_ReturnsFirstProviderThatDidNotFail()
    {
        var state = new ProviderFailoverState
        {
            NotCached = [Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid],
            Failed = [Provider.RealDebrid]
        };

        Assert.Equal(Provider.TorBox, state.Next([Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid]));
    }

    [Fact]
    public void Next_WhenEveryProviderFailed_ReturnsNull()
    {
        var state = new ProviderFailoverState
        {
            Failed = [Provider.RealDebrid, Provider.TorBox]
        };

        Assert.Null(state.Next([Provider.RealDebrid, Provider.TorBox]));
    }

    [Fact]
    public void Parse_WhenSerialized_RoundTrips()
    {
        var state = new ProviderFailoverState
        {
            Pinned = true,
            NotCached = [Provider.TorBox],
            Failed = [Provider.HIGHWAY]
        };

        var result = ProviderFailoverState.Parse(state.Serialize());

        Assert.True(result.Pinned);
        Assert.Equal([Provider.TorBox], result.NotCached);
        Assert.Equal([Provider.HIGHWAY], result.Failed);
    }

    [Fact]
    public async Task CheckProviderFailover_NotFinishedAfterCacheTimeout_MovesToNextProvider()
    {
        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.True(moved);
        _clients[Provider.RealDebrid].Verify(m => m.Delete(torrent), Times.Once);
        _torrentData.Verify(m => m.MoveToProvider(torrent.TorrentId,
                                                  Provider.TorBox,
                                                  It.Is<String>(s => ProviderFailoverState.Parse(s).NotCached.SequenceEqual(new[] { Provider.RealDebrid }))),
                            Times.Once);
    }

    [Fact]
    public async Task CheckProviderFailover_WithinCacheTimeout_DoesNotMove()
    {
        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading, addedSecondsAgo: 10);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
        _torrentData.Verify(m => m.MoveToProvider(It.IsAny<Guid>(), It.IsAny<Provider>(), It.IsAny<String?>()), Times.Never);
    }

    [Fact]
    public async Task CheckProviderFailover_Finished_DoesNotMove()
    {
        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Finished);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task CheckProviderFailover_NotCachedOnLastProvider_ReturnsToHighestPriorityProvider()
    {
        var state = new ProviderFailoverState
        {
            NotCached = [Provider.RealDebrid, Provider.TorBox]
        };

        var torrent = OnProvider(Provider.AllDebrid, TorrentStatus.Downloading, state);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.True(moved);
        _torrentData.Verify(m => m.MoveToProvider(torrent.TorrentId, Provider.RealDebrid, It.IsAny<String?>()), Times.Once);
    }

    [Fact]
    public async Task CheckProviderFailover_DownloadingAfterCacheSearch_KeepsDownloading()
    {
        var state = new ProviderFailoverState
        {
            NotCached = [Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid]
        };

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading, state, 300);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
        _clients[Provider.RealDebrid].Verify(m => m.Delete(It.IsAny<Torrent>()), Times.Never);
    }

    [Fact]
    public async Task CheckProviderFailover_StalledAfterCacheSearch_MovesToNextProvider()
    {
        var state = new ProviderFailoverState
        {
            NotCached = [Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid]
        };

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading, state, 31 * 60);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.True(moved);
        _torrentData.Verify(m => m.MoveToProvider(torrent.TorrentId,
                                                  Provider.TorBox,
                                                  It.Is<String>(s => ProviderFailoverState.Parse(s).Failed.Contains(Provider.RealDebrid))),
                            Times.Once);
    }

    [Fact]
    public async Task CheckProviderFailover_ProgressRecently_IsNotStalled()
    {
        var state = new ProviderFailoverState
        {
            NotCached = [Provider.RealDebrid, Provider.TorBox, Provider.AllDebrid]
        };

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading, state, 31 * 60);
        torrent.RdProgressChanged = DateTimeOffset.UtcNow.AddMinutes(-1);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task CheckProviderFailover_ProviderError_MovesToNextProvider()
    {
        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Error, addedSecondsAgo: 5);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.True(moved);
        _torrentData.Verify(m => m.MoveToProvider(torrent.TorrentId, Provider.TorBox, It.IsAny<String?>()), Times.Once);
    }

    [Fact]
    public async Task CheckProviderFailover_ErrorOnEveryProvider_DoesNotMove()
    {
        var state = new ProviderFailoverState
        {
            Failed = [Provider.TorBox, Provider.AllDebrid]
        };

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Error, state);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
        _torrentData.Verify(m => m.MoveToProvider(It.IsAny<Guid>(), It.IsAny<Provider>(), It.IsAny<String?>()), Times.Never);
    }

    [Fact]
    public async Task CheckProviderFailover_Pinned_DoesNotMove()
    {
        var torrent = OnProvider(Provider.RealDebrid,
                                 TorrentStatus.Error,
                                 new()
                                 {
                                     Pinned = true
                                 });

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task CheckProviderFailover_SingleProvider_DoesNotMove()
    {
        _settings.Current.Provider.Additional.TorBox.Priority = 0;
        _settings.Current.Provider.Additional.AllDebrid.Priority = 0;

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task CheckProviderFailover_NotCachedDisabled_DoesNotMove()
    {
        _settings.Current.Provider.Failover.NotCached = false;

        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task CheckProviderFailover_Nzb_IsNotMovedForCache()
    {
        var torrent = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);
        torrent.Type = DownloadType.Nzb;

        var moved = await CreateTorrents().CheckProviderFailover(torrent);

        Assert.False(moved);
    }

    [Fact]
    public async Task DequeueFromDebridQueue_NewTorrent_AddsToPrimaryProvider()
    {
        var torrent = Queued();
        _clients[Provider.RealDebrid].Setup(m => m.AddTorrentMagnet("magnet:?xt=urn:btih:abc")).ReturnsAsync("rd-1");

        await CreateTorrents().DequeueFromDebridQueue(torrent);

        _torrentData.Verify(m => m.UpdateRdId(torrent, "rd-1"), Times.Once);
        _torrentData.Verify(m => m.UpdateProviderAdded(torrent.TorrentId, Provider.RealDebrid, It.IsAny<String?>(), It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Fact]
    public async Task DequeueFromDebridQueue_ProviderReportsNotCached_SkipsToNextProvider()
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        _settings.Current.Provider.ApiKey = "tb-key";
        _settings.Current.Provider.Additional.RealDebrid.ApiKey = "rd-key";
        _settings.Current.Provider.Additional.RealDebrid.Priority = 1;

        _clients[Provider.TorBox].Setup(m => m.SupportsCacheCheck).Returns(true);
        _clients[Provider.TorBox].Setup(m => m.GetAvailableFiles(It.IsAny<String>())).ReturnsAsync([]);
        _clients[Provider.RealDebrid].Setup(m => m.AddTorrentMagnet(It.IsAny<String>())).ReturnsAsync("rd-1");

        var torrent = Queued();

        await CreateTorrents().DequeueFromDebridQueue(torrent);

        _clients[Provider.TorBox].Verify(m => m.AddTorrentMagnet(It.IsAny<String>()), Times.Never);
        _torrentData.Verify(m => m.UpdateProviderAdded(torrent.TorrentId,
                                                       Provider.RealDebrid,
                                                       It.Is<String>(s => ProviderFailoverState.Parse(s).NotCached.SequenceEqual(new[] { Provider.TorBox })),
                                                       It.IsAny<DateTimeOffset>()),
                            Times.Once);
    }

    [Fact]
    public async Task DequeueFromDebridQueue_ProviderReportsCached_AddsThere()
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        _settings.Current.Provider.ApiKey = "tb-key";
        _settings.Current.Provider.Additional.RealDebrid.ApiKey = "rd-key";
        _settings.Current.Provider.Additional.RealDebrid.Priority = 1;

        _clients[Provider.TorBox].Setup(m => m.SupportsCacheCheck).Returns(true);
        _clients[Provider.TorBox].Setup(m => m.GetAvailableFiles(It.IsAny<String>())).ReturnsAsync([new() { Filename = "a.mkv", Filesize = 1 }]);
        _clients[Provider.TorBox].Setup(m => m.AddTorrentMagnet(It.IsAny<String>())).ReturnsAsync("tb-1");

        var torrent = Queued();

        await CreateTorrents().DequeueFromDebridQueue(torrent);

        _clients[Provider.RealDebrid].Verify(m => m.AddTorrentMagnet(It.IsAny<String>()), Times.Never);
        _torrentData.Verify(m => m.UpdateProviderAdded(torrent.TorrentId, Provider.TorBox, It.IsAny<String?>(), It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Fact]
    public async Task DequeueFromDebridQueue_MovedTorrent_AddsToItsProvider()
    {
        var torrent = Queued();
        torrent.ClientKind = Provider.AllDebrid;
        _clients[Provider.AllDebrid].Setup(m => m.AddTorrentMagnet(It.IsAny<String>())).ReturnsAsync("ad-1");

        await CreateTorrents().DequeueFromDebridQueue(torrent);

        _clients[Provider.RealDebrid].Verify(m => m.AddTorrentMagnet(It.IsAny<String>()), Times.Never);
        _torrentData.Verify(m => m.UpdateProviderAdded(torrent.TorrentId, Provider.AllDebrid, It.IsAny<String?>(), It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Fact]
    public async Task FailoverAfterAddError_WithAnotherProvider_MovesToIt()
    {
        var torrent = Queued();
        _clients[Provider.RealDebrid].Setup(m => m.AddTorrentMagnet(It.IsAny<String>())).ThrowsAsync(new("Infringing file"));

        var torrents = CreateTorrents();

        await Assert.ThrowsAnyAsync<Exception>(() => torrents.DequeueFromDebridQueue(torrent));

        var moved = await torrents.FailoverAfterAddError(torrent, "Infringing file");

        Assert.True(moved);
        _torrentData.Verify(m => m.MoveToProvider(torrent.TorrentId, Provider.TorBox, It.IsAny<String?>()), Times.Once);
    }

    [Fact]
    public async Task UpdateRdData_SameIdOnTwoProviders_UpdatesEachTorrentFromItsOwnProvider()
    {
        var onRealDebrid = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);
        var onTorBox = OnProvider(Provider.TorBox, TorrentStatus.Downloading);
        var legacy = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);
        legacy.ClientKind = null;
        legacy.RdId = "2";

        var rdTorrent = new DebridClientTorrent { Id = "1", Filename = "rd" };
        var rdLegacy = new DebridClientTorrent { Id = "2", Filename = "rd legacy" };
        var tbTorrent = new DebridClientTorrent { Id = "1", Filename = "tb" };

        _torrentData.Setup(m => m.Get()).ReturnsAsync([onRealDebrid, onTorBox, legacy]);
        _clients[Provider.RealDebrid].Setup(m => m.GetDownloads()).ReturnsAsync([rdTorrent, rdLegacy]);
        _clients[Provider.TorBox].Setup(m => m.GetDownloads()).ReturnsAsync([tbTorrent]);

        await CreateTorrents().UpdateRdData();

        _clients[Provider.RealDebrid].Verify(m => m.UpdateData(onRealDebrid, rdTorrent), Times.Once);
        _clients[Provider.RealDebrid].Verify(m => m.UpdateData(legacy, rdLegacy), Times.Once);
        _clients[Provider.TorBox].Verify(m => m.UpdateData(onTorBox, tbTorrent), Times.Once);
        _clients[Provider.TorBox].Verify(m => m.UpdateData(onRealDebrid, It.IsAny<DebridClientTorrent?>()), Times.Never);
    }

    [Fact]
    public async Task UpdateRdData_OneProviderFails_OthersStillUpdateAndNothingIsDeleted()
    {
        _settings.Current.Provider.AutoDelete = true;

        var onRealDebrid = OnProvider(Provider.RealDebrid, TorrentStatus.Downloading);
        var onTorBox = OnProvider(Provider.TorBox, TorrentStatus.Downloading);
        var tbTorrent = new DebridClientTorrent { Id = "1", Filename = "tb" };

        _torrentData.Setup(m => m.Get()).ReturnsAsync([onRealDebrid, onTorBox]);
        _clients[Provider.RealDebrid].Setup(m => m.GetDownloads()).ThrowsAsync(new("Service unavailable"));
        _clients[Provider.TorBox].Setup(m => m.GetDownloads()).ReturnsAsync([tbTorrent]);

        await CreateTorrents().UpdateRdData();

        _clients[Provider.TorBox].Verify(m => m.UpdateData(onTorBox, tbTorrent), Times.Once);
        _torrentData.Verify(m => m.Delete(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task UpdateRdData_DisabledProviderWithTorrents_IsStillUpdated()
    {
        _settings.Current.Provider.Additional.AllDebrid.Priority = 0;

        var onAllDebrid = OnProvider(Provider.AllDebrid, TorrentStatus.Downloading);
        var adTorrent = new DebridClientTorrent { Id = "1", Filename = "ad" };

        _torrentData.Setup(m => m.Get()).ReturnsAsync([onAllDebrid]);
        _clients[Provider.AllDebrid].Setup(m => m.GetDownloads()).ReturnsAsync([adTorrent]);

        await CreateTorrents().UpdateRdData();

        _clients[Provider.AllDebrid].Verify(m => m.UpdateData(onAllDebrid, adTorrent), Times.Once);
    }

    private static Torrent Queued()
    {
        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = "dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c",
            Type = DownloadType.Torrent,
            RdStatus = TorrentStatus.Queued,
            Downloads = [],
            Payload = new()
            {
                Content = "magnet:?xt=urn:btih:abc"
            }
        };
    }
}
