using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "NightlyProducts")]
public sealed class InstallerNightlySourceTests
{
    private static readonly JsonSerializerOptions CameraJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [TestMethod]
    public void FreshInstalledGraphCompilesAnEligibleFixedTransferBeforeAnyCapture()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-still-installer-graph");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            var checkout = new DirectoryInfo(AppContext.BaseDirectory);
            while (checkout is not null && !File.Exists(Path.Combine(checkout.FullName, "HVO.SkyMonitor.v9.slnx")))
                checkout = checkout.Parent;
            Assert.IsNotNull(checkout);
            var json = File.ReadAllText(Path.Combine(checkout.FullName, "tests", "fixtures", "installer-configuration-defaults",
                "installer-defaults-5.camera-module.json"));
            var config = JsonSerializer.Deserialize<CameraModuleConfig>(json, CameraJson);
            Assert.IsNotNull(config);
            var plan = provider.GetRequiredService<ICaptureProcessingPipelineFactory>().PreviewRetainedPlan(config);
            var source = Assert.ContainsSingle(NightlyProductSourceCatalogue.Project(plan, config.Rig, "installer-baseline", "rig-pin"));
            Assert.AreEqual("NightlyPreview", source.NodeId);
            Assert.AreEqual("nightly-preview", source.OutputVariant);
            Assert.AreEqual("installer-baseline", source.GraphRevisionId);
            var options = plan.EffectiveNodes.Single(node => node.Id == source.NodeId).Options!.Value.GetProperty("fixedTransfer");
            var expected = BuiltInProcessingRecipes.CreateExecutionIdentity(new ProcessingExecutionRequest(
                BuiltInProcessingRecipes.FixedPreview, options, ProcessingInputSelector.Raw("source"), [], source.OutputVariant));
            Assert.AreEqual(expected.IdentitySha256, source.RecipeIdentitySha256);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
