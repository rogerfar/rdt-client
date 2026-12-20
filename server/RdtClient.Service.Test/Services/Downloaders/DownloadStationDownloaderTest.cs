using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Moq;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.Downloaders;
using Synology.Api.Client;
using Synology.Api.Client.ApiDescription;
using Synology.Api.Client.Apis.DownloadStation;
using Synology.Api.Client.Apis.DownloadStation.Task.Models;
using Synology.Api.Client.Apis.FileStation;
using Synology.Api.Client.Apis.FileStation.CreateFolder;
using Synology.Api.Client.Apis.FileStation.CreateFolder.Models;
using Synology.Api.Client.Exceptions;

namespace RdtClient.Service.Test.Services.Downloaders;

internal class Mocks
{
    public readonly Mock<IFileStationCreateFolderEndpoint> CreateFolderEndpointMock = new();
    public readonly String Gid;
    public readonly Mock<ISynologyClient> SynologyClientMock = new();
    public readonly Mock<IDownloadStationTaskEndpoint> TaskEndpointMock = new();

    public Mocks(String gid = "123456")
    {
        Gid = gid;

        var downloadStationApiMock = new Mock<IDownloadStationApi>();
        downloadStationApiMock.Setup(a => a.TaskEndpoint()).Returns(TaskEndpointMock.Object);
        SynologyClientMock.Setup(c => c.DownloadStationApi()).Returns(downloadStationApiMock.Object);

        var fileStationApiMock = new Mock<IFileStationApi>();
        fileStationApiMock.Setup(a => a.CreateFolderEndpoint()).Returns(CreateFolderEndpointMock.Object);
        SynologyClientMock.Setup(c => c.FileStationApi()).Returns(fileStationApiMock.Object);

        CreateFolderEndpointMock.Setup(e => e.CreateAsync(It.IsAny<String[]>(), It.IsAny<Boolean>()))
                                .ReturnsAsync(new FileStationCreateFolderCreateResponse());
    }
}

internal class FakeDelayProvider : IDelayProvider
{
    public Task Delay(Int32 milliseconds)
    {
        return Task.CompletedTask;
    }
}

public class DownloadStationDownloaderTest
{
    [Fact]
    public async Task Download_WhenRemotePathEmpty_Throws()
    {
        // Arrange
        var synologyClientMock = new Mock<ISynologyClient>();
        var gid = Guid.NewGuid();

        var downloadStationDownloader = new DownloadStationDownloader(gid.ToString(),
                                                                      "https://fake.url/file.txt",
                                                                      "",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      synologyClientMock.Object);

        // Act
        var exception = await Assert.ThrowsAsync<Exception>(downloadStationDownloader.Download);

        // Assert
        Assert.Contains("invalid file path", exception.Message, StringComparison.OrdinalIgnoreCase);
        synologyClientMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Download_WhenTaskAlreadyExists_AdoptsItAndReturnsGid()
    {
        // Arrange
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ReturnsAsync(new DownloadStationTask());

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/path/on/remote/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object);

        // Act
        var gid = await downloadStationDownloader.Download();

        // Assert: an existing task must be reused (idempotent), not re-created or thrown as "already added".
        // Throwing would brick every retry that reuses the gid because the DownloadStation delete fails to
        // deserialize its response, so the task is never actually removed.
        Assert.Equal(mocks.Gid, gid);
        mocks.TaskEndpointMock.Verify(t => t.GetInfoAsync(mocks.Gid), Times.Once);
        mocks.TaskEndpointMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Download_WhenAddedSuccessfully_ReturnsGid()
    {
        // Arrange
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ThrowsAsync(new());

        mocks.TaskEndpointMock.Setup(t => t.ListAsync())
             .ReturnsAsync(new DownloadStationTaskListResponse
             {
                 Total = 0,
                 Offset = 0
             });

        mocks.TaskEndpointMock.Setup(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
             .ReturnsAsync(new DownloadStationTaskCreateResponse
             {
                 TaskId = [mocks.Gid]
             });

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/path/on/remote/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object);

        // Act
        var result = await downloadStationDownloader.Download();

        // Assert
        Assert.Equal(mocks.Gid, result);
        mocks.TaskEndpointMock.Verify(t => t.GetInfoAsync(mocks.Gid), Times.Once);
        mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Once);
        mocks.TaskEndpointMock.Verify(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()), Times.Once);

        mocks.TaskEndpointMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Download_CreatesDestinationFolderBeforeCreatingTask()
    {
        // Arrange
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ThrowsAsync(new());

        mocks.TaskEndpointMock.Setup(t => t.ListAsync())
             .ReturnsAsync(new DownloadStationTaskListResponse
             {
                 Total = 0,
                 Offset = 0
             });

        var calls = new List<String>();

        mocks.CreateFolderEndpointMock.Setup(e => e.CreateAsync(It.IsAny<String[]>(), It.IsAny<Boolean>()))
             .ReturnsAsync(new FileStationCreateFolderCreateResponse())
             .Callback(() => calls.Add("folder"));

        mocks.TaskEndpointMock.Setup(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
             .ReturnsAsync(new DownloadStationTaskCreateResponse
             {
                 TaskId = [mocks.Gid]
             })
             .Callback(() => calls.Add("task"));

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/Media/Downloads/Torrents/MyTorrent/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object);

        // Act
        await downloadStationDownloader.Download();

        // Assert
        Assert.Equal(["folder", "task"], calls);
        mocks.CreateFolderEndpointMock.Verify(e => e.CreateAsync(It.Is<String[]>(p => p.Single() == "/Media/Downloads/Torrents/MyTorrent"), true), Times.Once);
    }

    [Fact]
    public async Task Download_WhenSynologyReportsSessionError119_ReAuthenticatesAndRetries()
    {
        // Arrange
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ThrowsAsync(new());

        mocks.TaskEndpointMock.Setup(t => t.ListAsync())
             .ReturnsAsync(new DownloadStationTaskListResponse
             {
                 Total = 0,
                 Offset = 0
             });

        mocks.TaskEndpointMock.Setup(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
             .ReturnsAsync(new DownloadStationTaskCreateResponse
             {
                 TaskId = [mocks.Gid]
             });

        // The first folder-create fails with DSM error 119 ("SID not found"); after re-auth the retry succeeds.
        mocks.CreateFolderEndpointMock.SetupSequence(e => e.CreateAsync(It.IsAny<String[]>(), It.IsAny<Boolean>()))
             .ThrowsAsync(new SynologyApiException(new Mock<IApiInfo>().Object, "FileStation.CreateFolder", 119, "SID not found"))
             .ReturnsAsync(new FileStationCreateFolderCreateResponse());

        var reacquired = 0;

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/Media/Downloads/Torrents/MyTorrent/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object,
                                                                      reacquireClient: () =>
                                                                      {
                                                                          reacquired++;

                                                                          return Task.FromResult(mocks.SynologyClientMock.Object);
                                                                      });

        // Act
        var result = await downloadStationDownloader.Download();

        // Assert
        Assert.Equal(mocks.Gid, result);
        Assert.Equal(1, reacquired);
        mocks.CreateFolderEndpointMock.Verify(e => e.CreateAsync(It.IsAny<String[]>(), It.IsAny<Boolean>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Download_After5Tries_Throws()
    {
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ThrowsAsync(new());

        var emptyListResponse = new DownloadStationTaskListResponse
        {
            Total = 0,
            Offset = 0
        };

        mocks.TaskEndpointMock.SetupSequence(t => t.ListAsync())
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse);

        mocks.TaskEndpointMock.SetupSequence(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ThrowsAsync(new());

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/path/on/remote/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object,
                                                                      new FakeDelayProvider());

        // Act
        var exception = await Assert.ThrowsAsync<Exception>(downloadStationDownloader.Download);

        // Assert
        Assert.Contains("unable to download", exception.Message, StringComparison.OrdinalIgnoreCase);
        mocks.TaskEndpointMock.Verify(t => t.GetInfoAsync(mocks.Gid), Times.Once);
        mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Exactly(5));
        mocks.TaskEndpointMock.Verify(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()), Times.Exactly(5));

        mocks.TaskEndpointMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Download_WhenSuccessfulAfter4Tries_ReturnsGid()
    {
        var mocks = new Mocks();
        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid)).ThrowsAsync(new());

        var emptyListResponse = new DownloadStationTaskListResponse
        {
            Total = 0,
            Offset = 0
        };

        mocks.TaskEndpointMock.SetupSequence(t => t.ListAsync())
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse)
             .ReturnsAsync(emptyListResponse);

        mocks.TaskEndpointMock.SetupSequence(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ThrowsAsync(new())
             .ReturnsAsync(new DownloadStationTaskCreateResponse
             {
                 TaskId = [mocks.Gid]
             });

        var downloadStationDownloader = new DownloadStationDownloader(mocks.Gid,
                                                                      "https://fake.url/file.txt",
                                                                      "/path/on/remote/file.txt",
                                                                      "/path/to/file.txt",
                                                                      "download-path",
                                                                      mocks.SynologyClientMock.Object,
                                                                      new FakeDelayProvider());

        // Act
        var result = await downloadStationDownloader.Download();

        // Assert
        Assert.Equal(mocks.Gid, result);
        mocks.TaskEndpointMock.Verify(t => t.GetInfoAsync(mocks.Gid), Times.Once);
        mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Exactly(5));
        mocks.TaskEndpointMock.Verify(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()), Times.Exactly(5));

        mocks.TaskEndpointMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(DownloadStationTaskStatus.Finished, "http")]
    [InlineData(DownloadStationTaskStatus.Finished, "https")]
    [InlineData(DownloadStationTaskStatus.Downloaded, "https")]
    [InlineData(DownloadStationTaskStatus.Seeding, "bt")]
    public async Task Update_WhenCompleteAndFileExists_CompletesWithoutError(DownloadStationTaskStatus status, String type)
    {
        // Arrange
        var mocks = new Mocks();
        const String filePath = "/data/downloads/file.mkv";

        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid))
             .ReturnsAsync(new DownloadStationTask
             {
                 Status = status,
                 Type = type
             });

        var fileSystem = new MockFileSystem();
        fileSystem.AddFile(filePath, new("content"));

        var downloader = new DownloadStationDownloader(mocks.Gid,
                                                       "https://fake.url/file.mkv",
                                                       "/remote/file.mkv",
                                                       filePath,
                                                       "download-path",
                                                       mocks.SynologyClientMock.Object,
                                                       new FakeDelayProvider(),
                                                       fileSystem);

        DownloadCompleteEventArgs? completed = null;
        downloader.DownloadComplete += (_, e) => completed = e;

        // Act
        await downloader.Update();

        // Assert
        Assert.NotNull(completed);
        Assert.Null(completed!.Error);
        mocks.TaskEndpointMock.Verify(t => t.GetInfoAsync(mocks.Gid), Times.Once);
        mocks.TaskEndpointMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Update_WhenFinishedButFileMissing_CompletesWithError()
    {
        // Arrange
        var mocks = new Mocks();
        const String filePath = "/data/downloads/file.mkv";

        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid))
             .ReturnsAsync(new DownloadStationTask
             {
                 Status = DownloadStationTaskStatus.Finished
             });

        var downloader = new DownloadStationDownloader(mocks.Gid,
                                                       "https://fake.url/file.mkv",
                                                       "/remote/file.mkv",
                                                       filePath,
                                                       "download-path",
                                                       mocks.SynologyClientMock.Object,
                                                       new FakeDelayProvider(),
                                                       new MockFileSystem());

        DownloadCompleteEventArgs? completed = null;
        downloader.DownloadComplete += (_, e) => completed = e;

        // Act
        await downloader.Update();

        // Assert
        Assert.NotNull(completed);
        Assert.NotNull(completed!.Error);
        Assert.Contains("no file was found", completed.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Update_WhenErrorDetailSet_CancelsAndReportsError()
    {
        // Arrange
        var mocks = new Mocks();

        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid))
             .ReturnsAsync(new DownloadStationTask
             {
                 Status = DownloadStationTaskStatus.Downloading,
                 StatusExtra = new()
                 {
                     ErrorDetail = "torrent_duplicate"
                 }
             });

        mocks.TaskEndpointMock.Setup(t => t.DeleteAsync(It.IsAny<DownloadStationTaskDeleteRequest>()))
             .ReturnsAsync(new DownloadStationTaskDeleteResponse());

        var downloader = new DownloadStationDownloader(mocks.Gid,
                                                       "https://fake.url/file.mkv",
                                                       "/remote/file.mkv",
                                                       "/data/downloads/file.mkv",
                                                       "download-path",
                                                       mocks.SynologyClientMock.Object,
                                                       new FakeDelayProvider(),
                                                       new MockFileSystem());

        DownloadCompleteEventArgs? completed = null;
        downloader.DownloadComplete += (_, e) => completed = e;

        // Act
        await downloader.Update();

        // Assert
        Assert.NotNull(completed);
        Assert.Contains("torrent_duplicate", completed!.Error!, StringComparison.OrdinalIgnoreCase);
        mocks.TaskEndpointMock.Verify(t => t.DeleteAsync(It.IsAny<DownloadStationTaskDeleteRequest>()), Times.Once);
    }

    [Fact]
    public async Task Update_WhenCaptchaNeeded_ReportsError()
    {
        // Arrange
        var mocks = new Mocks();

        mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(mocks.Gid))
             .ReturnsAsync(new DownloadStationTask
             {
                 Status = DownloadStationTaskStatus.CaptchaNeeded
             });

        mocks.TaskEndpointMock.Setup(t => t.DeleteAsync(It.IsAny<DownloadStationTaskDeleteRequest>())).ReturnsAsync(new DownloadStationTaskDeleteResponse());

        var downloader = new DownloadStationDownloader(mocks.Gid,
                                                       "https://fake.url/file.mkv",
                                                       "/remote/file.mkv",
                                                       "/data/downloads/file.mkv",
                                                       "download-path",
                                                       mocks.SynologyClientMock.Object,
                                                       new FakeDelayProvider(),
                                                       new MockFileSystem());

        DownloadCompleteEventArgs? completed = null;
        downloader.DownloadComplete += (_, e) => completed = e;

        // Act
        await downloader.Update();

        // Assert
        Assert.NotNull(completed);
        Assert.Contains("captcha", completed!.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("http", "Film Test.mkv", "Film_Test.mkv")]
    [InlineData("https", "Film Test.mkv", "Film_Test.mkv")]
    [InlineData("HTTP", "Film(2026).mkv", "Film_2026_.mkv")]
    [InlineData("HTTPS", "Film[2026].mkv", "Film_2026_.mkv")]
    [InlineData("HtTpS", "L'été & 猫 (é).mkv", "L'été_&_猫__é_.mkv")]
    public async Task Update_WhenReportedFilenameMatches_RestoresOriginalName(String type, String original, String reported)
    {
        var test = await ReconciliationTest.CreateAsync(original, reported);
        test.Task.Type = type;
        var unrelated = test.FileSystem.Path.Combine(test.Folder, "other.mkv");
        test.FileSystem.AddFile(unrelated, new("1234567"));

        await test.Downloader.Update();
        await test.Downloader.Update();

        Assert.Equal(2, test.Completions.Count);
        Assert.All(test.Completions, completion => Assert.Null(completion.Error));
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Target));
        Assert.Equal("1234567", test.FileSystem.File.ReadAllText(unrelated));
        Assert.False(test.FileSystem.File.Exists(test.Source));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Once);
    }

    [Fact]
    public async Task Update_WhenFileMetadataProvidesTheActualName_UsesIt()
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Title = "Film Test.mkv";

        test.Task.Additional!.File =
        [
            new()
            {
                Filename = "Film_Test.mkv",
                Size = 7,
                SizeDownloaded = 7
            }
        ];

        await test.Downloader.Update();

        Assert.Null(Assert.Single(test.Completions).Error);
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Target));
        Assert.False(test.FileSystem.File.Exists(test.Source));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task Update_WithRealFileSystem_RenamesTheFileInPlace(String type)
    {
        var test = new ReconciliationTest("L'été (猫).mkv", "L'été__猫_.mkv");
        var folder = Directory.CreateTempSubdirectory("rdt-downloadstation-");
        var source = Path.Combine(folder.FullName, test.FileSystem.Path.GetFileName(test.Source));
        var target = Path.Combine(folder.FullName, test.FileSystem.Path.GetFileName(test.Target));

        try
        {
            var downloader = test.CreateDownloader(new FileSystem(), target);
            await test.Start(downloader);
            File.WriteAllText(source, "content");

            // Direct HTTP tasks can report the finalized name as the title without an additional.file array.
            var taskJson = $$"""
                {
                  "id": "{{test.Mocks.Gid}}",
                  "type": "{{type}}",
                  "title": "{{Path.GetFileName(source)}}",
                  "size": "7",
                  "status": {{(Int32)DownloadStationTaskStatus.Finished}},
                  "additional": {
                    "detail": { "destination": "Media/Torrent Folder", "uri": "https://fake.url/dl?file=example" },
                    "transfer": { "size_downloaded": "7" }
                  }
                }
                """;

            var listedTask = JsonSerializer.Deserialize<DownloadStationTask>(taskJson, JsonSerializerOptions.Web)!;
            var listing = JsonSerializer.Deserialize<DownloadStationTaskListResponse>($$"""{"total":1,"offset":0,"task":[{{taskJson}}]}""", JsonSerializerOptions.Web)!;
            test.Mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(test.Mocks.Gid)).ReturnsAsync(listedTask);
            test.Mocks.TaskEndpointMock.Setup(t => t.ListAsync()).ReturnsAsync(listing);

            listedTask.Status = DownloadStationTaskStatus.Downloaded;
            await downloader.Update();
            Assert.Empty(test.Completions);
            Assert.Equal("content", File.ReadAllText(source));
            Assert.False(File.Exists(target));
            test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
            listedTask.Status = DownloadStationTaskStatus.Finished;
            await downloader.Update();

            Assert.Null(Assert.Single(test.Completions).Error);
            Assert.Equal("content", File.ReadAllText(target));
            Assert.False(File.Exists(source));
            Assert.Equal(target, Assert.Single(Directory.EnumerateFileSystemEntries(folder.FullName)));
            test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Once);
            test.Mocks.TaskEndpointMock.Verify(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()), Times.Never);
            test.Mocks.TaskEndpointMock.Verify(t => t.DeleteAsync(It.IsAny<DownloadStationTaskDeleteRequest>()), Times.Never);
        }
        finally
        {
            File.Delete(source);
            File.Delete(target);
            folder.Delete();
        }
    }

    [Theory]
    [InlineData("size", "exact task size")]
    [InlineData("unknown size", "unique filename")]
    [InlineData("missing", "no file was found")]
    [InlineData("missing destination", "destination")]
    [InlineData("wrong destination", "destination")]
    [InlineData("wrong gid", "unique filename")]
    [InlineData("wrong uri", "unique filename")]
    [InlineData("missing uri", "unique filename")]
    [InlineData("conflicting names", "unique filename")]
    [InlineData("multiple file entries", "unique filename")]
    [InlineData("inconsistent file size", "unique filename")]
    [InlineData("missing title", "unique filename")]
    [InlineData("unrelated title", "unique filename")]
    [InlineData("symlink", "regular file")]
    [InlineData("directory symlink", "symbolic link")]
    public async Task Update_WhenSourceCannotBeVerified_LeavesFilesAlone(String scenario, String error)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = "https";

        switch (scenario)
        {
            case "size":
                test.Task.Size = 8;

                break;
            case "unknown size":
                test.Task.Size = 0;

                break;
            case "missing":
                test.FileSystem.File.Delete(test.Source);

                break;
            case "missing destination":
                test.Task.Additional!.Detail!.Destination = null;

                break;
            case "wrong destination":
                test.Task.Additional!.Detail!.Destination = "Media/Other";

                break;
            case "wrong gid":
                test.Task.Id = "another-task";

                break;
            case "wrong uri":
                test.Task.Additional!.Detail!.Uri = "https://fake.url/another";

                break;
            case "missing uri":
                test.Task.Additional!.Detail!.Uri = null;

                break;
            case "conflicting names":
                test.Task.Additional!.File =
                [
                    new()
                    {
                        Filename = "Other.mkv",
                        Size = 7,
                        SizeDownloaded = 7
                    }
                ];

                break;
            case "multiple file entries":
                test.Task.Additional!.File =
                [
                    new()
                    {
                        Filename = "Film_Test.mkv",
                        Size = 7,
                        SizeDownloaded = 7
                    },
                    new()
                    {
                        Filename = "Other.mkv",
                        Size = 7,
                        SizeDownloaded = 7
                    }
                ];

                break;
            case "inconsistent file size":
                test.Task.Additional!.File =
                [
                    new()
                    {
                        Filename = "Film_Test.mkv",
                        Size = 7,
                        SizeDownloaded = 6
                    }
                ];

                break;
            case "missing title":
                test.Task.Title = null;

                break;
            case "unrelated title":
                test.Task.Title = "Other.mkv";

                break;
            case "symlink":
                test.FileSystem.File.SetAttributes(test.Source, FileAttributes.ReparsePoint);

                break;
            case "directory symlink":
                test.FileSystem.File.SetAttributes(test.Folder, FileAttributes.Directory | FileAttributes.ReparsePoint);

                break;
        }

        await test.Downloader.Update();

        Assert.Contains(error, Assert.Single(test.Completions).Error!, StringComparison.OrdinalIgnoreCase);
        Assert.False(test.FileSystem.File.Exists(test.Target));
        Assert.Equal(scenario != "missing", test.FileSystem.File.Exists(test.Source));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Theory]
    [InlineData("../Film_Test.mkv")]
    [InlineData("..\\Film_Test.mkv")]
    [InlineData("/Film_Test.mkv")]
    [InlineData("C:\\Film_Test.mkv")]
    [InlineData("\\\\server\\share\\Film_Test.mkv")]
    public async Task Update_WhenReportedNameIsAPath_RejectsIt(String reported)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Title = reported;

        await test.Downloader.Update();

        Assert.NotNull(Assert.Single(test.Completions).Error);
        Assert.False(test.FileSystem.File.Exists(test.Target));
        Assert.True(test.FileSystem.File.Exists(test.Source));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Theory]
    [InlineData(DownloadStationTaskStatus.Downloading, 6)]
    [InlineData(DownloadStationTaskStatus.Downloading, 7)]
    [InlineData(DownloadStationTaskStatus.Finishing, 7)]
    [InlineData(DownloadStationTaskStatus.Downloaded, 7)]
    [InlineData(DownloadStationTaskStatus.PreSeeding, 7)]
    public async Task Update_WhenHttpTaskIsNotFinal_DoesNotRename(DownloadStationTaskStatus status, Int64 transferred)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = "https";
        test.Task.Status = status;

        test.Task.Additional!.Transfer = new()
        {
            SizeDownloaded = transferred
        };

        var progress = new List<DownloadProgressEventArgs>();
        test.Downloader.DownloadProgress += (_, args) => progress.Add(args);

        await test.Downloader.Update();

        Assert.Equal(transferred, Assert.Single(progress).BytesDone);
        Assert.Empty(test.Completions);
        Assert.True(test.FileSystem.File.Exists(test.Source));
        Assert.False(test.FileSystem.File.Exists(test.Target));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Fact]
    public async Task Update_WhenBitTorrentIsSeeding_DoesNotRename()
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = "bt";
        test.Task.Status = DownloadStationTaskStatus.Seeding;

        await test.Downloader.Update();

        Assert.Contains("no file was found", Assert.Single(test.Completions).Error!);
        Assert.True(test.FileSystem.File.Exists(test.Source));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    [InlineData("bt")]
    [InlineData("ftp")]
    [InlineData("nzb")]
    [InlineData("emule")]
    public async Task Update_WhenFinishedTaskIsNotHttp_DoesNotRename(String? type)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = type;

        await test.Downloader.Update();

        Assert.Contains("no file was found", Assert.Single(test.Completions).Error!);
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Source));
        Assert.False(test.FileSystem.File.Exists(test.Target));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Theory]
    [InlineData("API error")]
    [InlineData("incomplete list")]
    [InlineData("current task changed")]
    public async Task Update_WhenCollisionCheckCannotConfirmOwnership_DoesNotRename(String scenario)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = "https";

        if (scenario == "API error")
        {
            test.Mocks.TaskEndpointMock.Setup(t => t.ListAsync()).ThrowsAsync(new IOException("https://private.example/token"));
        }
        else
        {
            test.Mocks.TaskEndpointMock.Setup(t => t.ListAsync())
                .ReturnsAsync(new DownloadStationTaskListResponse
                {
                    Total = scenario == "incomplete list" ? 2 : 1,
                    Task = scenario == "incomplete list"
                        ? [test.Task]
                        :
                        [
                            new()
                            {
                                Id = test.Task.Id
                            }
                        ]
                });
        }

        await test.Downloader.Update();

        var error = Assert.Single(test.Completions).Error!;
        Assert.Contains("task list", error);
        Assert.DoesNotContain("private.example", error);
        Assert.True(test.FileSystem.File.Exists(test.Source));
        Assert.False(test.FileSystem.File.Exists(test.Target));
    }

    [Fact]
    public async Task Update_WhenConcurrentTasksNormalizeToTheSameName_NeitherMovesTheFile()
    {
        var first = new ReconciliationTest("Film(2026).mkv", "Film_2026_.mkv");
        var second = new ReconciliationTest("Film[2026].mkv", "Film_2026_.mkv", "second", first.FileSystem);
        await first.Start(first.Downloader);
        await second.Start(second.Downloader);
        first.FileSystem.AddFile(first.Source, new("content"));
        second.Task.Type = "https";
        second.Task.Title = "Film[2026].mkv";

        second.Task.Additional!.File =
        [
            new()
            {
                Filename = "Film_2026_.mkv",
                Size = 7,
                SizeDownloaded = 7
            }
        ];

        var listing = new DownloadStationTaskListResponse
        {
            Total = 2,
            Task = [first.Task, second.Task]
        };

        var response = new TaskCompletionSource<DownloadStationTaskListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Mocks.TaskEndpointMock.Setup(t => t.ListAsync()).Returns(response.Task);
        second.Mocks.TaskEndpointMock.Setup(t => t.ListAsync()).ReturnsAsync(listing);

        var firstUpdate = first.Downloader.Update();
        var secondUpdate = second.Downloader.Update();
        response.SetResult(listing);
        await Task.WhenAll(firstUpdate, secondUpdate);

        Assert.Contains("exclusive ownership", Assert.Single(first.Completions).Error!);
        Assert.Contains("exclusive ownership", Assert.Single(second.Completions).Error!);
        Assert.True(first.FileSystem.File.Exists(first.Source));
        Assert.False(first.FileSystem.File.Exists(first.Target));
        Assert.False(first.FileSystem.File.Exists(second.Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_WhenTargetAlreadyExists_PreservesBothFiles(Boolean appearsDuringVerification)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = "https";

        if (appearsDuringVerification)
        {
            test.Mocks.TaskEndpointMock.Setup(t => t.ListAsync())
                .ReturnsAsync(() =>
                {
                    test.FileSystem.AddFile(test.Target, new("existing"));

                    return new()
                    {
                        Total = 1,
                        Task = [test.Task]
                    };
                });
        }
        else
        {
            test.FileSystem.AddFile(test.Target, new("existing"));
        }

        await test.Downloader.Update();

        var completion = Assert.Single(test.Completions);

        if (appearsDuringVerification)
        {
            Assert.Contains("occupied", completion.Error!);
            await Assert.ThrowsAsync<IOException>(test.Downloader.Download);
            await test.Downloader.Update();
            Assert.Single(test.Completions);
            test.Mocks.TaskEndpointMock.Verify(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()), Times.Never);
            test.Mocks.TaskEndpointMock.Verify(t => t.DeleteAsync(It.IsAny<DownloadStationTaskDeleteRequest>()), Times.Never);
        }
        else
        {
            Assert.Null(completion.Error);
            test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
        }

        Assert.Equal("existing", test.FileSystem.File.ReadAllText(test.Target));
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Source));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Update_WhenMoveFails_PreservesExistingFiles(Boolean permissionDenied, Boolean targetRace)
    {
        var test = new ReconciliationTest();
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(It.IsAny<String>())).Returns((String path) => test.FileSystem.File.Exists(path));

        file.Setup(f => f.Move(test.Source, test.Target, false))
            .Callback(() =>
            {
                if (targetRace)
                {
                    test.FileSystem.AddFile(test.Target, new("existing"));
                    test.FileSystem.File.Move(test.Source, test.Target, overwrite: false);
                }

                if (permissionDenied)
                {
                    throw new UnauthorizedAccessException();
                }

                throw new IOException();
            });

        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(f => f.File).Returns(file.Object);
        fileSystem.SetupGet(f => f.Path).Returns(test.FileSystem.Path);
        fileSystem.SetupGet(f => f.Directory).Returns(test.FileSystem.Directory);
        fileSystem.SetupGet(f => f.DirectoryInfo).Returns(test.FileSystem.DirectoryInfo);
        fileSystem.SetupGet(f => f.FileInfo).Returns(test.FileSystem.FileInfo);

        var downloader = test.CreateDownloader(fileSystem.Object);
        await test.Start(downloader);
        test.FileSystem.AddFile(test.Source, new("content"));
        await downloader.Update();

        Assert.Contains(permissionDenied ? "Permission denied" : "without overwriting", Assert.Single(test.Completions).Error!);
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Source));
        Assert.Equal(targetRace, test.FileSystem.File.Exists(test.Target));

        if (targetRace)
        {
            Assert.Equal("existing", test.FileSystem.File.ReadAllText(test.Target));
        }

        file.Verify(f => f.Move(test.Source, test.Target, false), Times.Once);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task Update_WhenHttpTaskStaysDownloaded_ReportsOneErrorWithoutMoving(String type)
    {
        var test = await ReconciliationTest.CreateAsync();
        test.Task.Type = type;
        test.Task.Status = DownloadStationTaskStatus.Downloaded;

        for (var poll = 0; poll < 20; poll++)
        {
            await test.Downloader.Update();
        }

        Assert.Contains("remained in Downloaded", Assert.Single(test.Completions).Error!);
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Source));
        Assert.False(test.FileSystem.File.Exists(test.Target));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_WithoutAProvenCleanStart_PreservesMatchingFile(Boolean adopt)
    {
        var test = new ReconciliationTest();
        test.Task.Type = "https";
        test.FileSystem.AddFile(test.Source, new("content"));
        var downloader = test.CreateDownloader(test.FileSystem, gid: adopt ? test.Mocks.Gid : null);

        await test.Start(downloader);
        await downloader.Update();

        Assert.Contains("ownership", Assert.Single(test.Completions).Error!);
        Assert.Equal("content", test.FileSystem.File.ReadAllText(test.Source));
        Assert.False(test.FileSystem.File.Exists(test.Target));
        test.Mocks.TaskEndpointMock.Verify(t => t.ListAsync(), Times.Never);
    }

    private sealed class ReconciliationTest
    {
        private const String Url = "https://fake.url/dl?file=example";
        private const String RemoteFolder = "Media/Torrent Folder";

        public ReconciliationTest(String original = "Film Test.mkv",
                                  String reported = "Film_Test.mkv",
                                  String gid = "123456",
                                  MockFileSystem? fileSystem = null)
        {
            Mocks = new(gid);
            FileSystem = fileSystem ?? new();
            Folder = FileSystem.Path.GetFullPath("/downloads/Torrent Folder");
            Target = FileSystem.Path.Combine(Folder, original);
            Source = FileSystem.Path.Combine(Folder, reported);
            FileSystem.Directory.CreateDirectory(Folder);

            Task = new()
            {
                Id = gid,
                Type = "http",
                Title = reported,
                Status = DownloadStationTaskStatus.Finished,
                Size = 7,
                Additional = new()
                {
                    Detail = new()
                    {
                        Destination = RemoteFolder,
                        Uri = Url
                    }
                }
            };

            Mocks.TaskEndpointMock.Setup(t => t.GetInfoAsync(gid)).ReturnsAsync(Task);
            Downloader = CreateDownloader(FileSystem);
        }

        public Mocks Mocks { get; }
        public MockFileSystem FileSystem { get; }
        public String Folder { get; }
        public String Target { get; }
        public String Source { get; }
        public DownloadStationTask Task { get; }
        public DownloadStationDownloader Downloader { get; }
        public List<DownloadCompleteEventArgs> Completions { get; } = [];

        public static async Task<ReconciliationTest> CreateAsync(String original = "Film Test.mkv", String reported = "Film_Test.mkv")
        {
            var test = new ReconciliationTest(original, reported);
            await test.Start(test.Downloader);
            test.FileSystem.AddFile(test.Source, new("content"));

            return test;
        }

        public async Task Start(DownloadStationDownloader downloader)
        {
            Mocks.TaskEndpointMock.Setup(t => t.ListAsync()).ReturnsAsync(new DownloadStationTaskListResponse());

            Mocks.TaskEndpointMock.Setup(t => t.CreateAsync(It.IsAny<DownloadStationTaskCreateRequest>()))
                 .ReturnsAsync(new DownloadStationTaskCreateResponse
                 {
                     TaskId = [Mocks.Gid]
                 });

            Assert.Equal(Mocks.Gid, await downloader.Download());
            Mocks.TaskEndpointMock.Invocations.Clear();

            Mocks.TaskEndpointMock.Setup(t => t.ListAsync())
                 .ReturnsAsync(new DownloadStationTaskListResponse
                 {
                     Total = 1,
                     Task = [Task]
                 });
        }

        public DownloadStationDownloader CreateDownloader(IFileSystem fileSystem, String? target = null, String? gid = null)
        {
            var downloader = new DownloadStationDownloader(gid,
                                                           Url,
                                                           $"/{RemoteFolder}/{FileSystem.Path.GetFileName(Target)}",
                                                           target ?? Target,
                                                           "download-path",
                                                           Mocks.SynologyClientMock.Object,
                                                           new FakeDelayProvider(),
                                                           fileSystem);

            downloader.DownloadComplete += (_, args) => Completions.Add(args);

            return downloader;
        }
    }
}
