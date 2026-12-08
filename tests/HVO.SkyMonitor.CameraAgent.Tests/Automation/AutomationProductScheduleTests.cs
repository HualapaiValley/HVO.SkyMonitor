using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Tests.Settings;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Automation;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
public sealed class AutomationProductScheduleTests
{
    [TestMethod]
    public async Task HourlyAndDailyDefinitionsRunIndependentlyAndRestartRequiresExplicitRebind()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-product-schedules");
        var token = CancellationToken.None;
        try
        {
            var initial = new Dictionary<string, string?>
            {
                ["CameraAgent:TimeLapses:Enabled"] = "true",
                ["CameraAgent:TimeLapses:RigProfileSha256"] = new string('a', 64),
                ["CameraAgent:NightlyProducts:Enabled"] = "true",
                ["CameraAgent:NightlyProducts:RigProfileSha256"] = new string('a', 64),
                ["CameraAgent:NightlyProducts:SourceNodeId"] = "still",
                ["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"] = new string('b', 64)
            };
            using var beforeHost = ProcessingGraphOperationsTests.CreateProvider(root, initial,
                configureServices: static services => services.AddSingleton<IDeploymentLocationStore>(new CameraAgentSettingsHarness.RecordingLocationStore()));
            var registry = new SwitchableRegistry(beforeHost.GetRequiredService<ILocalAutomationTaskRegistry>());
            using var fixture = new AutomationWizardFixture(registry: registry);
            var video = registry.Describe().Single(item => item.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration);
            var still = registry.Describe().Single(item => item.TaskKind == LocalAutomationTaskKind.StillImageGeneration);
            var clip = video.Targets.Single();
            var keogram = still.ProducerPresets.Single(item => item.Name == "Keogram").Target;
            var trail = still.ProducerPresets.Single(item => item.Name == "Star trail").Target;

            await SaveAsync("hourly-video", LocalAutomationSourceWindowKind.CompletedCivilHour, video.TaskKind, clip).ConfigureAwait(false);
            await SaveAsync("daily-video", LocalAutomationSourceWindowKind.SunriseDay, video.TaskKind, clip).ConfigureAwait(false);
            await SaveAsync("hourly-keogram", LocalAutomationSourceWindowKind.CompletedCivilHour, still.TaskKind, keogram).ConfigureAwait(false);
            await SaveAsync("daily-keogram", LocalAutomationSourceWindowKind.SunriseDay, still.TaskKind, keogram).ConfigureAwait(false);
            await SaveAsync("daily-trail", LocalAutomationSourceWindowKind.SunriseDay, still.TaskKind, trail,
                LocalAutomationSourceSelection.DarkNightActualSources).ConfigureAwait(false);

            var scheduled = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
            Assert.HasCount(5, scheduled.Calendar);
            Assert.HasCount(5, scheduled.Definitions.Select(item => item.NextOccurrence!.RunKey).Distinct(StringComparer.Ordinal).ToArray());
            var original = scheduled.Definitions.Single(item => item.Definition.DefinitionId == "daily-keogram");
            Assert.IsNotNull(original.NextOccurrence);
            var backfill = await fixture.Store.BackfillAsync(new(original.Definition.DefinitionId,
                new DateOnly(2026, 10, 10), null, original.Version, "backfill", "owner", "Retain original window"), token).ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationCommandStatus.Applied, backfill.Status);
            var retained = Assert.ContainsSingle(backfill.State.ActiveRuns).Occurrence;

            await beforeHost.DisposeAsync().ConfigureAwait(false);
            initial["CameraAgent:NightlyProducts:RenditionJpegQuality"] = "80";
            initial["CameraAgent:TimeLapses:MaximumDimension"] = "640";
            using var afterHost = ProcessingGraphOperationsTests.CreateProvider(root, initial,
                configureServices: static services => services.AddSingleton<IDeploymentLocationStore>(new CameraAgentSettingsHarness.RecordingLocationStore()));
            registry.Current = afterHost.GetRequiredService<ILocalAutomationTaskRegistry>();
            await fixture.RestartAsync().ConfigureAwait(false);
            var restarted = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
            Assert.IsEmpty(restarted.Calendar);
            Assert.IsTrue(restarted.Definitions.All(item => item.RegistryRejection is not null));
            Assert.AreEqual(keogram, restarted.Definitions.Single(item => item.Definition.DefinitionId == "daily-keogram").Definition.TaskTarget);

            var current = registry.Describe().Single(item => item.TaskKind == LocalAutomationTaskKind.StillImageGeneration);
            var replacement = CameraAgentAutomationProducts.RebindChoice(original.Definition, current);
            Assert.AreEqual("Keogram", replacement!.Name);
            Assert.AreNotEqual(keogram, replacement.Target);
            var command = AutomationWizardFixture.Request("daily-keogram") with
            {
                ExpectedVersion = original.Version,
                TaskTarget = replacement.Target,
                Reason = "Rebind after restart"
            };
            var changed = await fixture.Service.SaveAsync(command, token).ConfigureAwait(false);
            Assert.IsTrue(changed.IsSuccess, changed.Message);
            var after = await fixture.Store.GetStateAsync(token).ConfigureAwait(false);
            var rebound = after.Definitions.Single(item => item.Definition.DefinitionId == "daily-keogram");
            Assert.AreEqual(original.Version + 1, rebound.Version);
            Assert.AreEqual(replacement.Target, rebound.Definition.TaskTarget);
            Assert.AreEqual(original.Definition, rebound.History.Single(item => item.Version == original.Version).Definition);
            Assert.IsTrue(after.Runs.Concat(after.ActiveRuns).Any(run => run.Occurrence == retained));
            Assert.AreEqual("daily-keogram", after.Calendar.Single().DefinitionId);
            var stale = await fixture.Service.SaveAsync(command with { IdempotencyKey = "stale-rebind" }, token).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Conflict, stale.Kind);

            async Task SaveAsync(string id, LocalAutomationSourceWindowKind window, LocalAutomationTaskKind task, string target,
                LocalAutomationSourceSelection selection = LocalAutomationSourceSelection.AllActualSources)
            {
                var request = AutomationWizardFixture.Request(id, window);
                var saved = await fixture.Service.SaveAsync(request with
                {
                    TaskKind = task,
                    TaskTarget = target,
                    SourceWindow = request.SourceWindow! with { Selection = selection }
                }, token).ConfigureAwait(false);
                Assert.IsTrue(saved.IsSuccess, saved.Message);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class SwitchableRegistry(ILocalAutomationTaskRegistry current) : ILocalAutomationTaskRegistry
    {
        public ILocalAutomationTaskRegistry Current { get; set; } = current;
        public IReadOnlyList<LocalAutomationTaskDescriptor> Describe() => Current.Describe();
        public LocalAutomationRegistryRejection? Validate(LocalAutomationDefinition definition) => Current.Validate(definition);
        public ValueTask<LocalAutomationExecution> ExecuteAsync(LocalAutomationDefinition definition, string runKey, CancellationToken cancellationToken)
            => Current.ExecuteAsync(definition, runKey, cancellationToken);
    }
}
