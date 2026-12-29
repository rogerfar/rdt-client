using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Service.Middleware;
using RdtClient.Web.Controllers;

namespace RdtClient.Web.Test.Controllers;

public class ApiKeyAuthorizationTest
{
    private readonly DefaultHttpContext _httpContext = new();
    private readonly TestSettings _settings = new();

    [Theory]
    [InlineData("X-Api-Key", "")]
    [InlineData("Authorization", "Bearer ")]
    public async Task AuthSetting_ValidKey_SucceedsWithoutSigningIn(String header, String prefix)
    {
        var apiKey = await Generate();
        _httpContext.Request.Headers[header] = prefix + apiKey;

        var context = await AuthSetting();

        Assert.True(context.HasSucceeded);
        Assert.False(context.User.Identity?.IsAuthenticated == true);
        Assert.Equal(0, _httpContext.Response.Headers.SetCookie.Count);
    }

    [Fact]
    public async Task AuthSetting_NoKeyConfigured_Refuses()
    {
        _httpContext.Request.Headers["X-Api-Key"] = "anything";
        _httpContext.Request.Headers.Authorization = "Bearer ";

        Assert.False((await AuthSetting()).HasSucceeded);
    }

    [Fact]
    public async Task AuthSetting_OldKeyAfterRegenerationOrRemoval_Refuses()
    {
        var oldKey = await Generate();
        var newKey = await Generate();
        _httpContext.Request.Headers["X-Api-Key"] = oldKey;

        Assert.False((await AuthSetting()).HasSucceeded);

        _httpContext.Request.Headers["X-Api-Key"] = newKey;
        Assert.True((await AuthSetting()).HasSucceeded);

        await Controller().RemoveApiKey();

        Assert.Null(_settings.Current.General.ApiKey);
        Assert.False((await AuthSetting()).HasSucceeded);
    }

    [Fact]
    public async Task Session_ValidKeyOnly_Refuses()
    {
        _httpContext.Request.Headers["X-Api-Key"] = await Generate();

        Assert.False((await Session(new())).HasSucceeded);
    }

    [Fact]
    public async Task Session_CookieUser_Succeeds()
    {
        Assert.True((await Session(new(new ClaimsIdentity("Cookies")))).HasSucceeded);
    }

    [Fact]
    public async Task Session_AuthenticationNone_Succeeds()
    {
        _settings.Current.General.AuthenticationType = AuthenticationType.None;

        Assert.True((await Session(new())).HasSucceeded);
    }

    [Fact]
    public async Task GenerateApiKey_SavesAndReturnsTheKey()
    {
        var apiKey = await Generate();

        Assert.Matches("^[0-9a-f]{32}$", apiKey);
        Assert.Equal(apiKey, _settings.Current.General.ApiKey);
    }

    [Fact]
    public void SettingsController_RequiresASession()
    {
        var policies = typeof(SettingsController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Select(m => m.Policy);

        Assert.Equal(["Session"], policies);
        Assert.DoesNotContain(typeof(SettingsController).GetMethods(), m => m.IsDefined(typeof(AllowAnonymousAttribute), true));
    }

    [Theory]
    [InlineData(nameof(AuthController.SetupProvider))]
    [InlineData(nameof(AuthController.Update))]
    public void AuthController_ConfigurationEndpoints_RequireASession(String method)
    {
        var attribute = typeof(AuthController).GetMethod(method)!.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single();

        Assert.Equal("Session", attribute.Policy);
    }

    private SettingsController Controller()
    {
        return new(_settings, null!);
    }

    private async Task<String> Generate()
    {
        var result = Assert.IsType<OkObjectResult>(await Controller().GenerateApiKey());

        return (String)result.Value!.GetType().GetProperty("apiKey")!.GetValue(result.Value)!;
    }

    private async Task<AuthorizationHandlerContext> AuthSetting()
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(m => m.HttpContext).Returns(_httpContext);

        var context = new AuthorizationHandlerContext([new AuthSettingRequirement()], new(), null);
        await new AuthSettingHandler(accessor.Object, _settings).HandleAsync(context);

        return context;
    }

    private async Task<AuthorizationHandlerContext> Session(ClaimsPrincipal user)
    {
        var context = new AuthorizationHandlerContext([new SessionRequirement()], user, null);
        await new SessionHandler(_settings).HandleAsync(context);

        return context;
    }
}
