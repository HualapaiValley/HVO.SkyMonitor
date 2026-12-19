using System.Diagnostics.Metrics;
using OpenTelemetry.Metrics;

namespace HVO.SkyMonitor.Common.Observability;

/// <summary>Both pull and push readers aggregate only dimensions with a bounded producer.</summary>
internal sealed class SkyMonitorMetricViews
{
    private const string Camera = "HVO.SkyMonitor.CameraAgent.";
    private static readonly double[] Seconds = [0.001, 0.005, 0.025, 0.1, 0.25, 1, 5, 15, 60, 300];
    private readonly double[] _milliseconds = Seconds.Select(static value => value * 1000).ToArray();

    internal void Configure(MeterProviderBuilder metrics) => metrics
        .SetMaxMetricStreams(512)
        .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
        .AddView(SelectView);

    internal MetricStreamConfiguration SelectView(Instrument instrument)
    {
        var meter = instrument.Meter.Name;
        var name = instrument.Name;
        if (meter == "Microsoft.AspNetCore.Hosting" && name != "http.server.request.duration" ||
            meter == "Microsoft.AspNetCore.Components.Server.Circuits" && name is not
                ("aspnetcore.components.circuit.active" or "aspnetcore.components.circuit.connected" or "aspnetcore.components.circuit.duration"))
        {
            return MetricStreamConfiguration.Drop;
        }

        // Selecting by instrument kind and UCUM unit also covers start jitter, capture intervals
        // and fetch latency. Backlog age and archive prefix lag use current-value gauges.
        var type = instrument.GetType();
        var tags = TagKeys(meter, name);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Histogram<>) &&
            instrument.Unit is "s" or "ms")
        {
            return new ExplicitBucketHistogramConfiguration
            {
                Boundaries = instrument.Unit == "s" ? Seconds : _milliseconds,
                TagKeys = tags,
                CardinalityLimit = 64
            };
        }

        return new MetricStreamConfiguration { TagKeys = tags, CardinalityLimit = 64 };
    }

    private static string[] TagKeys(string meter, string name) => meter switch
    {
        "System.Runtime" => ["gc.heap.generation", "cpu.mode", "gc.generation"],
        "Microsoft.AspNetCore.Hosting" or "System.Net.Http" => ["http.response.status_code"],
        "Microsoft.AspNetCore.Routing" => ["aspnetcore.routing.match_status", "aspnetcore.routing.is_fallback"],
        Camera + "Workload" => ["operation", "outcome", "event", "phase"],
        Camera + "Capture" => ["mode"],
        Camera + "CaptureControl" when name == "camera_agent.capture_control.admission.commands" => [],
        Camera + "CaptureControl" => ["cadence", "regime", "reason", "outcome", "segment"],
        Camera + "RawIngress" => ["root", "result", "outcome", "operation", "phase"],
        Camera + "CaptureLanes" => ["lane", "required", "outcome", "result"],
        // A stored step, recipe, variant, failure reason or lock caller can carry arbitrary text.
        Camera + "ProcessingGraph" when name == "camera_agent.processing.replay.dispositions" => ["outcome"],
        Camera + "ProcessingGraph" when name is "camera_agent.silo.archive.exact_version.misses" or
            "camera_agent.silo.archive.read.duration" => ["kind"],
        Camera + "ProcessingGraph" when name is "camera_agent.silo.archive.prefix.lag" or
            "camera_agent.silo.archive.receipt.oldest_due.age" => [],
        Camera + "ProcessingGraph" => ["role", "required", "outcome", "state", "execution.class"],
        Camera + "Calibration" => ["kind", "outcome", "state", "source", "boundary", "reason"],
        Camera + "Automation" => ["trigger", "outcome"],
        Camera + "DeploymentLocation" => ["operation", "outcome"],
        Camera + "EnvironmentalAcquisition" when name is "skymonitor.environment.local.journal.commits" or
            "skymonitor.environment.local.journal.commit.duration" or "skymonitor.environment.local.payload.size" => ["schema", "outcome"],
        Camera + "EnvironmentalAcquisition" => ["trigger", "observation_kind", "outcome", "reason", "association_status"],
        Camera + "OrbitalElements" => ["outcome", "disposition"],
        Camera + "SmallBodies" when name == "hvo.small_bodies.refresh.attempts" => ["outcome"],
        Camera + "SpaceWeather" => ["product", "outcome", "family", "kind", "scope"],
        Camera + "ReplayRunner" => ["outcome", "direction", "kind"],
        Camera + "CausalSatellite" => ["outcome", "disposition"],
        Camera + "Transients" => ["stage", "outcome", "kind"],
        Camera + "Notifications" => ["test", "outcome"],
        Camera + "Operator" when name.StartsWith("hvo.transient.operator.", StringComparison.Ordinal) => ["outcome"],
        Camera + "Operator" when name == "camera_agent.api_key.authentications" => ["outcome"],
        _ => []
    };
}
