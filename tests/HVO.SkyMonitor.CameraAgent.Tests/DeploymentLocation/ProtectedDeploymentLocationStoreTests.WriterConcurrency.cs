using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Focus;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Storage;

namespace HVO.SkyMonitor.CameraAgent.Tests.DeploymentLocation;

public sealed partial class ProtectedDeploymentLocationStoreTests
{
    [TestMethod]
    public async Task ManualEditDuringDeferredStartupInvalidatesTheScanAndStaysPending()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        var token = CancellationToken.None;
        DeploymentLocationSnapshot active;
        using (var original = CreateStore())
        {
            active = await original.InitializeAsync(seed, token).ConfigureAwait(false);
            _ = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
            var edit = await original.ApplyManualAsync(new ManualDeploymentLocationRequest(
                36, -113, 0, "America/Phoenix", active.Version, 0, "first", "synthetic-owner", null), token).ConfigureAwait(false);
            Assert.AreEqual(ManualDeploymentLocationStatus.Applied, edit.Status);
        }

        _timeProvider.UtcNow = Now.AddMinutes(1);
        using var starting = CreateStore();
        var startup = (IDeploymentLocationStore)starting;
        Assert.AreEqual(active, await starting.LoadCurrentAsync(seed, verification: false, static () => true, token).ConfigureAwait(false));
        Assert.IsTrue(starting.RequiresDeploymentLocationReconciliation);
        var staleConfig = await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(
            () => startup.ReconcileStartupAsync(seed, static () => false, token).AsTask()).ConfigureAwait(false);
        Assert.IsTrue(staleConfig.ConfigurationChanged);
        Assert.AreEqual(active, starting.Active);

        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        starting.BeforeRetainedManifestValidationForTest = () =>
        {
            entered.TrySetResult();
            Assert.IsTrue(release.Wait(timeout));
        };
        var scrub = Task.Run(() => startup.ReconcileStartupAsync(seed, static () => true, token).AsTask());
        try
        {
            await entered.Task.WaitAsync(timeout).ConfigureAwait(false);
            var edit = await starting.ApplyManualAsync(new ManualDeploymentLocationRequest(
                37, -113, 0, "America/Phoenix", active.Version, 1, "second", "synthetic-owner", null), token).ConfigureAwait(false);
            Assert.AreEqual(ManualDeploymentLocationStatus.Applied, edit.Status);
        }
        finally
        {
            release.Set();
            await ((Task)scrub).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        var staleAuthority = await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(() => scrub).ConfigureAwait(false);
        Assert.IsTrue(staleAuthority.ConfigurationChanged);
        starting.BeforeRetainedManifestValidationForTest = null;
        Assert.AreEqual(active, await startup.ReconcileStartupAsync(seed, static () => true, token).ConfigureAwait(false));
        Assert.IsTrue(starting.Manual.Override!.PendingRestart);
        Assert.AreEqual(2L, starting.Manual.ManualSequence);
        Assert.AreEqual(active, await starting.VerifyInstallationAsync(seed, token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task DisposeCancelsAndDrainsScrubHoldingLedgerBarrierBeforeReopeningRoot()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        var scrub = Task.Run(async () => await store.FullScrubCurrentAsync(seed, () =>
        {
            // Finish holds the ledger barrier until the caller publishes or unwinds.
            entered.SetResult();
            return release.Wait(timeout);
        }, CancellationToken.None).ConfigureAwait(false));
        await entered.Task.WaitAsync(timeout).ConfigureAwait(false);
        var queued = store.FullVerifyAsync(seed, CancellationToken.None).AsTask();
        var shutdown = Task.Run(store.Dispose);
        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(timeout)).ConfigureAwait(false);
            Assert.IsFalse(shutdown.IsCompleted, "The active scrub still owns the root.");
        }
        finally { release.Set(); }
        await Assert.ThrowsAsync<OperationCanceledException>(() => scrub.WaitAsync(timeout)).ConfigureAwait(false);
        await shutdown.WaitAsync(timeout).ConfigureAwait(false);
        store.Dispose();
        using var restarted = CreateStore();
        Assert.AreEqual(active, await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task DisposeDrainsScrubBetweenLedgerBarrierHoldsBeforeReopeningRoot()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _ = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        using var resume = new ManualResetEventSlim();
        var committingProofs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        store.BeforeRetainedProofCommitForTest = _ =>
        {
            // The advisory cache commits after the scan releases its ledger barrier and before the scrub reacquires the store gate.
            committingProofs.SetResult();
            Assert.IsTrue(resume.Wait(timeout), "The test must release the scrub after starting shutdown.");
        };
        var scrub = Task.Run(() => store.FullVerifyAsync(seed, CancellationToken.None).AsTask());
        Task? shutdown = null;
        try
        {
            await committingProofs.Task.WaitAsync(timeout).ConfigureAwait(false);
            var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = Task.Run(() =>
            {
                disposing.SetResult();
                store.Dispose();
            });
            await disposing.Task.WaitAsync(timeout).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => shutdown.WaitAsync(TimeSpan.FromMilliseconds(250)),
                "Shutdown must drain the active scrub even while it holds neither gate.").ConfigureAwait(false);
        }
        finally
        {
            resume.Set();
            await ((Task)scrub).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (shutdown is not null) await shutdown.WaitAsync(timeout).ConfigureAwait(false);
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => scrub.WaitAsync(timeout)).ConfigureAwait(false);
        using var restarted = CreateStore();
        Assert.AreEqual(active, await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task DisposeDrainsRegisteredWriterBeforeClosingLedgerAndPublishingCleanCheckpoint()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var (path, bytes) = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        byte[] updated = [.. bytes, (byte)' '];
        var timeout = TimeSpan.FromSeconds(10);
        var startShutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Start in a separate flow before the writer acquires its ambient registration lease.
        var shutdown = Task.Run(async () =>
        {
            await startShutdown.Task.ConfigureAwait(false);
            store.Dispose();
        });
        RetainedIntegrityLedger.RegistrationBlockedForTest = () => blocked.TrySetResult();
        try
        {
            using var writer = RetainedIntegrityLedger.BeginWrite(path, updated);
            startShutdown.SetResult();
            await blocked.Task.WaitAsync(timeout).ConfigureAwait(false);
            Assert.IsFalse(shutdown.IsCompleted);
            await File.WriteAllBytesAsync(path, updated).ConfigureAwait(false);
        }
        finally
        {
            RetainedIntegrityLedger.RegistrationBlockedForTest = null;
            startShutdown.TrySetResult();
            await shutdown.WaitAsync(timeout).ConfigureAwait(false);
        }
        var checkpoint = Path.Combine(_options.Value.RawIngressRoot,
            RetainedIntegrityLedger.LocationDirectoryName, RetainedIntegrityLedger.CheckpointName);
        using var document = System.Text.Json.JsonDocument.Parse(_protector.Unprotect(await File.ReadAllBytesAsync(checkpoint).ConfigureAwait(false)));
        Assert.IsTrue(document.RootElement.GetProperty("CleanShutdown").GetBoolean());
        using var restarted = CreateStore();
        Assert.AreEqual(active, await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task NestedManagedDeleteCompletesWhileAnotherFlowStartsAWrite()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var (retained, _) = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        var outer = Path.Combine(_options.Value.RawIngressRoot, "outer.json");
        await WithConcurrentManagedWriterAsync(async () =>
        {
            using var mutation = RetainedIntegrityLedger.BeginWrite(outer, "{}"u8.ToArray());
            await File.WriteAllTextAsync(outer, "{}").ConfigureAwait(false);
            RetainedFileMutations.Delete(retained);
        }).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(retained));
        Assert.AreEqual(active, await store.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(active, await store.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ManualFocusPruningWithOneRecordCompletesAlongsideATrackedWriter()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        using var focus = new ManualFocusSessionStore(_options.Value.RawIngressRoot, maximumRecords: 1);
        static ManualFocusSessionRecord Record(string id, DateTimeOffset now)
            => ManualFocusSessionRecord.Create(ManualFocusSessionSnapshot.Idle with
            {
                SessionId = id,
                State = ManualFocusSessionState.Stopped,
                OwnerId = "synthetic",
                StartedUtc = now.AddMinutes(-5),
                EndedUtc = now.AddMinutes(-1),
                EndReason = ManualFocusReasonCodes.StoppedByOperator,
                TotalSamples = 4,
                HistoryCapacity = 100,
                ModuleType = "VirtualSky"
            }, "synthetic", now);
        var first = await focus.SaveAsync(Record("first", Now), CancellationToken.None).ConfigureAwait(false);
        await WithConcurrentManagedWriterAsync(async () =>
            _ = await focus.SaveAsync(Record("second", Now.AddMinutes(1)), CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(Path.Combine(_options.Value.RawIngressRoot, ManualFocusSessionStore.DirectoryName, first.RecordId + ".json")));
        Assert.AreEqual(1, Directory.EnumerateFiles(Path.Combine(_options.Value.RawIngressRoot, ManualFocusSessionStore.DirectoryName), "*.json").Count());
        Assert.AreEqual(active, await store.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(active, await store.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass IDisposable instances into unawaited tasks", Justification = "The independent writer is drained in finally before the coordination event is disposed.")]
    private async Task WithConcurrentManagedWriterAsync(Func<Task> nestedWrite)
    {
        using var otherBlocked = new ManualResetEventSlim();
        var startOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Created before flow A opens a scope, so flow B inherits neither ambient lease.
        var writer = Task.Run(async () =>
        {
            await startOther.Task.ConfigureAwait(false);
            await RetainedFileMutations.WriteAllBytesAsync(Path.Combine(_options.Value.RawIngressRoot, "concurrent.json"), "{}"u8.ToArray()).ConfigureAwait(false);
        });
        RetainedIntegrityLedger.RegistrationBlockedForTest = otherBlocked.Set;
        RetainedIntegrityLedger.BeforeNestedMutationForTest = () =>
        {
            startOther.TrySetResult();
            Assert.IsTrue(otherBlocked.Wait(TimeSpan.FromSeconds(5)),
                "The competing writer must wait before owning the global gate, while the active flow can re-enter it.");
        };
        try { await nestedWrite().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        finally
        {
            RetainedIntegrityLedger.BeforeNestedMutationForTest = null;
            RetainedIntegrityLedger.RegistrationBlockedForTest = null;
            startOther.TrySetResult();
            await writer.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task OrdinaryLoadsStayQualifiedAndOnlyExplicitScrubsInspectRetainedHistory()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _ = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        store.BeforeRetainedManifestValidationForTest = () => Assert.Fail("An unchanged normal load must not scrub.");
        for (var i = 0; i < 3; i++)
            Assert.AreEqual(active, await store.LoadCurrentAsync(seed, verification: false, () => true, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(active, await store.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false));
        var observed = 0;
        store.BeforeRetainedManifestValidationForTest = () => observed++;
        Assert.AreEqual(active, await store.ScrubCurrentAsync(seed, () => true, CancellationToken.None).ConfigureAwait(false));
        Assert.IsGreaterThan(0, observed);
        _timeProvider.UtcNow = Now.AddMinutes(1);
        var changed = seed with { Coordinates = seed.Coordinates with { LatitudeDegrees = 36 } };
        Assert.AreEqual(1L, (await store.LoadCurrentAsync(changed, verification: false, () => true, CancellationToken.None).ConfigureAwait(false)).Version,
            "Ordinary loading defers a new immutable identity to background reconciliation.");
        Assert.IsTrue(store.RequiresDeploymentLocationReconciliation);
        Assert.AreEqual(2L, (await store.ScrubCurrentAsync(changed, () => true, CancellationToken.None).ConfigureAwait(false)).Version);
    }

    [TestMethod]
    public async Task CancellationAfterDurableLocationChangeDoesNotLeaveMemoryAtTheOldVersion()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        _ = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _timeProvider.UtcNow = Now.AddMinutes(1);
        using var cancellation = new CancellationTokenSource();
        var changed = seed with { Coordinates = seed.Coordinates with { LatitudeDegrees = 36 } };
        store.BeforeStateDirectorySyncForTest = directory =>
        {
            var marker = Path.Combine(_options.Value.RawIngressRoot, ".deployment-location.v1.identity");
            if (directory != _options.Value.RawIngressRoot || !File.Exists(marker)) return;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(marker));
            if (document.RootElement.GetProperty("version").GetInt64() == 2) cancellation.Cancel();
        };
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.InitializeAsync(changed, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(2L, store.Active!.Version);
        var committed = store.Active;
        store.Dispose();
        using var restarted = CreateStore();
        Assert.AreEqual(committed, await restarted.FullVerifyAsync(changed, CancellationToken.None).ConfigureAwait(false));
    }
}
