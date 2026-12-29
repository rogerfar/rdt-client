namespace RdtClient.Service.Helpers;

public enum HosterDiscoveryError
{
    AuthenticationFailed,
    AccessDenied,
    RateLimited,
    Unavailable,
    InvalidResponse
}

/// <summary>
///     A failed hoster discovery call. The message is fixed: it never carries the response, the URL or an inner
///     exception, any of which could hold the API key or account data.
/// </summary>
public class HosterDiscoveryException(HosterDiscoveryError error, TimeSpan? retryAfter = null) : Exception($"Hoster discovery failed: {error}")
{
    public HosterDiscoveryError Error { get; } = error;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
