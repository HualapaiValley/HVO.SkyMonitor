using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

// The installer and CameraAgent use the same presentation definitions for new and migrated graphs.
internal static class InstallerPresentationGraph
{
    internal const int PreviewGeometryGeneration = 6;
    private static readonly JsonSerializerOptions OptionsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    internal static readonly string[] ConstellationIds = ["ORI", "UMA", "UMI", "CAS", "CYG", "LYR"];
    private static readonly string[] FrameFactsEnvironmentalKinds = ["AirTemperature", "RelativeHumidity", "AtmosphericPressure", "WindSpeed", "RainState", "CloudCover"];
    private static readonly string[] ProjectedSceneDependency = ["ProjectedScene"];
    private static readonly string[] CombinedPreviewDependencies = ["ProjectedScene", "CombinedPreview"];
    private static readonly string[] ManifestDependencies = ["CombinedPreview", "ScenePresentation", "EnvironmentPresentation", "CloudPresentation"];
    private static readonly string[] MaterializerDependencies = ["CombinedPreview", "ScenePresentation", "EnvironmentPresentation", "CloudPresentation", "OverlayManifest"];
    private static readonly string[] ManifestDependenciesWithoutCloud = ["CombinedPreview", "ScenePresentation", "EnvironmentPresentation"];
    private static readonly string[] MaterializerDependenciesWithoutCloud = ["CombinedPreview", "ScenePresentation", "EnvironmentPresentation", "OverlayManifest"];

    internal static CaptureProcessingStepConfig[] CreateSteps(int generation, bool cloud)
    {
        var modernPresentation = generation >= 3;
        var usePreviewGeometry = generation >= PreviewGeometryGeneration;
        int? overlayWidth = usePreviewGeometry ? null : 1936;
        int? overlayHeight = usePreviewGeometry ? null : 1216;
        return
        [
            Step("ScenePresentation", modernPresentation ? "SceneStylePresentationLayerV1" : "ScenePresentationLayer", 70, new
            {
                annotationOutputVariant = "scene-annotation-layer-v1",
                cardinalOutputVariant = "scene-cardinal-layer-v1",
                imageCircleOutputVariant = "scene-image-circle-layer-v1",
                constellationOutputVariant = "scene-constellation-layer-v1",
                constellationIds = ConstellationIds
            }, ProjectedSceneDependency),
            Step("EnvironmentPresentation", modernPresentation ? "FrameFactsPresentationLayerV1" : "EnvironmentPresentationLayer", 72, modernPresentation ? new
            {
                widthPixels = overlayWidth,
                heightPixels = overlayHeight,
                stackPreviewVariant = "combined-preview",
                environmentalKinds = FrameFactsEnvironmentalKinds,
                topLeftTemplate = "CAPTURE {{capture.sequence}}\n{{capture.width}} × {{capture.height}} PIXELS\nUTC {{time.captureLegacyUtc}}",
                topRightTemplate = "ACQUISITION\nSCHEDULE {{acquisition.scheduleProfile}}\nEXPOSURE {{acquisition.exposureSeconds|fixed3}} S\nGAIN {{acquisition.gain|fixed3}}\nOFFSET {{acquisition.offset|fixed1}}\nSETPOINT {{acquisition.sensorSetpointC|fixed1}} C",
                bottomLeftTemplate = "ENVIRONMENT\nAirTemperature {{environment.airTemperature}} C\nRelativeHumidity {{environment.relativeHumidity}} %\nAtmosphericPressure {{environment.atmosphericPressure}} Pa\nWindSpeed {{environment.windSpeed}} m/s\nRainState {{environment.rainState}} TRUE/FALSE\nCloudCover {{environment.cloudCover}} fraction [0,1]",
                bottomRightTemplate = "LINEAGE\nCATALOG {{lineage.catalog.name}} {{lineage.catalog.version}}\nCALIBRATION {{lineage.calibration.version}} / {{lineage.calibration.shortHash}}\nSTACK {{stack.count}} {{stack.integrationSeconds|fixed3}} S\nPROFILE {{lineage.processing.version}} / {{lineage.processing.shortHash}}"
            } : new
            {
                widthPixels = 1936,
                heightPixels = 1216,
                stackPreviewVariant = "combined-preview"
            }, CombinedPreviewDependencies),
            Step("OverlayManifest", "OverlayManifest", 80, modernPresentation ? new
            {
                useSceneStyle = true,
                useRichFrameFacts = true,
                environmentFactsVariant = "presentation-metadata-facts-v3",
                environmentVariant = "environment-layer-v2"
            } : new { },
                cloud ? ManifestDependencies : ManifestDependenciesWithoutCloud),
            Step("PresentationMaterializer", "PresentationMaterializer", 81, modernPresentation ? new
            {
                outputVariant = "installer-annotated-preview",
                useSceneStyle = true,
                useRichFrameFacts = true,
                environmentFactsVariant = "presentation-metadata-facts-v3",
                environmentVariant = "environment-layer-v2"
            } : new { outputVariant = "installer-annotated-preview" },
                cloud ? MaterializerDependencies : MaterializerDependenciesWithoutCloud),
        ];
    }

    private static CaptureProcessingStepConfig Step(string id, string type, int order, object options, IReadOnlyList<string> dependsOn)
        => new(type, id, order, JsonSerializer.SerializeToElement(options, OptionsJson), dependsOn,
            Publication: new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal));

    internal static bool IsRetiredLayer(string? type)
    {
        var kind = UnqualifiedKind(type);
        return kind.Equals("ScenePresentationLayer", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("ScenePresentationLayerCaptureProcessingStep", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("EnvironmentPresentationLayer", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("EnvironmentPresentationLayerCaptureProcessingStep", StringComparison.OrdinalIgnoreCase);
    }

    internal static string UnqualifiedKind(string? type)
    {
        var implementation = type?.Split(',', 2)[0].Trim() ?? string.Empty;
        return implementation[(implementation.LastIndexOf('.') + 1)..];
    }

    internal static IReadOnlyDictionary<string, CaptureProcessingStepConfig>? MatchLegacy(IReadOnlyList<JsonObject> steps)
    {
        var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            if (StringValue(step["id"]) is not { Length: > 0 } id || !byId.TryAdd(id, step))
                return null;
        }
        var cloud = byId.ContainsKey("CloudPresentation");
        var legacy = CreateSteps(cloud ? 2 : 1, cloud);
        var modern = CreateSteps(PreviewGeometryGeneration, cloud).ToDictionary(step => step.Id!, StringComparer.Ordinal);
        if (steps.Count(step => IsRetiredLayer(StringValue(step["type"]))) != 2 ||
            !MatchesProducer("ProjectedScene", "ProjectedScene") ||
            !MatchesProducer("CombinedPreview", "CombinedPreview") ||
            byId["CombinedPreview"]["options"] is not JsonObject previewOptions ||
            StringValue(previewOptions["outputVariant"]) != "combined-preview" ||
            cloud && !MatchesProducer("CloudPresentation", "CloudPresentationLayer"))
            return null;

        foreach (var expected in legacy)
        {
            if (!byId.TryGetValue(expected.Id!, out var actual)) return null;
            var normalized = (JsonObject)actual.DeepClone();
            var kind = UnqualifiedKind(StringValue(actual["type"]));
            if (IsRetiredLayer(expected.Type) &&
                (kind.Equals(expected.Type, StringComparison.OrdinalIgnoreCase) ||
                 kind.Equals(expected.Type + "CaptureProcessingStep", StringComparison.OrdinalIgnoreCase)))
                normalized["type"] = expected.Type;
            if (!JsonNode.DeepEquals(normalized, ToJson(expected))) return null;
        }

        // These consumers accept the same preview and metadata roles after migration. A custom
        // consumer may rely on an old artifact schema even when its output role is compatible.
        foreach (var (id, step) in byId)
        {
            if (modern.ContainsKey(id) || step["dependsOn"] is not JsonArray dependencies ||
                !dependencies.Any(input => StringValue(input) is { } name && legacy.Any(node =>
                    string.Equals(name.Trim(), node.Id, StringComparison.OrdinalIgnoreCase))))
                continue;
            if (id is "LocalStorage" or "ArchiveStorage" && StringValue(step["type"]) == "Storage" ||
                id == "Telemetry" && StringValue(step["type"]) == "Telemetry")
                continue;
            return null;
        }
        return modern;

        bool MatchesProducer(string id, string type) =>
            byId.TryGetValue(id, out var step) && StringValue(step["type"]) == type &&
            (step["enabled"] is null || JsonNode.DeepEquals(step["enabled"], JsonValue.Create(true)));
    }

    internal static JsonObject ToJson(CaptureProcessingStepConfig step)
        => JsonObject.Create(CaptureContractJson.SerializeToElement(step))!;

    internal static string? StringValue(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static CapturePipelineConfig? ProjectSavedPipeline(CapturePipelineConfig saved, CapturePipelineConfig file)
    {
        if (saved.SchemaVersion != CapturePipelineSchemaVersions.ExplicitV2 ||
            file.SchemaVersion != CapturePipelineSchemaVersions.ExplicitV2 ||
            !file.Steps.Any(static step => step.Type == "SceneStylePresentationLayerV1"))
            return null;
        var replacements = MatchLegacy(saved.Steps.Select(ToJson).ToArray());
        if (replacements is null || replacements.Any(pair => !file.Steps.Any(step =>
                step.Id == pair.Key && JsonNode.DeepEquals(ToJson(step), ToJson(pair.Value)))))
            return null;

        // A migrated file can restore the presentation fragment of an existing capture profile while
        // leaving that revision, its schedule, and its already-admitted captures' plans intact.
        return saved with
        {
            Steps = saved.Steps.Select(step => replacements.GetValueOrDefault(step.Id!) ?? step).ToArray()
        };
    }
}
