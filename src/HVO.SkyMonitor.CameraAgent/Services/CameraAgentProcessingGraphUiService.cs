using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.CameraAgent.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Services;

/// <summary>
/// Operator-facing reads and lifecycle mutations over the delivered processing-graph
/// operations. Reads are bounded and sanitized; mutations carry the caller's owner id,
/// an idempotency key, and, where the store requires it, the expected registry version.
/// </summary>
internal interface ICameraAgentProcessingGraphUiService
{
    /// <summary>Registered aliases the operator can add to a draft.</summary>
    IReadOnlyList<string> StepAliases { get; }

    ValueTask<OperatorUiResult<CameraAgentProcessingExecutionsView>> GetExecutionsAsync(
        int maximumPerClass,
        CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<CameraAgentProcessingExecutionDetailView>> GetExecutionDetailAsync(
        Guid executionId,
        CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<CameraAgentLiveRunLink>> GetLiveExecutionIdAsync(Guid captureId, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> GetRegistryAsync(CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>> GetRevisionDetailAsync(
        string revisionId,
        CancellationToken cancellationToken);

    /// <summary>Compiles a candidate pipeline against the current configuration without writing anything.</summary>
    ValueTask<OperatorUiResult<CaptureProcessingPlanPreview>> PreviewAsync(
        CapturePipelineConfig pipeline,
        CancellationToken cancellationToken);

    /// <summary>Compiles a candidate pipeline derived from <paramref name="sourceRevisionId"/> without writing anything.</summary>
    ValueTask<OperatorUiResult<CaptureProcessingPlanPreview>> PreviewAsync(
        CapturePipelineConfig pipeline,
        string? sourceRevisionId,
        CancellationToken cancellationToken)
        => PreviewAsync(pipeline, cancellationToken);

    async ValueTask<BuilderGraphPreview> PreviewBuilderAsync(CapturePipelineConfig pipeline, string? sourceRevisionId,
        CancellationToken cancellationToken)
        => new(await PreviewAsync(pipeline, sourceRevisionId, cancellationToken).ConfigureAwait(false), []);

    ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> ActivateAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> RollbackAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> RetireAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> ValidateAsync(
        string revisionId, string idempotencyKey, string? reason, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> CreateRevisionAsync(
        string name, string revision, CapturePipelineConfig pipeline, string idempotencyKey, string? reason, CancellationToken cancellationToken);

    ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> CreateRevisionAsync(
        string name, string revision, CapturePipelineConfig pipeline, string idempotencyKey, string? reason,
        string? sourceRevisionId, CancellationToken cancellationToken)
        => CreateRevisionAsync(name, revision, pipeline, idempotencyKey, reason, cancellationToken);
}

internal sealed record BuilderGraphPreview(
    OperatorUiResult<CaptureProcessingPlanPreview> Result,
    IReadOnlyList<CaptureProcessingDisabledDependencyConflict> Conflicts);

/// <summary>One execution as the operator sees it; lease owners and runner internals are not carried.</summary>
internal sealed record CameraAgentProcessingExecutionSummary(
    Guid ExecutionId,
    ProcessingGraphExecutionClass ExecutionClass,
    ProcessingGraphExecutionStatus Status,
    Guid CaptureId,
    Guid PrimaryArtifactId,
    string GraphRevisionId,
    string GraphDefinitionIdentitySha256,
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
    int AttemptCount)
{
    public bool IsTerminal => Status is ProcessingGraphExecutionStatus.Completed
        or ProcessingGraphExecutionStatus.Failed
        or ProcessingGraphExecutionStatus.Cancelled
        or ProcessingGraphExecutionStatus.Expired;

    public TimeSpan? Duration => StartedUtc is { } started && CompletedUtc is { } completed ? completed - started : null;

    public TimeSpan Age(DateTimeOffset now) => now - AcceptedUtc;
}

internal sealed record CameraAgentProcessingExecutionsView(
    DateTimeOffset ReadUtc,
    int MaximumPerClass,
    IReadOnlyList<CameraAgentProcessingExecutionSummary> Live,
    IReadOnlyList<CameraAgentProcessingExecutionSummary> Replay)
{
    public int Pending(ProcessingGraphExecutionClass executionClass) => Count(executionClass, ProcessingGraphExecutionStatus.Pending);

    public int Running(ProcessingGraphExecutionClass executionClass) => Count(executionClass, ProcessingGraphExecutionStatus.Running);

    public bool HasActiveWork => Live.Concat(Replay).Any(static execution => !execution.IsTerminal);

    private int Count(ProcessingGraphExecutionClass executionClass, ProcessingGraphExecutionStatus status)
        => (executionClass == ProcessingGraphExecutionClass.Live ? Live : Replay).Count(execution => execution.Status == status);
}

internal sealed record CameraAgentLiveRunLink(Guid ExecutionId);

/// <summary>
/// One attempt as the operations read path reports it, carrying the recorded execution route so a reader can
/// tell a node that dispatched to the local replay runner from one that ran in process (#799). Storing the route
/// without projecting it would leave the question unanswerable from outside the database.
/// </summary>
public sealed record CameraAgentProcessingNodeAttemptView(
    int AttemptNumber,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc,
    string Status,
    string? Outcome,
    string? Reason,
    TimeSpan? Duration,
    string ExecutionRoute);

public sealed record CameraAgentProcessingNodeView(
    string NodeId,
    bool Required,
    string PlanSha256,
    string Status,
    string? Reason,
    int AttemptCount,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    IReadOnlyList<ProcessingGraphExecutionInputState> Inputs,
    IReadOnlyList<CameraAgentProcessingNodeAttemptView> Attempts,
    IReadOnlyList<ProcessingGraphExecutionOutputState> Outputs)
{
    public string? NormalizationPlanIdentitySha256 { get; init; }
    public IReadOnlyList<ProcessingNormalizationInputDiagnostic> NormalizationInputs { get; init; } = [];
    public HVO.SkyMonitor.Processing.MixedGainDiagnosticsV1? MixedGainDiagnostics { get; init; }
    public string? MixedGainDiagnosticsUnavailableReason { get; init; }
    public IReadOnlyList<ProcessingGraphDependencyDefinition> Dependencies { get; init; } = [];
    public IReadOnlyList<ProcessingGraphProductContract> OutputContracts { get; init; } = [];
}

internal sealed record CameraAgentProcessingExecutionDetailView(
    DateTimeOffset ReadUtc,
    CameraAgentProcessingExecutionSummary Execution,
    string SharedPlanIdentitySha256,
    string LocalPlanIdentitySha256,
    IReadOnlyList<CameraAgentProcessingNodeView> Nodes)
{
    public string? ManifestUnavailableReason { get; init; } = CameraAgentRunManifest.MissingReason;
    public ExposureMeasurementRunRead? ExposureMeasurement { get; init; }
    public CenteredPipelineRunPublications? CenteredPublications { get; init; }
    public RegionalStellarVisibilityRunRead? RegionalStellarVisibility { get; init; }
}

/// <summary>A stored graph revision with its immutable definition and the plan it compiles to today.</summary>
internal sealed record CameraAgentProcessingGraphRevisionDetail(
    ProcessingGraphRevisionState State,
    CapturePipelineConfig Pipeline,
    CaptureProcessingPlanPreview? Plan,
    string? PlanFailure,
    ProcessingGraphNodeVersions? NodeVersions = null);

internal static class CameraAgentProcessingExecutionProjection
{
    internal const int MaximumPerClass = 50;

    internal static CameraAgentProcessingExecutionSummary Summarize(ProcessingGraphExecutionState execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        return new CameraAgentProcessingExecutionSummary(
            execution.ExecutionId,
            execution.ExecutionClass,
            execution.Status,
            execution.CaptureId,
            execution.PrimaryArtifactId,
            execution.GraphRevisionId,
            execution.GraphDefinitionIdentitySha256,
            execution.TriggerKind,
            CameraAgentReplayUiService.Sanitize(execution.TriggerReference),
            execution.Priority,
            execution.AcceptedUtc,
            execution.AvailableUtc,
            execution.DeadlineUtc,
            execution.MaximumAgeUtc,
            execution.StartedUtc,
            execution.CompletedUtc,
            CameraAgentReplayUiService.Sanitize(execution.FailureReason),
            execution.CancellationRequested,
            execution.AttemptCount);
    }

    internal static CameraAgentProcessingExecutionDetailView Detail(ProcessingGraphExecutionDetail detail, DateTimeOffset readUtc)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return new CameraAgentProcessingExecutionDetailView(
            readUtc,
            Summarize(detail.Execution),
            detail.Execution.SharedPlanIdentitySha256,
            detail.Execution.LocalPlanIdentitySha256,
            detail.Nodes.Select(static node => new CameraAgentProcessingNodeView(
                node.NodeId,
                node.Required,
                node.PlanSha256,
                node.Status,
                NodeReason(node.NodeId, node.Reason),
                node.AttemptCount,
                node.StartedUtc,
                node.CompletedUtc,
                node.Inputs,
                // Lease owners identify runner processes and stay inside the store.
                node.Attempts.Select(attempt => new CameraAgentProcessingNodeAttemptView(
                    attempt.AttemptNumber,
                    attempt.StartedUtc,
                    attempt.CompletedUtc,
                    attempt.Status,
                    attempt.Outcome?.ToString(),
                    NodeReason(node.NodeId, attempt.Reason),
                    attempt.Duration,
                    attempt.ExecutionRoute.ToString())).ToArray(),
                node.Outputs.Select(static output => output with { AvailabilityReason = CameraAgentReplayUiService.Sanitize(output.AvailabilityReason) }).ToArray())
            {
                Dependencies = node.Dependencies,
                OutputContracts = node.OutputContracts,
                NormalizationPlanIdentitySha256 = node.NormalizationPlanIdentitySha256,
                NormalizationInputs = node.NormalizationInputs.Select(static input => input with
                { ExclusionReason = CameraAgentReplayUiService.Sanitize(input.ExclusionReason) }).ToArray(),
                MixedGainDiagnostics = node.MixedGainDiagnostics,
                MixedGainDiagnosticsUnavailableReason = node.MixedGainDiagnosticsUnavailableReason
            }).ToArray());
    }

    private static string? NodeReason(string nodeId, string? reason)
        => nodeId == HVO.SkyMonitor.Processing.ExposureMeasurementProducts.StepAlias &&
            reason == ExposureMeasurementRunRead.PublicationIoReason
            ? reason : CameraAgentReplayUiService.Sanitize(reason);
}

internal sealed class CameraAgentProcessingGraphUiService(
    AuthenticationStateProvider authenticationStateProvider,
    IAuthorizationService authorizationService,
    IProcessingGraphOperations operations,
    ICaptureProcessingPipelineFactory pipelineFactory,
    ICameraAgentConfigurationAccessor configurationAccessor,
    CaptureScheduleRuntimeCoordinator? scheduleRuntime,
    TimeProvider timeProvider,
    ILogger<CameraAgentProcessingGraphUiService> logger,
    IExposureMeasurementRunReader? exposureMeasurementReader = null,
    IRegionalStellarVisibilityRunReader? regionalVisibilityReader = null,
    CenteredPipelineUiService? centeredPipeline = null) : ICameraAgentProcessingGraphUiService
{
    public IReadOnlyList<string> StepAliases => pipelineFactory.StableStepAliases
        .Where(static alias => !ExposureMeasurementProducts.IsSystemManagedStepAlias(alias)).ToArray();

    public ValueTask<OperatorUiResult<CameraAgentProcessingExecutionsView>> GetExecutionsAsync(
        int maximumPerClass,
        CancellationToken cancellationToken)
        => ReadAsync(async token =>
        {
            var bounded = Math.Clamp(maximumPerClass, 1, CameraAgentProcessingExecutionProjection.MaximumPerClass);
            var live = await operations.ReadExecutionsAsync(ProcessingGraphExecutionClass.Live, bounded, token).ConfigureAwait(false);
            var replay = await operations.ReadExecutionsAsync(ProcessingGraphExecutionClass.Replay, bounded, token).ConfigureAwait(false);
            return new CameraAgentProcessingExecutionsView(
                timeProvider.GetUtcNow(),
                bounded,
                live.Select(CameraAgentProcessingExecutionProjection.Summarize).ToArray(),
                replay.Select(CameraAgentProcessingExecutionProjection.Summarize).ToArray());
        }, "Current execution data is unavailable.", cancellationToken);

    public ValueTask<OperatorUiResult<CameraAgentProcessingExecutionDetailView>> GetExecutionDetailAsync(
        Guid executionId,
        CancellationToken cancellationToken)
        => ReadAsync(async token =>
        {
            // One read supplies the journal and the evidence the manifest alone needs. The page never performs the
            // manifest read or builds its payload to decide whether the download can be offered.
            var read = await operations.ReadExecutionDetailWithRunManifestAsync(executionId, token).ConfigureAwait(false);
            if (read is null) return null;
            var regionalVisibility = regionalVisibilityReader is null ? null :
                await regionalVisibilityReader.ReadAsync(read.Detail, token).ConfigureAwait(false);
            return CameraAgentProcessingExecutionProjection.Detail(read.Detail, timeProvider.GetUtcNow()) with
            {
                ManifestUnavailableReason = ManifestUnavailableReason(read),
                ExposureMeasurement = exposureMeasurementReader is null ? null :
                    await exposureMeasurementReader.ReadAsync(read.Detail, token).ConfigureAwait(false),
                CenteredPublications = centeredPipeline is null ? null :
                    await centeredPipeline.ReadRunAsync(read.Detail.Execution, token).ConfigureAwait(false),
                RegionalStellarVisibility = regionalVisibility is null ? null : regionalVisibility with
                {
                    UnavailableReason = regionalVisibility.UnavailableReason switch
                    {
                        "regional-visibility-unavailable" or "regional-visibility-binding-mismatch" or
                        "regional-visibility-unreadable" or RegionalStellarVisibilityRunRead.FrozenEnvironmentMissing or
                        RegionalStellarVisibilityRunRead.FrozenEnvironmentAltered => regionalVisibility.UnavailableReason,
                        var reason => CameraAgentReplayUiService.Sanitize(reason)
                    }
                }
            };
        }, "The execution could not be read.", cancellationToken, "The execution was not found.");

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional manifest evidence cannot conceal the primary execution journal; failures have a fixed public reason.")]
    private static string? ManifestUnavailableReason(ProcessingGraphExecutionDetailWithRunManifest read)
    {
        try
        {
            return CameraAgentRunManifest.UnavailableReason(read);
        }
        catch (Exception)
        {
            return CameraAgentRunManifest.TemporarilyUnavailableReason;
        }
    }

    public ValueTask<OperatorUiResult<CameraAgentLiveRunLink>> GetLiveExecutionIdAsync(Guid captureId, CancellationToken cancellationToken)
        => ReadAsync(async token => await operations.ReadLiveExecutionIdAsync(captureId, token).ConfigureAwait(false) is { } id
                ? new CameraAgentLiveRunLink(id) : null,
            "The capture's pipeline run could not be read.", cancellationToken,
            "No live pipeline run was recorded for this capture.");

    public ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> GetRegistryAsync(CancellationToken cancellationToken)
        => ReadAsync(async token => await operations.GetRegistryAsync(token).ConfigureAwait(false), "Current graph registry data is unavailable.", cancellationToken);

    public ValueTask<OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>> GetRevisionDetailAsync(
        string revisionId,
        CancellationToken cancellationToken)
        => ReadAsync(async token =>
        {
            var source = await operations.ReadRevisionSourceAsync(revisionId, token).ConfigureAwait(false);
            if (source is null)
            {
                return null;
            }
            var (plan, failure, _) = await CompileAsync(source.Pipeline, null, token, inspecting: source).ConfigureAwait(false);
            return new CameraAgentProcessingGraphRevisionDetail(source.State, source.Pipeline, plan, failure, source.NodeVersions);
        }, "The graph revision could not be read.", cancellationToken, "The graph revision was not found.");

    public ValueTask<OperatorUiResult<CaptureProcessingPlanPreview>> PreviewAsync(
        CapturePipelineConfig pipeline,
        CancellationToken cancellationToken)
        => PreviewAsync(pipeline, sourceRevisionId: null, cancellationToken);

    public async ValueTask<OperatorUiResult<CaptureProcessingPlanPreview>> PreviewAsync(
        CapturePipelineConfig pipeline,
        string? sourceRevisionId,
        CancellationToken cancellationToken)
        => (await PreviewBuilderAsync(pipeline, sourceRevisionId, cancellationToken).ConfigureAwait(false)).Result;

    public async ValueTask<BuilderGraphPreview> PreviewBuilderAsync(CapturePipelineConfig pipeline, string? sourceRevisionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (await GetAuthorizedPrincipalAsync(CameraAgentAuthorizationPolicyNames.OperationsReadV1).ConfigureAwait(false) is null)
        {
            return new(Denied<CaptureProcessingPlanPreview>(), []);
        }
        var (plan, failure, conflicts) = await CompileAsync(pipeline, sourceRevisionId, cancellationToken).ConfigureAwait(false);
        var result = plan is null
            ? OperatorUiResult<CaptureProcessingPlanPreview>.Failure(OperatorUiResultKind.Invalid, failure ?? "The graph definition is invalid.")
            : OperatorUiResult<CaptureProcessingPlanPreview>.Success(plan);
        return new(result, conflicts);
    }

    // Compiles the candidate against the current configuration; no durable state is touched and
    // validation text is sanitized through the same allowlist as the profile editor.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Compilation failures are mapped to a sanitized message for the operator.")]
    private async ValueTask<(CaptureProcessingPlanPreview? Plan, string? Failure, IReadOnlyList<CaptureProcessingDisabledDependencyConflict> Conflicts)> CompileAsync(
        CapturePipelineConfig pipeline,
        string? sourceRevisionId,
        CancellationToken cancellationToken,
        ProcessingGraphRevisionSource? inspecting = null)
    {
        try
        {
            // Inspect the raw options so duplicate members retain their exact spelling and path.
            var source = inspecting ?? await ReadSourceAsync(sourceRevisionId, cancellationToken).ConfigureAwait(false);
            if (ValidateOptions(pipeline, source, inspecting is not null) is { } optionsFailure)
            {
                return (null, optionsFailure, []);
            }
            var configuration = await ReadConfigurationAsync(cancellationToken).ConfigureAwait(false);
            var candidate = configuration with { Pipeline = pipeline };
            if (inspecting is null) candidate = IProcessingGraphOperations.PrepareAuthoredDraft(candidate);
            CaptureStoragePolicy.EnsureMatchesProfile(candidate.Pipeline, configuration.Pipeline);
            if (inspecting is not null)
                return (pipelineFactory.PreviewRetainedPlan(candidate), null, []);
            var plan = pipelineFactory.PreviewPlan(candidate);
            source?.NodeVersions.EnsureRetainedProducers(plan.NodeVersions
                ?? throw new InvalidOperationException("Source-based drafts require a versioned graph."));
            return (plan, null, []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogInformation(exception, "CameraAgent processing graph preview rejected.");
            return (null, LocalPolicyFailure(exception) ?? (exception is InvalidOperationException invalid
                ? CameraAgentPipelineOperatorProjection.SanitizeValidationFailure(invalid)
                : "The graph definition is invalid for this CameraAgent."),
                exception is CaptureProcessingDisabledDependencyException dependency ? dependency.Conflicts : []);
        }
    }

    public ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> ActivateAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken)
        => MutateAsync((actor, token) => operations.ActivateRevisionAsync(revisionId, expectedVersion, idempotencyKey, actor, reason, token), cancellationToken);

    public ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> RollbackAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken)
        => MutateAsync((actor, token) => operations.RollbackRevisionAsync(revisionId, expectedVersion, idempotencyKey, actor, reason, token), cancellationToken);

    public ValueTask<OperatorUiResult<ProcessingGraphRegistryState>> RetireAsync(
        string revisionId, long expectedVersion, string idempotencyKey, string? reason, CancellationToken cancellationToken)
        => MutateAsync((actor, token) => operations.RetireRevisionAsync(revisionId, expectedVersion, idempotencyKey, actor, reason, token), cancellationToken);

    public ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> ValidateAsync(
        string revisionId, string idempotencyKey, string? reason, CancellationToken cancellationToken)
        => MutateAsync((actor, token) => operations.ValidateRevisionAsync(revisionId, idempotencyKey, actor, reason, token), cancellationToken);

    public ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> CreateRevisionAsync(
        string name, string revision, CapturePipelineConfig pipeline, string idempotencyKey, string? reason, CancellationToken cancellationToken)
        => CreateRevisionAsync(name, revision, pipeline, idempotencyKey, reason, sourceRevisionId: null, cancellationToken);

    public ValueTask<OperatorUiResult<ProcessingGraphRevisionState>> CreateRevisionAsync(
        string name, string revision, CapturePipelineConfig pipeline, string idempotencyKey, string? reason,
        string? sourceRevisionId, CancellationToken cancellationToken)
        => RunMutationAsync<ProcessingGraphRevisionState>(async (actor, token) =>
        {
            var source = await ReadSourceAsync(sourceRevisionId, token).ConfigureAwait(false);
            if (ValidateOptions(pipeline, source, inspecting: false) is { } failure)
                return OperatorUiResult<ProcessingGraphRevisionState>.Failure(OperatorUiResultKind.Invalid, failure);
            var configuration = await ReadConfigurationAsync(token).ConfigureAwait(false);
            var draft = IProcessingGraphOperations.PrepareAuthoredDraft(configuration with { Pipeline = pipeline }).Pipeline;
            var saved = source is null
                ? await operations.CreateRevisionAsync(name, revision, draft, idempotencyKey, actor, reason, token).ConfigureAwait(false)
                : await operations.CreateRevisionFromSourceAsync(name, revision, draft, source.NodeVersions, idempotencyKey, actor, reason, token).ConfigureAwait(false);
            return OperatorUiResult<ProcessingGraphRevisionState>.Success(saved);
        }, cancellationToken);

    private ValueTask<CameraModuleConfig> ReadConfigurationAsync(CancellationToken token)
        => scheduleRuntime?.Snapshot?.Configuration is { } configuration
            ? ValueTask.FromResult(configuration) : configurationAccessor.WaitForConfigurationAsync(token);

    private async ValueTask<ProcessingGraphRevisionSource?> ReadSourceAsync(string? sourceRevisionId, CancellationToken cancellationToken)
        => sourceRevisionId is null ? null : await operations.ReadRevisionSourceAsync(sourceRevisionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The source graph revision was not found.");

    private static (string Type, string Id, string? RawOptions) RetainedStepSignature(CaptureProcessingStepConfig step)
        => (step.Type.Trim().ToUpperInvariant(),
            (string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim()).ToUpperInvariant(),
            step.Options?.GetRawText());

    private static string? ValidateOptions(
        CapturePipelineConfig pipeline,
        ProcessingGraphRevisionSource? source,
        bool inspecting)
    {
        var retained = inspecting ? null : source?.Pipeline.Steps.Select(RetainedStepSignature).ToHashSet();
        var diagnostics = pipeline.Steps.SelectMany((step, index) =>
            ProcessingNodeOptionsForm.DescriptorFor(step.Type, step.Options, source?.NodeVersions.Find(step)) is { } descriptor
                ? ProcessingNodeOptionsCodec.Decode(
                    descriptor,
                    step.Options ?? System.Text.Json.JsonSerializer.SerializeToElement(new { }),
                    $"steps[{index}].options",
                    allowQuotedNumbers: inspecting || retained?.Contains(RetainedStepSignature(step)) == true,
                    allowRetainedLegacyDeepSkyFont: inspecting).Diagnostics
                : System.Collections.Immutable.ImmutableArray<ProcessingGraphDiagnostic>.Empty).ToArray();
        return diagnostics.Length == 0 ? null : string.Join(' ', diagnostics.Select(static item => $"{item.Code} {item.Path}: {item.Message}"));
    }

    private static string? EnvironmentalPolicyFailure(Exception exception)
        => exception is ValidationException && exception.Message.Contains("outside the configured association policy", StringComparison.Ordinal)
            ? "Selected environmental observations are outside the configured association policy. Choose configured kinds or an empty selection; selecting a kind does not enable a sensor or provider."
            : null;

    private static string? LocalPolicyFailure(Exception exception)
        => exception switch
        {
            ProcessingGraphProducerChangeException change => change.Message,
            ValidationException { Message: CaptureStoragePolicy.RejectionMessage } mismatch => CaptureStoragePolicy.DescribeMismatch(mismatch),
            _ => EnvironmentalPolicyFailure(exception)
        };

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The operator service logs internal failures and returns fixed sanitized states.")]
    private async ValueTask<OperatorUiResult<T>> ReadAsync<T>(
        Func<CancellationToken, ValueTask<T?>> read,
        string unavailableMessage,
        CancellationToken cancellationToken,
        string? notFoundMessage = null)
        where T : class
    {
        if (await GetAuthorizedPrincipalAsync(CameraAgentAuthorizationPolicyNames.OperationsReadV1).ConfigureAwait(false) is null)
        {
            return Denied<T>();
        }
        try
        {
            var value = await read(cancellationToken).ConfigureAwait(false);
            return value is null
                ? OperatorUiResult<T>.Failure(OperatorUiResultKind.NotFound, notFoundMessage ?? "Not found.")
                : OperatorUiResult<T>.Success(value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "CameraAgent processing graph UI read failed.");
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unavailable, unavailableMessage);
        }
    }

    private ValueTask<OperatorUiResult<T>> MutateAsync<T>(
        Func<string, CancellationToken, ValueTask<T>> mutation, CancellationToken cancellationToken)
        where T : class
        => RunMutationAsync<T>(async (actor, token) =>
            OperatorUiResult<T>.Success(await mutation(actor, token).ConfigureAwait(false)), cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The operator service logs internal failures and returns fixed sanitized states.")]
    private async ValueTask<OperatorUiResult<T>> RunMutationAsync<T>(
        Func<string, CancellationToken, ValueTask<OperatorUiResult<T>>> mutation,
        CancellationToken cancellationToken)
        where T : class
    {
        var principal = await GetAuthorizedPrincipalAsync(CameraAgentAuthorizationPolicyNames.OperationsMutateV1).ConfigureAwait(false);
        var actor = principal is null ? null : CameraAgentCredentialAccess.GetOwnerId(principal);
        if (string.IsNullOrWhiteSpace(actor))
        {
            return Denied<T>();
        }
        try
        {
            return await mutation(actor, cancellationToken).ConfigureAwait(false);
        }
        catch (ProcessingGraphRevisionSupersededException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Conflict, ProcessingGraphRevisionSupersededException.SafeMessage);
        }
        catch (ReferenceAstrometryCatalogConflictException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Conflict, ReferenceAstrometryCatalogConflictException.SafeMessage);
        }
        catch (ProcessingGraphStoreConflictException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Conflict, "Graph registry state changed. Refresh and review the command again.");
        }
        catch (KeyNotFoundException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.NotFound, "The graph revision was not found.");
        }
        catch (ValidationException exception) when (LocalPolicyFailure(exception) is not null)
        {
            logger.LogInformation(exception, "CameraAgent processing graph UI mutation rejected.");
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Invalid, LocalPolicyFailure(exception)!);
        }
        catch (CaptureProcessingDisabledDependencyException exception)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Invalid,
                CameraAgentPipelineOperatorProjection.SanitizeValidationFailure(exception));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            logger.LogInformation(exception, "CameraAgent processing graph UI mutation rejected.");
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Invalid, "The graph command is invalid for the current registry state.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "CameraAgent processing graph UI mutation failed.");
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unavailable, "The graph command could not be completed.");
        }
    }

    private static OperatorUiResult<T> Denied<T>()
        => OperatorUiResult<T>.Failure(OperatorUiResultKind.Unauthorized, "Authorization is required.");

    private async Task<ClaimsPrincipal?> GetAuthorizedPrincipalAsync(string policy)
    {
        var state = await authenticationStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false);
        var result = await authorizationService.AuthorizeAsync(state.User, resource: null, policy).ConfigureAwait(false);
        return result.Succeeded ? state.User : null;
    }
}
