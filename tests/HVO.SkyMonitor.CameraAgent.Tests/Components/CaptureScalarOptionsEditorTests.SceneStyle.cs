using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    [DataRow("pointGlyph", "arbitrary")]
    [DataRow("labelFont", "PlexBold")]
    [DataRow("cardinalFont", "Arial")]
    [DataRow("labelColor", "#ffffff00")]
    public void SceneStyleInvalidFormCannotSaveEvenAfterPreview(string key, string value)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, SceneStylePresentation.StepAlias, "{ \"future\":[1e+02] }");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-pointGlyph").Change("Crosshair");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-" + key).Change(value);
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsNotEmpty(cut.FindAll(".option-errors li"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void SceneStyleUnchangedAndRestoredEditorPreservesExactJson()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string json = "{ \"LabelFont\":\"MonoBold\", \"future\":[1e+02] }";
        var service = Configure(context, SceneStylePresentation.StepAlias, json);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-pointGlyph").Change("Crosshair");
        cut.Find("#node-options-0-pointGlyph").Change("Circle");
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.AreEqual(json, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void SceneStyleDeniedSavePreservesSourceAndCannotActivate()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = "{ \"future\":[1e+02] }";
        var service = Configure(context, SceneStylePresentation.StepAlias, source);
        service.Create = _ => OperatorUiResult<ProcessingGraphRevisionState>.Failure(OperatorUiResultKind.Unauthorized, "Denied");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-pointGlyph").Change("Crosshair");
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    private void SaveFixture(string name, string markup)
    {
        var path = Path.Combine(TestContext.TestResultsDirectory!, name);
        File.WriteAllText(path, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Scene style editor</title><body data-theme='hvo-dark'>" + markup + "</body></html>");
        TestContext.AddResultFile(path);
    }
}
