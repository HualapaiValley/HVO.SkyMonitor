using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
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
            var selected = await operations.SelectLiveRevisionAsync(switched.ActiveRevision.Profile.ApplyTo(centered), false, token).ConfigureAwait(false);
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
