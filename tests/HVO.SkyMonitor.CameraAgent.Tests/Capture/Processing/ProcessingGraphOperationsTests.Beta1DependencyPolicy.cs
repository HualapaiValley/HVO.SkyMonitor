using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task Beta1ProcessingRevisionAndQueuedReplayRetainTheirStoredIdentities()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-beta1-replay");
        var token = CancellationToken.None;
        try
        {
            var configuration = CreateConfiguration() with
            {
                Pipeline = new CapturePipelineConfig([new("Preview", "preview", DependsOn: ["$raw"])])
            };
            ProcessingGraphRevisionSnapshot original;
            ProcessingReplaySubmission request;
            ProcessingReplaySubmissionResult queued;
            RawCaptureReceipt receipt;
            using (var priorHost = CreateProvider(root))
            {
                var ingress = priorHost.GetRequiredService<IRawCaptureIngress>();
                await ingress.InitializeAsync(token).ConfigureAwait(false);
                var operations = priorHost.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var store = priorHost.GetRequiredService<SqliteCaptureProcessingStore>();
                var named = await operations.CreateRevisionAsync(configuration, "retained", "1", configuration.Pipeline,
                    "prior-create", "owner", null, token).ConfigureAwait(false);
                _ = await operations.ValidateRevisionAsync(named.RevisionId, "prior-validate", "owner", null, token)
                    .ConfigureAwait(false);
                original = await store.ReadRevisionAsync(named.RevisionId, token).ConfigureAwait(false);
                receipt = (await ingress.AcceptAndSettleAsync(configuration, CreateSubmission(), token).ConfigureAwait(false))!;
                Assert.IsNotNull(receipt);
                await CompleteLiveAsync(priorHost, configuration).ConfigureAwait(false);
                request = new ProcessingReplaySubmission(receipt.Manifest.Descriptor.Capture.CaptureId,
                    original.State.RevisionId, receipt.Manifest.Descriptor.Artifact.ArtifactId);
                queued = await operations.SubmitReplayAsync(request, "prior-replay", "owner", token).ConfigureAwait(false);
            }

            // Use the published spellings, including beta.1's numeric policy inside the checksummed lane envelope.
            var beta1PipelineJson = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(original.PipelineJson).Replace(
                "\"reject-enabled-hard-dependent-v1\"", "\"reject-enabled-dependent-v1\"", StringComparison.Ordinal));
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False"))
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using var context = connection.CreateCommand();
                context.CommandText = "SELECT context_json FROM capture_lane_contexts;";
                var originalContext = (byte[])(await context.ExecuteScalarAsync(token).ConfigureAwait(false))!;
                var beta1Context = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(originalContext).Replace(
                    "\"reject-enabled-hard-dependent-v1\"", "1", StringComparison.Ordinal));
                using var update = connection.CreateCommand();
                update.CommandText = """
                    UPDATE processing_graph_revisions SET pipeline_json = $pipeline WHERE revision_id = $revision;
                    UPDATE processing_executions
                    SET configuration_json = CAST(replace(CAST(configuration_json AS TEXT),
                        '"reject-enabled-hard-dependent-v1"', '"reject-enabled-dependent-v1"') AS BLOB)
                    WHERE execution_id = $execution;
                    UPDATE capture_lane_contexts SET context_json = $context, context_sha256 = $context_sha;
                    """;
                update.Parameters.AddWithValue("$pipeline", beta1PipelineJson);
                update.Parameters.AddWithValue("$revision", original.State.RevisionId);
                update.Parameters.AddWithValue("$execution", queued.Execution.ExecutionId.ToString("N"));
                update.Parameters.AddWithValue("$context", beta1Context);
                update.Parameters.AddWithValue("$context_sha", Convert.ToHexString(SHA256.HashData(beta1Context)));
                Assert.AreEqual(3, await update.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            using var upgradedHost = CreateProvider(root);
            var upgradedStore = upgradedHost.GetRequiredService<SqliteCaptureProcessingStore>();
            var historical = await upgradedStore.ReadRevisionAsync(original.State.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, historical.Pipeline.DependencyPolicy);
            Assert.IsTrue(SqliteCaptureProcessingStore.HasSameRevisionContent(historical, original with { PipelineJson = beta1PipelineJson }));
            var source = await upgradedStore.ReadReplaySourceAsync(request.CaptureId, request.PrimaryArtifactId, token).ConfigureAwait(false);
            Assert.AreEqual(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, source.Configuration.Pipeline.DependencyPolicy);

            var lease = await upgradedStore.ClaimReplayAsync("upgraded-worker", token).ConfigureAwait(false);
            Assert.IsNotNull(lease);
            Assert.AreEqual(queued.Execution.ExecutionId, lease.Execution.ExecutionId);
            Assert.AreEqual(receipt.CommittedManifestSha256, lease.RawCapture.CommittedManifestSha256);
            Assert.AreEqual(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, lease.Configuration.Pipeline.DependencyPolicy);
            var factory = upgradedHost.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var graph = factory.CreateRetainedGraph(lease.Configuration);
            try
            {
                Assert.AreEqual("preview", Assert.ContainsSingle(graph.Nodes).Id);
                Assert.IsTrue(historical.IsCompiledBy(graph));
            }
            finally
            {
                graph.DisposeSteps();
            }
            Assert.AreEqual(CapturePipelineDependencyPolicy.RejectEnabledHardDependent,
                factory.PreviewRetainedPlan(lease.Configuration).DependencyPolicy);

            using var beta1Profile = JsonDocument.Parse(beta1PipelineJson);
            var beta1Sha = CaptureContractJson.ComputeCanonicalJsonSha256(beta1Profile.RootElement);
            Assert.AreEqual(beta1Sha, RawCaptureDescriptorFactory.CreateProcessingProfile(lease.Configuration).Sha256);
            Assert.AreNotEqual(beta1Sha, RawCaptureDescriptorFactory.CreateProcessingProfile(configuration).Sha256);
            var upgradedOperations = upgradedHost.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            _ = await upgradedOperations.CancelReplayAsync(lease.Execution.ExecutionId, "cancel-prior-replay", "owner", null, token)
                .ConfigureAwait(false);
            var cancelled = await upgradedStore.CompleteReplayAsync(lease, CaptureLaneHandlerResult.Success, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphExecutionStatus.Cancelled, cancelled.Status);
            var replay = await ExecuteReplayAsync(upgradedHost, request, "new-replay").ConfigureAwait(false);
            Assert.AreEqual(original.State.RevisionId, replay.Execution.GraphRevisionId);
            Assert.AreEqual(original.State.LocalPlanIdentitySha256, replay.Execution.LocalPlanIdentitySha256);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
