using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Distribution")]
public sealed class StandardCaptureLaneHandlerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// #2581: the lane worker outlives its shutdown deadline, so the container disposes the handler while one
    /// capture is running and another is waiting.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposalDrainsAdmittedCapturesBeforeItDisposesTheirStepsAsync(bool cancelActive)
    {
        using var step = new BlockingStep();
        using var cancellation = new CancellationTokenSource();
        var handler = new StandardCaptureLaneHandler(
            new FixedPipelineFactory(step), NullLogger<StandardCaptureLaneHandler>.Instance, new StubIngress());
        var (configuration, submission) = CreateWork();
        Task<CaptureLaneHandlerResult> Process(CancellationToken token)
            => handler.ProcessEphemeralAsync(configuration, submission, token).AsTask();

        var active = Process(cancellation.Token);
        Task<CaptureLaneHandlerResult> queued;
        int disposalsWhileRunning;
        try
        {
            await step.Entered.Task.WaitAsync(Timeout).ConfigureAwait(false);
            queued = Process(CancellationToken.None);
            Assert.IsFalse(queued.IsCompleted);

            handler.Dispose();
            handler.Dispose();

            disposalsWhileRunning = step.Disposals;
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => Process(CancellationToken.None)).ConfigureAwait(false);
            if (cancelActive) await cancellation.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            step.Release.TrySetResult();
        }

        if (cancelActive)
            await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Timeout)).ConfigureAwait(false);
        else
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await active.WaitAsync(Timeout).ConfigureAwait(false)).Outcome);
        Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await queued.WaitAsync(Timeout).ConfigureAwait(false)).Outcome);
        Assert.AreEqual(0, disposalsWhileRunning, "A running capture must keep its steps.");
        Assert.AreEqual(2, step.Runs);
        Assert.AreEqual(0, step.RunsAfterDisposal);
        Assert.AreEqual(1, step.Disposals, "The last admitted capture disposes the steps once.");

        // The distributor releases the lease for a canceled capture. A disposal error would record a failed attempt.
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Process(stopped.Token)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task IdleDisposalDisposesTheRetainedStepsOnceAsync()
    {
        using var step = new BlockingStep();
        step.Release.SetResult();
        var handler = new StandardCaptureLaneHandler(
            new FixedPipelineFactory(step), NullLogger<StandardCaptureLaneHandler>.Instance, new StubIngress());
        var (configuration, submission) = CreateWork();
        await handler.ProcessEphemeralAsync(configuration, submission, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(0, step.Disposals);

        handler.Dispose();
        handler.Dispose();

        Assert.AreEqual(1, step.Disposals);
    }

    private static (CameraModuleConfig Configuration, CaptureLoopSubmission Submission) CreateWork()
    {
        var configuration = new CameraModuleConfig(
            new ObservatoryLocation(0, 0, 0, "UTC"), new CameraModuleDescriptor("Test"),
            new CameraRigConfig(
                new SensorProfile("Test", 1, 1, 1, SensorColorMode.Mono, CameraPixelFormat.Mono8),
                new OpticsProfile("EquidistantFisheye", 0, 180, 0), new RigOrientation(90, 0, 0),
                new PipelineExposureProfile(
                    TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 0, 0)),
            CapturePipelineConfig.Empty);
        var request = new CaptureRequest(DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), CaptureMode.Still);
        var result = new CaptureResult(
            null, new CaptureSetpoint(TimeSpan.FromSeconds(1), 0, null, null), TimeSpan.Zero, CaptureMode.Still, false);
        return (configuration,
            new CaptureLoopSubmission(request, result, request.RequestedStartUtc, request.TargetInterval, TimeSpan.Zero));
    }

    private sealed class FixedPipelineFactory(ICaptureProcessingStep step) : ICaptureProcessingPipelineFactory
    {
        public CaptureProcessingGraph CreateGraph(CameraModuleConfig config)
            => new([new CaptureProcessingGraphNode("blocking", step, [], true, null, null, null, new string('B', 64))]);

        public CaptureProcessingPlanPreview PreviewPlan(CameraModuleConfig config) => throw new NotSupportedException();
    }

    private sealed class BlockingStep : ICaptureProcessingStep, IDisposable
    {
        private int _runs;
        private int _runsAfterDisposal;
        private int _disposals;

        public string Name => "blocking";

        public int Order => 0;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Runs => Volatile.Read(ref _runs);

        public int RunsAfterDisposal => Volatile.Read(ref _runsAfterDisposal);

        public int Disposals => Volatile.Read(ref _disposals);

        public async ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            if (Disposals != 0) Interlocked.Increment(ref _runsAfterDisposal);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }

    private sealed class StubIngress : IRawCaptureIngress
    {
        public ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<RawCaptureReceipt?> AcceptAsync(CameraModuleConfig configuration, CaptureLoopSubmission submission,
            CancellationToken cancellationToken) => ValueTask.FromResult<RawCaptureReceipt?>(null);
    }
}
