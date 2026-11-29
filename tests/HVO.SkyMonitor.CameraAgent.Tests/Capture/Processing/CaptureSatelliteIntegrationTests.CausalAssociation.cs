using System.Buffers.Binary;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class CaptureSatelliteIntegrationTests
{
    [TestMethod]
    public async Task CausalSatellite_RetainedReaderWithholdsOnMissingMismatchedAndQuarantinedProducts()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var fixture = new CaptureSatelliteFixture();
            using var provider = CreateProvider(root, fixture, new Clock(fixture.Descriptor.Timing.DurableIngressUtc));
            var config = Configuration(root, fixture);
            var receipt = await CaptureAsync(provider, config, fixture).ConfigureAwait(false);
            var lane = await ProcessAsync(provider, config).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, lane.Outcome, lane.Reason);
            var capture = CausalSatelliteCaptureV1.FromDescriptor(receipt.Manifest.Descriptor);
            var reader = provider.GetRequiredService<ICausalSatelliteInputReader>();
            var processing = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            var outputs = await processing.ReadNodeAsync(capture.CaptureId, "satellite", token).ConfigureAwait(false);
            Assert.IsNotNull(outputs);
            var prediction = outputs.Outputs.Single(static output => output.ProductSchemaVersion == CaptureOrbitalPredictionJson.SchemaVersion);
            var evidence = outputs.Outputs.Single(static output => output.ProductSchemaVersion == CaptureSatelliteProducts.InputSchema);

            var exactSnapshot = new Mock<IOrbitalSnapshotReader>(MockBehavior.Strict);
            var measured = new Mock<ICameraAgentRetainedAstrometryService>(MockBehavior.Strict);
            var measuredState = new CameraAgentRetainedAstrometry(capture.CaptureId, "Unavailable",
                CameraAgentRetainedAstrometryService.TemporaryEvidenceUnavailable);
            measured.Setup(service => service.GetAsync(capture.CaptureId, token)).ReturnsAsync(() => measuredState);
            var waitReader = new RetainedCausalSatelliteInputReader(processing, provider.GetRequiredService<SiloArtifactStorage>(),
                exactSnapshot.Object, measured.Object);
            var firstPoll = await waitReader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, firstPoll.Waiting);
            Assert.IsNotNull(firstPoll.Prediction?.Pin.PredictionSha256);
            Assert.IsNull(firstPoll.Prediction.Product);
            var waitingPin = firstPoll.Prediction.Pin;
            var repeated = await waitReader.ReadAsync(capture, token, waitingPin).ConfigureAwait(false);
            Assert.AreEqual(firstPoll.Waiting, repeated.Waiting);
            Assert.AreEqual(waitingPin, repeated.Prediction?.Pin);
            foreach (var reason in new[] { CameraAgentRetainedAstrometryService.InvalidEvidence, CameraAgentRetainedAstrometryService.AmbiguousEvidence })
            {
                measuredState = measuredState with { Reason = reason };
                var terminal = await waitReader.ReadAsync(capture, token, waitingPin).ConfigureAwait(false);
                Assert.IsNull(terminal.Waiting);
                Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, terminal.Prediction?.Reason);
                Assert.AreEqual(waitingPin, terminal.Prediction?.Pin);
            }
            exactSnapshot.VerifyNoOtherCalls();

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
                Pooling = false
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var mismatch = connection.CreateCommand();
            mismatch.CommandText = "UPDATE processing_outputs SET variant = 'mismatched-variant' WHERE output_identity_sha256 = $id";
            mismatch.Parameters.AddWithValue("$id", prediction.OutputIdentitySha256);
            Assert.AreEqual(1, await mismatch.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var damaged = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, damaged.Prediction!.Reason);

            using var hideResult = connection.CreateCommand();
            hideResult.CommandText = "UPDATE processing_outputs SET product_schema_version = 'unrecognized-prediction-schema-v1' WHERE output_identity_sha256 = $id";
            hideResult.Parameters.AddWithValue("$id", prediction.OutputIdentitySha256);
            Assert.AreEqual(1, await hideResult.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var waiting = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, waiting.Waiting);
            Assert.IsNotNull(waiting.Prediction?.Pin.SnapshotId);
            Assert.IsNull(waiting.Prediction.Pin.PredictionSha256);
            measuredState = measuredState with { Availability = "CadenceSkipped", Reason = MeasuredAstrometryCaptureProcessingStep.CadenceSkipped };
            var skipped = await waitReader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.IsNull(skipped.Waiting);
            Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, skipped.Prediction?.Reason);
            Assert.AreEqual(waiting.Prediction.Pin, skipped.Prediction?.Pin);

            using var quarantine = connection.CreateCommand();
            quarantine.CommandText = "UPDATE processing_outputs SET availability_state = 'Quarantined' WHERE output_identity_sha256 = $id";
            quarantine.Parameters.AddWithValue("$id", evidence.OutputIdentitySha256);
            Assert.AreEqual(1, await quarantine.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var quarantined = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, quarantined.Prediction!.Reason);
            Assert.IsNull(quarantined.Prediction.Product);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public Task CausalSatellite_RealCaptureProductsAndMeasuredFitPersistCompared() => VerifyComparedCaptureAsync(CreateRoot());

    internal static async Task VerifyComparedCaptureAsync(string root,
        Func<CausalSatelliteJournal, CausalSatelliteExtractionV1, CausalSatelliteInputs, Task<CausalSatelliteAssessmentV1>>? completeHosted = null)
    {
        var token = CancellationToken.None;
        try
        {
            var fixture = new CaptureSatelliteFixture();
            var start = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Descriptor.Timing.ExposureStartedUtc.ToUnixTimeMilliseconds());
            var exposure = TimeSpan.FromSeconds(1);
            var midpoint = start + exposure / 2;
            var observer = fixture.Input.Plan.Observer;
            var projection = RigProjectionContextFactory.Create(fixture.Configuration.Rig);
            var stars = CompactAstrometryField.CreateStars(projection, observer, midpoint, offsetScale: 2);
            var metadata = new CatalogMetadata("causal-field", "v1", new Uri("https://example.test/causal-field"),
                new string('C', 64), "test-generated", "v1");
            var catalog = new InMemoryCelestialCatalog(stars);
            var installed = new Mock<ICelestialCatalog>();
            var installedMetadata = installed.As<ICelestialCatalogMetadataSource>();
            installedMetadata.SetupGet(source => source.Metadata).Returns(metadata);
            installedMetadata.SetupGet(source => source.PreprocessingVersion).Returns("unspecified");
            installed.Setup(source => source.QueryCandidatesAsync(It.IsAny<CatalogCandidateQuery>(), It.IsAny<CancellationToken>()))
                .Returns((CatalogCandidateQuery query, CancellationToken cancel) => catalog.QueryCandidatesAsync(query, cancel));
            var pixels = MeasuredStellarAssociationFixtures.Field(projection.WidthPixels, projection.HeightPixels);
            var projector = ProjectorFactory.Create(projection with { RollDegrees = projection.RollDegrees + .035 });
            foreach (var star in stars)
            {
                var horizontal = CoordinateTransforms.EquatorialToHorizontal(
                    EquatorialPrecession.PrecessJ2000(new(star.RightAscensionHours, star.DeclinationDegrees), midpoint),
                    midpoint, observer.LatitudeDegrees, observer.LongitudeDegrees);
                var point = projector.Project(horizontal);
                Assert.IsNotNull(point);
                MeasuredStellarAssociationFixtures.AddGaussian(pixels, point.Value, 1.4, 1250, projection.WidthPixels);
            }
            MeasuredStellarAssociationFixtures.AddNoise(pixels, 1205, 4);
            var clean = EncodePixels(pixels);
            for (var x = 264; x < 304; x++)
                for (var y = 305; y < 308; y++)
                    pixels[y * projection.WidthPixels + x] += 1400;
            var raw = EncodePixels(pixels);

            var clock = new Clock(fixture.Descriptor.Timing.DurableIngressUtc);
            using var provider = CreateProvider(root, fixture, clock, configure: services => services.AddSingleton(installed.Object));
            var config = Configuration(root, fixture);
            var durable = new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal);
            config = config with
            {
                Pipeline = config.Pipeline with
                {
                    Steps = [.. config.Pipeline.Steps,
                new("ProjectedScene", "scene", DependsOn: ["$raw"], Publication: durable,
                    Options: JsonSerializer.SerializeToElement(new { independentPrediction = true, maximumMagnitude = 7 })),
                new("MeasuredStellarAssociations", "stars", DependsOn: ["scene"], Publication: durable),
                new("MeasuredAstrometry", "fit", DependsOn: ["scene", "stars"], Required: false, Publication: durable,
                    Options: JsonSerializer.SerializeToElement(new MeasuredAstrometryCaptureOptions
                    {
                        Catalog = new(metadata, stars, new(metadata.Name, metadata.Version, "fixture", "unspecified"), true, 7),
                        Clock = new("fixture", AstrometricClockSynchronization.Synchronized, .001, null),
                        Recipe = MeasuredAstrometryFixture.Options with { Uncertainty = new(SystematicPixelSigma: .08) }
                    }))
            ]
                }
            };
            var receipt = await CaptureAsync(provider, config, fixture, submission: At(start)).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            var lane = await ProcessAsync(provider, config).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, lane.Outcome, lane.Reason);

            var descriptor = receipt.Manifest.Descriptor;
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            var reader = provider.GetRequiredService<ICausalSatelliteInputReader>();
            var retained = await reader.ReadAsync(capture, token).ConfigureAwait(false);
            Assert.IsNotNull(retained.Solution);
            Assert.IsTrue(retained.Solution.Assessment.HasMeasuredMapping, retained.Solution.Assessment.Reason);
            Assert.IsTrue(retained.Solution.Uncertainty!.IsAvailable, retained.Solution.Uncertainty.ReasonCode);
            Assert.IsNotNull(retained.Prediction?.Product, retained.Prediction?.Reason.ToString());
            Assert.IsNotEmpty(retained.Prediction.Product.Tracks);
            Assert.AreEqual(capture.Exposure, retained.Prediction.Product.Input.Timing.Exposure);
            Assert.AreEqual(observer, retained.Solution.Assessment.Frame.Observer);
            var input = ExtractTrail(descriptor, fixture.Raw, raw, clean);
            var journal = provider.GetRequiredService<CausalSatelliteJournal>();
            var worker = provider.GetRequiredService<CausalSatelliteCoordinator>();
            var assessed = completeHosted is null
                ? await CompleteAsync(worker, journal, input).ConfigureAwait(false)
                : await completeHosted(journal, input, retained).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.Compared, assessed.Reason);
            Assert.AreEqual(retained.Prediction.Pin, assessed.Prediction);
            Assert.AreEqual(retained.Solution.SolutionIdentitySha256, assessed.Astrometry!.SolutionSha256);
            Assert.IsNotEmpty(Assert.ContainsSingle(assessed.Candidates).Alternatives);

            // The next capture has real retained predictions but the live graph records a cadence skip.
            var skippedReceipt = await CaptureAsync(provider, config, fixture, submission: At(start.AddSeconds(2))).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            var skippedLane = await ProcessAsync(provider, config).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, skippedLane.Outcome, skippedLane.Reason);
            var skippedDescriptor = skippedReceipt.Manifest.Descriptor;
            var skippedFit = await provider.GetRequiredService<ICameraAgentRetainedAstrometryService>()
                .GetAsync(skippedDescriptor.Capture.CaptureId, token).ConfigureAwait(false);
            Assert.AreEqual("CadenceSkipped", skippedFit.Availability);
            var neverReadSnapshot = new Mock<IOrbitalSnapshotReader>(MockBehavior.Strict);
            var skipReader = new RetainedCausalSatelliteInputReader(provider.GetRequiredService<SqliteCaptureProcessingStore>(),
                provider.GetRequiredService<SiloArtifactStorage>(), neverReadSnapshot.Object,
                provider.GetRequiredService<ICameraAgentRetainedAstrometryService>());
            using var skipWorker = new CausalSatelliteCoordinator(journal, skipReader,
                provider.GetRequiredService<IOptions<CameraAgentHostOptions>>(), clock, NullLogger<CausalSatelliteCoordinator>.Instance);
            var skipped = await CompleteAsync(skipWorker, journal, ExtractTrail(skippedDescriptor, fixture.Raw, raw, clean)).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, skipped.Reason);
            Assert.IsNotNull(skipped.Prediction.PredictionSha256);
            neverReadSnapshot.VerifyNoOtherCalls();

            CaptureLoopSubmission At(DateTimeOffset time)
            {
                var submission = Submission(fixture);
                var setpoint = submission.Result.NextSetpoint with { Exposure = exposure };
                var frame = submission.Result.Frame! with
                {
                    TimestampUtc = time,
                    PixelData = raw,
                    Metadata = submission.Result.Frame!.Metadata with { Exposure = exposure }
                };
                return submission with
                {
                    CaptureStartedUtc = time,
                    Request = submission.Request with { RequestedStartUtc = time, RequestedSetpoint = setpoint },
                    Result = submission.Result with
                    {
                        Frame = frame,
                        NextSetpoint = setpoint,
                        AcquisitionTiming = new(time, time + exposure, time + exposure + TimeSpan.FromMilliseconds(10))
                    }
                };
            }

            async Task<CausalSatelliteAssessmentV1> CompleteAsync(CausalSatelliteCoordinator coordinator,
                CausalSatelliteJournal store, CausalSatelliteExtractionV1 request)
            {
                await coordinator.AdmitAsync(request, token).ConfigureAwait(false);
                Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false), "The first poll must publish a terminal result.");
                var captureId = request.Capture.CaptureId;
                Assert.AreEqual(CausalSatelliteWorkState.Completed,
                    await store.ReadWorkStateAsync(captureId, request.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
                var id = Assert.ContainsSingle(await store.ReadAssessmentIdsAsync(captureId, null, token).ConfigureAwait(false));
                var assessment = await store.ReadAssessmentAsync(id, token).ConfigureAwait(false);
                Assert.IsNotNull(assessment);
                return assessment;
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] EncodePixels(double[] pixels)
    {
        var bytes = new byte[2 * pixels.Length];
        for (var index = 0; index < pixels.Length; index++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * index), (ushort)Math.Round(pixels[index]));
        return bytes;
    }

    private static CausalSatelliteExtractionV1 ExtractTrail(ReconstructionDescriptor descriptor, ProcessingArtifact template,
        byte[] current, byte[] clean)
    {
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        var sources = new[] { Source(-2), Source(-1), Source(0) };
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[2], [sources[0], sources[1]], [], TimeSpan.FromSeconds(30)));
        Assert.AreEqual(TransientTemporalBackgroundStatus.Produced, background.Status, background.ReasonCode);
        var identities = Enumerable.Range(0, CausalSatelliteAssociation.MaximumCandidates)
            .Select(_ => new TransientCandidateIdentitySlot(Guid.NewGuid(), Guid.NewGuid())).ToArray();
        var extraction = TransientCandidateExtractionFactory.Create(new(descriptor.Capture.AgentId,
            capture.Exposure.EndUtc.AddSeconds(1), sources[2], background.Product!, sources, identities, TransientCandidateExtractionProfiles.EdgeV1));
        Assert.AreEqual(TransientCandidateExtractionStatus.Produced, extraction.Status, extraction.ReasonCode);
        Assert.HasCount(1, extraction.Candidates);
        return new(capture, extraction.Descriptor!, sources[2].Input.Descriptor, [Guid.NewGuid()]);

        TransientTemporalSource Source(int offset)
        {
            var raw = template with
            {
                Payload = offset == 0 ? current : clean,
                Layout = descriptor.Layout,
                ArtifactId = offset == 0 ? descriptor.Artifact.ArtifactId : Guid.NewGuid(),
                CaptureSequence = 3 + offset,
                ObservationStartedUtc = capture.Exposure.StartUtc.AddSeconds(5 * offset),
                ObservationEndedUtc = capture.Exposure.EndUtc.AddSeconds(5 * offset),
                Integration = capture.Exposure.EndUtc - capture.Exposure.StartUtc
            };
            var evidence = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion, raw.ArtifactId,
                new(TransientWholeArtifactLocatorV1.CurrentSchemaVersion, TransientSourceLocatorKind.WholeArtifact,
                    new(raw.ArtifactId, FrameArtifactRole.Raw, raw.Variant, raw.RecipeIdentitySha256, ProcessingIdentity.ComputePayloadSha256(raw.Payload))),
                raw.ObservationStartedUtc.Value, raw.ObservationEndedUtc.Value, TransientTimingQuality.Reported, new("fixture", "1"));
            var detector = TransientDetectorInputFactory.Create(raw, evidence, new(0, ushort.MaxValue, ushort.MaxValue));
            Assert.IsTrue(detector.Validation.IsValid, detector.Validation.ReasonCode);
            var layout = detector.Input!.Descriptor.Layout;
            var masks = Enum.GetValues<TransientDetectorMaskKind>()
                .Where(kind => kind is TransientDetectorMaskKind.Sky or TransientDetectorMaskKind.ImageCircle or TransientDetectorMaskKind.Horizon
                    or TransientDetectorMaskKind.Obstruction or TransientDetectorMaskKind.BadPixel or TransientDetectorMaskKind.Star)
                .Select(kind => TransientDetectorMask.Create(kind, new("fixture-mask", "1"), Linear16MaskOperations.Empty(layout.Width, layout.Height))).ToArray();
            return new((TransientTemporalPosition)offset, 3 + offset, detector.Input, new("fixture", 1, 1), masks);
        }
    }
}
