using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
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

        // Live read succeeds.
        var live = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(live);
        Assert.AreEqual(published.Revision.RevisionId, live.Revision.RevisionId);

        // In-flight ReadRevisionAsync drains cleanly across concurrent storage.Dispose(), keeping the root locked until it returns.
        var hold = store.HoldNext();
        var inFlight = views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).AsTask();
        await hold.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        try
        {
            storage.Dispose();
            AssertRootHeld(root);
            Assert.IsFalse(storage.BindingVerified);

            // Late post-dispose reads return cleanly without ObjectDisposedException.
            Assert.IsNull(await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token)
                .ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadArchiveAsync(published.Base.Definition.Reference.Capture.CaptureId, token)
                .ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadRevisionsAsync(published.Base.BaseId, 0, 16, token).ConfigureAwait(false));
            Assert.IsEmpty(await views.ReadLiveHistoryAsync(published.Base.BaseId, 0, 16, token).ConfigureAwait(false));
            Assert.IsNull(await views.ReadBaseAsync(published.Base.BaseId, token).ConfigureAwait(false));
            Assert.IsNull(await views.ReadCurrentAsync(published.Base.Definition.Stream, token).ConfigureAwait(false));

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
