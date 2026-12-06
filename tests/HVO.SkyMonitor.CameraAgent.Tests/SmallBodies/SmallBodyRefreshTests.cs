using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.Orbital)]
public sealed class SmallBodyRefreshTests
{
    [TestMethod]
    public async Task DisabledEmptyAndOfflineRefreshDoNotCreateStorageOrCallProvider()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root, configured: false);
        var settings = new SmallBodyOptions();
        var client = new ScriptClient((_, _, _) => throw new InvalidOperationException());
        var location = new Locations(null);
        using var service = Build(temp, store, client, settings, new Clock(), location);
        await service.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("Disabled", (await service.GetStatusAsync(Token).ConfigureAwait(false)).Reason);
        Assert.AreEqual(SmallBodyRefreshOutcome.Disabled, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(SmallBodyRefreshOutcome.Disabled, await service.ExecuteScheduledAsync("", "", Token).ConfigureAwait(false));
        settings.Enabled = true;
        Assert.AreEqual(SmallBodyRefreshOutcome.Disabled, await service.RefreshAsync(Token).ConfigureAwait(false));
        settings.Watchlist = [AsteroidTarget];
        Assert.AreEqual(SmallBodyRefreshOutcome.Offline, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.IsFalse(await service.ResumeAsync(Token).ConfigureAwait(false));
        settings.NetworkEnabled = true;
        Assert.AreEqual(SmallBodyRefreshOutcome.Unconfigured, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(0, client.Calls);
        Assert.IsFalse(Directory.Exists(temp.Storage));
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.NotConfigured, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Reason);
    }

    [TestMethod]
    public async Task PartialRefreshCarriesRecordAndRawProvenanceThenAllFailedPreservesBytes()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root, clock: new Clock());
        var clock = new Clock();
        var settings = EnabledOptions(AsteroidTarget, CometTarget);
        var initial = await ImportAsync(store).ConfigureAwait(false);
        var raw = Raw(Asteroid, 12);
        var normalized = SmallBodySnapshotJson.SealSeries(initial.Payload.Series.Single(series => series.Identity.SpkId == Asteroid) with
        {
            ParserVersion = "jpl-horizons-csv-v2",
            NormalizerVersion = "small-body-normalizer-v2",
            HorizonsApiVersion = "1.3",
            SbdbApiVersion = "1.4",
            LookupApiVersion = "1.2"
        });
        var failing = false;
        var client = new ScriptClient((target, _, _) => ValueTask.FromResult(target == AsteroidTarget && !failing
            ? new SmallBodyAcquisitionResult(normalized with { SeriesRetrievedUtc = clock.Now }, [raw])
            : new SmallBodyAcquisitionResult(null, [Raw(target.SpkId, 20)], SmallBodyAcquisitionFailure.SolutionMetadataMismatch)));
        using var service = Build(temp, store, client, settings, clock);

        Assert.AreEqual(SmallBodyRefreshOutcome.Activated, await service.RefreshAsync(Token).ConfigureAwait(false));
        var active = (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot!;
        Assert.HasCount(2, active.Payload.Series);
        var carried = active.Payload.Series.Single(series => series.Identity.SpkId == Comet);
        var original = initial.Payload.Series.Single(series => series.Identity.SpkId == Comet);
        Assert.AreEqual(original with { CarriedForward = true, OriginManifestSha256 = initial.Manifest.ManifestSha256 },
            carried with { Identity = original.Identity, Knots = original.Knots });
        Assert.AreEqual(original.RecordSha256, carried.RecordSha256);
        Assert.AreEqual(1, active.Manifest.CarriedForwardCount);
        Assert.AreEqual(raw.Descriptor, active.Manifest.RawSources[0]);
        Assert.AreEqual("SolutionMetadataMismatch", (await service.GetStatusAsync(Token).ConfigureAwait(false)).CandidateQuarantine?.Reason);

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp.Storage, "refresh.db") }.ToString()))
        {
            await connection.OpenAsync(Token).ConfigureAwait(false);
            using var sql = connection.CreateCommand();
            sql.CommandText = "SELECT bytes FROM wire WHERE sha256 IN (SELECT sha256 FROM wire_reference WHERE owner <> 'quarantine')";
            CollectionAssert.AreEqual(raw.WireBytes.ToArray(), (byte[]?)await sql.ExecuteScalarAsync(Token).ConfigureAwait(false));
        }

        clock.Now = Start.AddHours(6);
        Assert.AreEqual(SmallBodyRefreshOutcome.Activated, await service.RefreshAsync(Token).ConfigureAwait(false));
        var next = (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot!;
        Assert.AreNotEqual(initial.Manifest.ManifestSha256, active.Manifest.ManifestSha256);
        Assert.AreNotEqual(active.Manifest.ManifestSha256, next.Manifest.ManifestSha256);
        Assert.AreEqual(normalized.ParserVersion, next.Manifest.ParserVersion);
        Assert.AreEqual(normalized.NormalizerVersion, next.Manifest.NormalizerVersion);
        Assert.AreEqual(normalized.HorizonsApiVersion, next.Manifest.HorizonsApiVersion);
        Assert.AreEqual(normalized.SbdbApiVersion, next.Manifest.SbdbApiVersion);
        Assert.AreEqual(normalized.LookupApiVersion, next.Manifest.LookupApiVersion);
        var carriedAgain = next.Payload.Series.Single(series => series.Identity.SpkId == Comet);
        CollectionAssert.AreEqual(SmallBodySnapshotJson.Encode(carried), SmallBodySnapshotJson.Encode(carriedAgain));
        Assert.AreEqual(initial.Manifest.ManifestSha256, carriedAgain.OriginManifestSha256);
        Assert.IsTrue(next.Manifest.FailedRefreshObjects.Single().CarryForwardApplied);

        var pointer = Path.Combine(temp.Storage, SmallBodySnapshotStore.PointerFile);
        var old = await File.ReadAllBytesAsync(pointer, Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyRefreshOutcome.NotDue, await service.RefreshAsync(Token).ConfigureAwait(false));
        failing = true;
        clock.Now = Start.AddHours(12);
        Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
        CollectionAssert.AreEqual(old, await File.ReadAllBytesAsync(pointer, Token).ConfigureAwait(false));
        Assert.AreEqual(next.Manifest.ManifestSha256, (await service.GetStatusAsync(Token).ConfigureAwait(false)).CurrentManifestSha256);
    }

    [TestMethod]
    public async Task PartialRefreshAtChangedSiteOmitsThePriorSiteSeries()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var prior = await ImportAsync(store).ConfigureAwait(false);
        var locations = new Locations(Site(4));
        var currentBinding = SmallBodyOptions.Bind(locations.Active);
        Assert.AreNotEqual(prior.Manifest.ObserverBinding, currentBinding);
        var asteroid = prior.Payload.Series.Single(series => series.Identity.SpkId == Asteroid);
        var client = new ScriptClient((target, binding, _) =>
        {
            Assert.AreEqual(currentBinding, binding);
            return ValueTask.FromResult(target == AsteroidTarget
                ? new SmallBodyAcquisitionResult(asteroid, [Raw(Asteroid, 12)])
                : new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.Timeout));
        });
        using var service = Build(temp, store, client, EnabledOptions(AsteroidTarget, CometTarget), clock, locations);

        Assert.AreEqual(SmallBodyRefreshOutcome.Activated, await service.RefreshAsync(Token).ConfigureAwait(false));
        var active = (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot!;
        Assert.AreEqual(currentBinding, active.Manifest.ObserverBinding);
        Assert.AreEqual(Asteroid, active.Payload.Series.Single().Identity.SpkId);
        Assert.AreEqual(0, active.Manifest.CarriedForwardCount);
        Assert.AreEqual(new SmallBodyRefreshFailure(Comet, "Timeout", false), active.Manifest.FailedRefreshObjects.Single());
    }

    [TestMethod]
    [DataRow(403, 1)]
    [DataRow(429, 3)]
    [DataRow(0, 1)]
    public async Task ProviderHaltSurvivesRestartAndResumeHonorsBackoff(int status, int attempts)
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root, clock: new Clock());
        var clock = new Clock();
        var config = EnabledOptions(AsteroidTarget, CometTarget);
        var client = new ScriptClient((target, _, _) => ValueTask.FromResult(status == 0
            ? new SmallBodyAcquisitionResult(null, [Raw(target.SpkId, 22)], SmallBodyAcquisitionFailure.UnsupportedApiVersion)
            : new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.HttpFailure, status, clock.Now.AddHours(7))));

        using (var service = Build(temp, store, client, config, clock))
        {
            for (var i = 0; i < attempts; i++)
            {
                Assert.AreEqual(i + 1 == attempts ? SmallBodyRefreshOutcome.Halted : SmallBodyRefreshOutcome.AllFailed,
                    await service.RefreshAsync(Token).ConfigureAwait(false));
                if (i + 1 < attempts) clock.Now = clock.Now.AddHours(7);
            }
        }

        using var restarted = Build(temp, store, client, config, clock);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("Halted", (await restarted.GetStatusAsync(Token).ConfigureAwait(false)).Reason);
        Assert.AreEqual(SmallBodyRefreshOutcome.Halted, await restarted.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(attempts, client.Calls);
        Assert.IsTrue(await restarted.ResumeAsync(Token).ConfigureAwait(false));
        Assert.IsNull((await restarted.GetStatusAsync(Token).ConfigureAwait(false)).ProviderHalt);
        Assert.AreEqual(SmallBodyRefreshOutcome.NotDue, await restarted.RefreshAsync(Token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task MalformedSuccessfulHttpResponseBreaksTheConsecutiveRateLimitCount()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        var call = 0;
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        using var handler = new Handler(_ => ++call == 3 ? Reply([]) : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(handler);
        var configuration = Options.Create(EnabledOptions(AsteroidTarget));
        using var client = new SmallBodyAcquisitionClient(http, configuration, clock);
        var journal = new SmallBodyRefreshJournal(temp.Root);
        using var service = new SmallBodyRefreshService(store, journal, client, new Locations(Site()), configuration, clock);

        for (var i = 0; i < 4; i++)
        {
            Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
            clock.Now = clock.Now.AddHours(6);
        }

        Assert.HasCount(4, handler.Requests);
        Assert.AreEqual(1, journal.Read().ConsecutiveRateLimits);
        Assert.IsNull((await service.GetStatusAsync(Token).ConfigureAwait(false)).ProviderHalt);
    }

    [TestMethod]
    public async Task ThreeMalformedResponsesPersistHaltAndOfflineStartupRestoresJournal()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        var settings = EnabledOptions(AsteroidTarget);
        var raw = Raw(Asteroid, 13);
        var client = new ScriptClient((_, _, _) => ValueTask.FromResult(
            new SmallBodyAcquisitionResult(null, [raw], SmallBodyAcquisitionFailure.MalformedResponse, 200)));
        using (var store = new SmallBodySnapshotStore(temp.Root, clock: clock))
        using (var service = Build(temp, store, client, settings, clock))
        {
            Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
            clock.Now = Start.AddHours(6);
            Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
            clock.Now = Start.AddHours(12);
            Assert.AreEqual(SmallBodyRefreshOutcome.Halted, await service.RefreshAsync(Token).ConfigureAwait(false));
        }

        settings.NetworkEnabled = false;
        using var reopened = new SmallBodySnapshotStore(temp.Root, clock: clock);
        using var restarted = Build(temp, reopened, client, settings, clock);
        using var provider = BuildProvider(restarted);
        await StartSmallBodiesAsync(provider).ConfigureAwait(false);
        var status = await restarted.GetStatusAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("Offline", status.Reason);
        Assert.AreEqual(clock.Now, status.LastAttemptUtc);
        Assert.AreEqual(new SmallBodyProviderHalt(clock.Now, null, "MalformedResponse"), status.ProviderHalt);
        Assert.AreEqual(new SmallBodyCandidateQuarantine(clock.Now, raw.Descriptor.RawSha256, "MalformedResponse"), status.CandidateQuarantine);
        Assert.AreEqual("MalformedResponse", status.PerObjectSummary.Single().LastErrorReason);
        Assert.AreEqual(SmallBodyRefreshOutcome.Offline, await restarted.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(3, client.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FarFutureRetryAfterIsClampedInTheJournalAndResumeHonorsIt(bool nearMaximum)
    {
        using var temp = new TempDirectory();
        var clock = new Clock(nearMaximum ? DateTimeOffset.MaxValue.AddHours(-1) : Start);
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var config = EnabledOptions(AsteroidTarget);
        var client = new ScriptClient((_, _, _) => ValueTask.FromResult(
            new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.HttpFailure, 403, DateTimeOffset.MaxValue)));
        using (var service = Build(temp, store, client, config, clock))
            Assert.AreEqual(SmallBodyRefreshOutcome.Halted, await service.RefreshAsync(Token).ConfigureAwait(false));

        var persisted = new SmallBodyRefreshJournal(temp.Root).Read();
        Assert.IsFalse(persisted.InProgress);
        var next = nearMaximum ? DateTimeOffset.MaxValue : Start.AddDays(7);
        Assert.AreEqual(next, persisted.NextPermittedUtc);
        using var restarted = Build(temp, store, client, config, clock);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.IsTrue(await restarted.ResumeAsync(Token).ConfigureAwait(false));
        clock.Now = next.AddMilliseconds(-1);
        Assert.AreEqual(SmallBodyRefreshOutcome.NotDue, await restarted.RefreshAsync(Token).ConfigureAwait(false));
        clock.Now = next;
        Assert.AreEqual(nearMaximum ? SmallBodyRefreshOutcome.NotDue : SmallBodyRefreshOutcome.Halted,
            await restarted.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(nearMaximum ? 1 : 2, client.Calls);
    }

    [TestMethod]
    [DataRow(6)]
    [DataRow(24)]
    public async Task ScheduledRefreshWaitsThroughPrecisionJitterAtTheDueBoundary(int intervalHours)
    {
        using var temp = new TempDirectory();
        var clock = new SignalingTimeProvider(Start);
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var settings = EnabledOptions(AsteroidTarget);
        settings.RefreshInterval = TimeSpan.FromHours(intervalHours);
        var client = new ScriptClient((_, _, _) => ValueTask.FromResult(
            new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.Timeout)));
        using var service = Build(temp, store, client, settings, clock);
        var revisionHash = new string('A', 64);
        Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed,
            await service.ExecuteScheduledAsync("first", revisionHash, Token).ConfigureAwait(false));

        var jitter = TimeSpan.FromMilliseconds(1);
        clock.Advance(settings.RefreshInterval - jitter);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var second = service.ExecuteScheduledAsync("second", revisionHash, cancel.Token).AsTask();
        try
        {
            Assert.IsFalse(second.IsCompleted, "The early scheduled run should wait for durable admission.");
            Assert.AreEqual(jitter, await clock.WaitForTimerAsync().ConfigureAwait(false));
            Assert.AreEqual(1, client.Calls);
            clock.Advance(jitter);
            Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await second.WaitAsync(Token).ConfigureAwait(false));
            Assert.AreEqual(2, client.Calls);
            var status = await service.GetStatusAsync(Token).ConfigureAwait(false);
            Assert.AreEqual(Start + settings.RefreshInterval, status.LastAttemptUtc);
            Assert.AreEqual("second", status.Automation.LastRunKey);
        }
        finally
        {
            await cancel.CancelAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task ConcurrentAndInterruptedAttemptsKeepThePersistedFloor()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var clock = new Clock();
        var config = EnabledOptions(AsteroidTarget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptClient(async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable");
        });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var service = Build(temp, store, client, config, clock);
        var first = service.ExecuteScheduledAsync("small-body-run", new string('A', 64), cancel.Token).AsTask();
        if (await Task.WhenAny(entered.Task, first).WaitAsync(Token).ConfigureAwait(false) == first)
        {
            await first.ConfigureAwait(false);
            Assert.Fail("The first refresh completed before entering the acquisition client.");
        }
        using var provider = BuildProvider(service);
        var starting = StartSmallBodiesAsync(provider);
        try
        {
            Assert.IsFalse(starting.IsCompleted, "Hosted startup should wait for the refresh lock.");
            Assert.AreEqual(SmallBodyRefreshOutcome.Busy, await service.RefreshAsync(Token).ConfigureAwait(false));
            Assert.IsFalse(await service.ResumeAsync(Token).ConfigureAwait(false));
            Assert.AreEqual("Busy", (await service.GetStatusAsync(Token).ConfigureAwait(false)).Reason);
        }
        finally
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => first).ConfigureAwait(false);
            await starting.ConfigureAwait(false);
        }
        Assert.AreEqual("Interrupted", (await service.GetStatusAsync(Token).ConfigureAwait(false)).Reason);

        using var restarted = Build(temp, store, client, config, clock);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        var status = await restarted.GetStatusAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("Interrupted", status.Reason);
        Assert.AreEqual("small-body-run", status.Automation.LastRunKey);
        Assert.AreEqual(SmallBodyRefreshOutcome.NotDue, await restarted.RefreshAsync(Token).ConfigureAwait(false));
        clock.Now = Start.AddHours(6);
        Assert.AreEqual(SmallBodyRefreshOutcome.NotDue, await restarted.ExecuteScheduledAsync("another", new string('A', 64), Token).ConfigureAwait(false));
        Assert.AreEqual(1, client.Calls);
    }

    [TestMethod]
    public async Task ObserverChangeDuringAcquisitionPreventsActivation()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var locations = new Locations(Site());
        var client = new ScriptClient((_, _, _) =>
        {
            locations.Active = Site(4);
            return ValueTask.FromResult(new SmallBodyAcquisitionResult(Snapshot().Payload.Series[0], [Raw(Asteroid, 12)]));
        });
        using var service = Build(temp, store, client, EnabledOptions(AsteroidTarget), new Clock(), locations);
        var prior = await ImportAsync(store).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyRefreshOutcome.ObserverMismatch, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(prior.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        Assert.IsFalse((await service.GetStatusAsync(Token).ConfigureAwait(false)).ObserverBindingMatchesCurrentSite);
    }

    [TestMethod]
    public async Task RealClientAndStoreKeepSnapshotWhenProviderLaterReturnsServiceUnavailable()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var settings = Options.Create(EnabledOptions(AsteroidTarget, CometTarget));
        var locations = new Locations(Site());
        var unavailable = false;
        using var handler = new Handler(uri => unavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Source(uri, uri.Query.Contains(Asteroid, StringComparison.Ordinal) ||
                uri.Query.Contains("999999%3B", StringComparison.OrdinalIgnoreCase) ? "asteroid" : "comet"));
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, settings, clock);
        var journal = new SmallBodyRefreshJournal(temp.Root);
        using var service = new SmallBodyRefreshService(store, journal, client, locations, settings, clock);
        Assert.AreEqual(SmallBodyRefreshOutcome.Activated, await service.RefreshAsync(Token).ConfigureAwait(false));
        var current = (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot!;
        Assert.AreEqual(2, current.Manifest.RefreshedCount);
        Assert.HasCount(6, current.Manifest.RawSources);
        using var reopened = new SmallBodySnapshotStore(temp.Root, clock: clock);
        await reopened.InitializeAsync(Token).ConfigureAwait(false);
        Assert.IsNotNull((await reopened.ReadExactAsync(current.Manifest.ManifestSha256, Token).ConfigureAwait(false)).Snapshot);
        unavailable = true;
        clock.Now = Start.AddHours(6);
        Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(current.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    public async Task RestartReconcilesDurableActivationAfterProcessStopsBeforeSavingTheOutcome()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        var journal = new SmallBodyRefreshJournal(temp.Root);
        var (state, _) = journal.Begin(Start, TimeSpan.FromDays(1), Start.AddHours(6), true, "run", new string('A', 64));
        var fixture = Snapshot();
        journal.Save(state with { PendingManifestSha256 = fixture.Manifest.ManifestSha256, LastRetrievalSuccessUtc = Start });
        using (var store = new SmallBodySnapshotStore(temp.Root, clock: clock))
            await ImportAsync(store).ConfigureAwait(false);

        using var reopened = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var client = new ScriptClient((_, _, _) => throw new InvalidOperationException());
        using var service = new SmallBodyRefreshService(reopened, journal, client, new Locations(Site()),
            Options.Create(EnabledOptions(AsteroidTarget)), clock);
        await service.InitializeAsync(Token).ConfigureAwait(false);
        var status = await service.GetStatusAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("Activated", status.Reason);
        Assert.AreEqual(Start, status.LastActivationUtc);
        Assert.AreEqual(Start, status.LastRetrievalSuccessUtc);
        Assert.AreEqual(fixture.Manifest.ManifestSha256, status.CurrentManifestSha256);
        Assert.IsFalse(journal.Read().InProgress);
        Assert.AreEqual(0, client.Calls);
    }

    [TestMethod]
    public async Task CorruptJournalAndWireHashFailClosedBeforeActivation()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        var journal = new SmallBodyRefreshJournal(temp.Root);
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var settings = Options.Create(EnabledOptions(AsteroidTarget));
        var wire = Raw(Asteroid, 12) with { WireBytes = new byte[] { 11 } };
        var client = new ScriptClient((_, _, _) =>
            ValueTask.FromResult(new SmallBodyAcquisitionResult(Snapshot().Payload.Series[0], [wire])));
        using var service = new SmallBodyRefreshService(store, journal, client, new Locations(Site()), settings, clock);
        Assert.AreEqual(SmallBodyRefreshOutcome.StorageUnavailable, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.IsNull((await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp.Storage, "refresh.db") }.ToString()))
        {
            await connection.OpenAsync(Token).ConfigureAwait(false);
            using var sql = connection.CreateCommand();
            sql.CommandText = "UPDATE refresh SET state = x'7B7D'";
            await sql.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        }
        using var restarted = new SmallBodyRefreshService(store, journal, client, new Locations(Site()), settings, clock);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("StorageUnavailable", (await restarted.GetStatusAsync(Token).ConfigureAwait(false)).Reason);
        Assert.AreEqual(SmallBodyRefreshOutcome.StorageUnavailable, await restarted.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual(1, client.Calls);
    }

    [TestMethod]
    [DataRow(SmallBodyRefreshOutcome.Activated, true, HealthStatus.Healthy)]
    [DataRow(SmallBodyRefreshOutcome.StorageUnavailable, true, HealthStatus.Degraded)]
    [DataRow(SmallBodyRefreshOutcome.StorageUnavailable, false, HealthStatus.Degraded)]
    [DataRow(SmallBodyRefreshOutcome.Interrupted, true, HealthStatus.Degraded)]
    [DataRow(SmallBodyRefreshOutcome.Interrupted, false, HealthStatus.Degraded)]
    [DataRow(SmallBodyRefreshOutcome.AllFailed, true, HealthStatus.Degraded)]
    [DataRow(SmallBodyRefreshOutcome.ObserverMismatch, true, HealthStatus.Degraded)]
    public async Task HealthChecksOperationalStateEvenWithFreshActiveData(SmallBodyRefreshOutcome outcome, bool networkEnabled,
        HealthStatus expected)
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        using (var store = new SmallBodySnapshotStore(temp.Root, clock: clock))
            await ImportAsync(store).ConfigureAwait(false);
        var journal = new SmallBodyRefreshJournal(temp.Root);
        journal.Save(new SmallBodyRefreshState
        {
            Outcome = outcome == SmallBodyRefreshOutcome.Interrupted ? SmallBodyRefreshOutcome.Activated : outcome,
            LastAttemptUtc = Start,
            InProgress = outcome == SmallBodyRefreshOutcome.Interrupted
        });
        if (outcome == SmallBodyRefreshOutcome.StorageUnavailable)
            await File.WriteAllTextAsync(Path.Combine(temp.Storage, "refresh.db"), "invalid SQLite", Token).ConfigureAwait(false);

        var settings = EnabledOptions(AsteroidTarget);
        settings.NetworkEnabled = networkEnabled;
        using var reopened = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var client = new ScriptClient((_, _, _) => throw new InvalidOperationException());
        using var service = Build(temp, reopened, client, settings, clock);
        using var provider = BuildProvider(service);

        await StartSmallBodiesAsync(provider).ConfigureAwait(false);
        var status = await service.GetStatusAsync(Token).ConfigureAwait(false);
        Assert.IsTrue(status.ObserverBindingMatchesCurrentSite);
        Assert.AreEqual(SmallBodyFreshness.Fresh, status.PerObjectSummary.Single().Freshness);
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(expected, report.Status);
        Assert.AreEqual(outcome.ToString(), report.Entries["small-body-ephemeris"].Description);
        Assert.AreEqual(0, client.Calls);
    }

    [TestMethod]
    public async Task ExpiredOrbitSolutionDegradesHealthInsideTheFreshGrid()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        using var store = new SmallBodySnapshotStore(temp.Root, clock: clock);
        var fixture = Snapshot();
        var series = fixture.Payload.Series.Select(body => body.Identity.SpkId != Asteroid ? body :
            SmallBodySnapshotJson.SealSeries(body with { Solution = body.Solution with { NotValidAfterUtc = Start.AddSeconds(-1) } }));
        await store.PublishAsync(SmallBodySnapshotJson.Create(fixture.Manifest, fixture.Payload with { Series = [.. series] }), Token)
            .ConfigureAwait(false);
        var client = new ScriptClient((_, _, _) => throw new InvalidOperationException());
        using var service = Build(temp, store, client, EnabledOptions(AsteroidTarget), clock);
        using var provider = BuildProvider(service);

        var status = await service.GetStatusAsync(Token).ConfigureAwait(false);
        var body = status.PerObjectSummary.Single();
        Assert.IsTrue(body.ValidUntilUtc > Start);
        Assert.AreEqual(SmallBodyFreshness.Stale, body.Freshness);
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Degraded, report.Status);
    }

    [TestMethod]
    [DataRow("outcome")]
    [DataRow("rate-limit")]
    [DataRow("drift")]
    [DataRow("started")]
    [DataRow("permitted")]
    [DataRow("pending")]
    public void RejectsInvalidDurableAttemptState(string failure)
    {
        using var temp = new TempDirectory();
        var journal = new SmallBodyRefreshJournal(temp.Root);
        Assert.IsNull(journal.Read().LastAttemptUtc);
        var state = failure switch
        {
            "outcome" => new SmallBodyRefreshState { Outcome = (SmallBodyRefreshOutcome)99 },
            "rate-limit" => new SmallBodyRefreshState { ConsecutiveRateLimits = -1 },
            "drift" => new SmallBodyRefreshState { ConsecutiveFormatFailures = -1 },
            "started" => new SmallBodyRefreshState { InProgress = true },
            "permitted" => new SmallBodyRefreshState { LastAttemptUtc = Start, NextPermittedUtc = Start.AddSeconds(-1) },
            _ => new SmallBodyRefreshState { PendingManifestSha256 = "unknown" }
        };
        journal.Save(state);
        Assert.ThrowsExactly<InvalidDataException>(() => journal.Read());
    }

    [TestMethod]
    public async Task RejectsWrongDatabaseVersionAndTamperedRetainedWireBlob()
    {
        using var temp = new TempDirectory();
        var journal = new SmallBodyRefreshJournal(temp.Root);
        var raw = Raw(Asteroid, 42);
        journal.StageRaw("first", [raw]);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp.Storage, "refresh.db") }.ToString());
        await connection.OpenAsync(Token).ConfigureAwait(false);
        using var sql = connection.CreateCommand();
        sql.CommandText = "UPDATE wire SET bytes = x'13'";
        await sql.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        Assert.ThrowsExactly<InvalidDataException>(() => journal.StageRaw("second", [raw]));

        sql.CommandText = "PRAGMA user_version=10";
        await sql.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        Assert.ThrowsExactly<InvalidDataException>(() => journal.Read());
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task OptionalServiceOwnsItsMetricsAndRecordsOnlyBoundedOutcomes()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var measurements = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == SmallBodyRefreshService.MeterName)
                    meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements[instrument.Name] = tags.Length == 1 && tags[0].Key == "outcome" ? (string?)tags[0].Value : null);
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measurements[instrument.Name] = "duration");
        listener.Start();
        Assert.IsEmpty(measurements);
        var client = new ScriptClient((_, _, _) => ValueTask.FromResult(new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.Timeout)));
        using var service = Build(temp, store, client, EnabledOptions(AsteroidTarget), new Clock());
        Assert.AreEqual(SmallBodyRefreshOutcome.AllFailed, await service.RefreshAsync(Token).ConfigureAwait(false));
        Assert.AreEqual("AllFailed", measurements["hvo.small_bodies.refresh.attempts"]);
        Assert.AreEqual("duration", measurements["hvo.small_bodies.refresh.duration"]);
    }

    private static SmallBodyRefreshService Build(TempDirectory temp, SmallBodySnapshotStore store, ScriptClient client,
        SmallBodyOptions settings, TimeProvider clock, Locations? locations = null) =>
        new(store, new SmallBodyRefreshJournal(temp.Root), client, locations ?? new Locations(Site()), Options.Create(settings), clock);

    private static ServiceProvider BuildProvider(SmallBodyRefreshService service)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        services.AddSmallBodyEphemeris(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private Task StartSmallBodiesAsync(ServiceProvider provider) => provider.GetServices<IHostedService>()
        .Single(static service => service.GetType().DeclaringType == typeof(SmallBodyServiceCollectionExtensions)).StartAsync(Token);

    private static SmallBodyRawResponse Raw(string id, byte value)
    {
        byte[] bytes = [value];
        return new(new(id, "synthetic", Convert.ToHexString(SHA256.HashData(bytes)), 1, 200), bytes);
    }

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationToken;
}
