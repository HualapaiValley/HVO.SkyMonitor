using HVO.SkyMonitor.CameraAgent.Common.Gallery;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

// A reference publication returns its revision. Contributor fan-out returns no revision IDs,
// so each stack must independently expose the exact evidence for the source exposure.
internal sealed record CenteredQualificationPublication(
    CenteredViewLayerKey Key, CenteredViewArtifact Evidence, string? RevisionId = null)
{
    internal async Task<string> WaitForVisibleRevisionAsync(
        string baseId,
        Func<CancellationToken, ValueTask<CenteredViewRevision?>> readLatest,
        CancellationToken testCancellation,
        CancellationToken deadline)
    {
        CenteredViewRevision? visible = null;
        try
        {
            while (true)
            {
                deadline.ThrowIfCancellationRequested();
                visible = await readLatest(deadline).ConfigureAwait(false);
                deadline.ThrowIfCancellationRequested();
                if (visible is not null && visible.BaseId == baseId &&
                    (RevisionId is null || visible.RevisionId == RevisionId) &&
                    visible.Layers.Any(layer => layer.Key == Key && layer.Evidence == Evidence &&
                        layer.Readiness == CenteredViewReadiness.Ready))
                {
                    return visible.RevisionId;
                }

                await Task.Delay(50, deadline).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested && !testCancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Waiting for ready {Key.Kind} from capture {Key.SourceCaptureId} on base {baseId}, " +
                $"revision {RevisionId ?? "(contributor fan-out)"}, evidence {Evidence.ArtifactId}. " +
                $"Last visible revision: {visible?.RevisionId ?? "(none)"}.", exception);
        }
    }
}
