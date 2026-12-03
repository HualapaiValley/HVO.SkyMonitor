using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal sealed class SatelliteCadenceHarness(TimeProvider clock, Guid runId, bool associationRequired)
{
    internal static readonly JsonSerializerOptions EvidenceJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly long _origin = clock.GetTimestamp();
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Capture> _captures = [];
    private readonly List<Capture> _arrivals = [];
    private readonly Dictionary<WindowKey, ClosedWindow> _windows = [];
    private readonly Dictionary<string, List<Revision>> _bases = new(StringComparer.Ordinal);
    private readonly List<LiveIssue> _live = [];
    private readonly List<BacklogSample> _backlog = [];

    internal Stamp Now() => new(clock.GetElapsedTime(_origin, clock.GetTimestamp()).Ticks, clock.GetUtcNow());

    // Take the stamp immediately after CaptureAsync returns. Descriptor construction, hashing and
    // waiting for a buffer slot all belong on the measured side of this boundary.
    internal void Arrived(Guid captureId, long sequence, CaptureAcquisitionTiming timing, int bytes, Stamp at,
        bool sentinel = false, bool warmup = false, FrameLayoutDescriptor? layout = null)
    {
        lock (_gate)
        {
            if (bytes <= 0 || timing.ExposureStartedUtc > timing.ExposureEndedUtc ||
                timing.ExposureEndedUtc > timing.ReadoutCompletedUtc ||
                _arrivals.Count > 0 && (_arrivals[^1].Sentinel || at.Ticks < _arrivals[^1].At.Ticks))
                throw new InvalidDataException("Invalid completed-image arrival.");
            var capture = new Capture(captureId, sequence, timing, bytes, at, sentinel, warmup, layout);
            _captures.Add(captureId, capture);
            _arrivals.Add(capture);
        }
    }

    internal void Admitted(Guid captureId, string rawSha256, Stamp at)
    {
        lock (_gate)
        {
            var capture = _captures[captureId];
            if (capture.Admitted is not null || at.Ticks < capture.At.Ticks)
                throw new InvalidDataException("Invalid durable admission time.");
            capture.Admitted = at;
            capture.RawSha256 = rawSha256;
        }
    }

    internal void DetectorStarted(Guid captureId, Stamp at)
    {
        lock (_gate)
        {
            var capture = _captures[captureId];
            if (capture.Admitted is not { } admission || at.Ticks < admission.Ticks || capture.DetectorStart is not null)
                throw new InvalidDataException("Detector work must follow committed admission.");
            capture.DetectorStart = at;
        }
    }

    internal void DetectorRead(Guid captureId, string rawSha256, Receipt receipt, int candidates)
    {
        lock (_gate)
        {
            var capture = RequireRaw(captureId, rawSha256, receipt.Retrieved);
            if (capture.DetectorStart is not { } start || receipt.Retrieved.Ticks < start.Ticks ||
                capture.Detector is not null || candidates < 0)
                throw new InvalidDataException("Invalid durable causal detector outcome.");
            capture.Detector = receipt;
            capture.Candidates = candidates;
        }
    }

    internal void AssociationRead(Guid captureId, string rawSha256, string extractionId, Receipt receipt)
    {
        lock (_gate)
        {
            var capture = RequireRaw(captureId, rawSha256, receipt.Retrieved);
            if (capture.Detector is not { State: CausalState.Published } detector ||
                detector.Identity != extractionId || detector.Retrieved.Ticks > receipt.Retrieved.Ticks ||
                capture.Candidates == 0 || capture.Association is not null)
                throw new InvalidDataException("Association must bind to this capture's original causal extraction.");
            capture.Association = receipt;
        }
    }

    private Capture RequireRaw(Guid captureId, string rawSha256, Stamp at)
    {
        var capture = _captures[captureId];
        if (capture.RawSha256 != rawSha256 || capture.Admitted is not { } admitted || at.Ticks < admitted.Ticks)
            throw new InvalidDataException("Causal evidence differs from the admitted raw capture.");
        return capture;
    }

    internal WindowKey Closed(CenteredWindowClosure closure, Observation committed, TimeSpan baseBudget,
        IReadOnlyDictionary<CenteredViewLayerKey, TimeSpan> layerBudgets)
    {
        lock (_gate)
        {
            if (closure.Schedule.RunId != runId)
                throw new InvalidDataException("Window closure belongs to another run.");
            var key = new WindowKey(runId, closure.Center.Input?.Key.CaptureId, closure.Identity);
            _windows.Add(key, new(closure, committed, baseBudget, layerBudgets));
            return key;
        }
    }

    // Observe only after reopening the exact revision and the required preview/layer evidence.
    internal void ViewRead(CenteredView view, Observation available)
    {
        lock (_gate)
        {
            if (view.Base.Definition.Stream.RunId != runId || view.Base.BaseId != view.Revision.BaseId)
                throw new InvalidDataException("Revision belongs to another base or run.");
            if (!_bases.TryGetValue(view.Base.BaseId, out var revisions))
                _bases.Add(view.Base.BaseId, revisions = []);
            if (revisions.Any(revision => revision.View.Revision.RevisionId == view.Revision.RevisionId))
                return;
            revisions.Add(new(view, available));
        }
    }

    internal void FallbackRead(WindowKey key, string baseId, Observation settled)
    {
        lock (_gate)
        {
            var window = _windows[key];
            var definition = _bases[baseId][0].View.Base.Definition;
            if (definition.Kind != CenteredViewKind.Single || definition.Reference.Capture.CaptureId != key.ReferenceCaptureId)
                throw new InvalidDataException("Fallback must be the single for the frozen reference.");
            window.Fallback = new(baseId, settled);
        }
    }

    internal void LiveRead(Guid acquisitionHead, CenteredViewCurrent current, Observation issued)
    {
        lock (_gate)
        {
            var view = current.View;
            var reference = view.Base.Definition.Reference.Capture.CaptureId;
            if (view.Base.Definition.Stream.RunId != runId || view.Revision.RevisionId != current.Interval.RevisionId ||
                view.Base.BaseId != current.Interval.BaseId)
                throw new InvalidDataException("Live issuance differs from the reopened view.");
            var headIndex = _arrivals.IndexOf(_captures[acquisitionHead]);
            var referenceIndex = _arrivals.IndexOf(_captures[reference]);
            if (headIndex < referenceIndex)
                throw new InvalidDataException("Live reference cannot be newer than acquisition.");
            _live.Add(new(acquisitionHead, reference, view.Base.BaseId, view.Revision.RevisionId, view.Base.Definition.Kind,
                current.Interval.StartedOrder, current.Interval.StartedUtc, issued, headIndex - referenceIndex,
                Milliseconds(_captures[acquisitionHead].At.Ticks - _captures[reference].At.Ticks)));
        }
    }

    internal void Sample(Stamp at, Phase phase, int acquisitionBuffer, long acquisitionBufferBytes,
        IReadOnlyList<Lane> durable, Resources resources)
    {
        lock (_gate)
        {
            var waiting = _arrivals.Where(capture => !capture.Sentinel && capture.At.Ticks <= at.Ticks &&
                (capture.Admitted is null || capture.Admitted.Value.Ticks > at.Ticks)).ToArray();
            _backlog.Add(new(at, phase, waiting.Length, waiting.Sum(static capture => (long)capture.Bytes),
                waiting.Length == 0 ? 0 : Milliseconds(at.Ticks - waiting[0].At.Ticks), acquisitionBuffer,
                acquisitionBufferBytes, durable, resources));
        }
    }

    internal Report Build(Stamp captureStopped, Stamp finished, TimeSpan drainBudget)
    {
        lock (_gate)
        {
            var frames = _arrivals.Select((capture, index) => Score(capture, index)).ToArray();
            var measured = frames.Where(static frame => !frame.Sentinel && !frame.Warmup).ToArray();
            var samples = _backlog.OrderBy(static sample => sample.At.Ticks).ToArray();
            var windows = _windows.Select(pair => Score(pair.Key, pair.Value)).ToArray();
            var published = measured.Count(static frame => frame.State == CausalState.Published);
            var publishedDuringCapture = measured.Count(frame => frame.PublishedAt is { } publishedAt &&
                publishedAt.Ticks < captureStopped.Ticks);
            var elapsed = measured.Length == 0 ? 0 : Milliseconds(captureStopped.Ticks - measured[0].Arrived.Ticks) / 1000;
            var total = measured.Length == 0 ? 0 : Milliseconds(finished.Ticks - measured[0].Arrived.Ticks) / 1000;
            var drainElapsed = Milliseconds(finished.Ticks - captureStopped.Ticks);
            var drained = samples.LastOrDefault() is { } last && last.At.Ticks >= captureStopped.Ticks &&
                last.AwaitingAdmission == 0 && last.AcquisitionBuffer == 0 && last.Durable.All(static lane => lane.Pending == 0);
            var acquisition = samples.Where(static sample => sample.Phase == Phase.Capturing).ToArray();
            return new(runId, associationRequired, frames, windows, [.. _live], samples,
                new(measured.Length, published, publishedDuringCapture, elapsed > 0 ? measured.Length / elapsed : null,
                    elapsed > 0 ? publishedDuringCapture / elapsed : null, total > 0 ? published / total : null,
                    elapsed > 0 ? measured.Sum(static frame => (long)frame.RawBytes) / elapsed : null,
                    new(captureStopped, finished, drainElapsed, drainBudget.TotalMilliseconds, drained,
                        drained && drainElapsed <= drainBudget.TotalMilliseconds),
                    Describe(measured.Select(static frame => frame.AvailableToPublicationMilliseconds)),
                    Describe(measured.Select(static frame => frame.NextArrivalMilliseconds)),
                    Describe(windows.Select(static window => window.BaseLatency?.MaximumMilliseconds)),
                    Describe(windows.SelectMany(static window => window.Layers).Select(static layer => layer.Latency?.MaximumMilliseconds)),
                    Describe(acquisition.Select(static sample => (double?)sample.AwaitingAdmission)),
                    Describe(acquisition.Select(static sample => (double?)sample.AwaitingAdmissionBytes)),
                    Describe(acquisition.Select(static sample => (double?)sample.AwaitingAdmissionOldestMilliseconds)),
                    Describe(acquisition.Select(static sample => (double?)sample.AcquisitionBuffer)),
                    Describe(acquisition.Select(static sample => (double?)sample.AcquisitionBufferBytes)),
                    Describe(samples.Select(static sample => (double?)sample.Resources.WorkingSetBytes)),
                    acquisition.SelectMany(static sample => sample.Durable).GroupBy(static lane => lane.Name)
                        .Select(group => new LanePeak(group.Key, group.Count(), group.Max(static lane => lane.Pending),
                            group.Max(static lane => lane.Bytes), group.Max(static lane => lane.OldestMilliseconds))).ToArray()));
        }
    }

    private FrameOutcome Score(Capture capture, int index)
    {
        var successor = index + 1 < _arrivals.Count ? _arrivals[index + 1].At : (Stamp?)null;
        var lastRequired = capture.Detector;
        if (associationRequired && capture.Detector is { State: CausalState.Published } && capture.Candidates > 0)
            lastRequired = capture.Association;
        var state = lastRequired?.State ?? CausalState.Missing;
        var complete = state == CausalState.Published ? lastRequired!.Retrieved : (Stamp?)null;
        var score = successor is null || capture.Warmup || capture.Sentinel ? Deadline.Unscored :
            complete is null ? Deadline.Missed :
            complete.Value.Ticks < successor.Value.Ticks ? Deadline.OnTime : Deadline.Late;
        return new(runId, capture.Id, capture.Sequence, capture.Sentinel, capture.Warmup, capture.Timing, capture.At, successor,
            capture.Bytes, capture.Layout, capture.RawSha256, capture.Admitted, capture.DetectorStart, capture.Candidates,
            capture.Detector, capture.Association, state, score, complete,
            (capture.Timing.ExposureEndedUtc - capture.Timing.ExposureStartedUtc).TotalMilliseconds,
            (capture.Timing.ReadoutCompletedUtc - capture.Timing.ExposureEndedUtc).TotalMilliseconds,
            Since(capture.At, successor), Since(capture.At, complete),
            Since(capture.At, capture.Admitted), capture.Admitted is { } admission ? Since(admission, capture.DetectorStart) : null);
    }

    private WindowOutcome Score(WindowKey key, ClosedWindow window)
    {
        var closure = window.Closure;
        var candidates = _bases.Values.Where(revisions =>
        {
            var definition = revisions[0].View.Base.Definition;
            return definition.Reference.Capture.CaptureId == key.ReferenceCaptureId &&
                definition.Window?.ClosureIdentitySha256 == key.ClosureId &&
                definition.Window.ScheduleIdentitySha256 == closure.Schedule.Identity &&
                definition.RecomputedFromBaseId is null;
        });
        var revisions = (window.Fallback is { } fallback ? _bases[fallback.BaseId] : candidates.SingleOrDefault())?
            .OrderBy(static revision => revision.View.Revision.Order).ToArray() ?? [];
        var first = revisions.FirstOrDefault();
        var definition = first?.View.Base.Definition;
        var baseId = first?.View.Base.BaseId;
        var contributors = definition?.Contributors.Select(static member => member.Exposure.Capture.CaptureId).ToArray() ?? [];
        var slots = closure.Slots.Select(slot =>
        {
            var capture = slot.Input?.Key.CaptureId;
            var contributed = capture is { } id && contributors.Contains(id);
            var registered = definition?.Window?.Slots.Single(member => member.Offset == slot.Offset);
            if (registered is not null && (registered.CaptureId != capture ||
                registered.ExpectedStartUtc != slot.Time.ExpectedStartUtc ||
                contributed != (registered.RegistrationOutcome == nameof(CenteredRegistrationReason.Contributed))))
                throw new InvalidDataException("Published registration membership differs from the frozen window.");
            return new SlotOutcome(slot.Offset, slot.Time.ExpectedStartUtc, capture, slot.State, slot.Reason,
                registered?.RegistrationOutcome, contributed);
        }).ToArray();
        if (contributors.Any(id => !slots.Any(slot => slot.CaptureId == id &&
                (definition!.Kind == CenteredViewKind.Single && slot.Offset == 0 || slot.ClosureState == CenteredWindowSlotState.Eligible))))
            throw new InvalidDataException("A published contributor did not belong to the frozen window.");
        var baseLatency = Measure(window.Committed, first?.Available, window.BaseBudget);
        var live = _live.Where(issue => issue.BaseId == baseId).OrderBy(static issue => issue.Order)
            .DistinctBy(static issue => issue.Order).ToArray();
        var layerKeys = window.LayerBudgets.Keys.Concat(revisions.SelectMany(static revision => revision.View.Revision.Layers)
            .Select(static layer => layer.Key)).Distinct();
        var layers = layerKeys.Select(layerKey =>
        {
            var drawable = Array.Find(revisions, revision => revision.View.Revision.Layers.Any(layer => layer.Key == layerKey && layer.Drawable is not null));
            var issued = Array.Find(live, issue => revisions.Any(revision => revision.View.Revision.RevisionId == issue.RevisionId &&
                revision.View.Revision.Layers.Any(layer => layer.Key == layerKey && layer.Drawable is not null)));
            var latest = revisions.LastOrDefault()?.View.Revision.Layers.SingleOrDefault(layer => layer.Key == layerKey);
            var budget = window.LayerBudgets.TryGetValue(layerKey, out var declared) ? declared : (TimeSpan?)null;
            return new LayerOutcome(layerKey, drawable?.View.Revision.RevisionId, drawable?.Available, issued?.RevisionId,
                issued?.Observed, latest?.Readiness, latest?.Reason, Measure(window.Committed, drawable?.Available, budget));
        }).ToArray();
        var archiveBoundary = live.LastOrDefault()?.Order ?? first?.View.Revision.Order;
        var archiveEnrichments = archiveBoundary is { } lastOrder
            ? revisions.Where(revision => revision.View.Revision.Order > lastOrder)
                .Select(static revision => revision.View.Revision.RevisionId).ToArray()
            : [];
        return new(key, closure.Schedule.Identity, closure.Schedule.DeadlineUtc, closure.EvidenceCutoffUtc, window.Committed,
            baseId, first?.View.Revision.RevisionId, definition?.Kind, first?.Available, baseLatency,
            first is not null && window.Fallback is not null && first.Available.Latest.Ticks <= window.Committed.Earliest.Ticks,
            window.Fallback, live.FirstOrDefault(), archiveEnrichments, contributors, slots, layers);
    }

    private static Latency? Measure(Observation start, Observation? observed, TimeSpan? budget)
    {
        if (observed is not { } finish)
            return budget is { } missing ? new(null, null, missing.TotalMilliseconds, BudgetResult.Missing) : null;
        var minimum = Math.Max(0, finish.Earliest.Ticks - start.Latest.Ticks);
        var maximum = Math.Max(0, finish.Latest.Ticks - start.Earliest.Ticks);
        var status = budget is not { } limit ? BudgetResult.Unbudgeted :
            maximum <= limit.Ticks ? BudgetResult.OnTime :
            minimum > limit.Ticks ? BudgetResult.Late : BudgetResult.Uncertain;
        return new(Milliseconds(minimum), Milliseconds(maximum), budget?.TotalMilliseconds, status);
    }

    private static double? Since(Stamp first, Stamp? end) => end is { } stamp ? Milliseconds(stamp.Ticks - first.Ticks) : null;
    private static double Milliseconds(long ticks) => TimeSpan.FromTicks(ticks).TotalMilliseconds;

    private static SampleSummary Describe(IEnumerable<double?> values)
    {
        var samples = values.OfType<double>().ToArray();
        return new(samples.Length, samples.Length == 0 ? null : samples.Max());
    }

    internal enum CausalState { Published, Missing, Dropped, Failed, Incomplete }
    internal enum Deadline { OnTime, Late, Missed, Unscored }
    internal enum BudgetResult { OnTime, Late, Uncertain, Missing, Unbudgeted }
    internal enum Phase { Warmup, Capturing, Draining }

    internal readonly record struct Stamp(long Ticks, DateTimeOffset Utc);
    internal readonly record struct Observation
    {
        public Observation(Stamp earliest, Stamp latest)
        {
            if (latest.Ticks < earliest.Ticks)
                throw new ArgumentException("Observation bounds are reversed.", nameof(latest));
            Earliest = earliest;
            Latest = latest;
        }

        public Stamp Earliest { get; }
        public Stamp Latest { get; }
        public static Observation At(Stamp time) => new(time, time);
    }

    internal sealed record Receipt(CausalState State, string Reason, string Identity, Stamp Retrieved,
        string? RenderSha256 = null, string? CalibrationSha256 = null, int? PredictedTracks = null);
    internal sealed record FrameOutcome(Guid RunId, Guid CaptureId, long Sequence, bool Sentinel, bool Warmup, CaptureAcquisitionTiming DeviceTiming,
        Stamp Arrived, Stamp? NextArrival, int RawBytes, FrameLayoutDescriptor? Layout, string? RawSha256, Stamp? Admitted, Stamp? DetectorStarted,
        int Candidates, Receipt? Detector, Receipt? Association, CausalState State, Deadline Deadline, Stamp? PublishedAt,
        double ExposureMilliseconds, double ReadoutMilliseconds, double? NextArrivalMilliseconds,
        double? AvailableToPublicationMilliseconds, double? AdmissionMilliseconds, double? DetectorQueueMilliseconds);
    internal sealed record WindowKey(Guid RunId, Guid? ReferenceCaptureId, string ClosureId);
    internal sealed record Latency(double? MinimumMilliseconds, double? MaximumMilliseconds, double? BudgetMilliseconds, BudgetResult Result);
    internal sealed record SlotOutcome(int Offset, DateTimeOffset ExpectedStartUtc, Guid? CaptureId, CenteredWindowSlotState ClosureState,
        string? ClosureReason, string? RegistrationOutcome, bool Contributed);
    internal sealed record LayerOutcome(CenteredViewLayerKey Key, string? FirstDrawableRevision, Observation? FirstDrawable,
        string? FirstLiveRevision, Observation? FirstLiveIssuance, CenteredViewReadiness? LatestReadiness, string? LatestReason, Latency? Latency);
    internal sealed record WindowOutcome(WindowKey Key, string ScheduleId, DateTimeOffset DeadlineUtc, DateTimeOffset EvidenceCutoffUtc,
        Observation ClosureCommit, string? BaseId, string? FirstRevisionId, CenteredViewKind? BaseKind, Observation? FirstBase,
        Latency? BaseLatency, bool AlreadyVisibleSingle, Fallback? SingleFallback, LiveIssue? FirstLiveIssue,
        IReadOnlyList<string> ArchiveEnrichmentRevisions, IReadOnlyList<Guid> Contributors, IReadOnlyList<SlotOutcome> Slots,
        IReadOnlyList<LayerOutcome> Layers);
    internal sealed record LiveIssue(Guid AcquisitionHead, Guid ReferenceCapture, string BaseId, string RevisionId,
        CenteredViewKind Kind, long Order, DateTimeOffset IssuedUtc, Observation Observed, int ExposureLag, double ArrivalLagMilliseconds);
    internal sealed record Lane(string Name, long Pending, long Bytes, double? OldestMilliseconds);
    internal sealed record IoCounters(long ReadOperations, long WriteOperations, long ReadBytes, long WrittenBytes);
    internal sealed record Resources(double CpuMilliseconds, long AllocatedBytes, long WorkingSetBytes, IoCounters? LogicalIo)
    {
        internal static Resources Read(Process process, IoCounters? logicalIo)
        {
            process.Refresh();
            return new(process.TotalProcessorTime.TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: false), process.WorkingSet64, logicalIo);
        }
    }
    internal sealed record BacklogSample(Stamp At, Phase Phase, int AwaitingAdmission, long AwaitingAdmissionBytes,
        double AwaitingAdmissionOldestMilliseconds, int AcquisitionBuffer, long AcquisitionBufferBytes, IReadOnlyList<Lane> Durable,
        Resources Resources);
    internal sealed record SampleSummary(int SampleCount, double? Maximum);
    internal sealed record LanePeak(string Name, int SampleCount, long MaxPending, long MaxBytes, double? OldestMilliseconds);
    internal sealed record Drain(Stamp Start, Stamp End, double ElapsedMilliseconds, double BudgetMilliseconds, bool Empty, bool WithinBudget);
    internal sealed record Summary(int Frames, int Published, int PublishedDuringCapture, double? ArrivalsPerSecond,
        double? PublishedPerSecondDuringCapture, double? PublishedPerSecond,
        double? RawBytesPerSecond, Drain Drain, SampleSummary CausalLatencyMilliseconds, SampleSummary ArrivalIntervalMilliseconds,
        SampleSummary CenteredBaseUpperMilliseconds, SampleSummary CenteredLayerUpperMilliseconds,
        SampleSummary AwaitingAdmission, SampleSummary AwaitingAdmissionBytes, SampleSummary AwaitingAdmissionOldestMilliseconds,
        SampleSummary AcquisitionBuffer, SampleSummary AcquisitionBufferBytes, SampleSummary WorkingSetBytes, IReadOnlyList<LanePeak> LanePeaks);
    internal sealed record Report(Guid RunId, bool AssociationRequired, IReadOnlyList<FrameOutcome> Frames, IReadOnlyList<WindowOutcome> Windows,
        IReadOnlyList<LiveIssue> Live, IReadOnlyList<BacklogSample> Backlog, Summary Summary);
    internal sealed record Fallback(string BaseId, Observation Settled);

    private sealed record Revision(CenteredView View, Observation Available);
    private sealed record ClosedWindow(CenteredWindowClosure Closure, Observation Committed, TimeSpan BaseBudget,
        IReadOnlyDictionary<CenteredViewLayerKey, TimeSpan> LayerBudgets)
    {
        internal Fallback? Fallback { get; set; }
    }
    private sealed record Capture(Guid Id, long Sequence, CaptureAcquisitionTiming Timing, int Bytes, Stamp At, bool Sentinel, bool Warmup,
        FrameLayoutDescriptor? Layout)
    {
        internal string? RawSha256 { get; set; }
        internal Stamp? Admitted { get; set; }
        internal Stamp? DetectorStart { get; set; }
        internal int Candidates { get; set; }
        internal Receipt? Detector { get; set; }
        internal Receipt? Association { get; set; }
    }
}

// Portable admission and output custody for the software workload. Production Silo and its device
// barriers are deliberately outside this fixture. The detector reads back the actual admitted bytes.
internal sealed class SatelliteCadenceStorage(string root)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(root, "cadence.db"),
        Pooling = false,
        DefaultTimeout = 2
    }.ToString();

    private long _readOperations;
    private long _writeOperations;
    private long _readBytes;
    private long _writtenBytes;

    internal async Task InitializeAsync(CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE captures (
                sequence INTEGER PRIMARY KEY, descriptor BLOB NOT NULL, pixels BLOB NOT NULL,
                admitted_ticks INTEGER NOT NULL, detector BLOB);
            CREATE TABLE products (identity TEXT PRIMARY KEY, payload BLOB NOT NULL);
            CREATE TABLE contention (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);
            """);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal async Task<ReconstructionDescriptor> AdmitAsync(CameraModuleConfig config, CaptureLoopSubmission submission,
        Guid id, long sequence, SatelliteCadenceHarness.Stamp admission, CancellationToken token)
    {
        var pixels = submission.Result.Frame!.PixelData;
        var checksum = PayloadChecksum.ComputeSha256(pixels.Span);
        var descriptor = RawCaptureDescriptorFactory.Create(config, submission,
            new(config.AgentId ?? throw new InvalidDataException("The workload must name an agent."),
                sequence, id, RawCaptureDescriptorFactory.CreateRawArtifactId(id)), checksum, admission.Utc);
        var descriptorBytes = JsonSerializer.SerializeToUtf8Bytes(descriptor, SatelliteCadenceHarness.EvidenceJson);
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db,
            "INSERT INTO captures(sequence, descriptor, pixels, admitted_ticks) VALUES ($sequence, $descriptor, $pixels, $ticks);",
            ("$sequence", sequence), ("$descriptor", descriptorBytes), ("$pixels", pixels.ToArray()), ("$ticks", admission.Ticks));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        Wrote(descriptorBytes.LongLength + pixels.Length);
        return descriptor;
    }

    internal async Task<Raw[]> ReadCausalWindowAsync(long sequence, CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var query = Command(db, """
            SELECT descriptor, pixels FROM captures WHERE sequence BETWEEN $first AND $last ORDER BY sequence;
            """, ("$first", sequence - 2), ("$last", sequence));
        using var rows = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        var frames = new List<Raw>(3);
        while (await rows.ReadAsync(token).ConfigureAwait(false))
        {
            var descriptorBytes = await rows.GetFieldValueAsync<byte[]>(0, token).ConfigureAwait(false);
            var pixels = await rows.GetFieldValueAsync<byte[]>(1, token).ConfigureAwait(false);
            Read(descriptorBytes.LongLength + pixels.LongLength);
            var descriptor = JsonSerializer.Deserialize<ReconstructionDescriptor>(descriptorBytes, SatelliteCadenceHarness.EvidenceJson)
                ?? throw new InvalidDataException("Missing retained raw descriptor.");
            if (PayloadChecksum.ComputeSha256(pixels) != descriptor.Artifact.ChecksumSha256)
                throw new InvalidDataException("Retained raw checksum differs from admission.");
            frames.Add(new(descriptor, pixels));
        }
        return [.. frames];
    }

    internal async Task<DetectorOutcome> CommitDetectorAsync(long sequence, DetectorOutcome result, CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, SatelliteCadenceHarness.EvidenceJson);
        using (var write = Command(db, "UPDATE captures SET detector = $value WHERE sequence = $sequence AND detector IS NULL;",
            ("$value", bytes), ("$sequence", sequence)))
        {
            if (await write.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                throw new InvalidDataException("Expected one pending detector outcome.");
            Wrote(bytes.LongLength);
        }
        using var read = Command(db, "SELECT detector FROM captures WHERE sequence = $sequence;", ("$sequence", sequence));
        var reopened = (byte[])(await read.ExecuteScalarAsync(token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing committed detector outcome."));
        Read(reopened.LongLength);
        return JsonSerializer.Deserialize<DetectorOutcome>(reopened, SatelliteCadenceHarness.EvidenceJson)!;
    }

    internal async Task<CenteredViewArtifact> CommitProductAsync(byte[] payload, CancellationToken token)
    {
        var checksum = PayloadChecksum.ComputeSha256(payload);
        var id = ProcessingIdentity.CreateArtifactId(checksum);
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, "INSERT OR IGNORE INTO products VALUES ($id, $payload);",
            ("$id", id.ToString("N")), ("$payload", payload));
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1)
            Wrote(payload.LongLength);
        return new(id, checksum, checksum);
    }

    internal async Task ApplyStorageContentionAsync(byte[] payload, CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, """
            INSERT INTO contention VALUES (1, $payload);
            DELETE FROM contention WHERE id = 1;
            PRAGMA wal_checkpoint(PASSIVE);
            """, ("$payload", payload));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        Wrote(payload.LongLength);
    }

    internal async Task<byte[]> ReadProductAsync(Guid id, string sha256, CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, "SELECT payload FROM products WHERE identity = $id;", ("$id", id.ToString("N")));
        var payload = (byte[]?)await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (payload is null || PayloadChecksum.ComputeSha256(payload) != sha256)
            throw new InvalidDataException("Presentation payload is absent or changed.");
        Read(payload.LongLength);
        return payload;
    }

    internal async Task<SatelliteCadenceHarness.Lane> ReadDetectorLaneAsync(SatelliteCadenceHarness.Stamp now, CancellationToken token)
    {
        using var db = await OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, """
            SELECT COUNT(*), COALESCE(SUM(length(pixels)), 0), MIN(admitted_ticks) FROM captures WHERE detector IS NULL;
            """);
        using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        await rows.ReadAsync(token).ConfigureAwait(false);
        return new("detector", rows.GetInt64(0), rows.GetInt64(1),
            await rows.IsDBNullAsync(2, token).ConfigureAwait(false) ? null :
                TimeSpan.FromTicks(Math.Max(0, now.Ticks - rows.GetInt64(2))).TotalMilliseconds);
    }

    internal static string AssociationJournalPath(string root) => Path.Combine(root, "journal", "causal-satellite-v1.db");

    internal static async Task<SatelliteCadenceHarness.Lane> ReadAssociationLaneAsync(string root,
        SatelliteCadenceHarness.Stamp now, CancellationToken token)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = AssociationJournalPath(root),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        await db.OpenAsync(token).ConfigureAwait(false);
        using var command = Command(db, """
            SELECT COUNT(*), COALESCE(SUM(length(payload)), 0), MIN(expires_ticks)
            FROM work WHERE state = $pending;
            """, ("$pending", (int)CausalSatelliteWorkState.Pending));
        using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        await rows.ReadAsync(token).ConfigureAwait(false);
        return new("causal-association", rows.GetInt64(0), rows.GetInt64(1),
            await rows.IsDBNullAsync(2, token).ConfigureAwait(false) ? null : Math.Max(0,
                (now.Utc - new DateTimeOffset(rows.GetInt64(2), TimeSpan.Zero) + CausalSatelliteCoordinator.WorkLifetime).TotalMilliseconds));
    }

    internal SatelliteCadenceHarness.IoCounters Io => new(Interlocked.Read(ref _readOperations), Interlocked.Read(ref _writeOperations),
        Interlocked.Read(ref _readBytes), Interlocked.Read(ref _writtenBytes));

    private void Read(long bytes)
    {
        Interlocked.Increment(ref _readOperations);
        Interlocked.Add(ref _readBytes, bytes);
    }

    private void Wrote(long bytes)
    {
        Interlocked.Increment(ref _writeOperations);
        Interlocked.Add(ref _writtenBytes, bytes);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            await db.OpenAsync(token).ConfigureAwait(false);
            return db;
        }
        catch
        {
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "All callers use fixed fixture queries with bound data.")]
    internal static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    internal sealed record Raw(ReconstructionDescriptor Descriptor, byte[] Pixels)
    {
        internal ProcessingArtifact Artifact()
        {
            var raw = Descriptor.Artifact;
            return new(raw.ArtifactId, raw.Role, raw.Variant, ProcessingIdentity.CreateRecipeIdentity(raw.Recipe).IdentitySha256,
                raw.MediaType, Descriptor.Layout, Pixels, raw.CreatedUtc, Descriptor.Controls.EffectiveExposure,
                CameraAgentRecipeExecutionAdapter.CreateCompatibility(Descriptor), Descriptor.Capture.CaptureSequence,
                raw.SourceArtifactIds, Descriptor.Timing.ExposureStartedUtc, Descriptor.Timing.ExposureEndedUtc)
            {
                CaptureId = Descriptor.Capture.CaptureId,
                DescriptorIdentitySha256 = CaptureContractJson.ComputeDescriptorSha256(Descriptor),
                RecipeDescriptor = raw.Recipe
            };
        }

        internal TransientMeasurementSource Measurement(CameraModuleConfig configuration)
        {
            var artifact = Artifact();
            var source = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion,
                artifact.ArtifactId, new(TransientWholeArtifactLocatorV1.CurrentSchemaVersion, TransientSourceLocatorKind.WholeArtifact,
                    new(artifact.ArtifactId, artifact.Role, artifact.Variant, artifact.RecipeIdentitySha256, Descriptor.Artifact.ChecksumSha256)),
                Descriptor.Timing.ExposureStartedUtc, Descriptor.Timing.ExposureEndedUtc, TransientTimingQuality.Reported,
                new("raw-ingress-manifest", ArtifactManifestV2.CurrentSchemaVersion));
            return new(artifact, source, configuration.Rig, configuration.Observatory, null,
                source.ObservationStartedUtc, artifact.Integration);
        }
    }

    internal sealed record DetectorOutcome(SatelliteCadenceHarness.CausalState State, string Reason, string Identity, int Candidates,
        string? CalibrationSha256 = null);
}

internal static class SatelliteCadenceDetector
{
    internal static async Task<Result> RunAsync(TransientDetectorRuntime detector, CameraModuleConfig configuration,
        SatelliteCadenceStorage.Raw[] window, DateTimeOffset detectedUtc, CancellationToken token,
        TransientCandidateExtractionOptionsV1? extractionOptions = null)
    {
        var raw = window[^1].Artifact();
        var calibration = await new ProcessingRecipeExecutor().ExecuteAsync(new(BuiltInProcessingRecipes.LinearNormalization,
            JsonSerializer.SerializeToElement(new LinearNormalizationOptions()), ProcessingInputSelector.Raw(raw.Variant),
            [raw], "normalized"), token).ConfigureAwait(false);
        var calibrationProduct = calibration.Products.SingleOrDefault();
        if (calibrationProduct is null)
            return ResultFor(SatelliteCadenceHarness.CausalState.Failed, calibration.ReasonCode ?? "normalization-failed");
        if (window.Length != 3 || window[0].Descriptor.Capture.CaptureSequence != window[^1].Descriptor.Capture.CaptureSequence - 2)
            return ResultFor(SatelliteCadenceHarness.CausalState.Incomplete, "causal-context-pending");

        var sources = await detector.CreateSourcesAsync(window.Select((frame, index) => (index, frame))
            .ToDictionary(static row => row.index - 2, row => row.frame.Measurement(configuration)),
            new TransientDetectionOptions { Mode = TransientOperatingMode.Edge, ExposureIntegratedStarMask = false }, token)
            .ConfigureAwait(false);
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            sources[0], [sources[-2], sources[-1]], [], TimeSpan.FromSeconds(8)), token);
        if (background.Product is not { } product)
            return ResultFor(SatelliteCadenceHarness.CausalState.Incomplete, background.ReasonCode ?? "causal-background-unavailable");

        Guid Identity(string kind, int index) => ProcessingIdentity.CreateArtifactId(
            CaptureContractJson.ComputeCanonicalJsonSha256(new { raw.CaptureId, kind, index }));
        var slots = Enumerable.Range(0, (extractionOptions ?? TransientCandidateExtractionProfiles.EdgeV1).MaximumCandidates)
            .Select(index => new TransientCandidateIdentitySlot(Identity("candidate", index), Identity("event", index))).ToArray();
        var agentId = window[^1].Descriptor.Capture.AgentId;
        var extraction = extractionOptions is null
            ? TransientDetectorRuntime.Extract(agentId, detectedUtc, product, sources, slots, centered: false, token)
            : TransientCandidateExtractionFactory.Create(new(agentId, detectedUtc, sources[0], product,
                [sources[-2], sources[-1], sources[0]], slots, extractionOptions), token);
        if (extraction.Status == TransientCandidateExtractionStatus.NoCandidate)
            return ResultFor(SatelliteCadenceHarness.CausalState.Published, TransientCandidateExtractionReasonCodes.NoCandidate);
        if (extraction.Descriptor is not { } extracted || extraction.Status != TransientCandidateExtractionStatus.Produced)
            return ResultFor(SatelliteCadenceHarness.CausalState.Incomplete, extraction.ReasonCode ?? "causal-extraction-unavailable");

        var input = new CausalSatelliteExtractionV1(CausalSatelliteCaptureV1.FromDescriptor(window[^1].Descriptor), extracted,
            sources[0].Input.Descriptor, Enumerable.Range(0, extracted.Candidates.Count).Select(index => Identity("observation", index)).ToArray());
        return new(new(SatelliteCadenceHarness.CausalState.Published, "causal-candidates", extracted.ExtractionIdentitySha256,
            extracted.Candidates.Count, calibrationProduct.OutputIdentitySha256), input);

        Result ResultFor(SatelliteCadenceHarness.CausalState state, string reason) => new(new(state, reason,
            CaptureContractJson.ComputeCanonicalJsonSha256(new { raw.CaptureId, reason }), 0, calibrationProduct?.OutputIdentitySha256), null);
    }

    internal sealed record Result(SatelliteCadenceStorage.DetectorOutcome Outcome, CausalSatelliteExtractionV1? Input);
}
