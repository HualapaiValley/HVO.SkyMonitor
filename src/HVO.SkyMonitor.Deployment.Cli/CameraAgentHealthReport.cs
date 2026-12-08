using System.Text.Json;

namespace HVO.SkyMonitor.Deployment;

internal static class CameraAgentHealthReport
{
    internal const string DiskPressureCheck = "disk-pressure";

    internal static string[] UnhealthyChecks(JsonElement report)
    {
        if (report.ValueKind != JsonValueKind.Object ||
            !HasString(report, "status", "Unhealthy") ||
            !report.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        // Descriptions and check data can be much longer than a diagnostic and can contain sensitive values.
        return checks.EnumerateArray()
            .Where(check => check.ValueKind == JsonValueKind.Object &&
                            HasString(check, "status", "Unhealthy") &&
                            check.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(name.GetString()))
            .Select(check => check.GetProperty("name").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasString(JsonElement element, string property, string value)
        => element.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String && item.GetString() == value;
}
