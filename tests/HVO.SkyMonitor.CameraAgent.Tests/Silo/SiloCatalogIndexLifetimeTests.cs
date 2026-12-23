using System.Diagnostics;
using System.Text.Json;
using SQLitePCL;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloCatalogIndexLifetimeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InstalledOwnerKeepsTheRootUntilTheLastAdmittedReadReturns(bool catchUp)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var store = new HeldStore(bucket.Store);
        using var storage = new SiloInstalledStorage(settings,
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "installed") }),
            silo.Clock, faults: null, decorateReadStore: _ => store,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        await storage.Publisher.StageAsync(draft, token).ConfigureAwait(false);
        await storage.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        var writer = await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        var root = storage.PhysicalState.Path;
        async Task ReadAsync(CancellationToken cancellationToken)
        {
            if (catchUp)
                await storage.Catalog.CatchUpAsync(writer, null, cancellationToken).ConfigureAwait(false);
            else
                Assert.IsTrue((await storage.Catalog.ReopenAsync(draft.GroupId, draft.RevisionId, cancellationToken)
                    .ConfigureAwait(false)).Reopenable);
        }

        var first = store.HoldNext();
        var reader = ReadAsync(token);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var second = store.HoldNext(first.Key);
        var waiter = ReadAsync(token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var canceled = ReadAsync(cancellation.Token);
        try
        {
            Assert.IsFalse(waiter.IsCompleted);
            Assert.IsFalse(canceled.IsCompleted);
            storage.Dispose();
            storage.Dispose();
            AssertRootHeld(root);
            await cancellation.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(TimeSpan.FromSeconds(5), token))
                .ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => ReadAsync(token)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => storage.VerifyReadinessAsync(token).AsTask()).ConfigureAwait(false);
            first.Release.SetResult();
            await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            await reader.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            Assert.IsFalse(waiter.IsCompleted);
            AssertRootHeld(root);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
        }
        await Task.WhenAll(reader, waiter).WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        using var reopened = SiloStateRoot.Acquire(root);
    }

    private static void AssertRootHeld(string root) =>
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var unexpected = SiloStateRoot.Acquire(root);
        });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StandaloneWriterReleasesAfterFailureAndDrainsDuringDispose(bool dispose)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var store = new HeldStore(silo.Local);
        var catalog = new SiloCatalog(silo.Index, new SiloStoreSet(store, []), silo.Authority);
        var hold = store.HoldNext();
        var read = catalog.ReopenAsync(draft.GroupId, draft.RevisionId, token).AsTask();
        await hold.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var waiter = catalog.ReopenAsync(draft.GroupId, draft.RevisionId, token).AsTask();
        Assert.IsFalse(waiter.IsCompleted);
        if (dispose)
        {
            silo.Index.Dispose();
            silo.Index.Dispose();
            hold.Release.SetResult();
            Assert.IsTrue((await read.ConfigureAwait(false)).Reopenable);
        }
        else
        {
            var failure = new InvalidOperationException("live store failure");
            hold.Release.SetException(failure);
            Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => read).ConfigureAwait(false));
        }
        Assert.IsTrue((await waiter.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false)).Reopenable);
    }

    [TestMethod]
    public async Task CanceledOperationsOnDisposedCatalogThrowOperationCanceledInsteadOfObjectDisposed()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        using var storage = new SiloInstalledStorage(settings,
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "canceled") }),
            silo.Clock, faults: null, decorateReadStore: null,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        await storage.Publisher.StageAsync(draft, token).ConfigureAwait(false);
        await storage.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        var writer = await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);

        storage.Dispose();
        Assert.IsFalse(storage.BindingVerified);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.Catalog.ReopenAsync(draft.GroupId, draft.RevisionId, canceled.Token).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.Catalog.CatchUpAsync(writer, null, canceled.Token).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.VerifyReadinessAsync(canceled.Token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task DisposingInstalledStorageClearsBindingVerifiedEvenWhileReadinessDrains()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var verifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdVerify = false;
        using var storage = new SiloInstalledStorage(settings,
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "readiness") }),
            silo.Clock, faults: null, decorateReadStore: null,
            new SiloInstalledStore(settings, bucket.Store, async ct =>
            {
                if (holdVerify)
                {
                    verifyStarted.TrySetResult();
                    await releaseVerify.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return true;
            }),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(storage.BindingVerified);

        holdVerify = true;
        var inFlight = storage.VerifyReadinessAsync(token).AsTask();
        await verifyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        try
        {
            storage.Dispose();
            Assert.IsFalse(storage.BindingVerified);
            AssertRootHeld(storage.PhysicalState.Path);
            releaseVerify.SetResult();
            await inFlight.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        finally
        {
            releaseVerify.TrySetResult();
        }
        Assert.IsFalse(storage.BindingVerified);
        using var reopened = SiloStateRoot.Acquire(storage.PhysicalState.Path);
    }

    [TestMethod]
    public async Task CenteredArchiveReadRevisionDrainsInFlightReadAndAvoidsObjectDisposedAfterShutdown()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var store = new HeldStore(bucket.Store);
        var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "archive-drain") });
        using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null,
            decorateReadStore: _ => store,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        using var processing = new SqliteCaptureProcessingStore(hostOptions);
        var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var published = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views, silo.Payloads, silo.Clock.GetUtcNow(), "drain", token)
            .ConfigureAwait(false);
        var root = storage.PhysicalState.Path;

        // Live reads succeed.
        var live = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(live);
        Assert.AreEqual(published.Revision.RevisionId, live.Revision.RevisionId);
        Assert.IsNotEmpty(await views.ReadChangesAsync(published.Base.Definition.Stream, 0, 16, token).ConfigureAwait(false));

        var referenceId = published.Base.Definition.Reference.Capture.CaptureId;
        Assert.AreEqual(published.Revision.RevisionId,
            (await views.ReadArchiveBatchAsync([referenceId], token).ConfigureAwait(false))[referenceId].Single().LatestRevisionId);

        // In-flight ReadRevisionAsync drains cleanly across concurrent storage.Dispose(), keeping the root locked until it returns.
        var hold = store.HoldNext();
        var inFlight = views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).AsTask();
        await hold.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        try
        {
            storage.Dispose();
            AssertRootHeld(root);
            Assert.IsFalse(storage.BindingVerified);

            // Late post-dispose reads and SaveAsync return cleanly without ObjectDisposedException.
            Assert.IsNull(await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token)
                .ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadArchiveAsync(published.Base.Definition.Reference.Capture.CaptureId, token)
                .ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadArchiveBatchAsync([referenceId], token).ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadRevisionsAsync(published.Base.BaseId, 0, 16, token).ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadLiveHistoryAsync(published.Base.BaseId, 0, 16, token).ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadChangesAsync(published.Base.Definition.Stream, 0, 16, token).ConfigureAwait(false));
            Assert.IsNull(await views.ReadBaseAsync(published.Base.BaseId, token).ConfigureAwait(false));
            Assert.IsNull(await views.ReadCurrentAsync(published.Base.Definition.Stream, token).ConfigureAwait(false));
            Assert.IsNull(await views.SaveAsync("owner-shutdown", Guid.NewGuid(), published.Base.BaseId,
                published.Revision.RevisionId, [], token).ConfigureAwait(false));

            hold.Release.SetResult();
            var drained = await inFlight.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            Assert.IsNotNull(drained);
            Assert.AreEqual(published.Revision.RevisionId, drained.Revision.RevisionId);
        }
        finally
        {
            hold.Release.TrySetResult();
        }
        using var reopened = SiloStateRoot.Acquire(root);
    }

    [TestMethod]
    public async Task SaveAsyncRefusesWhenLiveBindingAuthorityIsInvalidatedWhileWaitingForWriterAndSucceedsAfterReverification()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var hostOptions = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = Path.Combine(silo.RootPath, "live-authority-save"),
            RawIngressSqliteBusyTimeoutSeconds = 10
        });
        using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null,
            decorateReadStore: null,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        using var processing = new SqliteCaptureProcessingStore(hostOptions);
        var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var published = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views, silo.Payloads,
            silo.Clock.GetUtcNow(), "authority-save", token).ConfigureAwait(false);
        await views.SelectLiveAsync(published.Base.Definition.Stream, published.Base.BaseId, token).ConfigureAwait(false);
        var (_, liveStatus) = await views.PublishSiloChangesAsync(8, token).ConfigureAwait(false);
        Assert.IsNull(liveStatus);

        var markerVersion = bucket.Store.Current(CameraAgentSiloBinding.MarkerKey);
        Assert.IsNotNull(markerVersion);
        var originalMarker = bucket.Store.Read(CameraAgentSiloBinding.MarkerKey, markerVersion);

        var selectionId = Guid.NewGuid();
        using var blocker = await processing.OpenCenteredViewsAsync(token).ConfigureAwait(false);
        using var holdTx = SiloSqlite.BeginImmediate(blocker);
        Task<CenteredViewSavedSelection?> saveTask;
        try
        {
            saveTask = Task.Run(() => views.SaveAsync("owner-authority", selectionId, published.Base.BaseId,
                published.Revision.RevisionId, [], token).AsTask(), token);

            // Wait until SaveAsync has passed TryEnterSiloRead and is blocked on SQLite's write lock.
            using var waitDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (storage.Index.ActiveOperations == 0)
            {
                Assert.IsFalse(saveTask.IsCompleted, "SaveAsync should still be waiting on the processing DB writer.");
                await Task.Delay(5, waitDeadline.Token).ConfigureAwait(false);
            }
            Assert.IsFalse(saveTask.IsCompleted);

            // Invalidate live remote binding authority while keeping the local catalog completely intact.
            bucket.Store.Plant(CameraAgentSiloBinding.MarkerKey, "{}"u8.ToArray());
            var refusal = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => storage.VerifyReadinessAsync(token).AsTask())
                .ConfigureAwait(false);
            Assert.AreEqual("silo.installed-binding-refused", refusal.Code);
            Assert.IsFalse(storage.BindingVerified);
        }
        finally
        {
            await holdTx.RollbackAsync(token).ConfigureAwait(false);
        }
        blocker.Dispose();

        var refusedSave = await saveTask.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        Assert.IsNull(refusedSave, "SaveAsync must refuse to commit a selection after live binding authority is invalidated.");

        // Verify zero rows were persisted in SQLite and affected reads refuse while unverified.
        using (var verifyConn = await processing.OpenCenteredViewsAsync(token).ConfigureAwait(false))
        using (var countCmd = verifyConn.CreateCommand())
        {
            countCmd.CommandText = "SELECT COUNT(*) FROM processing_centered_view_selections;";
            Assert.AreEqual(0L, (long)(await countCmd.ExecuteScalarAsync(token).ConfigureAwait(false))!);
        }
        Assert.IsNull(await views.ReadSavedAsync("owner-authority", selectionId, token).ConfigureAwait(false));
        Assert.IsNull(await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false));
        Assert.IsEmpty(await views.ReadArchiveAsync(published.Base.Definition.Reference.Capture.CaptureId, token).ConfigureAwait(false));
        Assert.IsEmpty(await views.ReadArchiveBatchAsync([published.Base.Definition.Reference.Capture.CaptureId], token).ConfigureAwait(false));
        Assert.IsEmpty(await views.ReadChangesAsync(published.Base.Definition.Stream, 0, 16, token).ConfigureAwait(false));
        Assert.IsNull(await views.ReadCurrentAsync(published.Base.Definition.Stream, token).ConfigureAwait(false));
        Assert.IsNull(await views.ReadLastLiveAsync(published.Base.Definition.Stream.Camera, token).ConfigureAwait(false));

        // Restore remote binding marker, re-verify, and confirm SaveAsync and reads succeed cleanly.
        bucket.Store.Plant(CameraAgentSiloBinding.MarkerKey, originalMarker);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(storage.BindingVerified);

        var saved = await views.SaveAsync("owner-authority", selectionId, published.Base.BaseId,
            published.Revision.RevisionId, [], token).ConfigureAwait(false);
        Assert.IsNotNull(saved);
        Assert.AreEqual(selectionId, saved.SelectionId);
        Assert.IsNotNull(await views.ReadSavedAsync("owner-authority", selectionId, token).ConfigureAwait(false));
        Assert.IsNotNull(await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false));
        Assert.IsNotEmpty(await views.ReadArchiveAsync(published.Base.Definition.Reference.Capture.CaptureId, token).ConfigureAwait(false));
        Assert.IsNotEmpty(await views.ReadChangesAsync(published.Base.Definition.Stream, 0, 16, token).ConfigureAwait(false));
        Assert.IsNotNull(await views.ReadCurrentAsync(published.Base.Definition.Stream, token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task InFlightReadRevisionRefusesWhenLiveAuthorityIsInvalidatedWhileDrainingOnOrderlyShutdown()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var store = new HeldStore(bucket.Store);
        var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "live-authority-read") });
        using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null,
            decorateReadStore: _ => store,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        using var processing = new SqliteCaptureProcessingStore(hostOptions);
        var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var published = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views, silo.Payloads,
            silo.Clock.GetUtcNow(), "authority-read", token).ConfigureAwait(false);
        var markerVersion = bucket.Store.Current(CameraAgentSiloBinding.MarkerKey)!;
        var originalMarker = bucket.Store.Read(CameraAgentSiloBinding.MarkerKey, markerVersion);

        var hold = store.HoldNext();
        var inFlight = views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).AsTask();
        await hold.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        try
        {
            bucket.Store.Plant(CameraAgentSiloBinding.MarkerKey, "{}"u8.ToArray());
            await Assert.ThrowsExactlyAsync<SiloConflictException>(() => storage.VerifyReadinessAsync(token).AsTask())
                .ConfigureAwait(false);
            Assert.IsFalse(storage.BindingVerified);

            hold.Release.SetResult();
            var refused = await inFlight.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            Assert.IsNull(refused, "In-flight ReadRevisionAsync must refuse returning a view after live authority invalidation.");
        }
        finally
        {
            hold.Release.TrySetResult();
        }

        // Re-verify and confirm subsequent reads succeed again.
        bucket.Store.Plant(CameraAgentSiloBinding.MarkerKey, originalMarker);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var recovered = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token)
            .ConfigureAwait(false);
        Assert.IsNotNull(recovered);
        Assert.AreEqual(published.Revision.RevisionId, recovered.Revision.RevisionId);
    }

    [TestMethod]
    public async Task CenteredArchiveReadRevisionPreservesLiveCorruptionErrorsAndSurvivesShutdownRaceStress()
    {
        var token = TestContext.CancellationToken;

        // Part 1: Live corruption must still raise CenteredViewReopenException (Conflict), never swallowed.
        using (var silo = await SiloHarness.CreateAsync().ConfigureAwait(false))
        {
            var bucket = new SiloInfrastructureFixture.Bucket();
            var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
                .Build().GetSection("CameraAgent:Silo"));
            var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "live-corrupt") });
            using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null,
                decorateReadStore: null,
                new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
                silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
            using var processing = new SqliteCaptureProcessingStore(hostOptions);
            var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

            var published = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views, silo.Payloads, silo.Clock.GetUtcNow(), "corrupt", token)
                .ConfigureAwait(false);
            var role = await storage.Index.ReadRoleAsync(
                new SiloRoleKey(SiloIdentityKind.Manifest, published.Base.BaseId, published.Revision.RevisionId), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(role?.AvailableAt);
            bucket.Store.Damage(role.AvailableAt);

            var reopenFailure = await Assert.ThrowsExactlyAsync<CenteredViewReopenException>(() =>
                views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).AsTask())
                .ConfigureAwait(false);
            Assert.AreEqual(CameraAgentArtifactReadStatus.Conflict, reopenFailure.Status);
        }

        // Part 2: Concurrent shutdown race stress across repeated iterations — zero ObjectDisposedException, zero leaked root locks.
        for (var iteration = 0; iteration < 12; iteration++)
        {
            using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
            var bucket = new SiloInfrastructureFixture.Bucket();
            var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
                .Build().GetSection("CameraAgent:Silo"));
            var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, $"stress-{iteration}") });
            using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null,
                decorateReadStore: null,
                new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
                silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
            using var processing = new SqliteCaptureProcessingStore(hostOptions);
            var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

            var published = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views, silo.Payloads, silo.Clock.GetUtcNow(), $"stress-{iteration}", token)
                .ConfigureAwait(false);
            var root = storage.PhysicalState.Path;
            using var gate = new ManualResetEventSlim(false);
            var readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(async () =>
            {
                _ = readerIndex;
                gate.Wait(token);
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    var view = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token)
                        .ConfigureAwait(false);
                    if (view is not null)
                        Assert.AreEqual(published.Revision.RevisionId, view.Revision.RevisionId);
                    _ = await views.ReadArchiveAsync(published.Base.Definition.Reference.Capture.CaptureId, token)
                        .ConfigureAwait(false);
                    _ = await views.ReadChangesAsync(published.Base.Definition.Stream, 0, 16, token)
                        .ConfigureAwait(false);
                    _ = await views.SaveAsync($"stress-owner-{readerIndex}", Guid.NewGuid(),
                        published.Base.BaseId, published.Revision.RevisionId, [], token).ConfigureAwait(false);
                }
            }, token)).ToArray();
            var disputer = Task.Run(() =>
            {
                gate.Wait(token);
                if (iteration % 2 == 1) Thread.Yield();
                storage.Dispose();
            }, token);

            gate.Set();
            await Task.WhenAll([.. readers, disputer]).WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            using var reopened = SiloStateRoot.Acquire(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(50)]
    public async Task RegisteredArchiveBatchPlanSeeksLiveIntervalsByRequestedGroup(int referenceCount)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        using var connection = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version();";
        TestContext.WriteLine($"Bundled SQLite {await command.ExecuteScalarAsync(token).ConfigureAwait(false)}");
        command.CommandText = "EXPLAIN QUERY PLAN " + SiloCatalogIndex.VisibleArchiveRevisionsSql;
        command.Parameters.AddWithValue("$bases", JsonSerializer.Serialize(
            Enumerable.Range(0, referenceCount).Select(static id => $"registered-{id}")));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var plan = new List<string>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            plan.Add(reader.GetString(3));
        var details = string.Join(Environment.NewLine, plan);
        TestContext.WriteLine(details);
        Assert.IsTrue(plan.Any(static detail => detail.Contains("SEARCH i USING INDEX live_intervals_group (group_id=?)",
            StringComparison.Ordinal)), details);
        Assert.IsFalse(plan.Any(static detail => detail.StartsWith("SCAN i ", StringComparison.Ordinal) ||
            detail.StartsWith("SCAN live_intervals", StringComparison.Ordinal)), details);
    }

    [TestMethod]
    public async Task RegisteredArchiveBatchDistinguishesAnEmptyListFromAnEmptyCaptureId()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "invalid-capture") });
        await new SqliteRawCaptureJournal(Path.Combine(options.Value.RawIngressRoot, "journal", "raw-ingress.db"), 1)
            .InitializeAsync(token).ConfigureAwait(false);
        using var processing = new SqliteCaptureProcessingStore(options);
        var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance);
        Assert.IsEmpty(await views.ReadArchiveBatchAsync([], token).ConfigureAwait(false));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            views.ReadArchiveBatchAsync([Guid.NewGuid(), Guid.Empty], token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task RegisteredArchiveBatchMatchesSingleReadsForFiftyReferences()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "archive-batch") });
        using var storage = new SiloInstalledStorage(settings, hostOptions, silo.Clock, faults: null, decorateReadStore: null,
            new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        using var processing = new SqliteCaptureProcessingStore(hostOptions);
        var views = new SqliteCenteredViews(processing, silo.Clock, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var references = new List<Guid>();
        var groups = new List<string>();
        string? originalLive = null;
        string? expiredLive = null;
        for (var index = 0; index < 50; index++)
        {
            var view = await PublishCenteredViewAsync(storage, hostOptions.Value.RawIngressRoot, views,
                silo.Payloads, silo.Clock.GetUtcNow(), $"page-{index}", token).ConfigureAwait(false);
            references.Add(view.Base.Definition.Reference.Capture.CaptureId);
            groups.Add(view.Base.BaseId);
            if (index == 0)
            {
                await views.SelectLiveAsync(view.Base.Definition.Stream, view.Base.BaseId, token).ConfigureAwait(false);
                var (_, status) = await views.PublishSiloChangesAsync(8, token).ConfigureAwait(false);
                Assert.IsNull(status);
                originalLive = view.Revision.RevisionId;
                var second = await views.PublishLayerAsync(view.Base.BaseId, new(new("cloud", CenteredViewLayerScope.Stack, null),
                    1, null, null, CenteredViewReadiness.Waiting, "fixture awaiting cloud evidence", null), token).ConfigureAwait(false);
                Assert.IsNotNull(second);
                (_, status) = await views.PublishSiloChangesAsync(8, token).ConfigureAwait(false);
                Assert.IsNull(status);
                expiredLive = second.Revision.RevisionId;
            }
        }

        using (var connection = await storage.Index.OpenConnectionAsync(token).ConfigureAwait(false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM live_intervals WHERE group_id = $group;";
            command.Parameters.AddWithValue("$group", groups[0]);
            Assert.AreEqual(2L, (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!);
            Assert.AreEqual(expiredLive, (await views.ReadArchiveBatchAsync([references[0]], token).ConfigureAwait(false))
                [references[0]].Single().LastLiveRevisionId);

            command.CommandText = """
                UPDATE roles SET journaled = 'policy-expired'
                WHERE kind = 'manifest' AND id = $group AND revision = $expired;
                """;
            command.Parameters.AddWithValue("$expired", expiredLive!);
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        }

        var sparseMixed = await CountArchiveQueryWorkAsync(storage.Index, [groups[0]], token).ConfigureAwait(false);
        var sparseRegistered = await CountArchiveQueryWorkAsync(storage.Index, groups, token).ConfigureAwait(false);
        using (var connection = await storage.Index.OpenConnectionAsync(token).ConfigureAwait(false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                WITH RECURSIVE unrelated(n) AS (VALUES(1) UNION ALL SELECT n + 1 FROM unrelated WHERE n < 300000)
                INSERT INTO live_intervals(generation, sequence, record_index, camera_id, stream_id, group_id,
                    revision_id, change_order, started_utc_ticks, ended_change_order, ended_utc_ticks)
                SELECT 900001, n, 0, 'unrelated-camera', 'unrelated-stream', printf('unrelated-%d', n),
                    'unrelated-revision', n, n, n + 1, n + 1 FROM unrelated;
                """;
            Assert.AreEqual(300000, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        }
        var denseMixed = await CountArchiveQueryWorkAsync(storage.Index, [groups[0]], token).ConfigureAwait(false);
        var denseRegistered = await CountArchiveQueryWorkAsync(storage.Index, groups, token).ConfigureAwait(false);
        TestContext.WriteLine($"SQLite VM work with 0/300,000 unrelated intervals: mixed {sparseMixed}/{denseMixed}, registered {sparseRegistered}/{denseRegistered}.");
        Assert.IsLessThanOrEqualTo(sparseMixed + 1_000, denseMixed);
        Assert.IsLessThanOrEqualTo(sparseRegistered + 1_000, denseRegistered);
        var mixed = await views.ReadArchiveBatchAsync([references[0]], token).ConfigureAwait(false);
        Assert.AreEqual(originalLive, mixed[references[0]].Single().LastLiveRevisionId);

        var timer = Stopwatch.StartNew();
        var batch = await views.ReadArchiveBatchAsync(references, token).ConfigureAwait(false);
        var batchElapsed = timer.Elapsed;
        Assert.AreEqual(50, batch.Count);
        Assert.AreEqual(originalLive, batch[references[0]].Single().LastLiveRevisionId);
        Assert.IsNull(batch[references[1]].Single().LastLiveRevisionId);
        timer.Restart();
        foreach (var id in references)
        {
            var single = (await views.ReadArchiveAsync(id, token).ConfigureAwait(false)).Single();
            var entry = batch[id].Single();
            Assert.AreEqual(single.Base.BaseId, entry.Base.BaseId);
            Assert.AreEqual(single.InitialRevisionId, entry.InitialRevisionId);
            Assert.AreEqual(single.LatestRevisionId, entry.LatestRevisionId);
            Assert.AreEqual(single.LastLiveRevisionId, entry.LastLiveRevisionId);
            Assert.AreEqual(single.DefaultRevisionId, entry.DefaultRevisionId);
        }
        TestContext.WriteLine($"50 registered archives: batch {batchElapsed.TotalMilliseconds:F1} ms; sequential {timer.Elapsed.TotalMilliseconds:F1} ms.");
        var pending = await views.RegisterBaseAsync(SiloTypedViews.Stack("unpublished-page-card").Definition, [], token).ConfigureAwait(false);
        Assert.IsEmpty(await views.ReadArchiveBatchAsync([pending.Base.Definition.Reference.Capture.CaptureId, Guid.NewGuid()], token)
            .ConfigureAwait(false));
    }

    private static async Task<int> CountArchiveQueryWorkAsync(
        SiloCatalogIndex index, IReadOnlyList<string> groups, CancellationToken token)
    {
        using var connection = await index.OpenConnectionAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = SiloCatalogIndex.VisibleArchiveRevisionsSql;
        command.Parameters.AddWithValue("$bases", JsonSerializer.Serialize(groups));
        const int sampleInterval = 100;
        var samples = 0;
        raw.sqlite3_progress_handler(connection.Handle, sampleInterval, _ => { samples++; return 0; }, null);
        try
        {
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                // Step every output row so the measurement includes the entire result.
            }
        }
        finally
        {
            raw.sqlite3_progress_handler(connection.Handle, 0, null, null);
        }
        return samples * sampleInterval;
    }

    internal static async Task<CenteredView> PublishCenteredViewAsync(
        SiloInstalledStorage storage, string rawIngressRoot, SqliteCenteredViews views, SiloTestPayloads payloads,
        DateTimeOffset now, string tag, CancellationToken token)
    {
        await new SqliteRawCaptureJournal(Path.Combine(rawIngressRoot, "journal", "raw-ingress.db"), 1)
            .InitializeAsync(token).ConfigureAwait(false);
        var stack = SiloTypedViews.Stack(tag);
        await storage.Publisher.StageAsync(new("product", $"view-evidence-{tag}", "r1", now, now, now,
            [.. stack.Products.Select(product => product.Member(payloads))], [], new([])), token).ConfigureAwait(false);
        var evidence = await storage.Publisher.PublishAsync($"view-evidence-{tag}", "r1", token).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, evidence.State);

        var view = await views.RegisterBaseAsync(stack.Definition, [], token).ConfigureAwait(false);
        var (_, status) = await views.PublishSiloChangesAsync(8, token).ConfigureAwait(false);
        Assert.IsNull(status);
        var publication = await storage.Index.ReadPublicationAsync(view.Base.BaseId, view.Revision.RevisionId, token)
            .ConfigureAwait(false);
        Assert.AreEqual("visible", publication?.State);
        return view;
    }

    private sealed class Hold
    {
        internal string? Key { get; set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldStore(ISiloObjectStore inner) : ISiloObjectStore
    {
        private Hold? _next;
        internal Hold HoldNext(string? key = null) => _next = new Hold { Key = key };
        public SiloStoreDescriptor Descriptor => inner.Descriptor;

        public async ValueTask<SiloOpenResult> OpenVersionAsync(string key, string versionId, CancellationToken cancellationToken)
        {
            if (_next is { } hold && (hold.Key is null || key == hold.Key))
            {
                _next = null;
                hold.Key = key;
                hold.Started.SetResult();
                await hold.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return await inner.OpenVersionAsync(key, versionId, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<string?> LocateCurrentVersionAsync(string key, CancellationToken cancellationToken) =>
            inner.LocateCurrentVersionAsync(key, cancellationToken);

        public ValueTask<SiloPutResult> PutCreateOnlyAsync(SiloPutRequest request, CancellationToken cancellationToken) =>
            inner.PutCreateOnlyAsync(request, cancellationToken);

        public IAsyncEnumerable<string> ListKeysAsync(string prefix, string? startAfter, CancellationToken cancellationToken) =>
            inner.ListKeysAsync(prefix, startAfter, cancellationToken);
    }
}
