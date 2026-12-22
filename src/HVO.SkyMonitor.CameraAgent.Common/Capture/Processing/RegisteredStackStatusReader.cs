using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Reconciliation needed before the active registered stack can use the selected graph and star catalog.</summary>
public sealed record RegisteredStackStatus(string? IncompatibleGraphRevisionId, bool CatalogPinMismatch, string? CatalogFileDraftRevisionId);

/// <summary>Reads the active runtime and durable selections without activating graphs or schedule revisions.</summary>
public sealed class RegisteredStackStatusReader
{
    private readonly CaptureScheduleRuntimeCoordinator _schedule;
    private readonly SqliteCaptureScheduleStore _schedules;
    private readonly ProcessingGraphOperationsCoordinator _graphs;

    internal RegisteredStackStatusReader(CaptureScheduleRuntimeCoordinator schedule,
        SqliteCaptureScheduleStore schedules, ProcessingGraphOperationsCoordinator graphs)
    {
        _schedule = schedule;
        _schedules = schedules;
        _graphs = graphs;
    }

    public async ValueTask<RegisteredStackStatus?> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_schedule.Snapshot is not { } runtime ||
            runtime.Configuration.CenteredExposure?.StackPreset != CenteredExposureProfile.RegisteredStack)
            return null;

        var graph = await _graphs.FindRegisteredStackGraphConflictAsync(runtime.Configuration, cancellationToken).ConfigureAwait(false);
        if (_schedules.FileConfigurationProfile is not { CenteredExposure.StackPreset: CenteredExposureProfile.RegisteredStack } file ||
            CenteredStackPreset.ReadCatalogPin(file.ProcessingSteps) is not { } filePin ||
            filePin == CenteredStackPreset.ReadCatalogPin(runtime.Configuration.Pipeline.Steps))
            return new(graph, false, null);

        var durable = await _schedules.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (durable.ActiveRevision.RevisionId != runtime.Revision.RevisionId)
            return new(graph, false, null); // Activation crossed this sample. The next check reads the new runtime.
        var draft = durable.PendingRevision is { Source: "file-draft" } pending &&
            CenteredStackPreset.ReadCatalogPin(pending.Profile.ProcessingSteps) == filePin
                ? pending.RevisionId : null;
        return new(graph, true, draft);
    }
}
