using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed class SceneStylePresentationCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    SceneStylePresentationStepOptions options, IServiceProvider? serviceProvider = null)
    : ConfigurableCaptureProcessingStep<SceneStylePresentationStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IMultiOutputCaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    internal const string Recipe = "scene-presentation-layer";
    private const string ProducerVersion = SceneStylePresentation.ProducerVersion;
    private static readonly ProcessingRecipeDefinition SharedLayerRecipe = new(
        PresentationProcessingProducts.LayerRecipeName,
        "1.0.0",
        ProducerVersion,
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => Recipe;
    public string? SharedStepVersion => ProducerVersion;
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string OutputVariant => Options.AnnotationOutputVariant;
    public string? OutputSchemaVersion => PresentationLayerPayloadV1.SceneStyleSchemaVersion;
    public string? OutputMediaType => PresentationLayerPayloadJson.MediaType;
    public IReadOnlyList<CaptureProcessingOutputDescriptor> Outputs =>
    [
        new(OutputRole, Options.AnnotationOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType),
        new(OutputRole, Options.CardinalOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType),
        new(OutputRole, Options.ImageCircleOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType),
        new(OutputRole, Options.ConstellationOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType),
        .. (Options.IncludeDeepSkyLayer ? new[] { new CaptureProcessingOutputDescriptor(OutputRole, Options.DeepSkyOutputVariant,
            RecipeName, PresentationLayerPayloadV1.CurrentSchemaVersion, new ProcessingRecipeDefinition(PresentationProcessingProducts.LayerRecipeName,
                "1.0.0", PresentationDeepSkyLayerProducer.ProducerVersion, ProcessingOperationKind.Transform), MediaType: OutputMediaType) } : []),
        .. (Options.IncludeExpectedNotDetectedLayer ? new[] { new CaptureProcessingOutputDescriptor(OutputRole, Options.EffectiveExpectedNotDetectedOutputVariant,
            RecipeName, PresentationLayerPayloadV1.CurrentSchemaVersion, new ProcessingRecipeDefinition(PresentationProcessingProducts.LayerRecipeName,
                "1.0.0", MeasuredAssociationPresentation.ExpectedNotDetectedVersion, ProcessingOperationKind.Transform), MediaType: OutputMediaType) } : [])
    ];
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata };
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements =>
    [
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.ProjectedScene },
            new HashSet<string>(ProjectedSceneV1.SupportedSchemaVersions, StringComparer.Ordinal)),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            Options.UseExposureAssociations
                ? new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.MeasuredStellarAssociations, ExposureAssociationProducts.RecipeName }
                : new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.MeasuredStellarAssociations },
            new HashSet<string>(MeasuredStellarAssociationsV1.SupportedSchemaVersions, StringComparer.Ordinal),
            Required: false)
    ];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dependencyProducts = context.GetDependencyProducts();
        var sceneProduct = dependencyProducts.Single(product => ProjectedSceneV1.IsSupportedSchemaVersion(product.SchemaVersion));
        var scene = ProjectedSceneJson.Parse(sceneProduct.Payload).Scene
            ?? throw new InvalidDataException("The projected-scene dependency is invalid.");
        var source = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, sceneProduct);
        var measuredProduct = dependencyProducts.SingleOrDefault(static product =>
            MeasuredStellarAssociationsV1.IsSupportedSchemaVersion(product.SchemaVersion));
        var measured = measuredProduct is null
            ? null
            : MeasuredStellarAssociationJson.Parse(measuredProduct.Payload).Associations
                ?? throw new InvalidDataException("The measured stellar-association dependency is invalid.");
        var measuredArtifact = measuredProduct is null
            ? null
            : CameraAgentRecipeExecutionAdapter.CreateArtifact(context, measuredProduct);
        var allowCompatibleExposureAssociations = false;
        if (measured is not null && measuredArtifact is not null &&
            Options.UseExposureAssociations &&
            measuredProduct!.Recipe.Descriptor.Name == ExposureAssociationProducts.RecipeName &&
            !string.Equals(measured.Scene.SceneIdentitySha256, scene.SceneIdentitySha256, StringComparison.OrdinalIgnoreCase))
        {
            if (!ExposureAssociationProducts.IsCompatibleWithScene(measuredArtifact, measured, scene))
                throw new InvalidDataException("The exposure-association dependency does not bind this capture's projected scene.");
            allowCompatibleExposureAssociations = true;
        }
        ProcessingArtifact[] starSources = measuredArtifact is null
            ? [source]
            : [source, measuredArtifact];
        var style = new PresentationAnnotationStyleV1(
            Options.MarkerRadius, Options.LabelScale, Options.MaximumLabelCharacters, Options.MaximumLabelMagnitude,
            Options.ConstellationLineThickness, Options.ConstellationIds,
            new(Options.MarkerRed, Options.MarkerGreen, Options.MarkerBlue),
            new(Options.LabelRed, Options.LabelGreen, Options.LabelBlue),
            new(Options.ConstellationLineRed, Options.ConstellationLineGreen, Options.ConstellationLineBlue),
            new(Options.ImageCircleRed, Options.ImageCircleGreen, Options.ImageCircleBlue),
            new(Options.CardinalRed, Options.CardinalGreen, Options.CardinalBlue), Options.CardinalScale);
        HorizonObstructionSceneEligibility? horizon = null;
        if (context.Config.Rig.HorizonObstruction is { } profile)
        {
            horizon = new(new HorizonObstructionEvaluator(profile, context.Config.Rig,
                HorizonCaptureObserver.Resolve(context, serviceProvider),
                context.ReconstructionDescriptor?.Location ?? context.Config.DeploymentLocation?.ToProvenance()), context.Config.Rig, scene);
            context.RecordCanonicalInput("horizon-scene-eligibility", "1", horizon.IdentitySha256);
        }
        var payloads = SceneStylePresentation.Create(
            scene, new(style, Options.LabelFont, Options.CardinalFont, Options.PointGlyph), Options.DrawMarkers, Options.DrawLabels, Options.DrawConstellationLines,
            Options.DrawImageCircle, Options.DrawCardinalDirections, measured, Options.ExpectedPositionDiagnostics, horizon,
            includeDeepSky: !Options.IncludeDeepSkyLayer,
            deepSkyStyle: Options.ApplyInlineDeepSkyStyle ? Options.ToDeepSkyStyle() : null,
            allowCompatibleExposureAssociations: allowCompatibleExposureAssociations);
        var annotation = PresentationProcessingProducts.CreateLayerProduct(
            payloads.StarAnnotations, Options.AnnotationOutputVariant, starSources, ProducerVersion, horizon?.IdentitySha256);
        var cardinals = PresentationProcessingProducts.CreateLayerProduct(
            payloads.CardinalDirections, Options.CardinalOutputVariant, [source], ProducerVersion, horizon?.IdentitySha256);
        var imageCircle = PresentationProcessingProducts.CreateLayerProduct(
            payloads.ImageCircle, Options.ImageCircleOutputVariant, [source], ProducerVersion, horizon?.IdentitySha256);
        var constellations = PresentationProcessingProducts.CreateLayerProduct(
            payloads.Constellations, Options.ConstellationOutputVariant, [source], ProducerVersion, horizon?.IdentitySha256);
        LayeredPresentationCaptureProcessing.Add(context, annotation, cardinals, imageCircle, constellations);
        if (Options.IncludeDeepSkyLayer)
        {
            var deepSky = PresentationDeepSkyLayerProducer.Create(scene, Options.ToDeepSkyStyle(), horizon: horizon?.SelectDeepSky(scene));
            LayeredPresentationCaptureProcessing.Add(context, PresentationProcessingProducts.CreateLayerProduct(
                deepSky.Payload, Options.DeepSkyOutputVariant, [source], PresentationDeepSkyLayerProducer.ProducerVersion, horizon?.IdentitySha256));
        }
        if (Options.IncludeExpectedNotDetectedLayer)
        {
            var expectedNotDetected = MeasuredAssociationPresentation.CreateExpectedNotDetectedPayload(
                scene, measured, style, horizon, allowCompatibleExposureAssociations);
            LayeredPresentationCaptureProcessing.Add(context, PresentationProcessingProducts.CreateLayerProduct(
                expectedNotDetected, Options.EffectiveExpectedNotDetectedOutputVariant, starSources,
                MeasuredAssociationPresentation.ExpectedNotDetectedVersion, horizon?.IdentitySha256));
        }
        return ValueTask.CompletedTask;
    }
}

internal sealed class SceneStylePresentationStepOptions : IValidatableObject
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeDeepSkyLayer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeExpectedNotDetectedLayer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [MaxLength(128)] public string? ExpectedNotDetectedOutputVariant { get; init; }
    internal string EffectiveExpectedNotDetectedOutputVariant => ExpectedNotDetectedOutputVariant ?? "expected-not-detected-layer-v1";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseExposureAssociations { get; init; }
    /// <summary>Explicit graph opt-in so saved graphs with <see cref="IncludeDeepSkyLayer"/> disabled keep their original inline rendering and plan identity.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyInlineDeepSkyStyle { get; init; }
    [Required, MaxLength(128)] public string DeepSkyOutputVariant { get; init; } = "scene-deep-sky-v1";
    public bool DeepSkyLabels { get; init; } = true;
    [Range(0, 24)] public int DeepSkyMaximumLabels { get; init; } = 24;
    [Range(0, PresentationLayerPayloadV1.MaximumLineCharacters)] public int DeepSkyMaximumLabelCharacters { get; init; } = 24;
    public bool DeepSkyLabelCatalogObjects { get; init; } = true;
    public bool DeepSkyOutlines { get; init; } = true;
    [Range(1, 8)] public int DeepSkyLabelScale { get; init; } = 1;
    [Range(1, 8)] public int DeepSkyLineThickness { get; init; } = 2;
    [Range(2, 32)] public int DeepSkyMinimumGlyphRadius { get; init; } = 7;
    public byte DeepSkyRed { get; init; } = 255;
    public byte DeepSkyGreen { get; init; } = 196;
    public byte DeepSkyBlue { get; init; } = 120;
    public string DeepSkyFont { get; init; } = "MonoRegular";

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool AllowRetainedLegacyDeepSkyFont { get; set; }

    internal PresentationDeepSkyStyleV1 ToDeepSkyStyle() => new(
        MaximumLabels: DeepSkyLabels ? DeepSkyMaximumLabels : 0,
        MaximumLabelCharacters: DeepSkyMaximumLabelCharacters,
        LabelScale: DeepSkyLabelScale,
        LabelCatalogObjects: DeepSkyLabelCatalogObjects,
        MinimumGlyphRadius: DeepSkyMinimumGlyphRadius,
        Color: new(DeepSkyRed, DeepSkyGreen, DeepSkyBlue),
        DrawOutlines: DeepSkyOutlines,
        LineThickness: DeepSkyLineThickness,
        LabelFace: DeepSkyFont switch
        {
            "MonoBold" => PresentationFontFaceV3.MonoBold,
            _ => PresentationFontFaceV3.MonoRegular
        });

    [Required, MaxLength(128)] public string AnnotationOutputVariant { get; init; } = "scene-annotation-layer-v1";
    [Required, MaxLength(128)] public string CardinalOutputVariant { get; init; } = "scene-cardinal-layer-v1";
    [Required, MaxLength(128)] public string ImageCircleOutputVariant { get; init; } = "scene-image-circle-layer-v1";
    [Required, MaxLength(128)] public string ConstellationOutputVariant { get; init; } = "scene-constellation-layer-v1";
    [Range(0, 32)] public int MarkerRadius { get; init; } = 6;
    [Range(1, 8)] public int LabelScale { get; init; } = 2;
    [Range(0, 64)] public int MaximumLabelCharacters { get; init; } = 24;
    [Range(-30, 30)] public double MaximumLabelMagnitude { get; init; } = 2.5;
    [Range(1, 8)] public int ConstellationLineThickness { get; init; } = 2;
    public IReadOnlyList<string> ConstellationIds { get; init; } = [];
    public bool DrawMarkers { get; init; } = true;
    public bool DrawLabels { get; init; } = true;
    public bool DrawConstellationLines { get; init; } = true;
    public bool DrawImageCircle { get; init; } = true;
    public bool DrawCardinalDirections { get; init; } = true;
    [Range(0, 255)] public byte ConstellationLineRed { get; init; } = 96;
    [Range(0, 255)] public byte ConstellationLineGreen { get; init; } = 160;
    [Range(0, 255)] public byte ConstellationLineBlue { get; init; } = 255;
    [Range(1, 8)] public int CardinalScale { get; init; } = 2;
    /// <summary>
    /// Sky context labels expected catalog positions by default, suffixed "(expected)". Explicit false keeps only
    /// qualified measured star labels.
    /// </summary>
    public bool ExpectedPositionDiagnostics { get; init; } = true;
    public byte MarkerRed { get; init; } = 144;
    public byte MarkerGreen { get; init; } = 144;
    public byte MarkerBlue { get; init; } = 144;
    public byte LabelRed { get; init; } = 255;
    public byte LabelGreen { get; init; } = 255;
    public byte LabelBlue { get; init; } = 255;
    public byte CardinalRed { get; init; } = 255;
    public byte CardinalGreen { get; init; } = 255;
    public byte CardinalBlue { get; init; } = 255;
    public byte ImageCircleRed { get; init; } = 96;
    public byte ImageCircleGreen { get; init; } = 96;
    public byte ImageCircleBlue { get; init; } = 96;
    public string LabelFont { get; init; } = "MonoBold";
    public string CardinalFont { get; init; } = "MonoBold";
    public string PointGlyph { get; init; } = "Circle";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var deepSkyActive = IncludeDeepSkyLayer || ApplyInlineDeepSkyStyle;
        if (DeepSkyFont is not ("MonoRegular" or "MonoBold") &&
            !(DeepSkyFont == "PlexRegular" && (!deepSkyActive || AllowRetainedLegacyDeepSkyFont)))
            yield return new ValidationResult("Select an available packaged deep-sky label font.", [nameof(DeepSkyFont)]);
        var variants = new List<string> { AnnotationOutputVariant, CardinalOutputVariant, ImageCircleOutputVariant, ConstellationOutputVariant };
        if (IncludeDeepSkyLayer) variants.Add(DeepSkyOutputVariant);
        if (IncludeExpectedNotDetectedLayer)
        {
            if (string.IsNullOrWhiteSpace(EffectiveExpectedNotDetectedOutputVariant))
                yield return new ValidationResult("Expected-not-detected output variant is required.", [nameof(ExpectedNotDetectedOutputVariant)]);
            variants.Add(EffectiveExpectedNotDetectedOutputVariant);
        }
        if ((IncludeDeepSkyLayer || IncludeExpectedNotDetectedLayer) && variants.Distinct(StringComparer.Ordinal).Count() != variants.Count)
            yield return new ValidationResult("Scene layer variants must be distinct.");
        if (ConstellationIds.Count > 256 || ConstellationIds.Any(static value => string.IsNullOrWhiteSpace(value) || value.Length > 16))
            yield return new ValidationResult("Constellation selections exceed their bounds.", [nameof(ConstellationIds)]);
    }
}
