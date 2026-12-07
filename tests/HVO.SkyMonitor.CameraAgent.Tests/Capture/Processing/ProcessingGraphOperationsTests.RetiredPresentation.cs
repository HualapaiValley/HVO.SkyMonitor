using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    private static readonly string[] RetiredGraphSurvivors = ["preview", "telemetry"];
    private static readonly string[] SurvivingTelemetryInputs = ["preview"];
    private static readonly string[] InstallerStorageInputs = ["$raw", "ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview"];
    private static readonly string[] InstallerTelemetryInputs = ["ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview", "LocalStorage", "ArchiveStorage"];
    private static readonly JsonSerializerOptions InstallerPipelineJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [TestMethod]
    [DataRow("ScenePresentationLayer")]
    [DataRow("EnvironmentPresentationLayer")]
    [DataRow("Annotation")]
    [DataRow("projected-annotation-v5")]
    public void CreateGraphRejectsRetiredPresentationInNewProposals(string kind)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-proposal");
        try
        {
            using var provider = CreateProvider(root);
            var config = CreateConfiguration() with
            {
                Pipeline = new([new("Preview", "preview", DependsOn: ["$raw"]), new(kind, "retired", DependsOn: ["$raw"], Enabled: false)])
            };
            var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
                provider.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateGraph(config));
            StringAssert.Contains(error.Message, $"'{kind}' is retired", StringComparison.Ordinal);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Beta1InstallerGraphsPruneConsumersThatStillHaveInputs(int generation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-installer-graph");
        try
        {
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(generation, config, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();
            using var provider = CreateProvider(root, configureServices: services =>
            {
                services.AddSingleton<ILogger<CaptureProcessingPipelineFactory>>(logger);
                services.AddSingleton<ICelestialCatalog>(new QueryFixtureCatalog());
                services.AddCameraModule<VirtualSkyCameraModule>("VirtualSky");
            });
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            await provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>().InitializeAsync(historical, token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var configured = await operations.EnsureConfiguredBasicAsync(historical, token).ConfigureAwait(false);
            var basic = await operations.ReadRevisionSnapshotAsync(configured.ConfiguredBasicRevisionId, token).ConfigureAwait(false);
            AssertInstallerGraphProjection(basic.Pipeline);
            AssertInstallerGraphNotices(logger);

            var (revisionId, pipelineJson, definitionJson) = await StoreBeta1RevisionAsync(
                root, operations, configured, config, historical.Pipeline, active: false, token).ConfigureAwait(false);
            logger.Notices.Clear();
            var source = await operations.ReadRevisionSourceAsync(revisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(source);
            AssertInstallerGraphProjection(source.Pipeline);
            AssertInstallerGraphNotices(logger);

            var stored = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(pipelineJson, stored.PipelineJson);
            CollectionAssert.AreEqual(definitionJson, stored.DefinitionJson);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    public async Task ValidatedBeta1InstallerRevisionCanBeActivated()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-activation");
        try
        {
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(2, config, token).ConfigureAwait(false);
            var configured = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
            var (revisionId, pipelineJson, definitionJson) = await StoreBeta1RevisionAsync(
                root, operations, configured, config, historical.Pipeline, active: false, token).ConfigureAwait(false);

            var active = await operations.ActivateRevisionAsync(
                revisionId, configured.StateVersion, "activate-beta1", "owner-test", null, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.Named, active.Mode);
            Assert.AreEqual(revisionId, active.ActiveRevisionId);
            var stored = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(pipelineJson, stored.PipelineJson);
            CollectionAssert.AreEqual(definitionJson, stored.DefinitionJson);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    public async Task ActiveBeta1InstallerRevisionDoesNotReportSupersessionAfterRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-supersession");
        try
        {
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(2, config, token).ConfigureAwait(false);
            string revisionId;
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
                var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var configured = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
                (revisionId, _, _) = await StoreBeta1RevisionAsync(
                    root, operations, configured, config, historical.Pipeline, active: true, token).ConfigureAwait(false);
            }

            using var restarted = CreateProvider(root);
            await restarted.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var current = restarted.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await current.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.Named, registry.Mode);
            Assert.AreEqual(revisionId, registry.ActiveRevisionId);
            Assert.IsNull(await current.FindSupersededActiveRevisionAsync(token).ConfigureAwait(false));
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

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
                await WriteHistoricalGraphAsync(root, revisionId, frozenPipeline,
                    JsonSerializer.SerializeToUtf8Bytes(definition), token).ConfigureAwait(false);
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

    private static Task<CameraModuleConfig> ReadInstallerGraphAsync(int generation, CancellationToken token)
        => new FileCameraAgentConfigurationLoader(
            Options.Create(new CameraAgentHostOptions
            {
                ConfigFilePath = InstallerFixturePath(generation),
                Observatory = new ObservatoryLocation(0, 0, 0, "UTC")
            }), NullLogger<FileCameraAgentConfigurationLoader>.Instance).LoadAsync(token);

    private static async Task<CameraModuleConfig> ReadBeta1SiloGraphAsync(int generation, CameraModuleConfig current, CancellationToken token)
    {
        // The frozen beta.1 fixtures record filesystem options. Silo installs used the same edges and current storage options.
        using var fixture = JsonDocument.Parse(await File.ReadAllBytesAsync(InstallerFixturePath(generation), token).ConfigureAwait(false));
        var pipeline = fixture.RootElement.GetProperty("pipeline").Deserialize<CapturePipelineConfig>(InstallerPipelineJson)!;
        var storage = current.Pipeline.Steps.Where(step => step.Type == "Storage").ToDictionary(step => step.Id!);
        return current with
        {
            Pipeline = pipeline with
            {
                Steps = pipeline.Steps.Select(step => storage.TryGetValue(step.Id!, out var matching)
                    ? step with { Options = matching.Options } : step).ToArray()
            }
        };
    }

    private static string InstallerFixturePath(int generation)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "installer-configuration-defaults",
            $"installer-defaults-{generation}.camera-module.json");

    private static async Task<(string RevisionId, byte[] PipelineJson, byte[] DefinitionJson)> StoreBeta1RevisionAsync(
        string root, ProcessingGraphOperationsCoordinator operations, ProcessingGraphRegistryState registry,
        CameraModuleConfig current, CapturePipelineConfig historical, bool active, CancellationToken token)
    {
        var historicalSteps = historical.Steps.ToDictionary(step => step.Id!);
        var shape = current.Pipeline with
        {
            Steps = current.Pipeline.Steps.Where(step => historicalSteps.ContainsKey(step.Id!))
                .Select(step => step with { DependsOn = historicalSteps[step.Id!].DependsOn }).ToArray()
        };
        var revision = await operations.CreateRevisionAsync("beta1", "1", shape, "create-beta1", "owner-test", null, token).ConfigureAwait(false);
        var revisionId = revision.RevisionId;
        await operations.ValidateRevisionAsync(revisionId, "validate-beta1", "owner-test", null, token).ConfigureAwait(false);
        if (active)
            await operations.ActivateRevisionAsync(revisionId, registry.StateVersion, "activate-beta1", "owner-test", null, token).ConfigureAwait(false);

        // Seed a pre-upgrade row through the real registry, then restore the historical pipeline and aliases.
        // The stored plans still describe the original dependency set, including the presentation inputs.
        var snapshot = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
        var definition = JsonNode.Parse(snapshot.DefinitionJson)!;
        foreach (var node in definition["nodes"]!.AsArray())
            node!["stepAlias"] = historicalSteps[node["id"]!.GetValue<string>()].Type;
        var pipelineJson = JsonSerializer.SerializeToUtf8Bytes(CaptureContractJson.SerializeToElement(historical));
        var definitionJson = JsonSerializer.SerializeToUtf8Bytes(definition);
        await WriteHistoricalGraphAsync(root, revisionId, pipelineJson, definitionJson, token).ConfigureAwait(false);
        return (revisionId, pipelineJson, definitionJson);
    }

    private static async Task WriteHistoricalGraphAsync(
        string root, string revisionId, byte[] pipelineJson, byte[] definitionJson, CancellationToken token)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE processing_graph_revisions SET pipeline_json = $pipeline, definition_json = $definition
            WHERE revision_id = $id;
            """;
        command.Parameters.AddWithValue("$pipeline", pipelineJson);
        command.Parameters.AddWithValue("$definition", definitionJson);
        command.Parameters.AddWithValue("$id", revisionId);
        Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
    }

    private static void AssertInstallerGraphProjection(CapturePipelineConfig pipeline)
    {
        foreach (var id in new[] { "ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer" })
            Assert.IsFalse(pipeline.Steps.Any(step => step.Id == id), id);
        CollectionAssert.AreEqual(InstallerStorageInputs,
            pipeline.Steps.Single(step => step.Id == "LocalStorage").DependsOn!.ToArray());
        CollectionAssert.AreEqual(InstallerTelemetryInputs,
            pipeline.Steps.Single(step => step.Id == "Telemetry").DependsOn!.ToArray());
    }

    private static void AssertInstallerGraphNotices(RetiredGraphLogger logger)
    {
        Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 && entry.Message.Contains("ScenePresentationLayer", StringComparison.Ordinal)));
        Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 && entry.Message.Contains("EnvironmentPresentationLayer", StringComparison.Ordinal)));
        foreach (var consumer in new[] { "OverlayManifest", "PresentationMaterializer" })
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2017 && entry.Message.Contains(consumer, StringComparison.Ordinal)), consumer);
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
