using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Pages;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    [DataRow("SceneStylePresentationLayerV1")]
    public void RollingPanelsKeepSceneDeepLinksDistinctWithRepeatedNodes(string sceneAlias)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "RollingCombination", null);
        var source = service.RevisionDetail!.Pipeline.Steps[0];
        service.StepAliases = ["RollingCombination", sceneAlias];
        service.RevisionDetail = service.RevisionDetail with
        {
            Pipeline = service.RevisionDetail.Pipeline with
            {
                Steps = [source with { Id = "rolling", Order = 10 },
                    source with { Type = sceneAlias, Id = "scene", Order = 20 },
                    source with { Id = "second-rolling", Order = 30,
                        Options = System.Text.Json.JsonSerializer.SerializeToElement(new { recipe = "mixed-gain-normalized-mean" }) }]
            }
        };

        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        var ids = cut.FindAll("[id]").Select(static element => element.Id).ToArray();
        Assert.AreEqual(ids.Length, ids.Distinct(StringComparer.Ordinal).Count(),
            "Rolling controls must not capture the constellation deep link.");
        Assert.IsNotNull(cut.Find("#rolling-combination #node-options-0-windowSize"));
        cut.Find(".canvas-node[data-node-id='scene'] .select-node").Click();
        Assert.IsNotNull(cut.Find("#constellations #node-options-1-constellationLineThickness"));
        Assert.IsNotNull(cut.Find("#scene-overlay"));
        cut.Find(".canvas-node[data-node-id='second-rolling'] .select-node").Click();
        Assert.IsNotNull(cut.Find("#rolling-combination #node-options-2-windowSize"));
        Assert.IsEmpty(service.Created);
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    public void RollingPanelPreservesSourceAndEditsFractionalNullableLimits()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = "{ \"OutputVariant\":\"kept\", \"Recipe\":null, \"future\":[1e+02] }";
        var service = Configure(context, "RollingCombination", source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.HasCount(5, cut.FindAll(".node-options .option-field"));
        Assert.HasCount(2, cut.FindAll("#node-options-0-windowKind option"));
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        foreach (var key in new[] { "maximumAgeMilliseconds", "maximumIntegrationMilliseconds" })
        {
            var id = "node-options-0-" + key;
            Assert.AreEqual("decimal", cut.Find("#" + id).GetAttribute("inputmode"));
            Assert.AreEqual(id + "-help " + id + "-status", cut.Find("#" + id).GetAttribute("aria-describedby"));
            StringAssert.Contains(cut.Find("#" + id + "-status").TextContent, "Not specified", StringComparison.Ordinal);
            cut.Find("#" + id).Change("0.125");
            cut.Find("#" + id + "-clear").Click();
        }
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-windowSize").Change("3");
        cut.Find("#node-options-0-windowKind").Change("Centered");
        cut.Find("#node-options-0-maximumAgeMilliseconds").Change("0.125");
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline.Steps[0].Options!.Value;
        Assert.AreEqual(0.125, saved.GetProperty("maximumAgeMilliseconds").GetDouble());
        Assert.AreEqual("kept", saved.GetProperty("OutputVariant").GetString());
        Assert.AreEqual("[1e+02]", saved.GetProperty("future").GetRawText());
        Assert.IsFalse(saved.TryGetProperty("maximumIntegrationMilliseconds", out _));
        Assert.IsEmpty(service.Commands);
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        var path = Path.Combine(TestContext.TestResultsDirectory!, "rolling-options.html");
        File.WriteAllText(path, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Same-gain rolling options</title><body>" + cut.Markup + "</body></html>");
        TestContext.AddResultFile(path);
    }

    [TestMethod]
    public void RollingInvalidEditsPreventSaving()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "RollingCombination", null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        foreach (var invalid in new[] { "0", "-1", "NaN", "Infinity", "1e400", "null" })
        {
            cut.Find("#node-options-0-maximumIntegrationMilliseconds").Change("0.5");
            cut.ValidateBuilder();
            Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
            cut.Find("#node-options-0-maximumIntegrationMilliseconds").Change(invalid);
            cut.ValidateBuilder(expectEnabled: false);
            Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
            Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        }
        Assert.IsEmpty(service.Created);
        Assert.IsNotNull(HVO.SkyMonitor.CameraAgent.Services.ProcessingNodeOptionsForm.DescriptorFor("RollingCombination",
            System.Text.Json.JsonSerializer.SerializeToElement(new { Recipe = "mixed-gain-normalized-mean", normalizationPlan = new { keep = true } })));

        using var centeredContext = OperatorUiTestData.CreateContext();
        var centeredService = Configure(centeredContext, "RollingCombination", "{\"windowKind\":\"Centered\",\"windowSize\":65}");
        var centered = PipelineBuilderTestSetup.RenderBuilder(centeredContext, centeredService);
        Assert.AreEqual("65", centered.Find("#node-options-0-windowSize").GetAttribute("value"));
        Assert.AreEqual("Centered", centered.Find("#node-options-0-windowKind").GetAttribute("value"));
        centered.ValidateBuilder(expectEnabled: false);
        Assert.IsTrue(centered.Find("#builder-save").HasAttribute("disabled"));
        StringAssert.Contains(centered.Find(".option-errors").TextContent, "64", StringComparison.Ordinal);
        centered.Find("#node-options-0-windowSize").Change("64");
        centered.ValidateBuilder();
        Assert.IsFalse(centered.Find("#builder-save").HasAttribute("disabled"));
        centered.Find("#node-options-0-windowKind").Change("Trailing");
        centered.Find("#node-options-0-windowSize").Change("100");
        centered.ValidateBuilder();
        Assert.IsFalse(centered.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(centeredService.Created);
    }
}
