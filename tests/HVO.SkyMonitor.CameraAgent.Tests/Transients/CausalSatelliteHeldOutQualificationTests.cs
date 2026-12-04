using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestProperty("Area", "Transients")]
[DoNotParallelize] // Bound concurrent full-frame evaluations within the shard.
public sealed class CausalSatelliteHeldOutQualificationTests
{
    private const int Size = 512;
    private const string Agent = "causal-qualification";
    private const string Dataset = "synthetic:held-out";
    private static readonly DateTimeOffset Start = new(2026, 10, 22, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumFrameGap = TimeSpan.FromSeconds(30);
    private static readonly AstrometricClockFacts GoodClock = new("synthetic-clock",
        AstrometricClockSynchronization.Synchronized, .002, null);
    private static readonly OrbitalObjectIdentity Primary = new("norad", "900000101");
    private static readonly OrbitalObjectIdentity Neighbor = new("norad", "900000102");
    private static readonly ObserverLocation Observer = new(0, 0, 0);
    private static readonly CameraRigConfig Rig = new(
        new(Agent, Size, Size, 2, SensorColorMode.Mono, CameraPixelFormat.Mono16),
        new("EquidistantFisheye", 0, 180, 0, LensKind.Fisheye, Size / 2, Size / 2, 232,
            FocalLengthXPixels: 144, CalibrationVersion: Agent),
        new(90, 0, 17),
        new(Exposure, Exposure, Exposure, 1, 1),
        Readout: new(new(0, 0, Size, Size), 1, 1, FrameBinningAlgorithm.IdentityV1, CameraPixelFormat.Mono16,
            16, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.IdentityV1, FrameLevelCodeSpace.StoredContainer,
            0, ushort.MaxValue));
    private static readonly FrameLayoutDescriptor Layout = SensorReadoutResolver.Resolve(Rig.Sensor, Rig.Readout!).Layout;
    private static readonly ProjectionContext Projection = RigProjectionContextFactory.Create(Rig);
    private static readonly ProjectedSceneImageTransformV1 ImageTransform = ProjectedSceneImageTransformV1.Identity(Size, Size);
    private static readonly string RigHash = RigProjectionContextFactory.CreateProfileHashSha256(Rig);
    private static readonly string CalibrationHash = CaptureContractJson.ComputeCanonicalJsonSha256(Rig.Optics);
    private static readonly RecipeIdentityDescriptor RawRecipe = RecipeIdentityDescriptor.Create(
        "synthetic-raw", "1.0.0", "causal-qualification-v1", JsonSerializer.SerializeToElement(new { }));

    // The labels and expected outcomes are used by the scorer after both production stages finish.
    private static readonly SceneCase[] SatelliteAndAmbiguousScenes =
    [
        new(Scene.Crossing, CausalSatelliteDisposition.LikelySatellite, CausalSatelliteReason.Compared, 1),
        new(Scene.BrightFade, CausalSatelliteDisposition.LikelySatellite, CausalSatelliteReason.Compared, 1),
        new(Scene.NearParallel, CausalSatelliteDisposition.Ambiguous, CausalSatelliteReason.CompetingTracks, 2)
    ];

    private static readonly SceneCase[] BoundaryScenes =
    [
        new(Scene.FaintBoundaryMatch, CausalSatelliteDisposition.LikelySatellite, CausalSatelliteReason.Compared, 1),
        new(Scene.SpatialNearMiss, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack, 0)
    ];

    private static readonly SceneCase[] MeteorScenes =
    [
        new(Scene.ShortCollinearMeteor, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack, 0, Meteor: true),
        new(Scene.CrossingMeteor, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack, 0, Meteor: true),
        new(Scene.WrongShutterMeteor, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack, 0, Meteor: true)
    ];

    private static readonly SceneCase[] OtherConfuserScenes =
    [
        new(Scene.AircraftLike, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack, 0),
        new(Scene.HotPixel, null, CausalSatelliteReason.NoCandidates, 0)
    ];

    private static readonly SceneCase[] SnapshotScenes =
    [
        new(Scene.Stale, CausalSatelliteDisposition.Unknown, CausalSatelliteReason.StaleSnapshot, 0),
        new(Scene.Missing, CausalSatelliteDisposition.Unknown, CausalSatelliteReason.MissingSnapshot, 0)
    ];

    private static readonly SceneCase[] GeometryAndTimingScenes =
    [
        new(Scene.WeakGeometry, CausalSatelliteDisposition.Unknown, CausalSatelliteReason.UnqualifiedAstrometry, 0),
        new(Scene.PoorClock, CausalSatelliteDisposition.Unknown, CausalSatelliteReason.ClockUnqualified, 0),
        new(Scene.Clipped, CausalSatelliteDisposition.Unknown, CausalSatelliteReason.ClippedTrack, 0)
    ];

    private static readonly SceneCase[] Cohort =
        [.. SatelliteAndAmbiguousScenes, .. BoundaryScenes, .. MeteorScenes, .. OtherConfuserScenes, .. SnapshotScenes, .. GeometryAndTimingScenes];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task FrozenRawSatelliteAndAmbiguousScenesMatchExpectedTracks() => AssertScenesAsync(SatelliteAndAmbiguousScenes);

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task FrozenRawBoundaryPairUsesIdenticalPixels()
    {
        var results = await AssertScenesAsync(BoundaryScenes).ConfigureAwait(false);
        var boundaryMatch = results.Single(static result => result.Case.Scene == Scene.FaintBoundaryMatch);
        var nearMiss = results.Single(static result => result.Case.Scene == Scene.SpatialNearMiss);
        CollectionAssert.AreEqual(
            boundaryMatch.Input.Extraction.OrderedSources.Select(static source => source.Source.Locator.Artifact.ChecksumSha256).ToArray(),
            nearMiss.Input.Extraction.OrderedSources.Select(static source => source.Source.Locator.Artifact.ChecksumSha256).ToArray(),
            "The two boundary cases must use the same raw pixels at every temporal position.");
    }

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task FrozenRawMeteorsRejectFalseAssociation() => AssertScenesAsync(MeteorScenes);

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task FrozenRawAircraftAndHotPixelRejectFalseAssociation() => AssertScenesAsync(OtherConfuserScenes);

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task FrozenRawUnavailableSnapshotsWithholdAssociation() => AssertScenesAsync(SnapshotScenes);

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task FrozenRawUnqualifiedGeometryAndTimingWithholdAssociation() => AssertScenesAsync(GeometryAndTimingScenes);

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void FrozenRawCohortHasPredeclaredPopulation()
    {
        CollectionAssert.AreEquivalent(Enum.GetValues<Scene>(), Cohort.Select(static scenario => scenario.Scene).ToArray());
        Assert.AreEqual((15, 14, 3, 6, 3, 5), (Cohort.Length,
            Cohort.Count(static scenario => scenario.HasOpticalStreak),
            Cohort.Count(static scenario => scenario.ExpectsPrimaryMatch),
            Cohort.Count(static scenario => scenario.IsConfuser),
            Cohort.Count(static scenario => scenario.IsConfuser && scenario.Meteor),
            Cohort.Count(static scenario => scenario.ExpectsUnknown)));
    }

    private async Task<Evaluation[]> AssertScenesAsync(SceneCase[] scenes)
    {
        var token = TestContext.CancellationToken;
        var field = await CreateFieldAsync(token).ConfigureAwait(false);
        var time = ReadTimeData();
        var results = new List<Evaluation>(scenes.Length);
        var associationTime = TimeSpan.Zero;
        foreach (var scenario in scenes)
        {
            var target = RenderFrame(field, scenario.Scene, 0);
            var frames = new Dictionary<int, RawFrame>
            {
                [-2] = RenderFrame(field, scenario.Scene, -2),
                [-1] = RenderFrame(field, scenario.Scene, -1),
                [0] = target
            };
            var sources = await CreateSourcesAsync(frames, token).ConfigureAwait(false);
            var background = CausalBackground(sources, token);
            var input = Extract(scenario.Scene, target, sources, background, token);
            if (scenario.Scene is Scene.FaintBoundaryMatch or Scene.SpatialNearMiss)
            {
                var noiseRms = BackgroundResidualRms(sources[0].Input.Pixels.Span, background.Product!.Pixels.Span);
                TestContext.WriteLine(FormattableString.Invariant($"{scenario.Scene}: off-streak residual RMS={noiseRms:R} ADU"));
                Assert.IsTrue(noiseRms is > 10 and < 20, scenario.Scene.ToString());
            }
            var repeatedSources = await CreateSourcesAsync(frames, token).ConfigureAwait(false);
            var repeated = Extract(scenario.Scene, target, repeatedSources, CausalBackground(repeatedSources, token), token);
            var prediction = CreatePrediction(target.Descriptor, scenario.Scene, time);
            var (solution, mapping) = await FitAsync(field, target, scenario.Scene, token).ConfigureAwait(false);

            var started = Stopwatch.GetTimestamp();
            var assessment = CausalSatelliteAssociation.Assess(input, prediction.Evidence, solution, mapping, token);
            var repeatedAssessment = CausalSatelliteAssociation.Assess(repeated, prediction.Evidence, solution, mapping, token);
            associationTime += Stopwatch.GetElapsedTime(started);

            var candidates = assessment.Candidates;
            TestContext.WriteLine($"{scenario.Scene}: candidates={assessment.CandidateCount}, " +
                $"dispositions={string.Join(",", candidates.Select(static c => c.Disposition))}, " +
                $"reasons={string.Join(",", candidates.Select(static c => c.Reason).DefaultIfEmpty(assessment.Reason))}, " +
                $"plausible={candidates.Sum(static c => c.PlausibleTrackCount)}");
            CollectionAssert.AreEqual(TransientCandidateExtractionJson.Serialize(input.Extraction),
                TransientCandidateExtractionJson.Serialize(repeated.Extraction), scenario.Scene.ToString());
            CollectionAssert.AreEqual(CausalSatelliteAssociationJson.Serialize(assessment),
                CausalSatelliteAssociationJson.Serialize(repeatedAssessment), scenario.Scene.ToString());
            var result = new Evaluation(scenario, input, prediction, solution, assessment);
            WriteResiduals(result);
            results.Add(result);
        }

        var optical = results.Where(static result => result.Case.HasOpticalStreak).ToArray();
        var matched = results.Where(static result => result.Case.ExpectsPrimaryMatch).ToArray();
        var confusers = results.Where(static result => result.Case.IsConfuser).ToArray();
        var meteors = confusers.Where(static result => result.Case.Meteor).ToArray();
        var adverse = results.Where(static result => result.Case.ExpectsUnknown).ToArray();
        var missed = optical.Count(static result => result.Input.Extraction.Candidates.Count == 0);
        var correctTracks = matched.Count(static result => result.Assessment.Candidates.Any(candidate =>
            candidate.Disposition == CausalSatelliteDisposition.LikelySatellite &&
            candidate.Alternatives is [{ Plausible: true } best, ..] &&
            result.Assessment.Tracks.Any(track => track.TrackSha256 == best.TrackSha256 && track.ObjectIdentity == Primary)));
        var falseMatches = confusers.Count(HasPlausibleTrack);
        var meteorFalseMatches = meteors.Count(HasPlausibleTrack);
        var withheld = adverse.Count(static result => result.Assessment.Candidates is [var candidate] &&
            candidate.Disposition == CausalSatelliteDisposition.Unknown && candidate.Reason == result.Case.Reason);
        TestContext.WriteLine($"Missed={missed}/{optical.Length}, correct={correctTracks}/{matched.Length}, " +
            $"false={falseMatches}/{confusers.Length}, meteor false={meteorFalseMatches}/{meteors.Length}, " +
            $"unknown={withheld}/{adverse.Length}");
        TestContext.WriteLine(FormattableString.Invariant($"Repeated association calls: {associationTime.TotalMilliseconds:F1} ms"));

        Assert.HasCount(scenes.Length, results);
        Assert.AreEqual((0, matched.Length, 0, 0, adverse.Length), (missed, correctTracks, falseMatches, meteorFalseMatches, withheld));

        // The group budgets sum to at most the original two-second cohort bound.
        var groupBudget = TimeSpan.FromTicks(TimeSpan.FromSeconds(2).Ticks * scenes.Length / Cohort.Length);
        Assert.IsLessThan(groupBudget, associationTime);
        foreach (var result in results)
            AssertCase(result);
        return results.ToArray();
    }

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task CausalExtractionRequiresHistoryAndRejectsFutureFrames()
    {
        var token = TestContext.CancellationToken;
        var field = await CreateFieldAsync(token).ConfigureAwait(false);
        var frames = Enumerable.Range(-2, 5).ToDictionary(static offset => offset,
            offset => RenderFrame(field, Scene.Crossing, offset));
        var sources = await CreateSourcesAsync(frames, token).ConfigureAwait(false);
        var causal = CausalBackground(sources, token);
        var input = Extract(Scene.Crossing, frames[0], sources, causal, token);
        CollectionAssert.AreEqual(new[] { TransientTemporalPosition.NMinus2, TransientTemporalPosition.NMinus1, TransientTemporalPosition.N },
            input.Extraction.OrderedSources.Select(static source => source.Position).ToArray());
        Assert.HasCount(1, input.Extraction.Candidates);

        var startup = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [], [], MaximumFrameGap), token);
        var gap = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2]], [], MaximumFrameGap), token);
        Assert.AreEqual(TransientTemporalBackgroundReasonCodes.MissingSource, startup.ReasonCode);
        Assert.AreEqual(TransientTemporalBackgroundReasonCodes.MissingSource, gap.ReasonCode);
        Assert.IsNull(startup.Product);
        Assert.IsNull(gap.Product);
        var future = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2], sources[-1], sources[1]], [], MaximumFrameGap), token);
        Assert.AreEqual(TransientTemporalBackgroundReasonCodes.InvalidRequest, future.ReasonCode);
        Assert.IsNull(future.Product);

        var centered = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CenteredFinal,
            sources[0], [sources[-2], sources[-1], sources[1], sources[2]], [], MaximumFrameGap), token);
        var centeredInput = Extract(Scene.Crossing, frames[0], sources, centered, token,
            extractionUtc: frames[2].Descriptor.Timing.DurableIngressUtc);
        Assert.HasCount(1, centeredInput.Extraction.Candidates);
        var rejected = Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociation.Assess(centeredInput, null, null, null, token));
        Assert.AreEqual("association-extraction-binding", rejected.Message);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task CoordinatorPublishesExactCausalCrossingAssessment()
    {
        var token = TestContext.CancellationToken;
        var field = await CreateFieldAsync(token).ConfigureAwait(false);
        var frames = Enumerable.Range(-2, 3).ToDictionary(static offset => offset,
            offset => RenderFrame(field, Scene.Crossing, offset));
        var target = frames[0];
        var sources = await CreateSourcesAsync(frames, token).ConfigureAwait(false);
        var input = Extract(Scene.Crossing, target, sources, CausalBackground(sources, token), token);
        var prediction = CreatePrediction(target.Descriptor, Scene.Crossing, ReadTimeData());
        var (solution, mapping) = await FitAsync(field, target, Scene.Crossing, token).ConfigureAwait(false);
        var direct = CausalSatelliteAssociation.Assess(input, prediction.Evidence, solution, mapping, token);
        AssertCase(new(Cohort.Single(static scenario => scenario.Scene == Scene.Crossing), input, prediction, solution, direct));

        var root = Directory.CreateTempSubdirectory("causal-");
        try
        {
            using var journal = new CausalSatelliteJournal(root.FullName);
            var reader = new RetainedInputs(input.Capture, new(prediction.Evidence, solution, mapping));
            using var coordinator = new CausalSatelliteCoordinator(journal, reader, Options.Create(new CameraAgentHostOptions
            {
                TransientDetection = new() { Mode = TransientOperatingMode.Edge, CausalSatelliteAssociationEnabled = true }
            }), new CaptureClock(target.Descriptor.Timing.DurableIngressUtc), NullLogger<CausalSatelliteCoordinator>.Instance);
            await coordinator.AdmitAsync(input, token).ConfigureAwait(false);
            Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            var captureId = input.Capture.CaptureId;
            Assert.AreEqual(CausalSatelliteWorkState.Completed,
                await journal.ReadWorkStateAsync(captureId, input.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
            var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(captureId, null, token).ConfigureAwait(false));
            var retained = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.IsNotNull(retained);
            var bytes = CausalSatelliteAssociationJson.Serialize(direct);
            Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(bytes), id);
            CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(retained));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static bool HasPlausibleTrack(Evaluation result) => result.Assessment.Candidates.Any(static candidate =>
        candidate.PlausibleTrackCount > 0 || candidate.Disposition == CausalSatelliteDisposition.LikelySatellite ||
        candidate.Alternatives.Any(static alternative => alternative.Plausible));

    private void WriteResiduals(Evaluation result)
    {
        foreach (var alternative in result.Assessment.Candidates.SelectMany(static candidate => candidate.Alternatives))
        {
            var track = result.Assessment.Tracks.Single(track => track.TrackSha256 == alternative.TrackSha256);
            var residuals = alternative.Residuals;
            var pathRatio = residuals.MaximumPathPixels / residuals.EnvelopePixels;
            var endpointRatio = residuals.MaximumEndpointPixels / (2 * residuals.EnvelopePixels);
            var lengthRatio = residuals.RelativeLengthError / .25;
            var margin = 1 - Math.Max(pathRatio, Math.Max(endpointRatio, lengthRatio));
            TestContext.WriteLine(FormattableString.Invariant(
                $"{result.Case.Scene}/{track.ObjectIdentity.CatalogNumber}: plausible={alternative.Plausible}, score={alternative.ScoreMillionths}, path={residuals.MaximumPathPixels:R}, endpoint={residuals.MaximumEndpointPixels:R}, relative length={residuals.RelativeLengthError:R}, envelope={residuals.EnvelopePixels:R}, pose={residuals.PosePixels:R}, path margin={residuals.EnvelopePixels - residuals.MaximumPathPixels:R}, decision margin={margin:R}"));
        }
    }

    private static double BackgroundResidualRms(ReadOnlySpan<byte> target, ReadOnlySpan<byte> background)
    {
        // This 32x32 patch is inside the aperture and away from the injected streak.
        const int side = 32;
        var sumSquares = 0d;
        for (var y = 216; y < 216 + side; y++)
        {
            for (var x = 304; x < 304 + side; x++)
            {
                var index = (y * Size + x) * sizeof(ushort);
                var residual = BinaryPrimitives.ReadUInt16LittleEndian(target[index..]) -
                    BinaryPrimitives.ReadUInt16LittleEndian(background[index..]);
                sumSquares += (double)residual * residual;
            }
        }
        return Math.Sqrt(sumSquares / (side * side));
    }

    private static void AssertCase(Evaluation result)
    {
        var (scenario, input, prediction, solution, assessment) = result;
        var label = scenario.Scene.ToString();
        Assert.AreEqual(input.Capture, assessment.Capture, label);
        Assert.AreEqual(new OrbitalUtcInterval(Start, Start + Exposure), assessment.Capture.Exposure, label);
        Assert.AreEqual(input.Extraction.ExtractionIdentitySha256, assessment.ExtractionIdentitySha256, label);
        Assert.AreEqual(prediction.Pin, assessment.Prediction, label);
        Assert.AreEqual(solution.SolutionIdentitySha256, assessment.Astrometry?.SolutionSha256, label);
        Assert.AreEqual(solution.Uncertainty?.Clock, assessment.Astrometry?.Clock, label);
        Assert.AreEqual(CausalSatelliteAssociation.AlgorithmVersion, assessment.AlgorithmVersion, label);
        Assert.AreEqual(CausalSatelliteAssociation.ThresholdVersion, assessment.ThresholdVersion, label);
        if (scenario.Disposition is null)
        {
            Assert.AreEqual(0, assessment.CandidateCount, label);
            Assert.IsEmpty(input.Extraction.Candidates, label);
            Assert.IsEmpty(assessment.Candidates, label);
            Assert.AreEqual(scenario.Reason, assessment.Reason, label);
            return;
        }

        var measured = Assert.ContainsSingle(input.Extraction.Candidates, label);
        var assessed = Assert.ContainsSingle(assessment.Candidates, label);
        Assert.AreEqual(1, assessment.CandidateCount, label);
        Assert.AreEqual((measured.EventId, measured.CandidateId, input.ObservationIds[0]),
            (assessed.EventId, assessed.CandidateId, assessed.ObservationId), label);
        Assert.AreEqual(scenario.Disposition.Value, assessed.Disposition, label);
        Assert.AreEqual(scenario.Reason, assessed.Reason, label);
        Assert.AreEqual(scenario.PlausibleTracks, assessed.PlausibleTrackCount, label);
        Assert.IsFalse(assessed.DirectionKnown, label);
        Assert.IsFalse(assessed.AngularSpeedKnown, label);
        Assert.HasCount(prediction.Tracks.Count, assessment.Tracks, label);
        foreach (var track in prediction.Tracks)
        {
            var pin = assessment.Tracks.Single(actual => actual.TrackSha256 == track.ProductSha256);
            Assert.AreEqual((track.Lineage.RecordSha256, track.Lineage.ObjectIdentity, input.Capture.Exposure),
                (pin.RecordSha256, pin.ObjectIdentity, pin.CoveredInterval), label);
        }

        if (scenario.Disposition == CausalSatelliteDisposition.Unknown)
        {
            Assert.AreEqual(scenario.Reason, assessment.Reason, label);
            Assert.IsEmpty(assessed.Alternatives, label);
            if (scenario.Scene == Scene.PoorClock)
            {
                var track = Assert.ContainsSingle(prediction.Tracks, label);
                Assert.AreEqual(.2, assessment.Astrometry?.Clock?.MaximumErrorSeconds, label);
                Assert.AreEqual(assessment.Astrometry?.Clock, track.Timing.Clock, label);
                Assert.AreEqual(.2, Assert.ContainsSingle(assessment.Tracks, label).Uncertainty.Clock.Value, label);
            }
            return;
        }

        Assert.HasCount(prediction.Tracks.Count, assessed.Alternatives, label);
        foreach (var alternative in assessed.Alternatives)
        {
            Assert.IsTrue(assessment.Tracks.Any(track => track.TrackSha256 == alternative.TrackSha256), label);
            var residuals = alternative.Residuals;
            Assert.IsGreaterThan(0, residuals.PosePixels!.Value, label);
            Assert.IsGreaterThan(0, residuals.ClockPixels, label);
            Assert.IsFalse(residuals.IlluminationChanges, label);
            Assert.AreEqual(scenario.Scene == Scene.BrightFade, residuals.Saturated, label);
        }
        if (scenario.Disposition == CausalSatelliteDisposition.Ambiguous)
        {
            var ranked = assessed.Alternatives.OrderByDescending(static alternative => alternative.ScoreMillionths)
                .ThenBy(static alternative => alternative.TrackSha256, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(ranked, assessed.Alternatives.ToArray(), label);
            Assert.IsTrue(assessed.Alternatives.All(static alternative => alternative.Plausible), label);
            CollectionAssert.AreEquivalent(new[] { Primary, Neighbor },
                assessment.Tracks.Select(static track => track.ObjectIdentity).ToArray(), label);
            Assert.HasCount(2, assessment.Tracks.Select(static track => track.RecordSha256).Distinct(StringComparer.Ordinal), label);
        }
        if (scenario.Scene == Scene.Crossing)
        {
            var ranked = assessed.Alternatives.Select(alternative =>
                (assessment.Tracks.Single(track => track.TrackSha256 == alternative.TrackSha256).ObjectIdentity, alternative.Plausible));
            CollectionAssert.AreEqual(new[] { (Primary, true), (Neighbor, false) }, ranked.ToArray(), label);
        }
        if (scenario.Scene is Scene.FaintBoundaryMatch or Scene.SpatialNearMiss or Scene.ShortCollinearMeteor)
        {
            var residuals = Assert.ContainsSingle(assessed.Alternatives, label).Residuals;
            Assert.IsGreaterThan(1, residuals.EnvelopePixels, label);
            Assert.IsLessThan(2 * residuals.EnvelopePixels, residuals.MaximumEndpointPixels, label);
            var pathRatio = residuals.MaximumPathPixels / residuals.EnvelopePixels;
            switch (scenario.Scene)
            {
                case Scene.FaintBoundaryMatch:
                    Assert.IsTrue(pathRatio is > .8 and < 1, label);
                    Assert.IsLessThan(.25, residuals.RelativeLengthError, label);
                    Assert.IsGreaterThan(Math.Max(1, residuals.EnvelopePixels - residuals.PosePixels!.Value), residuals.MaximumPathPixels, label);
                    break;
                case Scene.SpatialNearMiss:
                    Assert.IsTrue(pathRatio is > 1 and < 1.2, label);
                    Assert.IsLessThan(.25, residuals.RelativeLengthError, label);
                    break;
                case Scene.ShortCollinearMeteor:
                    Assert.IsLessThan(1, pathRatio, label);
                    Assert.IsGreaterThan(.25, residuals.RelativeLengthError, label);
                    break;
            }
        }
    }

    private static async Task<StarField> CreateFieldAsync(CancellationToken token)
    {
        var midpoint = Start + Exposure / 2;
        var stars = CompactAstrometryField.CreateStars(Projection, Observer, midpoint, offsetScale: 2);
        var catalog = new InMemoryCelestialCatalog(stars);
        var metadata = new CatalogMetadata(Agent, "1", new Uri("https://example.test/stellar-catalog"),
            MeasuredAstrometryFixture.Hash(Agent), "test-generated", "1");
        var visible = await new VisibleSceneBuilder(catalog).BuildAsync(new VisibleSceneRequest(
            midpoint, Observer, Projection, new CatalogQuery(7, 100), metadata, projectionVersion: Rig.Optics.CalibrationVersion), token)
            .ConfigureAwait(false);
        var pixels = MeasuredStellarAssociationFixtures.Field(Size, Size);
        var shifted = ProjectorFactory.Create(Projection with { RollDegrees = Projection.RollDegrees + .035 });
        foreach (var star in visible.Objects)
        {
            if (star.Kind == CelestialObjectKind.Star && shifted.Project(star.GeometricHorizontal) is { } point)
                MeasuredStellarAssociationFixtures.AddGaussian(pixels, point, 1.4, 1250, Size);
        }
        MeasuredStellarAssociationFixtures.AddNoise(pixels, 53003, 4);
        return new(stars, metadata, visible, MeasuredStellarAssociationFixtures.RawArtifact(pixels, width: Size, height: Size).Payload);
    }

    private static RawFrame RenderFrame(StarField field, Scene scene, int offset)
    {
        var pixels = field.Baseline.ToArray();
        if (scene is Scene.FaintBoundaryMatch or Scene.SpatialNearMiss)
        {
            var noise = new double[Size * Size];
            MeasuredStellarAssociationFixtures.AddNoise(noise, 53013 + offset, 12);
            for (var i = 0; i < noise.Length; i++)
                Add(i % Size, i / Size, (int)Math.Round(noise[i]));
        }
        if (scene == Scene.HotPixel)
        {
            Add(252, 236, 25_000);
        }
        else if (offset == 0)
        {
            switch (scene)
            {
                case Scene.BrightFade:
                    for (var x = 238; x <= 274; x++)
                        Add(x, 274, x is >= 249 and <= 251 ? ushort.MaxValue : 2_200 - 35 * (x - 238));
                    break;
                case Scene.FaintBoundaryMatch:
                case Scene.SpatialNearMiss:
                    for (var x = 234; x <= 272; x++)
                        Add(x, 220, 150);
                    break;
                case Scene.ShortCollinearMeteor:
                    for (var x = 244; x <= 258; x++)
                        Add(x, 220, 1_100);
                    break;
                case Scene.CrossingMeteor:
                    for (var y = 220; y <= 260; y++)
                        Add(252, y, 1_500);
                    break;
                case Scene.WrongShutterMeteor:
                    for (var x = 216; x <= 251; x++)
                        Add(x, 207, 1_500);
                    break;
                case Scene.AircraftLike:
                    for (var x = 271; x <= 307; x++)
                        Add(x, 287, x % 8 < 3 ? 3_200 : 700);
                    break;
                case Scene.NearParallel:
                    for (var x = 216; x <= 254; x++)
                        Add(x, 258, 1_100);
                    break;
                default:
                    for (var x = 233; x <= 271; x++)
                        Add(x, 233 + (x - 231) / 4, 1_100);
                    break;
            }
        }

        var sequence = 3 + offset;
        var start = Start.AddSeconds(5 * offset);
        var end = start + Exposure;
        var ingress = end.AddMilliseconds(20);
        var rigProfile = new ProfileIdentityDescriptor(Agent, "1", RigHash);
        var calibration = new ProfileIdentityDescriptor(Agent, "1", CalibrationHash);
        var fixtureProfile = new ProfileIdentityDescriptor(Agent, "1", MeasuredAstrometryFixture.Hash(Agent));
        var descriptor = new ReconstructionDescriptor(new(Agent, Agent, sequence, Id(scene, sequence, 1)),
            new(start, start, end, end.AddMilliseconds(10), ingress),
            new(Exposure, Exposure, 1, 1, null, null, null, null),
            new(rigProfile, calibration, fixtureProfile, fixtureProfile, fixtureProfile), Layout,
            new(Id(scene, sequence, 2), FrameArtifactRole.Raw, Agent, "source", ingress,
                [], RawRecipe, "application/x-hvo-frame", ProcessingIdentity.ComputePayloadSha256(pixels)));
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        var artifact = new ProcessingArtifact(capture.RawArtifactId, FrameArtifactRole.Raw, descriptor.Artifact.Variant,
            ProcessingIdentity.CreateRecipeIdentity(RawRecipe).IdentitySha256, descriptor.Artifact.MediaType, Layout, pixels,
            ingress, Exposure, new(RigHash, Agent, CalibrationHash, Agent, Agent, "night", Agent), sequence,
            ObservationStartedUtc: start, ObservationEndedUtc: end)
        { CaptureId = capture.CaptureId, DescriptorIdentitySha256 = capture.DescriptorSha256 };
        return new(descriptor, capture, artifact);

        void Add(int x, int y, int signal)
        {
            var pixel = pixels.AsSpan(2 * (y * Size + x), 2);
            var value = BinaryPrimitives.ReadUInt16LittleEndian(pixel);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel, (ushort)Math.Clamp(value + signal, 0, ushort.MaxValue));
        }
    }

    private static ValueTask<IReadOnlyDictionary<int, TransientTemporalSource>> CreateSourcesAsync(
        Dictionary<int, RawFrame> frames, CancellationToken token)
    {
        var sources = frames.ToDictionary(static pair => pair.Key, static pair =>
        {
            var (descriptor, capture, artifact) = pair.Value;
            var evidence = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion,
                artifact.ArtifactId, new(TransientWholeArtifactLocatorV1.CurrentSchemaVersion, TransientSourceLocatorKind.WholeArtifact,
                    new(artifact.ArtifactId, FrameArtifactRole.Raw, artifact.Variant, artifact.RecipeIdentitySha256, capture.RawSha256)),
                capture.Exposure.StartUtc, capture.Exposure.EndUtc, TransientTimingQuality.Reported, new(Agent, "1"));
            return new TransientMeasurementSource(artifact, evidence, Rig, new(Observer.LatitudeDegrees, Observer.LongitudeDegrees,
                Observer.ElevationMeters, "UTC"), descriptor.Location, capture.Exposure.StartUtc, Exposure);
        });
        // The fixed stellar pixels are removed by the temporal background. No drifting catalog mask is needed.
        return new TransientDetectorRuntime(new InMemoryCelestialCatalog([])).CreateSourcesAsync(sources, new(), token);
    }

    private static TransientTemporalBackgroundOutcome CausalBackground(IReadOnlyDictionary<int, TransientTemporalSource> sources,
        CancellationToken token) => TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2], sources[-1]], [], MaximumFrameGap), token);

    private static CausalSatelliteExtractionV1 Extract(Scene scene, RawFrame target,
        IReadOnlyDictionary<int, TransientTemporalSource> sources, TransientTemporalBackgroundOutcome background, CancellationToken token,
        DateTimeOffset? extractionUtc = null)
    {
        Assert.AreEqual(TransientTemporalBackgroundStatus.Produced, background.Status,
            $"{scene}: {background.ReasonCode}, {background.Field}");
        Assert.IsNotNull(background.Product);
        const int targetSequence = 3;
        var options = TransientCandidateExtractionProfiles.EdgeV1;
        var slots = Enumerable.Range(0, options.MaximumCandidates)
            .Select(index => new TransientCandidateIdentitySlot(Id(scene, targetSequence, 3 * index + 10),
                Id(scene, targetSequence, 3 * index + 11))).ToArray();
        var centered = background.Product.Descriptor.Kind == TransientTemporalBackgroundKind.CenteredFinal;
        var extraction = TransientDetectorRuntime.Extract(Agent, extractionUtc ?? target.Descriptor.Timing.DurableIngressUtc,
            background.Product, sources, slots, options, centered, token);
        Assert.IsNotNull(extraction.Descriptor, $"{scene}: {extraction.Status}, {extraction.ReasonCode}, {extraction.Field}");
        var observations = Enumerable.Range(0, extraction.Candidates.Count)
            .Select(index => Id(scene, targetSequence, 3 * index + 12)).ToArray();
        return new(target.Capture, extraction.Descriptor, sources[0].Input.Descriptor, observations);
    }

    private static async Task<(MeasuredAstrometrySolutionV1 Solution, AstrometricMapping Mapping)> FitAsync(
        StarField field, RawFrame target, Scene scene, CancellationToken token)
    {
        var (_, capture, raw) = target;
        var sky = ProjectedSceneJson.Create(ProjectedSceneKind.Predicted, field.Visible, ImageTransform,
            new(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256), Rig.Optics.CalibrationVersion, Agent);
        var executor = new ProcessingRecipeExecutor();
        var measuredOutcome = await executor.ExecuteAsync(MeasuredStellarAssociationFixtures.Request(raw, sky), token)
            .ConfigureAwait(false);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, measuredOutcome.Status, measuredOutcome.ReasonCode);
        var product = Assert.ContainsSingle(measuredOutcome.Products);
        var measured = new ProcessingArtifact(ProcessingIdentity.CreateArtifactId(product.OutputIdentitySha256), product.Role,
            product.Variant, product.Recipe.IdentitySha256, product.MediaType, null, product.Payload, raw.CreatedUtc, Exposure,
            raw.Compatibility, SourceArtifactIds: product.SourceArtifactIds)
        {
            ProductKind = product.Kind,
            SchemaVersion = product.SchemaVersion,
            ContentIdentitySha256 = product.ContentIdentitySha256,
            RecipeDescriptor = product.Recipe.Descriptor,
            CaptureId = capture.CaptureId
        };
        var associations = MeasuredStellarAssociationJson.Parse(measured.Payload).Associations;
        Assert.IsNotNull(associations);
        var context = new MeasuredAstrometryContextV1(MeasuredAstrometryContextV1.CurrentSchemaVersion,
            new(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
                MeasuredAstrometryFixture.Hash("synthetic-observer"), Observer, capture.Exposure.StartUtc, capture.Exposure.EndUtc,
                associations.Measurement.AlgorithmVersion, associations.Measurement.SettingsIdentitySha256),
            Projection, Rig.Optics.CalibrationVersion, capture.MeasuredLayoutSha256, field.Metadata, field.Stars, true, 7,
            AstrometricConventions.CoordinateModel, new(field.Metadata.Name, field.Metadata.Version, "fixture", "unspecified"),
            measured.ArtifactId, associations.AssociationIdentitySha256, measured.RecipeIdentitySha256, ClockForScene(scene), null);
        var systematicPixelSigma = scene switch
        {
            Scene.FaintBoundaryMatch or Scene.SpatialNearMiss => .75,
            Scene.ShortCollinearMeteor => 2.75,
            _ => .08
        };
        var uncertainty = new AstrometricUncertaintyOptions(SystematicPixelSigma: systematicPixelSigma);
        var options = MeasuredAstrometryFixture.Options with
        {
            Uncertainty = scene == Scene.WeakGeometry ? uncertainty with { MinimumFittingStars = 200 } : uncertainty
        };
        var request = new ProcessingExecutionRequest(BuiltInProcessingRecipes.MeasuredAstrometry,
            MeasuredAstrometryFixture.Json(options), ProcessingInputSelector.Raw(raw.Variant), [raw, measured], "astrometry",
            AuxiliaryInputs: [MeasuredAstrometryJson.ContextInput(context), MeasuredStellarAssociationFixtures.SceneAuxiliary(sky),
                new(BuiltInProcessingRecipes.MeasuredStellarAssociationsInputName, ProcessingAuxiliaryInputKind.Artifact,
                    ProcessingInputSelector.RecipeResult(measured.Role, measured.Variant, measured.RecipeIdentitySha256),
                    ArtifactId: measured.ArtifactId)]);
        var outcome = await executor.ExecuteAsync(request, token).ConfigureAwait(false);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, $"{scene}: {outcome.ReasonCode}, {outcome.Field}");
        var solution = MeasuredAstrometryJson.Parse(Assert.ContainsSingle(outcome.Products).Payload);
        Assert.IsTrue(solution.Assessment.HasMeasuredMapping, $"{scene}: {solution.Assessment.Reason}");
        Assert.IsNotNull(solution.Uncertainty);
        if (scene != Scene.PoorClock)
            Assert.AreEqual(scene != Scene.WeakGeometry, solution.Uncertainty.IsAvailable, solution.Uncertainty.ReasonCode);
        var calibration = new AstrometricCalibration(Projection, Rig.Optics.CalibrationVersion, capture.MeasuredLayoutSha256);
        return (solution, MeasuredAstrometryJson.ReconstructMapping(solution, calibration, associations));
    }

    private static OrbitalTimeData ReadTimeData()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Nominal");
        return OrbitalTimeData.FromFinals2000A(File.ReadAllBytes(Path.Combine(root, "predicted-2026.finals2000A")),
            File.ReadAllBytes(Path.Combine(root, "leap-seconds.list")));
    }

    private static AstrometricClockFacts ClockForScene(Scene scene) =>
        scene == Scene.PoorClock ? GoodClock with { MaximumErrorSeconds = .2 } : GoodClock;

    private static Prediction CreatePrediction(ReconstructionDescriptor capture, Scene scene, OrbitalTimeData time)
    {
        if (scene == Scene.Missing)
        {
            var missingBytes = CaptureSatelliteProducts.SerializeInput(new(CaptureSatelliteProducts.InputSchema, capture, Rig,
                Observer, null, null, null, null, null, "Bundled", null, "SnapshotUnavailable"));
            return new(CausalSatellitePredictionEvidence.Read(missingBytes, null, null),
                new(ProcessingIdentity.ComputePayloadSha256(missingBytes), null, null, null, null), []);
        }

        var snapshot = CreateSnapshot(scene);
        var exposure = new OrbitalUtcInterval(capture.Timing.ExposureStartedUtc, capture.Timing.ExposureEndedUtc);
        var timing = new OrbitalTimingFacts(exposure, OrbitalTimingBasis.Reported, capture.Timing.ReadoutCompletedUtc,
            OrbitalTimingBasis.Reported, "synthetic-shutter", ClockForScene(scene));
        var availability = new CaptureOrbitalAvailabilityV1(CaptureOrbitalAssessmentMode.OriginalAvailability,
            capture.Timing.DurableIngressUtc, capture.Timing.DurableIngressUtc, Start.AddDays(-1));
        var geometry = new OrbitalGeometryFacts(OrbitalGeometryBasis.ConfiguredRig, RigHash,
            CaptureContractJson.ComputeCanonicalJsonSha256(Layout.Readout!), Layout.Readout!, CalibrationHash, null, null,
            OrbitalProjectionCoordinates.ReadoutView, Projection, ImageTransform, HorizonPolicy.GeometricHorizon);
        var model = OrbitalPredictionModel.Create(time);
        var input = new CaptureOrbitalPredictionInput(capture, Observer, geometry, timing, model,
            new(2, 1, 12, 2, 1, 6, 1_000, .5, .1), availability, OrbitalSnapshotReadResult.Available(snapshot),
            new([new(Dataset, 0)]), snapshot.ObjectIdentities);
        var evidence = new CaptureSatelliteInputV1(CaptureSatelliteProducts.InputSchema, capture, Rig, Observer,
            input.SerializePlan(), snapshot.SerializeManifest(), snapshot.SerializePayload(), time.ExportEarthOrientation(),
            time.ExportLeapSeconds(), "Bundled", availability.TimeDataAvailableUtc, null);
        var evidenceBytes = CaptureSatelliteProducts.SerializeInput(evidence);
        var tracks = input.Plan.Selections.Where(static selection => selection.SelectedRecord is not null)
            .Select(selection => CreateTrack(scene, snapshot, input.Plan, selection)).ToArray();
        var stale = scene == Scene.Stale;
        OrbitalObjectFailure[] failures = stale ? [new(Primary, OrbitalPredictionReason.SelectionWithheld, "Stale elements")] : [];
        var output = new CaptureOrbitalPredictionV1(CaptureOrbitalPredictionJson.SchemaVersion, input.IdentitySha256,
            input.Plan, "Unknown", stale ? OrbitalExecutionStatus.Unavailable : OrbitalExecutionStatus.Complete,
            stale ? OrbitalPredictionReason.SelectionWithheld : OrbitalPredictionReason.None,
            input.Plan.Objects.Count, 0, tracks, failures);
        var predictionBytes = CaptureOrbitalPredictionJson.Serialize(output, input);
        return new(CausalSatellitePredictionEvidence.Read(evidenceBytes, predictionBytes, null),
            new(ProcessingIdentity.ComputePayloadSha256(evidenceBytes), ProcessingIdentity.ComputePayloadSha256(predictionBytes),
                snapshot.Manifest.ManifestSha256, availability, model), tracks);
    }

    private static OrbitalSnapshot CreateSnapshot(Scene scene)
    {
        var software = new OrbitalSoftwareIdentity("synthetic-elements", "1", MeasuredAstrometryFixture.Hash(Dataset));
        var model = new OrbitalElementModel("EARTH", "TEME", "UTC", "SGP4", OrbitalContract.GpDerivativeConvention,
            OrbitalContract.CelesTrakGpProfile, software, software);
        var epoch = Start.AddHours(scene == Scene.Stale ? -72 : -3);
        OrbitalObjectIdentity[] objects = scene is Scene.Crossing or Scene.NearParallel ? [Primary, Neighbor] : [Primary];
        var records = objects.Select((identity, index) => OrbitalContract.CreateRecord(new(string.Empty, identity, Dataset,
            null, null, null, null, null, epoch, null, null, model,
            new(15, .001, 50, 10, 20, 30 + index, 0, 0, 0, 0, "U", null, null)))).ToArray();
        var payload = OrbitalContract.SerializeCanonical(records);
        var source = new OrbitalSnapshotSource(Dataset, "Synthetic", Dataset, new Uri("https://example.test/elements"),
            Start.AddHours(-2), null, null, null, ProcessingIdentity.ComputePayloadSha256(payload), payload.Length, software,
            software, new Uri("https://example.test/terms"), "Generated for this cohort");
        return OrbitalSnapshot.Create(records, [source],
            new("synthetic-track-controls", OrbitalPopulationCompleteness.CompleteForRequestedPopulation, []));
    }

    private static OrbitalExposureTrackV1 CreateTrack(Scene scene, OrbitalSnapshot snapshot,
        CaptureOrbitalPredictionPlanV1 plan, OrbitalRecordSelection selection)
    {
        var record = selection.SelectedRecord!;
        var facts = selection.Candidates.Single(candidate => candidate.RecordSha256 == record.RecordSha256);
        var lineage = new OrbitalProductLineage(snapshot.Manifest.ManifestSha256, snapshot.Manifest.NormalizedPayloadSha256,
            record.RecordSha256, record.ObjectIdentity, record.SourceDataset, plan.SelectionPolicy.IdentitySha256, record.EpochUtc,
            facts.StartEpochAgeHours, facts.EndEpochAgeHours, facts.Freshness, facts.SourceValidity, plan.PopulationCoverage);
        var (start, end) = scene switch
        {
            Scene.Crossing when record.ObjectIdentity == Neighbor => (new PixelPoint(233.5, 224), new PixelPoint(271.5, 233.5)),
            Scene.BrightFade => (new PixelPoint(274.5, 274.5), new PixelPoint(238.5, 274.5)),
            Scene.FaintBoundaryMatch => (new PixelPoint(234.5, 222.15), new PixelPoint(272.5, 222.15)),
            Scene.SpatialNearMiss => (new PixelPoint(234.5, 222.55), new PixelPoint(272.5, 222.55)),
            Scene.ShortCollinearMeteor => (new PixelPoint(240.5, 220.5), new PixelPoint(262.5, 220.5)),
            Scene.WrongShutterMeteor => (new PixelPoint(251.5, 207.5), new PixelPoint(286.5, 207.5)),
            Scene.AircraftLike => (new PixelPoint(271.5, 278.5), new PixelPoint(307.5, 278.5)),
            Scene.NearParallel when record.ObjectIdentity == Neighbor => (new PixelPoint(216.5, 258.7), new PixelPoint(254.5, 258.7)),
            Scene.NearParallel => (new PixelPoint(216.5, 258.3), new PixelPoint(254.5, 258.3)),
            _ => (new PixelPoint(233.5, 234), new PixelPoint(271.5, 243.5))
        };
        var projector = ProjectorFactory.Create(plan.Geometry.Projection);
        PixelPoint?[] pixels = [start, new((start.X + end.X) / 2, (start.Y + end.Y) / 2), scene == Scene.Clipped ? null : end];
        var window = plan.Timing.Exposure;
        var samples = pixels.Select((pixel, index) => new OrbitalTrackSample(window.StartUtc.AddMilliseconds(500 * index),
            pixel is { } point ? projector.Unproject(point)!.Value : new(-10, 90), pixel, null, null, null, OrbitalIllumination.Unknown))
            .ToArray();
        var clipped = scene == Scene.Clipped;
        return OrbitalPredictionJson.CreateTrack(new(OrbitalPredictionJson.TrackSchemaVersion, string.Empty, lineage,
            window, window, plan.Observer, plan.Geometry, plan.Timing, plan.Model, samples,
            [new(0, clipped ? 2 : 3, OrbitalClipReason.WindowBoundary, clipped ? OrbitalClipReason.Aperture : OrbitalClipReason.WindowBoundary)],
            new(new(null, "degrees", "physical orbit error unknown"), new(plan.Timing.Clock.MaximumErrorSeconds, "seconds", "reported bound"),
                new(null, "pixels", "configured rig"), new(.05, "pixels", "synthetic sampling bound")),
            new(.5, .1, .5, .05), OrbitalExecutionStatus.Complete, OrbitalPredictionReason.None));
    }

    private static Guid Id(Scene scene, int sequence, int slot) =>
        new((int)scene, (short)sequence, (short)slot, 0x53, 0, 0, 0, 0, 0, 0, 3);

    private enum Scene
    {
        Crossing, BrightFade, CrossingMeteor, WrongShutterMeteor, AircraftLike, HotPixel, NearParallel, Stale, Missing, WeakGeometry,
        PoorClock, Clipped, FaintBoundaryMatch, SpatialNearMiss, ShortCollinearMeteor
    }
    private sealed record SceneCase(Scene Scene, CausalSatelliteDisposition? Disposition, CausalSatelliteReason Reason, int PlausibleTracks, bool Meteor = false)
    {
        public bool HasOpticalStreak => Disposition is not null;
        public bool ExpectsPrimaryMatch => Disposition == CausalSatelliteDisposition.LikelySatellite;
        public bool IsConfuser => Disposition is null or CausalSatelliteDisposition.Unidentified;
        public bool ExpectsUnknown => Disposition == CausalSatelliteDisposition.Unknown;
    }
    private sealed record RawFrame(ReconstructionDescriptor Descriptor, CausalSatelliteCaptureV1 Capture, ProcessingArtifact Artifact);
    private sealed record StarField(CelestialCatalogObject[] Stars, CatalogMetadata Metadata, VisibleScene Visible, ReadOnlyMemory<byte> Baseline);
    private sealed record Prediction(CausalSatellitePredictionEvidence Evidence, CausalSatellitePredictionPinV1 Pin, IReadOnlyList<OrbitalExposureTrackV1> Tracks);
    private sealed record Evaluation(SceneCase Case, CausalSatelliteExtractionV1 Input, Prediction Prediction,
        MeasuredAstrometrySolutionV1 Solution, CausalSatelliteAssessmentV1 Assessment);

    private sealed class CaptureClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RetainedInputs(CausalSatelliteCaptureV1 expected, CausalSatelliteInputs retained) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(expected, capture);
            return ValueTask.FromResult(retained);
        }
    }
}
