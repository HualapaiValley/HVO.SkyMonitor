using System.Diagnostics;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.DeploymentLocation;

public sealed partial class ProtectedDeploymentLocationStoreTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BoundSiloVerificationRefusesMissingOrReplacedLedgerAfterQualifyingAnEdit(bool replace)
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var olderLedger = await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, active, 36, "first").ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var qualifiedLedger = await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false);
        Assert.IsFalse(olderLedger.AsSpan().SequenceEqual(qualifiedLedger));
        var displaced = LedgerPath() + ".displaced";
        File.Move(LedgerPath(), displaced);
        if (replace) await File.WriteAllBytesAsync(LedgerPath(), olderLedger).ConfigureAwait(false);

        _timeProvider.UtcNow = _timeProvider.UtcNow.AddSeconds(30);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        Assert.AreEqual(replace, File.Exists(LedgerPath()));
        if (replace) CollectionAssert.AreEqual(olderLedger, await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false));
        CollectionAssert.AreEqual(qualifiedLedger, await File.ReadAllBytesAsync(displaced).ConfigureAwait(false));
        await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);
        Assert.AreEqual(active, store.Active);
        Assert.IsTrue(store.Manual.Override!.PendingRestart);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BoundSiloVerificationRefusesFailedMetadataCommitOrCheckpointPublication(bool beforeCommit)
    {
        var seed = CreateConfiguredSiloSeed();
        var protector = new QualificationFaultProtector(_protector, beforeCommit);
        using var store = CreateBoundSiloStore(protector);
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var checkpointPath = Path.Combine(Path.GetDirectoryName(LedgerPath())!, RetainedIntegrityLedger.CheckpointName);
        var oldCheckpoint = await File.ReadAllBytesAsync(checkpointPath).ConfigureAwait(false);
        var previousGeneration = store.RetainedIntegrityGeneration;
        var oldMetadata = await ReadDurableLedgerMetadataAsync().ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, active, 36, "first").ConfigureAwait(false);
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);

        protector.RejectQualification = true;
        var loader = CreateSiloVerificationLoader(store, seed);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1, protector.Failures);
        Assert.IsGreaterThan(previousGeneration, store.RetainedIntegrityGeneration,
            "The attempted qualification must have advanced the in-memory ledger generation.");
        var metadata = await ReadDurableLedgerMetadataAsync().ConfigureAwait(false);
        Assert.AreEqual(beforeCommit, oldMetadata.AsSpan().SequenceEqual(metadata),
            "Only the in-transaction failure may leave the durable metadata unchanged.");
        CollectionAssert.AreEqual(oldCheckpoint, await File.ReadAllBytesAsync(checkpointPath).ConfigureAwait(false));
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);

        if (beforeCommit) return;
        protector.RejectQualification = false;
        await loader.RequestRetainedIntegrityScrubAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        Assert.IsTrue(store.Manual.Override!.PendingRestart);
        await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("missing-marker")]
    [DataRow("stale-marker")]
    [DataRow("missing-edit")]
    [DataRow("replayed-edit")]
    public async Task RunningSiloReadsAndQueuedScrubsPreserveAcknowledgedAuthority(string fault)
    {
        ArgumentNullException.ThrowIfNull(fault);

        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        _ = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var oldMarker = await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false);
        seed = seed with { Coordinates = seed.Coordinates with { LatitudeDegrees = 36 } };
        _timeProvider.UtcNow = Now.AddSeconds(1);
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(2L, active.Version);
        _ = await RecordPendingManualEditAsync(store, active, 37, "first").ConfigureAwait(false);
        var oldEdit = await File.ReadAllBytesAsync(ProtectedManualStatePath()).ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, active, 38, "second").ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var acknowledged = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        Assert.AreEqual(2L, store.Manual.ManualSequence);

        switch (fault)
        {
            case "missing-marker": File.Delete(MarkerPath()); break;
            case "stale-marker": await File.WriteAllBytesAsync(MarkerPath(), oldMarker).ConfigureAwait(false); break;
            case "missing-edit": File.Delete(ProtectedManualStatePath()); break;
            case "replayed-edit": await File.WriteAllBytesAsync(ProtectedManualStatePath(), oldEdit).ConfigureAwait(false); break;
            default: Assert.Fail($"Unexpected review fault {fault}."); break;
        }
        var faulted = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        Assert.IsTrue(fault.StartsWith("missing", StringComparison.Ordinal)
            ? faulted.Marker.Length == 0 || faulted.Manual.Length == 0
            : !faulted.Marker.AsSpan().SequenceEqual(acknowledged.Marker) ||
                !faulted.Manual.AsSpan().SequenceEqual(acknowledged.Manual));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await loader.RequestRetainedIntegrityScrubAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync(faulted).ConfigureAwait(false);
        Assert.AreEqual(active, store.Active);
        Assert.AreEqual(2L, store.Manual.ManualSequence);
        Assert.AreEqual(38d, store.Manual.Override!.LatitudeDegrees);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RunningSiloReadsRefuseAHigherDivergentManualLineageAfterColdRecovery(bool acknowledgedEdit)
    {
        var seed = CreateConfiguredSiloSeed();
        byte[] divergent;
        using (var original = CreateBoundSiloStore())
        {
            var active = await original.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
            _ = await RecordPendingManualEditAsync(original, active, 36, "old-first").ConfigureAwait(false);
            _ = await RecordPendingManualEditAsync(original, active, 37, "old-second").ConfigureAwait(false);
            divergent = await File.ReadAllBytesAsync(ProtectedManualStatePath()).ConfigureAwait(false);
            Assert.AreEqual(2L, original.Manual.ManualSequence);
        }
        File.Delete(ProtectedManualStatePath());

        using var store = CreateBoundSiloStore();
        var running = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        if (acknowledgedEdit)
        {
            _ = await RecordPendingManualEditAsync(store, running, 38, "new-first").ConfigureAwait(false);
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        }
        await AssertVerifiedLocationAsync(loader, running).ConfigureAwait(false);
        var acknowledged = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var retryKey = store.RetainedIntegrityRetryKey;
        await File.WriteAllBytesAsync(ProtectedManualStatePath(), divergent).ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await loader.RequestRetainedIntegrityScrubAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync((acknowledged.History, acknowledged.Marker, divergent)).ConfigureAwait(false);
        Assert.AreEqual(retryKey, store.RetainedIntegrityRetryKey);
        Assert.AreEqual(running, store.Active);
        Assert.AreEqual(acknowledgedEdit ? 1L : 0L, store.Manual.ManualSequence);
        if (acknowledgedEdit)
        {
            Assert.AreEqual("new-first", store.Manual.History.Single().IdempotencyKey);
            Assert.AreEqual(38d, store.Manual.Override!.LatitudeDegrees);
            Assert.IsTrue(store.Manual.Override!.PendingRestart);
        }
        else
        {
            Assert.IsEmpty(store.Manual.History);
            Assert.IsNull(store.Manual.Override);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RunningSiloReadsQualifyUnchangedPendingRecordOrExactInterruptedLocalAppend(bool interruptedAppend)
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var running = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, running, 36, "first").ConfigureAwait(false);
        if (interruptedAppend)
        {
            var before = await File.ReadAllBytesAsync(ProtectedManualStatePath()).ConfigureAwait(false);
            store.BeforeStateDirectorySyncForTest = directory =>
            {
                if (directory == Path.GetDirectoryName(ProtectedManualStatePath()))
                    throw new IOException("Controlled manual directory synchronization failure after rename.");
            };
            await Assert.ThrowsExactlyAsync<IOException>(() => RecordPendingManualEditAsync(store, running, 37, "second")).ConfigureAwait(false);
            store.BeforeStateDirectorySyncForTest = null;
            var afterRename = await File.ReadAllBytesAsync(ProtectedManualStatePath()).ConfigureAwait(false);
            Assert.IsFalse(before.AsSpan().SequenceEqual(afterRename));
            Assert.AreEqual(1L, store.Manual.ManualSequence);
        }
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(loader, running).ConfigureAwait(false);
        _ = await loader.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(interruptedAppend ? 2L : 1L, store.Manual.ManualSequence);
        Assert.HasCount(interruptedAppend ? 2 : 1, store.Manual.History);
        Assert.AreEqual("first", store.Manual.History[^1].IdempotencyKey);
        if (interruptedAppend) Assert.AreEqual("second", store.Manual.History[0].IdempotencyKey);
        Assert.IsTrue(store.Manual.Override!.PendingRestart);
        await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task EditAfterQueuedSiloScrubLeavesANewerRevisionEligibleForOrdinaryVerification()
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, active, 36, "first").ConfigureAwait(false);
        using var started = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var loader = CreateSiloVerificationLoader(store, seed, started.Token, stopping.Token);
        using var resume = new ManualResetEventSlim();
        var scrubLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;
        using var requestTrace = new Activity("review-ordinary-silo-verification").SetIdFormat(ActivityIdFormat.W3C);
        requestTrace.Start();
        var traceId = requestTrace.TraceId;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FileCameraAgentConfigurationLoader.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId != traceId || activity.OperationName != "configuration.load" ||
                    Interlocked.Exchange(ref armed, 0) == 0) return;
                scrubLoaded.TrySetResult();
                Assert.IsTrue(resume.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            Volatile.Write(ref armed, 1);
            await started.CancelAsync().ConfigureAwait(false);
            await scrubLoaded.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            _ = await RecordPendingManualEditAsync(store, active, 37, "second").ConfigureAwait(false);
            var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
            resume.Set();
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(store.RequiresRetainedIntegrityScrub);
            Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
            _timeProvider.UtcNow = Now.AddSeconds(30);
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
            Assert.AreEqual(2L, store.Manual.ManualSequence);
            Assert.IsTrue(store.Manual.Override!.PendingRestart);
            await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);
        }
        finally
        {
            resume.Set();
            await stopping.CancelAsync().ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QualifiedConfiguredSiloLoadRestoresOnlyTheMissingMarker(bool successor)
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        if (successor)
        {
            seed = seed with { Coordinates = seed.Coordinates with { LatitudeDegrees = 36 } };
            _timeProvider.UtcNow = Now.AddSeconds(1);
            active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        }
        Assert.AreEqual(successor ? 2L : 1L, active.Version);
        var loader = CreateSiloVerificationLoader(store, seed);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var checkpointPath = Path.Combine(Path.GetDirectoryName(LedgerPath())!, RetainedIntegrityLedger.CheckpointName);
        var checkpoint = await File.ReadAllBytesAsync(checkpointPath).ConfigureAwait(false);
        var metadata = await ReadDurableLedgerMetadataAsync().ConfigureAwait(false);
        Assert.IsNotEmpty(authority.Marker);
        Assert.IsEmpty(authority.Manual);
        File.Delete(MarkerPath());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await loader.RequestRetainedIntegrityScrubAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await AssertLocationAuthorityAsync((authority.History, [], authority.Manual)).ConfigureAwait(false);

        var configuration = await loader.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(active, configuration.DeploymentLocation);
        Assert.AreEqual(active, store.Active);
        Assert.IsNull(store.Manual.Override);
        await AssertLocationAuthorityAsync(authority).ConfigureAwait(false);
        CollectionAssert.AreEqual(metadata, await ReadDurableLedgerMetadataAsync().ConfigureAwait(false));
        CollectionAssert.AreEqual(checkpoint, await File.ReadAllBytesAsync(checkpointPath).ConfigureAwait(false));
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ConfiguredSiloSuccessorRefusesAnExistingStaleMarker()
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        _ = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var firstMarker = await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false);
        seed = seed with { Coordinates = seed.Coordinates with { LatitudeDegrees = 36 } };
        _timeProvider.UtcNow = Now.AddSeconds(1);
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(2L, active.Version);
        var loader = CreateSiloVerificationLoader(store, seed);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        Assert.IsFalse(firstMarker.AsSpan().SequenceEqual(authority.Marker));
        await File.WriteAllBytesAsync(MarkerPath(), firstMarker).ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync((authority.History, firstMarker, authority.Manual)).ConfigureAwait(false);
        Assert.AreEqual(active, store.Active);
    }

    [TestMethod]
    public async Task QualifiedPendingEditPreventsOrdinarySiloMarkerRestorationAtVersionOne()
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1L, active.Version);
        _ = await RecordPendingManualEditAsync(store, active, 36, "pending").ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        Assert.IsNotEmpty(authority.Manual);
        File.Delete(MarkerPath());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync((authority.History, [], authority.Manual)).ConfigureAwait(false);
        Assert.AreEqual(active, store.Active);
        Assert.AreEqual(1L, store.Manual.ManualSequence);
        Assert.IsTrue(store.Manual.Override!.PendingRestart);
    }

    [TestMethod]
    public async Task AdoptedSiloOverrideWithMissingRecordAndMarkerRefusesWarmAndColdReads()
    {
        var seed = CreateConfiguredSiloSeed();
        using (var original = CreateBoundSiloStore())
        {
            var configured = await original.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
            _ = await RecordPendingManualEditAsync(original, configured, 36, "pending").ConfigureAwait(false);
        }

        _timeProvider.UtcNow = Now.AddSeconds(1);
        (byte[] History, byte[] Marker, byte[] Manual) authority;
        using (var restarted = CreateBoundSiloStore())
        {
            var active = await restarted.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(2L, active.Version);
            Assert.AreEqual(36d, active.LatitudeDegrees);
            Assert.IsFalse(restarted.Manual.Override!.PendingRestart);
            var loader = CreateSiloVerificationLoader(restarted, seed);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
            authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
            Assert.IsNotEmpty(authority.Marker);
            Assert.IsNotEmpty(authority.Manual);
            File.Delete(MarkerPath());
            File.Delete(ProtectedManualStatePath());

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
            await AssertLocationAuthorityAsync((authority.History, [], [])).ConfigureAwait(false);
            Assert.AreEqual(active, restarted.Active);
        }

        using var cold = CreateBoundSiloStore();
        var coldLoader = CreateSiloVerificationLoader(cold, seed);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => coldLoader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync((authority.History, [], [])).ConfigureAwait(false);
        Assert.IsNull(cold.Active);
    }

    [TestMethod]
    public async Task ConfiguredSiloLoadWithRevokedCheckpointRefusesMissingMarkerRestoration()
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var metadata = await ReadDurableLedgerMetadataAsync().ConfigureAwait(false);
        var checkpointPath = Path.Combine(Path.GetDirectoryName(LedgerPath())!, RetainedIntegrityLedger.CheckpointName);
        Assert.IsTrue(File.Exists(checkpointPath));
        File.Delete(checkpointPath);
        File.Delete(MarkerPath());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(checkpointPath));
        Assert.IsTrue(store.RequiresRetainedIntegrityScrub);
        await AssertLocationAuthorityAsync((authority.History, [], authority.Manual)).ConfigureAwait(false);
        CollectionAssert.AreEqual(metadata, await ReadDurableLedgerMetadataAsync().ConfigureAwait(false));
        Assert.AreEqual(active, store.Active);
    }

    [TestMethod]
    public async Task InterruptedFirstSiloQualificationCannotAuthorizeOrdinaryMarkerRestoration()
    {
        var seed = CreateConfiguredSiloSeed();
        var protector = new QualificationFaultProtector(_protector, beforeCommit: true) { RejectQualification = true };
        using var store = CreateBoundSiloStore(protector);
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1, protector.Failures);
        Assert.AreEqual(1L, active.Version);
        Assert.IsTrue(store.RequiresRetainedIntegrityScrub);
        Assert.IsNotNull(RetainedIntegrityLedger.ReadUnestablishedNonce(_options.Value.RawIngressRoot, _protector));
        var authority = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        var metadata = await ReadDurableLedgerMetadataAsync().ConfigureAwait(false);
        Assert.IsNotEmpty(authority.Marker);
        File.Delete(MarkerPath());
        var loader = CreateSiloVerificationLoader(store, seed);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loader.LoadAsync(CancellationToken.None)).ConfigureAwait(false);
        await AssertLocationAuthorityAsync((authority.History, [], authority.Manual)).ConfigureAwait(false);
        CollectionAssert.AreEqual(metadata, await ReadDurableLedgerMetadataAsync().ConfigureAwait(false));
        Assert.AreEqual(active, store.Active);
    }

    private static DeploymentLocationSeed CreateConfiguredSiloSeed() =>
        CreateSeed(35, -113, 0, "America/Phoenix") with { SourceKind = DeploymentLocationSourceKind.Manual };

    private async Task<byte[]> ReadDurableLedgerMetadataAsync()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = LedgerPath(),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM metadata WHERE id=1;";
        return (byte[])(await command.ExecuteScalarAsync().ConfigureAwait(false)
            ?? throw new AssertFailedException("The durable qualification metadata row disappeared."));
    }

    private ProtectedDeploymentLocationStore CreateBoundSiloStore(IDeploymentLocationProtector? protector = null)
    {
        var silo = new Mock<ICameraAgentSiloVerification>(MockBehavior.Strict);
        silo.SetupGet(item => item.BindingVerified).Returns(true);
        return new ProtectedDeploymentLocationStore(_options, protector ?? _protector, _timeProvider,
            NullLogger<ProtectedDeploymentLocationStore>.Instance, silo: silo.Object);
    }

    private FileCameraAgentConfigurationLoader CreateSiloVerificationLoader(
        ProtectedDeploymentLocationStore store, DeploymentLocationSeed seed,
        CancellationToken? started = null, CancellationToken stopping = default)
        => CreateSiloVerificationLoader(store, seed, _options.Value.RawIngressRoot, _timeProvider, started, stopping);

    private static FileCameraAgentConfigurationLoader CreateSiloVerificationLoader(
        ProtectedDeploymentLocationStore store, DeploymentLocationSeed seed, string rawRoot, TimeProvider clock,
        CancellationToken? started = null, CancellationToken stopping = default)
    {
        var lifetime = new Mock<IHostApplicationLifetime>(MockBehavior.Strict);
        lifetime.SetupGet(host => host.ApplicationStarted).Returns(started ?? new CancellationToken(canceled: true));
        lifetime.SetupGet(host => host.ApplicationStopping).Returns(stopping);
        var options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = rawRoot,
            ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "cameraagent.sample.json"),
            AgentId = "synthetic",
            Observatory = seed.Coordinates,
            DeploymentLocation = new DeploymentLocationOptions
            {
                LocationId = seed.LocationId,
                Source = seed.Source,
                SourceKind = seed.SourceKind,
                HorizontalAccuracyMeters = seed.HorizontalAccuracyMeters,
                EffectiveFromUtc = seed.EffectiveFromUtc,
                EffectiveUntilUtc = seed.EffectiveUntilUtc
            }
        });
        return new FileCameraAgentConfigurationLoader(options, NullLogger<FileCameraAgentConfigurationLoader>.Instance,
            store, hostLifetime: lifetime.Object, timeProvider: clock);
    }

    private static async Task RequireQueuedSiloProofAsync(FileCameraAgentConfigurationLoader loader)
    {
        var pending = await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(
            () => loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
        Assert.IsTrue(pending.RequiresScrub);
    }

    private static async Task AssertVerifiedLocationAsync(FileCameraAgentConfigurationLoader loader, DeploymentLocationSnapshot active)
    {
        var snapshot = await loader.LoadInstallationSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(active, snapshot.Configuration.DeploymentLocation);
    }

    private static async Task<ManualDeploymentLocationResult> RecordPendingManualEditAsync(
        ProtectedDeploymentLocationStore store, DeploymentLocationSnapshot active, double latitude, string key)
    {
        var result = await store.ApplyManualAsync(new ManualDeploymentLocationRequest(
            latitude, -113, 0, "America/Phoenix", active.Version, store.Manual.ManualSequence, key, "operator", "review"),
            CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(ManualDeploymentLocationStatus.Applied, result.Status);
        Assert.IsTrue(result.State.Override!.PendingRestart);
        return result;
    }

    private string ProtectedManualStatePath() => Path.Combine(Path.GetDirectoryName(HistoryPath())!, RetainedIntegrityLedger.ManualFileName);

    private async Task<(byte[] History, byte[] Marker, byte[] Manual)> ReadLocationAuthorityAsync()
        => (await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false),
            File.Exists(MarkerPath()) ? await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false) : [],
            File.Exists(ProtectedManualStatePath()) ? await File.ReadAllBytesAsync(ProtectedManualStatePath()).ConfigureAwait(false) : []);

    private async Task AssertLocationAuthorityAsync((byte[] History, byte[] Marker, byte[] Manual) expected)
    {
        var current = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(expected.History, current.History);
        CollectionAssert.AreEqual(expected.Marker, current.Marker);
        CollectionAssert.AreEqual(expected.Manual, current.Manual);
    }

    private sealed class QualificationFaultProtector(IDeploymentLocationProtector inner, bool beforeCommit) : IDeploymentLocationProtector
    {
        internal bool RejectQualification { get; set; }
        internal int Failures { get; private set; }

        public byte[] Protect(byte[] plaintext)
        {
            var qualification = beforeCommit ? "\"Established\":true"u8 : "\"Qualified\":true"u8;
            if (RejectQualification && plaintext.AsSpan().IndexOf(qualification) >= 0)
            {
                Failures++;
                throw new IOException("Injected retained qualification publication failure.");
            }
            return inner.Protect(plaintext);
        }

        public byte[] Unprotect(byte[] protectedPayload) => inner.Unprotect(protectedPayload);
    }
}
