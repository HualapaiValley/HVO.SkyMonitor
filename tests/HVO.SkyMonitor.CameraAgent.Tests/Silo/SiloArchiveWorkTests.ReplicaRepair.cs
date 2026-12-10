using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloArchiveWorkTests
{
    [TestMethod]
    [DataRow("prefix-journal", "archive-journal-version-pending")]
    [DataRow("publication-journal", "archive-journal-version-pending")]
    [DataRow("manifest", "archive-exact-version-pending")]
    [DataRow("member", "archive-exact-version-pending")]
    public async Task ExactReplicaMissAfterReconnectRequestsSourceHeadAndStillRequiresArchiveBytes(string kind, string reason)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var publication = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token)
            .ConfigureAwait(false);
        var position = kind == "prefix-journal" ? new SiloJournalPosition(1, 1) :
            (await source.State.ReadHeadAsync(token).ConfigureAwait(false)).Position!.Value;
        var commit = await source.State.ReadCommittedSegmentAsync(position, token).ConfigureAwait(false);
        Assert.IsNotNull(commit);
        var missing = kind switch
        {
            "manifest" => publication.Manifest.Locator,
            "member" => publication.Members.First(member => member.Required).Locator,
            _ => new SiloExactLocator(source.Binding.StoreId, source.Binding.Bucket, SiloObjectNamespace.SegmentKey(position), commit.VersionId)
        };
        fixture.Delete(missing);
        fixture.DisconnectKey = SiloArchiveStore.MarkerKey;
        store.AfterLanding = key =>
        {
            var version = store.Current(key)!;
            fixture.Put(key, version, store.Read(key, version));
        };
        var heads = new List<(string Key, string Version)>();
        store.ExactHeadObserved = (key, version) => heads.Add((key, version));
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);

        Assert.AreEqual("archive-unreachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).Reason);
        Assert.IsEmpty(heads);
        fixture.DisconnectKey = null;

        var pending = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.IsNull(pending.VerifiedCutoff);
        Assert.AreEqual(reason, kind == "prefix-journal" ? pending.Reason :
            (await worker.FindAsync(publication.GroupId, publication.RevisionId, token).ConfigureAwait(false))?.Reason);
        CollectionAssert.AreEqual(new[] { (missing.Key, missing.VersionId) }, heads);
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.HasCount(1, heads, "An exact miss shared by receipt and prefix must not multiply source HEADs.");

        // Deliver only the exact replica named by the HEAD, then let the ordinary verifier prove it.
        fixture.Replicate(store, missing);
        for (var attempt = 0; attempt < 3 && worker.Status.VerifiedCutoff is null; attempt++)
        {
            silo.Clock.Advance(TimeSpan.FromSeconds(2));
            await worker.RunCycleAsync(token).ConfigureAwait(false);
        }
        Assert.AreEqual("reachable", worker.Status.State);
        Assert.AreEqual(0L, worker.Status.BacklogCount);
        Assert.AreEqual(publication.GroupId, worker.Status.VerifiedCutoff?.GroupId);
    }

    [TestMethod]
    public async Task RepairHintsDeduplicateAndLimitSourceRequestsAcrossBatches()
    {
        var token = TestContext.CancellationToken;
        var clock = new ExposureTestTimeProvider(SiloHarness.Start);
        var repair = new SiloArchiveReplicaRepair(clock);
        var metadata = new RepairSourceMetadata((_, _) => ValueTask.FromResult<long?>(8));
        var replica = new SiloExactLocator("archive", "bucket", "key", "version");
        await repair.TriggerAsync(metadata, replica, token).ConfigureAwait(false);
        await repair.TriggerAsync(metadata, replica, token).ConfigureAwait(false);
        Assert.AreEqual(1L, repair.SuccessfulHeads);
        for (var number = 1; number <= 64; number++)
            await repair.TriggerAsync(metadata, replica with { VersionId = FormattableString.Invariant($"version-{number}") }, token)
                .ConfigureAwait(false);
        Assert.AreEqual(64L, repair.SuccessfulHeads);

        clock.Advance(TimeSpan.FromSeconds(2));
        await repair.TriggerAsync(metadata, replica, token).ConfigureAwait(false);
        Assert.AreEqual(65L, repair.SuccessfulHeads);
    }

    [TestMethod]
    public async Task RepairHintsBackOffOnSourceFailureAndPreserveCancellation()
    {
        var token = TestContext.CancellationToken;
        var clock = new ExposureTestTimeProvider(SiloHarness.Start);
        var repair = new SiloArchiveReplicaRepair(clock);
        var replica = new SiloExactLocator("archive", "bucket", "key", "version");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var metadata = new RepairSourceMetadata(async (version, request) =>
        {
            if (version == replica.VersionId)
                throw new SiloStoreUnavailableException("local", "HEAD", writeMayHaveLanded: false);
            await cancellation.CancelAsync().ConfigureAwait(false);
            request.ThrowIfCancellationRequested();
            return null;
        });
        await repair.TriggerAsync(metadata, replica, token).ConfigureAwait(false);
        await repair.TriggerAsync(metadata, replica with { VersionId = "another-version" }, token).ConfigureAwait(false);
        Assert.IsFalse(cancellation.IsCancellationRequested);
        Assert.AreEqual(0L, repair.SuccessfulHeads);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            repair.TriggerAsync(metadata, replica with { VersionId = "another-version" }, cancellation.Token).AsTask())
            .ConfigureAwait(false);
    }

    [TestMethod]
    public async Task RepairHintsTimeOutAfterOneSecondAndBackOffUntilTheNextWindow()
    {
        var token = TestContext.CancellationToken;
        var clock = new FakeTimeProvider(SiloHarness.Start);
        var repair = new SiloArchiveReplicaRepair(clock);
        var replica = new SiloExactLocator("archive", "bucket", "key", "version");
        var nextReplica = replica with { VersionId = "another-version" };
        CancellationToken requestToken = default;
        var metadata = new RepairSourceMetadata(async (version, request) =>
        {
            if (version == replica.VersionId)
            {
                requestToken = request;
                await Task.Delay(Timeout.InfiniteTimeSpan, request).ConfigureAwait(false);
            }
            return 8;
        });

        var pending = repair.TriggerAsync(metadata, replica, token);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.IsFalse(requestToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(requestToken.IsCancellationRequested);
        await pending.ConfigureAwait(false);

        await repair.TriggerAsync(metadata, nextReplica, token).ConfigureAwait(false);
        Assert.AreEqual(0L, repair.SuccessfulHeads);
        clock.Advance(TimeSpan.FromSeconds(1));
        await repair.TriggerAsync(metadata, nextReplica, token).ConfigureAwait(false);
        Assert.AreEqual(1L, repair.SuccessfulHeads);
    }

    private sealed class RepairSourceMetadata(Func<string, CancellationToken, ValueTask<long?>> head) : ISiloVersionMetadata
    {
        public ValueTask<long?> ReadVersionLengthAsync(string key, string versionId, CancellationToken cancellationToken) =>
            head(versionId, cancellationToken);
    }
}
