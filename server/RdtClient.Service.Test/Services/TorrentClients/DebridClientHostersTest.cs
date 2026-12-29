using System.Net;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.DebridClients;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class DebridClientHostersTest
{
    private const String RealDebridStatus = """
                                            {
                                              "1fichier.com": {"id":"1f","name":"1Fichier","supported":1,"status":"up","competitors_status":{}},
                                              "rapidgator.net": {"id":"rg","name":"Rapidgator","supported":true,"status":"down"},
                                              "katfile.com": {"id":"kf","name":"Katfile","supported":1},
                                              "nitroflare.com": {"id":"nf","name":"Nitroflare","supported":1,"status":"up"},
                                              "competitor.example": {"id":"cp","name":"Competitor","supported":0,"status":"up","competitors_status":{"other":{"status":"up"}}},
                                              "dead.example": {"id":"dd","name":"Dead","supported":1,"status":"unsupported"},
                                              "broken.example": "not an object"
                                            }
                                            """;

    private const String RealDebridTraffic = """
                                             {
                                               "1fichier.com": {"left":1000,"bytes":5,"links":1,"limit":10,"type":"gigabytes","extra":0,"reset":"daily"},
                                               "rapidgator.net": {"left":0,"type":"links","extra":0,"reset":"weekly"},
                                               "katfile.com": {"left":"3","type":"links"}
                                             }
                                             """;

    private const String RealDebridDomains = """["1fichier.com","rapidgator.net","rg.to","competitor.example","dead.example","RG.to"," ","alterupload.com"]""";

    private const String AllDebridHosts = """
                                          {"status":"success","data":{"hosts":{
                                            "1fichier":{"name":"1fichier","type":"premium","domains":["1Fichier.com","megadl.fr","1fichier.com",""],"status":true},
                                            "rapidgator":{"name":"rapidgator","type":"premium","domains":["rapidgator.net","rg.to"],"status":false,"quota":0,"quotaMax":10,"quotaType":"nb_download"},
                                            "uploady":{"name":"uploady","type":"free","domains":["uploady.io"],"quota":2500,"quotaMax":5000,"quotaType":"traffic","limitSimuDl":2},
                                            "broken":[]
                                          },"streams":{},"redirectors":{}}}
                                          """;

    private const String DebridLinkHosts = """
                                           {"success":true,"value":[
                                             {"name":"1fichier","type":"host","status":1,"isFree":false,"domains":["1fichier.com","megadl.fr"]},
                                             {"name":"clicknupload","type":"host","status":0,"domains":["clicknupload.link","clicknupload.link"]},
                                             {"name":"ddl","type":"host","domains":["ddl.to"]},
                                             {"type":"host","status":1}
                                           ]}
                                           """;

    private const String DebridLinkLimits = """
                                            {"success":true,"value":{
                                              "usagePercent":{"current":10,"value":100},
                                              "hosters":[
                                                {"name":"1Fichier","daySize":{"current":100,"value":1000},"dayCount":{"current":2,"value":50}},
                                                {"name":"clicknupload","daySize":{"current":200,"value":100},"dayCount":{"current":0,"value":50}}
                                              ]
                                            }}
                                            """;

    private const String TorBoxHosters = """
                                         {"success":true,"error":null,"detail":"ok","data":[
                                           {"id":1,"name":"Rapidgator","domains":["rapidgator.net","rg.to"],"status":false,"type":"hoster","note":null,
                                            "daily_link_limit":5,"daily_link_used":1,"daily_bandwidth_limit":1000,"daily_bandwidth_used":0,"per_link_size_limit":2048},
                                           {"id":2,"name":"1Fichier","domains":["1fichier.com"],"status":true,"type":"hoster","note":"Slow",
                                            "daily_link_limit":50,"daily_link_used":50,"daily_bandwidth_limit":0,"daily_bandwidth_used":0,"per_link_size_limit":0},
                                           {"id":3,"name":"Stream","domains":["stream.example"],"status":true,"type":"stream",
                                            "daily_link_limit":0,"daily_link_used":9,"daily_bandwidth_limit":0,"daily_bandwidth_used":9},
                                           {"id":4,"name":"Bare","domains":["bare.example"]},
                                           42
                                         ]}
                                         """;

    private readonly FakeProvider _fake = new();

    [Fact]
    public async Task GetHosters_RealDebrid_ReportsStatusQuotasAndUnassignedDomains()
    {
        _fake.RespondByPath(("/hosts/status", RealDebridStatus), ("/traffic", RealDebridTraffic), ("/hosts/domains", RealDebridDomains));

        var result = await GetHosters(Provider.RealDebrid);

        Assert.True(result.AccountSpecific);
        Assert.Equal(["1Fichier", "Rapidgator", "Katfile", "Nitroflare"], result.Hosters.Select(m => m.Name));
        Assert.Equal(["rg.to", "alterupload.com"], result.UnassignedDomains);

        var fichier = result.Hosters[0];
        Assert.Equal(["1fichier.com"], fichier.Domains);
        Assert.True(fichier.Operational);
        Assert.True(fichier.QuotaSufficient);
        Assert.Equal(1000, fichier.TrafficRemainingBytes);
        Assert.Null(fichier.LinksRemaining);
        Assert.Equal("daily", fichier.QuotaReset);
        Assert.Null(fichier.AccountAccessible);

        var rapidgator = result.Hosters[1];
        Assert.False(rapidgator.Operational);
        Assert.False(rapidgator.QuotaSufficient);
        Assert.Equal(0, rapidgator.LinksRemaining);
        Assert.Null(rapidgator.TrafficRemainingBytes);

        Assert.Null(result.Hosters[2].Operational);
        Assert.Equal(3, result.Hosters[2].LinksRemaining);
        Assert.Null(result.Hosters[3].QuotaSufficient);
    }

    [Theory]
    [InlineData(null, "https://api.real-debrid.com/rest/1.0/hosts/status")]
    [InlineData("  ", "https://api.real-debrid.com/rest/1.0/hosts/status")]
    [InlineData("api.example.test", "https://api.example.test/rest/1.0/hosts/status")]
    public async Task GetHosters_RealDebridHostname_UsesConfiguredOrDefaultHost(String? hostname, String expected)
    {
        _fake.RespondByPath(("/hosts/status", "{}"));
        var settings = ProviderClients.Settings(Provider.RealDebrid);
        settings.Current.Provider.ApiHostname = hostname;

        var result = await ProviderClients.Create(Provider.RealDebrid, _fake, settings).GetHosters(settings.Current.Provider.ApiKey, settings.Current.Provider.ApiHostname, CancellationToken.None);

        Assert.Empty(result.Hosters);
        Assert.False(result.AccountSpecific);
        Assert.Contains(_fake.Requests, m => m.Url == expected);
    }

    [Fact]
    public async Task GetHosters_RealDebridOptionalCallsFail_LeavesDataUnknown()
    {
        _fake.RespondByPath(("/hosts/status", RealDebridStatus));

        var result = await GetHosters(Provider.RealDebrid);

        Assert.False(result.AccountSpecific);
        Assert.Equal(4, result.Hosters.Count);
        Assert.All(result.Hosters, m => Assert.Null(m.QuotaSufficient));
        Assert.Empty(result.UnassignedDomains);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":"too_many_requests","error_code":34}""", HosterDiscoveryError.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"bad_token","error_code":8}""", HosterDiscoveryError.AuthenticationFailed)]
    public async Task GetHosters_RealDebridOptionalCallRejected_Throws(HttpStatusCode statusCode, String body, HosterDiscoveryError expected)
    {
        _fake.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/traffic", StringComparison.Ordinal)
                                                            ? FakeProvider.Json(body, statusCode)
                                                            : FakeProvider.Json("{}"));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(Provider.RealDebrid));

        Assert.Equal(expected, exception.Error);
    }

    [Fact]
    public async Task GetHosters_RealDebridCooldownActive_ThrowsWithoutRequest()
    {
        var coordinator = new Mock<IRateLimitCoordinator>();
        coordinator.Setup(m => m.GetRemainingCooldown("api.real-debrid.com")).Returns(TimeSpan.FromMinutes(3));
        var client = ProviderClients.Create(Provider.RealDebrid, _fake, ProviderClients.Settings(Provider.RealDebrid), coordinator.Object);

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => client.GetHosters("test-api-key", null, CancellationToken.None));

        Assert.Equal(HosterDiscoveryError.RateLimited, exception.Error);
        Assert.Equal(TimeSpan.FromMinutes(3), exception.RetryAfter);
        Assert.Empty(_fake.Requests);
        coordinator.Verify(m => m.UpdateCooldown(It.IsAny<String>(), It.IsAny<TimeSpan>()), Times.Never);
    }

    [Fact]
    public async Task GetHosters_AllDebrid_ReportsStatusAndQuotas()
    {
        _fake.RespondByPath(("/v4.1/user/hosts", AllDebridHosts));

        var result = await GetHosters(Provider.AllDebrid);

        Assert.True(result.AccountSpecific);
        Assert.Equal(["1fichier", "rapidgator", "uploady"], result.Hosters.Select(m => m.Name));
        Assert.Null(result.Hosters[0].AccountAccessible);
        Assert.Null(result.Hosters[1].AccountAccessible);
        Assert.True(result.Hosters[2].AccountAccessible);

        Assert.Equal(["1fichier.com", "megadl.fr"], result.Hosters[0].Domains);
        Assert.True(result.Hosters[0].Operational);
        Assert.Null(result.Hosters[0].QuotaSufficient);
        Assert.Null(result.Hosters[0].LinksRemaining);

        Assert.False(result.Hosters[1].Operational);
        Assert.False(result.Hosters[1].QuotaSufficient);
        Assert.Equal(0, result.Hosters[1].LinksRemaining);

        Assert.Null(result.Hosters[2].Operational);
        Assert.True(result.Hosters[2].QuotaSufficient);
        Assert.Equal(2_500_000_000, result.Hosters[2].TrafficRemainingBytes);
        Assert.Equal(2, result.Hosters[2].SimultaneousDownloadsRemaining);
    }

    [Fact]
    public async Task GetHosters_AllDebridEmptyHostsArray_ReturnsNoHosters()
    {
        _fake.RespondByPath(("/v4.1/user/hosts", """{"status":"success","data":{"hosts":[]}}"""));

        Assert.Empty((await GetHosters(Provider.AllDebrid)).Hosters);
    }

    [Fact]
    public async Task GetHosters_DebridLink_ReportsStatusAndQuotas()
    {
        _fake.RespondByPath(("/downloader/hosts", DebridLinkHosts), ("/downloader/limits/all", DebridLinkLimits));

        var result = await GetHosters(Provider.DebridLink);

        Assert.True(result.AccountSpecific);
        Assert.Equal(["1fichier", "clicknupload", "ddl"], result.Hosters.Select(m => m.Name));

        Assert.True(result.Hosters[0].Operational);
        Assert.True(result.Hosters[0].QuotaSufficient);
        Assert.Equal(48, result.Hosters[0].LinksRemaining);
        Assert.Equal(900, result.Hosters[0].TrafficRemainingBytes);

        Assert.False(result.Hosters[1].Operational);
        Assert.Equal(["clicknupload.link"], result.Hosters[1].Domains);
        Assert.False(result.Hosters[1].QuotaSufficient);
        Assert.Equal(0, result.Hosters[1].TrafficRemainingBytes);

        Assert.Null(result.Hosters[2].Operational);
        Assert.Null(result.Hosters[2].QuotaSufficient);
    }

    [Fact]
    public async Task GetHosters_DebridLinkAccountUsageExhausted_MarksEveryQuotaInsufficient()
    {
        _fake.RespondByPath(("/downloader/hosts", DebridLinkHosts),
                            ("/downloader/limits/all", """{"success":true,"value":{"usagePercent":{"current":100,"value":100},"hosters":[]}}"""));

        var result = await GetHosters(Provider.DebridLink);

        Assert.All(result.Hosters, m => Assert.False(m.QuotaSufficient));
    }

    [Fact]
    public async Task GetHosters_DebridLinkLimitsFail_LeavesQuotasUnknown()
    {
        _fake.RespondByPath(("/downloader/hosts", DebridLinkHosts));

        var result = await GetHosters(Provider.DebridLink);

        Assert.False(result.AccountSpecific);
        Assert.All(result.Hosters, m => Assert.Null(m.QuotaSufficient));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GetHosters_DebridLinkLimitWithoutValue_IsUnknown(Int32 value)
    {
        var limits = $$$"""{"success":true,"value":{"hosters":[{"name":"1fichier","daySize":{"current":0,"value":{{{value}}}},"dayCount":{"current":3,"value":{{{value}}}}}]}}""";
        _fake.RespondByPath(("/downloader/hosts", DebridLinkHosts), ("/downloader/limits/all", limits));

        var result = await GetHosters(Provider.DebridLink);

        Assert.Null(result.Hosters[0].LinksRemaining);
        Assert.Null(result.Hosters[0].TrafficRemainingBytes);
        Assert.Null(result.Hosters[0].QuotaSufficient);
    }

    [Theory]
    [InlineData(null, 3600)]
    [InlineData(90, 90)]
    public async Task GetHosters_DebridLinkFloodDetected_WaitsForTheBanUnlessTold(Int32? retryAfterSeconds, Int32 expectedSeconds)
    {
        _fake.Respond = (_, _) => Task.FromResult(Response("""{"success":false,"error":"floodDetected"}""", HttpStatusCode.OK, retryAfterSeconds));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(Provider.DebridLink));

        Assert.Equal(HosterDiscoveryError.RateLimited, exception.Error);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), exception.RetryAfter);
    }

    [Theory]
    [InlineData(Provider.DebridLink, "/downloader/limits/all")]
    [InlineData(Provider.RealDebrid, "/traffic")]
    [InlineData(Provider.RealDebrid, "/hosts/domains")]
    public async Task GetHosters_RequiredCallFailsAndOptionalIsRateLimited_ThrowsRateLimited(Provider provider, String optionalPath)
    {
        RespondByCall(optionalPath, () => Response("{}", HttpStatusCode.TooManyRequests, 600));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(provider));

        Assert.Equal(HosterDiscoveryError.RateLimited, exception.Error);
        Assert.Equal(TimeSpan.FromSeconds(600), exception.RetryAfter);
    }

    [Theory]
    [InlineData(Provider.DebridLink, "/downloader/limits/all")]
    [InlineData(Provider.RealDebrid, "/traffic")]
    public async Task GetHosters_RequiredCallFailsAndOptionalIsUnauthorized_ThrowsAuthenticationFailed(Provider provider, String optionalPath)
    {
        RespondByCall(optionalPath, () => Response("{}", HttpStatusCode.Unauthorized));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(provider));

        Assert.Equal(HosterDiscoveryError.AuthenticationFailed, exception.Error);
    }

    [Fact]
    public async Task GetHosters_SeveralRateLimits_ThrowsTheLongest()
    {
        _fake.Respond = (request, _) => Task.FromResult(Response("{}",
                                                                 HttpStatusCode.TooManyRequests,
                                                                 request.RequestUri!.AbsolutePath.EndsWith("/traffic", StringComparison.Ordinal) ? 900 : 30));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(Provider.RealDebrid));

        Assert.Equal(TimeSpan.FromSeconds(900), exception.RetryAfter);
    }

    [Fact]
    public async Task GetHosters_Cancelled_ThrowsOperationCanceled()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        _fake.Respond = (_, token) => Task.FromCanceled<HttpResponseMessage>(token);
        var client = ProviderClients.Create(Provider.DebridLink, _fake, ProviderClients.Settings(Provider.DebridLink));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetHosters("test-api-key", null, source.Token));
    }

    [Fact]
    public async Task GetHosters_TorBox_ReportsStatusAndQuotas()
    {
        _fake.RespondByPath(("/v1/api/webdl/hosters", TorBoxHosters));

        var result = await GetHosters(Provider.TorBox);

        Assert.True(result.AccountSpecific);
        Assert.Equal(["Rapidgator", "1Fichier", "Stream", "Bare"], result.Hosters.Select(m => m.Name));

        var rapidgator = result.Hosters[0];
        Assert.False(rapidgator.Operational);
        Assert.True(rapidgator.QuotaSufficient);
        Assert.Equal(4, rapidgator.LinksRemaining);
        Assert.Equal(1000, rapidgator.TrafficRemainingBytes);
        Assert.Equal(2048, rapidgator.MaxFileSizeBytes);

        var exhausted = result.Hosters[1];
        Assert.True(exhausted.Operational);
        Assert.False(exhausted.QuotaSufficient);
        Assert.Equal(0, exhausted.LinksRemaining);
        Assert.Null(exhausted.TrafficRemainingBytes);
        Assert.Null(exhausted.MaxFileSizeBytes);
        Assert.Equal("Slow", exhausted.Note);

        var unlimited = result.Hosters[2];
        Assert.Equal("stream", unlimited.Type);
        Assert.True(unlimited.QuotaSufficient);
        Assert.Null(unlimited.LinksRemaining);
        Assert.Null(unlimited.TrafficRemainingBytes);

        var bare = result.Hosters[3];
        Assert.Null(bare.Operational);
        Assert.Null(bare.QuotaSufficient);
        Assert.Null(bare.AccountAccessible);
    }

    [Theory]
    [InlineData(Provider.RealDebrid)]
    [InlineData(Provider.AllDebrid)]
    [InlineData(Provider.DebridLink)]
    [InlineData(Provider.TorBox)]
    public async Task GetHosters_WrongShape_ThrowsInvalidResponse(Provider provider)
    {
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("[1]"));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(provider));

        Assert.Equal(HosterDiscoveryError.InvalidResponse, exception.Error);
    }

    [Theory]
    [InlineData(Provider.RealDebrid)]
    [InlineData(Provider.AllDebrid)]
    [InlineData(Provider.DebridLink)]
    [InlineData(Provider.TorBox)]
    public async Task GetHosters_AnyProvider_SendsGetWithBearerAndKeyOutsideUrl(Provider provider)
    {
        await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(provider));

        Assert.NotEmpty(_fake.Requests);

        Assert.All(_fake.Requests,
                   m =>
                   {
                       Assert.Equal(HttpMethod.Get, m.Method);
                       Assert.Equal("Bearer test-api-key", m.Authorization);
                       Assert.DoesNotContain("test-api-key", m.Url);
                   });
    }

    [Theory]
    [InlineData(Provider.RealDebrid, HttpStatusCode.Unauthorized, """{"error":"bad_token","error_code":8}""", HosterDiscoveryError.AuthenticationFailed)]
    [InlineData(Provider.RealDebrid, HttpStatusCode.Forbidden, """{"error":"permission_denied","error_code":9}""", HosterDiscoveryError.AccessDenied)]
    [InlineData(Provider.RealDebrid, HttpStatusCode.ServiceUnavailable, """{"error":"slow_down","error_code":5}""", HosterDiscoveryError.RateLimited)]
    [InlineData(Provider.AllDebrid, HttpStatusCode.OK, """{"status":"error","error":{"code":"AUTH_BAD_APIKEY","message":"m"}}""", HosterDiscoveryError.AuthenticationFailed)]
    [InlineData(Provider.AllDebrid, HttpStatusCode.OK, """{"status":"error","error":{"code":"AUTH_BLOCKED","message":"m"}}""", HosterDiscoveryError.AccessDenied)]
    [InlineData(Provider.AllDebrid, HttpStatusCode.OK, """{"status":"error","error":{"code":"MAINTENANCE","message":"m"}}""", HosterDiscoveryError.Unavailable)]
    [InlineData(Provider.DebridLink, HttpStatusCode.Unauthorized, """{"success":false,"error":"badToken"}""", HosterDiscoveryError.AuthenticationFailed)]
    [InlineData(Provider.DebridLink, HttpStatusCode.BadRequest, """{"success":false,"error":"unverifiedEmail"}""", HosterDiscoveryError.AccessDenied)]
    [InlineData(Provider.DebridLink, HttpStatusCode.OK, """{"success":false,"error":"floodDetected"}""", HosterDiscoveryError.RateLimited)]
    [InlineData(Provider.TorBox, HttpStatusCode.Unauthorized, """{"success":false,"error":"BAD_TOKEN","detail":"d","data":null}""", HosterDiscoveryError.AuthenticationFailed)]
    [InlineData(Provider.TorBox, HttpStatusCode.BadRequest, """{"success":false,"error":"PLAN_RESTRICTED_FEATURE"}""", HosterDiscoveryError.AccessDenied)]
    [InlineData(Provider.TorBox, HttpStatusCode.TooManyRequests, """{"success":false,"error":"SOMETHING_NEW"}""", HosterDiscoveryError.RateLimited)]
    public async Task GetHosters_ProviderError_MapsCode(Provider provider, HttpStatusCode statusCode, String body, HosterDiscoveryError expected)
    {
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json(body, statusCode));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetHosters(provider));

        Assert.Equal(expected, exception.Error);
    }

    private Task<DebridClientHosters> GetHosters(Provider provider)
    {
        var client = ProviderClients.Create(provider, _fake, ProviderClients.Settings(provider));

        return client.GetHosters("test-api-key", null, CancellationToken.None);
    }

    /// <summary>
    ///     Answers the call ending in <paramref name="path" /> with <paramref name="response" /> and fails all others.
    /// </summary>
    private void RespondByCall(String path, Func<HttpResponseMessage> response)
    {
        _fake.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith(path, StringComparison.Ordinal)
                                                            ? response()
                                                            : Response("{}", HttpStatusCode.ServiceUnavailable));
    }

    private static HttpResponseMessage Response(String body, HttpStatusCode statusCode, Int32? retryAfterSeconds = null)
    {
        var response = FakeProvider.Json(body, statusCode);

        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        }

        return response;
    }
}
