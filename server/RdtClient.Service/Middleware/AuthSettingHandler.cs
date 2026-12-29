using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using RdtClient.Data.Enums;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;

namespace RdtClient.Service.Middleware;

public class AuthSettingRequirement : IAuthorizationRequirement
{
}

public class AuthSettingHandler(IHttpContextAccessor httpContextAccessor, ISettings settings) : AuthorizationHandler<AuthSettingRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AuthSettingRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            context.Succeed(requirement);
        }

        if (settings.Current.General.AuthenticationType == AuthenticationType.None)
        {
            context.Succeed(requirement);
        }

        var request = httpContextAccessor.HttpContext?.Request;

        if (request != null && ApiKeyHelper.HasValidHeader(request, settings.Current.General.ApiKey))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
