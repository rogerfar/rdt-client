using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RdtClient.Data.Data;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class ApiKeySettingsTest : IAsyncLifetime
{
    private const String Key = "0123456789abcdef0123456789abcdef";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly String? _previousApiKey = SettingData.Get.General.ApiKey;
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
        _settings = new(_provider.GetRequiredService<IServiceScopeFactory>());

        using var scope = _provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        await context.Database.EnsureCreatedAsync();

        context.Settings.AddRange(new Setting
                                  {
                                      SettingId = "General:ApiKey",
                                      Value = Key
                                  },
                                  new Setting
                                  {
                                      SettingId = "General:DownloadLimit",
                                      Value = "2"
                                  });

        await context.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<SettingData>().ResetCache();
    }

    public async Task DisposeAsync()
    {
        SettingData.Get.General.ApiKey = _previousApiKey;
        SettingData.Get.General.DownloadLimit = _previousDownloadLimit;
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Theory]
    [InlineData("\"weak\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("1")]
    public async Task Update_DifferentApiKey_IsRejectedAndNothingIsSaved(String json)
    {
        var exception = await Assert.ThrowsAsync<ValidationException>(() => _settings.Update([
            new()
            {
                Key = "General:DownloadLimit",
                Value = 9
            },
            new()
            {
                Key = "General:ApiKey",
                Value = JsonSerializer.Deserialize<JsonElement>(json)
            }
        ]));

        Assert.Contains("API Key", exception.Message);
        Assert.Equal(Key, await Read("General:ApiKey"));
        Assert.Equal("2", await Read("General:DownloadLimit"));
    }

    [Fact]
    public async Task Update_UnchangedApiKey_IsAccepted()
    {
        await _settings.Update([
            new()
            {
                Key = "General:DownloadLimit",
                Value = 9
            },
            new()
            {
                Key = "General:ApiKey",
                Value = JsonSerializer.Deserialize<JsonElement>($"\"{Key}\"")
            }
        ]);

        Assert.Equal(Key, await Read("General:ApiKey"));
        Assert.Equal("9", await Read("General:DownloadLimit"));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    public async Task Update_EmptyApiKeyWhenNoneIsSet_IsAcceptedAndStaysUnset(String json)
    {
        await _settings.Update("General:ApiKey", null);

        await _settings.Update([
            new()
            {
                Key = "General:ApiKey",
                Value = JsonSerializer.Deserialize<JsonElement>(json)
            }
        ]);

        Assert.Null(await Read("General:ApiKey"));
        Assert.Null(_settings.Current.General.ApiKey);
    }

    private async Task<String?> Read(String settingId)
    {
        using var scope = _provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();

        return (await context.Settings.AsNoTracking().SingleAsync(m => m.SettingId == settingId)).Value;
    }
}
