using System.Diagnostics;
using System.IO.Abstractions.TestingHelpers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Wrappers;
using TorBoxNET;
using DownloadClient = RdtClient.Data.Enums.DownloadClient;
using Torrent = RdtClient.Data.Models.Data.Torrent;
using TorrentsService = RdtClient.Service.Services.Torrents;

namespace RdtClient.Service.Test.Services;

internal class Mocks
{
    public readonly Mock<IDownloads> DownloadsMock;
    public readonly Mock<IEnricher> EnricherMock;
    public readonly Mock<IProcessFactory> ProcessFactoryMock;
    public readonly Mock<IProcess> ProcessMock;
    public readonly Mock<ITorrentData> TorrentDataMock;
    public readonly Mock<ILogger<TorrentsService>> TorrentsLoggerMock;

    public Mocks()
    {
        TorrentDataMock = new();
        DownloadsMock = new();
        EnricherMock = new();

        TorrentsLoggerMock = new();

        ProcessMock = new();
        ProcessStartInfo startInfo = new();
        ProcessMock.SetupProperty(p => p.StartInfo, startInfo);
        ProcessFactoryMock = new();
        ProcessFactoryMock.Setup(p => p.NewProcess()).Returns(ProcessMock.Object);
    }
}

public class TorrentsTest
{
    public static TheoryData<Torrent, List<Download>> TorrentAndDownload()
    {
        var torrent = new Torrent
        {
            RdName = "TestTorrent",
            Hash = "123ABC",
            Category = "Movies",
            RdSize = 100,
            TorrentId = Guid.Empty
        };

        List<Download> downloads =
        [
            new()
            {
                FileName = "file.txt",
                TorrentId = torrent.TorrentId
            }
        ];

        return new()
        {
            {
                torrent, downloads
            }
        };
    }

    [Theory]
    [MemberData(nameof(TorrentAndDownload))]
    public async Task RunTorrentComplete_WhenCommandSet_ShouldRunCommand(Torrent torrent, List<Download> downloads)
    {
        // Arrange
        var settings = new DbSettings
        {
            General = new()
            {
                RunOnTorrentCompleteFileName = "/bin/echo",
                RunOnTorrentCompleteArguments = "%N %L %F %R %D %C %Z %I"
            }
        };

        var mocks = new Mocks();

        mocks.TorrentDataMock.Setup(t => t.GetById(torrent.TorrentId)).Returns(Task.FromResult<Torrent?>(torrent));
        mocks.DownloadsMock.Setup(d => d.GetForTorrent(torrent.TorrentId)).ReturnsAsync(downloads);

        var category = torrent.Category!;
        var torrentName = torrent.RdName!;
        var fileName = downloads[0].FileName!;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            settings.DownloadClient.DownloadPath = @"C:\Downloads";
        }

        var downloadPath = Path.Combine(settings.DownloadClient.DownloadPath, category);
        var torrentPath = Path.Combine(downloadPath, torrentName);
        var filePath = Path.Combine(torrentPath, fileName);

        var fileSystemMock = new MockFileSystem(new Dictionary<String, MockFileData>
        {
            {
                filePath, new("Test file")
            }
        });

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           fileSystemMock,
                                           mocks.EnricherMock.Object,
                                           null!, // Torrent Clients are not used by `RunTorrentComplete`, this is fine
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        mocks.ProcessMock.Setup(p => p.WaitForExit(It.IsAny<Int32>())).Returns(true);

        // Act
        await torrents.RunTorrentComplete(torrent.TorrentId, settings);

        // Assert
        Assert.Equal("/bin/echo", mocks.ProcessMock.Object.StartInfo.FileName);

        var expectedArgumentsSb = new StringBuilder();
        expectedArgumentsSb.Append($"\"{torrent.RdName}\"");
        expectedArgumentsSb.Append($" \"{torrent.Category}\"");
        expectedArgumentsSb.Append($" \"{filePath}\"");
        expectedArgumentsSb.Append($" \"{downloadPath}\"");
        expectedArgumentsSb.Append($" \"{torrentPath}\"");
        expectedArgumentsSb.Append($" {downloads.Count.ToString()}");
        expectedArgumentsSb.Append($" {torrent.RdSize.ToString()}");
        expectedArgumentsSb.Append($" {torrent.Hash}");

        var expectedArguments = expectedArgumentsSb.ToString();

        Assert.Equal(expectedArguments, mocks.ProcessMock.Object.StartInfo.Arguments);

        mocks.ProcessMock.Verify(p => p.Start(), Times.Once);
    }

    [Theory]
    [MemberData(nameof(TorrentAndDownload))]
    public async Task RunTorrentComplete_WhenCommandNotSet_ShouldNotRunCommand(Torrent torrent, List<Download> downloads)
    {
        // Arrange
        var settings = new DbSettings
        {
            General = new()
            {
                RunOnTorrentCompleteFileName = null
            }
        };

        var mocks = new Mocks();

        mocks.TorrentDataMock.Setup(t => t.GetById(torrent.TorrentId)).Returns(Task.FromResult<Torrent?>(torrent));
        mocks.DownloadsMock.Setup(d => d.GetForTorrent(torrent.TorrentId)).ReturnsAsync(downloads);

        var downloadPath = Path.Combine(settings.DownloadClient.DownloadPath, torrent.Category ?? "");
        var torrentPath = Path.Combine(downloadPath, torrent.RdName ?? "");
        var filePath = Path.Combine(torrentPath, downloads[0].FileName ?? "");

        var fileSystemMock = new MockFileSystem(new Dictionary<String, MockFileData>
        {
            {
                filePath, new("Test file")
            }
        });

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           fileSystemMock,
                                           mocks.EnricherMock.Object,
                                           null!, // Torrent Clients are not used by `RunTorrentComplete`, this is fine
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        //Act
        await torrents.RunTorrentComplete(torrent.TorrentId, settings);

        //Assert
        mocks.ProcessFactoryMock.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(TorrentAndDownload))]
    public async Task RunTorrentComplete_WhenStdOut_Logs(Torrent torrent, List<Download> downloads)
    {
        // Arrange
        var settings = new DbSettings
        {
            General = new()
            {
                RunOnTorrentCompleteFileName = "/bin/echo"
            }
        };

        var mocks = new Mocks();

        mocks.TorrentDataMock.Setup(t => t.GetById(torrent.TorrentId)).Returns(Task.FromResult<Torrent?>(torrent));
        mocks.DownloadsMock.Setup(d => d.GetForTorrent(torrent.TorrentId)).ReturnsAsync(downloads);

        var downloadPath = Path.Combine(settings.DownloadClient.DownloadPath, torrent.Category ?? "");
        var torrentPath = Path.Combine(downloadPath, torrent.RdName ?? "");
        var filePath = Path.Combine(torrentPath, downloads[0].FileName ?? "");

        var fileSystemMock = new MockFileSystem(new Dictionary<String, MockFileData>
        {
            {
                filePath, new("Test file")
            }
        });

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           fileSystemMock,
                                           mocks.EnricherMock.Object,
                                           null!, // Torrent Clients are not used by `RunTorrentComplete`, this is fine
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        mocks.ProcessMock.Setup(p => p.WaitForExit(It.IsAny<Int32>()))
             .Callback(() =>
             {
                 mocks.ProcessMock.Raise(m => m.OutputDataReceived += null, this, "output-line 1");
                 mocks.ProcessMock.Raise(m => m.OutputDataReceived += null, this, "output-line 2");
                 mocks.ProcessMock.Raise(m => m.OutputDataReceived += null, this, "output-line 3");
             })
             .Returns(true);

        // Act
        await torrents.RunTorrentComplete(torrent.TorrentId, settings);

        // Assert
        mocks.ProcessMock.Verify(p => p.BeginOutputReadLine(), Times.Once);

        var messages = mocks.TorrentsLoggerMock.Invocations.Where(i => i.Method.Name == "Log").Select(i => i.Arguments[2]?.ToString()).Where(m => m != null).ToList();
        var exitedWithOutputMessages = messages.Where(m => Regex.IsMatch(m!, "exited with output")).ToList();
        Assert.NotNull(exitedWithOutputMessages);
        Assert.Single(exitedWithOutputMessages);
        var exitedWithOutputMessage = exitedWithOutputMessages.First();
        Assert.NotNull(exitedWithOutputMessage);
        Assert.Matches("output-line 1", exitedWithOutputMessage);
        Assert.Matches("output-line 2", exitedWithOutputMessage);
        Assert.Matches("output-line 3", exitedWithOutputMessage);
    }

    [Theory]
    [MemberData(nameof(TorrentAndDownload))]
    public async Task RunTorrentComplete_WhenStdErr_Logs(Torrent torrent, List<Download> downloads)
    {
        // Arrange
        var settings = new DbSettings
        {
            General = new()
            {
                RunOnTorrentCompleteFileName = "/bin/echo"
            }
        };

        var mocks = new Mocks();

        mocks.TorrentDataMock.Setup(t => t.GetById(torrent.TorrentId)).Returns(Task.FromResult<Torrent?>(torrent));
        mocks.DownloadsMock.Setup(d => d.GetForTorrent(torrent.TorrentId)).ReturnsAsync(downloads);

        var downloadPath = Path.Combine(settings.DownloadClient.DownloadPath, torrent.Category ?? "");
        var torrentPath = Path.Combine(downloadPath, torrent.RdName ?? "");
        var filePath = Path.Combine(torrentPath, downloads[0].FileName ?? "");

        var fileSystemMock = new MockFileSystem(new Dictionary<String, MockFileData>
        {
            {
                filePath, new("Test file")
            }
        });

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           fileSystemMock,
                                           mocks.EnricherMock.Object,
                                           null!, // Torrent Clients are not used by `RunTorrentComplete`, this is fine
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        mocks.ProcessMock.Setup(p => p.WaitForExit(It.IsAny<Int32>()))
             .Callback(() =>
             {
                 mocks.ProcessMock.Raise(m => m.ErrorDataReceived += null, this, "error-line 1");
                 mocks.ProcessMock.Raise(m => m.ErrorDataReceived += null, this, "error-line 2");
                 mocks.ProcessMock.Raise(m => m.ErrorDataReceived += null, this, "error-line 3");
             })
             .Returns(true);

        // Act
        await torrents.RunTorrentComplete(torrent.TorrentId, settings);

        // Assert
        mocks.ProcessMock.Verify(p => p.BeginErrorReadLine(), Times.Once);

        var messages = mocks.TorrentsLoggerMock.Invocations.Where(i => i.Method.Name == "Log").Select(i => i.Arguments[2]?.ToString()).Where(m => m != null).ToList();
        var exitedWithOutputMessages = messages.Where(m => Regex.IsMatch(m!, "exited with errors")).ToList();
        Assert.NotNull(exitedWithOutputMessages);
        Assert.Single(exitedWithOutputMessages);
        var exitedWithOutputMessage = exitedWithOutputMessages.First();
        Assert.NotNull(exitedWithOutputMessage);
        Assert.Matches("error-line 1", exitedWithOutputMessage);
        Assert.Matches("error-line 2", exitedWithOutputMessage);
        Assert.Matches("error-line 3", exitedWithOutputMessage);
    }

    [Fact]
    public async Task AddNzbFileToDebridQueue_ShouldSetDownloadTypeNzb()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid()
        };

        var nzbContent =
            "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\r\n<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\r\n <head>\r\n  <meta type=\"title\">Test NZB Title</meta>\r\n </head>\r\n</nzb>";

        var bytes = Encoding.UTF8.GetBytes(nzbContent);

        mocks.TorrentDataMock.Setup(t => t.Add(It.IsAny<String>(),
                                               It.IsAny<String>(),
                                               It.IsAny<String>(),
                                               true,
                                               DownloadType.Nzb,
                                               It.IsAny<DownloadClient>(),
                                               It.IsAny<Torrent>()))
             .ReturnsAsync(new Torrent());

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           new MockFileSystem(),
                                           mocks.EnricherMock.Object,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        // Act
        await torrents.AddNzbFileToDebridQueue(bytes, "filename.nzb", torrent);

        // Assert
        mocks.TorrentDataMock.Verify(t => t.Add(null,
                                                It.IsAny<String>(),
                                                It.IsAny<String>(),
                                                true,
                                                DownloadType.Nzb,
                                                It.IsAny<DownloadClient>(),
                                                It.IsAny<Torrent>()),
                                     Times.Once);
    }

    [Fact]
    public async Task AddNzbLinkToDebridQueue_ShouldSetDownloadTypeNzb()
    {
        // Arrange
        var mocks = new Mocks();

        var torrent = new Torrent
        {
            TorrentId = Guid.NewGuid()
        };

        var link = "http://example.com/test.nzb";

        mocks.TorrentDataMock.Setup(t => t.Add(It.IsAny<String>(),
                                               It.IsAny<String>(),
                                               It.IsAny<String>(),
                                               false,
                                               DownloadType.Nzb,
                                               It.IsAny<DownloadClient>(),
                                               It.IsAny<Torrent>()))
             .ReturnsAsync(new Torrent());

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           new MockFileSystem(),
                                           mocks.EnricherMock.Object,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        // Act
        await torrents.AddNzbLinkToDebridQueue(link, torrent);

        // Assert
        mocks.TorrentDataMock.Verify(t => t.Add(null,
                                                It.IsAny<String>(),
                                                link,
                                                false,
                                                DownloadType.Nzb,
                                                It.IsAny<DownloadClient>(),
                                                It.IsAny<Torrent>()),
                                     Times.Once);
    }

    [Fact]
    public async Task RetryTorrent_ShouldRequeueUsingStoredPayload()
    {
        var mocks = new Mocks();
        var magnetLink = "magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&dn=RetryTorrent";

        var originalTorrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "legacy-hash",
            Type = DownloadType.Torrent,
            IsFile = false,
            Retry = DateTimeOffset.UtcNow,
            Payload = new()
            {
                Content = magnetLink
            },
            Downloads = [],
            DownloadClient = DownloadClient.Bezzad
        };

        var requeuedTorrent = new Torrent
        {
            TorrentId = Guid.NewGuid()
        };

        mocks.TorrentDataMock.Setup(t => t.GetById(originalTorrent.TorrentId))
             .ReturnsAsync(originalTorrent);

        mocks.TorrentDataMock.Setup(t => t.UpdateComplete(It.IsAny<Guid>(),
                                                          It.IsAny<String?>(),
                                                          It.IsAny<DateTimeOffset?>(),
                                                          It.IsAny<Boolean>()))
             .Returns(Task.CompletedTask);

        mocks.TorrentDataMock.Setup(t => t.UpdateRetry(It.IsAny<Guid>(),
                                                       It.IsAny<DateTimeOffset?>(),
                                                       It.IsAny<Int32>()))
             .Returns(Task.CompletedTask);

        mocks.TorrentDataMock.Setup(t => t.Delete(originalTorrent.TorrentId))
             .Returns(Task.CompletedTask);

        mocks.TorrentDataMock.Setup(t => t.GetByHash(It.IsAny<String>()))
             .ReturnsAsync((Torrent?)null);

        mocks.TorrentDataMock.Setup(t => t.Add(null,
                                               It.IsAny<String>(),
                                               magnetLink,
                                               false,
                                               DownloadType.Torrent,
                                               originalTorrent.DownloadClient,
                                               It.IsAny<Torrent>()))
             .ReturnsAsync(requeuedTorrent);

        mocks.EnricherMock.Setup(e => e.EnrichMagnetLink(magnetLink))
             .ReturnsAsync(magnetLink);

        var torrents = new TorrentsService(mocks.TorrentsLoggerMock.Object,
                                           mocks.TorrentDataMock.Object,
                                           mocks.DownloadsMock.Object,
                                           mocks.ProcessFactoryMock.Object,
                                           new MockFileSystem(),
                                           mocks.EnricherMock.Object,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           null!,
                                           new TestSettings(),
                                           new TorrentRunnerState());

        await torrents.RetryTorrent(originalTorrent.TorrentId, 3);

        mocks.TorrentDataMock.Verify(t => t.Add(null,
                                                It.IsAny<String>(),
                                                magnetLink,
                                                false,
                                                DownloadType.Torrent,
                                                originalTorrent.DownloadClient,
                                                It.IsAny<Torrent>()),
                                     Times.Once);

        mocks.TorrentDataMock.Verify(t => t.UpdateRetry(requeuedTorrent.TorrentId, null, 3), Times.Once);
    }

    [Fact]
    public async Task UpdateRdData_AutoDeletesMissingTorBoxTorrent_OnlyAfterListingGracePeriod()
    {
        // Arrange
        var mocks = new Mocks();
        var settings = new TestSettings();
        settings.Current.Provider.Provider = Provider.TorBox;
        settings.Current.Provider.AutoDelete = true;

        var trackedByHash = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c",
            RdId = "dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c",
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent,
            Downloads = []
        };

        var trackedById = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "08ada5a7a6183aae1e09d831df6748d566095a10",
            RdId = "12345",
            RdAdded = DateTimeOffset.UtcNow.AddHours(-1),
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent,
            Downloads = []
        };

        var recentlyAdded = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "9e93c97410e2d6e05ee5d1cc7044a5e2e6f9339d",
            RdId = "12346",
            RdAdded = DateTimeOffset.UtcNow.AddMinutes(-2),
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent,
            Downloads = []
        };

        var notYetListed = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Hash = "ce9f5c48b0d69fa59a66b2aa74faf118a05ee953",
            RdId = "12347",
            RdStatus = TorrentStatus.Processing,
            Type = DownloadType.Torrent,
            Downloads = []
        };

        mocks.TorrentDataMock.Setup(t => t.Get())
             .ReturnsAsync(new List<Torrent>
             {
                 trackedByHash,
                 trackedById,
                 recentlyAdded,
                 notYetListed
             });

        var torBoxClientMock = new Mock<TorBoxDebridClient>(new Mock<ILogger<TorBoxDebridClient>>().Object,
                                                            new Mock<IHttpClientFactory>().Object,
                                                            new Mock<IDownloadableFileFilter>().Object,
                                                            new Mock<IRateLimitCoordinator>().Object,
                                                            settings);

        torBoxClientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        torBoxClientMock.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync(new List<TorrentInfoResult>());
        torBoxClientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(new List<UsenetInfoResult>());
        torBoxClientMock.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync(new List<UsenetInfoResult>());

        var torrentsMock = new Mock<TorrentsService>(mocks.TorrentsLoggerMock.Object,
                                                     mocks.TorrentDataMock.Object,
                                                     mocks.DownloadsMock.Object,
                                                     mocks.ProcessFactoryMock.Object,
                                                     new MockFileSystem(),
                                                     mocks.EnricherMock.Object,
                                                     null!,
                                                     null!,
                                                     null!,
                                                     null!,
                                                     torBoxClientMock.Object,
                                                     null!,
                                                     null!,
                                                     settings,
                                                     new TorrentRunnerState())
        {
            CallBase = true
        };

        torrentsMock.Setup(t => t.Delete(It.IsAny<Guid>(), It.IsAny<Boolean>(), It.IsAny<Boolean>(), It.IsAny<Boolean>())).Returns(Task.CompletedTask);

        // Act
        await torrentsMock.Object.UpdateRdData();

        // Assert
        torrentsMock.Verify(t => t.Delete(trackedByHash.TorrentId, It.IsAny<Boolean>(), It.IsAny<Boolean>(), It.IsAny<Boolean>()), Times.Never);
        torrentsMock.Verify(t => t.Delete(recentlyAdded.TorrentId, It.IsAny<Boolean>(), It.IsAny<Boolean>(), It.IsAny<Boolean>()), Times.Never);
        torrentsMock.Verify(t => t.Delete(notYetListed.TorrentId, It.IsAny<Boolean>(), It.IsAny<Boolean>(), It.IsAny<Boolean>()), Times.Never);
        torrentsMock.Verify(t => t.Delete(trackedById.TorrentId, true, false, true), Times.Once);
    }
}
