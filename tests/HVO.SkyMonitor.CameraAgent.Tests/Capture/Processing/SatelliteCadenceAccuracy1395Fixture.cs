using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal static class SatelliteCadenceAccuracy1395Fixture
{
    internal const int Size = 640;
    internal const int Seed = 139506;
    private const string StellarFieldVersion = "jittered-grid-v1";
    private const int TemporalSamples = 64;
    private const double ChargeSigma = .85;
    private const double CentroidSigma = .2;
    private const double CommonModeSigma = .85;
    private const double ClockBoundSeconds = .001;
    private static readonly TimeSpan Shutter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TransientDetectionOptions DetectorOptions = new()
    {
        Mode = TransientOperatingMode.Edge,
        ExposureIntegratedStarMask = false
    };
    private static readonly OrbitalQueryBounds Bounds = new(2, 1, 4_096, 2, 128, 256, 5_000, .125, .08);
    private static readonly AstrometricClockFacts Clock = new(
        "held-out-capture-clock", AstrometricClockSynchronization.Synchronized, ClockBoundSeconds, null);
    private const string OrbitalFixtures = "tests/fixtures/orbital-prediction-v1";
    private const string VirtualFixtures = OrbitalFixtures + "/virtual-camera";
    private const string RigSource = "src/HVO.SkyMonitor.CameraAgent/virtual-asi174.full.json";

    internal enum Records { Modern, Starlink, Historical }
    internal enum Signal { Steady, Variable, Faint, Clipped, Meteor, Aircraft }

    internal sealed record OpticalTrail(Signal Kind, string? CatalogNumber, double Start, double End, double Flux,
        IReadOnlyList<PixelPoint> Path, IReadOnlyList<double> Profile);
    internal sealed record Scene(string Name, DateTimeOffset Start, ObserverLocation Site, AltAzPoint Pointing, double FieldDegrees, Records Source,
        IReadOnlyList<string> PredictionTargets, IReadOnlyList<OpticalTrail> Truth, int ExpectedTracks = 1);
    internal sealed record Products(SatelliteCadenceStorage.Raw Raw, CausalSatelliteExtractionV1 Extraction,
        CaptureOrbitalPredictionV1 Prediction, CausalSatelliteAssessmentV1 Assessment);
    private sealed record ReferenceStar(CelestialCatalogObject Star, PixelPoint Pixel);
    private sealed record OrbitInputs(OrbitalSnapshot Snapshot, OrbitalTimeData Time, OrbitalPredictionModelFacts Model);

    // Evaluation-only positions, sampled and rounded offline from the retained elements with the Python sgp4
    // implementation. Runtime prediction never generates the light in these frames. Magnitudes are synthetic.
    internal static IReadOnlyList<Scene> Cohort() =>
    [
        new("iss-steady", new(2026, 10, 20, 17, 58, 32, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(61.2898, 248.0024), 6, Records.Modern, ["25544"],
            [
                Trail(Signal.Steady, "25544", 220_000,
                    [new(362.381, 337.145), new(351.797, 332.862), new(341.205, 328.576),
                     new(330.606, 324.287), new(319.999, 319.997), new(309.384, 315.704),
                     new(298.762, 311.409), new(288.132, 307.112), new(277.494, 302.813)]),
            ]),
        new("iss-flare", new(2026, 10, 20, 11, 27, 24, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(28.5659, 319.143), 5, Records.Modern, ["25544"],
            [
                Trail(Signal.Variable, "25544", 175_000,
                    [new(287.140, 322.505), new(295.352, 321.878), new(303.565, 321.251),
                     new(311.780, 320.625), new(319.997, 320.000), new(328.216, 319.375),
                     new(336.437, 318.751), new(344.660, 318.128), new(352.885, 317.506)]),
            ]),
        new("starlink-close", new(2026, 10, 20, 5, 34, 9, TimeSpan.Zero), new(44, -120, 50),
            new(7.6285, 246.55), 4, Records.Starlink, ["56838", "65283"],
            [
                Trail(Signal.Steady, "56838", 180_000,
                    [new(306.790, 400.870), new(302.863, 400.054), new(298.933, 399.238),
                     new(295.002, 398.422), new(291.068, 397.606), new(287.134, 396.791),
                     new(283.197, 395.976), new(279.259, 395.161), new(275.319, 394.346)]),
                Trail(Signal.Steady, "65283", 180_000,
                    [new(330.288, 245.401), new(334.946, 244.650), new(339.606, 243.899),
                     new(344.268, 243.149), new(348.931, 242.399), new(353.597, 241.649),
                     new(358.264, 240.900), new(362.933, 240.151), new(367.603, 239.402)]),
            ], ExpectedTracks: 2),
        new("starlink-separated", new(2026, 10, 20, 4, 0, 3, TimeSpan.Zero), new(40.3, -117.4, 50),
            new(36.4234, 141.0382), 5, Records.Starlink, ["56838", "65283"],
            [
                Trail(Signal.Steady, "56838", 235_000,
                    [new(532.403, 248.445), new(528.308, 253.670), new(524.220, 258.887),
                     new(520.138, 264.097), new(516.062, 269.299), new(511.994, 274.494),
                     new(507.932, 279.681), new(503.876, 284.861), new(499.827, 290.034)]),
                Trail(Signal.Steady, "65283", 235_000,
                    [new(140.048, 393.105), new(136.029, 387.516), new(132.003, 381.919),
                     new(127.970, 376.313), new(123.930, 370.698), new(119.882, 365.075),
                     new(115.828, 359.442), new(111.766, 353.801), new(107.697, 348.151)]),
            ], ExpectedTracks: 2),
        new("rocket-body", new(2026, 10, 19, 18, 53, 52, TimeSpan.Zero), new(40.2, -107.2, 50),
            new(69.1413, 79.097), 4, Records.Modern, ["25160"],
            [
                Trail(Signal.Variable, "25160", 130_000,
                    [new(356.802, 331.405), new(347.604, 328.552), new(338.404, 325.699),
                     new(329.202, 322.847), new(319.999, 319.994), new(310.794, 317.141),
                     new(301.587, 314.288), new(292.378, 311.435), new(283.167, 308.582)]),
            ]),
        new("vanguard-epoch", new(2000, 6, 28, 14, 29, 52, TimeSpan.Zero), new(-34.3, 150.6, 50),
            new(66.2318, 350.152), 3, Records.Historical, ["5"],
            [
                Trail(Signal.Steady, "5", 155_000,
                    [new(275.785, 313.219), new(286.837, 314.914), new(297.889, 316.609),
                     new(308.943, 318.304), new(319.999, 320.001), new(331.055, 321.698),
                     new(342.113, 323.396), new(353.173, 325.094), new(364.233, 326.794)]),
            ]),
        new("iss-faint", new(2026, 10, 20, 9, 50, 40, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(26.0644, 137.9421), 5, Records.Modern, ["25544"],
            [
                Trail(Signal.Faint, "25544", 15,
                    [new(351.038, 321.952), new(343.279, 321.462), new(335.519, 320.973),
                     new(327.758, 320.485), new(319.994, 319.998), new(312.230, 319.512),
                     new(304.463, 319.027), new(296.696, 318.542), new(288.926, 318.058)]),
            ]),
        new("iss-horizon", new DateTimeOffset(2026, 10, 20, 19, 38, 8, TimeSpan.Zero).AddMilliseconds(350), new(36.5, -112.4, 50),
            new(0.65, 199.8744), 2.5, Records.Modern, ["25544"],
            [
                Trail(Signal.Clipped, "25544", 150_000,
                    [new(334.907, 479.291), new(331.380, 480.177), new(327.854, 481.063),
                     new(324.329, 481.949), new(320.806, 482.835), new(317.283, 483.721),
                     new(313.762, 484.608), new(310.242, 485.494), new(306.723, 486.381)], end: 0.7572),
            ]),
        new("meteor-transverse", new(2026, 10, 19, 18, 45, 52, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(32.8743, 235.508), 5, Records.Modern, ["25544"],
            [
                Trail(Signal.Meteor, null, 1_850_000,
                    [new(326.633, 278.425), new(320.653, 362.212)], start: 0.33, end: 0.57, profile: [.65, 1.5]),
            ]),
        new("meteor-oblique", new(2026, 10, 20, 11, 28, 56, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(21.8521, 6.3479), 4, Records.Modern, ["25544"],
            [
                Trail(Signal.Meteor, null, 1_850_000,
                    [new(283.657, 338.639), new(359.553, 302.641)], start: 0.41, end: 0.65, profile: [.65, 1.5]),
            ]),
        new("aircraft-pulses", new(2026, 10, 20, 11, 25, 52, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(18.3681, 279.0233), 5, Records.Modern, ["25544"],
            [
                Trail(Signal.Aircraft, null, 170_000,
                    [new(150.000, 296.000), new(228.000, 284.000)], profile: [1, 3, 1, 3, 1, 3, 1]),
            ]),
        new("aircraft-offset", new(2026, 10, 20, 16, 21, 28, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(17.1492, 22.6799), 4, Records.Modern, ["25544"],
            [
                Trail(Signal.Aircraft, null, 190_000,
                    [new(391.000, 406.000), new(422.000, 448.000), new(451.000, 476.000)]),
            ]),
        new("stars-with-prediction", new(2026, 10, 19, 18, 47, 24, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(23.7447, 183.2262), 4, Records.Modern, ["25544"],
            []),
        new("stars-without-track", new(2026, 10, 19, 18, 30, 12, TimeSpan.Zero), new(36.5, -112.4, 50),
            new(80, 280), 4, Records.Modern, ["25544"],
            [], ExpectedTracks: 0),
    ];

    private static OpticalTrail Trail(Signal kind, string? id, double flux, PixelPoint[] path,
        double start = 0, double end = 1, double[]? profile = null) =>
        new(kind, id, start, end, flux, path, profile ?? (kind == Signal.Variable ? [1, .72, 1.1, 2.8, 1.25, .62, 1.2] : [1]));

    internal static string CohortHash(IReadOnlyList<Scene> scenes) =>
        CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            scenes,
            Size,
            Seed,
            shutter = Shutter.Ticks,
            cadence = Interval.Ticks,
            TemporalSamples,
            ChargeSigma,
            CentroidSigma,
            CommonModeSigma,
            ClockBoundSeconds,
            Bounds,
            StellarFieldVersion,
            gap = DetectorOptions.MaximumAdjacentStartIntervalSeconds,
            extraction = TransientCandidateExtractionProfiles.EdgeV1
        });

    internal static async Task<Products> RunAsync(Scene scene, CancellationToken token)
    {
        // Only anonymous charge keyframes cross the camera boundary. The predictions receive the separately
        // declared search targets and retained element records. The detector receives just raw window inputs.
        var optics = new VirtualTransientScenarioDefinition
        {
            ScenarioId = "held-out-charge",
            ScenarioVersion = "1",
            Seed = Seed,
            EpochUtc = scene.Start,
            TemporalSampleCount = TemporalSamples,
            SensorTracks = scene.Truth.Select(CameraTrack).ToArray()
        };
        var configuration = Configuration(scene.Site, scene.Start, scene.Pointing, scene.FieldDegrees, optics);
        var stars = ReferenceStars(RigProjectionContextFactory.Create(configuration.Rig), scene.Site, scene.Start + Shutter / 2);
        var window = await CaptureWindowAsync(configuration, scene.Start, stars, token).ConfigureAwait(false);
        var extraction = await ExtractAsync(configuration, window, token).ConfigureAwait(false);
        var raw = window[^1];
        var (prediction, evidence) = await PredictAsync(raw, configuration.Rig, scene.Source, scene.Site,
            scene.PredictionTargets, token).ConfigureAwait(false);
        var capture = extraction.Capture;
        var (solution, mapping) = FitPose(capture, prediction.Input.Geometry, scene.Site, stars, token);
        var assessed = CausalSatelliteAssociation.Assess(extraction, evidence, solution, mapping, token);
        var assessment = CausalSatelliteAssociationJson.ParseAssessment(CausalSatelliteAssociationJson.Serialize(assessed));
        Assert.AreEqual(capture, assessment.Capture);
        Assert.AreEqual(extraction.Extraction.ExtractionIdentitySha256, assessment.ExtractionIdentitySha256);
        return new(raw, extraction, prediction, assessment);
    }

    private static VirtualTransientSensorTrack CameraTrack(OpticalTrail trail, int index)
    {
        // Sample both the authored flux curve and the authored path knots without making either depend on
        // detector output. The least common multiple of the 8 path and 6 flux subdivisions is 24.
        return new()
        {
            PrimitiveId = FormattableString.Invariant($"signal-{index:D2}"),
            Keyframes = Enumerable.Range(0, 25).Select(i =>
            {
                var fraction = i / 24d;
                var point = Sample(trail.Path, fraction, static (a, b, f) => new(
                    a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f));
                return new VirtualTransientSensorKeyframe
                {
                    OffsetSeconds = trail.Start + fraction * (trail.End - trail.Start),
                    PixelX = point.X,
                    PixelY = point.Y,
                    ElectronsPerSecond = trail.Flux * Sample(trail.Profile, fraction, static (a, b, f) => a + (b - a) * f),
                    SigmaPixels = ChargeSigma
                };
            }).ToArray()
        };

        static T Sample<T>(IReadOnlyList<T> knots, double fraction, Func<T, T, double, T> interpolate)
        {
            var position = fraction * (knots.Count - 1);
            var index = (int)position;
            return index == knots.Count - 1 ? knots[index] : interpolate(knots[index], knots[index + 1], position - index);
        }
    }

    private static CameraModuleConfig Configuration(ObserverLocation site, DateTimeOffset start, AltAzPoint pointing,
        double fieldDegrees, VirtualTransientScenarioDefinition optics)
    {
        using var profile = JsonDocument.Parse(ReadPinned(RigSource,
            "363C11F7AD10BE434413D744E2663D01F656A3FBEDB6405E844529187FABC5CD"));
        var rig = profile.RootElement.GetProperty("rig").Deserialize<CameraRigConfig>(SatelliteCadenceHarness.EvidenceJson)!;
        rig = rig with
        {
            Sensor = rig.Sensor with { WidthPixels = Size, HeightPixels = Size, StrideBytes = Size * 2 },
            Optics = new("Perspective", 0, fieldDegrees, 0, LensKind.Telescope, Size / 2d, Size / 2d,
                HorizontalFlip: true, CalibrationVersion: "held-out-perspective-v1"),
            Orientation = new(pointing.AltitudeDegrees, pointing.AzimuthDegrees, 0),
            Pipeline = new(Interval, Shutter, Shutter, 1, 1)
        };
        var options = JsonSerializer.SerializeToElement(new
        {
            seed = Seed,
            fixedSequenceStartUtc = start - 2 * Interval,
            fixedSceneUtc = start + Shutter / 2,
            illuminationMode = "ControlledNight",
            renderSolarSystemDisks = false,
            shotNoiseEnabled = true,
            magnitudeZeroElectronsPerSecond = 1_800,
            bortleClass = 3,
            asi174Sensor = new { enabled = true, blackLevelAdu = 64 },
            transientScenario = optics
        }, SatelliteCadenceHarness.EvidenceJson);
        return new(new(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters, "UTC"),
            new("VirtualSky", options), rig, CapturePipelineConfig.Empty, "satellite-accuracy");
    }

    private static async Task<SatelliteCadenceStorage.Raw[]> CaptureWindowAsync(CameraModuleConfig configuration,
        DateTimeOffset target, IReadOnlyList<ReferenceStar> stars, CancellationToken token)
    {
        var first = target - 2 * Interval;
        var clock = new ExposureTestTimeProvider(first, autoAdvance: true);
        var camera = new VirtualSkyCameraModule(clock, new InMemoryCelestialCatalog(stars.Select(s => s.Star)),
            new ProjectedSceneStore());
        await using var lifetime = camera.ConfigureAwait(false);
        await camera.InitializeAsync(configuration, token).ConfigureAwait(false);
        var frames = new SatelliteCadenceStorage.Raw[3];
        for (var i = 0; i < frames.Length; i++)
        {
            var start = first + i * Interval;
            var request = new CaptureRequest(start, Interval, CaptureMode.Still, new(Shutter, 1, null, null));
            var result = await camera.CaptureAsync(request, token).ConfigureAwait(false);
            var timing = result.AcquisitionTiming!;
            Assert.AreEqual(start, timing.ExposureStartedUtc);
            Assert.AreEqual(start + Shutter, timing.ExposureEndedUtc);
            var pixels = result.Frame!.PixelData.ToArray();
            var submission = new CaptureLoopSubmission(request, result, start, Interval, timing.ReadoutCompletedUtc - start);
            var (captureId, artifactId) = RawCaptureDescriptorFactory.CreateStableIds(configuration, submission);
            var descriptor = RawCaptureDescriptorFactory.Create(configuration, submission,
                new(configuration.AgentId!, i + 1, captureId, artifactId), Sha(pixels), timing.ReadoutCompletedUtc.AddMilliseconds(1));
            Assert.AreEqual((Size, Size, Size * 2, CameraPixelFormat.Mono16, FrameByteOrder.LittleEndian),
                (descriptor.Layout.Width, descriptor.Layout.Height, descriptor.Layout.StrideBytes, descriptor.Layout.PixelFormat,
                    descriptor.Layout.ByteOrder));
            frames[i] = new(descriptor, pixels);
            clock.Advance(Interval - Shutter);
        }
        return frames;
    }

    private static async Task<CausalSatelliteExtractionV1> ExtractAsync(CameraModuleConfig configuration,
        SatelliteCadenceStorage.Raw[] window, CancellationToken token)
    {
        // The star field is held fixed over the window. Keep the detector's projected star mask empty so it
        // cannot drift against those pixels. The temporal background sees stars and sensor noise in all frames.
        var detector = new TransientDetectorRuntime(new InMemoryCelestialCatalog([]));
        var sources = await detector.CreateSourcesAsync(window.Select((frame, index) => (frame, index))
            .ToDictionary(item => item.index - 2, item => item.frame.Measurement(configuration)), DetectorOptions, token)
            .ConfigureAwait(false);
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2], sources[-1]], [], TimeSpan.FromSeconds(DetectorOptions.MaximumAdjacentStartIntervalSeconds)), token);
        Assert.IsNotNull(background.Product, background.ReasonCode);
        var descriptor = window[^1].Descriptor;
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        Guid Id(string kind, int i) => ProcessingIdentity.CreateArtifactId(
            CaptureContractJson.ComputeCanonicalJsonSha256(new { capture.CaptureId, kind, i }));
        var options = TransientCandidateExtractionProfiles.EdgeV1;
        var slots = Enumerable.Range(0, options.MaximumCandidates)
            .Select(i => new TransientCandidateIdentitySlot(Id("candidate", i), Id("event", i))).ToArray();
        var extracted = TransientDetectorRuntime.Extract(descriptor.Capture.AgentId, descriptor.Timing.DurableIngressUtc,
            background.Product, sources, slots, options, centered: false, token);
        Assert.IsTrue(extracted.Status is TransientCandidateExtractionStatus.Produced or TransientCandidateExtractionStatus.NoCandidate,
            $"{capture.Exposure.StartUtc:O}: {extracted.Status} ({extracted.ReasonCode}, {extracted.Field})");
        Assert.IsNotNull(extracted.Descriptor);
        var extraction = TransientCandidateExtractionJson.Parse(TransientCandidateExtractionJson.Serialize(extracted.Descriptor));
        Assert.AreEqual(TransientCandidateExtractionProfiles.EdgeV1, extraction.Options);
        CollectionAssert.AreEqual(new[] { TransientTemporalPosition.NMinus2, TransientTemporalPosition.NMinus1, TransientTemporalPosition.N },
            extraction.OrderedSources.Select(source => source.Position).ToArray());
        return new(capture, extraction, sources[0].Input.Descriptor,
            Enumerable.Range(0, extraction.Candidates.Count).Select(i => Id("observation", i)).ToArray());
    }

    private static async Task<(CaptureOrbitalPredictionV1, CausalSatellitePredictionEvidence)> PredictAsync(
        SatelliteCadenceStorage.Raw raw, CameraRigConfig rig, Records source, ObserverLocation site,
        IReadOnlyList<string> targets, CancellationToken token)
    {
        var (snapshot, time, model) = LoadOrbit(source);
        var descriptor = raw.Descriptor;
        var readout = descriptor.Layout.Readout!;
        var geometry = new OrbitalGeometryFacts(OrbitalGeometryBasis.ConfiguredRig, descriptor.Profiles.Rig.Sha256,
            CaptureContractJson.ComputeCanonicalJsonSha256(readout), readout, descriptor.Profiles.Calibration.Sha256,
            null, null, OrbitalProjectionCoordinates.ReadoutView, RigProjectionContextFactory.Create(rig),
            ProjectedSceneImageTransformV1.Identity(Size, Size), HorizonPolicy.GeometricHorizon);
        var cutoff = descriptor.Timing.DurableIngressUtc;
        var supplied = snapshot.Manifest.Sources.Single();
        var historical = source == Records.Historical;
        var availability = historical
            ? new CaptureOrbitalAvailabilityV1(CaptureOrbitalAssessmentMode.RetrospectiveReassessment, cutoff,
                supplied.RetrievedUtc, supplied.RetrievedUtc)
            : new(CaptureOrbitalAssessmentMode.OriginalAvailability, cutoff, cutoff, supplied.RetrievedUtc);
        var snapshotRead = OrbitalSnapshotReadResult.Available(snapshot);
        var plan = new CaptureOrbitalPredictionInput(descriptor, site, geometry,
            CaptureOrbitalPredictionInput.BindTiming(descriptor, null), model, Bounds, availability, snapshotRead,
            new([new(supplied.DatasetKey, 0)]), targets.Select(id => new OrbitalObjectIdentity("norad", id)));
        var recipe = new CaptureOrbitalPredictionRecipe(plan, time);
        var execution = await new ProcessingRecipeExecutor([recipe]).ExecuteAsync(new(CaptureOrbitalPredictionRecipe.Name,
            JsonSerializer.SerializeToElement(new { }), ProcessingInputSelector.Raw(descriptor.Artifact.Variant),
            [raw.Artifact()], "held-out-exposure"), token).ConfigureAwait(false);
        Assert.HasCount(1, execution.Products);
        var product = execution.Products.Single();
        var prediction = CaptureOrbitalPredictionJson.Parse(product.Payload.Span, plan);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, prediction.Status, prediction.Reason.ToString());
        Assert.AreEqual(targets.Count, prediction.EvaluatedObjects);
        var pin = new CausalSatellitePredictionPinV1(plan.IdentitySha256, product.ChecksumSha256, snapshot.Manifest.ManifestSha256,
            availability, model);
        return (prediction, new(pin, prediction, CausalSatelliteReason.Compared));
    }

    private static ReferenceStar[] ReferenceStars(ProjectionContext projection, ObserverLocation site, DateTimeOffset utc)
    {
        var projector = ProjectorFactory.Create(projection);
        // Jitter within each cell to prevent shifted or rotated aliases in blind pattern matching.
#pragma warning disable CA5394 // The fixture star positions require a reproducible seed.
        var random = new Random(Seed);
        var stars = new ReferenceStar[32];
        for (var i = 0; i < stars.Length; i++)
        {
            var pixel = new PixelPoint(38 + 71 * (i % 8) + random.Next(4, 66),
                18 + 112 * (i / 8) + random.Next(6, 105));
            var sky = projector.Unproject(pixel)!.Value;
            Assert.IsTrue(sky.AltitudeDegrees > 0, "The reference field must be above the geometric horizon.");
            var eq = EquatorialPrecession.PrecessToJ2000(CoordinateTransforms.HorizontalToEquatorial(sky, utc,
                site.LatitudeDegrees, site.LongitudeDegrees), utc);
            var id = FormattableString.Invariant($"cal-star-{i:D2}");
            stars[i] = new(new(id, id, eq.RightAscensionHours, eq.DeclinationDegrees, 1.8 + .1 * i), pixel);
        }
#pragma warning restore CA5394
        return stars;
    }

    private static (MeasuredAstrometrySolutionV1, AstrometricMapping) FitPose(CausalSatelliteCaptureV1 capture,
        OrbitalGeometryFacts geometry, ObserverLocation site, IReadOnlyList<ReferenceStar> reference, CancellationToken token)
    {
        const string recipe = "held-out-astrometry-v1";
        var calibration = new AstrometricCalibration(geometry.Projection, recipe, capture.MeasuredLayoutSha256);
        var pin = calibration.IdentitySha256;
        var frame = new AstrometricFrameContext(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
            CaptureContractJson.ComputeCanonicalJsonSha256(site), site, capture.Exposure.StartUtc, capture.Exposure.EndUtc, recipe, pin);
        var stars = reference.Select(s => s.Star).ToArray();
        var centroids = reference.Select((s, i) => new AstrometricDetection(i,
            s.Pixel, 1000 - 15 * i)).ToArray();
        var package = new AstrometricCatalogProvenance(recipe, "1", "fixture", "unspecified");
        var catalog = new AstrometricCatalogData(new(recipe, "1", new Uri("https://example.invalid/astrometry"),
            CaptureContractJson.ComputeCanonicalJsonSha256(stars), "synthetic", "1"), stars, true, 7, provenance: package);
        var settings = new AstrometricSolverOptions(MaximumCatalogMagnitude: 7);
        var fit = AstrometricSolver.Solve(frame, calibration, catalog, centroids, settings, token);
        Assert.IsTrue(fit.Assessment.HasMeasuredMapping, fit.Assessment.Reason);
        var covariance = centroids.Select(c => new AstrometricPixelCovariance(c.Index, CentroidSigma * CentroidSigma, 0,
            CentroidSigma * CentroidSigma)).ToArray();
        var uncertainty = AstrometricUncertaintyEstimator.Estimate(calibration, catalog, settings, fit, centroids, covariance,
            Clock, geometry.Readout, options: new(CommonModePixelSigma: CommonModeSigma, MaximumIterations: 64), cancellationToken: token);
        Assert.IsTrue(uncertainty.IsAvailable, $"{capture.Exposure.StartUtc:O}: {uncertainty.ReasonCode}");
        var quality = fit.Assessment.Quality!;
        var residuals = new MeasuredAstrometryResidualSummaryV1(fit.Associations.Count,
            fit.Associations.Where(a => !a.Verification).Select(a => a.DetectionIndex).Order().ToArray(),
            fit.Associations.Where(a => a.Verification).Select(a => a.DetectionIndex).Order().ToArray(), [],
            quality.FittingRmsPixels, quality.VerificationRmsPixels, fit.Associations.Max(a => a.ResidualPixels), null, "available", fit.Associations);
        return (new(MeasuredAstrometrySolutionV1.CurrentSchemaVersion, pin, capture.DescriptorSha256, capture.RawArtifactId, pin, pin, pin,
            capture.MeasuredLayoutSha256, package, fit.Assessment, residuals, uncertainty, uncertainty.ReasonCode),
            new(calibration, fit.Assessment));
    }

    private static OrbitInputs LoadOrbit(Records source)
    {
        var (folder, manifestHash, recordsHash) = source switch
        {
            Records.Modern => ("six-facts", "D31AE9DABE8F3FCEDD2BA6CFC3894B760CC8ADC484771EE2DEFD2AB5CDC000EC",
                "C77AED1EA73B3BADCCB3E8112339A6F7CD21B3BFC19FA2C60432E993556979C9"),
            Records.Starlink => ("two-starlinks", "2A392F699C1172ECD59EAEB99192D5275A4FEC3EE903470F5DEED4F041FFFEE7",
                "732013C27045BA6F1F896A888CF200D84F2212C9F12450D7B7C9C94CE18091AA"),
            _ => ("inactive", "8E64CBA61F27BFBFC9D64A8907226DD9454EC8F337495B16B0B0AA887909A3F6",
                "842F13BF97ECD38FFCE738D4F0A1C22815C845180115EDDA2180FDFFB58845E6")
        };
        var path = VirtualFixtures + "/snapshots/" + folder;
        var snapshot = OrbitalSnapshot.Parse(ReadPinned(path + "/manifest.json", manifestHash), ReadPinned(path + "/records.json", recordsHash));
        Assert.IsNotNull(snapshot.Snapshot);
        var (eop, eopHash, modelPath, modelHash) = source == Records.Historical
            ? (VirtualFixtures + "/final-2000.finals2000A", "F13535B5EC4F6B4013C610AB7C6B41ED2C4A03B5B030C08FD171D975B6C47FA2",
                "inactive", "5AFFE1523D6FB99C66F19498CEB845E625FC1D266D0C714622426BC6431A49C8")
            : (OrbitalFixtures + "/time/predicted-2026.finals2000A", "A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B",
                "iss", "FD44F43B3D992A9355DA87840B7974F8C9C43755372DC18422454B4A95F3E659");
        var time = OrbitalTimeData.FromFinals2000A(ReadPinned(eop, eopHash),
            ReadPinned(OrbitalFixtures + "/time/leap-seconds.list", "DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433"));
        // Only the adopted model descriptor is reused from these older exploratory products.
        var model = OrbitalPredictionJson.ParseTrack(ReadPinned(VirtualFixtures + "/tracks/" + modelPath + "/track-03.json", modelHash)).Model;
        return new(snapshot.Snapshot, time, model);
    }

    private static byte[] ReadPinned(string path, string expectedSha)
    {
        // The 2000 archive is retained in the repository and is not copied into the test output directory.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, path);
            if (!File.Exists(file))
                continue;
            var bytes = File.ReadAllBytes(file);
            Assert.AreEqual(expectedSha, Sha(bytes), path);
            return bytes;
        }
        throw new FileNotFoundException("Pinned accuracy fixture is missing from the checkout.", path);
    }

    internal static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
