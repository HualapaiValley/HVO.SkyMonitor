using System.Globalization;
using System.IO.Pipelines;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Settings;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentSettingsEndpointsTests
{
    private const string Put = "UpdateCameraAgentSettingsGroup";
    private const string Preview = "PreviewCameraAgentAutomationSettings";
    private static readonly OidcSettings Oidc = new() { Authority = "https://idp.invalid", ClientId = "browser" };

    [TestMethod]
    public async Task Endpoints_ReadWithTheReadPolicyAndWriteWithTheMutatePolicyAndAntiforgeryAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);

        foreach (var name in new[] { "GetCameraAgentSettingsCatalogue", "GetCameraAgentSettings", "GetCameraAgentSettingsGroup" })
        {
            var read = FindEndpoint(app, name);
            CollectionAssert.AreEqual(new[] { CameraAgentAuthorizationPolicyNames.OperationsReadV1 },
                read.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(static data => data.Policy).ToArray(), name);
            Assert.IsNull(read.Metadata.GetMetadata<IAntiforgeryMetadata>());
            StringAssert.StartsWith(read.RoutePattern.RawText, CameraAgentSettingsContract.Route, StringComparison.Ordinal);
        }
        var write = FindEndpoint(app, Put);
        CollectionAssert.AreEqual(new[] { CameraAgentAuthorizationPolicyNames.OperationsMutateV1 },
            write.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(static data => data.Policy).ToArray());
        Assert.IsTrue(write.Metadata.GetMetadata<IAntiforgeryMetadata>()!.RequiresValidation);
        Assert.AreEqual("/api/v1/operations/settings/{group}", write.RoutePattern.RawText);
        Assert.IsFalse(write.Metadata.OfType<IAllowAnonymous>().Any());
    }

    [TestMethod]
    public async Task Catalogue_And_Values_AreServedAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);

        var catalogue = await InvokeAsync(app, "GetCameraAgentSettingsCatalogue", Credential.Session).ConfigureAwait(false);
        var values = await InvokeAsync(app, "GetCameraAgentSettings", Credential.ReadKey).ConfigureAwait(false);
        var unknown = await InvokeAsync(app, "GetCameraAgentSettingsGroup", Credential.Session, group: "network")
            .ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status200OK, catalogue.Status);
        Assert.AreEqual(CameraAgentSettingsCatalogue.Groups.Count, JsonDocumentLength(catalogue.Body, "groups"));
        Assert.AreEqual(StatusCodes.Status200OK, values.Status);
        Assert.AreEqual(CameraAgentSettingsCatalogue.Groups.Count, JsonDocumentLength(values.Body, "groups"));
        Assert.AreEqual(StatusCodes.Status404NotFound, unknown.Status);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task SettingsViewerReadsDoNotPublishScheduleRolloverAsync(bool fullSettings, bool centered)
    {
        const string group = CameraAgentSettingsCatalogue.ScheduleGroup;
        var clock = new RolloverClock { UtcNow = new(2026, 12, 21, 23, 59, 0, TimeSpan.Zero) };
        using var harness = await CameraAgentSettingsHarness.CreateAsync(timeProvider: clock, centered: centered)
            .ConfigureAwait(false);
        using var app = CreateApp(harness);
        var durable = await harness.StageScheduleDraftAsync("draft", 2).ConfigureAwait(false);
        var original = harness.Runtime.Snapshot!;
        var admission = harness.MeteorAdmission.Snapshot;
        var rows = await harness.SchedulePreviewCountsAsync().ConfigureAwait(false);
        clock.UtcNow = original.Preview.PreviewEndUtc;
        Assert.AreEqual(centered, rows.AdmissionExpansions > 0);
        Assert.IsNull(await harness.Schedule.TryReadPreviewAsync(original.Revision, original.Location, clock.UtcNow,
            CancellationToken.None).ConfigureAwait(false));

        await AssertSettingsAsync(Credential.Viewer, canWrite: false).ConfigureAwait(false);
        Assert.AreEqual(rows, await harness.SchedulePreviewCountsAsync().ConfigureAwait(false),
            "A Viewer read must leave normal previews, admission expansions and intervals unchanged.");
        Assert.AreSame(original, harness.Runtime.Snapshot);
        Assert.AreSame(admission, harness.MeteorAdmission.Snapshot);
        var observed = await harness.Schedule.GetSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(durable.Version, observed.Version);
        Assert.AreEqual(durable.LastEvaluatedUtc, observed.LastEvaluatedUtc);
        Assert.AreEqual(durable.UpdatedUtc, observed.UpdatedUtc);

        await AssertSettingsAsync(Credential.Admin, canWrite: true).ConfigureAwait(false);
        Assert.AreEqual(clock.UtcNow, harness.Runtime.Snapshot!.Preview.PreviewStartUtc);
        var published = await harness.SchedulePreviewCountsAsync().ConfigureAwait(false);
        Assert.AreEqual(rows.Previews + 1, published.Previews);
        Assert.AreEqual(rows.AdmissionExpansions + (centered ? 1 : 0), published.AdmissionExpansions);
        Assert.IsGreaterThan(rows.Intervals, published.Intervals);

        // Read-only response metadata also applies to a read-scoped machine credential.
        clock.UtcNow = harness.Runtime.Snapshot.Preview.PreviewEndUtc;
        await AssertSettingsAsync(Credential.ReadKey, canWrite: false).ConfigureAwait(false);
        Assert.AreEqual(clock.UtcNow, harness.Runtime.Snapshot!.Preview.PreviewStartUtc);

        async Task AssertSettingsAsync(Credential credential, bool canWrite)
        {
            var response = await InvokeAsync(app, fullSettings ? "GetCameraAgentSettings" : "GetCameraAgentSettingsGroup",
                credential, group: fullSettings ? null : group).ConfigureAwait(false);
            Assert.AreEqual(StatusCodes.Status200OK, response.Status, response.Body);
            using var document = JsonDocument.Parse(response.Body);
            var state = fullSettings
                ? document.RootElement.GetProperty("groups").EnumerateArray().Single(item => item.GetProperty("group").GetString() == group)
                : document.RootElement;
            Assert.AreEqual(durable.Version.ToString(CultureInfo.InvariantCulture), state.GetProperty("version").GetString());
            Assert.AreEqual(canWrite, state.GetProperty("canWrite").GetBoolean());
            var field = state.GetProperty("settings")[0];
            Assert.AreEqual(canWrite, field.GetProperty("canWrite").GetBoolean());
            Assert.AreEqual(durable.ActiveRevision.RevisionId, field.GetProperty("value").GetString());
            Assert.AreEqual(durable.PendingRevision!.RevisionId, field.GetProperty("pendingValue").GetString());
            Assert.AreEqual(2, field.GetProperty("allowedValues").GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Put_FromASessionWithoutAnAntiforgeryToken_IsRefusedBeforeAnythingChangesAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("skyMap").ConfigureAwait(false)).Version;

        var response = await InvokeAsync(app, Put, Credential.Session, group: "skyMap",
            json: Body(version, 400), antiforgeryValid: false).ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status400BadRequest, response.Status);
        Assert.AreEqual(string.Empty, harness.ReadSettingsFile());
    }

    [TestMethod]
    [DataRow("session", true)]
    [DataRow("read-write-key", false)]
    public async Task Put_AppliesForTheSessionWithATokenAndForAKeyWithoutOneAsync(string credentialName, bool antiforgeryValid)
    {
        var credential = credentialName == "session" ? Credential.Session : Credential.ReadWriteKey;
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("skyMap").ConfigureAwait(false)).Version;

        var response = await InvokeAsync(app, Put, credential, group: "skyMap", json: Body(version, 400),
            antiforgeryValid: antiforgeryValid).ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status200OK, response.Status, response.Body);
        using var json = JsonDocument.Parse(response.Body);
        Assert.AreEqual("Applied", json.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(400, json.RootElement.GetProperty("group").GetProperty("settings")[0].GetProperty("value").GetInt32());
        Assert.AreEqual(400, harness.SceneObjectBound.Current);
    }

    [TestMethod]
    public async Task Put_RendererCandidateCapUsesTheVersionedOwnerSettingsRouteAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("virtualSky").ConfigureAwait(false)).Version;
        var body = JsonSerializer.Serialize(new
        {
            expectedVersion = version,
            values = new Dictionary<string, int> { ["virtualSky.rendererCandidateCap"] = 2000 }
        });

        var applied = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "virtualSky", json: body)
            .ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status200OK, applied.Status, applied.Body);
        Assert.AreEqual(2000, harness.SceneObjectBound.VirtualSkyOverride);
        var stale = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "virtualSky", json: body)
            .ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status409Conflict, stale.Status);
    }

    [TestMethod]
    public async Task Put_MapsEachRefusalToItsStatusAndCodeWithoutEchoingTheValueAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("skyMap").ConfigureAwait(false)).Version;

        var invalid = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "skyMap", json: Body(version, 98765))
            .ConfigureAwait(false);
        var conflict = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "skyMap", json: Body("stale", 400))
            .ConfigureAwait(false);
        var notFound = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "network", json: Body(version, 400))
            .ConfigureAwait(false);
        var twoKeys = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "skyMap", json: Body(version, 400),
            idempotencyKeys: ["one", "two"]).ConfigureAwait(false);
        var anonymous = await InvokeAsync(app, Put, Credential.None, group: "skyMap", json: Body(version, 400),
            antiforgeryValid: true).ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status400BadRequest, invalid.Status);
        using (var problem = JsonDocument.Parse(invalid.Body))
        {
            Assert.AreEqual("settings.invalid", problem.RootElement.GetProperty("code").GetString());
            Assert.AreEqual(CameraAgentSettingsCatalogue.MaximumSceneObjects.NumberRule,
                problem.RootElement.GetProperty("errors").GetProperty("skyMap.maximumObjects")[0].GetString());
        }
        Assert.DoesNotContain("98765", invalid.Body, StringComparison.Ordinal);
        Assert.AreEqual(StatusCodes.Status409Conflict, conflict.Status);
        using (var problem = JsonDocument.Parse(conflict.Body))
        {
            Assert.AreEqual("settings.conflict", problem.RootElement.GetProperty("code").GetString());
            Assert.AreEqual(version, problem.RootElement.GetProperty("group").GetProperty("version").GetString());
        }
        Assert.AreEqual(StatusCodes.Status404NotFound, notFound.Status);
        Assert.AreEqual(StatusCodes.Status400BadRequest, twoKeys.Status);
        Assert.AreEqual(StatusCodes.Status403Forbidden, anonymous.Status);
        Assert.AreEqual(string.Empty, harness.ReadSettingsFile());
    }

    [TestMethod]
    public async Task Put_OfAReadOnlySetting_IsAConflictNamingTheReasonAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync(moduleType: "test").ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("camera").ConfigureAwait(false)).Version;

        var response = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "camera",
            json: $$$"""{"expectedVersion":"{{{version}}}","values":{"camera.skyLighting":"ControlledNight"}}""")
            .ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status409Conflict, response.Status);
        using var problem = JsonDocument.Parse(response.Body);
        Assert.AreEqual("settings.readOnly", problem.RootElement.GetProperty("code").GetString());
        Assert.AreEqual("Sky lighting applies only to a virtual sky camera.",
            problem.RootElement.GetProperty("settings").GetProperty("camera.skyLighting").GetString());
    }

    [TestMethod]
    public async Task Put_WhenTheStoreReadFails_ReturnsUnavailableBeforeValidationOrReadOnlyAsync()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        var version = (await harness.GroupAsync("location").ConfigureAwait(false)).Version;
        harness.Location.FailRead = true;

        var response = await InvokeAsync(app, Put, Credential.ReadWriteKey, group: "location",
            json: $$$"""{"expectedVersion":"{{{version}}}","values":{"location.latitudeDegrees":31.5}}""")
            .ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, response.Status);
        using var problem = JsonDocument.Parse(response.Body);
        Assert.AreEqual("settings.unavailable", problem.RootElement.GetProperty("code").GetString());
        Assert.IsEmpty(harness.Location.Requests);
    }

    [TestMethod]
    [DataRow("GetCameraAgentAutomationProducts")]
    [DataRow("GetCameraAgentAutomationGraphUsage")]
    [DataRow(Preview)]
    public async Task AutomationReadsReturnSanitizedUnavailableWhenTheGraphStoreFails(string endpoint)
    {
        const string privatePath = "/secret/automation/graph.db";
        var graphs = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
        graphs.Setup(store => store.GetRegistryAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.Data.Sqlite.SqliteException(privatePath, 10));
        var automation = Mock.Of<ILocalAutomationStore>();
        using var harness = await CameraAgentSettingsHarness.CreateAsync(automations: automation,
            sourceCatalogue: accessor => new NightlyProductSourceCatalogue(
                graphs.Object, accessor, Mock.Of<ICaptureProcessingPipelineFactory>())).ConfigureAwait(false);
        using var app = CreateApp(harness, automation);

        var response = endpoint == Preview
            ? await InvokeAsync(app, endpoint, Credential.ReadKey, group: CameraAgentSettingsCatalogue.NightlyProductsGroup,
                json: """{"expectedVersion":"previous","values":{"nightlyProducts.sourceNodeId":"NightlyPreview"}}""").ConfigureAwait(false)
            : await InvokeAsync(app, endpoint, Credential.ReadKey).ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, response.Status);
        using var problem = JsonDocument.Parse(response.Body);
        Assert.AreEqual(endpoint == Preview ? "The settings preview could not be completed." : "Local automation state is unavailable.",
            problem.RootElement.GetProperty("title").GetString());
        Assert.DoesNotContain(privatePath, response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("SqliteException", response.Body, StringComparison.Ordinal);
    }

    private enum Credential
    {
        None,
        Session,
        Viewer,
        Admin,
        ReadKey,
        ReadWriteKey
    }

    private static string Body(string version, int limit)
        => $$$"""{"expectedVersion":"{{{version}}}","values":{"skyMap.maximumObjects":{{{limit}}}}}""";

    private static int JsonDocumentLength(string body, string property)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty(property).GetArrayLength();
    }

    [TestMethod]
    public async Task AutomationSettingsPreviewUsesTheVersionedSettingsContractWithoutWriting()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var app = CreateApp(harness);
        await using var appDispose = app.ConfigureAwait(false);
        const string endpointName = "PreviewCameraAgentAutomationSettings";
        Assert.AreEqual(CameraAgentAuthorizationPolicyNames.OperationsReadV1,
            FindEndpoint(app, endpointName).Metadata.GetMetadata<IAuthorizeData>()?.Policy);
        var group = await harness.GroupAsync("transientDetection").ConfigureAwait(false);
        var request = JsonSerializer.Serialize(new
        {
            expectedVersion = group.Version,
            values = new Dictionary<string, string>
            {
                ["transientDetection.mode"] = "Edge"
            }
        });
        var response = await InvokeAsync(app, endpointName, Credential.ReadKey, "transientDetection", request).ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status200OK, response.Status);
        using var document = JsonDocument.Parse(response.Body);
        Assert.AreEqual("transientDetection", document.RootElement.GetProperty("group").GetProperty("group").GetString());
        Assert.AreEqual(JsonValueKind.Null, document.RootElement.GetProperty("problem").ValueKind);
        Assert.AreEqual(string.Empty, harness.ReadSettingsFile());
    }

    [TestMethod]
    public async Task HostModulePutReturnsEffectiveAndPendingValuesAndRefusesStaleWrites()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var app = CreateApp(harness);
        const string group = "processingGraphs";
        var state = await harness.GroupAsync(group).ConfigureAwait(false);
        var body = JsonSerializer.Serialize(new
        {
            expectedVersion = state.Version,
            values = new Dictionary<string, int> { ["processingGraphs.replayMaximumConcurrency"] = 2 }
        });
        var saved = await InvokeAsync(app, Put, Credential.Session, group, body, antiforgeryValid: true).ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status200OK, saved.Status, saved.Body);
        using var result = JsonDocument.Parse(saved.Body);
        Assert.AreEqual("PendingRestart", result.RootElement.GetProperty("status").GetString());
        var field = result.RootElement.GetProperty("group").GetProperty("settings").EnumerateArray()
            .Single(item => item.GetProperty("key").GetString() == "processingGraphs.replayMaximumConcurrency");
        Assert.AreEqual(1, field.GetProperty("value").GetInt32());
        Assert.AreEqual(2, field.GetProperty("pendingValue").GetInt32());
        var stale = await InvokeAsync(app, Put, Credential.ReadWriteKey, group, body).ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status409Conflict, stale.Status);
    }

    private static WebApplication CreateApp(CameraAgentSettingsHarness harness, ILocalAutomationStore? automation = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(harness.Service);
        builder.Services.AddSingleton(Oidc);
        builder.Services.AddSingleton<IAuthorizationHandler>(new CameraAgentOidcAuthorizationHandler(Oidc, TimeProvider.System));
        builder.Services.AddAuthorization(options => options.AddPolicy(CameraAgentAuthorizationPolicyNames.OperationsMutateV1,
            policy => policy.RequireAuthenticatedUser().AddRequirements(CredentialRequirement.ReadWriteAccess)));
        builder.Services.AddSingleton<IAuthorizationHandler, CredentialAuthorizationHandler>();
        if (automation is not null)
        {
            builder.Services.AddSingleton(automation);
            builder.Services.AddSingleton(harness.Products!);
        }
        var app = builder.Build();
        app.MapCameraAgentSettingsEndpoints();
        if (automation is not null)
            app.MapCameraAgentAutomationOperationsEndpoints();
        return app;
    }

    private static RouteEndpoint FindEndpoint(WebApplication app, string name)
        => ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(candidate => candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == name);

    private static async Task<(int Status, string Body)> InvokeAsync(
        WebApplication app,
        string name,
        Credential credential,
        string? group = null,
        string? json = null,
        bool antiforgeryValid = false,
        string[]? idempotencyKeys = null)
    {
        var endpoint = FindEndpoint(app, name);
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            User = Principal(credential)
        };
        context.Request.Method = json is null ? HttpMethods.Get : name == Preview ? HttpMethods.Post : HttpMethods.Put;
        if (group is not null)
        {
            context.Request.RouteValues["group"] = group;
        }
        if (json is not null)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var stream = new MemoryStream(payload);
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = payload.Length;
            context.Request.Body = stream;
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetectionFeature());
            context.Features.Set<IRequestBodyPipeFeature>(new BodyPipeFeature(stream));
        }
        context.Features.Set<IAntiforgeryValidationFeature>(new AntiforgeryFeature(antiforgeryValid));
        if (idempotencyKeys is not null)
        {
            context.Request.Headers["Idempotency-Key"] = idempotencyKeys;
        }
        using var body = new MemoryStream();
        context.Response.Body = body;
        await endpoint.RequestDelegate!(context).ConfigureAwait(false);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static ClaimsPrincipal Principal(Credential credential)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, CameraAgentSettingsHarness.Actor),
            new(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
        ];
        return credential switch
        {
            Credential.None => new ClaimsPrincipal(new ClaimsIdentity()),
            Credential.Session => new ClaimsPrincipal(new ClaimsIdentity(claims, IdentityConstants.ApplicationScheme)),
            Credential.Viewer or Credential.Admin => new ClaimsPrincipal(new ClaimsIdentity(
                credential == Credential.Admin
                    ? [new("iss", Oidc.Authority), new(Oidc.RoleClaimType, Oidc.ViewerRole), new(Oidc.RoleClaimType, Oidc.AdminRole)]
                    : [new("iss", Oidc.Authority), new(Oidc.RoleClaimType, Oidc.ViewerRole)],
                CameraAgentOidcAuthentication.CookieScheme)
            { BootstrapContext = DateTimeOffset.UtcNow.AddMinutes(1) }),
            _ => new ClaimsPrincipal(new ClaimsIdentity(
                claims.Concat(
                [
                    new Claim(ApiKeyClaims.ApiKeyId, "0123456789abcdef"),
                    new Claim(ApiKeyClaims.AccessLevel, credential == Credential.ReadKey
                        ? nameof(ApiKeyAccessLevel.Read)
                        : nameof(ApiKeyAccessLevel.ReadWrite)),
                    new Claim(ApiKeyClaims.AuthenticationType, ApiKeyAuthenticationOptions.AuthenticationScheme)
                ]),
                ApiKeyAuthenticationOptions.AuthenticationScheme))
        };
    }

    private sealed class RolloverClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class AntiforgeryFeature(bool valid) : IAntiforgeryValidationFeature
    {
        public bool IsValid => valid;

        public Exception? Error => valid ? null : new AntiforgeryValidationException("No token.");
    }

    private sealed class BodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class BodyPipeFeature(Stream stream) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = PipeReader.Create(stream);
    }
}
