using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;

namespace RdtClient.Service.Test.Data;

public sealed class DdlDataTest : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DataContext _dataContext;

    public DdlDataTest()
    {
        _connection = new("DataSource=:memory:");
        _connection.Open();

        _dataContext = new(new DbContextOptionsBuilder<DataContext>().UseSqlite(_connection).Options);
        _dataContext.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _dataContext.Dispose();
        _connection.Dispose();
    }

    private async Task<Torrent> AddTorrent(DownloadType type)
    {
        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            Type = type,
            TorrentRetryAttempts = 2
        };

        _dataContext.Torrents.Add(torrent);
        await _dataContext.SaveChangesAsync();

        return torrent;
    }

    private async Task<Torrent> Reload(Guid torrentId)
    {
        return await _dataContext.Torrents.AsNoTracking().FirstAsync(m => m.TorrentId == torrentId);
    }

    [Fact]
    public async Task UpdateComplete_DoesNotScheduleARetryForAFailedDirectDownload()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);

        await new TorrentData(_dataContext).UpdateComplete(torrent.TorrentId, "part2 failed", DateTimeOffset.UtcNow, true);

        var saved = await Reload(torrent.TorrentId);
        Assert.Null(saved.Retry);
        Assert.Equal(0, saved.RetryCount);
        Assert.Equal("part2 failed", saved.Error);
    }

    [Fact]
    public async Task UpdateComplete_StillRetriesOtherDownloadTypes()
    {
        var torrent = await AddTorrent(DownloadType.Nzb);

        await new TorrentData(_dataContext).UpdateComplete(torrent.TorrentId, "failed", DateTimeOffset.UtcNow, true);

        var saved = await Reload(torrent.TorrentId);
        Assert.NotNull(saved.Retry);
        Assert.Equal(1, saved.RetryCount);
    }

    [Fact]
    public async Task Reset_TorBoxTransferRetry_ReusesJobButNotCdnUrl()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/link" });
        var download = await _dataContext.Downloads.SingleAsync();
        await data.QueueWebDownloadCheck(download.DownloadId, 42, DateTimeOffset.UtcNow);
        await data.UpdateUnrestrictedLink(download.DownloadId, "https://cdn.example.com/expired");

        await data.Reset(download.DownloadId);

        var saved = await data.GetById(download.DownloadId);
        Assert.Null(saved!.Link);
        Assert.Equal(42, saved.TorBoxWebDownloadId);
    }

    [Fact]
    public async Task SwitchToNextMirror_RequeuesOnEachMirrorThenGivesUp()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var downloadData = new DownloadData(_dataContext);

        Assert.Equal(DownloadAddResult.Added,
                     await downloadData.TryAddForTorrent(torrent.TorrentId,
                                                         new()
                                                         {
                                                             FileName = null,
                                                             RestrictedLink = "https://rapidgator.net/file/a/x.part2.rar.html",
                                                             Mirrors = "https://nitroflare.com/view/B/x.part2.rar\nhttps://ddownload.com/c/x.part2.rar"
                                                         }));

        var download = await _dataContext.Downloads.AsNoTracking().FirstAsync(m => m.TorrentId == torrent.TorrentId);

        var nextCheck = DateTimeOffset.UtcNow.AddSeconds(15);
        await downloadData.QueueWebDownloadCheck(download.DownloadId, 123, nextCheck);
        var pending = await downloadData.GetById(download.DownloadId);
        Assert.Equal(123, pending!.TorBoxWebDownloadId);
        Assert.Equal(nextCheck, pending.DownloadQueued);

        await downloadData.UpdateFileName(download.DownloadId, "x.part2.rar");
        await downloadData.UpdateError(download.DownloadId, "LINK_HOST_NOT_SUPPORTED");
        await downloadData.UpdateLastError(download.DownloadId, "rapidgator: LINK_HOST_NOT_SUPPORTED");
        await downloadData.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);

        Assert.Equal("https://nitroflare.com/view/B/x.part2.rar", await downloadData.SwitchToNextMirror(download.DownloadId));

        var saved = await _dataContext.Downloads.AsNoTracking().FirstAsync(m => m.DownloadId == download.DownloadId);
        Assert.Equal("https://nitroflare.com/view/B/x.part2.rar", saved.Path);
        Assert.Equal("https://ddownload.com/c/x.part2.rar", saved.Mirrors);
        Assert.Null(saved.Error);

        // The requeued download keeps the reason it left the previous host, for the UI.
        Assert.Equal("rapidgator: LINK_HOST_NOT_SUPPORTED", saved.LastError);
        Assert.Null(saved.Completed);
        Assert.Null(saved.Link);
        Assert.Null(saved.FileName);
        Assert.Null(saved.TorBoxWebDownloadId);

        Assert.Equal("https://ddownload.com/c/x.part2.rar", await downloadData.SwitchToNextMirror(download.DownloadId));
        Assert.Null(await downloadData.SwitchToNextMirror(download.DownloadId));
    }

    [Fact]
    public async Task UpdateSize_DirectDownload_TotalsTheKnownSizesAndFollowsCorrections()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/a", Mirrors = "https://mirror.example.com/a" });
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/b" });
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/c" });
        var downloads = (await data.GetForTorrent(torrent.TorrentId)).OrderBy(m => m.Path, StringComparer.Ordinal).ToList();

        await data.UpdateSize(downloads[0].DownloadId, 100);
        Assert.Equal(100, (await Reload(torrent.TorrentId)).RdSize);

        await data.UpdateSize(downloads[1].DownloadId, 200);
        Assert.Equal(300, (await Reload(torrent.TorrentId)).RdSize);

        await data.UpdateSize(downloads[1].DownloadId, 250);
        Assert.Equal(350, (await Reload(torrent.TorrentId)).RdSize);

        await data.Reset(downloads[0].DownloadId);
        Assert.Equal(100, (await data.GetById(downloads[0].DownloadId))!.Size);

        // Another source may be another packaging.
        await data.SwitchToNextMirror(downloads[0].DownloadId);
        Assert.Null((await data.GetById(downloads[0].DownloadId))!.Size);
        Assert.Equal(250, (await Reload(torrent.TorrentId)).RdSize);

        await data.ExpandLink(downloads[1].DownloadId, [new() { FileName = null, RestrictedLink = "https://example.com/d" }]);
        Assert.Null((await data.GetById(downloads[1].DownloadId))!.Size);
        Assert.Null((await Reload(torrent.TorrentId)).RdSize);

        await data.UpdateSize(downloads[2].DownloadId, 300);
        await data.DeleteForTorrent(torrent.TorrentId);
        Assert.Null((await Reload(torrent.TorrentId)).RdSize);
    }

    [Fact]
    public async Task UpdateSize_OtherDownloadTypes_LeaveTheProviderSize()
    {
        var torrent = await AddTorrent(DownloadType.Torrent);
        torrent.RdSize = 5000;
        await _dataContext.SaveChangesAsync();
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/a" });
        var download = await _dataContext.Downloads.SingleAsync();

        await data.UpdateSize(download.DownloadId, 100);
        await data.DeleteForTorrent(torrent.TorrentId);

        Assert.Equal(5000, (await Reload(torrent.TorrentId)).RdSize);
    }

    [Fact]
    public async Task ExpandLink_ReplacesTheRowAndAddsTheOtherLinks()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/taken" });
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/protected" });
        var download = await _dataContext.Downloads.SingleAsync(m => m.Path == "https://example.com/protected");
        await data.UpdateFileName(download.DownloadId, "old");
        await data.UpdateRemoteId(download.DownloadId, "remote");
        await data.UpdateRetryCount(download.DownloadId, 2);
        await data.UpdateLastError(download.DownloadId, "failed");

        await data.ExpandLink(download.DownloadId,
                              [
                                  new() { FileName = null, RestrictedLink = "https://example.com/taken" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/a", Mirrors = "https://mirror.example.com/a" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/b" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/b" }
                              ]);

        var saved = (await data.GetForTorrent(torrent.TorrentId)).OrderBy(m => m.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(["https://example.com/a", "https://example.com/b", "https://example.com/taken"], saved.Select(m => m.Path));
        Assert.Equal(download.DownloadId, saved[0].DownloadId);
        Assert.Equal("https://mirror.example.com/a", saved[0].Mirrors);
        Assert.Null(saved[0].FileName);
        Assert.Null(saved[0].RemoteId);
        Assert.Null(saved[0].LastError);
        Assert.Equal(0, saved[0].RetryCount);
        Assert.NotNull(saved[1].DownloadQueued);
    }

    [Fact]
    public async Task ExpandLink_OnlyKnownLinks_RemovesTheRow()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/taken" });
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/protected" });
        var download = await _dataContext.Downloads.SingleAsync(m => m.Path == "https://example.com/protected");

        await data.ExpandLink(download.DownloadId, [new() { FileName = null, RestrictedLink = "https://example.com/taken" }]);

        Assert.Equal("https://example.com/taken", Assert.Single(await data.GetForTorrent(torrent.TorrentId)).Path);
    }

    [Fact]
    public async Task ExpandLink_SkipsLinksAndMirrorsOtherDownloadsAlreadyHave()
    {
        var torrent = await AddTorrent(DownloadType.Ddl);
        var data = new DownloadData(_dataContext);
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/a", Mirrors = "https://example.com/b" });
        await data.TryAddForTorrent(torrent.TorrentId, new() { FileName = null, RestrictedLink = "https://example.com/protected" });
        var download = await _dataContext.Downloads.SingleAsync(m => m.Path == "https://example.com/protected");

        await data.ExpandLink(download.DownloadId,
                              [
                                  new() { FileName = null, RestrictedLink = "https://example.com/b", Mirrors = "https://example.com/a" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/c", Mirrors = "https://example.com/a\nhttps://example.com/d" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/d", Mirrors = "https://example.com/c" },
                                  new() { FileName = null, RestrictedLink = "https://example.com/e", Mirrors = "https://example.com/b" }
                              ]);

        var saved = (await data.GetForTorrent(torrent.TorrentId)).OrderBy(m => m.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(["https://example.com/a", "https://example.com/c", "https://example.com/e"], saved.Select(m => m.Path));
        Assert.Equal("https://example.com/d", saved[1].Mirrors);
        Assert.Null(saved[2].Mirrors);
    }
}
