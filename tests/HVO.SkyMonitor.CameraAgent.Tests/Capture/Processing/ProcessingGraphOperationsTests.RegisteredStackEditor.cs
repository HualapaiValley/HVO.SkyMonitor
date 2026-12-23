using System.Security.Claims;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Common.Security;
using HVO.SkyMonitor.TestSupport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task RegisteredStackCatalogEditorKeepsInstalledPinFromEquipmentIncompatiblePendingDraft()
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-pending-editor");
        try
        {
            var (initial, replacement) = await StartCatalogEditorSiteAsync(root, selectedRig: true, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var before = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var installedPin = ReadEditorProfilePin(before.PendingRevision!.Profile);
            Assert.IsNotNull(installedPin);
            Assert.AreEqual(CenteredStackPreset.ReadCatalogPin(replacement.Pipeline.Steps), installedPin);
            Assert.AreEqual(CenteredStackPreset.ReadCatalogPin(initial.Pipeline.Steps), ReadEditorProfilePin(before.ActiveRevision.Profile));
            Assert.IsNull(before.PendingRevision.Profile.Rig.HorizonObstruction);

            var guidance = await AssertAnonymousCatalogGuidanceAsync(health, "edit the pending draft", token,
                before.ActiveRevision, before.PendingRevision).ConfigureAwait(false);
            StringAssert.Contains(guidance, "Complete any pending named-rig restart first", StringComparison.Ordinal);
            StringAssert.Contains(guidance, "hvo-sky-install catalog select", StringComparison.Ordinal);

            using var telemetry = new CameraAgentOperatorTelemetry();
            var editor = CreateCatalogScheduleEditor(restarted, runtime, graphs, telemetry);
            var state = await editor.GetAsync(token).ConfigureAwait(false);
            Assert.IsTrue(state.IsSuccess);
            var view = state.Value!;
            var basis = view.PendingRevision!;
            Assert.AreEqual(before.PendingRevision.RevisionId, basis.RevisionId);
            Assert.IsNull(basis.Profile.ProcessingSteps.Single(step => step.Id == "StackAstrometry").Options);
            var edited = basis.Profile with { Module = view.ActiveRevision.Profile.Module, Rig = view.ActiveRevision.Profile.Rig };
            var saved = await editor.StageAsync(CameraAgentScheduleUiService.SerializeProfile(edited), basis.RevisionId,
                view.StateVersion, "save-pending-equipment", null, token).ConfigureAwait(false);
            Assert.IsTrue(saved.IsSuccess, saved.Message);
            var revision = saved.Value!.PendingRevision!;
            var retained = await store.GetRevisionAsync(revision.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(installedPin, ReadEditorProfilePin(retained.Profile));

            await AssertAnonymousCatalogGuidanceAsync(health, "choose Review apply for the pending draft", token,
                retained, view.ActiveRevision).ConfigureAwait(false);
            var applied = await editor.ActivateAsync(revision.RevisionId, saved.Value.Version, "apply-pending-equipment",
                null, token).ConfigureAwait(false);
            Assert.IsTrue(applied.IsSuccess, applied.Message);
            Assert.AreEqual(view.ActiveRevision.Profile.Rig.HorizonObstruction!.ComputeIdentitySha256(),
                applied.Value!.ActiveRevision.Profile.Rig.HorizonObstruction!.ComputeIdentitySha256());
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RegisteredStackCatalogEditorKeepsActivePinWithoutMatchingPendingDraft(bool incompatibleHistory)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-active-editor");
        try
        {
            var (initial, replacement) = await StartCatalogEditorSiteAsync(root, incompatibleHistory, token).ConfigureAwait(false);
            CaptureScheduleRevisionSnapshot fileDraft;
            using (var switched = CreateRegisteredStackHealthProvider(root))
            {
                var (_, runtime, _) = await StartRegisteredStackHealthAsync(switched, replacement, token).ConfigureAwait(false);
                var schedule = await switched.GetRequiredService<SqliteCaptureScheduleStore>().GetSnapshotAsync(token).ConfigureAwait(false);
                var active = schedule.ActiveRevision;
                fileDraft = schedule.PendingRevision!;
                if (!incompatibleHistory)
                {
                    for (var gain = 151; gain <= 171; gain++)
                        schedule = await runtime.StageFromBasisAsync(WithCatalogTestGain(active.Profile, gain), active.RevisionId,
                            $"history-edit-{gain}", schedule.Version, "owner", null, token).ConfigureAwait(false);
                }
                await runtime.StageFromBasisAsync(active.Profile, active.RevisionId, "clear-matching-draft",
                    schedule.Version, "owner", null, token).ConfigureAwait(false);
            }

            string activeId;
            using (var restarted = CreateRegisteredStackHealthProvider(root))
            {
                // An unchanged file profile does not re-stage the cleared draft.
                var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
                var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
                using var telemetry = new CameraAgentOperatorTelemetry();
                var editor = CreateCatalogScheduleEditor(restarted, runtime, graphs, telemetry);
                var state = await editor.GetAsync(token).ConfigureAwait(false);
                Assert.IsTrue(state.IsSuccess);
                var view = state.Value!;
                Assert.IsNull(view.PendingRevision);
                Assert.AreEqual(incompatibleHistory, view.History.Any(revision => revision.RevisionId == fileDraft.RevisionId));
                if (incompatibleHistory)
                {
                    Assert.IsNotNull(view.ActiveRevision.Profile.Rig.HorizonObstruction);
                    Assert.IsNull(fileDraft.Profile.Rig.HorizonObstruction);
                }
                else
                    Assert.HasCount(20, view.History);

                var active = view.ActiveRevision;
                activeId = active.RevisionId;
                var initialGuidance = await AssertAnonymousCatalogGuidanceAsync(health, "pins a different star catalog",
                    token, active, fileDraft).ConfigureAwait(false);

                var json = JsonNode.Parse(CameraAgentScheduleUiService.SerializeProfile(WithCatalogTestGain(active.Profile, 190)))!;
                var step = json["processingSteps"]!.AsArray().Single(node => (string?)node!["id"] == "StackAstrometry")!;
                var fileSolver = fileDraft.Profile.ProcessingSteps.Single(step => step.Id == "StackAstrometry");
                step["options"] = JsonNode.Parse(fileSolver.Options!.Value.GetRawText());
                var submitted = json.ToJsonString();
                Assert.AreEqual(ReadEditorProfilePin(fileDraft.Profile),
                    ReadEditorProfilePin(CameraAgentScheduleUiService.ParseProfile(submitted)));
                var saved = await editor.StageAsync(submitted, active.RevisionId, view.StateVersion,
                    "attempt-pin-edit", null, token).ConfigureAwait(false);
                Assert.IsTrue(saved.IsSuccess, saved.Message);
                var retained = await store.GetRevisionAsync(saved.Value!.PendingRevision!.RevisionId, token).ConfigureAwait(false);
                var oldPin = CenteredStackPreset.ReadCatalogPin(initial.Pipeline.Steps);
                Assert.AreEqual(oldPin, ReadEditorProfilePin(retained.Profile));
                Assert.AreNotEqual(ReadEditorProfilePin(fileDraft.Profile), ReadEditorProfilePin(retained.Profile));
                AssertRestoreCatalogOnly(initialGuidance);
                AssertRestoreCatalogOnly(await AssertAnonymousCatalogGuidanceAsync(health, "pins a different star catalog",
                    token, active, retained).ConfigureAwait(false));
            }

            using var restored = CreateRegisteredStackHealthProvider(root);
            var (restoredHealth, restoredRuntime, _) =
                await StartRegisteredStackHealthAsync(restored, initial, token).ConfigureAwait(false);
            Assert.AreEqual(activeId, restoredRuntime.Snapshot!.Revision.RevisionId);
            Assert.AreEqual(HealthStatus.Healthy, (await restoredHealth.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void AssertRestoreCatalogOnly(string guidance)
    {
        Assert.IsFalse(guidance.Contains("save an edited profile", StringComparison.OrdinalIgnoreCase), guidance);
        Assert.IsFalse(guidance.Contains("edit the pending draft", StringComparison.OrdinalIgnoreCase), guidance);
        Assert.IsFalse(guidance.Contains("Revision history", StringComparison.Ordinal), guidance);
        StringAssert.Contains(guidance, "hvo-sky-install catalog select", StringComparison.Ordinal);
        StringAssert.Contains(guidance, "preserve the existing solver options", StringComparison.Ordinal);
    }

    private static async Task<(CameraModuleConfig Initial, CameraModuleConfig Replacement)> StartCatalogEditorSiteAsync(
        string root, bool selectedRig, CancellationToken token)
    {
        var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
        var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
        using var original = CreateRegisteredStackHealthProvider(root);
        await StartRegisteredStackHealthAsync(original, initial, token).ConfigureAwait(false);
        if (selectedRig)
            await SelectManualHorizonAsync(original, initial, token).ConfigureAwait(false);
        return (initial, await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false));
    }

    private static MeasuredAstrometryCatalogSelection? ReadEditorProfilePin(LocalCaptureProfileDefinition profile) =>
        ReadSolverPin(profile.ProcessingSteps.Single(step => step.Id == "StackAstrometry"));

    private static CameraAgentScheduleUiService CreateCatalogScheduleEditor(IServiceProvider provider,
        CaptureScheduleRuntimeCoordinator runtime, ProcessingGraphOperationsCoordinator graphs, CameraAgentOperatorTelemetry telemetry)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner"),
            new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)], IdentityConstants.ApplicationScheme));
        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(service => service.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));
        var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
        authorization.Setup(service => service.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsReadV1))
            .ReturnsAsync(AuthorizationResult.Success());
        authorization.Setup(service => service.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsMutateV1))
            .ReturnsAsync(AuthorizationResult.Success());
        return new CameraAgentScheduleUiService(authentication.Object, authorization.Object, runtime,
            provider.GetRequiredService<SqliteCaptureScheduleStore>(), provider.GetRequiredService<ICameraAgentConfigurationAccessor>(),
            provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), telemetry, TimeProvider.System,
            NullLogger<CameraAgentScheduleUiService>.Instance, graphs);
    }
}
