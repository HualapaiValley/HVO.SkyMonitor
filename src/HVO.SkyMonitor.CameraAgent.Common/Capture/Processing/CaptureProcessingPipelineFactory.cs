using System;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Reflection;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed partial class CaptureProcessingPipelineFactory : ICaptureProcessingPipelineFactory
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CaptureProcessingPipelineFactory> _logger;
    private readonly CaptureProcessingTelemetry _telemetry;
    private readonly CaptureProcessingState? _processingState;
    private readonly Dictionary<string, CaptureProcessingStepRegistration> _registrationsByAlias = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CaptureProcessingStepRegistration> _registrationsByCanonicalAlias = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Type, CaptureProcessingStepRegistration> _registrationsByType = new();
    private CapturePipelineConfig? _filePipeline;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new System.Text.Json.Serialization.JsonStringEnumConverter()
        }
    };

    public CaptureProcessingPipelineFactory(
        IServiceProvider serviceProvider,
        IEnumerable<CaptureProcessingStepRegistration> registrations,
        ILogger<CaptureProcessingPipelineFactory> logger,
        CaptureProcessingTelemetry telemetry,
        CaptureProcessingState? processingState = null)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _processingState = processingState;

        ArgumentNullException.ThrowIfNull(registrations);

        foreach (var registration in registrations)
        {
            if (_registrationsByCanonicalAlias.TryGetValue(registration.Alias, out var existing) &&
                existing != registration)
            {
                throw new InvalidOperationException(
                    $"Capture processing step alias '{registration.Alias}' has conflicting registrations.");
            }
            RegisterStep(registration);
            _registrationsByCanonicalAlias[registration.Alias] = registration;
        }
    }

    public IReadOnlyList<string> StableStepAliases => _registrationsByCanonicalAlias.Keys
        .Order(StringComparer.Ordinal)
        .ToArray();

    public void SetFilePipeline(CapturePipelineConfig pipeline) => Volatile.Write(ref _filePipeline, pipeline);

    void ICaptureProcessingPipelineFactory.RecordStartupPresentationOmissions(CaptureProcessingGraph graph)
        => _processingState?.SetPresentationOmissions(graph.PresentationOmissions);

    public CaptureProcessingPlanPreview PreviewPlan(CameraModuleConfig config)
        => PreviewPlan(config, CaptureProcessingGraphCompilation.Proposal);

    public CaptureProcessingPlanPreview PreviewConfiguredPlan(
        CameraModuleConfig config, IReadOnlyList<CaptureProcessingStepConfig> basisSteps)
    {
        ArgumentNullException.ThrowIfNull(config);
        EnsureRetiredStepsAreCarriedForward(config.Pipeline.Steps, basisSteps);
        return PreviewPlan(config, CaptureProcessingGraphCompilation.ConfiguredBootstrap);
    }

    public CaptureProcessingPlanPreview PreviewRetainedPlan(CameraModuleConfig config)
        => PreviewPlan(config, CaptureProcessingGraphCompilation.RetainedCapture);

    public CaptureProcessingPlanPreview PreviewActiveProfilePlan(CameraModuleConfig config)
        => PreviewRetainedPlan(ProjectInstallerPresentation(config.Pipeline) is { } projected
            ? config with { Pipeline = projected }
            : config);

    private CapturePipelineConfig? ProjectInstallerPresentation(CapturePipelineConfig pipeline)
        => Volatile.Read(ref _filePipeline) is { } filePipeline &&
           pipeline.Steps.Any(static step => InstallerPresentationGraph.IsRetiredLayer(step.Type))
            ? InstallerPresentationGraph.ProjectSavedPipeline(pipeline, filePipeline)
            : null;

    private CaptureProcessingPlanPreview PreviewPlan(CameraModuleConfig config, CaptureProcessingGraphCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (compilation != CaptureProcessingGraphCompilation.RetainedCapture &&
            _registrationsByCanonicalAlias.ContainsKey(ExposureMeasurementProducts.StepAlias))
            ExposureMeasurementGraphPlan.EnsureMatchesProfile(config.Pipeline, config.CenteredExposure);
        var schemaVersion = config.Pipeline.SchemaVersion;
        var graph = CreateGraph(config, "cameraagent-capture-processing", schemaVersion, compilation);
        try
        {
            var pipeline = graph.LoadedPipeline ?? config.Pipeline;
            var appliedPolicy = CapturePipelineDependencyPolicies.ForLoadedPolicy(pipeline.DependencyPolicy);
            var desired = pipeline.Steps.Select(static step => new CaptureProcessingPlanNode(
                ConfiguredId(step),
                step.Type,
                step.Enabled != false,
                step.Required,
                step.Order,
                step.Options,
                step.DependsOn?.ToArray(),
                null,
                null,
                null,
                step.Publication)).ToArray();
            var configuredById = desired.ToDictionary(static node => node.Id, StringComparer.OrdinalIgnoreCase);
            var effective = graph.Nodes.Select(node => new CaptureProcessingPlanNode(
                node.Id,
                node.Alias ?? configuredById.GetValueOrDefault(node.Id)?.Alias ?? node.Step.GetType().Name,
                true,
                node.Required,
                node.EffectiveOrder,
                node.EffectiveOptions,
                node.DeclaredDependencies ?? node.Dependencies,
                node.RecipeName,
                node.OutputRole,
                node.OutputVariant,
                node.Publication)).ToArray();
            var projectedDesired = desired.Select(static node => node with
            {
                Options = RedactOptions(node.Options)
            }).ToArray();
            var projectedEffective = effective.Select(static node => node with
            {
                Options = RedactOptions(node.Options)
            }).ToArray();
            return new CaptureProcessingPlanPreview(
                schemaVersion,
                appliedPolicy,
                CaptureContractJson.ComputeCanonicalJsonSha256(CaptureContractJson.SerializeToElement(new
                {
                    SchemaVersion = schemaVersion,
                    DependencyPolicy = appliedPolicy,
                    Nodes = desired
                })),
                CaptureContractJson.ComputeCanonicalJsonSha256(CaptureContractJson.SerializeToElement(new
                {
                    SchemaVersion = schemaVersion,
                    DependencyPolicy = appliedPolicy,
                    Nodes = graph.Nodes.Select(static node => node.PlanSha256).ToArray()
                })),
                projectedDesired,
                projectedEffective)
            {
                NodeVersions = graph.SharedPlan is { } plan ? new(plan.CanonicalDefinition, pipeline) : null,
                NodeCatalog = graph.NodeCatalog
            };
        }
        finally
        {
            graph.DisposeSteps();
        }
    }

    public CaptureProcessingGraph CreateGraph(CameraModuleConfig config)
        => CreateGraph(config, "cameraagent-capture-processing", config.Pipeline.SchemaVersion);

    public CaptureProcessingGraph CreateGraph(
        CameraModuleConfig config,
        string definitionName,
        string definitionRevision)
        => CreateGraph(config, definitionName, definitionRevision, CaptureProcessingGraphCompilation.Proposal);

    public CaptureProcessingGraph CreateBootstrapGraph(CameraModuleConfig config)
        => CreateGraph(config, "cameraagent-capture-processing", config.Pipeline.SchemaVersion, CaptureProcessingGraphCompilation.ConfiguredBootstrap);

    public CaptureProcessingGraph CreateActiveProfileGraph(CameraModuleConfig config)
        => CreateGraph(config, "cameraagent-capture-processing", config.Pipeline.SchemaVersion, CaptureProcessingGraphCompilation.ActiveProfile);

    public CaptureProcessingGraph CreateRetainedGraph(CameraModuleConfig config)
        => CreateGraph(config, "cameraagent-capture-processing", config.Pipeline.SchemaVersion, CaptureProcessingGraphCompilation.RetainedCapture);

    private CaptureProcessingGraph CreateGraph(
        CameraModuleConfig config,
        string definitionName,
        string definitionRevision,
        CaptureProcessingGraphCompilation compilation)
    {
        var stopwatch = Stopwatch.StartNew();
        using var activity = CaptureProcessingTelemetry.ActivitySource.StartActivity("processing-graph.validate");
        ArgumentNullException.ThrowIfNull(config);
        var projectedPipeline = compilation is CaptureProcessingGraphCompilation.ActiveProfile or CaptureProcessingGraphCompilation.ConfiguredBootstrap
            ? ProjectInstallerPresentation(config.Pipeline)
            : null;
        if (projectedPipeline is not null) config = config with { Pipeline = projectedPipeline };
        var dependencyPolicy = config.Pipeline.DependencyPolicy;
        if (compilation != CaptureProcessingGraphCompilation.Proposal)
            dependencyPolicy = CapturePipelineDependencyPolicies.ForLoadedPolicy(dependencyPolicy);
        var explicitV2 = config.Pipeline.SchemaVersion == CapturePipelineSchemaVersions.ExplicitV2 &&
            dependencyPolicy == CapturePipelineDependencyPolicy.RejectEnabledHardDependent;
        var legacyV1 = config.Pipeline is
        {
            SchemaVersion: CapturePipelineSchemaVersions.LegacyV1,
            DependencyPolicy: CapturePipelineDependencyPolicy.LegacyInference
        };
        if (config.Pipeline.SchemaVersion is not
            (CapturePipelineSchemaVersions.LegacyV1 or CapturePipelineSchemaVersions.ExplicitV2))
        {
            throw new InvalidOperationException(
                $"Unsupported capture pipeline schema '{config.Pipeline.SchemaVersion}'.");
        }
        if (!explicitV2 && !legacyV1)
        {
            throw new InvalidOperationException(
                $"Capture pipeline schema '{config.Pipeline.SchemaVersion}' cannot use dependency policy '{config.Pipeline.DependencyPolicy}'.");
        }
        var originalSteps = config.Pipeline.Steps;
        var retired = originalSteps.Where(static step => IsRetiredPresentationKind(step.Type)).ToArray();
        if (compilation == CaptureProcessingGraphCompilation.Proposal && retired.Length > 0)
        {
            throw new InvalidOperationException(
                $"Capture processing step type '{retired[0].Type}' is retired and cannot be used in a new graph.");
        }
        var configuredSteps = retired.Length == 0
            ? originalSteps
            : originalSteps.Where(step => !IsRetiredPresentationKind(step.Type)).ToArray();
        var effectiveLayout = config.Rig.Readout is null
            ? null
            : SensorReadoutResolver.Resolve(config.Rig.Sensor, config.Rig.Readout).Layout;
        IReadOnlyList<CaptureProcessingStepConfig> pipelineConfig = configuredSteps;
        Dictionary<string, CaptureProcessingStepConfig>? explicitSteps = null;
        if (legacyV1 && configuredSteps.Any(static step => step.Enabled is not null))
        {
            throw new InvalidOperationException("The top-level enabled field is supported only by capture pipeline v2.");
        }
        if (legacyV1 && configuredSteps.Any(static step => step.Publication is not null))
        {
            throw new InvalidOperationException("Per-step publication policy is supported only by capture pipeline v2.");
        }
        if (explicitV2)
        {
            if (retired.Length == 0) explicitSteps = ValidateExplicitConfiguration(configuredSteps);
            pipelineConfig = configuredSteps.Where(static step => step.Enabled != false).ToArray();
        }
        if (legacyV1 && originalSteps.Count == 0 && _registrationsByType.Count > 0)
        {
            var effectivePixelFormat = effectiveLayout?.PixelFormat ?? config.Rig.Sensor.PixelFormat;
            pipelineConfig = _registrationsByType.Values
                .Where(registration => registration.AutoInclude &&
                    (effectivePixelFormat is CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16 ||
                     registration.ImplementationType != typeof(CalibrationCaptureProcessingStep) &&
                     registration.ImplementationType != typeof(RollingCombinationCaptureProcessingStep)))
                .OrderBy(static registration => registration.DefaultOrder)
                .Select(static registration => new CaptureProcessingStepConfig(
                    registration.Alias,
                    registration.Alias,
                    registration.DefaultOrder))
                .ToArray();
        }

        var configured = new List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)>(pipelineConfig.Count);
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var stepConfig in pipelineConfig)
            {
                var step = CreateStep(stepConfig, identifiers, explicitV2, compilation, out var effectiveConfig);
                if (explicitV2 && effectiveConfig.Publication is not null &&
                    step is not ICaptureProcessingGraphStep)
                {
                    (step as IDisposable)?.Dispose();
                    throw new InvalidOperationException(
                        $"Capture pipeline v2 step '{step.Name}' cannot publish because it produces no artifact.");
                }
                if (step is ICaptureProcessingGraphStep { Enabled: false })
                {
                    (step as IDisposable)?.Dispose();
                    if (explicitV2)
                    {
                        throw new InvalidOperationException(
                            $"Capture processing step '{step.Name}' must use the top-level enabled field instead of an options-level enabled value.");
                    }
                    continue;
                }
                configured.Add((effectiveConfig, step));
            }

            var loadedPipeline = projectedPipeline;
            ImmutableArray<string> presentationOmissions = [];
            if (retired.Length > 0)
            {
                configuredSteps = OmitRetiredNodesAndBrokenInputs(retired, configuredSteps, configured, out presentationOmissions);
                if (explicitV2) explicitSteps = ValidateExplicitConfiguration(configuredSteps);
                loadedPipeline = config.Pipeline with { Steps = configuredSteps };
            }
            if (legacyV1)
            {
                InferLegacyDependencies(configured);
            }

            var catalog = explicitSteps is null ? [] : BuildNodeCatalog(explicitSteps, configured, compilation);
            var catalogById = catalog.ToDictionary(static node => node.Id, StringComparer.OrdinalIgnoreCase);
            if (explicitSteps is not null)
            {
                ApplyDependencyPolicy(catalog, catalogById, configured);
            }

            var nodesById = configured.ToDictionary(
                static item => item.Step.Name,
                StringComparer.OrdinalIgnoreCase);
            foreach (var item in configured)
            {
                foreach (var dependency in item.Config.DependsOn ?? [])
                {
                    if (explicitV2 && IsRawDependency(dependency))
                    {
                        continue;
                    }
                    if (!nodesById.ContainsKey(dependency))
                    {
                        throw new InvalidOperationException(
                            $"Capture processing step '{item.Step.Name}' depends on missing step '{dependency}'.");
                    }
                    if (string.Equals(item.Step.Name, dependency, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Capture processing step '{item.Step.Name}' cannot depend on itself.");
                    }
                }
            }

            if (configured.Count(static item => item.Step is CaptureSmallBodyLayerProcessingStep) > 1)
                throw new InvalidOperationException("A capture graph supports one predicted small-body layer producer.");
            foreach (var layer in configured.Where(static item => item.Step is CaptureSmallBodyLayerProcessingStep))
            {
                if (!explicitV2 || layer.Config.DependsOn?.Count != 1 ||
                    !IsRawDependency(layer.Config.DependsOn[0]) ||
                    layer.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal)
                    throw new InvalidOperationException("PredictedSmallBodyLayer requires an explicit v2 raw dependency and durable local publication.");
            }
            ValidateOutputs(config, effectiveLayout, configured, nodesById, explicitV2);
            if (configured.Count(static item => item.Step is MeasuredAstrometryCaptureProcessingStep) > 1)
                throw new InvalidOperationException("A capture graph supports one bounded astrometry producer.");
            foreach (var astrometry in configured.Where(static item => item.Step is MeasuredAstrometryCaptureProcessingStep))
            {
                if (!explicitV2 || astrometry.Config.Required || astrometry.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal ||
                    astrometry.Config.DependsOn is not { Count: 2 } || astrometry.Config.DependsOn.Any(id =>
                        !nodesById.TryGetValue(id, out var producer) ||
                        producer.Step is not (ProjectedSceneCaptureProcessingStep or MeasuredStellarAssociationCaptureProcessingStep) ||
                        producer.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal))
                    throw new InvalidOperationException("MeasuredAstrometry requires an optional explicit node, durable scene and measured dependencies and durable local publication.");

                // The associations must describe the same scene the solver consumes. A previously
                // committed graph keeps its plan so raw admission and replay keep their original identities.
                var sceneId = astrometry.Config.DependsOn.Single(id => nodesById[id].Step is ProjectedSceneCaptureProcessingStep);
                var measurement = astrometry.Config.DependsOn.Select(id => nodesById[id])
                    .Single(static producer => producer.Step is MeasuredStellarAssociationCaptureProcessingStep);
                var measuredInputs = measurement.Config.DependsOn ?? [];
                var measuredScenes = measurement.Step is ICenteredRawPrimaryCaptureProcessingStep
                    ? measuredInputs.Where(id => nodesById.TryGetValue(id, out var producer) &&
                        producer.Step is ProjectedSceneCaptureProcessingStep).ToArray()
                    : measuredInputs;
                if (measuredScenes is not [var measuredScene] ||
                    !string.Equals(measuredScene, sceneId, StringComparison.OrdinalIgnoreCase))
                {
                    if (compilation is CaptureProcessingGraphCompilation.Proposal or CaptureProcessingGraphCompilation.ConfiguredBootstrap)
                    {
                        throw new InvalidOperationException(
                            $"MeasuredAstrometry step '{astrometry.Step.Name}' and its association producer '{measurement.Step.Name}' must depend on the same scene producer.");
                    }
                    ((MeasuredAstrometryCaptureProcessingStep)astrometry.Step).HasCrossedSceneDependencies = true;
                }
            }
            if (configured.Count(static item => item.Step is CaptureSatelliteTracksProcessingStep) > 1)
                throw new InvalidOperationException("A capture graph supports one bounded satellite prediction producer.");
            foreach (var satellite in configured.Where(static item => item.Step is CaptureSatelliteTracksProcessingStep))
            {
                if (!explicitV2 || satellite.Config.DependsOn?.Count != 1 ||
                    !IsRawDependency(satellite.Config.DependsOn[0]) ||
                    satellite.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal)
                    throw new InvalidOperationException("CaptureSatelliteTracks requires an explicit v2 raw dependency and durable local publication.");
            }
            foreach (var layer in configured.Where(static item => item.Step is CaptureSatelliteLayerProcessingStep))
            {
                if (!explicitV2 || layer.Config.DependsOn?.Count != 1 ||
                    !nodesById.TryGetValue(layer.Config.DependsOn[0], out var producer) || producer.Step is not CaptureSatelliteTracksProcessingStep ||
                    layer.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal)
                    throw new InvalidOperationException("CaptureSatelliteLayer requires its explicit prediction producer and durable local publication.");
            }
            ValidateAstrometryPrediction(configured, explicitV2);
            ValidateStoragePublication(configured, explicitV2);
            if (compilation != CaptureProcessingGraphCompilation.RetainedCapture) ValidateProjectedSceneDependencies(config, configured);
            var sharedPlan = explicitV2
                ? CompileSharedPlan(configuredSteps, configured, nodesById, catalogById, definitionName, definitionRevision)
                : null;
            Lazy<ProcessingGraphExecutionPlan>? previousAstrometryPlan = null;
            if (compilation == CaptureProcessingGraphCompilation.RetainedCapture &&
                configured.Any(item => item.Config.DependsOn?.Any(dependency =>
                    IsSupplementaryAstrometryDependency(item.Step, dependency, nodesById)) == true))
            {
                previousAstrometryPlan = new(() => CompileSharedPlan(
                    configuredSteps, configured, nodesById, catalogById, definitionName, definitionRevision,
                    recordSupplementaryAstrometry: false));
            }
            var nodes = sharedPlan is null
                ? BuildLegacyRuntimeGraph(configured, nodesById)
                : BuildRuntimeGraph(configured, nodesById, sharedPlan);
            stopwatch.Stop();
            _telemetry.RecordValidation(nodes.Count, stopwatch.Elapsed);
            activity?.SetStatus(ActivityStatusCode.Ok);
            _logger.CaptureProcessingGraphValidated(nodes.Count);
            _logger.CaptureProcessingPipelineBuilt(nodes.Count);
            return new CaptureProcessingGraph(nodes, sharedPlan, previousAstrometryPlan, catalog)
            {
                LoadedPipeline = loadedPipeline,
                PresentationOmissions = presentationOmissions
            };
        }
        catch
        {
            foreach (var disposable in configured.Select(static item => item.Step).OfType<IDisposable>())
            {
                disposable.Dispose();
            }
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    private static void ValidateAstrometryPrediction(
        IReadOnlyList<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        bool explicitV2)
    {
        var predictions = configured.Where(static item => item.Step is AstrometryPredictionCaptureProcessingStep).ToArray();
        if (predictions.Length == 0) return;
        if (predictions.Length != 1 || !explicitV2 ||
            predictions[0].Config is not
            {
                Required: false, Publication.Persistence: CaptureProcessingPersistenceMode.DurableLocal,
                DependsOn: { Count: 1 } dependencies
            } || !IsRawDependency(dependencies[0]))
        {
            throw new InvalidOperationException("AstrometryPrediction requires one optional explicit node with only a raw dependency and durable local publication.");
        }
        var analysisInputs = configured.Where(static item => item.Step is
                MeasuredStellarAssociationCaptureProcessingStep { UsesAstrometryPrediction: true })
            .Select(static item => item.Step.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        analysisInputs.Add(predictions[0].Step.Name);
        var fits = configured.Where(static item => item.Step is MeasuredAstrometryCaptureProcessingStep { UsesAstrometryPrediction: true })
            .Select(static item => item.Step.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var consumer in configured)
        {
            var consumerDependencies = consumer.Config.DependsOn ?? [];
            if (consumerDependencies.Any(analysisInputs.Contains) &&
                (consumer.Step is not (MeasuredStellarAssociationCaptureProcessingStep { UsesAstrometryPrediction: true } or
                    MeasuredAstrometryCaptureProcessingStep { UsesAstrometryPrediction: true }) ||
                 consumer.Config.Required || consumer.Config.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal))
                throw new InvalidOperationException("Only optional durable measured nodes configured for AstrometryPrediction may consume its analysis inputs.");
            // A terminal, retained assessment may still have local Storage or outcome consumers. Existing
            // storage-policy validation disallows upload of the layoutless fit and context.
            if (consumerDependencies.Any(fits.Contains) && consumer.Step is not (SiloCaptureProcessingStep or TelemetryCaptureProcessingStep))
                throw new InvalidOperationException("Only Storage and Telemetry may consume an independent astrometry assessment.");
        }
    }

    private static void ValidateProjectedSceneDependencies(
        CameraModuleConfig config,
        IReadOnlyList<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured)
    {
        var scenes = configured.Where(static item =>
            item.Step is ProjectedSceneCaptureProcessingStep { IsAstrometryPrediction: false, IsExposurePrediction: false }).ToArray();
        var sceneBearing = string.Equals(config.ModuleType, "VirtualSky", StringComparison.OrdinalIgnoreCase);
        if (scenes.Length > 1 || sceneBearing && scenes.Length != 1)
            throw new InvalidOperationException(
                "Scene-bearing captures require exactly one explicitly configured, enabled ProjectedScene node.");
        if (scenes.Length == 0) return;
        if (scenes[0].Config.DependsOn?.Any(IsRawDependency) != true ||
            scenes[0].Config.Publication?.Persistence == CaptureProcessingPersistenceMode.MemoryOnly)
            throw new InvalidOperationException("The canonical ProjectedScene node must explicitly depend on '$raw' and persist durably.");
    }

    internal static bool HasRetiredPresentationKinds(CapturePipelineConfig pipeline)
        => pipeline.Steps.Any(static step => IsRetiredPresentationKind(step.Type));

    internal static void EnsureRetiredStepsAreCarriedForward(
        IReadOnlyList<CaptureProcessingStepConfig> steps, IReadOnlyList<CaptureProcessingStepConfig> basisSteps)
    {
        var remaining = basisSteps.Where(static step => IsRetiredPresentationKind(step.Type))
            .GroupBy(RetiredStepIdentity)
            .ToDictionary(static group => group.Key, static group => group.Count());
        foreach (var step in steps.Where(static step => IsRetiredPresentationKind(step.Type)))
        {
            var key = RetiredStepIdentity(step);
            if (remaining.GetValueOrDefault(key) == 0)
                throw new ArgumentException($"Capture processing step type '{step.Type}' is retired and cannot be added to a schedule profile.", nameof(steps));
            remaining[key]--;
        }

        static (string Id, string Type) RetiredStepIdentity(CaptureProcessingStepConfig step)
            => (ConfiguredId(step).ToUpperInvariant(), step.Type.ToUpperInvariant());
    }

    private static bool IsRetiredPresentationKind(string? type)
    {
        // Match the removed aliases and legacy CLR spellings only at the load boundary.
        var kind = InstallerPresentationGraph.UnqualifiedKind(type);
        return InstallerPresentationGraph.IsRetiredLayer(type) ||
            kind.Equals("Annotation", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("AnnotationCaptureProcessingStep", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("projected-annotation-v5", StringComparison.OrdinalIgnoreCase);
    }

    private CaptureProcessingStepConfig[] OmitRetiredNodesAndBrokenInputs(
        IReadOnlyList<CaptureProcessingStepConfig> retired,
        IReadOnlyList<CaptureProcessingStepConfig> remaining,
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        out ImmutableArray<string> presentationOmissions)
    {
        var omitted = retired.Select(ConfiguredId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lostPresentation = retired.Any(static step => step.Enabled != false);
        foreach (var step in retired)
        {
            _logger.CaptureProcessingRetiredNodeIgnored(ConfiguredId(step), step.Type);
        }
        var active = configured.ToDictionary(static item => item.Step.Name, static item => item.Step, StringComparer.OrdinalIgnoreCase);
        if (active.Keys.Any(omitted.Contains))
            throw new InvalidOperationException("A retired and an enabled processing step use the same identifier.");

        // A missing optional edge is pruned. If a consumer can no longer bind its required
        // inputs, omit it too, then apply the same rule to its consumers.
        bool changed;
        do
        {
            changed = false;
            for (var index = configured.Count - 1; index >= 0; index--)
            {
                var item = configured[index];
                var declared = item.Config.DependsOn;
                if (declared is null || !declared.Any(omitted.Contains)) continue;
                var dependencies = declared.Where(id => !omitted.Contains(id)).ToArray();
                if (dependencies.Length == 0 || LostRequiredInputs(item.Step, dependencies, active))
                {
                    omitted.Add(item.Step.Name);
                    active.Remove(item.Step.Name);
                    configured.RemoveAt(index);
                    lostPresentation |= item.Step is OverlayManifestCaptureProcessingStep or
                        ICaptureProcessingGraphStep { OutputRole: FrameArtifactRole.Preview or FrameArtifactRole.AnnotatedPreview };
                    (item.Step as IDisposable)?.Dispose();
                    _logger.CaptureProcessingDependentNodeIgnored(item.Step.Name);
                    changed = true;
                }
                else
                {
                    configured[index] = (item.Config with { DependsOn = dependencies }, item.Step);
                }
            }
        } while (changed);

        presentationOmissions = lostPresentation ? [.. omitted.Order(StringComparer.OrdinalIgnoreCase)] : [];
        return remaining.Where(step => !omitted.Contains(ConfiguredId(step)))
            .Select(step => step.DependsOn?.Any(omitted.Contains) == true
                ? step with { DependsOn = step.DependsOn.Where(id => !omitted.Contains(id)).ToArray() }
                : step)
            .ToArray();

        static bool LostRequiredInputs(
            ICaptureProcessingStep step, string[] dependencies, Dictionary<string, ICaptureProcessingStep> active)
        {
            if (step is not ICaptureProcessingGraphStep graphStep) return false;
            var producers = dependencies.Where(id => !IsRawDependency(id)).Select(id => active.GetValueOrDefault(id)).ToArray();
            // Leave unrelated invalid references to the normal validator.
            if (!producers.All(static producer => producer is ICaptureProcessingGraphStep)) return false;
            var inputSteps = producers.Cast<ICaptureProcessingGraphStep>().ToArray();
            var matching = inputSteps.Where(producer => graphStep.AcceptedInputRoles.Contains(producer.OutputRole)).ToArray();
            return step switch
            {
                IRequiredCaptureProcessingDependencies required => !TryAssignRequiredDependencies(
                    step is ICenteredRawPrimaryCaptureProcessingStep ? inputSteps : matching, required.DependencyRequirements, out _),
                ICompoundCaptureProcessingGraphStep compound => !HasRequiredCompoundInputs(compound, matching, inputSteps.Length),
                _ => false
            };
        }
    }

    private static string ConfiguredId(CaptureProcessingStepConfig step)
        => string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim();

    private Dictionary<string, CaptureProcessingStepConfig> ValidateExplicitConfiguration(
        IReadOnlyList<CaptureProcessingStepConfig> configuredSteps)
    {
        var byId = new Dictionary<string, CaptureProcessingStepConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in configuredSteps)
        {
            ThrowIfObsoleteStorageType(step.Type);
            if (string.IsNullOrWhiteSpace(step.Type) ||
                step.Enabled != false && !_registrationsByCanonicalAlias.ContainsKey(step.Type))
            {
                throw new InvalidOperationException(
                    $"Capture pipeline v2 step type '{step.Type}' is not a registered stable alias.");
            }
            var id = ConfiguredId(step);
            if (IsRawDependency(id))
            {
                throw new InvalidOperationException("'$raw' is reserved and cannot be used as a processing step identifier.");
            }
            if (!byId.TryAdd(id, step))
            {
                throw new InvalidOperationException($"Duplicate capture processing step identifier '{id}'.");
            }
            if (step.Options is { ValueKind: JsonValueKind.Object } options &&
                options.EnumerateObject().Any(static property => string.Equals(
                    property.Name, "enabled", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Capture pipeline v2 step '{id}' must use the top-level enabled field, not options.enabled.");
            }
            if (step.Publication is { } publication)
            {
                if (!Enum.IsDefined(publication.Persistence))
                {
                    throw new InvalidOperationException(
                        $"Capture pipeline v2 step '{id}' publication persistence mode is unsupported.");
                }
            }
        }

        foreach (var (id, step) in byId.Where(static item => item.Value.Enabled != false))
        {
            if (step.DependsOn is null || step.DependsOn.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Capture pipeline v2 step '{id}' must declare an explicit dependency, including '$raw' for a raw input.");
            }
            foreach (var dependency in step.DependsOn)
            {
                if (IsRawDependency(dependency))
                {
                    continue;
                }
                if (!byId.ContainsKey(dependency))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{id}' depends on missing step '{dependency}'.");
                }
            }
        }
        return byId;
    }

    private static void ValidateStoragePublication(
        IReadOnlyList<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        bool explicitV2)
    {
        if (explicitV2 && configured.Any(static item =>
                item.Config.Publication?.Persistence == CaptureProcessingPersistenceMode.DurableLocal) &&
            !configured.Any(static item => item.Step is SiloCaptureProcessingStep))
            throw new InvalidOperationException("Durable processing outputs require an enabled Storage step.");
    }

    private static void InferLegacyDependencies(
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured)
    {
        var legacyOrdered = configured
            .OrderBy(static item => item.Step.Order)
            .ThenBy(static item => item.Step.Name, StringComparer.Ordinal)
            .ToArray();
        for (var legacyIndex = 0; legacyIndex < legacyOrdered.Length; legacyIndex++)
        {
            var item = legacyOrdered[legacyIndex];
            if (item.Config.DependsOn is not null || item.Step is not ICaptureProcessingGraphStep graphStep)
            {
                continue;
            }
            var producer = legacyOrdered
                .Take(legacyIndex)
                .Where(candidate => candidate.Step is ICaptureProcessingGraphStep candidateGraph &&
                    graphStep.AcceptedInputRoles.Contains(candidateGraph.OutputRole))
                .OrderByDescending(static candidate => candidate.Step.Order)
                .ThenByDescending(static candidate => candidate.Step.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (producer.Step is not null)
            {
                var configuredIndex = configured.FindIndex(candidate => string.Equals(
                    candidate.Step.Name, item.Step.Name, StringComparison.OrdinalIgnoreCase));
                configured[configuredIndex] = (item.Config with { DependsOn = [producer.Step.Name] }, item.Step);
            }
        }
    }

    private static void ValidateOutputs(
        CameraModuleConfig config,
        FrameLayoutDescriptor? effectiveLayout,
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById,
        bool explicitV2)
    {
        var outputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in configured)
        {
            if (explicitV2 && item.Step is ICaptureProcessingArtifactConsumer consumer)
            {
                var consumerDependencies = item.Config.DependsOn ?? [];
                if ((consumerDependencies.Any(IsRawDependency) &&
                     !consumer.AcceptedDependencyRoles.Contains(FrameArtifactRole.Raw)) ||
                    consumerDependencies
                        .Where(static dependency => !IsRawDependency(dependency))
                        .Select(dependency => nodesById[dependency].Step)
                        .Any(dependency => dependency is not ICaptureProcessingGraphStep producer ||
                            !consumer.AcceptedDependencyRoles.Contains(producer.OutputRole)))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' declares an unsupported artifact dependency.");
                }
                continue;
            }
            if (explicitV2 && item.Step is ICaptureProcessingOutcomeConsumer)
            {
                if ((item.Config.DependsOn ?? []).Any(IsRawDependency))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' declares an unsupported outcome dependency.");
                }
                continue;
            }
            if (item.Step is not ICaptureProcessingGraphStep graphStep)
            {
                continue;
            }
            var advertisedOutputs = GetOutputs(graphStep);
            if (advertisedOutputs.Any(output => !outputs.Add($"{output.Role}\0{output.Variant}")))
            {
                throw new InvalidOperationException(
                    $"Capture processing graph declares duplicate output {graphStep.OutputRole}/{graphStep.OutputVariant} from recipe '{graphStep.RecipeName}'.");
            }

            var declaredDependencies = item.Config.DependsOn ?? [];
            var usesRaw = explicitV2 && declaredDependencies.Any(IsRawDependency);
            var dependencies = explicitV2
                ? declaredDependencies.Where(static dependency => !IsRawDependency(dependency)).ToArray()
                : declaredDependencies.ToArray();
            var centeredRawPrimary = item.Step is ICenteredRawPrimaryCaptureProcessingStep;
            if (centeredRawPrimary &&
                (!explicitV2 || config.CenteredExposure is not { } centered || !centered.IsValid() ||
                 declaredDependencies.Count(IsRawDependency) != 1 || !graphStep.AcceptedInputRoles.Contains(FrameArtifactRole.Raw) ||
                 ((ICenteredRawPrimaryCaptureProcessingStep)item.Step).DependencyRequirements.Any(requirement =>
                     requirement.Roles is null || requirement.Roles.Contains(FrameArtifactRole.Raw) ||
                     !requirement.Roles.IsSubsetOf(graphStep.AcceptedInputRoles))))
            {
                throw new InvalidOperationException(
                    $"Capture processing step '{item.Step.Name}' requires a centered raw primary and produced-only dependency requirements.");
            }

            var effectiveFormat = effectiveLayout?.PixelFormat ?? config.Rig.Sensor.PixelFormat;
            if (RequiresLinear16(graphStep.RecipeName) &&
                effectiveFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16))
            {
                throw new InvalidOperationException(
                    $"Capture processing step '{item.Step.Name}' requires a linear 16-bit input, but the configured readout emits {effectiveFormat}.");
            }
            var centeredHandlesDeclaredLayout = config.CenteredExposure is { } centeredProfile && centeredProfile.IsValid() &&
                (centeredRawPrimary || item.Step is CalibrationCaptureProcessingStep or ProjectedSceneCaptureProcessingStep) &&
                (effectiveLayout?.StoredCodeTransform == FrameStoredCodeTransform.OpaqueContainerV1 ||
                 CenteredLinearQualification.TryResolveLevels(effectiveLayout, out _, out _, out _));
            if (effectiveLayout is not null && dependencies.Length == 0 && (!explicitV2 || usesRaw) &&
                ((!centeredHandlesDeclaredLayout && !ProcessingStoredCodeIsSupported(effectiveLayout)) ||
                 effectiveLayout.ContainerDepthBits > 8 && effectiveLayout.ByteOrder != FrameByteOrder.LittleEndian))
            {
                throw new InvalidOperationException(
                    $"Capture processing step '{item.Step.Name}' does not support the configured raw readout layout.");
            }
            if (graphStep.AcceptedInputRoles.Count == 0)
            {
                continue;
            }
            if (usesRaw && !centeredRawPrimary)
            {
                if (dependencies.Length != 0 || !graphStep.AcceptedInputRoles.Contains(FrameArtifactRole.Raw))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' declares an incompatible '$raw' dependency.");
                }
                continue;
            }
            if (dependencies.Length == 0 && !centeredRawPrimary)
            {
                if (!graphStep.AcceptedInputRoles.Contains(FrameArtifactRole.Raw) &&
                    !(explicitV2 && item.Step is IRequiredCaptureProcessingDependencies typed &&
                        typed.DependencyRequirements.All(static requirement => !requirement.Required)))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' requires one explicit producing dependency.");
                }
                continue;
            }
            var producers = dependencies.Select(dependency => nodesById[dependency].Step).ToArray();
            if (producers.Any(static dependency => dependency is not ICaptureProcessingGraphStep))
            {
                throw new InvalidOperationException(
                    $"Capture processing step '{item.Step.Name}' depends on a step that does not produce an artifact.");
            }
            var matching = producers
                .Cast<ICaptureProcessingGraphStep>()
                .Where(dependency => graphStep.AcceptedInputRoles.Contains(dependency.OutputRole))
                .ToArray();
            if (item.Step is IRequiredCaptureProcessingDependencies required)
            {
                if (!TryAssignRequiredDependencies(centeredRawPrimary
                    ? producers.Cast<ICaptureProcessingGraphStep>().ToArray() : matching,
                    required.DependencyRequirements, out _))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' does not have its required dependency inputs.");
                }
                continue;
            }
            if (item.Step is ICompoundCaptureProcessingGraphStep compound)
            {
                if (!HasRequiredCompoundInputs(compound, matching, producers.Length))
                {
                    throw new InvalidOperationException(
                        $"Capture processing step '{item.Step.Name}' does not have its required compound inputs.");
                }
                continue;
            }
            if (matching.Length != 1 || matching.Length != producers.Length)
            {
                throw new InvalidOperationException(
                    $"Capture processing step '{item.Step.Name}' must have exactly one unambiguous compatible producer.");
            }
        }
    }

    private static bool HasRequiredCompoundInputs(
        ICompoundCaptureProcessingGraphStep compound, ICaptureProcessingGraphStep[] matching, int producerCount)
        => matching.Length == producerCount &&
            matching.Length == compound.RequiredDependencyRoleGroups.Count &&
            compound.RequiredDependencyRoleGroups.All(group =>
                matching.Count(dependency => group.Contains(dependency.OutputRole)) == 1) &&
            compound.RequiredDependencyRecipes.All(requirement =>
                matching.Count(dependency => dependency.OutputRole == requirement.Key &&
                    requirement.Value.Contains(dependency.RecipeName)) == 1);

    private static bool TryAssignRequiredDependencies(
        ICaptureProcessingGraphStep[] dependencies,
        IReadOnlyList<CaptureProcessingDependencyRequirement> requirements,
        out IReadOnlySet<int> optionalDependencyIndexes)
    {
        optionalDependencyIndexes = new HashSet<int>();
        if (requirements.Any(static requirement => requirement.Roles is null || requirement.Roles.Count == 0 ||
                requirement.Variant is { Length: 0 or > 128 }) ||
            dependencies.Any(dependency => GetOutputs(dependency).Count == 0))
        {
            return false;
        }
        var products = dependencies.SelectMany((dependency, dependencyIndex) => GetOutputs(dependency)
            .Select(output => (output, dependencyIndex))).ToArray();
        var candidates = requirements.Select(requirement => products
            .Select((product, index) => (product, index))
            .Where(item => requirement.Roles.Contains(item.product.output.Role) &&
                (requirement.RecipeNames is null || requirement.RecipeNames.Contains(item.product.output.RecipeName)) &&
                (requirement.SchemaVersions is null || item.product.output.SchemaVersion is { } schemaVersion &&
                    requirement.SchemaVersions.Contains(schemaVersion)) &&
                (requirement.Variant is null || string.Equals(requirement.Variant, item.product.output.Variant, StringComparison.Ordinal)))
            .Select(static item => item.index)
            .ToArray()).ToArray();
        if (requirements.Select((requirement, index) => (requirement, index))
            .Any(item => item.requirement.Required && candidates[item.index].Length == 0))
        {
            return false;
        }
        var assignedProducts = new bool[products.Length];
        var selectedProducts = new int?[requirements.Count];
        if (!Assign(0)) return false;
        var usedDependencies = selectedProducts.Where(static value => value.HasValue)
            .Select(value => products[value!.Value].dependencyIndex).ToHashSet();
        if (usedDependencies.Count != dependencies.Length) return false;
        var requiredDependencies = requirements.Select((requirement, index) => (requirement, index))
            .Where(item => item.requirement.Required && selectedProducts[item.index].HasValue)
            .Select(item => products[selectedProducts[item.index]!.Value].dependencyIndex).ToHashSet();
        optionalDependencyIndexes = usedDependencies.Where(index => !requiredDependencies.Contains(index)).ToHashSet();
        return true;

        bool Assign(int requirementIndex)
        {
            if (requirementIndex == requirements.Count)
            {
                return true;
            }
            foreach (var dependencyIndex in candidates[requirementIndex])
            {
                if (assignedProducts[dependencyIndex])
                {
                    continue;
                }
                assignedProducts[dependencyIndex] = true;
                selectedProducts[requirementIndex] = dependencyIndex;
                if (Assign(requirementIndex + 1))
                {
                    return true;
                }
                selectedProducts[requirementIndex] = null;
                assignedProducts[dependencyIndex] = false;
            }
            if (!requirements[requirementIndex].Required && Assign(requirementIndex + 1))
            {
                return true;
            }
            return false;
        }
    }

    private static IReadOnlyList<CaptureProcessingOutputDescriptor> GetOutputs(ICaptureProcessingGraphStep step)
        => step is IMultiOutputCaptureProcessingGraphStep multi
            ? multi.Outputs
            : [new(
                step.OutputRole,
                step.OutputVariant,
                step.RecipeName,
                step.OutputSchemaVersion,
                step.SharedOutputRecipe,
                step.SharedOutputAlgorithms,
                step.OutputMediaType)];

    // Gain stays a window boundary everywhere except the mixed-gain recipe, whose frozen plan normalizes it.
    internal static ImmutableArray<string> CreateWindowCompatibilityLabels(string? recipeName)
        => string.Equals(
            recipeName,
            HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.MixedGainNormalizedMean,
            StringComparison.Ordinal)
            ? [
                "layout", "role", "variant", "source-recipe", "rig", "orientation", "calibration", "mask",
                "sensor", "setpoint", "processing-profile", "location", GainNormalizationCompatibility.WindowLabel
            ]
            : [
                "layout", "role", "variant", "source-recipe", "rig", "orientation", "calibration", "mask",
                "sensor", "setpoint", "processing-profile", "location"
            ];

    internal static bool RequiresLinear16(string recipeName)
        => recipeName is HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.RollingMean or
            HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.ReferenceCalibration or
            HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.CloudAssessment or
            HVO.SkyMonitor.Processing.BuiltInProcessingRecipes.MixedGainNormalizedMean;

    private static bool ProcessingStoredCodeIsSupported(FrameLayoutDescriptor layout)
        => layout.StoredCodeTransform switch
        {
            FrameStoredCodeTransform.IdentityV1 or FrameStoredCodeTransform.RightAlignedV1 => true,
            FrameStoredCodeTransform.LeftShiftedV1 or FrameStoredCodeTransform.FullRangeScaledV1 =>
                layout.LevelCodeSpace == FrameLevelCodeSpace.StoredContainer,
            _ => false
        };

    private static bool IsRawDependency(string dependency)
        => string.Equals(dependency, "$raw", StringComparison.OrdinalIgnoreCase);

    private static ProcessingGraphExecutionPlan CompileSharedPlan(
        IReadOnlyList<CaptureProcessingStepConfig> configuredSteps,
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById,
        Dictionary<string, CaptureProcessingCatalogNode> catalogById,
        string definitionName,
        string definitionRevision,
        bool recordSupplementaryAstrometry = true)
    {
        var rawSource = new ProcessingGraphSourceDefinition(
            "$raw",
            [new(FrameArtifactRole.Raw, "source", ProcessingProductKind.PixelData)]);
        var definitions = configured
            .Select(item => CreateSharedNodeDefinition(item, nodesById, catalogById[item.Step.Name].Dependencies, recordSupplementaryAstrometry))
            .ToList();
        definitions.AddRange(configuredSteps
            .Where(static step => step.Enabled == false)
            .Select(step => new ProcessingGraphNodeDefinition(
                string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim(),
                step.Type,
                ProcessingGraphNodeVersions.Disabled,
                ProcessingOperationKind.Transform,
                false,
                step.Required
                    ? ProcessingGraphNodeFailurePolicy.Required
                    : ProcessingGraphNodeFailurePolicy.Optional,
                step.Order ?? 0,
                step.Options is { ValueKind: JsonValueKind.Object } options
                    ? options
                    : CaptureContractJson.SerializeToElement(new { }),
                (step.DependsOn ?? []).Select(dependency => new ProcessingGraphDependencyDefinition(
                    IsRawDependency(dependency) ? "$raw" : dependency,
                    ProcessingGraphDependencyKind.Ordering)).ToImmutableArray(),
                [],
                [],
                null,
                [],
                [ProcessingGraphHosts.CameraAgent])));
        var definition = new ProcessingGraphDefinition(
            ProcessingGraphSchemaVersions.Current,
            definitionName,
            definitionRevision,
            [rawSource],
            definitions.ToImmutableArray());
        var result = ProcessingGraphCompiler.Compile(
            definition,
            new(ProcessingGraphHosts.CameraAgent, []));
        if (!result.IsValid)
        {
            var diagnostic = result.Diagnostics[0];
            throw new InvalidOperationException(
                $"Shared processing graph validation failed ({diagnostic.Code} at {diagnostic.Path}): {diagnostic.Message}");
        }
        return result.Plan!;
    }

    private static ProcessingGraphNodeDefinition CreateSharedNodeDefinition(
        (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step) item,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById,
        IReadOnlyList<CaptureProcessingCatalogDependency> declaredDependencies,
        bool recordSupplementaryAstrometry)
    {
        var graphStep = item.Step as ICaptureProcessingGraphStep;
        var dependencyKind = item.Step switch
        {
            ICaptureProcessingOutcomeConsumer => ProcessingGraphDependencyKind.Outcome,
            ICaptureProcessingArtifactConsumer => ProcessingGraphDependencyKind.Artifact,
            ICaptureProcessingGraphStep { AcceptedInputRoles.Count: > 0 } => ProcessingGraphDependencyKind.Artifact,
            _ => ProcessingGraphDependencyKind.Ordering
        };
        var dependencies = declaredDependencies.Select(dependency => new ProcessingGraphDependencyDefinition(
            dependency.ProducerId,
            dependencyKind,
            dependency.Required || !recordSupplementaryAstrometry &&
                IsSupplementaryAstrometryDependency(item.Step, dependency.ProducerId, nodesById))).ToImmutableArray();
        var inputs = CreateSharedInputs(item.Step, dependencies, nodesById);
        var operationKind = ResolveSharedOperationKind(graphStep, item.Step);
        var outputs = graphStep is null
            ? ImmutableArray<ProcessingGraphProductContract>.Empty
            : GetOutputs(graphStep).Select(output => new ProcessingGraphProductContract(
                output.Role,
                output.Variant,
                output.ProductKind ?? (output.Role == FrameArtifactRole.Metadata
                    ? ProcessingProductKind.Metadata
                    : ProcessingProductKind.PixelData),
                ResolveRecipeDefinition(output, item.Config.Type, operationKind),
                output.SchemaVersion,
                output.SharedAlgorithms?.ToImmutableArray() ?? [],
                output.MediaType)).ToImmutableArray();
        var window = item.Step is IWindowCaptureProcessingGraphStep windowStep
            ? new ProcessingGraphWindowRequirement(
                windowStep.WindowKind,
                windowStep.MinimumInputCount,
                windowStep.MaximumInputCount,
                windowStep.RequiredPositions.ToImmutableArray(),
                CreateWindowCompatibilityLabels(graphStep?.RecipeName),
                windowStep.Timeout.Ticks,
                windowStep.MissingInputOutcome)
            : null;
        // Publication, storage and telemetry options stay in the CameraAgent plan identity.
        var effectiveSharedOptions = graphStep is null
            ? CaptureContractJson.SerializeToElement(new { })
            : item.Config.Options ?? CaptureContractJson.SerializeToElement(new { });
        if (item.Step is PresentationMaterializerCaptureProcessingStep)
        {
            effectiveSharedOptions = NormalizeStringSetProperty(
                effectiveSharedOptions,
                "enabledLayerKinds",
                PresentationLayerKinds.CanonicalizeSelectionIdentity);
        }
        return new ProcessingGraphNodeDefinition(
            item.Step.Name,
            item.Config.Type,
            ResolveSharedStepVersion(graphStep, item.Config.Type, item.Step),
            operationKind,
            true,
            item.Config.Required
                ? ProcessingGraphNodeFailurePolicy.Required
                : ProcessingGraphNodeFailurePolicy.Optional,
            item.Step.Order,
            effectiveSharedOptions,
            dependencies,
            inputs,
            outputs,
            window,
            [],
            [ProcessingGraphHosts.CameraAgent]);
    }

    private static ImmutableArray<ProcessingGraphInputContract> CreateSharedInputs(
        ICaptureProcessingStep step,
        ImmutableArray<ProcessingGraphDependencyDefinition> dependencies,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById)
    {
        if (step is IRequiredCaptureProcessingDependencies required)
        {
            var centeredRaw = step is ICenteredRawPrimaryCaptureProcessingStep;
            var producedPorts = required.DependencyRequirements.Select((requirement, index) =>
            {
                var port = centeredRaw ? index + 1 : index;
                return new ProcessingGraphInputContract(
                    requirement.Roles.ToImmutableArray(),
                    [],
                    requirement.Variant is null ? [] : [requirement.Variant],
                    requirement.RecipeNames?.Select(ResolveSharedInputRecipeName).ToImmutableArray() ?? [],
                    requirement.SchemaVersions?.ToImmutableArray() ?? [],
                    requirement.Required,
                    port == 0 ? "input" : $"input-{port}",
                    port == 0
                        ? ProcessingGraphInputBindingKind.PrimaryArtifact
                        : ProcessingGraphInputBindingKind.AuxiliaryArtifact);
            });
            return centeredRaw
                ? [new([FrameArtifactRole.Raw], [ProcessingProductKind.PixelData], ["source"], [], [], true,
                    "input", ProcessingGraphInputBindingKind.PrimaryArtifact), .. producedPorts]
                : producedPorts.ToImmutableArray();
        }
        if (step is ICompoundCaptureProcessingGraphStep compound)
        {
            return compound.RequiredDependencyRoleGroups.Select((group, index) =>
            {
                var recipes = group.Count == 1 && compound.RequiredDependencyRecipes.TryGetValue(group.Single(), out var names)
                    ? names.Select(ResolveSharedInputRecipeName).ToImmutableArray()
                    : [];
                return new ProcessingGraphInputContract(
                    group.ToImmutableArray(), [], [], recipes, [], true,
                    index == 0 ? "input" : $"input-{index}",
                    index == 0
                        ? ProcessingGraphInputBindingKind.PrimaryArtifact
                        : ProcessingGraphInputBindingKind.AuxiliaryArtifact);
            }).ToImmutableArray();
        }
        if (step is ICaptureProcessingArtifactConsumer consumer)
        {
            return dependencies.SelectMany(dependency => GetDependencyOutputs(dependency.ProducerId, nodesById)
                    .Where(output => consumer.AcceptedDependencyRoles.Contains(output.Role))
                    .Select(output => (Output: output, dependency.Required)))
                .Select((binding, index) => new ProcessingGraphInputContract(
                    [binding.Output.Role],
                    [binding.Output.ProductKind],
                    [binding.Output.Variant],
                    binding.Output.Recipe is null ? [] : [binding.Output.Recipe.Name],
                    binding.Output.SchemaVersion is null ? [] : [binding.Output.SchemaVersion],
                    binding.Required,
                    $"artifact-{index}",
                    ProcessingGraphInputBindingKind.AuxiliaryArtifact))
                .ToImmutableArray();
        }
        return step is ICaptureProcessingGraphStep graphStep && graphStep.AcceptedInputRoles.Count > 0
            ? [new(
                graphStep.AcceptedInputRoles.ToImmutableArray(),
                [],
                [],
                [],
                [],
                true)]
            : [];
    }

    private static IEnumerable<ProcessingGraphProductContract> GetDependencyOutputs(
        string dependency,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById)
    {
        if (IsRawDependency(dependency))
        {
            return [new(FrameArtifactRole.Raw, "source", ProcessingProductKind.PixelData)];
        }
        return nodesById.TryGetValue(dependency, out var producer) && producer.Step is ICaptureProcessingGraphStep producerStep
            ? GetOutputs(producerStep).Select(output => new ProcessingGraphProductContract(
                output.Role,
                output.Variant,
                output.ProductKind ?? (output.Role == FrameArtifactRole.Metadata ? ProcessingProductKind.Metadata : ProcessingProductKind.PixelData),
                ResolveRecipeDefinition(output, producer.Config.Type, ResolveSharedOperationKind(producerStep, producer.Step)),
                output.SchemaVersion,
                output.SharedAlgorithms?.ToImmutableArray() ?? []))
            : [];
    }

    private static bool IsSupplementaryAstrometryDependency(
        ICaptureProcessingStep step,
        string dependency,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById)
        => step is (SiloCaptureProcessingStep or TelemetryCaptureProcessingStep) &&
           nodesById.TryGetValue(dependency, out var producer) &&
           producer is { Config.Required: false, Step: MeasuredAstrometryCaptureProcessingStep };

    private static ProcessingRecipeDefinition ResolveRecipeDefinition(
        CaptureProcessingOutputDescriptor output,
        string stepAlias,
        ProcessingOperationKind operationKind)
    {
        if (output.SharedRecipe is not null)
        {
            return output.SharedRecipe;
        }
        if (BuiltInProcessingRecipes.TryGetDefinition(output.RecipeName, out var definition) && definition is not null)
        {
            return definition;
        }
        return new(output.RecipeName, "1.0.0", $"cameraagent-v2:{stepAlias}", operationKind);
    }

    private static string ResolveSharedInputRecipeName(string recipeName) => recipeName switch
    {
        SceneStylePresentationCaptureProcessingStep.Recipe or
        CloudPresentationLayerCaptureProcessingStep.Recipe or
        FrameFactsPresentationCaptureProcessingStep.Recipe => PresentationProcessingProducts.LayerRecipeName,
        _ => recipeName
    };

    private static string ResolveSharedStepVersion(
        ICaptureProcessingGraphStep? graphStep,
        string stepAlias,
        ICaptureProcessingStep step)
    {
        if (graphStep?.SharedStepVersion is { } sharedVersion)
        {
            return sharedVersion;
        }
        if (graphStep is not null && BuiltInProcessingRecipes.TryGetDefinition(graphStep.RecipeName, out var definition) &&
            definition is not null)
        {
            return definition.ImplementationVersion;
        }
        return step is IWindowCaptureProcessingGraphStep
            ? $"cameraagent-window-v2:{stepAlias}"
            : $"cameraagent-step-v2:{stepAlias}";
    }

    private static ProcessingOperationKind ResolveSharedOperationKind(
        ICaptureProcessingGraphStep? graphStep,
        ICaptureProcessingStep step)
    {
        if (graphStep?.SharedOperationKind is { } sharedOperationKind)
        {
            return sharedOperationKind;
        }
        if (step is IWindowCaptureProcessingGraphStep)
        {
            return ProcessingOperationKind.Window;
        }
        if (graphStep is not null && BuiltInProcessingRecipes.TryGetDefinition(graphStep.RecipeName, out var definition) &&
            definition is not null)
        {
            return definition.OperationKind;
        }
        return step is ICaptureProcessingOutcomeConsumer
            ? ProcessingOperationKind.Gate
            : ProcessingOperationKind.Transform;
    }

    private static JsonElement NormalizeStringSetProperty(
        JsonElement options,
        string propertyName,
        Func<string, string> normalize)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in options.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteStartArray();
                    foreach (var value in property.Value.EnumerateArray()
                        .Select(static item => item.GetString()!)
                        .Select(normalize)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal))
                    {
                        writer.WriteStringValue(value);
                    }
                    writer.WriteEndArray();
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static List<CaptureProcessingGraphNode> BuildRuntimeGraph(
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById,
        ProcessingGraphExecutionPlan sharedPlan)
    {
        var ordered = new List<CaptureProcessingGraphNode>(configured.Count);
        foreach (var planNode in sharedPlan.Nodes)
        {
            var item = nodesById[planNode.Definition.Id];
            var graphStep = item.Step as ICaptureProcessingGraphStep;
            var dependencies = item.Config.DependsOn?.Where(static dependency => !IsRawDependency(dependency)).ToArray() ?? [];
            IReadOnlySet<string>? optionalDependencies = null;
            if (planNode.Definition.Dependencies.Any(static dependency => !dependency.Required))
            {
                optionalDependencies = planNode.Definition.Dependencies
                    .Where(static dependency => !dependency.Required)
                    .Select(static dependency => dependency.ProducerId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            ordered.Add(new CaptureProcessingGraphNode(
                item.Step.Name,
                item.Step,
                dependencies,
                item.Config.Required,
                graphStep?.RecipeName,
                graphStep?.OutputRole,
                graphStep?.OutputVariant,
                ComputeNodePlanSha256(
                    item.Config,
                    item.Step,
                    graphStep,
                    item.Config.DependsOn?.ToArray() ?? dependencies),
                item.Config.Type,
                item.Step.Order,
                item.Config.Options,
                item.Config.DependsOn?.ToArray(),
                item.Config.Publication,
                optionalDependencies,
                planNode.IdentitySha256));
        }
        if (ordered.SingleOrDefault(node => node.Step is ExposureMeasurementCaptureProcessingStep) is { } measurement)
        {
            // Keep the shared graph's order for all other nodes. Its ready-batch ordering would otherwise
            // put unrelated raw consumers (including Storage and scene construction) ahead of step 4,
            // merely because step 4 waits for its own step-three settlement.
            var prerequisites = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { measurement.Id };
            for (var index = ordered.Count - 1; index >= 0; index--)
            {
                if (prerequisites.Contains(ordered[index].Id))
                    prerequisites.UnionWith(ordered[index].Dependencies);
            }
            return ordered.Where(node => prerequisites.Contains(node.Id))
                .Concat(ordered.Where(node => !prerequisites.Contains(node.Id))).ToList();
        }
        return ordered;
    }

    private static List<CaptureProcessingGraphNode> BuildLegacyRuntimeGraph(
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> configured,
        Dictionary<string, (CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> nodesById)
    {
        var remainingDependencies = configured.ToDictionary(
            static item => item.Step.Name,
            item => new HashSet<string>(item.Config.DependsOn ?? [], StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        var ordered = new List<CaptureProcessingGraphNode>(configured.Count);
        while (ordered.Count < configured.Count)
        {
            var ready = configured
                .Where(item => remainingDependencies.TryGetValue(item.Step.Name, out var dependencies) && dependencies.Count == 0)
                .OrderBy(static item => item.Step.Order)
                .ThenBy(static item => item.Step.Name, StringComparer.Ordinal)
                .ToArray();
            if (ready.Length == 0)
            {
                var cycle = string.Join(", ", remainingDependencies.Keys.Order(StringComparer.Ordinal));
                throw new InvalidOperationException($"Capture processing graph contains a dependency cycle involving: {cycle}.");
            }
            foreach (var item in ready)
            {
                var graphStep = item.Step as ICaptureProcessingGraphStep;
                var dependencies = item.Config.DependsOn?.ToArray() ?? [];
                IReadOnlySet<string>? optionalDependencies = null;
                if (item.Step is IRequiredCaptureProcessingDependencies required && graphStep is not null)
                {
                    var producerSteps = dependencies.Select(dependency =>
                        (ICaptureProcessingGraphStep)nodesById[dependency].Step).ToArray();
                    if (!TryAssignRequiredDependencies(producerSteps, required.DependencyRequirements, out var optionalIndexes))
                    {
                        throw new InvalidOperationException(
                            $"Capture processing step '{item.Step.Name}' dependency assignment changed during ordering.");
                    }
                    optionalDependencies = optionalIndexes.Select(index => dependencies[index])
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                ordered.Add(new CaptureProcessingGraphNode(
                    item.Step.Name,
                    item.Step,
                    dependencies,
                    item.Config.Required,
                    graphStep?.RecipeName,
                    graphStep?.OutputRole,
                    graphStep?.OutputVariant,
                    ComputeNodePlanSha256(item.Config, item.Step, graphStep, dependencies),
                    item.Config.Type,
                    item.Step.Order,
                    item.Config.Options,
                    item.Config.DependsOn?.ToArray(),
                    item.Config.Publication,
                    optionalDependencies));
                remainingDependencies.Remove(item.Step.Name);
                foreach (var unresolved in remainingDependencies.Values)
                {
                    unresolved.Remove(item.Step.Name);
                }
            }
        }
        return ordered;
    }

    private static string ComputeNodePlanSha256(
        CaptureProcessingStepConfig config,
        ICaptureProcessingStep step,
        ICaptureProcessingGraphStep? graphStep,
        IReadOnlyList<string> dependencies)
    {
        var implementationVersion = step.ImplementationVersion;
        var sharedStepVersion = ResolveSharedStepVersion(graphStep, config.Type, step);
        if (string.IsNullOrWhiteSpace(implementationVersion) || string.IsNullOrWhiteSpace(sharedStepVersion))
        {
            throw new InvalidOperationException($"Capture processing step '{step.Name}' must declare a non-empty implementation version.");
        }
        var outputs = graphStep is null ? [] : GetOutputs(graphStep).Select(static output => new
        {
            output.Role,
            output.Variant,
            output.RecipeName,
            output.SchemaVersion
        }).ToArray();
        var dependencyRequirements = step is IRequiredCaptureProcessingDependencies required
            ? required.DependencyRequirements.Select(static requirement => new
            {
                Roles = requirement.Roles.Order().ToArray(),
                RecipeNames = requirement.RecipeNames?.Order(StringComparer.Ordinal).ToArray(),
                SchemaVersions = requirement.SchemaVersions?.Order(StringComparer.Ordinal).ToArray(),
                requirement.Variant,
                requirement.Required
            }).ToArray()
            : null;
        var plan = config.Publication is null
            ? JsonSerializer.SerializeToElement(new
            {
                config.Type,
                implementationVersion,
                sharedStepVersion,
                id = step.Name,
                order = step.Order,
                dependencies,
                config.Required,
                config.Options,
                recipe = graphStep?.RecipeName,
                recipeIdentitySchema = graphStep is null ? null : ProcessingIdentity.BoundInputSchemaVersion,
                outputRole = graphStep?.OutputRole,
                outputVariant = graphStep?.OutputVariant,
                outputSchemaVersion = graphStep?.OutputSchemaVersion,
                outputs,
                dependencyRequirements
            })
            : CaptureContractJson.SerializeToElement(new
            {
                config.Type,
                implementationVersion,
                sharedStepVersion,
                id = step.Name,
                order = step.Order,
                dependencies,
                config.Required,
                config.Options,
                recipe = graphStep?.RecipeName,
                recipeIdentitySchema = graphStep is null ? null : ProcessingIdentity.BoundInputSchemaVersion,
                outputRole = graphStep?.OutputRole,
                outputVariant = graphStep?.OutputVariant,
                outputSchemaVersion = graphStep?.OutputSchemaVersion,
                outputs,
                dependencyRequirements,
                config.Publication
            });
        return CaptureContractJson.ComputeCanonicalJsonSha256(plan);
    }

    private ICaptureProcessingStep CreateStep(
        CaptureProcessingStepConfig config,
        HashSet<string> identifiers,
        bool aliasesOnly,
        CaptureProcessingGraphCompilation compilation,
        out CaptureProcessingStepConfig effectiveConfig)
    {
        var registration = ResolveRegistration(config.Type, aliasesOnly);

        var id = string.IsNullOrWhiteSpace(config.Id) ? registration.Alias : config.Id.Trim();
        if (!identifiers.Add(id))
        {
            throw new InvalidOperationException($"Duplicate capture processing step identifier '{id}'.");
        }
        var order = config.Order ?? registration.DefaultOrder;
        var metadata = new CaptureProcessingStepMetadata(
            id,
            registration.ImplementationType.FullName ?? registration.ImplementationType.Name,
            order);
        var allowRetainedLegacyDeepSkyFont = compilation is CaptureProcessingGraphCompilation.ActiveProfile or CaptureProcessingGraphCompilation.RetainedCapture;
        if (registration.Alias == SceneStylePresentation.StepAlias)
        {
            var decoded = ProcessingNodeOptionsCodec.Decode(
                SceneStylePresentation.Descriptor,
                config.Options ?? JsonSerializer.SerializeToElement(new { }),
                ProcessingNodeOptionsCodec.DefaultPath,
                allowQuotedNumbers: false,
                allowRetainedLegacyDeepSkyFont: allowRetainedLegacyDeepSkyFont);
            if (!decoded.IsValid) throw new ValidationException(string.Join(' ', decoded.Diagnostics.Select(item => item.Message)));
        }
        var options = CreateOptionsInstance(config.Options, registration.OptionsType, allowRetainedLegacyDeepSkyFont);
        var effectiveOptions = SerializeEffectiveOptions(options, aliasesOnly);
        effectiveConfig = aliasesOnly
            ? config with
            {
                Type = registration.Alias,
                Id = id,
                Order = order,
                Options = effectiveOptions,
                Enabled = config.Enabled != false
            }
            : config;
        return (ICaptureProcessingStep)ActivatorUtilities.CreateInstance(
            _serviceProvider,
            registration.ImplementationType,
            metadata,
            options);
    }

    private static JsonElement SerializeEffectiveOptions(object options, bool omitLegacyEnabled)
    {
        var serialized = CaptureContractJson.SerializeToElement(options);
        var sceneLayer = options as SceneStylePresentationStepOptions;
        // New optional query/layer controls must not invalidate retained graphs that never enabled them.
        var omitDeepSky = options switch
        {
            ProjectedSceneCaptureProcessingStepOptions query => !query.DeepSkyEnabled,
            SceneStylePresentationStepOptions layer => !layer.IncludeDeepSkyLayer && !layer.ApplyInlineDeepSkyStyle,
            _ => false
        };
        if ((!omitLegacyEnabled && !omitDeepSky && sceneLayer is null) || serialized.ValueKind is not JsonValueKind.Object)
        {
            return serialized;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in serialized.EnumerateObject())
            {
                if (omitLegacyEnabled && string.Equals(property.Name, "enabled", StringComparison.OrdinalIgnoreCase) ||
                    omitDeepSky && (property.Name.StartsWith("deepSky", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property.Name, "includeDeepSkyLayer", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property.Name, "applyInlineDeepSkyStyle", StringComparison.OrdinalIgnoreCase)) ||
                    !omitDeepSky && sceneLayer is not null && IsDefaultExtendedDeepSkyProperty(sceneLayer, property.Name))
                    continue;
                property.WriteTo(writer);
            }
            if (sceneLayer is not null)
            {
                // The current scene style never uses these fields. Keep their frozen nulls
                // so a saved graph using the current kind keeps its effective plan identity.
                writer.WriteNull("markerValue");
                writer.WriteNull("labelValue");
                writer.WriteNull("imageCircleValue");
                writer.WriteNull("cardinalValue");
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();

        static bool IsDefaultExtendedDeepSkyProperty(SceneStylePresentationStepOptions layer, string name) =>
            string.Equals(name, "deepSkyMaximumLabels", StringComparison.OrdinalIgnoreCase) && layer.DeepSkyMaximumLabels == 24 ||
            string.Equals(name, "deepSkyMaximumLabelCharacters", StringComparison.OrdinalIgnoreCase) && layer.DeepSkyMaximumLabelCharacters == 24 ||
            string.Equals(name, "deepSkyLabelCatalogObjects", StringComparison.OrdinalIgnoreCase) && layer.DeepSkyLabelCatalogObjects ||
            string.Equals(name, "deepSkyMinimumGlyphRadius", StringComparison.OrdinalIgnoreCase) && layer.DeepSkyMinimumGlyphRadius == 7;
    }

    private static JsonElement? RedactOptions(JsonElement? options)
    {
        if (options is null)
        {
            return null;
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteElement(options.Value, writer);
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();

        static void WriteElement(JsonElement element, Utf8JsonWriter writer)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSensitiveName(property.Name))
                    {
                        writer.WriteStringValue("[redacted]");
                    }
                    else
                    {
                        WriteElement(property.Value, writer);
                    }
                }
                writer.WriteEndObject();
                return;
            }
            if (element.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteElement(item, writer);
                }
                writer.WriteEndArray();
                return;
            }
            element.WriteTo(writer);
        }

        static bool IsSensitiveName(string name)
            => name.Contains("path", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("root", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("endpoint", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("url", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("uri", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("key", StringComparison.OrdinalIgnoreCase);
    }

    private void RegisterStep(CaptureProcessingStepRegistration registration)
    {
        _registrationsByAlias[registration.Alias] = registration;
        var fullName = registration.ImplementationType.FullName;
        if (!string.IsNullOrEmpty(fullName))
        {
            _registrationsByAlias.TryAdd(fullName, registration);
        }

        var assemblyQualifiedName = registration.ImplementationType.AssemblyQualifiedName;
        if (!string.IsNullOrEmpty(assemblyQualifiedName))
        {
            _registrationsByAlias.TryAdd(assemblyQualifiedName, registration);
        }

        _registrationsByType[registration.ImplementationType] = registration;
    }

    private CaptureProcessingStepRegistration ResolveRegistration(string typeName, bool aliasesOnly)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            throw new InvalidOperationException("Capture processing step type is required.");
        }

        ThrowIfObsoleteStorageType(typeName);

        var registrations = aliasesOnly ? _registrationsByCanonicalAlias : _registrationsByAlias;
        if (registrations.TryGetValue(typeName, out var registration))
        {
            return registration;
        }

        if (aliasesOnly)
        {
            throw new InvalidOperationException(
                $"Capture pipeline v2 step type '{typeName}' is not a registered stable alias.");
        }

        var implementationType = TypeResolution.ResolveRequired(typeName, typeof(ICaptureProcessingStep));
        if (_registrationsByType.TryGetValue(implementationType, out registration))
        {
            _registrationsByAlias[typeName] = registration;
            return registration;
        }

        var optionsType = ProcessingStepReflection.GetOptionsType(implementationType);
        registration = new CaptureProcessingStepRegistration(
            implementationType.FullName ?? typeName,
            implementationType,
            optionsType,
            0);
        RegisterStep(registration);
        _registrationsByAlias[typeName] = registration;
        return registration;
    }

    private static void ThrowIfObsoleteStorageType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return;
        }
        var implementationName = typeName.Split(',', 2)[0].Trim();
        if (implementationName.Equals("NoOpFileStorageProcessingStep", StringComparison.OrdinalIgnoreCase) ||
            implementationName.Equals(
                "HVO.SkyMonitor.CameraAgent.Common.Capture.Processing.NoOpFileStorageProcessingStep",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Capture processing step type '{implementationName}' is obsolete. Configure the stable alias 'Storage'; class-name compatibility is not supported.");
        }
    }

    internal static object CreateOptionsInstance(JsonElement? element, Type optionsType, bool allowRetainedLegacyDeepSkyFont = false)
    {
        if (optionsType == typeof(EmptyProcessingStepOptions))
        {
            return EmptyProcessingStepOptions.Instance;
        }

        object? options;
        if (element is null || element.Value.ValueKind == JsonValueKind.Undefined || element.Value.ValueKind == JsonValueKind.Null)
        {
            options = Activator.CreateInstance(optionsType);
        }
        else
        {
            options = JsonSerializer.Deserialize(element.Value.GetRawText(), optionsType, SerializerOptions);
        }

        options ??= Activator.CreateInstance(optionsType)
            ?? throw new InvalidOperationException($"Unable to create options type '{optionsType.Name}'.");

        if (allowRetainedLegacyDeepSkyFont && options is SceneStylePresentationStepOptions sceneOptions)
        {
            sceneOptions.AllowRetainedLegacyDeepSkyFont = true;
        }
        Validator.ValidateObject(options, new ValidationContext(options), validateAllProperties: true);
        return options;
    }
}

public sealed class EmptyProcessingStepOptions
{
    public static EmptyProcessingStepOptions Instance { get; } = new();

    private EmptyProcessingStepOptions() { }
}
