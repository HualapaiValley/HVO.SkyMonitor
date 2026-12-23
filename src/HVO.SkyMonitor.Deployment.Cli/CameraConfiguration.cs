using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal sealed record GeneratedConfiguration(
    string Json,
    string Sha256,
    string RigProfileSha256,
    string ScheduleSha256,
    string RigProfileName,
    string RigProfileVersion,
    string ScheduleSchemaVersion,
    string ScheduleState);

internal static class CameraConfiguration
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions StepOptionsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly Lazy<string> HistoricalDependencyPolicy = new(ReadHistoricalDependencyPolicy);
    private static readonly string[] SolarSystemBodies = ["Sun", "Moon", "Mercury", "Venus", "Mars", "Jupiter", "Saturn"];
    private static readonly string[] RawDependency = ["$raw"];
    private static readonly string[] RollingDependency = ["RollingCombination"];
    private static readonly string[] CloudDependency = ["CloudAssessment"];
    private static readonly string[] CloudAndPreviewDependencies = ["CloudAssessment", "CombinedPreview"];
    private static readonly string[] PresentationDependencies = ["$raw", "ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview", "ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer"];
    private static readonly string[] TelemetryDependencies =
        ["ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview", "ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer", "LocalStorage", "ArchiveStorage"];

    /// <summary>
    /// The camera configuration this installer writes for <paramref name="request"/>: that of its current
    /// configuration-defaults generation (<see cref="CameraConfigurationDefaults.Current"/>).
    /// </summary>
    public static GeneratedConfiguration Generate(InstallRequest request, Guid applicationIdentity)
        => CameraConfigurationDefaults.Current.Generate(request, applicationIdentity);

    /// <summary>
    /// The camera configuration that configuration-defaults generation <paramref name="generation"/> writes for
    /// <paramref name="request"/>. A generation's output never changes once an installer has shipped it: completed
    /// installations are recognised by it (<see cref="CameraConfigurationDefaults"/>), and frozen fixtures hold it. A
    /// change to what the installer writes is a new generation, added to <see cref="CameraConfigurationDefaults.Shipped"/>.
    /// </summary>
    internal static GeneratedConfiguration Generate(InstallRequest request, Guid applicationIdentity, int generation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generation, CameraConfigurationDefaultsVersion.LatestGeneration);
        var schedule = CreateSchedule();
        var scheduleValidation = CaptureScheduleContract.Validate(schedule);
        if (!scheduleValidation.IsValid)
        {
            throw new InstallerException($"The installer schedule is invalid ({scheduleValidation.FieldPath}).");
        }

        var rig = CreateRig();
        var moduleOptions = JsonSerializer.SerializeToNode(new
        {
            seed = 2025,
            maximumMagnitude = 6.5,
            maximumResults = 2000,
            magnitudeZeroElectronsPerSecond = 300.0,
            bortleClass = 3,
            asi174Sensor = new { enabled = true, blackLevelAdu = 64.0 },
            constellationIds = InstallerPresentationGraph.ConstellationIds,
            includeConstellationEndpointStars = true,
            solarSystemBodies = SolarSystemBodies
        })!.AsObject();
        if (request.IlluminationMode is { } illuminationMode)
        {
            moduleOptions["illuminationMode"] = illuminationMode;
        }
        var config = new CameraModuleConfig(
            new ObservatoryLocation(
                request.LatitudeDegrees,
                request.LongitudeDegrees,
                request.ElevationMeters,
                request.TimeZoneId),
            new CameraModuleDescriptor("VirtualSky", JsonSerializer.SerializeToElement(moduleOptions)),
            rig,
            new CapturePipelineConfig(CreateProcessingSteps(generation, request.StorageLayout),
                DependencyPolicy: CapturePipelineDependencyPolicy.RejectEnabledHardDependent),
            AgentId: applicationIdentity.ToString("D"))
        {
            Schedule = schedule
        };

        var pipeline = CaptureContractJson.SerializeToElement(config.Pipeline);
        if (generation < 4)
        {
            var historical = JsonObject.Create(pipeline)!;
            historical["dependencyPolicy"] = HistoricalDependencyPolicy.Value;
            pipeline = JsonSerializer.SerializeToElement(historical);
        }
        var element = CaptureContractJson.SerializeToElement(new
        {
            config.AgentId,
            config.Module,
            config.Rig,
            Pipeline = pipeline,
            config.Schedule
        });
        if (request.StackPreset is not null)
        {
            ValidateStackPreset(request.StackPreset);
            var centered = JsonObject.Create(element)!;
            ApplyRegisteredStack(centered);
            element = JsonSerializer.SerializeToElement(centered);
        }
        var json = JsonSerializer.Serialize(element, IndentedJson);
        var sha256 = Convert.ToHexStringLower(Convert.FromHexString(
            CaptureContractJson.ComputeCanonicalJsonSha256(element)));
        var scheduleSha256 = Convert.ToHexStringLower(
            Convert.FromHexString(CaptureScheduleContract.ComputeSha256(schedule)));
        var rigSha256 = Convert.ToHexStringLower(Convert.FromHexString(CameraRigProfileIdentity.ComputeSha256(rig)));
        return new GeneratedConfiguration(
            json,
            sha256,
            rigSha256,
            scheduleSha256,
            rig.Sensor.Name,
            rig.ProfileVersion,
            schedule.SchemaVersion,
            "enabled");
    }

    internal const string StackLabel = CameraAgentImageLabels.StackPresetLabel;

    internal static void ValidateStackPreset(string? value)
    {
        if (value is not (null or CenteredExposureProfile.RegisteredStack))
            throw new InstallUsageException("--stack-preset must be centered-registered-stack.");
    }

    internal static async Task RequireStackSupportAsync(
        DockerClient docker, string image, CancellationToken token, ReleaseImageCapabilities? beforeImport = null)
    {
        // Only a verified release can establish support while the daemon has no image.
        // A present image must independently declare support, even during a plan.
        if (beforeImport is not null) RequireStackSupport(beforeImport.StackPreset);
        var (present, preset) = await docker.TryReadImageLabelAsync(image, StackLabel, token).ConfigureAwait(false);
        if (present || beforeImport is null) RequireStackSupport(preset);
    }

    internal static void RequireStackSupport(string? preset)
    {
        if (preset != CenteredExposureProfile.RegisteredStack)
            throw InstallerException.Refused("Upgrade to a CameraAgent image supporting centered-registered-stack before selecting this preset.");
    }

    // Keep all previously shipped defaults byte-stable. Only an explicit selection replaces
    // the installer graph. Unknown graphs require reconciliation rather than dropping nodes.
    internal static void ApplyRegisteredStack(JsonObject document)
    {
        if (document.ContainsKey("centeredExposure") ||
            document["module"]?["type"]?.GetValue<string>() is not ("VirtualSky" or "ZwoAsi") ||
            document["pipeline"] is not JsonObject pipeline ||
            pipeline["steps"] is not JsonArray steps || !IsInstallerPipeline(pipeline))
            throw InstallerException.Refused("The registered stack switch needs the original Silo installer rolling-mean pipeline in camera-module.json.");

        var selected = new JsonArray();
        foreach (var step in steps.OfType<JsonObject>())
        {
            switch (step["type"]!.GetValue<string>())
            {
                case "Calibration":
                    step["required"] = false;
                    step["publication"] = new JsonObject { ["persistence"] = "durable-local" };
                    break;
                case "Storage":
                    step["dependsOn"] = new JsonArray("$raw");
                    break;
                case "Telemetry":
                    step["dependsOn"] = new JsonArray("LocalStorage", "ArchiveStorage");
                    break;
                case "ProjectedScene" or "Preview" or "CloudAssessment":
                    break;
                default:
                    continue;
            }
            selected.Add(step.DeepClone());
        }
        pipeline["steps"] = selected;
        pipeline["dependencyPolicy"] = "reject-enabled-hard-dependent-v1";
        document["centeredExposure"] = JsonObject.Create(CaptureContractJson.SerializeToElement(
            new CenteredExposureProfile("primary", CenteredExposureProfile.CurrentExecutionVersion)
            { StackPreset = CenteredExposureProfile.RegisteredStack }));
    }

    private static bool IsInstallerPipeline(JsonObject pipeline)
    {
        foreach (var generation in CameraConfigurationDefaults.Shipped)
        {
            var expected = new CapturePipelineConfig(CreateProcessingSteps(generation.Number, CameraAgentStorageLayout.Silo),
                DependencyPolicy: CapturePipelineDependencyPolicy.RejectEnabledHardDependent);
            var json = JsonObject.Create(CaptureContractJson.SerializeToElement(expected))!;
            if (generation.Number < 4) json["dependencyPolicy"] = HistoricalDependencyPolicy.Value;
            if (JsonNode.DeepEquals(json, pipeline)) return true;
            // Migrate the shipped graph for comparison so the historical policy and all
            // non-presentation steps still have to match.
            if (generation.Number < 3 &&
                JsonNode.DeepEquals(CameraAgentLifecycleManager.MigratePresentationPipeline(json, Guid.Empty), pipeline))
                return true;
        }
        return false;
    }

    private static CameraRigConfig CreateRig() => new(
        new SensorProfile(
            "VirtualAsi174Mm",
            1936,
            1216,
            5.86,
            SensorColorMode.Mono,
            CameraPixelFormat.Mono16,
            SensorResponseMode.Monochrome,
            3872,
            SampleByteOrder.LittleEndian,
            "virtual-asi174mm-electron-domain-v2"),
        new OpticsProfile(
            "EquidistantFisheye",
            0,
            180,
            0,
            LensKind.Fisheye,
            968,
            608,
            595.84,
            HorizontalFlip: true,
            CalibrationVersion: "virtual-fisheye-180-equidistant-v1"),
        new RigOrientation(90, 0, 0),
        new PipelineExposureProfile(
            TimeSpan.FromSeconds(25),
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromSeconds(20),
            0,
            150,
            new ExposureEnvelope(
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromSeconds(30),
                0,
                400,
                new ExposureDefaults(TimeSpan.FromMilliseconds(250), 0),
                new ExposureDefaults(TimeSpan.FromSeconds(20), 150),
                0.65),
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromSeconds(30)),
        new CameraControlPolicy
        {
            ExposureControl = AutomaticControlOwnership.Disabled,
            GainControl = AutomaticControlOwnership.Disabled
        },
        ProfileVersion: "installer-virtualsky-v4",
        Readout: new SensorReadoutProfile(
            new SensorCrop(0, 0, 1936, 1216),
            1, 1, FrameBinningAlgorithm.IdentityV1,
            CameraPixelFormat.Mono16, 12, 16, FrameSamplePacking.ByteAligned,
            FrameStoredCodeTransform.RightAlignedV1, FrameLevelCodeSpace.NativeSample,
            64, 4095, 3872));

    private static string ReadHistoricalDependencyPolicy()
    {
        using var record = typeof(CameraConfiguration).Assembly.GetManifestResourceStream(
            "HVO.SkyMonitor.Deployment.HistoricalInstallerDefaults.json")
            ?? throw new InvalidOperationException("The historical installer defaults are missing.");
        using var document = JsonDocument.Parse(record);
        return document.RootElement.GetProperty("pipeline").GetProperty("dependencyPolicy").GetString()
            ?? throw new InvalidOperationException("The historical installer defaults have no dependency policy.");
    }

    /// <summary>
    /// The processing pipeline of <paramref name="generation"/>. Generation 2 (Refs #1722) adds the cloud assessment and its
    /// presentation layer. Generation 3 (Refs #2399) replaces the scene and environment layer kinds.
    /// Generation 4 (Refs #2397) writes the hard-dependent policy for the same steps.
    /// Generation 5 (Refs #2400) publishes a fixed-transfer preview for nightly products.
    /// Generation 6 (Refs #2454) sizes the installed overlay layers from CombinedPreview.
    /// </summary>
    private static List<CaptureProcessingStepConfig> CreateProcessingSteps(int generation, CameraAgentStorageLayout storageLayout)
    {
        var cloud = generation >= 2;
        var usePreviewGeometry = generation >= InstallerPresentationGraph.PreviewGeometryGeneration;
        int? overlayWidth = usePreviewGeometry ? null : 1936;
        int? overlayHeight = usePreviewGeometry ? null : 1216;
        var steps = new List<CaptureProcessingStepConfig>
        {
            Step("ProjectedScene", "ProjectedScene", 5, new
            {
                outputVariant = "projected-scene-v1",
                maximumMagnitude = 6.5,
                maximumResults = 300,
                constellationIds = InstallerPresentationGraph.ConstellationIds,
                includeConstellationEndpointStars = true,
                solarSystemBodies = SolarSystemBodies
            }, RawDependency, durable: true),
            Step("Calibration", "Calibration", -1000, new { strategy = "None", outputVariant = "none" }, RawDependency),
            Step("RollingCombination", "RollingCombination", 25, new
            {
                windowSize = 5,
                windowKind = "Trailing",
                outputVariant = "rolling-mean"
            }, RawDependency),
            Step("CombinedPreview", "CombinedPreview", 50, new
            {
                recipeVersion = "mono16-asinh-v2",
                outputVariant = "combined-preview",
                blackPercentile = 0.5,
                whitePercentile = 0.9997,
                asinhStrength = 8.0
            }, RollingDependency)
        };
        if (generation >= 5)
        {
            steps.Add(Step("NightlyPreview", "Preview", 55, new
            {
                recipeVersion = "fixed-native-gamma-v1",
                outputVariant = "nightly-preview",
                fixedTransfer = new { blackLevel = 64, whiteLevel = 4095, gamma = 2.2 }
            }, RawDependency, durable: true, required: false));
        }
        if (cloud)
        {
            steps.Add(Step("CloudAssessment", "CloudAssessment", 60, new
            {
                clearReferenceManifestPath = "references/cloud/clear-reference.manifest.json"
            }, RawDependency, durable: true, required: false));
        }
        var presentation = InstallerPresentationGraph.CreateSteps(generation, cloud);
        steps.Add(presentation[0]);
        if (cloud)
        {
            steps.Add(Step("CloudPresentation", "CloudPresentationLayer", 71, new
            {
                widthPixels = overlayWidth,
                heightPixels = overlayHeight,
                previewVariant = usePreviewGeometry ? "combined-preview" : null,
                requireQuantifiedAssessment = true
            }, usePreviewGeometry ? CloudAndPreviewDependencies : CloudDependency, durable: true, required: false));
        }
        steps.AddRange(presentation.Skip(1));
        // Older filesystem configurations are still fingerprinted by the configuration-default tests.
        var silo = storageLayout == CameraAgentStorageLayout.Silo;
        steps.Add(Step(
            "LocalStorage",
            "Storage",
            100,
            silo ? new { updateLatestFrame = true } :
                new { storageRoot = "/app/data/raw", retentionDays = 7, updateLatestFrame = true },
            PresentationDependencies));
        steps.Add(Step(
            "ArchiveStorage",
            "Storage",
            110,
            silo ? new { updateLatestFrame = false, publishArchive = true } :
                new { storageRoot = "/app/data/archive", retentionDays = 30, updateLatestFrame = false },
            PresentationDependencies));
        steps.Add(Step(
            "Telemetry",
            "Telemetry",
            1000,
            new { },
            TelemetryDependencies));
        return steps;
    }

    private static CaptureProcessingStepConfig Step(
        string id,
        string type,
        int order,
        object options,
        IReadOnlyList<string>? dependsOn = null,
        bool durable = false,
        bool required = true)
        => new(type, id, order, JsonSerializer.SerializeToElement(options, StepOptionsJson), dependsOn,
            Required: required,
            Publication: durable ? new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal) : null);

    private static CaptureScheduleDefinition CreateSchedule()
    {
        var start = new CaptureScheduleBoundary(
            CaptureScheduleBoundaryKind.Sunset,
            NoEventFallbackLocalTime: new TimeOnly(18, 0));
        var end = new CaptureScheduleBoundary(
            CaptureScheduleBoundaryKind.Sunrise,
            DayOffset: 1,
            NoEventFallbackLocalTime: new TimeOnly(6, 0));
        var windows = Enum.GetValues<DayOfWeek>()
            .Select(day => new CaptureWeeklyScheduleWindow(
                $"night-{DayName(day)}",
                day,
                start,
                end,
                "night"))
            .ToArray();
        return new CaptureScheduleDefinition(
            "capture-schedule-v1",
            [new CaptureScheduleSetpointProfile(
                "night",
                TimeSpan.FromSeconds(20),
                150,
                TimeSpan.FromSeconds(25))],
            windows);
    }

    private static string DayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "sunday",
        DayOfWeek.Monday => "monday",
        DayOfWeek.Tuesday => "tuesday",
        DayOfWeek.Wednesday => "wednesday",
        DayOfWeek.Thursday => "thursday",
        DayOfWeek.Friday => "friday",
        DayOfWeek.Saturday => "saturday",
        _ => throw new ArgumentOutOfRangeException(nameof(day))
    };
}
