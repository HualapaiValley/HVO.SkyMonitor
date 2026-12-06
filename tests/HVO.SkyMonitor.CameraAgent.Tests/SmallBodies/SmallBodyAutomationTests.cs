using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
public sealed class SmallBodyAutomationTests
{
    private static readonly CancellationToken Token = CancellationToken.None;
    private static LocalAutomationDefinition Definition => new(SmallBodyRefreshService.DefinitionId, "Small-body refresh",
        true, LocalAutomationTaskKind.SmallBodyEphemerisRefresh, SmallBodyRefreshService.TaskTarget,
        LocalAutomationTriggerKind.Periodic, 21_600, Start);

    [TestMethod]
    public void AppendsTheWireKindAndKeepsExistingPeriodicCeilings()
    {
        Assert.AreEqual(7, (int)LocalAutomationTaskKind.CustomScript);
        Assert.AreEqual(8, (int)LocalAutomationTaskKind.SmallBodyEphemerisRefresh);
        Assert.AreEqual("\"SmallBodyEphemerisRefresh\"", JsonSerializer.Serialize(Definition.TaskKind));
        Assert.IsNull(LocalAutomationDefinitionValidator.Validate(Definition));
        Assert.IsNull(LocalAutomationDefinitionValidator.Validate(Definition with { TriggerInterval = 604_800 }));
        Assert.IsNotNull(LocalAutomationDefinitionValidator.Validate(Definition with { TriggerInterval = 604_801 }));
        Assert.IsNotNull(LocalAutomationDefinitionValidator.Validate(Definition with { TriggerInterval = 21_599 }));
        Assert.IsNotNull(LocalAutomationDefinitionValidator.Validate(Definition with
        {
            TaskKind = LocalAutomationTaskKind.EnvironmentalOnDemandAcquisition,
            TriggerInterval = 86_401
        }));
    }

    [TestMethod]
    public async Task AdapterKeepsManualAndScheduledAttemptsBehindTheDurableFloorAndHalt()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var clock = new Clock();
        var journal = new SmallBodyRefreshJournal(temp.Root);
        var client = new ScriptClient((_, _, _) => ValueTask.FromResult(new SmallBodyAcquisitionResult(null, [],
            SmallBodyAcquisitionFailure.HttpFailure, HttpStatus: 403)));
        using var refresh = new SmallBodyRefreshService(store, journal, client, new Locations(Site()),
            Options.Create(EnabledOptions(AsteroidTarget)), clock);
        var adapter = new SmallBodyAutomationAdapter(refresh, new TimeData(null), clock);
        Assert.IsTrue(adapter.SupportsRunNow);
        Assert.IsTrue(adapter.RunsOffSweep);
        Assert.AreEqual(Definition.TaskKind, adapter.Describe().TaskKind);
        Assert.IsNull(adapter.Validate(Definition));
        Assert.IsNotNull(adapter.Validate(Definition with { DefinitionId = "another-id" }));
        Assert.IsNotNull(adapter.Validate(Definition with { TaskTarget = "other-catalog" }));
        Assert.IsNotNull(adapter.Validate(Definition with { TriggerKind = LocalAutomationTriggerKind.CaptureRelative }));
        Assert.IsNotNull(adapter.Validate(Definition with { TriggerInterval = 21_599 }));
        Assert.IsNotNull(adapter.Validate(Definition with { TriggerInterval = 604_801 }));

        var scheduled = Occurrence("p1", Start);
        Assert.AreEqual(LocalAutomationRunOutcome.Skipped, (await adapter.ExecuteAsync(scheduled, Token).ConfigureAwait(false)).Outcome);
        var halted = await refresh.GetStatusAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(scheduled.RunKey, halted.Automation.LastRunKey);
        Assert.IsNotNull(halted.ProviderHalt);
        Assert.AreEqual(1, client.Calls);
        Assert.AreEqual(SmallBodyCommandDisposition.Conflict,
            (await refresh.ResumeAsync(halted.ProviderHalt.SinceUtc.AddSeconds(-1), Token).ConfigureAwait(false)).Disposition);
        Assert.AreEqual(SmallBodyCommandDisposition.Applied,
            (await refresh.ResumeAsync(halted.ProviderHalt.SinceUtc, Token).ConfigureAwait(false)).Disposition);
        clock.Now = Start.AddHours(5);
        var manual = await adapter.ExecuteAsync(Occurrence("n1", clock.Now), Token).ConfigureAwait(false);
        Assert.AreEqual(LocalAutomationRunOutcome.Skipped, manual.Outcome);
        Assert.Contains("NotDue", manual.Detail, StringComparison.Ordinal);
        Assert.AreEqual(1, client.Calls);
    }

    [TestMethod]
    public async Task WatchlistReplacementSurvivesRestartAndConflictsLeaveItIntact()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var settings = Options.Create(EnabledOptions(AsteroidTarget));
        var journal = new SmallBodyRefreshJournal(temp.Root);
        var client = new ScriptClient((_, _, _) => throw new AssertFailedException("Watchlist management performed network I/O."));
        using var refresh = new SmallBodyRefreshService(store, journal, client, new Locations(Site()), settings, new Clock());
        await refresh.InitializeAsync(Token).ConfigureAwait(false);
        var original = refresh.GetWatchlist();

        var updated = await refresh.ReplaceWatchlistAsync(original.RevisionSha256, [CometTarget], Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyCommandDisposition.Applied, updated.Disposition);
        Assert.AreEqual(SmallBodyCommandDisposition.Applied,
            (await refresh.ReplaceWatchlistAsync(original.RevisionSha256, [CometTarget], Token).ConfigureAwait(false)).Disposition);
        Assert.AreEqual(SmallBodyCommandDisposition.Conflict,
            (await refresh.ReplaceWatchlistAsync(original.RevisionSha256, [], Token).ConfigureAwait(false)).Disposition);

        using var restartedStore = new SmallBodySnapshotStore(temp.Root);
        using var restarted = new SmallBodyRefreshService(restartedStore, journal, client, new Locations(Site()), settings, new Clock());
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(updated.Watchlist!.RevisionSha256, restarted.GetWatchlist().RevisionSha256);
        Assert.AreEqual(CometTarget, restarted.GetWatchlist().Targets.Single());
        Assert.AreEqual(0, client.Calls);
    }

    [TestMethod]
    public void RunnerCapsPollingWhenSmallBodyNetworkAcquisitionIsEnabled()
    {
        var host = Options.Create(new CameraAgentHostOptions { Automation = new() { PollIntervalSeconds = 3600 } });
        var bodies = Options.Create(new SmallBodyOptions { Enabled = true, NetworkEnabled = true });
        using var runner = new LocalAutomationRunnerService(null!, null!, null!, host, new Clock(),
            NullLogger<LocalAutomationRunnerService>.Instance, smallBodies: bodies);
        Assert.AreEqual(TimeSpan.FromSeconds(120), runner.PollInterval);
        bodies.Value.NetworkEnabled = false;
        Assert.AreEqual(TimeSpan.FromHours(1), runner.PollInterval);
    }

    private static LocalAutomationOccurrence Occurrence(string discriminator, DateTimeOffset utc)
    {
        var definition = Definition;
        var revision = LocalAutomationContract.ComputeRevisionSha256(definition);
        var entry = new LocalAutomationRunnerEntry(definition, 1, revision, null, null);
        return LocalAutomationOccurrence.Create(entry, $"{definition.DefinitionId}|{revision[..16]}|{discriminator}", utc);
    }
}
