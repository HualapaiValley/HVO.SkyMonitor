using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    private const long ImageChangeHeadroomBytes = 256L * 1024 * 1024;

    private static void EnsureSiloUpgradeStorage(
        InstallationPaths paths, SiloInstallationIdentity silo, string? imageArchive, bool diskPressure = false)
    {
        var host = UpgradeStorageHostOverride.Value ?? LinuxHostEnvironment.Instance;
        var operations = host.MeasureFileSystem(paths.OperationsRoot);
        var state = host.MeasureFileSystem(paths.StateRoot);
        var data = host.MeasureFileSystem(silo.DataRoot);
        var storeBytes = CameraAgentStateSnapshot.StoreBytes(paths.StateRoot, CameraAgentStateInventory.Stores);
        var archiveBytes = imageArchive is null ? 0 : new FileInfo(imageArchive).Length;
        // The snapshot and carry trial are under operations. A restore copy is staged beside the live database.
        var operationsBytes = checked(3 * storeBytes + CameraAgentStateCounters.JournalRecordBytes(storeBytes) +
                                      archiveBytes + ImageChangeHeadroomBytes);
        var findings = new List<string>();
        if (diskPressure)
            findings.Add("The installed CameraAgent reports an unhealthy disk-pressure check. Its capture-admission hold must clear before upgrade.");

        CheckReleaseHeadroom(state, "CameraAgent state");
        if (state.FileSystem != data.FileSystem)
            CheckReleaseHeadroom(data, "Silo data");
        if (operations.FileSystem != state.FileSystem && operations.FileSystem != data.FileSystem)
            Check(operations, "lifecycle operations", operationsBytes);

        if (findings.Count > 0)
        {
            throw InstallerException.RefusedFormatted(
                $"Upgrade storage preflight refused. {string.Join(" ", findings)} Free space or grow the affected volume, then retry.");
        }

        void CheckReleaseHeadroom(HostFileSystemMeasurement volume, string name)
        {
            var releaseBytes = checked(SiloCapacityReserve.InstallerBytes(volume.TotalBytes) +
                SiloCapacityReserve.CatalogBytes + SiloCapacityReserve.CleanupBytes + SiloCapacityReserve.RecoveryMarginBytes);
            var required = checked(releaseBytes +
                (volume.FileSystem == operations.FileSystem ? operationsBytes : 0) +
                (volume.FileSystem == state.FileSystem ? storeBytes : 0));
            Check(volume, name, required, releaseBytes);
        }

        void Check(HostFileSystemMeasurement volume, string name, long required, long? releaseBytes = null)
        {
            if (volume.AvailableBytes >= required) return;
            var release = releaseBytes is { } bytes ? FormattableString.Invariant($", including the {bytes} byte disk-pressure release threshold") : "";
            var allowance = required > (releaseBytes ?? 0)
                ? " with the upgrade's database snapshot and recovery allowance"
                : "";
            findings.Add(FormattableString.Invariant(
                $"The {name} filesystem at '{CameraAgentStateDiagnostics.Identity(volume.MeasuredPath)}' is short by {required - volume.AvailableBytes} bytes ({volume.AvailableBytes} available, {required} required{release}{allowance})."));
        }
    }
}
