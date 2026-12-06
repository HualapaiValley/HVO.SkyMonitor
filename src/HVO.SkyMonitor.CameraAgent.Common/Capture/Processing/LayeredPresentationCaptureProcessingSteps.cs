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

internal class ScenePresentationLayerCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    ScenePresentationLayerProcessingStepOptions options, IServiceProvider? serviceProvider = null)
    : ConfigurableCaptureProcessingStep<ScenePresentationLayerProcessingStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IMultiOutputCaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    internal const string Recipe = "scene-presentation-layer";
    protected virtual string ProducerVersion => PresentationLayerProducers.SceneProducerVersion;
    private ProcessingRecipeDefinition SharedLayerRecipe => new(
        PresentationProcessingProducts.LayerRecipeName,
        "1.0.0",
        ProducerVersion,
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => Recipe;
    public string? SharedStepVersion => ProducerVersion;
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string OutputVariant => Options.AnnotationOutputVariant;
    public virtual string? OutputSchemaVersion => PresentationLayerPayloadV1.CurrentSchemaVersion;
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
            Options.MarkerValue is { } marker ? new(marker, marker, marker) : null,
            Options.LabelValue is { } label ? new(label, label, label) : null,
            new(Options.ConstellationLineRed, Options.ConstellationLineGreen, Options.ConstellationLineBlue),
            Options.ImageCircleValue is { } circle ? new(circle, circle, circle) : null,
            Options.CardinalValue is { } cardinal ? new(cardinal, cardinal, cardinal) : null, Options.CardinalScale);
        HorizonObstructionSceneEligibility? horizon = null;
        if (context.Config.Rig.HorizonObstruction is { } profile)
        {
            horizon = new(new HorizonObstructionEvaluator(profile, context.Config.Rig,
                HorizonCaptureObserver.Resolve(context, serviceProvider),
                context.ReconstructionDescriptor?.Location ?? context.Config.DeploymentLocation?.ToProvenance()), context.Config.Rig, scene);
            context.RecordCanonicalInput("horizon-scene-eligibility", "1", horizon.IdentitySha256);
        }
        var payloads = Produce(
            scene, style, Options.DrawMarkers, Options.DrawLabels, Options.DrawConstellationLines,
            Options.DrawImageCircle, Options.DrawCardinalDirections, measured, Options.ExpectedPositionDiagnostics, horizon,
            allowCompatibleExposureAssociations);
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
    protected virtual PresentationSceneLayerPayloadsV2 Produce(ProjectedSceneV1 scene, PresentationAnnotationStyleV1 style,
        bool markers, bool labels, bool constellations, bool circle, bool cardinals,
        MeasuredStellarAssociationsV1? measured, bool expected, HorizonObstructionSceneEligibility? horizon,
        bool allowCompatibleExposureAssociations = false) =>
        PresentationLayerProducers.FromProjectedSceneGroupsV2(scene, style, markers, labels, constellations, circle, cardinals, measured, expected, horizon,
            includeDeepSky: !Options.IncludeDeepSkyLayer, deepSkyStyle: Options.ApplyInlineDeepSkyStyle ? Options.ToDeepSkyStyle() : null,
            allowCompatibleExposureAssociations: allowCompatibleExposureAssociations);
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
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata };
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements =>
    [
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.CloudAssessment },
            new HashSet<string>(StringComparer.Ordinal) { CloudAssessmentV1.CurrentSchemaVersion })
    ];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var assessmentProduct = context.GetDependencyProducts().Single();
        var assessment = CloudAssessmentJson.Parse(assessmentProduct.Payload).Assessment
            ?? throw new InvalidDataException("The cloud-assessment dependency is invalid.");
        if (Options.RequireQuantifiedAssessment && assessment.Status != CloudAssessmentStatus.Quantified)
        {
            context.AddProcessingOutcome(ProcessingOutcome.Skipped(assessment.ReasonCodes[0]));
            return ValueTask.CompletedTask;
        }
        var source = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, assessmentProduct);
        var payloads = PresentationLayerProducers.FromCloudAssessmentGroups(
            assessment, Options.WidthPixels, Options.HeightPixels, Options.DrawLabels, Options.LineThickness);
        var mask = PresentationProcessingProducts.CreateLayerProduct(
            payloads.Mask, Options.MaskOutputVariant, [source], PresentationLayerProducers.CloudProducerVersion);
        var labels = PresentationProcessingProducts.CreateLayerProduct(
            payloads.Labels, Options.LabelOutputVariant, [source], PresentationLayerProducers.CloudProducerVersion);
        LayeredPresentationCaptureProcessing.Add(context, mask, labels);
        return ValueTask.CompletedTask;
    }
}

internal sealed class EnvironmentPresentationLayerCaptureProcessingStep(
    CaptureProcessingStepMetadata metadata,
    EnvironmentPresentationLayerProcessingStepOptions options,
    PresentationMetadataFactsBuilder factsBuilder)
    : ConfigurableCaptureProcessingStep<EnvironmentPresentationLayerProcessingStepOptions>(metadata, options),
      ICaptureProcessingGraphStep, IMultiOutputCaptureProcessingGraphStep, IRequiredCaptureProcessingDependencies
{
    internal const string Recipe = "environment-presentation-layer";
    private static readonly ProcessingRecipeDefinition SharedFactsRecipe = new(
        PresentationProcessingProducts.MetadataFactsRecipeName,
        "1.0.0",
        PresentationLayerProducers.MetadataProducerVersion,
        ProcessingOperationKind.Transform);
    private static readonly ProcessingRecipeDefinition SharedLayerRecipe = new(
        PresentationProcessingProducts.LayerRecipeName,
        "1.0.0",
        PresentationLayerProducers.MetadataProducerVersion,
        ProcessingOperationKind.Transform);
    public bool Enabled => true;
    public string RecipeName => Recipe;
    public string? SharedStepVersion => PresentationLayerProducers.MetadataProducerVersion;
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string OutputVariant => Options.OutputVariant;
    public string? OutputSchemaVersion => PresentationLayerPayloadV1.CurrentSchemaVersion;
    public string? OutputMediaType => PresentationLayerPayloadJson.MediaType;
    public IReadOnlyList<CaptureProcessingOutputDescriptor> Outputs =>
    [
        new(FrameArtifactRole.Metadata, Options.FactsOutputVariant,
            PresentationProcessingProducts.MetadataFactsRecipeName, PresentationMetadataFactsProductV1.CurrentSchemaVersion,
            SharedFactsRecipe, MediaType: PresentationMetadataFactsProductV1.MediaType),
        new(FrameArtifactRole.Metadata, Options.OutputVariant, RecipeName, OutputSchemaVersion, SharedLayerRecipe,
            MediaType: OutputMediaType)
    ];
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole>
    {
        FrameArtifactRole.Metadata,
        FrameArtifactRole.Preview
    };
    public IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements =>
    [
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string>(StringComparer.Ordinal) { BuiltInProcessingRecipes.ProjectedScene },
            new HashSet<string>(ProjectedSceneV1.SupportedSchemaVersions, StringComparer.Ordinal)),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Preview },
            Variant: Options.StackPreviewVariant)
    ];

    public override async ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
    {
        var descriptor = context.ReconstructionDescriptor
            ?? throw new InvalidOperationException("Environment presentation requires a reconstruction descriptor.");
        var dependencyProducts = context.GetDependencyProducts();
        var sceneProduct = dependencyProducts.Single(product => ProjectedSceneV1.IsSupportedSchemaVersion(product.SchemaVersion));
        var scene = ProjectedSceneJson.Parse(sceneProduct.Payload).Scene
            ?? throw new InvalidDataException("The projected-scene dependency is invalid.");
        var previewProduct = dependencyProducts.Single(product => product.Role == FrameArtifactRole.Preview);
        var stackProduct = ResolveStackProduct(context, previewProduct) ?? throw new InvalidDataException(
            "Environment presentation requires combined-preview stack lineage.");
        var sceneArtifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, sceneProduct);
        var stackArtifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, stackProduct);
        var facts = await factsBuilder.BuildAsync(
            context, scene, stackProduct, [sceneArtifact.ArtifactId, stackArtifact.ArtifactId],
            Options.EnvironmentalKinds, cancellationToken).ConfigureAwait(false);
        if (facts is null)
        {
            context.AddProcessingOutcome(ProcessingOutcome.RetryableFailure(ProcessingReasonCodes.EnvironmentAssociationPending));
            return;
        }
        var factsProduct = PresentationProcessingProducts.CreateMetadataFactsProduct(
            facts, Options.FactsOutputVariant, [sceneArtifact, stackArtifact]);
        var source = CameraAgentRecipeExecutionAdapter.CreateArtifact(context, factsProduct);
        var payload = PresentationLayerProducers.FromMetadataFacts(
            facts.Corners, Options.WidthPixels, Options.HeightPixels,
            Options.Value is { } value ? new PresentationColor(value, value, value) : null,
            Options.Scale, Options.Inset, Options.LineSpacing);
        var product = PresentationProcessingProducts.CreateLayerProduct(
            payload, Options.OutputVariant, [source], PresentationLayerProducers.MetadataProducerVersion);
        LayeredPresentationCaptureProcessing.Add(context, factsProduct, product);

        static ProcessingProduct? ResolveStackProduct(CaptureProcessingContext context, ProcessingProduct previewProduct)
        {
            var current = previewProduct;
            for (var depth = 0; depth < 4; depth++)
            {
                if (string.Equals(current.Recipe.Descriptor.Name, BuiltInProcessingRecipes.RollingMean, StringComparison.Ordinal))
                    return current;
                if (current.SourceArtifactIds.Count != 1 || context.GetProcessingProduct(current.SourceArtifactIds[0]) is not { } source)
                    return null;
                current = source;
            }
            return null;
        }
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
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneAnnotationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneCardinalVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneImageCircleVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneConstellationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudMaskVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudLabelVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { PresentationProcessingProducts.MetadataFactsRecipeName }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion, PresentationMetadataFactsProductV1.RichTextSchemaVersion }
            : new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion }, Options.EnvironmentFactsVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { EnvironmentPresentationLayerCaptureProcessingStep.Recipe }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationLayerPayloadV1.RichTextSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.EnvironmentVariant),
        .. (Options.EffectiveDeepSkyVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe },
            new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion },
            Options.EffectiveDeepSkyVariant, Required: false)]),
        .. (Options.EffectiveExpectedNotDetectedVariant is null ? Array.Empty<CaptureProcessingDependencyRequirement>() :
        [new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata },
            new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe },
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
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneAnnotationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneCardinalVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneImageCircleVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { ScenePresentationLayerCaptureProcessingStep.Recipe }, Options.UseSceneStyle
            ? new HashSet<string> { PresentationLayerPayloadV1.SceneStyleSchemaVersion, PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }
            : new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.SceneConstellationVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudMaskVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { CloudPresentationLayerCaptureProcessingStep.Recipe }, new HashSet<string> { PresentationLayerPayloadV1.CurrentSchemaVersion, PresentationLayerPayloadV1.SemanticSchemaVersion, PresentationLayerPayloadV1.PreviousSchemaVersion }, Options.CloudLabelVariant, Required: false),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { PresentationProcessingProducts.MetadataFactsRecipeName }, Options.UseRichFrameFacts
            ? new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion, PresentationMetadataFactsProductV1.RichTextSchemaVersion }
            : new HashSet<string> { PresentationMetadataFactsProductV1.CurrentSchemaVersion }, Options.EnvironmentFactsVariant),
        new(new HashSet<FrameArtifactRole> { FrameArtifactRole.Metadata }, new HashSet<string> { EnvironmentPresentationLayerCaptureProcessingStep.Recipe }, Options.UseRichFrameFacts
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

internal class ScenePresentationLayerProcessingStepOptions : IValidatableObject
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
    [Range(0, 255)] public byte? MarkerValue { get; init; }
    [Range(0, 255)] public byte? LabelValue { get; init; }
    [Range(0, 255)] public byte ConstellationLineRed { get; init; } = 96;
    [Range(0, 255)] public byte ConstellationLineGreen { get; init; } = 160;
    [Range(0, 255)] public byte ConstellationLineBlue { get; init; } = 255;
    [Range(0, 255)] public byte? ImageCircleValue { get; init; }
    [Range(0, 255)] public byte? CardinalValue { get; init; }
    [Range(1, 8)] public int CardinalScale { get; init; } = 2;
    /// <summary>
    /// Sky context labels expected catalog positions by default, suffixed "(expected)". Explicit false keeps only
    /// qualified measured star labels; the separate measured annotation recipe retains its strict default.
    /// </summary>
    public bool ExpectedPositionDiagnostics { get; init; } = true;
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

internal sealed class CloudPresentationLayerProcessingStepOptions
{
    /// <summary>Explicit profile opt-in; older graphs retain their unavailable-status presentation and identities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireQuantifiedAssessment { get; init; }

    [Required, MaxLength(128)] public string MaskOutputVariant { get; init; } = "cloud-mask-layer-v1";
    [Required, MaxLength(128)] public string LabelOutputVariant { get; init; } = "cloud-label-layer-v1";
    [Range(1, 65536)] public int WidthPixels { get; init; }
    [Range(1, 65536)] public int HeightPixels { get; init; }
    [Range(1, 8)] public int LineThickness { get; init; } = 1;
    public bool DrawLabels { get; init; } = true;
}

internal sealed class EnvironmentPresentationLayerProcessingStepOptions
{
    [Required, MaxLength(128)] public string FactsOutputVariant { get; init; } = "presentation-metadata-facts-v2";
    [Required, MaxLength(128)] public string OutputVariant { get; init; } = "environment-layer-v1";
    [Required, MaxLength(128)] public string StackPreviewVariant { get; init; } = "combined-preview";
    [Range(1, 65536)] public int WidthPixels { get; init; }
    [Range(1, 65536)] public int HeightPixels { get; init; }
    [Range(0, 255)] public byte? Value { get; init; }
    [Range(1, 4)] public int Scale { get; init; } = 1;
    [Range(0, 64)] public int Inset { get; init; } = 4;
    [Range(0, 16)] public int LineSpacing { get; init; } = 2;
    public IReadOnlyList<HVO.SkyMonitor.Processing.EnvironmentalObservationKind> EnvironmentalKinds { get; init; } =
    [
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.AirTemperature,
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.RelativeHumidity,
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.AtmosphericPressure,
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.WindSpeed,
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.RainState,
        HVO.SkyMonitor.Processing.EnvironmentalObservationKind.CloudCover
    ];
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
