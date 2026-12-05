using System.Diagnostics;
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
    public void InstalledFrameCompletenessRequiresReopenedOverlayArtifactWhenSatellitesEnabled()
    {
        Assert.IsTrue(IsInstalledFrameComplete(
            terminalObserved: true, rawPublished: true, sceneCompleted: true, detectionSucceeded: true,
            satellites: true, satelliteStatus: "Complete", layerNodeCompleted: true, overlayVerified: true,
            requiresAssessment: true, assessmentReason: CausalSatelliteReason.Compared));

        // Layer node Completed without reopening and validating the capture-bound overlay cannot be credited.
        Assert.IsFalse(IsInstalledFrameComplete(
            terminalObserved: true, rawPublished: true, sceneCompleted: true, detectionSucceeded: true,
            satellites: true, satelliteStatus: "Complete", layerNodeCompleted: true, overlayVerified: false,
            requiresAssessment: true, assessmentReason: CausalSatelliteReason.Compared));

        // Baseline arm (satellites disabled) does not require a satellite overlay.
        Assert.IsTrue(IsInstalledFrameComplete(
            terminalObserved: true, rawPublished: true, sceneCompleted: true, detectionSucceeded: true,
            satellites: false, satelliteStatus: null, layerNodeCompleted: false, overlayVerified: false,
            requiresAssessment: false, assessmentReason: null));
    }

    [TestMethod]
    public void CombinedWithSurveyScoreRejectsAbsentOrIncompleteSurveysWithoutInstalledFallback()
    {
        // Absent survey must NOT fall back to installedTerminalMs and must count as a scored miss.
        var absent = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: true, installedTerminalMs: 2100d,
            survey: null, surveyCompleteMs: null, nextArrivalMs: 5000d);
        Assert.IsFalse(absent.SurveyComplete);
        Assert.IsFalse(absent.CompleteWithSurvey);
        Assert.IsNull(absent.CombinedWithSurveyMs);
        Assert.IsTrue(absent.MissedCombinedWithSurvey);

        // Survey with any incomplete batch must NOT be credited even if it finished quickly.
        var incompleteBatch = new FullPopulationSurveySummary(PopulationCount, PopulationCount, 40_000, 12, 0, IncompleteBatches: 1, 0, 100, 650d);
        var partial = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: true, installedTerminalMs: 2100d,
            survey: incompleteBatch, surveyCompleteMs: 1800d, nextArrivalMs: 5000d);
        Assert.IsFalse(partial.SurveyComplete);
        Assert.IsFalse(partial.CompleteWithSurvey);
        Assert.IsNull(partial.CombinedWithSurveyMs);
        Assert.IsTrue(partial.MissedCombinedWithSurvey);

        // Survey that visited fewer objects than requested must NOT be credited.
        var underVisited = new FullPopulationSurveySummary(PopulationCount, PopulationCount - 1, 40_000, 12, 0, IncompleteBatches: 0, 0, 100, 650d);
        var incompleteVisit = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: true, installedTerminalMs: 2100d,
            survey: underVisited, surveyCompleteMs: 1800d, nextArrivalMs: 5000d);
        Assert.IsFalse(incompleteVisit.SurveyComplete);
        Assert.IsFalse(incompleteVisit.CompleteWithSurvey);
        Assert.IsNull(incompleteVisit.CombinedWithSurveyMs);
        Assert.IsTrue(incompleteVisit.MissedCombinedWithSurvey);

        // Complete survey + complete installed within cutoff passes using max(installed, survey).
        var completeSurvey = new FullPopulationSurveySummary(PopulationCount, PopulationCount, 40_000, 12, 0, IncompleteBatches: 0, 0, 100, 650d);
        var passed = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: true, installedTerminalMs: 2100d,
            survey: completeSurvey, surveyCompleteMs: 2450d, nextArrivalMs: 5000d);
        Assert.IsTrue(passed.SurveyComplete);
        Assert.IsTrue(passed.CompleteWithSurvey);
        Assert.AreEqual(2450d, passed.CombinedWithSurveyMs);
        Assert.IsFalse(passed.MissedCombinedWithSurvey);

        // Complete survey on a degraded (installed-incomplete) exposure still counts as a combined miss.
        var degraded = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: false, installedTerminalMs: 2100d,
            survey: completeSurvey, surveyCompleteMs: 1800d, nextArrivalMs: 5000d);
        Assert.IsTrue(degraded.SurveyComplete);
        Assert.IsFalse(degraded.CompleteWithSurvey);
        Assert.AreEqual(2100d, degraded.CombinedWithSurveyMs);
        Assert.IsTrue(degraded.MissedCombinedWithSurvey);

        // Baseline arm does not produce combined-with-survey scores.
        var baseline = EvaluateCombinedWithSurvey(
            satellites: false, scored: true, installedComplete: true, installedTerminalMs: 1500d,
            survey: null, surveyCompleteMs: null, nextArrivalMs: 5000d);
        Assert.IsFalse(baseline.SurveyComplete);
        Assert.IsFalse(baseline.CompleteWithSurvey);
        Assert.IsNull(baseline.CombinedWithSurveyMs);
        Assert.IsFalse(baseline.MissedCombinedWithSurvey);
    }

    [TestMethod]
    public void CombinedWithSurveyScoreRejectsShortFullyVisitedSurvey()
    {
        // A 64-of-64 short survey with zero incomplete batches must NOT earn 16,754-object full-population credit.
        var shortSurvey = new FullPopulationSurveySummary(
            ConfiguredObjectCount, ConfiguredObjectCount, 5_000, 12, 0, IncompleteBatches: 0, 0, 100, 120d);
        var result = EvaluateCombinedWithSurvey(
            satellites: true, scored: true, installedComplete: true, installedTerminalMs: 2100d,
            survey: shortSurvey, surveyCompleteMs: 1800d, nextArrivalMs: 5000d);
        Assert.IsFalse(result.SurveyComplete);
        Assert.IsFalse(result.CompleteWithSurvey);
        Assert.IsNull(result.CombinedWithSurveyMs);
        Assert.IsTrue(result.MissedCombinedWithSurvey);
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

    [TestMethod]
    public void CenteredStageTrackerSeparatesWorkerPickupExecutionAndObserverReadbackAdditively()
    {
        var centerCaptureId = Guid.NewGuid();
        const string windowId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var tracker = new SiloStockStoreTests.CadenceCenteredStageTracker("/tmp/unused.db", CancellationToken.None);
        tracker.SetCenterCapture(centerCaptureId);

        long Ticks(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000d);
        var t0 = Ticks(10_000);
        tracker.RecordJournalWindowClosed(centerCaptureId, windowId, t0);
        tracker.RecordRegistrationPickup(centerCaptureId, t0 + Ticks(450));
        tracker.RecordJournalWindowSettled(windowId, t0 + Ticks(1_450));
        tracker.RecordSingleBaseStateAtSettled(alreadyExisted: true, registeredBeforeSettledMs: 9_800d);
        tracker.RecordBasePublishStart(windowIdentity: null, captureId: centerCaptureId, timestampOverride: t0 + Ticks(2_950));
        tracker.RecordDurableBaseCommitted(windowId, t0 + Ticks(2_965));
        tracker.RecordObserverFoundBase(t0 + Ticks(3_010));

        var snapshot = tracker.BuildSnapshot(settledObservedTs: t0 + Ticks(1_485), baseVisibleTs: t0 + Ticks(3_050));

        Assert.AreEqual(450d, snapshot.ClosureToRegistrationPickupMs!.Value, 0.5);
        Assert.AreEqual(1_000d, snapshot.RegistrationWorkMs!.Value, 0.5);
        Assert.AreEqual(35d, snapshot.SettledJournalToObserverMs!.Value, 0.5);
        Assert.AreEqual(1_600d, snapshot.SettledJournalToBaseMs!.Value, 0.5);
        Assert.AreEqual(1_500d, snapshot.SettledToBasePublishStartMs!.Value, 0.5);
        Assert.AreEqual(15d, snapshot.BasePublishWorkMs!.Value, 0.5);
        Assert.AreEqual(85d, snapshot.DurableBaseToObserverMs!.Value, 0.5);
        Assert.AreEqual(45d, snapshot.ObserverPollWaitMs!.Value, 0.5);
        Assert.AreEqual(40d, snapshot.ObserverSiloReopenMs!.Value, 0.5);
        Assert.IsTrue(snapshot.SingleBaseAlreadyExistedAtSettled);
        Assert.AreEqual(9_800d, snapshot.SingleBaseRegisteredBeforeSettledMs);
        Assert.AreEqual(
            snapshot.SettledJournalToBaseMs!.Value,
            snapshot.SettledToBasePublishStartMs!.Value + snapshot.BasePublishWorkMs!.Value + snapshot.DurableBaseToObserverMs!.Value,
            0.001);
        Assert.AreEqual(
            snapshot.DurableBaseToObserverMs!.Value,
            snapshot.ObserverPollWaitMs!.Value + snapshot.ObserverSiloReopenMs!.Value,
            0.001);
    }

    public TestContext TestContext { get; set; } = null!;
}
