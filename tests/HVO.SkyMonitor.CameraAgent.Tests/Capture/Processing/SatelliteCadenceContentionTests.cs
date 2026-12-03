using System.Net;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceContentionFixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
[DoNotParallelize]
public sealed class SatelliteCadenceContentionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ColdFramePublishesUnavailableWhileRefreshIsHeldAndFreshFrameUsesInstalledSnapshot()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-cold-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch);
            var cameraClock = new ExposureTestTimeProvider(Epoch, autoAdvance: true);
            var csv = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "orbital", "csv-omm-v1", "source.csv"), token)
                .ConfigureAwait(false);
            using var transport = new HeldTransport(HttpStatusCode.OK, csv);
            var host = Open(root.FullName, clock, input, transport);
            await using var hostDisposal = host.ConfigureAwait(false);
            await host.InitializeAsync(Profile(input, fullFrame: false, presentation: false), token).ConfigureAwait(false);
            var camera = await host.OpenCameraAsync(cameraClock, token).ConfigureAwait(false);
            await using var cameraDisposal = camera.ConfigureAwait(false);
            Assert.IsNull((await host.ReadOrbitalStatusAsync(token).ConfigureAwait(false)).Manifest);
            var refresh = host.Get<OrbitalElementsRefreshJob>().ExecuteAsync("cold-cadence", OrbitalAttemptTrigger.Scheduled, Epoch, token).AsTask();
            try
            {
                await transport.Gate.Entered.Task.WaitAsync(token).ConfigureAwait(false);
                clock.Advance(Shutter);
                var cold = await host.CaptureAsync(camera, Epoch, token).ConfigureAwait(false);
                var coldStatus = await PublishAsync(host, cold, token).ConfigureAwait(false);
                Assert.AreEqual("Unavailable", coldStatus.Status);
                Assert.AreEqual("NoActiveSnapshot", coldStatus.Reason);
                Assert.IsFalse(coldStatus.Renderable);
                Assert.AreEqual(0, coldStatus.TrackCount);
                var coldLayer = await ReadLayerAsync(host, cold, token).ConfigureAwait(false);
                Assert.IsEmpty(coldLayer.Segments);
                Assert.AreEqual(new OrbitalUtcInterval(cold.Timing.ExposureStartedUtc, cold.Timing.ExposureEndedUtc), coldStatus.Exposure);
                Assert.IsFalse(refresh.IsCompleted, "Cold publication must finish while the provider response is still held.");
                Assert.IsNull((await host.ReadOrbitalStatusAsync(token).ConfigureAwait(false)).Manifest);

                transport.Gate.Release();
                var activation = await refresh.ConfigureAwait(false);
                StringAssert.StartsWith(activation.Detail, OrbitalElementsRefreshJob.ActivatedReasonCode, StringComparison.Ordinal);
                Assert.AreEqual(1, transport.Calls);
                var installed = await host.ReadOrbitalStatusAsync(token).ConfigureAwait(false);
                Assert.IsNotNull(installed.Manifest);
                Assert.AreEqual(installed.Status.CurrentManifestSha256, installed.Manifest.ManifestSha256);

                clock.Advance(Cadence);
                cameraClock.Advance(Cadence - Shutter);
                var warm = await host.CaptureAsync(camera, Epoch + Cadence, token).ConfigureAwait(false);
                Assert.AreEqual(Cadence, warm.Timing.ExposureStartedUtc - cold.Timing.ExposureStartedUtc);
                var warmStatus = await PublishAsync(host, warm, token).ConfigureAwait(false);
                AssertCompactPrediction(warmStatus);
                Assert.IsEmpty((await ReadLayerAsync(host, warm, token).ConfigureAwait(false)).Segments);
                var store = host.Get<SqliteCaptureProcessingStore>();
                var node = await store.ReadNodeAsync(warm.CaptureId, TracksNode, token).ConfigureAwait(false);
                var evidence = node!.Outputs.Single(output => output.ProductSchemaVersion == CaptureSatelliteProducts.InputSchema);
                var bytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(host.Services, evidence.ArtifactId, token).ConfigureAwait(false);
                var frozen = CaptureSatelliteProducts.ParseInput(bytes);
                Assert.AreEqual(installed.Manifest.ManifestSha256, CaptureSatelliteProducts.ReadSnapshotManifest(frozen)?.ManifestSha256);
                Assert.AreEqual(warm.RawId, frozen.Descriptor.Artifact.ArtifactId);
                AssertSameStatus(coldStatus, await ReadStatusAsync(host, cold, token).ConfigureAwait(false));
                await host.AssertExactRawAsync(cold, token).ConfigureAwait(false);
                await host.AssertExactRawAsync(warm, token).ConfigureAwait(false);
                TestContext.WriteLine($"Cold={coldStatus.Status}/{coldStatus.Reason}; warm={warmStatus.Status}/{warmStatus.Reason}; tracks={warmStatus.TrackCount}.");
            }
            finally
            {
                transport.Gate.Release();
                try { await refresh.ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task CancelledShutterPredictionAndPlanningLeaveRawAndFrozenStatusRestartReadable()
    {
        using var deadline = Deadline();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-restart-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch);
            var profile = Profile(input, fullFrame: false, presentation: false);
            var firstBucket = new SiloInfrastructureFixture.Bucket();
            var planGate = new Gate();
            var fitGate = new Gate();
            var predictGate = new Gate();
            var shutterClock = new ExposureTestTimeProvider(Epoch + Cadence + Cadence);
            var cameraClock = new ExposureTestTimeProvider(Epoch, autoAdvance: true);
            var versionSnapshot = Path.Combine(root.FullName, SiloInfrastructureFixture.VersionSnapshotFileName);
            Captured published;
            Captured interrupted;
            CaptureSatelliteStatusV1 original;
            Guid executionId;
            {
                var first = Open(root.FullName, clock, input,
                    readSnapshot: reader => new SnapshotProbe(reader, predictGate), bucket: firstBucket,
                    planning: new GatedPlanning(clock, planGate));
                await using var firstDisposal = first.ConfigureAwait(false);
                await first.InitializeAsync(profile, token).ConfigureAwait(false);
                await first.SeedSnapshotAsync(input, token).ConfigureAwait(false);
                var camera = await first.OpenCameraAsync(cameraClock, token).ConfigureAwait(false);
                await using var cameraDisposal = camera.ConfigureAwait(false);
                var shutter = await first.OpenCameraAsync(shutterClock, token).ConfigureAwait(false);
                await using var shutterDisposal = shutter.ConfigureAwait(false);
                using var fit = await SatelliteCadenceFit.CreateAsync(fitGate, token).ConfigureAwait(false);
                var planner = first.Get<ICameraAgentSatellitePlanner>();
                var request = await first.SearchRequestAsync(0, token).ConfigureAwait(false);
                var search = planner.SearchAsync(request, cancellation.Token).AsTask();
                var calibration = fit.RunAsync(cancellation.Token);
                Task? prediction = null;
                Task<CaptureResult>? exposure = null;
                try
                {
                    await Task.WhenAll(planGate.Entered.Task, fitGate.Entered.Task).WaitAsync(token).ConfigureAwait(false);
                    Assert.AreEqual(CameraAgentSatellitePlanningOutcome.Busy,
                        (await planner.SearchAsync(request, token).ConfigureAwait(false)).Outcome);
                    clock.Advance(Shutter);
                    published = await first.CaptureAsync(camera, Epoch, token).ConfigureAwait(false);
                    var snapshot = (SnapshotProbe)first.Get<IOrbitalSnapshotReader>();
                    original = await PublishAsync(first, published, token).ConfigureAwait(false);
                    AssertCompactPrediction(original);
                    Assert.IsFalse(search.IsCompleted, "Capture and prediction must finish while pass search is held.");
                    Assert.IsFalse(calibration.IsCompleted, "Capture and prediction must finish while full calibration is held.");
                    await first.AssertExactRawAsync(published, token).ConfigureAwait(false);

                    clock.Advance(Cadence);
                    cameraClock.Advance(Cadence - Shutter);
                    interrupted = await first.CaptureAsync(camera, Epoch + Cadence, token).ConfigureAwait(false);
                    var lease = await first.ClaimAsync("standard", token).ConfigureAwait(false);
                    Assert.IsNotNull(lease);
                    Assert.AreEqual(interrupted.CaptureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
                    executionId = lease.Context.Execution!.ExecutionId;
                    snapshot.HoldExact = true;
                    prediction = first.ProcessAsync(lease, cancellation.Token);
                    exposure = shutter.CaptureAsync(Request(Epoch + Cadence + Cadence), cancellation.Token);
                    await Task.WhenAll(predictGate.Entered.Task, shutterClock.TimerCreated.Task).WaitAsync(token).ConfigureAwait(false);

                    await cancellation.CancelAsync().ConfigureAwait(false);
                    await Assert.ThrowsAsync<OperationCanceledException>(() => prediction).ConfigureAwait(false);
                    await Assert.ThrowsAsync<OperationCanceledException>(() => exposure).ConfigureAwait(false);
                    await Assert.ThrowsAsync<OperationCanceledException>(() => search).ConfigureAwait(false);
                    await Assert.ThrowsAsync<OperationCanceledException>(() => calibration).ConfigureAwait(false);
                    Assert.AreEqual(0, shutterClock.ActiveTimers);
                    planGate.Release();
                    var recoveredSearch = await planner.SearchAsync(request with { StartUtc = request.StartUtc.AddSeconds(1) }, token)
                        .ConfigureAwait(false);
                    Assert.AreEqual(CameraAgentSatellitePlanningOutcome.Ready, recoveredSearch.Outcome);
                    Assert.IsTrue(recoveredSearch.Value!.Prediction.PropagationEvaluations > 0);
                    var store = first.Get<SqliteCaptureProcessingStore>();
                    var canceledNode = await store.ReadExecutionNodeAsync(executionId, interrupted.CaptureId, TracksNode, token).ConfigureAwait(false);
                    Assert.IsFalse(canceledNode?.Outputs.Count > 0, "Cancellation must leave no complete prediction.");
                    Assert.IsNull(await ReadStatusAsync(first, interrupted, token).ConfigureAwait(false));
                    var canceledLayer = await store.ReadExecutionNodeAsync(executionId, interrupted.CaptureId, LayerNode, token)
                        .ConfigureAwait(false);
                    Assert.IsFalse(canceledLayer?.Outputs.Count > 0, "Cancellation must not publish a satellite layer.");
                    Assert.IsTrue(File.Exists(interrupted.Receipt.StoredFrame.AbsolutePath), "Unpublished raw staging must survive cancellation.");
                    await File.WriteAllBytesAsync(versionSnapshot, first.Objects.ExportVersions(), token).ConfigureAwait(false);
                }
                finally
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    planGate.Release();
                    fitGate.Release();
                    predictGate.Release();
                    try
                    {
                        await Task.WhenAll(search, calibration, prediction ?? Task.CompletedTask, exposure ?? Task.CompletedTask)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                }
            }

            // Lease expiry uses the runtime clock. A new object adapter is restored from exact version bytes on disk.
            clock.Advance(TimeSpan.FromSeconds(121));
            var reopenedBucket = new SiloInfrastructureFixture.Bucket(firstBucket.Instance);
            reopenedBucket.Store.ImportVersions(await File.ReadAllBytesAsync(versionSnapshot, token).ConfigureAwait(false));
            var restarted = Open(root.FullName, clock, input, bucket: reopenedBucket,
                readSnapshot: reader => new SnapshotProbe(reader, new Gate()));
            await using var restartedDisposal = restarted.ConfigureAwait(false);
            await restarted.InitializeAsync(profile, token).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(restarted.Services, token).ConfigureAwait(false);
            await restarted.AssertExactRawAsync(interrupted, token).ConfigureAwait(false);
            await restarted.AssertExactRawAsync(published, token).ConfigureAwait(false);
            AssertSameStatus(original, await ReadStatusAsync(restarted, published, token).ConfigureAwait(false));

            var reclaimed = await restarted.ClaimAsync("standard", token).ConfigureAwait(false);
            Assert.IsNotNull(reclaimed);
            Assert.AreEqual(executionId, reclaimed.Context.Execution!.ExecutionId);
            Assert.AreEqual(interrupted.RawId, reclaimed.Context.RawCapture.Manifest.Descriptor.Artifact.ArtifactId);
            Assert.AreEqual(2, reclaimed.Attempt);
            await restarted.ProcessAsync(reclaimed, token).ConfigureAwait(false);
            AssertCompactPrediction((await ReadStatusAsync(restarted, interrupted, token).ConfigureAwait(false))!);

            var newCameraClock = new ExposureTestTimeProvider(clock.GetUtcNow(), autoAdvance: true);
            var resumedCamera = await restarted.OpenCameraAsync(newCameraClock, token).ConfigureAwait(false);
            await using var resumedCameraDisposal = resumedCamera.ConfigureAwait(false);
            var resumedStart = clock.GetUtcNow();
            clock.Advance(Shutter);
            var resumed = await restarted.CaptureAsync(resumedCamera, resumedStart, token).ConfigureAwait(false);
            Assert.AreEqual(interrupted.Receipt.Manifest.Descriptor.Capture.CaptureSequence + 1,
                resumed.Receipt.Manifest.Descriptor.Capture.CaptureSequence);
            await PublishAsync(restarted, resumed, token).ConfigureAwait(false);
            await restarted.AssertExactRawAsync(resumed, token).ConfigureAwait(false);
            var replaySnapshot = (SnapshotProbe)restarted.Get<IOrbitalSnapshotReader>();
            replaySnapshot.RejectCurrent = true;
            await AssertReplayAsync(restarted, published, replaySnapshot, token).ConfigureAwait(false);
            TestContext.WriteLine($"Cancelled shutter, prediction, future-pass search and fit input. Reclaimed attempt {reclaimed.Attempt}; exact raw readback 3/3 and retained replay 1/1.");
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task SlowTransientConsumerBoundsBacklogAndPreservesEveryRawAndExplicitMiss()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-pressure-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch);
            var cameraClock = new ExposureTestTimeProvider(Epoch, autoAdvance: true);
            var host = Open(root.FullName, clock, input);
            await using var hostDisposal = host.ConfigureAwait(false);
            await host.InitializeAsync(Profile(input, fullFrame: false, presentation: false), token).ConfigureAwait(false);
            await host.SeedSnapshotAsync(input, token).ConfigureAwait(false);
            var camera = await host.OpenCameraAsync(cameraClock, token).ConfigureAwait(false);
            await using var cameraDisposal = camera.ConfigureAwait(false);
            var frames = new List<Captured>();
            const int arrivals = 7;
            for (var index = 0; index < arrivals; index++)
            {
                clock.Advance(index == 0 ? Shutter : Cadence);
                if (index != 0) cameraClock.Advance(Cadence - Shutter);
                var frame = await host.CaptureAsync(camera, Epoch + index * Cadence, token).ConfigureAwait(false);
                if (index != 0) Assert.AreEqual(Cadence, frame.Timing.ExposureStartedUtc - frames[^1].Timing.ExposureStartedUtc);
                frames.Add(frame);
                var transient = await host.ReadTransientDispositionAsync(frame.CaptureId, token).ConfigureAwait(false);
                var expected = index < OptionalLaneLimit ? new LaneDisposition("pending", null) : new("abandoned", "optional-pressure");
                Assert.AreEqual(expected, transient);
                var backlog = (await host.Ingress.ReadBacklogsAsync(token).ConfigureAwait(false)).Single(lane => lane.Lane == "transient");
                Assert.AreEqual((long)Math.Min(index + 1, OptionalLaneLimit), backlog.PendingCount);
                Assert.AreEqual(backlog.PendingCount * frame.Receipt.Manifest.Descriptor.Layout.ByteLength, backlog.PendingBytes);
            }
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
            foreach (var frame in frames) await host.AssertExactRawAsync(frame, token).ConfigureAwait(false);
            for (var index = 0; index < OptionalLaneLimit; index++)
            {
                var work = await host.ClaimAsync("transient", token).ConfigureAwait(false);
                Assert.IsNotNull(work);
                Assert.AreEqual(frames[index].CaptureId, work.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
                await host.ProcessAsync(work, token).ConfigureAwait(false);
                Assert.IsTrue(await host.Get<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            }
            Assert.IsNull(await host.ClaimAsync("transient", token).ConfigureAwait(false));
            clock.Advance(Cadence);
            cameraClock.Advance(Cadence - Shutter);
            var resumed = await host.CaptureAsync(camera, Epoch + arrivals * Cadence, token).ConfigureAwait(false);
            Assert.AreEqual(new LaneDisposition("pending", null),
                await host.ReadTransientDispositionAsync(resumed.CaptureId, token).ConfigureAwait(false),
                "Two processed history frames must not block a fresh admission after the consumer has caught up.");
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
            var recoveryWork = await host.ClaimAsync("transient", token).ConfigureAwait(false);
            Assert.IsNotNull(recoveryWork);
            Assert.AreEqual(resumed.CaptureId, recoveryWork.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
            await host.ProcessAsync(recoveryWork, token).ConfigureAwait(false);
            Assert.AreEqual(0, (await host.Get<ITransientCandidateJournal>().ReadBacklogAsync(token).ConfigureAwait(false)).PressureLevel);
            clock.Advance(Cadence);
            cameraClock.Advance(Cadence - Shutter);
            var second = await host.CaptureAsync(camera, Epoch + (arrivals + 1) * Cadence, token).ConfigureAwait(false);
            Assert.AreEqual(new LaneDisposition("pending", null), await host.ReadTransientDispositionAsync(second.CaptureId, token).ConfigureAwait(false));
            Assert.IsTrue(await host.Get<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
            var next = await host.ClaimAsync("transient", token).ConfigureAwait(false);
            Assert.IsNotNull(next);
            Assert.AreEqual(second.CaptureId, next.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
            await host.ProcessAsync(next, token).ConfigureAwait(false);
            Assert.IsTrue(await host.Get<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            Assert.IsNull(await host.ClaimAsync("transient", token).ConfigureAwait(false));
            await host.AssertExactRawAsync(resumed, token).ConfigureAwait(false);
            await host.AssertExactRawAsync(second, token).ConfigureAwait(false);
            foreach (var frame in frames.Skip(OptionalLaneLimit))
            {
                Assert.AreEqual(new LaneDisposition("abandoned", "optional-pressure"),
                    await host.ReadTransientDispositionAsync(frame.CaptureId, token).ConfigureAwait(false));
                Assert.IsEmpty(await host.Get<ICausalSatelliteAssessmentJournal>().ReadAssessmentIdsAsync(frame.CaptureId, null, token)
                    .ConfigureAwait(false));
            }
            TestContext.WriteLine($"Arrivals={arrivals}; transient maximum={OptionalLaneLimit}; optional-pressure={arrivals - OptionalLaneLimit}; exact raw={frames.Count + 2}; resumed=2; waiting dispatches=0.");
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task QuarantinedDispatchSkipsOnlyOptionalTransientAdmission()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-quarantine-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch);
            var cameraClock = new ExposureTestTimeProvider(Epoch, autoAdvance: true);
            var host = Open(root.FullName, clock, input);
            await using var hostDisposal = host.ConfigureAwait(false);
            await host.InitializeAsync(Profile(input, fullFrame: false, presentation: false), token).ConfigureAwait(false);
            var camera = await host.OpenCameraAsync(cameraClock, token).ConfigureAwait(false);
            await using var cameraDisposal = camera.ConfigureAwait(false);

            clock.Advance(Shutter);
            var first = await host.CaptureAsync(camera, Epoch, token).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
            var transient = await host.ClaimAsync("transient", token).ConfigureAwait(false);
            Assert.IsNotNull(transient);
            Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure, await host.Ingress.FailAsync(
                transient, CaptureLaneHandlerResult.Terminal("test-dispatch-quarantine"), token).ConfigureAwait(false));
            Assert.AreEqual(new LaneDisposition("quarantined", "test-dispatch-quarantine"),
                await host.ReadTransientDispositionAsync(first.CaptureId, token).ConfigureAwait(false));
            Assert.AreEqual(0, (await host.Get<ITransientCandidateJournal>().ReadBacklogAsync(token).ConfigureAwait(false)).PressureLevel);

            clock.Advance(Cadence);
            cameraClock.Advance(Cadence - Shutter);
            var next = await host.CaptureAsync(camera, Epoch + Cadence, token).ConfigureAwait(false);
            Assert.AreEqual(new LaneDisposition("abandoned", "optional-pressure"),
                await host.ReadTransientDispositionAsync(next.CaptureId, token).ConfigureAwait(false));
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
            await host.AssertExactRawAsync(first, token).ConfigureAwait(false);
            await host.AssertExactRawAsync(next, token).ConfigureAwait(false);
            foreach (var capture in new[] { first, next })
            {
                var standard = await host.ClaimAsync("standard", token).ConfigureAwait(false);
                Assert.IsNotNull(standard);
                Assert.AreEqual(capture.CaptureId, standard.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
                await host.ProcessAsync(standard, token).ConfigureAwait(false);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(false, 1_000L, 1_440)]
    [DataRow(true, 10_000L, 10_080)]
    public async Task DefaultLimitsAdmitStageAndReserveMultipleCandidatesAfterIdle(
        bool required, long maximumCount, int maximumAgeMinutes)
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-idle-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch);
            var cameraClock = new ExposureTestTimeProvider(Epoch, autoAdvance: true);
            var host = Open(root.FullName, clock, input, optionalLaneLimit: new CaptureDistributionOptions().OptionalMaximumPendingCount,
                transientRequired: required);
            await using var hostDisposal = host.ConfigureAwait(false);
            await host.InitializeAsync(Profile(input, fullFrame: false, presentation: false), token).ConfigureAwait(false);
            var camera = await host.OpenCameraAsync(cameraClock, token).ConfigureAwait(false);
            await using var cameraDisposal = camera.ConfigureAwait(false);
            var journal = host.Get<ITransientCandidateJournal>();
            var runtime = host.Get<SqliteTransientRuntimeStore>();
            var idleGap = TimeSpan.FromMinutes(maximumAgeMinutes + 60);
            for (var index = 0; index < 3; index++)
            {
                var gap = index == 2 ? idleGap : Cadence;
                if (index != 0) cameraClock.Advance(gap - Shutter);
                clock.Advance(index == 0 ? Shutter : gap);
                var frame = await host.CaptureAsync(camera, clock.GetUtcNow() - Shutter, token).ConfigureAwait(false);
                Assert.AreEqual(new LaneDisposition("pending", null), await host.ReadTransientDispositionAsync(frame.CaptureId, token).ConfigureAwait(false));
                await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
                var lease = await host.ClaimAsync("transient", token).ConfigureAwait(false);
                Assert.IsNotNull(lease);
                await host.ProcessAsync(lease, token).ConfigureAwait(false);
                if (index < 2)
                {
                    var standard = await host.ClaimAsync("standard", token).ConfigureAwait(false);
                    Assert.IsNotNull(standard);
                    await host.ProcessAsync(standard, token).ConfigureAwait(false);
                    Assert.IsTrue(await host.Get<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
                    continue;
                }
                var custody = await journal.ReadBacklogAsync(token).ConfigureAwait(false);
                Assert.AreEqual(maximumCount, custody.MaximumCount);
                Assert.AreEqual(maximumAgeMinutes, custody.MaximumOldestAgeMinutes);
                Assert.AreEqual(3L, custody.ActiveCount);
                Assert.IsTrue(clock.GetUtcNow() - custody.OldestCreatedUtc >= idleGap);
                Assert.AreEqual(0, custody.PressureLevel);
                var next = await runtime.ReadNextAsync(token).ConfigureAwait(false);
                Assert.IsNotNull(next);
                Assert.AreEqual(frame.RawId, next.ArtifactId);
                var source = (await runtime.LoadWindowAsync(next.AgentId, next.CaptureSequence, [0], token).ConfigureAwait(false))[0].Source;
                for (var slot = 0; slot < 2; slot++)
                    await journal.ReserveAsync(new(Guid.NewGuid(), Guid.NewGuid(), next.AgentId, [source]), token).ConfigureAwait(false);
                var after = await journal.ReadBacklogAsync(token).ConfigureAwait(false);
                Assert.AreEqual(4L, after.ActiveCount);
                Assert.AreEqual(0, after.PressureLevel);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return deadline;
    }

    private static async Task<CaptureSatelliteStatusV1> PublishAsync(SatelliteCadenceContentionFixture host,
        Captured frame, CancellationToken token)
    {
        await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
        var lease = await host.ClaimAsync("standard", token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.AreEqual(frame.CaptureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
        await host.ProcessAsync(lease, token).ConfigureAwait(false);
        var result = await ReadStatusAsync(host, frame, token).ConfigureAwait(false);
        Assert.IsNotNull(result);
        return result;
    }

    private static async Task<CaptureSatelliteStatusV1?> ReadStatusAsync(SatelliteCadenceContentionFixture host,
        Captured frame, CancellationToken token)
    {
        var node = await host.Get<SqliteCaptureProcessingStore>().ReadNodeAsync(frame.CaptureId, TracksNode, token).ConfigureAwait(false);
        var product = node?.Outputs.SingleOrDefault(output => output.ProductSchemaVersion == CaptureSatelliteProducts.StatusSchema);
        if (product is null) return null;
        var bytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(host.Services, product.ArtifactId, token).ConfigureAwait(false);
        return CaptureSatelliteProducts.ParseStatus(bytes);
    }

    private static async Task<PresentationLayerPayloadV1> ReadLayerAsync(SatelliteCadenceContentionFixture host,
        Captured frame, CancellationToken token)
    {
        var node = await host.Get<SqliteCaptureProcessingStore>().ReadNodeAsync(frame.CaptureId, LayerNode, token).ConfigureAwait(false);
        Assert.IsNotNull(node);
        var product = Assert.ContainsSingle(node.Outputs.Where(output => output.ProductSchemaVersion == PresentationLayerPayloadV1.CurrentSchemaVersion));
        var bytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(host.Services, product.ArtifactId, token).ConfigureAwait(false);
        var layer = PresentationLayerPayloadJson.Parse(bytes).Payload;
        Assert.IsNotNull(layer);
        return layer;
    }

    private static void AssertSameStatus(CaptureSatelliteStatusV1 expected, CaptureSatelliteStatusV1? observed)
    {
        Assert.IsNotNull(observed);
        CollectionAssert.AreEqual(OrbitalContract.SerializeCanonical(expected), OrbitalContract.SerializeCanonical(observed));
    }

    private static void AssertCompactPrediction(CaptureSatelliteStatusV1 value)
    {
        Assert.AreEqual("Complete", value.Status, value.Reason);
        Assert.AreEqual(1, value.TrackCount);
        Assert.IsFalse(value.Renderable);
        StringAssert.StartsWith(value.Reason, CaptureSatelliteProducts.PresentationWithheldPrefix, StringComparison.Ordinal);
    }

    private static async Task AssertReplayAsync(SatelliteCadenceContentionFixture host, Captured original,
        SnapshotProbe snapshot, CancellationToken token)
    {
        var operations = host.Get<ProcessingGraphOperationsCoordinator>();
        var store = host.Get<SqliteCaptureProcessingStore>();
        var registry = await operations.GetRegistryAsync(token).ConfigureAwait(false);
        var request = new ProcessingReplaySubmission(original.CaptureId, registry.ActiveRevisionId, original.RawId);
        var queued = await operations.SubmitReplayAsync(request, "cadence-restart-replay", "cadence-operator", token).ConfigureAwait(false);
        var worker = host.Get<ProcessingReplayWorker>();
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            ProcessingGraphExecutionState? execution;
            do
            {
                Assert.IsFalse(snapshot.ReplayReadCurrent, "Archived satellite replay must use the retained snapshot identity.");
                execution = await operations.ReadExecutionAsync(queued.Execution.ExecutionId, token).ConfigureAwait(false);
                if (execution?.Status == ProcessingGraphExecutionStatus.Completed) break;
                Assert.IsTrue(execution?.Status is ProcessingGraphExecutionStatus.Pending or ProcessingGraphExecutionStatus.Running,
                    $"Unexpected replay state: {execution?.Status}, {execution?.FailureReason}.");
                await Task.Delay(10, token).ConfigureAwait(false);
            } while (true);
            Assert.IsFalse(snapshot.ReplayReadCurrent, "Archived satellite replay must use the retained snapshot identity.");
            Assert.AreEqual(original.RawId, execution.PrimaryArtifactId);
            foreach (var nodeId in new[] { TracksNode, LayerNode })
            {
                var prior = await store.ReadNodeAsync(original.CaptureId, nodeId, token).ConfigureAwait(false);
                var replayed = await store.ReadExecutionNodeAsync(execution.ExecutionId, original.CaptureId, nodeId, token).ConfigureAwait(false);
                Assert.IsNotNull(replayed);
                CollectionAssert.AreEquivalent(prior!.Outputs.Select(output => output.Artifact.ChecksumSha256).ToArray(),
                    replayed.Outputs.Select(output => output.Artifact.ChecksumSha256).ToArray());
            }
        }
        finally { await worker.StopAsync(CancellationToken.None).ConfigureAwait(false); }
    }

    private sealed class SnapshotProbe(OrbitalSnapshotReader inner, Gate gate) : IOrbitalSnapshotReader
    {
        private int _replayReads;
        internal bool HoldExact { get; set; }
        internal bool RejectCurrent { get; set; }
        internal bool ReplayReadCurrent => Volatile.Read(ref _replayReads) > 0;

        public ValueTask<OrbitalSnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
        {
            if (!RejectCurrent) return inner.ReadCurrentAsync(cancellationToken);
            Interlocked.Increment(ref _replayReads);
            throw new AssertFailedException("Archived satellite replay consulted the current provider pointer.");
        }

        public async ValueTask<OrbitalSnapshotReadResult> ReadExactAsync(string snapshotSha256, CancellationToken cancellationToken)
        {
            if (HoldExact) await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.ReadExactAsync(snapshotSha256, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class GatedPlanning(TimeProvider clock, Gate gate) : ICameraAgentOrbitalPlanningEngineFactory
    {
        public CameraAgentOrbitalPlanningEngines Create(OrbitalTimeData timeData)
        {
            var inner = new CameraAgentOrbitalPlanningEngineFactory(clock).Create(timeData);
            return new(new GatedSearch(inner.Prediction, gate), inner.Arcs);
        }
    }

    private sealed class GatedSearch(IOrbitalPredictionEngine inner, Gate gate) : IOrbitalPredictionEngine
    {
        public ValueTask<OrbitalPredictionResult<OrbitalExposureTrackV1>> PredictExposureAsync(
            OrbitalExposureQuery query, CancellationToken cancellationToken) =>
            inner.PredictExposureAsync(query, cancellationToken);

        public async ValueTask<OrbitalPredictionResult<OrbitalPassSummaryV1>> FindPassesAsync(
            OrbitalPassQuery query, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.FindPassesAsync(query, cancellationToken).ConfigureAwait(false);
        }
    }
}
