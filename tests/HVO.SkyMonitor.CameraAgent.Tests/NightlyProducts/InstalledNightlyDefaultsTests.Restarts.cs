using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.Common.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;

public sealed partial class InstalledNightlyDefaultsTests
{
    private const string StillSection = CameraAgentSettingsCatalogue.NightlySection;
    private const string VideoSection = CameraAgentSettingsCatalogue.VideoSection;

    [TestMethod]
    [TestCategory("Unit")]
    public async Task DisablingAndReenablingStillProductsPersistsValidatedPinsAcrossStarts()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-toggle");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            var settings = new Dictionary<string, string?> { [FreshSetting] = "true" };
            using (var first = CreateProvider(root, settings, withSettingsFile: true))
            {
                await StartAsync(first, profile);
                await WriteSettingAsync(first, CameraAgentSettingsCatalogue.NightlyProductsGroup, "nightlyProducts.enabled", "false");
            }
            using (var disabled = CreateProvider(root, settings, withSettingsFile: true))
            {
                await StartAsync(disabled, profile);
                Assert.IsFalse(disabled.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.NightlyProducts.Enabled);
                var config = disabled.GetRequiredService<IConfiguration>();
                Assert.IsNull(config[StillSection + ":SourceNodeId"]);
                Assert.IsNull(config[StillSection + ":SourceRecipeIdentitySha256"]);
                Assert.IsNull(config[StillSection + ":RigProfileSha256"]);
                Assert.IsNull(config[StillSection + ":SourceOutputVariant"]);
                Assert.IsNull(config[StillSection + ":SourceGraphRevisionId"]);
                await WriteSettingAsync(disabled, CameraAgentSettingsCatalogue.NightlyProductsGroup, "nightlyProducts.enabled", "true");
            }
            using var restarted = CreateProvider(root, settings, withSettingsFile: true);
            var explicitStills = restarted.GetRequiredService<IConfiguration>().GetSection(StillSection).Get<NightlyProductOptions>()!;
            Assert.IsTrue(explicitStills.Enabled);
            Assert.AreEqual("NightlyPreview", explicitStills.SourceNodeId);
            Assert.IsNotNull(explicitStills.SourceGraphRevisionId);
            Assert.IsNotNull(explicitStills.SourceOutputVariant);
            Assert.HasCount(64, explicitStills.SourceRecipeIdentitySha256!);
            Assert.HasCount(64, explicitStills.RigProfileSha256!);
            await StartAsync(restarted, profile);
            Assert.IsTrue(restarted.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.NightlyProducts.Enabled);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task EditingVideoAndBindingStillSourceMaterializesEachImplicitEnabledFlag()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-edit");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            var settings = new Dictionary<string, string?> { [FreshSetting] = "true" };
            using (var first = CreateProvider(root, settings, withSettingsFile: true))
            {
                await StartAsync(first, profile);
                Assert.IsFalse(File.Exists(Path.Combine(root, DeploymentLocalSettings.FileName)));
                await WriteSettingAsync(first, CameraAgentSettingsCatalogue.TimeLapsesGroup, "timeLapses.maximumDimension", 640);
                // This is also the setting written by hvo-sky automation bind-source.
                await WriteSettingAsync(first, CameraAgentSettingsCatalogue.NightlyProductsGroup, "nightlyProducts.sourceNodeId", "NightlyPreview");
            }
            using var restarted = CreateProvider(root, settings, withSettingsFile: true);
            var config = restarted.GetRequiredService<IConfiguration>();
            Assert.IsTrue(config.GetValue<bool>(StillSection + ":Enabled"));
            Assert.IsTrue(config.GetValue<bool>(VideoSection + ":Enabled"));
            Assert.HasCount(64, config[VideoSection + ":RigProfileSha256"]!);
            await StartAsync(restarted, profile);
            var options = restarted.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
            Assert.IsTrue(options.NightlyProducts.Enabled);
            Assert.AreEqual("NightlyPreview", options.NightlyProducts.SourceNodeId);
            Assert.IsTrue(options.TimeLapses.Enabled);
            Assert.AreEqual(640, options.TimeLapses.MaximumDimension);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task StartupValidationDefersExplicitUnpinnedProducersUntilTheActiveRigAndGraphAreAvailable()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-unpinned");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            using var provider = CreateProvider(root, new Dictionary<string, string?>
            {
                [FreshSetting] = "true",
                [StillSection + ":Enabled"] = "true",
                [StillSection + ":SourceNodeId"] = "nightlypreview",
                [VideoSection + ":Enabled"] = "true"
            });
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
            Assert.IsFalse(options.NightlyProducts.Enabled);
            Assert.IsFalse(options.TimeLapses.Enabled);
            await StartAsync(provider, profile);
            Assert.IsTrue(options.NightlyProducts.Enabled);
            Assert.AreEqual("NightlyPreview", options.NightlyProducts.SourceNodeId);
            Assert.AreEqual("nightly-preview", options.NightlyProducts.SourceOutputVariant);
            Assert.HasCount(64, options.NightlyProducts.SourceRecipeIdentitySha256!);
            Assert.IsTrue(options.TimeLapses.Enabled);
            Assert.HasCount(64, options.TimeLapses.RigProfileSha256!);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Generation4ImageUpgradeSeedsOnlyVideoThenAdoptingGeneration6SeedsStills(bool removeVideo)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-legacy-graph");
        try
        {
            var identity = Guid.NewGuid();
            var legacy = await ReadInstallerProfileAsync(root, generation: 4, identity: identity);
            var current = await ReadInstallerProfileAsync(root, generation: 6, identity: identity);
            Assert.IsTrue(legacy.Pipeline.Steps.Any(step => step.Id == "CombinedPreview"));
            Assert.IsFalse(legacy.Pipeline.Steps.Any(step => step.Id == "NightlyPreview"));
            var settings = new Dictionary<string, string?> { [LegacySetting] = "installer" };
            LocalAutomationDefinitionState video;
            using (var upgraded = CreateProvider(root, settings))
            {
                await StartAsync(upgraded, legacy);
                var catalogue = upgraded.GetRequiredService<NightlyProductSourceCatalogue>();
                Assert.IsEmpty((await catalogue.ReadAsync(Token)).Sources);
                var options = upgraded.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
                Assert.IsFalse(options.NightlyProducts.Enabled);
                Assert.IsTrue(options.TimeLapses.Enabled);

                var store = upgraded.GetRequiredService<ILocalAutomationStore>();
                video = Assert.ContainsSingle((await store.GetStateAsync(Token)).Definitions);
                Assert.AreEqual("Time-lapse", video.Definition.Name);
                if (removeVideo)
                    Assert.AreEqual(LocalAutomationCommandStatus.Applied, (await store.RemoveAsync(new(
                        video.Definition.DefinitionId, video.Version, "remove-video", "owner", null), Token)).Status);

                var graphs = upgraded.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var registry = await graphs.GetRegistryAsync(Token);
                var draft = await graphs.CreateRevisionAsync("installer-defaults", "generation-6", current.Pipeline,
                    "create-generation-6", "owner", null, Token);
                await graphs.ValidateRevisionAsync(draft.RevisionId, "validate-generation-6", "owner", null, Token);
                await graphs.ActivateRevisionAsync(draft.RevisionId, registry.StateVersion, "activate-generation-6", "owner", null, Token);
            }

            using var adopted = CreateProvider(root, settings);
            // Silo still has the generation 4 module file. The active named graph supplies the generation 6 preview.
            await StartAsync(adopted, legacy);
            var stills = adopted.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.NightlyProducts;
            Assert.IsTrue(stills.Enabled);
            Assert.AreEqual("NightlyPreview", stills.SourceNodeId);
            var definitions = (await adopted.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions;
            CollectionAssert.AreEquivalent(removeVideo ? DefaultNames[..3] : DefaultNames,
                definitions.Select(row => row.Definition.Name).ToArray());
            if (!removeVideo)
                Assert.AreEqual(JsonSerializer.Serialize(video), JsonSerializer.Serialize(
                    definitions.Single(row => row.Definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(FreshSetting, false, false)]
    [DataRow(StillSection + ":Enabled", false, true)]
    [DataRow(VideoSection + ":Enabled", true, false)]
    public async Task ExplicitOptOutSuppressesTheCorrespondingPinsAndDefaults(string optOut, bool stills, bool video)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-opt-out");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            using var provider = CreateProvider(root, new Dictionary<string, string?>
            {
                [LegacySetting] = "installer",
                [optOut] = "false"
            });
            await StartAsync(provider, profile);
            var options = provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
            Assert.AreEqual(stills, options.NightlyProducts.Enabled);
            Assert.AreEqual(stills, options.NightlyProducts.SourceRecipeIdentitySha256 is not null);
            Assert.AreEqual(video, options.TimeLapses.Enabled);
            Assert.AreEqual(video, options.TimeLapses.RigProfileSha256 is not null);
            var definitions = (await provider.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions;
            Assert.HasCount(stills ? 3 : 0, definitions.Where(row => row.Definition.TaskKind == LocalAutomationTaskKind.StillImageGeneration));
            Assert.HasCount(video ? 1 : 0, definitions.Where(row => row.Definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CorruptAutomationStoreLeavesCaptureConfiguredAndAdmittingFrames()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-corrupt-store");
        try
        {
            var profile = SmallCaptureProfile(await ReadInstallerProfileAsync(root));
            var period = NightlyProductFixture.Calendar.Resolve(NightlyProductFixture.ObservingDate).SunrisePeriod!;
            var clock = new NightlyClock(period.StartUtc);
            var database = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".automation")).FullName, "local-automations.db");
            const string corrupt = "invalid sqlite contents";
            await File.WriteAllTextAsync(database, corrupt, Token);
            var settings = new Dictionary<string, string?> { [FreshSetting] = "true" };
            using (var provider = CreateProvider(root, settings, clock))
            {
                using var runner = ActivatorUtilities.CreateInstance<LocalAutomationRunnerService>(provider);
                await runner.StartAsync(Token);
                try
                {
                    await StartAsync(provider, profile);
                    var accessor = provider.GetRequiredService<ICameraAgentConfigurationAccessor>();
                    Assert.IsTrue(accessor.IsConfigured);
                    await CaptureNightFramesAsync(provider, await accessor.WaitForConfigurationAsync(Token), period, clock);
                    Assert.AreEqual(corrupt, await File.ReadAllTextAsync(database, Token));
                }
                finally { await runner.StopAsync(Token); }
            }

            File.Delete(database);
            using var restarted = CreateProvider(root, settings, clock);
            await StartAsync(restarted, profile);
            Assert.HasCount(4, (await restarted.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task WriteSettingAsync(ServiceProvider provider, string group, string key, object value)
    {
        var service = provider.GetRequiredService<CameraAgentSettingsService>();
        var current = await service.GetGroupAsync(group, Token);
        Assert.IsNotNull(current);
        var result = await service.WriteAsync(group,
            new(current.Version, new Dictionary<string, JsonElement> { [key] = JsonSerializer.SerializeToElement(value) }),
            "owner", null, Token);
        Assert.IsTrue(result.Outcome is CameraAgentSettingsWriteOutcome.Applied or CameraAgentSettingsWriteOutcome.PendingRestart, result.Message);
    }
}
