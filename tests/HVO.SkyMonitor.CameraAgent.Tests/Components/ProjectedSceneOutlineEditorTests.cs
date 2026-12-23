using System.Text.Json;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class ProjectedSceneOutlineEditorTests
{
    private const string Maximum = "#node-options-0-deepSkyMaximumOutlines";
    private const string Preferred = "#node-options-0-deepSkyPreferredOutlineLevel";
    private const string Reset = "#node-options-0-reset-defaults";
    private const string Save = "#builder-save";

    [TestMethod]
    public void AbsentContourOptionsShowCodeDefaultsWithoutCreatingADraft()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var cut = Open(context, "rev-active");

        Assert.AreEqual("0", cut.Find(Maximum).GetAttribute("value"));
        Assert.AreEqual(string.Empty, cut.Find(Preferred).GetAttribute("value") ?? string.Empty);
        StringAssert.Contains(cut.Find(Maximum + "-help").TextContent, "expected positions", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(Preferred + "-help").TextContent, "Default: Widest level (1)", StringComparison.Ordinal);
        Assert.IsTrue(cut.Find(Reset).HasAttribute("disabled"));
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find(Save).HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void ResetRestoresZeroAndNullWithoutRewritingUnrelatedOptions()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{ "deepSkyMaximumOutlines": 16, "deepSkyPreferredOutlineLevel": 2, "future": [1e+02] }""";
        var service = Configure(context, source);
        var cut = Open(context, "rev-active");

        Assert.IsFalse(cut.Find(Reset).HasAttribute("disabled"));
        cut.Find(Reset).Click();
        Assert.AreEqual("0", cut.Find(Maximum).GetAttribute("value"));
        Assert.AreEqual(string.Empty, cut.Find(Preferred).GetAttribute("value") ?? string.Empty);
        Assert.IsTrue(cut.Find(Reset).HasAttribute("disabled"));
        cut.ValidateBuilder();
        cut.Find(Save).Click();

        Assert.AreEqual("""{ "deepSkyMaximumOutlines": 0, "deepSkyPreferredOutlineLevel": null, "future": [1e+02] }""",
            service.Created.Single().Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    [DataRow(Maximum, "33")]
    [DataRow(Maximum, "1.5")]
    [DataRow(Preferred, "0")]
    [DataRow(Preferred, "4")]
    [DataRow(Preferred, "2.5")]
    public void InvalidContourInputRejectsPreviewAndClearsTheSaveAction(string selector, string value)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, null);
        var previews = 0;
        var preview = service.Preview!;
        service.Preview = pipeline =>
        {
            previews++;
            return preview(pipeline);
        };
        var cut = Open(context, "rev-active");
        cut.Find(Maximum).Change("1");
        cut.ValidateBuilder();
        Assert.IsFalse(cut.Find(Save).HasAttribute("disabled"));

        cut.Find(selector).Change(value);
        cut.ValidateBuilder(expectEnabled: false);

        Assert.IsNotEmpty(cut.FindAll(".option-errors[role='alert'] li"));
        Assert.AreEqual(1, previews);
        Assert.IsTrue(cut.Find(Save).HasAttribute("disabled"));
        Assert.IsEmpty(service.Created);
    }

    [TestMethod]
    public void ValidContourOptionsCreateAnImmutableDraftAndReopenWithSavedValues()
    {
        using var context = OperatorUiTestData.CreateContext();
        const string source = """{ "future": [1e+02], "deepSkyEnabled": true }""";
        var service = Configure(context, source);
        var cut = Open(context, "rev-active");
        cut.Find(Maximum).Change("32");
        cut.Find(Preferred).Change("3");
        cut.ValidateBuilder();
        cut.Find(Save).Click();

        var created = service.Created.Single();
        var options = created.Pipeline.Steps[0].Options!.Value;
        Assert.AreEqual("2", created.Revision);
        Assert.AreEqual(32, options.GetProperty("deepSkyMaximumOutlines").GetInt32());
        Assert.AreEqual(3, options.GetProperty("deepSkyPreferredOutlineLevel").GetInt32());
        Assert.AreEqual("[1e+02]", options.GetProperty("future").GetRawText());
        Assert.AreEqual(source, service.RevisionDetail!.Pipeline.Steps[0].Options!.Value.GetRawText());
        Assert.IsEmpty(service.Commands);

        var reopened = Open(context, "rev-new");
        Assert.AreEqual("32", reopened.Find(Maximum).GetAttribute("value"));
        Assert.AreEqual("3", reopened.Find(Preferred).GetAttribute("value"));
        reopened.ValidateBuilder();
        Assert.IsTrue(reopened.Find(Save).HasAttribute("disabled"));
        Assert.HasCount(1, service.Created);
    }

    private static IRenderedComponent<ProcessingGraphEditorPage> Open(BunitContext context, string revisionId)
    {
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(ProcessingGraphEditorPage.NodeHref(revisionId, "scene"));
        return context.Render<ProcessingGraphEditorPage>();
    }

    private static ProcessingExecutionPagesTests.GraphUiService Configure(BunitContext context, string? source)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var registry = ProcessingGraphPagesTests.Registry();
        var active = registry.Revisions[0];
        using var document = source is null ? null : JsonDocument.Parse(source);
        var pipeline = new CapturePipelineConfig([
            new("ProjectedScene", "scene", 10, document?.RootElement.Clone(), ["$raw"])
        ]);
        var original = new CameraAgentProcessingGraphRevisionDetail(active, PipelineBuilderTestSetup.WithSpine(pipeline), null, null);
        var revisions = new Dictionary<string, CameraAgentProcessingGraphRevisionDetail>(StringComparer.Ordinal)
        {
            [active.RevisionId] = original
        };
        var service = new ProcessingExecutionPagesTests.GraphUiService
        {
            Registry = registry,
            StepAliases = PipelineBuilderTestSetup.Aliases,
            RevisionDetail = original,
            RevisionDetailHandler = (id, _) => ValueTask.FromResult(
                OperatorUiResult<CameraAgentProcessingGraphRevisionDetail>.Success(revisions[id])),
            Preview = candidate => OperatorUiResult<CaptureProcessingPlanPreview>.Success(
                new(candidate.SchemaVersion, candidate.DependencyPolicy, new string('D', 64), new string('E', 64), [], [])),
            Create = command =>
            {
                var draft = active with
                {
                    RevisionId = "rev-new",
                    Name = command.Name,
                    Revision = command.Revision,
                    Lifecycle = ProcessingGraphRevisionLifecycle.Draft
                };
                revisions.Add(draft.RevisionId, new(draft, command.Pipeline, null, null));
                return OperatorUiResult<ProcessingGraphRevisionState>.Success(draft);
            }
        };
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(service);
        return service;
    }
}
