using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.Common.Observability;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace HVO.SkyMonitor.CameraAgent.Configuration;

internal enum ProductionProfilingMode
{
    Baseline,
    Enabled,
    Disabled
}

internal static class ProductionProfiling
{
    internal const string ConfigurationKey = "Telemetry:ProductionProfiling";

    internal static ProductionProfilingMode ReadMode(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        null or "" or "BASELINE" => ProductionProfilingMode.Baseline,
        "ENABLED" => ProductionProfilingMode.Enabled,
        "DISABLED" => ProductionProfilingMode.Disabled,
        _ => throw new InvalidOperationException("Telemetry:ProductionProfiling must be Baseline, Enabled, or Disabled.")
    };

    internal static void ConfigureMetrics(MeterProviderBuilder metrics) =>
        metrics.AddMeter(CameraAgentWorkloadTelemetry.MeterName, "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Components.Server.Circuits")
            .AddBoundedMetricViews();

    internal static Sampler CreateSampler() => SkyMonitorObservabilityExtensions.CreateProductionSampler();
}
