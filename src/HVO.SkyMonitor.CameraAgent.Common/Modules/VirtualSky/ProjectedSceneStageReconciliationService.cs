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
    private static readonly TimeSpan BacklogDelay = ProjectedSceneStageLifecycleCoordinator.MinimumPassInterval;
    private static readonly TimeSpan PeriodicDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!await rawIngress.InitializeForOperationsAsync(stoppingToken).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken).ConfigureAwait(false);
        var blockReported = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (lifecycle.OwnershipRetryRemaining > TimeSpan.Zero)
            {
                // Initialization already attempted and reported this read.
                blockReported = true;
                await WaitForOwnershipRetryAsync(stoppingToken).ConfigureAwait(false);
            }
            lifecycle.ConsumeReconciliationRequest();
            var passStarted = timeProvider.GetTimestamp();
            ProjectedSceneStageReconciliationResult? result;
            try
            {
                result = await TryReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
                if (blockReported && result is not null && !lifecycle.OwnershipBlocked)
                {
                    logger.ProjectedSceneStageOwnershipRestored();
                    blockReported = false;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                var blocked = lifecycle.OwnershipBlocked;
                if (blocked && exception is InvalidDataException)
                {
                    logger.ProjectedSceneStageOwnershipBlocked(
                        lifecycle.OwnershipFailures, lifecycle.OwnershipRetryDelay.TotalSeconds, exception);
                    blockReported = true;
                }
                else
                {
                    logger.ProjectedSceneStageReconciliationFailed(exception);
                }
                result = new(0, 0, 1);
                state.SetProjectedSceneBacklog(1, blocked);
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
                if (lifecycle.OwnershipBlocked)
                    await WaitForOwnershipRetryAsync(stoppingToken).ConfigureAwait(false);
                else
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

    // Settlements and staging pressure cannot repair retained evidence, so their requests do not shorten the
    // backoff. Verified ownership or an evidence repair ends the block, and its request ends this wait.
    private async ValueTask WaitForOwnershipRetryAsync(CancellationToken stoppingToken)
    {
        while (lifecycle.OwnershipRetryRemaining is var remaining && remaining > TimeSpan.Zero)
            await lifecycle.WaitForReconciliationRequestAsync(remaining, timeProvider, stoppingToken).ConfigureAwait(false);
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
            using var lease = await lifecycle.AcquireReconciliationLeaseAsync(
                ownerProvider.GetOwnedStageKeysAsync, passToken).ConfigureAwait(false);
            if (lease is null) return new(0, 0, 1);
            var result = await reconciler.ReconcileAsync(lease.ProtectedStageKeys, cancellationToken, maintenance.InterruptionToken).ConfigureAwait(false);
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
