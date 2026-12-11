using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Claims;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Settings;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Hosting")]
public sealed class AutomationProductSettingsTests
{
    private const string Video = CameraAgentSettingsCatalogue.TimeLapsesGroup;
    private const string Stills = CameraAgentSettingsCatalogue.NightlyProductsGroup;
    private const string Meteor = CameraAgentSettingsCatalogue.TransientDetectionGroup;
    private const string Node = "NightlyPreview";
    private const string Variant = "nightly-preview";
    private const string Source = CameraAgentSettingsCatalogue.StillSourceKey;
    private static readonly string[] StillProducts = ["Keogram", "Star trail", "Daily Summary"];
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestMethod]
    [DataRow(FrameArtifactRole.Calibrated)]
    [DataRow(FrameArtifactRole.Combined)]
    public async Task NightlyProductSourceCatalogueRequiresAnEnabledUpstreamProducer(FrameArtifactRole upstreamRole)
    {
        var graph = new ActiveGraph { UpstreamRole = upstreamRole };
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var catalogue = graph.Catalogue!;
        Assert.IsEmpty((await catalogue.ReadAsync(Token).ConfigureAwait(false)).Sources);

        graph.UpstreamEnabled = true;
        var source = Assert.ContainsSingle((await catalogue.ReadAsync(Token).ConfigureAwait(false)).Sources);
        Assert.AreEqual(Node, source.NodeId);
    }

    [TestMethod]
    public async Task NightlyProductSourceCatalogueProjectsModifiedDraftAndRejectsInvalidGraph()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(moduleType: "test").ConfigureAwait(false);
        var configuration = new CameraAgentConfigurationAccessor();
        configuration.SetConfiguration(host.CameraConfiguration);
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSiloTestInfrastructure(host.Configuration)
            .BuildServiceProvider();
        var catalogue = new NightlyProductSourceCatalogue(new Mock<IProcessingGraphOperations>(MockBehavior.Strict).Object,
            configuration, services.GetRequiredService<ICaptureProcessingPipelineFactory>());

        var storage = new CaptureProcessingStepConfig("Storage", DependsOn: [Node]);
        var original = Preview(Variant, 2.2);
        var modified = Preview("edited-nightly-preview", 1.8);
        var originalSources = await catalogue.ReadDraftSourcesAsync(new([original, storage]), Token).ConfigureAwait(false);
        var draftSources = await catalogue.ReadDraftSourcesAsync(new([modified, storage]), Token).ConfigureAwait(false);
        Assert.IsNotNull(originalSources);
        Assert.IsNotNull(draftSources);
        var source = Assert.ContainsSingle(draftSources);
        Assert.AreEqual(Node, source.NodeId);
        Assert.AreEqual("edited-nightly-preview", source.OutputVariant);
        Assert.AreNotEqual(Assert.ContainsSingle(originalSources).RecipeIdentitySha256, source.RecipeIdentitySha256);
        Assert.AreEqual(RigProjectionContextFactory.CreateProfileHashSha256(host.CameraConfiguration.Rig), source.RigProfileSha256);
        Assert.AreEqual(string.Empty, source.GraphRevisionId);

        var invalid = modified with { DependsOn = ["missing-producer"] };
        Assert.IsNull(await catalogue.ReadDraftSourcesAsync(new([invalid, storage]), Token).ConfigureAwait(false));

        static CaptureProcessingStepConfig Preview(string variant, double gamma) => new("Preview", Node,
            Options: JsonSerializer.SerializeToElement(new
            {
                recipeVersion = "fixed-native-gamma-v1",
                outputVariant = variant,
                fixedTransfer = new { blackLevel = 64, whiteLevel = 4095, gamma }
            }),
            DependsOn: ["$raw"], Publication: new(CaptureProcessingPersistenceMode.DurableLocal));
    }

    [TestMethod]
    public async Task CameraAgentSettingsServiceRefusesAWriteWhenTheCommandLineOverridesTheGeneratedRigPin()
    {
        const string rigPin = "CameraAgent:TimeLapses:RigProfileSha256";
        const string enable = "timeLapses.enabled";
        var overrideSha = new string('A', 64);
        using var host = await CameraAgentSettingsHarness.CreateAsync(
            configureOverrides: configuration => configuration.AddCommandLine([$"--{rigPin}={overrideSha}"])).ConfigureAwait(false);
        var current = await host.GroupAsync(Video).ConfigureAwait(false);
        Assert.IsTrue(current.Settings.Single(setting => setting.Key == enable).CanWrite);
        var request = new CameraAgentSettingsUpdateRequest(current.Version,
            new Dictionary<string, JsonElement> { [enable] = JsonSerializer.SerializeToElement("true") });

        var preview = await host.Service.PreviewAutomationSettingsAsync(Video, request, Token).ConfigureAwait(false);
        var result = await host.Service.WriteAsync(Video, request, "owner", null, Token).ConfigureAwait(false);

        Assert.IsNotNull(preview);
        Assert.IsNotNull(preview.Problem);
        Assert.Contains($"{rigPin} is read-only. The command line", preview.Problem, StringComparison.Ordinal);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.ReadOnly, result.Outcome);
        Assert.AreEqual(preview.Problem, result.Message);
        Assert.AreEqual(overrideSha, host.Configuration[rigPin]);
        Assert.IsEmpty(host.ReadSettingsFile());
    }

    [TestMethod]
    public async Task EditingKeogramSettingsPreservesStillSourcePinsSuppliedByTheCommandLine()
    {
        const string section = CameraAgentSettingsCatalogue.NightlySection;
        const string columnSeconds = "nightlyProducts.keogramColumnSeconds";
        const string alternateNode = "different-preview";
        var graph = new ActiveGraph { AlternateNodeId = alternateNode };
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var source = (await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false)).Sources.Single(choice => choice.NodeId == Node);
        host.Configuration.AddCommandLine([
            $"--{section}:Enabled=true",
            $"--{section}:SourceNodeId={source.NodeId}",
            $"--{section}:SourceRecipeIdentitySha256={source.RecipeIdentitySha256}",
            $"--{section}:RigProfileSha256={source.RigProfileSha256}"
        ]);

        var current = await host.GroupAsync(Stills).ConfigureAwait(false);
        var request = new CameraAgentSettingsUpdateRequest(current.Version,
            new Dictionary<string, JsonElement> { [columnSeconds] = JsonSerializer.SerializeToElement(120) });
        var preview = await host.Service.PreviewAutomationSettingsAsync(Stills, request, Token).ConfigureAwait(false);
        var result = await host.Service.WriteAsync(Stills, request, "owner", null, Token).ConfigureAwait(false);

        Assert.IsNotNull(preview);
        Assert.IsNull(preview.Problem, preview.Problem);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, result.Outcome, result.Message);
        var saved = host.ReadSettingsFile();
        var stills = JsonNode.Parse(saved)!["CameraAgent"]!["NightlyProducts"]!.AsObject();
        Assert.HasCount(3, stills);
        Assert.AreEqual(120, stills["KeogramColumnSeconds"]!.GetValue<int>());
        Assert.AreEqual(source.OutputVariant, stills["SourceOutputVariant"]!.GetValue<string>());
        Assert.AreEqual(source.GraphRevisionId, stills["SourceGraphRevisionId"]!.GetValue<string>());

        var rebind = await host.WriteAsync(Stills, result.Group!.Version,
            new Dictionary<string, object?> { [Source] = alternateNode }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.ReadOnly, rebind.Outcome, rebind.Message);
        Assert.Contains("The command line", rebind.Problems![Source], StringComparison.Ordinal);
        Assert.AreEqual(saved, host.ReadSettingsFile());
    }

    [TestMethod]
    public async Task FreshVideoAndStillSettingsStageValidatedPinsWithoutChangingEffectivePresets()
    {
        var graph = new ActiveGraph();
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var video = await host.GroupAsync(Video).ConfigureAwait(false);
        var videoSaved = await host.WriteAsync(Video, video.Version,
            new Dictionary<string, object?> { ["timeLapses.enabled"] = "true" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, videoSaved.Outcome, videoSaved.Message);
        Assert.AreEqual("false", videoSaved.Group!.Settings[0].Value!.Value.GetString());
        Assert.AreEqual("true", videoSaved.Group.Settings[0].PendingValue!.Value.GetString());
        Assert.HasCount(64, host.Configuration["CameraAgent:TimeLapses:RigProfileSha256"]!);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Conflict,
            (await host.WriteAsync(Video, video.Version, new Dictionary<string, object?> { ["timeLapses.maximumDimension"] = 640 })
                .ConfigureAwait(false)).Outcome);

        var stills = await host.GroupAsync(Stills).ConfigureAwait(false);
        var invalid = await host.WriteAsync(Stills, stills.Version,
            new Dictionary<string, object?> { ["nightlyProducts.enabled"] = "true" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, invalid.Outcome);
        var missing = await host.WriteAsync(Stills, stills.Version,
            new Dictionary<string, object?> { [Source] = "missing", ["nightlyProducts.enabled"] = "true" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, missing.Outcome);

        var saved = await host.WriteAsync(Stills, stills.Version,
            new Dictionary<string, object?> { [Source] = Node, ["nightlyProducts.enabled"] = "true" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);
        var configured = host.Configuration.GetSection(CameraAgentSettingsCatalogue.NightlySection).Get<NightlyProductOptions>()!;
        var choice = (await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false)).Sources.Single();
        Assert.AreEqual(choice.RecipeIdentitySha256, configured.SourceRecipeIdentitySha256);
        Assert.AreEqual(choice.RigProfileSha256, configured.RigProfileSha256);
        Assert.AreEqual(Variant, configured.SourceOutputVariant);
        Assert.AreEqual("graph-1", configured.SourceGraphRevisionId);
        Assert.AreEqual(Node, saved.Group!.Settings.Single(field => field.Key == Source).PendingValue!.Value.GetString());
    }

    [TestMethod]
    public async Task ChangedGraphWithSameNodeIdConflictsAndRequiresAnExplicitSourcePinReview()
    {
        var graph = new ActiveGraph();
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var original = await host.GroupAsync(Stills).ConfigureAwait(false);
        var bind = new Dictionary<string, object?> { [Source] = Node, ["nightlyProducts.enabled"] = "true" };
        var saved = await host.WriteAsync(Stills, original.Version, bind).ConfigureAwait(false);
        var originalPin = host.Configuration["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"];
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);

        graph.RevisionId = "graph-2";
        graph.Gamma = 1.5;
        var conflicted = await host.WriteAsync(Stills, saved.Group!.Version, bind).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Conflict, conflicted.Outcome);
        var current = await host.GroupAsync(Stills).ConfigureAwait(false);
        var implicitBinding = await host.WriteAsync(Stills, current.Version,
            new Dictionary<string, object?> { ["nightlyProducts.renditionJpegQuality"] = 80 }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, implicitBinding.Outcome);
        Assert.AreEqual(originalPin, host.Configuration["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"]);
        var explicitBinding = await host.WriteAsync(Stills, current.Version, bind).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, explicitBinding.Outcome, explicitBinding.Message);
        Assert.AreNotEqual(originalPin, host.Configuration["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"]);
    }

    [TestMethod]
    public async Task RebindingRunningStillSourceToNewGraphRevisionRequiresRestart()
    {
        const string section = CameraAgentSettingsCatalogue.NightlySection;
        var graph = new ActiveGraph();
        using var baseline = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var source = Assert.ContainsSingle((await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false)).Sources);
        using var host = await CameraAgentSettingsHarness.CreateAsync(
            sourceCatalogue: graph.Create,
            runningStills: new NightlyProductOptions
            {
                Enabled = true,
                SourceNodeId = Node,
                SourceRecipeIdentitySha256 = source.RecipeIdentitySha256,
                SourceOutputVariant = source.OutputVariant,
                RigProfileSha256 = source.RigProfileSha256,
                SourceGraphRevisionId = source.GraphRevisionId
            },
            beforeSettingsFile: configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [section + ":Enabled"] = "true",
                [section + ":SourceNodeId"] = Node,
                [section + ":SourceRecipeIdentitySha256"] = source.RecipeIdentitySha256,
                [section + ":SourceOutputVariant"] = source.OutputVariant,
                [section + ":RigProfileSha256"] = source.RigProfileSha256,
                [section + ":SourceGraphRevisionId"] = source.GraphRevisionId
            })).ConfigureAwait(false);

        graph.RevisionId = "graph-2";
        var current = await host.GroupAsync(Stills).ConfigureAwait(false);
        var result = await host.WriteAsync(Stills, current.Version, new Dictionary<string, object?> { [Source] = Node })
            .ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, result.Outcome, result.Message);
        Assert.IsTrue(result.Group!.Settings.All(static field => field.PendingValue is null));
        Assert.AreEqual("graph-2", host.Configuration[section + ":SourceGraphRevisionId"]);
        Assert.AreEqual(source.RecipeIdentitySha256, host.Configuration[section + ":SourceRecipeIdentitySha256"]);
    }

    [TestMethod]
    public async Task RebindingRunningTimeLapseToNewRigRequiresRestart()
    {
        const string section = CameraAgentSettingsCatalogue.VideoSection;
        using var baseline = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var rig = baseline.CameraConfiguration.Rig;
        var previousPin = RigProjectionContextFactory.CreateProfileHashSha256(
            rig with { Orientation = rig.Orientation with { RollAdjustmentDegrees = 10 } });
        using var host = await CameraAgentSettingsHarness.CreateAsync(
            runningVideo: new TimeLapseOptions { Enabled = true, RigProfileSha256 = previousPin },
            beforeSettingsFile: configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [section + ":Enabled"] = "true",
                [section + ":RigProfileSha256"] = previousPin
            })).ConfigureAwait(false);
        var activePin = RigProjectionContextFactory.CreateProfileHashSha256(host.CameraConfiguration.Rig);
        Assert.AreNotEqual(previousPin, activePin);
        var current = await host.GroupAsync(Video).ConfigureAwait(false);
        var result = await host.WriteAsync(Video, current.Version, new Dictionary<string, object?> { ["timeLapses.enabled"] = "true" })
            .ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, result.Outcome, result.Message);
        Assert.IsTrue(result.Group!.Settings.All(static field => field.PendingValue is null));
        Assert.AreEqual(activePin, host.Configuration[section + ":RigProfileSha256"]);
    }

    [TestMethod]
    public async Task RevertingNightlyProductsToDisabledDefaultsAppliesAndClearsStagedPins()
    {
        const string enabled = "nightlyProducts.enabled";
        const string section = CameraAgentSettingsCatalogue.NightlySection;
        var graph = new ActiveGraph();
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var source = Assert.ContainsSingle((await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false)).Sources);
        var current = await host.GroupAsync(Stills).ConfigureAwait(false);
        var staged = await host.WriteAsync(Stills, current.Version, new Dictionary<string, object?>
        {
            [enabled] = "true",
            [Source] = Node
        }).ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, staged.Outcome, staged.Message);
        Assert.AreEqual(source.RecipeIdentitySha256, host.Configuration[section + ":SourceRecipeIdentitySha256"]);
        Assert.AreEqual(source.RigProfileSha256, host.Configuration[section + ":RigProfileSha256"]);
        Assert.AreEqual(source.OutputVariant, host.Configuration[section + ":SourceOutputVariant"]);
        Assert.AreEqual(source.GraphRevisionId, host.Configuration[section + ":SourceGraphRevisionId"]);

        var reverted = await host.WriteAsync(Stills, staged.Group!.Version, new Dictionary<string, object?>
        {
            [enabled] = "false",
            [Source] = null
        }).ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Applied, reverted.Outcome, reverted.Message);
        Assert.IsTrue(reverted.Group!.Settings.All(static field => field.PendingValue is null));
        var configured = host.Configuration.GetSection(section).Get<NightlyProductOptions>()!;
        Assert.IsFalse(configured.Enabled);
        Assert.IsNull(configured.SourceNodeId);
        Assert.IsNull(configured.SourceRecipeIdentitySha256);
        Assert.IsNull(configured.RigProfileSha256);
        Assert.IsNull(configured.SourceOutputVariant);
        Assert.IsNull(configured.SourceGraphRevisionId);
    }

    [TestMethod]
    public async Task RevertingTimeLapseDimensionToRunningValueAppliesAndRetainsRigPin()
    {
        const string dimension = "timeLapses.maximumDimension";
        const string section = CameraAgentSettingsCatalogue.VideoSection;
        using var baseline = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var pin = RigProjectionContextFactory.CreateProfileHashSha256(baseline.CameraConfiguration.Rig);
        var running = new TimeLapseOptions { Enabled = true, RigProfileSha256 = pin };
        using var host = await CameraAgentSettingsHarness.CreateAsync(
            runningVideo: running,
            beforeSettingsFile: configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [section + ":Enabled"] = "true",
                [section + ":RigProfileSha256"] = pin
            })).ConfigureAwait(false);
        var current = await host.GroupAsync(Video).ConfigureAwait(false);
        var staged = await host.WriteAsync(Video, current.Version, new Dictionary<string, object?> { [dimension] = 640 })
            .ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, staged.Outcome, staged.Message);
        Assert.AreEqual(640, staged.Group!.Settings.Single(field => field.Key == dimension).PendingValue!.Value.GetInt32());
        Assert.AreEqual(pin, host.Configuration[section + ":RigProfileSha256"]);

        var reverted = await host.WriteAsync(Video, staged.Group.Version,
            new Dictionary<string, object?> { [dimension] = running.MaximumDimension }).ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Applied, reverted.Outcome, reverted.Message);
        Assert.IsTrue(reverted.Group!.Settings.All(static field => field.PendingValue is null));
        var configured = host.Configuration.GetSection(section).Get<TimeLapseOptions>()!;
        Assert.IsTrue(configured.Enabled);
        Assert.AreEqual(running.MaximumDimension, configured.MaximumDimension);
        Assert.AreEqual(pin, configured.RigProfileSha256);
    }

    [TestMethod]
    public async Task SharedStillPreviewNamesKeogramStarTrailAndDailySummaryAndUsageUsesOnlyActiveSources()
    {
        var graph = new ActiveGraph();
        using var baseline = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create).ConfigureAwait(false);
        var sources = await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false);
        var source = sources.Sources.Single();
        var stills = new NightlyProductOptions
        {
            Enabled = true,
            SourceNodeId = Node,
            SourceRecipeIdentitySha256 = source.RecipeIdentitySha256,
            SourceGraphRevisionId = source.GraphRevisionId,
            SourceOutputVariant = Variant,
            RigProfileSha256 = source.RigProfileSha256
        };
        var video = new TimeLapseOptions { Enabled = true, RigProfileSha256 = source.RigProfileSha256 };
        var state = LocalAutomationOperatorState.Empty with
        {
            Definitions =
            [
                Definition("hourly", LocalAutomationTaskKind.TimeLapseGeneration, video.Target),
                Definition("keogram", LocalAutomationTaskKind.StillImageGeneration, NightlyProductPreset.Target(NightlyProductKind.Keogram, stills)),
                Definition("trail", LocalAutomationTaskKind.StillImageGeneration, NightlyProductPreset.Target(NightlyProductKind.StarTrail, stills)),
                Definition("summary", LocalAutomationTaskKind.StillImageGeneration, NightlyProductPreset.Target(NightlyProductKind.DailySummary, stills))
            ]
        };
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        store.Setup(value => value.GetStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(state);
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create, runningStills: stills,
            automations: store.Object).ConfigureAwait(false);
        var current = await host.GroupAsync(Stills).ConfigureAwait(false);
        var request = new CameraAgentSettingsUpdateRequest(current.Version,
            new Dictionary<string, JsonElement>
            {
                [Source] = JsonSerializer.SerializeToElement(Node),
                ["nightlyProducts.enabled"] = JsonSerializer.SerializeToElement("true"),
                ["nightlyProducts.renditionJpegQuality"] = JsonSerializer.SerializeToElement(80)
            });
        var preview = await host.Service.PreviewAutomationSettingsAsync(Stills, request, Token).ConfigureAwait(false);
        Assert.IsNotNull(preview);
        Assert.IsNull(preview.Problem);
        CollectionAssert.AreEquivalent(StillProducts,
            preview.AffectedDefinitions.Select(item => item.Product).ToArray());
        Assert.AreEqual(string.Empty, host.ReadSettingsFile());

        var options = new CameraAgentHostOptions { NightlyProducts = stills, TimeLapses = video };
        var usage = CameraAgentAutomationProducts.ProjectUsage(sources, state, options);
        Assert.HasCount(3, usage.Usages);
        Assert.AreEqual(sources.GraphRevisionId, usage.GraphRevisionId);
        Assert.AreEqual("$raw", usage.Usages.Single(item => item.DefinitionId == "hourly").NodeId);
        Assert.AreEqual("/operations/automations?definition=trail", usage.Usages.Single(item => item.DefinitionId == "trail").Href);
        Assert.IsTrue(usage.Usages.Where(item => item.DefinitionId != "hourly").All(item => item.NodeId == Node));
        Assert.HasCount(2, usage.StillSources);
        Assert.IsTrue(usage.StillSources.All(item => !item.PendingRestart));
        graph.RevisionId = "graph-2";
        graph.Gamma = 1.8;
        var newSources = await graph.Catalogue!.ReadAsync(Token).ConfigureAwait(false);
        var changed = CameraAgentAutomationProducts.ProjectUsage(newSources, state, options);
        Assert.AreEqual("$raw", changed.Usages.Single().NodeId);
        Assert.IsTrue(changed.StillSources.All(binding => newSources.Sources.All(choice => !ScheduledStillSource.Matches(binding.Preset, choice))));

        var pending = new NightlyProductOptions
        {
            Enabled = true,
            SourceNodeId = Node,
            SourceOutputVariant = Variant,
            RigProfileSha256 = source.RigProfileSha256,
            SourceRecipeIdentitySha256 = newSources.Sources.Single().RecipeIdentitySha256
        };
        var pendingUsage = CameraAgentAutomationProducts.ProjectUsage(newSources, state with
        {
            Definitions = [Definition("pending", LocalAutomationTaskKind.StillImageGeneration, NightlyProductPreset.Target(NightlyProductKind.Keogram, pending))]
        }, options, pending);
        Assert.IsEmpty(pendingUsage.Usages);
        var pendingBinding = Assert.ContainsSingle(pendingUsage.StillSources);
        Assert.IsTrue(pendingBinding.PendingRestart);
        Assert.AreEqual("/operations/automations?definition=pending", pendingBinding.Usage.Href);
    }

    [TestMethod]
    public async Task ProductEditorShowsPublishedSourceProvenanceAndStagesOnlyAfterReview()
    {
        var graph = new ActiveGraph();
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        store.Setup(value => value.GetStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocalAutomationOperatorState.Empty);
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create, automations: store.Object)
            .ConfigureAwait(false);
        using var context = CreateEditorContext(host);
        var cut = context.Render<AutomationProductSettings>();
        cut.WaitForElement("#nightlyProducts");
        var source = cut.Find("#automation-preset-nightlyProducts\\.sourceNodeId");
        await source.ChangeAsync(new ChangeEventArgs { Value = Node }).ConfigureAwait(false);
        await cut.Find("#automation-preset-nightlyProducts\\.enabled").ChangeAsync(new ChangeEventArgs { Value = "true" }).ConfigureAwait(false);
        var review = cut.FindAll("#nightlyProducts button").Single(button => button.TextContent == "Review preset change");
        await review.ClickAsync(new()).ConfigureAwait(false);
        cut.WaitForElement(".preset-review");
        Assert.Contains("graph-1", cut.Find(".preset-review").TextContent, StringComparison.Ordinal);
        Assert.Contains("Source recipe SHA-256", cut.Find(".preset-review").TextContent, StringComparison.Ordinal);
        Assert.AreEqual(string.Empty, host.ReadSettingsFile());
        var save = cut.Find(".preset-review button.primary");
        await save.ClickAsync(new()).ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.Contains("Pending restart", cut.Find("#nightlyProducts summary").TextContent, StringComparison.Ordinal));
        Assert.IsTrue(host.Configuration.GetValue<bool>("CameraAgent:NightlyProducts:Enabled"));
    }

    [TestMethod]
    public async Task RevertingStagedMeteorModeShowsSuccessWithoutPendingRestart()
    {
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        using var host = await CameraAgentSettingsHarness.CreateAsync(
            runningMeteor: new TransientDetectionOptions { Mode = TransientOperatingMode.Edge },
            sourceCatalogue: new ActiveGraph().Create, automations: store.Object).ConfigureAwait(false);
        var staged = await host.SettingsFile.WriteAsync((await host.SettingsFile.ReadAsync(Token).ConfigureAwait(false)).Version,
            new Dictionary<string, JsonNode?>
            {
                [CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Off"
            }, "owner", Token).ConfigureAwait(false);
        Assert.AreEqual(OperatorSettingsWriteStatus.Applied, staged.Status);
        using var context = CreateEditorContext(host);
        var cut = context.Render<AutomationProductSettings>();
        cut.WaitForAssertion(() =>
            Assert.Contains("Pending restart", cut.Find("#transientDetection summary").TextContent, StringComparison.Ordinal));

        await cut.Find("#automation-preset-transientDetection\\.mode")
            .ChangeAsync(new ChangeEventArgs { Value = "Edge" }).ConfigureAwait(false);
        await cut.Find("#transientDetection button").ClickAsync(new()).ConfigureAwait(false);
        await cut.Find(".preset-review button.primary").ClickAsync(new()).ConfigureAwait(false);

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Preset matches the running settings. No restart is required.",
                cut.Find(".automation-product-settings > [role=status]").TextContent);
            Assert.IsEmpty(cut.FindAll("[role=alert]"));
            Assert.DoesNotContain("Pending restart", cut.Find("#transientDetection").TextContent, StringComparison.Ordinal);
        });
    }

    [TestMethod]
    [DataRow("load", "The active product source or meteor drain status could not be read.")]
    [DataRow("review", "The preset change could not be reviewed.")]
    [DataRow("save", "The preset change could not be saved.")]
    public async Task ProductEditorSurfacesSanitizedFailuresAndRemainsUsable(string operation, string message)
    {
        const string privatePath = "/secret/automation/state.db";
        var fail = operation == "load";
        var graph = new ActiveGraph();
        if (fail)
            graph.ReadFailure = new IOException(privatePath);
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        store.Setup(value => value.GetStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => fail && operation == "review"
                ? throw new Microsoft.Data.Sqlite.SqliteException(privatePath, 10) : LocalAutomationOperatorState.Empty);
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: graph.Create, automations: store.Object)
            .ConfigureAwait(false);
        using var context = CreateEditorContext(host, () => fail && operation == "save"
            ? throw new IOException(privatePath) : AuthorizationResult.Success());
        var cut = context.Render<AutomationProductSettings>();
        if (operation != "load")
        {
            cut.WaitForElement("#timeLapses");
            await cut.Find("#automation-preset-timeLapses\\.enabled")
                .ChangeAsync(new ChangeEventArgs { Value = "true" }).ConfigureAwait(false);
            fail = operation == "review";
            await cut.Find("#timeLapses button").ClickAsync(new()).ConfigureAwait(false);
            if (operation == "save")
            {
                fail = true;
                await cut.Find(".preset-review button.primary").ClickAsync(new()).ConfigureAwait(false);
            }
        }
        Assert.AreEqual(message, cut.WaitForElement("[role=alert]").TextContent);
        Assert.DoesNotContain(privatePath, cut.Markup, StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".preset-review"));
        Assert.AreEqual(string.Empty, host.ReadSettingsFile());

        fail = false;
        graph.ReadFailure = null;
        cut.Render(parameters => parameters.Add(editor => editor.RefreshVersion, 1));
        await cut.Find("#automation-preset-timeLapses\\.enabled")
            .ChangeAsync(new ChangeEventArgs { Value = "true" }).ConfigureAwait(false);
        await cut.Find("#timeLapses button").ClickAsync(new()).ConfigureAwait(false);
        cut.WaitForElement(".preset-review");
    }

    [TestMethod]
    public async Task DisposingProductEditorCancelsInFlightReview()
    {
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Setup(value => value.GetStateAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return LocalAutomationOperatorState.Empty;
            });
        using var host = await CameraAgentSettingsHarness.CreateAsync(sourceCatalogue: new ActiveGraph().Create,
            automations: store.Object).ConfigureAwait(false);
        using var context = CreateEditorContext(host);
        var cut = context.Render<AutomationProductSettings>();
        cut.WaitForElement("#timeLapses");
        await cut.Find("#automation-preset-timeLapses\\.enabled")
            .ChangeAsync(new ChangeEventArgs { Value = "true" }).ConfigureAwait(false);
        var review = cut.Find("#timeLapses button").ClickAsync(new());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await context.DisposeComponentsAsync().ConfigureAwait(false);
        await review.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Assert.AreEqual(string.Empty, host.ReadSettingsFile());
    }

    private static BunitContext CreateEditorContext(CameraAgentSettingsHarness host, Func<AuthorizationResult>? authorize = null)
    {
        var context = new BunitContext();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, "owner"), new(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)],
            IdentityConstants.ApplicationScheme));
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(service => service.AuthorizeAsync(principal, null, It.IsAny<string>()))
            .ReturnsAsync(() => authorize?.Invoke() ?? AuthorizationResult.Success());
        context.Services.AddSingleton<AuthenticationStateProvider>(new OwnerAuthentication(principal));
        context.Services.AddSingleton(authorization.Object);
        context.Services.AddSingleton(host.Service);
        context.Services.AddSingleton(host.Products!);
        return context;
    }

    private sealed class OwnerAuthentication(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    [TestMethod]
    public async Task MeteorEnableUpdatesOnlyThePendingModeAndRequiredPolicyRefusesOff()
    {
        using var fresh = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var state = await fresh.GroupAsync(Meteor).ConfigureAwait(false);
        var mode = CameraAgentSettingsCatalogue.MeteorModeKey;
        var saved = await fresh.WriteAsync(Meteor, state.Version, new Dictionary<string, object?> { [mode] = "Edge" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);
        var field = saved.Group!.Settings.Single(setting => setting.Key == mode);
        Assert.AreEqual("Off", field.Value!.Value.GetString());
        Assert.AreEqual("Edge", field.PendingValue!.Value.GetString());
        Assert.IsTrue(saved.Group.Settings.Where(setting => setting.Key != mode).All(setting => setting.PendingValue is null));

        using var required = await CameraAgentSettingsHarness.CreateAsync(
            runningMeteor: new TransientDetectionOptions { Mode = TransientOperatingMode.Edge, Required = true },
            configureOverrides: configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["CameraAgent:TransientDetection:Required"] = "true" })).ConfigureAwait(false);
        var requiredState = await required.GroupAsync(Meteor).ConfigureAwait(false);
        var blocked = await required.WriteAsync(Meteor, requiredState.Version,
            new Dictionary<string, object?> { [mode] = "Off" }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, blocked.Outcome);
        StringAssert.Contains(blocked.Message, "required only in Edge mode", StringComparison.Ordinal);
        StringAssert.Contains(blocked.Message, "Pipeline Builder’s Meteor detection lane inspector", StringComparison.Ordinal);
        Assert.AreEqual(string.Empty, required.ReadSettingsFile());
    }

    private static LocalAutomationDefinitionState Definition(string id, LocalAutomationTaskKind kind, string target) =>
        new(new(id, id, true, kind, target, LocalAutomationTriggerKind.SourceWindowClosed, 1, DateTimeOffset.UnixEpoch),
            1, new string('A', 64), DateTimeOffset.UnixEpoch, "owner", null, null, null, null, []);

    private sealed class ActiveGraph
    {
        public string RevisionId { get; set; } = "graph-1";
        public double Gamma { get; set; } = 2.2;
        public string? AlternateNodeId { get; init; }
        public FrameArtifactRole? UpstreamRole { get; init; }
        public bool UpstreamEnabled { get; set; }
        public Exception? ReadFailure { get; set; }
        public NightlyProductSourceCatalogue? Catalogue { get; private set; }

        public NightlyProductSourceCatalogue Create(ICameraAgentConfigurationAccessor configurationAccessor)
        {
            var graphs = new Mock<IProcessingGraphOperations>(MockBehavior.Strict);
            graphs.Setup(value => value.GetRegistryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                ReadFailure is { } failure ? throw failure
                    : new ProcessingGraphRegistryState(ProcessingGraphRegistryMode.Named, RevisionId, "basic", 1, []));
            graphs.Setup(value => value.ReadRevisionDefinitionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ProcessingGraphRevisionDefinition(
                    new(RevisionId, "Test", "1", ProcessingGraphRevisionLifecycle.Active, "", "", "",
                        DateTimeOffset.UnixEpoch, null, null, null), CapturePipelineConfig.Empty, default));
            var factory = new Mock<ICaptureProcessingPipelineFactory>(MockBehavior.Strict);
            factory.Setup(value => value.PreviewRetainedPlan(It.IsAny<CameraModuleConfig>())).Returns(() =>
            {
                var options = JsonSerializer.SerializeToElement(new { fixedTransfer = new { blackLevel = 64, whiteLevel = 4095, gamma = Gamma } });
                var node = new CaptureProcessingPlanNode(Node, "Preview", true, true, 1,
                    options, ["$raw"], BuiltInProcessingRecipes.FixedPreview, FrameArtifactRole.Preview, Variant,
                    new(CaptureProcessingPersistenceMode.DurableLocal));
                if (UpstreamRole is { } role)
                {
                    var producer = new CaptureProcessingPlanNode("upstream", "Upstream", UpstreamEnabled, false, 0,
                        null, ["$raw"], null, role, "linear");
                    return new CaptureProcessingPlanPreview("v2", CapturePipelineDependencyPolicy.RejectEnabledHardDependent,
                        "", "", [], [producer, node with { Dependencies = [producer.Id] }]);
                }
                CaptureProcessingPlanNode[] nodes = [node, node with { Id = "memory-only", Publication = null },
                    node with { Id = "stretched", RecipeName = BuiltInProcessingRecipes.EncodedPreview }];
                if (AlternateNodeId is { } alternate)
                    nodes = [.. nodes, node with { Id = alternate, OutputVariant = "alternate-preview" }];
                return new CaptureProcessingPlanPreview("v2", CapturePipelineDependencyPolicy.RejectEnabledHardDependent,
                    "", "", [], nodes);
            });
            return Catalogue = new(graphs.Object, configurationAccessor, factory.Object);
        }
    }
}
