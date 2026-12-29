using System.Text.Json.Serialization;

namespace RdtClient.Data.Enums;

[JsonConverter(typeof(JsonStringEnumConverter<DirectDownloadStatus>))]
public enum DirectDownloadStatus
{
    [JsonStringEnumMemberName("available")]
    Available,

    [JsonStringEnumMemberName("unsupported")]
    Unsupported,

    [JsonStringEnumMemberName("discovery_unsupported")]
    DiscoveryUnsupported,

    [JsonStringEnumMemberName("not_configured")]
    NotConfigured,

    [JsonStringEnumMemberName("authentication_failed")]
    AuthenticationFailed,

    [JsonStringEnumMemberName("access_denied")]
    AccessDenied,

    [JsonStringEnumMemberName("rate_limited")]
    RateLimited,

    [JsonStringEnumMemberName("provider_unavailable")]
    ProviderUnavailable
}
