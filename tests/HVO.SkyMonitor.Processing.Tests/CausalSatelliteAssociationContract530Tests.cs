using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy;
using static HVO.SkyMonitor.Processing.CausalSatelliteAssociation;

namespace HVO.SkyMonitor.Processing.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Processing")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CausalSatelliteAssociationContract530Tests
{
    private static CausalSatelliteAssociationTests.MeasuredScene scene = null!;
    private static TransientCandidateV1 Measured => scene.Input.Extraction.Candidates.Single();
    private static OrbitalExposureTrackV1 Reference => scene.Product.Tracks.Single();
    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static async Task CreateScene(TestContext _) =>
        scene = await CausalSatelliteAssociationTests.CreateMeasuredScene().ConfigureAwait(false);

    [TestMethod]
    public void ReversingIntegratedStreakPreservesEveryScoreResidualAndReason()
    {
        var geometry = Measured.Geometry!;
        var reversed = WithCandidates([Measured with { Geometry = geometry with { Polyline = geometry.Polyline.Reverse().ToArray() } }]);
        var product = Population([Parallel(1, .1), Parallel(2, 0), Parallel(3, 8)]);
        var forward = AssessProduct(product);
        var backward = AssessProduct(product, reversed);

        Assert.AreNotEqual(forward.ExtractionIdentitySha256, backward.ExtractionIdentitySha256);
        var candidate = forward.Candidates.Single();
        Assert.AreEqual(CausalSatelliteDisposition.Ambiguous, candidate.Disposition);
        Assert.IsGreaterThan(0, candidate.ScoreSeparationMillionths!.Value);
        Assert.IsFalse(candidate.DirectionKnown);
        Assert.IsFalse(candidate.AngularSpeedKnown);
        CollectionAssert.AreEqual(OrbitalContract.SerializeCanonical(candidate), OrbitalContract.SerializeCanonical(backward.Candidates.Single()));
        Assert.AreEqual(forward.AlgorithmVersion, backward.AlgorithmVersion);
        Assert.AreEqual(forward.ThresholdVersion, backward.ThresholdVersion);
    }

    [TestMethod]
    public void BrightnessProfileSaturationAndShadowNeverSupplyAMagnitudeOrScoreBonus()
    {
        var steady = OrbitalPredictionJson.CreateTrack(Reference with
        { Samples = Reference.Samples.Select(s => s with { Illumination = OrbitalIllumination.Unknown }).ToArray() });
        var changing = Reference;
        var steadyProduct = Population([steady]);
        var original = AssessProduct(steadyProduct).Candidates.Single();
        var features = Measured.Features!;
        // ADU profiles have no calibrated magnitude. Keep geometry fixed while changing only measured photometry.
        var flare = features with
        {
            IntegratedSignalAdu = 80_000,
            PeakSignalAdu = ushort.MaxValue,
            SaturatedSampleCount = 1,
            BrightnessProfile = features.BrightnessProfile.Select((p, i) => p with { Value = i == 0 ? ushort.MaxValue : 20 }).ToArray()
        };
        var originalResiduals = original.Alternatives.Single().Residuals;
        Assert.IsFalse(originalResiduals.Saturated);
        Assert.IsFalse(originalResiduals.IlluminationChanges);
        Assert.AreNotEqual(steady.ProductSha256, changing.ProductSha256);
        foreach (var measuredFeatures in new[] { features, flare with { SaturatedSampleCount = 0 }, flare })
        {
            var input = WithCandidates([Measured with { Features = measuredFeatures }]);
            foreach (var track in new[] { steady, changing })
            {
                var actual = AssessProduct(Population([track]), input).Candidates.Single();
                var expected = original.Alternatives.Single() with
                {
                    TrackSha256 = track.ProductSha256,
                    Residuals = originalResiduals with { Saturated = measuredFeatures.SaturatedSampleCount > 0, IlluminationChanges = track == changing }
                };
                Assert.AreEqual(expected, actual.Alternatives.Single());
                Assert.AreEqual(original with { Alternatives = actual.Alternatives }, actual);
            }
        }
        Assert.AreEqual("Unknown", steadyProduct.PhysicalVisibility);
        var missingProfile = WithCandidates([Measured with { Features = features with { BrightnessProfile = [] } }]);
        Assert.ThrowsExactly<ArgumentException>(() => AssessProduct(steadyProduct, missingProfile));
    }

    [TestMethod]
    [DataRow(0.5)]
    [DataRow(0.8)]
    [DataRow(0.9)]
    public void ShadowShortenedStreakStaysUnidentifiedAndRetainsEvidence(double sunlitFraction)
    {
        // The extracted streak covers the sunlit prefix. Extend the prediction into shadow through shutter close.
        var first = Reference.Samples[0];
        var middle = Reference.Samples[1];
        var last = Reference.Samples[^1];
        var sunlitDuration = (last.Utc - first.Utc) * sunlitFraction;
        var firstPixel = first.Pixel!.Value;
        var lastPixel = last.Pixel!.Value;
        var shutterEndPixel = new PixelPoint(firstPixel.X + (lastPixel.X - firstPixel.X) / sunlitFraction,
            firstPixel.Y + (lastPixel.Y - firstPixel.Y) / sunlitFraction);
        OrbitalTrackSample[] samples =
        [
            first with { Illumination = OrbitalIllumination.Sunlit },
            middle with { Utc = first.Utc + sunlitDuration / 2, Illumination = OrbitalIllumination.Sunlit },
            last with { Utc = first.Utc + sunlitDuration, Illumination = OrbitalIllumination.Umbra },
            last with { Pixel = shutterEndPixel, Horizontal = scene.Mapping.PixelToSky(shutterEndPixel)!.Horizontal, Illumination = OrbitalIllumination.Umbra }
        ];
        var track = OrbitalPredictionJson.CreateTrack(Reference with
        {
            Samples = samples,
            Segments = [Reference.Segments.Single() with { SampleCount = samples.Length }],
            Sampling = Reference.Sampling with
            {
                AchievedMaximumStepSeconds = samples.Zip(samples.Skip(1), static (earlier, later) => (later.Utc - earlier.Utc).TotalSeconds).Max()
            }
        });

        var rawBytes = scene.Stars.Raw.Payload.ToArray();
        var extractionBytes = TransientCandidateExtractionJson.Serialize(scene.Input.Extraction);
        var assessment = AssessProduct(Population([track]));
        var reopened = CausalSatelliteAssociationJson.ParseAssessment(CausalSatelliteAssociationJson.Serialize(assessment));
        Assert.AreEqual(CausalSatelliteReason.Compared, reopened.Reason);
        var candidate = reopened.Candidates.Single();
        AssertIdentity(candidate);
        Assert.AreEqual(CausalSatelliteDisposition.Unidentified, candidate.Disposition);
        Assert.AreEqual(CausalSatelliteReason.NoPlausibleTrack, candidate.Reason);
        Assert.AreEqual(0, candidate.PlausibleTrackCount);
        var alternative = candidate.Alternatives.Single();
        Assert.AreEqual(track.ProductSha256, alternative.TrackSha256);
        Assert.IsFalse(alternative.Plausible);
        Assert.IsTrue(alternative.Residuals.IlluminationChanges);
        Assert.IsGreaterThan(alternative.Residuals.EnvelopePixels, alternative.Residuals.MaximumPathPixels);
        Assert.AreEqual(scene.Input.Capture, reopened.Capture);
        Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(rawBytes), reopened.Capture.RawSha256, ignoreCase: true);
        Assert.AreEqual(scene.Input.Extraction.ExtractionIdentitySha256, reopened.ExtractionIdentitySha256);
        CollectionAssert.AreEqual(rawBytes, scene.Stars.Raw.Payload.ToArray());
        CollectionAssert.AreEqual(extractionBytes, TransientCandidateExtractionJson.Serialize(scene.Input.Extraction));
    }

    [TestMethod]
    public async Task RetainedElementPredictionRejectsOpticalDetectionAndInventedMagnitude()
    {
        var fixture = new CaptureOrbitalPredictionFixture();
        var input = fixture.Input();
        var (product, prediction) = await fixture.Run(input).ConfigureAwait(false);
        Assert.AreEqual("Unknown", prediction.PhysicalVisibility);
        Assert.ThrowsExactly<ArgumentException>(() => CaptureOrbitalPredictionJson.Serialize(prediction with { PhysicalVisibility = "Detected" }, input));
        var fabricated = JsonNode.Parse(product.Payload.Span)!.AsObject();
        fabricated["tracks"]![0]!["magnitude"] = -3;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fabricated);
        Assert.ThrowsExactly<JsonException>(() => CaptureOrbitalPredictionJson.Parse(bytes, input));
    }

    [TestMethod]
    public void PredictionAloneLeavesTheMeasuredLayerEmpty()
    {
        var product = Population([Reference]);
        Assert.AreEqual(CausalSatelliteDisposition.LikelySatellite, AssessProduct(product).Candidates.Single().Disposition);
        var empty = WithCandidates([]);
        var result = AssessProduct(product, empty);
        Assert.AreEqual(CausalSatelliteReason.NoCandidates, result.Reason);
        Assert.AreEqual(0, result.CandidateCount);
        Assert.IsEmpty(result.Candidates);
        Assert.AreEqual(1, result.TrackCount);
        Assert.AreEqual(empty.Extraction.ExtractionIdentitySha256, result.ExtractionIdentitySha256);
        Assert.AreEqual(scene.Prediction(product).Pin, result.Prediction);
        Assert.AreEqual("Unknown", product.PhysicalVisibility);
    }

    [TestMethod]
    [DataRow(0, CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack)]
    [DataRow(1, CausalSatelliteDisposition.LikelySatellite, CausalSatelliteReason.Compared)]
    [DataRow(6, CausalSatelliteDisposition.Ambiguous, CausalSatelliteReason.CompetingTracks)]
    public void EveryComparedTrackRetainsItsRankResidualsAndPins(int matches, CausalSatelliteDisposition disposition, CausalSatelliteReason reason)
    {
        var nearby = Enumerable.Range(1, matches).Select(i => Parallel(i, .02 * i));
        var tracks = nearby.Append(Parallel(21, 6)).Append(Parallel(22, 8)).ToArray();
        var extractionBytes = TransientCandidateExtractionJson.Serialize(scene.Input.Extraction);
        var result = AssessProduct(Population(tracks.Reverse().ToArray()));
        var bytes = CausalSatelliteAssociationJson.Serialize(result);
        var reopened = CausalSatelliteAssociationJson.ParseAssessment(bytes);
        CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(reopened));
        CollectionAssert.AreEqual(extractionBytes, TransientCandidateExtractionJson.Serialize(scene.Input.Extraction));
        var candidate = reopened.Candidates.Single();
        AssertIdentity(candidate);
        Assert.AreEqual(disposition, candidate.Disposition);
        Assert.AreEqual(reason, candidate.Reason);
        Assert.AreEqual(matches, candidate.PlausibleTrackCount);
        Assert.AreEqual("causal-satellite-polyline-v2", reopened.AlgorithmVersion);
        Assert.AreEqual("causal-satellite-compatibility-v2", reopened.ThresholdVersion);
        Assert.AreEqual(scene.Solution.SolutionIdentitySha256, reopened.Astrometry!.SolutionSha256);
        Assert.AreEqual(scene.Solution.Uncertainty!.Clock, reopened.Astrometry.Clock);
        Assert.AreEqual(scene.Solution.Uncertainty.IdentitySha256, reopened.Astrometry.UncertaintySha256, ignoreCase: true);
        Assert.AreEqual(scene.SnapshotId, reopened.Prediction.SnapshotId);
        Assert.AreEqual(scene.Product.Input.Model, reopened.Prediction.Model);
        CollectionAssert.AreEqual(tracks.Select(t => t.ProductSha256).ToArray(), candidate.Alternatives.Select(a => a.TrackSha256).ToArray());
        CollectionAssert.AreEqual(OrbitalContract.SerializeCanonical(candidate),
            OrbitalContract.SerializeCanonical(AssessProduct(Population(tracks)).Candidates.Single()));
        for (var i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i];
            var alternative = candidate.Alternatives[i];
            var pin = reopened.Tracks.Single(t => t.TrackSha256 == alternative.TrackSha256);
            Assert.AreEqual(track.Lineage.RecordSha256, pin.RecordSha256);
            Assert.AreEqual(track.Lineage.ObjectIdentity, pin.ObjectIdentity);
            Assert.AreEqual(track.Lineage.Freshness, pin.Freshness);
            Assert.AreEqual(track.CoveredInterval, pin.CoveredInterval);
            Assert.AreEqual(track.Uncertainty, pin.Uncertainty);
            var r = alternative.Residuals;
            Assert.AreEqual(.5, r.DetectorPixels);
            Assert.AreEqual(scene.Solution.Residuals.VerificationRmsPixels, r.VerificationRmsPixels);
            Assert.IsGreaterThan(0, r.PosePixels!.Value);
            Assert.IsGreaterThan(0, r.ClockPixels);
            Assert.IsGreaterThan(0, r.SamplingPixels);
            Assert.IsNull(r.OrbitPixels);
            Assert.AreEqual(Math.Max(1, r.DetectorPixels + 2 * r.VerificationRmsPixels + r.PosePixels.Value + r.ClockPixels + r.SamplingPixels),
                r.EnvelopePixels, 1e-12);
            var error = Math.Max(r.MaximumPathPixels / r.EnvelopePixels,
                Math.Max(r.MaximumEndpointPixels / (2 * r.EnvelopePixels), r.RelativeLengthError / .25));
            Assert.AreEqual((int)Math.Round(1_000_000 / (1 + error)), alternative.ScoreMillionths);
            Assert.AreEqual(i < matches, alternative.Plausible);
        }
        int? separation = matches > 1 ? candidate.Alternatives[0].ScoreMillionths - candidate.Alternatives[1].ScoreMillionths : null;
        Assert.AreEqual(separation, candidate.ScoreSeparationMillionths);
    }

    [TestMethod]
    public void MixedMeasurementQualityRetainsEveryEventAndObservation()
    {
        var geometry = Measured.Geometry!;
        var offset = geometry with
        {
            Bounds = geometry.Bounds with { Y = geometry.Bounds.Y + 8 },
            Polyline = geometry.Polyline.Select(p => p with { Y = p.Y + 8 }).ToArray()
        };
        var degenerate = geometry with { Polyline = [geometry.Polyline[0], geometry.Polyline[0]] };
        var candidates = new[] { geometry, offset, degenerate }.Select((g, i) => Candidate(i + 1) with { Geometry = g }).ToArray();
        var input = WithCandidates(candidates);
        var original = TransientCandidateExtractionJson.Serialize(input.Extraction);
        var result = AssessProduct(Population([Reference]), input);
        CollectionAssert.AreEqual(candidates.Select(c => c.EventId).ToArray(), result.Candidates.Select(c => c.EventId).ToArray());
        CollectionAssert.AreEqual(candidates.Select(c => c.CandidateId).ToArray(), result.Candidates.Select(c => c.CandidateId).ToArray());
        CollectionAssert.AreEqual(input.ObservationIds.ToArray(), result.Candidates.Select(c => c.ObservationId).ToArray());
        CollectionAssert.AreEqual(new[] { CausalSatelliteDisposition.LikelySatellite, CausalSatelliteDisposition.Unidentified, CausalSatelliteDisposition.Unknown },
            result.Candidates.Select(c => c.Disposition).ToArray());
        CollectionAssert.AreEqual(new[] { CausalSatelliteReason.Compared, CausalSatelliteReason.NoPlausibleTrack, CausalSatelliteReason.MissingMeasuredGeometry },
            result.Candidates.Select(c => c.Reason).ToArray());
        CollectionAssert.AreEqual(original, TransientCandidateExtractionJson.Serialize(input.Extraction));
    }

    [TestMethod]
    public void EmptyCoverageAndUnavailableCoverageKeepDifferentOutcomesForTheSameObservation()
    {
        var empty = AssessProduct(Population([])).Candidates.Single();
        AssertIdentity(empty);
        Assert.AreEqual(CausalSatelliteDisposition.Unidentified, empty.Disposition);
        Assert.AreEqual(CausalSatelliteReason.NoPlausibleTrack, empty.Reason);
        Assert.AreEqual(0, empty.PlausibleTrackCount);
        Assert.IsEmpty(empty.Alternatives);
        var missing = Assess(scene.Input, null, scene.Solution, scene.Mapping);
        AssertWithheld(missing, CausalSatelliteReason.MissingSnapshot);
        Assert.IsNull(missing.Prediction.SnapshotId);
        var epoch = Reference.RequestedInterval.StartUtc.AddHours(-72);
        var stale = OrbitalPredictionJson.CreateTrack(Reference with
        {
            Lineage = Reference.Lineage with
            { EpochUtc = epoch, StartEpochAgeHours = 72, EndEpochAgeHours = (Reference.RequestedInterval.EndUtc - epoch).TotalHours, Freshness = OrbitalElementFreshness.Stale }
        });
        var staleResult = AssessProduct(Population([stale]));
        AssertWithheld(staleResult, CausalSatelliteReason.StaleSnapshot);
        Assert.AreEqual(OrbitalElementFreshness.Stale, staleResult.Tracks.Single().Freshness);
    }

    [TestMethod]
    public void WrongShutterAndClippingWithholdIdentityEvenBesideACompatibleTrack()
    {
        var later = new OrbitalUtcInterval(scene.Input.Capture.Exposure.EndUtc.AddSeconds(1), scene.Input.Capture.Exposure.EndUtc.AddSeconds(2));
        var timing = scene.Product.Input.Timing with { Exposure = later };
        var shifted = OrbitalPredictionJson.CreateTrack(Reference with
        {
            CoveredInterval = later,
            RequestedInterval = later,
            Timing = timing,
            Lineage = Reference.Lineage with
            {
                StartEpochAgeHours = (later.StartUtc - Reference.Lineage.EpochUtc).TotalHours,
                EndEpochAgeHours = (later.EndUtc - Reference.Lineage.EpochUtc).TotalHours
            },
            Samples = Reference.Samples.Select(s => s with { Utc = later.StartUtc + (s.Utc - Reference.RequestedInterval.StartUtc) }).ToArray()
        });
        var wrongShutter = Population([shifted]) with { Input = scene.Product.Input with { Timing = timing } };
        AssertWithheld(AssessProduct(wrongShutter), CausalSatelliteReason.ExposureNotCovered);
        var clipped = OrbitalPredictionJson.CreateTrack(Parallel(2, 0) with
        { Segments = [new(0, 3, OrbitalClipReason.Sensor, OrbitalClipReason.WindowBoundary)] });
        var result = AssessProduct(Population([Parallel(1, 0), clipped]));
        var candidate = result.Candidates.Single();
        AssertIdentity(candidate);
        Assert.AreEqual(CausalSatelliteDisposition.Unknown, candidate.Disposition);
        Assert.AreEqual(CausalSatelliteReason.ClippedTrack, candidate.Reason);
        Assert.AreEqual(1, candidate.PlausibleTrackCount);
        Assert.IsTrue(candidate.Alternatives.Single().Plausible);
        Assert.AreEqual(CausalSatelliteReason.ClippedTrack, result.Tracks.Single(t => t.TrackSha256 == clipped.ProductSha256).Reason);
    }

    [TestMethod]
    public async Task WeakAstrometryAndPoorClockRetainTheMeasurementAndWithholdTheMatch()
    {
        var stars = scene.Stars;
        var evidence = scene.Prediction(scene.Product);
        var goodClock = stars.Context with { Clock = scene.Solution.Uncertainty!.Clock };
        var weak = await new ProcessingRecipeExecutor().ExecuteAsync(stars.Request(goodClock,
            options: MeasuredAstrometryFixture.Options with { Uncertainty = new(MinimumFittingStars: 200) })).ConfigureAwait(false);
        var weakFit = MeasuredAstrometryJson.Parse(weak.Products.Single().Payload);
        Assert.IsFalse(weakFit.Uncertainty!.IsAvailable);
        AssertWithheld(Assess(scene.Input, evidence, weakFit, scene.Mapping), CausalSatelliteReason.UnqualifiedAstrometry);

        var poorClock = goodClock with { Clock = goodClock.Clock! with { MaximumErrorSeconds = .2 } };
        var poor = await new ProcessingRecipeExecutor().ExecuteAsync(stars.Request(poorClock)).ConfigureAwait(false);
        var poorFit = MeasuredAstrometryJson.Parse(poor.Products.Single().Payload);
        var result = Assess(scene.Input, evidence, poorFit, scene.Mapping);
        AssertWithheld(result, CausalSatelliteReason.ClockUnqualified);
        Assert.AreEqual(.2, result.Astrometry!.Clock!.MaximumErrorSeconds);
    }

    [TestMethod]
    public void FrozenGeometryControlsQuantifyRecallFalseMatchesAndMeteorMisclassifications()
    {
        // Labels belong to the scorer. Only geometry, IDs and uncertainties enter Compare.
        PixelPoint[] line = [new(12, 24), new(24, 24), new(36, 24)];
        PixelPoint[] curve = [new(12, 24), new(24, 26), new(36, 24)];
        var straight = new ProjectedTrack(Reference.ProductSha256, line, .15, .1, .02, .04, null, false);
        var bent = straight with { TrackSha256 = Parallel(2, 0).ProductSha256, Points = curve };
        var cases = new (PixelPoint[] Measured, ProjectedTrack[] Tracks, string? ExpectedTrack, bool Meteor)[]
        {
            (line, [straight], straight.TrackSha256, false),
            (curve.Reverse().ToArray(), [straight, bent], bent.TrackSha256, false),
            ([new(12, 24.25), new(36, 24.25)], [straight], straight.TrackSha256, false),
            ([new(24, 12), new(24, 36)], [straight], null, true), // crossing meteor
            ([new(20, 24), new(28, 24)], [straight], null, true), // short collinear meteor
            ([new(12, 29), new(36, 29)], [straight], null, false), // parallel near miss
            ([new(38, 24), new(62, 24)], [straight], null, false) // same line outside the shutter segment
        };
        int correct = 0, falseMatches = 0, meteorMisclassifications = 0;
        foreach (var item in cases)
        {
            var actual = Compare(Measured.EventId, Measured.CandidateId, scene.Input.ObservationIds.Single(),
                item.Measured.ToArray(), .5, false, item.Tracks, null, CancellationToken.None);
            AssertIdentity(actual);
            if (item.ExpectedTrack is not null)
            {
                if (actual.Disposition == CausalSatelliteDisposition.LikelySatellite && actual.Alternatives[0].TrackSha256 == item.ExpectedTrack)
                    correct++;
            }
            else
            {
                if (actual.Alternatives.Any(a => a.Plausible)) falseMatches++;
                if (item.Meteor && actual.Disposition == CausalSatelliteDisposition.LikelySatellite) meteorMisclassifications++;
                Assert.AreEqual(CausalSatelliteDisposition.Unidentified, actual.Disposition);
            }
        }
        Assert.AreEqual((3, 3), (correct, cases.Count(c => c.ExpectedTrack is not null)));
        Assert.AreEqual((0, 4), (falseMatches, cases.Count(c => c.ExpectedTrack is null)));
        Assert.AreEqual((0, 2), (meteorMisclassifications, cases.Count(c => c.Meteor)));
    }

    [TestMethod]
    public void MaximumPopulationAccountsForEveryComparisonAndRefusesTheNextTrack()
    {
        var candidates = Enumerable.Range(1, MaximumCandidates).Select(Candidate).ToArray();
        var input = WithCandidates(candidates);
        var tracks = Enumerable.Range(1, MaximumTracks).Select(i => Parallel(i, .013 * i)).ToArray();
        var assessment = AssessProduct(Population(tracks), input);
        var bytes = CausalSatelliteAssociationJson.Serialize(assessment);
        var reopened = CausalSatelliteAssociationJson.ParseAssessment(bytes);
        Assert.AreEqual(48, reopened.CandidateCount);
        Assert.AreEqual(64, reopened.TrackCount);
        CollectionAssert.AreEqual(candidates.Select(c => c.CandidateId).ToArray(), reopened.Candidates.Select(c => c.CandidateId).ToArray());
        CollectionAssert.AreEqual(input.ObservationIds.ToArray(), reopened.Candidates.Select(c => c.ObservationId).ToArray());
        var expected = tracks.Select(t => t.ProductSha256).ToArray();
        foreach (var candidate in reopened.Candidates)
        {
            Assert.AreEqual(CausalSatelliteDisposition.Ambiguous, candidate.Disposition);
            Assert.AreEqual(64, candidate.PlausibleTrackCount);
            CollectionAssert.AreEquivalent(expected, candidate.Alternatives.Select(a => a.TrackSha256).ToArray());
        }
        Assert.AreEqual(3072, reopened.Candidates.Sum(c => c.Alternatives.Count));
        Assert.IsGreaterThan(1024 * 1024, bytes.Length);
        Assert.IsLessThanOrEqualTo(CausalSatelliteAssociationJson.MaximumAssessmentBytes, bytes.Length);
        CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(reopened));
        var reordered = AssessProduct(Population(tracks.Reverse().ToArray()), input);
        Assert.AreNotEqual(assessment.Prediction.PredictionSha256, reordered.Prediction.PredictionSha256);
        CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(reordered with { Prediction = assessment.Prediction }));
        TestContext.WriteLine($"48 observations × 64 tracks = 3,072 retained comparisons, {bytes.Length} canonical assessment bytes.");

        var over = AssessProduct(Population([.. tracks, Parallel(65, 0)]), input);
        Assert.AreEqual(CausalSatelliteReason.TrackLimit, over.Reason);
        Assert.AreEqual(65, over.TrackCount);
        Assert.IsEmpty(over.Tracks);
        CollectionAssert.AreEqual(candidates.Select(c => c.CandidateId).ToArray(), over.Candidates.Select(c => c.CandidateId).ToArray());
        Assert.IsTrue(over.Candidates.All(c => c.Disposition == CausalSatelliteDisposition.Unknown &&
            c.Reason == CausalSatelliteReason.TrackLimit && c.Alternatives.Count == 0));

        var tooManyCandidates = WithCandidates([.. candidates, Candidate(49)]);
        var refused = AssessProduct(Population(tracks), tooManyCandidates);
        Assert.AreEqual(CausalSatelliteReason.CandidateLimit, refused.Reason);
        Assert.AreEqual(49, refused.CandidateCount);
        Assert.IsEmpty(refused.Candidates);
        Assert.IsEmpty(refused.Tracks);
    }

    [TestMethod]
    public void AssessmentRefusesOneByteAboveTheCanonicalLimit()
    {
        var assessment = AssessProduct(Population([Reference]));
        var track = assessment.Tracks.Single();
        var maximum = CausalSatelliteAssociationJson.MaximumAssessmentBytes;
        var padding = maximum - CausalSatelliteAssociationJson.Serialize(assessment).Length;
        var bounded = assessment with { Tracks = [track with { SourceDataset = track.SourceDataset + new string('x', padding) }] };
        var bytes = CausalSatelliteAssociationJson.Serialize(bounded);
        Assert.HasCount(maximum, bytes);
        Assert.AreEqual(bounded.Tracks.Single().SourceDataset, CausalSatelliteAssociationJson.ParseAssessment(bytes).Tracks.Single().SourceDataset);

        var oversized = bounded with { Tracks = [track with { SourceDataset = track.SourceDataset + new string('x', padding + 1) }] };
        Assert.AreEqual("association-byte-bound",
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(oversized)).Message);
        var oversizedBytes = OrbitalContract.SerializeCanonical(oversized);
        Assert.HasCount(maximum + 1, oversizedBytes);
        Assert.AreEqual("association-byte-bound",
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(oversizedBytes)).Message);
    }

    [TestMethod]
    [DataRow("causal-satellite-compatibility-v1")]
    [DataRow("causal-satellite-compatibility-v2")]
    public void HistoricalTopFourRemainByteIdenticalAndNewAssessmentsRejectLostPlausibleTracks(string historicalThreshold)
    {
        var current = AssessProduct(Population(Enumerable.Range(1, 6).Select(i => Parallel(i, .01 * i)).ToArray()));
        var candidate = current.Candidates.Single();
        Assert.AreEqual(6, candidate.PlausibleTrackCount);
        var truncated = current with { Candidates = [candidate with { Alternatives = candidate.Alternatives.Take(4).ToArray() }] };
        var historical = truncated with { AlgorithmVersion = "causal-satellite-polyline-v1", ThresholdVersion = historicalThreshold };
        var bytes = OrbitalContract.SerializeCanonical(historical);
        var reopened = CausalSatelliteAssociationJson.ParseAssessment(bytes);
        Assert.HasCount(4, reopened.Candidates.Single().Alternatives);
        Assert.AreEqual(6, reopened.Candidates.Single().PlausibleTrackCount);
        CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(reopened));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(OrbitalContract.SerializeCanonical(truncated)));
    }

    [TestMethod]
    public void PolylineV2RejectsCompatibilityV1Thresholds()
    {
        var current = AssessProduct(Population([Reference]));
        var incompatible = current with { ThresholdVersion = "causal-satellite-compatibility-v1" };
        var bytes = OrbitalContract.SerializeCanonical(incompatible);
        Assert.AreEqual("association-assessment-binding",
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(bytes)).Message);
    }

    [TestMethod]
    public void HistoricalPolylineV1RejectsFiveAlternatives()
    {
        var tracks = Enumerable.Range(1, 5).Select(i => Parallel(i, .01 * i)).ToArray();
        var current = AssessProduct(Population(tracks));
        Assert.HasCount(5, current.Candidates.Single().Alternatives);
        var historical = current with { AlgorithmVersion = "causal-satellite-polyline-v1" };
        var bytes = OrbitalContract.SerializeCanonical(historical);
        Assert.AreEqual("association-candidate-binding",
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(bytes)).Message);
    }

    [TestMethod]
    public void HistoricalPolylineV1RejectsAssessmentsAboveItsByteLimit()
    {
        const int historicalMaximumBytes = 512 * 1024;
        var current = AssessProduct(Population([Reference]));
        var historical = current with { AlgorithmVersion = "causal-satellite-polyline-v1" };
        var track = historical.Tracks.Single();
        // Use an ASCII dataset label to exceed the byte limit without exceeding the alternative limit.
        var padding = historicalMaximumBytes - CausalSatelliteAssociationJson.Serialize(historical).Length + 1;
        var oversized = historical with { Tracks = [track with { SourceDataset = track.SourceDataset + new string('x', padding) }] };
        var bytes = OrbitalContract.SerializeCanonical(oversized);
        Assert.AreEqual(historicalMaximumBytes + 1, bytes.Length);
        Assert.AreEqual("association-byte-bound",
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(bytes)).Message);
    }

    private static void AssertIdentity(CausalSatelliteCandidateV1 candidate)
    {
        Assert.AreEqual(Measured.EventId, candidate.EventId);
        Assert.AreEqual(Measured.CandidateId, candidate.CandidateId);
        Assert.AreEqual(scene.Input.ObservationIds.Single(), candidate.ObservationId);
        Assert.IsFalse(candidate.DirectionKnown);
        Assert.IsFalse(candidate.AngularSpeedKnown);
    }

    private static void AssertWithheld(CausalSatelliteAssessmentV1 result, CausalSatelliteReason reason)
    {
        var candidate = result.Candidates.Single();
        AssertIdentity(candidate);
        Assert.AreEqual(scene.Input.Extraction.ExtractionIdentitySha256, result.ExtractionIdentitySha256);
        Assert.AreEqual(CausalSatelliteDisposition.Unknown, candidate.Disposition);
        Assert.AreEqual(reason, candidate.Reason);
        Assert.AreEqual(0, candidate.PlausibleTrackCount);
        Assert.IsNull(candidate.ScoreSeparationMillionths);
        Assert.IsEmpty(candidate.Alternatives);
    }

    private static TransientCandidateV1 Candidate(int i)
    {
        var id = new Guid(i, 7, 530, new byte[8]);
        return Measured with
        {
            CandidateId = id,
            EventId = new Guid(i, 8, 530, new byte[8]),
            Extraction = Measured.Extraction with { OriginatingCandidateId = id }
        };
    }

    private static CausalSatelliteExtractionV1 WithCandidates(TransientCandidateV1[] candidates)
    {
        var original = scene.Input.Extraction;
        var options = original.Options with { MaximumCandidates = Math.Max(original.Options.MaximumCandidates, candidates.Length) };
        var recipe = TransientCandidateExtractionFactory.ComputeRecipeIdentitySha256(options);
        var receipt = original with
        {
            Options = options,
            OptionsIdentitySha256 = TransientCandidateExtractionFactory.ComputeOptionsIdentitySha256(options),
            Candidates = candidates.Select(c => c with { Extraction = c.Extraction with { RecipeIdentitySha256 = recipe } }).ToArray()
        };
        receipt = receipt with { ExtractionIdentitySha256 = TransientCandidateExtractionFactory.ComputeExtractionIdentitySha256(receipt) };
        var ids = candidates.Length == 1 ? scene.Input.ObservationIds : candidates.Select((_, i) => new Guid(i + 1, 9, 530, new byte[8])).ToArray();
        return scene.Input with { Extraction = receipt, ObservationIds = ids };
    }

    private static OrbitalExposureTrackV1 Parallel(int id, double offsetY)
    {
        var lineage = Reference.Lineage with
        {
            RecordSha256 = id.ToString("X64", CultureInfo.InvariantCulture),
            ObjectIdentity = new("norad", (900000000 + id).ToString(CultureInfo.InvariantCulture))
        };
        var samples = Reference.Samples.Select(s =>
        {
            var point = s.Pixel!.Value with { Y = s.Pixel.Value.Y + offsetY };
            return s with { Pixel = point, Horizontal = scene.Mapping.PixelToSky(point)!.Horizontal };
        }).ToArray();
        return OrbitalPredictionJson.CreateTrack(Reference with { Lineage = lineage, Samples = samples });
    }

    private static CaptureOrbitalPredictionV1 Population(OrbitalExposureTrackV1[] tracks) => scene.Product with { Tracks = tracks };

    private static CausalSatelliteAssessmentV1 AssessProduct(CaptureOrbitalPredictionV1 product, CausalSatelliteExtractionV1? input = null) =>
        Assess(input ?? scene.Input, scene.Prediction(product), scene.Solution, scene.Mapping);
}
