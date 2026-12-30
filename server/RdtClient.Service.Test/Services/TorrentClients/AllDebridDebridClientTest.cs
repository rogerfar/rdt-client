using System.Net;
using System.Text;
using System.Web;
using AllDebridNET;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using File = AllDebridNET.File;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class AllDebridDebridClientTest
{
    private static readonly Magnet Magnet1HalfDownloaded = new()
    {
        Id = 1,
        Filename = "some-files",
        Hash = "hash-1",
        Status = "Downloading",
        StatusCode = 1,
        Downloaded = 50,
        Size = 100,
        Uploaded = 0,
        Seeders = 1,
        DownloadSpeed = 5,
        UploadSpeed = 0,
        UploadDate = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).Second,
        CompletionDate = 0
    };

    private static readonly Magnet Magnet1Finished = new()
    {
        Id = Magnet1HalfDownloaded.Id,
        Filename = Magnet1HalfDownloaded.Filename,
        Hash = Magnet1HalfDownloaded.Hash,
        Status = "Ready",
        StatusCode = 4,
        Size = Magnet1HalfDownloaded.Size,
        UploadDate = Magnet1HalfDownloaded.UploadDate,
        CompletionDate = new DateTimeOffset(2020, 1, 1, 1, 0, 0, TimeSpan.Zero).Second
    };

    private static readonly Magnet Magnet2QuarterDownloaded = new()
    {
        Id = 2,
        Filename = "some-other-files",
        Hash = "hash-2",
        Status = "Downloading",
        StatusCode = 1,
        Downloaded = 100,
        Size = 400,
        Uploaded = 0,
        Seeders = 1,
        DownloadSpeed = 5,
        UploadSpeed = 0,
        UploadDate = new DateTimeOffset(2020, 1, 1, 0, 5, 0, TimeSpan.Zero).Second,
        CompletionDate = 0
    };

    private static readonly Magnet Magnet2Finished = new()
    {
        Id = Magnet2QuarterDownloaded.Id,
        Filename = Magnet2QuarterDownloaded.Filename,
        Hash = Magnet2QuarterDownloaded.Hash,
        Status = "Ready",
        StatusCode = 4,
        Size = Magnet2QuarterDownloaded.Size,
        UploadDate = Magnet2QuarterDownloaded.UploadDate,
        CompletionDate = new DateTimeOffset(2020, 1, 1, 1, 5, 0, TimeSpan.Zero).Second
    };

    [Fact]
    public async Task GetTorrents_WhenFullSyncNoTorrents_ReturnsEmptyList()
    {
        // Arrange
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [],
                 Fullsync = true
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetTorrents_WhenPartialSyncNoTorrents_ReturnsEmptyList()
    {
        // Arrange
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [],
                 Fullsync = true
             })
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 2,
                 Magnets = [],
                 Fullsync = false
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetTorrents_WhenTorrentsFullSync_ReturnsOnlyTorrentsFromResponse()
    {
        // Arrange
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [Magnet1Finished],
                 Fullsync = true
             })
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 2,
                 Magnets = [Magnet2Finished],
                 Fullsync = true
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act

        // `GetDownloads` returns a reference to `_cache` if the `StatusLiveAsync` has `Fullsync = false`,
        // so when the second call `_cache.Add`s, it also affects `firstResult`.
        // `.ToList()` clones it so it won't be changed by the second call
        var firstResult = (await allDebridTorrentClient.GetDownloads()).ToList();
        var secondResult = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.Single(firstResult);
        Assert.Equal(Magnet1Finished.Id.ToString(), firstResult.First().Id);
        Assert.Single(secondResult);
        Assert.Equal(Magnet2Finished.Id.ToString(), secondResult.First().Id);
    }

    [Fact]
    public async Task GetTorrents_WhenPartialSyncResponseHasNewTorrent_ReturnsCachedAndNewTorrents()
    {
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [Magnet1Finished],
                 Fullsync = true
             })
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 2,
                 Magnets = [Magnet2Finished],
                 Fullsync = false
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act

        // `GetDownloads` returns a reference to `_cache` if the `StatusLiveAsync` has `Fullsync = false`,
        // so when the second call `_cache.Add`s, it also affects `firstResult`.
        // `.ToList()` clones it so it won't be changed by the second call
        var firstResult = (await allDebridTorrentClient.GetDownloads()).ToList();
        var secondResult = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.Single(firstResult);
        Assert.Equal(Magnet1Finished.Id.ToString(), firstResult[0].Id);
        Assert.Equal(2, secondResult.Count);
        Assert.Contains(secondResult, t => t.Id == Magnet1Finished.Id.ToString());
        Assert.Contains(secondResult, t => t.Id == Magnet2Finished.Id.ToString());
    }

    [Fact]
    public async Task GetTorrents_WhenPartialSyncResponseHasUpdate_ReturnsCachedAndUpdatedTorrents()
    {
        // Double check the fakes are as we expect
        Assert.Equal(Magnet1Finished.Id, Magnet1HalfDownloaded.Id);
        Assert.NotEqual(Magnet1Finished.Status, Magnet1HalfDownloaded.Status);

        // Arrange
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [Magnet1HalfDownloaded, Magnet2Finished],
                 Fullsync = true
             })
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 2,
                 Magnets = [Magnet1Finished],
                 Fullsync = false
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act

        // `GetDownloads` returns a reference to `_cache` if the `StatusLiveAsync` has `Fullsync = false`,
        // so when the second call `_cache.Add`s, it also affects `firstResult`.
        // `.ToList()` clones it so it won't be changed by the second call
        var firstResult = (await allDebridTorrentClient.GetDownloads()).ToList();
        var secondResult = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.Equal(2, firstResult.Count);
        Assert.Contains(firstResult, t => t.Id == Magnet1HalfDownloaded.Id.ToString() && t.Status == Magnet1HalfDownloaded.Status);
        Assert.Contains(firstResult, t => t.Id == Magnet2Finished.Id.ToString());
        Assert.Equal(2, secondResult.Count);
        Assert.Contains(secondResult, t => t.Id == Magnet1Finished.Id.ToString() && t.Status == Magnet1Finished.Status);
        Assert.Contains(secondResult, t => t.Id == Magnet2Finished.Id.ToString());
    }

    public static TheoryData<Magnet, Int64> DownloadingMagnetsWithProgress()
    {
        return new()
        {
            {
                Magnet1HalfDownloaded, 50
            },
            {
                Magnet2QuarterDownloaded, 25
            }
        };
    }

    [Theory]
    [MemberData(nameof(DownloadingMagnetsWithProgress))]
    public async Task Map_WhenTorrentDownloading_ComputesProgress(Magnet magnet, Int64 expectedProgress)
    {
        // Arrange
        var mocks = new Mocks();

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [magnet],
                 Fullsync = true
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act

        // We have to use `GetDownloads` since `Map` is private
        var result = await allDebridTorrentClient.GetDownloads();

        // Assert
        Assert.Equal(expectedProgress, result.First().Progress);
    }

    [Fact]
    public async Task Map_WhenTorrentHasFiles_MarksAllFilesAsSelected()
    {
        // Arrange
        var mocks = new Mocks();

        var magnet = new Magnet
        {
            Id = 3,
            Filename = "some-files",
            Hash = "hash-3",
            Status = "Ready",
            StatusCode = 4,
            Size = 303,
            Files =
            [
                new()
                {
                    FolderOrFileName = "file1.txt",
                    Size = 123,
                    DownloadLink = "https://fake.url/file1.txt"
                },
                new()
                {
                    FolderOrFileName = "folder",
                    SubNodes =
                    [
                        new()
                        {
                            FolderOrFileName = "file2.txt",
                            Size = 180,
                            DownloadLink = "https://fake.url/file2.txt"
                        }
                    ]
                }
            ]
        };

        mocks.AllDebridClientMock.Setup(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [magnet],
                 Fullsync = true
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act

        // We have to use `GetDownloads` since `Map` is private
        var result = await allDebridTorrentClient.GetDownloads();

        // Assert
        var files = Assert.Single(result).Files;
        Assert.NotNull(files);
        Assert.Equal(2, files.Count);
        Assert.All(files, file => Assert.True(file.Selected));
    }

    [Fact]
    public async Task UpdateData_WhenTorrentRdIdNull_ReturnsUnmodifiedTorrent()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = null,
            Hash = "hash",
            RdName = "rdName"
        };

        var serializedOriginal = JsonConvert.SerializeObject(torrent);
        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.UpdateData(torrent, null);

        // Assert
        Assert.Equal(serializedOriginal, JsonConvert.SerializeObject(result));
        mocks.AllDebridClientFactoryMock.Verify(f => f.GetClient(), Times.Never);
    }

    [Fact]
    public async Task UpdateData_WhenTorrentClientTorrentNotProvided_FetchesFromAPIAndUpdatesTorrentAccordingly()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = Magnet1Finished.Id.ToString(),
            Hash = Magnet1Finished.Hash!,
            RdName = null,
            RdSize = null,
            RdStatus = null
        };

        mocks.AllDebridClientMock.Setup(c => c.Magnet.StatusAsync(torrent.RdId, It.IsAny<CancellationToken>())).ReturnsAsync(Magnet1Finished);
        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.UpdateData(torrent, null);

        // Assert
        mocks.AllDebridClientMock.Verify(c => c.Magnet.StatusAsync(torrent.RdId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(Magnet1Finished.Filename, result.RdName);
        Assert.Equal(Magnet1Finished.Size, result.RdSize);
        Assert.Equal(Provider.AllDebrid, result.ClientKind);
        Assert.Equal(TorrentStatus.Finished, result.RdStatus);

        // It mutates the original object:
        Assert.Equal(torrent, result);
    }

    [Fact]
    public async Task UpdateData_WhenTorrentClientTorrentNotProvidedAndTorrentDeletedFromAD_UpdatesRdStatusRaw()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = "123456",
            Hash = "fake-hash-123456",
            RdStatus = null,
            RdStatusRaw = null
        };

        mocks.AllDebridClientMock.Setup(c => c.Magnet.StatusAsync(torrent.RdId, It.IsAny<CancellationToken>()))
             .ThrowsAsync(new AllDebridException("Magnet not found", "MAGNET_INVALID_ID"));

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.UpdateData(torrent, null);

        // Assert
        Assert.Equal("deleted", result.RdStatusRaw);
        Assert.Null(result.RdStatus);

        // It mutates the original object:
        Assert.Equal(torrent, result);
    }

    [Fact]
    public async Task UpdateData_WhenTorrentClientTorrentIsProvided_DoesNotFetchFromApiAndUpdatesTorrentAccordingly()
    {
        // Double check fakes are as we expect
        Assert.Equal(4, Magnet1Finished.StatusCode);

        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = Magnet1Finished.Id.ToString()
        };

        mocks.AllDebridClientMock.SetupSequence(c => c.Magnet.StatusLiveAsync(It.IsAny<Int64>(), It.IsAny<Int64>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new MagnetStatusLiveResponse
             {
                 Counter = 1,
                 Magnets = [Magnet2Finished],
                 Fullsync = true
             });

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);
        var torrentClientTorrent = (await allDebridTorrentClient.GetDownloads()).First();

        // Act
        var result = await allDebridTorrentClient.UpdateData(torrent, torrentClientTorrent);

        // Assert
        Assert.Equal(torrentClientTorrent.Filename, torrent.RdName);
        Assert.Equal(torrentClientTorrent.Bytes, result.RdSize);
        Assert.Equal(TorrentStatus.Finished, torrent.RdStatus);
        Assert.Equal(Provider.AllDebrid, torrent.ClientKind);

        // It mutates the original object:
        Assert.Equal(torrent, result);
    }

    [Fact]
    public async Task GetDownloadInfos_WhenTorrentRdIdNull_ReturnsNull()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = null
        };

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.GetDownloadInfos(torrent);

        // Assert
        Assert.Null(result);
        mocks.AllDebridClientFactoryMock.Verify(f => f.GetClient(), Times.Never);
    }

    [Fact]
    public async Task GetDownloadInfos_UsesFileFilter()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = "1"
        };

        List<File> files =
        [
            new()
            {
                FolderOrFileName = "file1.txt",
                Size = 123,
                DownloadLink = "https://fake.url/file1.txt"
            },

            new()
            {
                FolderOrFileName = "folder",
                SubNodes =
                [
                    new()
                    {
                        FolderOrFileName = "file2.txt",
                        Size = 180,
                        DownloadLink = "https://fake.url/file2.txt"
                    }
                ]
            }
        ];

        mocks.AllDebridClientMock.Setup(c => c.Magnet.FilesAsync(Int64.Parse(torrent.RdId), It.IsAny<CancellationToken>())).ReturnsAsync(files);
        mocks.FileFilterMock.Setup(f => f.IsDownloadable(torrent, "file1.txt", 123)).Returns(true);
        mocks.FileFilterMock.Setup(f => f.IsDownloadable(torrent, "folder/file2.txt", 180)).Returns(false);

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.GetDownloadInfos(torrent);

        // Assert
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Single(result, info => info.RestrictedLink == "https://fake.url/file1.txt");
    }

    [Fact]
    public async Task GetDownloadInfos_WhenAllFilesExcluded_ReturnsEmptyList()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            RdId = "1"
        };

        List<File> files =
        [
            new()
            {
                FolderOrFileName = "file-1.txt",
                Size = 100,
                DownloadLink = "https://fake.url/file-1.txt"
            },
            new()
            {
                FolderOrFileName = "file-2.txt",
                Size = 100,
                DownloadLink = "https://fake.url/file-2.txt"
            }
        ];

        mocks.AllDebridClientMock.Setup(c => c.Magnet.FilesAsync(Int64.Parse(torrent.RdId), It.IsAny<CancellationToken>())).ReturnsAsync(files);
        mocks.FileFilterMock.Setup(f => f.IsDownloadable(torrent, It.IsAny<String>(), It.IsAny<Int64>())).Returns(false);

        var allDebridTorrentClient = new AllDebridDebridClient(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);

        // Act
        var result = await allDebridTorrentClient.GetDownloadInfos(torrent);

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);

        mocks.FileFilterMock.Verify(f => f.IsDownloadable(torrent, "file-1.txt", 100));
        mocks.FileFilterMock.Verify(f => f.IsDownloadable(torrent, "file-2.txt", 100));
    }

    [Fact]
    public void GetSymlinkPath_WhenSameFileNameInSeveralFolders_UsesFileWithSameDownloadLink()
    {
        // Arrange
        var torrent = new Torrent
        {
            RdName = "Torrent Name",
            RdFiles = JsonConvert.SerializeObject(new List<DebridClientFile>
            {
                new()
                {
                    Path = "Disc 1/Subs/English.srt",
                    DownloadLink = "https://alldebrid.com/f/aaa"
                },
                new()
                {
                    Path = "Disc 2/Subs/English.srt",
                    DownloadLink = "https://alldebrid.com/f/bbb"
                }
            })
        };

        var download = new Download
        {
            Path = "https://alldebrid.com/f/bbb",
            Link = "https://cdn.alldebrid.com/xyz/English.srt",
            FileName = "English.srt"
        };

        // Act
        var symlinkPath = AllDebridDebridClient.GetSymlinkPath(torrent, download);
        var downloadPath = DownloadHelper.GetDownloadPath(torrent, download);

        // Assert
        Assert.Equal("Torrent Name/Disc 2/Subs/English.srt", symlinkPath!.Replace('\\', '/'));
        Assert.Equal(downloadPath!.Replace('\\', '/'), symlinkPath.Replace('\\', '/'));
    }

    private const String ProtectedLink = "https://dl-protect.link/abcd1234?fn=VGVzdA&rl=a2";
    private const String FirstLink = "https://redirect.alldebrid.com/r/first";
    private const String SecondLink = "https://redirect.alldebrid.com/r/second";
    private const String ThirdLink = "https://redirect.alldebrid.com/r/third";

    private static Mocks ProtectorMocks(params String[] links)
    {
        AllDebridDebridClient.RedirectorPatterns.Reset();

        var mocks = new Mocks();

        mocks.AllDebridClientMock.Setup(c => c.Hosts.GetHostsAsync(It.IsAny<CancellationToken>()))
             .ReturnsAsync(new Hosts
             {
                 Redirectors = new()
                 {
                     ["dlprotect"] = new()
                     {
                         Regexps = [@"dl\-protect\.(best|info|net|link|cc)/([^/ <>""]+)"]
                     }
                 }
             });

        mocks.AllDebridClientMock.Setup(c => c.Links.RedirectorAsync(ProtectedLink, It.IsAny<CancellationToken>()))
             .ReturnsAsync([.. links]);

        mocks.AllDebridClientMock.Setup(c => c.Links.InformationsAsync(It.IsAny<List<String>>(), It.IsAny<String>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);

        return mocks;
    }

    private static AllDebridDebridClient Client(Mocks mocks)
    {
        return new(mocks.LoggerMock.Object, mocks.AllDebridClientFactoryMock.Object, mocks.FileFilterMock.Object);
    }

    [Fact]
    public async Task ResolveLink_ProtectedLink_ReturnsTheLinksBehindIt()
    {
        var mocks = ProtectorMocks(FirstLink, "", FirstLink);

        var parts = await Client(mocks).ResolveLink(ProtectedLink);

        var part = Assert.Single(parts!);
        Assert.Equal(FirstLink, part.Link);
        Assert.Empty(part.Mirrors);
        mocks.AllDebridClientFactoryMock.Verify(f => f.GetClient(TimeSpan.FromSeconds(60)), Times.Once);
    }

    [Fact]
    public async Task ResolveLink_HosterLink_ReturnsNullWithoutCallingTheRedirector()
    {
        var mocks = ProtectorMocks(FirstLink);

        Assert.Null(await Client(mocks).ResolveLink("https://rapidgator.net/file/abc/movie.mkv.html"));

        mocks.AllDebridClientMock.Verify(c => c.Links.RedirectorAsync(It.IsAny<String>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveLink_RedirectorNotSupported_ReturnsNull()
    {
        var mocks = ProtectorMocks();

        mocks.AllDebridClientMock.Setup(c => c.Links.RedirectorAsync(ProtectedLink, It.IsAny<CancellationToken>()))
             .ThrowsAsync(new AllDebridException("Not supported", "REDIRECTOR_NOT_SUPPORTED"));

        Assert.Null(await Client(mocks).ResolveLink(ProtectedLink));
    }

    [Fact]
    public async Task ResolveLink_RedirectorError_Throws()
    {
        var mocks = ProtectorMocks();

        mocks.AllDebridClientMock.Setup(c => c.Links.RedirectorAsync(ProtectedLink, It.IsAny<CancellationToken>()))
             .ThrowsAsync(new AllDebridException("Could not extract links", "REDIRECTOR_ERROR"));

        var exception = await Assert.ThrowsAsync<AllDebridException>(() => Client(mocks).ResolveLink(ProtectedLink));

        Assert.Equal("REDIRECTOR_ERROR", exception.ErrorCode);
    }

    [Fact]
    public async Task ResolveLink_NoLinks_Throws()
    {
        var mocks = ProtectorMocks();

        var exception = await Assert.ThrowsAsync<Exception>(() => Client(mocks).ResolveLink(ProtectedLink));

        Assert.Equal("AllDebrid found no links behind the protected link", exception.Message);
    }

    [Fact]
    public async Task ResolveLink_SameFileOnSeveralHosts_GroupsThemAsMirrors()
    {
        var mocks = ProtectorMocks(FirstLink, SecondLink, ThirdLink);

        mocks.AllDebridClientMock.Setup(c => c.Links.InformationsAsync(It.IsAny<List<String>>(), It.IsAny<String>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([
                 new() { Link = ThirdLink, Filename = "MOVIE.MKV" },
                 new() { Link = FirstLink, Filename = "movie.mkv" },
                 new() { Link = SecondLink, Filename = "other.mkv" }
             ]);

        var parts = await Client(mocks).ResolveLink(ProtectedLink);

        Assert.Equal([FirstLink, SecondLink], parts!.Select(p => p.Link));
        Assert.Equal([ThirdLink], parts![0].Mirrors);
        Assert.Empty(parts[1].Mirrors);
    }

    [Fact]
    public async Task ResolveLink_InfosFail_KeepsEveryLink()
    {
        var mocks = ProtectorMocks(FirstLink, SecondLink);

        mocks.AllDebridClientMock.Setup(c => c.Links.InformationsAsync(It.IsAny<List<String>>(), It.IsAny<String>(), It.IsAny<CancellationToken>()))
             .ThrowsAsync(new TimeoutException());

        var parts = await Client(mocks).ResolveLink(ProtectedLink);

        Assert.Equal([FirstLink, SecondLink], parts!.Select(p => p.Link));
        Assert.All(parts!, p => Assert.Empty(p.Mirrors));
    }

    [Fact]
    public async Task ResolveLink_RedirectorReturnsTheSubmittedLink_ReturnsNull()
    {
        var mocks = ProtectorMocks(FirstLink, ProtectedLink);

        Assert.Null(await Client(mocks).ResolveLink(ProtectedLink));
    }

    [Fact]
    public async Task UnrestrictLink_ProtectedLink_ThroughTheRealClient_RedirectsThenUnlocks()
    {
        const String redirected = "https://redirect.alldebrid.com/x-0-abc";

        AllDebridDebridClient.RedirectorPatterns.Reset();

        var requests = new List<(String Path, String? Link)>();

        var handler = new FakeHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, HttpUtility.ParseQueryString(request.RequestUri.Query)["link"]));

            return path switch
            {
                "/v4.1/hosts" => """
                                 {"status":"success","data":{"hosts":{},"streams":{},"redirectors":{"dlprotect":{"name":"dlprotect","type":"redirector",
                                 "domains":["dl-protect.link"],"regexps":["dl\\-protect\\.(best|info|net|link|cc)/([^/ <>\"]+)"]}}}}
                                 """,
                "/v4.1/link/redirector" => $$$"""{"status":"success","data":{"links":["{{{redirected}}}"]}}""",
                "/v4.1/link/unlock" => """{"status":"success","data":{"link":"https://cdn.alldebrid.com/dl/token","filename":"movie.mkv","filesize":1}}""",
                _ => throw new InvalidOperationException($"Unexpected request: {path}")
            };
        });

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(m => m.CreateClient(It.IsAny<String>())).Returns(() => new HttpClient(handler, false));

        var settings = new TestSettings();
        settings.Current.Provider.Provider = Provider.AllDebrid;
        settings.Current.Provider.ApiKey = "test-api-key";

        var factory = new AllDebridNetClientFactory(Mock.Of<ILogger<AllDebridNetClientFactory>>(), httpClientFactory.Object, settings);
        var client = new AllDebridDebridClient(Mock.Of<ILogger<AllDebridDebridClient>>(), factory, Mock.Of<IDownloadableFileFilter>());

        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            Torrent = new()
            {
                Type = DownloadType.Ddl
            },
            Path = ProtectedLink
        };

        var downloads = new Mock<IDownloads>();
        downloads.Setup(m => m.GetById(download.DownloadId)).ReturnsAsync(download);

        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), null!, downloads.Object, null!, null!, null!, client, null!, null!, null!,
                                    null!, null!, settings, new TorrentRunnerState());

        var result = await torrents.UnrestrictLink(download.DownloadId);

        Assert.Equal([("/v4.1/hosts", null), ("/v4.1/link/redirector", ProtectedLink), ("/v4.1/link/unlock", redirected)], requests);
        Assert.Equal("https://cdn.alldebrid.com/dl/token", result.Link);
        Assert.Equal("movie.mkv", result.FileName);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, String> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
            });
        }
    }

    private static (Torrents Torrents, Mock<IDownloads> Downloads, Download Download) CreateTorrents(Mocks mocks, DownloadType type)
    {
        var settings = new TestSettings();
        settings.Current.Provider.Provider = Provider.AllDebrid;

        var download = new Download
        {
            DownloadId = Guid.NewGuid(),
            Torrent = new()
            {
                Type = type
            },
            Path = ProtectedLink
        };

        var downloads = new Mock<IDownloads>();
        downloads.Setup(m => m.GetById(download.DownloadId)).ReturnsAsync(download);

        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), null!, downloads.Object, null!, null!, null!, Client(mocks), null!, null!, null!,
                                    null!, null!, settings, new TorrentRunnerState());

        mocks.AllDebridClientMock.Setup(c => c.Links.DownloadLinkAsync(It.IsAny<String>(), It.IsAny<String>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new DownloadLink
             {
                 Link = "https://cdn.alldebrid.com/dl/movie.mkv",
                 Filename = "movie.mkv"
             });

        return (torrents, downloads, download);
    }

    [Theory]
    [InlineData(1234, 1234L)]
    [InlineData(0, null)]
    public async Task UnrestrictLink_Ddl_ReturnsSizeWhenReported(Int64 reported, Int64? expected)
    {
        var mocks = ProtectorMocks(FirstLink);
        var (torrents, _, download) = CreateTorrents(mocks, DownloadType.Ddl);

        mocks.AllDebridClientMock.Setup(c => c.Links.DownloadLinkAsync(It.IsAny<String>(), It.IsAny<String>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new DownloadLink
             {
                 Link = "https://cdn.alldebrid.com/dl/movie.mkv",
                 Filesize = reported
             });

        Assert.Equal(expected, (await torrents.UnrestrictLink(download.DownloadId)).Size);
    }

    [Fact]
    public async Task UnrestrictLink_ProtectedLinkWithOneFile_UnlocksTheResolvedLinkWithoutSavingIt()
    {
        var mocks = ProtectorMocks(FirstLink);
        var (torrents, downloads, download) = CreateTorrents(mocks, DownloadType.Ddl);

        var result = await torrents.UnrestrictLink(download.DownloadId);

        Assert.Equal("https://cdn.alldebrid.com/dl/movie.mkv", result.Link);
        mocks.AllDebridClientMock.Verify(c => c.Links.DownloadLinkAsync(FirstLink, It.IsAny<String>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(ProtectedLink, download.Path);
        downloads.Verify(m => m.UpdatePath(It.IsAny<Guid>(), It.IsAny<String>()), Times.Never);
        downloads.Verify(m => m.ExpandLink(It.IsAny<Guid>(), It.IsAny<IList<DownloadInfo>>()), Times.Never);
    }

    [Fact]
    public async Task UnrestrictLink_ProtectedLinkWithSeveralFiles_ExpandsAndUnlocksNothing()
    {
        var mocks = ProtectorMocks(FirstLink, SecondLink);
        var (torrents, downloads, download) = CreateTorrents(mocks, DownloadType.Ddl);

        var result = await torrents.UnrestrictLink(download.DownloadId);

        Assert.Null(result.Link);
        Assert.Null(result.FileName);
        downloads.Verify(m => m.ExpandLink(download.DownloadId,
                                           It.Is<IList<DownloadInfo>>(links => links.Select(l => l.RestrictedLink).SequenceEqual(new[] { FirstLink, SecondLink }))),
                         Times.Once);
        mocks.AllDebridClientMock.Verify(c => c.Links.DownloadLinkAsync(It.IsAny<String>(), It.IsAny<String>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnrestrictLink_Torrent_IsNeverResolved()
    {
        var mocks = ProtectorMocks(FirstLink);
        var (torrents, _, download) = CreateTorrents(mocks, DownloadType.Torrent);

        await torrents.UnrestrictLink(download.DownloadId);

        mocks.AllDebridClientMock.Verify(c => c.Hosts.GetHostsAsync(It.IsAny<CancellationToken>()), Times.Never);
        mocks.AllDebridClientMock.Verify(c => c.Links.DownloadLinkAsync(ProtectedLink, It.IsAny<String>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private class Mocks
    {
        public readonly Mock<IAllDebridNetClientFactory> AllDebridClientFactoryMock;
        public readonly Mock<IAllDebridNETClient> AllDebridClientMock;
        public readonly Mock<IDownloadableFileFilter> FileFilterMock;
        public readonly Mock<ILogger<AllDebridDebridClient>> LoggerMock;

        public Mocks()
        {
            LoggerMock = new();
            FileFilterMock = new();
            AllDebridClientMock = new();
            AllDebridClientFactoryMock = new();
            AllDebridClientFactoryMock.Setup(f => f.GetClient()).Returns(AllDebridClientMock.Object);
            AllDebridClientFactoryMock.Setup(f => f.GetClient(It.IsAny<TimeSpan>())).Returns(AllDebridClientMock.Object);
        }
    }
}
