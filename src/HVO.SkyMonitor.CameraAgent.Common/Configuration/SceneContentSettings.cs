using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Common.Configuration;

public enum SceneStellarSelection
{
    Ranked,
    Exhaustive
}

public sealed record SceneDepth(
    [property: JsonRequired] int SkyMapMaximumObjects,
    [property: JsonRequired] SceneStellarSelection VirtualSkySelection,
    [property: JsonRequired] double VirtualSkyMaximumMagnitude,
    [property: JsonRequired] int VirtualSkyMaximumCandidates,
    [property: JsonRequired] double ProjectedSceneMaximumMagnitude,
    [property: JsonRequired] int ProjectedSceneMaximumResults,
    [property: JsonRequired] double MaximumLabelMagnitude);

public sealed record SceneContentProfile(
    [property: JsonRequired] SceneDepth Depth,
    [property: JsonRequired] IReadOnlyList<string> ConstellationIds,
    [property: JsonRequired] IReadOnlyList<string>? PresentationConstellationIds)
{
    public IReadOnlyList<string>? PresentationSubset()
        => PresentationConstellationIds?.Intersect(ConstellationIds, StringComparer.OrdinalIgnoreCase).ToArray();
}

/// <summary>One startup snapshot for capture and its immutable graph. The sky map reads its object limit live.</summary>
public sealed class SceneContentSettings(IConfiguration configuration)
{
    public const string ConfigurationKey = "CameraAgent:SceneContent:Profile";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<SceneStellarSelection>(allowIntegerValues: false) }
    };

    public static IReadOnlyDictionary<string, SceneDepth> DepthPresets { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, SceneDepth>(new Dictionary<string, SceneDepth>(StringComparer.Ordinal)
        {
            ["Fast"] = new(80, SceneStellarSelection.Ranked, 5.5, 80, 5.5, 150, 2.0),
            ["Standard"] = new(200, SceneStellarSelection.Ranked, 6.5, 2000, 6.5, 300, 2.5),
            ["Deep"] = new(1500, SceneStellarSelection.Ranked, 8.0, 2000, 8.0, 5000, 3.0),
            ["Exhaustive"] = new(5000, SceneStellarSelection.Exhaustive, 8.5, 65_536, 8.5, 8000, 3.5)
        });

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ConstellationPresets { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, IReadOnlyList<string>>(
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["None"] = [],
                ["Installer"] = Array.AsReadOnly(new[] { "CAS", "CYG", "LYR", "ORI", "UMA", "UMI" }),
                ["Northern"] = Array.AsReadOnly(new[] { "AND", "AQL", "ARI", "AUR", "BOO", "CAM", "CAS", "CEP", "COM", "CRB",
                    "CVN", "CYG", "DEL", "DRA", "GEM", "HER", "LAC", "LYN", "LYR", "PEG", "PER", "TRI", "UMA", "UMI" }),
                ["All"] = ConstellationNames.Abbreviations
            });

    public SceneContentProfile? Running { get; } = Parse(configuration[ConfigurationKey]);
    public SceneContentProfile? Configured => Parse(configuration[ConfigurationKey]);

    public static string IdentifyDepth(SceneDepth depth)
        => DepthPresets.FirstOrDefault(pair => pair.Value == depth).Key ?? "Custom";

    public static string IdentifyConstellations(IReadOnlyList<string> ids)
    {
        if (!ValidIds(ids)) return "Custom";
        var normalized = NormalizeIds(ids);
        return ConstellationPresets.FirstOrDefault(pair => pair.Value.SequenceEqual(normalized, StringComparer.Ordinal)).Key ?? "Custom";
    }

    public static IReadOnlyList<string> NormalizeIds(IEnumerable<string> ids)
        => Array.AsReadOnly(ids.Select(static id => id.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

    public static bool ValidIds(IReadOnlyList<string>? ids)
        => ids is not null && ids.Count <= ConstellationNames.Count && ids.All(static id => ConstellationNames.Find(id) is not null) &&
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Count;

    public static LegacySceneContent ReadLegacy(CameraModuleConfig? configuration, ISceneObjectBound bound)
    {
        ArgumentNullException.ThrowIfNull(bound);
        var projected = configuration is null ? null : CaptureProjectedSceneStager.ResolveOptions(configuration);
        var style = configuration is null ? new() : SceneContentPipeline.ReadStyle(configuration.Pipeline);
        var virtualCamera = string.Equals(configuration?.ModuleType, "VirtualSky", StringComparison.OrdinalIgnoreCase);
        var virtualOptions = virtualCamera
            ? configuration!.ModuleOptions?.Deserialize<VirtualSkyCameraModuleOptions>(SerializerOptions) ?? new()
            : new VirtualSkyCameraModuleOptions();
        var exhaustive = virtualOptions.StellarCandidateSelection == VirtualSkyStellarCandidateSelection.Exhaustive;
        var virtualLimit = exhaustive ? virtualOptions.MaximumResults : bound.VirtualSkyOverride ?? virtualOptions.BrightestCandidateCap;
        var pipelineIds = NormalizeIds(projected?.ConstellationIds ?? []);
        var virtualIds = virtualCamera ? NormalizeIds(virtualOptions.ConstellationIds) : null;
        var pipelineMagnitude = projected?.MaximumMagnitude ?? DepthPresets["Standard"].ProjectedSceneMaximumMagnitude;
        var pipelineResults = projected?.MaximumResults ?? DepthPresets["Standard"].ProjectedSceneMaximumResults;
        // Ordinary VirtualSky stages historically used the renderer's midpoint query.
        var depth = new SceneDepth(bound.Current, exhaustive ? SceneStellarSelection.Exhaustive : SceneStellarSelection.Ranked,
            virtualOptions.MaximumMagnitude, virtualLimit, virtualCamera ? virtualOptions.MaximumMagnitude : pipelineMagnitude,
            virtualCamera ? Math.Min(virtualLimit, ProjectedSceneJson.MaximumObjectCount) : pipelineResults, style.MaximumLabelMagnitude);
        var subset = style.ConstellationIds.Count == 0 ? null : NormalizeIds(style.ConstellationIds);
        return new(new(depth, virtualIds ?? pipelineIds, subset), pipelineIds, virtualIds, pipelineMagnitude, pipelineResults);
    }

    public static SceneContentProfile? Parse(string? json)
    {
        if (json is null) return null;
        try
        {
            var profile = JsonSerializer.Deserialize<SceneContentProfile>(json, SerializerOptions);
            if (profile is not { Depth: { } depth, ConstellationIds: { } ids } || !ValidIds(ids) ||
                profile.PresentationConstellationIds is { } subset && !ValidIds(subset) ||
                depth.SkyMapMaximumObjects is < 1 or > CameraAgentSkyMapProjection.MaximumConfigurableObjects ||
                !Enum.IsDefined(depth.VirtualSkySelection) || depth.VirtualSkyMaximumCandidates is < 1 or > 100_000 ||
                !ValidMagnitude(depth.VirtualSkyMaximumMagnitude) || !ValidMagnitude(depth.ProjectedSceneMaximumMagnitude) ||
                depth.ProjectedSceneMaximumResults is < 1 or > ProjectedSceneJson.MaximumObjectCount ||
                !ValidMagnitude(depth.MaximumLabelMagnitude))
                return null;
            return profile with
            {
                ConstellationIds = NormalizeIds(ids),
                PresentationConstellationIds = profile.PresentationConstellationIds is { } presentation
                    ? NormalizeIds(presentation) : null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(SceneContentProfile profile) => JsonSerializer.Serialize(profile, SerializerOptions);

    private static bool ValidMagnitude(double magnitude) => double.IsFinite(magnitude) && magnitude is >= -30 and <= 30;
}

public sealed record LegacySceneContent(SceneContentProfile Profile, IReadOnlyList<string> PipelineIds,
    IReadOnlyList<string>? VirtualIds, double PipelineMagnitude, int PipelineResults);
