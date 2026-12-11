extern alias InstallerRuntime;

using System.Buffers.Binary;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Common.TimeLapses;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Common.Configuration;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Installer = InstallerRuntime::HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;

[TestClass]
[TestProperty("Area", "NightlyProducts")]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Focused MSTest methods.")]
public sealed partial class InstalledNightlyDefaultsTests
{
    private const string FreshSetting = "CameraAgent:InstallerNightlyDefaults";
    private const string LegacySetting = "CameraAgent:DeploymentLocation:Source";
    private static readonly CancellationToken Token = CancellationToken.None;
    private static readonly string[] DefaultNames = ["Keogram", "Star trail", "Daily summary", "Time-lapse"];

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(FreshSetting, "true")]
    [DataRow(LegacySetting, "installer")]
    public async Task InstallerGraphSuppliesValidatedPresetsAndOrdinaryOperatorDefinitions(string setting, string value)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-installer");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            var settings = new Dictionary<string, string?> { [setting] = value };
            if (setting == LegacySetting)
            {
                using var old = CreateProvider(root, []);
                Assert.IsFalse(old.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.NightlyProducts.Enabled);
                Assert.IsEmpty((await old.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions);
            }

            string edited;
            using (var provider = CreateProvider(root, settings))
            {
                await StartAsync(provider, profile);
                var options = provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
                Validator.ValidateObject(options, new(options), validateAllProperties: true);
                Assert.IsTrue(options.NightlyProducts.Enabled);
                Assert.IsTrue(options.TimeLapses.Enabled);
                var sources = await provider.GetRequiredService<NightlyProductSourceCatalogue>().ReadAsync(Token);
                var source = Assert.ContainsSingle(sources.Sources);
                Assert.AreEqual("NightlyPreview", source.NodeId);
                Assert.AreEqual(source.RecipeIdentitySha256, options.NightlyProducts.SourceRecipeIdentitySha256);
                Assert.AreEqual(source.OutputVariant, options.NightlyProducts.SourceOutputVariant);
                Assert.AreEqual(source.GraphRevisionId, options.NightlyProducts.SourceGraphRevisionId);
                Assert.AreEqual(source.RigProfileSha256, options.NightlyProducts.RigProfileSha256);
                Assert.AreEqual(RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig), options.TimeLapses.RigProfileSha256);

                var ui = OperatorUi(provider);
                var state = (await ui.GetAsync(Token)).Value!;
                CollectionAssert.AreEquivalent(DefaultNames, state.Definitions.Select(row => row.Definition.Name).ToArray());
                foreach (var row in state.Definitions)
                {
                    var definition = row.Definition;
                    Assert.IsTrue(definition.Enabled);
                    Assert.IsNull(row.RegistryRejection);
                    Assert.AreEqual(LocalAutomationTriggerKind.SourceWindowClosed, definition.TriggerKind);
                    Assert.AreEqual(LocalAutomationSourceWindowKind.SunriseDay, definition.SourceWindow!.Kind);
                    Assert.AreEqual(TimeSpan.FromMinutes(15), definition.SourceWindow.ProcessingSettleAllowance);
                    Assert.AreEqual(definition.Name == "Star trail" ? LocalAutomationSourceSelection.DarkNightActualSources
                        : LocalAutomationSourceSelection.AllActualSources, definition.SourceWindow.Selection);
                    var task = state.Registry.Single(item => item.TaskKind == definition.TaskKind);
                    Assert.IsTrue(task.Available);
                    Assert.Contains(definition.TaskTarget, task.ProducerPresets.Select(preset => preset.Target));
                    var saved = await ui.SaveAsync(Edit(row, "Custom " + definition.Name, enabled: false), Token);
                    Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Value?.Status, saved.Message);
                }
                var savedDefinitions = (await ui.GetAsync(Token)).Value!.Definitions;
                Assert.IsTrue(savedDefinitions.All(row => !row.Definition.Enabled && row.Version == 2));
                edited = JsonSerializer.Serialize(savedDefinitions);
            }

            for (var restart = 0; restart < 2; restart++)
            {
                using var provider = CreateProvider(root, settings);
                await StartAsync(provider, profile);
                var store = provider.GetRequiredService<ILocalAutomationStore>();
                var read = await store.GetStateAsync(Token);
                Assert.AreEqual(edited, JsonSerializer.Serialize(read.Definitions));
                if (restart == 1)
                {
                    foreach (var row in read.Definitions)
                    {
                        var removed = await store.RemoveAsync(new(row.Definition.DefinitionId, row.Version,
                            Guid.NewGuid().ToString("D"), "owner", null), Token);
                        Assert.AreEqual(LocalAutomationCommandStatus.Applied, removed.Status);
                    }
                }
            }
            using var afterRemoval = CreateProvider(root, settings);
            await StartAsync(afterRemoval, profile);
            Assert.IsEmpty((await afterRemoval.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task UpgradePreservesExplicitlyUnsetProducerPins()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-unset-pins");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            using var provider = CreateProvider(root, new Dictionary<string, string?>
            {
                [LegacySetting] = "installer",
                ["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"] = null,
                ["CameraAgent:TimeLapses:RigProfileSha256"] = null
            });
            await StartAsync(provider, profile);
            var options = provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
            Assert.IsFalse(options.NightlyProducts.Enabled);
            Assert.IsNull(options.NightlyProducts.SourceRecipeIdentitySha256);
            Assert.IsFalse(options.TimeLapses.Enabled);
            Assert.IsNull(options.TimeLapses.RigProfileSha256);
            Assert.IsEmpty((await provider.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token)).Definitions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task InvalidOrCancelledSeedLeavesNoDefinitionsAndCanRetry()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-atomic-seed");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            using var provider = CreateProvider(root, new Dictionary<string, string?>
            {
                [FreshSetting] = "true",
                ["CameraAgent:Automation:Enabled"] = "false"
            });
            await StartAsync(provider, profile);
            var store = provider.GetRequiredService<SqliteLocalAutomationStore>();
            var options = provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
            var request = new LocalAutomationSaveRequest("test-seed", "Default video", true, LocalAutomationTaskKind.TimeLapseGeneration,
                options.TimeLapses.Target, LocalAutomationTriggerKind.SourceWindowClosed, 1, 0, "test-seed-command", "installer", null,
                new(LocalAutomationSourceWindowPolicy.CurrentVersion, LocalAutomationSourceWindowKind.SunriseDay,
                    LocalAutomationSourceSelection.AllActualSources, TimeSpan.Zero));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.SeedNightlyDefaultsAsync(
                [request, request with
                {
                    DefinitionId = "invalid-seed", TaskKind = LocalAutomationTaskKind.TimeLapseGeneration,
                    TaskTarget = "invalid", IdempotencyKey = "invalid-seed-command"
                }], Token));
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => store.SeedNightlyDefaultsAsync([request], cancelled.Token));
            Assert.IsEmpty((await store.GetStateAsync(Token)).Definitions);
            await store.SeedNightlyDefaultsAsync([request], Token);
            var saved = Assert.ContainsSingle((await store.GetStateAsync(Token)).Definitions);
            Assert.AreEqual("test-seed", saved.Definition.DefinitionId);
            Assert.AreEqual(1L, saved.Version);
            Assert.HasCount(1, saved.History);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UpgradeKeepsExistingOperatorVideoAndSeedsStillsIndependently(bool enabled)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-upgrade");
        try
        {
            var profile = await ReadInstallerProfileAsync(root);
            LocalAutomationDefinitionState original;
            using (var previous = CreateProvider(root, new Dictionary<string, string?>
            {
                ["CameraAgent:TimeLapses:Enabled"] = "true",
                ["CameraAgent:TimeLapses:RigProfileSha256"] = RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig),
                ["CameraAgent:TimeLapses:MaximumDimension"] = "640"
            }))
            {
                var video = previous.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.TimeLapses;
                var store = previous.GetRequiredService<ILocalAutomationStore>();
                var saved = await store.SaveAsync(new("operator-video", "Operator video", enabled, LocalAutomationTaskKind.TimeLapseGeneration,
                    video.Target, LocalAutomationTriggerKind.SourceWindowClosed, 1, 0, "operator-save", "owner", null,
                    new(LocalAutomationSourceWindowPolicy.CurrentVersion, LocalAutomationSourceWindowKind.CompletedCivilHour,
                        LocalAutomationSourceSelection.DarkNightActualSources, TimeSpan.FromMinutes(4))), Token);
                Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Status);
                original = Assert.ContainsSingle(saved.State.Definitions);
            }

            var upgradedSettings = new Dictionary<string, string?>
            {
                [LegacySetting] = "installer",
                ["CameraAgent:TimeLapses:MaximumDimension"] = "640",
                ["CameraAgent:NightlyProducts:KeogramColumnSeconds"] = "120"
            };
            using (var upgraded = CreateProvider(root, upgradedSettings))
            {
                await StartAsync(upgraded, profile);
                var state = await upgraded.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token);
                Assert.HasCount(4, state.Definitions);
                Assert.AreEqual(JsonSerializer.Serialize(original),
                    JsonSerializer.Serialize(state.Definitions.Single(row => row.Definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration)));
                var hostOptions = upgraded.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
                Assert.IsTrue(hostOptions.NightlyProducts.Enabled);
                Assert.AreEqual(120, hostOptions.NightlyProducts.KeogramColumnSeconds);
                Assert.IsTrue(hostOptions.TimeLapses.Enabled);
                Assert.AreEqual(640, hostOptions.TimeLapses.MaximumDimension);
            }
            using var restarted = CreateProvider(root, upgradedSettings);
            await StartAsync(restarted, profile);
            var read = await restarted.GetRequiredService<ILocalAutomationStore>().GetStateAsync(Token);
            Assert.HasCount(4, read.Definitions);
            Assert.AreEqual(JsonSerializer.Serialize(original),
                JsonSerializer.Serialize(read.Definitions.Single(row => row.Definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public Task SeededSchedulesProduceStillsAndQueueVideoFromCapturedNightFrames() => GenerateAsync(encode: false);

    [TestMethod]
    [TestCategory("Manual")]
    public Task SeededSchedulesProduceStillsAndEncodeVideoFromCapturedNightFrames()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ffmpeg") || !File.Exists("/usr/bin/ffprobe"))
            Assert.Inconclusive("Requires Linux FFmpeg and ffprobe.");
        return GenerateAsync(encode: true);
    }

    private static async Task GenerateAsync(bool encode)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("nightly-default-products");
        try
        {
            var installed = await ReadInstallerProfileAsync(root);
            var profile = SmallCaptureProfile(installed);
            var period = NightlyProductFixture.Calendar.Resolve(NightlyProductFixture.ObservingDate).SunrisePeriod!;
            var clock = new NightlyClock(period.StartUtc);
            using var provider = CreateProvider(root, new Dictionary<string, string?> { [FreshSetting] = "true" }, clock);
            await StartAsync(provider, profile);
            await CaptureNightFramesAsync(provider, profile, period, clock);
            clock.UtcNow = period.EndUtc.AddMinutes(16);
            var automation = provider.GetRequiredService<ILocalAutomationStore>();
            var sequence = provider.GetRequiredService<ILocalAutomationCaptureSequenceSource>();
            using var runner = new LocalAutomationRunnerService(automation, provider.GetRequiredService<ILocalAutomationTaskRegistry>(),
                sequence, provider.GetRequiredService<IOptions<CameraAgentHostOptions>>(), clock,
                NullLogger<LocalAutomationRunnerService>.Instance, windowPlanner: provider.GetRequiredService<LocalAutomationWindowPlanner>());
            await runner.SweepAsync(Token);
            var runs = (await automation.GetStateAsync(Token)).Runs;
            Assert.HasCount(4, runs.Where(run => run.Outcome == LocalAutomationRunOutcome.Succeeded).ToArray(),
                string.Join("\n", runs.Select(run => $"{run.Outcome}: {run.Detail}")));

            var stills = provider.GetRequiredService<SqliteNightlyProductStore>();
            var products = await stills.GetDayAsync(period.ReportDate, Token);
            var finals = products.Products.Where(item => item.Scope == NightlyProductScope.Final && item.IsCurrent).ToArray();
            CollectionAssert.AreEquivalent(Enum.GetValues<NightlyProductKind>(), finals.Select(product => product.Kind).ToArray());
            foreach (var product in finals)
                await stills.VerifyPublicationAsync(product.ProductId, Token);

            var video = provider.GetRequiredService<SqliteTimeLapseStore>();
            var day = await video.GetDayAsync(period.ReportDate, Token);
            var daily = day.Jobs.Single(job => job.ParentJobId is null);
            Assert.AreEqual(CameraAgentTimeLapseState.Queued, daily.State);
            using var lease = await video.AcquireWorkerAsync(Token);
            var reader = provider.GetRequiredService<TimeLapseSourceReader>();
            var generator = provider.GetRequiredService<TimeLapseGenerator>();
            while (await video.ClaimAsync(Token) is { } job)
            {
                if (!encode && job.Window.StartUtc.Hour == 5)
                {
                    var plan = await reader.FreezeAsync(job, Token);
                    Assert.HasCount(3, plan.Sources);
                    foreach (var frame in plan.Sources)
                        _ = await reader.RestoreAsync(frame, Token);
                    return;
                }
                await generator.RunAsync(job, Token);
            }
            Assert.IsTrue(encode, "The seeded daily request should queue its captured night hour.");
            day = await video.GetDayAsync(period.ReportDate, Token);
            var movie = day.Products.Single(product => product.IsDaily);
            Assert.AreEqual(CameraAgentTimeLapseState.Produced, day.Jobs.Single(job => job.JobId == daily.JobId).State);
            await TimeLapses.TimeLapseAccessTests.VerifyActualMediaAsync(video, movie);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task CaptureNightFramesAsync(
        ServiceProvider provider, CameraModuleConfig profile, SunriseReportingPeriod period, NightlyClock clock)
    {
        var ingress = provider.GetRequiredService<IRawCaptureIngress>();
        await ingress.InitializeAsync(Token);
        var lanes = provider.GetRequiredService<ICaptureLaneStore>();
        await lanes.InitializeLanesAsync(Token);
        var standard = provider.GetRequiredService<CaptureLanePolicy>().Definitions.Single(lane => lane.Name == "standard");
        var handler = provider.GetServices<ICaptureLaneHandler>().Single(candidate => candidate.Lane == "standard");
        var captureUtc = new DateTimeOffset(period.EndUtc.UtcDateTime.Date.AddHours(5), TimeSpan.Zero);
        var exposure = TimeSpan.FromSeconds(1);
        var setpoint = new CaptureSetpoint(exposure, 1, null, null);
        var size = NightlyProductFixture.Size;
        for (var index = 0; index < 3; index++)
        {
            var utc = captureUtc.AddMinutes(index);
            clock.UtcNow = utc.AddSeconds(2);
            var pixels = new byte[size * size * 2];
            for (var pixel = 0; pixel < pixels.Length / 2; pixel++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(pixel * 2), (ushort)(512 + pixel * 7 + index * 50));
            var frame = new CameraFrame(utc, size, size, CameraPixelFormat.Mono16, pixels,
                new FrameMetadata(exposure, 1, 10, "captured-night-fixture"));
            Assert.IsNotNull(await ingress.AcceptAsync(profile, new CaptureLoopSubmission(
                new CaptureRequest(utc, exposure, CaptureMode.Still, setpoint),
                new CaptureResult(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false)
                { AcquisitionTiming = new(utc, utc.Add(exposure), utc.Add(exposure)) }, utc, exposure, exposure), Token));
            var lease = await lanes.ClaimAsync(standard, "nightly-default-test", profile, Token);
            Assert.IsNotNull(lease);
            var result = await handler.HandleAsync(lease.Context, Token);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);
            await lanes.CompleteAsync(lease, Token);
        }
        await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, Token);
    }

    // Keep the installer's exact fixed-preview step and use a tiny retained rig to bound processing cost.
    private static CameraModuleConfig SmallCaptureProfile(CameraModuleConfig installed) =>
        NightlyProductFixture.Configuration() with
        {
            Module = new CameraModuleDescriptor("ZwoAsi"),
            Pipeline = installed.Pipeline with
            {
                Steps = [installed.Pipeline.Steps.Single(step => step.Id == "NightlyPreview"),
                    installed.Pipeline.Steps.Single(step => step.Id == "LocalStorage") with { DependsOn = ["NightlyPreview"] }]
            }
        };

    private static async Task<CameraModuleConfig> ReadInstallerProfileAsync(string root, int generation = 6, Guid? identity = null)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Installer fixtures require Linux.");

        var path = Path.Combine(root, "camera-module.json");
        var generated = Installer.CameraConfiguration.Generate(new Installer.InstallRequest
        {
            FriendlyName = "Test camera",
            StorageLayout = Installer.CameraAgentStorageLayout.Silo
        }, identity ?? Guid.NewGuid(), generation);
        await File.WriteAllTextAsync(path, generated.Json, Token);
        var loader = new FileCameraAgentConfigurationLoader(Options.Create(new CameraAgentHostOptions
        {
            ConfigFilePath = path,
            Observatory = NightlyProductFixture.Observatory
        }), NullLogger<FileCameraAgentConfigurationLoader>.Instance);
        return await loader.LoadAsync(Token);
    }

    private static ServiceProvider CreateProvider(string root, Dictionary<string, string?> settings, TimeProvider? clock = null,
        bool withSettingsFile = false)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CameraAgent:RawIngressRoot"] = root,
            ["CameraAgent:RawIngressReserveBytes"] = "0"
        });
        configuration.AddInMemoryCollection(settings);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock ?? new NightlyClock(NightlyProductFixture.DayStartUtc));
        if (withSettingsFile)
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DeploymentLocalSettings.PathVariable] = Path.Combine(root, DeploymentLocalSettings.FileName)
            });
            var local = DeploymentLocalSettings.AddConfiguredFile(configuration, root)!;
            services.AddSingleton<IConfiguration>(_ => configuration);
            services.AddSingleton(provider => new OperatorSettingsFile(local.FilePath, local.Reload, local.FindOverriddenKeys,
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OperatorSettingsFile>>()));
            services.AddSingleton(new CameraAgentSettingSources(configuration, local.IsSettingsFileProvider));
            services.AddSingleton<CurrentSkyRefreshSetting>();
            services.AddSingleton(new Mock<ISceneObjectBound>().Object);
            services.AddSingleton<CameraAgentOperatorTelemetry>();
            services.AddSingleton<CameraAgentSettingsService>();
        }
        services.AddSiloTestInfrastructure(configuration);
        services.AddSingleton<IDeploymentLocationProtector, DataProtectionDeploymentLocationProtector>();
        services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(NightlyProductFixture.Calendar));
        return services.BuildServiceProvider();
    }

    private static Task StartAsync(ServiceProvider provider, CameraModuleConfig profile)
    {
        provider.GetRequiredService<IStartupValidator>().Validate();
        var nightly = provider.GetService<InstalledNightlyDefaults>();
        var initializer = new CameraAgentConfigurationInitializer(new StaticConfigurationLoader(profile),
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>(), provider.GetRequiredService<ICaptureProcessingPipelineFactory>(),
            NullLogger<CameraAgentConfigurationInitializer>.Instance,
            applyProductDefaults: nightly is null ? null : nightly.ApplyInstalledProductPresetsAsync,
            seedNightlyDefaults: nightly is null ? null : nightly.SeedAsync);
        return initializer.StartAsync(Token);
    }

    private static CameraAgentAutomationUiService OperatorUi(ServiceProvider provider)
    {
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(service => service.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), null, It.IsAny<string>()))
            .ReturnsAsync(AuthorizationResult.Success());
        return new(new OwnerAuthenticationState(), authorization.Object, provider.GetRequiredService<ILocalAutomationStore>(),
            NullLogger<CameraAgentAutomationUiService>.Instance, provider.GetRequiredService<ILocalAutomationTaskRegistry>(),
            provider.GetRequiredService<LocalAutomationWindowPlanner>(), provider.GetRequiredService<TimeProvider>());
    }

    private static LocalAutomationSaveRequest Edit(LocalAutomationDefinitionState row, string name, bool enabled)
    {
        var definition = row.Definition;
        return new(definition.DefinitionId, name, enabled, definition.TaskKind, definition.TaskTarget, definition.TriggerKind,
            definition.TriggerInterval, row.Version, Guid.NewGuid().ToString("D"), "owner", null, definition.SourceWindow);
    }

    private sealed class OwnerAuthenticationState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "test-owner"),
                    new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)],
                IdentityConstants.ApplicationScheme))));
    }
}
