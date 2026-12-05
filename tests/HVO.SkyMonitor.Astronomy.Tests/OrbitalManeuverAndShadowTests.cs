using System.Text.Json;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Astronomy.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Orbital")]
public sealed class OrbitalManeuverAndShadowTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ChangedElementSetSupersedesStaleCandidateWithoutClaimingManeuverAccuracy()
    {
        var reference = ReadIssTrack("track-03.json");
        var interval = reference.RequestedInterval;
        var retained = ReadSnapshot().Records.Single(r => r.ObjectIdentity == reference.Lineage.ObjectIdentity);
        var synthetic = OrbitalContractExamples.Record() with { Elements = retained.Elements };
        // The old fit reaches 48 h at shutter open and crosses it before shutter close.
        // Its phase is chosen to put the stale diagnostic in the same field as the updated fit.
        var pre = OrbitalContract.CreateRecord(synthetic with
        {
            EpochUtc = interval.StartUtc.AddHours(-48),
            Elements = synthetic.Elements with { MeanAnomalyDegrees = 149 }
        });
        var post = OrbitalContract.CreateRecord(synthetic with
        {
            EpochUtc = retained.EpochUtc,
            Elements = retained.Elements with
            {
                MeanMotionRevolutionsPerDay = 15.48,
                MeanAnomalyDegrees = retained.Elements.MeanAnomalyDegrees + 2
            }
        });
        var beforeUpdate = OrbitalContractExamples.Snapshot(pre);
        var afterUpdate = OrbitalContractExamples.Snapshot(pre, post);
        var normalPolicy = OrbitalContractExamples.Policy();
        var selection = OrbitalRecordSelector.Select(afterUpdate, pre.ObjectIdentity, interval, normalPolicy);
        Assert.AreEqual(post.RecordSha256, selection.SelectedRecord!.RecordSha256);
        var aged = selection.Candidates.Single(c => c.RecordSha256 == pre.RecordSha256);
        Assert.AreEqual(48d, aged.StartEpochAgeHours);
        Assert.IsGreaterThan(48d, aged.EndEpochAgeHours);
        Assert.AreEqual(OrbitalElementFreshness.Stale, aged.Freshness);
        Assert.AreEqual(OrbitalSelectionEligibility.StaleWithheld, aged.Eligibility);

        var time = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var engine = new OrbitalPredictionEngine(time);
        var geometry = reference.Geometry with { HorizonPolicy = HorizonPolicy.ProjectionOnly };
        var withheld = await engine.PredictExposureAsync(Query(beforeUpdate), TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Unavailable, withheld.Status);
        Assert.AreEqual(OrbitalPredictionReason.SelectionWithheld, withheld.Reason);
        Assert.AreEqual("selection-StaleWithheld", Assert.ContainsSingle(withheld.Failures).Detail);
        Assert.AreEqual(0, withheld.PropagationEvaluations);

        var diagnostic = await engine.PredictExposureAsync(Query(beforeUpdate, stale: true), TestContext.CancellationToken).ConfigureAwait(false);
        var updated = await engine.PredictExposureAsync(Query(afterUpdate), TestContext.CancellationToken).ConfigureAwait(false);
        var oldTrack = Assert.ContainsSingle(diagnostic.Products);
        var newTrack = Assert.ContainsSingle(updated.Products);
        Assert.AreEqual(pre.RecordSha256, oldTrack.Lineage.RecordSha256);
        Assert.AreEqual(OrbitalElementFreshness.Stale, oldTrack.Lineage.Freshness);
        Assert.AreEqual(post.RecordSha256, newTrack.Lineage.RecordSha256);
        Assert.AreEqual(OrbitalElementFreshness.Fresh, newTrack.Lineage.Freshness);
        Assert.AreEqual(interval.StartUtc, oldTrack.Samples[0].Utc);
        Assert.AreEqual(interval.StartUtc, newTrack.Samples[0].Utc);
        Assert.IsGreaterThan(1d, Math.Abs(oldTrack.Samples[0].RangeKilometers!.Value - newTrack.Samples[0].RangeKilometers!.Value));
        Assert.IsNull(oldTrack.Uncertainty.Orbit.Value);
        Assert.IsNull(newTrack.Uncertainty.Orbit.Value);

        OrbitalExposureQuery Query(OrbitalSnapshot snapshot, bool stale = false) =>
            OrbitalPredictionTestData.Query(snapshot, time, interval, reference.Observer, geometry, stale: stale);
    }

    [TestMethod]
    public async Task SyntheticFadeBoundaryRetainsUnknownIlluminationThroughTheEntireTrack()
    {
        var reference = ReadIssTrack("track-03.json");
        var start = ReadIssTrack("track-02.json").RequestedInterval.StartUtc;
        var end = ReadIssTrack("track-04.json").RequestedInterval.EndUtc;
        var first = ReadIssTrack("track-01.json").RequestedInterval.StartUtc;
        using var optical = JsonDocument.Parse(OrbitalCoordinateTestData.Bytes("virtual-camera", "optical-synthetic-fade.json"));
        Assert.IsTrue(optical.RootElement.GetProperty("isSynthetic").GetBoolean());
        var curve = optical.RootElement.GetProperty("lightCurve");
        var fadeStarts = first.AddSeconds(curve[1].GetProperty("offsetSeconds").GetDouble());
        var fadeEnds = first.AddSeconds(curve[2].GetProperty("offsetSeconds").GetDouble());
        var retained = ReadSnapshot();
        var snapshot = OrbitalSnapshot.Create(retained.Records.Where(r => r.ObjectIdentity == reference.Lineage.ObjectIdentity),
            retained.Manifest.Sources, retained.Manifest.Coverage);
        var time = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var query = OrbitalPredictionTestData.Query(snapshot, time, new(start, end), reference.Observer, reference.Geometry);
        var engine = new OrbitalPredictionEngine(time);
        var result = await engine.PredictExposureAsync(query, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, result.Status);
        var track = Assert.ContainsSingle(result.Products);
        Assert.IsNull(track.Model.SolarShadowModelSha256);
        Assert.IsTrue(track.Samples.Any(s => s.Utc < fadeStarts && s.Pixel is not null));
        Assert.IsTrue(track.Samples.Any(s => s.Utc >= fadeStarts && s.Utc <= fadeEnds && s.Pixel is not null));
        Assert.IsTrue(track.Samples.Any(s => s.Utc > fadeEnds && s.Pixel is not null));
        Assert.IsTrue(track.Samples.All(s => s.Illumination == OrbitalIllumination.Unknown));
        foreach (var illumination in new[] { OrbitalIllumination.Sunlit, OrbitalIllumination.Penumbra, OrbitalIllumination.Umbra })
        {
            Assert.ThrowsExactly<ArgumentException>(() => OrbitalPredictionJson.CreateTrack(track with
            {
                Samples = [track.Samples[0] with { Illumination = illumination }, .. track.Samples.Skip(1)]
            }));
        }

        var request = query.Request;
        var fullWindow = new OrbitalUtcInterval(start.AddMinutes(-10), end.AddMinutes(10));
        var search = new OrbitalPassQuery(new(request.Use, snapshot, request.SelectionPolicy, fullWindow, request.Objects,
            request.Observer, request.Model, request.Bounds), 0);
        var passes = await engine.FindPassesAsync(search, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, passes.Status);
        var pass = Assert.ContainsSingle(passes.Products);
        Assert.AreEqual(OrbitalPassBoundary.ResolvedCrossing, pass.StartBoundary);
        Assert.AreEqual(OrbitalPassBoundary.ResolvedCrossing, pass.EndBoundary);
        var arcs = await engine.PredictPassArcAsync(new(search, pass, OrbitalPassArcContractTests.ExampleBounds),
            TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, arcs.Status);
        var arc = Assert.ContainsSingle(arcs.Products);
        Assert.IsTrue(arc.Samples.Any(s => s.Utc < fadeStarts));
        Assert.IsTrue(arc.Samples.Any(s => s.Utc >= fadeStarts && s.Utc <= fadeEnds));
        Assert.IsTrue(arc.Samples.Any(s => s.Utc > fadeEnds));
        Assert.IsTrue(arc.Samples.All(s => s.Illumination == OrbitalIllumination.Unknown));

        var unsupported = new OrbitalPredictionRequest(request.Use, request.Snapshot, request.SelectionPolicy, request.Interval,
            request.Objects, request.Observer, request.Model with { SolarShadowModelSha256 = new('A', 64) }, request.Bounds);
        var rejected = await engine.PredictExposureAsync(new(unsupported, query.Geometry, query.Timing),
            TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Unavailable, rejected.Status);
        Assert.AreEqual(OrbitalPredictionReason.PropagationFailure, rejected.Reason);
        Assert.AreEqual("unsupported-propagator-or-solar-model", Assert.ContainsSingle(rejected.Failures).Detail);
        Assert.IsEmpty(rejected.Products);
        Assert.AreEqual(0, rejected.PropagationEvaluations);

        var rejectedPass = await engine.FindPassesAsync(new(unsupported, 0), TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Unavailable, rejectedPass.Status);
        Assert.AreEqual(OrbitalPredictionReason.PropagationFailure, rejectedPass.Reason);
        Assert.AreEqual("unsupported-propagator-or-solar-model", Assert.ContainsSingle(rejectedPass.Failures).Detail);
        Assert.IsEmpty(rejectedPass.Products);
        Assert.AreEqual(0, rejectedPass.PropagationEvaluations);
    }

    private static OrbitalExposureTrackV1 ReadIssTrack(string filename) => OrbitalPredictionJson.ParseTrack(
        OrbitalCoordinateTestData.Bytes(Path.Combine("virtual-camera", "tracks", "iss"), filename));

    private static OrbitalSnapshot ReadSnapshot() => OrbitalSnapshot.Parse(
        OrbitalCoordinateTestData.Bytes(Path.Combine("virtual-camera", "snapshots", "six-facts"), "manifest.json"),
        OrbitalCoordinateTestData.Bytes(Path.Combine("virtual-camera", "snapshots", "six-facts"), "records.json")).Snapshot!;
}
