using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;

namespace RdtClient.Service.Test.Regression;

public sealed class TorrentDataProviderFailoverTest : IDisposable
{
    private readonly SqliteConnection _connection;

    public TorrentDataProviderFailoverTest()
    {
        _connection = new("DataSource=:memory:");
        _connection.Open();

        using var dataContext = CreateContext();
        dataContext.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    private DataContext CreateContext()
    {
        return new(new DbContextOptionsBuilder<DataContext>().UseSqlite(_connection).Options);
    }

    private async Task<Torrent> AddTorrent()
    {
        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            Type = DownloadType.Torrent,
            ClientKind = Provider.RealDebrid,
            RdId = "rd-1",
            RdStatus = TorrentStatus.Downloading,
            RdProgress = 10
        };

        await using var dataContext = CreateContext();
        dataContext.Torrents.Add(torrent);
        await dataContext.SaveChangesAsync();

        return torrent;
    }

    [Fact]
    public async Task UpdateRdData_AfterMoveToProvider_DoesNotOverwriteTheMove()
    {
        var torrent = await AddTorrent();

        // The provider updater read this copy before the runner moved the torrent.
        Torrent staleCopy;

        await using (var dataContext = CreateContext())
        {
            staleCopy = (await new TorrentData(dataContext).GetById(torrent.TorrentId))!;
        }

        await using (var dataContext = CreateContext())
        {
            await new TorrentData(dataContext).MoveToProvider(torrent.TorrentId, Provider.TorBox, null);
        }

        staleCopy.RdProgress = 20;
        staleCopy.RdAdded = DateTimeOffset.UtcNow;

        await using (var dataContext = CreateContext())
        {
            await new TorrentData(dataContext).UpdateRdData(staleCopy);
        }

        await using (var dataContext = CreateContext())
        {
            var result = (await new TorrentData(dataContext).GetById(torrent.TorrentId))!;

            Assert.Equal(Provider.TorBox, result.ClientKind);
            Assert.Equal(TorrentStatus.Queued, result.RdStatus);
            Assert.Null(result.RdId);
            Assert.Null(result.RdAdded);
            Assert.Null(result.RdProgress);
        }
    }

    [Fact]
    public async Task UpdateRdData_SameRdId_SavesTheProviderData()
    {
        var torrent = await AddTorrent();

        torrent.RdProgress = 55;
        torrent.RdStatus = TorrentStatus.Finished;

        await using (var dataContext = CreateContext())
        {
            await new TorrentData(dataContext).UpdateRdData(torrent);
        }

        await using (var dataContext = CreateContext())
        {
            var result = (await new TorrentData(dataContext).GetById(torrent.TorrentId))!;

            Assert.Equal(55, result.RdProgress);
            Assert.Equal(TorrentStatus.Finished, result.RdStatus);
        }
    }
}
