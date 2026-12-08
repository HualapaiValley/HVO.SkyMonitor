using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Projects scene settings into the graph frozen for a newly admitted capture.</summary>
internal static class SceneContentPipeline
{
    private const string ProjectedScene = "ProjectedScene";
    private const string SceneStyle = "SceneStylePresentationLayerV1";
    private static readonly JsonNodeOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal static CapturePipelineConfig Apply(CapturePipelineConfig pipeline, SceneContentProfile profile)
    {
        bool changed = false;
        var steps = pipeline.Steps.Select(step =>
        {
            if (step.Enabled == false || !IsSceneStep(step) && !IsStyleStep(step)) return step;
            var options = step.Options is { ValueKind: JsonValueKind.Object } input
                ? JsonNode.Parse(input.GetRawText(), Options)!.AsObject() : new JsonObject(Options);
            if (IsSceneStep(step))
            {
                // Historical independent prediction is astrometry. The VirtualSky compatibility pass
                // migrates it to its own node before applying the presentation query.
                if (options["independentPrediction"]?.GetValue<bool>() == true) return step;
                options["maximumMagnitude"] = profile.Depth.ProjectedSceneMaximumMagnitude;
                options["maximumResults"] = profile.Depth.ProjectedSceneMaximumResults;
                options["constellationIds"] = JsonSerializer.SerializeToNode(profile.ConstellationIds);
            }
            else
            {
                var subset = profile.PresentationSubset();
                options["maximumLabelMagnitude"] = profile.Depth.MaximumLabelMagnitude;
                options["constellationIds"] = JsonSerializer.SerializeToNode(subset ?? []);
                if (subset is { Count: 0 }) options["drawConstellationLines"] = false;
            }
            var settings = JsonSerializer.SerializeToElement(options);
            if (step.Options is { } prior && JsonElement.DeepEquals(prior, settings)) return step;
            changed = true;
            return step with { Options = settings };
        }).ToArray();
        return changed ? pipeline with { Steps = steps } : pipeline;
    }

    internal static SceneStylePresentationStepOptions ReadStyle(CapturePipelineConfig pipeline)
        => pipeline.Steps.FirstOrDefault(step => step.Enabled != false && IsStyleStep(step))?.Options
            ?.Deserialize<SceneStylePresentationStepOptions>(SerializerOptions) ?? new();

    private static bool IsSceneStep(CaptureProcessingStepConfig step)
        => string.Equals(step.Type, ProjectedScene, StringComparison.OrdinalIgnoreCase);

    private static bool IsStyleStep(CaptureProcessingStepConfig step)
        => string.Equals(step.Type, SceneStyle, StringComparison.OrdinalIgnoreCase);
}
