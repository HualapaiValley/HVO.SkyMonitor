using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace HVO.SkyMonitor.CameraAgent.Components.Account;

internal sealed class IdentityRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory,
        IOptions<IdentityOptions> options,
        OidcSettings oidc,
        TimeProvider clock)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval
    {
        get
        {
            var state = GetAuthenticationStateAsync();
            if (state.IsCompletedSuccessfully && CameraAgentOidcAuthentication.IsBrowser(state.Result.User))
            {
                var expiry = CameraAgentOidcAuthentication.GetBrowserTicketExpiry(state.Result.User);
                var remaining = expiry.GetValueOrDefault() - clock.GetUtcNow();
                // Wake at the ticket boundary and cap the delay to account for changes to the host clock.
                return TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 1, 5_000));
            }

            return TimeSpan.FromMinutes(30);
        }
    }

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
        => ValidatePrincipalAsync(authenticationState.User);

    internal async Task<bool> ValidatePrincipalAsync(ClaimsPrincipal principal)
    {
        if (CameraAgentOidcAuthentication.IsBrowser(principal))
            return CameraAgentOidcAuthentication.IsValidBrowserSession(principal, oidc, clock.GetUtcNow());

        // Get the user manager from a new scope to ensure it fetches fresh data
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await ValidateSecurityStampAsync(userManager, principal);
    }

    private async Task<bool> ValidateSecurityStampAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
        {
            return false;
        }
        else if (!userManager.SupportsUserSecurityStamp)
        {
            return false;
        }
        else
        {
            var principalStamp = principal.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
            var userStamp = await userManager.GetSecurityStampAsync(user);
            return principalStamp == userStamp;
        }
    }
}
