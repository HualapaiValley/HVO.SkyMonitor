using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RegisteredStackCatalogRecoveryRequiresSelectedRigEquipment(bool useHistory)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-catalog-rig");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            var replacement = await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false);
            using (var provider = CreateRegisteredStackHealthProvider(root))
            {
                await StartRegisteredStackHealthAsync(provider, initial, token).ConfigureAwait(false);
                await SelectManualHorizonAsync(provider, initial, token).ConfigureAwait(false);
            }

            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var schedule = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var active = schedule.ActiveRevision;
            var fileDraft = schedule.PendingRevision!;
            Assert.AreEqual("file-draft", fileDraft.Source);
            var horizon = active.Profile.Rig.HorizonObstruction!;
            Assert.AreEqual(HorizonObstructionSource.Manual, horizon.Source);
            Assert.HasCount(4, horizon.Samples);
            Assert.IsNull(fileDraft.Profile.Rig.HorizonObstruction);
            if (useHistory)
            {
                schedule = await runtime.StageFromBasisAsync(active.Profile, active.RevisionId, "clear-incompatible",
                    schedule.Version, "owner", null, token).ConfigureAwait(false);
                var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
                Assert.IsNull(state.PendingRevision);
                Assert.IsTrue(state.History.Any(revision => revision.RevisionId == fileDraft.RevisionId));
            }

            var conflict = await Assert.ThrowsExactlyAsync<CaptureScheduleStoreConflictException>(() =>
                runtime.ActivateAsync(fileDraft.RevisionId, "try-incompatible", schedule.Version, "owner", null, token)).ConfigureAwait(false);
            StringAssert.Contains(conflict.Message, "equipment differs from the selected named rig", StringComparison.Ordinal);
            restarted.GetRequiredService<RawCaptureIngress>().InvalidateEvidence();
            var lifecycle = RawIngressLifecycleLock.ForRoot(root);
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var warning = await health.CheckHealthAsync(new(), deadline.Token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, warning.Status);
                Assert.IsFalse(warning.Data.ContainsKey("CatalogDraftRevisionId"));
                Assert.IsFalse(warning.Data.ContainsKey("CatalogHistoryRevisionNumber"));
                var expected = useHistory ? "hvo-sky-install catalog select" : "edit the pending draft";
                await AssertAnonymousCatalogGuidanceAsync(health, expected, deadline.Token, fileDraft, active).ConfigureAwait(false);
            }
            finally { lifecycle.Release(); }

            // The same installed pin is usable once the revision carries the selected rig's equipment.
            var compatible = active.Profile with { ProcessingSteps = fileDraft.Profile.ProcessingSteps };
            var staged = await runtime.StageFromBasisAsync(compatible, active.RevisionId, "matching-equipment",
                schedule.Version, "owner", null, token).ConfigureAwait(false);
            var target = staged.PendingRevision!;
            if (useHistory)
                staged = await runtime.StageFromBasisAsync(active.Profile, active.RevisionId, "clear-compatible",
                    staged.Version, "owner", null, token).ConfigureAwait(false);
            var recovery = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            StringAssert.Contains(recovery.Description!, "Review apply", StringComparison.Ordinal);
            if (useHistory)
                Assert.AreEqual(target.RevisionNumber, recovery.Data["CatalogHistoryRevisionNumber"]);
            else
                Assert.AreEqual(target.RevisionId, recovery.Data["CatalogDraftRevisionId"]);
            var applied = await runtime.ActivateAsync(target.RevisionId, "apply-compatible", staged.Version,
                "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(horizon.ComputeIdentitySha256(), applied.ActiveRevision.Profile.Rig.HorizonObstruction!.ComputeIdentitySha256());
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("removed")]
    [DataRow("disabled")]
    [DataRow("inline")]
    public async Task RegisteredStackCatalogHealthAcceptsScheduleWithoutInstalledCatalogPin(string variant)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-schedule-no-pin");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            string originalRevision;
            using (var provider = CreateRegisteredStackHealthProvider(root))
            {
                var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(provider, initial, token).ConfigureAwait(false);
                var store = provider.GetRequiredService<SqliteCaptureScheduleStore>();
                var schedule = await store.GetSnapshotAsync(token).ConfigureAwait(false);
                var basis = schedule.ActiveRevision;
                originalRevision = basis.RevisionId;
                var solver = basis.Profile.ProcessingSteps.Single(step => step.Id == "StackAstrometry");
                var alternative = solver with { Enabled = false };
                if (variant == "inline")
                {
                    var catalog = await ReadSolverPin(solver)!.ResolveAsync(CreateReferenceCatalog("1"), token).ConfigureAwait(false);
                    alternative = solver with
                    {
                        Options = JsonSerializer.SerializeToElement(new ExposureAstrometryCaptureOptions
                        {
                            Catalog = catalog,
                            CaptureStride = 1
                        })
                    };
                }
                var edited = basis.Profile with
                {
                    ProcessingSteps = variant == "removed"
                        ? basis.Profile.ProcessingSteps.Where(step => step != solver).ToArray()
                        : basis.Profile.ProcessingSteps.Select(step => step == solver ? alternative : step).ToArray()
                };
                var staged = await runtime.StageFromBasisAsync(edited, basis.RevisionId, "without-pin", schedule.Version,
                    "owner", null, token).ConfigureAwait(false);
                var applied = await runtime.ActivateAsync(staged.PendingRevision!.RevisionId,
                    "apply-without-pin", staged.Version, "owner", null, token).ConfigureAwait(false);
                var active = applied.ActiveRevision;
                var selected = await graphs.SelectLiveRevisionAsync(runtime.Snapshot!.Configuration, false, token).ConfigureAwait(false);
                var liveSolver = selected.Pipeline.Steps.SingleOrDefault(step => step.Type == ExposureAstrometryCaptureProcessingStep.CenteredAlias);
                if (variant == "removed")
                    Assert.IsNull(liveSolver);
                else if (variant == "disabled")
                    Assert.IsTrue(liveSolver is { Enabled: false });
                else
                {
                    Assert.IsNotNull(liveSolver);
                    Assert.IsNull(ReadSolverPin(liveSolver));
                }
                var early = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);

                var version = applied.Version;
                for (var gain = 151; gain <= 170; gain++)
                {
                    var edit = await runtime.StageFromBasisAsync(WithCatalogTestGain(active.Profile, gain), active.RevisionId,
                        $"gain-{gain}", version, "owner", null, token).ConfigureAwait(false);
                    version = edit.Version;
                }
                await runtime.StageFromBasisAsync(active.Profile, active.RevisionId, "clear-gain-edits",
                    version, "owner", null, token).ConfigureAwait(false);
                var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
                Assert.IsNull(state.PendingRevision);
                Assert.HasCount(20, state.History);
                Assert.IsFalse(state.History.Any(revision => revision.RevisionId == basis.RevisionId));
                var late = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Healthy, early.Status, early.Description);
                Assert.AreEqual(HealthStatus.Healthy, late.Status, late.Description);

                // A named graph still carries its own pin even though the active schedule does not.
                await ActivateNamedAsync(graphs, runtime.Snapshot!.Configuration,
                    graphs.ExpandConfiguredProfile(initial).Pipeline, token).ConfigureAwait(false);
            }
            var replacement = await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (healthAfterSwitch, runtimeAfterSwitch, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var graphWarning = await healthAfterSwitch.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, graphWarning.Status);
            Assert.IsTrue(graphWarning.Data.ContainsKey("CatalogGraphRevisionId"));
            Assert.IsFalse(graphWarning.Description!.Contains("active capture schedule pins", StringComparison.Ordinal));
            Assert.IsFalse(graphWarning.Description.Contains("After the schedule", StringComparison.Ordinal));

            var current = await restarted.GetRequiredService<SqliteCaptureScheduleStore>().GetSnapshotAsync(token).ConfigureAwait(false);
            await runtimeAfterSwitch.RollbackAsync(originalRevision, "restore-stale-pin", current.Version, "owner", null, token).ConfigureAwait(false);
            var stale = await healthAfterSwitch.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, stale.Status);
            StringAssert.Contains(stale.Description!, "active capture schedule pins a different star catalog", StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RegisteredStackCatalogRecoveryUsesRollbackForOlderPendingDraft()
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-older-pending");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var state = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var fileDraft = state.PendingRevision!;
            var matching = await runtime.StageFromBasisAsync(WithCatalogTestGain(fileDraft.Profile, 141),
                fileDraft.RevisionId, "save-matching", state.Version, "owner", null, token).ConfigureAwait(false);
            var earlier = matching.PendingRevision!;
            var stale = await runtime.StageFromBasisAsync(WithCatalogTestGain(state.ActiveRevision.Profile, 151),
                state.ActiveRevision.RevisionId, "save-stale", matching.Version, "owner", null, token).ConfigureAwait(false);
            var current = await runtime.ActivateAsync(stale.PendingRevision!.RevisionId, "apply-stale", stale.Version,
                "owner", null, token).ConfigureAwait(false);
            var saved = await runtime.StageFromBasisAsync(earlier.Profile, current.ActiveRevision.RevisionId,
                "reuse-matching", current.Version, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(earlier.RevisionId, saved.PendingRevision!.RevisionId);
            Assert.IsTrue(earlier.RevisionNumber < current.ActiveRevision.RevisionNumber);
            var warning = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, warning.Status);
            Assert.AreEqual(earlier.RevisionId, warning.Data["CatalogDraftRevisionId"]);
            await AssertAnonymousCatalogGuidanceAsync(health, "choose Review rollback for the pending draft", token,
                earlier, current.ActiveRevision).ConfigureAwait(false);
            await runtime.RollbackAsync(earlier.RevisionId, "rollback-pending", saved.Version, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static LocalCaptureProfileDefinition WithCatalogTestGain(LocalCaptureProfileDefinition profile, double gain) =>
        profile with { Schedule = profile.Schedule with { SetpointProfiles = [profile.Schedule.SetpointProfiles.Single() with { Gain = gain }] } };

    private static async Task SelectManualHorizonAsync(IServiceProvider provider, CameraModuleConfig configuration, CancellationToken token)
    {
        var store = provider.GetRequiredService<SqliteCaptureScheduleStore>();
        var named = provider.GetRequiredService<SqliteNamedRigProfileStore>();
        var schedule = await store.GetSnapshotAsync(token).ConfigureAwait(false);
        var imported = await named.ImportActiveAsync(schedule.ActiveRevision, token).ConfigureAwait(false);
        var site = configuration.ResolveObservatory();
        var revision = imported.Revisions.Max(rig => rig.RevisionNumber) + 1;
        var horizon = new HorizonObstructionProfile(HorizonObstructionProfile.CurrentSchemaVersion, "manual-horizon", revision, "site",
            HorizonObstructionProfile.ComputeSiteIdentitySha256(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters,
                configuration.DeploymentLocation?.ToProvenance()),
            HorizonObstructionProfile.ComputeGeometryIdentitySha256(schedule.ActiveRevision.Profile.Rig), HorizonObstructionSource.Manual,
            90, [new(0, 0), new(90, 0), new(180, 0), new(270, 0)]);
        var candidate = await named.RetainHorizonObstructionAsync(imported.Selection.ActiveRevisionId!,
            imported.Selection.Version, horizon, token).ConfigureAwait(false);
        var selection = (await named.GetAsync(token).ConfigureAwait(false)).Selection;
        var preview = await named.PreviewAsync(candidate.RevisionId, token).ConfigureAwait(false);
        Assert.IsTrue(preview.Valid, preview.Failure);
        await named.StageAsync(candidate.RevisionId, selection.Version, "stage-manual-horizon", "owner", true,
            preview.ScheduleRevisionId, preview.ScheduleProfileSha256, token).ConfigureAwait(false);
        var initialized = await named.ReconcileAtStartupAsync(configuration,
            provider.GetRequiredService<ICameraModuleFactory>(), token, deferModuleInitialization: true).ConfigureAwait(false);
        await named.CommitInitializedAsync(candidate.RevisionId, initialized!.Profile.ApplyTo(configuration), token).ConfigureAwait(false);
    }
}
