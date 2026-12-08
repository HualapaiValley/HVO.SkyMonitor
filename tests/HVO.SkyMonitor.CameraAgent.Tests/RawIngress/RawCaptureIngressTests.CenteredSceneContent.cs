using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    private static readonly string[] SourcePredictionConstellationIds = ["CAS"];

    [TestMethod]
    public async Task CenteredSceneContentFreezesSourcePredictionOptionsThroughJournalRecovery()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        var centered = CenteredConfiguration("physical");
        var config = centered with
        {
            Pipeline = centered.Pipeline with
            {
                Steps = [.. centered.Pipeline.Steps, new("ProjectedScene", "scene", DependsOn: ["$raw"],
                    Options: JsonSerializer.SerializeToElement(new
                    {
                        maximumMagnitude = 4.0, maximumResults = 23, constellationIds = SourcePredictionConstellationIds,
                        astronomyAlgorithmVersion = "source-prediction-v1"
                    })),
                    new("Storage", "storage", DependsOn: ["$raw", "scene"])]
            }
        };
        var when = Timestamp(1);
        var location = config.DeploymentLocation!;
        var catalog = new CenteredSceneCatalog(new CelestialCatalogObject("source-star", "Source star",
            AstronomyTime.LocalMeanSiderealDegrees(when, location.LongitudeDegrees) / 15, location.LatitudeDegrees, 0, 1));
        var topology = new InMemoryConstellationTopology([], new("centered-fixture", "v1",
            new Uri("https://example.invalid/topology"), new string('B', 64), "fixture", "v1"));
        try
        {
            ExposureKey key;
            string revisionId;
            using (var host = Open("Deep"))
            {
                var ingress = (RawCaptureIngress)host.GetRequiredService<IRawCaptureIngress>();
                await ingress.InitializeAsync(token).ConfigureAwait(false);
                var stager = MakeStager(host);
                var reservation = await ingress.ReserveCenteredAsync(config, stager.FrozenResources, null, token).ConfigureAwait(false);
                Assert.AreEqual("scene-content", reservation.Revision.State.Name);
                AssertSourceOptions(reservation.Revision.CenteredPredictionOptions);
                AssertSourceOptions(reservation.Pending.Run.CenteredPredictionOptions);
                var presentation = CaptureProjectedSceneStager.ResolveOptions(reservation.Pending.Run.Configuration)!;
                Assert.AreEqual(8.0, presentation.MaximumMagnitude);
                Assert.AreEqual(5000, presentation.MaximumResults);
                Assert.AreEqual("ORI", presentation.ConstellationIds.Single());

                var source = reservation.Pending.Key;
                await ingress.DispatchCenteredAsync(source, CenteredTestSettings, null, "physical-fixture", token).ConfigureAwait(false);
                var receipt = await ingress.AcceptCenteredAsync(config, CenteredSubmission(when), reservation, token).ConfigureAwait(false);
                key = new(source.Camera, source.RunId, receipt.Manifest.Descriptor.Capture.CaptureId);
                revisionId = reservation.Revision.State.RevisionId;
                Assert.AreEqual(revisionId, receipt.Manifest.CaptureGraphRevisionId);
            }

            using var restarted = Open("Fast");
            var recoveredIngress = (RawCaptureIngress)restarted.GetRequiredService<IRawCaptureIngress>();
            await recoveredIngress.InitializeAsync(token).ConfigureAwait(false);
            var evidence = await recoveredIngress.ReadCenteredRawAsync(key, token).ConfigureAwait(false);
            Assert.IsNotNull(evidence);
            Assert.IsTrue(evidence.IsCommitted);
            Assert.AreEqual(revisionId, evidence.Run.GraphRevisionId);
            AssertSourceOptions(evidence.Run.CenteredPredictionOptions);

            var provider = new CenteredExposureSceneProvider(recoveredIngress, MakeStager(restarted), catalog,
                () => new CenteredSceneTestLocation(location), topology);
            var facts = await provider.ReadPredictionFactsAsync(key, token).ConfigureAwait(false);
            Assert.IsNotNull(facts);
            AssertSourceOptions(facts.PredictionOptions);
            var prediction = await provider.ResolvePredictionsAsync(facts, token).ConfigureAwait(false);
            Assert.IsNotNull(prediction);
            Assert.AreEqual(ProjectedSceneKind.Predicted, prediction.Kind);
            Assert.AreEqual(4.0, prediction.Selection.MaximumMagnitude);
            Assert.AreEqual(23, prediction.Selection.MaximumResults);
            Assert.AreEqual("CAS", prediction.Selection.ConstellationIds.Single());
            Assert.AreEqual("source-prediction-v1", prediction.AstronomyAlgorithmVersion);
            Assert.AreEqual("source-star", prediction.Objects.Single().Id);
        }
        finally { DeleteRoot(root); }

        ServiceProvider Open(string preset) => ProcessingGraphOperationsTests.CreateProvider(root, new Dictionary<string, string?>
        {
            [SceneContentSettings.ConfigurationKey] = SceneContentSettings.Serialize(
                new(SceneContentSettings.DepthPresets[preset], ["ORI"], null))
        });

        CaptureProjectedSceneStager MakeStager(IServiceProvider host)
            => new(host.GetRequiredService<IProjectedSceneStagingStore>(), catalog, topology);

        static void AssertSourceOptions(ProjectedSceneCaptureProcessingStepOptions? options)
        {
            Assert.IsNotNull(options);
            Assert.AreEqual(4.0, options.MaximumMagnitude);
            Assert.AreEqual(23, options.MaximumResults);
            Assert.AreEqual("CAS", options.ConstellationIds.Single());
            Assert.AreEqual("source-prediction-v1", options.AstronomyAlgorithmVersion);
        }
    }
}
