using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed partial class SiloStorageWorker(SiloInstalledStorage storage, RawCaptureIngress ingress, SqliteCenteredViews views,
    TimeProvider clock, ILogger<SiloStorageWorker> logger)
    : BackgroundService, IHealthCheck
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);
    private string _status = "silo-initializing";
    private string? _stagedRecoveryStatus;
    private bool _recoveryVerified;

    internal string Status => Volatile.Read(ref _status);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            string? previous = null;
            var sweep = true;
            var moreStaged = false;
            var lastSweep = clock.GetTimestamp();
            while (!stoppingToken.IsCancellationRequested)
            {
                var (status, more, continueStaged) = await CheckAndRecoverAsync(sweep, moreStaged, stoppingToken).ConfigureAwait(false);
                Volatile.Write(ref _status, status);
                if (status != previous)
                    ReportStatus(logger, status);
                previous = status;
                if (sweep) lastSweep = clock.GetTimestamp();
                moreStaged = continueStaged;

                // Signals must not defer the sweep or turn it into a per-capture operation.
                var remaining = IdleDelay - clock.GetElapsedTime(lastSweep);
                if (remaining > TimeSpan.Zero && !more && !moreStaged)
                    await storage.PublicationWakeup.WaitAsync(remaining, clock, stoppingToken).ConfigureAwait(false);
                sweep = clock.GetElapsedTime(lastSweep) >= IdleDelay;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // A deliberate worker stop completes cleanly even if the host is still running.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A storage failure is reported through dependency health without terminating capture host supervision.")]
    private async ValueTask<(string Status, bool More, bool MoreStaged)> CheckAndRecoverAsync(
        bool sweep, bool drainStaged, CancellationToken stoppingToken)
    {
        const int rawBatchSize = 16;
        const int viewBatchSize = 8;
        if (!sweep && !_recoveryVerified) return (Status, false, false);
        var verifyingBinding = sweep;
        try
        {
            if (sweep)
            {
                _recoveryVerified = false;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var started = CameraAgentWorkloadTelemetry.Start();
                var outcome = CameraAgentWorkloadTelemetry.Outcome.Failure;
                try
                {
                    await storage.VerifyReadinessAsync(deadline.Token).ConfigureAwait(false);
                    outcome = CameraAgentWorkloadTelemetry.Outcome.Success;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    outcome = CameraAgentWorkloadTelemetry.Outcome.Cancelled;
                    throw;
                }
                finally
                {
                    CameraAgentWorkloadTelemetry.Record(started, CameraAgentWorkloadTelemetry.Operation.SiloReadiness, outcome);
                }
            }
            verifyingBinding = false;

            var moreStaged = false;
            if (sweep || drainStaged)
            {
                // The raw ledger may already contain a quarantine or write-off. Only its owner advances raw groups.
                var resumed = await storage.Publisher.ResumeAsync(rawBatchSize, skipRawAdmissions: true, stoppingToken,
                    reconcileSpools: sweep).ConfigureAwait(false);
                _recoveryVerified = true;
                var recovery = resumed.FirstOrDefault(static outcome => outcome.BlockedCode is not null ||
                    outcome.CatalogState == "closed");
                _stagedRecoveryStatus = recovery?.BlockedCode ?? recovery?.CatalogOutcome;
                moreStaged = _stagedRecoveryStatus is null && resumed.Count == rawBatchSize &&
                    resumed.All(static outcome => outcome.State == SiloStagedState.Visible);
            }

            var raw = await ingress.PublishSiloAdmissionsAsync(rawBatchSize, stoppingToken, retryPending: sweep).ConfigureAwait(false);
            if (!ingress.SiloAdmissionsReady)
                return ("silo-initializing", false, moreStaged);

            var centered = await views.PublishSiloChangesAsync(viewBatchSize, stoppingToken, retryDeferred: sweep).ConfigureAwait(false);
            var status = raw.Status ?? centered.Status ?? _stagedRecoveryStatus;
            return (status ?? "silo-ready", raw.More || centered.More, moreStaged && status is null);
        }
        catch (Exception exception) when (exception is SiloStoreUnavailableException ||
            exception is OperationCanceledException && !stoppingToken.IsCancellationRequested)
        {
            return RequireRecoverySweep("silo-store-unavailable");
        }
        catch (Exception exception) when (exception is SiloCatalogDivergedException or SiloConflictException or SiloDataException)
        {
            ReportFailure(logger);
            return RequireRecoverySweep(verifyingBinding ? "silo-binding-refused" : "silo-reconciliation-refused");
        }
        catch (SiloSpoolFullException)
        {
            return RequireRecoverySweep("silo-publication-spool-full");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ReportFailure(logger);
            return RequireRecoverySweep("silo-staged-evidence-missing");
        }
        catch (Exception exception) when (exception is IOException)
        {
            ReportFailure(logger);
            return RequireRecoverySweep("silo-local-io-unavailable");
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            ReportFailure(logger);
            return RequireRecoverySweep("silo-worker-failed");
        }
    }

    private (string Status, bool More, bool MoreStaged) RequireRecoverySweep(string status)
    {
        _recoveryVerified = false;
        _stagedRecoveryStatus = null;
        return (status, false, false);
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = Status;
        return Task.FromResult(status == "silo-ready" ? HealthCheckResult.Healthy(status) : HealthCheckResult.Unhealthy(status));
    }

    [LoggerMessage(7397, LogLevel.Error, "CameraAgent Silo storage recovery failed")]
    private static partial void ReportFailure(ILogger logger);

    [LoggerMessage(7396, LogLevel.Information, "CameraAgent Silo storage state {Status}")]
    private static partial void ReportStatus(ILogger logger, string status);
}
