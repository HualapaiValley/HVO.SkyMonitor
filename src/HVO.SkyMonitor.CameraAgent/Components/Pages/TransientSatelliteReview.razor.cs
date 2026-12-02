using System.Globalization;
using System.Security.Claims;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Components.Pages;

public sealed record CausalSatellitePreview(Guid CaptureId, Guid ArtifactId, string ChecksumSha256, Uri Url);

public sealed partial class TransientSatelliteReview : ComponentBase, IDisposable
{
    [Inject] private ICausalSatelliteReviewService Review { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private IAuthorizationService Authorization { get; set; } = default!;
    [Parameter, EditorRequired] public Guid CandidateId { get; set; }
    [Parameter] public CausalSatellitePreview? Preview { get; set; }

    private CancellationTokenSource? _load;
    private Guid? _loaded;
    private bool _busy, _authorizedWrite, _showMeasured, _showPredicted, _previewFailed;
    private string? _message, _historyCursor, _correctionCursor;
    private CausalReviewPage<CausalReviewSummary>? _history;
    private CausalReviewDetail? _detail;
    private CausalReviewPage<CausalSatelliteCorrectionV1>? _corrections;
    private Guid _correctionId;
    private string _decision = "needs-review", _reason = "", _track = "", _predecessor = "";
    private enum PredictionSource { Snapshot, Packet }
    private PredictionSource _source;
    private string _inputs = "", _prediction = "", _snapshot = "", _solution = "";

    private bool CanWrite => !_busy && _authorizedWrite && _history?.AssociationEnabled == true && _detail is not null;
    private bool CanSubmit => CanWrite && !string.IsNullOrWhiteSpace(_reason) && (_decision != "confirm" || _track.Length != 0);
    private bool CanReassess => CanWrite && _solution.Length == 64 &&
        (_source == PredictionSource.Packet ? _inputs.Length == 64 && _prediction.Length == 64 : _snapshot.Length == 64);
    private bool HasPreview => !_previewFailed && Preview is not null && _detail?.Capture is { } capture &&
        Preview.CaptureId == capture.CaptureId && Preview.ArtifactId == capture.RawArtifactId &&
        string.Equals(Preview.ChecksumSha256, capture.RawSha256, StringComparison.OrdinalIgnoreCase);

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded == CandidateId) return;
        var previous = _load;
        _load = new();
        _loaded = CandidateId;
        _busy = _authorizedWrite = false;
        _history = null;
        _historyCursor = null;
        ClearSelection();
        var load = ShowHistoryAsync(null);
        if (previous is not null) { await previous.CancelAsync(); previous.Dispose(); }
        await load;
    }

    private Task ShowHistoryAsync(string? cursor) => RunAsync(async (_, token) =>
    {
        var page = await Review.HistoryAsync(CandidateId, cursor, null, token);
        token.ThrowIfCancellationRequested();
        _history = page;
        _historyCursor = cursor;
        ClearSelection();
        if (page.Items.Count > 0) await SelectAsync(page.Items[0].AssessmentSha256, token);
    });

    private Task OpenAsync(string sha) => RunAsync((_, token) => SelectAsync(sha, token));

    private async Task SelectAsync(string sha, CancellationToken token)
    {
        ClearSelection();
        var detail = await Review.DetailAsync(CandidateId, sha, token);
        token.ThrowIfCancellationRequested();
        if (detail.Candidate.CandidateId != CandidateId || detail.Summary.AssessmentSha256 != sha) return;
        _detail = detail;
        _solution = detail.Astrometry?.SolutionSha256 ?? "";
        _snapshot = detail.Prediction.SnapshotId ?? "";
        await LoadDecisionsAsync(null, token);
    }

    private void ClearSelection()
    {
        _detail = null;
        _corrections = null;
        _correctionCursor = null;
        _showMeasured = _showPredicted = _previewFailed = false;
        _source = PredictionSource.Snapshot;
        _inputs = _prediction = _snapshot = _solution = "";
        ResetDecision();
    }

    private void ResetDecision()
    {
        _correctionId = Guid.NewGuid();
        _decision = "needs-review";
        _reason = _track = _predecessor = "";
    }

    private async Task LoadDecisionsAsync(string? cursor, CancellationToken token)
    {
        var page = await Review.CorrectionsAsync(CandidateId, _detail!.Summary.AssessmentSha256, cursor, null, token);
        token.ThrowIfCancellationRequested();
        _corrections = page;
        _correctionCursor = cursor;
        _predecessor = "";
    }

    private Task DecideAsync() => !CanSubmit ? Task.CompletedTask : RunAsync(async (actor, token) =>
    {
        var request = new CausalReviewDecision(_correctionId, _decision, _reason, _track.Length == 0 ? null : _track,
            Guid.TryParse(_predecessor, out var prior) ? prior : null);
        var saved = await Review.DecideAsync(CandidateId, _detail!.Summary.AssessmentSha256, request, actor!, token);
        token.ThrowIfCancellationRequested();
        ResetDecision();
        _message = $"Decision {saved.CorrectionId} recorded.";
        await LoadDecisionsAsync(null, token);
    }, mutate: true);

    private Task ReassessAsync() => !CanReassess ? Task.CompletedTask : RunAsync(async (_, token) =>
    {
        var selection = _source == PredictionSource.Packet ? new CausalReviewReassessment(_inputs, _prediction, _solution) : new(null, null, _solution, _snapshot);
        var revision = await Review.ReassessAsync(CandidateId, _detail!.Summary.AssessmentSha256, selection, token);
        token.ThrowIfCancellationRequested();
        var history = await Review.HistoryAsync(CandidateId, null, null, token);
        token.ThrowIfCancellationRequested();
        _history = history;
        _historyCursor = null;
        await SelectAsync(revision.AssessmentSha256, token);
        _message = $"Opened reassessment {revision.AssessmentSha256}.";
    }, mutate: true);

    private async Task RunAsync(Func<string?, CancellationToken, Task> action, bool mutate = false)
    {
        if (_busy || _load is null) return;
        var token = _load.Token;
        _busy = true;
        _message = null;
        try
        {
            ClaimsPrincipal user = (await Authentication.GetAuthenticationStateAsync()).User;
            var canRead = (await Authorization.AuthorizeAsync(user, CameraAgentAuthorizationPolicyNames.OperationsReadV1)).Succeeded;
            var canWrite = (await Authorization.AuthorizeAsync(user, CameraAgentAuthorizationPolicyNames.OperationsMutateV1)).Succeeded;
            token.ThrowIfCancellationRequested();
            var actor = CameraAgentCredentialAccess.GetOwnerId(user);
            _authorizedWrite = canWrite && !string.IsNullOrWhiteSpace(actor);
            if (!canRead || mutate && !_authorizedWrite)
            {
                if (!canRead) { _history = null; ClearSelection(); }
                _message = "This operation requires owner access.";
                return;
            }
            await action(actor, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (CausalReviewException error) { if (!token.IsCancellationRequested) _message = error.Message; }
        finally { if (!token.IsCancellationRequested) _busy = false; }
    }

    private static string Disposition(CausalSatelliteDisposition value) => value switch
    {
        CausalSatelliteDisposition.LikelySatellite => "Likely satellite",
        CausalSatelliteDisposition.Unidentified => "Unidentified within available coverage",
        _ => value.ToString()
    };
    private static string Mode(CaptureOrbitalAvailabilityV1? availability) => availability?.Mode switch
    {
        CaptureOrbitalAssessmentMode.OriginalAvailability => "Original availability",
        CaptureOrbitalAssessmentMode.RetrospectiveReassessment => "Retrospective availability",
        _ => "Availability unknown"
    };
    private static string Utc(DateTimeOffset? value) => value?.ToString("yyyy-MM-dd HH:mm:ss.fffffff 'UTC'", CultureInfo.InvariantCulture) ?? "Unknown";
    private static string Number(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "unknown";
    private static string Points(IReadOnlyList<PixelPoint> values) =>
        string.Join(' ', values.Select(p => FormattableString.Invariant($"{p.X:R},{p.Y:R}")));
    public void Dispose()
    {
        _load?.Cancel();
        _load?.Dispose();
    }
}
