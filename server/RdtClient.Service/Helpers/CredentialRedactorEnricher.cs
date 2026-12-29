using System.Reflection;
using RdtClient.Service.Services;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace RdtClient.Service.Helpers;

public class CredentialRedactorEnricher : ILogEventEnricher
{
    private static readonly FieldInfo MessageTemplateField = typeof(LogEvent).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                                                                             .Single(f => f.FieldType == typeof(MessageTemplate));

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var sensitiveValues = new List<String>();

        var apiKey = Settings.Get.Provider.ApiKey;

        if (!String.IsNullOrWhiteSpace(apiKey) && apiKey.Length > 5)
        {
            sensitiveValues.Add(apiKey);
        }

        var aria2Secret = Settings.Get.DownloadClient.Aria2cSecret;

        if (!String.IsNullOrWhiteSpace(aria2Secret) && aria2Secret.Length > 5)
        {
            sensitiveValues.Add(aria2Secret);
        }

        var dsPassword = Settings.Get.DownloadClient.DownloadStationPassword;

        if (!String.IsNullOrWhiteSpace(dsPassword) && dsPassword.Length > 5)
        {
            sensitiveValues.Add(dsPassword);
        }

        var clientApiKey = Settings.Get.General.ApiKey;

        if (!String.IsNullOrWhiteSpace(clientApiKey) && clientApiKey.Length > 5)
        {
            sensitiveValues.Add(clientApiKey);
        }

        if (sensitiveValues.Count == 0)
        {
            return;
        }

        RedactMessageTemplate(logEvent, sensitiveValues);

        foreach (var sensitiveValue in sensitiveValues)
        {
            // Redact in properties
            var propertiesToUpdate = new List<LogEventProperty>();

            foreach (var property in logEvent.Properties)
            {
                if (property.Value is ScalarValue scalarValue && scalarValue.Value is String stringValue && stringValue.Contains(sensitiveValue))
                {
                    var newValue = stringValue.Replace(sensitiveValue, "*****");
                    propertiesToUpdate.Add(new(property.Key, new ScalarValue(newValue)));
                }
            }

            foreach (var property in propertiesToUpdate)
            {
                logEvent.AddOrUpdateProperty(property);
            }
        }
    }

    // An interpolated message has the values in its template, and Serilog renders from the template's tokens. The template
    // is cached and shared between events, so this event gets a new one instead of having the original changed.
    private static void RedactMessageTemplate(LogEvent logEvent, List<String> sensitiveValues)
    {
        var text = logEvent.MessageTemplate.Text;
        var redactedText = sensitiveValues.Aggregate(text, (current, sensitiveValue) => current.Replace(sensitiveValue, "*****"));

        if (redactedText != text)
        {
            MessageTemplateField.SetValue(logEvent, new MessageTemplateParser().Parse(redactedText));
        }
    }
}
