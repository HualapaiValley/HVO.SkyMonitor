using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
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
        var service = Configure(context, LegacyPipelineWithCloud(options));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service, "cloud", completeSpine: false);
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
        var savedPipeline = service.Created.Single().Pipeline;
        Assert.AreEqual(CapturePipelineSchemaVersions.ExplicitV2, savedPipeline.SchemaVersion);
        var saved = savedPipeline.Steps.Single(step => step.Id == "cloud");
        Assert.AreEqual(false, saved.Enabled);
        AssertNoTopLevelEnabled(saved.Options);
        if (hasEditedGrid)
            Assert.AreEqual(16, saved.Options!.Value.GetProperty("gridColumns").GetInt32());
        else
            Assert.IsNull(saved.Options);

        cut.Find(checkbox).Change(true);
        cut.Find("#builder-save").Click();
        var reenabledPipeline = service.Created.Last().Pipeline;
        Assert.AreEqual(CapturePipelineSchemaVersions.ExplicitV2, reenabledPipeline.SchemaVersion);
        var reenabled = reenabledPipeline.Steps.Single(step => step.Id == "cloud");
        Assert.AreNotEqual(false, reenabled.Enabled);
        AssertNoTopLevelEnabled(reenabled.Options);
        if (hasEditedGrid)
            Assert.AreEqual(16, reenabled.Options!.Value.GetProperty("gridColumns").GetInt32());
        else
            Assert.IsNull(reenabled.Options);

        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-legacy-cloud-preview");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var baseline = EdgeUpgradeLaneTests.CreateConfiguration();
            var disabledPlan = factory.PreviewPlan(baseline with { Pipeline = savedPipeline });
            Assert.IsFalse(disabledPlan.EffectiveNodes.Any(node => node.Id == "cloud"));
            var enabledPlan = factory.PreviewPlan(baseline with { Pipeline = reenabledPipeline });
            Assert.IsTrue(enabledPlan.EffectiveNodes.Any(node => node.Id == "cloud"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void LegacyEnabledStrippingPreservesRetainedJsonAndNestedOverlayLayerEnabled()
    {
        var manifestJson = """{"useSceneStyle":true,"useRichFrameFacts":true,"environmentFactsVariant":"presentation-metadata-facts-v3","environmentVariant":"environment-layer-v2","layers":[{"kind":"cloud-mask","enabled":false}]}""";
        var cloudJson = """{"Enabled":false,"gridColumns":"8"}""";
        var legacy = LegacyPipelineWithCloud(JsonSerializer.Deserialize<JsonElement>(cloudJson),
            JsonSerializer.Deserialize<JsonElement>(manifestJson));

        var draft = BuilderDraft.Open(legacy, "legacy", "2", "rev-legacy", null, PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(draft.TryCompile(out var compiled, out var problems), string.Join(", ", problems));
        Assert.AreEqual(CapturePipelineSchemaVersions.ExplicitV2, compiled.SchemaVersion);

        var compiledCloud = compiled.Steps.Single(step => step.Id == "cloud");
        Assert.AreEqual(false, compiledCloud.Enabled);
        AssertNoTopLevelEnabled(compiledCloud.Options);
        Assert.AreEqual("""{"gridColumns":"8"}""", compiledCloud.Options!.Value.GetRawText());

        var compiledManifest = compiled.Steps.Single(step => step.Id == "OverlayManifest");
        Assert.AreEqual(manifestJson, compiledManifest.Options!.Value.GetRawText());

        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-legacy-nested-preview");
        try
        {
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var plan = factory.PreviewPlan(EdgeUpgradeLaneTests.CreateConfiguration() with { Pipeline = compiled });
            Assert.IsFalse(plan.EffectiveNodes.Any(node => node.Id == "cloud"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static CapturePipelineConfig LegacyPipelineWithCloud(JsonElement cloudOptions, JsonElement? manifestOptions = null)
    {
        var starterDraft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(starterDraft.TryCompile(out var starter, out _));
        var legacySteps = starter.Steps
            .Where(step => step.Id is not ("CloudPresentation" or "CloudAssessment"))
            .Select(step => step.Id switch
            {
                "OverlayManifest" => step with
                {
                    DependsOn = step.DependsOn!.Where(dep => dep != "CloudPresentation").ToArray(),
                    Options = manifestOptions ?? step.Options
                },
                "PresentationMaterializer" => step with
                {
                    DependsOn = step.DependsOn!.Where(dep => dep != "CloudPresentation").ToArray()
                },
                _ => step
            })
            .Append(new("CloudAssessment", "cloud", 10, cloudOptions, ["$raw"], Required: false))
            .ToArray();
        return new(legacySteps, CapturePipelineSchemaVersions.LegacyV1, CapturePipelineDependencyPolicy.LegacyInference);
    }

    private static void AssertNoTopLevelEnabled(JsonElement? options)
    {
        if (options is { ValueKind: JsonValueKind.Object } obj)
            Assert.IsFalse(obj.EnumerateObject().Any(static property => string.Equals(property.Name, "enabled", StringComparison.OrdinalIgnoreCase)));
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
    public void NestedSplittersRejectLockedSpineEdgeAndReplaceDuplicateNonLockedRootEdge()
    {
        var draft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        var first = draft.Add(BuilderModuleCatalog.Find(BuilderModuleCatalog.Splitter)!, BuilderSlot.Pre)!;
        var second = draft.Add(BuilderModuleCatalog.Find(BuilderModuleCatalog.Splitter)!, BuilderSlot.Pre)!;
        var producer = draft.Find("RollingCombination")!;
        var lockedConsumer = draft.Find("CombinedPreview")!;
        draft.Disconnect(first, "$raw");
        draft.Disconnect(second, "$raw");
        Assert.IsTrue(draft.Connect(producer, first));
        Assert.IsTrue(draft.Connect(first, second));

        Assert.IsFalse(draft.Connect(second, lockedConsumer));
        CollectionAssert.AreEqual(new[] { producer.Id }, lockedConsumer.Row.DependsOn.ToArray());

        var optionalConsumer = draft.Add(BuilderModuleCatalog.Find("Storage")!, BuilderSlot.Outputs)!;
        draft.Disconnect(optionalConsumer, "PresentationMaterializer");
        Assert.IsTrue(draft.Connect(producer, optionalConsumer));
        Assert.IsTrue(draft.Connect(second, optionalConsumer));
        CollectionAssert.AreEqual(new[] { second.Id }, optionalConsumer.Row.DependsOn.ToArray());
        Assert.IsTrue(draft.TryCompile(out var compiled, out var errors), string.Join(", ", errors));
        CollectionAssert.AreEqual(new[] { producer.Id }, compiled.Steps.Single(step => step.Id == optionalConsumer.Id).DependsOn!.ToArray());
    }

    [TestMethod]
    public void MixedGainRollingCombinationPreservesUntouchedPreSlotStepOrders()
    {
        var starterDraft = BuilderDraft.Start(PipelineBuilderTestSetup.Aliases);
        Assert.IsTrue(starterDraft.TryCompile(out var starter, out _));
        var mixedGain = new CaptureProcessingStepConfig("RollingCombination", "MixedGainStack", 10,
            JsonSerializer.SerializeToElement(new { recipe = "mixed-gain-normalized-mean", windowSize = 5 }), ["$raw"], Required: false);
        var preview = new CaptureProcessingStepConfig("Preview", "AuxPreview", 20, null, ["$raw"], Required: false);
        var source = starter with { Steps = [.. starter.Steps, mixedGain, preview] };

        var draft = BuilderDraft.Open(source, "mixed", "2", "rev-mixed", null, PipelineBuilderTestSetup.Aliases);
        Assert.AreEqual(BuilderSlot.Pre, draft.Find("MixedGainStack")!.Slot);
        Assert.AreEqual(0, draft.Find("MixedGainStack")!.Cell);
        Assert.AreEqual(BuilderSlot.Pre, draft.Find("AuxPreview")!.Slot);
        Assert.AreEqual(1, draft.Find("AuxPreview")!.Cell);

        Assert.IsTrue(draft.TryCompile(out var compiled, out var errors), string.Join(", ", errors));
        Assert.AreEqual(10, compiled.Steps.Single(step => step.Id == "MixedGainStack").Order);
        Assert.AreEqual(20, compiled.Steps.Single(step => step.Id == "AuxPreview").Order);
        Assert.IsFalse(draft.HasGraphChanges(compiled));

        Assert.IsTrue(draft.MoveRelative(draft.Find("AuxPreview")!, -1));
        Assert.IsTrue(draft.TryCompile(out var reordered, out errors), string.Join(", ", errors));
        Assert.AreEqual(0, reordered.Steps.Single(step => step.Id == "AuxPreview").Order);
        Assert.AreEqual(1, reordered.Steps.Single(step => step.Id == "MixedGainStack").Order);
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
    public async Task HostInspectorsLoadEachSettingsGroupAndKeepScheduledControlsInAutomations()
    {
        var context = new BunitContext();
        await using var lifetime = context.ConfigureAwait(false);
        using var settings = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var module = context.JSInterop.SetupModule("./Components/Operations/SceneSettingsEditor.razor.js");
        var expected = new[]
        {
            ("EnvironmentalAcquisition", "environmentalAcquisition", "queueCapacity"),
            ("OrbitalElements", "orbitalElements", "requestTimeoutSeconds"),
            ("TransientDetection", "transientDetection", "starSupportRadiusSourcePixels"),
            ("MeasuredTransientTrails", "artifactRead", "measuredTransientTrailsEnabled"),
            ("ReplayRunner", "processingGraphs", "replayDeadlineSeconds"),
            ("SpaceWeather", "spaceWeather", "products")
        };
        foreach (var (_, group, _) in expected)
        {
            module.Setup<CameraAgentSettingsGroupState>("loadGroup", group)
                .SetResult(await settings.GroupAsync(group).ConfigureAwait(false));
        }
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        foreach (var (alias, group, field) in expected)
        {
            await cut.Find($"button[data-module='{alias}']").ClickAsync(new()).ConfigureAwait(false);
            cut.WaitForAssertion(() =>
            {
                if (field == "products")
                    Assert.HasCount(4, cut.FindAll(".builder-inspector input[type=checkbox]"));
                else
                    Assert.IsNotNull(cut.Find($"[id='host-setting-{group}.{field}']"));
            });
            if (group == "transientDetection")
            {
                Assert.IsEmpty(cut.FindAll("[id='host-setting-transientDetection.mode']"));
                Assert.IsNotNull(cut.Find(".builder-inspector a[href='/operations/automations#transientDetection']"));
            }
        }

        await cut.Find("button[data-module='TimeLapse']").ClickAsync(new()).ConfigureAwait(false);
        Assert.IsNotNull(cut.Find(".builder-inspector a[href='/operations/automations']"));
        Assert.IsEmpty(cut.FindAll(".builder-inspector form"));
    }

    [TestMethod]
    public async Task HostInspectorSavesAChangedFieldAndRequiresReloadAfterAConflict()
    {
        var context = new BunitContext();
        await using var lifetime = context.ConfigureAwait(false);
        using var settings = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        const string group = "processingGraphs";
        const string setting = "processingGraphs.liveDeadlineSeconds";
        var before = await settings.GroupAsync(group).ConfigureAwait(false);
        var saved = await settings.WriteAsync(group, before.Version, new Dictionary<string, object?> { [setting] = 240 }).ConfigureAwait(false);
        var module = context.JSInterop.SetupModule("./Components/Operations/SceneSettingsEditor.razor.js");
        var load = module.Setup<CameraAgentSettingsGroupState>("loadGroup", group);
        load.SetResult(before);
        var save = module.Setup<SettingsEditorSaveResult>("saveGroup", invocation =>
            ((CameraAgentSettingsUpdateRequest)invocation.Arguments[1]!).ExpectedVersion == before.Version);
        save.SetResult(new(new(CameraAgentSettingsWriteStatus.PendingRestart, saved.Group!, []), null, false));
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, Configure(context));
        await cut.Find("button[data-module='ReplayRunner']").ClickAsync(new()).ConfigureAwait(false);
        var input = cut.WaitForElement($"[id='host-setting-{setting}']");
        Assert.IsTrue(cut.Find(".builder-inspector button[type=submit]").HasAttribute("disabled"));
        await input.InputAsync(new() { Value = "240" }).ConfigureAwait(false);
        Assert.IsFalse(cut.Find(".builder-inspector button[type=submit]").HasAttribute("disabled"));
        await cut.Find(".builder-inspector form").SubmitAsync(new()).ConfigureAwait(false);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".builder-inspector").TextContent,
            "Restart CameraAgent to apply saved settings", StringComparison.Ordinal));
        var request = (CameraAgentSettingsUpdateRequest)save.Invocations.Single().Arguments[1]!;
        Assert.IsTrue(string.Equals(before.Version, request.ExpectedVersion, StringComparison.Ordinal));
        Assert.HasCount(1, request.Values!);
        Assert.AreEqual(240, request.Values![setting].GetInt32());
        Assert.IsTrue(cut.Find(".builder-inspector button[type=submit]").HasAttribute("disabled"));

        module.Setup<SettingsEditorSaveResult>("saveGroup", invocation =>
            ((CameraAgentSettingsUpdateRequest)invocation.Arguments[1]!).ExpectedVersion == saved.Group!.Version)
            .SetResult(new(null, "The settings group changed since it was read.", true));
        await cut.Find($"[id='host-setting-{setting}']").InputAsync(new() { Value = "250" }).ConfigureAwait(false);
        await cut.Find(".builder-inspector form").SubmitAsync(new()).ConfigureAwait(false);
        Assert.IsNotNull(cut.Find(".builder-inspector [role=alert]"));
        Assert.IsTrue(cut.Find(".builder-inspector button[type=submit]").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task SceneInspectorDeepLinkUsesTheSharedEditorAndSavesOnlyInstanceSettings()
    {
        var context = new BunitContext();
        await using var lifetime = context.ConfigureAwait(false);
        using var settings = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        const string group = CameraAgentSettingsCatalogue.SceneContentGroup;
        var before = await settings.GroupAsync(group).ConfigureAwait(false);
        var saved = await settings.WriteAsync(group, before.Version, new Dictionary<string, object?>
        {
            [CameraAgentSettingsCatalogue.DepthPresetKey] = "Deep",
            [CameraAgentSettingsCatalogue.ConstellationIdsKey] = Array.Empty<string>()
        }).ConfigureAwait(false);
        var module = context.JSInterop.SetupModule("./Components/Operations/SceneSettingsEditor.razor.js");
        module.Setup<CameraAgentSettingsGroupState>("load").SetResult(before);
        module.Setup<SceneContentPreview>("preview", _ => true).SetResult(null!);
        var save = module.Setup<SettingsEditorSaveResult>("save", _ => true);
        save.SetResult(new(new(CameraAgentSettingsWriteStatus.PendingRestart, saved.Group!, []), null, false));
        var service = Configure(context, new([new("SceneStylePresentationLayerV1", "scene-layer", DependsOn: ["ProjectedScene"])]));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var revision = service.RevisionDetail!.State.RevisionId;
        navigation.NavigateTo(BuilderRoute + $"?from={Uri.EscapeDataString(revision)}&section=constellations");
        var cut = PipelineBuilderTestSetup.RenderBuilder(context, service);
        Assert.IsNotNull(cut.Find(".canvas-node.selected[data-node-id='scene-layer']"));
        Assert.IsNotNull(cut.Find(".builder-inspector a[href='/operations/pipeline/scene-settings']"));
        Assert.IsNotNull(cut.Find(".builder-inspector #constellations[open]"));
        await cut.Find("#scene-depth-preset").ChangeAsync(new() { Value = "Deep" }).ConfigureAwait(false);
        StringAssert.Contains(cut.Find("#scene-depth-readout").TextContent, "5000 results", StringComparison.Ordinal);
        await cut.Find("#scene-constellation-preset").ChangeAsync(new() { Value = "None" }).ConfigureAwait(false);
        await cut.Find(".builder-inspector form").SubmitAsync(new()).ConfigureAwait(false);
        Assert.IsNotNull(cut.Find("#scene-restart-required"));
        var request = (CameraAgentSettingsUpdateRequest)save.Invocations.Single().Arguments[0]!;
        Assert.IsTrue(string.Equals(before.Version, request.ExpectedVersion, StringComparison.Ordinal));
        Assert.AreEqual(5_000, request.Values![CameraAgentSettingsCatalogue.ProjectedResultsKey].GetInt32());
        Assert.AreEqual(0, request.Values[CameraAgentSettingsCatalogue.ConstellationIdsKey].GetArrayLength());
        Assert.IsEmpty(service.Created);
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
