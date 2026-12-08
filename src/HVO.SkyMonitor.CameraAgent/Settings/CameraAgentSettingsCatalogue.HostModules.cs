using HVO.SkyMonitor.Processing.SpaceWeather;

namespace HVO.SkyMonitor.CameraAgent.Settings;

internal static partial class CameraAgentSettingsCatalogue
{
    public const string EnvironmentalAcquisitionGroup = "environmentalAcquisition";
    public const string ArtifactReadGroup = "artifactRead";
    public const string ProcessingGraphsGroup = "processingGraphs";
    public const string MeteorModeKey = TransientDetectionGroup + ".mode";
    public const string MeteorRequiredKey = TransientDetectionGroup + ".required";
    public const string MeteorCandidateTimeoutMinutesKey = TransientDetectionGroup + ".candidateTimeoutMinutes";

    private const string EnvironmentalSection = "CameraAgent:EnvironmentalAcquisition";
    private const string ArtifactReadSection = "CameraAgent:ArtifactRead";
    private const string ProcessingGraphsSection = "CameraAgent:ProcessingGraphs";
    private const string OrbitalSection = "CameraAgent:OrbitalElements";
    private const string TransientSection = "CameraAgent:TransientDetection";
    private const string SwpcSection = "CameraAgent:SpaceWeather";

    internal static bool IsHostModuleGroup(string group) => group is EnvironmentalAcquisitionGroup or ArtifactReadGroup
        or ProcessingGraphsGroup or OrbitalElementsGroup or SpaceWeatherGroup or TransientDetectionGroup;

    private static CameraAgentSettingsGroup CreateEnvironmentalAcquisitionGroup() => new(EnvironmentalAcquisitionGroup,
        "Environmental acquisition", "Controls collection of weather observations from configured sources.", SettingsFileStore,
        [
            FeatureSwitch(EnvironmentalAcquisitionGroup, EnvironmentalSection + ":Enabled", "Environmental acquisition",
                "Collect observations. Enabling requires a configured environmental source.", CameraAgentSettingApplication.Restart),
            AutomationInteger(EnvironmentalAcquisitionGroup, EnvironmentalSection, "MaximumConcurrency", "Maximum concurrency", 1, 16, 4),
            AutomationInteger(EnvironmentalAcquisitionGroup, EnvironmentalSection, "QueueCapacity", "Queue capacity", 16, 10_000, 256),
            AutomationInteger(EnvironmentalAcquisitionGroup, EnvironmentalSection, "SourceTimeoutMilliseconds", "Source timeout", 100, 120_000, 5_000, "ms")
        ]);

    private static CameraAgentSettingsGroup CreateOrbitalElementsGroup() => new(OrbitalElementsGroup, "Orbital refresh",
        OrbitalRefreshEnabled.Description, SettingsFileStore,
        [
            OrbitalRefreshEnabled,
            AutomationInteger(OrbitalElementsGroup, OrbitalSection, "RequestTimeoutSeconds", "Request timeout", 1, 30, 30, "s"),
            AutomationInteger(OrbitalElementsGroup, OrbitalSection, "MaximumRetainedSnapshots", "Retained snapshots", 2, 64, 12),
            AutomationInteger(OrbitalElementsGroup, OrbitalSection, "MinimumRetentionHours", "Minimum retention", 1, 720, 48, "h"),
            AutomationInteger(OrbitalElementsGroup, OrbitalSection, "StaleAfterHours", "Refresh overdue after", 3, 168, 12, "h")
        ]);

    private static CameraAgentSettingsGroup CreateTransientDetectionGroup() => new(TransientDetectionGroup, "Meteor lane",
        "Configure the on-camera meteor detector at the next CameraAgent start.", SettingsFileStore,
        [
            AutomationChoice(TransientDetectionGroup, TransientSection, "Mode", "Meteor-lane mode", "Off",
                [new("Off", "Off", "Stop admitting work to the meteor lane."), new("Edge", "Edge", "Detect meteor candidates on this CameraAgent.")]),
            HostSwitch(TransientDetectionGroup, TransientSection, "Required", "Require meteor detection"),
            AutomationInteger(TransientDetectionGroup, TransientSection, "CandidateTimeoutMinutes", "Candidate timeout", 1, 10_080, 10, "min"),
            AutomationInteger(TransientDetectionGroup, TransientSection, "MaximumAttempts", "Maximum attempts", 1, 100, 5),
            HostNumber(TransientDetectionGroup, TransientSection, "StarMaximumMagnitude", "Star mask magnitude", -30, 30, 8, "mag"),
            AutomationInteger(TransientDetectionGroup, TransientSection, "StarMaximumResults", "Star mask results", 1, 100_000, 2_000),
            HostNumber(TransientDetectionGroup, TransientSection, "StarSupportRadiusSourcePixels", "Star support radius", 0.5, 256, 5, "px"),
            HostSwitch(TransientDetectionGroup, TransientSection, "CausalSatelliteAssociationEnabled", "Associate candidates with predicted satellites")
        ]);

    private static CameraAgentSettingsGroup CreateArtifactReadGroup() => new(ArtifactReadGroup, "Artifact reading",
        "Controls measured-trail composition in retained presentations.", SettingsFileStore,
        [
            HostSwitch(ArtifactReadGroup, ArtifactReadSection, "MeasuredTransientTrailsEnabled", "Show measured transient trails", enabled: true)
        ]);

    private static CameraAgentSettingsGroup CreateProcessingGraphsGroup() => new(ProcessingGraphsGroup, "Processing execution",
        "Limits live processing and replay of archived captures.", SettingsFileStore,
        [
            AutomationInteger(ProcessingGraphsGroup, ProcessingGraphsSection, "ReplayMaximumConcurrency", "Replay concurrency", 1, 4, 1),
            AutomationInteger(ProcessingGraphsGroup, ProcessingGraphsSection, "ReplayDeadlineSeconds", "Replay deadline", 1, 86_400, 3_600, "s"),
            AutomationInteger(ProcessingGraphsGroup, ProcessingGraphsSection, "LiveDeadlineSeconds", "Live deadline", 1, 86_400, 300, "s")
        ]);

    private static CameraAgentSettingsGroup CreateSpaceWeatherGroup()
    {
        var products = Enum.GetNames<SwpcProduct>();
        var productChoices = products.Select(static name => new CameraAgentSettingChoice(name, name, name)).ToArray();
        return new(SpaceWeatherGroup, "Space weather", SpaceWeatherEnabled.Description, SettingsFileStore,
        [
            SpaceWeatherEnabled,
            new()
            {
                Key = SpaceWeatherGroup + ".products",
                Group = SpaceWeatherGroup,
                Title = "SWPC products",
                Description = "Select which approved products to collect. Choose at least one.",
                Type = CameraAgentSettingType.StringList,
                Safety = CameraAgentSettingSafety.Descriptive,
                Application = CameraAgentSettingApplication.Restart,
                ConfigurationKey = SwpcSection + ":Products",
                MaximumLength = products.Length,
                AllowedValues = productChoices,
                Default = products,
                Rule = value => value is string[] names && names.Length > 0 &&
                    names.Distinct(StringComparer.Ordinal).Count() == names.Length &&
                    names.All(name => products.Contains(name, StringComparer.Ordinal))
                    ? null : "Choose distinct SWPC products from " + string.Join(", ", products) + "."
            }
        ]);
    }

    private static CameraAgentSettingDefinition HostSwitch(string group, string section, string leaf, string title, bool enabled = false)
        => AutomationChoice(group, section, leaf, title, enabled ? "true" : "false",
            [new("false", "Off", "Disabled"), new("true", "On", "Enabled")]);

    private static CameraAgentSettingDefinition HostNumber(
        string group, string section, string leaf, string title, double minimum, double maximum, double value, string unit) => new()
        {
            Group = group,
            Key = AutomationKey(group, leaf),
            Title = title,
            Description = title,
            Type = CameraAgentSettingType.Number,
            Safety = CameraAgentSettingSafety.CaptureOutput,
            Application = CameraAgentSettingApplication.Restart,
            ConfigurationKey = section + ":" + leaf,
            Minimum = minimum,
            Maximum = maximum,
            Default = value,
            Unit = unit
        };
}
