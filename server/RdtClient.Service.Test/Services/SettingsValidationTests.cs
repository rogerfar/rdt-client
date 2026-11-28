using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RdtClient.Data.Data;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class SettingsValidationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbSettingsDownloadClient _previousDownloadClient = JsonSerializer.Deserialize<DbSettingsDownloadClient>(JsonSerializer.Serialize(SettingData.Get.DownloadClient))!;
    private readonly Int32 _previousDownloadLimit = SettingData.Get.General.DownloadLimit;
    private ServiceProvider _provider = null!;
    private Settings _settings = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<DataContext>(options => options.UseSqlite(_connection));
        services.AddScoped(provider => new SettingData(provider.GetRequiredService<DataContext>(), NullLogger<SettingData>.Instance));
        _provider = services.BuildServiceProvider();
        _settings = new Settings(_provider.GetRequiredService<IServiceScopeFactory>());
        using var scope = _provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        await context.Database.EnsureCreatedAsync();
        context.Settings.AddRange(new Dictionary<String, String?>
        {
            ["DownloadClient:DownloadPath"] = "/data/downloads",
            ["DownloadClient:MappedPath"] = @"M:\D",
            ["DownloadClient:Aria2cDownloadPath"] = null,
            ["DownloadClient:Client"] = "1",
            ["DownloadClient:CreateSubfolderForSingleFile"] = "True",
            ["DownloadClient:StripIndexerPrefix"] = "False",
            ["General:DownloadLimit"] = "2"
        }.Select(pair => new Setting { SettingId = pair.Key, Value = pair.Value }));
        await context.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<SettingData>().ResetCache();
    }

    public async Task DisposeAsync()
    {
        SettingData.Get.DownloadClient = _previousDownloadClient;
        SettingData.Get.General.DownloadLimit = _previousDownloadLimit;
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task Update_InvalidPathRejectsEntireBatchBeforeAnyDatabaseOrCacheChange()
    {
        var before = await ReadRows();
        var updates = new List<SettingProperty>
        {
            new() { Key = "General:DownloadLimit", Value = 9 },
            new() { Key = "DownloadClient:CreateSubfolderForSingleFile", Value = false },
            new() { Key = "DownloadClient:DownloadPath", Value = @"C:\ValidDownloads" },
            new() { Key = "DownloadClient:MappedPath", Value = @"C:\RdtClient-PathTest\test-downloadsC:\Downloads" }
        };

        var exception = await Assert.ThrowsAsync<ValidationException>(() => _settings.Update(updates));

        Assert.StartsWith("Mapped path:", exception.Message);
        Assert.Equal(before, await ReadRows());
        Assert.Equal(2, _settings.Current.General.DownloadLimit);
        Assert.Equal("/data/downloads", _settings.Current.DownloadClient.DownloadPath);
        Assert.Equal(@"M:\D", _settings.Current.DownloadClient.MappedPath);
        Assert.True(_settings.Current.DownloadClient.CreateSubfolderForSingleFile);
    }

    [Fact]
    public async Task Update_SingleValueUsesTheSameValidationBeforeWriting()
    {
        var before = await ReadRows();

        await Assert.ThrowsAsync<ValidationException>(() => _settings.Update("DownloadClient:MappedPath", @"M:\DC:\Downloads"));

        Assert.Equal(before, await ReadRows());
        Assert.Equal(@"M:\D", _settings.Current.DownloadClient.MappedPath);
    }

    [Fact]
    public async Task Update_ValidCrossPlatformBatchAndBlankInheritedPathsAreSavedTogether()
    {
        await _settings.Update(new List<SettingProperty>
        {
            new() { Key = "DownloadClient:DownloadPath", Value = @"C:\RDT Downloads" },
            new() { Key = "DownloadClient:MappedPath", Value = "" },
            new() { Key = "DownloadClient:Aria2cDownloadPath", Value = "/remote/downloads" },
            new() { Key = "DownloadClient:CreateSubfolderForSingleFile", Value = JsonSerializer.Deserialize<JsonElement>("false") },
            new() { Key = "General:DownloadLimit", Value = 3 }
        });

        var rows = await ReadRows();
        Assert.Equal(@"C:\RDT Downloads", rows["DownloadClient:DownloadPath"]);
        Assert.Equal("", rows["DownloadClient:MappedPath"]);
        Assert.Equal("/remote/downloads", rows["DownloadClient:Aria2cDownloadPath"]);
        Assert.False(_settings.Current.DownloadClient.CreateSubfolderForSingleFile);
        Assert.Equal(3, _settings.Current.General.DownloadLimit);

        await _settings.Update("DownloadClient:Aria2cDownloadPath", null);
        Assert.Null(_settings.Current.DownloadClient.Aria2cDownloadPath);
    }

    [Fact]
    public async Task Update_LegacyRelativeRootStillWorksButCannotEnableManagedLayoutUntilCorrected()
    {
        await _settings.Update("DownloadClient:DownloadPath", "legacy-downloads");
        var before = await ReadRows();

        await Assert.ThrowsAsync<ValidationException>(() => _settings.Update("DownloadClient:StripIndexerPrefix", true));

        Assert.Equal(before, await ReadRows());
        Assert.Equal("legacy-downloads", _settings.Current.DownloadClient.DownloadPath);
        Assert.False(_settings.Current.DownloadClient.StripIndexerPrefix);
    }

    private async Task<SortedDictionary<String, String?>> ReadRows()
    {
        using var scope = _provider.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<DataContext>().Settings.AsNoTracking().ToListAsync();
        return new SortedDictionary<String, String?>(rows.ToDictionary(row => row.SettingId, row => row.Value));
    }
}
