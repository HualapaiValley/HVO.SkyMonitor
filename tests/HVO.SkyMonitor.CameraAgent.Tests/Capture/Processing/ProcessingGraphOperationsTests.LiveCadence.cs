using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task SqliteCaptureLaneStoreSelectsOldestUnstartedPendingLiveOnly()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-live-queue-age");
        try
        {
            var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
            using var provider = CreateProvider(root, timeProvider: clock);
            var configuration = CreateConfiguration();
            var token = CancellationToken.None;
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            await operations.EnsureConfiguredBasicAsync(configuration, token).ConfigureAwait(false);

            var accepted = new DateTimeOffset[5];
            for (var i = 0; i < accepted.Length; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                accepted[i] = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
                Assert.IsNotNull(await ingress.AcceptAsync(configuration,
                    CreateSubmission(sequenceOffset: i, capturedUtc: accepted[0].AddMinutes(-1)), token).ConfigureAwait(false));
            }

            using var connection = await Distribution.DurableCaptureDistributionTests.OpenAsync(root).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE processing_executions SET started_unix_ms = accepted_unix_ms WHERE accepted_unix_ms = $started;
                UPDATE processing_executions SET status = 'Expired' WHERE accepted_unix_ms = $expired;
                UPDATE processing_executions SET execution_class = 'Replay' WHERE accepted_unix_ms = $replay;
                """;
            command.Parameters.AddWithValue("$started", accepted[0].ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$expired", accepted[1].ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$replay", accepted[2].ToUnixTimeMilliseconds());
            Assert.AreEqual(3, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var store = provider.GetRequiredService<ICaptureLaneStore>();

            Assert.AreEqual(accepted[3], (await ReadStandardAsync().ConfigureAwait(false)).OldestUnstartedLiveUtc);

            command.Parameters.Clear();
            command.CommandText = "UPDATE processing_executions SET started_unix_ms = $started WHERE accepted_unix_ms = $started;";
            command.Parameters.AddWithValue("$started", accepted[3].ToUnixTimeMilliseconds());
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            Assert.AreEqual(accepted[4], (await ReadStandardAsync().ConfigureAwait(false)).OldestUnstartedLiveUtc);

            command.Parameters.Clear();
            command.CommandText = "UPDATE capture_lane_work SET state = 'completed' WHERE lane_name = 'standard';";
            Assert.AreEqual(5, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            var drained = await ReadStandardAsync().ConfigureAwait(false);
            Assert.AreEqual(0L, drained.ActiveWork?.Count);
            Assert.IsNull(drained.OldestUnstartedLiveUtc);

            async Task<CaptureLaneBacklog> ReadStandardAsync() =>
                (await store.ReadBacklogsAsync(token).ConfigureAwait(false)).Single(lane => lane.Lane == "standard");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CaptureDistributionServiceSamplesCompletedLiveWorkAndReplayLeavesTheRatioAlone()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-live-cadence-sampling");
        try
        {
            var configuration = CreateConfiguration() with
            {
                Pipeline = new CapturePipelineConfig(
                    [new CaptureProcessingStepConfig("Preview", "preview", DependsOn: ["$raw"])])
            };
            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(configuration);
            using var provider = CreateProvider(root, configureServices: services =>
                services.AddSingleton<ICameraAgentConfigurationAccessor>(accessor));
            var token = CancellationToken.None;
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await operations.EnsureConfiguredBasicAsync(configuration, token).ConfigureAwait(false);
            var receipt = await ingress.AcceptAsync(configuration, CreateSubmission(), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            var live = (await operations.ReadExecutionsAsync(ProcessingGraphExecutionClass.Live, 4, token)
                .ConfigureAwait(false)).Single();
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            var state = provider.GetRequiredService<CaptureLaneState>();
            Assert.IsNull(state.Snapshot.LiveExecutionCadenceRatio);

            var distributor = provider.GetRequiredService<CaptureDistributionService>();
            await distributor.StartAsync(token).ConfigureAwait(false);
            try
            {
                await WaitForExecutionAsync(operations, live.ExecutionId,
                    detail => detail.Execution.Status == ProcessingGraphExecutionStatus.Completed,
                    TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            finally
            {
                await distributor.StopAsync(token).ConfigureAwait(false);
            }
            var liveRatio = state.Snapshot.LiveExecutionCadenceRatio;
            Assert.IsNotNull(liveRatio);
            Assert.IsGreaterThan(0d, liveRatio.Value);

            var replay = await operations.SubmitReplayAsync(new ProcessingReplaySubmission(
                receipt.Manifest.Descriptor.Capture.CaptureId, registry.ActiveRevisionId,
                receipt.Manifest.Descriptor.Artifact.ArtifactId), "cadence-replay", "owner-test", token).ConfigureAwait(false);
            var replayResult = await RunReplayToCompletionAsync(provider, replay.Execution.ExecutionId).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphExecutionStatus.Completed, replayResult.Execution.Status);
            Assert.AreEqual(liveRatio, state.Snapshot.LiveExecutionCadenceRatio);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(2, false, false, DisplayName = "Two slow acknowledgements do not warn")]
    [DataRow(3, false, true, DisplayName = "Three slow acknowledgements warn")]
    [DataRow(4, true, false, DisplayName = "Lease loss on acknowledgement interrupts the streak")]
    public async Task CaptureDistributionServiceSamplesThroughDurableLiveAcknowledgement(
        int attempts, bool loseThirdLease, bool expectWarning)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-live-cadence-ack");
        try
        {
            var clock = new LiveAcknowledgementClock(DateTimeOffset.UtcNow);
            var configuration = CreateConfiguration() with
            {
                Pipeline = new CapturePipelineConfig(
                    [new CaptureProcessingStepConfig("Preview", "preview", DependsOn: ["$raw"])])
            };
            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(configuration);
            using var provider = CreateProvider(root, new Dictionary<string, string?>
            {
                ["CameraAgent:ProcessingGraphs:LiveDeadlineSeconds"] = "120",
                ["CameraAgent:CaptureDistribution:LeaseSeconds"] = "300"
            }, clock, services =>
            {
                services.AddSingleton<ICameraAgentConfigurationAccessor>(accessor);
                services.AddSingleton<ICaptureLaneFaultInjector>(new SlowLiveAcknowledgement(clock, loseThirdLease));
            });
            var token = CancellationToken.None;
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            await operations.EnsureConfiguredBasicAsync(configuration, token).ConfigureAwait(false);
            var distributor = provider.GetRequiredService<CaptureDistributionService>();
            await distributor.StartAsync(token).ConfigureAwait(false);
            try
            {
                for (var i = 0; i < attempts; i++)
                {
                    var submission = CreateSubmission(i, capturedUtc: clock.GetUtcNow().AddMinutes(-1)) with
                    {
                        EffectiveInterval = TimeSpan.FromSeconds(20)
                    };
                    var receipt = await ingress.AcceptAsync(configuration, submission, token).ConfigureAwait(false);
                    Assert.IsNotNull(receipt);
                    await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
                    distributor.NotifyCommittedCapture();
                    var id = await operations.ReadLiveExecutionIdAsync(receipt.Manifest.Descriptor.Capture.CaptureId, token)
                        .ConfigureAwait(false);
                    Assert.IsNotNull(id);
                    var losesLease = loseThirdLease && i == 2;
                    var expected = losesLease ? ProcessingGraphExecutionStatus.Expired : ProcessingGraphExecutionStatus.Completed;
                    var detail = await WaitForExecutionAsync(operations, id.Value,
                        execution => execution.Execution.Status == expected, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    if (losesLease)
                        Assert.AreEqual("processing.live-deadline", detail.Execution.FailureReason);
                }
            }
            finally
            {
                await distributor.StopAsync(token).ConfigureAwait(false);
            }

            var snapshot = provider.GetRequiredService<CaptureLaneState>().Snapshot;
            Assert.AreEqual(5.5d, snapshot.LiveExecutionCadenceRatio);
            Assert.AreEqual(expectWarning, snapshot.LiveCadenceWarning);
            Assert.AreEqual(expectWarning ? "live-cadence-warning" : "accepting", snapshot.Reason);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class LiveAcknowledgementClock(DateTimeOffset start) : TimeProvider
    {
        private long _elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());

        public void Advance(TimeSpan duration) => Interlocked.Add(ref _elapsedTicks, duration.Ticks);
    }

    private sealed class SlowLiveAcknowledgement(LiveAcknowledgementClock clock, bool loseThirdLease) : ICaptureLaneFaultInjector
    {
        private int _attempts;

        public void Inject(CaptureLaneFaultPoint point)
        {
            if (point == CaptureLaneFaultPoint.BeforeCompletionCommit)
            {
                var attempt = Interlocked.Increment(ref _attempts);
                clock.Advance(TimeSpan.FromSeconds(loseThirdLease && attempt == 3 ? 121 : 110));
            }
        }
    }
}
