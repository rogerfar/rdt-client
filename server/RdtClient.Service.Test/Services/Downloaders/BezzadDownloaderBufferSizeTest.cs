using RdtClient.Service.Services;
using RdtClient.Service.Services.Downloaders;

namespace RdtClient.Service.Test.Services.Downloaders;

// Changes the static Settings, so keep it out of parallel runs.
[CollectionDefinition(nameof(BezzadDownloaderBufferSizeCollection), DisableParallelization = true)]
public class BezzadDownloaderBufferSizeCollection;

[Collection(nameof(BezzadDownloaderBufferSizeCollection))]
public class BezzadDownloaderBufferSizeTest
{
    [Theory]
    [InlineData(-1, 65536)]
    [InlineData(0, 65536)]
    [InlineData(1024, 1024)]
    [InlineData(16384, 16384)]
    [InlineData(65536, 65536)]
    [InlineData(4 * 1024 * 1024, 65536)]
    public void NewDownload_UsesTheBufferSizeSetting(Int32 bufferSize, Int32 expected)
    {
        var settings = Settings.Get.DownloadClient;
        var (oldBufferSize, oldSpeed) = (settings.BufferSize, settings.MaxSpeed);

        settings.BufferSize = bufferSize;
        settings.MaxSpeed = 0;

        try
        {
            var downloader = new BezzadDownloader("http://127.0.0.1:9/never-fetched", Path.Combine(Path.GetTempPath(), $"rdt-buffer-{Guid.NewGuid():N}.bin"));

            Assert.Equal(expected, downloader.CurrentBufferBlockSize);
        }
        finally
        {
            settings.BufferSize = oldBufferSize;
            settings.MaxSpeed = oldSpeed;
        }
    }
}
