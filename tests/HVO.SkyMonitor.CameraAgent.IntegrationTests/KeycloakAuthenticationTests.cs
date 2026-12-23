using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Components.Account;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.IdentityModel.Tokens;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

[TestClass]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[TestCategory("Integration")]
public sealed partial class KeycloakAuthenticationTests
{
    private static readonly Uri Https = new("https://cameraagent.invalid");
    private const string LoginPage = "/Account/Login";
    private const string OidcLogin = "/auth/login";
    private const string OidcLogout = "/auth/logout";
    private const string OperationsRead = "/api/v1/operations/info";
    private const string OperationsMutate = "/api/v1/operations/restart";
    private const string Gallery = "/api/v1/operations/gallery";
    private const string InternalAntiforgery = "/api/internal/deployment/antiforgery";
    private const string OperationsPage = "/operations";
    private const string OidcCookie = "__Host-SkyMonitor.Oidc";
    private const string Bootstrap = "/api/internal/owner-bootstrap/status";
    private const string ManageKeys = "/Account/Manage/ApiKeys";

    [TestMethod]
    public async Task BrowserAdminUsesOwnerPoliciesAndAntiforgeryAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var admin = fixture.CreateCameraAgentClient(Https);
        var login = await ReadBodyAsync(admin, LoginPage).ConfigureAwait(false);
        StringAssert.Contains(login, "Sign in with HVO", StringComparison.Ordinal);
        StringAssert.Contains(login, "Recover owner access", StringComparison.Ordinal);

        foreach (var returnUrl in new[] { "//example.invalid", "/%2fexample.invalid", "/\\other", "/%5cother", "/bad\n", "https://other.invalid" })
        {
            await ExpectAsync(admin, QueryHelpers.AddQueryString(OidcLogin, "returnUrl", returnUrl), HttpStatusCode.BadRequest).ConfigureAwait(false);
        }
        Assert.AreEqual(0, identity.Requests);

        await CompleteLoginAsync(admin, identity, isAdmin: true).ConfigureAwait(false);
        var keyPage = await ReadBodyAsync(admin, ManageKeys).ConfigureAwait(false);
        StringAssert.Contains(keyPage, "Create key", StringComparison.Ordinal);
        StringAssert.Contains(keyPage, "fixture-subject", StringComparison.Ordinal);
        await ExpectAsync(admin, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(admin, Bootstrap, HttpStatusCode.OK).ConfigureAwait(false);

        using var invalidMutation = await RestartAsync(admin).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidMutation.StatusCode);
        StringAssert.Contains(await invalidMutation.Content.ReadAsStringAsync().ConfigureAwait(false), "antiforgery", StringComparison.OrdinalIgnoreCase);

        var keyFormToken = FormToken(keyPage);
        using var forgedKey = await PostFormAsync(admin, ManageKeys, new Dictionary<string, string>
        {
            ["_handler"] = "create-api-key",
            ["Input.Label"] = "OIDC-created",
            ["Input.Access"] = "Read"
        }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, forgedKey.StatusCode);

        using var key = await PostFormAsync(admin, ManageKeys, new Dictionary<string, string>
        {
            ["_handler"] = "create-api-key",
            ["__RequestVerificationToken"] = keyFormToken,
            ["Input.Label"] = "OIDC-created",
            ["Input.Access"] = "Read"
        }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, key.StatusCode);
        var keyHtml = await key.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(keyHtml, "Copy the new key now", StringComparison.Ordinal);
        using var keyClient = fixture.CreateCameraAgentClient(Https);
        var token = WebUtility.HtmlDecode(KeyValuePattern().Match(keyHtml).Groups[1].Value);
        await ExpectAsync(keyClient, OperationsRead, HttpStatusCode.OK, token).ConfigureAwait(false);

        var sessionToken = FormToken(await ReadBodyAsync(admin, ManageKeys).ConfigureAwait(false));
        using var allowedMutation = await RestartAsync(admin, antiforgery: sessionToken).ConfigureAwait(false);
        await ExpectUnsupervisedAsync(allowedMutation).ConfigureAwait(false);

        using (var scope = fixture.CreateCameraAgentScope())
        {
            var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(CameraAgentOidcAuthentication.OidcScheme);
            Assert.IsFalse(options.RemoteSignOutPath.HasValue);
            Assert.IsFalse(options.SaveTokens);
            Assert.IsFalse(options.MapInboundClaims);
        }
        await ExpectAsync(admin, "/signout-oidc", HttpStatusCode.NotFound).ConfigureAwait(false);
        await ExpectAsync(admin, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
        using var forgedLogout = await PostFormAsync(admin, OidcLogout, new Dictionary<string, string>()).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, forgedLogout.StatusCode);
        await ExpectAsync(admin, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
        using var logout = await PostFormAsync(admin, OidcLogout, new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = sessionToken,
            ["returnUrl"] = "/"
        }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.AreEqual(OfflineIdentityProvider.Issuer + "/logout", logout.Headers.Location!.GetLeftPart(UriPartial.Path));
        var logoutQuery = QueryHelpers.ParseQuery(logout.Headers.Location.Query);
        Assert.AreEqual(OfflineIdentityProvider.ClientId, logoutQuery["client_id"].ToString());
        Assert.IsFalse(logoutQuery.ContainsKey("id_token_hint"));
        Assert.AreEqual(new Uri(Https, "/signout-callback-oidc").AbsoluteUri, logoutQuery["post_logout_redirect_uri"].ToString());
        await ExpectAsync(admin, OperationsRead, HttpStatusCode.Unauthorized).ConfigureAwait(false);

        using var nonAdmin = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(nonAdmin, identity, isAdmin: false).ConfigureAwait(false);
        await ExpectAsync(nonAdmin, OperationsRead, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await ExpectAsync(nonAdmin, Bootstrap, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await ExpectAsync(nonAdmin, ManageKeys, HttpStatusCode.Forbidden).ConfigureAwait(false);
        using var nonAdminMutation = await RestartAsync(nonAdmin).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonAdminMutation.StatusCode);
    }

    [TestMethod]
    public async Task BearerUsesExactValidationAndNeverBorrowsAmbientAccessAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var client = fixture.CreateCameraAgentClient(Https);
        await SignInLocalAsync(client).ConfigureAwait(false);

        var read = identity.Token(scope: "other hvo:sky:read");
        var write = identity.Token(scope: "hvo:sky:write");
        var admin = identity.Token(isAdmin: true);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, read).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, admin).ConfigureAwait(false);
        await ExpectAsync(client, "/metrics", HttpStatusCode.OK, read).ConfigureAwait(false);
        await ExpectAsync(client, "/metrics", HttpStatusCode.OK, admin).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.Forbidden, write).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, identity.Token(scp: "hvo:sky:read")).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.Forbidden, identity.Token(scope: "", scp: "hvo:sky:read")).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.Forbidden, identity.Token(scope: "hvo:sky:READ")).ConfigureAwait(false);
        await ExpectAsync(client, Bootstrap, HttpStatusCode.Unauthorized, admin).ConfigureAwait(false);
        await ExpectAsync(client, ManageKeys, HttpStatusCode.Unauthorized, admin).ConfigureAwait(false);

        using var readMutation = await RestartAsync(client, read).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, readMutation.StatusCode);
        using var writeMutation = await RestartAsync(client, write).ConfigureAwait(false);
        await ExpectUnsupervisedAsync(writeMutation).ConfigureAwait(false);
        using var adminMutation = await RestartAsync(client, admin).ConfigureAwait(false);
        await ExpectUnsupervisedAsync(adminMutation).ConfigureAwait(false);

        var readKey = await CreateKeyAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        var writeKey = await CreateKeyAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, readKey).ConfigureAwait(false);
        await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, key: readKey).ConfigureAwait(false);
        using var keyMutation = await RestartAsync(client, writeKey).ConfigureAwait(false);
        await ExpectUnsupervisedAsync(keyMutation).ConfigureAwait(false);
        using var readKeyMutation = await RestartAsync(client, readKey).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, readKeyMutation.StatusCode);

        foreach (var bad in new[]
        {
            "malformed",
            identity.Token(isAdmin: true, issuer: OfflineIdentityProvider.Issuer + "/"),
            identity.Token(isAdmin: true, issuer: OfflineIdentityProvider.Issuer.ToUpperInvariant()),
            identity.Token(isAdmin: true, audience: "hvo-website"),
            identity.Token(isAdmin: true, audience: "hvo-mcp"),
            identity.Token(isAdmin: true, audience: OfflineIdentityProvider.Audience + "/"),
            identity.Token(isAdmin: true, algorithm: null),
            identity.Token(isAdmin: true, algorithm: SecurityAlgorithms.RsaSha384),
            identity.Token(isAdmin: true, expirationSeconds: -1)
        })
        {
            await ExpectAsync(client, OperationsRead, HttpStatusCode.Unauthorized, bad).ConfigureAwait(false);
            await ExpectAsync(client, OperationsRead, HttpStatusCode.Unauthorized, bad, readKey).ConfigureAwait(false);
        }

        using var duplicate = new HttpRequestMessage(HttpMethod.Get, Relative(OperationsRead));
        duplicate.Headers.TryAddWithoutValidation("Authorization", [$"Bearer {read}", $"Bearer {readKey}"]);
        using var duplicateResponse = await client.SendAsync(duplicate).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, duplicateResponse.StatusCode);
    }

    [TestMethod]
    public async Task CircuitUsesAuthenticatedTicketExpiryAndPreservesLocalStampValidationAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        var observedTicket = new TaskCompletionSource<(ClaimsPrincipal Principal, DateTimeOffset Expiry)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.InitializeAsync(services =>
        {
            identity.Install(services);
            services.PostConfigure<CookieAuthenticationOptions>(CameraAgentOidcAuthentication.CookieScheme, options =>
            {
                var validate = options.Events.OnValidatePrincipal;
                options.Events.OnValidatePrincipal = async context =>
                {
                    await validate(context).ConfigureAwait(false);
                    if (context.Principal is { } principal && context.Properties.ExpiresUtc is { } expiry)
                        observedTicket.TrySetResult((principal, expiry));
                };
            });
        }, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);

        using var scope = fixture.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var localCookie = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name!;
        using var browser = fixture.CreateCameraAgentClient(Https);
        await SignInLocalAsync(browser).ConfigureAwait(false);
        await CompleteLoginAsync(browser, identity, isAdmin: true, clearsLocalCookie: localCookie).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);

        var (principal, expiry) = await observedTicket.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsNull(principal.FindFirst(ClaimTypes.NameIdentifier));
        Assert.AreEqual(expiry, CameraAgentOidcAuthentication.GetBrowserTicketExpiry(principal));
        var clock = new CircuitClock();
        using var provider = new IdentityRevalidatingAuthenticationStateProvider(
            services.GetRequiredService<ILoggerFactory>(), services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IOptions<IdentityOptions>>(), services.GetRequiredService<OidcSettings>(), clock);
        Assert.IsTrue(await provider.ValidatePrincipalAsync(principal).ConfigureAwait(false));

        var wrongIssuer = ((ClaimsIdentity)principal.Identity!).Clone();
        wrongIssuer.RemoveClaim(wrongIssuer.FindFirst("iss"));
        wrongIssuer.AddClaim(new Claim("iss", OfflineIdentityProvider.Issuer + "/"));
        Assert.IsFalse(await provider.ValidatePrincipalAsync(new ClaimsPrincipal(wrongIssuer)).ConfigureAwait(false));

        var signedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AuthenticationStateChanged += state =>
        {
            if (state.IsCompletedSuccessfully && state.Result.User.Identity?.IsAuthenticated != true)
                signedOut.TrySetResult();
        };
        clock.SetUtcNow(expiry - TimeSpan.FromMilliseconds(250));
        provider.SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));
        await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsFalse(await provider.ValidatePrincipalAsync(principal).ConfigureAwait(false));

        await SignInLocalAsync(browser, clearsOidcCookie: true).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var owner = await users.FindByIdAsync(fixture.OwnerId).ConfigureAwait(false);
        Assert.IsNotNull(owner);
        var local = await services.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>()
            .CreateAsync(owner).ConfigureAwait(false);
        Assert.IsTrue(await provider.ValidatePrincipalAsync(local).ConfigureAwait(false));
        Assert.IsTrue((await users.UpdateSecurityStampAsync(owner).ConfigureAwait(false)).Succeeded);
        Assert.IsFalse(await provider.ValidatePrincipalAsync(local).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("capture/pause")]
    [DataRow("capture/resume")]
    [DataRow("schedule/stage")]
    [DataRow("schedule/activate")]
    [DataRow("schedule/rollback")]
    [DataRow("schedule/overrides")]
    [DataRow("schedule/overrides/clear")]
    [DataRow("calibration/acquisitions")]
    [DataRow("calibration/acquisitions/cancel")]
    [DataRow("calibration/bundles/activate")]
    [DataRow("calibration/bundles/rollback")]
    [DataRow("deployment-location/manual")]
    [DataRow("processing-graphs/revisions")]
    [DataRow("processing-graphs/revisions/activate")]
    [DataRow("processing-graphs/revisions/rollback")]
    [DataRow("processing-graphs/revisions/validate")]
    [DataRow("processing-graphs/revisions/retire")]
    [DataRow("processing-graphs/replays")]
    [DataRow("processing-graphs/executions/cancel")]
    public async Task JsonMutationSeparatesOidcSessionFromMachineCredentialsAsync(string operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(services =>
        {
            identity.Install(services);
            OwnerAuthorizationTests.ConfigureValidationFaults(services);
        }, OfflineIdentityProvider.Settings(), configureCamera: OwnerAuthorizationTests.WithNativeReadout,
            useRealAuthentication: true).ConfigureAwait(false);
        using var browser = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(browser, identity, isAdmin: true).ConfigureAwait(false);
        var token = FormToken(await ReadBodyAsync(browser, ManageKeys).ConfigureAwait(false));
        var command = await OwnerAuthorizationTests.PrepareMutationAsync(operation, fixture, browser, token).ConfigureAwait(false);
        var readKey = await CreateKeyAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        await command.CheckBrowserAsync(fixture, browser, token,
            (readKey, HttpStatusCode.Forbidden),
            (identity.Token(scope: "hvo:sky:read"), HttpStatusCode.Forbidden),
            ("malformed", HttpStatusCode.Unauthorized),
            ("hvo_sky_malformed", HttpStatusCode.Unauthorized)).ConfigureAwait(false);

        // Independent stores let both machine credentials commit a fresh command without a cookie or token.
        await CheckMachineAsync(useApiKey: true).ConfigureAwait(false);
        await CheckMachineAsync(useApiKey: false).ConfigureAwait(false);

        async Task CheckMachineAsync(bool useApiKey)
        {
            using var provider = new OfflineIdentityProvider();
            using var host = new CameraAgentIntegrationFixture();
            await host.InitializeAsync(provider.Install, OfflineIdentityProvider.Settings(),
                configureCamera: OwnerAuthorizationTests.WithNativeReadout, useRealAuthentication: true).ConfigureAwait(false);
            using var machine = host.CreateCameraAgentClient(Https);
            var credential = useApiKey
                ? await CreateKeyAsync(host, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false)
                : provider.Token(scope: "hvo:sky:read hvo:sky:write");
            machine.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            var mutation = await OwnerAuthorizationTests.PrepareMutationAsync(operation, host, machine, null).ConfigureAwait(false);
            await mutation.CheckCommitAsync(host, machine, null).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task GalleryMaterializationAcceptsWriteCredentialsAndRequiresBrowserAntiforgeryAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var machine = fixture.CreateCameraAgentClient(Https);
        var readOnly = identity.Token(scope: "hvo:sky:read");
        var writeOnly = identity.Token(scope: "hvo:sky:write");
        var missingCapture = $"{Gallery}/{Guid.NewGuid():D}/materializations";

        await ExpectAsync(machine, Gallery, HttpStatusCode.OK, readOnly).ConfigureAwait(false);
        await ExpectAsync(machine, Gallery, HttpStatusCode.Forbidden, writeOnly).ConfigureAwait(false);
        using var readMutation = await MaterializeAsync(machine, missingCapture, readOnly).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, readMutation.StatusCode);
        foreach (var credential in new[]
        {
            writeOnly, identity.Token(scope: "hvo:sky:read hvo:sky:write"), identity.Token(isAdmin: true),
            await CreateKeyAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false)
        })
        {
            using var mutation = await MaterializeAsync(machine, missingCapture, credential).ConfigureAwait(false);
            await ExpectMissingMaterializationAsync(mutation).ConfigureAwait(false);
        }

        using var browser = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(browser, identity, isAdmin: true).ConfigureAwait(false);
        await ExpectBrowserAntiforgeryAsync(browser).ConfigureAwait(false);
        await SignInLocalAsync(browser).ConfigureAwait(false);
        await ExpectBrowserAntiforgeryAsync(browser).ConfigureAwait(false);

        async Task ExpectBrowserAntiforgeryAsync(HttpClient client)
        {
            using var forged = await MaterializeAsync(client, missingCapture).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
            var token = FormToken(await ReadBodyAsync(client, ManageKeys).ConfigureAwait(false));
            using var authorized = await MaterializeAsync(client, missingCapture, antiforgery: token).ConfigureAwait(false);
            await ExpectMissingMaterializationAsync(authorized).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task WriteOnlyJwtMutatesAndCannotReadSplitOperationsRouteGroupsAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var client = fixture.CreateCameraAgentClient(Https);

        var readOnly = identity.Token(scope: "hvo:sky:read");
        var writeOnly = identity.Token(scope: "hvo:sky:write");
        var dualScope = identity.Token(scope: "hvo:sky:read hvo:sky:write");
        var unrelated = identity.Token(scope: "hvo:other:write");
        var wrongAudience = identity.Token(scope: "hvo:sky:read hvo:sky:write", audience: "https://other.invalid/api");

        var readPaths = new[]
        {
            "/api/v1/operations/environmental/sources",
            "/api/v1/operations/raw-evidence",
            "/api/v1/operations/calibration/status",
            "/api/v1/operations/processing-lane-quarantine"
        };
        foreach (var path in readPaths)
        {
            await ExpectAsync(client, path, HttpStatusCode.OK, readOnly).ConfigureAwait(false);
            await ExpectAsync(client, path, HttpStatusCode.OK, dualScope).ConfigureAwait(false);
            await ExpectAsync(client, path, HttpStatusCode.Forbidden, writeOnly).ConfigureAwait(false);
            await ExpectAsync(client, path, HttpStatusCode.Forbidden, unrelated).ConfigureAwait(false);
            await ExpectAsync(client, path, HttpStatusCode.Unauthorized, wrongAudience).ConfigureAwait(false);
            await ExpectAsync(client, path, HttpStatusCode.Unauthorized).ConfigureAwait(false);
        }

        var mutations = new (string Path, object Payload, HttpStatusCode AuthorizedOutcome)[]
        {
            ("/api/v1/operations/environmental/sources/nonexistent-source/acquisitions", new { reason = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/raw-evidence/revalidate", new { actionToken = "invalid", reasonCode = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/raw-evidence/write-off", new { actionToken = "invalid", reasonCode = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/calibration/acquisitions", new
            {
                expectedVersion = (long?)null,
                gain = 0.0,
                offset = 0.0,
                temperatureC = 0.0,
                biasExposure = "00:00:01",
                darkExposure = "00:00:01",
                flatExposure = "00:00:01",
                defectExposure = "00:00:01",
                applicableLightExposure = "00:00:01",
                effectiveFromUtc = "2026-01-01T00:00:00Z",
                sourceModel = (object?)null
            }, HttpStatusCode.BadRequest),
            ("/api/v1/operations/calibration/acquisitions/nonexistent-job/cancel", new { expectedVersion = 0L, reason = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/calibration/bundles/nonexistent-bundle/activate", new { expectedVersion = 0L, reason = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/calibration/bundles/nonexistent-bundle/rollback", new { expectedVersion = 0L, reason = "jwt-parity" }, HttpStatusCode.NotFound),
            ("/api/v1/operations/processing-lane-quarantine/acknowledge", new { actionToken = "invalid", reasonCode = "jwt-parity" }, HttpStatusCode.NotFound)
        };
        foreach (var (path, payload, authorizedOutcome) in mutations)
        {
            Assert.AreEqual(authorizedOutcome, await PostOperationsMutationAsync(client, path, payload, writeOnly).ConfigureAwait(false), $"{path} write-only JWT");
            Assert.AreEqual(authorizedOutcome, await PostOperationsMutationAsync(client, path, payload, dualScope).ConfigureAwait(false), $"{path} dual-scope JWT");
            Assert.AreEqual(HttpStatusCode.Forbidden, await PostOperationsMutationAsync(client, path, payload, readOnly).ConfigureAwait(false), $"{path} read-only JWT");
            Assert.AreEqual(HttpStatusCode.Forbidden, await PostOperationsMutationAsync(client, path, payload, unrelated).ConfigureAwait(false), $"{path} unrelated-scope JWT");
            Assert.AreEqual(HttpStatusCode.Unauthorized, await PostOperationsMutationAsync(client, path, payload, wrongAudience).ConfigureAwait(false), $"{path} wrong-audience JWT");
            Assert.AreEqual(HttpStatusCode.Unauthorized, await PostOperationsMutationAsync(client, path, payload, bearer: null).ConfigureAwait(false), $"{path} unauthenticated");
        }
    }

    private static async Task<HttpStatusCode> PostOperationsMutationAsync(HttpClient client, string path, object payload, string? bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Relative(path))
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        return response.StatusCode;
    }

    [TestMethod]
    public async Task BearerDoesNotEnterInternalOrBrowserRoutesOrFallBackToAnOwnerCookieAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var browser = fixture.CreateCameraAgentClient(Https);
        await SignInLocalAsync(browser).ConfigureAwait(false);
        var read = identity.Token(scope: "hvo:sky:read");
        var admin = identity.Token(isAdmin: true);
        var key = await CreateKeyAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);

        foreach (var path in new[] { InternalAntiforgery, "/api/internal/deployment/continuity", OperationsPage, Bootstrap, ManageKeys })
        {
            await ExpectAsync(browser, path, HttpStatusCode.OK).ConfigureAwait(false);
            await ExpectAsync(browser, path, HttpStatusCode.OK, key).ConfigureAwait(false);
            await ExpectAsync(browser, path, HttpStatusCode.Unauthorized, read).ConfigureAwait(false);
            await ExpectAsync(browser, path, HttpStatusCode.Unauthorized, admin).ConfigureAwait(false);
        }

        foreach (var path in new[] { Bootstrap, ManageKeys })
        {
            foreach (var attempt in new[]
            {
                new[] { $"Bearer {admin}", $"Bearer {key}" },
                new[] { $"Bearer {admin}, Bearer {key}" },
                new[] { $"Bearer {key}", $"Bearer {admin}" },
                new[] { "Bearer" },
                new[] { $"Bearer={admin}" }
            })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Relative(path));
                Assert.IsTrue(request.Headers.TryAddWithoutValidation("Authorization", attempt));
                using var response = await browser.SendAsync(request).ConfigureAwait(false);
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, path);
            }

            await ExpectAsync(browser, path, HttpStatusCode.Unauthorized, admin, key).ConfigureAwait(false);
        }

        await CompleteLoginAsync(browser, identity, isAdmin: true).ConfigureAwait(false);
        await ExpectAsync(browser, InternalAntiforgery, HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsPage, HttpStatusCode.OK).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task LocalOnlyAndOfflineStartupKeepHealthAndLocalCredentialsAsync()
    {
        using (var local = new CameraAgentIntegrationFixture())
        {
            // OIDC stays unset; only the clock probe is disabled so the local-only host makes no external call.
            await local.InitializeAsync(
                settings: new Dictionary<string, string?> { ["CameraAgent:TimeSync:Enabled"] = "false" },
                useRealAuthentication: true).ConfigureAwait(false);
            using var client = local.CreateCameraAgentClient(Https);
            Assert.IsFalse((await ReadBodyAsync(client, LoginPage).ConfigureAwait(false)).Contains("Sign in with HVO", StringComparison.Ordinal));
            await ExpectAsync(client, OidcLogin, HttpStatusCode.NotFound).ConfigureAwait(false);
            await ExpectAsync(client, OperationsRead, HttpStatusCode.Unauthorized).ConfigureAwait(false);
            await SignInLocalAsync(client).ConfigureAwait(false);
            await ExpectAsync(client, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
            var key = await CreateKeyAsync(local, ApiKeyAccessLevel.Read).ConfigureAwait(false);
            await ExpectAsync(client, OperationsRead, HttpStatusCode.OK, key).ConfigureAwait(false);
        }

        using var identity = new OfflineIdentityProvider { IsDown = true };
        using var offline = new CameraAgentIntegrationFixture();
        await offline.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var browser = offline.CreateCameraAgentClient(Https);
        await ExpectAsync(browser, "/alive", HttpStatusCode.OK).ConfigureAwait(false);
        await SignInLocalAsync(browser).ConfigureAwait(false);
        await ExpectAsync(browser, Bootstrap, HttpStatusCode.OK).ConfigureAwait(false);
        var readKey = await CreateKeyAsync(offline, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsRead, HttpStatusCode.OK, key: readKey).ConfigureAwait(false);
        using (var scope = offline.CreateCameraAgentScope())
        {
            var silo = scope.ServiceProvider.GetRequiredService<SiloInstalledStorage>();
            var diagnostics = new VirtualSkyOutageDiagnostics(scope.ServiceProvider, offline.StorageRoot)
            {
                Stage = "capture and Silo publication with OIDC offline"
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            try
            {
                while (true)
                {
                    var publications = await silo.Index.QueryVisibleAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue,
                        cameraId: null, limit: 20, deadline.Token).ConfigureAwait(false);
                    if (publications.Any(row => row.GroupKind == "raw-capture" && row.Capture is not null) &&
                        publications.Any(row => row.GroupKind == "processing-products"))
                        break;

                    await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Assert.Fail(diagnostics.Describe());
            }
        }
        using (var health = await browser.GetAsync(Relative("/health")).ConfigureAwait(false))
        {
            Assert.AreEqual(HttpStatusCode.OK, health.StatusCode, await health.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        Assert.AreEqual(0, identity.Requests, "Startup, capture, processing, Silo, health, local login and scoped keys never fetch discovery.");
        await ExpectAsync(browser, OidcLogin, HttpStatusCode.ServiceUnavailable).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsRead, HttpStatusCode.Unauthorized, identity.Token(isAdmin: true)).ConfigureAwait(false);
        await ExpectAsync(browser, "/alive", HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(browser, OperationsRead, HttpStatusCode.OK, readKey).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task TrustedForwardingAndPersistedProtectionSurviveHostRestartsAsync()
    {
        using var identity = new OfflineIdentityProvider();
        var settings = OfflineIdentityProvider.Settings();
        settings["ForwardedHeaders:AllowedHosts:0"] = Https.Host;
        Uri callback;
        string correlationCookies;
        string storage;
        using (var first = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
        {
            await first.InitializeAsync(identity.Install, settings, useRealAuthentication: true).ConfigureAwait(false);
            storage = first.StorageRoot;
            using var client = first.CreateCameraAgentClient(new Uri("http://localhost"));
            using var login = new HttpRequestMessage(HttpMethod.Get, Relative(OidcLogin));
            login.Headers.Add("X-Forwarded-For", "198.51.100.2");
            login.Headers.Add("X-Forwarded-Proto", "https");
            login.Headers.Add("X-Forwarded-Host", Https.Host);
            using var challenge = await client.SendAsync(login).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Redirect, challenge.StatusCode);
            callback = identity.Authorize(challenge.Headers.Location!, isAdmin: true);
            Assert.AreEqual(new Uri(Https, "/signin-oidc"), new Uri(callback.GetLeftPart(UriPartial.Path)));
            correlationCookies = CookieHeader(challenge);
            using var scope = first.CreateCameraAgentScope();
            var keys = scope.ServiceProvider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
            Assert.IsInstanceOfType<FileSystemXmlRepository>(keys.XmlRepository);
        }

        string ticket;
        using (var second = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
        {
            await second.InitializeAsync(identity.Install, settings, storageRoot: storage, useRealAuthentication: true).ConfigureAwait(false);
            using var client = second.CreateCameraAgentClient(Https);
            using var request = new HttpRequestMessage(HttpMethod.Get, callback);
            request.Headers.Add("Cookie", correlationCookies);
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            ticket = CookieHeader(response, "__Host-SkyMonitor.Oidc=");
        }

        using var third = new CameraAgentIntegrationFixture();
        await third.InitializeAsync(identity.Install, settings, storageRoot: storage, useRealAuthentication: true).ConfigureAwait(false);
        using var restartedClient = third.CreateCameraAgentClient(Https);
        restartedClient.DefaultRequestHeaders.Add("Cookie", ticket);
        await ExpectAsync(restartedClient, OperationsRead, HttpStatusCode.OK).ConfigureAwait(false);
    }

    internal static async Task CompleteLoginAsync(
        HttpClient client, OfflineIdentityProvider provider, bool isAdmin, string? clearsLocalCookie = null, bool isViewer = false)
    {
        using var challenge = await client.GetAsync(Relative(OidcLogin + "?returnUrl=%2F")).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Redirect, challenge.StatusCode);
        using var callback = await client.GetAsync(provider.Authorize(challenge.Headers.Location!, isAdmin, isViewer)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Redirect, callback.StatusCode, await callback.Content.ReadAsStringAsync().ConfigureAwait(false));
        Assert.AreEqual("/", callback.Headers.Location?.OriginalString);
        Assert.IsFalse(string.IsNullOrEmpty(CookieHeader(callback, OidcCookie + "=")));
        if (clearsLocalCookie is not null)
            AssertCookieCleared(callback, clearsLocalCookie);
    }

    internal static async Task SignInLocalAsync(HttpClient client, bool clearsOidcCookie = false)
    {
        var html = await ReadBodyAsync(client, LoginPage).ConfigureAwait(false);
        using var login = await PostFormAsync(client, LoginPage, new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = FormToken(html),
            ["Input.Email"] = "owner@cameraagent.integration",
            ["Input.Password"] = "IntegrationOwner!123"
        }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
        if (clearsOidcCookie)
            AssertCookieCleared(login, OidcCookie);
    }

    private static async Task<string> CreateKeyAsync(CameraAgentIntegrationFixture fixture, ApiKeyAccessLevel access)
    {
        using var scope = fixture.CreateCameraAgentScope();
        var store = scope.ServiceProvider.GetRequiredService<CameraAgentApiKeyStore>();
        var key = await store.CreateAsync(fixture.OwnerId, "fixture-key", access, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentApiKeyCreateStatus.Created, key.Status);
        return key.Token!;
    }

    private static async Task ExpectAsync(HttpClient client, string path, HttpStatusCode status, string? bearer = null, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Relative(path));
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (key is not null) request.Headers.Add("X-Api-Key", key);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        Assert.AreEqual(status, response.StatusCode, path);
        if (status == HttpStatusCode.Unauthorized)
            Assert.IsFalse(response.Headers.WwwAuthenticate.Any(value => value.Parameter?.Contains("error_description", StringComparison.Ordinal) == true));
    }

    private static async Task<HttpResponseMessage> MaterializeAsync(
        HttpClient client, string path, string? bearer = null, string? antiforgery = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Relative(path))
        {
            Content = JsonContent.Create(new { enabledLayerIdentitySha256 = Array.Empty<string>() })
        };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (antiforgery is not null) request.Headers.Add("RequestVerificationToken", antiforgery);
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task ExpectMissingMaterializationAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, body);
        StringAssert.Contains(body, "Structured layers are unavailable for this capture.", StringComparison.Ordinal);
    }

    private static void AssertCookieCleared(HttpResponseMessage response, string name)
    {
        var cookies = SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList());
        Assert.IsTrue(cookies.Any(cookie => cookie.Name.Value == name && cookie.Value.Length == 0
            && (cookie.MaxAge == TimeSpan.Zero || cookie.Expires <= DateTimeOffset.UtcNow)), name);
    }

    private static async Task<HttpResponseMessage> RestartAsync(HttpClient client, string? bearer = null, string? antiforgery = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Relative(OperationsMutate))
        {
            Content = JsonContent.Create(new { reason = "offline fixture" })
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (antiforgery is not null) request.Headers.Add("RequestVerificationToken", antiforgery);
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task ExpectUnsupervisedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, body);
        StringAssert.Contains(body, "restart.unsupervised", StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync(Relative(path), content).ConfigureAwait(false);
    }

    private static async Task<string> ReadBodyAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Relative(path)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private sealed class CircuitClock : TimeProvider
    {
        private long offsetTicks;

        public void SetUtcNow(DateTimeOffset now)
            => Interlocked.Exchange(ref offsetTicks, (now - DateTimeOffset.UtcNow).Ticks);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref offsetTicks));
    }

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static string FormToken(string html)
        => WebUtility.HtmlDecode(AntiforgeryValuePattern().Match(html).Groups[1].Value);

    [GeneratedRegex("""name="__RequestVerificationToken"[^>]*value="([^"]+)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex AntiforgeryValuePattern();

    [GeneratedRegex("""id="new-api-key"[^>]*value="([^"]+)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex KeyValuePattern();

    private static string CookieHeader(HttpResponseMessage response, string prefix = "")
        => string.Join("; ", response.Headers.GetValues("Set-Cookie").Where(value => value.StartsWith(prefix, StringComparison.Ordinal))
            .Select(value => value.Split(';', 2)[0]));
}
