using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceHarness;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class SatelliteCadenceHarnessTests
{
    private static readonly DateTimeOffset Epoch = CenteredWindowSchedulerTests.Start;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Exposure = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan Readout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LayerBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BaseBudget = TimeSpan.FromSeconds(1);
    private static readonly string Hash = PayloadChecksum.ComputeSha256("cadence-1395-unit-v1"u8);
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly int[] ExpectedLiveLag = [0, 0, 0, 1, 2, 2, 2];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SixExposuresScoreCausalAndCenteredPublicationIndependently()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await Fixture.CreateAsync(token).ConfigureAwait(false);
        var h = fixture.Harness;
        foreach (var sequence in new[] { 101, 102, 103, 104, 105, 106 })
        {
            await fixture.AdmitAsync(sequence, token).ConfigureAwait(false);
            if (sequence <= 104)
            {
                await fixture.PublishSingleAsync(sequence, token).ConfigureAwait(false);
                await fixture.ReadLiveAsync(sequence, token).ConfigureAwait(false);
            }
            switch (sequence)
            {
                case 101:
                    await fixture.DetectorAsync(101, CausalState.Incomplete, "causal-context-pending", 0, token).ConfigureAwait(false);
                    break;
                case 102:
                    await fixture.DetectorAsync(102, CausalState.Published, "no-candidate", 0, token).ConfigureAwait(false);
                    break;
                case 103:
                    await fixture.DetectorAsync(103, CausalState.Published, "candidate", 1, token).ConfigureAwait(false);
                    Assert.IsNull(await fixture.CloseAsync(103, token).ConfigureAwait(false));
                    break;
                case 104:
                    // The completed 104 image already arrived at this exact monotonic tick.
                    Assert.ThrowsExactly<InvalidDataException>(() => h.AssociationRead(Id(103),
                        fixture.Descriptors[103].Artifact.ChecksumSha256, Id(4102).ToString("N"),
                        new(CausalState.Published, "earlier-extraction", Hash, h.Now())));
                    fixture.Association(103, CausalState.Published, "compared");
                    await fixture.DetectorAsync(104, CausalState.Missing, "result-not-retained", 0, token).ConfigureAwait(false);
                    Assert.IsNull(await fixture.CloseAsync(103, token).ConfigureAwait(false));
                    break;
                case 105:
                    await fixture.DetectorAsync(105, CausalState.Published, "candidate", 1, token).ConfigureAwait(false);
                    fixture.Association(105, CausalState.Incomplete, "stale-snapshot");
                    await fixture.PublishStackAsync(103, [101, 102, 103, 104, 105], token).ConfigureAwait(false);
                    await fixture.ReadLiveAsync(105, token).ConfigureAwait(false);
                    break;
                case 106:
                    await fixture.DetectorAsync(106, CausalState.Failed, "input-unreadable", 0, token).ConfigureAwait(false);
                    await fixture.PublishStackAsync(104, [102, 103, 104, 105, 106], token).ConfigureAwait(false);
                    await fixture.ReadLiveAsync(106, token).ConfigureAwait(false);
                    await fixture.PublishDelayedLayerAsync(103, 105, token).ConfigureAwait(false);
                    await fixture.ReadLiveAsync(106, token).ConfigureAwait(false);
                    break;
            }
        }

        var stop = fixture.Sentinel(107);
        await fixture.SampleAsync(Phase.Draining, 0, token).ConfigureAwait(false);
        var report = h.Build(stop, h.Now(), TimeSpan.FromSeconds(2));
        var frames = report.Frames.Where(static frame => !frame.Sentinel).ToArray();
        CollectionAssert.AreEqual(new[] { CausalState.Incomplete, CausalState.Published, CausalState.Published,
            CausalState.Missing, CausalState.Incomplete, CausalState.Failed }, frames.Select(f => f.State).ToArray());
        CollectionAssert.AreEqual(new[] { Deadline.Missed, Deadline.OnTime, Deadline.Late, Deadline.Missed,
            Deadline.Missed, Deadline.Missed }, frames.Select(f => f.Deadline).ToArray());
        Assert.AreEqual(frames[2].NextArrival, frames[2].Association!.Retrieved);
        Assert.AreEqual(750d, frames[2].ExposureMilliseconds);
        Assert.AreEqual(200d, frames[2].ReadoutMilliseconds);
        Assert.AreEqual(5000d, frames[2].NextArrivalMilliseconds);
        Assert.AreEqual(report.Frames[^1].Arrived, frames[^1].NextArrival);
        Assert.IsTrue(report.Summary.Drain.WithinBudget);
        Assert.AreEqual(1d, report.Summary.AwaitingAdmission.Maximum);
        Assert.IsTrue(report.Backlog.Any(sample => sample.AwaitingAdmission == 1 && sample.AcquisitionBuffer == 0));

        CollectionAssert.AreEqual(new[] { Id(101), Id(102), Id(103), Id(103), Id(103), Id(104), Id(104) },
            report.Live.Select(issue => issue.ReferenceCapture).ToArray());
        CollectionAssert.AreEqual(ExpectedLiveLag, report.Live.Select(issue => issue.ExposureLag).ToArray());
        var window = report.Windows.Single(value => value.Key.ReferenceCaptureId == Id(103));
        Assert.AreEqual(Id(105), window.FirstLiveIssue?.AcquisitionHead);
        Assert.AreEqual(CenteredViewKind.Stack, window.BaseKind);
        Assert.AreEqual(200d, window.BaseLatency?.MaximumMilliseconds);
        Assert.IsTrue(window.ClosureCommit.Latest.Utc > window.EvidenceCutoffUtc,
            "Timing starts from the committed closure observation, which can follow the evidence cutoff.");
        CollectionAssert.AreEqual(new[] { Id(101), Id(102), Id(103), Id(104), Id(105) }, window.Contributors.ToArray());
        var layer = Assert.ContainsSingle(window.Layers);
        Assert.AreEqual(Id(105), layer.Key.SourceCaptureId);
        Assert.AreEqual(BudgetResult.Late, layer.Latency?.Result);
        Assert.IsNull(layer.FirstLiveRevision);
        Assert.AreEqual(layer.FirstDrawableRevision, Assert.ContainsSingle(window.ArchiveEnrichmentRevisions));
        var initial = await fixture.Views.ReadRevisionAsync(window.BaseId!, window.FirstRevisionId!, token).ConfigureAwait(false);
        Assert.IsNotNull(initial);
        Assert.IsNull(Assert.ContainsSingle(initial.Revision.Layers).Drawable);
        await fixture.AssertRetainedRawAsync(token).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(report, EvidenceJson);
        StringAssert.Contains(json, "\"archiveEnrichmentRevisions\"", StringComparison.Ordinal);
        StringAssert.Contains(json, "\"nextArrivalMilliseconds\"", StringComparison.Ordinal);
        await ExportAsync(report, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PartialWindowReportsActualContributorsAndAnUncertainLayerInterval()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await Fixture.CreateAsync(token).ConfigureAwait(false);
        foreach (var sequence in new[] { 101, 103, 104, 105 })
            await fixture.AdmitAsync(sequence, token).ConfigureAwait(false);
        // 102 never arrived. 104 was eligible at closure but the registration fixture rejected it.
        var stack = await fixture.PublishStackAsync(103, [101, 103, 105], token, waitForCutoff: true).ConfigureAwait(false);
        await fixture.ReadLiveAsync(105, token).ConfigureAwait(false);
        var before = fixture.Harness.Now();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.PublishDelayedLayerAsync(103, 105, token, before).ConfigureAwait(false);
        await fixture.ReadLiveAsync(105, token).ConfigureAwait(false);
        var report = fixture.Report();
        var window = Assert.ContainsSingle(report.Windows);
        CollectionAssert.AreEqual(new[] { Id(101), Id(103), Id(105) }, window.Contributors.ToArray());
        var missing = window.Slots.Single(slot => slot.Offset == -1);
        Assert.AreEqual(CenteredWindowSlotState.MissingExposure, missing.ClosureState);
        Assert.IsNull(missing.CaptureId);
        var rejected = window.Slots.Single(slot => slot.Offset == 1);
        Assert.AreEqual(Id(104), rejected.CaptureId);
        Assert.AreEqual("RegistrationRejected", rejected.RegistrationOutcome);
        Assert.IsFalse(rejected.Contributed);
        var layer = Assert.ContainsSingle(window.Layers);
        Assert.AreEqual(BudgetResult.Uncertain, layer.Latency?.Result);
        Assert.AreEqual(layer.FirstDrawableRevision, layer.FirstLiveRevision);
        Assert.AreNotEqual(stack.Revision.RevisionId, layer.FirstLiveRevision);
        Assert.IsEmpty(window.ArchiveEnrichmentRevisions);
        Assert.AreEqual(CausalState.Missing, report.Frames.Single(frame => frame.Sequence == 103).State);
        Assert.AreEqual(10_000d, report.Frames[0].NextArrivalMilliseconds);
        Assert.AreEqual(Deadline.Unscored, report.Frames[^1].Deadline);
        await fixture.AssertRetainedRawAsync(token).ConfigureAwait(false);
        await ExportAsync(report, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SettledSingleKeepsItsFirstAvailabilityAndAbsentCenterStaysAbsent()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await Fixture.CreateAsync(token).ConfigureAwait(false);
        await fixture.AdmitAsync(101, token).ConfigureAwait(false);
        var single = await fixture.PublishSingleAsync(101, token).ConfigureAwait(false);
        await fixture.ReadLiveAsync(101, token).ConfigureAwait(false);
        foreach (var sequence in new[] { 102, 104, 105 })
            await fixture.AdmitAsync(sequence, token).ConfigureAwait(false);
        var closed = await fixture.CloseAsync(101, token, rejected: 101, waitForCutoff: true).ConfigureAwait(false);
        Assert.IsNotNull(closed);
        Assert.IsTrue(closed.IsTerminal);
        var resolution = await fixture.Views.ResolveOrCheckpointMissingCenterAsync(closed.Closure.Schedule.Identity,
            fixture.Stream, Id(101), null, 0, Interval, 1, "cadence-single-unavailable", token).ConfigureAwait(false);
        Assert.AreEqual(single.Base.BaseId, resolution.BaseId);
        Assert.IsTrue(await fixture.Views.IsPublishedSingleFallbackAsync(single.Base, token).ConfigureAwait(false));
        var key = fixture.Harness.Closed(closed.Closure, Observation.At(fixture.ClosureObserved), BaseBudget,
            new Dictionary<CenteredViewLayerKey, TimeSpan>());
        fixture.Harness.FallbackRead(key, single.Base.BaseId, Observation.At(fixture.Harness.Now()));

        var absent = await fixture.CloseAsync(103, token, waitForCutoff: true).ConfigureAwait(false);
        Assert.IsNotNull(absent);
        fixture.Harness.Closed(absent.Closure, Observation.At(fixture.ClosureObserved), BaseBudget,
            new Dictionary<CenteredViewLayerKey, TimeSpan>());
        var report = fixture.Report();
        var fallback = report.Windows.Single(window => window.Key.ReferenceCaptureId == Id(101));
        Assert.IsTrue(fallback.AlreadyVisibleSingle);
        Assert.AreEqual(single.Revision.RevisionId, fallback.FirstRevisionId);
        Assert.AreEqual(0d, fallback.BaseLatency?.MaximumMilliseconds);
        Assert.IsNotNull(fallback.SingleFallback);
        Assert.AreEqual(Id(101), Assert.ContainsSingle(fallback.Contributors));
        var noCenter = report.Windows.Single(window => window.Key.ReferenceCaptureId is null);
        Assert.AreEqual(CenteredWindowSlotState.MissingExposure, noCenter.Slots[2].ClosureState);
        Assert.IsNull(noCenter.BaseId);
        Assert.AreEqual(BudgetResult.Missing, noCenter.BaseLatency?.Result);
        Assert.IsEmpty(noCenter.Contributors);
        await fixture.AssertRetainedRawAsync(token).ConfigureAwait(false);
        await ExportAsync(report, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task DurableAssociationOverloadCancellationAndRestartPreserveTheOriginalDeadline()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await Fixture.CreateAsync(token).ConfigureAwait(false);
        await fixture.AdmitAsync(101, token).ConfigureAwait(false);
        await fixture.AdmitAsync(102, token).ConfigureAwait(false);
        await fixture.AdmitAsync(103, token, streakRow: 24).ConfigureAwait(false);
        var detector = new TransientDetectorRuntime(new InMemoryCelestialCatalog([]));
        var raw = await fixture.Storage.ReadCausalWindowAsync(103, token).ConfigureAwait(false);
        var extraction = await SatelliteCadenceDetector.RunAsync(detector, fixture.Configuration, raw, fixture.Clock.GetUtcNow(), token)
            .ConfigureAwait(false);
        Assert.IsNotNull(extraction.Input, extraction.Outcome.Reason);
        await fixture.DetectorAsync(103, CausalState.Published, "candidate", extraction.Outcome.Candidates, token,
            extraction.Outcome.Identity).ConfigureAwait(false);
        var options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = fixture.Root,
            TransientDetection = new() { Mode = TransientOperatingMode.Edge, CausalSatelliteAssociationEnabled = true }
        });
        var input = extraction.Input;
        var reader = new FaultReader();
        DateTimeOffset expiry;
        CausalSatelliteJob original;
        using (var journal = new CausalSatelliteJournal(fixture.Root))
        using (var worker = new CausalSatelliteCoordinator(journal, reader, options, fixture.Clock,
            NullLogger<CausalSatelliteCoordinator>.Instance))
        {
            await worker.AdmitAsync(input, token).ConfigureAwait(false);
            original = (await journal.ReadNextAsync(fixture.Clock.GetUtcNow(), token).ConfigureAwait(false))!;
            expiry = original.ExpiresUtc;
            Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(15), expiry);
            for (var index = 1; index < CausalSatelliteJournal.QueueCapacity; index++)
            {
                // Neutral, distinct queue occupants let the test exercise the actual bound with one pixel extraction.
                var occupant = input with { Capture = input.Capture with { CaptureId = Guid.NewGuid() } };
                Assert.AreEqual((CausalSatelliteWorkState.Pending, true),
                    await journal.AdmitAsync(occupant, fixture.Clock.GetUtcNow(), expiry, token).ConfigureAwait(false));
            }
            await fixture.AdmitAsync(104, token, streakRow: 17).ConfigureAwait(false);
            var droppedDetection = await SatelliteCadenceDetector.RunAsync(detector, fixture.Configuration,
                await fixture.Storage.ReadCausalWindowAsync(104, token).ConfigureAwait(false), fixture.Clock.GetUtcNow(), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(droppedDetection.Input, droppedDetection.Outcome.Reason);
            await fixture.DetectorAsync(104, CausalState.Published, "candidate", droppedDetection.Outcome.Candidates, token,
                droppedDetection.Outcome.Identity)
                .ConfigureAwait(false);
            var dropped = droppedDetection.Input;
            await worker.AdmitAsync(dropped, token).ConfigureAwait(false);
            var state = await journal.ReadWorkStateAsync(dropped.Capture.CaptureId, droppedDetection.Outcome.Identity, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteWorkState.Dropped, state);
            fixture.Association(104, CausalState.Dropped, "queue-full");
            await fixture.SampleAsync(Phase.Capturing, 0, token, association: true).ConfigureAwait(false);

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = worker.ProcessNextAsync(cancel.Token).AsTask();
            await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            await cancel.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
            Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(Id(103), null, token).ConfigureAwait(false));
            Assert.AreEqual(expiry, (await journal.ReadNextAsync(fixture.Clock.GetUtcNow(), token).ConfigureAwait(false))?.ExpiresUtc);
        }

        using var reopened = new CausalSatelliteJournal(fixture.Root);
        reader.WaitForCancellation = false;
        using var restarted = new CausalSatelliteCoordinator(reopened, reader, options, fixture.Clock,
            NullLogger<CausalSatelliteCoordinator>.Instance);
        Assert.AreEqual(expiry, (await reopened.ReadNextAsync(fixture.Clock.GetUtcNow(), token).ConfigureAwait(false))?.ExpiresUtc);
        Assert.IsFalse(await restarted.ProcessNextAsync(token).ConfigureAwait(false));
        await fixture.DetectorAsync(101, CausalState.Incomplete, "causal-context-pending", 0, token).ConfigureAwait(false);
        await fixture.DetectorAsync(102, CausalState.Published, "no-candidate", 0, token).ConfigureAwait(false);
        var stop = fixture.Sentinel(105);
        fixture.Clock.Advance(expiry - fixture.Clock.GetUtcNow());
        for (var index = 0; index < CausalSatelliteJournal.QueueCapacity; index++)
            Assert.IsTrue(await restarted.ProcessNextAsync(token).ConfigureAwait(false));
        var id = Assert.ContainsSingle(await reopened.ReadAssessmentIdsAsync(Id(103), null, token).ConfigureAwait(false));
        var assessment = await reopened.ReadAssessmentAsync(id, token).ConfigureAwait(false);
        Assert.IsNotNull(assessment);
        Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, assessment.Reason);
        Assert.AreEqual(CausalSatelliteDisposition.Unknown, Assert.ContainsSingle(assessment.Candidates).Disposition);
        fixture.Association(103, CausalState.Incomplete, assessment.Reason.ToString(), id);
        Assert.IsFalse(await restarted.ProcessNextAsync(token).ConfigureAwait(false));
        await fixture.SampleAsync(Phase.Draining, 0, token, association: true).ConfigureAwait(false);
        var report = fixture.Harness.Build(stop, fixture.Harness.Now(), TimeSpan.FromSeconds(15));
        var peak = report.Summary.LanePeaks.Single(lane => lane.Name == "causal-association");
        Assert.AreEqual((long)CausalSatelliteJournal.QueueCapacity, peak.MaxPending);
        Assert.IsGreaterThan(0, peak.MaxBytes);
        Assert.AreEqual(5000d, peak.OldestMilliseconds);
        Assert.AreEqual(CausalState.Dropped, report.Frames.Single(frame => frame.Sequence == 104).State);
        var recovered = report.Frames.Single(frame => frame.Sequence == 103);
        Assert.AreEqual(CausalState.Incomplete, recovered.State);
        Assert.AreEqual(Deadline.Missed, recovered.Deadline);
        Assert.AreEqual(expiry, recovered.Association?.Retrieved.Utc);
        Assert.IsTrue(report.Summary.Drain.WithinBudget);
        await fixture.AssertRetainedRawAsync(token).ConfigureAwait(false);

        using var staleWorker = new CausalSatelliteCoordinator(reopened,
            new FaultReader { WaitForCancellation = false, Stale = true }, options, fixture.Clock,
            NullLogger<CausalSatelliteCoordinator>.Instance);
        await reopened.AdmitAsync(input with { Capture = input.Capture with { CaptureId = Guid.NewGuid() } },
            fixture.Clock.GetUtcNow(), fixture.Clock.GetUtcNow() + CausalSatelliteCoordinator.WorkLifetime, token).ConfigureAwait(false);
        var staleJob = await reopened.ReadNextAsync(fixture.Clock.GetUtcNow(), token).ConfigureAwait(false);
        Assert.IsNotNull(staleJob);
        Assert.IsTrue(await staleWorker.ProcessNextAsync(token).ConfigureAwait(false));
        var staleId = Assert.ContainsSingle(await reopened.ReadAssessmentIdsAsync(staleJob.Input.Capture.CaptureId, null, token).ConfigureAwait(false));
        Assert.AreEqual(CausalSatelliteReason.StaleSnapshot,
            (await reopened.ReadAssessmentAsync(staleId, token).ConfigureAwait(false))?.Reason);
        await ExportAsync(report, token).ConfigureAwait(false);
    }

    private async Task ExportAsync(Report report, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("HVO_1395_UNIT_EVIDENCE_ROOT") is not { Length: > 0 } output)
            return;
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(Path.Combine(output, TestContext.TestName + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(report, EvidenceJson), token).ConfigureAwait(false);
    }

    private static Guid Id(int sequence) => new(sequence, 1395, 1, 0, 0, 0, 0, 0, 0, 0, 1);

    private sealed class ClosureCommitClock(ExposureTestTimeProvider clock) : ICaptureProcessingFaultInjector
    {
        public void Inject(CaptureProcessingFaultPoint point, string nodeId)
        {
            if (point == CaptureProcessingFaultPoint.BeforeCenteredWindowCloseCommit)
                clock.Advance(TimeSpan.FromMilliseconds(10));
        }
    }

    private sealed class FaultReader : ICausalSatelliteInputReader
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WaitForCancellation { get; set; } = true;
        internal bool Stale { get; init; }

        public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            if (WaitForCancellation)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            return Stale ? new(new(new(Hash, null, Hash, null, null), null, CausalSatelliteReason.StaleSnapshot), null, null) :
                new(null, null, null, CausalSatelliteReason.MissingSnapshot);
        }
    }

    private sealed class WindowJournal(string generation, ExposureKey? reference,
        ImmutableArray<CenteredWindowSlotObservation> observations) : ICenteredWindowJournal
    {
        public ValueTask<CenteredWindowJournalSnapshot> ReadWindowEvidenceAsync(SqliteTransaction transaction,
            CenteredWindowCheckpoint checkpoint, DateTimeOffset cutoffUtc, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CenteredWindowJournalSnapshot(generation, reference, [], observations));

        public ValueTask PinClosedInputsAsync(SqliteTransaction transaction, CenteredWindowClosure closure,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask ReleaseWindowInputsAsync(SqliteTransaction transaction, string windowIdentity,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class Fixture : IDisposable
    {
        private const int Width = 64;
        private const int Height = 48;
        private readonly SqliteCaptureProcessingStore _store;
        private readonly Dictionary<int, CenteredViewExposure> _exposures = [];
        private readonly Dictionary<int, CenteredView> _stacks = [];
        private readonly Dictionary<int, string> _extractions = [];
        private readonly Dictionary<int, byte[]> _original = [];
        internal string Root { get; } = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo1395");
        internal ExposureTestTimeProvider Clock { get; } = new(Epoch);
        internal CenteredViewStream Stream { get; } = new(new("cadence-fixture", "camera"), Id(1), Hash);
        internal SatelliteCadenceStorage Storage { get; }
        internal SatelliteCadenceHarness Harness { get; }
        internal SqliteCenteredViews Views { get; }
        internal Dictionary<int, ReconstructionDescriptor> Descriptors { get; } = [];
        internal Stamp ClosureObserved { get; private set; }
        internal CameraModuleConfig Configuration { get; } = new(new(35, -113, 0, "UTC"), new("VirtualSky"),
            new(new("cadence-fixture", Width, Height, 5.86, SensorColorMode.Mono, CameraPixelFormat.Mono16,
                SensorResponseMode.Monochrome), new("EquidistantFisheye", 0, 180, 0, LensKind.Fisheye,
                Width / 2d, Height / 2d, Height / 2d - 1), new(90, 0, 0), new(Interval, Exposure, Exposure, 1, 1)),
            new([]), "cadence-fixture");

        private Fixture()
        {
            _store = new(Options.Create(new CameraAgentHostOptions { RawIngressRoot = Root }), Clock,
                faultInjector: new ClosureCommitClock(Clock));
            Views = new(_store, Clock, NullLogger<SqliteCenteredViews>.Instance);
            Harness = new(Clock, Stream.RunId, associationRequired: true);
            Storage = new(Root);
        }

        internal static async Task<Fixture> CreateAsync(CancellationToken token)
        {
            var fixture = new Fixture();
            try
            {
                await fixture.Storage.InitializeAsync(token).ConfigureAwait(false);
                var journal = new SqliteRawCaptureJournal(Path.Combine(fixture.Root, "journal", "raw-ingress.db"), 1);
                await journal.InitializeAsync(token).ConfigureAwait(false);
                using var db = await fixture._store.OpenCenteredViewsAsync(token).ConfigureAwait(false);
                using var command = SatelliteCadenceStorage.Command(db, """
                    INSERT INTO centered_exposure_runs (run_id, agent_id, camera_id, snapshot_json, snapshot_sha256)
                    VALUES ($run, $agent, $camera, $snapshot, $sha);
                    """, ("$run", fixture.Stream.RunId.ToString("N")), ("$agent", fixture.Stream.Camera.AgentId),
                    ("$camera", fixture.Stream.Camera.CameraId), ("$snapshot", JsonSerializer.SerializeToUtf8Bytes(new { GraphRevisionId = Hash })),
                    ("$sha", Hash));
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        private static DateTimeOffset Start(int sequence) => Epoch + Interval * (sequence - 101);
        private void AdvanceTo(DateTimeOffset when) => Clock.Advance(when - Clock.GetUtcNow());

        internal async Task AdmitAsync(int sequence, CancellationToken token, int? streakRow = null)
        {
            var start = Start(sequence);
            AdvanceTo(start.AddSeconds(1));
            var timing = new CaptureAcquisitionTiming(start, start + Exposure, start + Exposure + Readout);
            var data = new byte[Width * Height * 2];
            if (streakRow is { } row)
            {
                for (var x = 16; x < 48; x++)
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((row * Width + x) * sizeof(ushort)), 40_000);
            }
            _original.Add(sequence, data);
            var frame = new CameraFrame(start, Width, Height, CameraPixelFormat.Mono16, data, new(Exposure, 1, 0), Width * 2)
            {
                Layout = new(Width, Height, Width * 2, CameraPixelFormat.Mono16, FrameByteOrder.LittleEndian, 16, 16,
                    FrameSamplePacking.ByteAligned, ColorFilterArrayPattern.None, 0, 65_535, data.Length)
            };
            var setpoint = new CaptureSetpoint(Exposure, 1, null, null);
            var submission = new CaptureLoopSubmission(new(start, Interval, CaptureMode.Still, setpoint),
                new(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false) { AcquisitionTiming = timing },
                start, Interval, Exposure + Readout);
            Harness.Arrived(Id(sequence), sequence, timing, data.Length, Harness.Now(), layout: frame.Layout);
            await SampleAsync(Phase.Capturing, 1, token).ConfigureAwait(false);
            await SampleAsync(Phase.Capturing, 0, token).ConfigureAwait(false);
            var descriptor = await Storage.AdmitAsync(Configuration, submission, Id(sequence), sequence, Harness.Now(), token).ConfigureAwait(false);
            Harness.Admitted(Id(sequence), descriptor.Artifact.ChecksumSha256, Harness.Now());
            Descriptors.Add(sequence, descriptor);
            var pin = new CenteredViewArtifact(Id(sequence + 2000), Hash, descriptor.Artifact.ChecksumSha256);
            _exposures[sequence] = new(new(new(Stream.Camera, Stream.RunId, Id(sequence)), descriptor,
                new(descriptor.Layout, Configuration.Rig.Orientation, Hash, "fixture-optics", null)), Id(sequence + 1000), pin);
            using var db = await _store.OpenCenteredViewsAsync(token).ConfigureAwait(false);
            using var attempt = SatelliteCadenceStorage.Command(db, """
                INSERT INTO centered_exposure_attempts (attempt_id, run_id, ordinal, capture_id, status)
                VALUES ($attempt, $run, $ordinal, $capture, 'observed');
                """, ("$attempt", Id(sequence + 3000).ToString("N")), ("$run", Stream.RunId.ToString("N")),
                ("$ordinal", sequence - 100), ("$capture", Id(sequence).ToString("N")));
            await attempt.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        internal Stamp Sentinel(int sequence)
        {
            var start = Start(sequence);
            AdvanceTo(start.AddSeconds(1));
            var at = Harness.Now();
            Harness.Arrived(Id(sequence), sequence, new(start, start + Exposure, start + Exposure + Readout), 2, at, sentinel: true);
            return at;
        }

        internal async Task DetectorAsync(int sequence, CausalState state, string reason, int candidates, CancellationToken token,
            string? extractionId = null)
        {
            var identity = extractionId ?? Id(sequence + 4000).ToString("N");
            _extractions[sequence] = identity;
            Harness.DetectorStarted(Id(sequence), Harness.Now());
            var receipt = await Storage.CommitDetectorAsync(sequence, new(state, reason, identity, candidates), token).ConfigureAwait(false);
            Harness.DetectorRead(Id(sequence), Descriptors[sequence].Artifact.ChecksumSha256,
                new(receipt.State, receipt.Reason, receipt.Identity, Harness.Now()), receipt.Candidates);
        }

        internal void Association(int sequence, CausalState state, string reason, string? identity = null) =>
            Harness.AssociationRead(Id(sequence), Descriptors[sequence].Artifact.ChecksumSha256, _extractions[sequence],
                new(state, reason, identity ?? Id(sequence + 5000).ToString("N"), Harness.Now()));

        internal async Task<CenteredWindowDisposition?> CloseAsync(int reference, CancellationToken token,
            int? rejected = null, bool waitForCutoff = false)
        {
            var expected = Start(reference);
            var deadline = expected.AddSeconds(12);
            var schedule = new CenteredWindowSchedule(Stream.Camera, Stream.RunId, Stream.GenerationId, expected,
                TimeSpan.FromMilliseconds(50), deadline, Hash, deadline.AddSeconds(15));
            ImmutableArray<CenteredWindowSlotTime> times = [.. Enumerable.Range(reference - 2, 5)
                .Select(seq => new CenteredWindowSlotTime(Start(seq), "fixed", seq < 101 ? "startup" : null))];
            var key = _exposures.GetValueOrDefault(reference)?.Input.Key;
            using (var db = await _store.OpenCenteredViewsAsync(token).ConfigureAwait(false))
            {
#pragma warning disable CA1849 // The centered store's helper takes a SqliteTransaction.
                using var transaction = db.BeginTransaction();
#pragma warning restore CA1849
                Assert.IsTrue(await SqliteCaptureProcessingStore.TrackCenteredWindowAsync(transaction,
                    new(schedule, times, ReferenceCapture: key), 8, token).ConfigureAwait(false));
                await transaction.CommitAsync(token).ConfigureAwait(false);
            }
            if (waitForCutoff && Clock.GetUtcNow() < deadline)
                AdvanceTo(deadline);
            var observations = times.Select((time, index) =>
            {
                var sequence = reference + index - 2;
                if (!_exposures.TryGetValue(sequence, out var exposure))
                    return new CenteredWindowSlotObservation(time);
                var template = CenteredWindowSchedulerTests.Exposure(sequence, (sequence - 101) * 5);
                var input = template.Input! with
                {
                    Key = exposure.Input.Key,
                    Timing = exposure.Input.Raw.Timing,
                    RawArtifactId = exposure.Input.Raw.Artifact.ArtifactId,
                    RawDescriptorSha256 = CaptureContractJson.ComputeDescriptorSha256(exposure.Input.Raw),
                    RawPayloadSha256 = exposure.Input.Raw.Artifact.ChecksumSha256,
                    AdmittedUtc = exposure.Input.Raw.Timing.DurableIngressUtc
                };
                var products = sequence == rejected
                    ? new CenteredWindowSlotProducts(template.Products!.LinearSettledUtc, LinearExposureDisposition.Failed,
                        null, null, null, "fixture.rejected-linear")
                    : template.Products! with
                    {
                        Linear = template.Products.Linear! with { Exposure = input.Key },
                        Measurement = Rebind(template.Products.Measurement!, input.Key),
                        Plate = Rebind(template.Products.Plate!, input.Key)
                    };
                return new CenteredWindowSlotObservation(time, input, products);
            }).ToImmutableArray();
            var result = await _store.TryCloseCenteredWindowAsync(schedule.Identity, new WindowJournal(Stream.GenerationId, key, observations), token)
                .ConfigureAwait(false);
            if (result is null)
                return null;
            var reopened = await _store.ReadCenteredWindowDispositionAsync(schedule.Identity, token).ConfigureAwait(false);
            Assert.AreEqual(result.Closure.Identity, reopened?.Closure.Identity);
            ClosureObserved = Harness.Now();
            return reopened;
        }

        private static CenteredWindowProductEvidence Rebind(CenteredWindowProductEvidence product, ExposureKey exposure) =>
            product with
            {
                Lookup = product.Lookup with
                {
                    Exposure = exposure,
                    Product = product.Lookup.Product is { } pin ? pin with { Exposure = exposure } : null
                }
            };

        internal Task<CenteredView> PublishSingleAsync(int reference, CancellationToken token) =>
            PublishViewAsync(reference, [reference], null, [], token);

        internal async Task<CenteredView> PublishStackAsync(int reference, int[] members, CancellationToken token, bool waitForCutoff = false)
        {
            var closed = await CloseAsync(reference, token, waitForCutoff: waitForCutoff).ConfigureAwait(false);
            Assert.IsNotNull(closed);
            var kind = new CenteredViewLayerKey("predicted-satellites", CenteredViewLayerScope.Contributor, Id(105));
            var layers = reference == 103
                ? new Dictionary<CenteredViewLayerKey, TimeSpan> { [kind] = LayerBudget }
                : new Dictionary<CenteredViewLayerKey, TimeSpan>();
            Harness.Closed(closed.Closure, Observation.At(ClosureObserved), BaseBudget, layers);
            Clock.Advance(TimeSpan.FromMilliseconds(200));
            var view = await PublishViewAsync(reference, members, closed.Closure,
                [.. layers.Keys.Select(key => new CenteredViewLayer(key, 0, null, null, CenteredViewReadiness.Waiting, "optional-pending", null))], token)
                .ConfigureAwait(false);
            await Views.CheckpointWindowAsync(closed.Closure.Schedule.Identity, view.Base.BaseId, null, null, token).ConfigureAwait(false);
            _stacks[reference] = view;
            return view;
        }

        private async Task<CenteredView> PublishViewAsync(int reference, int[] members, CenteredWindowClosure? closure,
            IReadOnlyList<CenteredViewLayer> layers, CancellationToken token)
        {
            var jpeg = JpegImageCodec.EncodeMono8ToJpeg(Width, Height, new byte[Width * Height], cancellationToken: token);
            var preview = await Storage.CommitProductAsync(jpeg, token).ConfigureAwait(false);
            var definition = new CenteredViewBaseDefinition(Stream, _exposures[reference], reference,
                closure is null ? CenteredViewKind.Single : CenteredViewKind.Stack,
                _exposures[reference].Linear!,
                new(new(preview.ArtifactId, preview.IdentitySha256, "image/jpeg", new(Width, Height, Hash, Hash)),
                    preview.PayloadSha256, RecipeIdentityDescriptor.Create("cadence-preview", "1.0.0", "cadence-v1", Empty),
                    "JPEG", "jpeg-v1", new(Width, Height, 0, 0, Width, Height, Width, Height))
                {
                    Source = closure is null ? CenteredViewImageSource.QualifiedLinear : CenteredViewImageSource.RegisteredLinear,
                    LinearDisposition = LinearExposureDisposition.QualifiedNormalizationOnly
                },
                members.Select(seq => new CenteredViewContributor(_exposures[seq], seq == reference ? "ReferenceIdentity" : "FixtureRegistration",
                    JsonSerializer.SerializeToElement(new { method = "identity" }))).ToArray(),
                closure is null ? null : new CenteredViewArtifact(Id(reference + 6000), closure.Identity, closure.Identity))
            {
                Window = closure is null ? null : new(closure.Schedule.Identity, closure.Identity, Hash)
                {
                    DeadlineUtc = closure.Schedule.DeadlineUtc,
                    EvidenceCutoffUtc = closure.EvidenceCutoffUtc,
                    Slots = closure.Slots.Select(slot => new CenteredViewWindowSlot(slot.Offset, slot.Time.ExpectedStartUtc,
                        slot.Input?.Key.CaptureId, slot.Input?.Timing.ExposureStartedUtc, slot.Input?.Timing.ExposureEndedUtc,
                        slot.State.ToString(), (members.Contains(reference + slot.Offset) ? CenteredRegistrationReason.Contributed :
                        slot.Input is null ? CenteredRegistrationReason.MissingSlot : CenteredRegistrationReason.RegistrationRejected).ToString(),
                        slot.Reason)).ToArray()
                }
            };
            var published = await Views.RegisterBaseAsync(definition, layers, token).ConfigureAwait(false);
            return await ObserveViewAsync(published, null, token).ConfigureAwait(false);
        }

        internal async Task PublishDelayedLayerAsync(int reference, int contributor, CancellationToken token, Stamp? previousRead = null)
        {
            var stack = _stacks[reference];
            var key = new CenteredViewLayerKey("predicted-satellites", CenteredViewLayerScope.Contributor, Id(contributor));
            var payload = PresentationLayerPayloadJson.Create(Hash, Width, Height, segments:
                [new(new(15, 20), new(38, 24), 1, new(255, 200, 0))]);
            var bytes = PresentationLayerPayloadJson.Serialize(payload);
            var pin = await Storage.CommitProductAsync(bytes, token).ConfigureAwait(false);
            var drawable = LayeredPresentationJson.CreateLayer(key.Kind,
                new(pin.ArtifactId, pin.IdentitySha256, "application/json", stack.Base.Definition.Preview.Product.Compatibility),
                null, PresentationCoordinateSpace.ScenePixels, "renderer-v1", "style-v1", 400, PresentationBlendMode.Normal,
                1_000_000, enabledByDefault: false, default);
            var view = await Views.PublishLayerAsync(stack.Base.BaseId,
                new(key, 1, pin, Descriptors[contributor].Timing.ExposureEndedUtc, CenteredViewReadiness.Ready, null, drawable), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(view);
            await ObserveViewAsync(view, previousRead, token).ConfigureAwait(false);
        }

        private async Task<CenteredView> ObserveViewAsync(CenteredView view, Stamp? previousRead, CancellationToken token)
        {
            var read = await Views.ReadRevisionAsync(view.Base.BaseId, view.Revision.RevisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(read);
            var preview = read.Base.Definition.Preview;
            var jpeg = await Storage.ReadProductAsync(preview.Product.ArtifactId, preview.PayloadSha256, token).ConfigureAwait(false);
            Assert.AreEqual(Width, JpegImageCodec.InspectJpeg(jpeg).Width);
            foreach (var layer in read.Revision.Layers.Where(layer => layer.Drawable is not null))
                _ = await Storage.ReadProductAsync(layer.Evidence!.ArtifactId, layer.Evidence.PayloadSha256, token).ConfigureAwait(false);
            var now = Harness.Now();
            Harness.ViewRead(read, new(previousRead ?? now, now));
            return read;
        }

        internal async Task ReadLiveAsync(int head, CancellationToken token)
        {
            var candidate = await Views.ReadLiveCandidateAsync(Stream, token).ConfigureAwait(false);
            Assert.IsNotNull(candidate);
            _ = await Views.SelectLiveAsync(Stream, candidate, token).ConfigureAwait(false);
            var reopened = await Views.ReadCurrentAsync(Stream, token).ConfigureAwait(false);
            Assert.IsNotNull(reopened);
            Harness.LiveRead(Id(head), reopened, Observation.At(Harness.Now()));
        }

        internal async Task SampleAsync(Phase phase, int buffer, CancellationToken token, bool association = false)
        {
            var now = Harness.Now();
            var lanes = new List<Lane> { await Storage.ReadDetectorLaneAsync(now, token).ConfigureAwait(false) };
            if (association)
                lanes.Add(await SatelliteCadenceStorage.ReadAssociationLaneAsync(Root, now, token).ConfigureAwait(false));
            Harness.Sample(now, phase, buffer, buffer * Width * Height * 2, lanes, new(0, 0, 0, Storage.Io));
        }

        internal Report Report() => Harness.Build(Harness.Now(), Harness.Now(), TimeSpan.FromSeconds(2));

        internal async Task AssertRetainedRawAsync(CancellationToken token)
        {
            var reopened = new SatelliteCadenceStorage(Root);
            foreach (var (sequence, bytes) in _original)
            {
                var raw = (await reopened.ReadCausalWindowAsync(sequence, token).ConfigureAwait(false))[^1];
                Assert.AreEqual(Id(sequence), raw.Descriptor.Capture.CaptureId);
                CollectionAssert.AreEqual(bytes, raw.Pixels);
            }
        }

        public void Dispose()
        {
            _store.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
