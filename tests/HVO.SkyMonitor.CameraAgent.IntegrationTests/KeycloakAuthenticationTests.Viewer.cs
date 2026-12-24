using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Notifications;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

public sealed partial class KeycloakAuthenticationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ViewerBrowserReadsOperationsWhileAdminTakesPrecedenceAsync()
    {
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var viewer = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(viewer, identity, isAdmin: false, isViewer: true).ConfigureAwait(false);

        foreach (var path in new[] { OperationsPage, OperationsRead, Gallery, "/metrics", InternalAntiforgery, "/operations/notifications" })
        {
            await ExpectAsync(viewer, path, HttpStatusCode.OK).ConfigureAwait(false);
        }
        foreach (var path in new[] { Bootstrap, ManageKeys, "/Account/ReplaceTemporaryPassword", "/Account/Manage", "/Account/Manage/Email", "/Account/Manage/ChangePassword" })
        {
            await ExpectAsync(viewer, path, HttpStatusCode.Forbidden).ConfigureAwait(false);
        }

        using var rejected = await RestartAsync(viewer).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var api = fixture.CreateCameraAgentClient(Https);
        await ExpectAsync(api, OperationsRead, HttpStatusCode.Forbidden, identity.Token(isViewer: true)).ConfigureAwait(false);

        using var admin = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(admin, identity, isAdmin: true, isViewer: true).ConfigureAwait(false);
        await ExpectAsync(admin, Bootstrap, HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(admin, ManageKeys, HttpStatusCode.OK).ConfigureAwait(false);
        const string schedule = "/api/v1/operations/schedule";
        await ExpectAsync(admin, schedule, HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(viewer, schedule, HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(viewer, "/api/v1/operations/pipeline", HttpStatusCode.OK).ConfigureAwait(false);
        foreach (var path in new[] { "/api/v1/operations/settings", "/api/v1/operations/settings/schedule" })
        {
            await ExpectAsync(viewer, path, HttpStatusCode.OK).ConfigureAwait(false);
            await ExpectAsync(admin, path, HttpStatusCode.OK).ConfigureAwait(false);
            await ExpectAsync(api, path, HttpStatusCode.OK,
                identity.Token(scope: "hvo:sky:read", isViewer: true)).ConfigureAwait(false);
        }

        await AssertViewerRoutePoliciesAsync(fixture).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ViewerContinuityProjectsConfigurationWithoutRepairingDeploymentMarkerAsync()
    {
        const string continuity = "/api/internal/deployment/continuity";
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var viewer = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(viewer, identity, isAdmin: false, isViewer: true).ConfigureAwait(false);
        using var admin = fixture.CreateCameraAgentClient(Https);
        await CompleteLoginAsync(admin, identity, isAdmin: true, isViewer: true).ConfigureAwait(false);

        // An established deployment can still have a missing marker. An ordinary
        // owner load repairs it, whereas a Viewer read only projects file metadata.
        using var before = JsonDocument.Parse(await ReadBodyAsync(admin, continuity).ConfigureAwait(false));
        var marker = Path.Combine(fixture.StorageRoot, RetainedIntegrityLedger.IdentityMarkerName);
        Assert.IsTrue(File.Exists(marker));
        File.Delete(marker);
        using var response = JsonDocument.Parse(await ReadBodyAsync(viewer, continuity).ConfigureAwait(false));
        Assert.IsFalse(File.Exists(marker), "Viewer continuity must not republish deployment authority.");
        var result = response.RootElement;
        Assert.AreEqual(fixture.DeviceId, result.GetProperty("deviceId").GetString());
        foreach (var property in new[] { "expectedRigProfileVersion", "expectedRigProfileHash", "activeConfigurationSha256" })
        {
            Assert.AreEqual(before.RootElement.GetProperty(property).GetString(), result.GetProperty(property).GetString());
        }

        await ExpectAsync(viewer, continuity + "?fromCaptureSequence=1", HttpStatusCode.BadRequest).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(marker));
        await ExpectAsync(admin, continuity, HttpStatusCode.OK).ConfigureAwait(false);
        Assert.IsTrue(File.Exists(marker), "Admin continuity retains ordinary configure-and-repair behavior.");
    }

    [TestMethod]
    public async Task NotificationApiAndPageRedactDeliveryDetailsForViewerAsync()
    {
        const string smtpHost = "smtp.fixture.invalid";
        const string sender = "sender@fixture.invalid";
        const string recipient = "recipient@fixture.invalid";
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        var settings = OfflineIdentityProvider.Settings();
        settings["CameraAgent:Notifications:Smtp:Host"] = smtpHost;
        settings["CameraAgent:Notifications:Smtp:FromAddress"] = sender;
        settings["CameraAgent:Notifications:Smtp:Recipients:0"] = recipient;
        await fixture.InitializeAsync(identity.Install, settings, useRealAuthentication: true).ConfigureAwait(false);

        foreach (var admin in new[] { false, true })
        {
            using var browser = fixture.CreateCameraAgentClient(Https);
            await CompleteLoginAsync(browser, identity, isAdmin: admin, isViewer: !admin).ConfigureAwait(false);
            foreach (var path in new[] { "/api/v1/operations/notifications", "/operations/notifications" })
            {
                var body = await ReadBodyAsync(browser, path).ConfigureAwait(false);
                foreach (var detail in new[] { smtpHost, sender, recipient })
                {
                    Assert.AreEqual(admin, body.Contains(detail, StringComparison.Ordinal), $"{path}: {detail}, admin={admin}");
                }
            }
            using var forbidden = await browser.PostAsJsonAsync(Relative("/api/v1/operations/notifications/test"),
                new { target = "AllEnabled" }).ConfigureAwait(false);
            Assert.AreEqual(admin ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NotificationMachineEditorPreservesSmtpOptionsAndBoundCredentialsAsync(bool deliveryEnabled)
    {
        const string path = "/api/v1/operations/notifications";
        const string host = "relay.fixture.invalid";
        const string fromAddress = "camera@fixture.invalid";
        const string displayName = "Fixture Camera";
        const string recipient = "operator@fixture.invalid";
        const string username = "fixture-relay-account";
        const string password = "fixture-relay-password";
        const string replacement = "replacement-relay.fixture.invalid";
        using var identity = new OfflineIdentityProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(identity.Install, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);
        using var scope = fixture.CreateCameraAgentScope();
        var store = scope.ServiceProvider.GetRequiredService<IOperatorNotificationConfigProvider>();
        var ct = TestContext.CancellationToken;
        var initial = await store.GetSnapshotAsync(ct).ConfigureAwait(false);
        var seeded = await store.SaveAsync(new OperatorNotificationsUpdateRequest(initial.Version, new OperatorNotificationsOptions
        {
            Enabled = deliveryEnabled,
            Smtp = new SmtpNotificationOptions
            {
                Enabled = true,
                Host = host,
                FromAddress = fromAddress,
                FromDisplayName = displayName,
                Recipients = [recipient]
            },
            Events = new OperatorNotificationEventsOptions
            {
                CaptureStalledEnabled = false,
                CameraDisconnectedEnabled = false,
                DiskPressureEnabled = false,
                UpgradeOrRecoveryFailedEnabled = false,
                DailyHeartbeatEnabled = false
            }
        }, SmtpUsername: username, SmtpPassword: password), fixture.OwnerId, ct).ConfigureAwait(false);
        Assert.AreEqual(OperatorNotificationsSaveOutcome.Applied, seeded.Outcome, seeded.Message);

        using var reader = fixture.CreateCameraAgentClient(Https);
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            identity.Token(scope: "hvo:sky:read", isViewer: true));
        var readOnly = await ReadConfigurationAsync(reader).ConfigureAwait(false);
        Assert.AreEqual(string.Empty, readOnly["options"]!["smtp"]!["host"]!.GetValue<string>());
        Assert.AreEqual(string.Empty, readOnly["options"]!["smtp"]!["fromAddress"]!.GetValue<string>());
        Assert.AreEqual(0, readOnly["options"]!["smtp"]!["recipients"]!.AsArray().Count);
        using var forbidden = await reader.PutAsJsonAsync(Relative(path), new
        {
            expectedVersion = readOnly["version"]!.GetValue<string>(),
            options = readOnly["options"]
        }, ct).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await ExpectAsync(reader, path, HttpStatusCode.Forbidden,
            identity.Token(scope: "hvo:sky:write")).ConfigureAwait(false);

        using var editor = fixture.CreateCameraAgentClient(Https);
        editor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            identity.Token(scope: "hvo:sky:read hvo:sky:write"));
        var editable = await ReadConfigurationAsync(editor).ConfigureAwait(false);
        var options = editable["options"]!.AsObject();
        Assert.AreEqual(host, options["smtp"]!["host"]!.GetValue<string>());
        options["maxNotificationsPerHour"] = 20;
        var version = editable["version"]!.GetValue<string>();
        var saved = await SaveAsync(version, options, HttpStatusCode.OK).ConfigureAwait(false);
        var savedVersion = saved["configuration"]!["version"]!.GetValue<string>();
        Assert.AreNotEqual(version, savedVersion);
        await SaveAsync(version, options, HttpStatusCode.Conflict).ConfigureAwait(false);

        var effective = await store.GetEffectiveConfigurationAsync(ct).ConfigureAwait(false);
        Assert.AreEqual(deliveryEnabled, effective.Options.Enabled);
        Assert.IsTrue(effective.Options.Smtp.Enabled);
        Assert.AreEqual(20, effective.Options.MaxNotificationsPerHour);
        Assert.AreEqual(host, effective.Options.Smtp.Host);
        Assert.AreEqual(fromAddress, effective.Options.Smtp.FromAddress);
        Assert.AreEqual(displayName, effective.Options.Smtp.FromDisplayName);
        Assert.HasCount(1, effective.Options.Smtp.Recipients);
        Assert.AreEqual(recipient, effective.Options.Smtp.Recipients[0]);
        Assert.AreEqual(username, effective.Secrets.SmtpUsername);
        Assert.AreEqual(password, effective.Secrets.SmtpPassword);

        var current = await ReadConfigurationAsync(editor).ConfigureAwait(false);
        Assert.AreEqual(savedVersion, current["version"]!.GetValue<string>());
        var replacementOptions = current["options"]!.AsObject();
        replacementOptions["smtp"]!["host"] = replacement;
        await SaveAsync(savedVersion, replacementOptions, HttpStatusCode.OK).ConfigureAwait(false);
        var replaced = await store.GetEffectiveConfigurationAsync(ct).ConfigureAwait(false);
        Assert.AreEqual(replacement, replaced.Options.Smtp.Host);
        Assert.AreEqual(fromAddress, replaced.Options.Smtp.FromAddress);
        Assert.IsNull(replaced.Secrets.SmtpUsername);
        Assert.IsNull(replaced.Secrets.SmtpPassword);

        async Task<JsonNode> ReadConfigurationAsync(HttpClient client)
        {
            using var response = await client.GetAsync(Relative(path), ct).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            return (await ReadWithoutCredentialsAsync(response).ConfigureAwait(false))["configuration"]!;
        }

        async Task<JsonNode> SaveAsync(string expectedVersion, JsonObject requested, HttpStatusCode expectedStatus)
        {
            using var response = await editor.PutAsJsonAsync(Relative(path), new { expectedVersion, options = requested }, ct)
                .ConfigureAwait(false);
            Assert.AreEqual(expectedStatus, response.StatusCode);
            return await ReadWithoutCredentialsAsync(response).ConfigureAwait(false);
        }

        async Task<JsonNode> ReadWithoutCredentialsAsync(HttpResponseMessage response)
        {
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Assert.DoesNotContain(username, json, StringComparison.Ordinal);
            Assert.DoesNotContain(password, json, StringComparison.Ordinal);
            return JsonNode.Parse(json)!;
        }
    }

    [TestMethod]
    public async Task SitePageAndSettingsHideOwnerEmailAndPathForViewerAsync()
    {
        const string ownerEmail = "owner@cameraagent.integration";
        var directory = Directory.CreateTempSubdirectory("oidc-site-");
        var path = Path.Combine(directory.FullName, "appsettings.local.json");
        const string settingsJson = """
            { "CameraAgent": { "Site": {
                "ObservatoryName": "Fixture Observatory",
                "CameraName": "Fixture Camera",
                "OwnerContact": "owner@cameraagent.integration"
            } } }
            """;
        try
        {
            await File.WriteAllTextAsync(path, settingsJson, CancellationToken.None).ConfigureAwait(false);
            using var identity = new OfflineIdentityProvider();
            using var fixture = new CameraAgentIntegrationFixture();
            await fixture.InitializeAsync(services =>
            {
                identity.Install(services);
                services.AddSingleton(_ => new OperatorSettingsFile(path, static () => { }, static _ => []));
            }, OfflineIdentityProvider.Settings(), useRealAuthentication: true).ConfigureAwait(false);

            foreach (var admin in new[] { false, true })
            {
                using var browser = fixture.CreateCameraAgentClient(Https);
                await CompleteLoginAsync(browser, identity, isAdmin: admin, isViewer: !admin).ConfigureAwait(false);
                var html = await ReadBodyAsync(browser, "/operations/site").ConfigureAwait(false);
                Assert.Contains("Fixture Observatory", html);
                Assert.AreEqual(admin, html.Contains(path, StringComparison.Ordinal));
                Assert.AreEqual(admin, html.Contains(ownerEmail, StringComparison.Ordinal));
                using var settingsResponse = await browser.GetAsync(Relative("/api/v1/operations/settings/site")).ConfigureAwait(false);
                settingsResponse.EnsureSuccessStatusCode();
                Assert.IsTrue(settingsResponse.Headers.CacheControl?.Private);
                Assert.IsTrue(settingsResponse.Headers.CacheControl?.NoStore);
                var json = await settingsResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.Contains("Fixture Observatory", json);
                Assert.DoesNotContain(path, json);
                Assert.AreEqual(admin, json.Contains(ownerEmail, StringComparison.Ordinal));
            }
            Assert.AreEqual(settingsJson, await File.ReadAllTextAsync(path, CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertViewerRoutePoliciesAsync(CameraAgentIntegrationFixture fixture)
    {
        using var scope = fixture.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var endpoints = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var oidc = services.GetRequiredService<OidcSettings>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new("iss", oidc.Authority), new("sub", "route-probe"), new(oidc.RoleClaimType, oidc.ViewerRole)],
            CameraAgentOidcAuthentication.CookieScheme)
        {
            BootstrapContext = DateTimeOffset.UtcNow.AddMinutes(1)
        });
        var computeOnlyPosts = new HashSet<string>(StringComparer.Ordinal)
        {
            "PreviewCameraAgentPipeline",
            "PreviewCameraAgentSchedule",
            "PreviewCameraAgentAutomation",
            "GetCameraAgentAutomationSourceWindows",
            "PreviewCameraAgentProcessingGraphRevision",
            "PreviewCameraAgentSceneContent",
            "PreviewCameraAgentAutomationSettings",
            "/api/v1/operations/silo/retention/preview"
        };
        var readCount = 0;
        var deniedCount = 0;
        foreach (var endpoint in endpoints)
        {
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var read = policies.Any(policy => policy.Policy == CameraAgentAuthorizationPolicyNames.OperationsReadV1);
            var privileged = policies.Any(policy => policy.Policy is CameraAgentAuthorizationPolicyNames.OperationsMutateV1
                or CameraAgentAuthorizationPolicyNames.ApiKeyManagementV1
                or CameraAgentAuthorizationPolicyNames.OwnerBootstrapReadV1);
            if (!read && !privileged)
            {
                continue;
            }

            Assert.IsNull(endpoint.Metadata.GetMetadata<IAllowAnonymous>(), endpoint.DisplayName);
            var policy = (await AuthorizationPolicy.CombineAsync(provider, policies).ConfigureAwait(false))!;
            var context = new DefaultHttpContext { RequestServices = services, User = user };
            context.SetEndpoint(endpoint);
            var result = await authorization.AuthorizeAsync(user, context, policy).ConfigureAwait(false);
            if (privileged)
            {
                deniedCount++;
                Assert.IsFalse(result.Succeeded, endpoint.DisplayName);
            }
            if (read)
            {
                readCount++;
                Assert.IsTrue(result.Succeeded, endpoint.DisplayName);
                if (endpoint.Metadata.GetMetadata<ComponentTypeMetadata>() is not null)
                {
                    continue;
                }
                var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                Assert.IsNotNull(methods, endpoint.DisplayName);
                if (methods.Any(method => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)))
                {
                    var name = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? endpoint.RoutePattern.RawText!;
                    Assert.IsTrue(methods.All(HttpMethods.IsPost) && computeOnlyPosts.Remove(name), endpoint.DisplayName);
                }
            }
        }

        Assert.IsTrue(readCount > 20 && deniedCount > 20, $"Inspected {readCount} reads and {deniedCount} privileged routes.");
        Assert.IsEmpty(computeOnlyPosts);
    }
}
