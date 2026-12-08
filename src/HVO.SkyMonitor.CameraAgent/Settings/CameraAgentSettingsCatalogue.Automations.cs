using HVO.SkyMonitor.CameraAgent.Common.Options;


namespace HVO.SkyMonitor.CameraAgent.Settings;

internal static partial class CameraAgentSettingsCatalogue
{
    public const string TimeLapsesGroup = "timeLapses";
    public const string NightlyProductsGroup = "nightlyProducts";
    public const string TransientDetectionGroup = "transientDetection";
    public const string StillSourceKey = NightlyProductsGroup + ".sourceNodeId";
    public const string MeteorModeKey = TransientDetectionGroup + ".mode";
    public const string NightlySection = "CameraAgent:NightlyProducts";
    public const string VideoSection = "CameraAgent:TimeLapses";

    internal static bool IsAutomationGroup(string group) => group is TimeLapsesGroup or NightlyProductsGroup or TransientDetectionGroup;

    private static CameraAgentSettingsGroup CreateTimeLapseGroup() => new(TimeLapsesGroup, "Time-lapse preset",
        "Shared settings for future hourly and daily video requests.", SettingsFileStore,
        [
            AutomationSwitch(TimeLapsesGroup, VideoSection, "Enable time-lapse generation"),
            AutomationInteger(TimeLapsesGroup, VideoSection, "MaximumDimension", "Maximum output dimension", 128, 1280, 1280, "px"),
            AutomationChoice(TimeLapsesGroup, VideoSection, "Timing:Compression", "Playback compression", "180", [new("180", "180×", "About 20 seconds per hour of captured time."), new("300", "300×", "About 12 seconds per hour of captured time.")]),
            AutomationInteger(TimeLapsesGroup, VideoSection, "Timing:MaximumHoldSeconds", "Maximum frame hold", 1, 300, 60, "s"),
            AutomationInteger(TimeLapsesGroup, VideoSection, "Timing:FallbackCadenceSeconds", "Fallback cadence", 1, 300, 5, "s"),
            AutomationChoice(TimeLapsesGroup, VideoSection, "Frames:StackCount", "Frame stack", "3", [new("1", "1 frame", "Render each displayed capture individually."), new("3", "3 frames", "Combine up to three captures per displayed frame.")]),
            AutomationInteger(TimeLapsesGroup, VideoSection, "Frames:JpegQuality", "Frame JPEG quality", 1, 100, 92),
        ]);

    private static CameraAgentSettingsGroup CreateNightlyProductsGroup() => new(NightlyProductsGroup, "Still-product preset",
        "Shared settings for Keogram, Star trail and Daily Summary.", SettingsFileStore,
        [
            AutomationSwitch(NightlyProductsGroup, NightlySection, "Enable still generation"),
            new()
            {
                Key = StillSourceKey, Group = NightlyProductsGroup, Title = "Published still source",
                Description = "Select a durable fixed-transfer preview in the active graph.",
                Type = CameraAgentSettingType.Enum, Nullable = true, Safety = CameraAgentSettingSafety.CaptureOutput,
                Application = CameraAgentSettingApplication.Restart, ConfigurationKey = NightlySection + ":SourceNodeId"
            },
            AutomationInteger(NightlyProductsGroup, NightlySection, "KeogramColumnSeconds", "Keogram column width", 1, 3600, 60, "s"),
            AutomationInteger(NightlyProductsGroup, NightlySection, "KeogramMaximumGapSeconds", "Keogram maximum frame gap", 1, 86_400, 300, "s"),
            AutomationInteger(NightlyProductsGroup, NightlySection, "KeogramMaximumGapColumnCount", "Maximum gap columns", 1, 65_536, 64),
            AutomationInteger(NightlyProductsGroup, NightlySection, "KeogramMaximumColumnCount", "Maximum keogram width", 2, 65_536, 16_384),
            AutomationInteger(NightlyProductsGroup, NightlySection, "MaximumSegmentSources", "Sources per segment", 1, NightlyProductLimits.MaximumRecipeSources, 32),
            AutomationInteger(NightlyProductsGroup, NightlySection, "MaximumSegmentsPerRun", "Maximum segments per run", 1, 256, 256),
            AutomationInteger(NightlyProductsGroup, NightlySection, "RenditionJpegQuality", "Rendition JPEG quality", 1, 100, 90)
        ]);

    private static CameraAgentSettingsGroup CreateTransientDetectionGroup() => new(TransientDetectionGroup, "Meteor lane",
        "Select the on-camera meteor detector mode at the next CameraAgent start.", SettingsFileStore,
        [
            AutomationChoice(TransientDetectionGroup, "CameraAgent:TransientDetection", "Mode", "Meteor-lane mode", "Off",
                [new("Off", "Off", "Stop admitting work to the meteor lane."), new("Edge", "Edge", "Detect meteor candidates on this CameraAgent.")])
        ]);

    private static CameraAgentSettingDefinition AutomationSwitch(string group, string section, string title)
        => AutomationChoice(group, section, "Enabled", title, "false", [new("false", "Disabled", "Deactivate the shared producer preset."), new("true", "Enabled", "Make the shared producer preset available for scheduling.")]);

    private static CameraAgentSettingDefinition AutomationChoice(
        string group, string section, string leaf, string title, string value, IReadOnlyList<CameraAgentSettingChoice> choices)
        => new()
        {
            Group = group,
            Key = AutomationKey(group, leaf),
            Title = title,
            Description = title,
            Type = CameraAgentSettingType.Enum,
            Safety = CameraAgentSettingSafety.CaptureOutput,
            Application = CameraAgentSettingApplication.Restart,
            ConfigurationKey = section + ":" + leaf,
            Default = value,
            AllowedValues = choices
        };

    private static CameraAgentSettingDefinition AutomationInteger(
        string group, string section, string leaf, string title, int minimum, int maximum, int value, string? unit = null)
        => new()
        {
            Group = group,
            Key = AutomationKey(group, leaf),
            Title = title,
            Description = title,
            Type = CameraAgentSettingType.Integer,
            Safety = CameraAgentSettingSafety.CaptureOutput,
            Application = CameraAgentSettingApplication.Restart,
            ConfigurationKey = section + ":" + leaf,
            Default = value,
            Minimum = minimum,
            Maximum = maximum,
            Unit = unit
        };

    private static string AutomationKey(string group, string leaf)
        => group + "." + string.Join('.', leaf.Split(':').Select(static segment => char.ToLowerInvariant(segment[0]) + segment[1..]));
}
