using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.LocalFiles;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatellitePopulationFixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class SatellitePopulationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void SeededPopulationHasPinnedCsvAndNormalizedFixtureIdentities()
    {
        var f = new SatellitePopulationFixture(64);
        var csv = GenerateCsv(f.Nominal.Snapshot, Population);
        Assert.AreEqual(FullCsvSha256, ProcessingIdentity.ComputePayloadSha256(csv));
        Assert.AreEqual("BCE9E9CCC8DC6569A4533E8E9B562F53571D06A79C175874A49442DFC20787DD", f.Active.Manifest.ManifestSha256);
    }

    [TestMethod]
    public async Task RetainedObjectsAndDenseTrainRespectTheProductionResultBudget()
    {
        var f = new SatellitePopulationFixture(64);
        Assert.AreEqual(64, f.Active.Manifest.ObjectCount);
        Assert.AreEqual("ISS (ZARYA)", f.Active.RecordsFor(Iss).Single().ObjectName);
        Assert.AreEqual("CELESTIS-02 & TAURUS R/B", f.Active.RecordsFor(Rocket).Single().ObjectName);
        Assert.AreEqual("VANGUARD 1", f.Historical.RecordsFor(Vanguard).Single().ObjectName);
        Assert.AreEqual(f.Active.Manifest.Sources.Single().RawSha256, ProcessingIdentity.ComputePayloadSha256(f.Csv));
        var geometry = f.Nominal.Track.Geometry;
        var timing = Timing(Epoch + 2 * Cadence);
        var full = await f.PredictAsync(geometry, timing, Train, Bounds, TestContext.CancellationToken).ConfigureAwait(false);
        var capped = await f.PredictAsync(geometry, timing, Train, Bounds with { MaximumTracks = TrainSize - 1 }, TestContext.CancellationToken)
            .ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, full.Status);
        Assert.AreEqual(TrainSize, full.Products.Count);
        Assert.AreEqual(OrbitalExecutionStatus.Partial, capped.Status);
        Assert.AreEqual(OrbitalPredictionReason.ResultBudget, capped.Reason);
        Assert.AreEqual(TrainSize - 1, capped.Products.Count);
        Assert.AreEqual(TrainSize, full.EvaluatedObjects);
    }

    [TestMethod]
    public async Task CapturePlanAccepts64TracksAndRejects65()
    {
        var fixture = new CaptureOrbitalPredictionFixture();
        var accepted = fixture.Input(bounds: fixture.Bounds with { MaximumTracks = 64 });
        var (_, output) = await fixture.Run(accepted, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(64, output.Input.Bounds.MaximumTracks);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, output.Status);
        Assert.ThrowsExactly<ArgumentException>(() => fixture.Input(bounds: fixture.Bounds with { MaximumTracks = 65 }));
    }

    [TestMethod]
    public async Task HighRateZenithPassCrossesAnActualSensorCrop()
    {
        var f = new SatellitePopulationFixture(64);
        var geometry = f.Nominal.Track.Geometry;
        var timing = Timing(Epoch + 2 * Cadence);
        var track = (await f.PredictAsync(geometry, timing, [Iss], Bounds, TestContext.CancellationToken).ConfigureAwait(false)).Products.Single();
        Assert.IsTrue(track.Samples.Max(s => s.Horizontal.AltitudeDegrees) > 89);
        Assert.IsTrue(track.Samples.Max(s => s.AngularSpeedDegreesPerSecond) > .8);
        var cut = (int)Math.Round((track.Samples[0].Pixel!.Value.X + track.Samples[^1].Pixel!.Value.X) / 2);
        var readout = geometry.Readout with { RoiX = cut, RoiWidth = geometry.Readout.NativeWidth - cut };
        var cropped = geometry with
        {
            ProjectionCoordinates = OrbitalProjectionCoordinates.NativeSensor,
            Readout = readout,
            ReadoutIdentitySha256 = CaptureContractJson.ComputeCanonicalJsonSha256(readout),
            ImageTransform = geometry.ImageTransform with { CropX = cut, CropWidth = readout.RoiWidth, OutputWidthPixels = readout.RoiWidth }
        };
        var clipped = (await f.PredictAsync(cropped, timing, [Iss], Bounds, TestContext.CancellationToken).ConfigureAwait(false)).Products.Single();
        Assert.IsTrue(IsClipped(clipped));
        Assert.IsTrue(clipped.Segments.Any(s => s.StartReason == OrbitalClipReason.Sensor || s.EndReason == OrbitalClipReason.Sensor));
        Assert.IsTrue(clipped.Samples.Any(s => s.Pixel is null) && clipped.Samples.Any(s => s.Pixel is not null));
    }

    [TestMethod]
    [DataRow("Stale", CausalSatelliteReason.StaleSnapshot)]
    [DataRow("Missing", CausalSatelliteReason.MissingSnapshot)]
    [DataRow("PoorClock", CausalSatelliteReason.ClockUnqualified)]
    [DataRow("PoorGeometry", CausalSatelliteReason.UnqualifiedAstrometry)]
    public async Task DegradedInputsPublishAnExplicitIncompleteReceipt(string name, CausalSatelliteReason expected)
    {
        var mode = Enum.Parse<PopulationCase>(name);
        var index = SatellitePopulationScene.Warmup + Array.IndexOf(SatellitePopulationScene.Cycle, mode);
        var f = new SatellitePopulationFixture(64);
        var config = new CaptureSatelliteFixture().Configuration with
        {
            Observatory = new(Site.LatitudeDegrees, Site.LongitudeDegrees, Site.ElevationMeters, "UTC"),
            DeploymentLocation = null
        };
        var raw = RawWindow(f, index);
        var current = raw[^1].Descriptor;
        var h = new SatelliteCadenceHarness(TimeProvider.System, Guid.NewGuid(), true);
        var now = h.Now();
        var timing = new CaptureAcquisitionTiming(current.Timing.ExposureStartedUtc, current.Timing.ExposureEndedUtc, current.Timing.ReadoutCompletedUtc);
        h.Arrived(current.Capture.CaptureId, index + 1, timing, raw[^1].Pixels.Length, now);
        h.Admitted(current.Capture.CaptureId, current.Artifact.ChecksumSha256, now);
        h.DetectorStarted(current.Capture.CaptureId, now);
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("population-unit");
        try
        {
            var worker = new SatellitePopulationProcessing(f, config, h, new(PhysicalRoot.Open(root)), true, new(new InMemoryCelestialCatalog([])));
            var row = await worker.RunAsync(index, raw, TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreEqual(expected, row.AssessmentReason);
            Assert.IsTrue(row.Observations.Count > 0 && row.Observations.All(o => o.Disposition == CausalSatelliteDisposition.Unknown));
            Assert.IsNull(row.OverlaySha256);
            if (mode is PopulationCase.Stale or PopulationCase.Missing) Assert.AreEqual(0, row.Tracks);
            h.Arrived(Guid.NewGuid(), index + 2, timing, 1, h.Now(), sentinel: true);
            var scored = h.Build(h.Now(), h.Now(), TimeSpan.FromSeconds(1)).Frames[0];
            Assert.AreEqual(SatelliteCadenceHarness.CausalState.Incomplete, scored.State);
            Assert.AreEqual(SatelliteCadenceHarness.Deadline.Missed, scored.Deadline);
            Assert.IsNull(scored.AvailableToPublicationMilliseconds);
        }
        finally { Directory.Delete(root, true); }

    }

    [TestMethod]
    [DataRow(40)]
    [DataRow(48)]
    [DataRow(49)]
    public async Task CrowdedRawStreaksArePublishedThroughTheNewCandidateLimit(int count)
    {
        var f = new SatellitePopulationFixture(64);
        var window = RawWindow(f, 2, count);
        var result = await SatelliteCadenceDetector.RunAsync(new(new InMemoryCelestialCatalog([])),
            new CaptureSatelliteFixture().Configuration, window, Epoch + 3 * Cadence, TestContext.CancellationToken, ExtractionOptions)
            .ConfigureAwait(false);
        if (count == 49)
        {
            Assert.AreEqual(TransientCandidateExtractionReasonCodes.CandidateLimit, result.Outcome.Reason);
            Assert.AreEqual(SatelliteCadenceHarness.CausalState.Incomplete, result.Outcome.State);
            Assert.IsNull(result.Input);
        }
        else
        {
            Assert.AreEqual(SatelliteCadenceHarness.CausalState.Published, result.Outcome.State);
            Assert.AreEqual(count, result.Outcome.Candidates);
            Assert.HasCount(count, result.Input!.Extraction.Candidates);
        }
    }

    private static SatelliteCadenceStorage.Raw[] RawWindow(SatellitePopulationFixture f, int index, int count = 1)
    {
        return Enumerable.Range(index - 2, 3).Select(Raw).ToArray();

        SatelliteCadenceStorage.Raw Raw(int i)
        {
            var d = f.Nominal.Descriptor;
            var start = Epoch + i * Cadence;
            var end = start + Exposure;
            var pixels = new byte[d.Layout.StrideBytes * d.Layout.Height];
            if (i == index)
            {
                for (var j = 0; j < count; j++)
                {
                    var x0 = count > 1 ? 125 + (j % 7) * 55 : 275;
                    var y0 = count > 1 ? 160 + (j / 7) * 38 : 312;
                    for (var y = y0; y < y0 + 6; y++)
                        for (var x = x0; x < x0 + 32; x++)
                            pixels[y * d.Layout.StrideBytes + 2 * x + 1] = 90;
                }
            }
            return new(d with
            {
                Capture = d.Capture with { CaptureId = Guid.NewGuid(), CaptureSequence = i + 1 },
                Timing = new(start, start, end, end, end.AddMilliseconds(1)),
                Controls = d.Controls with { RequestedExposure = Exposure, EffectiveExposure = Exposure },
                Artifact = d.Artifact with { ArtifactId = Guid.NewGuid(), CreatedUtc = end, ChecksumSha256 = ProcessingIdentity.ComputePayloadSha256(pixels) }
            }, pixels);
        }
    }

    [TestMethod]
    public async Task ChecksumInventoryReproducesEveryFileAndExcludesItself()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("population-hash");
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(root, "enabled"));
            await File.WriteAllBytesAsync(Path.Combine(nested.FullName, "signal"), "abc"u8.ToArray(), TestContext.CancellationToken)
                .ConfigureAwait(false);
            var expected = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD  " + Path.Combine("enabled", "signal");
            for (var i = 0; i < 2; i++)
            {
                await SatellitePopulationPerformanceTests.WriteChecksumsAsync(root, TestContext.CancellationToken).ConfigureAwait(false);
                var lines = await File.ReadAllLinesAsync(Path.Combine(root, "SHA256SUMS"), TestContext.CancellationToken).ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { expected }, lines);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void TruthScoringDistinguishesCrossingsWrongCatalogIdsDuplicatesAndEmptyFields()
    {
        OpticalTruth[] truth = [new(OpticalSource.Meteor, null, new(20, 0), new(20, 40), 100),
            new(OpticalSource.Satellite, "25544", new(0, 20), new(40, 20), 100)];
        PopulationObservation[] measured = [
            new(Guid.NewGuid(), new(20, 40), new(20, 0), CausalSatelliteDisposition.LikelySatellite, "25544"),
            new(Guid.NewGuid(), new(40, 20), new(0, 20), CausalSatelliteDisposition.LikelySatellite, "25544"),
            new(Guid.NewGuid(), new(0, 20), new(40, 20), CausalSatelliteDisposition.LikelySatellite, "25544")];
        Assert.AreEqual(new PopulationScore(2, 2, 0, 1, 1, 0, 2, 1), SatellitePopulationScene.Score(truth, measured));
        Assert.AreEqual(new PopulationScore(2, 1, 1, 1, 0, 1, 1, 0),
            SatellitePopulationScene.Score(truth, [measured[1] with { CatalogNumber = "7" }]));
        Assert.AreEqual(new PopulationScore(0, 0, 0, 0, 0, 0, 3, 3), SatellitePopulationScene.Score([], measured));
        var samples = Enumerable.Range(1, 20).Select(i => (double?)i).ToArray();
        Assert.IsNull(SatellitePopulationPerformanceTests.Tails(samples[..19]).P95);
        Assert.AreEqual(19d, SatellitePopulationPerformanceTests.Tails(samples).P95);
        Assert.IsNull(SatellitePopulationPerformanceTests.Tails(samples).P99);
    }
}
