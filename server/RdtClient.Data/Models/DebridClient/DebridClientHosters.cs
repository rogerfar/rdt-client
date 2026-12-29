namespace RdtClient.Data.Models.DebridClient;

public class DebridClientHosters
{
    /// <summary>
    ///     The information reflects the configured account, not only the public catalog of the provider.
    /// </summary>
    public Boolean AccountSpecific { get; set; }

    public IList<DebridClientHoster> Hosters { get; set; } = [];

    /// <summary>
    ///     Supported domains the provider does not attribute to a hoster.
    /// </summary>
    public IList<String> UnassignedDomains { get; set; } = [];
}
