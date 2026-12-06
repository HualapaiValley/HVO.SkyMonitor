using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class SmallBodyCaptureReplayTests
{
    private const string NodeId = "small-body-layer";
    private static readonly CaptureProcessingStepConfig SmallBodyStep = new(PredictedSmallBodyLayer.LayerKind, NodeId,
        DependsOn: ["$raw"], Publication: new(CaptureProcessingPersistenceMode.DurableLocal));

    public TestContext TestContext { get; set; } = default!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ArchivedSmallBodyReplayUsesPinnedEvaluatedEvidenceAndFailsClosedIfDeleted(bool deleteEvidence)
    {
        var token = TestContext.CancellationToken;
        using var temp = new TempDirectory();
        var fixture = new CaptureSatelliteFixture();
        var start = Start.AddMinutes(12);
        var clock = new CaptureSatelliteIntegrationTests.Clock(start.AddSeconds(10));
        var site = Site();
        var config = fixture.Configuration with
        {
            DeploymentLocation = site,
            Pipeline = new([
                SmallBodyStep,
                new("Storage", "storage", DependsOn: ["$raw", NodeId],
                    Options: CaptureContractJson.SerializeToElement(new SiloCaptureProcessingStepOptions { UpdateLatestFrame = false }))
            ])
        };
        var offsetSeconds = (int)(start - fixture.Descriptor.Timing.ExposureStartedUtc).TotalSeconds;
        var submission = CaptureSatelliteIntegrationTests.Submission(fixture, offsetSeconds);
        ReconstructionDescriptor raw;
        ProcessingGraphExecutionState liveExecution;
        DurableProcessingOutput liveEvidence;
        DurableProcessingOutput liveLayer;
        byte[] evidenceBytes;
        byte[] layerBytes;

        using (var live = CreateProvider(enabled: true))
        {
            var locations = live.GetRequiredService<IDeploymentLocationStore>();
            var seed = new DeploymentLocationSeed(site.LocationId, site.Source, site.HorizontalAccuracyMeters,
                site.EffectiveFromUtc, site.EffectiveUntilUtc, site.ToObservatoryLocation());
            await locations.InitializeAsync(seed with { EffectiveFromUtc = site.EffectiveFromUtc.AddDays(-2) }, token).ConfigureAwait(false);
            await locations.InitializeAsync(seed with { EffectiveFromUtc = site.EffectiveFromUtc.AddDays(-1) }, token).ConfigureAwait(false);
            Assert.AreEqual(site, await locations.InitializeAsync(seed, token).ConfigureAwait(false));
            var snapshot = await ImportAsync(live.GetRequiredService<SmallBodySnapshotStore>()).ConfigureAwait(false);
            live.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            var ingress = live.GetRequiredService<RawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var receipt = await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            raw = receipt.Manifest.Descriptor;
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(live, token).ConfigureAwait(false);
            var result = await CaptureSatelliteIntegrationTests.ProcessAsync(live, config).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);

            var store = live.GetRequiredService<SqliteCaptureProcessingStore>();
            var executionId = await store.ReadLiveExecutionIdAsync(raw.Capture.CaptureId, token).ConfigureAwait(false);
            Assert.IsNotNull(executionId);
            var savedExecution = await store.ReadExecutionAsync(executionId.Value, token).ConfigureAwait(false);
            Assert.IsNotNull(savedExecution);
            liveExecution = savedExecution;
            Assert.AreEqual(ProcessingGraphExecutionStatus.Completed, liveExecution.Status);
            var node = await store.ReadExecutionNodeAsync(executionId.Value, raw.Capture.CaptureId, NodeId, token).ConfigureAwait(false);
            Assert.IsNotNull(node);
            Assert.HasCount(2, node.Outputs);
            liveEvidence = node.Outputs.Single(output => output.ProductSchemaVersion == PredictedSmallBodyLayer.EvidenceSchema);
            liveLayer = node.Outputs.Single(output => output.ProductSchemaVersion == PresentationLayerPayloadV1.CurrentSchemaVersion);
            evidenceBytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(live, liveEvidence.ArtifactId, token).ConfigureAwait(false);
            layerBytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(live, liveLayer.ArtifactId, token).ConfigureAwait(false);
            var evidence = PredictedSmallBodyLayer.ReadEvidence(evidenceBytes);
            Assert.AreEqual(SmallBodyLayerState.Evaluated, evidence.State);
            Assert.AreEqual(snapshot.Manifest.ManifestSha256, evidence.ManifestSha256);
            Assert.HasCount(2, evidence.Tracks);
            var asteroid = evidence.Tracks.Single(static track => track.SpkId == Asteroid);
            Assert.HasCount(3, asteroid.Points);
            Assert.IsNotNull(asteroid.Points[1].Position, $"Asteroid midpoint: {asteroid.Points[1].UnavailableReason}");
            var layer = PresentationLayerPayloadJson.Parse(layerBytes).Payload;
            Assert.IsNotNull(layer);
            Assert.IsNotEmpty(layer.Markers);
        }

        using var replay = CreateProvider(enabled: false);
        var unavailable = await replay.GetRequiredService<ISmallBodySnapshotReader>().ReadCurrentAsync(token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.NotConfigured, unavailable.Reason);
        Assert.IsNull(unavailable.Snapshot);
        await replay.GetRequiredService<RawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
        var replayStore = replay.GetRequiredService<SqliteCaptureProcessingStore>();
        var source = await replayStore.ReadReplaySourceAsync(raw.Capture.CaptureId, raw.Artifact.ArtifactId, token).ConfigureAwait(false);
        Assert.IsTrue(source.Configuration.DeploymentLocationRedacted);
        Assert.IsNull(source.Configuration.DeploymentLocation);
        var revision = await replayStore.ReadRevisionAsync(liveExecution.GraphRevisionId, token).ConfigureAwait(false);
        var replayConfig = source.Configuration with { Pipeline = revision.Pipeline };
        var request = new ProcessingReplaySubmission(raw.Capture.CaptureId, liveExecution.GraphRevisionId, raw.Artifact.ArtifactId);
        var configurationBytes = Encoding.UTF8.GetBytes(CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(replayConfig)).GetRawText());
        const string owner = "small-body-replay";
        var requested = await replayStore.InsertReplayAsync(request, source, revision, Guid.NewGuid(), configurationBytes,
            owner, "test-owner", token).ConfigureAwait(false);
        var replayId = requested.Execution.ExecutionId;
        var pinned = Assert.ContainsSingle(await replayStore.ReadFrozenExecutionOutputsAsync(replayId, NodeId, token).ConfigureAwait(false));
        Assert.AreEqual(liveEvidence.OutputIdentitySha256, pinned.OutputIdentitySha256);
        Assert.AreEqual(PredictedSmallBodyLayer.EvidenceSchema, pinned.ProductSchemaVersion);

        var lease = await replayStore.ClaimReplayAsync(owner, token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.AreEqual(replayId, lease.Execution.ExecutionId);
        if (deleteEvidence)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(temp.Root, "journal", "raw-ingress.db"),
                ForeignKeys = true,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM processing_outputs WHERE output_identity_sha256 = $identity;";
            delete.Parameters.AddWithValue("$identity", liveEvidence.OutputIdentitySha256);
            Assert.AreEqual(1, await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        }

        var execution = new ProcessingExecutionContext(replayId, ProcessingGraphExecutionClass.Replay,
            lease.Execution.GraphRevisionId, lease.Execution.LocalPlanIdentitySha256, false, lease.WorkId,
            lease.LeaseToken, lease.LeaseOwner, lease.Execution.DeadlineUtc, lease.ClaimCount);
        var graph = replay.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateRetainedGraph(lease.Configuration);
        try
        {
            var result = await FrameProcessingWorker.ProcessGraphItemAsync(new(lease.Configuration, lease.Submission,
                lease.RawCapture, lease.WorkId, lease.LeaseToken, execution), graph,
                replay.GetRequiredService<CaptureProcessingPersistence>(), replay.GetRequiredService<CaptureProcessingTelemetry>(),
                1, NullLogger.Instance, token, timeProvider: clock, durableAttempt: lease.ClaimCount).ConfigureAwait(false);
            var completed = await replayStore.CompleteReplayAsync(lease, result, token).ConfigureAwait(false);
            var node = await replayStore.ReadExecutionNodeAsync(replayId, raw.Capture.CaptureId, NodeId, token).ConfigureAwait(false);
            Assert.IsNotNull(node);
            if (deleteEvidence)
            {
                Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure, result.Outcome, result.Reason);
                Assert.AreEqual(ProcessingGraphExecutionStatus.Failed, completed.Status);
                Assert.AreEqual(DurableProcessingNodeStatus.TerminalFailure, node.Status);
                Assert.AreEqual("small-body.retained-evidence-unavailable", node.Reason);
                Assert.IsEmpty(node.Outputs);
                Assert.IsNull(await replayStore.ClaimReplayAsync(owner, token).ConfigureAwait(false));
            }
            else
            {
                Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);
                Assert.AreEqual(ProcessingGraphExecutionStatus.Completed, completed.Status);
                Assert.HasCount(2, node.Outputs);
                await AssertReplayedOutputAsync(liveEvidence, evidenceBytes).ConfigureAwait(false);
                await AssertReplayedOutputAsync(liveLayer, layerBytes).ConfigureAwait(false);
            }

            async Task AssertReplayedOutputAsync(DurableProcessingOutput liveOutput, byte[] liveBytes)
            {
                var output = node.Outputs.Single(item => item.ProductSchemaVersion == liveOutput.ProductSchemaVersion);
                Assert.AreEqual(liveOutput.Artifact.ChecksumSha256, output.Artifact.ChecksumSha256);
                var content = await replay.GetRequiredService<ICameraAgentArtifactService>()
                    .OpenReplayOutputContentAsync(replayId, output.ArtifactId, token).ConfigureAwait(false);
                Assert.AreEqual(CameraAgentArtifactReadStatus.Found, content.Status);
                Assert.IsNotNull(content.Content);
                await using var retained = content.Content.ConfigureAwait(false);
                using var bytes = new MemoryStream();
                await content.Content.CopyToAsync(bytes, token).ConfigureAwait(false);
                CollectionAssert.AreEqual(liveBytes, bytes.ToArray());
            }
        }
        finally { graph.DisposeSteps(); }

        ServiceProvider CreateProvider(bool enabled) => CaptureSatelliteIntegrationTests.CreateProvider(temp.Root, fixture, clock,
            configure: services =>
            {
                services.AddSingleton(Options.Create(enabled
                    ? new SmallBodyOptions { Enabled = true, Watchlist = [AsteroidTarget, CometTarget] }
                    : new SmallBodyOptions()));
                services.AddSingleton<ISmallBodyTimeDataResolver>(new TimeData(enabled ? SmallBodyObservingTests.FixtureTime() : null));
                services.AddSingleton<ISmallBodyAcquisitionClient>(new ScriptClient((_, _, _) =>
                    throw new AssertFailedException("Small-body capture processing used provider I/O.")));
            });
    }

    [TestMethod]
    [DataRow("legacy")]
    [DataRow("non-raw")]
    [DataRow("memory")]
    [DataRow("duplicate")]
    public void CaptureProcessingPipelineFactoryRejectsInvalidSmallBodyGraphs(string invalid)
    {
        using var temp = new TempDirectory();
        var fixture = new CaptureSatelliteFixture();
        using var provider = CaptureSatelliteIntegrationTests.CreateProvider(temp.Root, fixture, new Clock());
        var pipeline = invalid switch
        {
            "legacy" => new CapturePipelineConfig([SmallBodyStep with { DependsOn = null, Publication = null }],
                CapturePipelineSchemaVersions.LegacyV1, CapturePipelineDependencyPolicy.LegacyInference),
            "non-raw" => new([new("Preview", "preview", DependsOn: ["$raw"]), SmallBodyStep with { DependsOn = ["preview"] }]),
            "memory" => new([SmallBodyStep with { Publication = new(CaptureProcessingPersistenceMode.MemoryOnly) }]),
            "duplicate" => new([SmallBodyStep, SmallBodyStep with
            {
                Id = "second-layer", Options = CaptureContractJson.SerializeToElement(new { outputVariant = "second-small-body-layer" })
            }]),
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };

        var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateGraph(fixture.Configuration with { Pipeline = pipeline }));
        Assert.AreEqual(invalid == "duplicate" ? "A capture graph supports one predicted small-body layer producer."
            : "PredictedSmallBodyLayer requires an explicit v2 raw dependency and durable local publication.", exception.Message);
    }
}
