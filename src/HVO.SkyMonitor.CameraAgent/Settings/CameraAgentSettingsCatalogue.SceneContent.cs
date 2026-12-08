using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;

namespace HVO.SkyMonitor.CameraAgent.Settings;

internal static partial class CameraAgentSettingsCatalogue
{
    public const string SceneContentGroup = "sceneContent";
    internal const string DepthPresetKey = SceneContentGroup + ".depthPreset";
    internal const string SkyMapLimitKey = SceneContentGroup + ".skyMapMaximumObjects";
    internal const string VirtualSelectionKey = SceneContentGroup + ".virtualSkySelection";
    internal const string VirtualMagnitudeKey = SceneContentGroup + ".virtualSkyMaximumMagnitude";
    internal const string VirtualCandidatesKey = SceneContentGroup + ".virtualSkyMaximumCandidates";
    internal const string ProjectedMagnitudeKey = SceneContentGroup + ".projectedSceneMaximumMagnitude";
    internal const string ProjectedResultsKey = SceneContentGroup + ".projectedSceneMaximumResults";
    internal const string LabelMagnitudeKey = SceneContentGroup + ".maximumLabelMagnitude";
    internal const string ConstellationPresetKey = SceneContentGroup + ".constellationPreset";
    internal const string ConstellationIdsKey = SceneContentGroup + ".constellationIds";
    internal const string PresentationIdsKey = SceneContentGroup + ".presentationConstellationIds";

    private static IReadOnlyList<CameraAgentSettingDefinition> SceneContentDefinitions =>
    [
        SceneSetting(DepthPresetKey, "Depth preset", "Sets the four scene depth consumers.",
            CameraAgentSettingType.Enum, choices: SceneContentSettings.DepthPresets.Keys.Append("Custom").Select(Choice).ToArray()),
        SceneSetting(SkyMapLimitKey, "Sky-map object limit", "Maximum catalog objects on the sky map.",
            CameraAgentSettingType.Integer, 1, CameraAgentSkyMapProjection.MaximumConfigurableObjects, immediate: true),
        SceneSetting(VirtualSelectionKey, "VirtualSky selection", "Rank the candidates or evaluate the entire magnitude selection.",
            CameraAgentSettingType.Enum, choices: Enum.GetNames<SceneStellarSelection>().Select(Choice).ToArray()),
        SceneSetting(VirtualMagnitudeKey, "VirtualSky limiting magnitude", "Faintest magnitude admitted before exposure sensitivity is considered.",
            CameraAgentSettingType.Number, -30, 30),
        SceneSetting(VirtualCandidatesKey, "VirtualSky candidate limit", "Bound on stellar candidates.",
            CameraAgentSettingType.Integer, 1, 100_000),
        SceneSetting(ProjectedMagnitudeKey, "ProjectedScene limiting magnitude", "Faintest magnitude in the pipeline scene query.",
            CameraAgentSettingType.Number, -30, 30),
        SceneSetting(ProjectedResultsKey, "ProjectedScene result limit", "Bound on catalog objects in the pipeline query.",
            CameraAgentSettingType.Integer, 1, ProjectedSceneJson.MaximumObjectCount),
        SceneSetting(LabelMagnitudeKey, "Scene layer stellar label cutoff", "Faintest magnitude eligible for a stellar label.",
            CameraAgentSettingType.Number, -30, 30),
        SceneSetting(ConstellationPresetKey, "Constellation preset", "Sets the active figures for the pipeline and VirtualSky.",
            CameraAgentSettingType.Enum, choices: SceneContentSettings.ConstellationPresets.Select(pair =>
                new CameraAgentSettingChoice(pair.Key, PresetLabel(pair.Key), $"{pair.Value.Count} figures"))
                .Append(new("Custom", "Custom", "Choose individual figures.")).ToArray()),
        SceneSetting(ConstellationIdsKey, "Active constellation IDs", "Unique IAU abbreviations.",
            CameraAgentSettingType.StringList, choices: ConstellationNames.Abbreviations.Select(Choice).ToArray()),
        SceneSetting(PresentationIdsKey, "Presentation subset", "Leave unset to draw the active set. An empty list draws zero figures.",
            CameraAgentSettingType.StringList, nullable: true, choices: ConstellationNames.Abbreviations.Select(Choice).ToArray())
    ];

    private static string PresetLabel(string name) => name switch
    {
        "Installer" => "Installer default (6)",
        "Northern" => "Northern (24)",
        "All" => "All 88",
        _ => name
    };

    private static CameraAgentSettingChoice Choice(string value) => new(value, value, string.Empty);

    private static CameraAgentSettingDefinition SceneSetting(
        string key, string title, string description, CameraAgentSettingType type,
        double? minimum = null, double? maximum = null, bool immediate = false, bool nullable = false,
        IReadOnlyList<CameraAgentSettingChoice>? choices = null)
        => new()
        {
            Key = key,
            Group = SceneContentGroup,
            Title = title,
            Description = description,
            Type = type,
            Safety = CameraAgentSettingSafety.CaptureOutput,
            Application = immediate ? CameraAgentSettingApplication.Immediate : CameraAgentSettingApplication.Restart,
            Minimum = minimum,
            Maximum = maximum,
            AllowedValues = choices,
            Nullable = nullable,
            MaximumLength = type == CameraAgentSettingType.StringList ? ConstellationNames.Count : null,
            ConfigurationKey = SceneContentSettings.ConfigurationKey,
            Rule = type == CameraAgentSettingType.StringList
                ? value => SceneContentSettings.ValidIds((string[])value) ? null : $"{title} must contain unique IAU abbreviations."
                : null
        };
}
