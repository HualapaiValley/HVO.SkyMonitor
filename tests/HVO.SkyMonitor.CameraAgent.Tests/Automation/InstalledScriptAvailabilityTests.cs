using System.Collections.Concurrent;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Automation;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
[DoNotParallelize]
public sealed class InstalledScriptAvailabilityTests
{
    [TestMethod]
    public async Task UnconfirmedDispatchPublishesUnavailableOnce()
    {
        var clock = TimeProvider.System;
        var slot = new ScriptSlot("fixture", "fixture." + new string('A', 64), 10, 65_536, 256, 0);
        var binding = new ScriptBinding(Guid.NewGuid(), Guid.NewGuid(), "fixture", "sha256:" + new string('a', 64),
            "fixture", new string('B', 64), new string('C', 64), 1001, 1001, 1002, 1002, new string('D', 64), [slot]);
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], new string('E', 64));
        var logger = new AvailabilityLogger();
        var dispatches = 0;
        using var client = new InstalledScriptClient("fixture", clock, logger,
            () => new(binding, channel, clock.GetTimestamp()), (_, index, _) =>
            {
                if (index == 0) return Task.FromResult(ScriptChannel.Ready);
                dispatches++;
                return Task.FromException<CustomScriptSandboxResult>(new ScriptAttemptUnconfirmedException());
            });
        var ct = CancellationToken.None;
        await client.StartAsync(ct).ConfigureAwait(false);
        try
        {
            await logger.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            Assert.HasCount(1, client.Slots);

            await Assert.ThrowsExactlyAsync<ScriptAttemptUnconfirmedException>(() => client.RunAsync(slot.Target, ct)).ConfigureAwait(false);
            Assert.IsEmpty(client.Slots);
            Assert.AreEqual(ScriptChannel.Unavailable, await client.RunAsync(slot.Target, ct).ConfigureAwait(false));
            Assert.AreEqual(1, dispatches);
            await logger.Unavailable.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        finally
        {
            await client.StopAsync(ct).ConfigureAwait(false);
        }

        var transitions = logger.Events.ToArray();
        Assert.HasCount(2, transitions);
        Assert.IsTrue(transitions[0]);
        Assert.IsFalse(transitions[1]);
    }

    private sealed class AvailabilityLogger : ILogger<InstalledScriptClient>
    {
        internal ConcurrentQueue<bool> Events { get; } = new();
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Unavailable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 7432) return;
            Assert.AreEqual("ScriptCompanionAvailability", eventId.Name);
            var fields = (IReadOnlyList<KeyValuePair<string, object?>>)state!;
            var available = (bool)fields.Single(field => field.Key == "Available").Value!;
            Events.Enqueue(available);
            if (available) Ready.TrySetResult();
            else Unavailable.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("invalid")]
    public async Task DetachedOrUnqualifiedInstallationSkipsQueuedWorkPreservesHistoryAndKeepsOtherSchedules(string? selector)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CameraAgent:CustomScripts:Enabled"] = "true",
            ["CameraAgent:CustomScripts:OwnerAuthorized"] = "true",
            ["CameraAgent:CustomScripts:Scripts:0:Id"] = "operator-test",
            ["CameraAgent:CustomScripts:Scripts:0:Content"] = "echo unexpected"
        }).Build();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging();
        CameraAgentServiceCollectionExtensions.AddScriptTask(services, configuration, selector, installed: true);
        using var provider = services.BuildServiceProvider();
        var disabled = provider.GetRequiredService<ILocalAutomationPeriodicTaskAdapter>();
        var descriptor = disabled.Describe();
        Assert.IsFalse(descriptor.Available);
        Assert.IsEmpty(descriptor.Targets);
        Assert.IsEmpty(descriptor.ScriptInvocations);
        Assert.AreEqual(selector is null ? "script.disabled" : "script.companion-unavailable", descriptor.UnavailableReason);
        var target = CustomScriptTaskAdapterTests.Script().Target;
        Assert.IsNotNull(disabled.Validate(CustomScriptTaskAdapterTests.Definition(target)));
        var rejected = await disabled.ExecuteAsync(CustomScriptTaskAdapterTests.Occurrence(target), default).ConfigureAwait(false);
        Assert.AreEqual(LocalAutomationRunOutcome.Skipped, rejected.Outcome);

        var root = Directory.CreateTempSubdirectory();
        try
        {
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root.FullName });
            var captures = new StubCaptureSequenceSource();
            var original = new FakePeriodicTaskAdapter(LocalAutomationTaskKind.CustomScript)
            {
                MinimumIntervalSeconds = 60,
                RunsOffSweep = true,
                Descriptor = new(LocalAutomationTaskKind.CustomScript, "Approved script",
                    [LocalAutomationTriggerKind.Periodic], [target], true, null)
            };
            var other = new FakePeriodicTaskAdapter { MinimumIntervalSeconds = 60 };
            using var source = new PeriodicRegistryHarness(clock, [original, other]);
            var request = ScriptControlsFixture.RunNow();
            string key;
            using (var before = new SqliteLocalAutomationStore(source.Registry, captures, options, clock,
                NullLogger<SqliteLocalAutomationStore>.Instance))
            {
                await before.InitializeAsync(default).ConfigureAwait(false);
                var saved = await before.SaveAsync(ScriptControlsFixture.Save(target), default).ConfigureAwait(false);
                Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Status);
                var builtin = await before.SaveAsync(ScriptControlsFixture.Save(FakePeriodicTaskAdapter.Target, "other") with
                {
                    TaskKind = other.TaskKind
                }, default).ConfigureAwait(false);
                Assert.AreEqual(LocalAutomationCommandStatus.Applied, builtin.Status);
                var queued = await before.RunNowAsync(request, default).ConfigureAwait(false);
                Assert.AreEqual(LocalAutomationCommandStatus.Applied, queued.Status);
                key = queued.State.Runs.Single().RunKey;
            }
            using var replacement = new PeriodicRegistryHarness(clock, [disabled, other]);
            using var store = new SqliteLocalAutomationStore(replacement.Registry, captures, options, clock,
                NullLogger<SqliteLocalAutomationStore>.Instance);
            using var worker = new LocalAutomationOffSweepWorker();
            using var runner = new LocalAutomationRunnerService(store, replacement.Registry, captures, options, clock,
                NullLogger<LocalAutomationRunnerService>.Instance, offSweepWorker: worker);
            await store.InitializeAsync(default).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMinutes(1));
            await runner.SweepAsync(default).ConfigureAwait(false);
            await worker.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var state = await store.GetStateAsync(default).ConfigureAwait(false);
            var retained = state.Definitions.Single(item => item.Definition.DefinitionId == "script");
            Assert.AreEqual(target, retained.Definition.TaskTarget);
            Assert.IsNull(retained.NextRunUtc);
            Assert.AreEqual(LocalAutomationRunOutcome.Skipped, state.Runs.Single(run => run.RunKey == key).Outcome);
            var replay = await store.RunNowAsync(request, default).ConfigureAwait(false);
            Assert.HasCount(1, replay.State.Runs.Where(run => run.RunKey == key).ToArray());
            Assert.IsEmpty(original.Executed);
            Assert.HasCount(1, other.Executed);
        }
        finally { root.Delete(recursive: true); }
    }
}
