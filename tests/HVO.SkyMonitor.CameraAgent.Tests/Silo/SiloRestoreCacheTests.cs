using FluentAssertions;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using static HVO.SkyMonitor.CameraAgent.Tests.Silo.SiloRestoreTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloRestoreCacheTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task FetchAsyncPropagatesCallerCancellationToken()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var member = draft.Members[0];
        var locator = silo.MemberLocator(draft.GroupId, member.ArtifactId);
        using var cache = Cache(silo);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        var observed = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cache.FetchAsync(silo.Local, locator, member.Length, member.Sha256, async transferToken =>
            {
                await caller.CancelAsync().ConfigureAwait(false);
                transferToken.ThrowIfCancellationRequested();
                return true;
            }, caller.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(caller.Token, observed.CancellationToken);
    }

    [TestMethod]
    public async Task FetchAsyncTimesOutAfterFourMinutesAndCanRetry()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var member = draft.Members[0];
        var locator = silo.MemberLocator(draft.GroupId, member.ArtifactId);
        var transferClock = new ExposureTestTimeProvider(silo.Clock.GetUtcNow());
        var budget = new SiloDiskBudget(() => new(100 * SiloDiskBudget.GiB, 90 * SiloDiskBudget.GiB), 1000, 1000, 1000, 1000);
        using var cache = new SiloRestoreCache(silo.StateRoot.Root, 64 * 1024, TimeSpan.FromHours(1), budget,
            SiloRetentionTests.OpenForFixture(silo), silo.Clock, transferClock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        caller.CancelAfter(TimeSpan.FromSeconds(15));
        var blocked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Local.ReadContentOverride = selected => selected == locator ? new InterruptedStream(blocked) : null;

        var transfer = FetchAsync(caller.Token).AsTask();
        try
        {
            var transferToken = await blocked.Task.WaitAsync(caller.Token).ConfigureAwait(false);
            transferClock.Advance(TimeSpan.FromMinutes(4) - TimeSpan.FromTicks(1));
            Assert.IsFalse(transferToken.IsCancellationRequested);
            transferClock.Advance(TimeSpan.FromTicks(1));
            Assert.IsTrue(transferToken.IsCancellationRequested);

            var timedOut = await transfer.WaitAsync(caller.Token).ConfigureAwait(false);
            using var timedOutContent = timedOut.Content;
            Assert.IsFalse(caller.IsCancellationRequested);
            Assert.AreEqual(SiloDisposition.TemporarilyUnavailable, timedOut.State);
            Assert.IsNull(timedOutContent);
            Assert.AreEqual(0L, cache.UsedBytes);
            Assert.IsEmpty(Directory.GetFiles(silo.StateRoot.Root.Resolve("restore-cache")));
            Assert.IsEmpty(SiloRetentionState.Read(silo.StateRoot.Root).Leases);

            silo.Local.ReadContentOverride = null;
            var retry = await FetchAsync(caller.Token).ConfigureAwait(false);
            using var content = retry.Content;
            Assert.AreEqual(SiloDisposition.Verified, retry.State);
            Assert.IsNotNull(content);
            Assert.IsFalse(retry.Reused);
        }
        finally
        {
            await caller.CancelAsync().ConfigureAwait(false);
            await ((Task)transfer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        ValueTask<SiloCachedObject> FetchAsync(CancellationToken token) =>
            cache.FetchAsync(silo.Local, locator, member.Length, member.Sha256, static _ => ValueTask.FromResult(true), token);
    }

    [TestMethod]
    public async Task FailedTransferReleasesLeasesWhileRetentionBrowsingAndOverlappingWorkContinue()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var first = Draft(silo, 1, SiloHarness.Start);
        var display = Draft(silo, 2, SiloHarness.Start.AddSeconds(20));
        await silo.PublishAsync(first).ConfigureAwait(false);
        await silo.PublishAsync(display).ConfigureAwait(false);
        var member = first.Members[0];
        var locator = silo.MemberLocator(first.GroupId, member.ArtifactId);
        var retention = SiloRetentionTests.OpenForFixture(silo);
        silo.Clock.Advance(TimeSpan.FromMinutes(1));
        await retention.SetPolicyAsync(new(false, [new("raw", TimeSpan.Zero, false, true)]), token).ConfigureAwait(false);
        using var cache = Cache(silo, retention: retention);
        using var restore = Restore(silo, cache, retention: retention);
        var request = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(member.ArtifactId)));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var blocked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Local.ReadContentOverride = selected => selected == locator ? new InterruptedStream(blocked) : null;
        var firstRestore = restore.ExecuteAsync(Batch(request, plan), cancelled.Token).AsTask();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        var overlapping = restore.ExecuteAsync(Batch(request, plan), token).AsTask();

        var candidates = await retention.DryRunAsync(silo.Clock.GetUtcNow(), false, [], token).ConfigureAwait(false);
        Assert.AreEqual("held-reference", candidates.Single(candidate => candidate.Locator == locator).Decision);
        Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true,
            static _ => ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]), null, token,
            select: candidate => candidate == locator).ConfigureAwait(false));
        Assert.IsFalse(cache.Clean(token), "cleanup cannot remove a partial from an active transfer");
        Assert.IsTrue((await silo.Catalog.ReopenAsync(display.GroupId, display.RevisionId, token).ConfigureAwait(false)).Reopenable);
        var nextCapture = await silo.PublishAsync(Draft(silo, 3, SiloHarness.Start.AddSeconds(40))).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, nextCapture.State);

        silo.Local.ReadContentOverride = null;
        await cancelled.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => firstRestore).ConfigureAwait(false);
        var completed = await overlapping.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        Assert.AreEqual("complete", completed.State);
        Assert.IsTrue(completed.Objects.Single(item => item.Inputs[0].Kind == "manifest").Reused);
        Assert.IsEmpty(Directory.GetFiles(silo.StateRoot.Root.Resolve("restore-cache"), "*.tmp"));
        Assert.IsEmpty(SiloRetentionState.Read(silo.StateRoot.Root).Leases);
    }

    [TestMethod]
    public async Task CacheEnforcesByteAndAgeLimitsWhileAnOpenReaderPinsItsFile()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var first = Draft(silo, 1, SiloHarness.Start);
        var second = Draft(silo, 2, SiloHarness.Start.AddSeconds(20));
        await silo.PublishAsync(first).ConfigureAwait(false);
        await silo.PublishAsync(second).ConfigureAwait(false);
        var firstRaw = File(first);
        var locator = silo.MemberLocator(first.GroupId, firstRaw.Input.Id);
        var lastRaw = File(second);
        using var cache = Cache(silo, lastRaw.Bytes);
        using var restore = Restore(silo, cache);
        var open = await restore.OpenAsync(firstRaw, token).ConfigureAwait(false);
        using var pinned = open.Content;
        Assert.IsNotNull(pinned);
        Assert.AreEqual(firstRaw.Bytes, pinned.Length);
        silo.Clock.Advance(TimeSpan.FromHours(2));
        Assert.IsFalse(cache.Clean(token));
        var served = silo.Local.BytesServed(locator.Key);
        var overlapping = await restore.OpenAsync(firstRaw, token).ConfigureAwait(false);
        using (var secondReader = overlapping.Content)
        {
            Assert.AreEqual("verified", overlapping.State);
            Assert.IsNotNull(secondReader);
            Assert.AreEqual(firstRaw.Input.Sha256, Convert.ToHexStringLower(
                await System.Security.Cryptography.SHA256.HashDataAsync(secondReader, token).ConfigureAwait(false)));
            Assert.AreEqual(served, silo.Local.BytesServed(locator.Key));
        }
        Assert.AreEqual("cache-limit", (await restore.OpenAsync(lastRaw, token).ConfigureAwait(false)).State);
        await pinned.DisposeAsync().ConfigureAwait(false);
        Assert.IsTrue(cache.Clean(token));
        var next = await restore.OpenAsync(lastRaw, token).ConfigureAwait(false);
        using var nextFile = next.Content;
        Assert.IsNotNull(nextFile);
        Assert.AreEqual(lastRaw.Input.Sha256, Convert.ToHexStringLower(
            await System.Security.Cryptography.SHA256.HashDataAsync(nextFile, token).ConfigureAwait(false)));
    }

    [TestMethod]
    public async Task CacheEvictsTheOldestUnpinnedFileToAdmitANewTransfer()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var first = Draft(silo, 1, SiloHarness.Start);
        var second = Draft(silo, 2, SiloHarness.Start.AddSeconds(20));
        var third = Draft(silo, 3, SiloHarness.Start.AddSeconds(40));
        await silo.PublishAsync(first).ConfigureAwait(false);
        await silo.PublishAsync(second).ConfigureAwait(false);
        await silo.PublishAsync(third).ConfigureAwait(false);
        var capacity = second.Members[0].Length + third.Members[0].Length;
        using var cache = Cache(silo, capacity);

        await AssertFetchAsync(first, reused: false).ConfigureAwait(false);
        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        await AssertFetchAsync(second, reused: false).ConfigureAwait(false);
        Assert.AreEqual(first.Members[0].Length + second.Members[0].Length, cache.UsedBytes);
        silo.Clock.Advance(TimeSpan.FromSeconds(1));
        await AssertFetchAsync(third, reused: false).ConfigureAwait(false);

        Assert.AreEqual(capacity, cache.UsedBytes);
        Assert.HasCount(2, Directory.GetFiles(silo.StateRoot.Root.Resolve("restore-cache"), "*.blob"));
        await AssertFetchAsync(second, reused: true).ConfigureAwait(false);
        await AssertFetchAsync(first, reused: false).ConfigureAwait(false);

        async Task AssertFetchAsync(SiloGroupDraft draft, bool reused)
        {
            var member = draft.Members[0];
            var locator = silo.MemberLocator(draft.GroupId, member.ArtifactId);
            var opened = await cache.FetchAsync(silo.Local, locator, member.Length, member.Sha256,
                static _ => ValueTask.FromResult(true), token).ConfigureAwait(false);
            using var content = opened.Content;
            Assert.AreEqual(SiloDisposition.Verified, opened.State);
            Assert.IsNotNull(content);
            Assert.AreEqual(reused, opened.Reused);
        }
    }

    [TestMethod]
    public async Task CacheRefreshesAnUnpinnedFileThatExpiresDuringVerification()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var file = File(draft);
        var locator = silo.MemberLocator(draft.GroupId, file.Input.Id);
        var age = TimeSpan.FromHours(1);
        var clock = new CacheAgeBoundaryClock(silo.Clock.GetUtcNow(), age);
        var budget = new SiloDiskBudget(() => new(100 * SiloDiskBudget.GiB, 90 * SiloDiskBudget.GiB), 1000, 1000, 1000, 1000);
        using var cache = new SiloRestoreCache(silo.StateRoot.Root, 64 * 1024, age, budget, SiloRetentionTests.OpenForFixture(silo), clock);
        using var restore = Restore(silo, cache);
        var first = await restore.OpenAsync(file, token).ConfigureAwait(false);
        using (first.Content)
            Assert.AreEqual("verified", first.State);
        var served = silo.Local.BytesServed(locator.Key);

        clock.CrossExpiryOnNextVerification = true;
        var refreshed = await restore.OpenAsync(file, token).ConfigureAwait(false);
        using var content = refreshed.Content;
        Assert.AreEqual("verified", refreshed.State);
        Assert.IsNotNull(content);
        Assert.AreEqual(file.Input.Sha256, Convert.ToHexStringLower(
            await System.Security.Cryptography.SHA256.HashDataAsync(content, token).ConfigureAwait(false)));
        Assert.AreEqual(served + file.Bytes, silo.Local.BytesServed(locator.Key));
    }

    [TestMethod]
    public async Task RestartRemovesOnlyCachePartialsAndRevalidatesReusedContent()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        var raw = File(draft);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        using (var cache = Cache(silo))
        using (var restore = Restore(silo, cache))
        {
            var opened = await restore.OpenAsync(raw, token).ConfigureAwait(false);
            using var content = opened.Content;
            Assert.IsNotNull(content);
        }
        var directory = silo.StateRoot.Root.Resolve("restore-cache");
        var cached = Directory.GetFiles(directory, "*.blob").Single();
        var partial = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var unowned = Path.Combine(directory, "do-not-remove.tmp");
        await System.IO.File.WriteAllBytesAsync(partial, [1, 2, 3], token).ConfigureAwait(false);
        await System.IO.File.WriteAllBytesAsync(unowned, [4], token).ConfigureAwait(false);
        await System.IO.File.WriteAllBytesAsync(cached, new byte[raw.Bytes], token).ConfigureAwait(false);

        await silo.RestartAsync().ConfigureAwait(false);
        using var restarted = Cache(silo);
        using var service = Restore(silo, restarted);
        var restored = await service.OpenAsync(raw, token).ConfigureAwait(false);
        using var body = restored.Content;
        Assert.IsNotNull(body);
        Assert.AreEqual(raw.Input.Sha256, Convert.ToHexStringLower(
            await System.Security.Cryptography.SHA256.HashDataAsync(body, token).ConfigureAwait(false)));
        Assert.IsFalse(System.IO.File.Exists(partial));
        Assert.IsTrue(System.IO.File.Exists(unowned));
    }

    [TestMethod]
    public async Task ATransferCannotUseTheCaptureReserve()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var physical = new SiloPhysicalHeadroom(100 * SiloDiskBudget.GiB, 11 * SiloDiskBudget.GiB);
        var budget = new SiloDiskBudget(() => physical, 2 * SiloDiskBudget.GiB, 1, 1, 1);
        using var cache = Cache(silo, budget: budget);
        using var restore = Restore(silo, cache);
        var refused = await restore.OpenAsync(File(draft), token).ConfigureAwait(false);
        Assert.AreEqual("space-unavailable", refused.State);
        Assert.IsNull(refused.Content);
        using var capture = budget.TryReserve(SiloSpacePurpose.Capture, 1);
        Assert.IsNotNull(capture);
        physical = physical with { AvailableBytes = 20 * SiloDiskBudget.GiB };
        var retried = await restore.OpenAsync(File(draft), token).ConfigureAwait(false);
        using var covered = retried.Content;
        Assert.IsNotNull(covered);
    }

    [TestMethod]
    public async Task SyncedTransferUsesPhysicalHeadroomOnceAndKeepsCaptureAdmissionOpen()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var file = File(draft);
        const long total = 100 * SiloDiskBudget.GiB;
        const long captureReserve = 100;
        const long blockBytes = 4096;
        var available = SiloDiskBudget.InstallerReserve(total) + 2 + captureReserve + blockBytes + 100;
        var directory = silo.StateRoot.Root.Resolve("restore-cache");
        long BlocksWritten() => Directory.EnumerateFiles(directory)
            .Sum(static path => (new FileInfo(path).Length + blockBytes - 1) / blockBytes * blockBytes);
        var budget = new SiloDiskBudget(() => new(total, available - BlocksWritten()), captureReserve, 1, 1, 1);
        using var cache = Cache(silo, budget: budget);
        using var restore = Restore(silo, cache);

        var opened = await restore.OpenAsync(file, token).ConfigureAwait(false);
        using var content = opened.Content;
        Assert.AreEqual("verified", opened.State);
        Assert.IsNotNull(content);
        Assert.AreEqual(blockBytes, BlocksWritten());
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                System.IO.File.GetUnixFileMode(Directory.GetFiles(directory, "*.blob").Single()));
        Assert.IsNull(budget.AdmissionRelease);
        using var capture = budget.TryReserve(SiloSpacePurpose.Capture, captureReserve);
        Assert.IsNotNull(capture);
    }

    private static CameraAgentSiloRestoreFile File(SiloGroupDraft draft)
    {
        var member = draft.Members[0];
        return new(new("member", member.ArtifactId, member.ArtifactRevision, member.Sha256, member.Role, true), member.Length);
    }

    private sealed class CacheAgeBoundaryClock(DateTimeOffset created, TimeSpan age) : TimeProvider
    {
        private int _verificationSamples;
        internal bool CrossExpiryOnNextVerification { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            if (!CrossExpiryOnNextVerification) return created;
            // The entry is fresh when Trim samples the time and expired when the verified read checks again.
            return ++_verificationSamples == 1 ? created + age - TimeSpan.FromTicks(1) : created + age;
        }
    }

    private sealed class InterruptedStream(TaskCompletionSource<CancellationToken> blocked) : MemoryStream(new byte[32])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            blocked.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
