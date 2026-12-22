using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    private static readonly CenteredExposureProfile RegisteredProfile = new("primary", CenteredExposureProfile.CurrentExecutionVersion)
    {
        StackPreset = CenteredExposureProfile.RegisteredStack
    };

    [TestMethod]
    [DataRow("rollingcombination", true)]
    [DataRow("cOmBiNeDpReViEw", true)]
    [DataRow("cALibration", false)]
    [DataRow("storage", false)]
    public async Task RegisteredStackUsesCaseInsensitivePipelineAliases(string alias, bool rejected)
    {
        var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
        var existing = legacy.Pipeline.Steps.First(step => string.Equals(step.Type, alias, StringComparison.OrdinalIgnoreCase)) with { Type = alias };
        var configured = legacy with
        {
            CenteredExposure = RegisteredProfile,
            Pipeline = legacy.Pipeline with { Steps = [existing] }
        };
        var catalog = CreateReferenceCatalog();
        if (rejected)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await CenteredStackPreset.BindAsync(configured, catalog, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            return;
        }

        var bound = await CenteredStackPreset.BindAsync(configured, catalog, CancellationToken.None).ConfigureAwait(false);
        Assert.AreSame(existing, bound.Pipeline.Steps.Single(step => string.Equals(step.Type, alias, StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void RegisteredStackDispatchAllowanceIsBoundedAndLeavesOrdinaryWindowsAlone()
    {
        var cadence = TimeSpan.FromSeconds(25);
        Assert.AreEqual(TimeSpan.FromMilliseconds(50), CenteredWindowRuntimeSchedule.SlotTolerance(cadence));
        Assert.AreEqual(TimeSpan.FromSeconds(1), CenteredWindowRuntimeSchedule.SlotTolerance(cadence, true));
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), CenteredWindowRuntimeSchedule.SlotTolerance(TimeSpan.FromMilliseconds(500), true));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RegisteredStackSwitchRetainsLegacyHistoryAndIsIdempotent(bool referencePreset)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-switch");
        try
        {
            var token = CancellationToken.None;
            var catalog = CreateReferenceCatalog();
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            Assert.AreEqual("installer-virtualsky-v4", legacy.Rig.ProfileVersion);
            Assert.IsTrue(legacy.Pipeline.Steps.Any(step => step.Type == "RollingCombination"));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await CenteredStackPreset.BindAsync(legacy with { CenteredExposure = RegisteredProfile }, catalog, token).ConfigureAwait(false)).ConfigureAwait(false);
            var centered = await CenteredStackPreset.BindAsync(legacy with
            {
                CenteredExposure = RegisteredProfile,
                Pipeline = legacy.Pipeline with { Steps = [.. legacy.Pipeline.Steps.Where(step => step.Type == "ProjectedScene")] }
            }, catalog, token).ConfigureAwait(false);
            using var provider = CreateProvider(root, configureServices: services => services.AddSingleton(catalog));
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var schedules = provider.GetRequiredService<SqliteCaptureScheduleStore>();
            var before = await schedules.InitializeAsync(legacy, token).ConfigureAwait(false);
            if (referencePreset)
            {
                var profile = before.ActiveRevision.Profile;
                var setpoint = profile.Schedule.SetpointProfiles.Single() with { Gain = 140 };
                var edit = profile with { Schedule = profile.Schedule with { SetpointProfiles = [setpoint] } };
                var pending = await schedules.StageAsync(edit, "change-gain", before.Version, "owner", null, token).ConfigureAwait(false);
                await Assert.ThrowsExactlyAsync<CaptureScheduleStoreConflictException>(() => schedules.InitializeAsync(centered, token)).ConfigureAwait(false);
                Assert.AreEqual(pending.PendingRevision!.RevisionId, (await schedules.GetSnapshotAsync(token).ConfigureAwait(false)).PendingRevision!.RevisionId);
                before = await schedules.ActivateAsync(pending.PendingRevision.RevisionId, "activate-gain", pending.Version, "owner", null, token).ConfigureAwait(false);
            }
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await operations.EnsureConfiguredBasicAsync(legacy, token).ConfigureAwait(false);
            var previous = registry.ActiveRevisionId;
            if (referencePreset)
            {
                var (preset, _) = await operations.CreateReferenceAstrometryRevisionAsync(previous, "preset", 3.25,
                    "create", "owner", null, token).ConfigureAwait(false);
                await operations.ValidateRevisionAsync(preset.RevisionId, "validate", "owner", null, token).ConfigureAwait(false);
                await operations.ActivateRevisionAsync(preset.RevisionId, registry.StateVersion, "activate", "owner", null, token).ConfigureAwait(false);
                previous = preset.RevisionId;
            }

            var switched = await schedules.InitializeAsync(centered, token).ConfigureAwait(false);
            Assert.IsNull(switched.PendingRevision);
            Assert.AreEqual(before.ActiveRevision.ScheduleSha256, switched.ActiveRevision.ScheduleSha256);
            Assert.AreEqual(referencePreset ? 140d : 150d, switched.ActiveRevision.Definition.SetpointProfiles.Single().Gain);
            Assert.AreEqual(RegisteredProfile, switched.ActiveRevision.Profile.CenteredExposure);
            Assert.AreEqual(before.ActiveRevision.ProfileSha256, (await schedules.GetRevisionAsync(before.ActiveRevision.RevisionId, token).ConfigureAwait(false)).ProfileSha256);
            var effective = switched.ActiveRevision.Profile.ApplyTo(centered);
            var status = await operations.ReadRegisteredStackGraphStatusAsync(effective,
                CenteredStackPreset.ReadCatalogPin(effective.Pipeline.Steps), token).ConfigureAwait(false);
            Assert.IsNull(status.IncompatibleRevisionId);
            var selected = await operations.SelectLiveRevisionAsync(effective, false, token).ConfigureAwait(false);
            ExposureMeasurementGraphPlan.EnsureMatchesProfile(selected.Pipeline, RegisteredProfile);
            Assert.AreEqual(5d, selected.CenteredPredictionOptions!.MaximumMagnitude);
            Assert.AreEqual(2500, selected.CenteredPredictionOptions.MaximumResults);
            Assert.IsTrue(selected.Pipeline.Steps.Any(step => step.Id == "StackAstrometry"));
            Assert.IsFalse(selected.Pipeline.Steps.Any(step => step.Type == "RollingCombination"));
            var after = await operations.EnsureConfiguredBasicAsync(centered, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.ConfiguredBasic, after.Mode);
            Assert.AreEqual(selected.State.RevisionId, after.ActiveRevisionId);
            Assert.IsTrue(after.Revisions.Any(entry => entry.RevisionId == previous));
            Assert.AreEqual(switched.Version, (await schedules.InitializeAsync(centered, token).ConfigureAwait(false)).Version);
            Assert.AreEqual(after.StateVersion, (await operations.EnsureConfiguredBasicAsync(centered, token).ConfigureAwait(false)).StateVersion);

            var restored = await schedules.InitializeAsync(legacy, token).ConfigureAwait(false);
            Assert.AreEqual(before.ActiveRevision.ProfileSha256, restored.ActiveRevision.ProfileSha256);
            Assert.AreEqual(registry.ActiveRevisionId, (await operations.SelectLiveRevisionAsync(legacy, false, token).ConfigureAwait(false)).State.RevisionId);
            Assert.AreEqual(restored.Version, (await schedules.InitializeAsync(legacy, token).ConfigureAwait(false)).Version);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RegisteredStackHealthReportsCustomGraphUntilConfiguredBasicIsSelected()
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-graph-health");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var centered = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            string customId;
            using (var original = CreateRegisteredStackHealthProvider(root))
            {
                var graphs = original.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var schedules = original.GetRequiredService<SqliteCaptureScheduleStore>();
                await schedules.InitializeAsync(legacy, token).ConfigureAwait(false);
                var basic = await graphs.EnsureConfiguredBasicAsync(legacy, token).ConfigureAwait(false);
                var custom = await graphs.CreateRevisionAsync("site-custom", "first", legacy.Pipeline,
                    "create-custom", "owner", null, token).ConfigureAwait(false);
                await graphs.ValidateRevisionAsync(custom.RevisionId, "validate-custom", "owner", null, token).ConfigureAwait(false);
                await graphs.ActivateRevisionAsync(custom.RevisionId, basic.StateVersion, "activate-custom", "owner", null, token).ConfigureAwait(false);
                customId = custom.RevisionId;
            }

            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphsAfterSwitch) = await StartRegisteredStackHealthAsync(restarted, centered, token).ConfigureAwait(false);
            var result = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, result.Status);
            Assert.AreEqual(customId, result.Data["IncompatibleGraphRevisionId"]);
            StringAssert.Contains(result.Description!, "configured-basic", StringComparison.Ordinal);
            var registry = await graphsAfterSwitch.GetRegistryAsync(token).ConfigureAwait(false);
            Assert.AreEqual(customId, registry.ActiveRevisionId, "The health read must preserve the named graph.");
            await Assert.ThrowsExactlyAsync<ProcessingGraphStoreConflictException>(() => graphsAfterSwitch
                .SelectLiveRevisionAsync(runtime.Snapshot!.Configuration, false, token).AsTask()).ConfigureAwait(false);

            await graphsAfterSwitch.RollbackRevisionAsync(registry.ConfiguredBasicRevisionId, registry.StateVersion,
                "restore-configured", "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
            var selected = await graphsAfterSwitch.SelectLiveRevisionAsync(runtime.Snapshot!.Configuration, false, token).ConfigureAwait(false);
            Assert.AreEqual(registry.ConfiguredBasicRevisionId, selected.State.RevisionId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RegisteredStackCatalogHealthClearsOnDraftActivationOrCatalogRollback(bool activateDraft)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-catalog-health");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            var replacement = await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false);
            var originalPin = CenteredStackPreset.ReadCatalogPin(initial.Pipeline.Steps);
            var replacementPin = CenteredStackPreset.ReadCatalogPin(replacement.Pipeline.Steps);
            Assert.IsNotNull(originalPin);
            Assert.IsNotNull(replacementPin);
            Assert.AreNotEqual(originalPin, replacementPin);
            string retainedRevision;
            using (var original = CreateRegisteredStackHealthProvider(root))
            {
                var (health, runtime, _) = await StartRegisteredStackHealthAsync(original, initial, token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
                retainedRevision = runtime.Snapshot!.Revision.RevisionId;
            }

            using (var restarted = CreateRegisteredStackHealthProvider(root))
            {
                var schedules = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
                var (health, runtime, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
                var durable = await schedules.GetSnapshotAsync(token).ConfigureAwait(false);
                var draft = durable.PendingRevision;
                Assert.IsNotNull(draft);
                Assert.AreEqual("file-draft", draft.Source);
                Assert.AreEqual(retainedRevision, durable.ActiveRevision.RevisionId);
                Assert.AreEqual(originalPin, CenteredStackPreset.ReadCatalogPin(runtime.Snapshot!.Configuration.Pipeline.Steps));
                Assert.AreEqual(replacementPin, CenteredStackPreset.ReadCatalogPin(draft.Profile.ApplyTo(replacement).Pipeline.Steps));
                var warning = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, warning.Status);
                Assert.AreEqual(draft.RevisionId, warning.Data["CatalogDraftRevisionId"]);
                StringAssert.Contains(warning.Description!, "review and apply", StringComparison.Ordinal);
                Assert.AreEqual(durable.Version, (await schedules.GetSnapshotAsync(token).ConfigureAwait(false)).Version);

                if (activateDraft)
                {
                    await runtime.ActivateAsync(draft.RevisionId, "apply-catalog", durable.Version, "owner", null, token).ConfigureAwait(false);
                    Assert.AreEqual(replacementPin, CenteredStackPreset.ReadCatalogPin(runtime.Snapshot!.Configuration.Pipeline.Steps));
                    Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
                }
                var retained = await schedules.GetRevisionAsync(retainedRevision, token).ConfigureAwait(false);
                Assert.AreEqual(originalPin, CenteredStackPreset.ReadCatalogPin(retained.Profile.ApplyTo(initial).Pipeline.Steps));
            }

            using var rolledBack = CreateRegisteredStackHealthProvider(root);
            var (rollbackHealth, rollbackRuntime, _) = await StartRegisteredStackHealthAsync(rolledBack, initial, token).ConfigureAwait(false);
            var rollback = await rollbackHealth.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(activateDraft ? HealthStatus.Degraded : HealthStatus.Healthy, rollback.Status);
            Assert.AreEqual(activateDraft ? replacementPin : originalPin,
                CenteredStackPreset.ReadCatalogPin(rollbackRuntime.Snapshot!.Configuration.Pipeline.Steps));
            if (activateDraft)
                Assert.AreEqual(rollbackRuntime.Snapshot.PendingRevisionId, rollback.Data["CatalogDraftRevisionId"]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ServiceProvider CreateRegisteredStackHealthProvider(string root) =>
        CreateProvider(root, configureServices: services =>
        {
            services.AddSingleton<ICelestialCatalog>(new QueryFixtureCatalog());
            services.AddCameraModule<VirtualSkyCameraModule>("VirtualSky");
        });

    private static ValueTask<CameraModuleConfig> BindRegisteredStackAsync(CameraModuleConfig legacy, string catalog, CancellationToken token) =>
        CenteredStackPreset.BindAsync(legacy with
        {
            CenteredExposure = RegisteredProfile,
            Pipeline = legacy.Pipeline with { Steps = [.. legacy.Pipeline.Steps.Where(step => step.Type == "ProjectedScene")] }
        }, CreateReferenceCatalog(catalog), token);

    private static async Task<(RegisteredStackHealthCheck Health, CaptureScheduleRuntimeCoordinator Runtime,
        ProcessingGraphOperationsCoordinator Graphs)> StartRegisteredStackHealthAsync(
        ServiceProvider provider, CameraModuleConfig file, CancellationToken token)
    {
        var configuration = provider.GetRequiredService<ICameraAgentConfigurationAccessor>();
        var schedules = provider.GetRequiredService<SqliteCaptureScheduleStore>();
        var durable = await schedules.InitializeAsync(file, token).ConfigureAwait(false);
        var effective = durable.ActiveRevision.Profile.ApplyTo(file);
        configuration.SetConfiguration(effective);
        var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
        await runtime.InitializeAsync(effective, token).ConfigureAwait(false);
        var graphs = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
        return (new(provider.GetRequiredService<RegisteredStackStatusReader>()), runtime, graphs);
    }

    [TestMethod]
    public async Task RegisteredStackBindsCharacterizedZwoAndRejectsUnqualifiedInputs()
    {
        var settings = await LoadAstrometryProfileAsync("cameraagent.zwo-asi178mc.sample.json").ConfigureAwait(false);
        var opaque = settings with { CenteredExposure = RegisteredProfile };
        var token = CancellationToken.None;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await CenteredStackPreset.BindAsync(opaque, CreateReferenceCatalog(), token).ConfigureAwait(false)).ConfigureAwait(false);
        var readout = settings.Rig.Readout! with
        {
            StoredCodeTransform = FrameStoredCodeTransform.LeftShiftedV1,
            LevelCodeSpace = FrameLevelCodeSpace.NativeSample,
            WhiteLevel = 16383
        };
        var configured = opaque with { Rig = settings.Rig with { Readout = readout } };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await CenteredStackPreset.BindAsync(configured, CreateReferenceCatalog(complete: false), token).ConfigureAwait(false)).ConfigureAwait(false);
        var bound = await CenteredStackPreset.BindAsync(configured, CreateReferenceCatalog(), token).ConfigureAwait(false);
        Assert.IsTrue(bound.Pipeline.Steps.Any(step => step.Type == "Storage" && step.Required));
        var graph = new ExposureMeasurementGraphPlan().Configure(bound.Pipeline);
        ExposureMeasurementGraphPlan.EnsureMatchesProfile(graph, RegisteredProfile);
        Assert.IsTrue(graph.Steps.Any(step => step.Id == "StackAstrometry"));
        Assert.IsTrue(graph.Steps.Any(step => step.Id == "ExposureCatalogPrediction"));

        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-zwo");
        try
        {
            using var provider = CreateProvider(root);
            var schedules = provider.GetRequiredService<SqliteCaptureScheduleStore>();
            var rigs = provider.GetRequiredService<SqliteNamedRigProfileStore>();
            var before = await schedules.InitializeAsync(settings, token).ConfigureAwait(false);
            var initial = await rigs.ImportActiveAsync(before.ActiveRevision, token).ConfigureAwait(false);
            var switched = await schedules.InitializeAsync(bound, token).ConfigureAwait(false);
            Assert.AreEqual(readout, switched.ActiveRevision.Profile.Rig.Readout);
            var current = await rigs.GetAsync(token).ConfigureAwait(false);
            Assert.AreEqual(readout, current.Revisions.Single(row => row.RevisionId == current.Selection.ActiveRevisionId).Rig.Readout);
            Assert.AreEqual(switched.Version, (await schedules.InitializeAsync(bound, token).ConfigureAwait(false)).Version);
            var restored = await schedules.InitializeAsync(settings, token).ConfigureAwait(false);
            Assert.AreEqual(before.ActiveRevision.ProfileSha256, restored.ActiveRevision.ProfileSha256);
            var history = await rigs.GetAsync(token).ConfigureAwait(false);
            Assert.AreEqual(settings.Rig.Readout, history.Revisions.Single(row => row.RevisionId == history.Selection.ActiveRevisionId).Rig.Readout);
            Assert.IsTrue(history.Revisions.Any(row => row.RevisionId == initial.Selection.ActiveRevisionId));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
