using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;
using RdtClient.Service.Test.Services.TorrentClients;

namespace RdtClient.Service.Test.Services;

public class DirectDownloadCapabilityCacheTest
{
    private const String SecretKey = "SECRET-KEY-1234567890";

    private readonly FakeProvider _fake = new();
    private readonly List<String> _logs = [];
    private readonly TestSettings _settings = ProviderClients.Settings(Provider.TorBox, "key-one");
    private readonly FakeTimeProvider _time = new();
    private Action _onTorrentsResolved = () => { };

    public DirectDownloadCapabilityCacheTest()
    {
        RespondWithHoster();
    }

    [Theory]
    [MemberData(nameof(AllProviders))]
    public async Task Get_EveryProvider_ReportsSupportMatrix(Provider provider)
    {
        // A new provider fails here until its support is decided.
        var supported = provider switch
        {
            Provider.RealDebrid or Provider.AllDebrid or Provider.DebridLink or Provider.TorBox => true,
            Provider.Premiumize or Provider.HIGHWAY => false,
            _ => throw new NotImplementedException($"Decide the direct download support of {provider}")
        };

        _settings.Current.Provider.Provider = provider;
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("{}", HttpStatusCode.InternalServerError));

        var result = await CreateCache().Get(CancellationToken.None);

        Assert.Equal(Enum.GetName(provider), result.Provider);
        Assert.Equal(supported, result.DirectDownloadsSupported);
        Assert.Equal(supported, result.HosterDiscoverySupported);
        Assert.Equal(supported ? DirectDownloadStatus.ProviderUnavailable : DirectDownloadStatus.Unsupported, result.Status);
        Assert.Equal(supported, _fake.Requests.Count > 0);
    }

    public static TheoryData<Provider> AllProviders()
    {
        return new(Enum.GetValues<Provider>());
    }

    [Theory]
    [InlineData(Provider.TorBox, true)]
    [InlineData(Provider.Premiumize, false)]
    public async Task Get_BlankApiKey_IsNotConfigured(Provider provider, Boolean supported)
    {
        _settings.Current.Provider.Provider = provider;
        _settings.Current.Provider.ApiKey = " ";

        var result = await CreateCache().Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.NotConfigured, result.Status);
        Assert.Equal(supported, result.DirectDownloadsSupported);
        Assert.Empty(_fake.Requests);
    }

    [Fact]
    public async Task Get_Fresh_ReturnsCachedDataWithoutRequest()
    {
        var cache = CreateCache();

        var first = await cache.Get(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(4));
        var second = await cache.Get(CancellationToken.None);

        Assert.Single(_fake.Requests);
        Assert.Equal(DirectDownloadStatus.Available, second.Status);
        Assert.Null(second.Reason);
        Assert.False(second.Stale);
        Assert.Equal(first.LastUpdatedUtc, second.LastUpdatedUtc);
        Assert.Equal(first.LastUpdatedUtc + TimeSpan.FromMinutes(5), second.ExpiresAtUtc);
        Assert.Equal(HosterStatus.Available, Assert.Single(second.Hosters).Status);
    }

    [Fact]
    public async Task Get_Expired_ReturnsStaleDataAndRefreshesInBackground()
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);

        var release = new TaskCompletionSource();
        _fake.Respond = async (_, _) =>
        {
            await release.Task;

            return HosterResponse("new");
        };

        _time.Advance(TimeSpan.FromMinutes(6));
        var stale = await cache.Get(CancellationToken.None);

        Assert.True(stale.Stale);
        Assert.Equal(DirectDownloadStatus.Available, stale.Status);
        Assert.NotNull(stale.Reason);
        Assert.Equal("key-one", Assert.Single(stale.Hosters).Name);

        var refresh = cache.RefreshIfDue();
        release.SetResult();
        await refresh;

        var fresh = await cache.Get(CancellationToken.None);

        Assert.False(fresh.Stale);
        Assert.Equal("new", Assert.Single(fresh.Hosters).Name);
        Assert.Equal(2, _fake.Requests.Count);
    }

    [Fact]
    public async Task Get_OlderThanMaxStale_DropsDataAndWaits()
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("{}", HttpStatusCode.InternalServerError));
        _time.Advance(TimeSpan.FromMinutes(61));

        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.ProviderUnavailable, result.Status);
        Assert.Empty(result.Hosters);
        Assert.Null(result.LastUpdatedUtc);
        Assert.False(result.Stale);
    }

    [Fact]
    public async Task Get_ConcurrentCallers_ShareOneFetch()
    {
        var release = new TaskCompletionSource();
        _fake.Respond = async (_, _) =>
        {
            await release.Task;

            return HosterResponse("shared");
        };

        var cache = CreateCache();
        var calls = Enumerable.Range(0, 20).Select(_ => cache.Get(CancellationToken.None)).ToList();
        release.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Single(_fake.Requests);
        Assert.All(results, m => Assert.Equal("shared", Assert.Single(m.Hosters).Name));
    }

    [Fact]
    public async Task Get_OneCallerCancels_OthersStillReceiveData()
    {
        var release = new TaskCompletionSource();
        _fake.Respond = async (_, _) =>
        {
            await release.Task;

            return HosterResponse("shared");
        };

        var cache = CreateCache();
        using var source = new CancellationTokenSource();
        var cancelled = cache.Get(source.Token);
        var other = cache.Get(CancellationToken.None);

        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult();

        Assert.Equal("shared", Assert.Single((await other).Hosters).Name);
        Assert.Single(_fake.Requests);
    }

    [Theory]
    [InlineData("Provider:ApiKey", "key-two")]
    [InlineData("Provider:ApiHostname", "api.example.test")]
    [InlineData("Provider:Provider", "DebridLink")]
    public async Task Get_AccountIdentityChanged_FetchesAgain(String setting, String value)
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("{}", HttpStatusCode.InternalServerError));

        await _settings.Update(setting, value);
        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.ProviderUnavailable, result.Status);
        Assert.Empty(result.Hosters);
        Assert.True(_fake.Requests.Count > 1);
    }

    [Fact]
    public async Task Get_KeyChangedDuringFetch_NeverServesTheOldAccount()
    {
        var release = new TaskCompletionSource();
        _fake.Respond = async (request, _) =>
        {
            var key = request.Headers.Authorization!.Parameter!;

            if (key == "key-one")
            {
                await release.Task;
            }

            return HosterResponse(key);
        };

        var cache = CreateCache();
        var first = cache.Get(CancellationToken.None);

        // The request of the first key has to be in flight before the key changes.
        while (_fake.Requests.Count == 0)
        {
            await Task.Yield();
        }

        await _settings.Update("Provider:ApiKey", "key-two");
        var second = await cache.Get(CancellationToken.None);
        release.SetResult();

        Assert.Equal("key-two", Assert.Single(second.Hosters).Name);
        Assert.Equal("key-two", Assert.Single((await first).Hosters).Name);
        Assert.Equal("key-two", Assert.Single((await cache.Get(CancellationToken.None)).Hosters).Name);
        Assert.Equal(2, _fake.Requests.Count);
    }

    [Fact]
    public async Task Get_RateLimited_WaitsForRetryAfter()
    {
        _fake.Respond = (_, _) =>
        {
            var response = FakeProvider.Json("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(600));

            return Task.FromResult(response);
        };

        var cache = CreateCache();
        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.RateLimited, result.Status);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(600), result.RetryAtUtc);

        _time.Advance(TimeSpan.FromSeconds(599));
        await cache.Get(CancellationToken.None);
        Assert.Single(_fake.Requests);

        RespondWithHoster();
        _time.Advance(TimeSpan.FromSeconds(2));
        var recovered = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.Available, recovered.Status);
        Assert.Null(recovered.RetryAtUtc);
        Assert.Equal(2, _fake.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_ExtremeRetryAfter_IsCappedAtOneHour(Boolean date)
    {
        _fake.Respond = (_, _) =>
        {
            var response = FakeProvider.Json("{}", HttpStatusCode.TooManyRequests);

            response.Headers.RetryAfter = date
                ? new(new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero))
                : new(TimeSpan.FromSeconds(Int32.MaxValue));

            return Task.FromResult(response);
        };

        var cache = CreateCache();
        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.RateLimited, result.Status);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromHours(1), result.RetryAtUtc);

        RespondWithHoster();
        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        Assert.Equal(DirectDownloadStatus.Available, (await cache.Get(CancellationToken.None)).Status);
        Assert.Equal(2, _fake.Requests.Count);
    }

    [Fact]
    public async Task Get_KeyChangesWhileRequesting_EveryCallKeepsTheCapturedKey()
    {
        _settings.Current.Provider.Provider = Provider.DebridLink;

        // Changes the key before the second call of the same refresh is sent.
        _fake.Respond = (_, _) =>
        {
            _settings.Current.Provider.ApiKey = "key-two";

            return Task.FromResult(FakeProvider.Json("""{"success":true,"value":[]}"""));
        };

        await CreateCache().Get(CancellationToken.None);

        Assert.Equal(["Bearer key-one", "Bearer key-one", "Bearer key-two", "Bearer key-two"], _fake.Requests.Select(m => m.Authorization));
    }

    [Fact]
    public async Task Get_ProviderChangesBeforeTheClientIsPicked_SendsNoRequestWithTheOldKey()
    {
        var resolved = 0;

        _onTorrentsResolved = () =>
        {
            // The first resolution reads the support flags, the second one picks the client of the refresh.
            if (++resolved == 2)
            {
                _settings.Current.Provider.Provider = Provider.DebridLink;
                _settings.Current.Provider.ApiKey = "key-two";
            }
        };

        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("""{"success":true,"value":[]}"""));

        var result = await CreateCache().Get(CancellationToken.None);

        Assert.Equal("DebridLink", result.Provider);
        Assert.NotEmpty(_fake.Requests);

        Assert.All(_fake.Requests,
                   m =>
                   {
                       Assert.Equal("Bearer key-two", m.Authorization);
                       Assert.Contains("debrid-link", m.Url);
                   });
    }

    [Fact]
    public async Task Get_RefreshFails_KeepsStaleHosters()
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("not json"));
        _time.Advance(TimeSpan.FromMinutes(6));
        await cache.Get(CancellationToken.None);
        await cache.RefreshIfDue();

        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(DirectDownloadStatus.ProviderUnavailable, result.Status);
        Assert.True(result.Stale);
        Assert.Single(result.Hosters);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(60), result.RetryAtUtc);
        Assert.Equal(2, _fake.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, DirectDownloadStatus.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, DirectDownloadStatus.AccessDenied)]
    public async Task Get_AccountRejected_DropsData(HttpStatusCode statusCode, DirectDownloadStatus expected)
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("{}", statusCode));
        _time.Advance(TimeSpan.FromMinutes(6));
        await cache.Get(CancellationToken.None);
        await cache.RefreshIfDue();

        var result = await cache.Get(CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Hosters);
        Assert.Null(result.LastUpdatedUtc);
    }

    [Fact]
    public async Task Get_ProviderDoesNotAnswer_TimesOutAsUnavailable()
    {
        var entered = new TaskCompletionSource();
        _fake.Respond = async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);

            return HosterResponse("never");
        };

        var call = CreateCache().Get(CancellationToken.None);
        await entered.Task;
        _time.Advance(TimeSpan.FromSeconds(_settings.Current.Provider.Timeout));

        Assert.Equal(DirectDownloadStatus.ProviderUnavailable, (await call).Status);
    }

    [Fact]
    public async Task RefreshIfDue_NeverRequested_DoesNothing()
    {
        await CreateCache().RefreshIfDue();

        Assert.Empty(_fake.Requests);
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4.5, 2)]
    [InlineData(31, 1)]
    public async Task RefreshIfDue_AfterRequest_RefreshesOnlyNearExpiryAndWhileInUse(Double minutes, Int32 expectedRequests)
    {
        var cache = CreateCache();
        await cache.Get(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(minutes));

        await cache.RefreshIfDue();

        Assert.Equal(expectedRequests, _fake.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":false,"error":"BAD_TOKEN","detail":"SECRET-KEY-1234567890"}""")]
    [InlineData(HttpStatusCode.InternalServerError, "SECRET-KEY-1234567890")]
    [InlineData(HttpStatusCode.OK, "SECRET-KEY-1234567890")]
    public async Task Get_ProviderEchoesTheKey_ResponseAndLogsDoNotContainIt(HttpStatusCode statusCode, String body)
    {
        _settings.Current.Provider.ApiKey = SecretKey;
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json(body, statusCode));

        var result = await CreateCache().Get(CancellationToken.None);

        Assert.DoesNotContain(SecretKey, JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        Assert.NotEmpty(_logs);
        Assert.All(_logs, m => Assert.DoesNotContain(SecretKey, m));
    }

    private DirectDownloadCapabilityCache CreateCache()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            _onTorrentsResolved();

            return ProviderClients.CreateTorrents(_settings, _fake, logs: _logs);
        });

        return new(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                   _settings,
                   new ListLogger<DirectDownloadCapabilityCache>(_logs),
                   _time);
    }

    /// <summary>
    ///     Answers with one TorBox hoster named after the API key of the request.
    /// </summary>
    private void RespondWithHoster()
    {
        _fake.Respond = (request, _) => Task.FromResult(HosterResponse(request.Headers.Authorization!.Parameter!));
    }

    private static HttpResponseMessage HosterResponse(String name)
    {
        return FakeProvider.Json($$"""{"success":true,"data":[{"name":"{{name}}","domains":["example.test"],"status":true}]}""");
    }

    /// <summary>
    ///     A clock that only moves when told to, including the timers behind the cancellation timeouts.
    /// </summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, Object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);

            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan time)
        {
            _now += time;

            List<FakeTimer> due;

            lock (_timers)
            {
                due = _timers.Where(m => m.DueAt <= _now).ToList();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class FakeTimer(FakeTimeProvider provider, TimerCallback callback, Object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; private set; }

            public Boolean Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : provider.GetUtcNow() + dueTime;

                return true;
            }

            public void Fire()
            {
                DueAt = null;
                callback(state);
            }

            public void Dispose()
            {
                DueAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();

                return ValueTask.CompletedTask;
            }
        }
    }
}
