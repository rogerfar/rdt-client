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
using DownloadClient = RdtClient.Data.Enums.DownloadClient;

namespace RdtClient.Service.Test.Services;

public class SettingsValidationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    private readonly DbSettingsDownloadClient _previousDownloadClient =
        JsonSerializer.Deserialize<DbSettingsDownloadClient>(JsonSerializer.Serialize(SettingData.Get.DownloadClient))!;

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

        context.Settings.AddRange(new Dictionary<String, String?>
        {
            ["DownloadClient:DownloadPath"] = "/data/downloads",
            ["DownloadClient:MappedPath"] = @"M:\D",
            ["DownloadClient:Aria2cDownloadPath"] = null,
            ["DownloadClient:Client"] = "1",
            ["DownloadClient:CreateSubfolderForSingleFile"] = "True",
            ["DownloadClient:StripIndexerPrefix"] = "False",
            ["General:DownloadLimit"] = "2"
        }.Select(pair => new Setting
        {
            SettingId = pair.Key,
            Value = pair.Value
        }));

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
            new()
            {
                Key = "General:DownloadLimit",
                Value = 9
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = false
            },
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = @"C:\ValidDownloads"
            },
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = @"C:\RdtClient-PathTest\test-downloadsC:\Downloads"
            }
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
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = @"C:\RDT Downloads"
            },
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = ""
            },
            new()
            {
                Key = "DownloadClient:Aria2cDownloadPath",
                Value = "/remote/downloads"
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = JsonSerializer.Deserialize<JsonElement>("false")
            },
            new()
            {
                Key = "General:DownloadLimit",
                Value = 3
            }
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

    [Theory]
    [InlineData("CreateSubfolderForSingleFile", false)]
    [InlineData("CreateSubfolderForSingleFile", true)]
    [InlineData("Client", false)]
    [InlineData("Client", true)]
    public async Task Update_NullThatEnablesManagedLayoutRejectsLegacyRelativeRootBeforeAnyWrite(String name, Boolean batch)
    {
        await UseLegacyRelativeRoot(name);
        var before = await ReadRows();
        var beforeCache = JsonSerializer.Serialize(_settings.Current);
        var key = "DownloadClient:" + name;

        var exception = await Assert.ThrowsAsync<ValidationException>(() => batch
                                                                          ? _settings.Update(new List<SettingProperty>
                                                                          {
                                                                              new()
                                                                              {
                                                                                  Key = "General:DownloadLimit",
                                                                                  Value = 9
                                                                              },
                                                                              new()
                                                                              {
                                                                                  Key = key,
                                                                                  Value = null
                                                                              }
                                                                          })
                                                                          : _settings.Update(key, null));

        Assert.StartsWith("Download path:", exception.Message);
        Assert.Equal(before, await ReadRows());
        Assert.Equal(beforeCache, JsonSerializer.Serialize(_settings.Current));
    }

    [Theory]
    [InlineData("CreateSubfolderForSingleFile", "True")]
    [InlineData("Client", "Symlink")]
    public async Task Update_NullAndDuplicateValuesUseTheFirstValueLikeSettingData(String name, String unchanged)
    {
        await UseLegacyRelativeRoot(name);
        var before = await ReadRows();
        var key = "DownloadClient:" + name;

        // The first null resets the value to false/Bezzad. A later duplicate cannot mask it.
        await Assert.ThrowsAsync<ValidationException>(() => _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = key,
                Value = null
            },
            new()
            {
                Key = key,
                Value = unchanged
            }
        }));

        Assert.Equal(before, await ReadRows());

        // Reversing the entries keeps the legacy layout, just as SettingData.Update does.
        await _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = key,
                Value = unchanged
            },
            new()
            {
                Key = key,
                Value = null
            }
        });

        Assert.Equal(unchanged, (await ReadRows())[key]);
        Assert.Equal("legacy-downloads", _settings.Current.DownloadClient.DownloadPath);
        Assert.Equal(name == "Client" ? DownloadClient.Symlink : DownloadClient.Aria2c, _settings.Current.DownloadClient.Client);
        Assert.Equal(name != "Client", _settings.Current.DownloadClient.CreateSubfolderForSingleFile);
    }

    [Fact]
    public async Task Update_NullLayoutValuesLoadAsDefaultsWhenTheEffectiveRootIsCorrectedInTheSameBatch()
    {
        await UseLegacyRelativeRoot("Client");

        await _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = @"C:\Downloads"
            },
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:Aria2cDownloadPath",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:Client",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:StripIndexerPrefix",
                Value = null
            }
        });

        var rows = await ReadRows();
        Assert.Null(rows["DownloadClient:Client"]);
        Assert.Null(rows["DownloadClient:CreateSubfolderForSingleFile"]);
        Assert.Null(rows["DownloadClient:StripIndexerPrefix"]);
        Assert.Equal(DownloadClient.Bezzad, _settings.Current.DownloadClient.Client);
        Assert.False(_settings.Current.DownloadClient.CreateSubfolderForSingleFile);
        Assert.False(_settings.Current.DownloadClient.StripIndexerPrefix);
        Assert.Equal(@"C:\Downloads", _settings.Current.DownloadClient.DownloadPath);
        Assert.Null(_settings.Current.DownloadClient.MappedPath);
        Assert.Null(_settings.Current.DownloadClient.Aria2cDownloadPath);
    }

    [Fact]
    public async Task Update_NullPrefixOptionDisablesManagedLayoutBeforeAcceptingALegacyRelativeRoot()
    {
        await _settings.Update("DownloadClient:StripIndexerPrefix", true);

        await _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:StripIndexerPrefix",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = "legacy-downloads"
            }
        });

        Assert.Null((await ReadRows())["DownloadClient:StripIndexerPrefix"]);
        Assert.False(_settings.Current.DownloadClient.StripIndexerPrefix);
        Assert.True(_settings.Current.DownloadClient.CreateSubfolderForSingleFile);
        Assert.Equal("legacy-downloads", _settings.Current.DownloadClient.DownloadPath);
    }

    [Fact]
    public async Task Update_NullSubfolderOptionDoesNotRequireAbsoluteRootsForUnsupportedDownloader()
    {
        await _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:Client",
                Value = DownloadClient.Symlink
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = null
            },
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = "legacy-downloads"
            }
        });

        Assert.Null((await ReadRows())["DownloadClient:CreateSubfolderForSingleFile"]);
        Assert.False(_settings.Current.DownloadClient.CreateSubfolderForSingleFile);
        Assert.Equal(DownloadClient.Symlink, _settings.Current.DownloadClient.Client);
        Assert.Equal("legacy-downloads", _settings.Current.DownloadClient.DownloadPath);
    }

    [Theory]
    [InlineData("CreateSubfolderForSingleFile", "not-a-boolean")]
    [InlineData("Client", "not-a-client")]
    public async Task Update_InvalidNonNullLayoutValueRetainsCachedValueLikeSettingData(String name, String value)
    {
        await UseLegacyRelativeRoot(name);
        var before = JsonSerializer.Serialize(_settings.Current.DownloadClient);

        await _settings.Update("DownloadClient:" + name, value);

        Assert.Equal(value, (await ReadRows())["DownloadClient:" + name]);
        Assert.Equal(before, JsonSerializer.Serialize(_settings.Current.DownloadClient));
    }

    private Task UseLegacyRelativeRoot(String settingToReset)
    {
        var resetClient = settingToReset == "Client";

        return _settings.Update(new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:Client",
                Value = resetClient ? DownloadClient.Symlink : DownloadClient.Aria2c
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = !resetClient
            },
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = "legacy-downloads"
            },
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = null
            }
        });
    }

    private async Task<SortedDictionary<String, String?>> ReadRows()
    {
        using var scope = _provider.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<DataContext>().Settings.AsNoTracking().ToListAsync();

        return new(rows.ToDictionary(row => row.SettingId, row => row.Value));
    }
}
