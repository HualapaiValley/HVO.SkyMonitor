using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task SavedSceneContentCreatesValidatedGenerationsAndPreservesRecoveryBindings()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-scene-content");
        var token = CancellationToken.None;
        var configuration = CreateProjectedSceneConfiguration();
        configuration = configuration with
        {
            Pipeline = configuration.Pipeline with
            {
                Steps = [.. configuration.Pipeline.Steps,
                    new("SceneStylePresentationLayerV1", "scene-layer", DependsOn: ["projected-scene"])]
            }
        };
        var deep = new SceneContentProfile(SceneContentSettings.DepthPresets["Deep"], ["CYG", "ORI"], ["LYR", "ORI"]);
        var fast = new SceneContentProfile(SceneContentSettings.DepthPresets["Fast"], ["LYR"], null);
        try
        {
            ProcessingGraphRevisionSnapshot first;
            using (var host = Open(deep))
            {
                await host.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
                var factory = host.GetRequiredService<ICaptureProcessingPipelineFactory>();
                var compiler = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
                compiler.Setup(value => value.CreateActiveProfileGraph(configuration))
                    .Returns(factory.CreateActiveProfileGraph);
                compiler.Setup(value => value.CreateActiveProfileGraph(It.Is<CameraModuleConfig>(
                        config => config.Pipeline != configuration.Pipeline)))
                    .Returns(factory.CreateActiveProfileGraph);
                using var operations = new ProcessingGraphOperationsCoordinator(compiler.Object,
                    host.GetRequiredService<SqliteCaptureProcessingStore>(),
                    host.GetRequiredService<IOptions<CameraAgentHostOptions>>(),
                    TimeProvider.System, host.GetRequiredService<ProcessingReplayWakeup>(),
                    sceneContent: host.GetRequiredService<SceneContentSettings>());

                first = await operations.SelectLiveRevisionAsync(configuration, retainedCapture: false, token).ConfigureAwait(false);
                compiler.Verify(value => value.CreateActiveProfileGraph(It.Is<CameraModuleConfig>(
                    config => config.Pipeline != configuration.Pipeline)), Times.Once);
                Assert.AreEqual("scene-content", first.State.Name);
                Assert.AreEqual(ProcessingGraphRevisionLifecycle.Validated, first.State.Lifecycle);
                Assert.IsNotNull(first.State.ValidatedUtc);
                AssertProfile(first, deep);
            }

            using (var host = Open(fast))
            {
                var operations = host.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var next = await operations.SelectLiveRevisionAsync(configuration, retainedCapture: false, token).ConfigureAwait(false);
                Assert.AreNotEqual(first.State.RevisionId, next.State.RevisionId);
                Assert.AreEqual(first.State.Revision + "-1", next.State.Revision);
                AssertProfile(next, fast);

                var pinned = await operations.SelectLiveRevisionAsync(configuration, retainedCapture: true, token,
                    first.State.RevisionId).ConfigureAwait(false);
                Assert.AreEqual(first.State.RevisionId, pinned.State.RevisionId);
                CollectionAssert.AreEqual(first.PipelineJson, pinned.PipelineJson);
                CollectionAssert.AreEqual(first.FrozenPlanJson, pinned.FrozenPlanJson);

                var retained = await operations.SelectLiveRevisionAsync(configuration, retainedCapture: true, token).ConfigureAwait(false);
                Assert.AreEqual(first.State.Revision, retained.State.RevisionId);
                Assert.IsNull(retained.Pipeline.Steps[0].Options);
                Assert.IsNull(retained.Pipeline.Steps[1].Options);
            }

            using var restored = Open(deep);
            var reused = await restored.GetRequiredService<ProcessingGraphOperationsCoordinator>()
                .SelectLiveRevisionAsync(configuration, retainedCapture: false, token).ConfigureAwait(false);
            Assert.AreEqual(first.State, reused.State);
            CollectionAssert.AreEqual(first.PipelineJson, reused.PipelineJson);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }

        ServiceProvider Open(SceneContentProfile profile) => CreateProvider(root, new Dictionary<string, string?>
        {
            [SceneContentSettings.ConfigurationKey] = SceneContentSettings.Serialize(profile)
        });

        void AssertProfile(ProcessingGraphRevisionSnapshot revision, SceneContentProfile profile)
        {
            var projected = CaptureProjectedSceneStager.ResolveOptions(configuration with { Pipeline = revision.Pipeline })!;
            Assert.AreEqual(profile.Depth.ProjectedSceneMaximumMagnitude, projected.MaximumMagnitude);
            Assert.AreEqual(profile.Depth.ProjectedSceneMaximumResults, projected.MaximumResults);
            CollectionAssert.AreEqual(profile.ConstellationIds.ToArray(), projected.ConstellationIds.ToArray());
            var style = SceneContentPipeline.ReadStyle(revision.Pipeline);
            Assert.AreEqual(profile.Depth.MaximumLabelMagnitude, style.MaximumLabelMagnitude);
            CollectionAssert.AreEqual((profile.PresentationSubset() ?? []).ToArray(), style.ConstellationIds.ToArray());
            Assert.IsTrue(style.DrawConstellationLines);
        }
    }
}
