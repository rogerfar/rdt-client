using RdtClient.Data.Data;
using RdtClient.Service.Helpers;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace RdtClient.Service.Test.Helpers;

public sealed class CredentialRedactorEnricherTest : IDisposable
{
    private const String ApiKey = "0123456789abcdef0123456789abcdef";
    private const String ProviderKey = "provider-secret-value";

    private readonly String? _previousApiKey = SettingData.Get.General.ApiKey;
    private readonly String _previousProviderKey = SettingData.Get.Provider.ApiKey;
    private readonly List<LogEvent> _events = [];
    private readonly Serilog.Core.Logger _logger;

    public CredentialRedactorEnricherTest()
    {
        SettingData.Get.General.ApiKey = ApiKey;
        SettingData.Get.Provider.ApiKey = ProviderKey;

        _logger = new LoggerConfiguration().Enrich.With<CredentialRedactorEnricher>()
                                           .WriteTo.Sink(new MemorySink(_events))
                                           .CreateLogger();
    }

    public void Dispose()
    {
        _logger.Dispose();
        SettingData.Get.General.ApiKey = _previousApiKey;
        SettingData.Get.Provider.ApiKey = _previousProviderKey;
    }

    [Fact]
    public void Enrich_InterpolatedMessage_IsMaskedWhenRendered()
    {
        _logger.Warning($"Query: ?apikey={ApiKey}");

        Assert.Equal("Query: ?apikey=*****", Assert.Single(_events).RenderMessage());
    }

    [Fact]
    public void Enrich_TwoSecretsInOneMessageWithHoles_AreBothMasked()
    {
        _logger.Warning($"Keys {ApiKey} and {ProviderKey} for {{Name}}", "test");

        Assert.Equal("Keys ***** and ***** for \"test\"", Assert.Single(_events).RenderMessage());
    }

    [Fact]
    public void Enrich_Property_IsMaskedWhenRendered()
    {
        _logger.Warning("Query: {Query}", $"?apikey={ApiKey}");

        var logEvent = Assert.Single(_events);
        Assert.Equal("Query: \"?apikey=*****\"", logEvent.RenderMessage());
        Assert.DoesNotContain(ApiKey, logEvent.Properties["Query"].ToString());
    }

    [Fact]
    public void Enrich_CachedTemplate_IsNotModified()
    {
        var message = $"Query: ?apikey={ApiKey}";
        Assert.True(_logger.BindMessageTemplate(message, [], out var template, out _));

        _logger.Warning(message);

        Assert.Equal(message, template.Text);
        Assert.Equal(message, String.Concat(template.Tokens));
        Assert.DoesNotContain(ApiKey, Assert.Single(_events).RenderMessage());
    }

    [Fact]
    public void Enrich_MessageWithoutSecret_IsUnchanged()
    {
        _logger.Warning("{StatusCode}: {Value}", 403, "/api");

        var logEvent = Assert.Single(_events);
        Assert.Equal("403: \"/api\"", logEvent.RenderMessage());
        Assert.Equal("{StatusCode}: {Value}", logEvent.MessageTemplate.Text);
        Assert.Equal(["StatusCode", "Value"], logEvent.Properties.Keys.Order());
    }

    private sealed class MemorySink(List<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            events.Add(logEvent);
        }
    }
}
