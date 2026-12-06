using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    private static readonly string[] RetiredGraphSurvivors = ["preview", "telemetry"];
    private static readonly string[] SurvivingTelemetryInputs = ["preview"];

    // Exercise a restart with a stored active graph. Keep a consumer with a surviving
    // input, and drop both a retired node and a consumer that relied on it entirely.
    [TestMethod]
    [DataRow("ScenePresentationLayer")]
    [DataRow("EnvironmentPresentationLayer")]
    [DataRow("Annotation")]
    [DataRow("projected-annotation-v5")]
    public async Task StoredRetiredPresentationIsLoggedAndRemainingGraphRunsAfterRestart(string retiredKind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-presentation");
        try
        {
            var preview = new CaptureProcessingStepConfig("Preview", "preview", DependsOn: ["$raw"]);
            var config = CreateConfiguration() with { Pipeline = new([preview]) };
            string revisionId;
            byte[] frozenPipeline;
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
                var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var registry = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
                var historical = new CapturePipelineConfig(
                [
                    preview,
                    preview with { Id = "retired", Options = JsonSerializer.SerializeToElement(new { outputVariant = "old-preview" }) },
                    new("JpegEncoding", "dependent", DependsOn: ["retired"],
                        Options: JsonSerializer.SerializeToElement(new { sourceRole = "Preview" })),
                    new("Telemetry", "telemetry", DependsOn: ["preview", "retired", "dependent"])
                ]);
                var revision = await operations.CreateRevisionAsync("historical", "1", historical, "create", "owner-test", null, token)
                    .ConfigureAwait(false);
                await operations.ValidateRevisionAsync(revision.RevisionId, "validate", "owner-test", null, token).ConfigureAwait(false);
                await operations.ActivateRevisionAsync(revision.RevisionId, registry.StateVersion, "activate", "owner-test", null, token)
                    .ConfigureAwait(false);
                revisionId = revision.RevisionId;
                var snapshot = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);

                // Model the retired registration as it was spelled on disk.
                var pipeline = JsonNode.Parse(snapshot.PipelineJson)!;
                pipeline["steps"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == "retired")!["type"] = retiredKind;
                var definition = JsonNode.Parse(snapshot.DefinitionJson)!;
                definition["nodes"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == "retired")!["stepAlias"] = retiredKind;
                frozenPipeline = JsonSerializer.SerializeToUtf8Bytes(pipeline);
                using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
                await connection.OpenAsync(token).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE processing_graph_revisions SET pipeline_json = $pipeline, definition_json = $definition
                    WHERE revision_id = $id;
                    """;
                command.Parameters.AddWithValue("$pipeline", frozenPipeline);
                command.Parameters.AddWithValue("$definition", JsonSerializer.SerializeToUtf8Bytes(definition));
                command.Parameters.AddWithValue("$id", revisionId);
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            var logger = new RetiredGraphLogger();
            using var restarted = CreateProvider(root,
                configureServices: services => services.AddSingleton<ILogger<CaptureProcessingPipelineFactory>>(logger));
            var ingress = restarted.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var current = restarted.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            await current.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);

            var source = await current.ReadRevisionSourceAsync(revisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(source);
            CollectionAssert.AreEqual(RetiredGraphSurvivors, source.Pipeline.Steps.Select(step => step.Id).ToArray());
            CollectionAssert.AreEqual(SurvivingTelemetryInputs, source.Pipeline.Steps.Single(step => step.Id == "telemetry").DependsOn!.ToArray());
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 &&
                entry.Message.Contains("retired", StringComparison.Ordinal) && entry.Message.Contains(retiredKind, StringComparison.Ordinal)));
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2017 && entry.Message.Contains("dependent", StringComparison.Ordinal)));

            var receipt = await ingress.AcceptAsync(config, CreateSubmission(), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            await CompleteLiveAsync(restarted, config).ConfigureAwait(false);
            var executionId = await current.ReadLiveExecutionIdAsync(receipt.Manifest.Descriptor.Capture.CaptureId, token).ConfigureAwait(false);
            Assert.IsNotNull(executionId);
            var execution = await current.ReadExecutionDetailAsync(executionId.Value, token).ConfigureAwait(false);
            Assert.IsNotNull(execution);
            CollectionAssert.AreEquivalent(RetiredGraphSurvivors, execution.Nodes.Select(node => node.NodeId).ToArray());
            Assert.IsTrue(execution.Nodes.All(node => node.Status == nameof(DurableProcessingNodeStatus.Completed)));
            Assert.ContainsSingle(execution.Nodes.Single(node => node.NodeId == "preview").Outputs);
            var original = await current.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(frozenPipeline, original.PipelineJson);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RetiredGraphLogger : ILogger<CaptureProcessingPipelineFactory>
    {
        public List<(int Id, string Message)> Notices { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Notices.Add((eventId.Id, formatter(state, exception)));
        }
    }
}
