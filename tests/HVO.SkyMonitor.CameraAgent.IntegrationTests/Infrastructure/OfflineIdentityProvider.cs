using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;

/// <summary>Keycloak protocol endpoints carried entirely by an in-process backchannel.</summary>
internal sealed class OfflineIdentityProvider : HttpMessageHandler
{
    internal const string Issuer = "https://idp.invalid/realms/hvo";
    internal const string Discovery = Issuer + "/.well-known/openid-configuration";
    internal const string Audience = "https://cameraagent.invalid/api";
    internal const string ClientId = "hvo-skymonitor";
    private const string ClientSecret = "fixture-only-oidc";
    private readonly RSA rsa = RSA.Create(2048);
    private readonly RsaSecurityKey key;
    private IDictionary<string, StringValues>? pendingAuthorization;
    private bool admin;
    private bool viewer;
    private int requests;

    public OfflineIdentityProvider() => key = new RsaSecurityKey(rsa) { KeyId = "fixture-rsa" };

    internal bool IsDown { get; set; }
    internal int Requests => Volatile.Read(ref requests);

    internal static Dictionary<string, string?> Settings() => new()
    {
        ["Oidc:Authority"] = Issuer,
        ["Oidc:MetadataAddress"] = Discovery,
        ["Oidc:ClientId"] = ClientId,
        ["Oidc:ClientSecret"] = ClientSecret,
        ["Oidc:ApiAudience"] = Audience,
        ["CameraAgent:TimeSync:Enabled"] = "false"
    };

    internal void Install(IServiceCollection services)
    {
        services.Configure<OpenIdConnectOptions>(CameraAgentOidcAuthentication.OidcScheme, options => options.BackchannelHttpHandler = this);
        services.Configure<JwtBearerOptions>(CameraAgentOidcAuthentication.ApiScheme, options => options.BackchannelHttpHandler = this);
    }

    internal Uri Authorize(Uri destination, bool isAdmin, bool isViewer = false)
    {
        Assert.AreEqual(Issuer + "/authorize", destination.GetLeftPart(UriPartial.Path));
        var parameters = QueryHelpers.ParseQuery(destination.Query);
        Assert.AreEqual(ClientId, parameters["client_id"].ToString());
        Assert.AreEqual("code", parameters["response_type"].ToString());
        Assert.AreEqual("S256", parameters["code_challenge_method"].ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(parameters["nonce"].ToString()));
        Assert.IsFalse(parameters.ContainsKey("client_secret"));
        pendingAuthorization = parameters;
        admin = isAdmin;
        viewer = isViewer;

        return new Uri(QueryHelpers.AddQueryString(parameters["redirect_uri"].ToString(), new Dictionary<string, string?>
        {
            ["code"] = "fixture-code",
            ["state"] = parameters["state"].ToString()
        }));
    }

    internal string Token(
        string? scope = null, string? scp = null, bool isAdmin = false, string? issuer = null, string? audience = null,
        int expirationSeconds = 180, string? algorithm = SecurityAlgorithms.RsaSha256, string? nonce = null, bool isViewer = false)
    {
        var now = DateTime.UtcNow;
        var claims = new List<Claim>
        {
            new("sub", "fixture-subject"),
            new("iat", EpochTime.GetIntDate(now).ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)
        };
        if (scope is not null) claims.Add(new Claim("scope", scope));
        if (scp is not null) claims.Add(new Claim("scp", scp));
        if (nonce is not null) claims.Add(new Claim("nonce", nonce));
        if (isViewer) claims.Add(new Claim("roles", "Viewer"));
        if (isAdmin) claims.Add(new Claim("roles", "Admin"));

        var token = new JwtSecurityToken(issuer ?? Issuer, audience ?? Audience, claims,
            now.AddMinutes(-5), now.AddSeconds(expirationSeconds),
            algorithm is null ? null : new SigningCredentials(key, algorithm));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requests);
        if (IsDown)
            throw new HttpRequestException("The fixture provider is offline.");

        switch (request.RequestUri?.AbsoluteUri)
        {
            case Discovery:
                return Json(new
                {
                    issuer = Issuer,
                    authorization_endpoint = Issuer + "/authorize",
                    token_endpoint = Issuer + "/token",
                    jwks_uri = Issuer + "/jwks",
                    end_session_endpoint = Issuer + "/logout"
                });
            case Issuer + "/jwks":
                var parameters = rsa.ExportParameters(false);
                return Json(new
                {
                    keys = new[] { new
                    {
                        kty = "RSA", kid = key.KeyId, use = "sig",
                        n = Base64UrlEncoder.Encode(parameters.Modulus),
                        e = Base64UrlEncoder.Encode(parameters.Exponent)
                    } }
                });
            case Issuer + "/token":
                var authorization = pendingAuthorization ?? throw new InvalidOperationException("No fixture authorization is pending.");
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                Assert.AreEqual("authorization_code", form["grant_type"].ToString());
                Assert.AreEqual("fixture-code", form["code"].ToString());
                Assert.AreEqual(ClientId, form["client_id"].ToString());
                Assert.AreEqual(ClientSecret, form["client_secret"].ToString());
                Assert.AreEqual(authorization["redirect_uri"], form["redirect_uri"]);
                var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                Assert.AreEqual(authorization["code_challenge"].ToString(), challenge);
                pendingAuthorization = null;
                return Json(new
                {
                    access_token = "fixture-access-token",
                    token_type = "Bearer",
                    expires_in = 180,
                    id_token = Token(isAdmin: admin, isViewer: viewer, audience: ClientId, nonce: authorization["nonce"].ToString())
                });
            default:
                throw new HttpRequestException("Unexpected request to the offline provider.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            rsa.Dispose();
        base.Dispose(disposing);
    }

    private static HttpResponseMessage Json<T>(T payload) => new() { Content = JsonContent.Create(payload) };
}
