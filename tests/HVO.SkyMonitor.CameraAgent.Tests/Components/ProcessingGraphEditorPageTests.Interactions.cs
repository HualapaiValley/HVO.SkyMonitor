using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class ProcessingGraphEditorPageTests
{
    private static readonly string[] CloudAssessmentDependency = ["CloudAssessment"];

    [TestMethod]
    public void InspectorToggleShowsBlockingDependentAndOneUndoRestoresEnabledNode()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var previews = 0;
        service.BuilderPreviewHandler = (pipeline, _, _) =>
        {
            previews++;
            Assert.AreEqual(false, pipeline.Steps.Single(step => step.Id == "CloudAssessment").Enabled);
            var layer = pipeline.Steps.Single(step => step.Id == "CloudPresentation");
            Assert.AreNotEqual(false, layer.Enabled);
            CollectionAssert.AreEqual(CloudAssessmentDependency, layer.DependsOn!.ToArray());
            return ValueTask.FromResult(new BuilderGraphPreview(
                OperatorUiResult<CaptureProcessingPlanPreview>.Failure(OperatorUiResultKind.Invalid, "Enabled processing nodes require disabled inputs."),
                [new("CloudAssessment", ["CloudPresentation"])]));
        };
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "CloudAssessment");
        const string checkbox = ".inspector-options input[id$='-enabled']";
        Assert.IsTrue(cut.Find(checkbox).HasAttribute("checked"));

        cut.Find(checkbox).Change(false);

        Assert.AreEqual(1, previews);
        Assert.IsFalse(cut.Find(checkbox).HasAttribute("checked"));
        StringAssert.Contains(cut.Find(".validation-details .issue").TextContent,
            "CloudAssessment is disabled. Required by CloudPresentation", StringComparison.Ordinal);
        Assert.IsTrue(cut.Find("#builder-save").HasAttribute("disabled"));

        cut.Find("button[aria-label='Undo']").Click();
        Assert.IsTrue(cut.Find(checkbox).HasAttribute("checked"));
        Assert.IsTrue(cut.Find("button[aria-label='Undo']").HasAttribute("disabled"));
        Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        Assert.IsEmpty(cut.FindAll(".validation-details .issue"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ResetPreservesLegacyDisabledCloudAssessment(bool hasEditedGrid)
    {
        using var context = new BunitContext();
        var options = hasEditedGrid
            ? JsonSerializer.SerializeToElement(new { enabled = false, gridColumns = 8 })
            : JsonSerializer.SerializeToElement(new { enabled = false });
        var service = Configure(context, new([new("CloudAssessment", "cloud", 10, options, ["$raw"])],
            CapturePipelineSchemaVersions.LegacyV1, CapturePipelineDependencyPolicy.LegacyInference));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "cloud");
        const string checkbox = ".inspector-options input[id$='-enabled']";
        const string reset = ".inspector-options button[id$='-reset-defaults']";
        const string grid = ".inspector-options input[id$='-gridColumns']";
        Assert.IsFalse(cut.Find(checkbox).HasAttribute("checked"));
        Assert.AreEqual(hasEditedGrid ? "8" : "16", cut.Find(grid).GetAttribute("value"));
        Assert.AreEqual(!hasEditedGrid, cut.Find(reset).HasAttribute("disabled"));

        if (hasEditedGrid)
            cut.Find(reset).Click();

        Assert.AreEqual("16", cut.Find(grid).GetAttribute("value"));
        Assert.IsFalse(cut.Find(checkbox).HasAttribute("checked"));
        Assert.IsTrue(cut.Find(reset).HasAttribute("disabled"));
        cut.Find("#builder-save").Click();
        var saved = service.Created.Single().Pipeline.Steps.Single(step => step.Id == "cloud");
        Assert.AreEqual(false, saved.Enabled);
        Assert.IsFalse(saved.Options!.Value.GetProperty("enabled").GetBoolean());
        if (hasEditedGrid)
            Assert.AreEqual(16, saved.Options.Value.GetProperty("gridColumns").GetInt32());

        cut.Find(checkbox).Change(true);
        cut.Find("#builder-save").Click();
        var reenabled = service.Created.Last().Pipeline.Steps.Single(step => step.Id == "cloud");
        Assert.AreNotEqual(false, reenabled.Enabled);
        Assert.IsTrue(reenabled.Options!.Value.GetProperty("enabled").GetBoolean());
    }

    [TestMethod]
    public void CenteredRegionalVisibilityResetAndTogglePreserveIndependentPredictionWiring()
    {
        using var context = new BunitContext();
        var durable = new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal);
        var pipeline = new CapturePipelineConfig(
        [
            new(BuilderModuleCatalog.Measurement, DependsOn: ["$raw"], Required: false, Publication: durable),
            new(RegionalStellarVisibilityProducts.StepAlias, "regional", 30, JsonSerializer.SerializeToElement(new { gridColumns = 6 }),
                ["$raw", BuilderModuleCatalog.Measurement], Required: false, Enabled: false, Publication: durable)
        ], CapturePipelineSchemaVersions.ExplicitV2, CapturePipelineDependencyPolicy.RejectEnabledHardDependent);
        var service = Configure(context, pipeline);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "regional");
        const string checkbox = ".inspector-options input[id$='-enabled']";
        cut.Find(".inspector-options button[id$='-reset-defaults']").Click();
        Assert.AreEqual("4", cut.Find(".inspector-options input[id$='-gridColumns']").GetAttribute("value"));
        Assert.IsFalse(cut.Find(checkbox).HasAttribute("checked"));
        cut.Find("#builder-save").Click();
        var disabled = service.Created.Single().Pipeline;
        Assert.AreEqual(false, disabled.Steps.Single(step => step.Id == "regional").Enabled);
        Assert.IsFalse(disabled.Steps.Any(step => step.Type == BuilderModuleCatalog.Prediction));

        cut.Find(checkbox).Change(true);
        cut.Find("#builder-save").Click();
        var enabled = service.Created[1].Pipeline;
        Assert.IsTrue(enabled.Steps.Any(step => step.Type == BuilderModuleCatalog.Prediction));
        CollectionAssert.AreEquivalent(new[] { "$raw", BuilderModuleCatalog.Measurement, BuilderModuleCatalog.Prediction },
            enabled.Steps.Single(step => step.Id == "regional").DependsOn!.ToArray());

        cut.Find(checkbox).Change(false);
        cut.Find("#builder-save").Click();
        var disabledAgain = service.Created[2].Pipeline;
        Assert.IsFalse(disabledAgain.Steps.Any(step => step.Type == BuilderModuleCatalog.Prediction));
        CollectionAssert.AreEquivalent(new[] { "$raw", BuilderModuleCatalog.Measurement },
            disabledAgain.Steps.Single(step => step.Id == "regional").DependsOn!.ToArray());
    }

    [TestMethod]
    public void SplitterCannotReplaceALockedSpineConnection()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var splitter = draft.Add(BuilderModuleCatalog.Find(BuilderModuleCatalog.Splitter)!, BuilderSlot.Pre)!;
        var producer = draft.Find("RollingCombination")!;
        var consumer = draft.Find("CombinedPreview")!;
        Assert.IsTrue(draft.IsLockedEdge(consumer, producer.Id));
        draft.Disconnect(splitter, "$raw");
        Assert.IsTrue(draft.Connect(producer, splitter));

        Assert.IsFalse(draft.Connect(splitter, consumer));
        draft.Disconnect(consumer, producer.Id);

        CollectionAssert.AreEqual(new[] { producer.Id }, consumer.Row.DependsOn.ToArray());
        Assert.IsTrue(draft.TryCompile(out var pipeline, out var errors), string.Join(", ", errors));
        CollectionAssert.AreEqual(new[] { producer.Id }, pipeline.Steps.Single(step => step.Id == consumer.Id).DependsOn!.ToArray());
    }

    [TestMethod]
    public void LayoutImportCannotRerouteALockedSpineConnectionThroughNestedSplitters()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(draft.TryCompile(out var pipeline, out _));
        var document = JsonNode.Parse(draft.Export(pipeline))!;
        document["x-builderLayout"]!["splitters"] = JsonNode.Parse("""
            [
              { "id": "first", "slot": "pre", "cell": 0, "input": "RollingCombination", "outputs": 2, "consumers": [] },
              { "id": "second", "slot": "pre", "cell": 1, "input": "first", "outputs": 2, "consumers": ["CombinedPreview"] }
            ]
            """);

        var imported = BuilderDraft.Import(document.ToJsonString(), PipelineBuilderTestSetup.Aliases);

        Assert.IsNotNull(imported.Find("second"));
        Assert.IsTrue(imported.Find("CombinedPreview")!.Row.DependsOn.SetEquals(["RollingCombination"]));
    }

    [TestMethod]
    [DataRow("JpegEncoding", "CombinedPreview")]
    [DataRow("WeatherCloudOverlay", "CombinedPreview")]
    [DataRow("Storage", "CombinedPreview")]
    public void NewOptionalNodeCompilesWithAlternativeProducer(string alias, string input)
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var module = BuilderModuleCatalog.Find(alias)!;
        var node = draft.Add(module, module.Slot)!;
        draft.Disconnect(node, "PresentationMaterializer");
        Assert.IsTrue(draft.Connect(draft.Find(input)!, node));

        Assert.IsTrue(draft.TryCompile(out var pipeline, out var errors), string.Join(", ", errors));
        var step = pipeline.Steps.Single(step => step.Id == node.Id);
        CollectionAssert.AreEquivalent(alias == "WeatherCloudOverlay" ? new[] { input, "CloudAssessment" } : [input],
            step.DependsOn!.ToArray());
        if (alias == "JpegEncoding")
            Assert.AreEqual("Preview", step.Options!.Value.GetProperty("sourceRole").GetString());
    }

    [TestMethod]
    public void AddingCenteredAstrometryWiresTheIndependentPrediction()
    {
        var pipeline = new CapturePipelineConfig([new(BuilderModuleCatalog.Measurement, DependsOn: ["$raw"])]);
        var draft = BuilderDraft.Open(PipelineBuilderTestSetup.WithSpine(pipeline), "centered", "1", "rev-active", null,
            PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(draft.Find(BuilderModuleCatalog.Prediction)!.DisplayOnly);
        var associations = draft.Add(BuilderModuleCatalog.Find("ExposureStellarAssociations")!, BuilderSlot.Analysis)!;
        var solve = draft.Add(BuilderModuleCatalog.Find("ExposureMeasuredAstrometry")!, BuilderSlot.Analysis)!;

        Assert.IsTrue(draft.TryCompile(out var compiled, out var errors), string.Join(", ", errors));
        CollectionAssert.AreEquivalent(new[] { associations.Id, BuilderModuleCatalog.Prediction },
            compiled.Steps.Single(step => step.Id == solve.Id).DependsOn!.ToArray());
        Assert.IsTrue(compiled.Steps.Any(step => step.Type == BuilderModuleCatalog.Prediction));
    }

    [TestMethod]
    public void CanvasConnectsAndDisconnectsPortsAndRejectsACycle()
    {
        using var context = new BunitContext();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context), "JpegEncoding");
        cut.Find("button[data-module='JpegEncoding']").Click();
        cut.Find("button[aria-label='Disconnect PresentationMaterializer from JpegEncoding']").Click();
        StringAssert.Contains(cut.Find(".validation-details .issue").TextContent, "JpegEncoding needs an input.", StringComparison.Ordinal);
        var wiresBefore = cut.FindAll(".canvas-wires path").Count;

        cut.Find("button[aria-label='Connect from CombinedPreview output']").Click();
        cut.Find("button[aria-label='Connect to JpegEncoding input']").Click();
        Assert.HasCount(wiresBefore + 1, cut.FindAll(".canvas-wires path"));
        Assert.IsNotNull(cut.Find("button[aria-label='Disconnect CombinedPreview from JpegEncoding']"));

        cut.Find("button[aria-label='Connect from JpegEncoding output']").Click();
        cut.Find("button[aria-label='Connect to CombinedPreview input']").Click();
        StringAssert.Contains(cut.Find(".validation-bar").TextContent, "Cannot connect JpegEncoding to CombinedPreview", StringComparison.Ordinal);
        Assert.HasCount(wiresBefore + 1, cut.FindAll(".canvas-wires path"));
    }

    [TestMethod]
    public void CanvasDragAndReorderChangesOptionalNodePlacement()
    {
        using var context = new BunitContext();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        cut.Find("button[data-module='PredictedSmallBodyLayer']").DragStart(new DragEventArgs());
        cut.Find(".canvas-band[data-slot='Pre']").Drop(new DragEventArgs());
        Assert.IsEmpty(cut.FindAll(".canvas-node[data-node-id='PredictedSmallBodyLayer']"));
        StringAssert.Contains(cut.Find(".validation-bar").TextContent, "cannot be added", StringComparison.Ordinal);

        cut.Find("button[data-module='PredictedSmallBodyLayer']").DragStart(new DragEventArgs());
        cut.Find(".canvas-band[data-slot='Presentation']").Drop(new DragEventArgs());
        const string added = ".canvas-node[data-node-id='PredictedSmallBodyLayer']";
        var initialPosition = cut.Find(added).GetAttribute("style");
        cut.Find(added).DragStart(new DragEventArgs());
        cut.Find(".canvas-node[data-node-id='ScenePresentation']").Drop(new DragEventArgs());
        var movedPosition = cut.Find(added).GetAttribute("style");
        Assert.AreNotEqual(initialPosition, movedPosition);

        cut.FindAll(".builder-inspector button").Single(button => button.TextContent == "Move later").Click();
        Assert.AreNotEqual(movedPosition, cut.Find(added).GetAttribute("style"));
        cut.Find("button[aria-label='Undo']").Click();
        Assert.AreEqual(movedPosition, cut.Find(added).GetAttribute("style"));
    }

    [TestMethod]
    public void AstrometryPresetAddsItsThreeNodesAndCanBeSaved()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        cut.FindAll(".palette-module").Single(button => button.TextContent.Contains("Measured astrometry branch", StringComparison.Ordinal)).Click();

        Assert.IsNotNull(cut.Find(".canvas-node.selected[data-node-id='MeasuredAstrometry']"));
        cut.Find("#builder-save").Click();
        var steps = service.Created.Single().Pipeline.Steps;
        CollectionAssert.Contains(steps.Single(step => step.Id == "MeasuredStellarAssociations").DependsOn!.ToArray(), "AstrometryPrediction");
        CollectionAssert.Contains(steps.Single(step => step.Id == "MeasuredAstrometry").DependsOn!.ToArray(), "MeasuredStellarAssociations");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ImportRejectsInvalidOrOversizeJsonWithoutReplacingDraft(bool oversize)
    {
        using var context = new BunitContext();
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        cut.Find(".builder-toolbar input").Change("unsaved-draft");
        var content = oversize ? new string(' ', BuilderDraft.MaximumImportBytes + 1) : "{";

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(content, "pipeline.json"));

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find(".validation-bar [role='alert']").TextContent, "Import failed", StringComparison.Ordinal);
            Assert.AreEqual("unsaved-draft", cut.Find(".builder-toolbar input").GetAttribute("value"));
            Assert.IsFalse(cut.Find("#builder-save").HasAttribute("disabled"));
        });
    }

    [TestMethod]
    public void InspectorExtensionsAndConfiguredSchedulePinsRenderFromServices()
    {
        using var context = new BunitContext();
        var extension = new InspectorExtension();
        context.Services.AddSingleton<IBuilderInspectorExtension>(extension);
        context.Services.AddSingleton<IOptions<CameraAgentHostOptions>>(Options.Create(new CameraAgentHostOptions
        {
            TimeLapses = new() { Enabled = true },
            NightlyProducts = new() { Enabled = true, SourceNodeId = "CombinedPreview" }
        }));
        var service = Configure(context);
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "CloudAssessment");
        Assert.AreEqual("CloudAssessment", cut.Find(".builder-inspector output").TextContent);
        Assert.IsNotNull(extension.LastContext?.Options);
        Assert.IsFalse(extension.LastContext.ReadOnly);
        Assert.IsTrue(extension.LastContext.Changed.HasDelegate);
        Assert.HasCount(1, cut.FindAll("[data-node-id='$raw'] .product-pin"));
        Assert.HasCount(2, cut.FindAll("[data-node-id='CombinedPreview'] .product-pin"));
        Assert.IsEmpty(ConfiguredScheduledProductPins.From(new() { NightlyProducts = new() { Enabled = true, SourceNodeId = "" } }));

        cut.Find("[data-node-id='$raw'] .select-node").Click();
        Assert.IsEmpty(cut.FindAll(".builder-inspector output"));
    }

    [TestMethod]
    public void HostInspectorsRenderConfiguredValuesAndScheduledLinks()
    {
        using var context = new BunitContext();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CameraAgent:OrbitalElements:RequestTimeoutSeconds"] = "25" }).Build());
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        foreach (var (alias, field) in new[]
        {
            ("OrbitalElements", "Request timeout"), ("TransientDetection", "Mode"),
            ("MeasuredTransientTrails", "Enabled"), ("ReplayRunner", "Replay deadline"),
            ("SpaceWeather", "Enabled"), ("TimeLapse", "Maximum dimension")
        })
        {
            cut.Find($"button[data-module='{alias}']").Click();
            Assert.IsTrue(cut.FindAll(".host-settings dt").Any(term => term.TextContent == field), alias);
            if (alias == "OrbitalElements")
                Assert.IsTrue(cut.FindAll(".host-settings dd").Any(value => value.TextContent == "25"));
            if (alias == "TimeLapse")
                Assert.IsNotNull(cut.Find(".builder-inspector a[href='/operations/schedule']"));
        }
    }

    private sealed class InspectorExtension : IBuilderInspectorExtension
    {
        public BuilderInspectorContext? LastContext { get; private set; }

        public RenderFragment? Render(BuilderInspectorContext context)
        {
            LastContext = context;
            return context.StepAlias == "CloudAssessment" ? builder =>
            {
                builder.OpenElement(0, "output");
                builder.AddContent(1, context.NodeId);
                builder.CloseElement();
            }
            : null;
        }
    }
}
