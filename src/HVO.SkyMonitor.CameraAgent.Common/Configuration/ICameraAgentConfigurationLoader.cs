using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Common.Configuration;

public sealed record InstallationConfigurationSnapshot(CameraModuleConfig Configuration, string? ConfigurationSha256);

public interface ICameraAgentConfigurationLoader
{
    Task<CameraModuleConfig> LoadAsync(CancellationToken cancellationToken);
    bool RetainedIntegrityRecoveryRequired => false;

    async Task RequestRetainedIntegrityScrubAsync(bool force, CancellationToken cancellationToken)
        => _ = await LoadForRetainedIntegrityScrubAsync(cancellationToken).ConfigureAwait(false);

    Task DrainRetainedIntegrityScrubAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task<CameraModuleConfig> LoadForRetainedIntegrityScrubAsync(CancellationToken cancellationToken)
        => LoadAsync(cancellationToken);

    internal Task<CameraModuleConfig> LoadForStartupReconciliationAsync(CancellationToken cancellationToken)
        => LoadForRetainedIntegrityScrubAsync(cancellationToken);

    // Strict retained-evidence checks belong to the protected read, not startup/recovery admission.
    Task<CameraModuleConfig> LoadForInstallationVerificationAsync(CancellationToken cancellationToken)
        => LoadAsync(cancellationToken);

    async Task<InstallationConfigurationSnapshot> LoadInstallationSnapshotAsync(CancellationToken cancellationToken)
        => new(await LoadForInstallationVerificationAsync(cancellationToken).ConfigureAwait(false), null);
}
