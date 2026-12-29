using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using Serilog.Core;
using Serilog.Events;

namespace RdtClient.Service.Services;

public interface ISettings
{
    DbSettings Current { get; }

    String DefaultSavePath { get; }

    IList<SettingProperty> GetAll();

    Task Update(IList<SettingProperty> settings);

    Task Update(String settingId, Object? value);
}

public class Settings(IServiceScopeFactory serviceScopeFactory) : ISettings
{
    private const String ApiKeySettingId = "General:ApiKey";

    public static readonly LoggingLevelSwitch LoggingLevelSwitch = new(LogEventLevel.Debug);

    public static DbSettings Get => SettingData.Get;

    public static String AppDefaultSavePath => GetDefaultSavePath(Get);

    public DbSettings Current => Get;

    public String DefaultSavePath => GetDefaultSavePath(Current);

    public IList<SettingProperty> GetAll()
    {
        return SettingData.GetAll();
    }

    public async Task Update(IList<SettingProperty> settings)
    {
        // The API key is only set by generating one, so a weak or chosen key cannot be saved. An unchanged value is
        // accepted and left out, which lets a client send back every setting it has read.
        if (settings.Any(m => m.Key == ApiKeySettingId && !IsCurrentApiKey(m.Value)))
        {
            throw new ValidationException("API Key: the key cannot be set by saving the settings, generate or remove it instead.");
        }

        settings = settings.Where(m => m.Key != ApiKeySettingId).ToList();

        DownloadPathSettingsValidator.ValidateUpdates(settings, Current.DownloadClient);

        using var scope = serviceScopeFactory.CreateScope();
        var settingData = scope.ServiceProvider.GetRequiredService<SettingData>();

        await settingData.Update(settings);
    }

    public async Task Update(String settingId, Object? value)
    {
        DownloadPathSettingsValidator.ValidateUpdates([
                                                          new()
                                                          {
                                                              Key = settingId,
                                                              Value = value
                                                          }
                                                      ],
                                                      Current.DownloadClient);

        using var scope = serviceScopeFactory.CreateScope();
        var settingData = scope.ServiceProvider.GetRequiredService<SettingData>();

        await settingData.Update(settingId, value);
    }

    private Boolean IsCurrentApiKey(Object? value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.Null })
        {
            value = null;
        }

        return String.Equals(value?.ToString() ?? "", Current.General.ApiKey ?? "", StringComparison.Ordinal);
    }

    private static String GetDefaultSavePath(DbSettings settings)
    {
        var downloadPath = settings.DownloadClient.MappedPath;

        if (String.IsNullOrWhiteSpace(downloadPath))
        {
            downloadPath = settings.DownloadClient.DownloadPath;
        }

        downloadPath = downloadPath.TrimEnd('\\')
                                   .TrimEnd('/');

        downloadPath += Path.DirectorySeparatorChar;

        return downloadPath;
    }

    public async Task Seed()
    {
        using var scope = serviceScopeFactory.CreateScope();
        var settingData = scope.ServiceProvider.GetRequiredService<SettingData>();

        await settingData.Seed();
    }

    public async Task ResetCache()
    {
        using var scope = serviceScopeFactory.CreateScope();
        var settingData = scope.ServiceProvider.GetRequiredService<SettingData>();

        await settingData.ResetCache();

        LoggingLevelSwitch.MinimumLevel = Get.General.LogLevel switch
        {
            LogLevel.Verbose => LogEventLevel.Verbose,
            LogLevel.Debug => LogEventLevel.Debug,
            LogLevel.Information => LogEventLevel.Information,
            LogLevel.Warning => LogEventLevel.Warning,
            LogLevel.Error => LogEventLevel.Error,
            _ => LogEventLevel.Warning
        };
    }
}
