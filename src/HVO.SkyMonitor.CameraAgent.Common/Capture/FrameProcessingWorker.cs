using HVO.SkyMonitor.LocalFiles;
using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Telemetry;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Replay;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture;

internal sealed class FrameProcessingWorker
{
    private readonly FrameProcessingChannel _channel;
    private readonly IReadOnlyList<ICaptureProcessingStep> _steps;
    private readonly ILogger _logger;
    private readonly IRawIngressRecoveryControl? _rawIngressControl;
    private readonly SiloArtifactStorage? _silo;

    public FrameProcessingWorker(
        FrameProcessingChannel channel,
        IEnumerable<ICaptureProcessingStep> steps,
        ILogger logger,
        IRawIngressRecoveryControl? rawIngressControl = null,
        SiloArtifactStorage? silo = null)
    {
        _channel = channel;
        _steps = steps?
            .OrderBy(static step => step.Order)
            .ThenBy(static step => step.Name, StringComparer.Ordinal)
            .ToList() ?? throw new ArgumentNullException(nameof(steps));
        _logger = logger;
        _rawIngressControl = rawIngressControl;
        _silo = silo;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var item in _channel.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await ProcessItemAsync(item, _steps, _logger, cancellationToken, _silo).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _rawIngressControl?.InvalidateEvidence();
                _channel.Complete();
                throw;
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Processing must continue even if individual steps fail.")]
    internal static async ValueTask<CaptureLaneHandlerResult> ProcessItemAsync(
        FrameProcessingItem item,
        IReadOnlyList<ICaptureProcessingStep> steps,
        ILogger logger,
        CancellationToken cancellationToken,
        SiloArtifactStorage? silo = null)
    {
        var context = await CreateContextAsync(item, cancellationToken, silo).ConfigureAwait(false);
        var failed = false;
        foreach (var step in steps)
        {
            if (step is not IDescriptorOnlyCaptureProcessingStep)
            {
                await context.EnsureRawFrameAsync(cancellationToken).ConfigureAwait(false);
            }
            var stopwatch = Stopwatch.StartNew();
            var succeeded = false;
            string? errorMessage = null;
            try
            {
                await step.ProcessAsync(context, cancellationToken).ConfigureAwait(false);
                succeeded = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.CaptureProcessingStepFailed(step.Name, context.Submission.CaptureStartedUtc, ex);
                errorMessage = ex.Message;
                failed = true;
            }
            finally
            {
                stopwatch.Stop();
                context.AddStepTelemetry(new CaptureProcessingStepTelemetry(
                    step.Name,
                    stopwatch.Elapsed,
                    succeeded,
                    errorMessage));
            }
        }
        return failed
            ? CaptureLaneHandlerResult.Retry("processing-step")
            : CaptureLaneHandlerResult.Success;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The graph boundary persists a stable failure and applies required/optional policy.")]
    internal static async ValueTask<CaptureLaneHandlerResult> ProcessGraphItemAsync(
        FrameProcessingItem item,
        CaptureProcessingGraph graph,
        CaptureProcessingPersistence? persistence,
        CaptureProcessingTelemetry telemetry,
        int attempt,
        ILogger logger,
        CancellationToken cancellationToken,
        int maximumAttempts = int.MaxValue,
        TimeProvider? timeProvider = null,
        ICaptureProcessingFaultInjector? faultInjector = null,
        int? durableAttempt = null,
        Func<CaptureLaneHandlerResult>? cancellationDisposition = null,
        bool frozenPlanSuperseded = false,
        Func<CancellationToken, ValueTask>? ensureLiveStoragePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(telemetry);
        timeProvider ??= TimeProvider.System;
        var persistedAttempt = durableAttempt ?? attempt;
        var graphStopwatch = Stopwatch.StartNew();
        using var graphActivity = CaptureProcessingTelemetry.ActivitySource.StartActivity("processing-graph.execute");
        var executionClass = item.Execution?.ExecutionClass.ToString() ?? "Ephemeral";
        telemetry.GraphStarted(executionClass);
        var graphFinished = false;
        CaptureLaneHandlerResult Finish(CaptureLaneHandlerResult result)
        {
            graphFinished = true;
            graphStopwatch.Stop();
            var outcome = result.Outcome switch
            {
                CaptureLaneHandlerOutcome.Completed => "completed",
                CaptureLaneHandlerOutcome.Deferred => "waiting",
                CaptureLaneHandlerOutcome.RetryableFailure => "retry",
                CaptureLaneHandlerOutcome.Abandoned => "abandoned",
                _ => "terminal"
            };
            telemetry.RecordGraph(outcome, graphStopwatch.Elapsed, executionClass);
            graphActivity?.SetStatus(
                result.Outcome is CaptureLaneHandlerOutcome.Completed or CaptureLaneHandlerOutcome.Deferred
                    ? ActivityStatusCode.Ok
                    : ActivityStatusCode.Error,
                result.Reason);
            logger.CaptureProcessingGraphCompleted(outcome);
            return result;
        }
        CaptureLaneHandlerResult AbandonStorageMismatch(string reason)
        {
            logger.CaptureLaneTerminal("standard", "abandoned", reason);
            return Finish(CaptureLaneHandlerResult.Abandon(reason));
        }
        try
        {
            var context = await CreateContextAsync(item, cancellationToken, persistence?.Silo).ConfigureAwait(false);
            var rawCapture = context.RawCapture;
            var captureId = rawCapture?.Manifest.Descriptor.Capture.CaptureId;
            if (persistence is not null)
            {
                await persistence.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            var storagePolicyMismatch = false;
            if (ensureLiveStoragePolicy is not null)
            {
                try
                {
                    await ensureLiveStoragePolicy(cancellationToken).ConfigureAwait(false);
                }
                catch (ValidationException exception) when (exception.Message == CaptureStoragePolicy.RejectionMessage)
                {
                    // Preserve capture-time scene evidence through the ordinary durable node commit below before
                    // abandoning unsafe processing. Replay cannot rebuild this evidence after its transient stage
                    // is gone. No image or Storage node may run under the mismatched policy.
                    await EnsureEvidenceIntactAsync(context, persistence, item.Execution, cancellationToken).ConfigureAwait(false);
                    storagePolicyMismatch = true;
                }
            }
            if (frozenPlanSuperseded)
            {
                await EnsureEvidenceIntactAsync(context, persistence, item.Execution, cancellationToken).ConfigureAwait(false);
                throw new ProcessingPlanSupersededException(
                    "The runtime graph differs from the frozen revision this execution was accepted under.");
            }
            if (persistence is not null && captureId is { } persistedCaptureId)
            {
                foreach (var node in graph.Nodes)
                {
                    var persistedNode = item.Execution is null
                        ? await persistence.ReadNodeAsync(
                            persistedCaptureId, node.Id, cancellationToken).ConfigureAwait(false)
                        : await persistence.ReadExecutionNodeAsync(
                            item.Execution, persistedCaptureId, node.Id, cancellationToken).ConfigureAwait(false);
                    if (persistedNode is not null && !string.Equals(
                        persistedNode.PlanSha256, node.PlanSha256, StringComparison.Ordinal))
                    {
                        await EnsureEvidenceIntactAsync(
                            context, persistence, item.Execution, cancellationToken).ConfigureAwait(false);
                        throw new ProcessingPlanSupersededException(
                            $"Committed processing node '{node.Id}' does not match the current graph plan.");
                    }
                }
            }
            var statuses = new Dictionary<string, DurableProcessingNodeStatus>(StringComparer.OrdinalIgnoreCase);
            var measurement = graph.Nodes.SingleOrDefault(node => node.Step is ExposureMeasurementCaptureProcessingStep);
            // The centered measurement remains non-fatal once settled, but must not be discarded on its first
            // transient failure (or on the first transient failure of its pinned step-three input).
            bool RetryCenteredMeasurement(CaptureProcessingGraphNode node) => measurement is not null &&
                (node == measurement || measurement.Dependencies.Contains(node.Id, StringComparer.OrdinalIgnoreCase));

            string? deferredRetryReason = null;
            foreach (var node in graph.Nodes)
            {
                if (storagePolicyMismatch &&
                    (node.Step is not ProjectedSceneCaptureProcessingStep { IsAstrometryPrediction: false, IsExposurePrediction: false } ||
                     rawCapture?.Manifest.Scene is null))
                    continue;
                // Retain scene evidence when possible without promoting an optional node into a lane/admission fault.
                var required = node.Required;
                context.BeginNode(node.Id, node.Dependencies, node.DeclaredDependencies);
                var dependencyStopwatch = Stopwatch.StartNew();
                // An isolated live solver records its configuration fault regardless of the input outcomes.
                var usesDependencies = context.IsReplayExecution ||
                    node.Step is not MeasuredAstrometryCaptureProcessingStep { HasCrossedSceneDependencies: true };
                if (usesDependencies && node.Dependencies.Any(dependency =>
                    statuses.TryGetValue(dependency, out var status) &&
                    status == DurableProcessingNodeStatus.RetryableFailure))
                {
                    statuses[node.Id] = DurableProcessingNodeStatus.RetryableFailure;
                    deferredRetryReason ??= "processing.dependency-retry";
                    dependencyStopwatch.Stop();
                    telemetry.RecordDependencyWait(node, dependencyStopwatch.Elapsed);
                    continue;
                }
                if (usesDependencies && node.Dependencies.Any(dependency =>
                    node.OptionalDependencies?.Contains(dependency) != true &&
                    statuses.TryGetValue(dependency, out var status) && status != DurableProcessingNodeStatus.Completed))
                {
                    const string dependencyReason = "processing.dependency-unavailable";
                    if (persistence is not null && rawCapture is not null)
                    {
                        if (item.Execution is not null)
                        {
                            await persistence.BeginExecutionNodeAttemptAsync(
                                item.Execution, node, persistedAttempt, timeProvider.GetUtcNow(), cancellationToken)
                                .ConfigureAwait(false);
                        }
                        await persistence.WriteNodeAsync(
                            rawCapture, node, DurableProcessingNodeStatus.Skipped, dependencyReason, persistedAttempt,
                            null, timeProvider.GetUtcNow(), null, ProcessingOutcomeStatus.Skipped,
                            item.WorkId, item.LeaseToken,
                            [], context, item.Execution, cancellationToken, graph).ConfigureAwait(false);
                    }
                    statuses[node.Id] = DurableProcessingNodeStatus.Skipped;
                    context.AddStepTelemetry(new CaptureProcessingStepTelemetry(node.Id, TimeSpan.Zero, false, dependencyReason));
                    dependencyStopwatch.Stop();
                    telemetry.RecordDependencyWait(node, dependencyStopwatch.Elapsed);
                    if (required)
                    {
                        return Finish(CaptureLaneHandlerResult.Terminal(dependencyReason));
                    }
                    if (storagePolicyMismatch)
                        return AbandonStorageMismatch(CaptureStoragePolicy.SceneUnavailableLaneReason);
                    continue;
                }

                if (persistence is not null && captureId is { } durableCaptureId)
                {
                    if (item.Execution is null)
                    {
                        _ = await persistence.ResolveUnavailableNodeAsync(
                            durableCaptureId, node.Id, node.PlanSha256, cancellationToken).ConfigureAwait(false);
                    }
                    var durable = item.Execution is null
                        ? await persistence.ReadNodeAsync(
                            durableCaptureId, node.Id, cancellationToken).ConfigureAwait(false)
                        : await persistence.ReadExecutionNodeAsync(
                            item.Execution, durableCaptureId, node.Id, cancellationToken).ConfigureAwait(false);
                    var memoryOnly = node.Publication?.Persistence == CaptureProcessingPersistenceMode.MemoryOnly;
                    if (!memoryOnly && durable?.Status is
                        (DurableProcessingNodeStatus.Completed or DurableProcessingNodeStatus.Skipped))
                    {
                        if (durable.Status == DurableProcessingNodeStatus.Completed)
                        {
                            await persistence.RestoreNodeAsync(durable, context, cancellationToken).ConfigureAwait(false);
                            if (item.Execution?.AllowAutomaticPublication != false &&
                                node.Step is IDurableCaptureProcessingPostCommit restoredCommit)
                            {
                                var finished = await RunPostCommitCleanupAsync(
                                    restoredCommit, node, context, telemetry, logger, cancellationToken).ConfigureAwait(false);
                                cancellationToken.ThrowIfCancellationRequested();
                                if (!finished)
                                    return Finish(RetryOrWait("processing.post-commit-incomplete"));
                            }
                            logger.CaptureProcessingOutputExisting(node.Id);
                        }
                        statuses[node.Id] = durable.Status;
                        context.AddStepTelemetry(new CaptureProcessingStepTelemetry(
                            node.Id,
                            durable.Duration ?? TimeSpan.Zero,
                            durable.Status == DurableProcessingNodeStatus.Completed,
                            durable.Reason));
                        if (required && durable.Status == DurableProcessingNodeStatus.Skipped)
                        {
                            return Finish(CaptureLaneHandlerResult.Terminal(durable.Reason ?? "processing.skipped"));
                        }
                        if (storagePolicyMismatch && durable.Status == DurableProcessingNodeStatus.Skipped)
                            return AbandonStorageMismatch(CaptureStoragePolicy.SceneUnavailableLaneReason);
                        continue;
                    }
                    if (!memoryOnly && durable?.Status == DurableProcessingNodeStatus.TerminalFailure)
                    {
                        statuses[node.Id] = durable.Status;
                        context.AddStepTelemetry(new CaptureProcessingStepTelemetry(
                            node.Id,
                            durable.Duration ?? TimeSpan.Zero,
                            false,
                            durable.Reason));
                        if (required)
                        {
                            return Finish(CaptureLaneHandlerResult.Terminal(durable.Reason ?? "processing.terminal"));
                        }
                        if (storagePolicyMismatch)
                            return AbandonStorageMismatch(CaptureStoragePolicy.SceneUnavailableLaneReason);
                        continue;
                    }
                }

                if (node.Step is not IDescriptorOnlyCaptureProcessingStep)
                {
                    await context.EnsureRawFrameAsync(cancellationToken).ConfigureAwait(false);
                }
                var outcomeStart = context.ProcessingOutcomes.Count;
                Exception? exception = null;
                var startedUtc = timeProvider.GetUtcNow();
                var startedTimestamp = timeProvider.GetTimestamp();
                dependencyStopwatch.Stop();
                telemetry.RecordDependencyWait(node, dependencyStopwatch.Elapsed);
                using var nodeActivity = CaptureProcessingTelemetry.ActivitySource.StartActivity("processing-step.execute");
                logger.CaptureProcessingNodeStarted(node.Id, persistedAttempt);
                try
                {
                    if (persistence is not null && item.Execution is not null)
                    {
                        await persistence.BeginExecutionNodeAttemptAsync(
                            item.Execution, node, persistedAttempt, startedUtc, cancellationToken).ConfigureAwait(false);
                    }
                    if (persistence is not null &&
                        item.Execution is { ExecutionClass: ProcessingGraphExecutionClass.Replay } replayExecution &&
                        node.Step is IFrozenAuxiliaryInputCaptureProcessingStep)
                    {
                        // Replay consumes the auxiliary output that submission pinned for this node. A pinned input
                        // that is no longer retained or no longer matches its durable evidence is reported to the
                        // step as a terminal condition; replay never falls back to transient or current state.
                        try
                        {
                            context.SetFrozenAuxiliaryInputs(await persistence.ReadFrozenExecutionInputsAsync(
                                replayExecution.ExecutionId, node.Id, cancellationToken).ConfigureAwait(false));
                        }
                        catch (Exception caught) when (
                            caught is not (SiloStoreUnavailableException or SiloSpoolFullException) &&
                            caught is IOException or InvalidDataException)
                        {
                            context.SetFrozenAuxiliaryInputFailure(
                                caught is FileNotFoundException or DirectoryNotFoundException
                                    ? FrozenAuxiliaryInputFailure.Missing
                                    : FrozenAuxiliaryInputFailure.Altered);
                        }
                    }
                    if (persistence is not null && node.Step is IWindowCaptureProcessingGraphStep window &&
                        node.Dependencies.Count > 0 && graph.Nodes.FirstOrDefault(candidate =>
                            string.Equals(candidate.Id, node.Dependencies[0], StringComparison.OrdinalIgnoreCase)) is { OutputRole: { } sourceRole })
                    {
                        context.SetHistoricalInputs(item.Execution switch
                        {
                            // A live execution is created while its own raw capture is accepted, before the
                            // earlier captures of a trailing window have been processed, so its derived window
                            // is resolved and pinned here - inside the node attempt, so a resolution failure is
                            // recorded as this node's outcome - rather than at acceptance.
                            { ExecutionClass: ProcessingGraphExecutionClass.Live } live =>
                                await persistence.ResolveLiveExecutionInputsAsync(
                                    live, node.Id, RequireWindowDescriptor(rawCapture), cancellationToken)
                                    .ConfigureAwait(false),
                            { } archived => await persistence.ReadFrozenExecutionInputsAsync(
                                archived.ExecutionId, node.Id, cancellationToken).ConfigureAwait(false),
                            _ => await persistence.ReadRecentInputsAsync(
                                RequireWindowDescriptor(rawCapture),
                                node.Dependencies[0], sourceRole, window.MaximumInputCount, cancellationToken)
                                .ConfigureAwait(false)
                        });
                        // The effective window is the smaller of the node's size and the shared input bound, so a
                        // configuration cap is never reported as missing history.
                        var effectiveWindow = Math.Min(window.MaximumInputCount, persistence.MaximumWindowInputs);
                        var resolvedWindowCount = context.GetHistoricalInputs().Count + 1;
                        if (item.Execution is { ExecutionClass: ProcessingGraphExecutionClass.Live } &&
                            resolvedWindowCount < effectiveWindow)
                        {
                            logger.CaptureProcessingWindowShort(node.Id, resolvedWindowCount, effectiveWindow);
                        }
                    }
                    else if (persistence is not null && rawCapture is not null &&
                        node.Step is IWindowCaptureProcessingGraphStep rawWindow &&
                        context.Artifacts?.Raw is not null)
                    {
                        context.SetHistoricalInputs(item.Execution is not null
                            ? await persistence.ReadFrozenExecutionRawInputsAsync(
                                item.Execution.ExecutionId, node.Id, cancellationToken).ConfigureAwait(false)
                            : await persistence.ReadRecentRawInputsAsync(
                                rawCapture.Manifest.Descriptor,
                                rawWindow.MaximumInputCount,
                                cancellationToken).ConfigureAwait(false));
                    }
                    else
                    {
                        context.SetHistoricalInputs([]);
                    }
                    faultInjector?.Inject(CaptureProcessingFaultPoint.BeforeNodeExecution, node.Id);
                    await node.Step.ProcessAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception caught) when (
                    caught is not (PublishedSiloEvidenceException or SiloStoreUnavailableException or SiloSpoolFullException) &&
                    (!required || caught is not SiloConflictException))
                {
                    exception = caught;
                    logger.CaptureProcessingStepFailed(node.Id, context.Submission.CaptureStartedUtc, caught);
                }
                var duration = timeProvider.GetElapsedTime(startedTimestamp);
                var completedUtc = timeProvider.GetUtcNow();

                var outcomes = context.ProcessingOutcomes.Skip(outcomeStart).ToArray();
                var outcome = outcomes.LastOrDefault();
                if (exception is LocalReplayRunnerUnavailableException unavailable &&
                    item.Execution?.ExecutionClass == ProcessingGraphExecutionClass.Replay)
                {
                    const string unavailableReason = "processing.replay-runner-unavailable";
                    telemetry.RecordNode(
                        node,
                        DurableProcessingNodeStatus.RetryableFailure,
                        unavailableReason,
                        duration,
                        executionClass);
                    context.AddStepTelemetry(new CaptureProcessingStepTelemetry(
                        node.Id,
                        duration,
                        false,
                        unavailableReason));
                    return Finish(CaptureLaneHandlerResult.Wait(unavailableReason) with
                    {
                        DiscardExecutionAttempt = !unavailable.RequestAccepted
                    });
                }
                var (status, reason) = ResolveStatus(node, outcome, exception);
                if (!required && status == DurableProcessingNodeStatus.RetryableFailure && attempt >= maximumAttempts)
                {
                    status = DurableProcessingNodeStatus.TerminalFailure;
                    if (!RetryCenteredMeasurement(node))
                        reason = "processing.optional-exhausted";
                }
                if (!required && status == DurableProcessingNodeStatus.RetryableFailure &&
                    item.Execution?.ExecutionClass == ProcessingGraphExecutionClass.Live && !storagePolicyMismatch &&
                    !RetryCenteredMeasurement(node))
                {
                    status = DurableProcessingNodeStatus.TerminalFailure;
                    reason = "processing.optional-degraded";
                }
                var products = exception is null
                    ? outcomes.SelectMany(static value => value.Products).ToArray()
                    : [];
                if (node != measurement)
                    ObserveOutcome();
                if (persistence is not null && rawCapture is not null)
                {
                    if (status == DurableProcessingNodeStatus.Completed &&
                        node.Publication?.Persistence == CaptureProcessingPersistenceMode.MemoryOnly)
                    {
                        if (item.Execution?.AllowAutomaticPublication != false)
                        {
                            await persistence.DeleteOutputlessNodeAsync(
                                rawCapture.Manifest.Descriptor.Capture.CaptureId,
                                node.Id,
                                item.WorkId,
                                item.LeaseToken,
                                cancellationToken).ConfigureAwait(false);
                        }
                        if (item.Execution is not null)
                        {
                            await persistence.CompleteOutputlessExecutionNodeAsync(
                                item.Execution,
                                node,
                                status,
                                reason,
                                persistedAttempt,
                                completedUtc,
                                duration,
                                outcome?.Status,
                                context.CurrentExecutionRoute,
                                cancellationToken, rawCapture.Manifest, graph).ConfigureAwait(false);
                        }
                        if (item.Execution?.AllowAutomaticPublication != false &&
                            node.Step is IDurableCaptureProcessingPostCommit memoryOnlyCleanup)
                        {
                            var finished = await RunPostCommitCleanupAsync(
                                memoryOnlyCleanup, node, context, telemetry, logger, cancellationToken).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!finished)
                                return Finish(RetryOrWait("processing.post-commit-incomplete"));
                        }
                    }
                    else
                    {
                        try
                        {
                            await persistence.WriteNodeAsync(
                                rawCapture, node, status, reason, persistedAttempt,
                                startedUtc, completedUtc, duration,
                                outcome?.Status,
                                item.WorkId, item.LeaseToken,
                                products, context, item.Execution, cancellationToken, graph).ConfigureAwait(false);
                        }
                        catch (IOException caught) when (
                            node == measurement && status == DurableProcessingNodeStatus.Completed &&
                            products is [{ SchemaVersion: ExposureMeasurementProducts.SchemaVersion }] &&
                            rawCapture.Manifest.CenteredExposure is not null &&
                            item.Execution is { ExecutionClass: ProcessingGraphExecutionClass.Live, AllowAutomaticPublication: true } &&
                            caught is not (SiloStoreUnavailableException or SiloSpoolFullException or
                                FileSystemFaultException { Kind: FileSystemFaultKind.Containment }))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            // Only a successful fixed product's publication is retried here, not source reads,
                            // invalid immutable evidence, lost leases, or the SQLite node transaction.
                            logger.CaptureProcessingStepFailed(node.Id, context.Submission.CaptureStartedUtc, caught);
                            reason = ExposureMeasurementRunRead.PublicationIoReason;
                            status = attempt < maximumAttempts
                                ? DurableProcessingNodeStatus.RetryableFailure
                                : DurableProcessingNodeStatus.TerminalFailure;
                            var publicationOutcome = status == DurableProcessingNodeStatus.RetryableFailure
                                ? ProcessingOutcomeStatus.RetryableFailure
                                : ProcessingOutcomeStatus.TerminalFailure;
                            await persistence.CompleteOutputlessExecutionNodeAsync(item.Execution, node, status, reason,
                                persistedAttempt, timeProvider.GetUtcNow(), duration, publicationOutcome,
                                context.CurrentExecutionRoute, cancellationToken, rawCapture.Manifest, graph).ConfigureAwait(false);
                        }
                        if (item.Execution?.AllowAutomaticPublication != false &&
                            status == DurableProcessingNodeStatus.Completed &&
                            node.Step is IDurableCaptureProcessingPostCommit committed)
                        {
                            var finished = await RunPostCommitCleanupAsync(
                                committed, node, context, telemetry, logger, cancellationToken).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!finished)
                                return Finish(RetryOrWait("processing.post-commit-incomplete"));
                        }
                    }
                }
                if (node == measurement)
                    ObserveOutcome();
                statuses[node.Id] = status;
                if (required)
                {
                    if (status == DurableProcessingNodeStatus.RetryableFailure)
                    {
                        logger.CaptureProcessingNodeRetry(node.Id, reason ?? "processing.retryable");
                        return Finish(RetryOrWait(reason ?? "processing.retryable"));
                    }
                    if (status is DurableProcessingNodeStatus.TerminalFailure or DurableProcessingNodeStatus.Skipped)
                    {
                        logger.CaptureProcessingNodeTerminal(node.Id, reason ?? "processing.terminal");
                        return Finish(CaptureLaneHandlerResult.Terminal(reason ?? "processing.terminal"));
                    }
                }
                else if (status == DurableProcessingNodeStatus.RetryableFailure)
                {
                    if (storagePolicyMismatch)
                        return Finish(RetryOrWait(reason ?? "processing.retryable"));
                    deferredRetryReason ??= reason ?? "processing.retryable";
                }
                else if (storagePolicyMismatch && status is
                    (DurableProcessingNodeStatus.TerminalFailure or DurableProcessingNodeStatus.Skipped))
                {
                    return AbandonStorageMismatch(CaptureStoragePolicy.SceneUnavailableLaneReason);
                }

                void ObserveOutcome()
                {
                    // The fixed product must not reach a dependent node before the durable commit.
                    if (node != measurement || status == DurableProcessingNodeStatus.Completed)
                    {
                        foreach (var product in products)
                            context.RegisterProcessingProduct(product);
                    }
                    telemetry.RecordNode(node, status, reason, duration, executionClass);
                    if (logger.IsEnabled(LogLevel.Debug))
                        logger.CaptureProcessingNodeOutcome(node.Id, status.ToString());
                    nodeActivity?.SetStatus(
                        status == DurableProcessingNodeStatus.Completed ? ActivityStatusCode.Ok : ActivityStatusCode.Error, reason);
                    context.AddStepTelemetry(new CaptureProcessingStepTelemetry(
                        node.Id, duration, status == DurableProcessingNodeStatus.Completed, reason));
                }
            }
            if (storagePolicyMismatch)
            {
                return AbandonStorageMismatch(CaptureStoragePolicy.LiveMismatchLaneReason);
            }
            return Finish(deferredRetryReason is null
                ? CaptureLaneHandlerResult.Success
                : RetryOrWait(deferredRetryReason));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!graphFinished)
            {
                Finish(cancellationDisposition?.Invoke() ?? CaptureLaneHandlerResult.Retry("processing.cancelled"));
            }
            throw;
        }
        catch (ProcessingPlanSupersededException)
        {
            if (!graphFinished)
            {
                Finish(CaptureLaneHandlerResult.Abandon(ProcessingPlanSupersededException.LaneReason));
            }
            throw;
        }
        catch (Exception exception) when (exception is SiloStoreUnavailableException or SiloSpoolFullException)
        {
            // Both live and replay durable work can wait for Silo without spending its failure budget.
            var reason = exception is SiloSpoolFullException
                ? CaptureLaneHandlerResult.SiloStagingPressureReason
                : CaptureLaneHandlerResult.SiloUnavailableReason;
            return Finish(item.RawCapture is not null
                ? CaptureLaneHandlerResult.Wait(reason)
                : CaptureLaneHandlerResult.Retry(reason));
        }
        catch (SiloConflictException exception)
        {
            logger.CaptureProcessingStepFailed("Silo", item.Submission.CaptureStartedUtc, exception);
            return Finish(CaptureLaneHandlerResult.Terminal(exception.Code));
        }
        catch
        {
            if (!graphFinished)
            {
                Finish(CaptureLaneHandlerResult.Terminal("processing.unhandled"));
            }
            throw;
        }
    }

    // Abandonment is reserved for intact evidence: damaged raw payload must still quarantine, and a replay checks
    // every frozen historical input too, so damage anywhere fails as it would under a current plan.
    private static async ValueTask EnsureEvidenceIntactAsync(
        CaptureProcessingContext context,
        CaptureProcessingPersistence? persistence,
        ProcessingExecutionContext? execution,
        CancellationToken cancellationToken)
    {
        await context.EnsureRawFrameAsync(cancellationToken).ConfigureAwait(false);
        if (persistence is not null && execution is { ExecutionClass: ProcessingGraphExecutionClass.Replay })
        {
            await persistence.EnsureFrozenExecutionRawInputsIntactAsync(execution.ExecutionId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static ReconstructionDescriptor RequireWindowDescriptor(RawCaptureReceipt? rawCapture)
        => rawCapture?.Manifest.Descriptor
            ?? throw new InvalidOperationException(
                "A durable processing window requires the committed raw capture descriptor.");

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Post-commit failures retain the completed node. Callbacks that publish durable evidence request retry.")]
    private static async ValueTask<bool> RunPostCommitCleanupAsync(
        IDurableCaptureProcessingPostCommit cleanup,
        CaptureProcessingGraphNode node,
        CaptureProcessingContext context,
        CaptureProcessingTelemetry telemetry,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await cleanup.OnCommittedAsync(
                new CaptureDescriptorProcessingContext(context), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (
            !cleanup.RequiresSuccessfulCommitCallback ||
            exception is not (SiloStoreUnavailableException or SiloSpoolFullException or SiloConflictException))
        {
            var reason = exception is OperationCanceledException ? "cancelled" : "failed";
            telemetry.RecordPostCommitCleanupFailure(node, reason);
            logger.CaptureProcessingPostCommitCleanupFailed(node.Id, exception);
            return !cleanup.RequiresSuccessfulCommitCallback;
        }
    }

    private static (DurableProcessingNodeStatus Status, string? Reason) ResolveStatus(
        CaptureProcessingGraphNode node,
        ProcessingOutcome? outcome,
        Exception? exception)
    {
        if (exception is not null)
        {
            return (DurableProcessingNodeStatus.RetryableFailure, "processing.step-exception");
        }
        if (outcome is not null)
        {
            return outcome.Status switch
            {
                ProcessingOutcomeStatus.Produced => (DurableProcessingNodeStatus.Completed, null),
                ProcessingOutcomeStatus.Skipped => (DurableProcessingNodeStatus.Skipped, outcome.ReasonCode),
                ProcessingOutcomeStatus.RetryableFailure => (DurableProcessingNodeStatus.RetryableFailure, outcome.ReasonCode),
                ProcessingOutcomeStatus.TerminalFailure => (DurableProcessingNodeStatus.TerminalFailure, outcome.ReasonCode),
                _ => throw new ArgumentOutOfRangeException(nameof(outcome))
            };
        }
        return node.RecipeName is null
            ? (DurableProcessingNodeStatus.Completed, null)
            : (DurableProcessingNodeStatus.Skipped, ProcessingReasonCodes.MissingInput);
    }

    private static CaptureLaneHandlerResult RetryOrWait(string reason)
        => string.Equals(reason, ProcessingReasonCodes.EnvironmentAssociationPending, StringComparison.Ordinal)
            ? CaptureLaneHandlerResult.Wait(reason)
            : CaptureLaneHandlerResult.Retry(reason);

    private static async ValueTask<CaptureProcessingContext> CreateContextAsync(
        FrameProcessingItem item,
        CancellationToken cancellationToken,
        SiloArtifactStorage? silo = null)
    {
        var submission = item.Submission;
        var rawCapture = item.RawCapture;
        if (rawCapture is { } receipt)
        {
            var descriptor = receipt.Manifest.Descriptor;
            var replay = item.Execution?.ExecutionClass == ProcessingGraphExecutionClass.Replay;
            var storage = silo ?? throw new InvalidOperationException("Durable capture processing requires Silo raw evidence.");
            var sidecarRead = storage.ReadRawEvidenceAsync(descriptor.Artifact.ArtifactId, receipt.CommittedManifestSha256,
                allowStaged: !replay, cancellationToken);
            var sidecar = (replay ? await sidecarRead.ConfigureAwait(false) : await ReadSiloLiveEvidenceAsync(sidecarRead).ConfigureAwait(false))
                ?? throw new FileNotFoundException("The raw evidence has no settled Silo publication or admission stage.");
            var parsed = CaptureContractJson.ParseManifest(sidecar);
            if (!parsed.IsValid || parsed.Document?.Manifest is not { } persistedManifest)
            {
                throw new InvalidDataException($"Committed raw sidecar could not be parsed ({parsed.Validation.ReasonCode}).");
            }
            if (!string.Equals(
                    CaptureContractJson.ComputeManifestSha256(sidecar),
                    receipt.CommittedManifestSha256,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("Committed raw sidecar differs from the journaled manifest.");
            }
            receipt = receipt with { Manifest = persistedManifest };
            rawCapture = receipt;
            async ValueTask<CaptureResult> LoadRawFrameAsync(CancellationToken token)
            {
                var payload = (replay
                    ? await storage.ReadRawAsync(receipt.Manifest.Descriptor, token).ConfigureAwait(false)
                    : await ReadSiloLiveEvidenceAsync(storage.ReadLiveRawAsync(receipt.Manifest.Descriptor, token)).ConfigureAwait(false))
                    ?? throw new FileNotFoundException("The raw frame has no settled Silo publication or admission stage.");
                var reconstruction = FrameReconstructor.TryReconstruct(receipt.Manifest.Descriptor, payload, out var frame);
                if (!reconstruction.IsValid || frame is null)
                {
                    throw new InvalidDataException($"Committed raw evidence could not be reconstructed ({reconstruction.ReasonCode}).");
                }
                if (receipt.Manifest.Scene is not null)
                {
                    frame = frame with { Metadata = frame.Metadata with { Scene = receipt.Manifest.Scene } };
                }
                var artifact = new FrameArtifact(
                    receipt.Manifest.Descriptor.Artifact.ArtifactId,
                    FrameArtifactRole.Raw,
                    frame,
                    recipeVersion: ProcessingIdentity.CreateRecipeIdentity(
                        receipt.Manifest.Descriptor.Artifact.Recipe).IdentitySha256);
                return submission.Result with { Frame = frame, Artifacts = new FrameArtifactSet(artifact) };
            }
            submission = submission with { Result = submission.Result with { Frame = null, Artifacts = null } };
            return new CaptureProcessingContext(
                item.Config, submission, rawCapture, LoadRawFrameAsync, item.Execution);
        }
        return new CaptureProcessingContext(item.Config, submission, rawCapture, null, item.Execution);
    }

    private static async ValueTask<byte[]?> ReadSiloLiveEvidenceAsync(ValueTask<byte[]?> read)
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or InvalidDataException)
        {
            // The storage reader returns null for missing staging. These failures came from
            // resolving or verifying a published exact version, even if P4 followed the claim.
            throw new PublishedSiloEvidenceException(exception);
        }
    }
}

[SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "A published evidence failure always wraps the original exact-version read failure.")]
internal sealed class PublishedSiloEvidenceException(Exception innerException)
    : IOException("The published Silo raw evidence was missing or invalid.", innerException);
