using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using static HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo.CombinedCadenceQualificationSupport;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class SatelliteCadenceCombinedQualificationUnitTests
{
    [TestMethod]
    public void CombinedSchedulePins28BuffersWith25Scored6DegradedAnd4CrowdedExposures()
    {
        Assert.HasCount(CaptureCount, Schedule);
        Assert.AreEqual(2, Schedule.Count(static k => k == CombinedExposureKind.Warmup));
        Assert.AreEqual(1, Schedule.Count(static k => k == CombinedExposureKind.Sentinel));
        Assert.AreEqual(ScoredCount, Enumerable.Range(1, CaptureCount).Count(IsScoredOrdinal));
        Assert.AreEqual(6, Schedule.Count(IsDegraded));
        Assert.AreEqual(4, Schedule.Count(IsCrowded));
        Assert.AreEqual(CombinedExposureKind.Train12, KindForOrdinal(4));
        Assert.AreEqual(CombinedExposureKind.Clipping, KindForOrdinal(13));
        Assert.AreEqual(CombinedExposureKind.Clipping, KindForOrdinal(26));
    }

    [TestMethod]
    public void CombinedLatencySummaryEnforcesNearestRankAndP95Minimum()
    {
        var small = SummarizeLatencies([10d, 20d, 30d]);
        Assert.AreEqual(3, small.Count);
        Assert.AreEqual(20d, small.P50Ms);
        Assert.IsNull(small.P95Ms);
        Assert.AreEqual(30d, small.MaxMs);

        var twenty = SummarizeLatencies(Enumerable.Range(1, 20).Select(static i => (double?)i));
        Assert.AreEqual(20, twenty.Count);
        Assert.AreEqual(10d, twenty.P50Ms);
        Assert.AreEqual(19d, twenty.P95Ms);
        Assert.AreEqual(20d, twenty.MaxMs);
    }

    [TestMethod]
    public void CombinedCausalMissCountsIncompleteAndLateResultsAgainstFiveSecondAndNextArrivalCutoff()
    {
        Assert.IsFalse(IsCausalMiss(scored: false, complete: false, elapsedMs: 9000, nextArrivalMs: 5000));
        Assert.IsFalse(IsCausalMiss(scored: true, complete: true, elapsedMs: 2500, nextArrivalMs: 4980));
        Assert.IsTrue(IsCausalMiss(scored: true, complete: false, elapsedMs: 1200, nextArrivalMs: 5000));
        Assert.IsTrue(IsCausalMiss(scored: true, complete: true, elapsedMs: 4990, nextArrivalMs: 4980));
        Assert.IsTrue(IsCausalMiss(scored: true, complete: true, elapsedMs: 5000, nextArrivalMs: 5100));
        Assert.IsTrue(IsCausalMiss(scored: true, complete: true, elapsedMs: 2500, nextArrivalMs: null));
    }

    [TestMethod]
    public async Task CombinedPopulationCatalogMatchesPinned16754DigestAndCrowdedLimits()
    {
        var catalog = await LoadCatalogAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(PopulationCount, catalog.Active.ObjectIdentities.Count);
        Assert.AreEqual(FullCsvSha256, catalog.ActiveCsvSha256);
        Assert.AreEqual(ActiveManifestSha256, catalog.Active.Manifest.ManifestSha256);
        Assert.HasCount(CaptureOrbitalPredictionInput.MaximumTracks, catalog.ConfiguredObjects);
        Assert.AreEqual(64, catalog.ConfiguredObjects.Distinct(StringComparer.Ordinal).Count());
        Assert.HasCount(64, catalog.Stale.ObjectIdentities);
        Assert.AreEqual(48, TransientCandidateExtractionProfiles.EdgeCrowdedV1.MaximumCandidates);
    }

    [TestMethod]
    public async Task CombinedOpticalScenarioStaysWithinKeyframeAndSensorBoundsForW1AndW2()
    {
        var token = TestContext.CancellationToken;
        var catalog = await LoadCatalogAsync(token).ConfigureAwait(false);
        foreach (var color in new[] { false, true })
        {
            var rig = await LoadRigAsync(color, token).ConfigureAwait(false);
            var (scenario, keyframes, sources) = await BuildOpticalScenarioAsync(catalog, rig, color, token).ConfigureAwait(false);
            Assert.IsLessThanOrEqualTo(VirtualTransientScenarioDefinition.MaximumKeyframeCount, keyframes);
            Assert.IsLessThanOrEqualTo(VirtualTransientScenarioDefinition.MaximumPrimitiveCount, scenario.SensorTracks.Count);
            Assert.IsGreaterThanOrEqualTo(200, sources);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
