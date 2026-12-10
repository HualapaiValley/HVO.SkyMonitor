using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

public sealed record CameraAgentSiloCapacity(long TotalBytes, long AvailableBytes, long InstallerReserveBytes,
    long? StateAvailableBytes, long? StateInstallerReserveBytes, long RestoreCaptureReserveBytes, long CatalogReserveBytes,
    long CleanupReserveBytes, long RecoveryMarginBytes, long InFlightReservedBytes, long NextCaptureBytes, long ReclaimLimitBytes)
{
    public decimal AdmissionHoldFloorBytes { get; init; }
    public decimal AdmissionReleaseFloorBytes { get; init; }
    public decimal? StateAdmissionHoldFloorBytes { get; init; }
    public decimal PressureReclamationThresholdBytes { get; init; }
    public bool PressureReclamationActive { get; init; }
}

public sealed record CameraAgentSiloReclamation(long? LastObservedTrashBytes, int PendingVersions, long PendingMeasuredBytes,
    bool DeleteUnsettled);

public sealed record CameraAgentSiloOperationsStatus(string Profile, string LocalPublicationState, bool LocalDisplayReady,
    string CaptureAdmissionState, CameraAgentSiloCapacity? Capacity, long? RawStagedBytes, long? PublicationStagedBytes,
    long StagingMaximumBytes, int StagingMaximumFiles, long RestoreCacheBytes, long RestoreCacheMaximumBytes,
    string RetentionState, CameraAgentSiloReclamation? Reclamation, CameraAgentSiloArchiveStatus Archive, IReadOnlyList<string> Alarms);

public interface ICameraAgentSiloOperations
{
    CameraAgentSiloOperationsStatus ReadStatus();
}

internal sealed class CameraAgentSiloOperations(SiloInstalledStorage storage, SiloInstalledSettings settings,
    SiloStorageWorker publication, SiloRetentionWorker retention, ICameraAgentSiloArchive archive,
    CaptureAdmissionCoordinator admission, RawCaptureIngress raw, RawIngressState ingress) : ICameraAgentSiloOperations
{
    public CameraAgentSiloOperationsStatus ReadStatus()
    {
        var local = publication.Status;
        var (capacity, diskPressure) = retention.RefreshCapacity();
        var spoolPressure = raw.SiloPressureRelease is not null;
        var control = admission.Snapshot;
        var rawState = ingress.Snapshot;
        var bindingVerified = storage.BindingVerified;
        var rawReady = raw.SiloAdmissionsReady;
        var capture = control.State != CaptureAdmissionState.Running ? control.State.ToString() :
            !bindingVerified ? "storage-binding-unverified" :
            capacity is null ? "capacity-unknown" :
            diskPressure ? "disk-pressure" :
            spoolPressure ? "staging-pressure" :
            !rawReady || rawState.Availability is RawIngressAvailability.Unhealthy or RawIngressAvailability.Initializing
                ? "raw-ingress-unavailable" :
            local == "silo-store-unavailable" ? "staging-locally" : "accepting";
        var retentionState = retention.Status;
        var archiveState = archive.Status;
        var alarms = new List<string>();
        if (capacity is null) alarms.Add("capacity-unavailable");
        if (diskPressure) alarms.Add("disk-pressure");
        if (spoolPressure) alarms.Add("staging-pressure");
        if (local != "silo-ready") alarms.Add(local);
        if (retentionState is "awaiting-physical-reclamation" or "unsettled-delete" or "reconciliation-blocked" or
            "catalog-diverged" or "catalog-authority-incomplete")
            alarms.Add(retentionState);
        if (archiveState.State is "blocked" or "failed") alarms.Add("archive-" + archiveState.State);

        CameraAgentSiloReclamation? reclamation = null;
        try
        {
            var observed = storage.ReadReclamation();
            reclamation = new(observed.TrashBytes, observed.Pending, observed.MeasuredBytes, observed.DeleteUnsettled);
            if (observed.DeleteUnsettled && !alarms.Contains("unsettled-delete"))
                alarms.Add("unsettled-delete");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or System.Text.Json.JsonException)
        {
            alarms.Add("reclamation-state-unavailable");
        }

        return new(archiveState.ReplicationEnabled ? "local-with-archive" :
            archiveState.StoreId is not null ? "local-with-archive-reads" : "local-only",
            local, bindingVerified && rawReady &&
                local is not ("silo-initializing" or "silo-store-unavailable" or "silo-local-io-unavailable" or
                    "silo-binding-refused" or "silo-reconciliation-refused" or "silo-worker-failed"),
            capture, capacity, rawReady ? rawState.PendingBytes : null, storage.PublicationSpoolBytes,
            settings.MaximumStagedBytes, settings.MaximumStagedFiles, storage.RestoreCacheBytes,
            settings.RestoreCacheMaximumBytes, retentionState, reclamation, archiveState, alarms);
    }
}

internal sealed class SiloArchiveHealthCheck(ICameraAgentSiloArchive archive) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = archive.Status;
        return Task.FromResult(status.State switch
        {
            "disabled" => HealthCheckResult.Healthy("Optional Silo archive verification is disabled.",
                new Dictionary<string, object>(StringComparer.Ordinal) { ["Availability"] = "Disabled" }),
            "reachable" => HealthCheckResult.Healthy("Optional Silo archive verification is reachable."),
            "pending" => HealthCheckResult.Degraded("Optional Silo archive verification has pending work."),
            _ => HealthCheckResult.Degraded("Optional Silo archive verification is unavailable.")
        });
    }
}
