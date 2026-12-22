using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;

namespace HVO.SkyMonitor.CameraAgent.Common.Gallery;

/// <summary>
/// Whether a capture's standard processing can still produce its overlays and, while it can, the newest earlier
/// captures whose standard processing has ended, newest first. A capture without standard work is not pending.
/// </summary>
public sealed record CameraAgentProcessingCompletion(bool Pending, IReadOnlyList<Guid> NewestFinishedCaptureIds);

/// <summary>Reads standard processing completion from the durable lane state, without starting any work.</summary>
public interface ICameraAgentProcessingCompletion
{
    /// <param name="maximumFinished">How many ended earlier captures to name while the capture is pending.</param>
    ValueTask<CameraAgentProcessingCompletion> ReadAsync(
        Guid captureId,
        int maximumFinished,
        CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="maximum"/> ended captures before <paramref name="captureId"/>, newest first.</summary>
    ValueTask<IReadOnlyList<Guid>> ReadFinishedBeforeAsync(
        Guid captureId,
        int maximum,
        CancellationToken cancellationToken);
}

internal sealed class CameraAgentProcessingCompletionReader(
    SqliteCaptureProcessingStore store, IRawCaptureIngress? rawIngress = null) : ICameraAgentProcessingCompletion
{
    public async ValueTask<CameraAgentProcessingCompletion> ReadAsync(
        Guid captureId,
        int maximumFinished,
        CancellationToken cancellationToken)
    {
        await rawIngress.JoinReadStartupAsync(cancellationToken).ConfigureAwait(false);
        return await store.ReadStandardCompletionAsync(captureId, maximumFinished, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> ReadFinishedBeforeAsync(
        Guid captureId,
        int maximum,
        CancellationToken cancellationToken)
    {
        await rawIngress.JoinReadStartupAsync(cancellationToken).ConfigureAwait(false);
        return await store.ReadFinishedStandardBeforeAsync(captureId, maximum, cancellationToken).ConfigureAwait(false);
    }
}
