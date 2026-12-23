using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Components.Account;
using HVO.SkyMonitor.CameraAgent.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Authentication;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Hosting")]
public sealed class KeycloakConfigurationTests
{
    [TestMethod]
    public void DisabledAndIndependentApiConfigurations()
    {
        var disabled = OidcSettings.Load(Configuration());
        Assert.AreEqual("Viewer", disabled.ViewerRole);
        Assert.IsFalse(disabled.BrowserEnabled);
        Assert.IsFalse(disabled.ApiEnabled);

        var api = OidcSettings.Load(Configuration(("Oidc:Authority", "https://example.invalid/hvo"), ("Oidc:ApiAudience", "camera-api")));
        Assert.IsFalse(api.BrowserEnabled);
        Assert.IsTrue(api.ApiEnabled);
    }

    [TestMethod]
    [DataRow("Oidc:Authority", "http://example.invalid/hvo")]
    [DataRow("Oidc:MetadataAddress", "/discovery")]
    [DataRow("Oidc:CallbackPath", "/signout-callback-oidc")]
    [DataRow("Oidc:CallbackPath", "//remote.invalid")]
    [DataRow("Oidc:CallbackPath", "/alive")]
    [DataRow("Oidc:SignedOutCallbackPath", "/%2fremote.invalid")]
    [DataRow("Oidc:NameClaimType", "roles")]
    [DataRow("Oidc:RoleClaimType", "sub")]
    [DataRow("Oidc:ApiAudience", "hvo-skymonitor")]
    [DataRow("Oidc:ViewerRole", "read only")]
    [DataRow("Oidc:ViewerRole", "Viewer\u0001")]
    [DataRow("Oidc:ViewerRole", "Admin")]
    [DataRow("Oidc:ViewerRole", "ADMIN")]
    public void InvalidEnabledSettingsAreRejected(string key, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Oidc:Authority"] = "https://example.invalid/hvo",
            ["Oidc:ClientId"] = "hvo-skymonitor",
            [key] = value
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Assert.ThrowsExactly<InvalidOperationException>(() => OidcSettings.Load(configuration));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("SkyObserver")]
    public void ViewerRoleAcceptsBlankOrCustomIdentifier(string value)
    {
        var settings = OidcSettings.Load(Configuration(("Oidc:Authority", "https://example.invalid/hvo"),
            ("Oidc:ClientId", "hvo-skymonitor"), ("Oidc:ViewerRole", value)));
        Assert.AreEqual(value, settings.ViewerRole);
    }

    [TestMethod]
    public async Task SecretFileChecksTypeAndPathWithoutOpeningSpecialFilesAsync()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The mounted secret-file interface runs on Linux.");

        var directory = Directory.CreateTempSubdirectory("oidc-");
        try
        {
            var file = Path.Combine(directory.FullName, "client");
            await File.WriteAllTextAsync(file, "fixture-value\r\n", CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual("fixture-value", OidcSecretFile.Read(file));
            Assert.AreEqual("fixture-value", new OidcSettings { ClientSecretFile = file, ClientSecret = "fallback" }.LoadClientSecret());
            Assert.AreEqual("fallback", new OidcSettings { ClientSecret = "fallback" }.LoadClientSecret());

            var empty = Path.Combine(directory.FullName, "empty");
            await File.WriteAllBytesAsync(empty, [], CancellationToken.None).ConfigureAwait(false);
            var blank = Path.Combine(directory.FullName, "blank");
            await File.WriteAllTextAsync(blank, " \r\n", CancellationToken.None).ConfigureAwait(false);
            var oversized = Path.Combine(directory.FullName, "oversized");
            await File.WriteAllTextAsync(oversized, new string('x', 4097), CancellationToken.None).ConfigureAwait(false);
            var link = Path.Combine(directory.FullName, "link");
            File.CreateSymbolicLink(link, file);
            var directoryLink = Path.Combine(directory.FullName, "link-dir");
            Directory.CreateSymbolicLink(directoryLink, directory.FullName);
            var fifo = Path.Combine(directory.FullName, "fifo");
            using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { fifo } })!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await mkfifo.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            Assert.AreEqual(0, mkfifo.ExitCode);

            foreach (var rejected in new[]
            {
                empty, blank, oversized, file + "\0suffix", link, Path.Combine(directoryLink, "client"), Path.Combine(directory.FullName, "missing"),
                directory.FullName, fifo, "/dev/null", "relative-secret", Path.Combine(directory.FullName, "..", directory.Name, "client")
            })
            {
                var read = Task.Run(() => Assert.ThrowsExactly<InvalidOperationException>(() => OidcSecretFile.Read(rejected)));
                await read.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                new OidcSettings { ClientSecretFile = empty, ClientSecret = "fallback" }.LoadClientSecret());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow("KnownProxies:0", "0.0.0.0")]
    [DataRow("KnownProxies:0", "::")]
    [DataRow("KnownProxies:0", "::ffff:0.0.0.0")]
    [DataRow("KnownNetworks:0", "0.0.0.0/0")]
    [DataRow("KnownNetworks:0", "::/0")]
    [DataRow("KnownNetworks:0", "192.0.2.0/33")]
    [DataRow("AllowedHosts:0", "*")]
    [DataRow("AllowedHosts:0", "https://example.invalid")]
    [DataRow("AllowedHosts:0", "example.invalid:5000")]
    [DataRow("KnownProxies", "192.0.2.10")]
    public void InvalidForwardingTrustFailsDuringConfiguration(string key, string value)
    {
        var services = new ServiceCollection();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            CameraAgentForwardedHeaders.Configure(services, Configuration(($"ForwardedHeaders:{key}", value))));
    }

    [TestMethod]
    public async Task ForwardedHeadersRequireTrustedHopAndAllowedHostAsync()
    {
        var config = Configuration(
            ("ForwardedHeaders:KnownProxies:0", "192.0.2.11"),
            ("ForwardedHeaders:KnownNetworks:0", "198.51.100.0/24"),
            ("ForwardedHeaders:AllowedHosts:0", "camera.example.invalid"));

        using var services = ConfigureForwarding(config, out var pipeline);
        var trusted = await ForwardAsync(pipeline, "192.0.2.11", "untrusted.invalid, camera.example.invalid").ConfigureAwait(false);
        Assert.AreEqual("https", trusted.Request.Scheme);
        Assert.AreEqual("camera.example.invalid", trusted.Request.Host.Value);
        Assert.AreEqual(IPAddress.Parse("203.0.113.8"), trusted.Connection.RemoteIpAddress);

        var deniedHost = await ForwardAsync(pipeline, "198.51.100.7", "untrusted.invalid").ConfigureAwait(false);
        Assert.AreEqual("https", deniedHost.Request.Scheme);
        Assert.AreEqual("localhost", deniedHost.Request.Host.Value);

        var untrusted = await ForwardAsync(pipeline, "192.0.2.12", "camera.example.invalid").ConfigureAwait(false);
        Assert.AreEqual("http", untrusted.Request.Scheme);
        Assert.AreEqual("localhost", untrusted.Request.Host.Value);

        using var defaults = ConfigureForwarding(Configuration(("ForwardedHeaders:Enabled", "true")), out var loopbackOnly);
        var loopback = await ForwardAsync(loopbackOnly, "127.0.0.1", "localhost").ConfigureAwait(false);
        Assert.AreEqual("https", loopback.Request.Scheme);
        var external = await ForwardAsync(loopbackOnly, "192.0.2.11", "localhost").ConfigureAwait(false);
        Assert.AreEqual("http", external.Request.Scheme);
    }

    [TestMethod]
    public void OidcBrowserAuthentication_TiesCookieLifespanToIdTokenAndDisablesSlidingExpiration()
    {
        var settings = OidcSettings.Load(Configuration(
            ("Oidc:Authority", "https://example.invalid/realms/hvo"),
            ("Oidc:ClientId", "hvo-skymonitor"),
            ("Oidc:ClientSecret", "fixture-only-secret")));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddAuthentication().AddCameraAgentOidc(settings);

        using var provider = services.BuildServiceProvider();
        var oidcOptions = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(CameraAgentOidcAuthentication.OidcScheme);
        var cookieOptions = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CameraAgentOidcAuthentication.CookieScheme);

        Assert.IsTrue(oidcOptions.UseTokenLifetime);
        Assert.IsFalse(oidcOptions.SaveTokens);
        Assert.IsFalse(oidcOptions.RemoteSignOutPath.HasValue);
        Assert.IsTrue(oidcOptions.TokenValidationParameters.ValidateLifetime);
        Assert.AreEqual(TimeSpan.Zero, oidcOptions.TokenValidationParameters.ClockSkew);

        Assert.AreEqual("__Host-SkyMonitor.Oidc", cookieOptions.Cookie.Name);
        Assert.IsFalse(cookieOptions.SlidingExpiration);
        Assert.AreEqual(CookieSecurePolicy.Always, cookieOptions.Cookie.SecurePolicy);
        Assert.AreEqual(SameSiteMode.Lax, cookieOptions.Cookie.SameSite);
    }

    [TestMethod]
    public async Task OidcBrowserSession_EnforcesStrictIdTokenExpiryOnCookieAndCircuitAsync()
    {
        var now = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var expiry = now.AddMinutes(5);
        var clock = new FakeTimeProvider(now);
        var settings = OidcSettings.Load(Configuration(
            ("Oidc:Authority", "https://example.invalid/realms/hvo"),
            ("Oidc:ClientId", "hvo-skymonitor"),
            ("Oidc:ClientSecret", "fixture-only-secret")));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddAuthentication().AddCameraAgentOidc(settings);
        services.Configure<CookieAuthenticationOptions>(
            CameraAgentOidcAuthentication.CookieScheme,
            options => options.TimeProvider = clock);

        using var provider = services.BuildServiceProvider();
        var cookieOptions = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CameraAgentOidcAuthentication.CookieScheme);
        var scheme = new AuthenticationScheme(
            CameraAgentOidcAuthentication.CookieScheme,
            displayName: null,
            typeof(CookieAuthenticationHandler));

        var principal = CreateOidcBrowserPrincipal(settings.Authority);
        Assert.IsFalse(CameraAgentOidcAuthentication.IsValidBrowserSession(principal, settings, now),
            "A browser principal without an authenticated ticket expiry must fail closed.");

        var activeTicket = new AuthenticationTicket(
            principal,
            new AuthenticationProperties { ExpiresUtc = expiry },
            CameraAgentOidcAuthentication.CookieScheme);
        var activeContext = new CookieValidatePrincipalContext(new DefaultHttpContext(), scheme, cookieOptions, activeTicket);
        await cookieOptions.Events.OnValidatePrincipal(activeContext).ConfigureAwait(false);
        Assert.IsNotNull(activeContext.Principal);
        Assert.AreEqual(expiry, CameraAgentOidcAuthentication.GetBrowserTicketExpiry(activeContext.Principal));

        using var revalidator = new IdentityRevalidatingAuthenticationStateProvider(
            NullLoggerFactory.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new IdentityOptions()),
            settings,
            clock);

        clock.SetUtcNow(expiry - TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(CameraAgentOidcAuthentication.IsValidBrowserSession(activeContext.Principal, settings, clock.GetUtcNow()));
        Assert.IsTrue(await revalidator.ValidatePrincipalAsync(activeContext.Principal).ConfigureAwait(false));

        clock.SetUtcNow(expiry);
        Assert.IsFalse(CameraAgentOidcAuthentication.IsValidBrowserSession(activeContext.Principal, settings, clock.GetUtcNow()));
        Assert.IsFalse(await revalidator.ValidatePrincipalAsync(activeContext.Principal).ConfigureAwait(false));

        var expiredTicket = new AuthenticationTicket(
            CreateOidcBrowserPrincipal(settings.Authority),
            new AuthenticationProperties { ExpiresUtc = expiry },
            CameraAgentOidcAuthentication.CookieScheme);
        var expiredContext = new CookieValidatePrincipalContext(new DefaultHttpContext(), scheme, cookieOptions, expiredTicket);
        await cookieOptions.Events.OnValidatePrincipal(expiredContext).ConfigureAwait(false);
        Assert.IsNull(expiredContext.Principal);
    }

    private static ClaimsPrincipal CreateOidcBrowserPrincipal(string authority)
        => new(new ClaimsIdentity(
            [
                new Claim("iss", authority),
                new Claim("sub", "operator-subject"),
                new Claim("roles", "Admin")
            ],
            CameraAgentOidcAuthentication.CookieScheme,
            "preferred_username",
            "roles"));

    private static ServiceProvider ConfigureForwarding(IConfiguration config, out RequestDelegate pipeline)
    {
        var services = new ServiceCollection().AddOptions().AddLogging();
        Assert.IsTrue(CameraAgentForwardedHeaders.Configure(services, config));
        var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseForwardedHeaders();
        app.Run(_ => Task.CompletedTask);
        pipeline = app.Build();
        Assert.AreEqual(1, provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value.ForwardLimit);
        return provider;
    }

    private static async Task<HttpContext> ForwardAsync(RequestDelegate pipeline, string peer, string forwardedHost)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.1, 203.0.113.8";
        context.Request.Headers["X-Forwarded-Proto"] = "http, https";
        context.Request.Headers["X-Forwarded-Host"] = forwardedHost;
        await pipeline(context).ConfigureAwait(false);
        return context;
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] entries)
        => new ConfigurationBuilder().AddInMemoryCollection(entries.Select(entry => KeyValuePair.Create<string, string?>(entry.Key, entry.Value))).Build();
}
