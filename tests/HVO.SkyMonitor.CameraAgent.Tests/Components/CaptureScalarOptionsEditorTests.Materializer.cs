using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Services;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    public void MaterializerPanelAnchorsAreDistinctFromSceneAndSuffixRepeatedNodes()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "SceneStylePresentationLayerV1", null);
        var source = service.RevisionDetail!.Pipeline.Steps[0];
        service.StepAliases = ["SceneStylePresentationLayerV1", "PresentationMaterializer"];
        service.RevisionDetail = service.RevisionDetail with
        {
            Pipeline = service.RevisionDetail.Pipeline with
            {
                Steps = [source with { Id = "scene", Order = 10 },
                    source with { Type = "PresentationMaterializer", Id = "materializer", Order = 20 },
                    source with { Type = "PresentationMaterializer", Id = "second-materializer", Order = 30 }]
            }
        };
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.IsNotNull(cut.Find("#constellations"));
        cut.Find(".canvas-node[data-node-id='materializer'] .select-node").Click();
        Assert.AreEqual("Presentation materializer", cut.Find("#presentation-materializer").GetAttribute("aria-label"));
        Assert.IsNotNull(cut.Find("#node-options-1-enabledLayerKinds"));
        cut.Find(".canvas-node[data-node-id='second-materializer'] .select-node").Click();
        Assert.HasCount(1, cut.FindAll("#presentation-materializer"));
        Assert.IsNotNull(cut.Find("#node-options-2-enabledLayerKinds"));
        StringAssert.Contains(cut.Find(".validation-details").TextContent, "more times than the spine allows", StringComparison.Ordinal);
        Assert.IsEmpty(service.Created);
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    public void MaterializerPanelDistinguishesManifestDefaultsAndExplicitSelectionAndSavesDraftOnly()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{ "useRichFrameFacts":true, "outputVariant":"saved", "basePreviewVariant":"base", "future":1e+02 }""";
        var service = Configure(context, "PresentationMaterializer", source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        const string id = "#node-options-0-enabledLayerKinds";
        StringAssert.Contains(cut.Find(id).TextContent, "Using manifest defaults.", StringComparison.Ordinal);
        cut.Find(id + "-add").Click();
        Assert.IsNotEmpty(cut.Find("label[for='node-options-0-enabledLayerKinds-0']").TextContent);
        cut.Find(id + "-0").Change("corner-annotations");
        StringAssert.Contains(cut.Find(id).TextContent, "Using an explicit selection.", StringComparison.Ordinal);
        var fixture = Path.Combine(TestContext.TestResultsDirectory!, "materializer-selection.html");
        File.WriteAllText(fixture, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Materializer selection</title><body>" + cut.Markup + "</body></html>");
        TestContext.AddResultFile(fixture);
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual("""{ "useRichFrameFacts":true, "outputVariant":"saved", "basePreviewVariant":"base", "future":1e+02,"enabledLayerKinds":["corner-annotations"] }""", service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{ \"enabledLayerKinds\" : [ ] }")]
    [DataRow("{ \"EnabledLayerKinds\" : [ \"corner-annotations\", \"cloud-mask\" ], \"future\":1e+02 }")]
    public void MaterializerRestoredSelectionKeepsNoOpIdentity(string? source)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "PresentationMaterializer", source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        const string id = "#node-options-0-enabledLayerKinds";
        var count = cut.FindAll(id + " > ol > li").Count;
        cut.Find(id + "-add").Click();
        cut.Find(id + "-" + count + "-remove").Click();
        if (count > 1)
        {
            cut.Find(id + "-0-down").Click();
            cut.Find(id + "-1-up").Click();
        }
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options?.GetRawText());
    }

    [TestMethod]
    public void MaterializerAliasCollisionInvalidatesPreviewAndDefaultActionRepairsNull()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "PresentationMaterializer", """{"enabledLayerKinds":null,"future":1e+02}""");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        const string id = "#node-options-0-enabledLayerKinds";
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find(id + "-clear").Click();
        cut.Find(id + "-add").Click();
        cut.Find(id + "-0").Change("environment");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find(id + "-add").Click();
        cut.Find(id + "-1").Change("corner-annotations");
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        cut.Find(id + "-clear").Click();
        StringAssert.Contains(cut.Find(id).TextContent, "Using manifest defaults.", StringComparison.Ordinal);
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual("""{"enabledLayerKinds":[],"future":1e+02}""", service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
    }

    [TestMethod]
    public void DeniedMaterializerSaveKeepsSourceAndActivationUnchanged()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{"enabledLayerKinds":["environment"]}""";
        var service = Configure(context, "PresentationMaterializer", source);
        service.Create = _ => OperatorUiResult<ProcessingGraphRevisionState>.Failure(OperatorUiResultKind.Unauthorized, "Denied");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-enabledLayerKinds-clear").Click();
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }
}
