using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Concurrency;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;

internal sealed class StandardCaptureLaneHandler(
    ICaptureProcessingPipelineFactory pipelineFactory,
    CaptureProcessingPersistence? processingPersistence,
    CaptureProcessingTelemetry processingTelemetry,
    ILogger<StandardCaptureLaneHandler> logger,
    IRawCaptureIngress rawCaptureIngress,
    IOptions<CameraAgentHostOptions>? hostOptions = null,
    ICaptureProcessingFaultInjector? faultInjector = null,
    TimeProvider? timeProvider = null,
    ProcessingGraphOperationsCoordinator? graphOperations = null) : ICaptureLaneHandler, IDisposable
{
    private readonly ICaptureProcessingPipelineFactory _pipelineFactory = pipelineFactory;
    private readonly CaptureProcessingPersistence? _processingPersistence = processingPersistence;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The telemetry singleton is owned and disposed by the dependency injection container.")]
    private readonly CaptureProcessingTelemetry _processingTelemetry = processingTelemetry;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger<StandardCaptureLaneHandler> _logger = logger;
    private readonly IRawIngressRecoveryControl? _rawIngressControl = rawCaptureIngress as IRawIngressRecoveryControl;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The dependency injection container owns the graph coordinator.")]
    private readonly ProcessingGraphOperationsCoordinator? _graphOperations = graphOperations;
    private readonly int _maximumAttempts = hostOptions?.Value.CaptureDistribution.MaximumAttempts ?? 5;
    private readonly ICaptureProcessingFaultInjector _faultInjector =
        faultInjector ?? NullCaptureProcessingFaultInjector.Instance;
    private readonly object _pipelineGate = new();
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "Dispose closes the gate, and the last admitted capture disposes it.")]
    private readonly DrainingGate _executionGate = new(nameof(StandardCaptureLaneHandler));
    private CaptureProcessingGraph? _graph;
    private string? _pipelineKey;
    private bool _ownsProcessingTelemetry;

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The compatibility constructor transfers telemetry ownership to this disposable handler.")]
    internal StandardCaptureLaneHandler(
        ICaptureProcessingPipelineFactory pipelineFactory,
        ILogger<StandardCaptureLaneHandler> logger,
        IRawCaptureIngress rawCaptureIngress)
        : this(pipelineFactory, null, new CaptureProcessingTelemetry(), logger, rawCaptureIngress, null, null)
    {
        _ownsProcessingTelemetry = true;
    }

    public string Lane => "standard";

    public ValueTask<CaptureLaneHandlerResult> HandleAsync(
        CaptureLaneHandlerContext context,
        CancellationToken cancellationToken)
        => ProcessAsync(
            new FrameProcessingItem(
                context.Configuration,
                context.Submission,
                context.RawCapture,
                context.WorkId,
                context.LeaseToken,
                context.Execution),
            context.Attempt,
            cancellationToken);

    internal ValueTask<CaptureLaneHandlerResult> ProcessEphemeralAsync(
        HVO.SkyMonitor.AgentCore.CameraModuleConfig configuration,
        HVO.SkyMonitor.AgentCore.CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
        => ProcessAsync(new FrameProcessingItem(configuration, submission), 1, cancellationToken);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The optional deadline source is owned and disposed by the using declaration.")]
    private async ValueTask<CaptureLaneHandlerResult> ProcessAsync(
        FrameProcessingItem item,
        int attempt,
        CancellationToken cancellationToken)
    {
        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var deadlineCancellation = CreateDeadlineCancellation(item.Execution?.DeadlineUtc);
            using var processingCancellation = deadlineCancellation is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, deadlineCancellation.Token);
            var processingToken = processingCancellation?.Token ?? cancellationToken;
            var pipelineKey = item.Execution?.LocalPlanIdentitySha256 ?? ComputePipelineKey(item.Config);
            CaptureProcessingGraph graph;
            lock (_pipelineGate)
            {
                if (_graph is null || !string.Equals(_pipelineKey, pipelineKey, StringComparison.Ordinal))
                {
                    _graph?.DisposeSteps();
                    _graph = _pipelineFactory.CreateRetainedGraph(item.Config);
                    foreach (var node in _graph.Nodes)
                    {
                        if (node.Step is MeasuredAstrometryCaptureProcessingStep { HasCrossedSceneDependencies: true })
                            _logger.CaptureAstrometryCrossedSceneDependencies(node.Id, item.Execution?.GraphRevisionId);
                    }
                    _pipelineKey = pipelineKey;
                }
                graph = _graph;
            }
            CaptureLaneHandlerResult result;
            try
            {
                result = await FrameProcessingWorker.ProcessGraphItemAsync(
                    item,
                    graph,
                    item.RawCapture is null ? null : _processingPersistence,
                    _processingTelemetry,
                    attempt,
                    _logger,
                    processingToken,
                    _maximumAttempts,
                    timeProvider: _timeProvider,
                    faultInjector: _faultInjector,
                    ensureLiveStoragePolicy: _graphOperations is { } operations
                        ? token => operations.EnsureLiveStoragePolicyAsync(item.Config, token)
                        : null).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                deadlineCancellation?.IsCancellationRequested == true &&
                !cancellationToken.IsCancellationRequested)
            {
                result = CaptureLaneHandlerResult.Retry("processing.live-deadline");
            }
            catch (ProcessingPlanSupersededException exception)
            {
                // The raw evidence is intact; only the plan it was accepted under is gone. Abandoning the row keeps
                // the ordered lane and ingress moving, and preserves the raw for archived replay.
                _logger.CaptureProcessingPlanSuperseded(item.Execution?.GraphRevisionId, exception.Message);
                result = CaptureLaneHandlerResult.Abandon(ProcessingPlanSupersededException.LaneReason);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _rawIngressControl?.InvalidateEvidence();
                result = CaptureLaneHandlerResult.Terminal("evidence-unavailable") with
                {
                    PublishedSiloEvidenceFailed = exception is PublishedSiloEvidenceException
                };
            }
            return result;
        }
        finally
        {
            _executionGate.Release();
        }
    }

    private CancellationTokenSource? CreateDeadlineCancellation(DateTimeOffset? deadlineUtc)
    {
        if (deadlineUtc is null)
        {
            return null;
        }
        var remaining = deadlineUtc.Value - _timeProvider.GetUtcNow();
        if (remaining > TimeSpan.Zero)
        {
            return new CancellationTokenSource(remaining, _timeProvider);
        }
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        return cancellation;
    }

    internal static string ComputePipelineKey(CameraModuleConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(configuration.Pipeline)));
    }

    // A lane worker can outlive its shutdown deadline. The graph steps and any owned telemetry stay usable until
    // the last admitted capture leaves.
    public void Dispose() => _executionGate.Close(DisposeDrained);

    private void DisposeDrained()
    {
        _graph?.DisposeSteps();
        if (_ownsProcessingTelemetry)
        {
            _processingTelemetry.Dispose();
        }
    }
}
