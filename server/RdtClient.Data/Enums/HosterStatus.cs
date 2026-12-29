using System.Text.Json.Serialization;

namespace RdtClient.Data.Enums;

[JsonConverter(typeof(JsonStringEnumConverter<HosterStatus>))]
public enum HosterStatus
{
    [JsonStringEnumMemberName("available")]
    Available,

    [JsonStringEnumMemberName("unavailable")]
    Unavailable,

    [JsonStringEnumMemberName("unknown")]
    Unknown,

    [JsonStringEnumMemberName("quota_exceeded")]
    QuotaExceeded
}
