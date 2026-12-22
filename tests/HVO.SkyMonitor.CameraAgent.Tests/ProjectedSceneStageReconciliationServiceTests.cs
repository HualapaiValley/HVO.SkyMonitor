using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Modules.VirtualSky")]
public sealed class ProjectedSceneStageReconciliationServiceTests
{
    [TestMethod]
    public async Task ReconcileOnceAsync_DrainsOneBoundedBatchAndRecomputesOwnersEachPass()
    {
        var ingress = new StubIngress();
        var owners = new RecordingOwnerProvider();
        var reconciler = new RecordingReconciler([
            new ProjectedSceneStageReconciliationResult(2, 2, 3),
            new ProjectedSceneStageReconciliationResult(2, 2, 1),
            new ProjectedSceneStageReconciliationResult(1, 1, 0)
        ]);
        var state = new RawIngressState(TimeProvider.System);
        state.Set(RawIngressAvailability.Accepting, "accepting");
        using var telemetry = new RawIngressTelemetry(state);
        var service = new ProjectedSceneStageReconciliationService(
            ingress, owners, reconciler, state, telemetry, TimeProvider.System,
            new ProjectedSceneStageLifecycleCoordinator(),
            NullLogger<ProjectedSceneStageReconciliationService>.Instance);

        var first = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        var second = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        var third = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(3, owners.CallCount);
        Assert.AreEqual(2, first.Inspected);
        Assert.AreEqual(2, second.Inspected);
        Assert.AreEqual(1, third.Inspected);
        Assert.AreEqual(0, third.BacklogCount);
        Assert.AreEqual(RawIngressAvailability.Accepting, state.Snapshot.Availability);
    }

    [TestMethod]
    public async Task ReconcileOnceAsync_DurablyPausedAdmission_DeletesNoStageUntilCaptureResumes()
    {
        using var hold = new Capture.MaintenanceHoldRoot();
        using var admission = await hold.AdmissionAsync(paused: true).ConfigureAwait(false);
        var owners = new RecordingOwnerProvider();
        var reconciler = new RecordingReconciler([new ProjectedSceneStageReconciliationResult(1, 1, 0)]);
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), owners, reconciler, state, telemetry, TimeProvider.System,
            new ProjectedSceneStageLifecycleCoordinator(),
            NullLogger<ProjectedSceneStageReconciliationService>.Instance, admission);

        var held = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(new ProjectedSceneStageReconciliationResult(0, 0, 0), held);
        Assert.AreEqual(0, owners.CallCount);
        await admission.ResumeAsync("stage-resume", null, "test", null, CancellationToken.None).ConfigureAwait(false);
        var resumed = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1, resumed.Deleted);
        Assert.AreEqual(1, owners.CallCount);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Resume wakes held reconciliation without advancing the clock")]
    [DataRow(true, DisplayName = "A hold timeout leaves reconciliation running until resume")]
    public async Task ExecuteAsync_ResumesHeldReconciliation(bool timeOut)
    {
        using var hold = new Capture.MaintenanceHoldRoot();
        using var admission = await hold.AdmissionAsync(paused: true).ConfigureAwait(false);
        var clock = new ExposureTestTimeProvider(DateTimeOffset.UnixEpoch);
        var state = new RawIngressState(clock);
        using var telemetry = new RawIngressTelemetry(state);
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        var reconciler = new BarrierReconciler();
        using var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), new RecordingOwnerProvider(), reconciler, state, telemetry, clock, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance, admission);
        var timeout = TimeSpan.FromSeconds(10);

        await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await clock.TimerCreated.Task.WaitAsync(timeout).ConfigureAwait(false);
            Assert.AreEqual(1, clock.ActiveTimers);
            Assert.IsFalse(reconciler.Entered.Task.IsCompleted);
            if (timeOut)
            {
                clock.Advance(TimeSpan.FromMinutes(5));
            }

            await admission.ResumeAsync("stage-worker-resume", null, "test", null, CancellationToken.None).ConfigureAwait(false);

            var completed = await Task.WhenAny(reconciler.Entered.Task, service.ExecuteTask!).WaitAsync(timeout).ConfigureAwait(false);
            Assert.AreSame(reconciler.Entered.Task, completed);
            reconciler.Release.SetResult();
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(timeout);
            await service.StopAsync(stopTimeout.Token).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task ReconcileOnceAsync_PauseIsNotAcknowledgedUntilAnAdmittedPassFinishesDeleting()
    {
        // A pass that entered while capture was running is inside its deletions when the installer pauses. The pause
        // must not be acknowledged until the pass has finished, and no pass may delete after it is.
        using var hold = new Capture.MaintenanceHoldRoot();
        using var admission = await hold.AdmissionAsync(paused: false).ConfigureAwait(false);
        var reconciler = new BarrierReconciler();
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), new RecordingOwnerProvider(), reconciler, state, telemetry, TimeProvider.System,
            new ProjectedSceneStageLifecycleCoordinator(),
            NullLogger<ProjectedSceneStageReconciliationService>.Instance, admission);
        var pass = service.ReconcileOnceAsync(CancellationToken.None).AsTask();
        await reconciler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        var pause = admission.PauseAsync("stage-barrier", null, "installer-lifecycle:test", null, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        Assert.IsFalse(pause.IsCompleted, "The pause was acknowledged while an admitted stage pass was still deleting.");

        reconciler.Release.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, (await pause.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)).State);
        reconciler.Reset();
        var afterPause = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(new ProjectedSceneStageReconciliationResult(0, 0, 0), afterPause);
        Assert.IsFalse(reconciler.Entered.Task.IsCompleted);
    }

    [TestMethod]
    public async Task ReconcileOnceAsync_PendingPauseFinishesStageSyncAndResumesItsCursor()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("The directory-sync fault hook uses Linux handles.");
        using var hold = new Capture.MaintenanceHoldRoot();
        using var admission = await hold.AdmissionAsync(paused: false).ConfigureAwait(false);
        var stageRoot = Path.Combine(hold.Path, "staging", "projected-scenes");
        Directory.CreateDirectory(stageRoot);
        foreach (var index in Enumerable.Range(0, 3))
            await File.WriteAllTextAsync(Path.Combine(stageRoot, $".{index}.tmp"), "temporary").ConfigureAwait(false);
        using var store = new ProjectedSceneStagingStore(Microsoft.Extensions.Options.Options.Create(
            new HVO.SkyMonitor.CameraAgent.Common.Options.CameraAgentHostOptions { RawIngressRoot = hold.Path }));
        Task<CaptureControlCommandResult>? pause = null;
        var syncs = 0;
        store.BeforeDirectorySyncForTest = _ =>
        {
            syncs++;
            if (syncs != 1) return;
            pause = admission.PauseAsync("stage-interrupt", null, "test", null, CancellationToken.None);
            Assert.IsFalse(pause.IsCompleted, "Acknowledgement cannot precede the active deletion's directory sync.");
        };
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        using var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), new RecordingOwnerProvider(), store, state, telemetry, TimeProvider.System, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance, admission);
        var interrupted = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1, interrupted.Deleted);
        Assert.AreEqual(2, interrupted.BacklogCount);
        Assert.IsNotNull(pause);
        await pause.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.AreEqual(2, Directory.EnumerateFiles(stageRoot).Count());
        Assert.AreEqual(0, (await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false)).Deleted);
        await admission.ResumeAsync("stage-interrupt-resume", null, "test", null, CancellationToken.None).ConfigureAwait(false);
        var resumed = await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(2, resumed.Deleted);
        Assert.AreEqual(0, resumed.BacklogCount);
        Assert.AreEqual(0, (await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false)).Deleted);
        Assert.AreEqual(3, syncs, "Each stage must be deleted and synced once.");
        Assert.IsFalse(Directory.EnumerateFiles(stageRoot).Any());
    }

    /// <summary>
    /// #2581: a pass that outlives the shutdown deadline still holds the store gate and the lifecycle lease when the
    /// container disposes both. A disposal fault here stops the host through BackgroundServiceExceptionBehavior.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task ExecuteAsync_DisposalDuringAPassEndsWithoutAFault()
    {
        using var hold = new Capture.MaintenanceHoldRoot();
        var stageRoot = Path.Combine(hold.Path, "staging", "projected-scenes");
        Directory.CreateDirectory(stageRoot);
        await File.WriteAllTextAsync(Path.Combine(stageRoot, ".1.tmp"), "temporary").ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(10);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        var store = new ProjectedSceneStagingStore(Microsoft.Extensions.Options.Options.Create(
            new HVO.SkyMonitor.CameraAgent.Common.Options.CameraAgentHostOptions { RawIngressRoot = hold.Path }), lifecycle);
        store.BeforeUnlinkForTest = _ =>
        {
            entered.Set();
            Assert.IsTrue(release.Wait(timeout));
        };
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        using var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), new RecordingOwnerProvider(), store, state, telemetry, TimeProvider.System, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance);
        await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
        var execution = service.ExecuteTask!;
        try
        {
            Assert.IsTrue(entered.Wait(timeout));
            using var deadline = new CancellationTokenSource();
            await deadline.CancelAsync().ConfigureAwait(false);
            await service.StopAsync(deadline.Token).ConfigureAwait(false);
            Assert.IsFalse(execution.IsCompleted);
            store.Dispose();
            lifecycle.Dispose();
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAny(execution, Task.Delay(timeout)).ConfigureAwait(false);
        Assert.IsTrue(execution.IsCompleted);
        Assert.IsNull(execution.Exception, execution.Exception?.ToString());
        Assert.IsFalse(File.Exists(Path.Combine(stageRoot, ".1.tmp")));
    }

    [TestMethod]
    public async Task ReconcileLease_BlocksConcurrentStageRegistrationDuringDeletion()
    {
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        var owners = new MutableOwnerProvider();
        var reconciler = new BarrierReconciler();
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), owners, reconciler, state, telemetry, TimeProvider.System, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance);
        var reconcile = service.ReconcileOnceAsync(CancellationToken.None).AsTask();
        await reconciler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var stageKey = new string('A', 64);

        var register = lifecycle.RegisterPendingAsync(stageKey, CancellationToken.None).AsTask();
        Assert.IsFalse(register.IsCompleted);
        reconciler.Release.SetResult();
        await reconcile.ConfigureAwait(false);
        await register.ConfigureAwait(false);
        owners.Keys.Add(stageKey);
        await lifecycle.ResolvePendingAsync(stageKey).ConfigureAwait(false);

        reconciler.Reset();
        await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.Contains(reconciler.LastProtectedKeys.ToArray(), stageKey);
        Assert.IsTrue(lifecycle.GateHoldDuration > TimeSpan.Zero);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReconcileOnceAsync_BlockedSnapshotKeepsInterleavedCommitAndHonorsPause(bool pauseDuringRead)
    {
        using var hold = new Capture.MaintenanceHoldRoot();
        using var admission = await hold.AdmissionAsync(paused: false).ConfigureAwait(false);
        var stageRoot = Path.Combine(hold.Path, "staging", "projected-scenes");
        Directory.CreateDirectory(stageRoot);
        var orphan = Path.Combine(stageRoot, $"{new string('A', 64)}.json");
        await File.WriteAllTextAsync(orphan, "debris").ConfigureAwait(false);

        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        using var store = new ProjectedSceneStagingStore(Microsoft.Extensions.Options.Options.Create(
            new HVO.SkyMonitor.CameraAgent.Common.Options.CameraAgentHostOptions { RawIngressRoot = hold.Path }), lifecycle);
        var state = new RawIngressState(TimeProvider.System);
        using var ingress = RawIngress.RawCaptureIngressTests.CreateIngress(hold.Path, state);
        await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var owners = new BlockedOwnerProvider(ingress);
        using var telemetry = new RawIngressTelemetry(state);
        using var service = new ProjectedSceneStageReconciliationService(
            ingress, owners, store, state, telemetry, TimeProvider.System, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance, admission);
        var token = CancellationToken.None;
        var timeout = TimeSpan.FromSeconds(5);
        var key = new string('B', 64);
        var scene = await ProjectedSceneStagingStoreTests.CreateSceneAsync(DateTimeOffset.UnixEpoch, 10).ConfigureAwait(false);

        var pass = service.ReconcileOnceAsync(token).AsTask();
        try
        {
            await owners.Entered.Task.WaitAsync(timeout).ConfigureAwait(false);
            // StageAsync registers before writing. Publish durable ownership after the provider captured its view.
            await store.StageAsync(key, new string('C', 64), scene, token).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            await RawIngress.RawCaptureIngressTests.CommitSceneCaptureAsync(hold.Path, key, ingress: ingress).WaitAsync(timeout).ConfigureAwait(false);
            await lifecycle.ResolvePendingAsync(key).AsTask().WaitAsync(timeout).ConfigureAwait(false);

            if (pauseDuringRead)
            {
                var pause = admission.PauseAsync("stage-read-pause", null, "test", null, token);
                await owners.Interrupted.Task.WaitAsync(timeout).ConfigureAwait(false);
                owners.Release.TrySetResult();
                await pause.WaitAsync(timeout).ConfigureAwait(false);
            }
        }
        finally
        {
            owners.Release.TrySetResult();
            await pass.WaitAsync(timeout).ConfigureAwait(false);
        }

        Assert.IsTrue(File.Exists(Path.Combine(stageRoot, key + ".json")));
        Assert.AreEqual(pauseDuringRead, File.Exists(orphan));
    }

    [TestMethod]
    public async Task PendingStage_SameKeyRemainsProtectedUntilBothRegistrationsResolve()
    {
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        var key = new string('F', 64);
        await lifecycle.RegisterPendingAsync(key, CancellationToken.None).ConfigureAwait(false);
        await lifecycle.RegisterPendingAsync(key, CancellationToken.None).ConfigureAwait(false);
        await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
        using (var first = await lifecycle.AcquireReconciliationLeaseAsync(
            _ => ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>()), CancellationToken.None).ConfigureAwait(false))
            Assert.Contains(key, first!.ProtectedStageKeys);
        await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
        using var second = await lifecycle.AcquireReconciliationLeaseAsync(
            _ => ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>()), CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(second!.ProtectedStageKeys);
    }

    [TestMethod]
    public async Task StartupBacklogReason_FirstBackgroundDrainReturnsAccepting()
    {
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
        var state = new RawIngressState(TimeProvider.System);
        state.Set(RawIngressAvailability.Accepting, "accepting");
        state.SetProjectedSceneBacklog(2);
        using var telemetry = new RawIngressTelemetry(state);
        var service = new ProjectedSceneStageReconciliationService(
            new StubIngress(), new RecordingOwnerProvider(),
            new RecordingReconciler([new ProjectedSceneStageReconciliationResult(1, 1, 0)]),
            state, telemetry, TimeProvider.System, lifecycle,
            NullLogger<ProjectedSceneStageReconciliationService>.Instance);

        await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(RawIngressAvailability.Accepting, state.Snapshot.Availability);
        Assert.AreEqual("accepting", state.Snapshot.Reason);
    }

    private sealed class StubIngress : IRawCaptureIngress
    {
        public ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<RawCaptureReceipt?> AcceptAsync(
            CameraModuleConfig configuration,
            CaptureLoopSubmission submission,
            CancellationToken cancellationToken) => ValueTask.FromResult<RawCaptureReceipt?>(null);
    }

    private sealed class RecordingOwnerProvider : IProjectedSceneStageOwnerProvider
    {
        public int CallCount { get; private set; }

        public ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        }
    }

    private sealed class RecordingReconciler(IEnumerable<ProjectedSceneStageReconciliationResult> results) :
        IProjectedSceneStagingReconciler
    {
        private readonly Queue<ProjectedSceneStageReconciliationResult> _results = new(results);

        public ValueTask<ProjectedSceneStageReconciliationResult> ReconcileAsync(
            IReadOnlySet<string> ownedStageKeys,
            CancellationToken cancellationToken,
            CancellationToken interruptionToken = default) => ValueTask.FromResult(_results.Dequeue());
    }

    internal sealed class BlockedOwnerProvider(IProjectedSceneStageOwnerProvider inner) : IProjectedSceneStageOwnerProvider
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
        {
            var snapshot = await inner.GetOwnedStageKeysAsync(cancellationToken).ConfigureAwait(false);
            using var interruption = cancellationToken.Register(() => Interrupted.TrySetResult());
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return snapshot;
        }

        internal TaskCompletionSource Interrupted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class MutableOwnerProvider : IProjectedSceneStageOwnerProvider
    {
        internal HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        public ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>(Keys, StringComparer.Ordinal));
    }

    private sealed class BarrierReconciler : IProjectedSceneStagingReconciler
    {
        internal TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IReadOnlySet<string> LastProtectedKeys { get; private set; } = new HashSet<string>();

        public async ValueTask<ProjectedSceneStageReconciliationResult> ReconcileAsync(
            IReadOnlySet<string> ownedStageKeys,
            CancellationToken cancellationToken,
            CancellationToken interruptionToken = default)
        {
            LastProtectedKeys = new HashSet<string>(ownedStageKeys, StringComparer.Ordinal);
            Entered.SetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new(1, 0, 0);
        }

        internal void Reset()
        {
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release.SetResult();
        }
    }
}
