using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace HVO.SkyMonitor.CameraAgent.Authentication;

internal static class CameraAgentOidcAuthentication
{
    internal const string CookieScheme = "HvoOidcCookie";
    internal const string OidcScheme = OpenIdConnectDefaults.AuthenticationScheme;
    internal const string ApiScheme = "HvoKeycloakBearer";
    private const string BrowserScheme = "CameraAgentBrowser";
    private static readonly TimeSpan BackchannelTimeout = TimeSpan.FromSeconds(10);

    internal static void AddCameraAgentOidc(this AuthenticationBuilder authentication, OidcSettings settings)
    {
        authentication.Services.AddSingleton(settings);
        if (settings.BrowserEnabled || settings.ApiEnabled)
            authentication.Services.AddSingleton<IAuthorizationHandler, CameraAgentOidcAuthorizationHandler>();

        if (settings.BrowserEnabled)
        {
            var secret = settings.LoadClientSecret();
            authentication.Services.Configure<AuthenticationOptions>(options => options.DefaultAuthenticateScheme = BrowserScheme);
            authentication.AddScheme<AuthenticationSchemeOptions, CameraAgentBrowserAuthenticationHandler>(BrowserScheme, _ => { });
            authentication.AddCookie(CookieScheme, options =>
            {
                options.Cookie.Name = "__Host-SkyMonitor.Oidc";
                options.Cookie.Path = "/";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.SlidingExpiration = false;
                options.Events.OnValidatePrincipal = context =>
                {
                    if (context.Principal is not { } principal || !IsBrowser(principal)
                        || principal.FindFirst("iss")?.Value != settings.Authority
                        || context.Properties.ExpiresUtc is not { } expiresUtc
                        || expiresUtc <= context.Options.TimeProvider!.GetUtcNow())
                    {
                        context.RejectPrincipal();
                    }
                    else
                    {
                        // The circuit retains the identity but has no access to the cookie ticket.
                        // Carry the expiry from the authenticated ticket, independent of provider claims.
                        ((ClaimsIdentity)principal.Identity!).BootstrapContext = expiresUtc;
                    }
                    return Task.CompletedTask;
                };
            });
            authentication.AddOpenIdConnect(OidcScheme, options =>
            {
                options.SignInScheme = CookieScheme;
                options.SignOutScheme = CookieScheme;
                options.Authority = settings.Authority;
                options.MetadataAddress = MetadataAddress(settings);
                options.ClientId = settings.ClientId;
                options.ClientSecret = secret;
                options.CallbackPath = settings.CallbackPath;
                options.SignedOutCallbackPath = settings.SignedOutCallbackPath;
                options.RemoteSignOutPath = PathString.Empty;
                options.RequireHttpsMetadata = settings.RequireHttpsMetadata;
                options.BackchannelTimeout = BackchannelTimeout;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.SaveTokens = false;
                options.MapInboundClaims = false;
                options.UseTokenLifetime = true;
                options.ClaimActions.Clear();
                options.TokenValidationParameters = TokenValidation(settings, CookieScheme);
                options.Events.OnTokenValidated = context =>
                {
                    if (CreatePrincipal(context.Principal, settings, CookieScheme) is { } principal)
                        context.Principal = principal;
                    else
                        context.Fail("A subject is required.");

                    return Task.CompletedTask;
                };
                options.Events.OnTicketReceived = context => context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                options.Events.OnRedirectToIdentityProviderForSignOut = context =>
                {
                    context.ProtocolMessage.ClientId = settings.ClientId;
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = async context =>
                {
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("HVO sign-in could not be completed.", context.HttpContext.RequestAborted);
                };
            });
        }

        if (settings.ApiEnabled)
        {
            authentication.AddJwtBearer(ApiScheme, options =>
            {
                options.Authority = settings.Authority;
                if (MetadataAddress(settings) is { } metadataAddress)
                    options.MetadataAddress = metadataAddress;
                options.Audience = settings.ApiAudience;
                options.RequireHttpsMetadata = settings.RequireHttpsMetadata;
                options.BackchannelTimeout = BackchannelTimeout;
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = TokenValidation(settings, ApiScheme);
                options.TokenValidationParameters.ValidAudience = settings.ApiAudience;
                options.TokenValidationParameters.IgnoreTrailingSlashWhenValidatingAudience = false;
                options.TokenValidationParameters.ValidateIssuerSigningKey = true;
                options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                options.Events.OnAuthenticationFailed = context =>
                {
                    context.Fail("The bearer token could not be validated.");
                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = context =>
                {
                    if (CreatePrincipal(context.Principal, settings, ApiScheme) is { } principal)
                        context.Principal = principal;
                    else
                        context.Fail("A subject is required.");

                    return Task.CompletedTask;
                };
            });
        }
    }

    internal static bool IsBrowser(ClaimsPrincipal principal) => IsIdentity(principal, CookieScheme);
    internal static DateTimeOffset? GetBrowserTicketExpiry(ClaimsPrincipal principal)
        => (principal.Identity as ClaimsIdentity)?.BootstrapContext is DateTimeOffset expiry ? expiry : null;

    internal static bool IsValidBrowserSession(ClaimsPrincipal principal, OidcSettings settings, DateTimeOffset now)
        => settings.BrowserEnabled && principal.FindFirst("iss")?.Value == settings.Authority
            && GetBrowserTicketExpiry(principal) is { } expiry && expiry > now;

    internal static bool IsBearer(ClaimsPrincipal principal) => IsIdentity(principal, ApiScheme);

    internal static bool IsAdmin(ClaimsPrincipal principal, OidcSettings settings)
        => principal.HasClaim(claim => claim.Type == settings.RoleClaimType && claim.Value == settings.AdminRole);

    internal static bool IsViewer(ClaimsPrincipal principal, OidcSettings settings)
        => IsBrowser(principal) && !string.IsNullOrWhiteSpace(settings.ViewerRole)
            && !IsAdmin(principal, settings)
            && principal.HasClaim(claim => claim.Type == settings.RoleClaimType && claim.Value == settings.ViewerRole);

    internal static bool HasScope(ClaimsPrincipal principal, string scope)
    {
        var claimType = principal.HasClaim(claim => claim.Type == "scope") ? "scope" : "scp";
        return principal.Claims.Where(claim => claim.Type == claimType)
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(scope, StringComparer.Ordinal);
    }

    internal static string? GetActor(ClaimsPrincipal principal)
    {
        if (!IsBrowser(principal) && !IsBearer(principal))
            return null;

        var issuer = principal.FindFirst("iss")?.Value;
        var subject = principal.FindFirst("sub")?.Value;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer}\n{subject}"));
        return (IsBrowser(principal) ? "oidc:" : "jwt:") + Convert.ToHexStringLower(hash);
    }

    private static bool IsIdentity(ClaimsPrincipal principal, string scheme)
        => principal.Identity?.AuthenticationType == scheme && principal.Identities.Take(2).Count() == 1;

    private static string? MetadataAddress(OidcSettings settings)
        => string.IsNullOrWhiteSpace(settings.MetadataAddress) ? null : settings.MetadataAddress;

    private static TokenValidationParameters TokenValidation(OidcSettings settings, string scheme)
        => new()
        {
            AuthenticationType = scheme,
            NameClaimType = settings.NameClaimType,
            RoleClaimType = settings.RoleClaimType,
            RequireSignedTokens = true,
            ValidateIssuer = true,
            ValidIssuer = settings.Authority,
            IssuerValidator = (issuer, _, _) => string.Equals(issuer, settings.Authority, StringComparison.Ordinal)
                ? issuer
                : throw new SecurityTokenInvalidIssuerException("The token issuer is invalid."),
            ValidateAudience = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };

    private static ClaimsPrincipal? CreatePrincipal(ClaimsPrincipal? source, OidcSettings settings, string scheme)
    {
        var subjects = source?.Claims.Where(claim => claim.Type == "sub").Take(2).ToArray();
        if (subjects is not [var subject] || string.IsNullOrWhiteSpace(subject.Value))
            return null;

        var identity = new ClaimsIdentity(scheme, settings.NameClaimType, settings.RoleClaimType);
        identity.AddClaim(new Claim("iss", settings.Authority));
        identity.AddClaim(new Claim("sub", subject.Value));
        identity.AddClaims(source!.Claims.Where(claim => claim.Type == settings.RoleClaimType));
        if (scheme == ApiScheme)
            identity.AddClaims(source.Claims.Where(claim => claim.Type is "scope" or "scp"));

        // Keep the provider identity separate from local Identity user IDs and security stamps.
        var name = new[] { settings.NameClaimType, "name", "sub" }
            .Select(type => source.Claims.FirstOrDefault(claim => claim.Type == type)?.Value)
            .First(value => !string.IsNullOrWhiteSpace(value));
        if (settings.NameClaimType is not ("sub" or "iss"))
            identity.AddClaim(new Claim(settings.NameClaimType, name!));
        return new ClaimsPrincipal(identity);
    }
}

internal sealed class CameraAgentBrowserAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var local = await Context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        return local.Succeeded ? local : await Context.AuthenticateAsync(CameraAgentOidcAuthentication.CookieScheme);
    }
}
