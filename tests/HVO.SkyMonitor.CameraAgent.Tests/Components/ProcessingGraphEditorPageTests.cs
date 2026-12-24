extern alias InstallerRuntime;

using System.Text.Json;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using InstallerDefaults = InstallerRuntime::HVO.SkyMonitor.Deployment.CameraConfigurationDefaults;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed partial class ProcessingGraphEditorPageTests
{
    private static readonly string[] RawDependency = ["$raw"];
    private static readonly NightlyProductSourceChoice PinnedStillSource = new(
        "NightlyPreview", "rev-active", "nightly-preview", new string('A', 64), new string('B', 64));
    private static readonly JsonSerializerOptions FixtureJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter<CaptureProcessingPersistenceMode>() }
    };

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HostInspectorKeepsSettingsReadableAndGatesEditor(bool canMutate)
    {
        using var context = OperatorUiTestData.CreateContext(canMutate);
        var module = context.JSInterop.SetupModule("./Components/Operations/SceneSettingsEditor.razor.js");
        var group = CameraAgentSettingsCatalogue.FindGroup("processingGraphs")!;
        var fields = group.Settings.Select(field => new CameraAgentSettingState(
            field.Key, JsonSerializer.SerializeToElement(75), true, CameraAgentSettingSource.SettingsFile,
            null, true, null, null, null, null)).ToArray();
        module.Setup<CameraAgentSettingsGroupState>("loadGroup", "processingGraphs")
            .SetResult(new("processingGraphs", "fixture", true, null, fields));
        var cut = context.Render<BuilderHostInspector>(parameters => parameters.Add(component => component.Alias, "ReplayRunner"));

        cut.WaitForAssertion(() => Assert.Contains("75", cut.Markup));
        Assert.HasCount(canMutate ? 1 : 0, cut.FindAll("button[type='submit']"));
    }

    [TestMethod]
    public void ViewerSeesGraphPreviewWithoutEditingIt()
    {
        using var context = OperatorUiTestData.CreateContext(canMutate: false);
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.WaitForAssertion(() => Assert.Contains("Read-only graph preview", cut.Markup));
        Assert.IsEmpty(cut.FindAll("#builder-save, #builder-validate, input, textarea, .palette-module"));
    }

    [TestMethod]
    public void NewGraphShowsLockedSpineAndFullPaletteFromInstallerDefaults()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        var fixedNodes = cut.FindAll(".canvas-node.locked").Take(10).Select(static node => node.GetAttribute("data-node-id")).ToArray();
        CollectionAssert.AreEqual(BuilderModuleCatalog.Spine.Select(static item => item.Id).ToArray(), fixedNodes);
        Assert.HasCount(39, cut.FindAll(".palette-module[data-module]"));
        Assert.AreEqual("TimeLapse · Automations", cut.Find(".palette-module[data-module='TimeLapse'] small").TextContent);
        Assert.AreEqual("NightlyProducts · Automations", cut.Find(".palette-module[data-module='NightlyProducts'] small").TextContent);
        Assert.HasCount(6, cut.FindAll(".canvas-band:not(.band-spine)"));
        Assert.HasCount(20, cut.FindAll(".canvas-node:not([data-node-id='$raw'])"));
        Assert.DoesNotContain("Annotation", cut.FindAll(".palette-module").Select(static node => node.GetAttribute("data-module")));
        Assert.DoesNotContain("MeteorShowers", cut.FindAll(".palette-module").Select(static node => node.GetAttribute("data-module")));
        Assert.IsEmpty(cut.FindAll("input[aria-label*='exposure'],input[aria-label*='cadence']"));
        Assert.HasCount(0, service.Created);
    }

    [TestMethod]
    public void PaletteAddsAnOptionalNodeAndUndoRedoPreservesItsSlot()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.Find("input[placeholder='Search optional modules…']").Input("small body");
        cut.Find("input[placeholder='Search optional modules…']").Input("PredictedSmallBodyLayer");
        cut.Find("button[data-module='PredictedSmallBodyLayer']").Click();
        Assert.IsNotNull(cut.Find(".canvas-node[data-node-id='PredictedSmallBodyLayer']"));
        Assert.IsNotNull(cut.Find(".builder-inspector input[id$='-outputVariant']"));
        StringAssert.Contains(cut.Find("figcaption").TextContent, "approximate", StringComparison.Ordinal);
        cut.Find("button[aria-label='Undo']").Click();
        Assert.IsEmpty(cut.FindAll(".canvas-node[data-node-id='PredictedSmallBodyLayer']"));
        cut.Find("button[aria-label='Redo']").Click();
        Assert.IsNotNull(cut.Find(".canvas-node[data-node-id='PredictedSmallBodyLayer']"));
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline;
        CollectionAssert.AreEqual(RawDependency, saved.Steps.Single(step => step.Id == "PredictedSmallBodyLayer").DependsOn!.ToArray());
        Assert.IsTrue(saved.Steps.Where(step => step.Id is "OverlayManifest" or "PresentationMaterializer")
            .All(step => step.DependsOn!.Contains("PredictedSmallBodyLayer", StringComparer.Ordinal)));
        Assert.HasCount(0, service.Commands);
    }

    [TestMethod]
    public void RetiredAndUnknownKindsAreIgnoredAndMissingSpineRequiresAcknowledgement()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, new([
            new("Annotation", "removed", DependsOn: ["$raw"]),
            new("UnknownThing", "unknown", DependsOn: ["$raw"]),
            new("Preview", "preview", DependsOn: ["$raw"])
        ]));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "preview", completeSpine: false);
        StringAssert.Contains(cut.Markup, "Ignored unsupported module", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "Required spine node Calibration was missing", StringComparison.Ordinal);
        Assert.IsNotNull(cut.Find(".canvas-node[data-node-id='Calibration'].locked"));
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
        cut.FindAll("button").Single(button => button.TextContent == "Acknowledge restored spine").Click();
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline;
        Assert.HasCount(10, saved.Steps);
        Assert.IsFalse(saved.Steps.Any(step => step.Id is "removed" or "unknown"));
    }

    [TestMethod]
    public void SchedulePinsUseTheirRealNodeIdsAndOnlyEnabledDefinitionsWarn()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.Services.AddSingleton<IScheduledProductPinProvider>(new TestPins());
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.HasCount(1, cut.FindAll("[data-node-id='$raw'] .product-pin"));
        Assert.HasCount(2, cut.FindAll("[data-node-id='NightlyPreview'] .product-pin"));
        Assert.HasCount(0, cut.FindAll("[data-node-id='CombinedPreview'] .product-pin"));
        Assert.AreEqual("/operations/automations?definition=nightly-trails",
            cut.Find(".disabled-pin").GetAttribute("href"));
        StringAssert.Contains(cut.Find(".disabled-pin").GetAttribute("aria-label"), "Nightly trails (Star trail, disabled)", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".automation-breaks"));

        cut.Find("button[aria-label='Enable NightlyPreview']").Click();
        var warning = cut.Find(".automation-breaks");
        StringAssert.Contains(warning.TextContent, "NightlyPreview is disabled", StringComparison.Ordinal);
        Assert.AreEqual("/operations/automations?definition=nightly-keogram", warning.QuerySelector("a")!.GetAttribute("href"));
        Assert.IsFalse(warning.TextContent.Contains("Nightly trails", StringComparison.Ordinal));
        cut.Find("#builder-save").Click();
        Assert.AreEqual(false, service.Created.Single().Pipeline.Steps.Single(step => step.Id == "NightlyPreview").Enabled);

        cut.Find("button[aria-label='Undo']").Click();
        Assert.IsEmpty(cut.FindAll(".automation-breaks"));
        cut.Find("[data-node-id='NightlyPreview'] .select-node").Click();
        cut.FindAll(".builder-inspector button").Single(button => button.TextContent == "Remove").Click();
        StringAssert.Contains(cut.Find(".automation-breaks").TextContent, "NightlyPreview is missing", StringComparison.Ordinal);
        Assert.HasCount(1, cut.FindAll(".product-pin"));
    }

    [TestMethod]
    public void ChangedDraftOutputWarnsForThePinnedStillSourceUntilUndo()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.Services.AddSingleton<IScheduledProductPinProvider>(new TestPins(readDraftSources: pipeline =>
        {
            var options = pipeline.Steps.Single(step => step.Id == PinnedStillSource.NodeId).Options!.Value;
            var variant = options.GetProperty("outputVariant").GetString()!;
            return ValueTask.FromResult<IReadOnlyList<NightlyProductSourceChoice>?>(
                [PinnedStillSource with { OutputVariant = variant }]);
        }));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        Assert.IsEmpty(cut.FindAll(".automation-breaks"));

        cut.Find("[data-node-id='NightlyPreview'] .select-node").Click();
        cut.FindAll(".builder-inspector button").Single(button => button.TextContent == "Expand").Click();
        cut.Find(".builder-inspector input[id$='-outputVariant']").Change("edited-nightly-preview");

        var warning = cut.WaitForElement(".automation-breaks");
        StringAssert.Contains(warning.TextContent, "NightlyPreview no longer produces the pinned still output", StringComparison.Ordinal);
        Assert.AreEqual("/operations/automations?definition=nightly-keogram", warning.QuerySelector("a")!.GetAttribute("href"));
        cut.Find("button[aria-label='Undo']").Click();
        Assert.IsEmpty(cut.FindAll(".automation-breaks"));
    }

    [TestMethod]
    public void FailedDraftSourceReadLeavesDraftSavingAvailable()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.Services.AddSingleton<IScheduledProductPinProvider>(new TestPins(readDraftSources: _ =>
            ValueTask.FromException<IReadOnlyList<NightlyProductSourceChoice>?>(new IOException("The draft sources could not be read."))));
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        Assert.IsEmpty(cut.FindAll(".automation-breaks"));
        Assert.IsNotNull(cut.Find("[data-node-id='NightlyPreview'] .product-pin"));
        cut.Find("#builder-save").Click();
        Assert.HasCount(1, service.Created);
    }

    [TestMethod]
    public void UnavailableAutomationUsageLeavesDraftSavingAvailable()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.Services.AddSingleton<IScheduledProductPinProvider>(new TestPins(unavailable: true));
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);

        Assert.IsEmpty(cut.FindAll(".product-pin"));
        StringAssert.Contains(cut.Find(".automation-breaks").TextContent, "Scheduled usage is unavailable", StringComparison.Ordinal);
        cut.Find("#builder-save").Click();
        Assert.HasCount(1, service.Created);
    }

    [TestMethod]
    public void CenteredStagesAreReadOnlyAndPredictionPlaceholderDoesNotAlterTheDefinition()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context, new([new(BuilderModuleCatalog.Measurement, DependsOn: ["$raw"])]));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, BuilderModuleCatalog.Prediction);

        Assert.IsNotNull(cut.Find($".canvas-node.locked[data-node-alias='{BuilderModuleCatalog.Measurement}']"));
        Assert.IsNotNull(cut.Find($".canvas-node.locked[data-node-alias='{BuilderModuleCatalog.Prediction}']"));
        StringAssert.Contains(cut.Find(".builder-inspector").TextContent, "System-managed step", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".builder-inspector input,.builder-inspector select"));
        cut.ValidateBuilder();
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));
    }

    [TestMethod]
    public void DetailLinksUseTheBuilderAndEscapedQueryValues()
    {
        Assert.AreEqual("/operations/pipeline/graphs/new?from=rev%2Fone&node=..", ProcessingGraphEditorPage.NodeHref("rev/one", ".."));
        using var context = OperatorUiTestData.CreateContext();
        Configure(context, new([new("Preview", "a/b?", DependsOn: ["$raw"])]));
        var detail = context.Render<ProcessingGraphDetailPage>(parameters => parameters.Add(static page => page.RevisionId, "rev-active"));

        var href = detail.Find(".definition-node__link").GetAttribute("href");
        Assert.AreEqual(ProcessingGraphEditorPage.NodeHref("rev-active", "a/b?"), href);
        Assert.AreEqual("/operations/pipeline/graphs/new?from=rev-active&node=a%2Fb%3F", href);

        context.Services.GetRequiredService<NavigationManager>().NavigateTo(href!);
        var builder = PipelineBuilderTestSetup.RenderBuilder(context, node: "a/b?");
        Assert.IsNotNull(builder.Find(".canvas-node.selected[data-node-id='a/b?']"));
    }

    [TestMethod]
    public void SplitterRoundTripExpandsFanOutAndKeepsPresentationLayoutInExportOnly()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var splitter = draft.Add(BuilderModuleCatalog.Find("Splitter")!, BuilderSlot.Pre)!;
        var first = draft.Add(BuilderModuleCatalog.Find("Preview")!, BuilderSlot.Pre)!;
        var second = draft.Add(BuilderModuleCatalog.Find("ImageQuality")!, BuilderSlot.Pre)!;
        Assert.IsTrue(draft.Connect(splitter, first));
        Assert.IsTrue(draft.Connect(splitter, second));
        Assert.IsFalse(draft.Connect(first, splitter), "A cycle must be rejected.");
        Assert.IsNull(draft.Add(BuilderModuleCatalog.Find("Preview")!, BuilderSlot.Presentation));

        Assert.IsTrue(draft.TryCompile(out var pipeline, out var errors), string.Join(", ", errors));
        Assert.IsFalse(pipeline.Steps.Any(step => step.Type == "Splitter"));
        Assert.IsNull(pipeline.Steps.Single(step => step.Id == first.Id).Publication);
        CollectionAssert.AreEqual(RawDependency, pipeline.Steps.Single(step => step.Id == first.Id).DependsOn!.ToArray());
        CollectionAssert.AreEqual(RawDependency, pipeline.Steps.Single(step => step.Id == second.Id).DependsOn!.ToArray());
        var exported = draft.Export(pipeline);
        StringAssert.Contains(exported, "x-builderLayout", StringComparison.Ordinal);
        var imported = BuilderDraft.Import(exported, PipelineBuilderTestSetup.Aliases);
        Assert.IsNotNull(imported.Find(splitter.Id));
        Assert.IsTrue(imported.Find(first.Id)!.Row.DependsOn.Contains(splitter.Id));
        Assert.IsTrue(imported.Find(second.Id)!.Row.DependsOn.Contains(splitter.Id));
        Assert.IsTrue(imported.TryCompile(out var roundTrip, out _));
        Assert.AreEqual(JsonSerializer.Serialize(pipeline), JsonSerializer.Serialize(roundTrip));
        var reopened = BuilderDraft.Open(pipeline, "saved", "2", "revision", null, PipelineBuilderTestSetup.Aliases);
        Assert.IsNull(reopened.Find(splitter.Id));
    }

    [TestMethod]
    public void ImportedOverlapsAndDanglingInputsAreInlineErrors()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var first = draft.Find("ScenePresentation")!;
        var second = draft.Find("CloudPresentation")!;
        second.Cell = first.Cell;
        second.Row.DependsOn.Add("missing-preview");
        Assert.IsFalse(draft.TryCompile(out _, out var errors));
        Assert.IsTrue(errors.Any(problem => problem.Message.Contains("overlap", StringComparison.Ordinal)));
        Assert.IsTrue(errors.Any(problem => problem.Message.Contains("missing-preview", StringComparison.Ordinal)));
        second.Row.DependsOn.Remove("missing-preview");
        draft.AutoLayout();
        Assert.IsTrue(draft.TryCompile(out _, out _));
    }

    [TestMethod]
    public void InstallerStarterMatchesCanonicalFixtureAndAllGraphModulesHaveTypedDescriptors()
    {
        var latestId = OperatingSystem.IsLinux() ? InstallerDefaults.Current.Id : CameraConfigurationDefaultsVersion.LatestId;
        Assert.AreEqual(latestId, BuilderDraft.InstallerPipelineVersion);
        var fixture = Path.Combine(FindRepoRoot(), "tests", "fixtures", "installer-configuration-defaults", $"{latestId}.camera-module.json");
        using var document = JsonDocument.Parse(File.ReadAllText(fixture));
        var expected = document.RootElement.GetProperty("pipeline").Deserialize<CapturePipelineConfig>(FixtureJson)!;
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(draft.TryCompile(out var pipeline, out _));
        Assert.AreEqual(CaptureContractJson.ComputeCanonicalJsonSha256(expected), CaptureContractJson.ComputeCanonicalJsonSha256(pipeline));
        Assert.HasCount(27, PipelineBuilderTestSetup.Aliases);
        foreach (var alias in PipelineBuilderTestSetup.Aliases)
            Assert.IsNotNull(ProcessingNodeOptionsForm.DescriptorFor(alias), alias);
    }

    [TestMethod]
    public void FrameFactsApproximationSubstitutesSampleTokensWithoutRasterizing()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var editorPreview = BuilderOverlayPreview.For(draft.Find("EnvironmentPresentation")!)!;
        Assert.HasCount(4, editorPreview.Corners);
        Assert.IsTrue(editorPreview.Corners.SelectMany(static corner => corner.Lines)
            .Any(static line => line.Contains("1284", StringComparison.Ordinal)));
        Assert.IsFalse(editorPreview.Corners.SelectMany(static corner => corner.Lines)
            .Any(static line => line.Contains("{{", StringComparison.Ordinal)));
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "global.json")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static ProcessingExecutionPagesTests.GraphUiService Configure(BunitContext context, CapturePipelineConfig? pipeline = null)
    {
        var registry = ProcessingGraphPagesTests.Registry();
        var service = new ProcessingExecutionPagesTests.GraphUiService
        {
            StepAliases = PipelineBuilderTestSetup.Aliases,
            Registry = registry,
            RevisionDetail = pipeline is null ? null : new(registry.Revisions[0], pipeline, null, null),
            Preview = candidate => OperatorUiResult<CaptureProcessingPlanPreview>.Success(new(candidate.SchemaVersion, candidate.DependencyPolicy,
                new string('D', 64), new string('E', 64), [], [])),
            Create = command => OperatorUiResult<ProcessingGraphRevisionState>.Success(registry.Revisions[0] with
            {
                RevisionId = "draft-created",
                Name = command.Name,
                Revision = command.Revision,
                Lifecycle = ProcessingGraphRevisionLifecycle.Draft
            })
        };
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(service);
        if (pipeline is not null)
            context.Services.GetRequiredService<NavigationManager>().NavigateTo("/operations/pipeline/graphs/new?from=rev-active");
        return service;
    }

    private sealed class TestPins(bool unavailable = false,
        Func<CapturePipelineConfig, ValueTask<IReadOnlyList<NightlyProductSourceChoice>?>>? readDraftSources = null)
        : IScheduledProductPinProvider
    {
        public ValueTask<CameraAgentAutomationGraphUsage> ReadGraphUsageAsync(CancellationToken cancellationToken)
        {
            if (unavailable)
                return ValueTask.FromException<CameraAgentAutomationGraphUsage>(new IOException("The local automation store could not be read."));
            var keogram = new CameraAgentAutomationNodeUsage("NightlyPreview", "nightly-keogram", "Nightly horizon", "Keogram",
                true, "/operations/automations?definition=nightly-keogram");
            var usage = new CameraAgentAutomationGraphUsage("rev-active",
            [
                new("$raw", "hourly", "Hourly video", "Time-lapse", true, "/operations/automations?definition=hourly"),
                keogram,
                new("NightlyPreview", "nightly-trails", "Nightly trails", "Star trail", false, "/operations/automations?definition=nightly-trails")
            ])
            {
                StillSources = [new(keogram, new NightlyProductOptions
                {
                    SourceNodeId = PinnedStillSource.NodeId,
                    SourceOutputVariant = PinnedStillSource.OutputVariant,
                    SourceRecipeIdentitySha256 = PinnedStillSource.RecipeIdentitySha256,
                    RigProfileSha256 = PinnedStillSource.RigProfileSha256
                }, PendingRestart: false)]
            };
            return ValueTask.FromResult(usage);
        }

        public ValueTask<IReadOnlyList<NightlyProductSourceChoice>?> ReadDraftSourcesAsync(
            CapturePipelineConfig pipeline, CancellationToken cancellationToken) =>
            readDraftSources?.Invoke(pipeline) ?? ValueTask.FromResult<IReadOnlyList<NightlyProductSourceChoice>?>(null);
    }
}
