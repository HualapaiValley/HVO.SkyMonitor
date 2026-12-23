using System.Text.Json;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class ConstellationOptionsEditorTests
{
    private static readonly string[] InvalidColours = ["#gg0000", "# 12345", "#12345 "];

    [TestMethod]
    public void GenericFormUsesDescriptorKeysDefaultsAndBounds()
    {
        using var context = OperatorUiTestData.CreateContext();
        var descriptor = new ProcessingNodeOptionsDescriptor("fixture-options-v1", "Fixture", "fixture-v1", "Fixture", "Fixture options.",
        [
            ProcessingOptionDescriptor.WholeNumber("count", "count", "Sample count", "Choose sample count.", 10, 5, 20, "samples"),
            ProcessingOptionDescriptor.Toggle("enabled", "enabled", "Enable samples", "Enable sampling.", false),
            ProcessingOptionDescriptor.Choice("mode", "mode", "Sample mode", "Choose a mode.", "mean", ["mean", "median"])
        ]);
        var form = new ProcessingNodeOptionsForm(descriptor, null);
        var cut = context.Render<ProcessingNodeOptionsEditor>(parameters => parameters
            .Add(editor => editor.IdPrefix, "fixture").Add(editor => editor.Form, form));
        Assert.AreEqual("10", cut.Find("#fixture-count").GetAttribute("value"));
        StringAssert.Contains(cut.Find("#fixture-count-help").TextContent, "5–20 samples", StringComparison.Ordinal);
        cut.Find("#fixture-count").Change("20");
        cut.Find("#fixture-enabled").Change(true);
        cut.Find("#fixture-mode").Change("median");
        Assert.IsTrue(form.TryBuild(out var options, out _));
        Assert.AreEqual(20, options!.Value.GetProperty("count").GetInt32());
        Assert.IsTrue(options.Value.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("median", options.Value.GetProperty("mode").GetString());
    }

    [TestMethod]
    public void InvalidSourceCanBeRepairedWithoutChangingOtherDisplayedOptions()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, """{"constellationLineRed":255,"constellationLineGreen":0,"constellationLineBlue":0,"constellationLineThickness":0}""");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context);
        Assert.AreEqual("#ff0000", cut.Find("#node-options-0-constellationLineColor").GetAttribute("value"));
        Assert.AreEqual(ProcessingOptionReasonCodes.OutOfRange, cut.Find(".option-errors li").GetAttribute("data-reason-code"));
        cut.Find("#node-options-0-constellationLineThickness").Change("3");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(cut.FindAll(".option-errors"));
    }

    [TestMethod]
    public void EditPreviewAndSave_ChangesOnlyDescribedValuesInANewRevision()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, """{ "ConstellationLineRed":96, "future":{"keep":[1, 2]}, "constellationLineThickness":2 }""");
        var source = service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        Assert.AreEqual("#60a0ff", cut.Find("#constellations input[type=color]").GetAttribute("value"));
        cut.Find("#constellations input[type=color]").Change("#12ab34");
        Assert.AreEqual("#12ab34", cut.Find("#node-options-0-constellationLineColor").GetAttribute("value"));
        cut.Find("#node-options-0-constellationLineThickness").Change("5");
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();

        var created = service.Created.Single();
        Assert.AreEqual("2", created.Revision);
        Assert.AreEqual("sCeNeStYlEpReSeNtAtIoNlAyErV1", created.Pipeline.Steps[0].Type);
        var options = created.Pipeline.Steps[0].Options!.Value;
        Assert.AreEqual(18, options.GetProperty("ConstellationLineRed").GetInt32());
        Assert.AreEqual(171, options.GetProperty("constellationLineGreen").GetInt32());
        Assert.AreEqual(52, options.GetProperty("constellationLineBlue").GetInt32());
        Assert.AreEqual(5, options.GetProperty("constellationLineThickness").GetInt32());
        Assert.AreEqual("{\"keep\":[1, 2]}", options.GetProperty("future").GetRawText());
        Assert.AreEqual(source, service.RevisionDetail.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands, "Saving must not validate or activate the draft implicitly.");
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/rev-new']"));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{ \"future\": [1, 2] }")]
    public void OpeningAndPreviewingOrRestoringDefaults_DoesNotCreateARevision(string? json)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, json);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        StringAssert.Contains(cut.Find(".validation-bar").TextContent, "No graph changes.", StringComparison.Ordinal);
        cut.Find("#node-options-0-constellationLineThickness").Change("7");
        cut.Find("#node-options-0-constellationLineThickness").Change("2");
        cut.Find("#node-options-0-constellationLineColor").Change("#60A0FF");
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
        Assert.AreEqual(json, service.RevisionDetail!.Pipeline.Steps[0].Options?.GetRawText());
    }

    [TestMethod]
    [DataRow("0", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("9", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("2.5", ProcessingOptionReasonCodes.WrongType)]
    [DataRow("", ProcessingOptionReasonCodes.WrongType)]
    public void InvalidThickness_HasStableDiagnosticsAndCannotSaveAStalePreview(string value, string code)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var previews = 0;
        service.Preview = pipeline => { previews++; return Plan(pipeline); };
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-constellationLineThickness").Change("4");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));

        cut.Find("#node-options-0-constellationLineThickness").Change(value);
        cut.ValidateBuilder(expectEnabled: false);

        Assert.AreEqual(code, cut.Find(".option-errors li").GetAttribute("data-reason-code"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.AreEqual(1, previews);
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void InvalidColour_CanBeCorrectedUsingTheHexInput()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context);
        foreach (var invalid in InvalidColours)
        {
            cut.Find("#node-options-0-constellationLineColor").Change(invalid);
            cut.ValidateBuilder(expectEnabled: false);
            Assert.AreEqual(ProcessingOptionReasonCodes.WrongType, cut.Find(".option-errors li").GetAttribute("data-reason-code"));
        }
        cut.Find("#node-options-0-constellationLineColor").Change("#ff0000");
        Assert.IsEmpty(cut.FindAll(".option-errors"));
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
    }

    [TestMethod]
    public void CurrentSkyDeepLink_LoadsTheActiveGraphAndNamedSection()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, null);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=constellations#constellations");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context);
        Assert.IsNotNull(cut.Find("#constellations input[type=color]"));
        Assert.IsNotNull(cut.Find(".canvas-node[data-node-id='scene'].selected"));
    }

    [TestMethod]
    public void SceneScalarPanelEditsOnlySelectedMembersAndHasAccessibleLabelsAndHelp()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, """{ "constellationIds":["Ori"], "markerRed":44, "labelBlue":17, "cardinalGreen":128, "future": [ 1.50 ] }""");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.IsNotNull(cut.Find("#scene-overlay"));
        foreach (var input in cut.FindAll(".node-options input[id]"))
        {
            Assert.IsNotNull(cut.Find($"label[for='{input.Id}']"));
            foreach (var id in input.GetAttribute("aria-describedby")!.Split(' ')) Assert.IsNotNull(cut.Find("#" + id));
        }
        foreach (var member in new[] { "drawMarkers", "drawLabels", "drawConstellationLines", "drawImageCircle", "drawCardinalDirections" })
            cut.Find("#node-options-0-" + member).Change(false);
        cut.Find("#node-options-0-markerRadius").Change("12");
        cut.Find("#node-options-0-labelScale").Change("3");
        cut.Find("#node-options-0-maximumLabelCharacters").Change("16");
        Assert.IsEmpty(cut.FindAll("#node-options-0-maximumLabelMagnitude"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/scene-settings']"));
        cut.Find("#node-options-0-cardinalScale").Change("4");
        cut.ValidateBuilder();
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline.Steps[0].Options!.Value;
        Assert.IsFalse(saved.GetProperty("drawMarkers").GetBoolean());
        Assert.IsFalse(saved.GetProperty("drawLabels").GetBoolean());
        Assert.IsFalse(saved.GetProperty("drawConstellationLines").GetBoolean());
        Assert.IsFalse(saved.GetProperty("drawImageCircle").GetBoolean());
        Assert.IsFalse(saved.GetProperty("drawCardinalDirections").GetBoolean());
        Assert.AreEqual(12, saved.GetProperty("markerRadius").GetInt32());
        Assert.AreEqual(3, saved.GetProperty("labelScale").GetInt32());
        Assert.AreEqual(16, saved.GetProperty("maximumLabelCharacters").GetInt32());
        Assert.IsFalse(saved.TryGetProperty("maximumLabelMagnitude", out _));
        Assert.AreEqual(4, saved.GetProperty("cardinalScale").GetInt32());
        Assert.AreEqual("[\"Ori\"]", saved.GetProperty("constellationIds").GetRawText());
        Assert.AreEqual(44, saved.GetProperty("markerRed").GetInt32());
        Assert.AreEqual(17, saved.GetProperty("labelBlue").GetInt32());
        Assert.AreEqual(128, saved.GetProperty("cardinalGreen").GetInt32());
        Assert.AreEqual("[ 1.50 ]", saved.GetProperty("future").GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    public void RestoringEverySceneScalarDefaultDoesNotMaterializeAbsentOptions()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        foreach (var member in new[] { "drawMarkers", "drawLabels", "drawConstellationLines", "drawImageCircle", "drawCardinalDirections" })
        {
            cut.Find("#node-options-0-" + member).Change(false);
            cut.Find("#node-options-0-" + member).Change(true);
        }
        foreach (var (member, original) in new[] { ("markerRadius", "6"), ("labelScale", "2"), ("maximumLabelCharacters", "24"), ("cardinalScale", "2") })
        {
            cut.Find("#node-options-0-" + member).Change("1");
            cut.Find("#node-options-0-" + member).Change(original);
        }
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
        Assert.IsNull(service.RevisionDetail!.Pipeline.Steps[0].Options);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SceneDeepLinkHonorsRegistryAndRevisionDenial(bool denyRevision)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        if (denyRevision)
            service.RevisionDetailFailure = OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>.Failure(OperatorUiResultKind.Unauthorized, "Denied");
        else
            service.RegistryFailure = OperatorUiResult<ProcessingGraphRegistryState>.Failure(OperatorUiResultKind.Unauthorized, "Denied");
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        StringAssert.EndsWith(navigation.Uri, "/Account/AccessDenied", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".node-options"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void SceneDeepLinkReportsMissingNodeAndRepeatedNodesHaveUniqueAnchors()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var scene = service.RevisionDetail!.Pipeline.Steps[0];
        service.RevisionDetail = service.RevisionDetail with { Pipeline = new CapturePipelineConfig([]) };
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay");
        var missing = PipelineBuilderTestSetup.RenderBuilder(context, service);
        StringAssert.Contains(missing.Markup, "no supported scene overlay node", StringComparison.Ordinal);
        missing.Dispose();
        service.RevisionDetail = service.RevisionDetail with
        {
            Pipeline = new CapturePipelineConfig([scene, scene with { Id = "second", Order = 20 }])
        };
        var repeated = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.HasCount(1, repeated.FindAll("#scene-overlay"));
        repeated.Find(".canvas-node[data-node-id='second'] .select-node").Click();
        Assert.HasCount(1, repeated.FindAll("#scene-overlay"));
        Assert.IsNotNull(repeated.Find("#constellations #node-options-1-constellationLineThickness"));
    }

    [TestMethod]
    [DataRow("markerRadius", "33")]
    [DataRow("labelScale", "0")]
    [DataRow("maximumLabelCharacters", "65")]
    [DataRow("cardinalScale", "9")]
    public void InvalidSceneScalarCannotSaveAfterAValidPreview(string member, string input)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("#node-options-0-drawMarkers").Change(false);
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.Find("#node-options-0-" + member).Change(input);
        cut.ValidateBuilder(expectEnabled: false);
        Assert.IsNotEmpty(cut.FindAll(".option-errors li"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void ExistingLifecycle_RollbackUsesTheRetainedRevisionAndCurrentRegistryVersion()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        service.Registry = service.Registry! with
        {
            Revisions = service.Registry.Revisions.Select(revision => revision.RevisionId == "rev-retired"
                ? revision with { RevisionId = "rev-prior", Lifecycle = ProcessingGraphRevisionLifecycle.Validated, RetiredUtc = null } : revision).ToArray()
        };
        var cut = context.Render<ProcessingGraphsPage>();
        cut.Find("#graph-ROLLBACK-rev-prior").Click();
        cut.Find("dialog .btn-primary").Click();
        var command = service.Commands.Single();
        Assert.AreEqual("rollback", command.Action);
        Assert.AreEqual("rev-prior", command.RevisionId);
        Assert.AreEqual(7L, command.ExpectedVersion);
    }

    private static ProcessingExecutionPagesTests.GraphUiService Configure(BunitContext context, string? json)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = new ProcessingExecutionPagesTests.GraphUiService
        {
            Registry = ProcessingGraphPagesTests.Registry(),
            StepAliases = ["SceneStylePresentationLayerV1", "ProjectedScene"],
            RevisionDetail = new(ProcessingGraphPagesTests.Registry().Revisions[0],
                new CapturePipelineConfig([new CaptureProcessingStepConfig("sCeNeStYlEpReSeNtAtIoNlAyErV1", "scene", 10,
                    json is null ? null : JsonDocument.Parse(json).RootElement.Clone(), ["$raw"])]), null, null),
            Preview = Plan,
            Create = command => OperatorUiResult<ProcessingGraphRevisionState>.Success(new("rev-new", command.Name, command.Revision,
                ProcessingGraphRevisionLifecycle.Draft, new string('A', 64), new string('B', 64), new string('C', 64),
                DateTimeOffset.UtcNow, null, null, null))
        };
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(service);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?from=rev-active");
        return service;
    }

    private static OperatorUiResult<CaptureProcessingPlanPreview> Plan(CapturePipelineConfig pipeline)
        => OperatorUiResult<CaptureProcessingPlanPreview>.Success(new(pipeline.SchemaVersion, pipeline.DependencyPolicy,
            new string('D', 64), new string('E', 64), [], []));
}
