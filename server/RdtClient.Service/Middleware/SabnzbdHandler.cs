using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using RdtClient.Data.Enums;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;

namespace RdtClient.Service.Middleware;

public class SabnzbdRequirement : IAuthorizationRequirement
{
}

public class SabnzbdHandler(Authentication authentication, IHttpContextAccessor httpContextAccessor, ISettings settings) : AuthorizationHandler<SabnzbdRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, SabnzbdRequirement requirement)
    {
        var httpContext = httpContextAccessor.HttpContext;

        if (context.User.Identity?.IsAuthenticated == true)
        {
            context.Succeed(requirement);

            return;
        }

        if (settings.Current.General.AuthenticationType == AuthenticationType.None)
        {
            context.Succeed(requirement);

            return;
        }

        if (httpContext != null)
        {
            var request = httpContext.Request;

            String? GetParam(String name)
            {
                var value = request.Query[name].ToString();

                if (String.IsNullOrWhiteSpace(value) && request.HasFormContentType)
                {
                    value = request.Form[name].ToString();
                }

                return value;
            }

            var apiKey = GetParam("apikey");

            if (ApiKeyHelper.IsValid(settings.Current.General.ApiKey, apiKey))
            {
                context.Succeed(requirement);

                return;
            }

            var maUsername = GetParam("ma_username");
            var maPassword = GetParam("ma_password");

            if (!String.IsNullOrWhiteSpace(maUsername) && !String.IsNullOrWhiteSpace(maPassword))
            {
                var loginResult = await authentication.Login(maUsername, maPassword);

                if (loginResult.Succeeded)
                {
                    context.Succeed(requirement);

                    return;
                }

                // Invalid credentials provided
                context.Fail();

                return;
            }

            if (ApiKeyHelper.HasValidHeader(request, settings.Current.General.ApiKey))
            {
                context.Succeed(requirement);

                return;
            }

            if (!String.IsNullOrWhiteSpace(apiKey))
            {
                var separatorIndex = apiKey.IndexOf(':');

                if (separatorIndex <= 0 || separatorIndex == apiKey.Length - 1)
                {
                    context.Fail();

                    return;
                }

                var username = apiKey[..separatorIndex];
                var password = apiKey[(separatorIndex + 1)..];

                var loginResult = await authentication.Login(username, password);

                if (loginResult.Succeeded)
                {
                    context.Succeed(requirement);

                    return;
                }

                context.Fail();

                return;
            }

            // Authentication required but missing credentials
            context.Fail();
        }
    }
}
