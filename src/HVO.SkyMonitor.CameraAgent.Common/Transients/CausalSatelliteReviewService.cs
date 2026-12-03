using System.Text.Json;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

public sealed record CausalReviewPage<T>(string State, string? Reason, IReadOnlyList<T> Items, string? NextCursor, bool AssociationEnabled);
public sealed record CausalReviewSummary(string AssessmentSha256, CausalSatelliteDisposition Disposition,
    CausalSatelliteReason Reason, CaptureOrbitalAvailabilityV1? Availability);
public sealed record CausalReviewPath(string TrackSha256, IReadOnlyList<PixelPoint> Points);
public sealed record CausalReviewGeometry(IReadOnlyList<PixelPoint> Measured, string? MeasuredUnavailable,
    IReadOnlyList<CausalReviewPath> Predicted, string? PredictedUnavailable)
{
    public const string PredictionBasis = "Topocentric orbital samples projected through the pinned measured fit into raw readout pixels";
}
public sealed record CausalReviewDetail(CausalReviewSummary Summary, CausalSatelliteCaptureV1 Capture, string ExtractionSha256,
    string DetectorInputSha256, IReadOnlyList<ProcessingAlgorithmIdentity> DetectorAlgorithms, string AlgorithmVersion,
    string ThresholdVersion, CausalSatellitePredictionPinV1 Prediction, CausalSatelliteAstrometryPinV1? Astrometry,
    CausalSatelliteCandidateV1 Candidate, IReadOnlyList<CausalSatelliteTrackV1> Tracks, CausalSatelliteReason AssessmentReason,
    IReadOnlyList<CausalSatelliteReason> TrackLimitations, CausalReviewGeometry Geometry)
{
    public string PredictionCoordinateBasis { get; } = CausalReviewGeometry.PredictionBasis;
    public IReadOnlyList<TransientTemporalSourceLineageV1> CausalContext { get; init; } = [];
}
public sealed record CausalReviewDecision(Guid CorrectionId, string Decision, string Reason, string? TrackSha256 = null,
    Guid? SupersedesCorrectionId = null);
public sealed record CausalReviewReassessment(string? EvidenceSha256, string? PredictionSha256, string SolutionSha256, string? SnapshotSha256 = null);
public sealed record CausalReviewRevision(string AssessmentSha256);

public enum CausalReviewFailure { Invalid, NotFound, Conflict, Unavailable, Disabled }

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "Each review failure must have a defined operator disposition.")]
public sealed class CausalReviewException : Exception
{
    internal CausalReviewException(CausalReviewFailure failure, string message, Exception? inner = null) : base(message, inner) => Failure = failure;
    public CausalReviewFailure Failure { get; }
    internal static CausalReviewException NotFound() => new(CausalReviewFailure.NotFound, "No matching candidate evidence was found.");
    internal static CausalReviewException Unavailable(string reason) => new(CausalReviewFailure.Unavailable, reason);
}

public interface ICausalSatelliteReviewService
{
    ValueTask<CausalReviewPage<CausalReviewSummary>> HistoryAsync(Guid candidateId, string? cursor, int? pageSize, CancellationToken token);
    ValueTask<CausalReviewDetail> DetailAsync(Guid candidateId, string assessmentSha256, CancellationToken token);
    ValueTask<CausalReviewPage<CausalSatelliteCorrectionV1>> CorrectionsAsync(Guid candidateId, string assessmentSha256,
        string? cursor, int? pageSize, CancellationToken token);
    ValueTask<CausalSatelliteCorrectionV1> DecideAsync(Guid candidateId, string assessmentSha256, CausalReviewDecision request,
        string actor, CancellationToken token);
    ValueTask<CausalReviewRevision> ReassessAsync(Guid candidateId, string assessmentSha256, CausalReviewReassessment selection, CancellationToken token);
}

internal sealed class CausalSatelliteReviewService(ICausalReviewEvidence evidence, ICausalSatelliteAssessmentJournal journal,
    ICausalSatelliteReassessment reassessment, IOptions<CameraAgentHostOptions> options,
    TimeProvider clock) : ICausalSatelliteReviewService
{
    private bool Enabled => options.Value.TransientDetection is { Mode: TransientOperatingMode.Edge, CausalSatelliteAssociationEnabled: true };

    public async ValueTask<CausalReviewPage<CausalReviewSummary>> HistoryAsync(Guid candidateId, string? cursor, int? pageSize, CancellationToken token)
    {
        var limit = Limit(pageSize);
        if (cursor is not null && !Sha(cursor)) throw Invalid("Invalid assessment cursor.");
        try
        {
            var binding = await evidence.BindAsync(candidateId, token).ConfigureAwait(false);
            var work = await journal.ReadWorkStateAsync(binding.Capture.CaptureId, binding.Receipt.ExtractionIdentitySha256, token).ConfigureAwait(false);
            var ids = await journal.ReadAssessmentIdsAsync(binding.Capture.CaptureId, cursor, token).ConfigureAwait(false);
            var items = new List<CausalReviewSummary>();
            var unreadable = false;
            foreach (var id in ids.Take(limit))
            {
                CausalSatelliteAssessmentV1? assessment;
                try { assessment = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false); }
                catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
                {
                    unreadable = true;
                    continue;
                }
                if (assessment is null) { unreadable = true; continue; }
                if (BoundCandidate(assessment, binding) is { } candidate) items.Add(Summary(id, assessment, candidate));
            }
            var state = work switch
            {
                _ when unreadable => "Unavailable",
                CausalSatelliteWorkState.Completed when items.Count == 0 && ids.Count <= limit && cursor is null => "Unavailable",
                CausalSatelliteWorkState.Completed => "Available",
                null when items.Count > 0 => "Available",
                null when binding.FrameReason == SqliteTransientRuntimeStore.SatelliteAdmissionUnavailable => "Unavailable",
                null when binding.FrameReason == SqliteTransientRuntimeStore.SatelliteAdmissionPending => "Pending",
                null => "Absent",
                _ => work.ToString()!
            };
            var reason = unreadable ? "A retained assessment could not be verified on this page." :
                state == "Unavailable" && work is null && binding.FrameReason == SqliteTransientRuntimeStore.SatelliteAdmissionUnavailable
                    ? "The satellite journal was unavailable through the live admission deadline." :
                state == "Unavailable" ? "No completed assessment verifies this candidate's bindings." : null;
            return new(state, reason,
                items, ids.Count > limit ? ids[limit - 1] : null, Enabled);
        }
        catch (CausalReviewException error) when (error.Failure == CausalReviewFailure.Unavailable)
        {
            return new("Unavailable", error.Message, [], null, Enabled);
        }
        catch (Exception error) when (IsEvidenceFailure(error))
        {
            return new("Unavailable", "The retained causal evidence could not be verified.", [], null, Enabled);
        }
    }

    public ValueTask<CausalReviewDetail> DetailAsync(Guid candidateId, string assessmentSha256, CancellationToken token) =>
        ReadAsync(async () =>
        {
            var (binding, assessment, candidate) = await FindAsync(candidateId, assessmentSha256, token).ConfigureAwait(false);
            var alternatives = candidate.Alternatives.Select(a => a.TrackSha256).ToHashSet(StringComparer.Ordinal);
            var tracks = assessment.Tracks.Where(t => alternatives.Contains(t.TrackSha256)).ToArray();
            var geometry = await GeometryAsync(binding, assessment, tracks, token).ConfigureAwait(false);
            return new CausalReviewDetail(Summary(assessmentSha256, assessment, candidate), assessment.Capture, assessment.ExtractionIdentitySha256,
                binding.Receipt.TargetDetectorInputIdentitySha256, binding.Receipt.Algorithms, assessment.AlgorithmVersion, assessment.ThresholdVersion,
                assessment.Prediction, assessment.Astrometry, candidate, tracks, assessment.Reason,
                assessment.Tracks.Select(t => t.Reason).Where(r => r != CausalSatelliteReason.Compared).Distinct().ToArray(), geometry)
            { CausalContext = binding.Receipt.Background.Sources };
        });

    public ValueTask<CausalReviewPage<CausalSatelliteCorrectionV1>> CorrectionsAsync(Guid candidateId, string assessmentSha256,
        string? cursor, int? pageSize, CancellationToken token) => ReadAsync(async () =>
        {
            var limit = Limit(pageSize);
            Guid? after = null;
            if (cursor is not null) after = Guid.TryParseExact(cursor, "N", out var parsed) ? parsed : throw Invalid("Invalid correction cursor.");
            await FindAsync(candidateId, assessmentSha256, token).ConfigureAwait(false);
            var ids = await journal.ReadCorrectionIdsAsync(assessmentSha256, after, token).ConfigureAwait(false);
            var items = new List<CausalSatelliteCorrectionV1>();
            foreach (var id in ids.Take(limit))
            {
                var item = await journal.ReadCorrectionAsync(id, token).ConfigureAwait(false);
                if (item?.AssessmentSha256 != assessmentSha256) throw CausalReviewException.Unavailable("A recorded decision could not be verified.");
                if (item.CandidateId == candidateId) items.Add(item);
            }
            return new CausalReviewPage<CausalSatelliteCorrectionV1>("Available", null, items,
                ids.Count > limit ? ids[limit - 1].ToString("N") : null, Enabled);
        });

    public ValueTask<CausalSatelliteCorrectionV1> DecideAsync(Guid candidateId, string assessmentSha256, CausalReviewDecision request,
        string actor, CancellationToken token) => ReadAsync(async () =>
        {
            RequireEnabled();
            var (_, _, candidate) = await FindAsync(candidateId, assessmentSha256, token).ConfigureAwait(false);
            var kind = request.Decision switch
            {
                "confirm" => CausalSatelliteCorrectionKind.ConfirmAssociation,
                "dispute" => CausalSatelliteCorrectionKind.DisputeAssociation,
                "needs-review" => CausalSatelliteCorrectionKind.NeedsReview,
                _ => throw Invalid("Choose confirm, dispute or needs-review.")
            };
            var proposed = new CausalSatelliteCorrectionV1(CausalSatelliteAssociationJson.CorrectionSchema, request.CorrectionId,
                assessmentSha256, candidateId, request.SupersedesCorrectionId, clock.GetUtcNow(), actor, kind, request.TrackSha256, request.Reason);
            var existing = await journal.ReadCorrectionAsync(request.CorrectionId, token).ConfigureAwait(false);
            if (existing is not null) return Retry(existing);
            try { _ = CausalSatelliteAssociationJson.Serialize(proposed); }
            catch (ArgumentException) { throw Invalid("The correction ID, reason, decision or selected alternative is invalid."); }
            if (request.TrackSha256 is { } track && !candidate.Alternatives.Any(a => a.TrackSha256 == track))
                throw Invalid("The track must be a retained alternative for this candidate.");
            if (request.SupersedesCorrectionId is { } id)
            {
                var predecessor = await journal.ReadCorrectionAsync(id, token).ConfigureAwait(false);
                if (predecessor?.CandidateId != candidateId || predecessor.AssessmentSha256 != assessmentSha256)
                    throw Invalid("Select a predecessor on this assessment and candidate.");
            }
            try
            {
                await journal.AppendCorrectionAsync(proposed, token).ConfigureAwait(false);
                return proposed;
            }
            catch (InvalidDataException)
            {
                // Two first attempts can have different server times. Compare with the actual transaction winner.
                existing = await journal.ReadCorrectionAsync(request.CorrectionId, token).ConfigureAwait(false);
                if (existing is not null) return Retry(existing);
                throw new CausalReviewException(CausalReviewFailure.Conflict, "The decision conflicts with its recorded predecessor.");
            }

            CausalSatelliteCorrectionV1 Retry(CausalSatelliteCorrectionV1 stored) =>
                stored == (proposed with { RecordedUtc = stored.RecordedUtc }) ? stored :
                    throw new CausalReviewException(CausalReviewFailure.Conflict, "This correction ID already identifies different content.");
        });

    public ValueTask<CausalReviewRevision> ReassessAsync(Guid candidateId, string assessmentSha256, CausalReviewReassessment selection,
        CancellationToken token) => ReadAsync(async () =>
        {
            RequireEnabled();
            if (!Sha(selection.SolutionSha256) || (selection.SnapshotSha256 is null
                ? !Sha(selection.EvidenceSha256) || !Sha(selection.PredictionSha256)
                : !Sha(selection.SnapshotSha256) || selection.EvidenceSha256 is not null || selection.PredictionSha256 is not null))
                throw Invalid("Select an accepted solution and either a snapshot or a retained prediction packet and result.");
            var (binding, assessment, _) = await FindAsync(candidateId, assessmentSha256, token).ConfigureAwait(false);
            if (binding.Detector is null || !MatchesRecordedAllocations(binding, assessment))
                throw CausalReviewException.Unavailable("The exact detector input or ordered observation allocations cannot be reopened.");
            var fit = await evidence.ReadFitAsync(binding.Capture, selection.SolutionSha256, token).ConfigureAwait(false);
            var prediction = selection.SnapshotSha256 is { } snapshot
                ? await evidence.ProducePredictionAsync(assessment, snapshot, fit, token).ConfigureAwait(false)
                : await evidence.ReadPredictionAsync(binding.Capture, selection.EvidenceSha256!, selection.PredictionSha256!, token).ConfigureAwait(false);
            if (prediction.Product is null || prediction.Pin.Availability is not { Mode: CaptureOrbitalAssessmentMode.RetrospectiveReassessment } availability ||
                assessment.Prediction.Availability is { } prior && availability.OriginalCutoffUtc != prior.OriginalCutoffUtc)
                throw CausalReviewException.Unavailable("The selected packet does not establish retrospective availability for this capture.");
            var input = new CausalSatelliteExtractionV1(binding.Capture, binding.Receipt, binding.Detector, binding.OrderedObservationIds);
            try
            {
                return new CausalReviewRevision(await reassessment.AppendAsync(input, prediction, fit.Solution, fit.Mapping, token).ConfigureAwait(false));
            }
            catch (InvalidOperationException)
            {
                throw new CausalReviewException(CausalReviewFailure.Conflict, "Reassessment is busy. Retry this selection.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw CausalReviewException.Unavailable("Reassessment exceeded its execution deadline.");
            }
        });

    private async ValueTask<(CausalReviewBinding, CausalSatelliteAssessmentV1, CausalSatelliteCandidateV1)> FindAsync(
        Guid candidateId, string id, CancellationToken token)
    {
        if (!Sha(id)) throw Invalid("An assessment requires its canonical SHA-256 identity.");
        var binding = await evidence.BindAsync(candidateId, token).ConfigureAwait(false);
        var assessment = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
        if (assessment is null || BoundCandidate(assessment, binding) is not { } candidate) throw CausalReviewException.NotFound();
        return (binding, assessment, candidate);
    }

    private static CausalSatelliteCandidateV1? BoundCandidate(CausalSatelliteAssessmentV1 assessment, CausalReviewBinding binding) =>
        assessment.Capture == binding.Capture && assessment.ExtractionIdentitySha256 == binding.Receipt.ExtractionIdentitySha256
            ? assessment.Candidates.SingleOrDefault(c => c.CandidateId == binding.Candidate.CandidateId &&
                c.EventId == binding.Candidate.EventId && c.ObservationId == binding.ObservationId) : null;

    private static bool MatchesRecordedAllocations(CausalReviewBinding binding, CausalSatelliteAssessmentV1 assessment)
    {
        var candidates = binding.Receipt.Candidates;
        if (binding.OrderedObservationIds.Count != candidates.Count || assessment.Candidates.Count != candidates.Count) return false;
        for (var i = 0; i < candidates.Count; i++)
        {
            var recorded = assessment.Candidates[i];
            if (candidates[i].CandidateId != recorded.CandidateId || candidates[i].EventId != recorded.EventId ||
                binding.OrderedObservationIds[i] != recorded.ObservationId) return false;
        }
        return true;
    }

    private async ValueTask<CausalReviewGeometry> GeometryAsync(CausalReviewBinding binding, CausalSatelliteAssessmentV1 assessment,
        CausalSatelliteTrackV1[] tracks, CancellationToken token)
    {
        var detector = binding.Detector;
        var measured = detector is not null && binding.Candidate.Geometry is { } geometry &&
            geometry.SourceEvidenceId == binding.Candidate.CenterEvidenceId && geometry.CoordinateWidth == detector.Layout.Width &&
            geometry.CoordinateHeight == detector.Layout.Height
                ? geometry.Polyline.Select(p => new PixelPoint((p.X - detector.SourceToDetectorTransform.OffsetX) / detector.SourceToDetectorTransform.ScaleX,
                    (p.Y - detector.SourceToDetectorTransform.OffsetY) / detector.SourceToDetectorTransform.ScaleY)).ToArray() : [];
        var measuredReason = measured.Length < 2 ? "The measured causal polyline or its detector transform is unavailable." : null;
        try
        {
            if (tracks.Length == 0) throw CausalReviewException.Unavailable("No ranked track geometry was retained for this candidate.");
            if (assessment.Prediction is not { EvidenceSha256: { } input, PredictionSha256: { } result } || assessment.Astrometry is not { } pin)
                throw CausalReviewException.Unavailable("The prediction or measured-fit identity is missing.");
            var prediction = await evidence.ReadPredictionAsync(binding.Capture, input, result, token).ConfigureAwait(false);
            if (prediction.Product is null || prediction.Pin != assessment.Prediction)
                throw CausalReviewException.Unavailable("The prediction does not reproduce the recorded pins.");
            var fit = await evidence.ReadFitAsync(binding.Capture, pin.SolutionSha256, token).ConfigureAwait(false);
            var solution = fit.Solution!;
            if (!string.Equals(solution.Assessment.IdentitySha256, pin.AssessmentSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(solution.Assessment.CalibrationIdentitySha256, pin.CalibrationSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(solution.Uncertainty?.IdentitySha256, pin.UncertaintySha256, StringComparison.OrdinalIgnoreCase) || solution.Uncertainty?.Clock != pin.Clock)
                throw CausalReviewException.Unavailable("The retained fit does not reproduce the recorded calibration and clock pins.");
            var calculator = fit.Mapping!.CreateCalculator()!;
            var paths = new List<CausalReviewPath>();
            foreach (var track in tracks)
            {
                var product = prediction.Product.Tracks.SingleOrDefault(t => t.ProductSha256 == track.TrackSha256 &&
                    t.Lineage.RecordSha256 == track.RecordSha256 && t.Lineage.SnapshotManifestSha256 == assessment.Prediction.SnapshotId &&
                    t.RequestedInterval == binding.Capture.Exposure && t.CoveredInterval == track.CoveredInterval);
                if (product is null) throw CausalReviewException.Unavailable("A pinned orbital track could not be verified for this shutter.");
                foreach (var segment in product.Segments)
                {
                    token.ThrowIfCancellationRequested();
                    var points = product.Samples.Skip(segment.StartSampleIndex).Take(segment.SampleCount)
                        .Select(s => calculator.HorizontalToPixel(s.Horizontal)).ToArray();
                    if (points.Length < 2 || points.Any(p => p is null))
                        throw CausalReviewException.Unavailable("The pinned track segment cannot be projected into this readout.");
                    paths.Add(new(track.TrackSha256, points.Select(p => p!.Value).ToArray()));
                }
            }
            return new(measured, measuredReason, paths, paths.Count == 0 ? "No exposure segments were retained." : null);
        }
        catch (CausalReviewException error) when (error.Failure == CausalReviewFailure.Unavailable)
        {
            return new(measured, measuredReason, [], error.Message);
        }
        catch (Exception error) when (IsEvidenceFailure(error))
        {
            return new(measured, measuredReason, [], "The pinned geometry product is unreadable or failed verification.");
        }
    }

    private void RequireEnabled()
    {
        if (!Enabled) throw new CausalReviewException(CausalReviewFailure.Disabled, "New causal association work is disabled.");
    }

    private static CausalReviewSummary Summary(string id, CausalSatelliteAssessmentV1 assessment, CausalSatelliteCandidateV1 candidate) =>
        new(id, candidate.Disposition, candidate.Reason, assessment.Prediction.Availability);

    private static int Limit(int? size) => (size ?? 10) is >= 1 and <= 25 ? size ?? 10 : throw Invalid("Page size must be between 1 and 25.");
    private static bool Sha(string? value) => CausalSatelliteAssociationJson.Sha(value);
    private static CausalReviewException Invalid(string reason) => new(CausalReviewFailure.Invalid, reason);
    private static bool IsEvidenceFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        SqliteException or JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException;
    private static async ValueTask<T> ReadAsync<T>(Func<Task<T>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception error) when (IsEvidenceFailure(error))
        {
            throw new CausalReviewException(CausalReviewFailure.Unavailable, "The retained causal evidence could not be verified.", error);
        }
    }
}
