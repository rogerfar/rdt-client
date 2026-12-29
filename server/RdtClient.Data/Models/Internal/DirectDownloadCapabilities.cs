using RdtClient.Data.Enums;

namespace RdtClient.Data.Models.Internal;

public class DirectDownloadCapabilities
{
    public String Provider { get; set; } = "";
    public Boolean DirectDownloadsSupported { get; set; }
    public Boolean HosterDiscoverySupported { get; set; }
    public Boolean AccountSpecific { get; set; }
    public DirectDownloadStatus Status { get; set; }
    public String? Reason { get; set; }
    public DateTimeOffset? LastUpdatedUtc { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? RetryAtUtc { get; set; }
    public Boolean Stale { get; set; }
    public IList<DirectDownloadHoster> Hosters { get; set; } = [];
    public IList<String> UnassignedDomains { get; set; } = [];
}

public class DirectDownloadHoster
{
    public String Name { get; set; } = "";
    public String? Type { get; set; }
    public IList<String> Domains { get; set; } = [];
    public HosterStatus Status { get; set; }
    public Boolean? Operational { get; set; }
    public Boolean? AccountAccessible { get; set; }
    public Boolean? QuotaSufficient { get; set; }
    public String? Note { get; set; }
    public DirectDownloadHosterLimits Limits { get; set; } = new();
}

public class DirectDownloadHosterLimits
{
    public Int64? LinksRemaining { get; set; }
    public Int64? TrafficRemainingBytes { get; set; }
    public Int64? MaxFileSizeBytes { get; set; }
    public Int64? SimultaneousDownloadsRemaining { get; set; }
    public String? Reset { get; set; }
}
