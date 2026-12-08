using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal static class LayeredPresentationCaptureProcessing
{
    internal static void Add(CaptureProcessingContext context, params ProcessingProduct[] products)
    {
        var outcome = ProcessingOutcome.Produced(products);
        context.AddProcessingOutcome(outcome);
        foreach (var product in products)
        {
            context.RegisterProcessingProduct(product);
        }
    }

    internal static PresentationLayerProductInput Layer(
        ProcessingProduct product,
        string kind,
        string? sceneIdentity,
        int zOrder,
        PresentationBlendMode blendMode,
        int opacityMillionths,
        bool enabled,
        CaptureProcessingContext context,
        PresentationCompatibilityDescriptor compatibility)
    {
        var artifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, product);
        var payload = PresentationLayerPayloadJson.Parse(product.Payload).Payload
            ?? throw new InvalidDataException($"Presentation layer '{product.Variant}' is invalid.");
        var reference = new PresentationProductReference(
            artifact.ArtifactId, payload.ContentIdentitySha256, artifact.MediaType, compatibility);
        var layer = LayeredPresentationJson.CreateLayer(
            kind, reference, sceneIdentity, PresentationCoordinateSpace.ScenePixels,
            payload.SchemaVersion == PresentationLayerPayloadV1.SceneStyleSchemaVersion
                ? PresentationLayerCompositor.SceneStyleAlgorithmVersion : payload.SchemaVersion == PresentationLayerPayloadV1.RichTextSchemaVersion
                ? PresentationLayerCompositor.RichTextAlgorithmVersion : PresentationLayerCompositor.AlgorithmVersion, product.Recipe.Descriptor.ImplementationVersion,
            zOrder, blendMode, opacityMillionths, enabled, JsonSerializer.SerializeToElement(new { product.Variant }));
        return new(layer, artifact);
    }
}

internal static class PresentationLayerKinds
{
    internal static bool IsSupported(string kind) => PresentationLayerKindSelection.IsSupported(kind);

    internal static string Canonicalize(string kind) => PresentationLayerKindSelection.Canonicalize(kind);

    internal static string CanonicalizeSelectionIdentity(string kind) => kind == "star-annotations"
        ? kind
        : Canonicalize(kind);

    internal static bool Matches(string configuredKind, string layerKind) =>
        string.Equals(configuredKind, layerKind, StringComparison.Ordinal) ||
        configuredKind == "scene-annotation" && layerKind is "star-annotations" or "scene-cardinals" or "cardinal-directions" or "scene-image-circle" or "image-circle" ||
        Canonicalize(configuredKind) == Canonicalize(layerKind);

    internal static int ResolveZOrder(string configuredKind, string layerKind, int configuredZOrder)
    {
        if (configuredKind != "scene-annotation" ||
            layerKind is not ("scene-image-circle" or "scene-annotation" or "scene-cardinals"))
        {
            return configuredZOrder;
        }
        return layerKind switch
        {
            "scene-image-circle" => configuredZOrder - 1,
            "scene-annotation" => configuredZOrder,
            _ => configuredZOrder + 1
        };
    }
}

internal sealed class CloudPresentationLayerCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    CloudPresentationLayerProcessingStepOptions options)
    : ConfigurableCaptureProcessingStep<CloudPresentationLayerProcessingStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IMultiOutputCaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    internal const string Recipe = "cloud-presentation-layer";
    private static readonly ProcessingRecipeDefinition SharedLayerRecipe = new(
        PresentationProcessingProducts.LayerRecipeName,
        "1.0.0",
        PresentationLayerProducers.CloudProducerVersion,
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => Recipe;
    public string? SharedStepVersion => PresentationLayerProducers.CloudProducerVersion;
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string OutputVariant => Options.MaskOutputVariant;
    public string? OutputSchemaVersion => PresentationLayerPayloadV1.CurrentSchemaVersion;
    public string? OutputMediaType => PresentationLayerPayloadJson.MediaType;
    public IReadOnlyList<CaptureProcessingOutputDescriptor> Outputs =>
    [
        new(OutputRole, Options.MaskOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType),
        new(OutputRole, Options.LabelOutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType)
    ];
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = options.BindsPreview
        ? new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata, FrameArtifactRole.Preview }
        : new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata };
    private static readonly CaptureProcessingDependencyRequirement AssessmentRequirement =
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.CloudAssessment },
            new HashSet<string>(StringComparer.Ordinal) { CloudAssessmentV1.CurrentSchemaVersion });
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements { get; } =
        options.BindsPreview
            ? [AssessmentRequirement, new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview },
                new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.EncodedPreview },
                Variant: options.PreviewVariant, Required: options.UsesPreviewGeometry)]
            : [AssessmentRequirement];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var products = context.GetDependencyProducts();
        var assessmentProduct = products.Single(product => product.SchemaVersion == CloudAssessmentV1.CurrentSchemaVersion);
        var assessment = CloudAssessmentJson.Parse(assessmentProduct.Payload).Assessment
            ?? throw new InvalidDataException("The cloud-assessment dependency is invalid.");
        if (Options.RequireQuantifiedAssessment && assessment.Status != CloudAssessmentStatus.Quantified)
        {
            context.AddProcessingOutcome(ProcessingOutcome.Skipped(assessment.ReasonCodes[0]));
            return ValueTask.CompletedTask;
        }
        var source = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, assessmentProduct);
        var width = Options.WidthPixels.GetValueOrDefault();
        var height = Options.HeightPixels.GetValueOrDefault();
        ProcessingArtifact[] sources = [source];
        if (Options.UsesPreviewGeometry)
        {
            var preview = products.Single(product => product.Role == FrameArtifactRole.Preview &&
                (Options.PreviewVariant is null || product.Variant == Options.PreviewVariant));
            var layout = preview.Layout ?? throw new InvalidDataException("The cloud presentation preview has no pixel layout.");
            width = Options.WidthPixels ?? layout.Width;
            height = Options.HeightPixels ?? layout.Height;
            sources = [source, CameraAgentRecipeExecutionAdapter.CreateArtifact(context, preview)];
        }
        var payloads = PresentationLayerProducers.FromCloudAssessmentGroups(
            assessment, width, height, Options.DrawLabels, Options.LineThickness);
        var mask = PresentationProcessingProducts.CreateLayerProduct(
            payloads.Mask, Options.MaskOutputVariant, sources, PresentationLayerProducers.CloudProducerVersion);
        var labels = PresentationProcessingProducts.CreateLayerProduct(
            payloads.Labels, Options.LabelOutputVariant, sources, PresentationLayerProducers.CloudProducerVersion);
        LayeredPresentationCaptureProcessing.Add(context, mask, labels);
        return ValueTask.CompletedTask;
    }
}

internal sealed class OverlayManifestCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    OverlayManifestProcessingStepOptions options)
    : ConfigurableCaptureProcessingStep<OverlayManifestProcessingStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    private static readonly ProcessingRecipeDefinition SharedRecipe = new(
        PresentationProcessingProducts.ManifestRecipeName,
        "1.0.0",
        "overlay-manifest-v1",
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => PresentationProcessingProducts.ManifestRecipeName;
    public string? SharedStepVersion => SharedRecipe.ImplementationVersion;
    public ProcessingRecipeDefinition? SharedOutputRecipe => SharedRecipe;
    public IReadOnlyList<ProcessingAlgorithmIdentity> SharedOutputAlgorithms { get; } =
    [
        new("overlay-manifest-contract", "1.0.0")
    ];
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string OutputVariant => Options.OutputVariant;
    public string? OutputSchemaVersion => OverlayManifestV1.CurrentSchemaVersion;
    public string? OutputMediaType => PresentationProcessingProducts.ManifestMediaType;
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview, FrameArtifactRole.Metadata };
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements =>
    [
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview },
            new HashSet<string> { BuiltInProcessingRecipes.EncodedPreview }, Variant: Options.BasePreviewVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneAnnotationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneCardinalVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneImageCircleVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneConstellationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudMaskVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudLabelVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { PresentationProcessingProducts.MetadataFactsRecipeName }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion, PresentationMetadataFactsProductV1.RichTextSchemaVersion }
            : new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion }, Options.EnvironmentFactsVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { FrameFactsPresentationCaptureProcessingStep.Recipe }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationLayerPayloadV1.RichTextSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.EnvironmentVariant),
        .. (Options.EffectiveDeepSkyVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe },
            new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion },
            Options.EffectiveDeepSkyVariant, Required: false)]),
        .. (Options.EffectiveExpectedNotDetectedVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe },
            new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion },
            Options.EffectiveExpectedNotDetectedVariant, Required: false)]),
        .. (Options.SatelliteVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { PresentationProcessingProducts.LayerRecipeName },
            new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion,
                PresentationLayerPayloadV1.RichTextSchemaVersion }, Options.SatelliteVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { "capture-satellite-status" }, new HashSet<string> { CaptureSatelliteProducts.StatusSchema },
            Options.SatelliteStatusVariant, Required: false)]),
        .. (Options.SmallBodyVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { PresentationProcessingProducts.LayerRecipeName },
            new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion }, Options.SmallBodyVariant, Required: false)])
    ];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var products = context.GetDependencyProducts();
        var baseProduct = products.Single(product => product.Role == FrameArtifactRole.Preview &&
            string.Equals(product.Variant, Options.BasePreviewVariant, StringComparison.Ordinal));
        var baseArtifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, baseProduct);
        var sceneProduct = products.Single(product => product.Variant == Options.SceneAnnotationVariant);
        var scenePayload = PresentationLayerPayloadJson.Parse(sceneProduct.Payload).Payload!;
        var reference = PresentationProcessingProducts.CreateReference(baseArtifact, scenePayload.SourceIdentitySha256);
        var layerProducts = new List<PresentationLayerProductInput>
        {
            CreateLayer(sceneProduct, "scene-annotation", 20, PresentationBlendMode.Normal, 1_000_000),
            CreateLayer(products.Single(product => product.Variant == Options.SceneCardinalVariant), "scene-cardinals", 25, PresentationBlendMode.Normal, 1_000_000),
            CreateLayer(products.Single(product => product.Variant == Options.SceneImageCircleVariant), "scene-image-circle", 15, PresentationBlendMode.Normal, 1_000_000),
            CreateLayer(products.Single(product => product.Variant == Options.SceneConstellationVariant), "scene-constellations", 10, PresentationBlendMode.Normal, Options.ConstellationOpacityMillionths),
            CreateLayer(products.Single(product => product.Variant == Options.EnvironmentVariant), "environment", 50, PresentationBlendMode.Normal, 1_000_000)
        };
        if (products.SingleOrDefault(product => product.Variant == Options.EffectiveDeepSkyVariant) is { } deepSky)
            layerProducts.Add(CreateLayer(deepSky, "scene-deep-sky", 22, PresentationBlendMode.Normal, 1_000_000));
        if (Options.EffectiveExpectedNotDetectedVariant is not null &&
            products.SingleOrDefault(product => product.Variant == Options.EffectiveExpectedNotDetectedVariant) is { } expectedNotDetected)
            layerProducts.Add(CreateLayer(expectedNotDetected, MeasuredAssociationPresentation.ExpectedNotDetectedLayerKind,
                23, PresentationBlendMode.Normal, 1_000_000, defaultEnabled: false));
        if (products.SingleOrDefault(product => product.Variant == Options.CloudMaskVariant) is { } cloudMask &&
            products.SingleOrDefault(product => product.Variant == Options.CloudLabelVariant) is { } cloudLabels)
        {
            layerProducts.Add(CreateLayer(cloudMask, "cloud-mask", 30, PresentationBlendMode.Normal, 1_000_000));
            layerProducts.Add(CreateLayer(cloudLabels, "cloud-labels", 40, PresentationBlendMode.Lighten, 1_000_000));
        }
        if (products.SingleOrDefault(product => product.Variant == Options.SatelliteVariant) is { } satellite &&
            products.SingleOrDefault(product => product.Variant == Options.SatelliteStatusVariant) is { } satelliteStatus)
        {
            var status = CaptureSatelliteProducts.ParseStatus(satelliteStatus.Payload.Span);
            using var statusDocument = JsonDocument.Parse(OrbitalContract.SerializeCanonical(status));
            var payload = PresentationLayerPayloadJson.Parse(satellite.Payload).Payload!;
            var artifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, satellite);
            var source = new PresentationProductReference(artifact.ArtifactId, payload.ContentIdentitySha256,
                artifact.MediaType, reference.Compatibility);
            var selection = Options.Layers.FirstOrDefault(item => item.Kind == OrbitalTrackPresentation.LayerKind);
            var layer = LayeredPresentationJson.CreateLayer(OrbitalTrackPresentation.LayerKind, source,
                scenePayload.SourceIdentitySha256, PresentationCoordinateSpace.ScenePixels,
                PresentationLayerCompositor.AlgorithmVersion, OrbitalTrackPresentation.ProducerVersion, selection?.ZOrder ?? 45,
                PresentationBlendMode.Normal, 1_000_000, selection?.Enabled ?? false,
                JsonSerializer.SerializeToElement(new { Satellite = statusDocument.RootElement }));
            layerProducts.Add(new(layer, artifact));
        }
        if (Options.SmallBodyVariant is not null &&
            products.SingleOrDefault(product => product.Variant == Options.SmallBodyVariant) is { } smallBodies &&
            PresentationLayerPayloadJson.Parse(smallBodies.Payload).Payload is { Markers.Count: > 0 })
        {
            layerProducts.Add(CreateLayer(smallBodies, PredictedSmallBodyLayer.LayerKind, 46,
                PresentationBlendMode.Normal, 1_000_000, defaultEnabled: false));
        }
        var manifest = PresentationProcessingProducts.CreateManifestProduct(
            reference, scenePayload.SourceIdentitySha256, layerProducts, Options.OutputVariant, baseArtifact);
        LayeredPresentationCaptureProcessing.Add(context, manifest);
        return ValueTask.CompletedTask;

        PresentationLayerProductInput CreateLayer(
            ProcessingProduct product, string kind, int defaultZOrder,
            PresentationBlendMode blendMode, int opacityMillionths, bool defaultEnabled = true)
        {
            var selection = Options.Layers.FirstOrDefault(item => string.Equals(item.Kind, kind, StringComparison.Ordinal))
                ?? Options.Layers.FirstOrDefault(item => item.Kind != "scene-annotation" && PresentationLayerKinds.Matches(item.Kind, kind))
                ?? Options.Layers.FirstOrDefault(item => PresentationLayerKinds.Matches(item.Kind, kind));
            var zOrder = selection?.ZOrder is { } configuredZOrder
                ? PresentationLayerKinds.ResolveZOrder(selection.Kind, kind, configuredZOrder)
                : defaultZOrder;
            return LayeredPresentationCaptureProcessing.Layer(product, kind, scenePayload.SourceIdentitySha256,
                zOrder, blendMode, opacityMillionths, selection?.Enabled ?? defaultEnabled,
                context, reference.Compatibility);
        }
    }
}

internal sealed class PresentationMaterializerCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    PresentationMaterializerProcessingStepOptions options)
    : ConfigurableCaptureProcessingStep<PresentationMaterializerProcessingStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    private static readonly ProcessingRecipeDefinition SharedRecipe = new(
        PresentationProcessingProducts.MaterializationRecipeName,
        "1.0.0",
        "typed-presentation-materialization-v1",
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => PresentationProcessingProducts.MaterializationRecipeName;
    public string? SharedStepVersion => SharedRecipe.ImplementationVersion;
    public ProcessingRecipeDefinition? SharedOutputRecipe => SharedRecipe;
    public IReadOnlyList<ProcessingAlgorithmIdentity> SharedOutputAlgorithms { get; } =
    [
        new("presentation-compositor", PresentationLayerCompositor.AlgorithmVersion),
        new(PresentationMaterializationExecutor.PackedEncoderName, PresentationMaterializationExecutor.PackedEncoderVersion)
    ];
    public FrameArtifactRole OutputRole => FrameArtifactRole.AnnotatedPreview;
    public string OutputVariant => Options.OutputVariant;
    public string? OutputMediaType => "application/x-hvo-packed-image";
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview, FrameArtifactRole.Metadata };
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements =>
    [
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview },
            new HashSet<string> { BuiltInProcessingRecipes.EncodedPreview }, Variant: Options.BasePreviewVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { PresentationProcessingProducts.ManifestRecipeName }, new HashSet<string> { OverlayManifestV1.CurrentSchemaVersion }),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneAnnotationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneCardinalVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneImageCircleVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { SceneStylePresentationCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneConstellationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudMaskVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudLabelVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { PresentationProcessingProducts.MetadataFactsRecipeName }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion, PresentationMetadataFactsProductV1.RichTextSchemaVersion }
            : new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion }, Options.EnvironmentFactsVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { FrameFactsPresentationCaptureProcessingStep.Recipe }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationLayerPayloadV1.RichTextSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.EnvironmentVariant)
    ];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        var products = context.GetDependencyProducts();
        var baseProduct = products.Single(product => product.Role == FrameArtifactRole.Preview &&
            string.Equals(product.Variant, Options.BasePreviewVariant, StringComparison.Ordinal));
        var manifestProduct = products.Single(product => product.SchemaVersion == OverlayManifestV1.CurrentSchemaVersion);
        var manifest = LayeredPresentationJson.ParseManifest(manifestProduct.Payload).Document
            ?? throw new InvalidDataException("The overlay-manifest dependency is invalid.");
        var suppliedLayers = products.Where(product => PresentationLayerPayloadV1.SupportsSchema(product.SchemaVersion))
            .ToDictionary(product => CaptureProcessingContext.CreateArtifactId(product.OutputIdentitySha256));
        if (suppliedLayers.Count != products.Count(product => PresentationLayerPayloadV1.SupportsSchema(product.SchemaVersion)) ||
            suppliedLayers.Keys.Any(id => manifest.Layers.All(layer => layer.SourceProduct.ArtifactId != id)))
            throw new InvalidDataException("Materializer dependencies contain duplicate or undeclared layer products.");
        var layers = manifest.Layers.Where(layer => suppliedLayers.ContainsKey(layer.SourceProduct.ArtifactId))
            .Select(layer => new PresentationLayerProductInput(layer,
                CameraAgentRecipeExecutionAdapter.CreateArtifact(context, suppliedLayers[layer.SourceProduct.ArtifactId])))
            .ToArray();
        var product = CameraAgentWorkloadTelemetry.MaterializePacked(
            CameraAgentRecipeExecutionAdapter.CreateArtifact(context, baseProduct),
            CameraAgentRecipeExecutionAdapter.CreateArtifact(context, manifestProduct), manifest, layers,
            manifest.Layers.Where(layer => Options.EnabledLayerKinds.Count == 0
                    ? layer.EnabledByDefault
                    : Options.EnabledLayerKinds.Any(kind => PresentationLayerKinds.Matches(kind, layer.LayerKind)))
                .Select(static layer => layer.LayerIdentitySha256),
            Options.OutputVariant, cancellationToken: cancellationToken);
        LayeredPresentationCaptureProcessing.Add(context, product);
        var baseFrame = context.GetDependencyArtifacts().Single(static artifact => artifact.Role == FrameArtifactRole.Preview).Frame;
        var artifact = context.AddDerivative(FrameArtifactRole.AnnotatedPreview,
            CameraAgentRecipeExecutionAdapter.CreateFrame(product, baseFrame, "PresentationMaterializer"),
            product.Recipe.IdentitySha256, product.SourceArtifactIds,
            CaptureProcessingContext.CreateArtifactId(product.OutputIdentitySha256));
        context.AssociateProcessingProduct(artifact, product);
        return ValueTask.CompletedTask;
    }
}

internal sealed class CloudPresentationLayerProcessingStepOptions
{
    /// <summary>Explicit profile opt-in; older graphs retain their unavailable-status presentation and identities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireQuantifiedAssessment { get; init; }

    [Required, MaxLength(128)] public string MaskOutputVariant { get; init; } = "cloud-mask-layer-v1";
    [Required, MaxLength(128)] public string LabelOutputVariant { get; init; } = "cloud-label-layer-v1";
    [Range(1, 65536), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? WidthPixels { get; init; }
    [Range(1, 65536), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? HeightPixels { get; init; }
    [MinLength(1), MaxLength(128), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PreviewVariant { get; init; }
    internal bool UsesPreviewGeometry => WidthPixels is null || HeightPixels is null;
    internal bool BindsPreview => UsesPreviewGeometry || PreviewVariant is not null;
    [Range(1, 8)] public int LineThickness { get; init; } = 1;
    public bool DrawLabels { get; init; } = true;
}

internal sealed class OverlayManifestProcessingStepOptions : IValidatableObject
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseSceneStyle { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SatelliteVariant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SatelliteStatusVariant { get; init; }

    [MinLength(1), MaxLength(128)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SmallBodyVariant { get; init; }
    /// <summary>Explicit graph opt-in; omitted false preserves legacy effective options and input-contract identities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseRichFrameFacts { get; init; }

    [Required, MaxLength(128)] public string OutputVariant { get; init; } = "overlay-manifest-v1";
    [Required, MaxLength(128)] public string BasePreviewVariant { get; init; } = "combined-preview";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [MaxLength(128)] public string? SceneDeepSkyVariant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeDeepSkyLayer { get; init; }
    internal string? EffectiveDeepSkyVariant => SceneDeepSkyVariant ?? (IncludeDeepSkyLayer ? "scene-deep-sky-v1" : null);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [MaxLength(128)] public string? ExpectedNotDetectedVariant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeExpectedNotDetectedLayer { get; init; }
    internal string? EffectiveExpectedNotDetectedVariant => ExpectedNotDetectedVariant ?? (IncludeExpectedNotDetectedLayer ? "expected-not-detected-layer-v1" : null);
    [Required, MaxLength(128)] public string SceneAnnotationVariant { get; init; } = "scene-annotation-layer-v1";
    [Required, MaxLength(128)] public string SceneCardinalVariant { get; init; } = "scene-cardinal-layer-v1";
    [Required, MaxLength(128)] public string SceneImageCircleVariant { get; init; } = "scene-image-circle-layer-v1";
    [Required, MaxLength(128)] public string SceneConstellationVariant { get; init; } = "scene-constellation-layer-v1";
    [Required, MaxLength(128)] public string CloudMaskVariant { get; init; } = "cloud-mask-layer-v1";
    [Required, MaxLength(128)] public string CloudLabelVariant { get; init; } = "cloud-label-layer-v1";
    [Required, MaxLength(128)] public string EnvironmentVariant { get; init; } = "environment-layer-v1";
    [Required, MaxLength(128)] public string EnvironmentFactsVariant { get; init; } = "presentation-metadata-facts-v2";
    [Range(0, 1_000_000)] public int ConstellationOpacityMillionths { get; init; } = 800_000;
    public IReadOnlyList<PresentationLayerSelectionOptions> Layers { get; init; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if ((SatelliteVariant is null) != (SatelliteStatusVariant is null) ||
            SatelliteVariant is { Length: < 1 or > 128 } || SatelliteStatusVariant is { Length: < 1 or > 128 })
            yield return new ValidationResult("Satellite layer and status variants must be supplied together.");
        if (Layers.Count > PresentationLayerKindSelection.MaximumSelectionCount ||
            Layers.Any(item => item is null || !PresentationLayerKinds.IsSupported(item.Kind)) ||
            Layers.Select(static item => PresentationLayerKinds.Canonicalize(item.Kind)).Distinct(StringComparer.Ordinal).Count() != Layers.Count)
            yield return new ValidationResult("Layer overrides must be unique supported layer kinds.", [nameof(Layers)]);
    }
}

internal sealed class PresentationMaterializerProcessingStepOptions : IValidatableObject
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseSceneStyle { get; init; }

    /// <summary>Explicit graph opt-in; omitted false preserves legacy effective options and input-contract identities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseRichFrameFacts { get; init; }

    [Required, MaxLength(128)] public string OutputVariant { get; init; } = "w6-annotated-preview";
    [Required, MaxLength(128)] public string BasePreviewVariant { get; init; } = "combined-preview";
    [Required, MaxLength(128)] public string SceneAnnotationVariant { get; init; } = "scene-annotation-layer-v1";
    [Required, MaxLength(128)] public string SceneCardinalVariant { get; init; } = "scene-cardinal-layer-v1";
    [Required, MaxLength(128)] public string SceneImageCircleVariant { get; init; } = "scene-image-circle-layer-v1";
    [Required, MaxLength(128)] public string SceneConstellationVariant { get; init; } = "scene-constellation-layer-v1";
    [Required, MaxLength(128)] public string CloudMaskVariant { get; init; } = "cloud-mask-layer-v1";
    [Required, MaxLength(128)] public string CloudLabelVariant { get; init; } = "cloud-label-layer-v1";
    [Required, MaxLength(128)] public string EnvironmentVariant { get; init; } = "environment-layer-v1";
    [Required, MaxLength(128)] public string EnvironmentFactsVariant { get; init; } = "presentation-metadata-facts-v2";
    public IReadOnlyList<string> EnabledLayerKinds { get; init; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (EnabledLayerKinds.Count > PresentationLayerKindSelection.MaximumSelectionCount ||
            EnabledLayerKinds.Any(kind => !PresentationLayerKinds.IsSupported(kind)) ||
            EnabledLayerKinds.Select(PresentationLayerKinds.Canonicalize).Distinct(StringComparer.Ordinal).Count() != EnabledLayerKinds.Count)
            yield return new ValidationResult("Enabled layers must be unique supported layer kinds.", [nameof(EnabledLayerKinds)]);
    }
}

internal sealed class PresentationLayerSelectionOptions
{
    [Required, MaxLength(64)] public string Kind { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    [Range(-1024, 1024)] public int? ZOrder { get; init; }
}
