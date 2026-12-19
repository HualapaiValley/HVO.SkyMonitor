using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

internal sealed class ProjectedSceneStageReconciliationService(
    IRawCaptureIngress rawIngress,
    IProjectedSceneStageOwnerProvider ownerProvider,
    IProjectedSceneStagingReconciler reconciler,
    RawIngressState state,
    RawIngressTelemetry telemetry,
    TimeProvider timeProvider,
    ProjectedSceneStageLifecycleCoordinator lifecycle,
    ILogger<ProjectedSceneStageReconciliationService> logger,
    Capture.CaptureAdmissionCoordinator? admission = null) : BackgroundService
{
    private static readonly TimeSpan BacklogDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PeriodicDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!await rawIngress.InitializeForOperationsAsync(stoppingToken).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            lifecycle.ConsumeReconciliationRequest();
            var passStarted = timeProvider.GetTimestamp();
            ProjectedSceneStageReconciliationResult? result;
            try
            {
                result = await TryReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                logger.ProjectedSceneStageReconciliationFailed(exception);
                result = new(0, 0, 1);
                state.SetProjectedSceneBacklog(1);
            }
            if (result is null)
            {
                try
                {
                    await admission!.CaptureRunningSignal.WaitAsync(PeriodicDelay, timeProvider, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Retry admission initialization even if no resume was signalled.
                }
            }
            else
            {
                await lifecycle.WaitForReconciliationRequestAsync(
                    result.BacklogCount > 0 ? BacklogDelay : PeriodicDelay, timeProvider, stoppingToken).ConfigureAwait(false);
                // A burst of settlements or capacity failures needs one pass. Leave admission a chance
                // to run between passes even when the signal never goes idle.
                var remaining = BacklogDelay - timeProvider.GetElapsedTime(passStarted);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal async ValueTask<ProjectedSceneStageReconciliationResult> ReconcileOnceAsync(
        CancellationToken cancellationToken)
        => await TryReconcileOnceAsync(cancellationToken).ConfigureAwait(false) ?? new(0, 0, 0);

    private async ValueTask<ProjectedSceneStageReconciliationResult?> TryReconcileOnceAsync(
        CancellationToken cancellationToken)
    {
        // Stage reconciliation deletes unowned stages, so it is held with retention. An admitted pass keeps its
        // maintenance lease until reconciliation returns.
        using var maintenance = await Capture.CaptureMaintenanceHold.EnterAsync(admission, cancellationToken).ConfigureAwait(false);
        if (maintenance.HeldBy is { } heldBy)
        {
            logger.MaintenanceHeld("Projected-scene stage reconciliation", heldBy);
            return null;
        }
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, maintenance.InterruptionToken);
        var passToken = interruption.Token;
        try
        {
            using var lease = await lifecycle.AcquireReconciliationLeaseAsync(passToken).ConfigureAwait(false);
            var owned = await ownerProvider.GetOwnedStageKeysAsync(passToken).ConfigureAwait(false);
            var protectedKeys = new HashSet<string>(owned, StringComparer.Ordinal);
            protectedKeys.UnionWith(lease.PendingStageKeys);
            var result = await reconciler.ReconcileAsync(protectedKeys, cancellationToken, maintenance.InterruptionToken).ConfigureAwait(false);
            telemetry.RecordProjectedSceneReconciliation(result);
            state.SetProjectedSceneBacklog(result.BacklogCount);
            return result;
        }
        catch (OperationCanceledException) when (maintenance.InterruptionToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Keep the existing backlog and cursor; the next pass rediscovers uninspected stages.
            return new(0, 0, 1);
        }
    }
}
