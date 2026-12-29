using System.Net;
using System.Text.Json;
using RdtClient.Service.Helpers;
using RdtClient.Service.Test.Services.TorrentClients;

namespace RdtClient.Service.Test.Helpers;

public class HosterDiscoveryTest
{
    private readonly FakeProvider _fake = new();

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HosterDiscoveryError.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, HosterDiscoveryError.AccessDenied)]
    [InlineData(HttpStatusCode.TooManyRequests, HosterDiscoveryError.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, HosterDiscoveryError.Unavailable)]
    public async Task GetJson_ErrorStatus_MapsErrorWithoutResponseBody(HttpStatusCode statusCode, HosterDiscoveryError expected)
    {
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json("<html>private body</html>", statusCode));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.Equal(expected, exception.Error);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("private body", exception.ToString());
        Assert.DoesNotContain("example.test", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, HosterDiscoveryError.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HosterDiscoveryError.Unavailable)]
    public async Task GetJson_RetryAfterSeconds_IsKept(HttpStatusCode statusCode, HosterDiscoveryError expected)
    {
        _fake.Respond = (_, _) =>
        {
            var response = FakeProvider.Json("{}", statusCode);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(90));

            return Task.FromResult(response);
        };

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.Equal(expected, exception.Error);
        Assert.Equal(TimeSpan.FromSeconds(90), exception.RetryAfter);
    }

    [Fact]
    public async Task GetJson_RetryAfterDate_IsConvertedToDelay()
    {
        _fake.Respond = (_, _) =>
        {
            var response = FakeProvider.Json("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddMinutes(10));

            return Task.FromResult(response);
        };

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.InRange(exception.RetryAfter!.Value, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html></html>")]
    [InlineData("{\"truncated\":")]
    public async Task GetJson_InvalidJson_ThrowsInvalidResponse(String body)
    {
        _fake.Respond = (_, _) => Task.FromResult(FakeProvider.Json(body));

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.Equal(HosterDiscoveryError.InvalidResponse, exception.Error);
    }

    [Fact]
    public async Task GetJson_ConnectionFailure_ThrowsUnavailable()
    {
        _fake.Respond = (_, _) => throw new HttpRequestException("https://example.test/private");

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.Equal(HosterDiscoveryError.Unavailable, exception.Error);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task GetJson_ClientTimeout_ThrowsUnavailable()
    {
        _fake.Respond = (_, _) => throw new TaskCanceledException();

        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson());

        Assert.Equal(HosterDiscoveryError.Unavailable, exception.Error);
    }

    [Fact]
    public async Task GetJson_CallerCancels_ThrowsOperationCanceled()
    {
        using var source = new CancellationTokenSource();

        _fake.Respond = async (_, token) =>
        {
            await source.CancelAsync();
            token.ThrowIfCancellationRequested();

            return FakeProvider.Json("{}");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetJson(source.Token));
    }

    [Fact]
    public async Task GetJson_BlankApiKey_ThrowsWithoutRequest()
    {
        var exception = await Assert.ThrowsAsync<HosterDiscoveryException>(() => GetJson(apiKey: " "));

        Assert.Equal(HosterDiscoveryError.AuthenticationFailed, exception.Error);
        Assert.Empty(_fake.Requests);
    }

    [Theory]
    [InlineData("""{"v":5}""", 5L)]
    [InlineData("""{"v":"7"}""", 7L)]
    [InlineData("""{"v":1.9}""", 1L)]
    [InlineData("""{"v":null}""", null)]
    [InlineData("""{"v":"many"}""", null)]
    [InlineData("""{"v":1e40}""", null)]
    [InlineData("""{}""", null)]
    public void GetInt64_LenientInput_ReturnsNumberOrNull(String json, Int64? expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(expected, HosterDiscovery.GetInt64(document.RootElement, "v"));
    }

    private Task<JsonElement> GetJson(CancellationToken cancellationToken = default, String apiKey = "test-api-key")
    {
        return HosterDiscovery.GetJson(_fake, apiKey, "https://example.test/hosters", _ => null, cancellationToken);
    }
}
