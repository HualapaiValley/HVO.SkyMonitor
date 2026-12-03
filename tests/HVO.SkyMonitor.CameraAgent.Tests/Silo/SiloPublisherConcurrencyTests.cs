using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloPublisherConcurrencyTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CausalPublicationCommitsWhileCenteredStackWaitsForExactReadback()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var centered = SiloDrafts.View(silo.Payloads, "registered", null, 1, [], [], publishPreview: true);
        var causal = SiloDrafts.Capture(silo.Payloads, 3);
        await silo.Publisher.StageAsync(centered, token).ConfigureAwait(false);
        silo.Faults.Armed = SiloFaultPoint.AfterManifestQualified;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            silo.Publisher.PublishAsync(centered.GroupId, centered.RevisionId, token).AsTask()).ConfigureAwait(false);

        var staged = (await silo.State.ReadGroupAsync(centered.GroupId, centered.RevisionId, token).ConfigureAwait(false))!;
        Assert.AreEqual(SiloStagedState.ManifestQualified, staged.State);
        var member = staged.Members[0];
        var locator = SiloPublisher.PayloadLocator(silo.Local, member.Draft, member.VersionId!);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silo.Local.ReadContentOverride = selected => selected == locator ? new PausedRead(readStarted) : null;

        using var stopCentered = CancellationTokenSource.CreateLinkedTokenSource(token);
        var centeredPublication = silo.Publisher.PublishAsync(centered.GroupId, centered.RevisionId, stopCentered.Token).AsTask();
        try
        {
            await readStarted.Task.WaitAsync(token).ConfigureAwait(false);
            using var stopDuplicate = CancellationTokenSource.CreateLinkedTokenSource(token);
            var duplicate = silo.Publisher.PublishAsync(centered.GroupId, centered.RevisionId, stopDuplicate.Token).AsTask();
            Assert.IsFalse(duplicate.IsCompleted);
            await stopDuplicate.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => duplicate).ConfigureAwait(false);
            Assert.IsFalse(centeredPublication.IsCompleted);

            var fence = await silo.Publisher.TryWithPublicationLockAsync<string>(
                () => ValueTask.FromResult<string?>("unsafe delete fence"), token).ConfigureAwait(false);
            Assert.IsNull(fence);
            Assert.IsEmpty(await silo.Publisher.ResumeAsync(8, token).ConfigureAwait(false),
                "The recovery sweep must skip a revision already advancing.");

            await silo.Publisher.StageAsync(causal, token).ConfigureAwait(false);
            var published = await silo.Publisher.PublishAsync(causal.GroupId, causal.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible, published.State);
            Assert.IsTrue((await silo.Catalog.ReopenAsync(causal.GroupId, causal.RevisionId, token).ConfigureAwait(false)).Reopenable);
            Assert.AreEqual(causal.GroupId, silo.JournalRecords().OfType<SiloPublishRecord>().Single().GroupId);
            Assert.IsNull(await silo.Index.ReadPublicationAsync(centered.GroupId, centered.RevisionId, token).ConfigureAwait(false));
        }
        finally
        {
            await stopCentered.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => centeredPublication).ConfigureAwait(false);
        }

        silo.Local.ReadContentOverride = null;
        var puts = silo.Local.Puts;
        Assert.AreEqual("eligible", await silo.Publisher.TryWithPublicationLockAsync<string>(
            () => ValueTask.FromResult<string?>("eligible"), token).ConfigureAwait(false));
        await silo.RestartAsync().ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, (await silo.Publisher.ResumeAsync(8, token).ConfigureAwait(false)).Single().State);
        Assert.AreEqual(puts + 1, silo.Local.Puts, "Recovery writes only the centered journal segment.");
        var record = silo.PublishRecord(centered.GroupId, centered.RevisionId);
        Assert.AreEqual(locator, record.Members.Single(item => item.ArtifactId == member.Draft.ArtifactId).Locator);
        Assert.IsTrue((await silo.Catalog.ReopenAsync(centered.GroupId, centered.RevisionId, token).ConfigureAwait(false)).Reopenable);
        Assert.IsTrue(silo.PublishPosition(causal.GroupId, causal.RevisionId) < silo.PublishPosition(centered.GroupId, centered.RevisionId));
    }

    [TestMethod]
    public async Task CausalCommitReplaysAnInterruptedCenteredCommitBeforeAppending()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var centered = SiloDrafts.View(silo.Payloads, "registered", null, 1, [], [], publishPreview: true);
        var causal = SiloDrafts.Capture(silo.Payloads, 3);
        await silo.Publisher.StageAsync(centered, token).ConfigureAwait(false);
        silo.Faults.Armed = SiloFaultPoint.AfterSegmentPut;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            silo.Publisher.PublishAsync(centered.GroupId, centered.RevisionId, token).AsTask()).ConfigureAwait(false);
        var pending = (await silo.State.ReadPendingAsync(token).ConfigureAwait(false))!;
        var segmentKey = SiloObjectNamespace.SegmentKey(pending.Position);
        var segmentVersion = silo.Local.Current(segmentKey)!;

        var next = await silo.PublishAsync(causal).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, next.State);
        Assert.IsNull(await silo.State.ReadPendingAsync(token).ConfigureAwait(false));
        Assert.AreEqual(segmentVersion, silo.Local.Current(segmentKey));
        Assert.AreEqual(pending.Sha256, SiloHash.Sha256(silo.Local.Read(segmentKey, segmentVersion)));
        Assert.IsTrue(pending.Position < silo.PublishPosition(causal.GroupId, causal.RevisionId));

        await silo.RestartAsync().ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, (await silo.Publisher.ResumeAsync(8, token).ConfigureAwait(false)).Single().State);
        Assert.AreEqual(pending.Position, silo.PublishPosition(centered.GroupId, centered.RevisionId));
        Assert.IsTrue((await silo.Catalog.ReopenAsync(centered.GroupId, centered.RevisionId, token).ConfigureAwait(false)).Reopenable);
        Assert.IsTrue((await silo.Catalog.ReopenAsync(causal.GroupId, causal.RevisionId, token).ConfigureAwait(false)).Reopenable);
        Assert.HasCount(2, silo.JournalRecords().OfType<SiloPublishRecord>().ToArray());
    }

    private sealed class PausedRead(TaskCompletionSource readStarted) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            readStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
