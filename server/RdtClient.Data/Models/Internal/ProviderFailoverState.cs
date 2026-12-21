using System.Text.Json;
using System.Text.Json.Serialization;
using RdtClient.Data.Enums;

namespace RdtClient.Data.Models.Internal;

/// <summary>
///     Which providers a torrent has been tried on, stored as JSON in <see cref="Data.Torrent.ProviderFailover" />.
/// </summary>
public class ProviderFailoverState
{
    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    /// <summary>
    ///     The provider was chosen for this torrent, it never moves to another provider.
    /// </summary>
    public Boolean Pinned { get; set; }

    /// <summary>
    ///     Providers that did not have the torrent cached.
    /// </summary>
    public List<Provider> NotCached { get; set; } = [];

    /// <summary>
    ///     Providers that stalled or reported an error for the torrent.
    /// </summary>
    public List<Provider> Failed { get; set; } = [];

    public static ProviderFailoverState Parse(String? value)
    {
        if (String.IsNullOrWhiteSpace(value))
        {
            return new();
        }

        try
        {
            return JsonSerializer.Deserialize<ProviderFailoverState>(value, JsonSerializerOptions) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public String Serialize()
    {
        return JsonSerializer.Serialize(this, JsonSerializerOptions);
    }

    /// <summary>
    ///     The provider to use next: the first provider by priority that has not been tried yet, or when every provider has been
    ///     tried without a cached copy, the first one that has not failed, to download it there.
    /// </summary>
    /// <returns>The provider, or null when every provider failed.</returns>
    public Provider? Next(IList<Provider> enabledProviders)
    {
        var untried = enabledProviders.Where(m => !NotCached.Contains(m) && !Failed.Contains(m)).ToList();

        if (untried.Count > 0)
        {
            return untried[0];
        }

        var notFailed = enabledProviders.Where(m => !Failed.Contains(m)).ToList();

        return notFailed.Count > 0 ? notFailed[0] : null;
    }
}
