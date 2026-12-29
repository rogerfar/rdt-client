namespace RdtClient.Data.Models.DebridClient;

/// <summary>
///     A file host as reported by a debrid provider. A <c>null</c> value means the provider does not tell.
/// </summary>
public class DebridClientHoster
{
    public String Name { get; set; } = "";
    public String? Type { get; set; }
    public IList<String> Domains { get; set; } = [];
    public Boolean? Operational { get; set; }
    public Boolean? AccountAccessible { get; set; }
    public Boolean? QuotaSufficient { get; set; }
    public String? Note { get; set; }
    public Int64? LinksRemaining { get; set; }
    public Int64? TrafficRemainingBytes { get; set; }
    public Int64? MaxFileSizeBytes { get; set; }
    public Int64? SimultaneousDownloadsRemaining { get; set; }
    public String? QuotaReset { get; set; }
}
