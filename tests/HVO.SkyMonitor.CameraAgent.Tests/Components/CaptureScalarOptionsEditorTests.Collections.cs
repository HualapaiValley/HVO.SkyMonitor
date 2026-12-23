using System.Text.Json;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CaptureScalarOptionsEditorTests
{
    [TestMethod]
    public void CollectionPanelEditsOccurrencesWithNativeAccessibleButtonsAndPreservesOtherBytes()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{ "ConstellationIds":[ "\u004fRI", "retained-id", "Ori" ], "SolarSystemBodies":[ 4, "mArS", "Moon" ], "future":[1e+02] }""";
        var service = Configure(context, "ProjectedScene", source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        var ids = "#node-options-0-constellationIds";
        var bodies = "#node-options-0-solarSystemBodies";
        Assert.IsEmpty(cut.FindAll(ids));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/scene-settings']"));
        Assert.AreEqual("node-options-0-solarSystemBodies-help", cut.Find(bodies).GetAttribute("aria-describedby"));
        Assert.IsNotEmpty(cut.Find("label[for='node-options-0-solarSystemBodies-1']").TextContent);
        Assert.IsTrue(cut.Find(bodies + "-0-up").HasAttribute("disabled"));
        Assert.IsTrue(cut.Find(bodies + "-2-down").HasAttribute("disabled"));
        Assert.IsTrue(cut.FindAll(".collection-actions button").All(static button => button.GetAttribute("type") == "button" && !string.IsNullOrWhiteSpace(button.GetAttribute("aria-label"))));
        cut.Find(bodies + "-0-down").Click();
        cut.Find(bodies + "-2").Change("Sun");
        var fixture = Path.Combine(TestContext.TestResultsDirectory!, "selection-collections.html");
        File.WriteAllText(fixture, "<!doctype html><html lang='en' data-theme='hvo-dark'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Selection collection editor</title><body data-theme='hvo-dark'>" + cut.Markup + "</body></html>");
        TestContext.AddResultFile(fixture);
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual("""{ "ConstellationIds":[ "\u004fRI", "retained-id", "Ori" ], "SolarSystemBodies":["mArS",4,"Sun"], "future":[1e+02] }""", service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands, "A collection save creates a draft only.");
    }

    [TestMethod]
    [DataRow(" ")]
    [DataRow("12345678901234567")]
    public void SharedFormRejectsInvalidRetainedConstellationItems(string invalid)
    {
        var form = new ProcessingNodeOptionsForm(ProjectedSceneOptionDescriptors.Descriptor, null);
        form.AddCollectionItem("constellationIds");
        Assert.IsFalse(form.TryBuild(out _, out _), "A new blank ID requires a value.");
        form.SetCollectionItem("constellationIds", 0, "CAS");
        Assert.IsTrue(form.TryBuild(out _, out _));
        form.SetCollectionItem("constellationIds", 0, invalid);
        Assert.IsFalse(form.TryBuild(out _, out var diagnostics));
        Assert.IsNotEmpty(diagnostics);
    }

    [TestMethod]
    public void InvalidCollectionItemClearsAPreviouslyValidPreview()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", """{"solarSystemBodies":["Moon"]}""");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-solarSystemBodies-0").Change("Mars");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-solarSystemBodies-0").Change("Pluto");
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{\"constellationIds\":[],\"solarSystemBodies\":[]}")]
    [DataRow("{\"constellationIds\":[\"ORI\",\"retained-id\"],\"solarSystemBodies\":[4,\"mArS\"]}")]
    public void RestoredCollectionsKeepNoOpAndDefaultIdentity(string? source)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", source);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        const string id = "#node-options-0-solarSystemBodies";
        var length = cut.FindAll(id + " > ol > li").Count;
        cut.Find(id + "-add").Click();
        cut.Find(id + "-" + length + "-remove").Click();
        if (length > 1)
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
    [DataRow("projected-scene-presentation-v14-explicit-style")]
    [DataRow("projected-scene-presentation-v15-explicit-style")]
    public void SceneStyleDescriptorsLinkToSceneSettingsAndPreserveOrderedSelections(string version)
    {
        using var context = OperatorUiTestData.CreateContext();
        var descriptor = ProcessingNodeOptionsCatalog.BuiltIn.Resolve("SceneStylePresentationLayerV1", version).Descriptor!;
        const string source = """{ "ConstellationIds":[ "retained-id", "Ori", "Ori" ], "future":1e+02 }""";
        var form = new ProcessingNodeOptionsForm(descriptor, JsonSerializer.Deserialize<JsonElement>(source));
        var cut = context.Render<ProcessingNodeOptionsEditor>(parameters =>
            parameters.Add(static component => component.Form, form).Add(static component => component.IdPrefix, "layer"));
        Assert.IsEmpty(cut.FindAll("#layer-constellationIds"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/scene-settings']"));
        Assert.IsTrue(form.TryBuild(out var unchanged, out _));
        Assert.AreEqual(source, unchanged!.Value.GetRawText());
        StringAssert.Contains(descriptor.Find("constellationIds")!.Help, "empty list draws all", StringComparison.Ordinal);
        form.MoveCollectionItem("constellationIds", 0, 1);
        form.RemoveCollectionItem("constellationIds", 2);
        Assert.IsTrue(form.TryBuild(out var changed, out _));
        Assert.AreEqual("""{ "ConstellationIds":["Ori","retained-id"], "future":1e+02 }""", changed!.Value.GetRawText());
        form.RemoveCollectionItem("constellationIds", 1);
        form.RemoveCollectionItem("constellationIds", 0);
        Assert.IsTrue(form.TryBuild(out changed, out _));
        Assert.AreEqual("[]", changed!.Value.GetProperty("ConstellationIds").GetRawText());
    }

    [TestMethod]
    public void RetainedNullConstellationSelectionRequiresExplicitRepairInTheSharedForm()
    {
        const string source = """{"constellationIds":null,"future":1e+02}""";
        var form = new ProcessingNodeOptionsForm(ProjectedSceneOptionDescriptors.Descriptor,
            JsonSerializer.Deserialize<JsonElement>(source));
        Assert.IsFalse(form.TryBuild(out _, out var diagnostics));
        Assert.IsNotEmpty(diagnostics);
        form.AddCollectionItem("constellationIds");
        form.RemoveCollectionItem("constellationIds", 0);
        Assert.IsTrue(form.TryBuild(out var repaired, out _));
        Assert.AreEqual("""{"constellationIds":[],"future":1e+02}""", repaired!.Value.GetRawText());
    }

    [TestMethod]
    public void ExplicitNullSelectionRequiresAnExplicitRepairBeforeSaving()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, "ProjectedScene", """{"solarSystemBodies":null,"future":1e+02}""");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsNotEmpty(cut.FindAll(".option-errors li"));
        cut.Find("#node-options-0-solarSystemBodies-add").Click();
        cut.Find("#node-options-0-solarSystemBodies-0-remove").Click();
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        Assert.AreEqual("""{"solarSystemBodies":[],"future":1e+02}""", service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
    }

    [TestMethod]
    public void DeniedCollectionSaveLeavesSourceAndActivationUnchanged()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{"constellationIds":["ORI"]}""";
        var service = Configure(context, "ProjectedScene", source);
        service.Create = _ => OperatorUiResult<HVO.SkyMonitor.CameraAgent.Common.Capture.Processing.ProcessingGraphRevisionState>
            .Failure(OperatorUiResultKind.Unauthorized, "Denied");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-solarSystemBodies-add").Click();
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        StringAssert.EndsWith(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri,
            "/Account/AccessDenied", StringComparison.Ordinal);
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    public void CollectionControlsAndSharedFormEnforceCountsAndClosedEnumChoices()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, "ProjectedScene", JsonSerializer.Serialize(new
        { constellationIds = Enumerable.Repeat("ORI", 128), solarSystemBodies = Enumerable.Repeat(4, 9) }));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context);
        Assert.IsEmpty(cut.FindAll("#node-options-0-constellationIds-add"));
        Assert.IsTrue(cut.Find("#node-options-0-solarSystemBodies-add").HasAttribute("disabled"));
        cut.Find("#node-options-0-solarSystemBodies-0").Change("Pluto");
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        // Adding never repeats a body, so ten requests select each of the nine bodies once and stay within the count.
        var form = new ProcessingNodeOptionsForm(ProjectedSceneOptionDescriptors.Descriptor, null);
        for (var index = 0; index < 10; index++) form.AddCollectionItem("solarSystemBodies");
        CollectionAssert.AreEqual(Enum.GetNames<HVO.SkyMonitor.Astronomy.SolarSystemBody>(), form.Collection("solarSystemBodies").Items.ToArray());
        Assert.IsTrue(form.TryBuild(out _, out _));
        var overflow = ProcessingNodeOptionsCodec.Encode(ProjectedSceneOptionDescriptors.Descriptor,
            JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ProcessingOptionValue>
            {
                ["solarSystemBodies"] = ProcessingOptionValue.FromEnumCollection(Enumerable.Repeat("Mars", 10))
            });
        Assert.IsNotEmpty(overflow.Diagnostics, "The shared validation also rejects count overflow outside the UI.");
    }
}
