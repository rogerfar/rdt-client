using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Newtonsoft.Json;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using TorBoxNET;
using DownloadClient = RdtClient.Data.Enums.DownloadClient;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class TorBoxDebridClientTest
{
    private readonly Mock<IRateLimitCoordinator> _coordinatorMock;
    private readonly Mock<IDownloadableFileFilter> _fileFilterMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<ILogger<TorBoxDebridClient>> _loggerMock;
    private readonly TestSettings _settings;

    public TorBoxDebridClientTest()
    {
        _loggerMock = new();
        _httpClientFactoryMock = new();
        _fileFilterMock = new();
        _coordinatorMock = new();
        _settings = new();

        var httpClient = new HttpClient();
        _httpClientFactoryMock.Setup(m => m.CreateClient(It.IsAny<String>())).Returns(httpClient);

        _settings.Current.Provider.ApiKey = "test-api-key";
        _settings.Current.Provider.Timeout = 100;
    }

    [Fact]
    public async Task GetDownloads_ReturnsTorrentsAndNzbsWithCorrectType()
    {
        // Arrange
        var torrents = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 12345,
                Hash = "hash1",
                Name = "torrent1",
                Size = 1000,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };

        var nzbs = new List<UsenetInfoResult>
        {
            new()
            {
                Hash = "hash2",
                Name = "nzb1",
                Size = 2000,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(torrents);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(nzbs);
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        // Act
        var result = await clientMock.Object.GetDownloads();

        // Assert
        Assert.Equal(2, result.Count);

        var torrentResult = result.FirstOrDefault(r => r.Id == "12345");
        Assert.NotNull(torrentResult);
        Assert.Equal(DownloadType.Torrent, torrentResult.Type);

        var nzbResult = result.FirstOrDefault(r => r.Id == "hash2");
        Assert.NotNull(nzbResult);
        Assert.Equal(DownloadType.Nzb, nzbResult.Type);
    }

    [Fact]
    public async Task GetDownloads_UsesRootFolderAsName_WhenTorBoxNamesPackAfterOneOfItsFiles()
    {
        // Act
        var result = await MapTorrent("Show - S02E03 - Title.mkv",
                                      "Show Season 2 S02/Featurettes/Extra.mkv",
                                      "Show Season 2 S02/Show - S02E01 - Title.mkv",
                                      "Show Season 2 S02/Show - S02E03 - Title.mkv");

        // Assert
        Assert.Equal("Show Season 2 S02", result.Filename);
        Assert.Equal("Show Season 2 S02", result.OriginalFilename);
        Assert.Equal(["Featurettes/Extra.mkv", "Show - S02E01 - Title.mkv", "Show - S02E03 - Title.mkv"], result.Files!.Select(m => m.Path));
    }

    [Theory]
    [InlineData("Show S02", "[Group] Show S02/Show - S02E01.mkv", "[Group] Show S02/Show - S02E02.mkv")]
    [InlineData("Show S02.mkv", "[Group] Show S02/Show - S02E01.mkv", "[Group] Show S02/Show - S02E02.mkv")]
    [InlineData("Movie.mkv", "Movie/Movie.mkv")]
    [InlineData("Movie.mkv", "Movie.mkv", "Movie.nfo")]
    [InlineData("Show S02")]
    public async Task GetDownloads_KeepsTorBoxName(String name, params String[] files)
    {
        // Act
        var result = await MapTorrent(name, files);

        // Assert
        Assert.Equal(name, result.Filename);
        Assert.Equal(name, result.OriginalFilename);
    }

    private async Task<DebridClientTorrent> MapTorrent(String name, params String[] files)
    {
        var torrents = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 12345,
                Hash = "hash1",
                Name = name,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Files = files.Select((file, index) => new TorrentInfoResultFile
                             {
                                 Id = index,
                                 Name = file
                             })
                             .ToList()
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(torrents);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        return Assert.Single(await clientMock.Object.GetDownloads());
    }

    [Fact]
    public async Task GetAvailableFiles_ReturnsTorrentFiles_WhenTorrentFound()
    {
        // Arrange
        var hash = "test-hash";

        var availability = new Response<List<AvailableTorrent?>>
        {
            Data = new()
            {
                new()
                {
                    Files = new()
                    {
                        new()
                        {
                            Name = "file1.mkv",
                            Size = 100
                        },
                        new()
                        {
                            Name = "file2.txt",
                            Size = 10
                        }
                    }
                }
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<Response<List<AvailableTorrent?>>>>("GetTorrentAvailability", hash).ReturnsAsync(availability);

        // Act
        var result = await clientMock.Object.GetAvailableFiles(hash);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal("file1.mkv", result[0].Filename);
        Assert.Equal(100, result[0].Filesize);
        Assert.Equal("file2.txt", result[1].Filename);
        Assert.Equal(10, result[1].Filesize);
    }

    [Fact]
    public async Task GetAvailableFiles_ReturnsUsenetFiles_WhenTorrentNotFoundButUsenetFound()
    {
        // Arrange
        var hash = "test-hash";

        var torrentAvailability = new Response<List<AvailableTorrent?>>
        {
            Data = new()
        };

        var usenetAvailability = new Response<List<AvailableUsenet?>>
        {
            Data = new()
            {
                new()
                {
                    Files = new()
                    {
                        new()
                        {
                            Name = "file1.nzb",
                            Size = 200
                        }
                    }
                }
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<Response<List<AvailableTorrent?>>>>("GetTorrentAvailability", hash).ReturnsAsync(torrentAvailability);
        clientMock.Protected().Setup<Task<Response<List<AvailableUsenet?>>>>("GetUsenetAvailability", hash).ReturnsAsync(usenetAvailability);

        // Act
        var result = await clientMock.Object.GetAvailableFiles(hash);

        // Assert
        Assert.Single(result);
        Assert.Equal("file1.nzb", result[0].Filename);
        Assert.Equal(200, result[0].Filesize);
    }

    [Fact]
    public async Task GetAvailableFiles_ReturnsEmptyList_WhenNeitherFound()
    {
        // Arrange
        var hash = "test-hash";

        var torrentAvailability = new Response<List<AvailableTorrent?>>
        {
            Data = new()
        };

        var usenetAvailability = new Response<List<AvailableUsenet?>>
        {
            Data = new()
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<Response<List<AvailableTorrent?>>>>("GetTorrentAvailability", hash).ReturnsAsync(torrentAvailability);
        clientMock.Protected().Setup<Task<Response<List<AvailableUsenet?>>>>("GetUsenetAvailability", hash).ReturnsAsync(usenetAvailability);

        // Act
        var result = await clientMock.Object.GetAvailableFiles(hash);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task Delete_CallsTorrentsControlById_WhenTypeIsTorrent()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "12345",
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        // Act
        await clientMock.Object.Delete(torrent);

        // Assert
        torrentsApiMock.Verify(m => m.ControlByIdAsync(12345, "delete", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_CallsUsenetControl_WhenTypeIsNzb()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "nzb-id",
            Type = DownloadType.Nzb
        };

        var usenetApiMock = new Mock<IUsenetApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        // Act
        await clientMock.Object.Delete(torrent);

        // Assert
        usenetApiMock.Verify(m => m.ControlAsync("nzb-id", "delete", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    private TorBoxDebridClient CreateWebClient(Mock<IWebDownloadsApi> web)
    {
        var api = new Mock<ITorBoxNetClient>();
        api.SetupGet(m => m.WebDownloads).Returns(web.Object);
        var client = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        client.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(api.Object);

        return client.Object;
    }

    [Fact]
    public async Task UnrestrictLink_WebDownloadPendingThenReady_SubmitsOnceAndReturnsProviderFileName()
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            Torrent = new() { Type = DownloadType.Ddl },
            Path = "https://example.com/opaque-id"
        };
        var downloads = new Mock<IDownloads>();
        downloads.Setup(m => m.GetById(download.DownloadId)).ReturnsAsync(download);
        downloads.Setup(m => m.QueueWebDownloadCheck(download.DownloadId, 42, It.IsAny<DateTimeOffset>()))
                 .Callback(() => download.TorBoxWebDownloadId = 42);

        var web = new Mock<IWebDownloadsApi>(MockBehavior.Strict);
        web.Setup(m => m.AddLinkAsync(download.Path, null, null, false, false, default))
           .ReturnsAsync(new Response<WebDownloadAddResult> { Data = new() { WebDownloadId = 42 } });
        web.SetupSequence(m => m.GetIdInfoAsync(42, true, 1000, default))
           .ReturnsAsync(new WebDownloadInfoResult { DownloadState = "downloading" })
           .ReturnsAsync(new WebDownloadInfoResult { DownloadPresent = true, Files = [new() { Id = 7, ShortName = "release.part2.rar" }] });
        web.Setup(m => m.RequestDownloadAsync(42, 7, false, null, false, false, default))
           .ReturnsAsync(new Response<String> { Data = "https://cdn.example.com/token" });

        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), null!, downloads.Object, null!, null!, null!, null!, null!, null!, null!,
                                    CreateWebClient(web), null!, _settings, new TorrentRunnerState());

        Assert.Null((await torrents.UnrestrictLink(download.DownloadId)).Link);
        Assert.Null((await torrents.UnrestrictLink(download.DownloadId)).Link);
        downloads.Verify(m => m.UpdateUnrestrictedLink(It.IsAny<Guid>(), It.IsAny<String>()), Times.Never);

        var ready = await torrents.UnrestrictLink(download.DownloadId);
        Assert.Equal("https://cdn.example.com/token", ready.Link);
        Assert.Equal("release.part2.rar", ready.FileName);
        downloads.Verify(m => m.UpdateUnrestrictedLink(download.DownloadId, "https://cdn.example.com/token"), Times.Once);
        web.Verify(m => m.AddLinkAsync(download.Path, null, null, false, false, default), Times.Once);
    }

    [Fact]
    public async Task GetWebDownloadLink_MultipleFiles_RequestsZip()
    {
        var web = new Mock<IWebDownloadsApi>(MockBehavior.Strict);
        web.Setup(m => m.GetIdInfoAsync(42, true, 1000, default))
           .ReturnsAsync(new WebDownloadInfoResult { Name = "release", Size = 3000, DownloadPresent = true, Files = [new() { Size = 1000 }, new() { Size = 2000 }] });
        web.Setup(m => m.RequestDownloadAsync(42, 0, true, null, false, false, default))
           .ReturnsAsync(new Response<String> { Data = "https://cdn.example.com/archive" });

        var ready = await CreateWebClient(web).GetWebDownloadLink(42);

        Assert.Equal("release.zip", ready?.FileName);
        Assert.Equal(3000, ready?.Size);
    }

    [Theory]
    [InlineData(1234, 1234L)]
    [InlineData(0, null)]
    public async Task GetWebDownloadLink_OneFile_ReturnsItsSizeWhenReported(Int64 reported, Int64? expected)
    {
        var web = new Mock<IWebDownloadsApi>(MockBehavior.Strict);
        web.Setup(m => m.GetIdInfoAsync(42, true, 1000, default))
           .ReturnsAsync(new WebDownloadInfoResult { Size = 9999, DownloadPresent = true, Files = [new() { Id = 7, Size = reported }] });
        web.Setup(m => m.RequestDownloadAsync(42, 7, false, null, false, false, default))
           .ReturnsAsync(new Response<String> { Data = "https://cdn.example.com/token" });

        var ready = await CreateWebClient(web).GetWebDownloadLink(42);

        Assert.Equal(expected, ready?.Size);
    }

    [Theory]
    [InlineData("failed (Mediafire Download)")]
    [InlineData("expired")]
    public async Task GetWebDownloadLink_TerminalState_ThrowsInsteadOfPolling(String state)
    {
        var web = new Mock<IWebDownloadsApi>(MockBehavior.Strict);
        web.Setup(m => m.GetIdInfoAsync(42, true, 1000, default)).ReturnsAsync(new WebDownloadInfoResult { DownloadState = state });

        await Assert.ThrowsAsync<WebDownloadFailedException>(() => CreateWebClient(web).GetWebDownloadLink(42));
    }

    [Theory]
    [InlineData("poll")]
    [InlineData("cdn")]
    [InlineData("failed")]
    public async Task Tick_WebDownloadError_DiscardsOnlyTerminalJobs(String error)
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        _settings.Current.DownloadClient.DownloadPath = Path.GetTempPath();
        await using var context = new DataContext(new DbContextOptionsBuilder<DataContext>().UseSqlite("DataSource=:memory:").Options);
        await context.Database.OpenConnectionAsync();
        await context.Database.EnsureCreatedAsync();
        var download = new Download
        {
            Path = "https://example.com/file",
            Mirrors = error == "failed" ? null : "https://mirror.example.com/file",
            TorBoxWebDownloadId = 42,
            DownloadQueued = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        context.Torrents.Add(new() { Hash = "hash", Type = DownloadType.Ddl, RdStatus = TorrentStatus.Finished, DownloadRetryAttempts = 3, Downloads = [download] });
        await context.SaveChangesAsync();

        var web = new Mock<IWebDownloadsApi>(MockBehavior.Strict);
        var poll = web.Setup(m => m.GetIdInfoAsync(42, true, 1000, default));
        if (error == "poll")
        {
            poll.ThrowsAsync(new TimeoutException());
        }
        else if (error == "cdn")
        {
            poll.ReturnsAsync(new WebDownloadInfoResult { DownloadPresent = true, Files = [new() { Id = 7 }] });
            web.Setup(m => m.RequestDownloadAsync(42, 7, false, null, false, false, default)).ThrowsAsync(new TimeoutException());
        }
        else
        {
            poll.ReturnsAsync(new WebDownloadInfoResult { DownloadState = "failed" });
            web.Setup(m => m.ControlByIdAsync(42, "delete", false, default)).ReturnsAsync(new Response { Success = true });
        }

        var state = new TorrentRunnerState();
        var downloads = new Downloads(new(context));
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), new TorrentData(context), downloads, null!, null!, null!, null!, null!, null!, null!,
                                    CreateWebClient(web), null!, _settings, state);
        var runner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(), torrents, downloads, new(null!, torrents, new PremiumizeProgressTracker()),
                                       _httpClientFactoryMock.Object, _coordinatorMock.Object, _settings, state);

        await runner.Tick();

        var saved = await context.Downloads.AsNoTracking().SingleAsync();
        Assert.Equal(1, saved.RetryCount);
        Assert.Equal("https://example.com/file", saved.Path);
        Assert.Equal(error == "failed" ? null : (Int32?)42, saved.TorBoxWebDownloadId);
        web.Verify(m => m.ControlByIdAsync(42, "delete", false, default), error == "failed" ? Times.Once() : Times.Never());
        web.VerifyAll();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Movie.2026.mkv")]
    public async Task Tick_UnnamedPastedLink_DownloadsIntoAFolderNamedAfterTheFile(String? knownFileName)
    {
        var downloadPath = Directory.CreateTempSubdirectory("rdtc-ddl-name").FullName;
        _settings.Current.Provider.Provider = Provider.TorBox;
        _settings.Current.DownloadClient.DownloadPath = downloadPath;
        await using var context = new DataContext(new DbContextOptionsBuilder<DataContext>().UseSqlite("DataSource=:memory:").Options);
        await context.Database.OpenConnectionAsync();
        await context.Database.EnsureCreatedAsync();
        var download = new Download
        {
            Path = "https://dl-protect.link/abc123",
            FileName = knownFileName,
            TorBoxWebDownloadId = 42,
            DownloadQueued = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        context.Torrents.Add(new()
        {
            Hash = "hash",
            Type = DownloadType.Ddl,
            IsFile = true,
            RdName = "dl-protect",
            RdStatus = TorrentStatus.Finished,
            Payload = new() { Content = Convert.ToBase64String("https://dl-protect.link/abc123"u8) },
            Downloads = [download]
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var web = new Mock<IWebDownloadsApi>();
        web.Setup(m => m.GetIdInfoAsync(42, true, 1000, default))
           .ReturnsAsync(new WebDownloadInfoResult { DownloadPresent = true, Files = [new() { Id = 7, ShortName = "Movie.2026.mkv", Size = 1234 }] });
        web.Setup(m => m.RequestDownloadAsync(42, 7, false, null, false, false, default))
           .ReturnsAsync(new Response<String> { Success = true, Data = "http://127.0.0.1:1/Movie.2026.mkv" });

        var state = new TorrentRunnerState();
        var downloads = new Downloads(new(context));
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), new TorrentData(context), downloads, null!, null!, null!, null!, null!, null!, null!,
                                    CreateWebClient(web), null!, _settings, state);
        var runner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(), torrents, downloads, new(null!, torrents, new PremiumizeProgressTracker()),
                                       _httpClientFactoryMock.Object, _coordinatorMock.Object, _settings, state);

        try
        {
            await runner.Tick();

            Assert.Equal("Movie.2026", (await context.Torrents.AsNoTracking().SingleAsync()).RdName);
            Assert.Equal(1234, (await context.Torrents.AsNoTracking().SingleAsync()).RdSize);
            Assert.Equal(1234, (await context.Downloads.AsNoTracking().SingleAsync()).Size);
            Assert.True(state.ActiveDownloadClients.ContainsKey(download.DownloadId));
            Assert.True(Directory.Exists(Path.Combine(downloadPath, "Movie.2026")));
            Assert.False(Directory.Exists(Path.Combine(downloadPath, "dl-protect")));
        }
        finally
        {
            foreach (var client in state.ActiveDownloadClients.Values)
            {
                await client.Cancel();
            }

            Directory.Delete(downloadPath, true);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Delete_DirectDownload_DeletesWebJobsOnlyWhenRequested(Boolean deleteData, Boolean deleteProvider)
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        var torrent = new Torrent { Type = DownloadType.Ddl, Downloads = [new() { TorBoxWebDownloadId = 42 }, new() { TorBoxWebDownloadId = 43 }, new()] };
        var data = new Mock<ITorrentData>();
        data.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);
        var web = new Mock<IWebDownloadsApi>();
        web.Setup(m => m.ControlByIdAsync(It.IsAny<Int32?>(), "delete", false, default)).ReturnsAsync(new Response { Success = true });
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), data.Object, Mock.Of<IDownloads>(), null!, null!, null!, null!, null!, null!, null!,
                                    CreateWebClient(web), null!, _settings, new TorrentRunnerState());

        await torrents.Delete(torrent.TorrentId, deleteData, deleteProvider, false);

        web.Verify(m => m.ControlByIdAsync(42, "delete", false, default), deleteProvider ? Times.Once() : Times.Never());
        web.Verify(m => m.ControlByIdAsync(43, "delete", false, default), deleteProvider ? Times.Once() : Times.Never());
        web.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("mirror")]
    [InlineData("host")]
    [InlineData("no mirror")]
    public async Task SwitchDdlSource_WebJob_DeletesOnlyReplacedJobs(String source)
    {
        _settings.Current.Provider.Provider = Provider.TorBox;
        var download = new Download { TorBoxWebDownloadId = 42 };
        var torrent = new Torrent { Type = DownloadType.Ddl, Downloads = [download], DdlFallbackLinks = "https://nitroflare.com/view/A/file.rar" };
        var data = new Mock<ITorrentData>();
        data.Setup(m => m.GetById(torrent.TorrentId)).ReturnsAsync(torrent);
        var downloads = new Mock<IDownloads>();
        downloads.Setup(m => m.SwitchToNextMirror(download.DownloadId)).ReturnsAsync(source == "mirror" ? torrent.DdlFallbackLinks : null);
        var web = new Mock<IWebDownloadsApi>();
        web.Setup(m => m.ControlByIdAsync(42, "delete", false, default)).ReturnsAsync(new Response { Success = true });
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), data.Object, downloads.Object, null!, null!, null!, null!, null!, null!, null!,
                                    CreateWebClient(web), null!, _settings, new TorrentRunnerState());

        if (source == "host")
        {
            Assert.Equal("nitroflare", await torrents.SwitchDdlHost(torrent.TorrentId));
        }
        else
        {
            await torrents.SwitchToNextMirror(download);
        }

        web.Verify(m => m.ControlByIdAsync(42, "delete", false, default), source == "no mirror" ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task AddWebDownload_RateLimit_SetsCooldown()
    {
        var web = new Mock<IWebDownloadsApi>();
        web.Setup(m => m.AddLinkAsync("https://example.com/file", null, null, false, false, default))
           .ThrowsAsync(new TorBoxException("RATE_LIMIT_EXCEEDED", "Try again later"));

        await Assert.ThrowsAsync<RateLimitException>(() => CreateWebClient(web).AddWebDownload("https://example.com/file"));
        _coordinatorMock.Verify(m => m.UpdateCooldown("api.torbox.app", TimeSpan.FromMinutes(2)), Times.Once);
    }

    [Fact]
    public async Task Unrestrict_CallsTorrentsRequestDownload_WhenTypeIsTorrent()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "torrent-id",
            Type = DownloadType.Torrent
        };

        var link = "https://torbox.app/d/123/456";

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.RequestDownloadAsync(123, 456, false, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new Response<String>
                       {
                           Data = "https://unrestricted-link"
                       });

        // Act
        var result = await clientMock.Object.Unrestrict(torrent, link);

        // Assert
        Assert.Equal("https://unrestricted-link", result);
        torrentsApiMock.Verify(m => m.RequestDownloadAsync(123, 456, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unrestrict_CallsUsenetRequestDownload_WhenTypeIsNzb()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "nzb-id",
            Type = DownloadType.Nzb
        };

        var link = "https://torbox.app/d/123/456";

        var usenetApiMock = new Mock<IUsenetApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.RequestDownloadAsync(123, 456, false, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(new Response<String>
                     {
                         Data = "https://unrestricted-link-nzb"
                     });

        // Act
        var result = await clientMock.Object.Unrestrict(torrent, link);

        // Assert
        Assert.Equal("https://unrestricted-link-nzb", result);
        usenetApiMock.Verify(m => m.RequestDownloadAsync(123, 456, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddNzbFile_CallsUsenetAddFileAsyncWithName()
    {
        // Arrange
        var bytes = new Byte[]
        {
            1, 2, 3
        };

        var name = "test-nzb";
        var usenetApiMock = new Mock<IUsenetApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.AddFileAsync(bytes, It.IsAny<Int32>(), name, It.IsAny<String?>(), It.IsAny<Boolean>(), It.IsAny<CancellationToken>()))
                     .ReturnsAsync(new Response<UsenetAddResult>
                     {
                         Data = new()
                         {
                             Hash = "new-hash"
                         }
                     });

        // Act
        var result = await clientMock.Object.AddNzbFile(bytes, name);

        // Assert
        Assert.Equal("new-hash", result);
        usenetApiMock.Verify(m => m.AddFileAsync(bytes, It.IsAny<Int32>(), name, It.IsAny<String?>(), It.IsAny<Boolean>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetDownloadInfos_GeneratesCorrectFakedlLinks_ForIndividualFiles()
    {
        // Arrange
        var files = new List<DebridClientFile>
        {
            new()
            {
                Id = 1,
                Path = "file1.mkv",
                Bytes = 1000
            },
            new()
            {
                Id = 2,
                Path = "file2.mkv",
                Bytes = 2000
            }
        };

        var torrent = new Torrent
        {
            Hash = "test-hash",
            RdId = "12345",
            RdFiles = JsonConvert.SerializeObject(files)
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        _fileFilterMock.Setup(m => m.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(true);

        _settings.Current.Provider.PreferZippedDownloads = false;

        // Act
        var result = await clientMock.Object.GetDownloadInfos(torrent);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal("https://torbox.app/fakedl/12345/1", result[0].RestrictedLink);
        Assert.Equal("https://torbox.app/fakedl/12345/2", result[1].RestrictedLink);
    }

    [Fact]
    public async Task GetDownloadInfos_GeneratesCorrectFakedlLink_ForZipDownload()
    {
        // Arrange
        var files = new List<DebridClientFile>
        {
            new()
            {
                Id = 1,
                Path = "file1.mkv",
                Bytes = 1000
            }
        };

        var torrent = new Torrent
        {
            Hash = "test-hash",
            RdId = "12345",
            RdName = "TestTorrent",
            RdFiles = JsonConvert.SerializeObject(files),
            DownloadClient = DownloadClient.Aria2c
        };

        _settings.Current.Provider.PreferZippedDownloads = true;

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        _fileFilterMock.Setup(m => m.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(true);

        // Act
        var result = await clientMock.Object.GetDownloadInfos(torrent);

        // Assert
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal("https://torbox.app/fakedl/12345/zip", result[0].RestrictedLink);
        Assert.Equal("TestTorrent.zip", result[0].FileName);
    }

    [Fact]
    public async Task Unrestrict_ParsesFakedlLinksCorrectly_ForIndividualFiles()
    {
        // Arrange
        var torrent = new Torrent
        {
            Type = DownloadType.Torrent
        };

        var link = "https://torbox.app/fakedl/12345/6789";

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.RequestDownloadAsync(12345, 6789, false, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new Response<String>
                       {
                           Data = "https://real-download-link"
                       });

        // Act
        var result = await clientMock.Object.Unrestrict(torrent, link);

        // Assert
        Assert.Equal("https://real-download-link", result);
        torrentsApiMock.Verify(m => m.RequestDownloadAsync(12345, 6789, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unrestrict_ParsesFakedlLinksCorrectly_ForZipDownload()
    {
        // Arrange
        var torrent = new Torrent
        {
            Type = DownloadType.Torrent
        };

        var link = "https://torbox.app/fakedl/12345/zip";

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.RequestDownloadAsync(12345, 0, true, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new Response<String>
                       {
                           Data = "https://real-zip-download-link"
                       });

        // Act
        var result = await clientMock.Object.Unrestrict(torrent, link);

        // Assert
        Assert.Equal("https://real-zip-download-link", result);
        torrentsApiMock.Verify(m => m.RequestDownloadAsync(12345, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetDownloadInfos_GeneratesCorrectFakedlLinks_ForUsenet()
    {
        // Arrange
        var files = new List<DebridClientFile>
        {
            new()
            {
                Id = 1,
                Path = "file1.nzb",
                Bytes = 1000
            }
        };

        var torrent = new Torrent
        {
            Type = DownloadType.Nzb,
            RdId = "nzb-hash",
            RdFiles = JsonConvert.SerializeObject(files)
        };

        var usenetApiMock = new Mock<IUsenetApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.GetCurrentAsync(true, 1000, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(new List<UsenetInfoResult>
                     {
                         new()
                         {
                             Hash = "nzb-hash",
                             Id = 98765
                         }
                     });

        _fileFilterMock.Setup(m => m.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(true);

        _settings.Current.Provider.PreferZippedDownloads = false;

        // Act
        var result = await clientMock.Object.GetDownloadInfos(torrent);

        // Assert
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal("https://torbox.app/fakedl/98765/1", result[0].RestrictedLink);
    }

    [Fact]
    public async Task Unrestrict_ParsesFakedlLinksCorrectly_ForUsenet()
    {
        // Arrange
        var torrent = new Torrent
        {
            Type = DownloadType.Nzb
        };

        var link = "https://torbox.app/fakedl/98765/4321";

        var usenetApiMock = new Mock<IUsenetApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.RequestDownloadAsync(98765, 4321, false, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(new Response<String>
                     {
                         Data = "https://real-usenet-link"
                     });

        // Act
        var result = await clientMock.Object.Unrestrict(torrent, link);

        // Assert
        Assert.Equal("https://real-usenet-link", result);
        usenetApiMock.Verify(m => m.RequestDownloadAsync(98765, 4321, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddTorrentMagnet_ThrowsRateLimitException_OnActiveLimit()
    {
        // Arrange
        var magnetLink = "magnet:?xt=urn:btih:test";
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        torrentsApiMock.Setup(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new TorBoxException("active_limit", "Active limit reached"));

        // Act & Assert
        await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddTorrentMagnet(magnetLink));
        torrentsApiMock.Verify(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()), Times.Once);
        torrentsApiMock.Verify(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddTorrentMagnet_ThrowsRateLimitException_OnSlowDown()
    {
        // Arrange
        var magnetLink = "magnet:?xt=urn:btih:test";
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        torrentsApiMock.Setup(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new("slow_down"));

        // Act & Assert
        await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddTorrentMagnet(magnetLink));
    }

    [Fact]
    public async Task AddTorrentMagnet_ThrowsRateLimitException_OnRateLimitException()
    {
        // Arrange
        var magnetLink = "magnet:?xt=urn:btih:test";
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        torrentsApiMock.Setup(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new RateLimitException("TorBox rate limit exceeded", TimeSpan.FromMinutes(60)));

        // Act & Assert
        var ex = await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddTorrentMagnet(magnetLink));
        Assert.Equal(TimeSpan.FromMinutes(60), ex.RetryAfter);
    }

    [Fact]
    public async Task AddTorrentMagnet_ThrowsRateLimitException_OnWrappedRateLimitException()
    {
        // Arrange
        var magnetLink = "magnet:?xt=urn:btih:test";
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        torrentsApiMock.Setup(m => m.AddMagnetAsync(magnetLink, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new("Wrapped", new RateLimitException("TorBox rate limit exceeded", TimeSpan.FromMinutes(60))));

        // Act & Assert
        var ex = await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddTorrentMagnet(magnetLink));
        Assert.Equal(TimeSpan.FromMinutes(60), ex.RetryAfter);
    }

    [Fact]
    public async Task AddTorrentFile_ThrowsRateLimitException_OnActiveLimit()
    {
        // Arrange
        var bytes = new Byte[]
        {
            1, 2, 3
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        torrentsApiMock.Setup(m => m.AddFileAsync(bytes, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new TorBoxException("active_limit", "Active limit reached"));

        // Act & Assert
        await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddTorrentFile(bytes));
        torrentsApiMock.Verify(m => m.AddFileAsync(bytes, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()), Times.Once);
        torrentsApiMock.Verify(m => m.AddFileAsync(bytes, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddNzb_ReturnsListedHash_WhenAddResponseHashDiffers(Boolean isLink)
    {
        // Arrange
        var usenetApiMock = new Mock<IUsenetApi>();
        var client = CreateClientWithAddedNzb(usenetApiMock, "listed-hash");

        // Act
        var result = isLink ? await client.AddNzbLink("https://example.com/test.nzb") : await client.AddNzbFile([1, 2, 3], "test.nzb");

        // Assert
        Assert.Equal("listed-hash", result);
    }

    [Fact]
    public async Task AddNzbFile_ReturnsAddResponseHash_WhenDownloadIsNotListed()
    {
        // Arrange
        var usenetApiMock = new Mock<IUsenetApi>();
        var client = CreateClientWithAddedNzb(usenetApiMock, null);

        // Act
        var result = await client.AddNzbFile([1, 2, 3], "test.nzb");

        // Assert
        Assert.Equal("response-hash", result);
        usenetApiMock.Verify(m => m.GetIdInfoAsync(123, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddNzbFile_ReturnsAddResponseHash_WhenLookupIsRateLimited()
    {
        // Arrange
        var usenetApiMock = new Mock<IUsenetApi>();
        var client = CreateClientWithAddedNzb(usenetApiMock, null);

        usenetApiMock.Setup(m => m.GetIdInfoAsync(123, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                     .ThrowsAsync(new TorBoxException("RATE_LIMIT", "Rate limit reached"));

        // Act
        var result = await client.AddNzbFile([1, 2, 3], "test.nzb");

        // Assert
        Assert.Equal("response-hash", result);
        _coordinatorMock.Verify(m => m.UpdateCooldown("api.torbox.app", It.IsAny<TimeSpan>()), Times.Once);

        usenetApiMock.Verify(m => m.AddFileAsync(It.IsAny<Byte[]>(), It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), It.IsAny<Boolean>(), It.IsAny<CancellationToken>()),
                             Times.Once);
    }

    private TorBoxDebridClient CreateClientWithAddedNzb(Mock<IUsenetApi> usenetApiMock, String? listedHash)
    {
        var response = new Response<UsenetAddResult>
        {
            Data = new()
            {
                Hash = "response-hash",
                UsenetDownloadId = 123
            }
        };

        usenetApiMock.Setup(m => m.AddFileAsync(It.IsAny<Byte[]>(), It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(response);

        usenetApiMock.Setup(m => m.AddLinkAsync(It.IsAny<String>(), It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(response);

        usenetApiMock.Setup(m => m.GetIdInfoAsync(123, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                     .ReturnsAsync(listedHash == null
                                       ? null
                                       : new UsenetInfoResult
                                       {
                                           Hash = listedHash
                                       });

        var torBoxClientMock = new Mock<ITorBoxNetClient>();
        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        return clientMock.Object;
    }

    [Fact]
    public async Task AddNzbLink_ThrowsRateLimitException_OnActiveLimit()
    {
        // Arrange
        var nzbLink = "https://example.com/test.nzb";
        var usenetApiMock = new Mock<IUsenetApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.AddLinkAsync(nzbLink, It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                     .ThrowsAsync(new TorBoxException("active_limit", "Active limit reached"));

        // Act & Assert
        await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddNzbLink(nzbLink));
        usenetApiMock.Verify(m => m.AddLinkAsync(nzbLink, It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()), Times.Once);
        usenetApiMock.Verify(m => m.AddLinkAsync(nzbLink, It.IsAny<Int32>(), It.IsAny<String?>(), It.IsAny<String?>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddNzbFile_ThrowsRateLimitException_OnActiveLimit()
    {
        // Arrange
        var bytes = new Byte[]
        {
            1, 2, 3
        };

        var name = "test.nzb";
        var usenetApiMock = new Mock<IUsenetApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Usenet).Returns(usenetApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        usenetApiMock.Setup(m => m.AddFileAsync(bytes, It.IsAny<Int32>(), name, It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                     .ThrowsAsync(new TorBoxException("active_limit", "Active limit reached"));

        // Act & Assert
        await Assert.ThrowsAsync<RateLimitException>(() => clientMock.Object.AddNzbFile(bytes, name));
        usenetApiMock.Verify(m => m.AddFileAsync(bytes, It.IsAny<Int32>(), name, It.IsAny<String?>(), false, It.IsAny<CancellationToken>()), Times.Once);
        usenetApiMock.Verify(m => m.AddFileAsync(bytes, It.IsAny<Int32>(), name, It.IsAny<String?>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateData_SetsErrorStatus_WhenTorBoxStatusStartsWithFailed()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "test-rd-id",
            RdStatus = TorrentStatus.Downloading
        };

        var torrentClientTorrent = new DebridClientTorrent
        {
            Status = "failed (Aborted, cannot be completed - https://sabnzbd.org/not-complete)",
            Filename = "test-file"
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);

        // Act
        var result = await clientMock.Object.UpdateData(torrent, torrentClientTorrent);

        // Assert
        Assert.Equal(TorrentStatus.Error, result.RdStatus);
    }

    [Fact]
    public async Task UpdateData_LogsWarning_WhenTorBoxStatusIsUnmapped()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "test-rd-id",
            RdStatus = TorrentStatus.Downloading,
            RdName = "test-torrent"
        };

        var torrentClientTorrent = new DebridClientTorrent
        {
            Status = "some-unknown-status",
            Filename = "test-torrent"
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);

        // Act
        await clientMock.Object.UpdateData(torrent, torrentClientTorrent);

        // Assert
        _loggerMock.Verify(x => x.Log(LogLevel.Information,
                                      It.IsAny<EventId>(),
                                      It.Is<It.IsAnyType>((v, t) => v != null && v.ToString()!.Contains("unmapped status") && v.ToString()!.Contains("some-unknown-status")),
                                      It.IsAny<Exception>(),
                                      It.Is<Func<It.IsAnyType, Exception?, String>>((v, t) => true)),
                           Times.Once);
    }

    [Fact]
    public async Task UpdateData_SetsProcessingStatus_WhenTorBoxStatusIsUnmappedAndTorrentWasQueued()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "test-rd-id",
            RdStatus = TorrentStatus.Queued,
            RdName = "test-torrent"
        };

        var torrentClientTorrent = new DebridClientTorrent
        {
            Status = "some-unknown-status",
            Filename = "test-torrent"
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);

        // Act
        var result = await clientMock.Object.UpdateData(torrent, torrentClientTorrent);

        // Assert
        Assert.Equal(TorrentStatus.Processing, result.RdStatus);
    }

    private const String QueuedHash = "dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c";
    private const String QueuedMagnet = $"magnet:?xt=urn:btih:{QueuedHash}";

    private Mock<TorBoxDebridClient> CreateAddTorrentClient(Mock<ITorrentsApi> torrentsApiMock)
    {
        var userApiMock = new Mock<IUserApi>();

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings)
        {
            CallBase = true
        };

        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        torBoxClientMock.Setup(m => m.User).Returns(userApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        userApiMock.Setup(m => m.GetAsync(true, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Response<User>
                   {
                       Data = new()
                       {
                           Settings = new()
                           {
                               SeedTorrents = 5
                           }
                       }
                   });

        return clientMock;
    }

    [Fact]
    public async Task AddTorrentMagnet_ReturnsHash_WhenTorBoxQueuesTorrent()
    {
        // Arrange
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = CreateAddTorrentClient(torrentsApiMock);

        torrentsApiMock.Setup(m => m.AddMagnetAsync(QueuedMagnet, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new Response<TorrentAddResult>
                       {
                           Data = new()
                           {
                               Hash = QueuedHash.ToUpperInvariant()
                           }
                       });

        // Act
        var result = await clientMock.Object.AddTorrentMagnet(QueuedMagnet);

        // Assert
        Assert.Equal(QueuedHash, result);
    }

    [Fact]
    public async Task AddTorrentMagnet_ReturnsTorrentId_WhenTorBoxStartsTorrent()
    {
        // Arrange
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = CreateAddTorrentClient(torrentsApiMock);

        torrentsApiMock.Setup(m => m.AddMagnetAsync(QueuedMagnet, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new Response<TorrentAddResult>
                       {
                           Data = new()
                           {
                               Hash = QueuedHash,
                               TorrentId = 12345
                           }
                       });

        // Act
        var result = await clientMock.Object.AddTorrentMagnet(QueuedMagnet);

        // Assert
        Assert.Equal("12345", result);
    }

    [Fact]
    public async Task AddTorrentMagnet_ReturnsHash_OnDiffIssue_WhenHashIsAlreadyQueued()
    {
        // Arrange
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = CreateAddTorrentClient(torrentsApiMock);

        torrentsApiMock.Setup(m => m.AddMagnetAsync(QueuedMagnet, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new TorBoxException("DIFF_ISSUE", "Download already queued."));

        // Act
        var result = await clientMock.Object.AddTorrentMagnet(QueuedMagnet);

        // Assert
        Assert.Equal(QueuedHash, result);
    }

    [Fact]
    public async Task AddTorrentFile_ReturnsInfoHash_OnDiffIssue_WhenHashIsAlreadyQueued()
    {
        // Arrange
        var info = Encoding.ASCII.GetBytes("d6:lengthi1e4:name1:a12:piece lengthi16384e6:pieces20:").Concat(new Byte[20]).Concat("e"u8.ToArray()).ToArray();
        var bytes = "d4:info"u8.ToArray().Concat(info).Concat("e"u8.ToArray()).ToArray();
        var expectedHash = Convert.ToHexString(SHA1.HashData(info)).ToLowerInvariant();

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = CreateAddTorrentClient(torrentsApiMock);

        torrentsApiMock.Setup(m => m.AddFileAsync(bytes, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new TorBoxException("DIFF_ISSUE", "Download already queued."));

        // Act
        var result = await clientMock.Object.AddTorrentFile(bytes);

        // Assert
        Assert.Equal(expectedHash, result);
    }

    [Fact]
    public async Task AddTorrentMagnet_Throws_OnOtherDiffIssue()
    {
        // Arrange
        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = CreateAddTorrentClient(torrentsApiMock);

        torrentsApiMock.Setup(m => m.AddMagnetAsync(QueuedMagnet, 5, It.IsAny<Boolean>(), It.IsAny<String?>(), false, It.IsAny<CancellationToken>()))
                       .ThrowsAsync(new TorBoxException("DIFF_ISSUE", "Something else went wrong."));

        // Act & Assert
        var ex = await Assert.ThrowsAsync<TorBoxException>(() => clientMock.Object.AddTorrentMagnet(QueuedMagnet));
        Assert.Equal("DIFF_ISSUE", ex.Error);
    }

    [Fact]
    public async Task GetDownloads_QueuedTorrentWithoutUpdatedAt_HasNoEndDate()
    {
        // Arrange: TorBox's queued list has created_at but no updated_at, so UpdatedAt is left unset. Converting the unset
        // value threw in time zones ahead of UTC, which failed the whole provider update.
        var queued = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 77,
                Hash = QueuedHash,
                Name = "queued",
                DownloadState = "queued",
                CreatedAt = DateTime.UtcNow
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(queued);
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        // Act
        var result = await clientMock.Object.GetDownloads();

        // Assert
        var torrent = Assert.Single(result);
        Assert.Null(torrent.Ended);
    }

    [Fact]
    public async Task GetDownloads_UsesHashAsId_ForQueuedTorrents()
    {
        // Arrange
        var queued = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 77,
                Hash = QueuedHash.ToUpperInvariant(),
                Name = "queued",
                DownloadState = "queued",
                CreatedAt = DateTime.UtcNow
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(queued);
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        // Act
        var result = await clientMock.Object.GetDownloads();

        // Assert
        var torrent = Assert.Single(result);
        Assert.Equal(QueuedHash, torrent.Id);
        Assert.Equal("queued", torrent.Status);
    }

    [Fact]
    public async Task Delete_DeletesQueuedDownload_WhenRdIdIsHashOfQueuedTorrent()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        clientMock.Protected()
                  .Setup<Task<Response>>("ControlQueued", 77, "delete")
                  .ReturnsAsync(new Response
                  {
                      Success = true
                  });

        torrentsApiMock.Setup(m => m.GetHashInfoAsync(QueuedHash, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new TorrentInfoResult
                       {
                           Id = 77,
                           Hash = QueuedHash,
                           DownloadState = "queued"
                       });

        // Act
        await clientMock.Object.Delete(torrent);

        // Assert
        clientMock.Protected().Verify<Task<Response>>("ControlQueued", Times.Once(), 77, "delete");
        torrentsApiMock.Verify(m => m.ControlByIdAsync(It.IsAny<Int32>(), It.IsAny<String>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_DeletesTorrent_WhenRdIdIsHashOfStartedTorrent()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.GetHashInfoAsync(QueuedHash, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new TorrentInfoResult
                       {
                           Id = 12345,
                           Hash = QueuedHash,
                           DownloadState = "downloading"
                       });

        // Act
        await clientMock.Object.Delete(torrent);

        // Assert
        torrentsApiMock.Verify(m => m.ControlByIdAsync(12345, "delete", It.IsAny<CancellationToken>()), Times.Once);
        clientMock.Protected().Verify<Task<Response>>("ControlQueued", Times.Never(), ItExpr.IsAny<Int32>(), ItExpr.IsAny<String>());
    }

    [Fact]
    public async Task UpdateData_SetsProcessingStatus_WhenRdIdIsHashOfQueuedTorrent()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            RdStatus = TorrentStatus.Queued,
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.GetHashInfoAsync(QueuedHash, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new TorrentInfoResult
                       {
                           Id = 77,
                           Hash = QueuedHash,
                           Name = "queued",
                           DownloadState = "queued",
                           CreatedAt = DateTime.UtcNow
                       });

        clientMock.Protected()
                  .Setup<Task<Response>>("ControlQueued", 77, "start")
                  .ReturnsAsync(new Response
                  {
                      Success = false,
                      Error = "DATABASE_ERROR",
                      Detail = "You have reached your active download limit of 3."
                  });

        // Act
        var result = await clientMock.Object.UpdateData(torrent, null);

        // Assert
        Assert.Equal(TorrentStatus.Processing, result.RdStatus);
        Assert.Equal("queued", result.RdStatusRaw);
        Assert.Equal(QueuedHash, result.RdId);
        clientMock.Protected().Verify<Task<Response>>("ControlQueued", Times.Once(), 77, "start");
    }

    [Fact]
    public async Task UpdateData_StartsQueuedTorrent_FromGetDownloads()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent
        };

        var queued = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 77,
                Hash = QueuedHash.ToUpperInvariant(),
                Name = "queued",
                DownloadState = "queued",
                CreatedAt = DateTime.UtcNow
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(queued);
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        clientMock.Protected()
                  .Setup<Task<Response>>("ControlQueued", 77, "start")
                  .ReturnsAsync(new Response
                  {
                      Success = true
                  });

        // Act
        var downloads = await clientMock.Object.GetDownloads();
        await clientMock.Object.UpdateData(torrent, downloads.Single());
        await clientMock.Object.UpdateData(torrent, downloads.Single());

        // Assert
        clientMock.Protected().Verify<Task<Response>>("ControlQueued", Times.Once(), 77, "start");
    }

    [Fact]
    public async Task UpdateData_DoesNotThrow_WhenStartingQueuedTorrentFails()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent
        };

        var queued = new List<TorrentInfoResult>
        {
            new()
            {
                Id = 77,
                Hash = QueuedHash,
                Name = "queued",
                DownloadState = "queued",
                CreatedAt = DateTime.UtcNow
            }
        };

        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(queued);
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        clientMock.Protected().Setup<Task<Response>>("ControlQueued", 77, "start").ThrowsAsync(new HttpRequestException("boom"));

        // Act
        var downloads = await clientMock.Object.GetDownloads();
        var result = await clientMock.Object.UpdateData(torrent, downloads.Single());

        // Assert
        Assert.Equal(TorrentStatus.Processing, result.RdStatus);
        Assert.Equal("queued", result.RdStatusRaw);
    }

    [Fact]
    public async Task UpdateData_KeepsHashTrackedTorrentProcessing_WhenTorBoxListsDoNotShowItYet()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = QueuedHash,
            RdStatus = TorrentStatus.Queued,
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.GetHashInfoAsync(QueuedHash, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync((TorrentInfoResult?)null);

        // Act
        var result = await clientMock.Object.UpdateData(torrent, null);

        // Assert
        Assert.Equal(TorrentStatus.Processing, result.RdStatus);
        Assert.Equal("queued", result.RdStatusRaw);
    }

    [Fact]
    public async Task UpdateData_MarksTorrentDeleted_WhenTorrentIdIsNotFound()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdId = "12345",
            RdStatus = TorrentStatus.Downloading,
            Type = DownloadType.Torrent
        };

        var torrentsApiMock = new Mock<ITorrentsApi>();
        var clientMock = new Mock<TorBoxDebridClient>(_loggerMock.Object, _httpClientFactoryMock.Object, _fileFilterMock.Object, _coordinatorMock.Object, _settings);
        var torBoxClientMock = new Mock<ITorBoxNetClient>();

        torBoxClientMock.Setup(m => m.Torrents).Returns(torrentsApiMock.Object);
        clientMock.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(torBoxClientMock.Object);

        torrentsApiMock.Setup(m => m.GetIdInfoAsync(12345, true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync((TorrentInfoResult?)null);

        // Act
        var result = await clientMock.Object.UpdateData(torrent, null);

        // Assert
        Assert.Equal(TorrentStatus.Downloading, result.RdStatus);
        Assert.Equal("deleted", result.RdStatusRaw);
    }
}
