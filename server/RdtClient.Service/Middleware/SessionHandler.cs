using Microsoft.AspNetCore.Authorization;
using RdtClient.Data.Enums;
using RdtClient.Service.Services;

namespace RdtClient.Service.Middleware;

/// <summary>
///     For endpoints that read or change secrets and configuration: an API key is not enough, the caller needs a login session.
/// </summary>
public class SessionRequirement : IAuthorizationRequirement
{
}

public class SessionHandler(ISettings settings) : AuthorizationHandler<SessionRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SessionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated == true || settings.Current.General.AuthenticationType == AuthenticationType.None)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
