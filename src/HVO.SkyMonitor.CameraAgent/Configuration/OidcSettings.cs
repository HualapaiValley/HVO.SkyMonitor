using System.Security.Claims;

namespace HVO.SkyMonitor.CameraAgent.Configuration;

internal sealed class OidcSettings
{
    public string Authority { get; init; } = "";
    public string? MetadataAddress { get; init; }
    public string ClientId { get; init; } = "";
    public string? ClientSecretFile { get; init; }
    public string? ClientSecret { get; init; }
    public string CallbackPath { get; init; } = "/signin-oidc";
    public string SignedOutCallbackPath { get; init; } = "/signout-callback-oidc";
    public bool RequireHttpsMetadata { get; init; } = true;
    public string RoleClaimType { get; init; } = "roles";
    public string NameClaimType { get; init; } = "preferred_username";
    public string AdminRole { get; init; } = "Admin";
    public string ViewerRole { get; init; } = "Viewer";
    public string? ApiAudience { get; init; }

    public bool BrowserEnabled => !string.IsNullOrWhiteSpace(ClientId);
    public bool ApiEnabled => !string.IsNullOrWhiteSpace(ApiAudience);

    public static OidcSettings Load(IConfiguration configuration)
    {
        OidcSettings settings;
        try
        {
            settings = configuration.GetSection("Oidc").Get<OidcSettings>() ?? new();
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("Oidc settings contain an invalid value.");
        }

        if (!settings.BrowserEnabled && !settings.ApiEnabled)
            return settings;

        if (!settings.IsProviderUri(settings.Authority))
            throw new InvalidOperationException("Oidc:Authority requires an absolute issuer URL with the configured transport security.");
        if (!string.IsNullOrWhiteSpace(settings.MetadataAddress) && !settings.IsProviderUri(settings.MetadataAddress))
            throw new InvalidOperationException("Oidc:MetadataAddress requires an absolute discovery URL with the configured transport security.");
        if (!IsIdentifier(settings.RoleClaimType) || !IsIdentifier(settings.NameClaimType) || !IsIdentifier(settings.AdminRole)
            || settings.RoleClaimType is "sub" or "iss" or "scope" or "scp" or ClaimTypes.NameIdentifier
            || settings.NameClaimType is "scope" or "scp" or ClaimTypes.NameIdentifier
            || string.Equals(settings.RoleClaimType, settings.NameClaimType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Oidc role and name claim types and the admin role must be non-empty identifiers.");
        if (!string.IsNullOrWhiteSpace(settings.ViewerRole) &&
            (!IsIdentifier(settings.ViewerRole) ||
             string.Equals(settings.ViewerRole, settings.AdminRole, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Oidc:ViewerRole must be blank or an identifier distinct from Oidc:AdminRole.");
        if (settings.ApiEnabled && !IsIdentifier(settings.ApiAudience!))
            throw new InvalidOperationException("Oidc:ApiAudience must be a non-empty audience identifier.");
        if (settings.BrowserEnabled)
        {
            if (settings.ClientId == settings.ApiAudience)
                throw new InvalidOperationException("Oidc:ApiAudience must differ from the browser client ID.");
            if (!IsIdentifier(settings.ClientId))
                throw new InvalidOperationException("Oidc:ClientId must be a non-empty client identifier.");
            if (!IsCallbackPath(settings.CallbackPath) || !IsCallbackPath(settings.SignedOutCallbackPath)
                || string.Equals(settings.CallbackPath, settings.SignedOutCallbackPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Oidc callback paths must be distinct local paths without queries or fragments.");
        }

        return settings;
    }

    public string LoadClientSecret()
        => !string.IsNullOrWhiteSpace(ClientSecretFile)
            ? OidcSecretFile.Read(ClientSecretFile)
            : !string.IsNullOrWhiteSpace(ClientSecret)
                ? ClientSecret
                : throw new InvalidOperationException("Configure Oidc:ClientSecretFile or Oidc:ClientSecret.");

    private bool IsProviderUri(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
            && (uri.Scheme == Uri.UriSchemeHttps || !RequireHttpsMetadata && uri.Scheme == Uri.UriSchemeHttp)
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static bool IsIdentifier(string value)
        => value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static bool IsCallbackPath(string path)
        => path.Length > 1 && path[0] == '/' && path[1] != '/'
            && !path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && path.IndexOfAny(['\\', '?', '#', '%']) < 0
            && !path.Split('/').Any(segment => segment is "." or "..")
            && !new PathString(path).StartsWithSegments("/auth")
            && !new PathString(path).StartsWithSegments("/api")
            && !new PathString(path).StartsWithSegments("/Account")
            && !new PathString(path).StartsWithSegments("/_blazor")
            && !new PathString(path).StartsWithSegments("/alive")
            && !new PathString(path).StartsWithSegments("/health");
}
