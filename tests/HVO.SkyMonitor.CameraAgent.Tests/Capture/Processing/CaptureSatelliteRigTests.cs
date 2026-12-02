using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class CaptureSatelliteRigTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void ObserverComesFromTheDeploymentEffectiveForTheCapture()
    {
        var fixture = new CaptureSatelliteFixture();
        var site = fixture.Configuration.DeploymentLocation!;
        var provenance = fixture.Descriptor.Location!;
        var start = fixture.Descriptor.Timing.ExposureStartedUtc;
        var expected = new ObserverLocation(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters);
        var later = DeploymentLocationSnapshot.Create(site.LocationId, site.Version + 1, site.Source, null,
            start.AddHours(1), null, -33.86, 151.20, 26, "UTC");
        var history = new Mock<IDeploymentLocationStore>(MockBehavior.Strict);

        Assert.AreEqual(expected, CaptureSatelliteTracksProcessingStep.ResolveObserver(provenance, start, site, history.Object));
        Assert.IsNull(CaptureSatelliteTracksProcessingStep.ResolveObserver(null, start, site, history.Object));
        history.VerifyNoOtherCalls();
        history.Setup(s => s.Resolve(provenance, start)).Returns(site);
        Assert.AreEqual(expected, CaptureSatelliteTracksProcessingStep.ResolveObserver(provenance, start, later, history.Object));
        history.Verify(s => s.Resolve(provenance, start), Times.Once);
        history.Setup(s => s.Resolve(provenance, start)).Throws<InvalidDataException>();
        Assert.IsNull(CaptureSatelliteTracksProcessingStep.ResolveObserver(provenance, start, later, history.Object));
    }

    [TestMethod]
    public void ChangedPointingCannotBorrowTheCapturedRigIdentity()
    {
        var fixture = new CaptureSatelliteFixture();
        var rig = fixture.Configuration.Rig;
        var repointed = rig with { Orientation = rig.Orientation with { BoresightAltitudeDegrees = 70 } };

        _ = CreatePlan(fixture, rig, fixture.Descriptor);
        Assert.ThrowsExactly<ArgumentException>(() => CreatePlan(fixture, repointed, fixture.Descriptor));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredRigProjectsTheCapturedRoiAndBinningOnce(bool horizontalFlip)
    {
        var fixture = new CaptureSatelliteFixture();
        var readout = new SensorReadoutProfile(new(80, 60, 480, 510), 2, 3, FrameBinningAlgorithm.DigitalAverageV1,
            CameraPixelFormat.Mono16, 16, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.IdentityV1,
            FrameLevelCodeSpace.StoredContainer, 0, 65535);
        var rig = fixture.Configuration.Rig with
        {
            Sensor = new("native-mono", 640, 640, 3.75, SensorColorMode.Mono, CameraPixelFormat.Mono16),
            Optics = new("Perspective", 0, 85, 0, LensKind.Rectilinear, PrincipalPointX: 303, PrincipalPointY: 307,
                FocalLengthXPixels: 350, FocalLengthYPixels: 360, HorizontalFlip: horizontalFlip),
            Orientation = new(60, 260, 17),
            Readout = readout
        };
        var delivered = SensorReadoutResolver.Resolve(rig.Sensor, readout);
        var pixels = new byte[delivered.Layout.ByteLength];
        var descriptor = fixture.Descriptor with
        {
            Profiles = fixture.Descriptor.Profiles with { Rig = fixture.Descriptor.Profiles.Rig with { Sha256 = CameraRigProfileIdentity.ComputeSha256(rig) } },
            Layout = delivered.Layout,
            Artifact = fixture.Descriptor.Artifact with { ChecksumSha256 = ProcessingIdentity.ComputePayloadSha256(pixels) }
        };
        var plan = CreatePlan(fixture, rig, descriptor);
        var evidence = fixture.Evidence with { Descriptor = descriptor, Rig = rig, Plan = plan.SerializePlan() };
        var raw = fixture.Raw with
        {
            Layout = delivered.Layout,
            Payload = pixels,
            DescriptorIdentitySha256 = plan.Plan.DescriptorSha256,
            Compatibility = fixture.Raw.Compatibility with { Rig = descriptor.Profiles.Rig.Sha256, Orientation = descriptor.Profiles.Rig.Sha256 }
        };
        var product = await CaptureSatelliteProducts.PredictAsync(evidence, raw, "satellites", TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNotNull(product);
        var result = CaptureOrbitalPredictionJson.Parse(product.Payload.Span, plan);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, result.Status);
        var track = Assert.ContainsSingle(result.Tracks);
        var location = fixture.Configuration.DeploymentLocation!;
        Assert.AreEqual(new ObserverLocation(location.LatitudeDegrees, location.LongitudeDegrees, location.ElevationMeters), track.Observer);
        Assert.AreEqual(descriptor.Location, plan.Plan.Descriptor.Location);
        Assert.AreEqual(OrbitalGeometryBasis.ConfiguredRig, track.Geometry.Basis);
        Assert.IsNull(track.Geometry.AssessmentIdentitySha256);
        Assert.IsNull(track.Uncertainty.Calibration.Value);
        StringAssert.Contains(track.Uncertainty.Calibration.Reason, "configured-rig", StringComparison.Ordinal);
        Assert.AreEqual(descriptor.Profiles.Rig.Sha256, track.Geometry.RigIdentitySha256);
        Assert.AreEqual(CaptureContractJson.ComputeCanonicalJsonSha256(rig.Optics), track.Geometry.CalibrationIdentitySha256);
        Assert.AreEqual(delivered.Geometry, track.Geometry.Readout);
        Assert.AreEqual(OrbitalProjectionCoordinates.ReadoutView, track.Geometry.ProjectionCoordinates);
        Assert.AreEqual(RigProjectionContextFactory.Create(rig), track.Geometry.Projection);
        Assert.AreEqual(ProjectedSceneImageTransformV1.Identity(240, 170), track.Geometry.ImageTransform);

        // Compare delivered pixels with the native optical mapping followed by the actual readout operation.
        var native = ProjectorFactory.Create(RigProjectionContextFactory.CreateNative(rig));
        Assert.IsGreaterThan(1, track.Samples.Count);
        foreach (var sample in track.Samples)
        {
            var atSensor = native.Project(sample.Horizontal);
            Assert.IsNotNull(atSensor);
            Assert.IsNotNull(sample.Pixel);
            Assert.AreEqual((atSensor.Value.X - readout.Roi.X) / readout.BinX, sample.Pixel.Value.X, 1e-10);
            Assert.AreEqual((atSensor.Value.Y - readout.Roi.Y) / readout.BinY, sample.Pixel.Value.Y, 1e-10);
        }

        var shifted = descriptor with { Layout = delivered.Layout with { Readout = delivered.Geometry with { RoiX = 82 } } };
        Assert.ThrowsExactly<ArgumentException>(() => CreatePlan(fixture, rig, shifted));
    }

    private static CaptureOrbitalPredictionInput CreatePlan(CaptureSatelliteFixture fixture, CameraRigConfig rig,
        ReconstructionDescriptor descriptor)
    {
        var timing = CaptureOrbitalPredictionInput.BindTiming(descriptor, null);
        var observer = CaptureSatelliteTracksProcessingStep.ResolveObserver(descriptor.Location, timing.Exposure.StartUtc,
            fixture.Configuration.DeploymentLocation, null);
        Assert.IsNotNull(observer);
        return CaptureSatelliteTracksProcessingStep.CreatePlan(descriptor, rig, observer.Value, timing, null, fixture.Time,
            new() { CatalogNumbers = ["25544"], Bounds = fixture.Input.Plan.Bounds }, fixture.Input.Plan.Availability,
            OrbitalSnapshotReadResult.Available(fixture.Snapshot), fixture.Input.Query!.Request.SelectionPolicy);
    }
}
