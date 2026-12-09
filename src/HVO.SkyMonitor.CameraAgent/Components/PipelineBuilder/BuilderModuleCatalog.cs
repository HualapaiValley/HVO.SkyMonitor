using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

internal enum BuilderSlot { Spine, Pre, Presentation, Analysis, Post, Outputs, Host }
internal enum BuilderCategory { Spine, Clouds, Astronomy, Satellites, Transients, Overlays, Image, Storage, Feeds, Routing }
internal sealed record BuilderModule(string Alias, string Title, BuilderCategory Category, BuilderSlot Slot, string Output,
    string[] Inputs, string? SettingsGroup = null, string? Hint = null, bool Scheduled = false)
{
    public bool IsHost => SettingsGroup is not null;
}

internal static class BuilderModuleCatalog
{
    public const string Raw = "$raw";
    public const string Splitter = "Splitter";
    public const string Measurement = "ExposureMeasurement";
    public const string Prediction = "ExposureCatalogPrediction";

    public static IReadOnlyList<(string Id, string Alias)> Spine { get; } =
    [
        (Raw, Raw), ("Calibration", "Calibration"), ("ProjectedScene", "ProjectedScene"),
        ("RollingCombination", "RollingCombination"), ("CombinedPreview", "CombinedPreview"),
        ("OverlayManifest", "OverlayManifest"), ("PresentationMaterializer", "PresentationMaterializer"),
        ("LocalStorage", "Storage"), ("ArchiveStorage", "Storage"), ("Telemetry", "Telemetry")
    ];

    public static IReadOnlyList<BuilderModule> Modules { get; } =
    [
        new(Raw, "Raw Frame", BuilderCategory.Spine, BuilderSlot.Spine, "frame", [],
            Hint: "The admitted raw capture. Exposure and cadence are set by the schedule."),
        new("Calibration", "Calibration", BuilderCategory.Image, BuilderSlot.Spine, "calibrated", [Raw]),
        new("ProjectedScene", "Projected scene", BuilderCategory.Spine, BuilderSlot.Spine, "scene", [Raw]),
        new("RollingCombination", "Rolling combination", BuilderCategory.Spine, BuilderSlot.Spine, "stack", [Raw]),
        new("CombinedPreview", "Combined preview", BuilderCategory.Spine, BuilderSlot.Spine, "preview", ["RollingCombination"]),
        new("OverlayManifest", "Overlay manifest", BuilderCategory.Spine, BuilderSlot.Spine, "manifest", ["CombinedPreview"]),
        new("PresentationMaterializer", "Presentation materializer", BuilderCategory.Spine, BuilderSlot.Spine, "image", ["CombinedPreview", "OverlayManifest"]),
        new("Storage", "Storage", BuilderCategory.Storage, BuilderSlot.Outputs, "stored", ["PresentationMaterializer"]),
        new("Telemetry", "Telemetry", BuilderCategory.Spine, BuilderSlot.Spine, "", ["LocalStorage", "ArchiveStorage"]),
        new("CloudAssessment", "Cloud assessment", BuilderCategory.Clouds, BuilderSlot.Analysis, "assessment", [Raw]),
        new("CloudPresentationLayer", "Cloud layer", BuilderCategory.Clouds, BuilderSlot.Presentation, "layer", ["CloudAssessment", "CombinedPreview"]),
        new(RegionalStellarVisibilityProducts.StepAlias, "Regional stellar visibility", BuilderCategory.Clouds, BuilderSlot.Analysis, "visibility", [Raw]),
        new("WeatherCloudOverlay", "Weather & cloud overlay", BuilderCategory.Clouds, BuilderSlot.Post, "preview", ["PresentationMaterializer", "CloudAssessment"]),
        new("VirtualSkyCloudObservation", "Simulated cloud observations", BuilderCategory.Clouds, BuilderSlot.Analysis, "observations", [Raw]),
        new("AstrometryPrediction", "Astrometry prediction", BuilderCategory.Astronomy, BuilderSlot.Analysis, "prediction", [Raw]),
        new("MeasuredStellarAssociations", "Measured associations", BuilderCategory.Astronomy, BuilderSlot.Analysis, "associations", [Raw, "AstrometryPrediction"]),
        new("MeasuredAstrometry", "Measured astrometry", BuilderCategory.Astronomy, BuilderSlot.Analysis, "solution", ["MeasuredStellarAssociations"]),
        new("ExposureStellarAssociations", "Exposure stellar associations", BuilderCategory.Astronomy, BuilderSlot.Analysis, "associations", [Measurement, Prediction]),
        new("ExposureMeasuredAstrometry", "Exposure measured astrometry", BuilderCategory.Astronomy, BuilderSlot.Analysis, "solution", ["ExposureStellarAssociations", Prediction]),
        new(Measurement, "Exposure measurement", BuilderCategory.Astronomy, BuilderSlot.Analysis, "measurement", [Raw]),
        new(Prediction, "Exposure catalog prediction", BuilderCategory.Astronomy, BuilderSlot.Analysis, "prediction", [Raw]),
        new("CaptureSatelliteTracks", "Capture satellite predictions", BuilderCategory.Satellites, BuilderSlot.Analysis, "tracks", [Raw]),
        new("CaptureSatelliteLayer", "Satellite layer", BuilderCategory.Satellites, BuilderSlot.Presentation, "layer", ["CaptureSatelliteTracks"]),
        new("PredictedSmallBodyLayer", "Comets & asteroids", BuilderCategory.Astronomy, BuilderSlot.Presentation, "layer", [Raw]),
        new("SceneStylePresentationLayerV1", "Scene layer", BuilderCategory.Overlays, BuilderSlot.Presentation, "layer", ["ProjectedScene"]),
        new("FrameFactsPresentationLayerV1", "Frame facts", BuilderCategory.Overlays, BuilderSlot.Presentation, "layer", ["ProjectedScene", "CombinedPreview"]),
        new("Preview", "Preview", BuilderCategory.Image, BuilderSlot.Pre, "preview", [Raw]),
        new("CalibratedPreview", "Calibrated preview", BuilderCategory.Image, BuilderSlot.Pre, "preview", ["Calibration"]),
        new("ImageQuality", "Image quality", BuilderCategory.Image, BuilderSlot.Pre, "metrics", [Raw]),
        new("JpegEncoding", "JPEG encoding", BuilderCategory.Image, BuilderSlot.Post, "jpeg", ["PresentationMaterializer"]),
        new("EnvironmentalAcquisition", "Environmental acquisition", BuilderCategory.Clouds, BuilderSlot.Host, "", [], "environmentalAcquisition",
            "Supplies environmental observations to Frame Facts."),
        new("OrbitalElements", "Orbital elements feed", BuilderCategory.Satellites, BuilderSlot.Host, "", [], "orbitalElements",
            "Supplies orbital elements to Capture satellite predictions."),
        new("TransientDetection", "Meteor detection lane", BuilderCategory.Transients, BuilderSlot.Host, "", [], "transientDetection",
            "Reads linear frames and may use masks and satellite predictions."),
        new("MeasuredTransientTrails", "Measured trail layer", BuilderCategory.Transients, BuilderSlot.Host, "", [], "artifactRead",
            "Adds measured trails when reading retained presentations."),
        new("ReplayRunner", "Replay runner", BuilderCategory.Storage, BuilderSlot.Host, "", [], "processingGraphs",
            "Runs requested replays against a saved graph revision."),
        new("SpaceWeather", "Space weather (SWPC)", BuilderCategory.Feeds, BuilderSlot.Host, "", [], "spaceWeather",
            "Supplies space-weather observations independently of capture processing."),
        new("TimeLapse", "Time-lapse", BuilderCategory.Storage, BuilderSlot.Host, "", [], "timeLapses",
            "The scheduled time-lapse reads admitted raw frames.", Scheduled: true),
        new("NightlyProducts", "Keogram & star trail", BuilderCategory.Storage, BuilderSlot.Host, "", [], "nightlyProducts",
            "Scheduled still products read the configured preview source.", Scheduled: true),
        new(Splitter, "Splitter", BuilderCategory.Routing, BuilderSlot.Pre, "fan-out", [Raw],
            Hint: "Route one producer to several consumers. Each consumer gets a direct dependency when the graph is compiled.")
    ];

    private static readonly Dictionary<string, BuilderModule> ByAlias = Modules.ToDictionary(static module => module.Alias, StringComparer.OrdinalIgnoreCase);

    public static BuilderModule? Find(string alias) => ByAlias.GetValueOrDefault(alias);
    public static bool IsSystem(string alias) => alias is Measurement or Prediction;

    public static bool Accepts(BuilderSlot slot, BuilderModule module) =>
        slot == module.Slot || module.Alias == Splitter && slot is BuilderSlot.Presentation or BuilderSlot.Analysis or BuilderSlot.Post or BuilderSlot.Outputs;

    public static string SlotName(BuilderSlot slot) => slot switch
    {
        BuilderSlot.Spine => "Required spine",
        BuilderSlot.Pre => "Frame processing",
        BuilderSlot.Presentation => "Presentation",
        BuilderSlot.Analysis => "Sky analysis",
        BuilderSlot.Post => "Encoded outputs",
        BuilderSlot.Outputs => "Storage & export",
        BuilderSlot.Host => "Beside the graph · instance settings",
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    public static string CategoryName(BuilderCategory category) => category switch
    {
        BuilderCategory.Clouds => "Clouds & weather",
        BuilderCategory.Astronomy => "Astronomy & astrometry",
        BuilderCategory.Satellites => "Satellites",
        BuilderCategory.Transients => "Meteors & transients",
        BuilderCategory.Overlays => "Overlays & annotation",
        BuilderCategory.Image => "Image & calibration",
        BuilderCategory.Storage => "Storage & export",
        BuilderCategory.Feeds => "Context feeds",
        BuilderCategory.Routing => "Routing",
        _ => "Spine"
    };

    public static string Color(BuilderCategory category) => category switch
    {
        BuilderCategory.Clouds => "#f778ba",
        BuilderCategory.Astronomy => "#bc8cff",
        BuilderCategory.Satellites => "#79c0ff",
        BuilderCategory.Transients => "#ff7b72",
        BuilderCategory.Overlays => "#ffa657",
        BuilderCategory.Image => "#3fb950",
        BuilderCategory.Storage => "#9da9b9",
        BuilderCategory.Feeds => "#56d4dd",
        BuilderCategory.Routing => "#cdb3ff",
        _ => "#58a6ff"
    };
}
