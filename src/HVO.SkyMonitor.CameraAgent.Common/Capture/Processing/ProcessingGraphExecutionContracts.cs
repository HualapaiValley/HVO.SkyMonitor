using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

public enum ProcessingGraphRevisionLifecycle
{
    Draft,
    Validated,
    Active,
    Retired
}

public enum ProcessingGraphRegistryMode
{
    ConfiguredBasic,
    Named
}

public enum ProcessingGraphExecutionClass
{
    Live,
    Replay
}

public enum ProcessingGraphExecutionStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
    Expired
}

public sealed record ProcessingGraphRevisionState(
    string RevisionId,
    string Name,
    string Revision,
    ProcessingGraphRevisionLifecycle Lifecycle,
    string DefinitionIdentitySha256,
    string SharedPlanIdentitySha256,
    string LocalPlanIdentitySha256,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ValidatedUtc,
    DateTimeOffset? ActivatedUtc,
    DateTimeOffset? RetiredUtc);

public sealed record ProcessingGraphRegistryState(
    ProcessingGraphRegistryMode Mode,
    string ActiveRevisionId,
    string ConfiguredBasicRevisionId,
    long StateVersion,
    IReadOnlyList<ProcessingGraphRevisionState> Revisions);

/// <summary>The lifecycle state and both definitions from one stored revision snapshot.</summary>
public sealed record ProcessingGraphRevisionDefinition(
    ProcessingGraphRevisionState State,
    CapturePipelineConfig Pipeline,
    JsonElement Definition);

public sealed record ProcessingGraphModuleCapabilities(
    bool SystemManaged,
    bool TypedDependencies,
    bool WindowedInput,
    bool MultipleOutputs)
{
    public static ProcessingGraphModuleCapabilities Describe(CaptureProcessingStepRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var type = registration.ImplementationType;
        return new(
            ExposureMeasurementProducts.IsSystemManagedStepAlias(registration.Alias),
            typeof(IRequiredCaptureProcessingDependencies).IsAssignableFrom(type) ||
                typeof(ICompoundCaptureProcessingGraphStep).IsAssignableFrom(type),
            typeof(IWindowCaptureProcessingGraphStep).IsAssignableFrom(type),
            typeof(IMultiOutputCaptureProcessingGraphStep).IsAssignableFrom(type));
    }
}

/// <summary>The editable pipeline and its producer pins from the same immutable revision.</summary>
public sealed record ProcessingGraphRevisionSource(
    ProcessingGraphRevisionState State,
    CapturePipelineConfig Pipeline,
    ProcessingGraphNodeVersions NodeVersions);

public sealed class ProcessingGraphNodeVersions
{
    public const string Disabled = "cameraagent-v2-disabled";
    private readonly Dictionary<string, (string Alias, string Version)> _nodes;
    private readonly Dictionary<string, string?>? _calibrationStrategyProducers;

    internal ProcessingGraphNodeVersions(JsonElement canonicalDefinition, CapturePipelineConfig? authoredPipeline = null)
    {
        _nodes = canonicalDefinition.GetProperty("nodes").EnumerateArray().ToDictionary(
            static node => node.GetProperty("id").GetString()!,
            static node => (node.GetProperty("stepAlias").GetString()!, node.GetProperty("stepVersion").GetString()!),
            StringComparer.OrdinalIgnoreCase);
        _calibrationStrategyProducers = authoredPipeline?.Steps
            .Where(static step => string.Equals(step.Type, CalibrationOptionDescriptors.Normalization.StepAlias, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                static step => string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim(),
                static step => ReadCalibrationStrategyProducer(step.Options),
                StringComparer.OrdinalIgnoreCase);
    }

    public string? Find(string nodeId, string alias)
    {
        ArgumentNullException.ThrowIfNull(nodeId);
        ArgumentNullException.ThrowIfNull(alias);
        return _nodes.TryGetValue(nodeId.Trim(), out var node) && string.Equals(node.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase)
            ? node.Version : null;
    }

    public string? Find(CaptureProcessingStepConfig step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return Find(string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id, step.Type);
    }

    public void EnsureRetainedProducers(ProcessingGraphNodeVersions candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        foreach (var (id, node) in candidate._nodes)
        {
            // A new id or alias is a replacement. A disabled node has no executable producer.
            if (node.Version == Disabled || Find(id, node.Alias) is not { } stored ||
                stored == Disabled || stored == node.Version)
                continue;

            // Compare the authored strategies. The compiler can fill in an omitted default.
            if (string.Equals(node.Alias, CalibrationOptionDescriptors.Normalization.StepAlias, StringComparison.OrdinalIgnoreCase) &&
                _calibrationStrategyProducers?.GetValueOrDefault(id) == stored &&
                candidate._calibrationStrategyProducers?.GetValueOrDefault(id) is { } selected && selected == node.Version)
                continue;

            throw new ProcessingGraphProducerChangeException(id, stored, node.Version);
        }
    }

    private static string? ReadCalibrationStrategyProducer(JsonElement? options)
    {
        if (options is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            return CalibrationOptionDescriptors.Normalization.StepVersion;
        if (options is not { ValueKind: JsonValueKind.Object } configured)
            return null;

        JsonElement strategy = default;
        foreach (var member in configured.EnumerateObject())
        {
            if (!member.Name.Equals("strategy", StringComparison.OrdinalIgnoreCase))
                continue;
            if (strategy.ValueKind != JsonValueKind.Undefined)
                return null;
            strategy = member.Value;
        }
        var value = strategy.ValueKind switch
        {
            JsonValueKind.Undefined => "None",
            JsonValueKind.String => strategy.GetString(),
            _ => null
        };
        return value switch
        {
            "None" => CalibrationOptionDescriptors.Normalization.StepVersion,
            "CalibrationLibrary" or "SyntheticReferences" => CalibrationOptionDescriptors.References.StepVersion,
            _ => null
        };
    }
}

/// <summary>An editor candidate changed the producer of an enabled node retained under the same ID and alias.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "The operator-facing message must come from the two producer pins checked by the compiler guard.")]
public sealed class ProcessingGraphProducerChangeException : ValidationException
{
    internal ProcessingGraphProducerChangeException(string id, string stored, string compiled)
        : base($"Node '{id}' is pinned to producer '{stored}' and the draft compiles to '{compiled}'. " +
            "Apply an explicit upgrade or conversion if supported, replace or disable the node, or start from configured-basic.")
    {
    }
}

public sealed record ProcessingGraphExecutionState(
    Guid ExecutionId,
    ProcessingGraphExecutionClass ExecutionClass,
    ProcessingGraphExecutionStatus Status,
    Guid CaptureId,
    Guid PrimaryArtifactId,
    string GraphRevisionId,
    string GraphDefinitionIdentitySha256,
    string SharedPlanIdentitySha256,
    string LocalPlanIdentitySha256,
    string TriggerKind,
    string? TriggerReference,
    int Priority,
    DateTimeOffset AcceptedUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset DeadlineUtc,
    DateTimeOffset MaximumAgeUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    string? FailureReason,
    bool CancellationRequested,
    int AttemptCount);

/// <summary>
/// One output the execution associated, with whether this execution published it.
/// <para>
/// <c>Published</c> is the association's durable <c>published_flag</c> joined with the execution's
/// own <c>allow_automatic_publication</c>. The flag alone is identity-level: a replay of the live
/// revision reproduces identical output identities and its association rows inherit the live
/// publication, so the flag alone would report a replay as having published. A replay execution is
/// inserted with automatic publication disabled and therefore records <c>false</c> for every output
/// here (#973). The evidence that a replay published nothing is this value, not the delivery
/// outbox's backlog.
/// </para>
/// </summary>
public sealed record ProcessingGraphExecutionOutputState(
    int Ordinal,
    string OutputIdentitySha256,
    Guid ArtifactId,
    FrameArtifactRole Role,
    string Variant,
    string AvailabilityState,
    string? AvailabilityReason,
    bool Published)
{
    public string? PayloadSha256 { get; init; }
    public IReadOnlyList<Guid> SourceArtifactIds { get; init; } = [];
}

public enum ProcessingGraphExecutionInputKind
{
    RawCapture,
    ProcessingOutput,
    AuxiliaryRawCapture,
    AuxiliaryProcessingOutput
}

public sealed record ProcessingGraphExecutionInputState(
    int Ordinal,
    int WindowPosition,
    ProcessingGraphExecutionInputKind Kind,
    Guid CaptureId,
    Guid ArtifactId,
    string? DescriptorSha256,
    string? PayloadSha256,
    string? OutputIdentitySha256);

/// <summary>
/// One recorded attempt at one node, including the route the attempt actually took.
/// <para>
/// <c>ExecutionRoute</c> answers issue #799: which nodes dispatched to the local replay runner and
/// which ran in process. It is recorded by the attempt rather than derived from the host's configured
/// replay profile, because the profile says what the host was started with and the route says what
/// happened. An attempt that never reached the recipe execution adapter keeps
/// <see cref="ProcessingNodeExecutionRoute.Unknown"/>, which is how a complementary node is told apart
/// from a recipe-backed one that ran locally, and which is also what an interrupted attempt keeps.
/// </para>
/// </summary>
public sealed record ProcessingGraphNodeAttemptState(
    int AttemptNumber,
    string LeaseOwner,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc,
    string Status,
    ProcessingOutcomeStatus? Outcome,
    string? Reason,
    TimeSpan? Duration,
    ProcessingNodeExecutionRoute ExecutionRoute);

public sealed record ProcessingNormalizationInputDiagnostic(
    int WindowPosition, Guid CaptureId, Guid ArtifactId, double Gain, string Disposition, string? ExclusionReason);

public sealed record ProcessingGraphExecutionCalibrationInputState(
    Guid ArtifactId, string PayloadSha256, string Kind);

public sealed record ProcessingGraphExecutionNodeState(
    string NodeId,
    bool Required,
    string PlanSha256,
    string Status,
    string? Reason,
    int AttemptCount,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    IReadOnlyList<ProcessingGraphExecutionInputState> Inputs,
    IReadOnlyList<ProcessingGraphNodeAttemptState> Attempts,
    IReadOnlyList<ProcessingGraphExecutionOutputState> Outputs)
{
    public string? NormalizationPlanIdentitySha256 { get; init; }
    public IReadOnlyList<ProcessingNormalizationInputDiagnostic> NormalizationInputs { get; init; } = [];
    public MixedGainDiagnosticsV1? MixedGainDiagnostics { get; init; }
    public string? MixedGainDiagnosticsUnavailableReason { get; init; }

    /// <summary>Safe master identities retained in the execution's frozen normalization plan.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ProcessingGraphExecutionCalibrationInputState> CalibrationInputs { get; init; } = [];

    /// <summary>Whether the bounded manifest read retained every recorded artifact input binding.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ArtifactBindingsRetained { get; init; } = true;

    /// <summary>Actual output cardinality recorded atomically at node completion, independent of retention.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? CommittedOutputCount { get; init; }

    /// <summary>Whether original frozen derived-input history lacks a cardinality/lineage proof.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool InputEvidenceIncomplete { get; init; }

    /// <summary>Dependencies frozen with this execution, not today's active graph revision.</summary>
    public IReadOnlyList<ProcessingGraphDependencyDefinition> Dependencies { get; init; } = [];
    public IReadOnlyList<ProcessingGraphProductContract> OutputContracts { get; init; } = [];
}

/// <summary>One terminal execution key and the immutable ordering value the evidence exporter sweeps by.</summary>
internal sealed record ProcessingGraphTerminalExecution(
    Guid ExecutionId,
    long AcceptedUnixMs);

public sealed record ProcessingGraphExecutionDetail(
    ProcessingGraphExecutionState Execution,
    IReadOnlyList<ProcessingGraphExecutionNodeState> Nodes)
{
    /// <summary>Expected node count from the bounded manifest snapshot's frozen plan, when read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? FrozenNodeCount { get; init; }
}

/// <summary>Why the run-manifest evidence of an execution could not be read beside its detail.</summary>
public enum ProcessingRunManifestEvidenceFailure
{
    /// <summary>The evidence was read.</summary>
    None,

    /// <summary>The retained evidence exceeds the manifest's row or byte bounds.</summary>
    ExceedsBounds,

    /// <summary>The retained evidence is corrupt.</summary>
    Corrupt,

    /// <summary>The evidence could not be read this time for another reason.</summary>
    Unavailable
}

/// <summary>
/// An execution's detail and, from the same snapshot, the detail as its run manifest carries it.
/// <see cref="RunManifest"/> is what <see cref="IProcessingGraphOperations.ReadRunManifestAsync"/> returns for that
/// snapshot, or null with the reason in <see cref="RunManifestFailure"/> when that evidence could not be read.
/// </summary>
public sealed record ProcessingGraphExecutionDetailWithRunManifest(
    ProcessingGraphExecutionDetail Detail,
    ProcessingGraphExecutionDetail? RunManifest,
    ProcessingRunManifestEvidenceFailure RunManifestFailure = ProcessingRunManifestEvidenceFailure.None);

public sealed record ProcessingReplaySubmission(
    Guid CaptureId,
    string GraphRevisionId,
    Guid? PrimaryArtifactId = null,
    string TriggerKind = "operator",
    string? TriggerReference = null,
    int Priority = 0,
    string? Reason = null);

public sealed record ProcessingReplaySubmissionResult(
    ProcessingGraphExecutionState Execution,
    bool Replayed);

internal sealed record ProcessingGraphRevisionSnapshot(
    ProcessingGraphRevisionState State,
    CapturePipelineConfig Pipeline,
    byte[] PipelineJson,
    byte[] DefinitionJson,
    byte[] FrozenPlanJson,
    ImmutableArray<ProcessingExecutionNodeSeed> Nodes)
{
    // Transferred into a new centered run snapshot; revision source and replay product identities are unchanged.
    internal ProjectedSceneCaptureProcessingStepOptions? CenteredPredictionOptions { get; init; }

    internal ImmutableArray<string> PresentationOmissions { get; init; } = [];

    internal ProcessingGraphNodeVersions ReadNodeVersions()
    {
        using var definition = JsonDocument.Parse(DefinitionJson);
        return new(definition.RootElement, Pipeline);
    }

    internal bool HasHistoricalAstrometryConsumerEdge()
    {
        var solver = Pipeline.Steps.FirstOrDefault(static step => step.Enabled != false && !step.Required &&
            string.Equals(step.Type, MeasuredAstrometryCaptureProcessingStep.Alias, StringComparison.OrdinalIgnoreCase));
        if (solver is null) return false;
        var solverId = NodeId(solver, MeasuredAstrometryCaptureProcessingStep.Alias);
        foreach (var step in Pipeline.Steps)
        {
            if (step.Enabled == false ||
                !(string.Equals(step.Type, "Storage", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(step.Type, "Telemetry", StringComparison.OrdinalIgnoreCase)) ||
                step.DependsOn?.Contains(solverId, StringComparer.OrdinalIgnoreCase) != true)
            {
                continue;
            }
            var consumerId = NodeId(step, string.Equals(step.Type, "Storage", StringComparison.OrdinalIgnoreCase)
                ? "Storage" : "Telemetry");
            var seed = Nodes.FirstOrDefault(node => node.NodeId == consumerId);
            if (seed is null) continue;
            using var dependencies = JsonDocument.Parse(seed.DependenciesJson);
            if (dependencies.RootElement.EnumerateArray().Any(dependency =>
                dependency.GetProperty("producerId").GetString() == solverId &&
                dependency.GetProperty("required").GetBoolean()))
            {
                return true;
            }
        }
        return false;

        static string NodeId(CaptureProcessingStepConfig step, string alias) => string.IsNullOrWhiteSpace(step.Id) ? alias : step.Id.Trim();
    }

    // Admission and replay execution share this test, so a revision accepted for queueing is never one the worker
    // then abandons as superseded. Nodes are keyed by id; each must keep both its plan and its shared identity.
    internal bool IsCompiledBy(CaptureProcessingGraph graph)
    {
        if (graph.Nodes.Count != Nodes.Length)
        {
            return false;
        }
        var stored = Nodes.ToDictionary(static node => node.NodeId, StringComparer.Ordinal);
        if (!graph.Nodes.All(node =>
                stored.TryGetValue(node.Id, out var saved) &&
                string.Equals(saved.PlanSha256, node.PlanSha256, StringComparison.Ordinal)))
        {
            return false;
        }
        if (graph.Nodes.All(node => stored[node.Id].SharedPlanNodeIdentitySha256 == node.SharedPlanNodeIdentitySha256))
        {
            return true;
        }
        return MatchesPreviousAstrometryPlan(graph);
    }

    internal bool MatchesPreviousAstrometryPlan(CaptureProcessingGraph graph)
        => graph.PreviousAstrometryPlan is { } previous &&
           State.SharedPlanIdentitySha256 == previous.PlanIdentitySha256 &&
           Nodes.Length == previous.Nodes.Length &&
           graph.Nodes.Count == Nodes.Length &&
           PreviousNodesMatch(graph, previous);

    private bool PreviousNodesMatch(CaptureProcessingGraph graph, ProcessingGraphExecutionPlan previous)
    {
        var stored = Nodes.ToDictionary(static node => node.NodeId, StringComparer.Ordinal);
        return graph.Nodes.All(node => stored.TryGetValue(node.Id, out var saved) && saved.PlanSha256 == node.PlanSha256) &&
               previous.Nodes.All(node => stored.TryGetValue(node.Definition.Id, out var saved) &&
                   saved.SharedPlanNodeIdentitySha256 == node.IdentitySha256);
    }
}

internal sealed record ProcessingExecutionNodeSeed(
    string NodeId,
    bool Required,
    string PlanSha256,
    string SharedPlanNodeIdentitySha256,
    string DependenciesJson,
    string InputsJson,
    string OutputsJson,
    string? WindowJson);

internal sealed record ProcessingLiveExecutionSeed(
    Guid ExecutionId,
    Guid CaptureId,
    Guid PrimaryArtifactId,
    ProcessingGraphRevisionSnapshot Revision,
    DateTimeOffset AcceptedUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset DeadlineUtc,
    DateTimeOffset MaximumAgeUtc,
    byte[] ConfigurationJson);

public sealed record ProcessingExecutionContext(
    Guid ExecutionId,
    ProcessingGraphExecutionClass ExecutionClass,
    string GraphRevisionId,
    string LocalPlanIdentitySha256,
    bool AllowAutomaticPublication,
    long WorkId,
    string? LeaseToken,
    string? LeaseOwner = null,
    DateTimeOffset? DeadlineUtc = null,
    int DurableAttempt = 0);

internal sealed record ProcessingReplayLease(
    long WorkId,
    ProcessingGraphExecutionState Execution,
    ProcessingGraphRevisionSnapshot Revision,
    CameraModuleConfig Configuration,
    CaptureLoopSubmission Submission,
    RawIngress.RawCaptureReceipt RawCapture,
    string LeaseToken,
    string LeaseOwner,
    DateTimeOffset LeaseExpiresUtc,
    int ClaimCount);

internal sealed record ProcessingReplaySource(
    long RawCaptureRowId,
    long PayloadBytes,
    string DescriptorSha256,
    string PayloadSha256,
    CameraModuleConfig Configuration,
    CaptureLoopSubmission Submission,
    RawIngress.RawCaptureReceipt RawCapture);

internal sealed record ProcessingFrozenRawInput(
    long RawCaptureRowId,
    int WindowPosition,
    ReconstructionDescriptor Descriptor,
    string DescriptorSha256,
    string PayloadSha256,
    string PayloadRelativePath);

public interface IProcessingGraphOperations
{
    /// <summary>Freezes the local policy for a new draft before preview or persistence.</summary>
    static CameraModuleConfig PrepareAuthoredDraft(CameraModuleConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.CenteredExposure is null ? configuration : configuration with
        {
            Pipeline = ExposureMeasurementGraphPlan.FreezeSyntheticReferenceCodeDomain(configuration.Pipeline)
        };
    }

    /// <summary>Expands the registered stages of a fresh effective configured profile for preview.</summary>
    /// <remarks>Saved and replayed graphs already carry their exact plan and do not enter this path.</remarks>
    CameraModuleConfig ExpandConfiguredProfile(CameraModuleConfig configuration) => configuration;

    ValueTask<ProcessingGraphRegistryState> GetRegistryAsync(CancellationToken cancellationToken);

    ValueTask<ProcessingGraphRevisionDefinition?> ReadRevisionDefinitionAsync(
        string revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();

    ValueTask<CaptureProcessingPlanPreview> PreviewRevisionAsync(
        CapturePipelineConfig pipeline, CancellationToken cancellationToken) => throw new NotSupportedException();

    ValueTask<CaptureProcessingPlanPreview?> ReadConfiguredPlanAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    ValueTask<ProcessingGraphRevisionState> CreateRevisionAsync(
        string name,
        string revision,
        CapturePipelineConfig pipeline,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);

    /// <summary>Checks retained producers against the exact compilation being saved.</summary>
    ValueTask<ProcessingGraphRevisionState> CreateRevisionFromSourceAsync(
        string name, string revision, CapturePipelineConfig pipeline, ProcessingGraphNodeVersions sourceVersions,
        string idempotencyKey, string actor, string? reason, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    ValueTask<(ProcessingGraphRevisionState Revision, MeasuredAstrometryCatalogSelection Selection)>
        CreateReferenceAstrometryRevisionAsync(
            string basisRevisionId, string revision, double? referenceMagnitude,
            string idempotencyKey, string actor, string? reason, CancellationToken cancellationToken);

    ValueTask<ProcessingGraphRegistryState> ActivateRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);

    ValueTask<ProcessingGraphRegistryState> RollbackRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);

    ValueTask<ProcessingGraphRevisionState> ValidateRevisionAsync(
        string revisionId,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);

    ValueTask<ProcessingGraphRegistryState> RetireRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);

    ValueTask<ProcessingReplaySubmissionResult> SubmitReplayAsync(
        ProcessingReplaySubmission submission,
        string idempotencyKey,
        string actor,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ProcessingGraphExecutionState>> ReadExecutionsAsync(
        ProcessingGraphExecutionClass? executionClass,
        int maximumCount,
        CancellationToken cancellationToken);

    ValueTask<ProcessingGraphExecutionState?> ReadExecutionAsync(
        Guid executionId,
        CancellationToken cancellationToken);

    ValueTask<ProcessingGraphExecutionDetail?> ReadExecutionDetailAsync(
        Guid executionId,
        CancellationToken cancellationToken);

    /// <summary>Reads a bounded, consistent evidence snapshot without opening diagnostic payloads.</summary>
    ValueTask<ProcessingGraphExecutionDetail?> ReadRunManifestAsync(
        Guid executionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads an execution's detail together with its run-manifest evidence in one snapshot, without reading the
    /// execution twice. A caller that shows the detail and needs to know whether the manifest can be produced uses
    /// this rather than <see cref="ReadExecutionDetailAsync"/> followed by <see cref="ReadRunManifestAsync"/>.
    /// Null means the execution does not exist.
    /// </summary>
    ValueTask<ProcessingGraphExecutionDetailWithRunManifest?> ReadExecutionDetailWithRunManifestAsync(
        Guid executionId,
        CancellationToken cancellationToken);

    /// <summary>Reads only recorded live runs for one bounded page of capture identities.</summary>
    ValueTask<IReadOnlyDictionary<Guid, Guid>> ReadLiveExecutionIdsAsync(
        IReadOnlyList<Guid> captureIds, CancellationToken cancellationToken);

    /// <summary>Finds the one live execution for a capture through the durable unique capture index.</summary>
    ValueTask<Guid?> ReadLiveExecutionIdAsync(Guid captureId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the immutable pipeline definition stored with a graph revision, or null when no
    /// revision has that identifier; a malformed identifier is rejected with an argument
    /// exception like every other revision read. A read-only accessor for operator inspection;
    /// it changes no durable behaviour.
    /// </summary>
    ValueTask<CapturePipelineConfig?> ReadRevisionPipelineAsync(
        string revisionId,
        CancellationToken cancellationToken);

    /// <summary>Projects the source pipeline and canonical producer versions in one revision read.</summary>
    ValueTask<ProcessingGraphRevisionSource?> ReadRevisionSourceAsync(string revisionId, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    ValueTask<ProcessingGraphExecutionState> CancelReplayAsync(
        Guid executionId,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken);
}

/// <summary>A new operator command selected a revision whose saved plans this build cannot execute.</summary>
public sealed class ProcessingGraphRevisionSupersededException : InvalidOperationException
{
    public const string SafeMessage = "This revision uses a processing plan that the installed version no longer supports. Create or select a compatible revision.";

    public ProcessingGraphRevisionSupersededException() : base(SafeMessage)
    {
    }

    public ProcessingGraphRevisionSupersededException(string message) : base(message)
    {
    }

    public ProcessingGraphRevisionSupersededException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>A preset revision pins a catalog selection the current host cannot provide.</summary>
public sealed class ReferenceAstrometryCatalogConflictException : InvalidOperationException
{
    public const string SafeMessage = "This revision's astrometry pin does not match the installed catalog. Select a compatible graph or restore the pinned catalog.";

    public ReferenceAstrometryCatalogConflictException() : base(SafeMessage)
    {
    }

    public ReferenceAstrometryCatalogConflictException(string message) : base(message)
    {
    }

    public ReferenceAstrometryCatalogConflictException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>The legacy reference astrometry preset is incompatible with the active centered profile.</summary>
public sealed class ReferenceAstrometryPresetModeConflictException : InvalidOperationException
{
    public const string SafeMessage = "The reference astrometry preset requires a legacy capture profile. Use a centered measured astrometry graph with the active profile.";

    public ReferenceAstrometryPresetModeConflictException() : base(SafeMessage)
    {
    }

    public ReferenceAstrometryPresetModeConflictException(string message) : base(message)
    {
    }

    public ReferenceAstrometryPresetModeConflictException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public sealed class ProcessingGraphStoreConflictException : InvalidOperationException
{
    public ProcessingGraphStoreConflictException()
    {
    }

    public ProcessingGraphStoreConflictException(string message) : base(message)
    {
    }

    public ProcessingGraphStoreConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a replay submission cannot freeze a required auxiliary source, such as the committed projected-scene
/// product of the requested capture, because it is missing, unavailable, or ambiguous. The submission is rejected
/// before any execution row, work item, or pin is written.
/// </summary>
public sealed class ProcessingReplaySourceException : InvalidOperationException
{
    public ProcessingReplaySourceException()
    {
    }

    public ProcessingReplaySourceException(string message)
        : base(message)
    {
    }

    public ProcessingReplaySourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class ProcessingReplayCapacityException : InvalidOperationException
{
    public ProcessingReplayCapacityException()
    {
    }

    public ProcessingReplayCapacityException(string message) : base(message)
    {
    }

    public ProcessingReplayCapacityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
