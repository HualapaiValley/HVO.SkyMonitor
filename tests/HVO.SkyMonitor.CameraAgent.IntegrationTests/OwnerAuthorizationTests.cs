using HVO.SkyMonitor.Astronomy;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Common.Deployment;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class OwnerAuthorizationTests
{
    private static readonly string[] RequiredScenePresentationInputs = ["ProjectedScene"];
    private static readonly string[] CalibrationBlockingDependents =
        ["CalibratedPreview", "LocalStorage", "Preview", "RollingCombination", "Telemetry"];

    [TestMethod]
    [DoNotParallelize]
    public async Task PendingOwnerCanReadBootstrapStatusButCannotUseOperationsAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await users.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            ownerId = owner.Id;
            owner.PasswordChangeRequired = true;
            Assert.IsTrue((await users.UpdateAsync(owner).ConfigureAwait(false)).Succeeded);
            var nonOwner = await users.FindByEmailAsync("bootstrap-status-non-owner@cameraagent.integration")
                .ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "bootstrap-status-non-owner@cameraagent.integration",
                    Email = "bootstrap-status-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                Assert.IsTrue((await users.CreateAsync(nonOwner, "BootstrapStatusNonOwner!418")
                    .ConfigureAwait(false)).Succeeded);
            }
            nonOwnerId = nonOwner.Id;
        }

        try
        {
            using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            using var anonymousStatus = await anonymousClient.GetAsync(
                new Uri(OwnerBootstrapGateMiddleware.StatusPath, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousStatus.StatusCode);
            using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
            using var nonOwnerStatus = await nonOwnerClient.GetAsync(
                new Uri(OwnerBootstrapGateMiddleware.StatusPath, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerStatus.StatusCode);

            using var client = AssemblyHooks.Fixture.CreateCameraAgentClient();
            client.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
            using var status = await client.GetAsync(
                new Uri(OwnerBootstrapGateMiddleware.StatusPath, UriKind.Relative)).ConfigureAwait(false);
            var statusJson = await status.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, status.StatusCode, statusJson);
            StringAssert.Contains(statusJson, OwnerBootstrapStates.TemporaryPassword, StringComparison.Ordinal);
            using var denied = await client.GetAsync(
                new Uri("/api/v1/operations/summary", UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.AreEqual(OwnerBootstrapStates.PasswordChangeRequired,
                denied.Headers.GetValues(OwnerBootstrapGateMiddleware.AuthorizationReasonHeader).Single());
            using var deniedCurrent = await client.GetAsync(
                new Uri("/api/v1/operations/gallery/current", UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Forbidden, deniedCurrent.StatusCode);

            using var healthClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            using var health = await healthClient.GetAsync(
                new Uri("/health", UriKind.Relative)).ConfigureAwait(false);
            var healthJson = await health.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, health.StatusCode, healthJson);
            StringAssert.Contains(healthJson, "owner-bootstrap", StringComparison.Ordinal);
            StringAssert.Contains(healthJson, "Owner bootstrap is operational.", StringComparison.Ordinal);
            Assert.IsFalse(healthJson.Contains(OwnerBootstrapStates.TemporaryPassword, StringComparison.Ordinal));
            Assert.IsFalse(healthJson.Contains(OwnerBootstrapStates.PasswordChangeRequired, StringComparison.Ordinal));
        }
        finally
        {
            using var scope = AssemblyHooks.Fixture.CreateCameraAgentScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await users.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            owner.PasswordChangeRequired = false;
            Assert.IsTrue((await users.UpdateAsync(owner).ConfigureAwait(false)).Succeeded);
        }
    }

    [TestMethod]
    public async Task BlazorFrameworkAssetIsServedWithoutAuthenticationAsync()
    {
        using var client = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var response = await client.GetAsync(
            new Uri("/_framework/blazor.web.js", UriKind.Relative)).ConfigureAwait(false);
        var payload = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        Assert.IsTrue(mediaType is "application/javascript" or "text/javascript", $"Unexpected media type '{mediaType}'.");
        Assert.IsGreaterThan(10_000, payload.Length);
        StringAssert.Contains(System.Text.Encoding.UTF8.GetString(payload), "window.Blazor", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task OperationsPoliciesAuthorizeOnlyConfiguredOwnerAsync()
    {
        using var scope = AssemblyHooks.Fixture.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var principalFactory = services.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>();
        var authorizationService = services.GetRequiredService<IAuthorizationService>();
        var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
        Assert.IsNotNull(owner);

        var nonOwner = await userManager.FindByEmailAsync("non-owner@cameraagent.integration").ConfigureAwait(false);
        if (nonOwner is null)
        {
            nonOwner = new ApplicationUser
            {
                UserName = "non-owner@cameraagent.integration",
                Email = "non-owner@cameraagent.integration",
                EmailConfirmed = true
            };
            var createResult = await userManager.CreateAsync(nonOwner, "IntegrationNonOwner!123").ConfigureAwait(false);
            Assert.IsTrue(createResult.Succeeded, string.Join(", ", createResult.Errors.Select(error => error.Description)));
        }

        var ownerPrincipal = await principalFactory.CreateAsync(owner).ConfigureAwait(false);
        var nonOwnerPrincipal = await principalFactory.CreateAsync(nonOwner).ConfigureAwait(false);
        var anonymousPrincipal = new ClaimsPrincipal(new ClaimsIdentity());

        foreach (var policyName in new[]
        {
            CameraAgentAuthorizationPolicyNames.OperationsReadV1,
            CameraAgentAuthorizationPolicyNames.OperationsMutateV1
        })
        {
            Assert.IsTrue((await authorizationService.AuthorizeAsync(ownerPrincipal, policyName).ConfigureAwait(false)).Succeeded);
            Assert.IsFalse((await authorizationService.AuthorizeAsync(nonOwnerPrincipal, policyName).ConfigureAwait(false)).Succeeded);
            Assert.IsFalse((await authorizationService.AuthorizeAsync(anonymousPrincipal, policyName).ConfigureAwait(false)).Succeeded);
        }
    }

    [TestMethod]
    public async Task EquipmentInspectionAndSizeBoundaryRequireOwnerAndAntiforgeryAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ownerId = (await users.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false))!.Id;
            var nonOwner = await users.FindByEmailAsync("equipment-non-owner@cameraagent.integration").ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "equipment-non-owner@cameraagent.integration",
                    Email = "equipment-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                Assert.IsTrue((await users.CreateAsync(nonOwner, "EquipmentNonOwner!123").ConfigureAwait(false)).Succeeded);
            }
            nonOwnerId = nonOwner.Id;
        }
        var path = new Uri("/api/v1/operations/rig-profiles/equipment/missing", UriKind.Relative);
        var postPath = new Uri("/api/v1/operations/rig-profiles/equipment", UriKind.Relative);
        using var anonymous = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var anonymousGet = await anonymous.GetAsync(path).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousGet.StatusCode);
        using var anonymousPost = await anonymous.PostAsJsonAsync(postPath, new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousPost.StatusCode);
        using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
        using var forbidden = await nonOwnerClient.GetAsync(path).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var forbiddenPost = await nonOwnerClient.PostAsJsonAsync(postPath, new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbiddenPost.StatusCode);
        using var owner = AssemblyHooks.Fixture.CreateCameraAgentClient();
        owner.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var missing = await owner.GetAsync(path).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        using var unprotected = await owner.PostAsJsonAsync(postPath, new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, unprotected.StatusCode);
        var token = await GetAntiforgeryTokenAsync(owner).ConfigureAwait(false);
        using var oversized = new HttpRequestMessage(HttpMethod.Post, postPath)
        {
            Content = new StringContent(new string('x', 1048577), System.Text.Encoding.UTF8, "application/json")
        };
        oversized.Headers.Add("RequestVerificationToken", token);
        using var rejected = await owner.SendAsync(oversized).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [TestMethod]
    public async Task RegistrationPagesDoNotEnumerateAccountsAsync()
    {
        using var client = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var knownResponse = await client.GetAsync(
            new Uri("/Account/RegisterConfirmation?email=owner%40cameraagent.integration", UriKind.Relative))
            .ConfigureAwait(false);
        using var unknownResponse = await client.GetAsync(
            new Uri("/Account/RegisterConfirmation?email=unknown%40cameraagent.integration", UriKind.Relative))
            .ConfigureAwait(false);
        var knownContent = await knownResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
        var unknownContent = await unknownResponse.Content.ReadAsStringAsync().ConfigureAwait(false);

        Assert.AreEqual(knownResponse.StatusCode, unknownResponse.StatusCode);
        StringAssert.Contains(knownContent, "Local self-registration is disabled.", StringComparison.Ordinal);
        StringAssert.Contains(unknownContent, "Local self-registration is disabled.", StringComparison.Ordinal);
        Assert.IsFalse(knownContent.Contains("Error finding user", StringComparison.Ordinal));
        Assert.IsFalse(unknownContent.Contains("Error finding user", StringComparison.Ordinal));
        Assert.IsFalse(knownContent.Contains("Please check your email", StringComparison.Ordinal));
        Assert.IsFalse(unknownContent.Contains("Please check your email", StringComparison.Ordinal));
        Assert.IsFalse(knownContent.Contains("owner@cameraagent.integration", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(unknownContent.Contains("unknown@cameraagent.integration", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task GalleryEndpointsEnforceOwnerReadPolicyAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            ownerId = owner.Id;
            var nonOwner = await userManager.FindByEmailAsync("gallery-non-owner@cameraagent.integration").ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "gallery-non-owner@cameraagent.integration",
                    Email = "gallery-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                var created = await userManager.CreateAsync(nonOwner, "GalleryNonOwner!123").ConfigureAwait(false);
                Assert.IsTrue(created.Succeeded, string.Join(", ", created.Errors.Select(static error => error.Description)));
            }
            nonOwnerId = nonOwner.Id;
        }

        using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var anonymousResponse = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/gallery", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        using var anonymousCurrent = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/gallery/current", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCurrent.StatusCode);
        using var anonymousPresentation = await anonymousClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/{Guid.NewGuid():D}/presentation", UriKind.Relative))
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousPresentation.StatusCode);
        using var anonymousMaterialization = await anonymousClient.PostAsJsonAsync(
            new Uri($"/api/v1/operations/gallery/{Guid.NewGuid():D}/materializations", UriKind.Relative),
            new { enabledLayerIdentitySha256 = Array.Empty<string>() }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousMaterialization.StatusCode);
        using var anonymousCalendar = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/gallery/calendar?from=2026-09-01&to=2026-09-03", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCalendar.StatusCode);
        using var anonymousProducts = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/gallery/products", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousProducts.StatusCode);

        using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
        using var nonOwnerResponse = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/gallery", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerResponse.StatusCode);
        using var nonOwnerCurrent = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/current", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerCurrent.StatusCode);
        using var nonOwnerPresentation = await nonOwnerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/{Guid.NewGuid():D}/presentation.svg", UriKind.Relative))
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerPresentation.StatusCode);
        using var nonOwnerMaterialization = await nonOwnerClient.PostAsJsonAsync(
            new Uri($"/api/v1/operations/gallery/{Guid.NewGuid():D}/materializations", UriKind.Relative),
            new { enabledLayerIdentitySha256 = Array.Empty<string>() }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerMaterialization.StatusCode);
        using var nonOwnerCalendar = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/calendar?from=2026-09-01&to=2026-09-03", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerCalendar.StatusCode);
        using var nonOwnerProduct = await nonOwnerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/products/{Guid.NewGuid():D}", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerProduct.StatusCode);

        using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var ownerResponse = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerResponse.StatusCode);
        using var ownerCurrent = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/current", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerCurrent.StatusCode);
        using var invalidQuery = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery?pageSize=101", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidQuery.StatusCode);
        using var missingDetail = await ownerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/{Guid.NewGuid():D}", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingDetail.StatusCode);
        using var ownerCalendar = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/calendar?from=2026-09-01&to=2026-09-03", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerCalendar.StatusCode);
        var calendar = await ownerCalendar.Content.ReadFromJsonAsync<CameraAgentGalleryCalendar>().ConfigureAwait(false);
        Assert.AreEqual(3, calendar?.Days.Count);
        Assert.AreEqual(SunriseReportingPeriod.CurrentVersion, calendar?.CalendarVersion);
        Assert.IsTrue(calendar!.Days.All(static day => day.Day.SunrisePeriod?.IsValid() == true));
        Assert.AreEqual(calendar.Days[0].Day.EndUtc, calendar.Days[1].Day.StartUtc);
        using var legacyCalendar = await ownerClient.GetAsync(new Uri(
            "/api/v1/operations/gallery/calendar?from=2026-09-01&to=2026-09-03&calendar=" + ObservingDayCalendar.LegacyNoonVersion,
            UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, legacyCalendar.StatusCode);
        var legacy = await legacyCalendar.Content.ReadFromJsonAsync<CameraAgentGalleryCalendar>().ConfigureAwait(false);
        Assert.AreEqual(ObservingDayCalendar.LegacyNoonVersion, legacy?.CalendarVersion);
        Assert.IsTrue(legacy!.Days.All(static day => day.Day.SunrisePeriod is null));
        using var unsupportedCalendar = await ownerClient.GetAsync(new Uri(
            "/api/v1/operations/gallery/calendar?from=2026-09-01&to=2026-09-03&calendar=future-calendar",
            UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, unsupportedCalendar.StatusCode);
        using var unboundedCalendar = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/calendar?from=2026-01-01&to=2026-12-31", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, unboundedCalendar.StatusCode);
        using var undatedCalendar = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/calendar", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, undatedCalendar.StatusCode);
        using var ownerProducts = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/products?pageSize=5", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerProducts.StatusCode);
        using var invalidProducts = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/gallery/products?kind=Timelapse", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidProducts.StatusCode);
        using var missingProduct = await ownerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/products/{Guid.NewGuid():D}", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingProduct.StatusCode);
        var missingCaptureId = Guid.NewGuid();
        using var missingPresentation = await ownerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/{missingCaptureId:D}/presentation", UriKind.Relative))
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingPresentation.StatusCode);
        using var missingSvg = await ownerClient.GetAsync(
            new Uri($"/api/v1/operations/gallery/{missingCaptureId:D}/presentation.svg", UriKind.Relative))
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingSvg.StatusCode);
        using var missingAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri($"/api/v1/operations/gallery/{missingCaptureId:D}/materializations", UriKind.Relative),
            new { enabledLayerIdentitySha256 = Array.Empty<string>() }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingAntiforgery.StatusCode);
        var antiforgery = await GetAntiforgeryTokenAsync(ownerClient).ConfigureAwait(false);
        using var missingMaterializationRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"/api/v1/operations/gallery/{missingCaptureId:D}/materializations", UriKind.Relative))
        {
            Content = JsonContent.Create(new { enabledLayerIdentitySha256 = Array.Empty<string>() })
        };
        missingMaterializationRequest.Headers.Add("RequestVerificationToken", antiforgery);
        using var missingMaterialization = await ownerClient.SendAsync(missingMaterializationRequest).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingMaterialization.StatusCode);
    }

    [TestMethod]
    public async Task DeploymentContinuityEndpointExposesOnlyOwnerSafeStateAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            ownerId = owner.Id;
            var nonOwner = await userManager.FindByEmailAsync("deployment-non-owner@cameraagent.integration")
                .ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "deployment-non-owner@cameraagent.integration",
                    Email = "deployment-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                var created = await userManager.CreateAsync(nonOwner, "DeploymentNonOwner!123").ConfigureAwait(false);
                Assert.IsTrue(created.Succeeded, string.Join(", ", created.Errors.Select(static error => error.Description)));
            }
            nonOwnerId = nonOwner.Id;
        }

        using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var anonymous = await anonymousClient.GetAsync(
            new Uri("/api/internal/deployment/continuity", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
        using var forbidden = await nonOwnerClient.GetAsync(
            new Uri("/api/internal/deployment/continuity", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var response = await ownerClient.GetAsync(
            new Uri("/api/internal/deployment/continuity", UriKind.Relative)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, json);
        StringAssert.Contains(json, AssemblyHooks.Fixture.DeviceId, StringComparison.Ordinal);
        Assert.IsFalse(json.Contains("verificationCode", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("deviceKey", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("registrationToken", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task DeploymentTelemetryRequiresOwnerAndExactCaptureArtifactCorrelationAsync()
    {
        var artifactId = Guid.NewGuid();
        string ownerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ownerId = (await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false))!.Id;
            scope.ServiceProvider.GetRequiredService<CapturePipelineTraceStore>().Record(
                42,
                Guid.NewGuid(),
                artifactId,
                new ActivityContext(
                    ActivityTraceId.CreateFromString("11111111111111111111111111111111"),
                    ActivitySpanId.CreateFromString("2222222222222222"),
                    ActivityTraceFlags.Recorded));
        }

        var path = $"/api/internal/deployment/telemetry?captureSequence=42&artifactId={artifactId:D}";
        using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var anonymous = await anonymousClient.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var mismatch = await ownerClient.GetAsync(
            new Uri($"/api/internal/deployment/telemetry?captureSequence=41&artifactId={artifactId:D}", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, mismatch.StatusCode);
        using var response = await ownerClient.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, json);
        StringAssert.Contains(json, artifactId.ToString("D"), StringComparison.OrdinalIgnoreCase);
        StringAssert.Contains(json, "11111111111111111111111111111111", StringComparison.Ordinal);
        Assert.IsFalse(json.Contains("request", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("payload", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task DeploymentMutationUsesOwnerCookieAuthorityAndAntiforgery()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ownerId = (await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false))!.Id;
            var nonOwner = await userManager.FindByEmailAsync("deployment-antiforgery-non-owner@cameraagent.integration").ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "deployment-antiforgery-non-owner@cameraagent.integration",
                    Email = "deployment-antiforgery-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                var created = await userManager.CreateAsync(nonOwner, "DeploymentNonOwner!456").ConfigureAwait(false);
                Assert.IsTrue(created.Succeeded);
            }
            nonOwnerId = nonOwner.Id;
        }

        using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var removedPasswordEndpoint = await anonymousClient.PostAsync(
            new Uri("/api/internal/deployment/session", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, removedPasswordEndpoint.StatusCode);
        using var anonymousMutation = await anonymousClient.PostAsync(
            new Uri("/api/internal/deployment/identity", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousMutation.StatusCode);

        using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
        using var nonOwnerToken = await nonOwnerClient.GetAsync(
            new Uri("/api/internal/deployment/antiforgery", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerToken.StatusCode);

        using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var missingToken = await ownerClient.PostAsync(
            new Uri("/api/internal/deployment/identity", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingToken.StatusCode);
        using var missingResetToken = await ownerClient.PostAsync(
            new Uri("/api/internal/deployment/measurement/reset", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingResetToken.StatusCode);
        using var tokenResponse = await ownerClient.GetAsync(
            new Uri("/api/internal/deployment/antiforgery", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, tokenResponse.StatusCode);
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        ownerClient.DefaultRequestHeaders.Add(
            tokenJson.RootElement.GetProperty("headerName").GetString()!,
            tokenJson.RootElement.GetProperty("requestToken").GetString()!);
        using var mutation = await ownerClient.PostAsync(
            new Uri("/api/internal/deployment/identity", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, mutation.StatusCode);
        using var reset = await ownerClient.PostAsync(
            new Uri("/api/internal/deployment/measurement/reset", UriKind.Relative), null).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, reset.StatusCode);
    }

    [TestMethod]
    public async Task OperationsSummaryAndMutationEndpointsEnforceOwnerAndAntiforgeryAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            ownerId = owner.Id;
            var nonOwner = await userManager.FindByEmailAsync("operations-non-owner@cameraagent.integration").ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "operations-non-owner@cameraagent.integration",
                    Email = "operations-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                var created = await userManager.CreateAsync(nonOwner, "OperationsNonOwner!123").ConfigureAwait(false);
                Assert.IsTrue(created.Succeeded, string.Join(", ", created.Errors.Select(static error => error.Description)));
            }
            nonOwnerId = nonOwner.Id;
        }

        using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        using var anonymousSummary = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/summary", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousSummary.StatusCode);
        using var anonymousSchedule = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/schedule", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousSchedule.StatusCode);
        using var anonymousRigProfiles = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/rig-profiles/", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousRigProfiles.StatusCode);
        using var anonymousPipeline = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/pipeline", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousPipeline.StatusCode);
        using var anonymousCalibration = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/calibration/status", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCalibration.StatusCode);
        using var anonymousEnvironmental = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/environmental/sources", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousEnvironmental.StatusCode);
        using var anonymousSkyMap = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/sky-map", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousSkyMap.StatusCode);
        using var anonymousManualLocation = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousManualLocation.StatusCode);
        using var anonymousAutomations = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/automations", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousAutomations.StatusCode);
        using var anonymousOrbital = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/orbital-elements", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousOrbital.StatusCode);
        using var anonymousTimeData = await anonymousClient.GetAsync(
            new Uri("/api/v1/operations/time-data", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousTimeData.StatusCode);

        using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
        using var nonOwnerSummary = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/summary", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerSummary.StatusCode);
        using var nonOwnerSchedule = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/schedule", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerSchedule.StatusCode);
        using var nonOwnerRigProfiles = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/rig-profiles/", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerRigProfiles.StatusCode);
        using var nonOwnerRigMutation = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/rig-profiles/profiles", UriKind.Relative),
            new { displayName = "Unauthorized rig" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerRigMutation.StatusCode);
        using var nonOwnerPipeline = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/pipeline", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerPipeline.StatusCode);
        using var nonOwnerCalibration = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/calibration/status", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerCalibration.StatusCode);
        using var nonOwnerEnvironmental = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/environmental/history", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerEnvironmental.StatusCode);
        using var nonOwnerSkyMap = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/sky-map", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerSkyMap.StatusCode);
        using var nonOwnerManualLocation = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerManualLocation.StatusCode);
        using var nonOwnerManualMutation = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative),
            new { latitudeDegrees = 10, longitudeDegrees = 20, elevationMeters = 30, timeZoneId = "UTC", expectedVersion = 1, expectedManualSequence = 0 })
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerManualMutation.StatusCode);
        using var nonOwnerAutomations = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/automations", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerAutomations.StatusCode);
        using var nonOwnerAutomationMutation = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/automations/definitions", UriKind.Relative),
            new
            {
                definitionId = "sky-temperature",
                name = "Sky temperature",
                enabled = true,
                taskKind = "EnvironmentalOnDemandAcquisition",
                taskTarget = "virtual-sky-temperature",
                triggerKind = "Periodic",
                triggerInterval = 3600,
                expectedVersion = 0
            }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerAutomationMutation.StatusCode);
        using var nonOwnerOrbital = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/orbital-elements", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerOrbital.StatusCode);
        using var nonOwnerTimeData = await nonOwnerClient.GetAsync(
            new Uri("/api/v1/operations/time-data", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerTimeData.StatusCode);
        using var nonOwnerOrbitalRefresh = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/orbital-elements/refresh", UriKind.Relative),
            new { reason = "unauthorized refresh" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerOrbitalRefresh.StatusCode);
        using var nonOwnerOrbitalResume = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/orbital-elements/resume", UriKind.Relative),
            new { expectedHaltSinceUtc = DateTimeOffset.UnixEpoch, reason = "unauthorized resume" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerOrbitalResume.StatusCode);
        using var nonOwnerMutation = await nonOwnerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/capture/resume", UriKind.Relative),
            new { reason = "test" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, nonOwnerMutation.StatusCode);

        using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        using var ownerSummary = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/summary", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerSummary.StatusCode);
        var summaryJson = await ownerSummary.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(summaryJson, "captureControl", StringComparison.Ordinal);
        Assert.IsFalse(summaryJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(summaryJson.Contains("leaseToken", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(summaryJson.Contains("deviceKey", StringComparison.OrdinalIgnoreCase));
        using var ownerSchedule = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/schedule", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerSchedule.StatusCode);
        var scheduleJson = await ownerSchedule.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.IsFalse(scheduleJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerRigProfiles = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/rig-profiles/", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerRigProfiles.StatusCode);
        var rigProfilesJson = await ownerRigProfiles.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(rigProfilesJson, "activeRevisionId", StringComparison.Ordinal);
        Assert.IsFalse(rigProfilesJson.Contains("moduleOptions", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(rigProfilesJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerSkyMap = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/sky-map", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerSkyMap.StatusCode);
        var skyMapJson = await ownerSkyMap.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(skyMapJson, "catalog", StringComparison.Ordinal);
        StringAssert.Contains(skyMapJson, "observer", StringComparison.Ordinal);
        Assert.IsFalse(skyMapJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(skyMapJson.Contains("file:", StringComparison.OrdinalIgnoreCase));
        using var ownerSkyMapOutOfRange = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/sky-map?atUtc=2000-01-01T00:00:00Z", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, ownerSkyMapOutOfRange.StatusCode);
        using var ownerManualLocation = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerManualLocation.StatusCode);
        var manualLocationJson = await ownerManualLocation.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(manualLocationJson, "knownVersion", StringComparison.Ordinal);
        Assert.IsFalse(manualLocationJson.Contains(
            AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerAutomations = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/automations", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerAutomations.StatusCode);
        var automationsJson = await ownerAutomations.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(automationsJson, "storeVersion", StringComparison.Ordinal);
        StringAssert.Contains(automationsJson, "registry", StringComparison.Ordinal);
        Assert.IsFalse(automationsJson.Contains(
            AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerOrbital = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/orbital-elements", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerOrbital.StatusCode);
        var orbitalJson = await ownerOrbital.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(orbitalJson, "hvo-orbital-refresh-status-v1", StringComparison.Ordinal);
        StringAssert.Contains(orbitalJson, "orbital.disabled", StringComparison.Ordinal);
        Assert.IsFalse(orbitalJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(orbitalJson.Contains("celestrak", StringComparison.OrdinalIgnoreCase));
        using var ownerTimeData = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/time-data", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerTimeData.StatusCode);
        var timeDataJson = await ownerTimeData.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(timeDataJson, "hvo-time-data-status-v1", StringComparison.Ordinal);
        StringAssert.Contains(timeDataJson, "\"refreshEnabled\":false", StringComparison.Ordinal);
        Assert.IsFalse(timeDataJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerPipeline = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/pipeline", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerPipeline.StatusCode);
        var pipelineJson = await ownerPipeline.Content.ReadAsStringAsync().ConfigureAwait(false);
        StringAssert.Contains(pipelineJson, "desiredSha256", StringComparison.Ordinal);
        StringAssert.Contains(pipelineJson, "effectiveSha256", StringComparison.Ordinal);
        Assert.IsFalse(pipelineJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        using var ownerCalibration = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/calibration/status", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerCalibration.StatusCode);
        var calibrationJson = await ownerCalibration.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.IsFalse(calibrationJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(calibrationJson.Contains("relativePath", StringComparison.OrdinalIgnoreCase));
        using var ownerEnvironmental = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/environmental/sources", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, ownerEnvironmental.StatusCode);
        var environmentalJson = await ownerEnvironmental.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.IsFalse(environmentalJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(environmentalJson.Contains("options", StringComparison.OrdinalIgnoreCase));
        using var invalidEnvironmentalPage = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/environmental/history?pageSize=101", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidEnvironmentalPage.StatusCode);
        using var invalidCalibrationPage = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/calibration/bundles?pageSize=101", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidCalibrationPage.StatusCode);
        using var missingCalibrationDetail = await ownerClient.GetAsync(
            new Uri("/api/v1/operations/calibration/bundles/missing", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.NotFound, missingCalibrationDetail.StatusCode);

        using var missingAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/capture/resume", UriKind.Relative),
            new { reason = "test" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingAntiforgery.StatusCode);
        using var missingScheduleAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/schedule/stage", UriKind.Relative),
            new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingScheduleAntiforgery.StatusCode);
        using var missingRigAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/rig-profiles/profiles", UriKind.Relative),
            new { displayName = "Unprotected rig" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingRigAntiforgery.StatusCode);
        using var missingCalibrationAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/calibration/acquisitions", UriKind.Relative),
            new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingCalibrationAntiforgery.StatusCode);
        using var missingEnvironmentalAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/environmental/sources/missing/acquisitions", UriKind.Relative),
            new { reason = "test" }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingEnvironmentalAntiforgery.StatusCode);
        using var missingManualLocationAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative),
            new { latitudeDegrees = 10, longitudeDegrees = 20, elevationMeters = 30, timeZoneId = "UTC", expectedVersion = 1, expectedManualSequence = 0 })
            .ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingManualLocationAntiforgery.StatusCode);
        using var missingAutomationAntiforgery = await ownerClient.PostAsJsonAsync(
            new Uri("/api/v1/operations/automations/definitions", UriKind.Relative),
            new
            {
                definitionId = "sky-temperature",
                name = "Sky temperature",
                enabled = true,
                taskKind = "EnvironmentalOnDemandAcquisition",
                taskTarget = "virtual-sky-temperature",
                triggerKind = "Periodic",
                triggerInterval = 3600,
                expectedVersion = 0
            }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingAutomationAntiforgery.StatusCode);
        // The orbital commands carry a valid Idempotency-Key and body, so the only thing missing is the antiforgery
        // token; the rejection must be the antiforgery one, not the key or body check (which would otherwise answer 400
        // or, for a disabled refresh, 409 orbital.disabled).
        using (var missingOrbitalRefreshAntiforgeryRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/orbital-elements/refresh", UriKind.Relative)))
        {
            missingOrbitalRefreshAntiforgeryRequest.Headers.Add("Idempotency-Key", $"orbital-{Guid.NewGuid():N}");
            missingOrbitalRefreshAntiforgeryRequest.Content = JsonContent.Create(new { reason = "unprotected refresh" });
            using var missingOrbitalRefreshAntiforgery = await ownerClient.SendAsync(missingOrbitalRefreshAntiforgeryRequest)
                .ConfigureAwait(false);
            var missingOrbitalRefreshAntiforgeryJson = await missingOrbitalRefreshAntiforgery.Content.ReadAsStringAsync()
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingOrbitalRefreshAntiforgery.StatusCode,
                missingOrbitalRefreshAntiforgeryJson);
            StringAssert.Contains(missingOrbitalRefreshAntiforgeryJson, "orbital.antiforgery-invalid", StringComparison.Ordinal);
        }
        using (var missingOrbitalResumeAntiforgeryRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/orbital-elements/resume", UriKind.Relative)))
        {
            missingOrbitalResumeAntiforgeryRequest.Headers.Add("Idempotency-Key", $"orbital-{Guid.NewGuid():N}");
            missingOrbitalResumeAntiforgeryRequest.Content = JsonContent.Create(new
            {
                expectedHaltSinceUtc = DateTimeOffset.UnixEpoch,
                reason = "unprotected resume"
            });
            using var missingOrbitalResumeAntiforgery = await ownerClient.SendAsync(missingOrbitalResumeAntiforgeryRequest)
                .ConfigureAwait(false);
            var missingOrbitalResumeAntiforgeryJson = await missingOrbitalResumeAntiforgery.Content.ReadAsStringAsync()
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingOrbitalResumeAntiforgery.StatusCode,
                missingOrbitalResumeAntiforgeryJson);
            StringAssert.Contains(missingOrbitalResumeAntiforgeryJson, "orbital.antiforgery-invalid", StringComparison.Ordinal);
        }

        var token = await GetAntiforgeryTokenAsync(ownerClient).ConfigureAwait(false);
        using (var authorizedRigRequest = new HttpRequestMessage(
            HttpMethod.Post, new Uri("/api/v1/operations/rig-profiles/profiles", UriKind.Relative)))
        {
            authorizedRigRequest.Headers.Add("RequestVerificationToken", token);
            authorizedRigRequest.Content = JsonContent.Create(new { displayName = "Authorized draft rig" });
            using var authorizedRig = await ownerClient.SendAsync(authorizedRigRequest).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, authorizedRig.StatusCode);
        }
        using (var missingEnvironmentalRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/environmental/sources/missing/acquisitions", UriKind.Relative)))
        {
            missingEnvironmentalRequest.Headers.Add("Idempotency-Key", $"environment-{Guid.NewGuid():N}");
            missingEnvironmentalRequest.Headers.Add("RequestVerificationToken", token);
            missingEnvironmentalRequest.Content = JsonContent.Create(new { reason = "integration verification" });
            using var missingEnvironmental = await ownerClient.SendAsync(missingEnvironmentalRequest).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.NotFound, missingEnvironmental.StatusCode);
        }
        using (var invalidCalibrationIdempotency = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/calibration/bundles/missing/activate", UriKind.Relative)))
        {
            invalidCalibrationIdempotency.Headers.Add("Idempotency-Key", new string('a', 129));
            invalidCalibrationIdempotency.Headers.Add("RequestVerificationToken", token);
            invalidCalibrationIdempotency.Content = JsonContent.Create(new
            {
                expectedVersion = 0,
                reason = "invalid idempotency key"
            });
            using var invalidCalibration = await ownerClient.SendAsync(invalidCalibrationIdempotency)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalidCalibration.StatusCode);
        }
        using (var missingManualVersionRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative)))
        {
            missingManualVersionRequest.Headers.Add("Idempotency-Key", $"manual-location-{Guid.NewGuid():N}");
            missingManualVersionRequest.Headers.Add("RequestVerificationToken", token);
            missingManualVersionRequest.Content = JsonContent.Create(new
            {
                latitudeDegrees = 10,
                longitudeDegrees = 20,
                elevationMeters = 30,
                timeZoneId = "UTC",
                expectedManualSequence = 0L,
                reason = "missing concurrency version"
            });
            using var missingManualVersion = await ownerClient.SendAsync(missingManualVersionRequest)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingManualVersion.StatusCode);
        }
        using (var staleManualVersionRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/deployment-location/manual", UriKind.Relative)))
        {
            staleManualVersionRequest.Headers.Add("Idempotency-Key", $"manual-location-{Guid.NewGuid():N}");
            staleManualVersionRequest.Headers.Add("RequestVerificationToken", token);
            staleManualVersionRequest.Content = JsonContent.Create(new
            {
                latitudeDegrees = 10,
                longitudeDegrees = 20,
                elevationMeters = 30,
                timeZoneId = "UTC",
                expectedVersion = 999_999L,
                expectedManualSequence = 0L,
                reason = "stale expected version"
            });
            using var staleManualVersion = await ownerClient.SendAsync(staleManualVersionRequest)
                .ConfigureAwait(false);
            // A stale expected version is rejected without appending a deployment version.
            Assert.AreEqual(HttpStatusCode.Conflict, staleManualVersion.StatusCode);
        }
        using (var missingAutomationVersionRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/automations/definitions", UriKind.Relative)))
        {
            missingAutomationVersionRequest.Headers.Add("Idempotency-Key", $"automation-{Guid.NewGuid():N}");
            missingAutomationVersionRequest.Headers.Add("RequestVerificationToken", token);
            missingAutomationVersionRequest.Content = JsonContent.Create(new
            {
                definitionId = "sky-temperature",
                name = "Sky temperature",
                enabled = true,
                taskKind = "EnvironmentalOnDemandAcquisition",
                taskTarget = "virtual-sky-temperature",
                triggerKind = "Periodic",
                triggerInterval = 3600
            });
            using var missingAutomationVersion = await ownerClient.SendAsync(missingAutomationVersionRequest)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingAutomationVersion.StatusCode);
        }
        using (var unregisteredAutomationRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/automations/definitions", UriKind.Relative)))
        {
            unregisteredAutomationRequest.Headers.Add("Idempotency-Key", $"automation-{Guid.NewGuid():N}");
            unregisteredAutomationRequest.Headers.Add("RequestVerificationToken", token);
            unregisteredAutomationRequest.Content = JsonContent.Create(new
            {
                definitionId = "sky-temperature",
                name = "Sky temperature",
                enabled = true,
                taskKind = "EnvironmentalOnDemandAcquisition",
                taskTarget = "/bin/sh -c reboot",
                triggerKind = "Periodic",
                triggerInterval = 3600,
                expectedVersion = 0
            });
            using var unregisteredAutomation = await ownerClient.SendAsync(unregisteredAutomationRequest)
                .ConfigureAwait(false);
            // A target that is not a registered environmental source is rejected; nothing durable changes
            // and no definition can ever name a command line.
            Assert.AreEqual(HttpStatusCode.BadRequest, unregisteredAutomation.StatusCode);
            var body = await unregisteredAutomation.Content.ReadAsStringAsync().ConfigureAwait(false);
            StringAssert.Contains(
                body, LocalAutomationContract.UnregisteredTargetReasonCode, StringComparison.Ordinal);
        }
        using (var staleAutomationRemovalRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/automations/definitions/sky-temperature/removal", UriKind.Relative)))
        {
            staleAutomationRemovalRequest.Headers.Add("Idempotency-Key", $"automation-{Guid.NewGuid():N}");
            staleAutomationRemovalRequest.Headers.Add("RequestVerificationToken", token);
            staleAutomationRemovalRequest.Content = JsonContent.Create(new { expectedVersion = 42L });
            using var staleAutomationRemoval = await ownerClient.SendAsync(staleAutomationRemovalRequest)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.NotFound, staleAutomationRemoval.StatusCode);
        }
        using (var keylessOrbitalRefreshRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/orbital-elements/refresh", UriKind.Relative)))
        {
            keylessOrbitalRefreshRequest.Headers.Add("RequestVerificationToken", token);
            keylessOrbitalRefreshRequest.Content = JsonContent.Create(new { reason = "missing idempotency key" });
            using var keylessOrbitalRefresh = await ownerClient.SendAsync(keylessOrbitalRefreshRequest)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, keylessOrbitalRefresh.StatusCode);
            StringAssert.Contains(await keylessOrbitalRefresh.Content.ReadAsStringAsync().ConfigureAwait(false),
                "orbital.refresh-invalid-idempotency-key", StringComparison.Ordinal);
        }
        using (var disabledOrbitalRefreshRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/orbital-elements/refresh", UriKind.Relative)))
        {
            disabledOrbitalRefreshRequest.Headers.Add("Idempotency-Key", $"orbital-{Guid.NewGuid():N}");
            disabledOrbitalRefreshRequest.Headers.Add("RequestVerificationToken", token);
            disabledOrbitalRefreshRequest.Content = JsonContent.Create(new { reason = "refresh while disabled" });
            using var disabledOrbitalRefresh = await ownerClient.SendAsync(disabledOrbitalRefreshRequest)
                .ConfigureAwait(false);
            // Refresh is disabled by default, so the owner's request is refused and no provider request is queued.
            Assert.AreEqual(HttpStatusCode.Conflict, disabledOrbitalRefresh.StatusCode);
            StringAssert.Contains(await disabledOrbitalRefresh.Content.ReadAsStringAsync().ConfigureAwait(false),
                "orbital.disabled", StringComparison.Ordinal);
        }
        using (var unhaltedOrbitalResumeRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/orbital-elements/resume", UriKind.Relative)))
        {
            unhaltedOrbitalResumeRequest.Headers.Add("Idempotency-Key", $"orbital-{Guid.NewGuid():N}");
            unhaltedOrbitalResumeRequest.Headers.Add("RequestVerificationToken", token);
            unhaltedOrbitalResumeRequest.Content = JsonContent.Create(new
            {
                expectedHaltSinceUtc = DateTimeOffset.UnixEpoch,
                reason = "resume without a halt"
            });
            using var unhaltedOrbitalResume = await ownerClient.SendAsync(unhaltedOrbitalResumeRequest)
                .ConfigureAwait(false);
            // The store is composed and available in the real host even while refresh is disabled.
            Assert.AreEqual(HttpStatusCode.Conflict, unhaltedOrbitalResume.StatusCode);
            StringAssert.Contains(await unhaltedOrbitalResume.Content.ReadAsStringAsync().ConfigureAwait(false),
                "orbital.no-halt", StringComparison.Ordinal);
        }
        using (var scheduleDocument = JsonDocument.Parse(scheduleJson))
        using (var missingVersionRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/schedule/stage", UriKind.Relative)))
        {
            missingVersionRequest.Headers.Add("Idempotency-Key", $"integration-stage-{Guid.NewGuid():N}");
            missingVersionRequest.Headers.Add("RequestVerificationToken", token);
            missingVersionRequest.Content = JsonContent.Create(new
            {
                profile = scheduleDocument.RootElement.GetProperty("activeRevision").GetProperty("profile"),
                basisRevisionId = scheduleDocument.RootElement.GetProperty("activeRevision").GetProperty("revisionId"),
                reason = "missing concurrency version"
            });
            using var missingVersion = await ownerClient.SendAsync(missingVersionRequest).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingVersion.StatusCode);
        }
        using (var scheduleDocument = JsonDocument.Parse(scheduleJson))
        using (var staleBasisRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/schedule/stage", UriKind.Relative)))
        {
            staleBasisRequest.Headers.Add("Idempotency-Key", $"integration-stale-basis-{Guid.NewGuid():N}");
            staleBasisRequest.Headers.Add("RequestVerificationToken", token);
            staleBasisRequest.Content = JsonContent.Create(new
            {
                profile = scheduleDocument.RootElement.GetProperty("activeRevision").GetProperty("profile"),
                basisRevisionId = Guid.NewGuid().ToString("N"),
                expectedVersion = scheduleDocument.RootElement.GetProperty("stateVersion").GetInt64(),
                reason = "stale basis verification"
            });
            using var staleBasis = await ownerClient.SendAsync(staleBasisRequest).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.NotFound, staleBasis.StatusCode);
        }
        using (var scheduleDocument = JsonDocument.Parse(scheduleJson))
        {
            using var pipelinePreview = await ownerClient.PostAsJsonAsync(
                new Uri("/api/v1/operations/pipeline/preview", UriKind.Relative),
                new
                {
                    profile = scheduleDocument.RootElement.GetProperty("activeRevision").GetProperty("profile"),
                    basisRevisionId = scheduleDocument.RootElement.GetProperty("activeRevision").GetProperty("revisionId")
                }).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, pipelinePreview.StatusCode);
            var previewJson = await pipelinePreview.Content.ReadAsStringAsync().ConfigureAwait(false);
            StringAssert.Contains(previewJson, "desiredNodes", StringComparison.Ordinal);
            Assert.IsFalse(previewJson.Contains(AssemblyHooks.Fixture.StorageRoot, StringComparison.OrdinalIgnoreCase));
        }
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/api/v1/operations/capture/resume", UriKind.Relative));
        request.Headers.Add("Idempotency-Key", $"integration-resume-{Guid.NewGuid():N}");
        request.Headers.Add("RequestVerificationToken", token);
        request.Content = JsonContent.Create(new { reason = "integration verification" });
        using var mutation = await ownerClient.SendAsync(request).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, mutation.StatusCode);
        using var result = JsonDocument.Parse(await mutation.Content.ReadAsStringAsync().ConfigureAwait(false));
        Assert.AreEqual((int)HVO.SkyMonitor.CameraAgent.Common.Capture.CaptureAdmissionState.Running,
            result.RootElement.GetProperty("state").GetInt32());
    }

    [TestMethod]
    public async Task PipelinePreviewClassifiesAndAppliesDisabledDependencyPolicyAsync()
    {
        using var scope = AssemblyHooks.Fixture.CreateCameraAgentScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
        Assert.IsNotNull(owner);
        using var client = AssemblyHooks.Fixture.CreateCameraAgentClient();
        client.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, owner.Id);
        using var schedule = await client.GetAsync(new Uri("/api/v1/operations/schedule", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, schedule.StatusCode);
        using var state = JsonDocument.Parse(await schedule.Content.ReadAsStringAsync().ConfigureAwait(false));
        var active = state.RootElement.GetProperty("activeRevision");
        var basisRevisionId = active.GetProperty("revisionId").GetString();
        var profile = JsonNode.Parse(active.GetProperty("profile").GetRawText())!;
        var steps = profile["processingSteps"]!.AsArray();
        var association = steps.Single(step => step!["id"]!.GetValue<string>() == "MeasuredStellarAssociations")!;
        association["enabled"] = false;

        var route = new Uri("/api/v1/operations/pipeline/preview", UriKind.Relative);
        using var accepted = await client.PostAsJsonAsync(route, new { profile, basisRevisionId }).ConfigureAwait(false);
        var payload = await accepted.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, payload);
        using var preview = JsonDocument.Parse(payload);
        Assert.AreEqual("reject-enabled-hard-dependent-v1", preview.RootElement.GetProperty("dependencyPolicy").GetString());
        var scenePresentation = preview.RootElement.GetProperty("nodeCatalog").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ScenePresentation");
        var dependencies = scenePresentation.GetProperty("dependencies").EnumerateArray()
            .ToDictionary(edge => edge.GetProperty("producerId").GetString()!, edge => edge.GetProperty("required").GetBoolean(),
                StringComparer.Ordinal);
        Assert.IsTrue(dependencies["ProjectedScene"]);
        Assert.IsFalse(dependencies["MeasuredStellarAssociations"]);
        var effective = preview.RootElement.GetProperty("effectiveNodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ScenePresentation");
        CollectionAssert.AreEqual(RequiredScenePresentationInputs,
            effective.GetProperty("dependencies").EnumerateArray().Select(dependency => dependency.GetString()).ToArray());

        association["enabled"] = true;
        var calibration = steps.Single(step => step!["id"]!.GetValue<string>() == "Calibration")!;
        calibration["enabled"] = false;
        var token = await GetAntiforgeryTokenAsync(client).ConfigureAwait(false);
        var expectedVersion = state.RootElement.GetProperty("stateVersion").GetInt64();
        var pipeline = new JsonObject
        {
            ["schemaVersion"] = "cameraagent-capture-pipeline-v2",
            ["dependencyPolicy"] = profile["dependencyPolicy"]!.DeepClone(),
            ["steps"] = steps.DeepClone()
        };
        var requests = new (string Path, object Body)[]
        {
            ("pipeline/preview", new { profile, basisRevisionId }),
            ("processing-graphs/revisions", new { name = "dependency-check", revision = "1", pipeline }),
            ("schedule/preview", new { profile, basisRevisionId }),
            ("schedule/stage", new { profile, basisRevisionId, expectedVersion })
        };
        foreach (var (path, body) in requests)
        {
            using var rejected = await ProposeAsync(path, body).ConfigureAwait(false);
            var rejectedPayload = await rejected.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode, $"{path}: {rejectedPayload}");
            using var problem = JsonDocument.Parse(rejectedPayload);
            Assert.AreEqual("reject-enabled-hard-dependent-v1", problem.RootElement.GetProperty("dependencyPolicy").GetString(), path);
            Assert.AreEqual("processing-graph.disabled-required-dependency", problem.RootElement.GetProperty("code").GetString(), path);
            var conflict = Assert.ContainsSingle(problem.RootElement.GetProperty("conflicts").EnumerateArray());
            Assert.AreEqual("Calibration", conflict.GetProperty("disabledNodeId").GetString(), path);
            // LocalStorage and Preview require Calibration through intermediate nodes.
            CollectionAssert.AreEqual(CalibrationBlockingDependents,
                conflict.GetProperty("blockingDependents").EnumerateArray().Select(dependent => dependent.GetString()).ToArray(), path);
        }

        calibration["enabled"] = true;
        profile["dependencyPolicy"] = "reject-enabled-dependent-v1";
        pipeline["dependencyPolicy"] = "reject-enabled-dependent-v1";
        pipeline["steps"] = steps.DeepClone();
        foreach (var (path, body) in requests)
        {
            using var retired = await ProposeAsync(path, body).ConfigureAwait(false);
            var response = await retired.Content.ReadAsStringAsync().ConfigureAwait(false);
            var expectedStatus = path.StartsWith("schedule/", StringComparison.Ordinal)
                ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity;
            Assert.AreEqual(expectedStatus, retired.StatusCode, $"{path}: {response}");
            using var problem = JsonDocument.Parse(response);
            Assert.IsFalse(problem.RootElement.TryGetProperty("conflicts", out _), path);
        }

        async Task<HttpResponseMessage> ProposeAsync(string path, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/operations/{path}", UriKind.Relative));
            request.Headers.Add("Idempotency-Key", $"dependency-check-{Guid.NewGuid():N}");
            request.Headers.Add("RequestVerificationToken", token);
            request.Content = JsonContent.Create(body);
            return await client.SendAsync(request).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task PipelinePreviewTreatsNonRequiredMeasuredAstrometryAsSupplementaryForStorageAndTelemetryAsync()
    {
        using var scope = AssemblyHooks.Fixture.CreateCameraAgentScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
        Assert.IsNotNull(owner);
        using var client = AssemblyHooks.Fixture.CreateCameraAgentClient();
        client.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, owner.Id);
        using var schedule = await client.GetAsync(new Uri("/api/v1/operations/schedule", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, schedule.StatusCode);
        using var state = JsonDocument.Parse(await schedule.Content.ReadAsStringAsync().ConfigureAwait(false));
        var active = state.RootElement.GetProperty("activeRevision");
        var basisRevisionId = active.GetProperty("revisionId").GetString();
        var profile = JsonNode.Parse(active.GetProperty("profile").GetRawText())!;
        var steps = profile["processingSteps"]!.AsArray();
        const string fitId = "optional-fit";
        var fit = new JsonObject { ["type"] = "MeasuredAstrometry", ["id"] = fitId, ["enabled"] = false, ["required"] = false };
        steps.Add(fit);
        string[] consumers = ["LocalStorage", "Telemetry"];
        foreach (var id in consumers)
        {
            steps.Single(step => step!["id"]!.GetValue<string>() == id)!["dependsOn"]!.AsArray().Add(fitId);
        }

        var route = new Uri("/api/v1/operations/pipeline/preview", UriKind.Relative);
        using var accepted = await client.PostAsJsonAsync(route, new { profile, basisRevisionId }).ConfigureAwait(false);
        var payload = await accepted.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, payload);
        using var preview = JsonDocument.Parse(payload);
        foreach (var id in consumers)
        {
            var node = preview.RootElement.GetProperty("nodeCatalog").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
            var edge = node.GetProperty("dependencies").EnumerateArray().Single(item => item.GetProperty("producerId").GetString() == fitId);
            Assert.IsFalse(edge.GetProperty("required").GetBoolean(), id);
            var effective = preview.RootElement.GetProperty("effectiveNodes").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
            Assert.IsFalse(effective.GetProperty("dependencies").EnumerateArray().Any(dependency => dependency.GetString() == fitId), id);
        }

        fit["required"] = true;
        using var rejected = await client.PostAsJsonAsync(route, new { profile, basisRevisionId }).ConfigureAwait(false);
        var rejectedPayload = await rejected.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode, rejectedPayload);
        using var problem = JsonDocument.Parse(rejectedPayload);
        var conflict = Assert.ContainsSingle(problem.RootElement.GetProperty("conflicts").EnumerateArray());
        Assert.AreEqual(fitId, conflict.GetProperty("disabledNodeId").GetString());
        CollectionAssert.AreEqual(consumers,
            conflict.GetProperty("blockingDependents").EnumerateArray().Select(dependent => dependent.GetString()).ToArray());
    }

    [TestMethod]
    public async Task LatestFramesDeviceAndOperatorPagesAreOwnerGatedAsync()
    {
        string ownerId;
        string nonOwnerId;
        using (var scope = AssemblyHooks.Fixture.CreateCameraAgentScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = await userManager.FindByEmailAsync("owner@cameraagent.integration").ConfigureAwait(false);
            Assert.IsNotNull(owner);
            ownerId = owner.Id;
            var nonOwner = await userManager.FindByEmailAsync("page-non-owner@cameraagent.integration").ConfigureAwait(false);
            if (nonOwner is null)
            {
                nonOwner = new ApplicationUser
                {
                    UserName = "page-non-owner@cameraagent.integration",
                    Email = "page-non-owner@cameraagent.integration",
                    EmailConfirmed = true
                };
                var created = await userManager.CreateAsync(nonOwner, "PageNonOwner!123").ConfigureAwait(false);
                Assert.IsTrue(created.Succeeded, string.Join(", ", created.Errors.Select(static error => error.Description)));
            }
            nonOwnerId = nonOwner.Id;
        }

        foreach (var endpoint in new[]
        {
            "/api/v1.0/frames/latest",
            "/api/v1.0/frames/raw",
            "/api/v1.0/frames/processed"
        })
        {
            using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            using var anonymous = await anonymousClient.GetAsync(new Uri(endpoint, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode, endpoint);

            using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
            using var forbidden = await nonOwnerClient.GetAsync(new Uri(endpoint, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode, endpoint);

            using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
            using var owner = await ownerClient.GetAsync(new Uri(endpoint, UriKind.Relative)).ConfigureAwait(false);
            Assert.IsTrue(owner.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, endpoint);
        }

        foreach (var page in new[]
        {
            (Path: "/", Expected: "Current sky"),
            (Path: "/operations", Expected: "Operate this camera and inspect local acquisition"),
            (Path: "/gallery", Expected: "Archive"),
            (Path: "/schedule", Expected: "Capture / deterministic admission"),
            (Path: "/calibration", Expected: "Capture / immutable references"),
            (Path: "/environmental", Expected: "Environment"),
            (Path: "/system", Expected: "System / bounded diagnostics"),
            (Path: "/operations/schedule", Expected: "Capture / deterministic admission"),
            (Path: "/operations/calibration", Expected: "Capture / immutable references"),
            (Path: "/operations/focus", Expected: "Capture / manual optical setup"),
            (Path: "/operations/camera", Expected: "Camera &amp; rig"),
            (Path: "/operations/pipeline", Expected: "Processing / configured dependency graph"),
            (Path: "/operations/environment", Expected: "Processing / independent observations"),
            (Path: "/operations/transients", Expected: "Processing / independent detector lane"),
            (Path: "/operations/automations", Expected: "Automations"),
            (Path: "/operations/storage", Expected: "Storage &amp; retention"),
            (Path: "/operations/data", Expected: "Storage &amp; retention"),
            (Path: "/operations/site", Expected: "Observatory &amp; location"),
            (Path: "/operations/sky-map", Expected: "Observatory &amp; location"),
            (Path: "/operations/pipeline/executions", Expected: "Processing executions"),
            (Path: "/operations/pipeline/graphs", Expected: "Named graphs"),
            (Path: "/operations/pipeline/graphs/new", Expected: "Draft graph"),
            (Path: "/operations/pipeline/replays/new", Expected: "Submit this capture for replay"),
            (Path: "/operations/health", Expected: "System / bounded diagnostics"),
            (Path: "/operations/control", Expected: "System / authenticated local actions"),
            (Path: "/operations/software", Expected: "System / verified local assets")
        })
        {
            using var anonymousClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            using var anonymous = await anonymousClient.GetAsync(new Uri(page.Path, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Redirect, anonymous.StatusCode, page.Path);
            StringAssert.Contains(anonymous.Headers.Location?.OriginalString ?? string.Empty, "/Account/Login", StringComparison.Ordinal, page.Path);

            using var nonOwnerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            nonOwnerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, nonOwnerId);
            using var nonOwner = await nonOwnerClient.GetAsync(new Uri(page.Path, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Redirect, nonOwner.StatusCode, page.Path);
            Assert.AreEqual("/Account/AccessDenied", nonOwner.Headers.Location?.OriginalString, page.Path);

            using var ownerClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
            ownerClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
            using var owner = await ownerClient.GetAsync(new Uri(page.Path, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, owner.StatusCode, page.Path);
            var ownerHtml = await owner.Content.ReadAsStringAsync().ConfigureAwait(false);
            StringAssert.Contains(ownerHtml, page.Expected, StringComparison.Ordinal, page.Path);
        }

        using var retiredRouteClient = AssemblyHooks.Fixture.CreateCameraAgentClient();
        retiredRouteClient.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, ownerId);
        foreach (var path in new[] { "/operations/delivery", "/operations/registration", "/devices/bootstrap" })
        {
            using var response = await retiredRouteClient.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, path);
        }
    }

    private static async Task<string> GetAntiforgeryTokenAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/Account/Login", UriKind.Relative)).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        const string name = "name=\"__RequestVerificationToken\"";
        var nameIndex = html.IndexOf(name, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, nameIndex);
        const string value = "value=\"";
        var valueIndex = html.IndexOf(value, nameIndex, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, valueIndex);
        valueIndex += value.Length;
        var endIndex = html.IndexOf('"', valueIndex);
        Assert.IsGreaterThan(valueIndex, endIndex);
        return WebUtility.HtmlDecode(html[valueIndex..endIndex]);
    }
}
