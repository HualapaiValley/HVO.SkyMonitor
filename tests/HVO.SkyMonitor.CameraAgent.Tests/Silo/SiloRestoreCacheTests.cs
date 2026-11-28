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
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Local.ReadContentOverride = selected => selected == locator ? new InterruptedStream(blocked) : null;
        var firstRestore = restore.ExecuteAsync(Batch(request, plan), cancelled.Token).AsTask();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        var overlapping = restore.ExecuteAsync(Batch(request, plan), token).AsTask();

        var candidates = await retention.DryRunAsync(silo.Clock.GetUtcNow(), false, [], token).ConfigureAwait(false);
        Assert.AreEqual("held-reference", candidates.Single(candidate => candidate.Locator == locator).Decision);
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
        var lastRaw = File(second);
        using var cache = Cache(silo, lastRaw.Bytes);
        using var restore = Restore(silo, cache);
        var open = await restore.OpenAsync(firstRaw, token).ConfigureAwait(false);
        using var pinned = open.Content;
        Assert.IsNotNull(pinned);
        Assert.AreEqual(firstRaw.Bytes, pinned.Length);
        silo.Clock.Advance(TimeSpan.FromHours(2));
        Assert.IsFalse(cache.Clean(token));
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

    private static CameraAgentSiloRestoreFile File(SiloGroupDraft draft)
    {
        var member = draft.Members[0];
        return new(new("member", member.ArtifactId, member.ArtifactRevision, member.Sha256, member.Role, true), member.Length);
    }

    private sealed class InterruptedStream(TaskCompletionSource blocked) : MemoryStream(new byte[32])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
