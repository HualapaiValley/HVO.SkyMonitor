using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

[TestClass]
[TestCategory("Unit")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CenteredQualificationPublicationTests
{
    private static readonly CenteredViewLayerKey Marker = new("star-annotations", CenteredViewLayerScope.Reference, Guid.NewGuid());
    private static readonly CenteredViewArtifact Evidence = new(Guid.NewGuid(), new string('A', 64), new string('B', 64));

    [TestMethod]
    public async Task WaitForMarkerRejectsIntermediateMeasurementAndOtherRevisionsAsync()
    {
        var expected = new CenteredQualificationPublication(Marker, Evidence, "marker");
        var ready = ReadyLayer(Marker);
        // Advance publication only on a read. A changed revision alone would stop at "measurement".
        var visibility = new Queue<CenteredViewRevision?>(
        [
            Revision("initial"),
            Revision("measurement", ready with { Key = Marker with { Kind = "measured-source-markers" } }),
            Revision("other-revision", ready),
            Revision("marker", ready) with { BaseId = "other-base" },
            Revision("marker", ready)
        ]);

        var actual = await expected.WaitForVisibleRevisionAsync("stack",
            _ => ValueTask.FromResult(visibility.Dequeue()), CancellationToken.None, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("marker", actual);
        Assert.IsEmpty(visibility);
    }

    [TestMethod]
    public async Task WaitForContributorRequiresExactReadyTrailEvidenceOnThisBaseAsync()
    {
        var key = new CenteredViewLayerKey(TransientTrailPresentation.LayerKind, CenteredViewLayerScope.Contributor, Guid.NewGuid());
        var expected = new CenteredQualificationPublication(key, Evidence);
        var ready = ReadyLayer(key);
        var visibility = new Queue<CenteredViewRevision?>(
        [
            null,
            Revision("measurement", ReadyLayer(Marker)),
            Revision("wrong-base", ready) with { BaseId = "other-base" },
            Revision("wrong-source", ready with { Key = key with { SourceCaptureId = Guid.NewGuid() } }),
            Revision("wrong-evidence", ready with { Evidence = Evidence with { PayloadSha256 = new string('C', 64) } }),
            Revision("pending", ready with { Readiness = CenteredViewReadiness.Waiting }),
            Revision("enriched", ReadyLayer(Marker), ready)
        ]);

        var actual = await expected.WaitForVisibleRevisionAsync("stack",
            _ => ValueTask.FromResult(visibility.Dequeue()), CancellationToken.None, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("enriched", actual);
        Assert.IsEmpty(visibility);
    }

    [TestMethod]
    public async Task CancellationDuringReadCannotAcceptEvenTheExpectedRevisionAsync()
    {
        using var caller = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var expected = new CenteredQualificationPublication(Marker, Evidence, "marker");

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => expected.WaitForVisibleRevisionAsync("stack",
            async _ =>
            {
                await caller.CancelAsync().ConfigureAwait(false);
                return Revision("marker", ReadyLayer(Marker));
            }, caller.Token, deadline.Token)).ConfigureAwait(false);

        Assert.AreEqual(deadline.Token, cancelled.CancellationToken);
    }

    [TestMethod]
    public async Task DeadlineReportsExpectedPublicationAndLastVisibleMeasurementAsync()
    {
        using var deadline = new CancellationTokenSource();
        var expected = new CenteredQualificationPublication(Marker, Evidence, "marker");

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => expected.WaitForVisibleRevisionAsync("stack",
            async _ =>
            {
                await deadline.CancelAsync().ConfigureAwait(false);
                return Revision("measurement");
            }, CancellationToken.None, deadline.Token)).ConfigureAwait(false);

        StringAssert.Contains(timeout.Message, "stack", StringComparison.Ordinal);
        StringAssert.Contains(timeout.Message, "revision marker", StringComparison.Ordinal);
        StringAssert.Contains(timeout.Message, "measurement", StringComparison.Ordinal);
        StringAssert.Contains(timeout.Message, Evidence.ArtifactId.ToString(), StringComparison.Ordinal);
    }

    private static CenteredViewLayer ReadyLayer(CenteredViewLayerKey key) =>
        new(key, 1, Evidence, DateTimeOffset.UnixEpoch, CenteredViewReadiness.Ready, null, null);

    private static CenteredViewRevision Revision(string revisionId, params CenteredViewLayer[] layers) =>
        new(revisionId, "stack", 1, DateTimeOffset.UnixEpoch,
            new(OverlayManifestV1.CurrentSchemaVersion, Evidence.IdentitySha256,
                new(Evidence.ArtifactId, Evidence.IdentitySha256, "image/jpeg", new(1, 1, Evidence.IdentitySha256, Evidence.IdentitySha256)),
                null, []), layers);
}
