using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

public sealed partial class BuilderHostInspector
{
    [Parameter, EditorRequired] public string Alias { get; set; } = "";

    private static (string Label, string Key)[] FieldsFor(string alias) => alias switch
    {
        "EnvironmentalAcquisition" => [("Enabled", "EnvironmentalAcquisition:Enabled")],
        "OrbitalElements" => [("Enabled", "OrbitalElements:Enabled"), ("Request timeout", "OrbitalElements:RequestTimeoutSeconds")],
        "TransientDetection" => [("Mode", "TransientDetection:Mode"), ("Required", "TransientDetection:Required")],
        "MeasuredTransientTrails" => [("Enabled", "ArtifactRead:MeasuredTransientTrailsEnabled")],
        "ReplayRunner" => [("Replay concurrency", "ProcessingGraphs:ReplayMaximumConcurrency"), ("Replay deadline", "ProcessingGraphs:ReplayDeadlineSeconds")],
        "SpaceWeather" => [("Enabled", "SpaceWeather:Enabled")],
        "TimeLapse" => [("Enabled", "TimeLapses:Enabled"), ("Maximum dimension", "TimeLapses:MaximumDimension")],
        "NightlyProducts" => [("Enabled", "NightlyProducts:Enabled"), ("Still source", "NightlyProducts:SourceNodeId")],
        _ => []
    };
}
