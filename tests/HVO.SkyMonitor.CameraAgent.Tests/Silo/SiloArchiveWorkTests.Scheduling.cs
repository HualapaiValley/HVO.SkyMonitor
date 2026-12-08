using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloArchiveWorkTests
{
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
        var result = new TaskCompletionSource<(TimeSpan Elapsed, CameraAgentSiloArchiveStatus Status, int Published)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var nextCapture = interval;
        fixture.BeforeProfileCheckAsync = async requestToken =>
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
                await PublishAsync(publicationsPerInterval, requestToken).ConfigureAwait(false);
                nextCapture += interval;
            }
            var observed = worker.Status;
            if (elapsed >= gate || (elapsed >= interval * 2 && observed is { State: "reachable", BacklogCount: 0 } &&
                observed.VerifiedCutoff?.GroupId == SiloDrafts.CaptureGroup(published)))
            {
                result.TrySetResult((elapsed, observed, published));
                await Task.Delay(Timeout.InfiniteTimeSpan, requestToken).ConfigureAwait(false);
            }
        };

        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            var (elapsed, observed, count) = await result.Task.WaitAsync(token).ConfigureAwait(false);
            TestContext.WriteLine($"Archive status {observed.State}, {observed.BacklogCount} outstanding after {elapsed.TotalSeconds:F1}s, " +
                $"{count - initialBacklog} live publications.");
            Assert.IsGreaterThanOrEqualTo(initialBacklog + 2 * publicationsPerInterval, count);
            Assert.IsLessThan(TimeSpan.FromSeconds(240), elapsed);
            Assert.AreEqual("reachable", observed.State);
            Assert.AreEqual(0L, observed.BacklogCount);
            Assert.AreEqual(SiloDrafts.CaptureGroup(count), observed.VerifiedCutoff?.GroupId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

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
    public async Task PrefixLagReadFailurePreservesVerificationStateAndRecovers()
    {
        const string lagName = "camera_agent.silo.archive.prefix.lag";
        long? lag = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Name == lagName) meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => lag = value);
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
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        var pending = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("pending", pending.State);
        Assert.AreEqual("archive-journal-version-pending", pending.Reason);
        listener.RecordObservableInstruments();
        Assert.AreEqual(1L, lag);

        var injected = false;
        fixture.BeforeProfileCheckAsync = async requestToken =>
        {
            // The prefix proof ran before this request. Its missing-version retry is
            // deferred, so only the telemetry count will read journal_operations now.
            using var writer = await SiloSqlite.OpenAsync(source.State.Path, requestToken).ConfigureAwait(false);
            await SiloSqlite.ExecuteAsync(writer, null, "ALTER TABLE journal_operations RENAME TO unavailable_operations;", requestToken)
                .ConfigureAwait(false);
            injected = true;
        };
        try
        {
            Assert.AreEqual(pending, await worker.RunCycleAsync(token).ConfigureAwait(false));
            Assert.IsTrue(injected);
            listener.RecordObservableInstruments();
            Assert.AreEqual(1L, lag, "A transient read failure keeps the last good sample.");
        }
        finally
        {
            fixture.BeforeProfileCheckAsync = null;
            if (injected)
            {
                using var writer = await SiloSqlite.OpenAsync(source.State.Path, CancellationToken.None).ConfigureAwait(false);
                await SiloSqlite.ExecuteAsync(writer, null, "ALTER TABLE unavailable_operations RENAME TO journal_operations;", CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        fixture.Replicate(store, opening);
        silo.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual("reachable", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        listener.RecordObservableInstruments();
        Assert.AreEqual(0L, lag);
        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        Assert.AreEqual((opening.Position, opening.Sha256), await index.ReadPrefixAsync(token).ConfigureAwait(false));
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
