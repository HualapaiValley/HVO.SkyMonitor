using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloArchiveWorkTests
{
    [TestMethod]
    public async Task BackgroundPacingIsBoundedAndCancelableDuringSaturatedRestores()
    {
        var clock = new FakeTimeProvider();
        var token = TestContext.CancellationToken;
        var saturated = SiloArchiveWorker.RestoreReadLimit - 1;
        Assert.IsTrue(SiloArchiveWorker.PaceArchiveVerificationAsync(saturated - 1, clock, token).IsCompletedSuccessfully);
        var wait = SiloArchiveWorker.PaceArchiveVerificationAsync(saturated, clock, token);
        clock.Advance(TimeSpan.FromMilliseconds(99));
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await wait.ConfigureAwait(false);

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait = SiloArchiveWorker.PaceArchiveVerificationAsync(saturated, clock, stopping.Token);
        await stopping.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait).ConfigureAwait(false);
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(150_000, CooperativeCancellation = true)]
    public async Task HostedWorkerDrains243ReceiptsDuringLiveCapture()
    {
        const int initialBacklog = 243;
        const int publicationsPerInterval = 30;
        var interval = TimeSpan.FromSeconds(20);
        var gate = TimeSpan.FromSeconds(300);
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new ExposureTestTimeProvider(SiloHarness.Start, autoAdvance: true);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);

        // Once connected, the fixture makes each exact version available as local writes land.
        store.AfterLanding = key =>
        {
            var version = store.Current(key)!;
            fixture.Put(key, version, store.Read(key, version));
        };

        var published = 0;
        await PublishAsync(initialBacklog, token).ConfigureAwait(false);
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        await index.InitializeAsync(token).ConfigureAwait(false);
        await index.DiscoverAsync(source.Index, initialBacklog, token).ConfigureAwait(false);
        Assert.AreEqual((long)initialBacklog, (await index.ReadBacklogAsync(token).ConfigureAwait(false)).Count);

        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);
        var nextCapture = interval;
        // Schedule live publications between archive batches. Doing durable writes in the fake
        // HTTP handler counts their wall-clock duration against the archive's 10-second deadline.
        await worker.RunLoopAsync(token, async batchToken =>
        {
            // Each verification batch consumes half a simulated second. The real hosted loop
            // additionally pays for any idle/fault waits it chooses on the same clock.
            clock.Advance(TimeSpan.FromMilliseconds(500));
            var now = clock.GetUtcNow();
            var elapsed = now - SiloHarness.Start;
            while (elapsed >= nextCapture)
            {
                TestContext.WriteLine($"At {elapsed.TotalSeconds:F1}s, {worker.Status.State}/{worker.Status.Reason}, " +
                    $"{worker.Status.BacklogCount} outstanding, {clock.TimersCreated} waits, {published} published.");
                await PublishAsync(publicationsPerInterval, batchToken).ConfigureAwait(false);
                nextCapture += interval;
            }
            var observed = worker.Status;
            if (elapsed < gate && (elapsed < interval * 2 || observed is not { State: "reachable", BacklogCount: 0 } ||
                observed.VerifiedCutoff?.GroupId != SiloDrafts.CaptureGroup(published)))
            {
                return true;
            }
            TestContext.WriteLine($"Archive status {observed.State}, {observed.BacklogCount} outstanding after {elapsed.TotalSeconds:F1}s, " +
                $"{published - initialBacklog} live publications.");
            Assert.IsGreaterThanOrEqualTo(initialBacklog + 2 * publicationsPerInterval, published);
            Assert.IsLessThan(TimeSpan.FromSeconds(240), elapsed);
            Assert.AreEqual("reachable", observed.State);
            Assert.AreEqual(0L, observed.BacklogCount);
            Assert.AreEqual(SiloDrafts.CaptureGroup(published), observed.VerifiedCutoff?.GroupId);
            return false;
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        async Task PublishAsync(int count, CancellationToken cancellationToken)
        {
            for (var i = 0; i < count; i++)
            {
                var draft = SiloDrafts.Capture(silo.Payloads, ++published);
                await source.Publisher.StageAsync(draft, cancellationToken).ConfigureAwait(false);
                var outcome = await source.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, cancellationToken).ConfigureAwait(false);
                Assert.AreEqual(SiloStagedState.Visible, outcome.State);
            }
        }
    }

    [TestMethod]
    [DataRow(4, 5, new[] { 4, 5, 3, 6 }, DisplayName = "Both queues have work beyond their share")]
    [DataRow(1, 8, new[] { 1, 2, 3, 4 }, DisplayName = "Fresh publications fill spare retry slots")]
    [DataRow(8, 1, new[] { 8, 9, 7, 1 }, DisplayName = "Retries fill spare fresh slots")]
    public async Task RetryAndFreshQueuesShareBatchCapacity(int retryCount, int freshCount, int[] expected)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var index = new SiloArchiveIndex(Path.Combine(silo.RootPath, "archive.db"), Marker(silo.Binding));
        await index.InitializeAsync(token).ConfigureAwait(false);
        for (var i = 1; i <= retryCount + freshCount + 1; i++)
            await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, i)).ConfigureAwait(false);
        await index.DiscoverAsync(silo.Index, 20, token).ConfigureAwait(false);
        var now = silo.Clock.GetUtcNow();
        var work = await index.ReadDueAsync(now, 20, token).ConfigureAwait(false);
        for (var i = 0; i < retryCount; i++)
        {
            var due = now.AddSeconds(i == retryCount - 1 ? -2 : i == retryCount - 2 ? -1 : 0);
            await index.CompleteAttemptAsync(work[i], "pending", "archive-exact-version-pending", due, null, now, false, token)
                .ConfigureAwait(false);
        }
        await index.CompleteAttemptAsync(work[^1], "pending", "archive-exact-version-pending", now.AddSeconds(1), null, now, false, token)
            .ConfigureAwait(false);

        var dueBatch = await index.ReadDueAsync(now, 4, token).ConfigureAwait(false);
        CollectionAssert.AreEqual(expected.Select(SiloDrafts.CaptureGroup).ToArray(),
            dueBatch.Select(row => row.Publication.GroupId).ToArray());
    }

    [TestMethod]
    public async Task DueReceiptSettlesInFirstBatchWithFreshWorkAfterRestart()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var first = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();

        using (var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance))
        {
            var initial = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual(1L, initial.BacklogCount);
            Assert.AreEqual("archive-journal-version-pending", (await worker.FindAsync(first.GroupId, first.RevisionId, token)
                .ConfigureAwait(false))?.Reason);
        }
        var head = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
        using var restarted = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        await restarted.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("pending", (await restarted.FindAsync(first.GroupId, first.RevisionId, token).ConfigureAwait(false))?.State);
        Assert.AreEqual(head, await source.State.ReadHeadAsync(token).ConfigureAwait(false));

        silo.Clock.Advance(TimeSpan.FromSeconds(2));
        for (var i = 2; i <= 7; i++)
            await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, i), token).ConfigureAwait(false);
        await restarted.RunCycleAsync(token).ConfigureAwait(false);
        var settled = await restarted.FindAsync(first.GroupId, first.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(settled);
        Assert.AreEqual("reachable", settled.State);
        Assert.AreEqual(head.Sequence, settled.Receipt?.ReceiptSequence);
        Assert.AreEqual(head.VersionId, settled.Receipt?.ReceiptVersionId);
        Assert.AreEqual(head.Sha256, settled.Receipt?.ReceiptSha256);
        var receiptCount = store.Keys(SiloObjectNamespace.JournalPrefix)
            .SelectMany(key => SiloJson.ReadSegment(store.Read(key, store.Current(key)!), key).Records)
            .OfType<SiloArchiveReceiptRecord>().Count(record => record.GroupId == first.GroupId);
        Assert.AreEqual(1, receiptCount);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Missing exact version")]
    [DataRow(true, DisplayName = "Corrupt exact version")]
    public async Task HostedWorkerBacksOffAtFirstUnprovedPrefixSegment(bool corrupt)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new SignalingTimeProvider(SiloHarness.Start);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var first = await source.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(first);
        fixture.Replicate(store, first);
        var lastProved = first;
        for (var i = 2; i <= 17; i++)
        {
            lastProved = await source.ArchiveJournal.AppendAsync([new SiloPinRecord($"earlier-{i}", "group", "capture-1", "r1", true, "test")],
                $"fixture-prefix-{i}", token).ConfigureAwait(false);
            fixture.Replicate(store, lastProved);
        }
        var gap = await source.ArchiveJournal.AppendAsync([new SiloPinRecord("pin-1", "group", "capture-1", "r1", true, "test")],
            "fixture-prefix-missing", token).ConfigureAwait(false);
        var last = await source.ArchiveJournal.AppendAsync([new SiloPinRecord("pin-2", "group", "capture-2", "r1", true, "test")],
            "fixture-prefix-last", token).ConfigureAwait(false);
        var gapKey = SiloObjectNamespace.SegmentKey(gap.Position);
        var lastKey = SiloObjectNamespace.SegmentKey(last.Position);
        if (corrupt) fixture.Put(gapKey, gap.VersionId, "corrupt segment"u8.ToArray());
        fixture.Replicate(store, last);

        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            if (!corrupt)
                Assert.AreEqual(TimeSpan.FromSeconds(1), await clock.WaitForTimerAsync().ConfigureAwait(false),
                    "A missing replica schedules the source HEAD timeout before the worker schedules its next poll.");
            Assert.AreEqual(TimeSpan.FromSeconds(corrupt ? 4 : 2), await clock.WaitForTimerAsync().ConfigureAwait(false));
            Assert.AreEqual(corrupt ? "failed" : "pending", worker.Status.State);
            Assert.AreEqual(corrupt ? "archive-journal-digest-mismatch" : "archive-journal-version-pending", worker.Status.Reason);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        Assert.AreEqual((lastProved.Position, lastProved.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
        fixture.Replicate(store, gap);
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual(1, fixture.Gets(gapKey));
        Assert.AreEqual(0, fixture.Gets(lastKey));
        Assert.AreEqual((lastProved.Position, lastProved.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual("reachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(2, fixture.Gets(gapKey));
        Assert.AreEqual(1, fixture.Gets(lastKey));
        Assert.AreEqual((last.Position, last.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task JournalReplicaArrivingAt255SecondsUnblocksTheContiguousPrefix()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var first = await source.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(first);
        var next = await source.ArchiveJournal.AppendAsync(
            [new SiloPinRecord("later-pin", "group", "capture-1", "r1", true, "test")], "later-pin", token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var firstKey = SiloObjectNamespace.SegmentKey(first.Position);
        var nextKey = SiloObjectNamespace.SegmentKey(next.Position);
        fixture.Put(firstKey, "wrong-version", store.Read(firstKey, first.VersionId));
        fixture.Replicate(store, next);
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);

        var gets = await RunThroughRepeatedMissesAsync(worker, silo.Clock, fixture, firstKey, token).ConfigureAwait(false);
        Assert.AreEqual("archive-journal-version-pending", worker.Status.Reason);
        Assert.AreEqual(0L, worker.Status.BacklogCount);
        Assert.AreEqual(0, fixture.Gets(nextKey));
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        Assert.AreEqual(default, (await index.ReadPrefixAsync(token).ConfigureAwait(false)).Position);

        silo.Clock.Advance(TimeSpan.FromSeconds(1)); // +255 s: replication finally delivers the exact version.
        fixture.Replicate(store, first);
        silo.Clock.Advance(TimeSpan.FromSeconds(14));
        Assert.AreEqual("blocked", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(gets, fixture.Gets(firstKey));
        Assert.AreEqual(0, fixture.Gets(nextKey));

        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual("reachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(gets + 1, fixture.Gets(firstKey));
        Assert.AreEqual(1, fixture.Gets(nextKey));
        Assert.AreEqual((next.Position, next.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task CheckpointReplicaArrivingAt255SecondsUnblocksTheContiguousPrefix()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var genesis = await source.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(genesis);
        var key = SiloObjectNamespace.CheckpointKey(genesis.Position);
        var bytes = SiloArchiveFixture.Payload;
        var locator = store.Locator(key, store.Plant(key, bytes));
        var anchor = new SiloAnchorRecord(locator, bytes.LongLength, SiloHash.Sha256(bytes), genesis.Position, genesis.Sha256);
        var anchored = await source.ArchiveJournal.AppendAsync([anchor], "checkpoint-fixture", token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);

        var gets = await RunThroughRepeatedMissesAsync(worker, silo.Clock, fixture, key, token).ConfigureAwait(false);
        Assert.AreEqual("archive-checkpoint-not-verified", worker.Status.Reason);
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        Assert.AreEqual((genesis.Position, genesis.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));

        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        fixture.Replicate(store, locator);
        silo.Clock.Advance(TimeSpan.FromSeconds(14));
        Assert.AreEqual("blocked", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(gets, fixture.Gets(key));
        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual("reachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(gets + 1, fixture.Gets(key));
        Assert.AreEqual((anchored.Position, anchored.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("manifest", DisplayName = "Missing exact manifest")]
    [DataRow("member", DisplayName = "Missing exact required member")]
    [DataRow("retention", DisplayName = "Missing exact retention metadata")]
    public async Task PublicationReplicaArrivingAt255SecondsUnblocksReceiptWithFreshWork(string missingPart)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var first = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var missing = missingPart == "member" ? first.Members.First(member => member.Required).Locator : first.Manifest.Locator;
        var missingRetention = missingPart == "retention";
        if (missingRetention)
            fixture.MissingRetentionKey = missing.Key;
        else
        {
            fixture.Delete(missing);
            fixture.Put(missing.Key, "wrong-version", store.Read(missing.Key, missing.VersionId));
        }
        store.AfterLanding = key =>
        {
            var version = store.Current(key)!;
            fixture.Put(key, version, store.Read(key, version));
        };
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);

        var gets = await RunThroughRepeatedMissesAsync(worker, silo.Clock, fixture, missing.Key, token).ConfigureAwait(false);
        Assert.AreEqual(1L, worker.Status.BacklogCount);
        Assert.IsNull(worker.Status.VerifiedCutoff);
        var deferred = await worker.FindAsync(first.GroupId, first.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(deferred);
        Assert.AreEqual(missingRetention ? "archive-retention-version-pending" : "archive-exact-version-pending", deferred.Reason);
        Assert.IsNull(deferred.Receipt);

        silo.Clock.Advance(TimeSpan.FromSeconds(1)); // +255 s: the replica and new work arrive together.
        fixture.Replicate(store, missing);
        fixture.MissingRetentionKey = null;
        var fresh = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 2), token).ConfigureAwait(false);
        var blocked = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("blocked", blocked.State);
        Assert.AreEqual(1L, blocked.BacklogCount);
        Assert.AreEqual(fresh.GroupId, blocked.LatestVerifiedReceipt?.GroupId);
        Assert.IsNull(blocked.VerifiedCutoff);
        Assert.AreEqual(gets, fixture.Gets(missing.Key));

        silo.Clock.Advance(TimeSpan.FromSeconds(14));
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual(gets, fixture.Gets(missing.Key));
        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        var settled = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("reachable", settled.State);
        Assert.AreEqual(0L, settled.BacklogCount);
        Assert.AreEqual(gets + 1, fixture.Gets(missing.Key));
        Assert.IsNotNull((await worker.FindAsync(first.GroupId, first.RevisionId, token).ConfigureAwait(false))?.Receipt);
        Assert.AreEqual(fresh.GroupId, settled.VerifiedCutoff?.GroupId);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Expired optional copy invalidates the old receipt")]
    [DataRow(false, DisplayName = "Old receipt supports the cutoff while an optional copy is added")]
    public async Task ReplacementReceiptReplicaArrivingAt255SecondsRefreshesTheCutoff(bool expireCopy)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1, rawRequired: false);
        var publication = await PublishInstalledAsync(source, store, fixture, draft, token, replicateMembers: expireCopy).ConfigureAwait(false);
        if (!expireCopy)
            fixture.Replicate(store, publication.Members.Single(member => member.Required).Locator);
        var optional = publication.Members.Single(member => !member.Required).Locator;
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
        silo.Clock.Advance(TimeSpan.FromSeconds(2));
        var original = (await worker.RunCycleAsync(token).ConfigureAwait(false)).VerifiedCutoff;
        Assert.IsNotNull(original);

        silo.Clock.Advance(TimeSpan.FromDays(1));
        var refreshStarted = silo.Clock.GetUtcNow();
        if (expireCopy)
        {
            fixture.WriteExpiry(optional, refreshStarted);
            fixture.Delete(optional);
        }
        else
            fixture.Replicate(store, optional);

        await RunThroughRepeatedMissesAsync(worker, silo.Clock, fixture, publication.Manifest.Locator.Key, token).ConfigureAwait(false);
        var waiting = await worker.FindAsync(publication.GroupId, publication.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(waiting);
        Assert.AreEqual(expireCopy ? "pending" : "reachable", waiting.State);
        Assert.AreEqual(expireCopy ? "archive-receipt-refresh-pending" : null, waiting.Reason);
        Assert.AreEqual(expireCopy ? 1L : 0L, worker.Status.BacklogCount);
        Assert.AreEqual(expireCopy ? null : original.ReceiptSha256, worker.Status.VerifiedCutoff?.ReceiptSha256);
        var head = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        var replacement = await source.State.ReadCommittedSegmentAsync(new(head.Generation, head.Sequence), token).ConfigureAwait(false);
        Assert.IsNotNull(replacement);
        Assert.AreNotEqual(original.ReceiptSha256, replacement.Sha256);

        silo.Clock.Advance(TimeSpan.FromSeconds(1)); // +255 s: release the replacement journal to replication.
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
        silo.Clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunCycleAsync(token).ConfigureAwait(false); // +270 s: the prefix catches up after the receipt attempt.
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        Assert.AreEqual((replacement.Position, replacement.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));

        silo.Clock.Advance(TimeSpan.FromSeconds(16));
        var settled = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual(TimeSpan.FromSeconds(286), silo.Clock.GetUtcNow() - refreshStarted);
        Assert.AreEqual("reachable", settled.State);
        Assert.AreEqual(0L, settled.BacklogCount);
        Assert.AreEqual(replacement.Sha256, settled.VerifiedCutoff?.ReceiptSha256);
    }

    private static async Task<int> RunThroughRepeatedMissesAsync(SiloArchiveWorker worker, SiloTestClock clock,
        SiloArchiveFixture fixture, string key, CancellationToken token)
    {
        // This visits every old exponential deadline and every new 16-second deadline through +254 s.
        var startedAt = clock.GetUtcNow();
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        foreach (var delay in new[] { 2, 4, 8 })
        {
            clock.Advance(TimeSpan.FromSeconds(delay));
            await worker.RunCycleAsync(token).ConfigureAwait(false);
        }
        for (var elapsed = 30; elapsed < 254; elapsed += 16)
        {
            clock.Advance(TimeSpan.FromSeconds(16));
            await worker.RunCycleAsync(token).ConfigureAwait(false);
        }
        var previousGets = fixture.Gets(key);
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.AreEqual(startedAt.AddSeconds(254), clock.GetUtcNow());
        Assert.AreEqual("blocked", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(previousGets + 1, fixture.Gets(key));
        return fixture.Gets(key);
    }

    [TestMethod]
    public async Task HostedWorkerLeavesDisconnectedPrefixDueAtTheNextPoll()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new SignalingTimeProvider(SiloHarness.Start);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        // Leave one fresh receipt due after a productive batch so the prefix outage must suppress an immediate retry.
        for (var capture = 1; capture <= 5; capture++)
            await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, capture), token).ConfigureAwait(false);
        store.AfterLanding = landed =>
        {
            var version = store.Current(landed)!;
            fixture.Put(landed, version, store.Read(landed, version));
        };
        var key = SiloObjectNamespace.SegmentKey(new(1, 1));
        fixture.DisconnectKey = key;
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);

        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            Assert.AreEqual(TimeSpan.FromSeconds(4), await clock.WaitForTimerAsync().ConfigureAwait(false));
            Assert.AreEqual("blocked", worker.Status.State);
            Assert.AreEqual("archive-unreachable", worker.Status.Reason);
            Assert.AreEqual(1L, worker.Status.BacklogCount);
            Assert.IsNull(worker.Status.VerifiedCutoff);
            Assert.AreEqual(1, fixture.Gets(SiloArchiveStore.MarkerKey));
            Assert.IsGreaterThan(0, fixture.Gets(key));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // The hosted loop yielded to its timer, and a manual cycle at the same fake time can retry the segment.
        fixture.DisconnectKey = null;
        var recovered = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("reachable", recovered.State);
        Assert.AreEqual(0L, recovered.BacklogCount);
        Assert.AreEqual(SiloDrafts.CaptureGroup(5), recovered.VerifiedCutoff?.GroupId);
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        var head = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        Assert.AreEqual((head.Position, head.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Archive server fault resumes after reconnect")]
    [DataRow(true, DisplayName = "Integrity failure keeps its backoff across reconnect")]
    public async Task HostedWorkerPreservesFaultBackoffAndResumesUnavailableWorkOnReconnect(bool corrupt)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new SignalingTimeProvider(SiloHarness.Start);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var publication = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var head = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        var segment = await source.State.ReadCommittedSegmentAsync(new(head.Generation, head.Sequence), token).ConfigureAwait(false);
        Assert.IsNotNull(segment);
        var key = SiloObjectNamespace.SegmentKey(segment.Position);
        if (corrupt)
            fixture.Put(key, segment.VersionId, "corrupt journal"u8.ToArray());
        else
            fixture.UnavailableKey = key;
        store.AfterLanding = landed =>
        {
            var version = store.Current(landed)!;
            fixture.Put(landed, version, store.Read(landed, version));
        };
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);

        var faultState = corrupt ? "failed" : "blocked";
        var gets = 0;
        foreach (var delay in new[] { 2, 4, 8, 16, 32, 64, 128, 256 })
        {
            Assert.AreEqual(faultState, (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
            gets += 2; // The publication and the next prefix segment both depend on this exact journal version.
            Assert.AreEqual(gets, fixture.Gets(key));
            var publicationState = await worker.FindAsync(publication.GroupId, publication.RevisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(publicationState);
            Assert.AreEqual(faultState, publicationState.State);
            Assert.IsNull(publicationState.Receipt);
            clock.Advance(TimeSpan.FromSeconds(delay == 256 ? 1 : delay - 1));
            Assert.AreEqual(faultState, (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
            Assert.AreEqual(gets, fixture.Gets(key));
            if (delay == 256) break;
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // Both paths backed off at +254 s. Make the exact journal version readable during a profile outage.
        Assert.AreEqual(SiloHarness.Start.AddSeconds(255), clock.GetUtcNow());
        fixture.Replicate(store, segment);
        fixture.UnavailableKey = SiloArchiveStore.MarkerKey;
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            var firstPoll = await clock.WaitForTimerAsync().ConfigureAwait(false);
            Assert.AreEqual(TimeSpan.FromSeconds(4), firstPoll);
            Assert.AreEqual("archive-unreachable", worker.Status.Reason);
            Assert.AreEqual(gets, fixture.Gets(key));

            clock.Advance(firstPoll);
            var reconnectPoll = await clock.WaitForTimerAsync().ConfigureAwait(false);
            Assert.AreEqual(TimeSpan.FromSeconds(8), reconnectPoll);
            Assert.AreEqual("archive-unreachable", worker.Status.Reason);
            Assert.AreEqual(gets, fixture.Gets(key));

            fixture.UnavailableKey = null;
            clock.Advance(reconnectPoll);
            await clock.WaitForTimerAsync().ConfigureAwait(false);
            Assert.AreEqual(SiloHarness.Start.AddSeconds(267), clock.GetUtcNow());
            Assert.AreEqual(corrupt ? "failed" : "reachable", worker.Status.State);
            // Publication verification, receipt readback and prefix advancement each read the segment.
            Assert.AreEqual(corrupt ? gets : gets + 3, fixture.Gets(key));
            Assert.AreEqual(corrupt ? null : publication.GroupId, worker.Status.VerifiedCutoff?.GroupId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow("blocked", "archive-exact-version-pending", false)]
    [DataRow("pending", "archive-receipt-refresh-pending", false)]
    [DataRow("reachable", null, false)]
    [DataRow("reachable", null, true)]
    public async Task OpeningOldWorkIndexClampsReplicaRetriesAndPreservesSettledRechecks(string state, string? reason, bool settled)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var publication = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using (var initialWorker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance))
        {
            await initialWorker.RunCycleAsync(token).ConfigureAwait(false);
            await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
            silo.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.AreEqual("reachable", (await initialWorker.RunCycleAsync(token).ConfigureAwait(false)).State);
        }

        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        var now = silo.Clock.GetUtcNow();
        var work = (await index.ReadDueAsync(now.AddDays(1), 4, token).ConfigureAwait(false)).Single();
        Assert.IsNotNull(work.Receipt);
        await index.CompleteAttemptAsync(work, state, reason, settled ? now.AddDays(1) : now.AddSeconds(256), null, now, settled, token)
            .ConfigureAwait(false);

        var reads = fixture.Gets(publication.Manifest.Locator.Key);
        using var restarted = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        var status = await restarted.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual(state, status.State);
        Assert.AreEqual(reads, fixture.Gets(publication.Manifest.Locator.Key));
        var deadline = settled ? now.AddDays(1) : now.AddSeconds(16);
        Assert.HasCount(0, await index.ReadDueAsync(deadline.AddTicks(-1), 4, token).ConfigureAwait(false));
        var due = (await index.ReadDueAsync(deadline, 4, token).ConfigureAwait(false)).Single();
        Assert.AreEqual(work.Publication, due.Publication);
        Assert.AreEqual(settled ? 0 : 1, due.Attempts);
        Assert.AreEqual(work.Receipt, due.Receipt);
    }

    [TestMethod]
    public async Task SegmentCountSpansGenerationsAndExcludesThePrefix()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var first = new SiloJournalPosition(1, 1);
        var record = new SiloPinRecord("pin-1", "group", "capture-1", "r1", true, "test");
        var end = await silo.Journal.AppendAsync([record], "count-generation-1-tail", token).ConfigureAwait(false);
        var opening = await silo.Journal.OpenGenerationAsync(
            new(3, "restore", 2, new Dictionary<string, long> { ["capture-sequence"] = 3L << 40 }, end.Position, end.Sha256),
            token).ConfigureAwait(false);
        var tail = await silo.Journal.AppendAsync([record with { PinId = "pin-2" }], "count-generation-3-tail", token).ConfigureAwait(false);

        Assert.AreEqual(new SiloJournalPosition(1, 2), end.Position);
        Assert.AreEqual(new SiloJournalPosition(3, 1), opening.Position);
        Assert.AreEqual(new SiloJournalPosition(3, 2), tail.Position);
        Assert.AreEqual(2L, await silo.State.CountSegmentsBetweenAsync(first, opening.Position, token).ConfigureAwait(false));
        Assert.AreEqual(3L, await silo.State.CountSegmentsBetweenAsync(first, tail.Position, token).ConfigureAwait(false));
        Assert.AreEqual(4L, await silo.State.CountSegmentsBetweenAsync(default, tail.Position, token).ConfigureAwait(false));
    }

    [TestMethod]
    [DoNotParallelize]
    public Task PrefixLagReadFailurePreservesVerificationStateAndRecovers() =>
        VerifyPrefixReadFailureAsync(schemaDrift: false);

    [TestMethod]
    [DoNotParallelize]
    public Task PrefixVerificationRefusesPublicationSchemaDriftAndRecoversFromCleanCopy() =>
        VerifyPrefixReadFailureAsync(schemaDrift: true);

    private async Task VerifyPrefixReadFailureAsync(bool schemaDrift)
    {
        const string lagName = "camera_agent.silo.archive.prefix.lag";
        const string misses = "camera_agent.silo.archive.exact_version.misses";
        const int gaugeReadUnavailable = 7394;
        long? lag = null;
        Action? onJournalMiss = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == CaptureProcessingTelemetry.MeterName && instrument.Name is lagName or misses)
                    meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == lagName) lag = value;
            else if (tags is [{ Key: "kind", Value: "journal" }]) onJournalMiss?.Invoke();
        });
        listener.Start();

        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        await ReplicateJournalAsync(source, store, fixture, token).ConfigureAwait(false);
        var first = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        var opening = await source.ArchiveJournal.OpenGenerationAsync(
            new(3, "restore", 2, new Dictionary<string, long> { ["capture-sequence"] = 3L << 40 }, first.Position, first.Sha256),
            token).ConfigureAwait(false);
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        var logger = new OrbitalTestLogger<SiloArchiveWorker>();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, logger);
        var pending = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("pending", pending.State);
        Assert.AreEqual("archive-journal-version-pending", pending.Reason);
        Assert.AreEqual(1L, ReadLag());
        Assert.DoesNotContain(gaugeReadUnavailable, logger.EventIds);

        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        var prefix = await index.ReadPrefixAsync(token).ConfigureAwait(false);
        Assert.AreEqual(first.Position, prefix.Position);
        Assert.AreEqual(first.Sha256, prefix.Sha256);
        var path = source.State.Path;
        var root = source.PhysicalState.Path;
        var clean = SiloDatabaseOwnershipTests.Capture(root);
        if (schemaDrift)
        {
            // The worker reopens the writer head after profile verification, even on a deferred retry.
            Dictionary<string, byte[]>? drifted = null;
            fixture.BeforeProfileCheckAsync = async requestToken =>
            {
                await SiloDatabaseOwnershipTests.ExecuteAsync(path,
                    "ALTER TABLE journal_operations RENAME TO unavailable_operations;", requestToken).ConfigureAwait(false);
                drifted = SiloDatabaseOwnershipTests.Capture(root);
            };
            try
            {
                var failed = await worker.RunCycleAsync(token).ConfigureAwait(false);
                Assert.IsNotNull(drifted);
                Assert.AreEqual("failed", failed.State);
                Assert.AreEqual("archive-configuration-or-evidence-invalid", failed.Reason);
                Assert.AreEqual(1L, ReadLag());
                Assert.AreEqual(prefix, await index.ReadPrefixAsync(token).ConfigureAwait(false));
                var refusal = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(
                    () => source.State.ReadHeadAsync(token).AsTask()).ConfigureAwait(false);
                Assert.AreEqual("a drifted schema", refusal.Found);
                SiloDatabaseOwnershipTests.AssertUnchanged(root, drifted);
            }
            finally
            {
                fixture.BeforeProfileCheckAsync = null;
            }

            // Only this quiescent disposable fixture is restored. Keep the drifted image separate.
            var copy = Path.Combine(silo.RootPath, "clean.db");
            await File.WriteAllBytesAsync(copy, clean[path], token).ConfigureAwait(false);
            using (SiloFileLease.Replace(path))
            {
                foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                {
                    Assert.IsFalse(clean.ContainsKey(path + suffix));
                    Assert.IsFalse(File.Exists(path + suffix));
                }
                File.Move(path, Path.Combine(silo.RootPath, "drifted.db"));
                File.Move(copy, path);
            }
        }
        else
        {
            // A missing journal version is reported synchronously after both head reads.
            // Reserve the valid file then, so only the cross-generation gauge read is busy.
            SiloFileLease? busy = null;
            onJournalMiss = () => busy ??= SiloFileLease.Replace(path);
            try
            {
                silo.Clock.Advance(TimeSpan.FromSeconds(2));
                Assert.AreEqual(pending, await worker.RunCycleAsync(token).ConfigureAwait(false));
                Assert.Contains(gaugeReadUnavailable, logger.EventIds);
                Assert.IsNotNull(busy);
                await Assert.ThrowsExactlyAsync<IOException>(() =>
                    source.State.CountSegmentsBetweenAsync(prefix.Position, opening.Position, token).AsTask()).ConfigureAwait(false);
                Assert.AreEqual(1L, ReadLag(), "A transient read failure keeps the last good sample.");
            }
            finally
            {
                onJournalMiss = null;
                busy?.Dispose();
            }
        }

        SiloDatabaseOwnershipTests.AssertUnchanged(root, clean);
        Assert.AreEqual(prefix, await index.ReadPrefixAsync(token).ConfigureAwait(false));
        Assert.AreEqual(1L, await source.State.CountSegmentsBetweenAsync(prefix.Position, opening.Position, token).ConfigureAwait(false));
        fixture.Replicate(store, opening);
        silo.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.AreEqual("reachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        Assert.AreEqual(0L, ReadLag());
        Assert.AreEqual((opening.Position, opening.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));

        long? ReadLag()
        {
            lag = null;
            listener.RecordObservableInstruments();
            return lag;
        }
    }

    [TestMethod]
    [DataRow("blocked")]
    [DataRow("failed")]
    public async Task HostedWorkerChecksNewReceiptsWhileAnOlderRowIsParked(string fault)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new SignalingTimeProvider(SiloHarness.Start);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        var first = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 1), token).ConfigureAwait(false);
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        await index.InitializeAsync(token).ConfigureAwait(false);
        await index.DiscoverAsync(source.Index, 4, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var parked = (await index.ReadDueAsync(now, 4, token).ConfigureAwait(false)).Single();
        var retryAt = now.AddMinutes(4);
        await index.CompleteAttemptAsync(parked, fault, "test-parked", retryAt, null, now, false, token).ConfigureAwait(false);
        store.AfterLanding = key =>
        {
            var version = store.Current(key)!;
            fixture.Put(key, version, store.Read(key, version));
        };

        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            // Drive five idle batches, by which point unbounded fault polling slept for 64 seconds.
            for (var batch = 0; batch < 4; batch++)
            {
                var delay = await clock.WaitForTimerAsync().ConfigureAwait(false);
                Assert.IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(2), delay);
                Assert.AreEqual(fault, worker.Status.State);
                clock.Advance(delay);
            }
            var nextPoll = await clock.WaitForTimerAsync().ConfigureAwait(false);
            Assert.IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(2), nextPoll);
            Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(8), nextPoll);
            var publishedAt = clock.GetUtcNow();
            var fresh = await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, 2), token).ConfigureAwait(false);
            Assert.IsNull(await worker.FindAsync(fresh.GroupId, fresh.RevisionId, token).ConfigureAwait(false));

            clock.Advance(nextPoll);
            await clock.WaitForTimerAsync().ConfigureAwait(false);
            var settled = await worker.FindAsync(fresh.GroupId, fresh.RevisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(settled);
            Assert.AreEqual("reachable", settled.State);
            Assert.IsNotNull(settled.Receipt);
            Assert.AreEqual(fresh.GroupId, settled.Receipt.GroupId);
            Assert.IsLessThan(TimeSpan.FromSeconds(30), clock.GetUtcNow() - publishedAt);
            Assert.AreEqual(fault, (await worker.FindAsync(first.GroupId, first.RevisionId, token).ConfigureAwait(false))?.State);
            Assert.HasCount(0, await index.ReadDueAsync(retryAt.AddTicks(-1), 4, token).ConfigureAwait(false));
            Assert.AreEqual(1, (await index.ReadDueAsync(retryAt, 4, token).ConfigureAwait(false)).Single().Attempts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ArchiveMetricsMeasureDueWorkExactMissesReadsAndLockWait()
    {
        const string prefix = "camera_agent.silo.archive.";
        var whole = new ConcurrentQueue<(string Name, long Value, string? Kind)>();
        var seconds = new ConcurrentQueue<(string Name, double Value, string? Kind)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == CaptureProcessingTelemetry.MeterName && instrument.Name.StartsWith(prefix, StringComparison.Ordinal))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => whole.Enqueue((instrument.Name, value, Kind(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => seconds.Enqueue((instrument.Name, value, Kind(tags))));
        listener.Start();

        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var clock = new ExposureTestTimeProvider(SiloHarness.Start);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var source = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), clock, silo.Payloads);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        fixture.BeforeProfileCheckAsync = _ =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            return Task.CompletedTask;
        };
        for (var i = 1; i <= 5; i++)
            await PublishInstalledAsync(source, store, fixture, SiloDrafts.Capture(silo.Payloads, i), token).ConfigureAwait(false);
        var generation = await source.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(generation);
        fixture.Delete(new(fixture.Marker.StoreId, fixture.Marker.Bucket, SiloObjectNamespace.SegmentKey(generation.Position), generation.VersionId));
        clock.Advance(TimeSpan.FromSeconds(330));

        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        listener.RecordObservableInstruments();
        var writer = await source.State.ReadHeadAsync(token).ConfigureAwait(false);
        Assert.Contains((prefix + "prefix.lag", writer.Sequence, null), whole);
        Assert.AreEqual(5L, whole.Where(sample => sample.Name == prefix + "exact_version.misses" && sample.Kind == "journal")
            .Sum(sample => sample.Value));
        Assert.AreEqual(330.25, seconds.Single(sample => sample.Name == prefix + "receipt.oldest_due.age").Value);
        Assert.AreEqual(0.25, seconds.Single(sample => sample.Name == prefix + "read.duration" && sample.Kind == "profile").Value);
        Assert.AreEqual(4, seconds.Count(sample => sample.Name == prefix + "publication_lock.wait.duration"));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = source.Publisher.WithPublicationLockAsync(async () =>
        {
            await release.Task.ConfigureAwait(false);
            return true;
        }, token).AsTask();
        var waiter = source.Publisher.WithPublicationLockAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return ValueTask.FromResult(true);
        }, token, measureArchiveWait: true).AsTask();
        try
        {
            Assert.IsFalse(waiter.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(125));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(holder, waiter).ConfigureAwait(false);
        }
        Assert.Contains((prefix + "publication_lock.wait.duration", 0.125, null), seconds);

        fixture.Settings["ReplicationEnabled"] = "false";
        await worker.RunCycleAsync(token).ConfigureAwait(false);
        listener.RecordObservableInstruments();
        Assert.AreEqual((prefix + "prefix.lag", 0L, null), whole.Last(sample => sample.Name == prefix + "prefix.lag"));
        Assert.AreEqual((prefix + "receipt.oldest_due.age", 0d, null),
            seconds.Last(sample => sample.Name == prefix + "receipt.oldest_due.age"));

        static string? Kind(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "kind") return (string?)tag.Value;
            }
            return null;
        }
    }
}
