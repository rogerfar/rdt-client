using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Middleware;
using RdtClient.Service.Services;
using RdtClient.Web.Controllers;

namespace RdtClient.Web.Test.Controllers;

public class CapabilitiesControllerTest : IAsyncLifetime
{
    private const String Url = "/Api/Capabilities/DirectDownloads";

    private readonly Mock<IDirectDownloadCapabilityCache> _cache = new();
    private readonly TestSettings _settings = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _settings.Current.General.AuthenticationType = AuthenticationType.UserNamePassword;

        _cache.Setup(m => m.Get(It.IsAny<CancellationToken>()))
              .ReturnsAsync(new DirectDownloadCapabilities
              {
                  Provider = "TorBox",
                  DirectDownloadsSupported = true,
                  HosterDiscoverySupported = true,
                  Status = DirectDownloadStatus.RateLimited,
                  Hosters =
                  [
                      new()
                      {
                          Name = "Rapidgator",
                          Domains = ["rapidgator.net"],
                          Status = HosterStatus.QuotaExceeded
                      }
                  ]
              });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(CapabilitiesController).Assembly);

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
               .AddCookie(options => options.Events.OnRedirectToLogin = context =>
               {
                   context.Response.StatusCode = StatusCodes.Status401Unauthorized;

                   return Task.CompletedTask;
               });

        builder.Services.AddAuthorizationBuilder()
               .AddPolicy("AuthSetting", policy => policy.Requirements.Add(new AuthSettingRequirement()));

        builder.Services.AddScoped<IAuthorizationHandler, AuthSettingHandler>();
        builder.Services.AddSingleton<ISettings>(_settings);
        builder.Services.AddSingleton(_cache.Object);

        _app = builder.Build();
        _app.UseMiddleware<AuthorizeMiddleware>();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();

        _app.MapGet("/test-login",
                    context => context.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "user")],
                                                                                          CookieAuthenticationDefaults.AuthenticationScheme))));

        await _app.StartAsync();

        _client = new()
        {
            BaseAddress = new(_app.Urls.First())
        };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task DirectDownloads_Anonymous_IsRejected()
    {
        var response = await _client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        _cache.Verify(m => m.Get(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DirectDownloads_SignedIn_ReturnsCapabilities()
    {
        // The default handler of HttpClient keeps the session cookie.
        await _client.GetAsync("/test-login");

        var response = await _client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DirectDownloads_AuthenticationDisabled_ReturnsSpecifiedJson()
    {
        _settings.Current.General.AuthenticationType = AuthenticationType.None;

        var response = await _client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(["provider", "directDownloadsSupported", "hosterDiscoverySupported", "accountSpecific", "status", "reason", "lastUpdatedUtc", "expiresAtUtc", "retryAtUtc", "stale", "hosters", "unassignedDomains"],
                     root.EnumerateObject().Select(m => m.Name));

        Assert.Equal("rate_limited", root.GetProperty("status").GetString());

        var hoster = root.GetProperty("hosters")[0];

        Assert.Equal(["name", "type", "domains", "status", "operational", "accountAccessible", "quotaSufficient", "note", "limits"],
                     hoster.EnumerateObject().Select(m => m.Name));

        Assert.Equal("quota_exceeded", hoster.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, hoster.GetProperty("operational").ValueKind);

        Assert.Equal(["linksRemaining", "trafficRemainingBytes", "maxFileSizeBytes", "simultaneousDownloadsRemaining", "reset"],
                     hoster.GetProperty("limits").EnumerateObject().Select(m => m.Name));
    }

    [Fact]
    public void Statuses_Serialized_AreSnakeCase()
    {
        Assert.Equal("""["available","unsupported","discovery_unsupported","not_configured","authentication_failed","access_denied","rate_limited","provider_unavailable"]""",
                     JsonSerializer.Serialize(Enum.GetValues<DirectDownloadStatus>()));

        Assert.Equal("""["available","unavailable","unknown","quota_exceeded"]""", JsonSerializer.Serialize(Enum.GetValues<HosterStatus>()));
    }
}
