using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Services;

public interface IDirectDownloadCapabilityCache
{
    Task<DirectDownloadCapabilities> Get(CancellationToken cancellationToken);
    Task RefreshIfDue();
}

/// <summary>
///     Keeps the hoster list of the configured provider account in memory, so that third-party applications asking for
///     it do not cause one provider request each.
/// </summary>
public class DirectDownloadCapabilityCache(
    IServiceScopeFactory serviceScopeFactory,
    ISettings settings,
    ILogger<DirectDownloadCapabilityCache> logger,
    TimeProvider timeProvider) : IDirectDownloadCapabilityCache
{
    private static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxStaleAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefreshAhead = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(30);

    private readonly Lock _lock = new();

    private State? _state;

    public async Task<DirectDownloadCapabilities> Get(CancellationToken cancellationToken)
    {
        while (true)
        {
            State state;
            Task refresh;

            lock (_lock)
            {
                state = GetState();

                var now = timeProvider.GetUtcNow();
                state.LastRequested = now;

                if (!state.CanDiscover)
                {
                    return Build(state, now);
                }

                var usable = IsUsable(state, now);

                if ((usable && now < state.LastUpdated + TimeToLive) || state.RetryAt > now)
                {
                    return Build(state, now);
                }

                refresh = StartRefresh(state);

                if (usable)
                {
                    return Build(state, now);
                }
            }

            await refresh.WaitAsync(cancellationToken);

            lock (_lock)
            {
                // Otherwise the provider, account or key changed while waiting: start over.
                if (ReferenceEquals(_state, state) && state.Identity == GetIdentity() && (state.Hosters != null || state.Failure != null))
                {
                    return Build(state, timeProvider.GetUtcNow());
                }
            }
        }
    }

    public async Task RefreshIfDue()
    {
        Task refresh;

        lock (_lock)
        {
            var state = _state;
            var now = timeProvider.GetUtcNow();

            if (state is not { CanDiscover: true, LastUpdated: { } lastUpdated } ||
                state.Identity != GetIdentity() ||
                now - state.LastRequested > IdleAfter ||
                lastUpdated + TimeToLive - now >= RefreshAhead ||
                state.RetryAt > now)
            {
                return;
            }

            refresh = StartRefresh(state);
        }

        await refresh;
    }

    private Identity GetIdentity()
    {
        var provider = settings.Current.Provider;

        return new(provider.Provider, provider.ApiKey, provider.ApiHostname);
    }

    private State GetState()
    {
        var identity = GetIdentity();

        if (_state?.Identity == identity)
        {
            return _state;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<Torrents>().DebridClient;

        _state = new(identity, client.SupportsDirectDownloads, client.SupportsHosterDiscovery);

        return _state;
    }

    private Task StartRefresh(State state)
    {
        return state.Refresh ??= Task.Run(() => Refresh(state));
    }

    private async Task Refresh(State state)
    {
        DebridClientHosters? hosters = null;
        HosterDiscoveryError? error = null;
        TimeSpan? retryAfter = null;

        try
        {
            var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.Current.Provider.Timeout, 1, 30));

            // The request of one caller must not cancel a refresh that others are waiting for.
            using var timeoutSource = new CancellationTokenSource(timeout, timeProvider);
            await using var scope = serviceScopeFactory.CreateAsyncScope();

            var client = scope.ServiceProvider.GetRequiredService<Torrents>().DebridClient;

            // The client is picked from the current settings: never hand it the key of another account.
            lock (_lock)
            {
                if (state.Identity != GetIdentity())
                {
                    state.Refresh = null;

                    return;
                }
            }

            hosters = await client.GetHosters(state.Identity.ApiKey, state.Identity.ApiHostname, timeoutSource.Token);
        }
        catch (HosterDiscoveryException ex)
        {
            error = ex.Error;
            retryAfter = ex.RetryAfter;
        }
        catch (Exception)
        {
            // The exception is dropped on purpose: its message could hold the API key or account data.
            error = HosterDiscoveryError.Unavailable;
        }

        Boolean changed;

        lock (_lock)
        {
            state.Refresh = null;

            if (state.Identity != GetIdentity())
            {
                return;
            }

            var now = timeProvider.GetUtcNow();

            changed = state.Failure != error;
            state.Failure = error;

            if (error == null)
            {
                state.Hosters = hosters;
                state.LastUpdated = now;
                state.RetryAt = null;

                return;
            }

            // Clamped before the addition: a provider can ask for a date beyond what can be represented.
            var delay = retryAfter ?? FailureRetryDelay;
            state.RetryAt = now + TimeSpan.FromTicks(Math.Clamp(delay.Ticks, FailureRetryDelay.Ticks, MaxRetryDelay.Ticks));

            // The account data is no longer valid once the provider refuses the key.
            if (error is HosterDiscoveryError.AuthenticationFailed or HosterDiscoveryError.AccessDenied)
            {
                state.Hosters = null;
                state.LastUpdated = null;
            }
        }

        if (changed)
        {
            logger.LogWarning("Hoster discovery failed for {Provider}: {Error}", state.Identity.Provider, error);
        }
        else
        {
            logger.LogDebug("Hoster discovery failed for {Provider}: {Error}", state.Identity.Provider, error);
        }
    }

    private static Boolean IsUsable(State state, DateTimeOffset now)
    {
        return state.Hosters != null && now - state.LastUpdated < MaxStaleAge;
    }

    private static DirectDownloadCapabilities Build(State state, DateTimeOffset now)
    {
        var result = new DirectDownloadCapabilities
        {
            Provider = Enum.GetName(state.Identity.Provider) ?? "",
            DirectDownloadsSupported = state.DirectDownloadsSupported,
            HosterDiscoverySupported = state.HosterDiscoverySupported
        };

        if (state.CanDiscover)
        {
            result.RetryAtUtc = state.Failure == null ? null : state.RetryAt?.ToUniversalTime();

            if (IsUsable(state, now))
            {
                result.AccountSpecific = state.Hosters!.AccountSpecific;
                result.LastUpdatedUtc = state.LastUpdated?.ToUniversalTime();
                result.ExpiresAtUtc = result.LastUpdatedUtc + TimeToLive;
                result.Stale = now >= result.ExpiresAtUtc;
                result.Hosters = state.Hosters.Hosters.Select(Map).ToList();
                result.UnassignedDomains = [.. state.Hosters.UnassignedDomains];
            }
        }

        (result.Status, result.Reason) = GetStatus(state, result.Stale);

        return result;
    }

    private static (DirectDownloadStatus Status, String? Reason) GetStatus(State state, Boolean stale)
    {
        if (!state.Configured)
        {
            return (DirectDownloadStatus.NotConfigured, "No API key is configured for the debrid provider.");
        }

        if (!state.DirectDownloadsSupported)
        {
            return (DirectDownloadStatus.Unsupported, "Direct downloads are not supported with this provider.");
        }

        if (!state.HosterDiscoverySupported)
        {
            return (DirectDownloadStatus.DiscoveryUnsupported, "The supported hosters cannot be listed for this provider.");
        }

        return state.Failure switch
        {
            HosterDiscoveryError.AuthenticationFailed => (DirectDownloadStatus.AuthenticationFailed, "The provider rejected the API key."),
            HosterDiscoveryError.AccessDenied => (DirectDownloadStatus.AccessDenied, "The provider refused access for this account."),
            HosterDiscoveryError.RateLimited => (DirectDownloadStatus.RateLimited, "The provider rate limit was reached."),
            HosterDiscoveryError.Unavailable => (DirectDownloadStatus.ProviderUnavailable, "The provider could not be reached."),
            HosterDiscoveryError.InvalidResponse => (DirectDownloadStatus.ProviderUnavailable, "The provider returned a response that could not be understood."),
            _ => (DirectDownloadStatus.Available, stale ? "The hoster list has expired and is being refreshed." : null)
        };
    }

    private static DirectDownloadHoster Map(DebridClientHoster hoster)
    {
        var status = HosterStatus.Unknown;

        if (hoster.Operational == false)
        {
            status = HosterStatus.Unavailable;
        }
        else if (hoster.QuotaSufficient == false)
        {
            status = HosterStatus.QuotaExceeded;
        }
        else if (hoster.Operational == true)
        {
            status = HosterStatus.Available;
        }

        return new()
        {
            Name = hoster.Name,
            Type = hoster.Type,
            Domains = [.. hoster.Domains],
            Status = status,
            Operational = hoster.Operational,
            AccountAccessible = hoster.AccountAccessible,
            QuotaSufficient = hoster.QuotaSufficient,
            Note = hoster.Note,
            Limits = new()
            {
                LinksRemaining = hoster.LinksRemaining,
                TrafficRemainingBytes = hoster.TrafficRemainingBytes,
                MaxFileSizeBytes = hoster.MaxFileSizeBytes,
                SimultaneousDownloadsRemaining = hoster.SimultaneousDownloadsRemaining,
                Reset = hoster.QuotaReset
            }
        };
    }

    private sealed record Identity(Provider Provider, String ApiKey, String? ApiHostname)
    {
        // Never print the API key.
        public override String ToString()
        {
            return Provider.ToString();
        }
    }

    private sealed class State(Identity identity, Boolean directDownloadsSupported, Boolean hosterDiscoverySupported)
    {
        public Identity Identity { get; } = identity;
        public Boolean DirectDownloadsSupported { get; } = directDownloadsSupported;
        public Boolean HosterDiscoverySupported { get; } = hosterDiscoverySupported;
        public Boolean Configured => !String.IsNullOrWhiteSpace(Identity.ApiKey);
        public Boolean CanDiscover => Configured && DirectDownloadsSupported && HosterDiscoverySupported;

        public DebridClientHosters? Hosters { get; set; }
        public DateTimeOffset? LastUpdated { get; set; }
        public HosterDiscoveryError? Failure { get; set; }
        public DateTimeOffset? RetryAt { get; set; }
        public Task? Refresh { get; set; }
        public DateTimeOffset LastRequested { get; set; }
    }
}
