using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.OpticalCalibration;
using HVO.SkyMonitor.CameraAgent.Tests.OpticalCalibration;
using HVO.SkyMonitor.Processing;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

/// <summary>A full operator alignment fit against synthetic archived centroids, with independent training and validation frames.</summary>
internal sealed class SatelliteCadenceFit : IDisposable
{
    internal static AstrometricCatalogData Catalog { get; } = CreateCatalog();
    private readonly VirtualOpticalCalibrationReviewServiceTests.Harness _rigStore;
    private readonly OpticalAlignmentWorkflow _workflow;
    private readonly Guid[] _captures;

    private SatelliteCadenceFit(VirtualOpticalCalibrationReviewServiceTests.Harness rigStore,
        OpticalAlignmentWorkflow workflow, Guid[] captures)
    {
        _rigStore = rigStore;
        _workflow = workflow;
        _captures = captures;
    }

    internal static async Task<SatelliteCadenceFit> CreateAsync(SatelliteCadenceContentionFixture.Gate? archiveGate,
        CancellationToken token)
    {
        var rigStore = await VirtualOpticalCalibrationReviewServiceTests.Harness.CreateAsync("VirtualSky").ConfigureAwait(false);
        try
        {
            var state = await rigStore.Named.GetAsync(token).ConfigureAwait(false);
            var rig = state.Revisions.Single(revision => revision.RevisionId == state.Selection.ActiveRevisionId).Rig;
            var rigIdentity = CameraRigProfileIdentity.ComputeSha256(rig);
            var nominal = RigProjectionContextFactory.CreateNative(rig);
            var truth = nominal with
            {
                FocalLengthXPixels = nominal.FocalLengthXPixels * 1.012,
                FocalLengthYPixels = nominal.FocalLengthYPixels * 1.012,
                PrincipalPointX = 259.5,
                PrincipalPointY = 253,
                RadialDistortionK1 = -.006,
                BoresightAltitudeDegrees = 72,
                BoresightAzimuthDegrees = 243,
                RollDegrees = 17
            };
            var inputs = new[] { 0d, 1.5, 3, 2.2 }.Select(hours => Evidence(hours, rig, truth, rigIdentity)).ToArray();
            var archive = new Mock<ICameraAgentRetainedAstrometryService>(MockBehavior.Strict);
            foreach (var input in inputs)
            {
                archive.Setup(service => service.GetOpticalAlignmentInputAsync(input.Assessment.CaptureId, It.IsAny<CancellationToken>()))
                    .Returns(async (Guid id, CancellationToken cancellationToken) =>
                    {
                        if (archiveGate is not null && id == inputs[0].Assessment.CaptureId)
                            await archiveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        return input;
                    });
            }
            return new(rigStore, new OpticalAlignmentWorkflow(rigStore.Named, archive.Object,
                new VirtualOpticalCalibrationReviewService(rigStore.Named)), inputs.Select(input => input.Assessment.CaptureId).ToArray());
        }
        catch
        {
            rigStore.Dispose();
            throw;
        }
    }

    internal Task<OpticalAlignmentProposal> RunAsync(CancellationToken token) =>
        _workflow.FitAsync(_captures[..3], [_captures[3]], fitRadialDistortion: true, token);

    public void Dispose()
    {
        _workflow.Dispose();
        _rigStore.Dispose();
    }

    private static AstrometricCatalogData CreateCatalog()
    {
#pragma warning disable CA5394 // Fixed seeds specify synthetic stars.
        var random = new Random(934817);
        var stars = Enumerable.Range(0, 560).Select(index => new CelestialCatalogObject($"SYN{index:D4}", $"Synthetic {index}",
            random.NextDouble() * 24, Math.Asin(2 * random.NextDouble() - 1) * 180 / Math.PI, 1.8 + 3.4 * random.NextDouble())).ToArray();
#pragma warning restore CA5394
        return new(new("cadence-synthetic-stars", "1", new Uri("https://example.invalid/cadence"),
            ProcessingIdentity.ComputePayloadSha256(JsonSerializer.SerializeToUtf8Bytes(stars)), "test-generated", "1"), stars, true, 7);
    }

    private static OpticalAlignmentCaptureEvidence Evidence(double hours, CameraRigConfig rig, ProjectionContext truth, string rigIdentity)
    {
        var utc = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero).AddHours(hours);
        var observer = new ObserverLocation(35.347, -113.878, 1200);
        var hash = CaptureContractJson.ComputeCanonicalJsonSha256(utc);
        var frame = new AstrometricFrameContext(new Guid(Convert.FromHexString(hash).AsSpan(0, 16)),
            new Guid(Convert.FromHexString(hash).AsSpan(16, 16)), hash, hash, new string('B', 64), observer,
            utc.AddSeconds(-10), utc.AddSeconds(10), "stellar-detector-v1", new string('D', 64));
        var projector = ProjectorFactory.Create(truth);
        var visible = Catalog.Stars.Select(star => (Star: star, Pixel: Project(star)))
            .Where(star => star.Pixel is { X: > 6 and < 506, Y: > 6 and < 506 })
            .Select(star => (star.Star, Pixel: star.Pixel!.Value)).ToArray();
        var detections = visible.Where(star => visible.All(other => other.Star.Id == star.Star.Id ||
                double.Hypot(other.Pixel.X - star.Pixel.X, other.Pixel.Y - star.Pixel.Y) > 13))
            .Select((star, index) => new AstrometricDetection(index, star.Pixel, 100_000 * Math.Pow(10, -.4 * star.Star.Magnitude))).ToArray();
        var sensor = rig.Sensor;
        var layout = new FrameReadoutDescriptor(sensor.WidthPixels, sensor.HeightPixels, 0, 0,
            sensor.WidthPixels, sensor.HeightPixels, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null);
        var input = new OpticalCalibrationFrame(frame, layout, CaptureContractJson.ComputeCanonicalJsonSha256(layout), detections);
        return new(new(frame.CaptureId, frame.SourceArtifactId, frame.SourcePayloadSha256),
            rigIdentity, input, Catalog, AstrometricClockFacts.NotSupplied,
            new(MinimumFocalScale: .97, MaximumFocalScale: 1.03), AstrometricAssessmentStatus.Accepted, .1);

        PixelPoint? Project(CelestialCatalogObject star)
        {
            var horizontal = CoordinateTransforms.EquatorialToHorizontal(EquatorialPrecession.PrecessJ2000(
                new(star.RightAscensionHours, star.DeclinationDegrees), utc), utc, observer.LatitudeDegrees, observer.LongitudeDegrees);
            return horizontal.AltitudeDegrees > 5 ? projector.Project(horizontal) : null;
        }
    }
}

/// <summary>Supplies a capture-bound measured-pose fixture. Candidate detection still reads the actual retained raw pixels.</summary>
internal sealed class SatelliteCadencePose(SqliteCaptureProcessingStore store, ObserverLocation observer)
    : ICameraAgentRetainedAstrometryService
{
    internal const int CentroidCount = 32;

    public async ValueTask<CameraAgentRetainedAstrometry> GetAsync(Guid captureId, CancellationToken cancellationToken)
    {
        var source = await store.ReadReplaySourceAsync(captureId, null, cancellationToken).ConfigureAwait(false);
        var descriptor = source.RawCapture.Manifest.Descriptor;
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        var geometry = RigProjectionContextFactory.Create(source.Configuration.Rig);
        var calibration = new AstrometricCalibration(geometry, "cadence-centroid-pose-v1", capture.MeasuredLayoutSha256);
        var frame = new AstrometricFrameContext(captureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
            CaptureContractJson.ComputeCanonicalJsonSha256(observer), observer, capture.Exposure.StartUtc, capture.Exposure.EndUtc,
            "cadence-synthetic-centroids-v1", calibration.IdentitySha256);
        var projector = ProjectorFactory.Create(geometry);
        var stars = new CelestialCatalogObject[CentroidCount];
        var centroids = new AstrometricDetection[CentroidCount];
        for (var i = 0; i < CentroidCount; i++)
        {
            var sky = new AltAzPoint(10 + (i * 37 % 72), i * 137.507764 % 360);
            var equatorial = CoordinateTransforms.HorizontalToEquatorial(sky, frame.MidpointUtc,
                observer.LatitudeDegrees, observer.LongitudeDegrees);
            var star = EquatorialPrecession.PrecessToJ2000(equatorial, frame.MidpointUtc);
            var name = FormattableString.Invariant($"synthetic-{i:D2}");
            stars[i] = new(name, name, star.RightAscensionHours, star.DeclinationDegrees, 2 + .1 * i);
            centroids[i] = new(i, projector.Project(sky)!.Value, 1000 - i * 15);
        }
        var package = new AstrometricCatalogProvenance("cadence-centroid-pose", "1", "fixture", "unspecified");
        var pin = calibration.IdentitySha256;
        var catalog = new AstrometricCatalogData(new(package.CatalogId, "1",
            new Uri("https://example.invalid/cadence"), CaptureContractJson.ComputeCanonicalJsonSha256(stars), "synthetic", "1"),
            stars, true, 7, provenance: package);
        var settings = new AstrometricSolverOptions(MaximumCatalogMagnitude: 7);
        var fit = AstrometricSolver.Solve(frame, calibration, catalog, centroids, settings, cancellationToken);
        Assert.IsTrue(fit.Assessment.HasMeasuredMapping, fit.Assessment.Reason);
        var uncertainty = AstrometricUncertaintyEstimator.Estimate(calibration, catalog, settings, fit, centroids,
            centroids.Select(centroid => new AstrometricPixelCovariance(centroid.Index, .04, 0, .04)).ToArray(),
            new("cadence-synthetic-clock-v1", AstrometricClockSynchronization.Synchronized, .001, null),
            descriptor.Layout.Readout, options: new(SystematicPixelSigma: .08), cancellationToken: cancellationToken);
        Assert.IsTrue(uncertainty.IsAvailable, uncertainty.ReasonCode);
        var quality = fit.Assessment.Quality!;
        var residuals = new MeasuredAstrometryResidualSummaryV1(fit.Associations.Count,
            fit.Associations.Where(association => !association.Verification).Select(association => association.DetectionIndex).Order().ToArray(),
            fit.Associations.Where(association => association.Verification).Select(association => association.DetectionIndex).Order().ToArray(),
            [], quality.FittingRmsPixels, quality.VerificationRmsPixels, fit.Associations.Max(association => association.ResidualPixels),
            null, "available", fit.Associations);
        var solution = new MeasuredAstrometrySolutionV1(MeasuredAstrometrySolutionV1.CurrentSchemaVersion,
            pin, capture.DescriptorSha256, capture.RawArtifactId, pin, pin, pin, capture.MeasuredLayoutSha256, package,
            fit.Assessment, residuals, uncertainty, uncertainty.ReasonCode);
        return new(captureId, "Available", "cadence-centroid-pose-fixture", Solution: solution)
        {
            Mapping = new AstrometricMapping(calibration, fit.Assessment)
        };
    }
}
