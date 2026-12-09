namespace HVO.SkyMonitor.Deployment.Contracts;

/// <summary>The fixed capacity that Silo needs on both the data and state filesystems.</summary>
public static class SiloCapacityReserve
{
    private const long GiB = 1024L * 1024 * 1024;

    public const long CatalogBytes = GiB / 4;
    public const long CleanupBytes = GiB / 4;
    public const long RecoveryMarginBytes = GiB;

    public static long InstallerBytes(long totalBytes)
        => Math.Max(10 * GiB, totalBytes / 20 + (totalBytes % 20 == 0 ? 0 : 1));
}
