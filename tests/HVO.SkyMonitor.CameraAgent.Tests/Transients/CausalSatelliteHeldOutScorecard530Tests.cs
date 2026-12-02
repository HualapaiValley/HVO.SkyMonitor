using System.Text;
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
    private const string CohortId = "530-s8-heldout-v1";
    private const string Dataset = "fixture:orbital";
    private const string Agent = "linear-camera";
    private const int Size = 512;
    private static readonly DateTimeOffset Start = new(2026, 10, 23, 3, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(1);
    private static readonly ObserverLocation Observer = new(0, 0, 0);
    private static readonly AstrometricClockFacts Clock = new("capture-clock", AstrometricClockSynchronization.Synchronized, .002, null);
    private static readonly CameraRigConfig Rig = new(
        new(Agent, Size, Size, 2, SensorColorMode.Mono, CameraPixelFormat.Mono16),
        new("EquidistantFisheye", 0, 180, 0, LensKind.Fisheye, Size / 2, Size / 2, 232,
            FocalLengthXPixels: 144, CalibrationVersion: Agent),
        new(90, 0, 17), new(Exposure, Exposure, Exposure, 1, 1),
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
        var bright = new Sensor(530801, 216, 236, 1, 0, 37, 3200);
        var nominal = new Sensor(530802, 228, 248, 1, 0, 39, 1050);
        var faint = new Sensor(530803, 225, 244, 1, 0, 37, 112);
        var parallel = new Sensor(530804, 222, 258, 1, 0, 39, 1050);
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
            new("07-vanguard", new(530805, 237, 273, 1, 0, 37, 1080), new(Coverage.Complete, new PathSpec(vanguard, 237.5, 273.5, 273.5, 273.5)),
                new(Scenario.Inactive, Brightness.Nominal, vanguard, Disposition.LikelySatellite, Reason.Compared, 1)),
            new("08-vanguard-near-miss", new(530806, 228, 250, 1, 0, 37, 112), new(Coverage.Complete, new PathSpec(vanguard, 228.5, 252.15, 264.5, 252.15)),
                new(Scenario.Inactive, Brightness.FaintBoundary, vanguard, Disposition.Unidentified, Reason.NoPlausibleTrack)),
            new("09-collinear-meteor", new(530807, 239, 225, 1, 0, 14, 1100), new(Coverage.Complete, new PathSpec(vanguard, 230.5, 225.5, 262.5, 225.5)), meteor),
            new("10-crossing-meteor", new(530808, 244, 222, 0, 1, 37, 3300), new(Coverage.Complete, new PathSpec(iss, 225.5, 240.5, 263.5, 240.5)),
                meteor with { Brightness = Brightness.Bright }),
            new("11-wrong-shutter-meteor", new(530809, 212, 267, 1, 0, 37, 1400), new(Coverage.Complete, new PathSpec(iss, 248.5, 267.5, 284.5, 267.5)), meteor),
            new("12-aircraft-pulses", new(530810, 237, 286, 1, 0, 39, 3600, Pattern.Pulse), new(Coverage.Complete, new PathSpec(starlinkA, 237.5, 278.5, 275.5, 278.5)),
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
            midpoint, Observer, Projection, new CatalogQuery(7, 100), metadata, projectionVersion: Rig.Optics.CalibrationVersion), token);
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
            CohortId, Start, Exposure, Rig, Clock, Dataset, Cases = cases, OrderedRawSha256 = orderedRawHashes.ToArray()
        }));

    [TestMethod]
    public async Task FrozenManifestBindsRendererForecastsAndPrivateScoringKey()
    {
        var cases = CreateCohort();
        var field = await CreateFieldAsync(TestContext.CancellationToken);
        var rawHashes = cases.Select(row => Enumerable.Range(-2, 3)
            .Select(offset => Render(field, row.Sensor, offset).Capture.RawSha256).ToArray());
        TestContext.WriteLine(Fingerprint(cases, rawHashes));
    }
}
