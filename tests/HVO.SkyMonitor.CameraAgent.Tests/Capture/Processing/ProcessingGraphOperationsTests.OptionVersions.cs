using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    // Compile and persist the same alias with an older producer, then reopen with the normal registrations.
    internal static async Task<ProcessingGraphRevisionSnapshot> SeedSceneVersionAsync(string root, CameraModuleConfig config, string version)
    {
        using var provider = CreateProvider(root, configureServices: services =>
        {
            var descriptor = services.Single(service => service.ImplementationInstance is CaptureProcessingStepRegistration { Alias: "ScenePresentationLayer" });
            var registration = (CaptureProcessingStepRegistration)descriptor.ImplementationInstance!;
            services.Remove(descriptor);
            services.AddSingleton(registration with { ImplementationType = typeof(RetainedSceneStep) });
            services.AddSingleton(new RetainedVersion(version));
        });
        await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
        var registry = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
        return await operations.ReadRevisionSnapshotAsync(registry.ActiveRevisionId, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record RetainedVersion(string Value);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "The pipeline factory activates the registered producer type when compiling the retained revision.")]
    private sealed class RetainedSceneStep(CaptureProcessingStepMetadata metadata, ScenePresentationLayerProcessingStepOptions options, RetainedVersion version)
        : ScenePresentationLayerCaptureProcessingStep(metadata, options)
    {
        protected override string ProducerVersion => version.Value;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StoredProducerSurvivesRestartAndExplicitSceneUpgradePreservesSourceAndWiring(bool useV12)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-option-upgrade");
        try
        {
            var config = MaterializerConfiguration();
            var descriptor = useV12 ? ProcessingNodeOptionsDescriptors.ScenePresentationLayerV12 : ProcessingNodeOptionsDescriptors.ScenePresentationLayerV13;
            var original = await SeedSceneVersionAsync(root, config, descriptor.StepVersion).ConfigureAwait(false);
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var installed = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            Assert.AreNotEqual(original.State.RevisionId, installed.ConfiguredBasicRevisionId);
            var source = (await operations.ReadRevisionSourceAsync(original.State.RevisionId, CancellationToken.None).ConfigureAwait(false))!;
            Assert.AreEqual(descriptor.StepVersion, source.NodeVersions.Find("scene-layer", "ScenePresentationLayer"));
            var model = ProcessingGraphDraftModel.FromPipeline(source.Pipeline, source.State.RevisionId, "converted", "1", source.NodeVersions);
            Assert.AreSame(descriptor, model.Nodes.Single(node => node.Id == "scene-layer").OptionsDescriptor);

            var service = Services.CameraAgentProcessingGraphUiServiceTests.CreateService(operations, true,
                provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), configuration: config);
            var preview = await service.PreviewAsync(source.Pipeline, source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            var rejected = await service.CreateRevisionAsync("converted", "1", source.Pipeline, "rejected", null, source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, preview.Kind);
            StringAssert.Contains(preview.Message!, "scene-layer", StringComparison.Ordinal);
            StringAssert.Contains(preview.Message!, descriptor.StepVersion, StringComparison.Ordinal);
            StringAssert.Contains(preview.Message!, PresentationLayerProducers.SceneProducerVersion, StringComparison.Ordinal);
            StringAssert.Contains(preview.Message!, "explicit upgrade or conversion", StringComparison.Ordinal);
            Assert.AreEqual(OperatorUiResultKind.Invalid, rejected.Kind);
            Assert.AreEqual(preview.Message, rejected.Message);
            Assert.HasCount(installed.Revisions.Count, (await operations.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false)).Revisions);

            var upgraded = model.UpgradeSceneStyle(source.Pipeline);
            var converted = await service.PreviewAsync(upgraded, source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(converted.IsSuccess, converted.Message);
            var saved = await service.CreateRevisionAsync("converted", "1", upgraded, "accepted", null, source.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(saved.IsSuccess, saved.Message);
            Assert.AreNotEqual(source.State.RevisionId, saved.Value!.RevisionId);
            var result = (await operations.ReadRevisionSourceAsync(saved.Value.RevisionId, CancellationToken.None).ConfigureAwait(false))!;
            Assert.AreEqual(SceneStylePresentation.ProducerVersion, result.NodeVersions.Find("scene-layer", SceneStylePresentation.StepAlias));
            foreach (var step in source.Pipeline.Steps)
                CollectionAssert.AreEqual(step.DependsOn!.ToArray(), result.Pipeline.Steps.Single(node => node.Id == step.Id).DependsOn!.ToArray());
            Assert.IsTrue(result.Pipeline.Steps.Where(step => step.Type is "OverlayManifest" or "PresentationMaterializer")
                .All(step => step.Options!.Value.GetProperty("useSceneStyle").GetBoolean()));
            var style = result.Pipeline.Steps.Single(step => step.Id == "scene-layer");
            if (useV12) Assert.IsFalse(style.Options!.Value.GetProperty("expectedPositionDiagnostics").GetBoolean());

            var retained = await operations.ReadRevisionSnapshotAsync(original.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(original.PipelineJson, retained.PipelineJson);
            CollectionAssert.AreEqual(original.DefinitionJson, retained.DefinitionJson);
            CollectionAssert.AreEqual(original.FrozenPlanJson, retained.FrozenPlanJson);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ExplicitFrameFactsConversionKeepsTheOtherProducerPins()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-facts-producer");
        try
        {
            var config = MaterializerConfiguration();
            var historical = await SeedSceneVersionAsync(root, config, ProcessingNodeOptionsDescriptors.ScenePresentationLayerV13.StepVersion).ConfigureAwait(false);
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await operations.EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            var service = Services.CameraAgentProcessingGraphUiServiceTests.CreateService(operations, true,
                provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), configuration: config);
            var facts = FrameFactsDraftConversion.Convert(historical.Pipeline);
            var blocked = await service.PreviewAsync(facts, historical.State.RevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Invalid, blocked.Kind);
            StringAssert.Contains(blocked.Message!, "scene-layer", StringComparison.Ordinal);
            var preview = await service.PreviewAsync(facts, registry.ConfiguredBasicRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(preview.IsSuccess, preview.Message);
            var saved = await service.CreateRevisionAsync("facts", "1", facts, "convert", null, registry.ConfiguredBasicRevisionId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(saved.IsSuccess, saved.Message);
            var result = (await operations.ReadRevisionSourceAsync(saved.Value!.RevisionId, CancellationToken.None).ConfigureAwait(false))!;
            Assert.AreEqual(FrameFactsPresentation.ProducerVersion, result.NodeVersions.Find("environment", FrameFactsPresentation.StepAlias));
            Assert.AreEqual(PresentationLayerProducers.SceneProducerVersion, result.NodeVersions.Find("scene-layer", "ScenePresentationLayer"));
            Assert.IsTrue(result.Pipeline.Steps.Where(step => step.Type is "OverlayManifest" or "PresentationMaterializer")
                .All(step => step.Options!.Value.EnumerateObject().Single(property => property.Name.Equals("useRichFrameFacts", StringComparison.OrdinalIgnoreCase)).Value.GetBoolean()));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow("cameraagent.standalone-w6.json", "3433567E31A46BC9540428801CCE9CA7043477B4DAFB97210F1C94EC2ACBAB7C")]
    [DataRow("cameraagent.standalone-w6-mono8.json", "3BD8B7876E5156F2D393EEC20432D3560A25C1902140F5E2635B1266338A43B9")]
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
            // Independently compiled at bcdf7890. This also catches identities changing on both sides of the round trip.
            string[] identities = [saved.DefinitionIdentitySha256, saved.SharedPlanIdentitySha256, saved.LocalPlanIdentitySha256, after.DesiredSha256, after.EffectiveSha256];
            Assert.AreEqual(baseline, CaptureContractJson.ComputeCanonicalJsonSha256(identities), string.Join(' ', identities));
        }
        finally { Directory.Delete(root, true); }
    }
}
