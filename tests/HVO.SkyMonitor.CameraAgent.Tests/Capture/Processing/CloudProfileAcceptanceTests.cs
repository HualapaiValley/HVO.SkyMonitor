using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class CloudProfileAcceptanceTests
{
    private static readonly string[] CloudInput = ["$raw"];
    private static readonly JsonSerializerOptions OptionsJson = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task ShippedSampleFrameFactsLeavesRoomInEachQuadrant()
    {
        var config = await LoadAsync().ConfigureAwait(false);
        var options = config.Pipeline.Steps.Single(step => step.Type == FrameFactsPresentation.StepAlias)
            .Options!.Value.Deserialize<FrameFactsPresentationOptions>(OptionsJson)!;
        var provenance = new FrameFactsFactProvenance("sample-layout-test", "sample", "representative retained lineage");
        var facts = FrameFactsRetainedCatalog.Entries.Select(entry => entry.Definition.Key).Order(StringComparer.Ordinal)
            .Select(key =>
            {
                var text = key switch
                {
                    "lineage.catalog.name" => "HYG production celestial catalogue",
                    "lineage.catalog.version" => "hyg-v4.4-p4-s3-r1",
                    "lineage.calibration.version" => "virtual-sensor-calibration-fixture-v1",
                    "lineage.processing.version" => "cameraagent-processing-local-plan-v1",
                    "lineage.calibration.shortHash" or "lineage.processing.shortHash" => "0123456789AB",
                    _ => null
                };
                return text is null
                    ? new FrameFactsScalarV1(key, FrameFactsAvailability.Missing, FrameFactsValueKind.None, null, null, null, null, provenance)
                    : new FrameFactsScalarV1(key, FrameFactsAvailability.Available, FrameFactsValueKind.Text, text, null, null, null, provenance);
            }).ToArray();
        var snapshot = new FrameFactsSnapshotV1(FrameFactsSnapshotV1.CurrentVersion, string.Empty, facts);
        snapshot = snapshot with { IdentitySha256 = snapshot.ComputeIdentity() };
        var payload = FrameFactsPresentation.Create(new string('A', 64), snapshot, options);

        Assert.AreEqual(484, payload.WidthPixels);
        Assert.AreEqual(304, payload.HeightPixels);
        foreach (var corner in payload.RichText!.Corners)
        {
            using var layout = PresentationRichText.Layout(corner, payload.WidthPixels, payload.HeightPixels);
            Assert.IsFalse(layout.Path.IsEmpty, corner.Anchor.ToString());
            Assert.IsLessThanOrEqualTo(payload.WidthPixels / 2f - 12, layout.Panel.Width + corner.Inset, corner.Anchor.ToString());
            Assert.IsLessThanOrEqualTo(payload.HeightPixels / 2f - 12, layout.Panel.Height + corner.Inset, corner.Anchor.ToString());
        }
    }

    [TestMethod]
    public async Task ShippedVirtualSkyProfileEnablesOptionalCloudEvidenceAndRetainedLayers()
    {
        var config = await LoadAsync().ConfigureAwait(false);
        Assert.IsNotNull(config.Rig.Readout);
        Assert.AreEqual(12, config.Rig.Readout.SampleDepthBits);
        Assert.AreEqual(64d, config.Rig.Readout.BlackLevel);
        Assert.AreEqual(4095d, config.Rig.Readout.WhiteLevel);
        using var provider = ProcessingGraphOperationsTests.CreateProvider(Path.GetTempPath());
        var plan = provider.GetRequiredService<ICaptureProcessingPipelineFactory>().PreviewPlan(config);
        var cloud = plan.EffectiveNodes.SingleOrDefault(node => node.Alias == "CloudAssessment");
        Assert.IsNotNull(cloud, "The shipped VirtualSky profile must include image-derived cloud assessment.");
        var layer = plan.EffectiveNodes.Single(node => node.Alias == "CloudPresentationLayer");
        foreach (var node in new[] { cloud, layer })
        {
            Assert.IsFalse(node.Required);
            Assert.AreEqual(CaptureProcessingPersistenceMode.DurableLocal, node.Publication!.Persistence);
        }
        CollectionAssert.AreEqual(CloudInput, cloud.Dependencies!.ToArray());
        CollectionAssert.AreEqual(new[] { cloud.Id }, layer.Dependencies!.ToArray());
        Assert.AreEqual("references/cloud/clear-reference.manifest.json", config.Pipeline.Steps.Single(step => step.Type == "CloudAssessment").Options!.Value.GetProperty("clearReferenceManifestPath").GetString());
        Assert.AreEqual(config.Rig.Sensor.WidthPixels, layer.Options!.Value.GetProperty("widthPixels").GetInt32());
        Assert.AreEqual(config.Rig.Sensor.HeightPixels, layer.Options!.Value.GetProperty("heightPixels").GetInt32());
        Assert.IsTrue(layer.Options.Value.GetProperty("requireQuantifiedAssessment").GetBoolean());
        foreach (var alias in new[] { "OverlayManifest", "PresentationMaterializer" })
            CollectionAssert.Contains(plan.EffectiveNodes.Single(node => node.Alias == alias).Dependencies!.ToArray(), layer.Id);
        foreach (var node in plan.EffectiveNodes.Where(node => node.Alias is "Storage" or "Telemetry" or "RollingCombination" or "Preview"))
            CollectionAssert.DoesNotContain(node.Dependencies!.ToArray(), layer.Id);
    }

    internal static Task<CameraModuleConfig> LoadAsync() => new FileCameraAgentConfigurationLoader(
        Options.Create(new CameraAgentHostOptions
        {
            ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "cameraagent.sample.json"),
            AgentId = "cloud-acceptance",
            Observatory = new ObservatoryLocation(35.347, -113.878, 1000, "America/Phoenix")
        }), NullLogger<FileCameraAgentConfigurationLoader>.Instance).LoadAsync(CancellationToken.None);
}
