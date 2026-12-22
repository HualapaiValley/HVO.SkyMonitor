using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Reconciliation needed before the active registered stack can use the selected graph and star catalog.</summary>
public sealed record RegisteredStackStatus(
    string? IncompatibleGraphRevisionId,
    string? CatalogGraphRevisionId,
    bool ScheduleCatalogPinMismatch,
    bool HasPendingScheduleDraft,
    string? CatalogDraftRevisionId);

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

        var filePin = _schedules.FileConfigurationProfile is
        { CenteredExposure.StackPreset: CenteredExposureProfile.RegisteredStack } file
                ? CenteredStackPreset.ReadCatalogPin(file.ProcessingSteps)
                : null;
        var graph = await _graphs.ReadRegisteredStackGraphStatusAsync(runtime.Configuration, filePin, cancellationToken)
            .ConfigureAwait(false);
        if (filePin is null || filePin == CenteredStackPreset.ReadCatalogPin(runtime.Configuration.Pipeline.Steps))
            return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, false, false, null);

        var durable = await _schedules.ReadInitializedSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var pending = durable.PendingRevision;
        var matchingDraft = pending is not null && CenteredStackPreset.ReadCatalogPin(pending.Profile.ProcessingSteps) == filePin
            ? pending.RevisionId : null;
        // Be conservative if an activation crossed the sample: the runtime above still used the old pin.
        return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, true, pending is not null, matchingDraft);
    }
}
