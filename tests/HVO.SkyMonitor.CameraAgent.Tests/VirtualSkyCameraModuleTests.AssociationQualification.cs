using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Environmental;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class VirtualSkyCameraModuleTests
{
    private const string CloudControlId = "cloud";
    private const string ObstructionControlId = "obstructed";
    private const string AbsentControlId = "absent";
    private const int CloudGridSize = 12;
    private static readonly DateTimeOffset QualificationUtc = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan QualificationExposure = TimeSpan.FromSeconds(1);
    private static readonly (string Id, AltAzPoint Direction, double Magnitude)[] QualificationField =
    [
        ("clear-a", new(70, 90), 1.9),
        ("clear-b", new(60, 60), 2.0),
        ("clear-c", new(75, 210), 2.1),
        (CloudControlId, new(55, 330), 2.0),
        (ObstructionControlId, new(28, 0), 2.0),
        (AbsentControlId, new(62, 120), 2.0)
    ];

    [TestMethod]
    [DataRow(CameraPixelFormat.Mono16)]
    [DataRow(CameraPixelFormat.BayerRggb16)]
    public Task VirtualSkyDistinguishesQualifiedCloudAndHorizonFromAbsentPredictions(CameraPixelFormat format) =>
        QualifyMeasuredAssociationsAsync(format, 224, 224, TestContext, trace: null);

    internal static async Task QualifyMeasuredAssociationsAsync(
        CameraPixelFormat format, int width, int height, TestContext testContext, AssociationQualificationTrace? trace)
    {
        var token = testContext.CancellationToken;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-526-qualification");
        var clock = new CenteredClock { UtcNow = QualificationUtc };
        var secondUtc = QualificationUtc.AddSeconds(5);
        var durable = new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal);
        var profile = CreateAssociationQualificationProfile(root, format, width, height, durable);
        var site = profile.DeploymentLocation!;
        var observer = new ObserverLocation(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters);
        var projector = ProjectorFactory.Create(RigProjectionContextFactory.CreateNative(profile.Rig));
        var midpoint = secondUtc.AddTicks(QualificationExposure.Ticks / 2);
        var catalog = QualificationField.Select(specification =>
        {
            var j2000 = EquatorialPrecession.PrecessToJ2000(CoordinateTransforms.HorizontalToEquatorial(
                specification.Direction, midpoint, observer.LatitudeDegrees, observer.LongitudeDegrees), midpoint);
            return new CelestialCatalogObject(specification.Id, specification.Id, j2000.RightAscensionHours,
                j2000.DeclinationDegrees, specification.Magnitude, 0.65);
        }).ToArray();
        var predictionCatalog = new TestMetadataCatalog(catalog);
        var clearCatalog = new InMemoryCelestialCatalog(catalog.Where(static star => star.Id != AbsentControlId).ToArray());
        var obscuredCatalog = new InMemoryCelestialCatalog(catalog.Where(static star =>
            star.Id is not (AbsentControlId or ObstructionControlId)).ToArray());
        var scenario = new VirtualCloudScenarioDefinition
        {
            ScenarioId = "association-qualification",
            EpochUtc = QualificationUtc,
            Seed = 526,
            SpatialFrequency = 2,
            Octaves = 2,
            EdgeSoftness = .04,
            HorizonFadeDegrees = 0,
            TemporalSampleCount = 1,
            Keyframes =
            [
                new(), new() { OffsetSeconds = 2 },
                new() { OffsetSeconds = 5, Coverage = .5, MaximumOpacity = .999, ScatterFraction = 1 }
            ]
        };
        var field = new VirtualCloudField(scenario);
        foreach (var (id, direction, _) in QualificationField)
        {
            var transmission = field.Integrate(direction, secondUtc, QualificationExposure).Transmission;
            if (id == CloudControlId)
                Assert.IsLessThan(.01, transmission, id);
            else
                Assert.AreEqual(1d, transmission, id);
        }

        try
        {
            using var provider = CreateProvider();
            var initializedLocation = await InitializeLocationAsync(provider).ConfigureAwait(false);
            var horizon = new HorizonObstructionProfile(HorizonObstructionProfile.CurrentSchemaVersion, "association-horizon", 1, "virtual",
                HorizonObstructionProfile.ComputeSiteIdentitySha256(observer.LatitudeDegrees, observer.LongitudeDegrees,
                    observer.ElevationMeters, initializedLocation.ToProvenance()),
                HorizonObstructionProfile.ComputeGeometryIdentitySha256(profile.Rig), HorizonObstructionSource.Synthetic, 90,
                [new(0, 35), new(90, 35), new(180, 35), new(270, 35)]);
            // The clear and cloudy captures must use identical rig and pipeline identities. The configured reference
            // is known before capture from VirtualSky's fixed source ID and request-stamped frame, verified on admission.
            var clearReferenceId = ClearReferenceId(profile, format);
            var cloudOptions = JsonSerializer.SerializeToElement(new
            {
                ClearReferenceManifestPath = SiloArtifactStorage.RawReference(clearReferenceId, ".json"),
                GridColumns = CloudGridSize,
                GridRows = CloudGridSize,
                MinimumReferenceSignal = 75,
                MinimumSamplesPerTile = 6,
                TransmissionThresholdMillionths = 700_000,
                IncludeMask = true,
                ClassifyRetainedSolarRegime = true
            });
            profile = profile with
            {
                DeploymentLocation = initializedLocation,
                Rig = profile.Rig with { HorizonObstruction = horizon },
                Module = AssociationQualificationModule(scenario),
                Pipeline = profile.Pipeline with
                {
                    Steps =
                    [
                        .. profile.Pipeline.Steps.Where(static entry => entry.Id != "associated"),
                        new("CloudAssessment", "cloud", Options: cloudOptions, DependsOn: ["$raw"], Required: false, Publication: durable),
                        new("MeasuredStellarAssociations", "associated",
                            Options: JsonSerializer.SerializeToElement(new { UseQualifiedMaskEvidence = true }),
                            DependsOn: ["scene", "cloud"], Required: false, Publication: durable)
                    ]
                }
            };
            var active = await StoragePolicyRawIngressIntegrationTests.InitializeAsync(provider, profile).ConfigureAwait(false);
            var clear = await CaptureAsync(provider, active, clearCatalog, QualificationUtc).ConfigureAwait(false);
            Assert.AreEqual(clearReferenceId, clear.Receipt.Manifest.Descriptor.Artifact.ArtifactId);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            await RecordDryEvidenceAsync(provider, clear.Receipt.Manifest.Descriptor, token).ConfigureAwait(false);
            await ProcessCenteredRuntimeExposureAsync(provider, active, token).ConfigureAwait(false);
            var baseline = await ReadAssociationAsync(provider, clear.Key).ConfigureAwait(false);
            var clearEvidence = MeasuredStellarAssociationJson.Parse(baseline.Artifact.Payload).Associations!;
            CollectionAssert.AreEquivalent(QualificationField.Where(static item => item.Id != AbsentControlId)
                .Select(static item => item.Id).ToArray(), clearEvidence.Associations.Select(static item => item.CatalogId).ToArray(),
                JsonSerializer.Serialize(new { clearEvidence.Measurement, clearEvidence.UnmatchedPredictions, clearEvidence.UnassociatedDetections }));
            Assert.IsNull(clearEvidence.Method.Masks?.CloudAssessmentArtifactId);
            Assert.AreEqual(MeasuredStellarAssociationReasonCodes.NoMeasuredSource,
                Assert.ContainsSingle(clearEvidence.UnmatchedPredictions).ReasonCode);

            var liveStart = trace?.Snapshot();
            var live = await CaptureAsync(provider, active, obscuredCatalog, secondUtc).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            await RecordDryEvidenceAsync(provider, live.Receipt.Manifest.Descriptor, token).ConfigureAwait(false);
            trace?.RecordNodes(true);
            await ProcessCenteredRuntimeExposureAsync(provider, active, token).ConfigureAwait(false);
            trace?.RecordNodes(false);
            var produced = await ReadAssociationAsync(provider, live.Key).ConfigureAwait(false);

            var presentationStart = trace?.Snapshot();
            var stream = new CenteredViewStream(live.Key.Camera, live.Key.RunId, produced.Detail.Execution.GraphRevisionId);
            var published = await provider.GetRequiredService<ICenteredViewProducer>().PublishSingleAsync(stream,
                produced.Detail.Execution.ExecutionId, live.Receipt.Manifest.Descriptor.Capture.CaptureSequence,
                produced.Linear, new(), token).ConfigureAwait(false);
            Assert.IsNotNull(published);
            var view = await DrainCenteredReferenceAsync(provider, live.Key, token).ConfigureAwait(false);
            var rendering = await provider.GetRequiredService<ICenteredViewPresentationReader>()
                .ReadAsync(view.Base.BaseId, view.Revision.RevisionId, token).ConfigureAwait(false);
            var liveEnd = trace?.Snapshot();
            Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, rendering.Status, rendering.Reason);
            Assert.IsNotNull(rendering.Presentation);

            var captureId = live.Key.CaptureId;
            var evidence = MeasuredStellarAssociationJson.Parse(produced.Artifact.Payload).Associations!;
            Assert.IsNotNull(evidence.Method.Masks);
            var cloudOutput = Assert.ContainsSingle(produced.Detail.Nodes.Single(static node => node.NodeId == "cloud").Outputs);
            var cloudArtifact = await provider.GetRequiredService<CaptureProcessingPersistence>()
                .ReadCenteredViewParentAsync(captureId, cloudOutput.ArtifactId, token).ConfigureAwait(false);
            var assessment = CloudAssessmentJson.Parse(cloudArtifact.Payload).Assessment;
            Assert.IsNotNull(assessment);
            Assert.AreEqual(CloudAssessmentStatus.Quantified, assessment.Status, string.Join(", ", assessment.ReasonCodes));
            Assert.AreEqual(CloudAssessmentQuality.Good, assessment.Quality, string.Join(", ", assessment.ReasonCodes));
            Assert.IsNotNull(assessment.Mask);
            Assert.AreEqual(cloudOutput.ArtifactId, evidence.Method.Masks.CloudAssessmentArtifactId);
            Assert.AreEqual(assessment.AssessmentIdentitySha256, evidence.Method.Masks.CloudAssessmentIdentitySha256);
            Assert.IsNotNull(evidence.Method.Masks.HorizonEligibilityIdentitySha256);

            var expectedReasons = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CloudControlId] = MeasuredStellarAssociationReasonCodes.CloudMasked,
                [ObstructionControlId] = MeasuredStellarAssociationReasonCodes.HorizonObstructed,
                [AbsentControlId] = MeasuredStellarAssociationReasonCodes.NoMeasuredSource
            };
            var diagnostics = JsonSerializer.Serialize(new
            {
                evidence.Measurement,
                evidence.UnmatchedPredictions,
                evidence.UnassociatedDetections,
                Regions = assessment.Regions.Where(static region => region.TransmissionMillionths is not null)
            });
            Assert.HasCount(expectedReasons.Count, evidence.UnmatchedPredictions, diagnostics);
            foreach (var failure in evidence.UnmatchedPredictions)
                Assert.AreEqual(expectedReasons[failure.CatalogId], failure.ReasonCode, failure.CatalogId + " " + diagnostics);
            var expectedIds = QualificationField.Where(item => !expectedReasons.ContainsKey(item.Id)).Select(static item => item.Id).ToArray();
            CollectionAssert.AreEquivalent(expectedIds, evidence.Associations.Select(static match => match.CatalogId).ToArray());
            Assert.HasCount(expectedIds.Length, evidence.Associations.Select(static match => match.DetectionIndex).Distinct().ToArray());
            Assert.AreEqual(width, evidence.Source.WidthPixels);
            Assert.AreEqual(height, evidence.Source.HeightPixels);
            Assert.AreEqual(format, evidence.Source.PixelFormat);
            Assert.AreEqual(live.Receipt.Manifest.Descriptor.Artifact.ChecksumSha256, ProcessingIdentity.ComputePayloadSha256(live.Frame.PixelData));
            var scores = evidence.Associations.Select(match =>
            {
                var truth = projector.Project(QualificationField.Single(item => item.Id == match.CatalogId).Direction)!.Value;
                var error = double.Hypot(match.MeasuredX - truth.X, match.MeasuredY - truth.Y);
                Assert.IsTrue(match.LabelEligible, match.LabelRejectionReason);
                Assert.IsLessThan(.5, error, match.CatalogId);
                Assert.IsTrue(match.SignalToNoise > 10, match.CatalogId);
                var referenceSnr = ReferenceSnr(live.Frame, match.MeasuredX, match.MeasuredY);
                var snrError = Math.Abs(match.SignalToNoise!.Value - referenceSnr) / referenceSnr;
                Assert.IsLessThanOrEqualTo(format == CameraPixelFormat.Mono16 ? .20 : .25, snrError, match.CatalogId);
                return new { match.CatalogId, CentroidErrorPixels = error, MeasuredSnr = match.SignalToNoise.Value, ReferenceSnr = referenceSnr, RelativeSnrError = snrError };
            }).ToArray();
            Assert.IsTrue(view.Revision.Manifest.Layers.Single(static layer => layer.LayerKind == MeasuredAssociationPresentation.MeasuredLayerKind).EnabledByDefault);
            Assert.IsFalse(view.Revision.Manifest.Layers.Single(static layer => layer.LayerKind == MeasuredAssociationPresentation.ExpectedNotDetectedLayerKind).EnabledByDefault);

            // Release Silo's exclusive catalog ownership before reopening the same durable root.
            await provider.DisposeAsync().ConfigureAwait(false);
            using var reopened = CreateProvider();
            _ = await InitializeLocationAsync(reopened).ConfigureAwait(false);
            var archive = Assert.ContainsSingle(await reopened.GetRequiredService<SqliteCenteredViews>().ReadArchiveAsync(captureId, token).ConfigureAwait(false));
            var reopenedPresentation = await reopened.GetRequiredService<ICenteredViewPresentationReader>()
                .ReadAsync(archive.Base.BaseId, archive.LatestRevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, reopenedPresentation.Status, reopenedPresentation.Reason);
            CollectionAssert.AreEqual(rendering.Presentation.Svg.ToArray(), reopenedPresentation.Presentation!.Svg.ToArray());
            var replayStart = trace?.Snapshot();
            await VerifyMeasuredAssociationReplayAsync(reopened, captureId, produced.Detail.Execution,
                produced.OutputIdentity, produced.Artifact, view, rendering.Presentation, token).ConfigureAwait(false);
            var replayEnd = trace?.Snapshot();
            if (trace is not null)
            {
                var matcherComparison = await MeasureMaskCostAsync(trace, reopened, live.Receipt.Manifest.Descriptor,
                    active.Rig, observer, produced.Artifact, cloudArtifact, token).ConfigureAwait(false);
                testContext.WriteLine(JsonSerializer.Serialize(new
                {
                    format = format.ToString(),
                    width,
                    height,
                    rawSha256 = live.Receipt.Manifest.Descriptor.Artifact.ChecksumSha256,
                    clearRawSha256 = clear.Receipt.Manifest.Descriptor.Artifact.ChecksumSha256,
                    svgSha256 = rendering.Presentation.SvgChecksumSha256,
                    svgBytes = rendering.Presentation.Svg.Length,
                    associationSha256 = evidence.AssociationIdentitySha256,
                    associationBytes = produced.Artifact.Payload.Length,
                    candidates = evidence.Measurement.CandidateCount,
                    detections = evidence.Measurement.DetectionCount,
                    exclusions = evidence.Measurement.ExclusionCount,
                    predictions = expectedIds.Length + expectedReasons.Count,
                    trueMatches = scores.Length,
                    falseMatches = evidence.Associations.Count - scores.Length,
                    misses = expectedIds.Length - scores.Length,
                    recall = (double)scores.Length / expectedIds.Length,
                    precision = (double)scores.Length / evidence.Associations.Count,
                    scores,
                    reasons = expectedReasons,
                    detector = trace.Node(ExposureMeasurementProducts.StepAlias),
                    matcher = trace.Node("associated"),
                    matcherComparison,
                    presentation = liveEnd!.Value.Since(presentationStart!.Value),
                    captureToOverlay = liveEnd.Value.Since(liveStart!.Value),
                    replayToOverlay = replayEnd!.Value.Since(replayStart!.Value)
                }));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        ServiceProvider CreateProvider()
        {
            const string env = "CameraAgent:EnvironmentalAcquisition:";
            return ProcessingGraphOperationsTests.CreateProvider(root, new Dictionary<string, string?>
            {
                [env + "Enabled"] = "true",
                [env + "Sources:0:Id"] = "dry-fixture",
                [env + "Sources:0:Type"] = "VirtualEnvironment",
                [env + "Sources:0:Kind"] = "RainState",
                [env + "Sources:0:Triggers:0"] = "Periodic",
                [env + "Sources:0:Options:Seed"] = "526",
                [env + "Sources:0:Options:EpochUtc"] = QualificationUtc.ToString("O", CultureInfo.InvariantCulture),
                [env + "Sources:0:Options:BooleanValue"] = "false"
            }, clock, services =>
            {
                HVO.SkyMonitor.CameraAgent.Program.AddCameraModules(services);
                services.AddSingleton<IDeploymentLocationProtector, DataProtectionDeploymentLocationProtector>();
                services.AddSingleton<ICelestialCatalog>(predictionCatalog);
                if (trace is not null)
                    services.AddSingleton<ICaptureProcessingFaultInjector>(trace);
            });
        }

        async Task<DeploymentLocationSnapshot> InitializeLocationAsync(ServiceProvider provider)
        {
            await provider.GetRequiredService<RawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            return await provider.GetRequiredService<IDeploymentLocationStore>().InitializeAsync(new(
                site.LocationId, site.Source, null, site.EffectiveFromUtc, site.EffectiveUntilUtc,
                new(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters, site.TimeZoneId)), token).ConfigureAwait(false);
        }

        async Task<(RawCaptureReceipt Receipt, ExposureKey Key, CameraFrame Frame)> CaptureAsync(
            ServiceProvider provider, CameraModuleConfig active, ICelestialCatalog renderCatalog, DateTimeOffset utc)
        {
            clock.UtcNow = utc;
            var module = new VirtualSkyCameraModule(new ExposureTestTimeProvider(utc, autoAdvance: true),
                renderCatalog, new ProjectedSceneStore(), stagingStore: provider.GetRequiredService<IProjectedSceneStagingStore>());
            await using var camera = module.ConfigureAwait(false);
            await module.InitializeAsync(active, token).ConfigureAwait(false);
            var ingress = provider.GetRequiredService<RawCaptureIngress>();
            var reservation = await ingress.ReserveCenteredAsync(active,
                provider.GetRequiredService<CaptureProjectedSceneStager>().FrozenResources, null, token).ConfigureAwait(false);
            var setpoint = new CaptureSetpoint(QualificationExposure, 1, null, null);
            await ingress.DispatchCenteredAsync(reservation.Pending.Key, setpoint, null, "association-qualification", token).ConfigureAwait(false);
            var request = new CaptureRequest(utc, QualificationExposure, CaptureMode.Still, setpoint)
            {
                BoundGraphRevisionId = reservation.Revision.State.RevisionId,
                BoundGraph = reservation.Revision.Pipeline
            };
            var captured = await module.CaptureBoundAsync(reservation.Pending.Key, request, token).ConfigureAwait(false);
            Assert.IsNotNull(captured.Frame);
            clock.UtcNow = captured.AcquisitionTiming!.ReadoutCompletedUtc.AddMilliseconds(1);
            var submission = new CaptureLoopSubmission(request, captured, utc, request.TargetInterval, request.TargetInterval);
            var receipt = await ingress.AcceptCenteredAsync(active, submission, reservation, token).ConfigureAwait(false);
            return (receipt, new(reservation.Pending.Key.Camera, reservation.Pending.Key.RunId, receipt.Manifest.Descriptor.Capture.CaptureId),
                captured.Frame);
        }

        async Task<(ProcessingGraphExecutionDetail Detail, string OutputIdentity, ProcessingArtifact Artifact, LinearExposureLookup Linear)>
            ReadAssociationAsync(ServiceProvider provider, ExposureKey key)
        {
            var linear = await provider.GetRequiredService<IExposureProductReader>().ReadLinearAsync(key, token).ConfigureAwait(false);
            Assert.IsNotNull(linear?.Product);
            var detail = await provider.GetRequiredService<SqliteCaptureProcessingStore>()
                .ReadExecutionDetailAsync(linear.Product.Slot.ExecutionId, token).ConfigureAwait(false);
            Assert.IsNotNull(detail);
            var association = detail.Nodes.Single(static node => node.NodeId == "associated");
            Assert.AreEqual(nameof(DurableProcessingNodeStatus.Completed), association.Status, association.Reason);
            var output = Assert.ContainsSingle(association.Outputs);
            var artifact = await provider.GetRequiredService<CaptureProcessingPersistence>()
                .ReadCenteredViewParentAsync(key.CaptureId, output.ArtifactId, token).ConfigureAwait(false);
            return (detail, output.OutputIdentitySha256, artifact, linear);
        }
    }

    private static async Task<object> MeasureMaskCostAsync(AssociationQualificationTrace trace, ServiceProvider provider,
        ReconstructionDescriptor descriptor, CameraRigConfig rig, ObserverLocation observer,
        ProcessingArtifact association, ProcessingArtifact cloud, CancellationToken token)
    {
        var persistence = provider.GetRequiredService<CaptureProcessingPersistence>();
        var capture = descriptor.Capture.CaptureId;
        var (artifact, measurement) = await persistence.ReadCenteredViewMeasurementParentAsync(
            capture, association.SourceArtifactIds![1], token).ConfigureAwait(false);
        var prediction = await persistence.ReadCenteredViewParentAsync(capture, association.SourceArtifactIds[2], token).ConfigureAwait(false);
        var scene = ProjectedSceneJson.Parse(prediction.Payload).Scene!;
        var horizon = new HorizonObstructionSceneEligibility(new(rig.HorizonObstruction!, rig, observer, descriptor.Location), rig, scene);
        var raw = CameraAgentClearReferenceLoader.CreateArtifact(descriptor, ReadOnlyMemory<byte>.Empty) with
        {
            CaptureId = capture,
            DescriptorIdentitySha256 = CaptureContractJson.ComputeDescriptorSha256(descriptor)
        };
        var withMasks = Associate(true);
        var withoutMasks = Associate(false);
        CollectionAssert.AreEqual(association.Payload.ToArray(), withMasks.Payload.ToArray());
        var generic = MeasuredStellarAssociationJson.Parse(withoutMasks.Payload).Associations!;
        Assert.IsTrue(generic.UnmatchedPredictions.All(static item =>
            item.ReasonCode == MeasuredStellarAssociationReasonCodes.NoMeasuredSource));

        // Alternate the order over five pairs, after one warm call per path on the same retained inputs.
        var control = new AssociationQualificationTrace.Sample[5];
        var qualified = new AssociationQualificationTrace.Sample[control.Length];
        for (var i = 0; i < control.Length; i++)
        {
            if ((i & 1) == 0) control[i] = Sample(false);
            qualified[i] = Sample(true);
            if ((i & 1) != 0) control[i] = Sample(false);
        }
        return new { control, qualified };

        AssociationQualificationTrace.Sample Sample(bool masks)
        {
            var start = trace.Snapshot();
            var product = Associate(masks);
            var result = trace.Snapshot().Since(start);
            Assert.AreEqual(masks ? withMasks.ChecksumSha256 : withoutMasks.ChecksumSha256, product.ChecksumSha256);
            return result;
        }

        ProcessingProduct Associate(bool masks) => Assert.ContainsSingle(ExposureAssociationProducts.Associate(
            raw, artifact, measurement.Input, prediction, association.Variant, null, masks ? cloud : null,
            masks ? horizon : null, token).Products);
    }

    private static Guid ClearReferenceId(CameraModuleConfig profile, CameraPixelFormat format)
    {
        var setpoint = new CaptureSetpoint(QualificationExposure, 1, null, null);
        var request = new CaptureRequest(QualificationUtc, QualificationExposure, CaptureMode.Still, setpoint);
        var identityFrame = new CameraFrame(QualificationUtc, 1, 1, format, new byte[2],
            new(QualificationExposure, 1, double.NaN, "VirtualSky"));
        return RawCaptureDescriptorFactory.CreateStableIds(profile,
            new(request, new(identityFrame, setpoint, TimeSpan.Zero, CaptureMode.Still, false),
                QualificationUtc, QualificationExposure, QualificationExposure)).ArtifactId;
    }

    private static CameraModuleConfig CreateAssociationQualificationProfile(string root, CameraPixelFormat format,
        int width, int height, CaptureProcessingPublicationPolicy durable)
    {
        var profile = CenteredRuntimeProfile(root, QualificationUtc, format);
        var geometry = CreateConfig(format, width, height).Rig;
        var bayer = format == CameraPixelFormat.BayerRggb16;
        return profile with
        {
            Rig = geometry with
            {
                ControlPolicy = profile.Rig.ControlPolicy,
                Readout = new(new(0, 0, width, height), 1, 1, FrameBinningAlgorithm.IdentityV1, format,
                    12, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.RightAlignedV1,
                    FrameLevelCodeSpace.NativeSample, 64, 4095, width * 2,
                    CfaPattern: bayer ? ColorFilterArrayPattern.Rggb : ColorFilterArrayPattern.None,
                    CfaOriginX: bayer ? 0 : null, CfaOriginY: bayer ? 0 : null),
                Sensor = geometry.Sensor with
                {
                    PixelSizeMicrons = bayer ? 2.4 : 5.86,
                    SimulationResponse = new("association-qualification-v1", 12, 0, 500, 1, 100, 4000,
                        [new(0, 3), new(500, 3)], 64, "tenth-db", "virtual-linear",
                        ShotNoiseEnabled: false, DarkNoiseEnabled: false,
                        ColorResponse: bayer ? new(.85, 1, .78) : null)
                }
            },
            Pipeline = profile.Pipeline with
            {
                Steps = [.. profile.Pipeline.Steps,
                    new("MeasuredStellarAssociations", "associated", DependsOn: ["scene"], Required: false, Publication: durable)]
            }
        };
    }

    private static CameraModuleDescriptor AssociationQualificationModule(VirtualCloudScenarioDefinition scenario) =>
        new("VirtualSky", JsonSerializer.SerializeToElement(new
        {
            seed = 526,
            illuminationMode = "ControlledNight",
            cloudScenario = scenario,
            magnitudeZeroElectronsPerSecond = 45000,
            backgroundElectronsPerSecond = 45,
            vignettingStrength = 0,
            psfSigmaPixels = 1.15,
            psfRadiusPixels = 5
        }));

    private static async Task RecordDryEvidenceAsync(ServiceProvider provider, ReconstructionDescriptor descriptor, CancellationToken token)
    {
        var utc = descriptor.Timing.ExposureStartedUtc;
        var parameters = JsonSerializer.SerializeToElement(new { });
        var dry = new EnvironmentalObservationFactV1(EnvironmentalObservationFactV1.CurrentSchemaVersion,
            descriptor.Capture.CaptureId,
            new("virtual", "dry-fixture", "1", EnvironmentalObservationSourceKind.Simulated,
                new(new("dry-control", "1"), parameters, CaptureContractJson.ComputeCanonicalJsonSha256(parameters))),
            utc, null, null, utc, utc.AddMinutes(1), utc.AddMinutes(1),
            new(EnvironmentalObservationKind.RainState, EnvironmentalObservationUnit.Boolean, null, false,
                EnvironmentalObservationQuality.Good, null), []);
        await provider.GetRequiredService<IEnvironmentalObservationPublisher>().PublishAsync(dry, token).ConfigureAwait(false);
        var association = await provider.GetRequiredService<EnvironmentalAssociationService>()
            .AssociateAsync(descriptor.Capture.CaptureId, descriptor.Capture.CaptureSequence, utc,
                descriptor.Timing.ExposureEndedUtc, descriptor.Capture.RigId, [EnvironmentalObservationKind.RainState], token)
            .ConfigureAwait(false);
        Assert.AreEqual(LocalEnvironmentalAssociationStatus.Fresh, Assert.ContainsSingle(association).Status);
    }

    private static double ReferenceSnr(CameraFrame frame, double cx, double cy)
    {
        // The largest aperture/annulus uses 16 pixels. Leave at least two additional pixels for CFA interpolation.
        const int size = 40;
        var x0 = ((int)cx & ~1) - size / 2;
        var y0 = ((int)cy & ~1) - size / 2;
        var layout = frame.Layout!;
        var samples = new double[size * size];
        var valid = new bool[samples.Length];
        Array.Fill(valid, true);
        for (var y = 0; y < size; y++)
        {
            var row = frame.PixelData.Span.Slice((y0 + y) * layout.StrideBytes + x0 * 2, size * 2);
            for (var x = 0; x < size; x++)
                samples[y * size + x] = BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..]);
        }
        if (layout.PixelFormat == CameraPixelFormat.BayerRggb16)
        {
            var luminance = LinearBayerReconstruction.Reconstruct(samples, valid, size, size, BayerPattern.Rggb).ToLuminance();
            samples = luminance.Pixels.ToArray();
            valid = luminance.ValidMask.ToArray();
        }
        var options = MeasuredStellarAssociationRecipe.MeasurementOptions(layout.PixelFormat);
        return ComputeIndependentVirtualSkyPixelSnr(samples, valid, size, size, cx - x0, cy - y0,
            options.SegmentationSigma, options.MinimumPeakAboveBackground * options.SegmentationSigma / options.PeakSigma,
            Math.Max(2, (int)Math.Ceiling(2 * options.WindowSigmaPixels))).Snr;
    }
}

[TestClass]
[TestCategory("Manual")]
[TestProperty("Area", CameraAgentTestAreas.ModulesVirtualSky)]
[DoNotParallelize]
public sealed class MeasuredAssociationFullResolutionQualificationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(CameraPixelFormat.Mono16, 1936, 1216)]
    [DataRow(CameraPixelFormat.BayerRggb16, 3096, 2080)]
    public async Task QualifiesFinalPixelsOverlayReplayAndStageResources(CameraPixelFormat format, int width, int height)
    {
        using var trace = new AssociationQualificationTrace();
        await VirtualSkyCameraModuleTests.QualifyMeasuredAssociationsAsync(format, width, height, TestContext, trace).ConfigureAwait(false);
    }
}

internal sealed class AssociationQualificationTrace : ICaptureProcessingFaultInjector, IDisposable
{
    private readonly Process process = Process.GetCurrentProcess();
    private readonly Dictionary<string, Counters> starts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Sample> nodes = new(StringComparer.Ordinal);

    private bool recordNodes;

    internal void RecordNodes(bool enabled) => recordNodes = enabled;

    public void Inject(CaptureProcessingFaultPoint point, string nodeId)
    {
        if (!recordNodes || nodeId is not (ExposureMeasurementProducts.StepAlias or "associated"))
            return;
        if (point == CaptureProcessingFaultPoint.BeforeNodeExecution)
            starts.Add(nodeId, Snapshot());
        if (point == CaptureProcessingFaultPoint.AfterOutputsPublishedBeforeNodeCommit)
            nodes.Add(nodeId, Snapshot().Since(starts[nodeId]));
    }

    internal Sample Node(string id) => nodes[id];

    internal Counters Snapshot()
    {
        process.Refresh();
        return new(Stopwatch.GetTimestamp(), process.TotalProcessorTime, GC.GetTotalAllocatedBytes(precise: true), process.WorkingSet64);
    }

    public void Dispose() => process.Dispose();

    internal readonly record struct Counters(long Timestamp, TimeSpan Cpu, long AllocatedBytes, long WorkingSetBytes)
    {
        internal Sample Since(Counters start) => new(Stopwatch.GetElapsedTime(start.Timestamp, Timestamp).TotalMilliseconds,
            (Cpu - start.Cpu).TotalMilliseconds, AllocatedBytes - start.AllocatedBytes, start.WorkingSetBytes, WorkingSetBytes);
    }

    internal sealed record Sample(double WallMilliseconds, double CpuMilliseconds, long AllocatedBytes,
        long WorkingSetBeforeBytes, long WorkingSetAfterBytes);
}
