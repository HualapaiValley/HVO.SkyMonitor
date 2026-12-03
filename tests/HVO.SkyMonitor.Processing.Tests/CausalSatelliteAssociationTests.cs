using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using static HVO.SkyMonitor.Processing.CausalSatelliteAssociation;

namespace HVO.SkyMonitor.Processing.Tests;

[TestClass]
[TestCategory("Unit")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CausalSatelliteAssociationTests
{
    private static readonly Guid EventId = Guid.Parse("53000000-0000-0000-0000-000000000001");
    private static readonly Guid CandidateId = Guid.Parse("53000000-0000-0000-0000-000000000002");
    private static readonly Guid ObservationId = Guid.Parse("53000000-0000-0000-0000-000000000003");
    private static readonly PixelPoint[] Line = [new(18, 31), new(28, 31), new(38, 31)];
    private static readonly PixelPoint[] Curve = [new(18, 31), new(24, 33), new(28, 34), new(38, 31)];
    private static readonly PixelPoint[] Orthogonal = [new(28, 21), new(28, 31), new(28, 41)];
    private static readonly PixelPoint[] ShortMeteor = [new(23, 31), new(28, 31), new(32, 31)];
    private static readonly PixelPoint[] NearMiss = [new(18, 35), new(28, 35), new(38, 35)];

    [TestMethod]
    public void FrozenPositiveAndNegativeControls()
    {
        var direct = Evaluate(Line, [Track('A', Line)]);
        var reverse = Evaluate(Line.Reverse().ToArray(), [Track('A', Line)]);
        var curved = Evaluate(Curve, [Track('A', Curve)]);
        Assert.AreEqual(CausalSatelliteDisposition.LikelySatellite, direct.Disposition);
        Assert.AreEqual(CausalSatelliteDisposition.LikelySatellite, curved.Disposition);
        Assert.AreEqual(direct with { Alternatives = reverse.Alternatives }, reverse);
        CollectionAssert.AreEqual(direct.Alternatives.ToArray(), reverse.Alternatives.ToArray());
        Assert.IsFalse(reverse.DirectionKnown);
        Assert.IsFalse(reverse.AngularSpeedKnown);
        PixelPoint[] closed = [new(20, 20), new(20, 30), new(24, 28), new(21, 30), new(20, 20)];
        var closedForward = Evaluate(closed, [Track('A', closed)]);
        var closedReverse = Evaluate(closed.Reverse().ToArray(), [Track('A', closed)]);
        CollectionAssert.AreEqual(closedForward.Alternatives.ToArray(), closedReverse.Alternatives.ToArray());
        Assert.AreEqual(closedForward.Disposition, closedReverse.Disposition);
        foreach (var negative in new[] { Orthogonal, ShortMeteor, NearMiss })
        {
            var result = Evaluate(negative, [Track('A', Line)]);
            Assert.AreEqual(CausalSatelliteDisposition.Unidentified, result.Disposition);
            Assert.AreEqual(CandidateId, result.CandidateId);
            Assert.IsFalse(result.Alternatives.Single().Plausible);
        }
        Assert.AreEqual(CausalSatelliteDisposition.Unidentified, Evaluate(Line, []).Disposition);
        TestContext.WriteLine("Single-match recall 3/3. False matches 0/3. Meteor misclassifications 0/2.");
    }

    [TestMethod]
    public async Task ExactSnapshotStorageFailureIsDistinctFromMissingSnapshot()
    {
        var fixture = new CaptureSatelliteFixture();
        var external = CaptureSatelliteProducts.SerializeInput(fixture.Evidence with { SnapshotRecords = null });
        var predicted = await CaptureSatelliteProducts.PredictAsync(fixture.Evidence, fixture.Raw,
            "satellites", CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(predicted);

        var failed = CausalSatellitePredictionEvidence.Read(external, predicted.Payload,
            OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.StorageUnavailable));
        var missing = CausalSatellitePredictionEvidence.Read(external, predicted.Payload,
            OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.UnknownIdentity));
        Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, failed.Reason);
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, missing.Reason);
        Assert.AreEqual(missing.Pin, failed.Pin);
        Assert.IsNull(failed.Product);
    }

    [TestMethod]
    public void FrozenCrossingAndParallelAlternativesUseStableOrdering()
    {
        foreach (var competing in new[]
        {
            new PixelPoint[] { new(18, 30.9), new(28, 31), new(38, 31.1) },
            [new(18, 31.1), new(28, 31.1), new(38, 31.1)]
        })
        {
            var result = Evaluate(Line, [Track('B', competing), Track('A', Line)]);
            Assert.AreEqual(CausalSatelliteDisposition.Ambiguous, result.Disposition);
            CollectionAssert.AreEqual(new[] { Hash('A'), Hash('B') }, result.Alternatives.Select(a => a.TrackSha256).ToArray());
            Assert.IsNotNull(result.ScoreSeparationMillionths);
        }
        var tied = Evaluate(Line, [Track('E', Line), Track('D', Line), Track('C', Line), Track('B', Line), Track('A', Line)]);
        Assert.AreEqual(5, tied.PlausibleTrackCount);
        Assert.AreEqual(0, tied.ScoreSeparationMillionths);
        Assert.HasCount(5, tied.Alternatives);
        Assert.AreEqual(Hash('A'), tied.Alternatives[0].TrackSha256);
    }

    [TestMethod]
    public void CensoredPathsRetainAdverseEvidenceAndNeverAssert()
    {
        var incomplete = Evaluate(Line, [Track('A', Line)], CausalSatelliteReason.ExposureNotCovered);
        Assert.AreEqual(CausalSatelliteDisposition.Unknown, incomplete.Disposition);
        Assert.AreEqual(CausalSatelliteReason.ExposureNotCovered, incomplete.Reason);
        Assert.IsTrue(incomplete.Alternatives.Single().Plausible);
        var large = Evaluate(Line, [Track('A', Line) with { ClockPixels = 10, IlluminationChanges = true }]);
        Assert.AreEqual(CausalSatelliteReason.UncertaintyTooLarge, large.Reason);
        Assert.IsTrue(large.Alternatives.Single().Residuals.IlluminationChanges);
        Assert.IsTrue(large.Alternatives.Single().Residuals.Saturated);
        Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, Evaluate([Line[0], Line[0]], []).Reason);
        Assert.AreEqual(CausalSatelliteDisposition.LikelySatellite,
            Evaluate(Line, [Track('A', Line), Track('B', NearMiss)]).Disposition);
    }

    [TestMethod]
    public async Task CanonicalRecordPinnedPredictionAndExactOriginalBytesRoundTrip()
    {
        var fixture = new CaptureSatelliteFixture();
        var bytes = CaptureSatelliteProducts.SerializeInput(fixture.Evidence);
        var predicted = await CaptureSatelliteProducts.PredictAsync(fixture.Evidence, fixture.Raw,
            "satellites", CancellationToken.None).ConfigureAwait(false);
        var evidence = CausalSatellitePredictionEvidence.Read(bytes, predicted!.Payload, null);
        Assert.AreEqual(fixture.Snapshot.Manifest.ManifestSha256, evidence.Pin.SnapshotId);
        Assert.AreEqual(fixture.Input.Plan.Model, evidence.Pin.Model);
        Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(predicted.Payload), evidence.Pin.PredictionSha256);
        Assert.AreEqual(fixture.Input.Plan.Selections[0].SelectedRecord!.RecordSha256, evidence.Product!.Tracks[0].Lineage.RecordSha256);
        Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, CausalSatellitePredictionEvidence.Read(bytes, null, null).Reason);
        var capture = CausalSatelliteCaptureV1.FromDescriptor(fixture.Descriptor);
        Assert.AreEqual(fixture.Descriptor.Capture.CaptureId, capture.CaptureId);
        Assert.IsNotNull(capture.ReadoutSha256);
        Assert.IsNull(CausalSatelliteCaptureV1.FromDescriptor(fixture.Descriptor with { Layout = fixture.Descriptor.Layout with { Readout = null } }).ReadoutSha256);
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteCaptureV1.FromDescriptor(fixture.Descriptor with
        { Artifact = fixture.Descriptor.Artifact with { Role = FrameArtifactRole.Preview } }));
        var external = CaptureSatelliteProducts.SerializeInput(fixture.Evidence with { SnapshotRecords = null });
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, CausalSatellitePredictionEvidence.Read(external,
            predicted.Payload, OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.IntegrityFailure)).Reason);
        var absent = CausalSatellitePredictionEvidence.Read(external, predicted.Payload, null);
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, absent.Reason);
        Assert.AreEqual(evidence.Pin.PredictionSha256, absent.Pin.PredictionSha256);
        Assert.AreEqual(evidence.Pin, CausalSatellitePredictionEvidence.Read(external, predicted.Payload,
            OrbitalSnapshotReadResult.Available(fixture.Snapshot)).Pin with
        { EvidenceSha256 = evidence.Pin.EvidenceSha256 });

        var missing = CaptureSatelliteProducts.SerializeInput(fixture.Evidence with
        { SnapshotManifest = null, SnapshotRecords = null, UnavailableReason = "missing", Plan = null });
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, CausalSatellitePredictionEvidence.Read(missing, null, null).Reason);
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatellitePredictionEvidence.Read(
            new ReadOnlyMemory<byte>([.. bytes, (byte)' ']), predicted.Payload, null));
    }

    internal sealed record MeasuredScene(MeasuredAstrometryFixture Stars, CausalSatelliteExtractionV1 Input,
        MeasuredAstrometrySolutionV1 Solution, AstrometricMapping Mapping, CaptureOrbitalPredictionV1 Product, string SnapshotId)
    {
        internal CausalSatellitePredictionEvidence Prediction(CaptureOrbitalPredictionV1 product) => new(
            new(Hash('B'), ProcessingIdentity.ComputePayloadSha256(OrbitalContract.SerializeCanonical(product)),
                SnapshotId, product.Input.Availability, product.Input.Model), product, CausalSatelliteReason.Compared);
    }

    internal static async Task<MeasuredScene> CreateMeasuredScene()
    {
        const int first = 244;
        const int last = 266;
        const int row = 250;
        const int width = 512;
        const int signal = 1200;
        var f = await MeasuredAstrometryFixture.CreateAtAsync(0, addTransient: pixels =>
        {
            for (var x = first; x <= last; x++) pixels[row * width + x] += signal;
        }, stellarFluxScale: .18).ConfigureAwait(false);
        var clock = new AstrometricClockFacts("fixture", AstrometricClockSynchronization.Synchronized, .001, null);
        var good = f.Context with { Clock = clock };
        var options = MeasuredAstrometryFixture.Options with { Uncertainty = new(SystematicPixelSigma: .05) };
        var outcome = await new ProcessingRecipeExecutor().ExecuteAsync(f.Request(good, options: options)).ConfigureAwait(false);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, outcome.ReasonCode);
        var solution = MeasuredAstrometryJson.Parse(outcome.Products.Single().Payload);
        Assert.IsTrue(solution.Assessment.HasMeasuredMapping, solution.Assessment.Reason);
        Assert.IsTrue(solution.Uncertainty!.IsAvailable, solution.Uncertainty.Reason);
        var mapping = MeasuredAstrometryJson.ReconstructMapping(solution, f.Calibration, f.Associations);
        var priorPixels = f.Raw.Payload.ToArray();
        for (var x = first; x <= last; x++)
        {
            var offset = 2 * (row * width + x);
            BinaryPrimitives.WriteUInt16LittleEndian(priorPixels.AsSpan(offset),
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(priorPixels.AsSpan(offset)) - signal));
        }
        var start = f.Context.Frame.ExposureStartUtc;
        var end = f.Context.Frame.ExposureEndUtc;
        var sources = new[] { Source(-2), Source(-1), Source(0) };
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[2], [sources[0], sources[1]], [], TimeSpan.FromSeconds(30)));
        Assert.AreEqual(TransientTemporalBackgroundStatus.Produced, background.Status, background.ReasonCode);
        var identities = Enumerable.Range(0, MaximumCandidates).Select(i => new TransientCandidateIdentitySlot(
            new Guid(i + 1, 1, 530, new byte[8]), new Guid(i + 1, 2, 530, new byte[8]))).ToArray();
        var extracted = TransientCandidateExtractionFactory.Create(new("agent", end.AddSeconds(1), sources[2],
            background.Product!, sources, identities, TransientCandidateExtractionProfiles.EdgeV1));
        Assert.AreEqual(TransientCandidateExtractionStatus.Produced, extracted.Status, extracted.ReasonCode);
        Assert.HasCount(1, extracted.Candidates);
        var receipt = extracted.Descriptor!;
        var interval = new OrbitalUtcInterval(start, end);
        var capture = new CausalSatelliteCaptureV1(f.Context.Frame.CaptureId, f.Raw.ArtifactId, f.Context.Frame.SourcePayloadSha256,
            f.Context.Frame.SourceDescriptorSha256, Hash('A'), solution.ReadoutIdentitySha256.ToUpperInvariant(), width, width, interval);
        var input = new CausalSatelliteExtractionV1(capture, receipt, sources[2].Input.Descriptor, [ObservationId]);
        var nominal = new CaptureOrbitalPredictionFixture();
        var (_, output) = await nominal.Run().ConfigureAwait(false);
        var basis = output.Input.Geometry with { ReadoutIdentitySha256 = capture.ReadoutSha256! };
        var timing = output.Input.Timing with { Exposure = interval, ExposureBasis = OrbitalTimingBasis.Reported };
        var model = output.Input.Model with
        {
            EarthOrientationCoverage = new(start.AddDays(-1), end.AddDays(1)),
            EarthOrientationSha256 = Hash('D'),
            SolarShadowModelSha256 = Hash('E')
        };
        var plan = output.Input with { DescriptorSha256 = capture.DescriptorSha256, Observer = good.Frame.Observer, Geometry = basis, Timing = timing, Model = model };
        PixelPoint[] points = [new(first + .5, row + .5), new((first + last) / 2d + .5, row + .5), new(last + .5, row + .5)];
        var epoch = start.AddHours(-1);
        var track = OrbitalPredictionJson.CreateTrack(nominal.Track with
        {
            Model = model,
            Lineage = nominal.Track.Lineage with { EpochUtc = epoch, StartEpochAgeHours = 1, EndEpochAgeHours = (end - epoch).TotalHours },
            Uncertainty = nominal.Track.Uncertainty with { Sampling = new(.1, "pixels", "fixture sampling") },
            Geometry = basis,
            Observer = good.Frame.Observer,
            Timing = timing,
            RequestedInterval = interval,
            CoveredInterval = interval,
            Samples = points.Select((point, index) => new OrbitalTrackSample(start.AddMilliseconds(index * 500),
                mapping.PixelToSky(point)!.Horizontal, point, null, null, null,
                index == 0 ? OrbitalIllumination.Umbra : OrbitalIllumination.Sunlit)).ToArray(),
            Segments = [new(0, 3, OrbitalClipReason.WindowBoundary, OrbitalClipReason.WindowBoundary)],
            Sampling = new(1, .1, .5, .1),
            Status = OrbitalExecutionStatus.Complete
        });
        return new(f, input, solution, mapping, output with { Input = plan, Tracks = [track], Status = OrbitalExecutionStatus.Complete },
            nominal.Snapshot.Manifest.ManifestSha256);

        TransientTemporalSource Source(int offset)
        {
            var raw = f.Raw with
            {
                Payload = offset == 0 ? f.Raw.Payload : priorPixels,
                Layout = f.Raw.Layout! with { BlackLevel = 0 },
                ArtifactId = offset == 0 ? f.Raw.ArtifactId : new Guid(-offset, 3, 530, new byte[8]),
                CaptureSequence = 3 + offset,
                ObservationStartedUtc = start.AddSeconds(5 * offset),
                ObservationEndedUtc = end.AddSeconds(5 * offset)
            };
            var evidence = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion, raw.ArtifactId,
                new(TransientWholeArtifactLocatorV1.CurrentSchemaVersion, TransientSourceLocatorKind.WholeArtifact,
                    new(raw.ArtifactId, FrameArtifactRole.Raw, raw.Variant, raw.RecipeIdentitySha256, ProcessingIdentity.ComputePayloadSha256(raw.Payload))),
                raw.ObservationStartedUtc.Value, raw.ObservationEndedUtc.Value, TransientTimingQuality.Reported, new("fixture", "1"));
            var detector = TransientDetectorInputFactory.Create(raw, evidence, new(0, ushort.MaxValue, ushort.MaxValue));
            Assert.IsTrue(detector.Validation.IsValid, detector.Validation.ReasonCode);
            var masks = Enum.GetValues<TransientDetectorMaskKind>()
                .Where(kind => kind is TransientDetectorMaskKind.Sky or TransientDetectorMaskKind.ImageCircle or TransientDetectorMaskKind.Horizon
                    or TransientDetectorMaskKind.Obstruction or TransientDetectorMaskKind.BadPixel or TransientDetectorMaskKind.Star)
                .Select(kind => TransientDetectorMask.Create(kind, new("fixture-mask", "1"), Linear16MaskOperations.Empty(width, width))).ToArray();
            return new((TransientTemporalPosition)offset, 3 + offset, detector.Input!, new("fixture", 1, 1), masks);
        }
    }

    [TestMethod]
    public async Task ProductionAssessmentUsesMeasuredFitExactShutterAndOrdinaryCausalExtraction()
    {
        var scene = await CreateMeasuredScene().ConfigureAwait(false);
        var (f, input, solution, mapping, output, _) = scene;
        var capture = input.Capture;
        var width = capture.Width;
        var (start, end) = capture.Exposure;
        var receipt = input.Extraction;
        var plan = output.Input;
        var timing = plan.Timing;
        var track = output.Tracks.Single();
        var points = track.Samples.Select(s => s.Pixel!.Value).ToArray();
        CausalSatellitePredictionEvidence Prediction(CaptureOrbitalPredictionV1 product) => scene.Prediction(product);
        CausalSatelliteAssessmentV1 Run(CaptureOrbitalPredictionV1 value) => Assess(input, Prediction(value), solution, mapping);

        var assessed = Run(output);
        Assert.AreEqual(CausalSatelliteReason.Compared, assessed.Reason);
        Assert.AreEqual("causal-satellite-compatibility-v2", assessed.ThresholdVersion);
        var match = assessed.Candidates.Single();
        Assert.AreEqual(CausalSatelliteDisposition.LikelySatellite, match.Disposition);
        Assert.IsNull(solution.Uncertainty!.Total.Covariance);
        var scale = mapping.LocalPixelScale(points[1]);
        var radius = points.Max(point => double.Hypot(point.X - mapping.PrincipalPoint.X, point.Y - mapping.PrincipalPoint.Y));
        Assert.AreEqual(PoseEnvelopePixels(solution.Uncertainty,
            3600 / Math.Min(scale.XArcsecondsPerPixel!.Value, scale.YArcsecondsPerPixel!.Value), radius),
            match.Alternatives.Single().Residuals.PosePixels!.Value, 1e-8);
        var observation = TransientObservationFactory.CreateAssessmentObservation(new(match.CandidateId, ObservationId, 0, receipt));
        Assert.AreEqual(observation.EventId, match.EventId);
        Assert.AreEqual(observation.ExtractionIdentitySha256, assessed.ExtractionIdentitySha256);
        Assert.AreEqual(ObservationId, match.ObservationId);
        Assert.IsTrue(match.Alternatives.Single().Residuals.IlluminationChanges);
        Assert.IsGreaterThan(0, match.Alternatives.Single().Residuals.ClockPixels);
        CollectionAssert.AreEqual(CausalSatelliteAssociationJson.Serialize(assessed), CausalSatelliteAssociationJson.Serialize(Run(output)));
        Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, Assess(input, Prediction(output), null, null).Reason);
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, Assess(input, null, solution, mapping).Reason);
        Assert.AreEqual(CausalSatelliteReason.CaptureMismatch, Run(output with { Input = plan with { Observer = new(1, 1, 1) } }).Reason);
        Assert.AreEqual(CausalSatelliteReason.ExposureNotCovered, Run(output with
        { Input = plan with { Timing = timing with { Exposure = new(start.AddSeconds(1), end.AddSeconds(1)) } } }).Reason);
        Assert.AreEqual(CausalSatelliteReason.PredictionIncomplete, Run(output with { Status = OrbitalExecutionStatus.Partial }).Reason);
        Assert.AreEqual(CausalSatelliteReason.TrackLimit, Run(output with { Tracks = Enumerable.Repeat(track, MaximumTracks + 1).ToArray() }).Reason);
        Assert.AreEqual(CausalSatelliteReason.StaleSnapshot, Run(output with
        { Input = plan with { Selections = [OutsideWindow(OrbitalSelectionEligibility.StaleWithheld)] } }).Reason);
        Assert.AreEqual(CausalSatelliteReason.StaleSnapshot, Run(output with
        { Input = plan with { Selections = [OutsideWindow(OrbitalSelectionEligibility.OutsidePolicyWindow)] } }).Reason);
        OrbitalRecordSelection OutsideWindow(OrbitalSelectionEligibility reason) => plan.Selections[0] with
        {
            SelectedRecord = null,
            Eligibility = reason,
            Candidates = [.. plan.Selections[0].Candidates.Select(candidate => candidate with { Eligibility = reason })]
        };
        Assert.AreEqual(CausalSatelliteReason.ClippedTrack, Run(output with
        { Tracks = [track with { Segments = [new(0, 3, OrbitalClipReason.Sensor, OrbitalClipReason.WindowBoundary)] }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.UnqualifiedSampling, Run(output with { Tracks = [track with { Sampling = new(1, .1, .5, null) }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.SampleLimit, Run(output with
        { Tracks = [track with { Samples = Enumerable.Repeat(track.Samples[0], MaximumSamplesPerTrack + 1).ToArray() }] }).Reason);

        Assert.AreEqual(CausalSatelliteReason.ExposureNotCovered, Run(output with
        { Tracks = [track with { CoveredInterval = new(start, end.AddMilliseconds(-1)) }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.StaleSnapshot, Run(output with
        { Tracks = [track with { Lineage = track.Lineage with { Freshness = OrbitalElementFreshness.Stale } }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.UnqualifiedSampling, Run(output with
        { Tracks = [track with { Samples = [track.Samples[0] with { Pixel = null }, .. track.Samples.Skip(1)] }] }).Reason);
        var outside = track.Samples.Select(static sample => sample with { Horizontal = new(-8, 0) }).ToArray();
        Assert.AreEqual(CausalSatelliteDisposition.Unidentified, Run(output with { Tracks = [track with { Samples = outside }] }).Candidates[0].Disposition);
        outside[0] = track.Samples[0];
        Assert.AreEqual(CausalSatelliteReason.ClippedTrack, Run(output with { Tracks = [track with { Samples = outside }] }).Reason);
        var obstruction = new HorizonObstructionPredictionProduct(
            new("fixture", Hash('A'), Hash('B'), Hash('C'), "fixture", "fixture", plan.Geometry.ImageTransform), Hash('D'),
            [HorizonObstructionEligibility.Obstructed], [false]);
        Assert.AreEqual(CausalSatelliteReason.ObstructionUnqualified, Run(output with { Obstruction = [obstruction] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.ObstructionUnqualified, Run(output with
        { Obstruction = [obstruction with { Eligibility = [HorizonObstructionEligibility.Clear] }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.Compared, Run(output with
        { Obstruction = [obstruction with { Eligibility = [HorizonObstructionEligibility.Clear], ClearSegments = [true] }] }).Reason);
        Assert.AreEqual(CausalSatelliteReason.ClockUnqualified, Run(output with
        { Input = plan with { Timing = timing with { ExposureBasis = OrbitalTimingBasis.Estimated } } }).Reason);
        var expandedOptions = receipt.Options with { MaximumCandidates = MaximumCandidates + 1 };
        var expandedRecipeIdentity = TransientCandidateExtractionFactory.ComputeRecipeIdentitySha256(expandedOptions);
        var overLimit = receipt with
        {
            Options = expandedOptions,
            OptionsIdentitySha256 = TransientCandidateExtractionFactory.ComputeOptionsIdentitySha256(expandedOptions),
            Candidates = Enumerable.Range(0, expandedOptions.MaximumCandidates).Select(_ =>
            {
                var candidateId = Guid.NewGuid();
                return receipt.Candidates[0] with
                {
                    CandidateId = candidateId,
                    EventId = Guid.NewGuid(),
                    Extraction = receipt.Candidates[0].Extraction with
                    { RecipeIdentitySha256 = expandedRecipeIdentity, OriginatingCandidateId = candidateId }
                };
            }).ToArray()
        };
        overLimit = overLimit with { ExtractionIdentitySha256 = TransientCandidateExtractionFactory.ComputeExtractionIdentitySha256(overLimit) };
        Assert.AreEqual(CausalSatelliteReason.CandidateLimit, Assess(input with
        { Extraction = overLimit, ObservationIds = overLimit.Candidates.Select(_ => Guid.NewGuid()).ToArray() }, null, null, null).Reason);
        Assert.ThrowsExactly<ArgumentException>(() => Assess(input with { Extraction = overLimit }, null, null, null));
        var empty = receipt with { Candidates = [] };
        empty = empty with { ExtractionIdentitySha256 = TransientCandidateExtractionFactory.ComputeExtractionIdentitySha256(empty) };
        Assert.AreEqual(CausalSatelliteReason.NoCandidates,
            Assess(input with { Extraction = empty, ObservationIds = [] }, null, null, null).Reason);
        var validCandidate = receipt.Candidates[0];
        var many = receipt with
        {
            Candidates = [validCandidate with
            { Geometry = validCandidate.Geometry! with { Polyline = Enumerable.Repeat(validCandidate.Geometry.Polyline[0], MaximumMeasuredPoints + 1).ToArray() } }]
        };
        many = many with { ExtractionIdentitySha256 = TransientCandidateExtractionFactory.ComputeExtractionIdentitySha256(many) };
        Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry,
            Assess(input with { Extraction = many }, Prediction(output), solution, mapping).Candidates.Single().Reason);
        var numericOrbit = track with { Uncertainty = track.Uncertainty with { Orbit = new(.001, "degrees", "fixture") } };
        Assert.IsGreaterThan(0, Run(output with { Tracks = [numericOrbit] }).Candidates[0].Alternatives[0].Residuals.OrbitPixels!.Value);
        Assert.IsGreaterThan(0, match.Alternatives.Single().Residuals.PosePixels!.Value);
        var broadOrbit = numericOrbit with { Uncertainty = numericOrbit.Uncertainty with { Orbit = new(20, "degrees", "fixture") } };
        var tooLarge = Run(output with { Tracks = [broadOrbit] });
        Assert.AreEqual(CausalSatelliteReason.UncertaintyTooLarge, tooLarge.Reason);
        Assert.AreEqual(tooLarge.Reason, tooLarge.Candidates.Single().Reason);
        PixelPoint[] shortEdge = [new(442, 250), new(443, 250), new(444, 250)];
        var edge = Run(output with
        {
            Tracks = [track with { Samples = track.Samples.Select((sample, index) => sample with
            { Pixel = shortEdge[index], Horizontal = mapping.PixelToSky(shortEdge[index])!.Horizontal }).ToArray() }]
        }).Candidates.Single().Alternatives.Single().Residuals;
        Assert.IsGreaterThan(match.Alternatives.Single().Residuals.PosePixels!.Value, edge.PosePixels!.Value);
        Assert.AreEqual(CausalSatelliteReason.CaptureMismatch,
            Assess(input with { Capture = capture with { CaptureId = Guid.NewGuid() } }, Prediction(output), solution, mapping).Reason);
        foreach (var badInput in new[]
        {
            input with { ObservationIds = [] },
            input with { ObservationIds = [Guid.Empty] },
            input with { Capture = capture with { RawArtifactId = Guid.NewGuid() } },
            input with { Capture = capture with { RawSha256 = Hash('0') } },
            input with { Capture = capture with { Width = width + 1 } },
            input with { Capture = capture with { Height = width + 1 } },
            input with { Capture = capture with { Exposure = new(start, end.AddMilliseconds(1)) } },
            input with { Detector = input.Detector with { InputIdentitySha256 = Hash('1') } }
        })
            Assert.ThrowsExactly<ArgumentException>(() => Assess(badInput, null, null, null));
        Assert.ThrowsExactly<OperationCanceledException>(() => Assess(input, Prediction(output), solution, mapping, new CancellationToken(true)));
        var unavailable = new CausalSatellitePredictionEvidence(new(null, null, null, null, null), null, CausalSatelliteReason.PredictionUnavailable);
        Assert.AreEqual(CausalSatelliteDisposition.Unavailable, Assess(input, unavailable, null, null).Candidates.Single().Disposition);
        var shifted = track.Samples.Select((sample, index) => index == 0 ? sample with { Pixel = track.Samples[1].Pixel } : sample).ToArray();
        Assert.AreEqual(CausalSatelliteReason.Compared, Run(output with { Tracks = [track with { Samples = shifted }] }).Reason);

        var poor = await new ProcessingRecipeExecutor().ExecuteAsync(f.Request()).ConfigureAwait(false);
        var poorClock = MeasuredAstrometryJson.Parse(poor.Products.Single().Payload);
        Assert.AreEqual(CausalSatelliteReason.ClockUnqualified, Assess(input, Prediction(output), poorClock, mapping).Reason);
        var withheldOutcome = await new ProcessingRecipeExecutor().ExecuteAsync(f.Request(f.Context with { Clock = solution.Uncertainty!.Clock }, options: MeasuredAstrometryFixture.Options with
        { Uncertainty = new(MinimumFittingStars: 200) })).ConfigureAwait(false);
        var withheld = MeasuredAstrometryJson.Parse(withheldOutcome.Products.Single().Payload);
        Assert.IsFalse(withheld.Uncertainty!.IsAvailable);
        var unqualified = Assess(input, Prediction(output), withheld, mapping);
        Assert.AreEqual(CausalSatelliteReason.UnqualifiedAstrometry, unqualified.Reason);
        Assert.IsEmpty(unqualified.Candidates.Single().Alternatives);
    }

    [TestMethod]
    public async Task PoseEnvelopeUsesFractionalFocalScaleErrorAtTheCovarianceEstimate()
    {
        var fixture = await MeasuredAstrometryFixture.CreateAtAsync(0, stellarFluxScale: .18).ConfigureAwait(false);
        var outcome = await new ProcessingRecipeExecutor().ExecuteAsync(fixture.Request(options:
            MeasuredAstrometryFixture.Options with { Uncertainty = new(SystematicPixelSigma: .05) })).ConfigureAwait(false);
        var available = MeasuredAstrometryJson.Parse(outcome.Products.Single().Payload).Uncertainty!;
        Assert.IsTrue(available.IsAvailable);

        var fit = available.ConditionalFit with
        { BoresightStandardErrorDegrees = .001, RollStandardErrorDegrees = .10, FocalScaleStandardError = .002 };
        var systematic = available.Systematic with
        { BoresightStandardErrorDegrees = .002, RollStandardErrorDegrees = .20, FocalScaleStandardError = .004 };
        var fallback = available with { ConditionalFit = fit, Systematic = systematic };

        foreach (var scale in new[] { .8, 1.2 })
        {
            var estimate = available.Estimate! with { FocalScale = scale };
            // The angular term uses the local plate scale. Roll and fractional focal error use pixel radius.
            Assert.AreEqual(3 * (.001 * 600 + 3 * (.10 * Math.PI / 180 + .002 / scale)),
                PoseEnvelopePixels(available with { Total = fit, Estimate = estimate }, 600, 3), 1e-10);
            Assert.AreEqual(3 * Math.Sqrt(5) * (.001 * 5 + 270 * (.10 * Math.PI / 180 + .002 / scale)),
                PoseEnvelopePixels(fallback with { Estimate = estimate }, 5, 270), 1e-10);
        }
    }

    [TestMethod]
    public void CanonicalAssessmentAndCorrectionRejectTampering()
    {
        var candidate = Evaluate(Line, [Track('A', Line)]);
        var track = new CausalSatelliteTrackV1(Hash('A'), Hash('B'), new("norad", "12345"),
            TransientTestData.Epoch, "fixture", 0, 0, OrbitalElementFreshness.Fresh, OrbitalSourceValidity.Known,
            new(TransientTestData.Epoch, TransientTestData.Epoch.AddSeconds(1)),
            new(new(null, "degrees", "unknown"), new(0.01, "seconds", "clock"), new(null, "pixels", "unknown"),
                new(.1, "pixels", "numerical")), CausalSatelliteReason.Compared);
        var assessment = new CausalSatelliteAssessmentV1(CausalSatelliteAssociationJson.AssessmentSchema,
            new(Guid.NewGuid(), Guid.NewGuid(), Hash('C'), Hash('D'), Hash('E'), Hash('F'), 96, 96, track.CoveredInterval),
            Hash('0'), AlgorithmVersion, ThresholdVersion, new(null, null, Hash('1'), null, null), null,
            CausalSatelliteReason.Compared, 1, 1, [track], [candidate]);
        var bytes = CausalSatelliteAssociationJson.Serialize(assessment);
        CollectionAssert.AreEqual(bytes, CausalSatelliteAssociationJson.Serialize(CausalSatelliteAssociationJson.ParseAssessment(bytes)));
        var previous = CausalSatelliteAssociationJson.Serialize(assessment with
        { AlgorithmVersion = "causal-satellite-polyline-v1", ThresholdVersion = "causal-satellite-compatibility-v1" });
        CollectionAssert.AreEqual(previous, CausalSatelliteAssociationJson.Serialize(CausalSatelliteAssociationJson.ParseAssessment(previous)));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment([.. bytes, (byte)'\n']));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(assessment with
        { Candidates = [candidate with { DirectionKnown = true }] }));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(assessment with { Tracks = [] }));
        foreach (var invalid in new[]
        {
            assessment with { SchemaVersion = "future" },
            assessment with { Capture = assessment.Capture with { CaptureId = Guid.Empty } },
            assessment with { Capture = assessment.Capture with { RawArtifactId = Guid.Empty } },
            assessment with { Capture = assessment.Capture with { Width = 0 } },
            assessment with { Capture = assessment.Capture with { Height = 0 } },
            assessment with { Capture = assessment.Capture with { RawSha256 = "invalid" } },
            assessment with { Capture = assessment.Capture with { DescriptorSha256 = Hash('!') } },
            assessment with { Capture = assessment.Capture with { ReadoutSha256 = Hash('Z') } },
            assessment with { ExtractionIdentitySha256 = "invalid" },
            assessment with { AlgorithmVersion = "future" },
            assessment with { ThresholdVersion = "future" },
            assessment with { Reason = (CausalSatelliteReason)500 },
            assessment with { TrackCount = 0 },
            assessment with { CandidateCount = 0 },
            assessment with { Tracks = [track, track], TrackCount = 2 },
            assessment with { Tracks = [track with { RecordSha256 = "invalid" }] },
            assessment with { Tracks = [track with { ObjectIdentity = new("norad", "0") }] },
            assessment with { Candidates = [candidate, candidate], CandidateCount = 2 },
            assessment with { Candidates = [candidate with { ObservationId = Guid.Empty }] },
            assessment with { Candidates = [candidate with { EventId = Guid.Empty }] },
            assessment with { Candidates = [candidate with { AngularSpeedKnown = true }] },
            assessment with { Candidates = [candidate with { PlausibleTrackCount = 2 }] },
            assessment with { Candidates = [candidate with { ScoreSeparationMillionths = -1 }] },
            assessment with { Candidates = [candidate with { Alternatives = [candidate.Alternatives[0], candidate.Alternatives[0]] }] }
        })
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(invalid));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment([]));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.ParseAssessment(
            new byte[CausalSatelliteAssociationJson.MaximumAssessmentBytes + 1]));

        var correction = new CausalSatelliteCorrectionV1(CausalSatelliteAssociationJson.CorrectionSchema,
            Guid.NewGuid(), ProcessingIdentity.ComputePayloadSha256(bytes), CandidateId, null, TransientTestData.Epoch,
            "operator", CausalSatelliteCorrectionKind.ConfirmAssociation, Hash('A'), "Reviewed the retained trail.");
        var correctionBytes = CausalSatelliteAssociationJson.Serialize(correction);
        Assert.AreEqual(correction, CausalSatelliteAssociationJson.ParseCorrection(correctionBytes));
        Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(correction with { TrackSha256 = null }));
        foreach (var invalid in new[]
        {
            correction with { SchemaVersion = "future" },
            correction with { CorrectionId = Guid.Empty },
            correction with { CandidateId = Guid.Empty },
            correction with { SupersedesCorrectionId = Guid.Empty },
            correction with { SupersedesCorrectionId = correction.CorrectionId },
            correction with { AssessmentSha256 = Hash('z') },
            correction with { RecordedUtc = default },
            correction with { RecordedUtc = correction.RecordedUtc.ToOffset(TimeSpan.FromHours(3)) },
            correction with { Kind = (CausalSatelliteCorrectionKind)500 },
            correction with { OperatorId = " " },
            correction with { OperatorId = string.Empty },
            correction with { Reason = new string('a', 513) },
            correction with { TrackSha256 = "invalid" }
        })
            Assert.ThrowsExactly<ArgumentException>(() => CausalSatelliteAssociationJson.Serialize(invalid));
        Assert.ThrowsExactly<System.Text.Json.JsonException>(() => CausalSatelliteAssociationJson.ParseCorrection(
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(correctionBytes).Insert(1, "\"unknown\":true,"))));
    }

    [TestMethod]
    public void MaximumDeclaredComparisonPopulationHasExactWorkAndBoundedOutput()
    {
        var measured = Enumerable.Range(0, MaximumMeasuredPoints).Select(i => new PixelPoint(i, 3)).ToArray();
        var points = Enumerable.Range(0, MaximumSamplesPerTrack).Select(i => new PixelPoint(i / 4d, 3)).ToArray();
        var tracks = Enumerable.Range(0, MaximumTracks).Select(i =>
            Track('A', points) with { TrackSha256 = i.ToString("X64", CultureInfo.InvariantCulture) }).ToArray();
        _ = Evaluate(measured, tracks);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var wall = Stopwatch.GetTimestamp();
        for (var i = 0; i < MaximumCandidates; i++)
        {
            var result = Evaluate(measured, tracks);
            Assert.HasCount(MaximumAlternatives, result.Alternatives);
            Assert.AreEqual(MaximumTracks, result.PlausibleTrackCount);
        }
        var elapsed = Stopwatch.GetElapsedTime(wall);
        TestContext.WriteLine($"Candidates={MaximumCandidates}; tracks/candidate={MaximumTracks}; comparisons={MaximumCandidates * MaximumTracks}; " +
            $"CPU-ms={(process.TotalProcessorTime - cpu).TotalMilliseconds:F1}; wall-ms={elapsed.TotalMilliseconds:F1}; " +
            $"thread-allocated-bytes={GC.GetAllocatedBytesForCurrentThread() - allocated}; peak-working-set-bytes={process.PeakWorkingSet64}");
    }

    public TestContext TestContext { get; set; } = null!;
    private static string Hash(char character) => new(character, 64);
    private static ProjectedTrack Track(char identity, PixelPoint[] points) => new(Hash(identity), points, .2, 0, .05, .1, null, false);
    private static CausalSatelliteCandidateV1 Evaluate(PixelPoint[] measured, ProjectedTrack[] tracks, CausalSatelliteReason? reason = null) =>
        Compare(EventId, CandidateId, ObservationId, measured.ToArray(), .5, true, tracks, reason, CancellationToken.None);
}
