using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Microsoft.Extensions.Configuration;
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
