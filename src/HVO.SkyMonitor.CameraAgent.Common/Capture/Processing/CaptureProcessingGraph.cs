using System.Collections.Immutable;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Processing;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal interface ICaptureProcessingGraphStep
{
    bool Enabled { get; }

    string RecipeName { get; }

    FrameArtifactRole OutputRole { get; }

    string OutputVariant { get; }

    IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; }

    string? OutputSchemaVersion => null;

    string? SharedStepVersion => null;

    string? OutputMediaType => null;

    ProcessingOperationKind? SharedOperationKind => null;

    ProcessingRecipeDefinition? SharedOutputRecipe => null;

    IReadOnlyList<ProcessingAlgorithmIdentity> SharedOutputAlgorithms => [];
}

internal sealed record CaptureProcessingOutputDescriptor(
    FrameArtifactRole Role,
    string Variant,
    string RecipeName,
    string? SchemaVersion = null,
    ProcessingRecipeDefinition? SharedRecipe = null,
    IReadOnlyList<ProcessingAlgorithmIdentity>? SharedAlgorithms = null,
    string? MediaType = null,
    ProcessingProductKind? ProductKind = null);

internal interface IMultiOutputCaptureProcessingGraphStep
{
    IReadOnlyList<CaptureProcessingOutputDescriptor> Outputs { get; }
}

/// <summary>
/// Marks a step whose replay execution consumes a durable output that submission pinned as an auxiliary input
/// (for example the committed projected-scene product), attached at the worker boundary before the step runs.
/// </summary>
internal interface IFrozenAuxiliaryInputCaptureProcessingStep : ICaptureProcessingStep;

/// <summary>Why a pinned auxiliary input could not be restored for a replay attempt.</summary>
internal enum FrozenAuxiliaryInputFailure
{
    /// <summary>The pinned payload or sidecar is no longer retained.</summary>
    Missing,

    /// <summary>The retained bytes no longer match their durable manifest, checksum, or schema.</summary>
    Altered
}

internal interface IWindowCaptureProcessingGraphStep
{
    int MaximumInputCount { get; }

    ProcessingGraphWindowKind WindowKind => ProcessingGraphWindowKind.Trailing;

    int MinimumInputCount => 1;

    IReadOnlyList<int> RequiredPositions => [];

    TimeSpan Timeout => TimeSpan.FromMinutes(5);

    ProcessingGraphMissingInputOutcome MissingInputOutcome => ProcessingGraphMissingInputOutcome.Skip;
}

internal interface ICompoundCaptureProcessingGraphStep
{
    IReadOnlyList<IReadOnlySet<FrameArtifactRole>> RequiredDependencyRoleGroups { get; }

    IReadOnlyDictionary<FrameArtifactRole, IReadOnlySet<string>> RequiredDependencyRecipes { get; }
}

internal sealed record CaptureProcessingDependencyRequirement(
    IReadOnlySet<FrameArtifactRole> Roles,
    IReadOnlySet<string>? RecipeNames = null,
    IReadOnlySet<string>? SchemaVersions = null,
    string? Variant = null,
    bool Required = true);

internal interface IRequiredCaptureProcessingDependencies
{
    IReadOnlyList<CaptureProcessingDependencyRequirement> DependencyRequirements { get; }
}

/// <summary>Declares a centered step with an explicit raw primary and typed produced inputs.</summary>
/// <remarks>DependencyRequirements lists produced ports only, in declared binding order.</remarks>
internal interface ICenteredRawPrimaryCaptureProcessingStep : IRequiredCaptureProcessingDependencies
{
}

internal interface ICaptureProcessingArtifactConsumer
{
    IReadOnlySet<FrameArtifactRole> AcceptedDependencyRoles { get; }
}

internal interface ICaptureProcessingOutcomeConsumer
{
}

public sealed record CaptureProcessingGraphNode(
    string Id,
    ICaptureProcessingStep Step,
    IReadOnlyList<string> Dependencies,
    bool Required,
    string? RecipeName,
    FrameArtifactRole? OutputRole,
    string? OutputVariant,
    string PlanSha256 = "",
    string? Alias = null,
    int? EffectiveOrder = null,
    JsonElement? EffectiveOptions = null,
    IReadOnlyList<string>? DeclaredDependencies = null,
    CaptureProcessingPublicationPolicy? Publication = null,
    IReadOnlySet<string>? OptionalDependencies = null,
    string SharedPlanNodeIdentitySha256 = "");

public sealed record CaptureProcessingPlanNode(
    string Id,
    string Alias,
    bool Enabled,
    bool Required,
    int? Order,
    JsonElement? Options,
    IReadOnlyList<string>? Dependencies,
    string? RecipeName,
    FrameArtifactRole? OutputRole,
    string? OutputVariant,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    CaptureProcessingPublicationPolicy? Publication = null);

public sealed record CaptureProcessingPlanPreview(
    string SchemaVersion,
    CapturePipelineDependencyPolicy DependencyPolicy,
    string DesiredSha256,
    string EffectiveSha256,
    IReadOnlyList<CaptureProcessingPlanNode> DesiredNodes,
    IReadOnlyList<CaptureProcessingPlanNode> EffectiveNodes)
{
    public IReadOnlyList<CaptureProcessingCatalogNode> NodeCatalog { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public ProcessingGraphNodeVersions? NodeVersions { get; init; }
}

public sealed record CaptureProcessingCatalogNode(
    string Id, string Alias, bool Enabled, IReadOnlyList<CaptureProcessingCatalogDependency> Dependencies);

public sealed record CaptureProcessingCatalogDependency(string ProducerId, bool Required);

public sealed record CaptureProcessingDisabledDependencyConflict(
    string DisabledNodeId, IReadOnlyList<string> BlockingDependents);

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "The exception must carry the policy and blocking graph edges.")]
public sealed class CaptureProcessingDisabledDependencyException : InvalidOperationException
{
    internal CaptureProcessingDisabledDependencyException(CapturePipelineDependencyPolicy dependencyPolicy,
        IReadOnlyList<CaptureProcessingDisabledDependencyConflict> conflicts)
        : base("Enabled processing nodes require disabled inputs.")
    {
        DependencyPolicy = dependencyPolicy;
        Conflicts = conflicts;
    }

    public CapturePipelineDependencyPolicy DependencyPolicy { get; }

    public IReadOnlyList<CaptureProcessingDisabledDependencyConflict> Conflicts { get; }
}

public sealed class CaptureProcessingGraph
{
    internal CaptureProcessingGraph(IReadOnlyList<CaptureProcessingGraphNode> nodes)
        : this(nodes, null)
    {
    }

    internal CaptureProcessingGraph(
        IReadOnlyList<CaptureProcessingGraphNode> nodes,
        ProcessingGraphExecutionPlan? sharedPlan,
        Lazy<ProcessingGraphExecutionPlan>? previousAstrometryPlan = null,
        IReadOnlyList<CaptureProcessingCatalogNode>? nodeCatalog = null)
    {
        Nodes = nodes;
        SharedPlan = sharedPlan;
        _previousAstrometryPlan = previousAstrometryPlan;
        NodeCatalog = nodeCatalog ?? [];
    }

    private readonly Lazy<ProcessingGraphExecutionPlan>? _previousAstrometryPlan;

    // Earlier revisions froze the fit edge as required. Recompile that exact identity only when comparing retained work.
    internal ProcessingGraphExecutionPlan? PreviousAstrometryPlan => _previousAstrometryPlan?.Value;

    public IReadOnlyList<CaptureProcessingGraphNode> Nodes { get; }

    public ProcessingGraphExecutionPlan? SharedPlan { get; }

    internal IReadOnlyList<CaptureProcessingCatalogNode> NodeCatalog { get; }

    internal CapturePipelineConfig? LoadedPipeline { get; init; }

    internal ImmutableArray<string> PresentationOmissions { get; init; } = [];

    public void DisposeSteps()
    {
        foreach (var disposable in Nodes.Select(static node => node.Step).OfType<IDisposable>())
        {
            disposable.Dispose();
        }
    }
}
