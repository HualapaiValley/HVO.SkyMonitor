using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Authorization;

internal sealed class CameraAgentOidcAuthorizationHandler(OidcSettings settings, TimeProvider clock) : IAuthorizationHandler
{
    public Task HandleAsync(AuthorizationHandlerContext context)
    {
        var user = context.User;
        var browser = CameraAgentOidcAuthentication.IsBrowser(user)
            && CameraAgentOidcAuthentication.IsValidBrowserSession(user, settings, clock.GetUtcNow());
        var bearer = CameraAgentOidcAuthentication.IsBearer(user) && context.Resource is HttpContext httpContext
            && CameraAgentApiKeyAuthenticationMiddleware.AllowsMachineBearer(httpContext);
        if (!browser && !bearer)
            return Task.CompletedTask;

        var admin = CameraAgentOidcAuthentication.IsAdmin(user, settings);
        var viewer = browser && CameraAgentOidcAuthentication.IsViewer(user, settings);
        var authorizedCredential = false;
        foreach (var requirement in context.PendingRequirements.OfType<CredentialRequirement>().ToArray())
        {
            var scope = requirement.ApiKeyAccess switch
            {
                ApiKeyAccessLevel.Read => "hvo:sky:read",
                ApiKeyAccessLevel.ReadWrite => "hvo:sky:write",
                _ => null
            };
            if ((browser && admin) || (viewer && requirement == CredentialRequirement.ReadAccess) ||
                bearer && scope is not null &&
                (admin || CameraAgentOidcAuthentication.HasScope(user, scope)))
            {
                context.Succeed(requirement);
                authorizedCredential = true;
            }
        }

        // Only an admitted Keycloak credential substitutes for a local owner's identity and password state.
        if (authorizedCredential)
        {
            foreach (var requirement in context.PendingRequirements.OfType<SiteOwnerRequirement>().ToArray())
                context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
