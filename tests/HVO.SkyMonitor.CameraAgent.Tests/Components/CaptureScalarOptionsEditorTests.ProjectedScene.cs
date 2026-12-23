using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    public void OpenNgcControlsSaveANewRevisionWithoutChangingTheSource()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", """{"future":[1e+02],"deepSkyEnabled":false}""");
        var original = service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-deepSkyEnabled").Change(true);
        cut.Find("#node-options-0-deepSkyNgc").Change(false);
        cut.Find("#node-options-0-deepSkyIc").Change(false);
        cut.Find("#node-options-0-deepSkyMaximumMagnitude").Change("8");
        cut.Find("#node-options-0-deepSkyMinimumSizeArcminutes").Change("1");
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        var options = service.Created.Single().Pipeline.Steps[0].Options!.Value;
        Assert.IsTrue(options.GetProperty("deepSkyEnabled").GetBoolean());
        Assert.IsFalse(options.GetProperty("deepSkyNgc").GetBoolean());
        Assert.IsFalse(options.GetProperty("deepSkyIc").GetBoolean());
        Assert.AreEqual(8, options.GetProperty("deepSkyMaximumMagnitude").GetDouble());
        Assert.AreEqual(original, service.RevisionDetail.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands, "Saving alone cannot activate a new query.");
    }

    [TestMethod]
    public void ProjectedSceneInspectorLinksSharedSettingsAndEditsEndpointInclusion()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "pRoJeCtEdScEnE", """{ "MaximumMagnitude":6.50, "maximumResults":2000, "includeConstellationEndpointStars":false, "OutputVariant":"retained-scene", "AstronomyAlgorithmVersion":"retained-v1", "ConstellationIds":[ "ORI" ], "SolarSystemBodies":[ "Mars" ], "CuratedAnnotations":null, "future":[1e+02] }""");
        var source = service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=projected-scene#projected-scene");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        var panel = cut.Find("#projected-scene[aria-label='Projected scene query']");
        const string sceneSettingsLink = "a[href='/operations/pipeline/scene-settings']";
        Assert.HasCount(1, cut.FindComponent<SceneSettingsEditor>().FindAll(sceneSettingsLink));
        Assert.IsEmpty(panel.QuerySelectorAll(sceneSettingsLink));
        Assert.IsEmpty(panel.QuerySelectorAll("#node-options-0-maximumMagnitude, #node-options-0-maximumResults"));
        const string measuredKey = "assessMeasuredDeepSky";
        foreach (var field in new[] { "includeConstellationEndpointStars", measuredKey })
        {
            var id = "node-options-0-" + field;
            Assert.IsNotEmpty(cut.Find("label[for='" + id + "']").TextContent);
            Assert.AreEqual(id + "-help", cut.Find("#" + id).GetAttribute("aria-describedby"));
            Assert.IsNotEmpty(cut.Find("#" + id + "-help").TextContent);
        }
        var measured = cut.Find("#node-options-0-" + measuredKey);
        Assert.AreEqual("checkbox", measured.GetAttribute("type"));
        Assert.IsFalse(measured.HasAttribute("checked"));
        var path = Path.Combine(TestContext.TestResultsDirectory!, "projected-scene-options.html");
        File.WriteAllText(path, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Projected scene query fixture</title><body data-theme='hvo-dark'>" + cut.Markup + "</body></html>");
        TestContext.AddResultFile(path);
        cut.Find("#node-options-0-includeConstellationEndpointStars").Change(true);
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual(source.Replace("Stars\":false", "Stars\":true", StringComparison.Ordinal),
            service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.AreEqual(source, service.RevisionDetail.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands, "Saving does not validate, activate or change VirtualSky module settings.");
    }

    [TestMethod]
    [DataRow("maximumMagnitude", "-30.01")]
    [DataRow("maximumMagnitude", "30.01")]
    [DataRow("maximumMagnitude", "NaN")]
    [DataRow("maximumResults", "0")]
    [DataRow("maximumResults", "2147483647")]
    [DataRow("maximumResults", "1.5")]
    public void SharedFormRejectsInvalidRetainedProjectedSceneDepth(string field, string value)
    {
        var form = new ProcessingNodeOptionsForm(ProjectedSceneOptionDescriptors.Descriptor, null);
        form.Set("maximumResults", "1");
        Assert.IsTrue(form.TryBuild(out _, out _));
        form.Set(field, value);
        Assert.IsFalse(form.TryBuild(out _, out var diagnostics));
        Assert.IsNotEmpty(diagnostics);
    }

    [TestMethod]
    [DataRow("deepSkyMaximumMagnitude", "-30.01")]
    [DataRow("deepSkyMaximumMagnitude", "30.01")]
    [DataRow("deepSkyMaximumMagnitude", "NaN")]
    [DataRow("deepSkyMaximumOutlines", "-1")]
    [DataRow("deepSkyMaximumOutlines", "2147483647")]
    [DataRow("deepSkyMaximumOutlines", "1.5")]
    public void InvalidProjectedSceneEditInvalidatesThePreview(string field, string value)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-deepSkyNgc").Change(false);
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-" + field).Change(value);
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{}")]
    [DataRow("{ \"future\": [1e+02], \"CuratedAnnotations\": null }")]
    [DataRow("{ \"MaximumMagnitude\":6.50, \"maximumResults\":2000, \"includeConstellationEndpointStars\":false }")]
    public void UnchangedOrRestoredProjectedSceneQueryKeepsTheSourceAndCannotSave(string? json)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", json);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-includeConstellationEndpointStars").Change(true);
        cut.Find("#node-options-0-includeConstellationEndpointStars").Change(false);
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
        Assert.AreEqual(json, service.RevisionDetail!.Pipeline.Steps[0].Options?.GetRawText());
    }

    [TestMethod]
    [DataRow("ProjectedScene", """{"maximumMagnitude":5.50,"maximumResults":150,"constellationIds":["ORI"]}""",
        "includeConstellationEndpointStars", "maximumMagnitude", "5.50")]
    [DataRow(SceneStylePresentation.StepAlias, """{"maximumLabelMagnitude":3.50,"constellationIds":["ORI"]}""",
        "drawMarkers", "maximumLabelMagnitude", "3.50")]
    public void BuilderResetPreservesManagedSceneSettings(string alias, string source, string toggle, string magnitude, string literal)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, alias, source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        const string reset = "#node-options-0-reset-defaults";
        Assert.IsTrue(cut.Find(reset).HasAttribute("disabled"));
        var input = cut.Find("#node-options-0-" + toggle);
        input.Change(!input.HasAttribute("checked"));
        Assert.IsFalse(cut.Find(reset).HasAttribute("disabled"));
        cut.Find(reset).Click();
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));

        // Save another change after the reset so every managed option's original JSON can be checked.
        input = cut.Find("#node-options-0-" + toggle);
        input.Change(!input.HasAttribute("checked"));
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline.Steps[0].Options!.Value;
        Assert.AreEqual(literal, saved.GetProperty(magnitude).GetRawText());
        Assert.AreEqual("""["ORI"]""", saved.GetProperty("constellationIds").GetRawText());
        if (alias == "ProjectedScene")
            Assert.AreEqual(150, saved.GetProperty("maximumResults").GetInt32());
    }

    [TestMethod]
    public void ProjectedSceneDeepLinkExplainsAMissingNode()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, "Telemetry", null);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=projected-scene#projected-scene");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, completeSpine: false);
        StringAssert.Contains(cut.Find(".validation-details").TextContent, "Required spine node ProjectedScene was missing", StringComparison.Ordinal);
        Assert.IsNotNull(cut.Find("#projected-scene"));
    }
}
