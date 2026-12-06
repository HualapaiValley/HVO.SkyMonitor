using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using static HVO.SkyMonitor.Astronomy.Tests.SmallBodies.SmallBodySnapshotTests;

namespace HVO.SkyMonitor.Astronomy.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
public sealed class SmallBodyPositionTests
{
    private static readonly DateTimeOffset Midpoint = Instant("2026-11-27T00:30:00Z");

    [TestMethod]
    public void ApparentMidpointsAgreeWithIndependentEopHorizontalReference()
    {
        using var vectors = Open("analytical/half-step.json");
        using var evaluation = Open("evaluation/cases.json");
        var time = TimeBundle(evaluation.RootElement.GetProperty("timeData"), "synthetic-original");
        var snapshot = Snapshot();
        // ERFA gst06a and pom00 (s′ = 0), exact synthetic reference directions and frozen UT1/TT.
        (double Alt, double Az)[] expected =
        [
            (28.11596022942659, 97.22385628600179),
            (39.49794627646150, 108.94135673841612),
            (40.14576506868864, 109.28261921579593)
        ];
        var i = 0;
        foreach (var (id, name) in new[] { (Asteroid, "asteroid"), (Comet, "comet") })
        {
            foreach (var row in Items(vectors.RootElement.GetProperty(name), "midpoints"))
            {
                var request = Request(snapshot, time) with { Utc = Instant(row, "utc"), SpkId = id };
                var product = Position(snapshot, request);
                var direction = product.GeometricDirection;
                var oracle = expected[i++];
                Assert.IsLessThan(1d, AngleArcsec(direction.AltitudeDegrees, direction.AzimuthDegrees, oracle.Alt, oracle.Az));
                var knot = product.Ephemeris;
                Assert.AreEqual(Number(row, "apparentResidualArcsec"),
                    AngleArcsec(knot.ApparentDecDeg, knot.ApparentRaDeg, Number(row, "apparentReferenceDecDeg"),
                        Number(row, "apparentReferenceRaDeg")), 5e-10);
                Assert.AreEqual(Number(row, "astrometricResidualArcsec"),
                    AngleArcsec(knot.AstrometricDecDeg, knot.AstrometricRaDeg, Number(row, "astrometricReferenceDecDeg"),
                        Number(row, "astrometricReferenceRaDeg")), 5e-10);
                Assert.AreEqual("eop-gast-polar-motion-v1", product.Provenance.TimingBasis);
                Assert.IsNull(product.Provenance.TimingBasisUncertaintyArcsec);
                Assert.IsNull(product.Provenance.DegradedReason);
                Assert.AreEqual(OrbitalEarthOrientationStatus.Predicted, product.Provenance.EarthOrientationStatus);
                Assert.AreEqual(time.Data.EarthOrientationSha256, product.Provenance.EarthOrientationSha256);
                Assert.AreEqual(time.Data.LeapSecondsSha256, product.Provenance.LeapSecondsSha256);
                Assert.AreEqual(SmallBodyPhotometryQualification.UncertainSourcePredictionNotDetection, product.Photometry.PhotometryQualification);
                Assert.IsNotNull(product.Photometry.PredictedTotalMagnitude);
                Assert.IsNotNull(product.Photometry.MagnitudeModel);
                Assert.IsNull(product.ApparentDirection);
                Assert.IsNull(product.Pixel);
                Assert.AreEqual(id == Asteroid ? SmallBodyUncertaintyStatus.Formal3SigmaAvailable : SmallBodyUncertaintyStatus.Unavailable,
                    product.Uncertainty.UncertaintyStatus);
                Assert.AreEqual(id == Asteroid ? SmallBodyLabelDisposition.Eligible : SmallBodyLabelDisposition.EligibleWithCaveat,
                    product.LabelDisposition);
                if (id == Asteroid)
                    Assert.IsNull(product.Photometry.PredictedNuclearOrSurface);
                else
                    Assert.IsNotNull(product.Photometry.PredictedNuclearOrSurface);
            }
        }
    }

    [TestMethod]
    public void EvaluatorUsesFrozenObserverValidityFreshnessAndVerificationRules()
    {
        using var evaluation = Open("evaluation/cases.json");
        var root = evaluation.RootElement;
        var time = TimeBundle(root.GetProperty("timeData"), "synthetic-original");
        var snapshot = Snapshot(2);
        var request = Request(snapshot, time);
        var wrongSite = root.GetProperty("observerMismatch").GetProperty("requestedObserver");
        var observer = SmallBodySnapshotJson.BindObserver(snapshot.Manifest.ObserverBinding.ToObserverLocation(),
            SmallBodyHeightDatum.AssumedEllipsoidal, Text(wrongSite, "deploymentLocationId"), wrongSite.GetProperty("deploymentLocationVersion").GetInt32());
        Assert.AreEqual(Text(wrongSite, "observerBindingSha256"), observer.ObserverBindingSha256);
        AssertReason(snapshot, request with { Observer = observer }, SmallBodyEvaluationUnavailableReason.ObserverMismatch);
        AssertReason(snapshot, request with { SpkId = "433" }, SmallBodyEvaluationUnavailableReason.UnknownIdentity);

        var freshness = root.GetProperty("freshness");
        foreach (var row in Items(freshness, "expected"))
        {
            var product = Position(snapshot, request with
            {
                Utc = Instant(freshness, "queryUtc"),
                ObservedAtUtc = Instant(freshness, "observedAtUtc"),
                SpkId = Text(row, "spkId"),
                MaximumFreshAge = TimeSpan.FromSeconds(Number(freshness, "maxFreshAgeSeconds"))
            });
            Assert.AreEqual(Text(row, "freshness"), product.Freshness.ToString());
            Assert.AreEqual(Text(row, "labelDisposition"), product.LabelDisposition.ToString());
            Assert.AreEqual(row.TryGetProperty("reasonCode", out var reason) ? reason.GetString() : null, product.LabelReason?.ToString());
        }

        foreach (var row in Items(root.GetProperty("validity"), "cases"))
        {
            var evaluated = SmallBodyPositionEvaluator.Evaluate(snapshot, request with
            {
                Utc = Instant(row, "queryUtc"),
                ObservedAtUtc = Instant(row, "nowUtc")
            });
            Assert.AreEqual(row.GetProperty("reasonCode").GetString(), evaluated.Reason?.ToString());
            Assert.AreEqual(evaluated.Reason is null, evaluated.Position is not null);
        }

        var original = Snapshot();
        var fixture = root.GetProperty("unverified");
        var unverified = SmallBodySnapshotJson.ReadSeries(Read(Text(fixture, "seriesPath")));
        var cometRequest = Request(original, time) with { SpkId = Comet, Utc = Instant(fixture, "queryUtc") };
        AssertReason(Replace(original, unverified), cometRequest, SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded);
        var excessive = SmallBodySnapshotJson.SealSeries(unverified with
        {
            InterpolationVerificationMethod = SmallBodyInterpolationMethod.HalfStepSample,
            MaxVerifiedMidpointResidualArcsec = 1.000001
        });
        AssertReason(Replace(original, excessive), cometRequest, SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded);
        var asteroid = Body(snapshot, Asteroid);
        var sourceLimited = SmallBodySnapshotJson.SealSeries(asteroid with
        {
            Solution = asteroid.Solution with { NotValidBeforeUtc = Midpoint.AddSeconds(1), NotValidAfterUtc = Midpoint.AddMinutes(1) }
        });
        var limited = Replace(snapshot, sourceLimited);
        AssertReason(limited, request, SmallBodyEvaluationUnavailableReason.OutsideSourceValidity);
        AssertReason(limited, request with { Utc = Midpoint.AddMinutes(2) }, SmallBodyEvaluationUnavailableReason.OutsideSourceValidity);
        Assert.IsNotNull(Position(limited, request with { Utc = Midpoint.AddSeconds(1) }));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyPositionEvaluator.Evaluate(snapshot,
            request with { MaximumFreshAge = TimeSpan.FromSeconds(-1) }));
    }

    [TestMethod]
    public void MissingEopAndPrunedReplayFailClosedWithoutSubstitution()
    {
        using var evaluation = Open("evaluation/cases.json");
        var vectors = evaluation.RootElement.GetProperty("timeData");
        var missing = vectors.GetProperty("missingEop");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(vectors, Text(missing, "availableEopId")));
        var degraded = Position(snapshot, request);
        var expectedFallback = Items(missing, "cases").Single(row => Text(row, "use") == "Planning").GetProperty("expected");
        Assert.AreEqual(Text(expectedFallback, "basis"), degraded.Provenance.TimingBasis);
        Assert.AreEqual(Number(expectedFallback, "timingBasisUncertaintyArcsec"), degraded.Provenance.TimingBasisUncertaintyArcsec);
        Assert.IsNull(degraded.Provenance.EarthOrientationSha256);
        Assert.AreEqual(SmallBodyTimeDegradation.EarthOrientationUnavailable, degraded.Provenance.DegradedReason);
        Assert.AreEqual(SmallBodyLabelReason.ApproximateEarthOrientation, degraded.LabelReason);
        AssertReason(snapshot, request with { Use = SmallBodyPredictionUse.MeasuredAssociation }, SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
        AssertReason(snapshot, request with { TimeBundle = null }, SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
        AssertReason(snapshot, request with { TimeBundle = request.TimeBundle! with { Id = "" } }, SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);

        var replay = vectors.GetProperty("replay");
        var artifact = replay.GetProperty("artifact");
        var expected = replay.GetProperty("expected");
        var pin = new SmallBodyPositionProvenance(Text(artifact, "manifestSha256"), Text(artifact, "recordSha256"),
            Text(artifact, "observerBindingSha256"), Text(artifact, "earthOrientationSha256"), Text(artifact, "leapSecondsSha256"),
            Text(artifact, "timeDataBundleId"), Enum.Parse<OrbitalEarthOrientationStatus>(Text(artifact, "earthOrientationStatus")));
        foreach (var replacement in Items(replay, "availableEopIds"))
        {
            var result = SmallBodyPositionEvaluator.RecomputeExact(snapshot, request with { TimeBundle = TimeBundle(vectors, replacement.GetString()!) }, pin);
            Assert.AreEqual(Text(expected, "exactRecomputeReasonCode"), result.Reason?.ToString());
            Assert.IsNull(result.Position);
        }
        var original = request with { TimeBundle = TimeBundle(vectors, pin.TimeDataBundleId) };
        var exact = SmallBodyPositionEvaluator.RecomputeExact(snapshot, original, pin);
        Assert.AreEqual(pin, exact.Position!.Provenance);
        Assert.AreEqual(Position(snapshot, original), exact.Position);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.SnapshotMismatch,
            SmallBodyPositionEvaluator.RecomputeExact(Snapshot(2), original, pin).Reason);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.SnapshotMismatch,
            SmallBodyPositionEvaluator.RecomputeExact(snapshot, original, pin with { RecordSha256 = new string('A', 64) }).Reason);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.SnapshotMismatch,
            SmallBodyPositionEvaluator.RecomputeExact(snapshot, original, pin with { ObserverBindingSha256 = new string('A', 64) }).Reason);
        foreach (var otherPin in new[]
        {
            pin with { LeapSecondsSha256 = new string('A', 64) }, pin with { EarthOrientationSha256 = null },
            pin with { TimeDataBundleId = "different" }, pin with { EarthOrientationStatus = OrbitalEarthOrientationStatus.Final }
        })
            Assert.AreEqual(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable,
                SmallBodyPositionEvaluator.RecomputeExact(snapshot, original, otherPin).Reason);

        var reevaluation = expected.GetProperty("explicitReevaluation");
        var newer = Position(snapshot, original with { TimeBundle = TimeBundle(vectors, Text(reevaluation, "timeDataBundleId")) });
        Assert.AreEqual(Text(reevaluation, "manifestSha256"), newer.Provenance.ManifestSha256);
        Assert.AreEqual(Text(reevaluation, "earthOrientationSha256"), newer.Provenance.EarthOrientationSha256);
        Assert.AreNotEqual(newer.GeometricDirection, exact.Position.GeometricDirection);
        Assert.AreEqual(12.75, Number(artifact.GetProperty("geometricDirection"), "altitudeDegrees"));
        Assert.AreEqual(32.5, Number(artifact.GetProperty("pixel"), "x"));
    }

    [TestMethod]
    public void RejectsUnsupportedLeapAcrossCubicStencil()
    {
        using var fixture = Open("evaluation/cases.json");
        var vectors = fixture.RootElement.GetProperty("timeData");
        var leap = vectors.GetProperty("leapCrossing");
        var before = Instant(leap, "startUtc");
        var after = Instant(leap, "endUtc");
        var nominal = new SmallBodyTimeBundle("leaps-only",
            OrbitalTimeData.CreateNominalZeroDiagnostic(Encoding.UTF8.GetBytes(Text(vectors.GetProperty("leapSeconds"), "bytes"))));
        var snapshot = Snapshot();
        var asteroid = Body(snapshot, Asteroid);
        var knots = new[] { before.AddSeconds(-60), before, after.AddSeconds(-60), after }.Select((utc, i) =>
            asteroid.Knots[i] with { Utc = utc, ApparentRaDeg = 20, AstrometricRaDeg = 20 }).ToImmutableArray();
        var series = SmallBodySnapshotJson.SealSeries(asteroid with
        {
            StepSeconds = 60,
            Knots = knots,
            PaddedStartUtc = knots[0].Utc,
            PaddedEndUtc = knots[^1].Utc,
            ValidFromUtc = knots[1].Utc,
            ValidUntilUtc = knots[^2].Utc
        });
        var revised = SmallBodySnapshotJson.Create(snapshot.Manifest with { OverallValidUntilUtc = series.ValidUntilUtc },
            snapshot.Payload with { Series = [series, Body(snapshot, Comet)] });
        AssertReason(revised, Request(revised, nominal) with { Utc = before }, SmallBodyEvaluationUnavailableReason.UnsupportedLeapCrossing);
        Assert.IsNotNull(Position(snapshot, Request(snapshot, nominal)));
        AssertReason(snapshot, Request(snapshot, nominal) with { Use = SmallBodyPredictionUse.MeasuredAssociation },
            SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
    }

    [TestMethod]
    public void ConfiguredProjectionClipsFrozenPointsUsingGeometricHorizon()
    {
        using var vectors = Open("evaluation/horizon-clipping.json");
        var root = vectors.RootElement;
        var observer = Snapshot().Manifest.ObserverBinding.ToObserverLocation();
        var rigInputs = root.GetProperty("rig");
        var rig = Rig(Number(rigInputs, "boresightAltitudeDegrees"), Number(rigInputs, "boresightAzimuthDegrees"),
            Number(rigInputs, "fieldOfViewDegrees"));
        var horizon = Horizon(rig, observer, Items(root, "profileSamples").Select(item => new HorizonObstructionSample(
            Number(item, "azimuthDegrees"), item.GetProperty("elevationDegrees").ValueKind == JsonValueKind.Null
                ? null : Number(item, "elevationDegrees"))).ToArray(), Number(root, "maximumInterpolationGapDegrees"));
        var projection = SmallBodyImageProjection.Configured(rig);
        List<List<int>> segments = [];
        AltAzPoint? previous = null;
        var i = 0;
        foreach (var row in Items(root, "samples"))
        {
            var geometric = new AltAzPoint(Number(row, "geometricAltitudeDegrees"), Number(row, "azimuthDegrees"));
            AltAzPoint? refracted = row.TryGetProperty("refractedDisplayAltitudeDegrees", out var altitude)
                ? geometric with { AltitudeDegrees = altitude.GetDouble() } : null;
            var result = projection.Project(geometric, refracted, horizon);
            Assert.AreEqual(row.GetProperty("reasonCode").GetString(), result.Reason?.ToString());
            if (result.Pixel.HasValue)
            {
                if (previous is not { } from || !horizon.IsSegmentClear(from, geometric))
                    segments.Add([]);
                segments[^1].Add(i);
                previous = geometric;
            }
            else
            {
                previous = null;
            }
            i++;
        }
        CollectionAssert.AreEqual(Items(root, "expectedVisibleSegments").Select(item => item.GetRawText()).ToArray(),
            segments.Select(item => JsonSerializer.Serialize(item)).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MeasuredProjectionUsesDirectHorizontalPathAndTransformsOnce(bool native)
    {
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var observer = request.Observer.ToObserverLocation();
        var geometric = Position(snapshot, request).GeometricDirection;
        var (calibration, assessment, geometry) = MeasuredSetup(observer, geometric, native);
        var measured = SmallBodyImageProjection.Measured(geometry, calibration, assessment);
        var query = request with { Use = SmallBodyPredictionUse.MeasuredAssociation, ImageProjection = measured, DisplayRefraction = new(true) };
        var result = Position(snapshot, query);
        var expected = ProjectorFactory.Create(AstrometricMapping.Projection(calibration, assessment)).Project(geometric)!.Value;
        if (native)
            expected = ProjectedSceneImageTransform.Apply(geometry.ImageTransform, expected);
        Assert.AreEqual(expected, result.Pixel);
        Assert.AreEqual(geometric, result.GeometricDirection);
        Assert.IsTrue(result.ApparentDirection!.Value.AltitudeDegrees > geometric.AltitudeDegrees);
        AssertReason(snapshot, query with { Utc = Midpoint.AddSeconds(1) }, SmallBodyEvaluationUnavailableReason.MeasuredGeometryUnavailable);
        AssertReason(snapshot, query with { ImageProjection = SmallBodyImageProjection.Configured(Rig(45, 100, 140)) },
            SmallBodyEvaluationUnavailableReason.MeasuredGeometryUnavailable);
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyImageProjection.Measured(
            geometry with { AssessmentIdentitySha256 = new string('A', 64) }, calibration, assessment));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyImageProjection.Measured(
            geometry with { CalibrationIdentitySha256 = new string('A', 64) }, calibration, assessment));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyImageProjection.Measured(
            geometry with { ReadoutIdentitySha256 = new string('A', 64) }, calibration, assessment));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyImageProjection.Measured(geometry, calibration,
            assessment with { Status = AstrometricAssessmentStatus.Rejected }));
        var outside = measured.Project(new(0, 270), null, null);
        Assert.AreEqual(SmallBodyLabelReason.OutsideSensorBounds, outside.Reason);
        if (native)
        {
            var crop = geometry with
            {
                Readout = geometry.Readout with { RoiX = 0, RoiY = 0, RoiWidth = 32, RoiHeight = 32 },
                ImageTransform = geometry.ImageTransform with
                {
                    CropX = 0,
                    CropY = 0,
                    CropWidth = 32,
                    CropHeight = 32,
                    OutputWidthPixels = 16,
                    OutputHeightPixels = 16
                }
            };
            var clipped = Position(snapshot, query with { ImageProjection = SmallBodyImageProjection.Measured(crop, calibration, assessment) });
            Assert.IsNull(clipped.Pixel);
            Assert.AreEqual(SmallBodyLabelReason.OutsideSensorBounds, clipped.LabelReason);
        }
    }

    [TestMethod]
    public void MeasuredReadoutViewAppliesMirrorAndRotationExactlyOnce()
    {
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var geometric = Position(snapshot, request).GeometricDirection;
        var boresight = geometric with { AzimuthDegrees = geometric.AzimuthDegrees + 2 };
        var (calibration, assessment, geometry) = MeasuredSetup(request.Observer.ToObserverLocation(), boresight, native: false);
        var view = geometry with
        {
            ImageTransform = geometry.ImageTransform with
            {
                HorizontalMirror = true,
                Rotation = ProjectedSceneQuarterRotation.Degrees90
            }
        };
        var native = view with { ProjectionCoordinates = OrbitalProjectionCoordinates.NativeSensor };
        var state = new OrbitalTopocentricState(geometric, 1000, 0, 0, CameraBasis.FromHorizontal(geometric));
        var orbit = new OrbitalSampleProjector(view).Project(request.Utc, state);
        var untransformed = ProjectorFactory.Create(geometry.Projection).Project(geometric);
        var result = Project(view);

        Assert.IsNotNull(result);
        Assert.AreNotEqual(untransformed, result);
        Assert.IsNull(orbit.ClipReason);
        Assert.AreEqual(orbit.Sample.Pixel, result);
        Assert.AreEqual(Project(native), result);

        PixelPoint? Project(OrbitalGeometryFacts evidence) => Position(snapshot, request with
        {
            Use = SmallBodyPredictionUse.MeasuredAssociation,
            ImageProjection = SmallBodyImageProjection.Measured(evidence, calibration, assessment)
        }).Pixel;
    }

    [TestMethod]
    [DataRow(85d)]
    [DataRow(90d)]
    public void EastWestUncertaintyUsesPlaneOfSkyAngleAtHighDeclination(double declination)
    {
        const double ra3SigmaArcsec = 1200;
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var asteroid = Body(snapshot, Asteroid);
        var knots = asteroid.Knots.Select(knot => knot with
        {
            ApparentRaDeg = 40,
            ApparentDecDeg = declination,
            Ra3SigmaArcsec = ra3SigmaArcsec,
            Dec3SigmaArcsec = 0
        }).ToImmutableArray();
        snapshot = Replace(snapshot, SmallBodySnapshotJson.SealSeries(asteroid with { Knots = knots }));
        var center = Position(snapshot, request);
        var image = SmallBodyImageProjection.Configured(Rig(center.GeometricDirection.AltitudeDegrees,
            center.GeometricDirection.AzimuthDegrees, 3));
        var result = Position(snapshot, request with { ImageProjection = image });
        var time = request.TimeBundle!.Data.Evaluate(request.Utc);
        var site = request.Observer.ToObserverLocation();
        var knot = center.Ephemeris;
        var centerPixel = result.Pixel!.Value;

        // The same angular distance along a meridian gives the expected radial displacement in this centered fisheye.
        var meridian = SmallBodyPositionEvaluator.Horizontal(knot.ApparentRaDeg, knot.ApparentDecDeg - ra3SigmaArcsec / 3600, site, time);
        Assert.IsGreaterThan(10d, Distance(centerPixel, image.Project(meridian, null, null).Pixel!.Value));
        foreach (var sign in new[] { -1, 1 })
        {
            var coordinateShift = SmallBodyPositionEvaluator.Horizontal(knot.ApparentRaDeg + sign * ra3SigmaArcsec / 3600,
                knot.ApparentDecDeg, site, time);
            Assert.IsLessThan(10d, Distance(centerPixel, image.Project(coordinateShift, null, null).Pixel!.Value));
        }
        Assert.AreEqual(SmallBodyUncertaintyStatus.LargeUncertainty, result.Uncertainty.UncertaintyStatus);
        Assert.AreEqual(SmallBodyLabelDisposition.Withheld, result.LabelDisposition);
        Assert.AreEqual(SmallBodyLabelReason.LargeSkyUncertainty, result.LabelReason);
    }

    [TestMethod]
    [DataRow(-1.45, 3d, true, false)]
    [DataRow(1.45, 3d, false, true)]
    [DataRow(0d, 0.15, true, true)]
    public void SkyUncertaintyNearSensorEdgeUsesTheAvailableOppositeProbe(double boresightOffset, double fov,
        bool positiveClipped, bool negativeClipped)
    {
        const double dec3SigmaArcsec = 360;
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var asteroid = Body(snapshot, Asteroid);
        var knots = asteroid.Knots.Select(knot => knot with { Ra3SigmaArcsec = 0, Dec3SigmaArcsec = dec3SigmaArcsec }).ToImmutableArray();
        snapshot = Replace(snapshot, SmallBodySnapshotJson.SealSeries(asteroid with { Knots = knots }));
        var knot = Position(snapshot, request).Ephemeris;
        var time = request.TimeBundle!.Data.Evaluate(request.Utc);
        var site = request.Observer.ToObserverLocation();
        var boresight = HorizontalAtOffset(boresightOffset);
        var image = SmallBodyImageProjection.Configured(Rig(boresight.AltitudeDegrees, boresight.AzimuthDegrees, fov));
        var result = Position(snapshot, request with { ImageProjection = image });
        Assert.IsNotNull(result.Pixel);
        var positive = image.Project(HorizontalAtOffset(dec3SigmaArcsec / 3600), null, null);
        var negative = image.Project(HorizontalAtOffset(-dec3SigmaArcsec / 3600), null, null);
        Assert.AreEqual(positiveClipped ? SmallBodyLabelReason.OutsideSensorBounds : null, positive.Reason);
        Assert.AreEqual(negativeClipped ? SmallBodyLabelReason.OutsideSensorBounds : null, negative.Reason);
        foreach (var probe in new[] { positive.Pixel, negative.Pixel }.OfType<PixelPoint>())
            Assert.IsLessThan(10d, Distance(result.Pixel.Value, probe));

        var bothClipped = positiveClipped && negativeClipped;
        Assert.AreEqual(bothClipped ? SmallBodyUncertaintyStatus.LargeUncertainty : SmallBodyUncertaintyStatus.Formal3SigmaAvailable,
            result.Uncertainty.UncertaintyStatus);
        Assert.AreEqual(bothClipped ? SmallBodyLabelReason.LargeSkyUncertainty : null, result.LabelReason);

        AltAzPoint HorizontalAtOffset(double offset) =>
            SmallBodyPositionEvaluator.Horizontal(knot.ApparentRaDeg, knot.ApparentDecDeg + offset, site, time);
    }

    [TestMethod]
    public void UncertaintyEnvelopeMissingMagnitudesAndElongationChangeRemainExplicit()
    {
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var asteroid = Body(snapshot, Asteroid);
        var modified = asteroid.Knots
            .SetItem(0, asteroid.Knots[0] with { PredictedTotalMagnitude = null, SolarElongationDeg = 180, PhaseAngleDeg = 180 })
            .SetItem(1, asteroid.Knots[1] with { Ra3SigmaArcsec = 0.03, SolarElongationDeg = 0, PhaseAngleDeg = 0 })
            .SetItem(2, asteroid.Knots[2] with
            {
                Ra3SigmaArcsec = 1801,
                SolarElongationSide = SmallBodyElongationSide.Leading,
                SolarElongationDeg = 0,
                PhaseAngleDeg = 0
            });
        var series = SmallBodySnapshotJson.SealSeries(asteroid with { Knots = modified });
        var result = Position(Replace(snapshot, series), request);
        Assert.IsNull(result.Photometry.PredictedTotalMagnitude);
        Assert.AreEqual(SmallBodyElongationSide.Unknown, result.Ephemeris.SolarElongationSide);
        Assert.AreEqual(0, result.Ephemeris.PhaseAngleDeg);
        Assert.AreEqual(0, result.Ephemeris.SolarElongationDeg);
        Assert.AreEqual(1801, result.Uncertainty.Ra3SigmaArcsec);
        Assert.AreEqual(SmallBodyUncertaintyStatus.LargeUncertainty, result.Uncertainty.UncertaintyStatus);
        Assert.AreEqual(SmallBodyLabelReason.LargeSkyUncertainty, result.LabelReason);
    }

    [TestMethod]
    public void HandlesConfiguredGeometryAndWithholdsNumericallyInvalidInterpolation()
    {
        using var fixture = Open("evaluation/cases.json");
        var snapshot = Snapshot();
        var request = Request(snapshot, TimeBundle(fixture.RootElement.GetProperty("timeData"), "synthetic-original"));
        var site = request.Observer.ToObserverLocation();
        var center = Position(snapshot, request).GeometricDirection;
        var rig = Rig(center.AltitudeDegrees, center.AzimuthDegrees, 3);
        var image = SmallBodyImageProjection.Configured(rig);
        var body = Body(snapshot, Asteroid);
        var uncertain = body.Knots.Select(knot => knot with { Ra3SigmaArcsec = 1500, Dec3SigmaArcsec = 1400 }).ToImmutableArray();
        var moved = Replace(snapshot, SmallBodySnapshotJson.SealSeries(body with { Knots = uncertain }));
        var whitelisted = Position(moved, request with { ImageProjection = image, DisplayRefraction = new(true) });
        Assert.IsNotNull(whitelisted.Pixel);
        Assert.AreEqual(SmallBodyLabelReason.LargeSkyUncertainty, whitelisted.LabelReason);

        var steep = Horizon(rig, site, [new(center.AzimuthDegrees, 70), new(center.AzimuthDegrees + 5, 70)], 10);
        var terrain = Position(snapshot, request with { ImageProjection = image, Horizon = steep });
        Assert.AreEqual(SmallBodyLabelReason.HorizonObstructed, terrain.LabelReason);
        Assert.IsNull(terrain.Pixel);
        var otherSite = Horizon(rig, site with { ElevationMeters = 0 }, [new(center.AzimuthDegrees, 0), new(center.AzimuthDegrees + 5, 0)], 10);
        Assert.AreEqual(SmallBodyLabelReason.UnknownTerrain, Position(snapshot, request with { Horizon = otherSite }).LabelReason);
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyPositionEvaluator.Evaluate(snapshot,
            request with { Utc = request.Utc.ToOffset(TimeSpan.FromHours(-1)) }));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyPositionEvaluator.Evaluate(snapshot,
            request with { ObservedAtUtc = request.ObservedAtUtc.ToOffset(TimeSpan.FromHours(-1)) }));
        Assert.ThrowsExactly<ArgumentException>(() => SmallBodyPositionEvaluator.Evaluate(snapshot,
            request with { Use = (SmallBodyPredictionUse)100 }));
        AssertReason(snapshot, request with { TimeBundle = request.TimeBundle! with { Data = null! } },
            SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);

        var overflowing = body.Knots.SetItem(1, body.Knots[1] with { RangeRateKmPerSec = double.MaxValue })
            .SetItem(2, body.Knots[2] with { RangeRateKmPerSec = double.MaxValue });
        var corrupt = Replace(snapshot, SmallBodySnapshotJson.SealSeries(body with { Knots = overflowing }));
        AssertReason(corrupt, request, SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded);
        var brightness = body.Knots.SetItem(1, body.Knots[1] with { PredictedTotalMagnitude = double.MaxValue })
            .SetItem(2, body.Knots[2] with { PredictedTotalMagnitude = double.MaxValue });
        var bright = Replace(snapshot, SmallBodySnapshotJson.SealSeries(body with { Knots = brightness }));
        Assert.IsNull(Position(bright, request).Photometry.PredictedTotalMagnitude);
    }

    private static (AstrometricCalibration Calibration, AstrometricFrameAssessment Assessment, OrbitalGeometryFacts Geometry)
        MeasuredSetup(ObserverLocation observer, AltAzPoint center, bool native)
    {
        var (baseCalibration, original, evidence) = OrbitalContractExamples.MeasuredGeometry();
        var frame = AstrometricTestFixture.Frame(Midpoint) with { Observer = observer };
        var direction = CoordinateTransforms.HorizontalToEquatorial(center, Midpoint, observer.LatitudeDegrees, observer.LongitudeDegrees);
        var calibration = new AstrometricCalibration(baseCalibration.Projection, "tested-calibration", baseCalibration.ReadoutIdentitySha256);
        var assessment = original with
        {
            IdentitySha256 = "",
            CalibrationIdentitySha256 = calibration.IdentitySha256,
            Frame = frame,
            Parameters = original.Parameters! with
            {
                BoresightAltitudeDegrees = center.AltitudeDegrees,
                BoresightAzimuthDegrees = center.AzimuthDegrees,
                BoresightRightAscensionHours = direction.RightAscensionHours,
                BoresightDeclinationDegrees = direction.DeclinationDegrees
            }
        };
        assessment = assessment with { IdentitySha256 = AstrometricIdentity.Hash(assessment) };
        var transform = ProjectedSceneImageTransformV1.Identity(512, 512);
        var readout = evidence.Readout;
        if (native)
        {
            readout = readout with { RoiX = 32, RoiY = 16, RoiWidth = 320, RoiHeight = 320, BinX = 2, BinY = 2, BinningAlgorithm = FrameBinningAlgorithm.DigitalAverageV1 };
            transform = transform with
            {
                CropX = 32,
                CropY = 16,
                CropWidth = 320,
                CropHeight = 320,
                BinX = 2,
                BinY = 2,
                HorizontalMirror = true,
                Rotation = ProjectedSceneQuarterRotation.Degrees90,
                OutputWidthPixels = 160,
                OutputHeightPixels = 160
            };
        }
        return (calibration, assessment, evidence with
        {
            CalibrationIdentitySha256 = calibration.IdentitySha256.ToUpperInvariant(),
            AssessmentIdentitySha256 = assessment.IdentitySha256.ToUpperInvariant(),
            Projection = AstrometricMapping.Projection(calibration, assessment),
            Readout = readout,
            ImageTransform = transform,
            ProjectionCoordinates = native ? OrbitalProjectionCoordinates.NativeSensor : OrbitalProjectionCoordinates.ReadoutView
        });
    }

    private static CameraRigConfig Rig(double altitude, double azimuth, double fov) => new(
        new("synthetic", 128, 128, 2, SensorColorMode.Mono, CameraPixelFormat.Mono16),
        new("EquidistantFisheye", 0, fov, 0, LensKind.Fisheye), new(altitude, azimuth, 0),
        new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1, 1));

    private static HorizonObstructionEvaluator Horizon(CameraRigConfig rig, ObserverLocation observer,
        HorizonObstructionSample[] samples, double gap) => new(new(HorizonObstructionProfile.CurrentSchemaVersion,
        "synthetic-profile", 1, "synthetic-installation",
        HorizonObstructionProfile.ComputeSiteIdentitySha256(observer.LatitudeDegrees, observer.LongitudeDegrees, observer.ElevationMeters),
        HorizonObstructionProfile.ComputeGeometryIdentitySha256(rig), HorizonObstructionSource.Synthetic, gap, samples), rig, observer);

    private static SmallBodyTimeBundle TimeBundle(JsonElement vectors, string id)
    {
        var record = Items(vectors, "eops").Single(input => Text(input, "id") == id);
        var leap = vectors.GetProperty("leapSeconds");
        var data = OrbitalTimeData.FromFinals2000A(Encoding.UTF8.GetBytes(Text(record, "bytes")), Encoding.UTF8.GetBytes(Text(leap, "bytes")));
        Assert.AreEqual(Text(record, "sha256"), data.EarthOrientationSha256);
        Assert.AreEqual(Text(leap, "sha256"), data.LeapSecondsSha256);
        return new(id, data);
    }

    private static SmallBodyPositionRequest Request(SmallBodySnapshot snapshot, SmallBodyTimeBundle time) => new(Asteroid,
        snapshot.Manifest.ObserverBinding, Midpoint, Instant("2026-11-27T00:00:00Z"), TimeSpan.FromDays(14),
        SmallBodyPredictionUse.Planning, time);

    private static SmallBodyPositionProduct Position(SmallBodySnapshot snapshot, SmallBodyPositionRequest request)
    {
        var result = SmallBodyPositionEvaluator.Evaluate(snapshot, request);
        Assert.IsNull(result.Reason);
        Assert.IsNotNull(result.Position);
        return result.Position;
    }

    private static void AssertReason(SmallBodySnapshot snapshot, SmallBodyPositionRequest request, SmallBodyEvaluationUnavailableReason reason)
    {
        var result = SmallBodyPositionEvaluator.Evaluate(snapshot, request);
        Assert.AreEqual(reason, result.Reason);
        Assert.IsNull(result.Position);
    }

    private static double Distance(PixelPoint a, PixelPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private static double AngleArcsec(double lat1, double lon1, double lat2, double lon2)
    {
        const double radians = Math.PI / 180;
        var lat = Math.Sin((lat1 - lat2) * radians / 2);
        var lon = Math.Sin((lon1 - lon2) * radians / 2);
        var sum = lat * lat + Math.Cos(lat1 * radians) * Math.Cos(lat2 * radians) * lon * lon;
        return 2 * Math.Asin(Math.Sqrt(sum)) / radians * 3600;
    }
}
