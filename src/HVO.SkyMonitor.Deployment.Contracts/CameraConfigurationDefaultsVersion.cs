using System.Globalization;

namespace HVO.SkyMonitor.Deployment.Contracts;

/// <summary>Identifies the installer defaults supported by both the installer and CameraAgent.</summary>
public static class CameraConfigurationDefaultsVersion
{
    public const int LatestGeneration = 5;
    public const string IdPrefix = "installer-defaults-";

    public static string LatestId => GetId(LatestGeneration);

    public static string GetId(int generation) => IdPrefix + generation.ToString(CultureInfo.InvariantCulture);
}
