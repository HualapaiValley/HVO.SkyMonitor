using System.Buffers.Binary;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Tests.Transients;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients
{
    [TestClass]
    [TestCategory("Unit")]
    [TestProperty("Area", "Transients")]
    public sealed class CausalSatelliteReviewServiceTests
    {
        [TestMethod]
        public async Task OnlyExactCaptureRawShutterEventObservationAndExtractionAreReadable()
        {
            using var scenario = new CausalReviewScenario();
            var candidate = scenario.Candidate;
            var assessment = scenario.Assessment;
            var id = await scenario.SaveAsync(assessment).ConfigureAwait(false);
            foreach (var other in new[]
            {
                assessment with { Capture = assessment.Capture with { CaptureId = Guid.NewGuid() } },
                assessment with { Capture = assessment.Capture with { RawArtifactId = Guid.NewGuid() } },
                assessment with { Capture = assessment.Capture with { RawSha256 = new string('F', 64) } },
                assessment with { Capture = assessment.Capture with { Exposure = new(assessment.Capture.Exposure.StartUtc.AddMilliseconds(1), assessment.Capture.Exposure.EndUtc) } },
                assessment with { ExtractionIdentitySha256 = new string('F', 64) },
                assessment with { Candidates = [candidate with { EventId = Guid.NewGuid() }] },
                assessment with { Candidates = [candidate with { CandidateId = Guid.NewGuid() }] },
                assessment with { Candidates = [candidate with { ObservationId = Guid.NewGuid() }] }
            })
            {
                var wrong = await scenario.SaveAsync(other).ConfigureAwait(false);
                var error = await Assert.ThrowsExactlyAsync<CausalReviewException>(() => scenario.Service.DetailAsync(candidate.CandidateId, wrong, default).AsTask()).ConfigureAwait(false);
                Assert.AreEqual(CausalReviewFailure.NotFound, error.Failure);
            }
            var matches = new List<string>();
            string? cursor = null;
            do
            {
                var page = await scenario.Service.HistoryAsync(candidate.CandidateId, cursor, 2, default).ConfigureAwait(false);
                matches.AddRange(page.Items.Select(i => i.AssessmentSha256));
                cursor = page.NextCursor;
            } while (cursor is not null);
            CollectionAssert.AreEqual(new[] { id }, matches);
            var detail = await scenario.Service.DetailAsync(candidate.CandidateId, id, default).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteDisposition.Ambiguous, detail.Candidate.Disposition);
            Assert.AreEqual(500, detail.Candidate.ScoreSeparationMillionths);
            Assert.HasCount(2, detail.Tracks);
            Assert.IsNotEmpty(detail.Geometry.Measured);
            Assert.IsNull(detail.Geometry.MeasuredUnavailable);
            Assert.IsEmpty(detail.Geometry.Predicted);
            StringAssert.Contains(detail.Geometry.PredictedUnavailable!, "expired", StringComparison.Ordinal);
        }

        [TestMethod]
        public async Task DecisionsSurviveRestartWithIndependentRootsOneSuccessorAndCandidateScopedPages()
        {
            using var scenario = new CausalReviewScenario();
            var candidate = scenario.Candidate;
            var sibling = candidate with { CandidateId = Guid.NewGuid(), ObservationId = Guid.NewGuid() };
            var assessment = scenario.Assessment with { Candidates = [candidate, sibling], CandidateCount = 2 };
            var id = await scenario.SaveAsync(assessment).ConfigureAwait(false);
            var request = new CausalReviewDecision(Guid.NewGuid(), "confirm", "Agrees with the measured path.", candidate.Alternatives[1].TrackSha256);
            var same = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
                await scenario.Service.DecideAsync(candidate.CandidateId, id, request, "owner", default).ConfigureAwait(false)))).ConfigureAwait(false);
            Assert.IsTrue(same.All(c => c == same[0]));
            var original = same[0];
            Assert.AreEqual("owner", original.OperatorId);
            Assert.AreEqual(TimeSpan.Zero, original.RecordedUtc.Offset);
            Assert.AreEqual(CausalSatelliteCorrectionKind.ConfirmAssociation, original.Kind);
            using var reopened = new CausalSatelliteJournal(scenario.Root);
            var service = scenario.With(reopened);
            Assert.AreEqual(original, await service.DecideAsync(candidate.CandidateId, id, request, "owner", default).ConfigureAwait(false));
            foreach (var (change, actor) in new[] { (request with { Reason = "changed" }, "owner"), (request, "another owner") })
                Assert.AreEqual(CausalReviewFailure.Conflict, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                    service.DecideAsync(candidate.CandidateId, id, change, actor, default).AsTask()).ConfigureAwait(false)).Failure);
            var independent = await service.DecideAsync(candidate.CandidateId, id, new(Guid.NewGuid(), "needs-review", "Check the second track."), "owner", default).ConfigureAwait(false);
            await reopened.AppendCorrectionAsync(original with { CandidateId = sibling.CandidateId, CorrectionId = Guid.NewGuid(), Reason = "private sibling note" }, default).ConfigureAwait(false);
            var next = request with { CorrectionId = Guid.NewGuid(), Decision = "dispute", SupersedesCorrectionId = original.CorrectionId };
            var successor = await service.DecideAsync(candidate.CandidateId, id, next, "owner", default).ConfigureAwait(false);
            Assert.AreEqual(original.CorrectionId, successor.SupersedesCorrectionId);
            Assert.AreEqual(CausalReviewFailure.Conflict, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                service.DecideAsync(candidate.CandidateId, id, next with { CorrectionId = Guid.NewGuid() }, "owner", default).AsTask()).ConfigureAwait(false)).Failure);
            var recorded = new List<Guid>();
            string? cursor = null;
            do
            {
                var page = await service.CorrectionsAsync(candidate.CandidateId, id, cursor, 1, default).ConfigureAwait(false);
                recorded.AddRange(page.Items.Select(item => item.CorrectionId));
                cursor = page.NextCursor;
            } while (cursor is not null);
            CollectionAssert.AreEquivalent(new[] { original.CorrectionId, independent.CorrectionId, successor.CorrectionId }, recorded);
            CollectionAssert.AreEqual(CausalSatelliteAssociationJson.Serialize(assessment), CausalSatelliteAssociationJson.Serialize((await reopened.ReadAssessmentAsync(id, default).ConfigureAwait(false))!));
            var disabled = scenario.With(reopened, enabled: false);
            Assert.IsFalse((await disabled.HistoryAsync(candidate.CandidateId, null, null, default).ConfigureAwait(false)).AssociationEnabled);
            Assert.HasCount(3, (await disabled.CorrectionsAsync(candidate.CandidateId, id, null, null, default).ConfigureAwait(false)).Items);
            Assert.AreEqual(CausalReviewFailure.Disabled, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                disabled.DecideAsync(candidate.CandidateId, id, request, "owner", default).AsTask()).ConfigureAwait(false)).Failure);
        }

        [TestMethod]
        public async Task InvalidAlternativeAndUnavailableRetrospectivePacketCannotAppend()
        {
            using var scenario = new CausalReviewScenario();
            var id = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
            var candidate = scenario.Candidate.CandidateId;
            foreach (var track in new[] { null, new string('9', 64) })
            {
                Assert.AreEqual(CausalReviewFailure.Invalid, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                    scenario.Service.DecideAsync(candidate, id, new(Guid.NewGuid(), "confirm", "test", track), "owner", default).AsTask()).ConfigureAwait(false)).Failure);
            }
            var selection = new CausalReviewReassessment(new string('1', 64), new string('2', 64), new string('3', 64));
            Assert.AreEqual(CausalReviewFailure.Unavailable, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                scenario.Service.ReassessAsync(candidate, id, selection, default).AsTask()).ConfigureAwait(false)).Failure);
            scenario.Reassessment.VerifyNoOtherCalls();
            Assert.AreEqual(0, (await scenario.Journal.ReadCorrectionIdsAsync(id, null, default).ConfigureAwait(false)).Count);
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => scenario.Service.HistoryAsync(candidate, null, null, cancelled.Token).AsTask()).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task ReassessmentRejectsAChangedSiblingObservationEvenWhenTheRequestedCandidateMatches()
        {
            using var scenario = new CausalReviewScenario();
            var first = scenario.Candidate;
            var sibling = first with { CandidateId = Guid.NewGuid(), EventId = Guid.NewGuid(), ObservationId = Guid.NewGuid() };
            var assessment = scenario.Assessment with { Candidates = [first, sibling], CandidateCount = 2 };
            var id = await scenario.SaveAsync(assessment).ConfigureAwait(false);
            var firstSlot = scenario.Input.Extraction.Candidates[0];
            var secondSlot = firstSlot with { CandidateId = sibling.CandidateId, EventId = sibling.EventId };
            var evidence = new CausalReviewTestEvidence(scenario.Input with
            {
                Extraction = scenario.Input.Extraction with { Candidates = [firstSlot, secondSlot] },
                ObservationIds = [first.ObservationId, Guid.NewGuid()]
            });
            var service = new CausalSatelliteReviewService(evidence, scenario.Journal, scenario.Reassessment.Object,
                CausalReviewScenario.OptionsFor(true), TimeProvider.System);
            var error = await Assert.ThrowsExactlyAsync<CausalReviewException>(() => service.ReassessAsync(first.CandidateId, id,
                new(new string('1', 64), new string('2', 64), new string('3', 64)), default).AsTask()).ConfigureAwait(false);
            Assert.AreEqual(CausalReviewFailure.Unavailable, error.Failure);
            StringAssert.Contains(error.Message, "ordered observation allocations", StringComparison.Ordinal);
            scenario.Reassessment.VerifyNoOtherCalls();
        }

        [TestMethod]
        public async Task MissingAvailabilityStaysUnknownAndCorruptPredictionDoesNotHideAssessment()
        {
            using var scenario = new CausalReviewScenario();
            var id = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
            scenario.Evidence.Corrupt = true;
            var detail = await scenario.Service.DetailAsync(scenario.Candidate.CandidateId, id, default).ConfigureAwait(false);
            Assert.IsNull(detail.Summary.Availability);
            Assert.IsNotEmpty(detail.Geometry.Measured);
            StringAssert.Contains(detail.Geometry.PredictedUnavailable!, "failed verification", StringComparison.Ordinal);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(scenario.Root, "journal", "causal-satellite-v1.db"), Pooling = false }.ToString());
            await connection.OpenAsync().ConfigureAwait(false);
            using var corrupt = connection.CreateCommand();
            corrupt.CommandText = "UPDATE assessment SET payload = X'00' WHERE identity = $id";
            corrupt.Parameters.AddWithValue("$id", id);
            await corrupt.ExecuteNonQueryAsync().ConfigureAwait(false);
            var good = await scenario.SaveAsync(scenario.Assessment with { Prediction = scenario.Assessment.Prediction with { SnapshotId = null } }).ConfigureAwait(false);
            var history = await scenario.Service.HistoryAsync(scenario.Candidate.CandidateId, null, null, default).ConfigureAwait(false);
            Assert.AreEqual("Unavailable", history.State);
            Assert.AreEqual(good, Assert.ContainsSingle(history.Items).AssessmentSha256);
        }

        [TestMethod]
        [DataRow(null, "Absent")]
        [DataRow(CausalSatelliteWorkState.Pending, "Pending")]
        [DataRow(CausalSatelliteWorkState.Dropped, "Dropped")]
        [DataRow(CausalSatelliteWorkState.Failed, "Failed")]
        public async Task WorkStatesComeFromTheExactExtraction(CausalSatelliteWorkState? state, string expected)
        {
            using var scenario = new CausalReviewScenario();
            var journal = new Mock<ICausalSatelliteAssessmentJournal>(MockBehavior.Strict);
            journal.Setup(j => j.ReadWorkStateAsync(scenario.Input.Capture.CaptureId, scenario.Input.Extraction.ExtractionIdentitySha256, default)).ReturnsAsync(state);
            journal.Setup(j => j.ReadAssessmentIdsAsync(scenario.Input.Capture.CaptureId, null, default)).ReturnsAsync([]);
            var page = await scenario.With(journal.Object).HistoryAsync(scenario.Candidate.CandidateId, null, null, default).ConfigureAwait(false);
            Assert.AreEqual(expected, page.State);
            Assert.IsEmpty(page.Items);
        }
    }

    internal sealed class CausalReviewTestEvidence(CausalSatelliteExtractionV1 input) : ICausalReviewEvidence
    {
        internal bool Corrupt { get; set; }
        internal ICausalReviewEvidence? Retained { get; init; }
        public ValueTask<CausalReviewBinding> BindAsync(Guid id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var index = input.Extraction.Candidates.ToList().FindIndex(c => c.CandidateId == id);
            if (index < 0) throw CausalReviewException.NotFound();
            return ValueTask.FromResult(new CausalReviewBinding(input.Capture, input.Extraction, input.Extraction.Candidates[index],
                input.ObservationIds[index], input.ObservationIds, input.Detector));
        }
        public ValueTask<CausalSatellitePredictionEvidence> ReadPredictionAsync(CausalSatelliteCaptureV1 capture,
            string evidenceSha256, string predictionSha256, CancellationToken token)
        {
            if (Corrupt) throw new InvalidDataException("private storage details");
            return Retained?.ReadPredictionAsync(capture, evidenceSha256, predictionSha256, token) ??
                throw CausalReviewException.Unavailable("The selected packet expired.");
        }
        public ValueTask<CameraAgentRetainedAstrometry> ReadFitAsync(CausalSatelliteCaptureV1 capture, string solution, CancellationToken token) =>
            Retained?.ReadFitAsync(capture, solution, token) ?? throw CausalReviewException.Unavailable("The selected fit expired.");
    }

    internal sealed class CausalReviewScenario : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "s2-" + Guid.NewGuid().ToString("N"));
        internal CausalSatelliteJournal Journal { get; }
        internal CausalReviewTestEvidence Evidence { get; }
        internal Mock<ICausalSatelliteReassessment> Reassessment { get; } = new(MockBehavior.Strict);
        internal CausalSatelliteExtractionV1 Input { get; } = CaptureSatelliteIntegrationTests.CreateReviewExtraction();
        internal CausalSatelliteAssessmentV1 Assessment { get; }
        internal CausalSatelliteCandidateV1 Candidate => Assessment.Candidates[0];
        internal ICausalSatelliteReviewService Service { get; }
        internal CausalReviewScenario()
        {
            Evidence = new(Input);
            Journal = new(Root);
            Service = With(Journal);
            var original = CausalSatelliteAssociation.Assess(Input, null, null, null);
            var track = new CaptureOrbitalPredictionFixture().Track;
            var t = new CausalSatelliteTrackV1(track.ProductSha256, track.Lineage.RecordSha256, track.Lineage.ObjectIdentity,
                track.Lineage.EpochUtc, track.Lineage.SourceDataset, 1, 2, track.Lineage.Freshness, track.Lineage.SourceValidity,
                Input.Capture.Exposure, track.Uncertainty, CausalSatelliteReason.Compared);
            var second = t with { TrackSha256 = new string('2', 64), RecordSha256 = new string('3', 64), ObjectIdentity = new(t.ObjectIdentity.Authority, "12345") };
            var residual = new CausalSatelliteResidualV1(1, 2, .2, .5, .2, .3, .1, .2, null, 2, false, true);
            var candidate = original.Candidates[0] with
            {
                Disposition = CausalSatelliteDisposition.Ambiguous,
                Reason = CausalSatelliteReason.CompetingTracks,
                PlausibleTrackCount = 2,
                ScoreSeparationMillionths = 500,
                Alternatives = [new(t.TrackSha256, 900000, true, residual), new(second.TrackSha256, 899500, true, residual)]
            };
            Assessment = original with
            {
                Candidates = [candidate],
                Tracks = [t, second],
                TrackCount = 2,
                Reason = CausalSatelliteReason.Compared,
                Prediction = new(new string('4', 64), new string('5', 64), track.Lineage.SnapshotManifestSha256, null, null),
                Astrometry = new(new string('6', 64), new string('7', 64), new string('8', 64), null, null)
            };
        }

        internal static IOptions<CameraAgentHostOptions> OptionsFor(bool enabled) =>
            Options.Create(new CameraAgentHostOptions { TransientDetection = new() { Mode = TransientOperatingMode.Edge, CausalSatelliteAssociationEnabled = enabled } });
        internal CausalSatelliteReviewService With(ICausalSatelliteAssessmentJournal journal, bool enabled = true) =>
            new(Evidence, journal, Reassessment.Object, OptionsFor(enabled), TimeProvider.System);
        internal async Task<string> SaveAsync(CausalSatelliteAssessmentV1 value) =>
            (await Journal.AppendAssessmentAsync(value, default).ConfigureAwait(false)).Id;
        public void Dispose()
        {
            Journal.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    public sealed partial class TransientWorkerRuntimeTests
    {
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public async Task CausalSatelliteReview_ReopensRealCausalAllocationAndRejectsTamperedObservation()
        {
            var root = Path.Combine(Path.GetTempPath(), "s2-bind-" + Guid.NewGuid().ToString("N"));
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var clock = new ExposureTestTimeProvider(epoch.AddMinutes(10));
            try
            {
                Guid candidateId;
                Guid observation;
                string id;
                using (var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true))
                {
                    var config = CreateConfiguration(CreateOneFrameScenario(epoch));
                    provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                    await StageVirtualFramesAsync(provider, config, epoch, 7).ConfigureAwait(false);
                    for (var i = 0; i < 7; i++)
                        Assert.IsTrue(await provider.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(default).ConfigureAwait(false));
                    var journal = provider.GetRequiredService<CausalSatelliteJournal>();
                    var job = (await journal.ReadNextAsync(clock.GetUtcNow(), default).ConfigureAwait(false))!;
                    candidateId = job.Input.Extraction.Candidates[0].CandidateId;
                    observation = job.Input.ObservationIds[0];
                    var bound = await provider.GetRequiredService<ICausalReviewEvidence>().BindAsync(candidateId, default).ConfigureAwait(false);
                    CollectionAssert.AreEqual(job.Input.ObservationIds.ToArray(), bound.OrderedObservationIds.ToArray());
                    Assert.AreEqual(job.Input.Detector, bound.Detector);
                    Assert.AreEqual(job.Input.Capture, bound.Capture);
                    id = (await journal.CompleteAsync(CausalSatelliteAssociation.Assess(job.Input, null, null, null), default).ConfigureAwait(false))!;
                }
                using var restart = CreateProvider(root, timeProvider: clock, causalSatellites: false);
                var service = restart.GetRequiredService<ICausalSatelliteReviewService>();
                Assert.IsFalse((await service.HistoryAsync(candidateId, null, null, default).ConfigureAwait(false)).AssociationEnabled);
                var detail = await service.DetailAsync(candidateId, id, default).ConfigureAwait(false);
                Assert.AreEqual(observation, detail.Candidate.ObservationId);
                Assert.IsNotEmpty(detail.Geometry.Measured);
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(root, "journal", "raw-ingress.db"), Pooling = false }.ToString());
                await db.OpenAsync().ConfigureAwait(false);
                using var update = db.CreateCommand();
                update.CommandText = "UPDATE transient_worker_candidates SET observation_id = $wrong WHERE candidate_id = $id";
                update.Parameters.AddWithValue("$wrong", Guid.NewGuid().ToString("N"));
                update.Parameters.AddWithValue("$id", candidateId.ToString("N"));
                Assert.AreEqual(1, await update.ExecuteNonQueryAsync().ConfigureAwait(false));
                Assert.AreEqual(CausalReviewFailure.NotFound, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                    service.DetailAsync(candidateId, id, default).AsTask()).ConfigureAwait(false)).Failure);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }
}

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing
{
    public sealed partial class CaptureSatelliteIntegrationTests
    {
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public async Task CausalSatelliteReview_VerifiesRetainedPacketsProjectsThroughThePinnedFitAndAppendsRetrospectiveHistory()
        {
            var root = CreateRoot();
            try
            {
                var fixture = new CaptureSatelliteFixture();
                var start = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Descriptor.Timing.ExposureStartedUtc.ToUnixTimeMilliseconds());
                var exposure = TimeSpan.FromSeconds(1);
                var midpoint = start + exposure / 2;
                var projection = RigProjectionContextFactory.Create(fixture.Configuration.Rig);
                var observer = fixture.Input.Plan.Observer;
                var stars = CompactAstrometryField.CreateStars(projection, observer, midpoint, offsetScale: 2);
                var metadata = new CatalogMetadata("causal-field", "v1", new Uri("https://example.test/causal-field"),
                    new string('C', 64), "test-generated", "v1");
                var catalog = new InMemoryCelestialCatalog(stars);
                var installed = new Mock<ICelestialCatalog>();
                installed.As<ICelestialCatalogMetadataSource>().SetupGet(source => source.Metadata).Returns(metadata);
                installed.As<ICelestialCatalogMetadataSource>().SetupGet(source => source.PreprocessingVersion).Returns("unspecified");
                installed.Setup(source => source.QueryCandidatesAsync(It.IsAny<CatalogCandidateQuery>(), It.IsAny<CancellationToken>()))
                    .Returns((CatalogCandidateQuery query, CancellationToken cancel) => catalog.QueryCandidatesAsync(query, cancel));
                using var provider = CreateProvider(root, fixture, new Clock(fixture.Descriptor.Timing.DurableIngressUtc),
                    configure: services => services.AddSingleton(installed.Object));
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
                                }))]
                    }
                };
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
                var image = EncodePixels(pixels);
                var submission = Submission(fixture);
                var setpoint = submission.Result.NextSetpoint with { Exposure = exposure };
                var frame = submission.Result.Frame! with
                {
                    TimestampUtc = start,
                    PixelData = image,
                    Metadata = submission.Result.Frame.Metadata with { Exposure = exposure }
                };
                var receipt = await CaptureAsync(provider, config, fixture, submission: submission with
                {
                    CaptureStartedUtc = start,
                    Request = submission.Request with { RequestedStartUtc = start, RequestedSetpoint = setpoint },
                    Result = submission.Result with
                    {
                        Frame = frame,
                        NextSetpoint = setpoint,
                        AcquisitionTiming = new(start, start + exposure, start + exposure + TimeSpan.FromMilliseconds(10))
                    }
                }).ConfigureAwait(false);
                await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, default).ConfigureAwait(false);
                var lane = await ProcessAsync(provider, config).ConfigureAwait(false);
                Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, lane.Outcome, lane.Reason);
                var input = ExtractTrail(receipt.Manifest.Descriptor, fixture.Raw, image, clean);
                var retained = await provider.GetRequiredService<ICausalSatelliteInputReader>().ReadAsync(input.Capture, default).ConfigureAwait(false);
                await VerifyReviewReassessmentAsync(provider, root, fixture, input, retained).ConfigureAwait(false);
            }
            finally { Directory.Delete(root, true); }
        }

        private static async Task VerifyReviewReassessmentAsync(ServiceProvider provider, string root, CaptureSatelliteFixture fixture,
            CausalSatelliteExtractionV1 input, CausalSatelliteInputs retained)
        {
            var journal = provider.GetRequiredService<CausalSatelliteJournal>();
            var exact = provider.GetRequiredService<ICausalReviewEvidence>();
            var source = new CausalReviewTestEvidence(input) { Retained = exact };
            var service = new CausalSatelliteReviewService(source, journal, provider.GetRequiredService<ICausalSatelliteReassessment>(),
                CausalReviewScenario.OptionsFor(true), TimeProvider.System);
            var assessment = CausalSatelliteAssociation.Assess(input, retained.Prediction, retained.Solution, retained.Mapping);
            var original = (await journal.AppendAssessmentAsync(assessment, default).ConfigureAwait(false)).Id;
            var id = assessment.Candidates[0].CandidateId;
            var detail = await service.DetailAsync(id, original, default).ConfigureAwait(false);
            Assert.IsNull(detail.Geometry.PredictedUnavailable, detail.Geometry.PredictedUnavailable);
            Assert.IsNotEmpty(detail.Geometry.Predicted);
            Assert.IsNotEmpty(detail.Geometry.Measured);
            var originalPin = detail.Prediction;
            Assert.AreEqual(CaptureOrbitalAssessmentMode.OriginalAvailability, originalPin.Availability!.Mode);
            var selection = new CausalReviewReassessment(originalPin.EvidenceSha256!, originalPin.PredictionSha256!, detail.Astrometry!.SolutionSha256);
            Assert.AreEqual(CausalReviewFailure.Unavailable, (await Assert.ThrowsExactlyAsync<CausalReviewException>(() =>
                service.ReassessAsync(id, original, selection, default).AsTask()).ConfigureAwait(false)).Failure);
            var decision = await service.DecideAsync(id, original, new(Guid.NewGuid(), "needs-review", "Compare later availability."), "owner", default).ConfigureAwait(false);

            // Publish a second canonical packet through a durable metadata producer; both packets remain selectable.
            var processing = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            var inputs = await processing.ReadCaptureProductsAsync(input.Capture.CaptureId, CaptureSatelliteProducts.InputSchema, 2, default).ConfigureAwait(false);
            var carrier = CaptureSatelliteProducts.ParseInput(await SiloInfrastructureFixture.ReadArtifactBytesAsync(provider,
                Assert.ContainsSingle(inputs).ArtifactId, default).ConfigureAwait(false));
            var plan = retained.Prediction!.Product!.Input;
            var later = plan.Availability with
            {
                Mode = CaptureOrbitalAssessmentMode.RetrospectiveReassessment,
                AssessmentCutoffUtc = plan.Availability.AssessmentCutoffUtc.AddHours(1)
            };
            var selected = carrier with
            {
                Plan = OrbitalContract.SerializeCanonical(plan with { Availability = later }),
                SnapshotRecords = fixture.Snapshot.SerializePayload()
            };
            var restored = CaptureSatelliteProducts.Restore(selected);
            var result = CaptureOrbitalPredictionJson.Serialize(retained.Prediction.Product with
            { Input = restored.Plan, InputIdentitySha256 = restored.IdentitySha256 }, restored);
            var descriptor = carrier.Descriptor;
            var payload = await provider.GetRequiredService<SiloArtifactStorage>().ReadLiveRawAsync(descriptor, default).ConfigureAwait(false);
            Assert.IsNotNull(payload);
            var raw = CenteredWindowArtifactHeader.FromRaw(descriptor) with { Payload = payload };
            var products = CaptureSatelliteProducts.Create(selected, raw, "retrospective", result);
            var persist = provider.GetRequiredService<CaptureProcessingPersistence>();
            foreach (var product in products.Where(p => p.SchemaVersion is CaptureSatelliteProducts.InputSchema or CaptureOrbitalPredictionJson.SchemaVersion))
                await persist.PersistCenteredViewProductAsync(descriptor, product, default).ConfigureAwait(false);
            var laterSelection = selection with
            {
                EvidenceSha256 = ProcessingIdentity.ComputePayloadSha256(CaptureSatelliteProducts.SerializeInput(selected)),
                PredictionSha256 = ProcessingIdentity.ComputePayloadSha256(result)
            };
            var revision = await service.ReassessAsync(id, original, laterSelection, default).ConfigureAwait(false);
            Assert.AreNotEqual(original, revision.AssessmentSha256);
            Assert.AreEqual(revision, await service.ReassessAsync(id, original, laterSelection, default).ConfigureAwait(false));
            var revised = await service.DetailAsync(id, revision.AssessmentSha256, default).ConfigureAwait(false);
            Assert.AreEqual(later, revised.Prediction.Availability);
            Assert.AreEqual(detail.Candidate.ObservationId, revised.Candidate.ObservationId);
            Assert.IsNotEmpty(revised.Geometry.Predicted);
            Assert.AreEqual(decision, Assert.ContainsSingle((await service.CorrectionsAsync(id, original, null, null, default).ConfigureAwait(false)).Items));
            Assert.IsEmpty((await service.CorrectionsAsync(id, revision.AssessmentSha256, null, null, default).ConfigureAwait(false)).Items);
            var history = await service.HistoryAsync(id, null, null, default).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(new[] { originalPin.Availability, later }, history.Items.Select(i => i.Availability).ToArray());

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "journal", "raw-ingress.db"), Pooling = false }.ToString());
            await db.OpenAsync().ConfigureAwait(false);
            using var quarantine = db.CreateCommand();
            quarantine.CommandText = "UPDATE processing_outputs SET availability_state = 'Quarantined' WHERE output_identity_sha256 = $output";
            quarantine.Parameters.AddWithValue("$output", inputs[0].OutputIdentitySha256);
            Assert.AreEqual(1, await quarantine.ExecuteNonQueryAsync().ConfigureAwait(false));
            var afterQuarantine = await service.DetailAsync(id, original, default).ConfigureAwait(false);
            Assert.AreEqual(originalPin, afterQuarantine.Prediction);
            Assert.IsNotEmpty(afterQuarantine.Geometry.Measured);
            Assert.IsEmpty(afterQuarantine.Geometry.Predicted);
            Assert.IsNotNull(afterQuarantine.Geometry.PredictedUnavailable);
            Assert.IsNotEmpty((await service.DetailAsync(id, revision.AssessmentSha256, default).ConfigureAwait(false)).Geometry.Predicted);
        }

        internal static CausalSatelliteExtractionV1 CreateReviewExtraction()
        {
            var fixture = new CaptureSatelliteFixture();
            var bytes = fixture.Raw.Payload.ToArray();
            for (var x = 264; x < 304; x++)
                for (var y = 304; y < 308; y++)
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * (y * 640 + x)), 2048);
            var descriptor = fixture.Descriptor with { Artifact = fixture.Descriptor.Artifact with { ChecksumSha256 = ProcessingIdentity.ComputePayloadSha256(bytes) } };
            return ExtractTrail(descriptor, fixture.Raw, bytes, fixture.Raw.Payload.ToArray());
        }
    }
}
