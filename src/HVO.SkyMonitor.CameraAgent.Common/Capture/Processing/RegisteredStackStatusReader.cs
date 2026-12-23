using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Reconciliation needed before the active registered stack can use the selected graph and star catalog.</summary>
public sealed record RegisteredStackStatus(
    string? IncompatibleGraphRevisionId,
    string? CatalogGraphRevisionId,
    bool ScheduleCatalogPinMismatch,
    bool CatalogDraftEquipmentMismatch,
    string? CatalogDraftRevisionId,
    long? CatalogHistoryRevisionNumber,
    bool CatalogRecoveryIsRollback);

/// <summary>Reads the active runtime and durable selections without activating graphs or schedule revisions.</summary>
public sealed class RegisteredStackStatusReader
{
    private readonly CaptureScheduleRuntimeCoordinator _schedule;
    private readonly SqliteCaptureScheduleStore _schedules;
    private readonly ProcessingGraphOperationsCoordinator _graphs;
    private readonly Func<IAstrometricCatalogSource?> _catalog;

    internal RegisteredStackStatusReader(CaptureScheduleRuntimeCoordinator schedule,
        SqliteCaptureScheduleStore schedules, ProcessingGraphOperationsCoordinator graphs,
        Func<IAstrometricCatalogSource?> catalog)
    {
        _schedule = schedule;
        _schedules = schedules;
        _graphs = graphs;
        _catalog = catalog;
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
        if (filePin is null ||
            await CenteredStackPreset.MatchesCatalogAsync(CenteredStackPreset.ReadCatalogPins(runtime.Configuration.Pipeline.Steps),
                filePin, _catalog(), cancellationToken).ConfigureAwait(false))
            return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, false, false, null, null, false);

        var (durable, pendingEquipmentCompatible, history) =
            await _schedules.ReadCatalogRecoveryStateAsync(cancellationToken).ConfigureAwait(false);
        // An equipment-incompatible draft can still supply its pin as the editor's basis.
        if (durable.PendingRevision is { } pending &&
            await MatchesRegisteredRevisionAsync(pending, filePin, cancellationToken).ConfigureAwait(false))
            return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, true,
                !pendingEquipmentCompatible, pendingEquipmentCompatible ? pending.RevisionId : null,
                null, pending.RevisionNumber < durable.ActiveRevision.RevisionNumber);

        foreach (var revision in history)
        {
            if (revision.RevisionId != durable.ActiveRevision.RevisionId &&
                await MatchesRegisteredRevisionAsync(revision, filePin, cancellationToken).ConfigureAwait(false))
                return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, true, false, null,
                    revision.RevisionNumber, revision.RevisionNumber < durable.ActiveRevision.RevisionNumber);
        }
        return new(graph.IncompatibleRevisionId, graph.CatalogMismatchRevisionId, true, false, null, null, false);
    }

    private async ValueTask<bool> MatchesRegisteredRevisionAsync(CaptureScheduleRevisionSnapshot revision,
        MeasuredAstrometryCatalogSelection installedPin, CancellationToken cancellationToken) =>
        revision.Profile.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack &&
        await MatchesScheduleAsync(revision.Profile.ProcessingSteps, installedPin, cancellationToken).ConfigureAwait(false);

    private async ValueTask<bool> MatchesScheduleAsync(IReadOnlyList<CaptureProcessingStepConfig> steps,
        MeasuredAstrometryCatalogSelection installedPin, CancellationToken cancellationToken)
    {
        var pins = CenteredStackPreset.ReadCatalogPins(steps).ToArray();
        return pins.Length != 0 &&
            await CenteredStackPreset.MatchesCatalogAsync(pins, installedPin, _catalog(), cancellationToken).ConfigureAwait(false);
    }
}
