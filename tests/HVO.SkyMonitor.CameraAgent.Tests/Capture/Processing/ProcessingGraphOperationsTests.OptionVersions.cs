using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    internal static CameraModuleConfig CreateCalibrationStrategyConfiguration(string? strategy)
    {
        var baseline = CreateConfiguration();
        return baseline with
        {
            Rig = baseline.Rig with { Sensor = baseline.Rig.Sensor with { PixelFormat = CameraPixelFormat.Mono16 } },
            Pipeline = new([
                new("Calibration", "calibration", Options: CalibrationOptions(strategy), DependsOn: ["$raw"]),
                new("Telemetry", "telemetry", DependsOn: ["calibration"])
            ])
        };
    }

    private static JsonElement? CalibrationOptions(string? strategy) => strategy switch
    {
        null => null,
        "SyntheticReferences" => JsonSerializer.SerializeToElement(new
        {
            Strategy = strategy,
            SyntheticCalibration = new SyntheticCalibrationModelV1()
        }),
        _ => JsonSerializer.SerializeToElement(new { Strategy = strategy, future = new { keep = 17 } })
    };

    internal static async Task ReplaceStoredCalibrationPinAsync(string root, ProcessingGraphRevisionSnapshot snapshot, string? version)
    {
        var definition = JsonNode.Parse(snapshot.DefinitionJson)!;
        var nodes = definition["nodes"]!.AsArray();
        var calibration = nodes.Single(static node => node!["id"]!.GetValue<string>() == "calibration")!;
        if (version is null)
            Assert.IsTrue(nodes.Remove(calibration));
        else
            calibration["stepVersion"] = version;

        using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE processing_graph_revisions SET definition_json = $definition WHERE revision_id = $revision;";
        command.Parameters.AddWithValue("$definition", JsonSerializer.SerializeToUtf8Bytes(definition));
        command.Parameters.AddWithValue("$revision", snapshot.State.RevisionId);
        Assert.AreEqual(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("None", "CalibrationLibrary", "reference-calibration-linear16-v2")]
    [DataRow("CalibrationLibrary", "None", "linear-normalization-none-v1")]
    [DataRow(null, "CalibrationLibrary", "reference-calibration-linear16-v2")]
    [DataRow("CalibrationLibrary", null, "linear-normalization-none-v1")]
    [DataRow("None", "SyntheticReferences", "reference-calibration-linear16-v2")]
    [DataRow("SyntheticReferences", "None", "linear-normalization-none-v1")]
    public async Task SaveRetainedCalibrationStrategyChangeRecordsTheSelectedProducer(
        string? storedStrategy, string? selectedStrategy, string selectedProducer)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-calibration-producer");
        try
        {
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var initial = await operations.EnsureConfiguredBasicAsync(CreateCalibrationStrategyConfiguration(storedStrategy), CancellationToken.None).ConfigureAwait(false);
            var source = (await operations.ReadRevisionSourceAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false))!;
            var candidate = source.Pipeline with
            {
                Steps = [source.Pipeline.Steps[0] with { Options = CalibrationOptions(selectedStrategy) }, source.Pipeline.Steps[1]]
            };
            var saved = await operations.CreateRevisionFromSourceAsync(
                "calibration", "2", candidate, source.NodeVersions, "save-strategy", "operator", null, CancellationToken.None).ConfigureAwait(false);
            var result = (await operations.ReadRevisionSourceAsync(saved.RevisionId, CancellationToken.None).ConfigureAwait(false))!;

            Assert.AreEqual(ProcessingGraphRevisionLifecycle.Draft, saved.Lifecycle);
            Assert.AreNotEqual(selectedProducer, source.NodeVersions.Find(candidate.Steps[0]));
            Assert.AreEqual(selectedProducer, result.NodeVersions.Find(candidate.Steps[0]));
            Assert.AreEqual(source.NodeVersions.Find(candidate.Steps[1]), result.NodeVersions.Find(candidate.Steps[1]));
            Assert.AreEqual(initial.ActiveRevisionId, (await operations.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false)).ActiveRevisionId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("legacy-calibration-v0", "CalibrationLibrary")]
    [DataRow("reference-calibration-linear16-v2", "None")]
    public async Task SaveRetainedCalibrationRejectsProducerDrift(string storedProducer, string selectedStrategy)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-calibration-drift");
        try
        {
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var initial = await operations.EnsureConfiguredBasicAsync(CreateCalibrationStrategyConfiguration("None"), CancellationToken.None).ConfigureAwait(false);
            var snapshot = await operations.ReadRevisionSnapshotAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            await ReplaceStoredCalibrationPinAsync(root, snapshot, storedProducer).ConfigureAwait(false);
            var source = (await operations.ReadRevisionSourceAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false))!;
            var candidate = CreateCalibrationStrategyConfiguration(selectedStrategy).Pipeline;

            Assert.AreEqual(storedProducer, source.NodeVersions.Find(candidate.Steps[0]));
            var failure = await Assert.ThrowsExactlyAsync<ProcessingGraphProducerChangeException>(() => operations.CreateRevisionFromSourceAsync(
                "calibration", "2", candidate, source.NodeVersions, "reject-drift", "operator", null, CancellationToken.None).AsTask()).ConfigureAwait(false);
            StringAssert.Contains(failure.Message, storedProducer, StringComparison.Ordinal);
            Assert.HasCount(initial.Revisions.Count, (await operations.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false)).Revisions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void RetainedCalibrationRejectsACompiledDefaultChangeWithoutAnAuthoredEdit()
    {
        var pipeline = CreateCalibrationStrategyConfiguration(strategy: null).Pipeline;
        var stored = CompiledPins(CalibrationOptionDescriptors.Normalization.StepVersion, "None");
        var candidate = CompiledPins(CalibrationOptionDescriptors.References.StepVersion, "CalibrationLibrary");

        Assert.ThrowsExactly<ProcessingGraphProducerChangeException>(() => stored.EnsureRetainedProducers(candidate));

        ProcessingGraphNodeVersions CompiledPins(string version, string strategy) => new(
            JsonSerializer.SerializeToElement(new
            {
                nodes = new[]
                {
                    new { id = "calibration", stepAlias = "Calibration", stepVersion = version, effectiveOptions = new { strategy } }
                }
            }), pipeline);
    }

    [TestMethod]
    public async Task ReadRevisionSourceRejectsAPipelineNodeWithoutACanonicalProducer()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-missing-producer");
        try
        {
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var initial = await operations.EnsureConfiguredBasicAsync(CreateCalibrationStrategyConfiguration("None"), CancellationToken.None).ConfigureAwait(false);
            var snapshot = await operations.ReadRevisionSnapshotAsync(initial.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
            await ReplaceStoredCalibrationPinAsync(root, snapshot, version: null).ConfigureAwait(false);

            var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                operations.ReadRevisionSourceAsync(initial.ActiveRevisionId, CancellationToken.None).AsTask()).ConfigureAwait(false);
            StringAssert.Contains(failure.Message, "no corresponding producer", StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("cameraagent.standalone-w6.json", "48279F04C32D20D3A3B5BD2E24D16A754AF47C40982668A5367569A21102287C")]
    [DataRow("cameraagent.standalone-w6-mono8.json", "0E90EBCFB3B2E4062C33FB1A42C92A9AA04654D9DC553C6F6A028148805C872F")]
    public async Task OpeningShippedPipelineWithProducerPinsPreservesNoOpIdentities(string fileName, string baseline)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-option-identity");
        try
        {
            var loader = new FileCameraAgentConfigurationLoader(Options.Create(new CameraAgentHostOptions
            {
                ConfigFilePath = Path.Combine(AppContext.BaseDirectory, fileName),
                Observatory = new(35.5599378, -113.9119818, 520, "America/Phoenix")
            }), NullLogger<FileCameraAgentConfigurationLoader>.Instance);
            var config = await loader.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var original = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var source = (await operations.ReadRevisionSourceAsync(original.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false))!;
            var draft = ProcessingGraphDraftModel.FromPipeline(source.Pipeline, source.State.RevisionId, "copy", "1", source.NodeVersions);
            Assert.IsTrue(draft.TryBuild(out var candidate, out var errors), string.Join(" ", errors));
            Assert.IsFalse(draft.HasGraphChanges(candidate));
            var before = factory.PreviewPlan(config with { Pipeline = source.Pipeline });
            var after = factory.PreviewPlan(config with { Pipeline = candidate });
            Assert.AreEqual(before.DesiredSha256, after.DesiredSha256);
            Assert.AreEqual(before.EffectiveSha256, after.EffectiveSha256);
            Assert.IsFalse(JsonSerializer.SerializeToElement(after).TryGetProperty(nameof(after.NodeVersions), out _));
            var saved = await operations.CreateRevisionFromSourceAsync("copy", "1", candidate, source.NodeVersions, "copy", "operator", null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(source.State.DefinitionIdentitySha256, saved.DefinitionIdentitySha256);
            Assert.AreEqual(source.State.SharedPlanIdentitySha256, saved.SharedPlanIdentitySha256);
            Assert.AreEqual(source.State.LocalPlanIdentitySha256, saved.LocalPlanIdentitySha256);
            // Pinned against the shipped profiles to catch identity drift on both sides of the round trip.
            string[] identities = [saved.DefinitionIdentitySha256, saved.SharedPlanIdentitySha256, saved.LocalPlanIdentitySha256, after.DesiredSha256, after.EffectiveSha256];
            Assert.AreEqual(baseline, CaptureContractJson.ComputeCanonicalJsonSha256(identities), string.Join(' ', identities));
        }
        finally { Directory.Delete(root, true); }
    }
}
