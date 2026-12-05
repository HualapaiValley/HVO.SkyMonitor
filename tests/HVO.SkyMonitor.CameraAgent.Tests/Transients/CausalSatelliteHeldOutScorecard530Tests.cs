using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Disposition = HVO.SkyMonitor.Processing.CausalSatelliteDisposition;
using Reason = HVO.SkyMonitor.Processing.CausalSatelliteReason;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
[DoNotParallelize]
public sealed class CausalSatelliteHeldOutScorecard530Tests
{
    private const string CohortId = "530-s8-heldout-v2";
    private const string FrozenSha256 = "28DB917836669F174B59567B9614EA82C117AD9C3A4D50602BCF266576078668";
    private const string Dataset = "fixture:orbital";
    private const string Agent = "linear-camera";
    private const int Size = 512;
    private static readonly DateTimeOffset Start = new(2026, 10, 24, 3, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(1);
    private static readonly ObserverLocation Observer = new(0, 0, 0);
    private static readonly AstrometricClockFacts Clock = new("capture-clock", AstrometricClockSynchronization.Synchronized, .002, null);
    private static readonly CameraRigConfig Rig = new(
        new(Agent, Size, Size, 2, SensorColorMode.Mono, CameraPixelFormat.Mono16),
        new("EquidistantFisheye", 0, 180, 0, LensKind.Fisheye, Size / 2, Size / 2, 232,
            FocalLengthXPixels: 144, CalibrationVersion: Agent),
        new(72, 243, 17), new(Exposure, Exposure, Exposure, 1, 1),
        Readout: new(new(0, 0, Size, Size), 1, 1, FrameBinningAlgorithm.IdentityV1, CameraPixelFormat.Mono16,
            16, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.IdentityV1, FrameLevelCodeSpace.StoredContainer,
            0, ushort.MaxValue));
    private static readonly FrameLayoutDescriptor Layout = SensorReadoutResolver.Resolve(Rig.Sensor, Rig.Readout!).Layout;
    private static readonly ProjectionContext Projection = RigProjectionContextFactory.Create(Rig);
    private static readonly ProjectedSceneImageTransformV1 Transform = ProjectedSceneImageTransformV1.Identity(Size, Size);
    private static readonly string RigHash = RigProjectionContextFactory.CreateProfileHashSha256(Rig);
    private static readonly string CalibrationHash = CaptureContractJson.ComputeCanonicalJsonSha256(Rig.Optics);
    private static readonly RecipeIdentityDescriptor RawRecipe = RecipeIdentityDescriptor.Create(
        "linear-raw", "1.0.0", "sensor-v1", JsonSerializer.SerializeToElement(new { }));

    private enum Pattern { Line, Pulse, Sky, Dark, Hot }
    private enum Scenario { ISS, Starlink, Inactive, Meteor, Aircraft, Control, Degraded }
    private enum Brightness { Bright, Nominal, FaintBoundary, NoStreak }
    private enum Coverage { Complete, Stale, Missing, Clipped, WeakGeometry }

    // Only numeric sensor settings and shutter state reach the renderer. A zero step on an axis keeps that coordinate fixed.
    private sealed record Sensor(int Seed, int X, int Y, int StepX, int StepY, int Samples, int Signal, Pattern Pattern = Pattern.Line);
    private sealed record PathSpec(string Norad, double X, double Y, double EndX, double EndY);
    private sealed record Forecast(Coverage Coverage, params PathSpec[] Paths);
    private sealed record Key(Scenario Scenario, Brightness Brightness, string? OpticalSatellite, Disposition? Expected, Reason Reason,
        int Plausible = 0);
    private sealed record Case(string Id, Sensor Sensor, Forecast Forecast, Key Truth);

    private static Case[] CreateCohort()
    {
        const string iss = "25544", starlinkA = "56838", starlinkB = "65283", vanguard = "5";
        var bright = new Sensor(531801, 216, 236, 1, 0, 37, 3200);
        var nominal = new Sensor(531802, 228, 248, 1, 0, 39, 1050);
        var faint = new Sensor(531803, 225, 244, 1, 0, 37, 112);
        var parallel = new Sensor(531804, 222, 258, 1, 0, 39, 1050);
        var issBright = new PathSpec(iss, 216.5, 236.5, 252.5, 236.5);
        var issNominal = new PathSpec(iss, 228.5, 248.5, 266.5, 248.5);
        var issFaint = new PathSpec(iss, 225.5, 245.15, 261.5, 245.15);
        var ambiguousPair = new Forecast(Coverage.Complete, new PathSpec(starlinkA, 222.5, 258.35, 260.5, 258.35),
            new PathSpec(starlinkB, 222.5, 258.65, 260.5, 258.65));
        var control = new Key(Scenario.Control, Brightness.NoStreak, null, null, Reason.NoCandidates);
        var meteor = new Key(Scenario.Meteor, Brightness.Nominal, null, Disposition.Unidentified, Reason.NoPlausibleTrack);
        return
        [
            new("01-iss-bright", bright, new(Coverage.Complete, issBright),
                new(Scenario.ISS, Brightness.Bright, iss, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("02-iss-nominal", nominal, new(Coverage.Complete, issNominal),
                new(Scenario.ISS, Brightness.Nominal, iss, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("03-iss-faint", faint, new(Coverage.Complete, issFaint),
                new(Scenario.ISS, Brightness.FaintBoundary, iss, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("04-iss-below-floor", faint with { Signal = 12 }, new(Coverage.Complete, issFaint),
                new(Scenario.ISS, Brightness.FaintBoundary, iss, null, Reason.NoCandidates)),
            new("05-starlink-resolved", parallel, new(Coverage.Complete,
                new PathSpec(starlinkA, 222.5, 262.5, 260.5, 262.5), new PathSpec(starlinkB, 222.5, 258.5, 260.5, 258.5)),
                new(Scenario.Starlink, Brightness.Nominal, starlinkB, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("06-starlink-ambiguous", parallel, ambiguousPair,
                new(Scenario.Starlink, Brightness.Nominal, starlinkB, Disposition.Ambiguous, Reason.CompetingTracks, 2)),
            new("07-vanguard", new(531805, 237, 273, 1, 0, 37, 1080), new(Coverage.Complete, new PathSpec(vanguard, 237.5, 273.5, 273.5, 273.5)),
                new(Scenario.Inactive, Brightness.Nominal, vanguard, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("08-vanguard-near-miss", new(531806, 228, 250, 1, 0, 37, 112), new(Coverage.Complete, new PathSpec(vanguard, 228.5, 252.15, 264.5, 252.15)),
                new(Scenario.Inactive, Brightness.FaintBoundary, vanguard, Disposition.Unidentified, Reason.NoPlausibleTrack)),
            new("09-collinear-meteor", new(531807, 239, 225, 1, 0, 14, 1100), new(Coverage.Complete, new PathSpec(vanguard, 230.5, 225.5, 262.5, 225.5)), meteor),
            new("10-crossing-meteor", new(531808, 244, 222, 0, 1, 37, 3300), new(Coverage.Complete, new PathSpec(iss, 225.5, 240.5, 263.5, 240.5)),
                meteor with { Brightness = Brightness.Bright }),
            new("11-wrong-shutter-meteor", new(531809, 212, 267, 1, 0, 37, 1400), new(Coverage.Complete, new PathSpec(iss, 248.5, 267.5, 284.5, 267.5)), meteor),
            new("12-aircraft-pulses", new(531810, 237, 286, 1, 0, 39, 3600, Pattern.Pulse), new(Coverage.Complete, new PathSpec(starlinkA, 237.5, 278.5, 275.5, 278.5)),
                new(Scenario.Aircraft, Brightness.Bright, null, Disposition.Unidentified, Reason.NoPlausibleTrack)),
            new("13-quiet-sky", nominal with { Pattern = Pattern.Sky, Signal = 0 }, new(Coverage.Complete, issNominal), control),
            new("14-shutter-dark", nominal with { Pattern = Pattern.Dark, Signal = 0 }, new(Coverage.WeakGeometry, issNominal), control),
            new("15-fixed-hot-pixel", nominal with { Pattern = Pattern.Hot, Signal = 25000 }, new(Coverage.Complete, issNominal), control),
            new("16-predicted-invisible", parallel with { Pattern = Pattern.Sky, Signal = 0 }, ambiguousPair, control),
            new("17-stale", nominal, new(Coverage.Stale, issNominal), new(Scenario.Degraded, Brightness.Nominal, iss, Disposition.Unknown, Reason.StaleSnapshot)),
            new("18-missing", nominal, new(Coverage.Missing), new(Scenario.Degraded, Brightness.Nominal, iss, Disposition.Unknown, Reason.MissingSnapshot)),
            new("19-clipped", bright, new(Coverage.Clipped, issBright), new(Scenario.Degraded, Brightness.Bright, iss, Disposition.Unknown, Reason.ClippedTrack)),
            new("20-weak-fit", faint, new(Coverage.WeakGeometry, issFaint),
                new(Scenario.Degraded, Brightness.FaintBoundary, iss, Disposition.Unknown, Reason.UnqualifiedAstrometry))
        ];
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed record StarField(CelestialCatalogObject[] Stars, CatalogMetadata Metadata, VisibleScene Visible, double[] Baseline);
    private sealed record Frame(ReconstructionDescriptor Descriptor, CausalSatelliteCaptureV1 Capture, ProcessingArtifact Artifact);
    private sealed record Measurement(Frame Target, CausalSatelliteExtractionV1 Input);

    private static async Task<StarField> CreateFieldAsync(CancellationToken token)
    {
        var midpoint = Start + Exposure / 2;
        var stars = CompactAstrometryField.CreateStars(Projection, Observer, midpoint, offsetScale: 2);
        var metadata = new CatalogMetadata(Agent, "1", new Uri("https://example.test/stars"),
            MeasuredAstrometryFixture.Hash(Agent), "test-generated", "1");
        var visible = await new VisibleSceneBuilder(new InMemoryCelestialCatalog(stars)).BuildAsync(new VisibleSceneRequest(
            midpoint, Observer, Projection, new CatalogQuery(7, 100), metadata, projectionVersion: Rig.Optics.CalibrationVersion), token).ConfigureAwait(false);
        var pixels = MeasuredStellarAssociationFixtures.Field(Size, Size);
        var shifted = ProjectorFactory.Create(Projection with { RollDegrees = Projection.RollDegrees + .035 });
        foreach (var star in visible.Objects)
            if (shifted.Project(star.GeometricHorizontal) is { } point)
                MeasuredStellarAssociationFixtures.AddGaussian(pixels, point, 1.4, 1250, Size);
        return new(stars, metadata, visible, pixels);
    }

    private static Frame Render(StarField field, Sensor sensor, int offset)
    {
        var pixels = sensor.Pattern == Pattern.Dark ? MeasuredStellarAssociationFixtures.Field(Size, Size) : (double[])field.Baseline.Clone();
        MeasuredStellarAssociationFixtures.AddNoise(pixels, sensor.Seed + 100 * offset, 3);
        if (sensor.Pattern == Pattern.Hot)
            pixels[sensor.Y * Size + sensor.X] += sensor.Signal;
        if (offset == 0 && sensor.Pattern is Pattern.Line or Pattern.Pulse)
        {
            for (var i = 0; i < sensor.Samples; i++)
            {
                var index = (sensor.Y + i * sensor.StepY) * Size + sensor.X + i * sensor.StepX;
                pixels[index] += sensor.Pattern == Pattern.Pulse && i % 8 >= 3 ? sensor.Signal / 5 : sensor.Signal;
            }
        }

        var bytes = MeasuredStellarAssociationFixtures.RawArtifact(pixels, width: Size, height: Size).Payload;
        var sha = ProcessingIdentity.ComputePayloadSha256(bytes);
        var start = Start.AddSeconds(offset * 5);
        var end = start + Exposure;
        var ingress = end.AddMilliseconds(20);
        var sequence = 3 + offset;
        var rig = new ProfileIdentityDescriptor(Agent, "1", RigHash);
        var calibration = new ProfileIdentityDescriptor(Agent, "1", CalibrationHash);
        var descriptor = new ReconstructionDescriptor(new(Agent, Agent, sequence, Slot(sha, sequence, 0)),
            new(start, start, end, end.AddMilliseconds(10), ingress), new(Exposure, Exposure, 1, 1, null, null, null, null),
            new(rig, calibration, calibration, rig, rig), Layout, new(Slot(sha, sequence, 1), FrameArtifactRole.Raw, Agent, "source", ingress,
                [], RawRecipe, "application/x-hvo-frame", sha));
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        var raw = new ProcessingArtifact(capture.RawArtifactId, FrameArtifactRole.Raw, descriptor.Artifact.Variant,
            ProcessingIdentity.CreateRecipeIdentity(RawRecipe).IdentitySha256, descriptor.Artifact.MediaType, Layout, bytes,
            ingress, Exposure, new(RigHash, Agent, CalibrationHash, Agent, Agent, "night", Agent), sequence,
            ObservationStartedUtc: start, ObservationEndedUtc: end)
        { CaptureId = capture.CaptureId, DescriptorIdentitySha256 = capture.DescriptorSha256 };
        return new(descriptor, capture, raw);
    }

    // Content- and sequence-derived slots carry no row number, object ID or expected disposition.
    private static Guid Slot(string sha, int sequence, int slot) => ProcessingIdentity.CreateArtifactId(
        MeasuredAstrometryFixture.Hash(FormattableString.Invariant($"{sha}/{sequence}/{slot}")));

    private static string Fingerprint(Case[] cases, IEnumerable<string[]> orderedRawHashes) =>
        ProcessingIdentity.ComputePayloadSha256(OrbitalContract.SerializeCanonical(new
        {
            CohortId,
            Start,
            Exposure,
            Rig,
            Clock,
            Dataset,
            Cases = cases,
            OrderedRawSha256 = orderedRawHashes.ToArray()
        }));

    [TestMethod]
    public async Task FrozenManifestBindsRendererForecastsAndPrivateScoringKey()
    {
        var cases = CreateCohort();
        var field = await CreateFieldAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var rawHashes = cases.Select(row => Enumerable.Range(-2, 3)
            .Select(offset => Render(field, row.Sensor, offset).Capture.RawSha256).ToArray());
        Assert.AreEqual(FrozenSha256, Fingerprint(cases, rawHashes));
    }

    private static async Task<Measurement> ExtractAsync(StarField field, Sensor sensor, CancellationToken token)
    {
        var frames = Enumerable.Range(-2, 3).ToDictionary(offset => offset, offset => Render(field, sensor, offset));
        var rawSources = frames.ToDictionary(pair => pair.Key, pair =>
        {
            var (descriptor, capture, raw) = pair.Value;
            var locator = new TransientWholeArtifactLocatorV1(TransientWholeArtifactLocatorV1.CurrentSchemaVersion,
                TransientSourceLocatorKind.WholeArtifact, new(raw.ArtifactId, raw.Role, raw.Variant, raw.RecipeIdentitySha256, capture.RawSha256));
            var source = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion,
                raw.ArtifactId, locator, capture.Exposure.StartUtc, capture.Exposure.EndUtc, TransientTimingQuality.Reported, new(Agent, "1"));
            return new TransientMeasurementSource(raw, source, Rig, new(Observer.LatitudeDegrees, Observer.LongitudeDegrees,
                Observer.ElevationMeters, "UTC"), descriptor.Location, capture.Exposure.StartUtc, Exposure);
        });
        var detector = new TransientDetectorRuntime(new InMemoryCelestialCatalog([]));
        var sources = await detector.CreateSourcesAsync(rawSources, new(), token).ConfigureAwait(false);
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2], sources[-1]], [], TimeSpan.FromSeconds(30)), token);
        Assert.IsNotNull(background.Product, background.ReasonCode);
        var target = frames[0];
        var options = TransientCandidateExtractionProfiles.EdgeV1;
        var slots = Enumerable.Range(0, options.MaximumCandidates).Select(i =>
            new TransientCandidateIdentitySlot(Slot(target.Capture.RawSha256, 3, 3 * i + 2), Slot(target.Capture.RawSha256, 3, 3 * i + 3))).ToArray();
        var extracted = TransientDetectorRuntime.Extract(Agent, target.Descriptor.Timing.DurableIngressUtc, background.Product,
            sources, slots, options, centered: false, token);
        Assert.IsNotNull(extracted.Descriptor, extracted.ReasonCode);
        var receipt = extracted.Descriptor;
        Assert.AreEqual(TransientTemporalBackgroundKind.CausalProvisional, receipt.Background.Kind);
        Assert.AreEqual(TransientCandidateExtractionProfiles.EdgeV1, receipt.Options);
        CollectionAssert.AreEqual(new[] { TransientTemporalPosition.NMinus2, TransientTemporalPosition.NMinus1, TransientTemporalPosition.N },
            receipt.OrderedSources.Select(s => s.Position).ToArray());
        CollectionAssert.AreEqual(Enumerable.Range(-2, 3).Select(i => frames[i].Capture.RawSha256).ToArray(),
            receipt.OrderedSources.Select(s => s.Source.Locator.Artifact.ChecksumSha256).ToArray());
        Assert.IsTrue(receipt.OrderedSources.All(s => s.Source.Locator.Artifact.Role == FrameArtifactRole.Raw));
        var observations = Enumerable.Range(0, receipt.Candidates.Count).Select(i => Slot(target.Capture.RawSha256, 3, 3 * i + 4)).ToArray();
        return new(target, new(target.Capture, receipt, sources[0].Input.Descriptor, observations));
    }

    private static async Task<(MeasuredAstrometrySolutionV1 Solution, AstrometricMapping? Mapping)> FitAsync(
        StarField field, Frame target, bool requireDenseFit, CancellationToken token)
    {
        var (_, capture, raw) = target;
        var sky = ProjectedSceneJson.Create(ProjectedSceneKind.Predicted, field.Visible, Transform,
            new(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256), Rig.Optics.CalibrationVersion, Agent);
        var executor = new ProcessingRecipeExecutor();
        var measuredOutcome = await executor.ExecuteAsync(MeasuredStellarAssociationFixtures.Request(raw, sky), token).ConfigureAwait(false);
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
            new(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256, MeasuredAstrometryFixture.Hash("observer"),
                Observer, capture.Exposure.StartUtc, capture.Exposure.EndUtc, associations.Measurement.AlgorithmVersion, associations.Measurement.SettingsIdentitySha256),
            Projection, Rig.Optics.CalibrationVersion, capture.MeasuredLayoutSha256, field.Metadata, field.Stars, true, 7,
            AstrometricConventions.CoordinateModel, new(field.Metadata.Name, field.Metadata.Version, "fixture", "unspecified"),
            measured.ArtifactId, associations.AssociationIdentitySha256, measured.RecipeIdentitySha256, Clock, null);
        var uncertainty = new AstrometricUncertaintyOptions(SystematicPixelSigma: .08);
        var options = MeasuredAstrometryFixture.Options with { Uncertainty = requireDenseFit ? uncertainty with { MinimumFittingStars = 200 } : uncertainty };
        var request = new ProcessingExecutionRequest(BuiltInProcessingRecipes.MeasuredAstrometry, MeasuredAstrometryFixture.Json(options),
            ProcessingInputSelector.Raw(raw.Variant), [raw, measured], "astrometry", AuxiliaryInputs:
            [MeasuredAstrometryJson.ContextInput(context), MeasuredStellarAssociationFixtures.SceneAuxiliary(sky),
                new(BuiltInProcessingRecipes.MeasuredStellarAssociationsInputName, ProcessingAuxiliaryInputKind.Artifact,
                    ProcessingInputSelector.RecipeResult(measured.Role, measured.Variant, measured.RecipeIdentitySha256), ArtifactId: measured.ArtifactId)]);
        var outcome = await executor.ExecuteAsync(request, token).ConfigureAwait(false);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, $"{outcome.ReasonCode} {outcome.Field}, raw {capture.RawSha256}");
        var solution = MeasuredAstrometryJson.Parse(Assert.ContainsSingle(outcome.Products).Payload);
        var calibration = new AstrometricCalibration(Projection, Rig.Optics.CalibrationVersion, capture.MeasuredLayoutSha256);
        return (solution, solution.Assessment.HasMeasuredMapping ? MeasuredAstrometryJson.ReconstructMapping(solution, calibration, associations) : null);
    }

    private static OrbitalSnapshot Snapshot(Forecast forecast)
    {
        var software = new OrbitalSoftwareIdentity("controlled-elements", "1", MeasuredAstrometryFixture.Hash(Dataset));
        var model = new OrbitalElementModel("EARTH", "TEME", "UTC", "SGP4", OrbitalContract.GpDerivativeConvention,
            OrbitalContract.CelesTrakGpProfile, software, software);
        var epoch = Start.AddHours(forecast.Coverage == Coverage.Stale ? -72 : -3);
        var records = forecast.Paths.Select((path, i) => OrbitalContract.CreateRecord(new(string.Empty, new("norad", path.Norad), Dataset,
            null, null, null, null, null, epoch, null, null, model, new(15, .001, 50, 10, 20, 30 + i, 0, 0, 0, 0, "U", null, null)))).ToArray();
        var payload = OrbitalContract.SerializeCanonical(records);
        var source = new OrbitalSnapshotSource(Dataset, "Synthetic", Dataset, new Uri("https://example.test/elements"), Start.AddHours(-2),
            null, null, null, ProcessingIdentity.ComputePayloadSha256(payload), payload.Length, software, software,
            new Uri("https://example.test/terms"), "Generated fixture");
        return OrbitalSnapshot.Create(records, [source], new("requested-objects", OrbitalPopulationCompleteness.CompleteForRequestedPopulation, []));
    }

    private static CausalSatellitePredictionEvidence ReadForecast(ReconstructionDescriptor capture, Forecast forecast, OrbitalTimeData time)
    {
        if (forecast.Coverage == Coverage.Missing)
        {
            var missing = CaptureSatelliteProducts.SerializeInput(new(CaptureSatelliteProducts.InputSchema, capture, Rig, Observer,
                null, null, null, null, null, "Bundled", null, "SnapshotUnavailable"));
            return CausalSatellitePredictionEvidence.Read(missing, null, null);
        }
        var snapshot = Snapshot(forecast);
        var window = new OrbitalUtcInterval(capture.Timing.ExposureStartedUtc, capture.Timing.ExposureEndedUtc);
        var timing = new OrbitalTimingFacts(window, OrbitalTimingBasis.Reported, capture.Timing.ReadoutCompletedUtc, OrbitalTimingBasis.Reported, "shutter", Clock);
        var availability = new CaptureOrbitalAvailabilityV1(CaptureOrbitalAssessmentMode.OriginalAvailability,
            capture.Timing.DurableIngressUtc, capture.Timing.DurableIngressUtc, Start.AddDays(-1));
        var geometry = new OrbitalGeometryFacts(OrbitalGeometryBasis.ConfiguredRig, RigHash, CaptureContractJson.ComputeCanonicalJsonSha256(Layout.Readout!),
            Layout.Readout!, CalibrationHash, null, null, OrbitalProjectionCoordinates.ReadoutView, Projection, Transform, HorizonPolicy.GeometricHorizon);
        var input = new CaptureOrbitalPredictionInput(capture, Observer, geometry, timing, OrbitalPredictionModel.Create(time),
            new(2, 1, 12, 2, 1, 6, 1000, .5, .1), availability, OrbitalSnapshotReadResult.Available(snapshot), new([new(Dataset, 0)]), snapshot.ObjectIdentities);
        var bytes = CaptureSatelliteProducts.SerializeInput(new(CaptureSatelliteProducts.InputSchema, capture, Rig, Observer,
            input.SerializePlan(), snapshot.SerializeManifest(), snapshot.SerializePayload(), time.ExportEarthOrientation(), time.ExportLeapSeconds(),
            "Bundled", availability.TimeDataAvailableUtc, null));
        var tracks = input.Plan.Selections.Where(s => s.SelectedRecord is not null).Select(selection =>
            CreateTrack(forecast.Paths.Single(p => p.Norad == selection.ObjectIdentity.CatalogNumber), forecast.Coverage == Coverage.Clipped,
                snapshot, input.Plan, selection)).ToArray();
        var failures = input.Plan.Selections.Where(s => s.SelectedRecord is null)
            .Select(s => new OrbitalObjectFailure(s.ObjectIdentity, OrbitalPredictionReason.SelectionWithheld, "Stale elements")).ToArray();
        var product = new CaptureOrbitalPredictionV1(CaptureOrbitalPredictionJson.SchemaVersion, input.IdentitySha256, input.Plan, "Unknown",
            failures.Length == 0 ? OrbitalExecutionStatus.Complete : OrbitalExecutionStatus.Unavailable,
            failures.Length == 0 ? OrbitalPredictionReason.None : OrbitalPredictionReason.SelectionWithheld, input.Plan.Objects.Count, 0, tracks, failures);
        return CausalSatellitePredictionEvidence.Read(bytes, CaptureOrbitalPredictionJson.Serialize(product, input), null);
    }

    private static OrbitalExposureTrackV1 CreateTrack(PathSpec path, bool clipped, OrbitalSnapshot snapshot,
        CaptureOrbitalPredictionPlanV1 plan, OrbitalRecordSelection selection)
    {
        var record = selection.SelectedRecord!;
        var facts = selection.Candidates.Single(c => c.RecordSha256 == record.RecordSha256);
        var lineage = new OrbitalProductLineage(snapshot.Manifest.ManifestSha256, snapshot.Manifest.NormalizedPayloadSha256,
            record.RecordSha256, record.ObjectIdentity, record.SourceDataset, plan.SelectionPolicy.IdentitySha256, record.EpochUtc,
            facts.StartEpochAgeHours, facts.EndEpochAgeHours, facts.Freshness, facts.SourceValidity, plan.PopulationCoverage);
        var projector = ProjectorFactory.Create(plan.Geometry.Projection);
        var window = plan.Timing.Exposure;
        PixelPoint?[] pixels = [new(path.X, path.Y), new((path.X + path.EndX) / 2, (path.Y + path.EndY) / 2), clipped ? null : new(path.EndX, path.EndY)];
        var samples = pixels.Select((p, i) => new OrbitalTrackSample(window.StartUtc.AddMilliseconds(500 * i),
            p is { } point ? projector.Unproject(point)!.Value : new(-10, 90), p, null, null, null, OrbitalIllumination.Unknown)).ToArray();
        return OrbitalPredictionJson.CreateTrack(new(OrbitalPredictionJson.TrackSchemaVersion, string.Empty, lineage, window, window, plan.Observer,
            plan.Geometry, plan.Timing, plan.Model, samples,
            [new(0, clipped ? 2 : 3, OrbitalClipReason.WindowBoundary, clipped ? OrbitalClipReason.Aperture : OrbitalClipReason.WindowBoundary)],
            new(new(null, "degrees", "orbit error unknown"), new(Clock.MaximumErrorSeconds, "seconds", "reported bound"),
                new(null, "pixels", "configured rig"), new(.05, "pixels", "sampling bound")), new(.5, .1, .5, .05),
            OrbitalExecutionStatus.Complete, OrbitalPredictionReason.None));
    }

    private sealed record Result(Case Specification, CausalSatelliteExtractionV1 Extraction, IReadOnlyList<OrbitalExposureTrackV1> PredictionTracks,
        string AstrometryReason, CausalSatelliteAssessmentV1 Assessment, bool Detected, string? MatchedNorad, bool HasPlausible, bool ClassifiedSatellite);

    [TestMethod]
    public async Task RawHeldOutCohortMeetsStratifiedScorecard()
    {
        var token = TestContext.CancellationToken;
        var cases = CreateCohort();
        var field = await CreateFieldAsync(token).ConfigureAwait(false);
        var measurements = new List<Measurement>();
        foreach (var row in cases)
            measurements.Add(await ExtractAsync(field, row.Sensor, token).ConfigureAwait(false));

        // Finish every extraction, including empty controls, before opening the first orbital product.
        var fingerprint = Fingerprint(cases, measurements.Select(m => m.Input.Extraction.OrderedSources
            .Select(s => s.Source.Locator.Artifact.ChecksumSha256).ToArray()));
        Assert.AreEqual(FrozenSha256, fingerprint);
        // A scoring run requires usable measured inputs for every declared qualified row.
        var fits = new List<(MeasuredAstrometrySolutionV1 Solution, AstrometricMapping? Mapping)>();
        foreach (var (row, measurement) in cases.Zip(measurements))
        {
            var weak = row.Forecast.Coverage == Coverage.WeakGeometry;
            var fit = await FitAsync(field, measurement.Target, weak, token).ConfigureAwait(false);
            Assert.AreEqual(!weak, fit.Solution.Uncertainty?.IsAvailable == true, row.Id);
            fits.Add(fit);
        }
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Nominal");
        var eop = await File.ReadAllBytesAsync(Path.Combine(root, "predicted-2026.finals2000A"), token).ConfigureAwait(false);
        var leapSeconds = await File.ReadAllBytesAsync(Path.Combine(root, "leap-seconds.list"), token).ConfigureAwait(false);
        var time = OrbitalTimeData.FromFinals2000A(eop, leapSeconds);
        var results = new List<Result>();
        foreach (var (row, measurement, fit) in cases.Zip(measurements, fits))
        {
            var prediction = ReadForecast(measurement.Target.Descriptor, row.Forecast, time);
            var (solution, mapping) = fit;
            var assessment = CausalSatelliteAssociation.Assess(measurement.Input, prediction, solution, mapping, token);
            Assert.AreEqual(prediction.Pin, assessment.Prediction, row.Id);
            Assert.AreEqual(solution.SolutionIdentitySha256, assessment.Astrometry?.SolutionSha256, row.Id);
            results.Add(Score(row, measurement.Input, prediction.Product?.Tracks ?? [], solution.UncertaintyReasonCode, assessment));
            if (row.Id == "02-iss-nominal")
            {
                // Blind counterfactual outside the cohort: only the catalog record changes. The key still says ISS.
                var swapped = new Forecast(Coverage.Complete, row.Forecast.Paths[0] with { Norad = "5" });
                var otherProduct = ReadForecast(measurement.Target.Descriptor, swapped, time);
                var other = CausalSatelliteAssociation.Assess(measurement.Input, otherProduct, solution, mapping, token);
                var regraded = Score(row, measurement.Input, otherProduct.Product!.Tracks, solution.UncertaintyReasonCode, other);
                Assert.AreEqual("5", regraded.MatchedNorad);
                Assert.AreEqual(0, Summarize("wrong catalog identity", [regraded]).Match.K);
                var meteorKey = row.Truth with { OpticalSatellite = null, Scenario = Scenario.Meteor };
                var negative = regraded with { Specification = row with { Truth = meteorKey } };
                var errors = Summarize("misclassified confuser", [negative]);
                Assert.AreEqual((1, 1, 1, 1), (errors.FalseMatch.K, errors.FalseMatch.N, errors.Meteor.K, errors.Meteor.N));
            }
        }

        var strata = new List<Stratum> { Summarize("All", results) };
        foreach (var scenario in Enum.GetValues<Scenario>())
            strata.Add(Summarize($"Scenario/{scenario}", results.Where(r => r.Specification.Truth.Scenario == scenario)));
        foreach (var brightness in Enum.GetValues<Brightness>())
            strata.Add(Summarize($"Brightness/{brightness}", results.Where(r => r.Specification.Truth.Brightness == brightness)));
        foreach (var coverage in Enum.GetValues<Coverage>())
            strata.Add(Summarize($"Coverage/{coverage}", results.Where(r => r.Specification.Forecast.Coverage == coverage)));

        var combinations = results.GroupBy(r => (r.Specification.Truth.Scenario, r.Specification.Truth.Brightness, r.Specification.Forecast.Coverage));
        foreach (var group in combinations)
            strata.Add(Summarize($"Joint/{group.Key.Scenario}/{group.Key.Brightness}/{group.Key.Coverage}", group));

        var bytes = OrbitalContract.SerializeCanonical(new { CohortId, Fingerprint = fingerprint, Cases = results, Strata = strata });
        var path = Path.Combine(TestContext.TestRunDirectory!, CohortId + "-scorecard.json");
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
        TestContext.AddResultFile(path);
        var table = string.Join('\n', strata.Select(s => s.Markdown()));
        TestContext.WriteLine(table);
        Assert.AreEqual(ExpectedTable, table);
        foreach (var result in results)
            AssertCase(result);

        // Fixed input captures deliberately recur under changed eligibility and relative track positions.
        var byId = results.ToDictionary(r => r.Specification.Id);
        void SameExtraction(string first, string second) =>
            CollectionAssert.AreEqual(TransientCandidateExtractionJson.Serialize(byId[first].Extraction.Extraction),
                TransientCandidateExtractionJson.Serialize(byId[second].Extraction.Extraction), second);
        SameExtraction("05-starlink-resolved", "06-starlink-ambiguous");
        SameExtraction("02-iss-nominal", "17-stale");
        SameExtraction("02-iss-nominal", "18-missing");
        SameExtraction("01-iss-bright", "19-clipped");
        SameExtraction("03-iss-faint", "20-weak-fit");

        // Removing the optical signal leaves the same priors and forecast paths in each matched pair.
        foreach (var (illuminated, empty) in new[] { ("02-iss-nominal", "13-quiet-sky"), ("06-starlink-ambiguous", "16-predicted-invisible") })
        {
            var on = byId[illuminated];
            var off = byId[empty];
            CollectionAssert.AreEqual(on.Extraction.Extraction.OrderedSources.Take(2).ToArray(), off.Extraction.Extraction.OrderedSources.Take(2).ToArray());
            CollectionAssert.AreEqual(on.PredictionTracks.Select(t => t.ProductSha256).ToArray(), off.PredictionTracks.Select(t => t.ProductSha256).ToArray());
            Assert.AreNotEqual(on.Extraction.Capture.RawSha256, off.Extraction.Capture.RawSha256);
        }
    }

    private static Result Score(Case row, CausalSatelliteExtractionV1 input, IReadOnlyList<OrbitalExposureTrackV1> tracks,
        string astrometryReason, CausalSatelliteAssessmentV1 assessment)
    {
        var sensor = row.Sensor;
        var onStreak = input.Extraction.Candidates.Where(c => sensor.Pattern is Pattern.Line or Pattern.Pulse &&
            c.Geometry is { Polyline.Count: >= 2 } geometry && OnInjectedEndpoints(sensor, geometry.Polyline)).Select(c => c.CandidateId).ToHashSet();
        var identified = assessment.Candidates.FirstOrDefault(c => onStreak.Contains(c.CandidateId) &&
            c.Disposition == Disposition.LikelySatellite && c.Alternatives is [{ Plausible: true }, ..]);
        var matched = identified is null ? null : assessment.Tracks.Single(t => t.TrackSha256 == identified.Alternatives[0].TrackSha256).ObjectIdentity;
        return new(row, input, tracks, astrometryReason, assessment, onStreak.Count != 0, matched?.CatalogNumber,
            assessment.Candidates.Any(c => c.Alternatives.Any(a => a.Plausible)), assessment.Candidates.Any(c => c.Disposition == Disposition.LikelySatellite));
    }

    private static bool OnInjectedEndpoints(Sensor sensor, IReadOnlyList<TransientPointV1> path)
    {
        // This rig's detector-to-sensor transform is the identity; integer source pixels have half-integer centers.
        var start = new TransientPointV1(sensor.X + .5, sensor.Y + .5);
        var end = new TransientPointV1(start.X + (sensor.Samples - 1) * sensor.StepX, start.Y + (sensor.Samples - 1) * sensor.StepY);
        return Near(start, path[0]) && Near(end, path[^1]) || Near(start, path[^1]) && Near(end, path[0]);
        static bool Near(TransientPointV1 a, TransientPointV1 b) => double.Hypot(a.X - b.X, a.Y - b.Y) <= 2;
    }

    private static void AssertCase(Result result)
    {
        var (row, input, tracks, _, assessment, detected, matched, _, _) = result;
        var truth = row.Truth;
        var band = row.Sensor.Pattern is Pattern.Line or Pattern.Pulse ? row.Sensor.Signal switch
        {
            >= 3000 => Brightness.Bright,
            >= 200 => Brightness.Nominal,
            _ => Brightness.FaintBoundary
        } : Brightness.NoStreak;
        Assert.AreEqual(band, truth.Brightness, row.Id);
        Assert.AreEqual(input.Capture, assessment.Capture, row.Id);
        Assert.AreEqual(input.Extraction.ExtractionIdentitySha256, assessment.ExtractionIdentitySha256, row.Id);
        Assert.AreEqual((1d, 1d, 0d, 0d), (input.Detector.SourceToDetectorTransform.ScaleX, input.Detector.SourceToDetectorTransform.ScaleY,
            input.Detector.SourceToDetectorTransform.OffsetX, input.Detector.SourceToDetectorTransform.OffsetY), row.Id);
        var expectedPaths = row.Forecast.Coverage == Coverage.Stale ? [] : row.Forecast.Paths.Select(p => new OrbitalObjectIdentity("norad", p.Norad)).ToArray();
        CollectionAssert.AreEquivalent(expectedPaths, tracks.Select(t => t.Lineage.ObjectIdentity).ToArray(), row.Id);
        Assert.AreEqual(tracks.Count, assessment.TrackCount, row.Id);
        Assert.AreEqual(truth.Expected.HasValue, detected, row.Id);
        Assert.AreEqual(truth.Expected.HasValue ? 1 : 0, input.Extraction.Candidates.Count, row.Id);
        Assert.AreEqual(input.Extraction.Candidates.Count, assessment.CandidateCount, row.Id);
        Assert.HasCount(assessment.CandidateCount, assessment.Candidates, row.Id);
        Assert.AreEqual(truth.Expected == Disposition.LikelySatellite ? truth.OpticalSatellite : null, matched, row.Id);
        if (truth.Expected is null)
        {
            Assert.AreEqual(truth.Reason, assessment.Reason, row.Id);
            return;
        }

        var candidate = Assert.ContainsSingle(assessment.Candidates, row.Id);
        var measured = Assert.ContainsSingle(input.Extraction.Candidates, row.Id);
        Assert.AreEqual((measured.CandidateId, measured.EventId, input.ObservationIds[0]), (candidate.CandidateId, candidate.EventId, candidate.ObservationId), row.Id);
        Assert.AreEqual((truth.Expected.Value, truth.Reason, truth.Plausible), (candidate.Disposition, candidate.Reason, candidate.PlausibleTrackCount), row.Id);
        Assert.AreEqual(truth.Plausible, candidate.Alternatives.Count(a => a.Plausible), row.Id);
        foreach (var alternative in candidate.Alternatives)
        {
            var source = tracks.Single(t => t.ProductSha256 == alternative.TrackSha256);
            var retained = assessment.Tracks.Single(t => t.TrackSha256 == alternative.TrackSha256);
            Assert.AreEqual((source.Lineage.ObjectIdentity, source.Lineage.RecordSha256), (retained.ObjectIdentity, retained.RecordSha256), row.Id);
        }
        if (row.Truth.Scenario == Scenario.Aircraft)
        {
            var profile = measured.Features!.BrightnessProfile.Select(p => p.Value).ToArray();
            Assert.IsGreaterThan(2 * profile.Min(), profile.Max(), "The image must support the modulated streak.");
        }
        if (row.Id == "11-wrong-shutter-meteor")
        {
            var samples = Assert.ContainsSingle(tracks).Samples;
            Assert.AreEqual((input.Capture.Exposure.StartUtc, input.Capture.Exposure.EndUtc), (samples[0].Utc, samples[^1].Utc));
            var a = samples[0].Pixel!.Value;
            var b = samples[^1].Pixel!.Value;
            Assert.IsFalse(OnInjectedEndpoints(row.Sensor, [new(a.X, a.Y), new(b.X, b.Y)]));
            Assert.IsTrue(OnInjectedEndpoints(row.Sensor, [new(2 * a.X - b.X, 2 * a.Y - b.Y), new(a.X, a.Y)]),
                "The forecast traverses the measured segment one shutter earlier.");
        }
    }

    private sealed record Rate(int K, int N, double? Lo, double? Hi)
    {
        public static Rate From(IEnumerable<Result> population, Func<Result, bool> hit)
        {
            var rows = population.ToArray();
            int n = rows.Length, k = rows.Count(hit);
            if (n == 0) return new(0, 0, null, null);
            const double z = 1.959963984540054;
            double p = (double)k / n, z2 = z * z;
            var center = p + z2 / (2 * n);
            var radius = z * Math.Sqrt(p * (1 - p) / n + z2 / (4d * n * n));
            var denominator = 1 + z2 / n;
            return new(k, n, k == 0 ? 0 : (center - radius) / denominator, k == n ? 1 : (center + radius) / denominator);
        }

        public string Cell() => N == 0 ? "0/0 —" : FormattableString.Invariant($"{K}/{N} [{Lo:F4}, {Hi:F4}]");
    }

    private sealed record Stratum(string Label, int Rows, Rate Detection, Rate Match, Rate FalseMatch, Rate Meteor)
    {
        public string Markdown() => FormattableString.Invariant($"| {Label} | {Rows} | {Detection.Cell()} | {Match.Cell()} | {FalseMatch.Cell()} | {Meteor.Cell()} |");
    }

    private static Stratum Summarize(string label, IEnumerable<Result> population)
    {
        var rows = population.ToArray();
        return new(label, rows.Length,
            Rate.From(rows.Where(r => r.Specification.Sensor.Pattern is Pattern.Line or Pattern.Pulse), r => r.Detected),
            Rate.From(rows.Where(r => r.Specification.Truth.OpticalSatellite is not null), r => r.MatchedNorad == r.Specification.Truth.OpticalSatellite),
            Rate.From(rows.Where(r => r.Specification.Truth.OpticalSatellite is null), r => r.HasPlausible),
            Rate.From(rows.Where(r => r.Specification.Truth.Scenario == Scenario.Meteor), r => r.ClassifiedSatellite));
    }

    private const string ExpectedTable = """
        | All | 20 | 15/16 [0.7167, 0.9889] | 5/12 [0.1933, 0.6805] | 0/8 [0.0000, 0.3244] | 0/3 [0.0000, 0.5615] |
        | Scenario/ISS | 4 | 3/4 [0.3006, 0.9544] | 3/4 [0.3006, 0.9544] | 0/0 — | 0/0 — |
        | Scenario/Starlink | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
        | Scenario/Inactive | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
        | Scenario/Meteor | 3 | 3/3 [0.4385, 1.0000] | 0/0 — | 0/3 [0.0000, 0.5615] | 0/3 [0.0000, 0.5615] |
        | Scenario/Aircraft | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
        | Scenario/Control | 4 | 0/0 — | 0/0 — | 0/4 [0.0000, 0.4899] | 0/0 — |
        | Scenario/Degraded | 4 | 4/4 [0.5101, 1.0000] | 0/4 [0.0000, 0.4899] | 0/0 — | 0/0 — |
        | Brightness/Bright | 4 | 4/4 [0.5101, 1.0000] | 1/2 [0.0945, 0.9055] | 0/2 [0.0000, 0.6576] | 0/1 [0.0000, 0.7935] |
        | Brightness/Nominal | 8 | 8/8 [0.6756, 1.0000] | 3/6 [0.1876, 0.8124] | 0/2 [0.0000, 0.6576] | 0/2 [0.0000, 0.6576] |
        | Brightness/FaintBoundary | 4 | 3/4 [0.3006, 0.9544] | 1/4 [0.0456, 0.6994] | 0/0 — | 0/0 — |
        | Brightness/NoStreak | 4 | 0/0 — | 0/0 — | 0/4 [0.0000, 0.4899] | 0/0 — |
        | Coverage/Complete | 15 | 11/12 [0.6461, 0.9851] | 5/8 [0.3057, 0.8632] | 0/7 [0.0000, 0.3543] | 0/3 [0.0000, 0.5615] |
        | Coverage/Stale | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Coverage/Missing | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Coverage/Clipped | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Coverage/WeakGeometry | 2 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/1 [0.0000, 0.7935] | 0/0 — |
        | Joint/ISS/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
        | Joint/ISS/Nominal/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
        | Joint/ISS/FaintBoundary/Complete | 2 | 1/2 [0.0945, 0.9055] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
        | Joint/Starlink/Nominal/Complete | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
        | Joint/Inactive/Nominal/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
        | Joint/Inactive/FaintBoundary/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Joint/Meteor/Nominal/Complete | 2 | 2/2 [0.3424, 1.0000] | 0/0 — | 0/2 [0.0000, 0.6576] | 0/2 [0.0000, 0.6576] |
        | Joint/Meteor/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/1 [0.0000, 0.7935] |
        | Joint/Aircraft/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
        | Joint/Control/NoStreak/Complete | 3 | 0/0 — | 0/0 — | 0/3 [0.0000, 0.5615] | 0/0 — |
        | Joint/Control/NoStreak/WeakGeometry | 1 | 0/0 — | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
        | Joint/Degraded/Nominal/Stale | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Joint/Degraded/Nominal/Missing | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Joint/Degraded/Bright/Clipped | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        | Joint/Degraded/FaintBoundary/WeakGeometry | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
        """;
}
