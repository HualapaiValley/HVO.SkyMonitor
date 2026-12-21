using HVO.SkyMonitor.CameraAgent.Common.Gallery;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal sealed record CameraAgentArchiveCardLinks(
    Guid? ExecutionId,
    string RunUnavailableReason,
    IReadOnlyList<Guid> CandidateIds,
    bool CandidateLinksAvailable,
    bool AuthorizationDenied = false,
    CenteredViewArchiveBase? Centered = null);

internal interface ICameraAgentArchiveCardUiService
{
    ValueTask<CenteredViewArchiveBase?> GetCenteredAsync(Guid captureId, CancellationToken cancellationToken);
    ValueTask<CameraAgentArchiveCardLinks> GetLinksAsync(Guid captureId, CancellationToken cancellationToken);
}

/// <summary>Resolves this capture's links through the existing authorized, durable read boundaries.</summary>
internal sealed class CameraAgentArchiveCardUiService(
    ICameraAgentProcessingGraphUiService processing,
    ICameraAgentTransientUiService transients,
    ICenteredViewLookup? centered = null) : ICameraAgentArchiveCardUiService
{
    public async ValueTask<CenteredViewArchiveBase?> GetCenteredAsync(Guid captureId, CancellationToken cancellationToken)
    {
        if (centered is null) return null;
        var retained = await centered.ReadArchiveAsync(captureId, cancellationToken).ConfigureAwait(false);
        return retained.Where(entry => entry.Base.Definition.Reference.Capture.CaptureId == captureId &&
                entry.Base.Definition.RecomputedFromBaseId is null)
            .OrderByDescending(static entry => entry.Base.Definition.Kind == CenteredViewKind.Stack)
            .FirstOrDefault();
    }

    public async ValueTask<CameraAgentArchiveCardLinks> GetLinksAsync(Guid captureId, CancellationToken cancellationToken)
    {
        var run = await processing.GetLiveExecutionIdAsync(captureId, cancellationToken).ConfigureAwait(false);
        var stages = await transients.GetCaptureStagesAsync(captureId, cancellationToken).ConfigureAwait(false);
        if (run.Kind == OperatorUiResultKind.Unauthorized || stages.Kind == OperatorUiResultKind.Unauthorized)
        {
            return new(null, "The pipeline run identity is unavailable.", [], false, AuthorizationDenied: true);
        }
        var stagesAvailable = stages.IsSuccess && stages.Value?.CaptureId == captureId;
        return new(
            run.IsSuccess && run.Value?.ExecutionId is { } id && id != Guid.Empty ? id : null,
            run.Kind == OperatorUiResultKind.NotFound
                ? "No live pipeline run was recorded for this capture."
                : "The pipeline run identity is unavailable.",
            stagesAvailable
                ? stages.Value!.Events.Where(static stage => stage.CandidateId is { } id && id != Guid.Empty)
                    .Select(static stage => stage.CandidateId!.Value).Distinct().Order().ToArray()
                : [],
            stagesAvailable);
    }
}
