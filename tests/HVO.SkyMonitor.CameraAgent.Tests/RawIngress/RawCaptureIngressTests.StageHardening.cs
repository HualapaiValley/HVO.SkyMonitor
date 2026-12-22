using System.Globalization;
using System.Runtime.CompilerServices;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SQLitePCL;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    // Seconds between attempts double from 5 and stop at the periodic interval.
    private static readonly double[] BlockedAttemptSeconds = [0, 5, 15, 35, 75, 155, 315, 615, 915];

    [TestMethod]
    [DataRow(false, DisplayName = "The next scheduled attempt resumes cleanup")]
    [DataRow(true, DisplayName = "Another ownership reader ends the backoff")]
    public async Task ProjectedSceneReconciliation_CorruptManifestBacksOffVisiblyAndResumes(bool verifiedElsewhere)
    {
        var root = CreateRoot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            var key = new string('A', 64);
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, key).ConfigureAwait(false);
            var clock = new ExposureTestTimeProvider(Timestamp(9));
            var state = new RawIngressState(clock);
            using var telemetry = new RawIngressTelemetry(state);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var staging = new ProjectedSceneStagingStore(
                Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }), lifecycle);
            using var ingress = CreateIngress(root, state, timeProvider: clock);
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, """
                CREATE TEMP TABLE original AS SELECT raw_capture_row_id AS id, manifest_json AS json FROM raw_captures;
                UPDATE raw_captures SET manifest_json = X'7B7D';
                """).ConfigureAwait(false);
            var orphan = Path.Combine(root, "staging", "projected-scenes", new string('B', 64) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            await File.WriteAllTextAsync(orphan, "{}", token).ConfigureAwait(false);
            var owners = new TimedOwners(ingress, clock);
            var logger = new StageServiceLogger();
            using var service = new ProjectedSceneStageReconciliationService(
                ingress, owners, staging, state, telemetry, clock, lifecycle, logger);

            await service.StartAsync(token).ConfigureAwait(false);
            try
            {
                await clock.TimerCreated.Task.WaitAsync(token).ConfigureAwait(false);
                Assert.AreEqual(RawIngressAvailability.Degraded, state.Snapshot.Availability);
                Assert.AreEqual("projected-scene-ownership-blocked", state.Snapshot.Reason);
                var health = await new RawIngressHealthCheck(state).CheckHealthAsync(new HealthCheckContext(), token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, health.Status);
                StringAssert.Contains(health.Description, "blocks projected-scene stage cleanup", StringComparison.Ordinal);

                // A capture settles every five seconds for 15 minutes. Its requests must not defeat the backoff.
                for (var step = 0; step < 183; step++)
                    await StepAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                CollectionAssert.AreEqual(BlockedAttemptSeconds, owners.Attempts);
                Assert.IsTrue(File.Exists(orphan), "A blocked ownership read must never delete a stage.");
                Assert.AreEqual("projected-scene-ownership-blocked", state.Snapshot.Reason);
                var reports = logger.Events.Where(static entry => entry.Level == LogLevel.Error).ToArray();
                Assert.HasCount(BlockedAttemptSeconds.Length, reports);
                StringAssert.Contains(reports[^1].Error, receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N"), StringComparison.Ordinal);

                await ExecuteTestSqlAsync(db,
                    "UPDATE raw_captures SET manifest_json = (SELECT json FROM original WHERE id = raw_capture_row_id);").ConfigureAwait(false);
                if (verifiedElsewhere)
                {
                    await StepAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    using var lease = await lifecycle.AcquireReconciliationLeaseAsync(ingress.GetOwnedStageKeysAsync, token).ConfigureAwait(false);
                    Assert.HasCount(BlockedAttemptSeconds.Length, owners.Attempts);
                }
                else
                {
                    clock.Advance(TimeSpan.FromMinutes(5));
                }
                while (File.Exists(orphan) || state.Snapshot.Availability != RawIngressAvailability.Accepting)
                    await Task.Delay(10, token).ConfigureAwait(false);
                Assert.AreEqual("accepting", state.Snapshot.Reason);
                Assert.Contains(key, await ingress.GetOwnedStageKeysAsync(token).ConfigureAwait(false));
                if (!verifiedElsewhere)
                    Assert.IsTrue(logger.Events.Any(static entry => entry.Text.Contains("cleanup resumed", StringComparison.Ordinal)));
            }
            finally
            {
                using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await service.StopAsync(stopping.Token).ConfigureAwait(false);
            }

            async Task StepAsync(TimeSpan elapsed)
            {
                var timers = clock.TimersCreated;
                lifecycle.RequestReconciliation();
                while (clock.TimersCreated == timers || clock.ActiveTimers == 0) await YieldAsync();
                clock.Advance(elapsed);
                while (clock.ActiveTimers == 0) await YieldAsync();
            }

            YieldAwaitable YieldAsync()
            {
                token.ThrowIfCancellationRequested();
                return Task.Yield();
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneReconciliation_StartupReportsBlockedOwnershipAndKeepsStages()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            using (var db = await OpenJournalAsync(root).ConfigureAwait(false))
                await ExecuteTestSqlAsync(db, "UPDATE raw_captures SET manifest_json = CAST(CAST(manifest_json AS TEXT) || ' ' AS BLOB);")
                    .ConfigureAwait(false);
            using var staging = new ProjectedSceneStagingStore(Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }));
            var orphan = Path.Combine(root, "staging", "projected-scenes", new string('B', 64) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            await File.WriteAllTextAsync(orphan, "{}", token).ConfigureAwait(false);
            var state = new RawIngressState(TimeProvider.System);
            var logger = new RecordingLogger();
            using var ingress = CreateIngress(root, state, logger: logger, projectedSceneStaging: staging);

            // The missing evidence itself keeps ingress unhealthy. The blocked cleanup must not hide that.
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await ingress.InitializeAsync(token).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.AreEqual(RawIngressAvailability.Unhealthy, state.Snapshot.Availability);
            Assert.IsTrue(logger.Snapshot.Any(static entry => entry is { Level: LogLevel.Error, EventId: 2106 }));
            Assert.IsTrue(File.Exists(orphan));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneReconciliation_MissingCoordinatorKeepsStagesAndAdmitsCaptures()
    {
        var root = CreateRoot();
        try
        {
            var state = new RawIngressState(TimeProvider.System);
            var logger = new RecordingLogger();
            // A reconciler other than the production store supplies no coordinator shared with stage writers.
            using var ingress = CreateIngress(root, state, logger: logger, projectedSceneStaging: new RefusingReconciler());

            await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(RawIngressAvailability.Degraded, state.Snapshot.Availability);
            Assert.AreEqual("projected-scene-backlog", state.Snapshot.Reason);
            Assert.IsTrue(logger.Snapshot.Any(static entry => entry is { Level: LogLevel.Warning, EventId: 2108 }));
            Assert.IsNotNull(await ingress.AcceptAsync(CreateConfiguration(),
                CreateSubmission(Timestamp(3), [1, 2, 3, 4]), CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_RetireSettledAndInterruptedAdmissionsOnly()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            using var cancelled = new CancellationTokenSource();
            var journal = await OpenStageJournalAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            for (var i = 1; i <= 12; i++) await AdmitUnresolvedStageAsync(journal, i, token).ConfigureAwait(false);
            Assert.AreEqual(12, journal.StageExceptionCount);
            CollectionAssert.AreEquivalent(Enumerable.Range(1, 12).Select(StageKey).ToArray(),
                (await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray());
            Assert.AreEqual(12, journal.StageExceptionCount, "An unresolved exception must be kept.");

            await ExecuteTestSqlAsync(db, """
                INSERT INTO raw_capture_stage_events(raw_capture_row_id, stage_key, state, source, event_unix_ms)
                SELECT raw_capture_row_id, 'raw-evidence-written-off', 'test', 'test', 1 FROM raw_captures WHERE capture_sequence <= 10;
                """).ConfigureAwait(false);
            journal.StageAdmissionRegisteredForTest = cancelled.Cancel;
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await AdmitUnresolvedStageAsync(journal, 13, cancelled.Token).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(13, journal.StageExceptionCount);

            CollectionAssert.AreEquivalent(new[] { StageKey(11), StageKey(12) },
                (await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray());
            Assert.AreEqual(2, journal.StageExceptionCount);
            var reopened = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1);
            await reopened.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            CollectionAssert.AreEquivalent((await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray(),
                (await reopened.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray());
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_ReadDuringAdmissionKeepsTheUncommittedRegistration()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var journal = await OpenStageJournalAsync(root).ConfigureAwait(false);
            IReadOnlySet<string>? during = null;
            journal.StageAdmissionRegisteredForTest = () =>
                during = Task.Run(async () => await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).GetAwaiter().GetResult();

            await AdmitUnresolvedStageAsync(journal, 1, token).ConfigureAwait(false);

            Assert.IsEmpty(during!);
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_CanonicalCompletionReleasesStageButKeepsReversibleEntry()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var journal = await OpenStageJournalAsync(root).ConfigureAwait(false);
            // Without consumer metadata, only a completed node releases the stage.
            var capture = await AdmitUnresolvedStageAsync(journal, 1, token,
                schema: StagedProjectedSceneDocument.CurrentSchemaVersion).ConfigureAwait(false);
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await SetStageDispositionAsync(db, capture, null, null, "Completed").ConfigureAwait(false);
            Assert.IsEmpty(await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
            Assert.AreEqual(1, journal.StageExceptionCount);

            await ExecuteTestSqlAsync(db, "DELETE FROM processing_nodes;").ConfigureAwait(false);
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));

            // Consumer metadata moves the row to the recurring candidate query for good.
            await SetStageDispositionAsync(db, capture, "Pending", null).ConfigureAwait(false);
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
            Assert.AreEqual(0, journal.StageExceptionCount);
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_GrowthPastBoundReadsOnlyItsRowsWithoutLosingOwners()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var seeded = await OpenStageJournalAsync(root).ConfigureAwait(false);
            for (var i = 1; i <= 3; i++) await AdmitUnresolvedStageAsync(seeded, i, token).ConfigureAwait(false);
            var logger = new RecordingLogger();
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1, logger: logger)
            {
                MaximumStageExceptionGrowth = 4
            };
            await journal.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            for (var i = 4; i <= 7; i++) await AdmitUnresolvedStageAsync(journal, i, token).ConfigureAwait(false);
            Assert.AreEqual(7, journal.StageExceptionCount, "The bound applies to growth after the startup inventory.");

            for (var i = 8; i <= 20; i++) await AdmitUnresolvedStageAsync(journal, i, token).ConfigureAwait(false);

            Assert.AreEqual(7, journal.StageExceptionCount, "Entries must not accumulate past the bound.");
            Assert.AreEqual(1, journal.StageOverflowRangeCount);
            Assert.AreEqual(1, logger.Snapshot.Count(static entry => entry is { Level: LogLevel.Warning, EventId: 2109 }));
            CollectionAssert.AreEquivalent(Enumerable.Range(1, 20).Select(StageKey).ToArray(),
                (await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray());
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, "UPDATE raw_captures SET manifest_json = X'7B7D' WHERE capture_sequence = 20;").ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ConfigureAwait(false);

            // Settled rows leave the overflow, and the rows that remain fit in the bounded entries again.
            await ExecuteTestSqlAsync(db, """
                INSERT INTO raw_capture_stage_events(raw_capture_row_id, stage_key, state, source, event_unix_ms)
                SELECT raw_capture_row_id, 'raw-evidence-written-off', 'test', 'test', 1 FROM raw_captures
                WHERE capture_sequence NOT IN (2, 12, 15);
                """).ConfigureAwait(false);
            for (var read = 0; read < 2; read++)
                CollectionAssert.AreEquivalent(new[] { StageKey(2), StageKey(12), StageKey(15) },
                    (await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false)).ToArray());
            Assert.AreEqual(3, journal.StageExceptionCount);
            Assert.AreEqual(0, journal.StageOverflowRangeCount);
            Assert.AreEqual(1, logger.Snapshot.Count(static entry => entry is { Level: LogLevel.Information, EventId: 2110 }));
            await AdmitUnresolvedStageAsync(journal, 21, token).ConfigureAwait(false);
            Assert.Contains(StageKey(21), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_OverflowReadWorkIsIndependentOfSettledHistory()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1)
            {
                MaximumStageExceptionGrowth = 2
            };
            await journal.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await SetStageDispositionAsync(db, receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N"), "Pending", "retry_wait")
                .ConfigureAwait(false);
            for (var i = 30_001; i <= 30_008; i++) await AdmitUnresolvedStageAsync(journal, i, token).ConfigureAwait(false);
            StageRowRange[] rows = [new(await ScalarLongAsync(db, "SELECT MAX(raw_capture_row_id) - 5 FROM raw_captures;").ConfigureAwait(false),
                await ScalarLongAsync(db, "SELECT MAX(raw_capture_row_id) FROM raw_captures;").ConfigureAwait(false))];
            var before = await CountInstructionsAsync(rows).ConfigureAwait(false);

            await PopulateStageHistoryAsync(db, receipt.Manifest, 25_000, expired: false).ConfigureAwait(false);
            // Reading this settled row would refuse ownership, because its digest no longer matches.
            await ExecuteTestSqlAsync(db, """
                UPDATE raw_captures SET manifest_json = CAST(CAST(manifest_json AS TEXT) || ' ' AS BLOB)
                WHERE agent_id = 'history' AND capture_sequence = 500;
                ANALYZE;
                """).ConfigureAwait(false);

            // The query plan can change by a few instructions with table statistics, but not with the row count.
            var after = await CountInstructionsAsync(rows).ConfigureAwait(false);
            Assert.AreEqual(6, after.Rows);
            Assert.IsLessThan(before.Instructions * 11 / 10, after.Instructions);
            Assert.IsGreaterThan(1000 * before.Instructions, (await CountInstructionsAsync(null).ConfigureAwait(false)).Instructions);
            for (var read = 0; read < 2; read++)
            {
                var owned = await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false);
                Assert.IsTrue(Enumerable.Range(30_001, 8).All(i => owned.Contains(StageKey(i))));
                Assert.AreEqual(1, journal.StageOverflowRangeCount);
            }

            async Task<(int Rows, int Instructions)> CountInstructionsAsync(StageRowRange[]? ranges)
            {
                var instructions = 0;
                var count = 0;
                using var command = SqliteRawCaptureJournal.CreateStageExceptionInventoryCommand(db, null, true, ranges);
                using (var warmup = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (await warmup.ReadAsync(token).ConfigureAwait(false)) { }
                }
                raw.sqlite3_progress_handler(db.Handle, 1, _ => { instructions++; return 0; }, null);
                try
                {
                    using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false)) count++;
                }
                finally
                {
                    raw.sqlite3_progress_handler(db.Handle, 0, null, null);
                }
                return (count, instructions);
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task StageExceptions_OverlappingReadKeepsAnEntryItsOlderSnapshotStillNeeds()
    {
        var root = CreateRoot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var journal = await OpenStageJournalAsync(root).ConfigureAwait(false);
            var capture = await AdmitUnresolvedStageAsync(journal, 1, token,
                schema: StagedProjectedSceneDocument.CurrentSchemaVersion).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            var pinned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            journal.StageSnapshotPinnedForTest = () =>
            {
                journal.StageSnapshotPinnedForTest = null;
                pinned.SetResult();
                return resume.Task.WaitAsync(token);
            };

            var older = Task.Run(async () => await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false), token);
            await pinned.Task.WaitAsync(token).ConfigureAwait(false);
            // The older snapshot has no consumer row, so only the exception entry shows that the stage is owned.
            await SetStageDispositionAsync(db, capture, "Pending", null).ConfigureAwait(false);
            var newer = await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false);
            resume.SetResult();

            Assert.Contains(StageKey(1), newer);
            Assert.Contains(StageKey(1), await older.ConfigureAwait(false));
            Assert.Contains(StageKey(1), await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false));
            Assert.AreEqual(0, journal.StageExceptionCount, "A read without overlap retires the entry.");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneReconciliation_PeriodicInitializationSharesTheOwnershipBackoff()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using (var db = await OpenJournalAsync(root).ConfigureAwait(false))
                await ExecuteTestSqlAsync(db, "UPDATE raw_captures SET manifest_json = CAST(CAST(manifest_json AS TEXT) || ' ' AS BLOB);")
                    .ConfigureAwait(false);
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
            var clock = new ExposureTestTimeProvider(Timestamp(9));
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var staging = new ProjectedSceneStagingStore(options, lifecycle);
            var orphan = Path.Combine(root, "staging", "projected-scenes", new string('B', 64) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            await File.WriteAllTextAsync(orphan, "{}", token).ConfigureAwait(false);
            var state = new RawIngressState(clock);
            var logger = new RecordingLogger();
            using var ingress = CreateIngress(root, state, timeProvider: clock, logger: logger, projectedSceneStaging: staging);
            using var store = new SqliteCaptureProcessingStore(options);
            using var refresh = new CaptureProcessingStateRefreshService(store, new CaptureProcessingState(), clock, ingress);
            var attempts = new List<double>();

            for (var seconds = 0; seconds <= 155; seconds += 5)
            {
                var reported = Refusals();
                var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                    await refresh.RunOnceAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
                StringAssert.Contains(failure.Message, "missing evidence", StringComparison.Ordinal);
                if (Refusals() > reported) attempts.Add(seconds);
                Assert.AreEqual(attempts.Count, Refusals(), "One attempt must write one report.");
                Assert.AreEqual(RawIngressAvailability.Unhealthy, state.Snapshot.Availability);
                Assert.IsTrue(File.Exists(orphan));
                clock.Advance(TimeSpan.FromSeconds(5));
            }
            CollectionAssert.AreEqual(BlockedAttemptSeconds.TakeWhile(static second => second <= 155).ToArray(), attempts);

            // A write-off repairs the evidence. Cleanup must not wait for the rest of the backoff.
            var target = (await ingress.ReadEvidencePageAsync(10, null, token).ConfigureAwait(false)).Items.Single().Target;
            await ingress.ReleaseEvidenceAsync(target, RawEvidenceReleaseAction.WriteOff, "stage-repair", "owner",
                "operator-approved-loss", token).ConfigureAwait(false);
            Assert.AreEqual(TimeSpan.Zero, lifecycle.OwnershipRetryRemaining);
            await refresh.RunOnceAsync(token).ConfigureAwait(false);

            Assert.IsFalse(File.Exists(orphan));
            Assert.HasCount(Refusals(), attempts);
            // The preserved evidence is still a finding, but the unhealthy one is gone.
            Assert.AreEqual(RawIngressAvailability.Degraded, state.Snapshot.Availability);
            Assert.AreEqual("reconciliation-findings", state.Snapshot.Reason);

            int Refusals() => logger.Snapshot.Count(static entry => entry is { Level: LogLevel.Error, EventId: 2106 });
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow("removed", false)]
    [DataRow("restaged", true)]
    [DataRow("retained", true)]
    public async Task ProjectedSceneSettlement_WakesOnlyWhenItsStageCanRemain(string stage, bool expectedWake)
    {
        var root = CreateRoot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var key = new string('A', 64);
            var (configuration, _, receipt) = await CommitSceneCaptureAsync(root, key).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root, RawIngressReserveBytes = 0 });
            var state = new RawIngressState(TimeProvider.System);
            using var telemetry = new RawIngressTelemetry(state);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            using var staging = new ProjectedSceneStagingStore(options, lifecycle);
            using var ingress = new RawCaptureIngress(options, new FixedCapacityProvider(long.MaxValue), state, TimeProvider.System,
                telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), projectedSceneLifecycle: lifecycle);
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var scene = await ProjectedSceneStagingStoreTests.CreateSceneAsync(Timestamp(9), 10).ConfigureAwait(false);
            await staging.StageAsync(key, new string('B', 64), scene, token).ConfigureAwait(false);
            await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
            var lane = new CaptureLanePolicy(options).Definitions.Single(static lane => lane.Name == "standard");
            var lease = await ingress.ClaimAsync(lane, "settlement", configuration, token).ConfigureAwait(false);
            Assert.IsNotNull(lease);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            var capture = receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            if (stage != "retained")
            {
                await SetStageDispositionAsync(db, capture, null, "leased", "Completed").ConfigureAwait(false);
            }
            using var services = new ServiceCollection().AddSingleton<IProjectedSceneStageOwnerProvider>(ingress).BuildServiceProvider();
            await ProjectedSceneCaptureProcessingStepTests.CompleteStageAsync(staging, services, key).ConfigureAwait(false);
            var path = Path.Combine(root, "staging", "projected-scenes", key + ".json");
            Assert.AreEqual(stage == "retained", File.Exists(path));
            if (stage == "restaged")
            {
                await staging.StageAsync(key, new string('B', 64), scene, token).ConfigureAwait(false);
                await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
            }
            lifecycle.ConsumeReconciliationRequest();

            await ingress.CompleteAsync(lease, token).ConfigureAwait(false);

            Assert.AreEqual("completed", await ScalarStringAsync(db,
                "SELECT state FROM capture_lane_work WHERE lane_name = 'standard';").ConfigureAwait(false));
            using var stopping = new CancellationTokenSource();
            var wake = lifecycle.WaitForReconciliationRequestAsync(TimeSpan.FromMinutes(5), TimeProvider.System, stopping.Token).AsTask();
            Assert.AreEqual(expectedWake, wake.IsCompletedSuccessfully);
            await stopping.CancelAsync().ConfigureAwait(false);
            if (!expectedWake)
                await Assert.ThrowsAsync<OperationCanceledException>(() => wake).ConfigureAwait(false);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static string StageKey(int value) => value.ToString("X64", CultureInfo.InvariantCulture);

    private static async Task<SqliteRawCaptureJournal> OpenStageJournalAsync(string root)
    {
        var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1);
        await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
        await journal.InitializeStageExceptionsAsync(CancellationToken.None).ConfigureAwait(false);
        return journal;
    }

    /// <summary>
    /// Admits a capture whose stage schema is unknown. Without a standard lane or live execution, the recurring
    /// candidate query cannot see it, so only the exception inventory proves its ownership.
    /// </summary>
    private static async Task<string> AdmitUnresolvedStageAsync(SqliteRawCaptureJournal journal, int sequence, CancellationToken token,
        string schema = "projected-scene-stage-v2")
    {
        var template = Contracts.ReconstructableCaptureContractTests.CreateManifest(CameraPixelFormat.Mono16, 2, 2, 4, new byte[8]);
        var artifactId = new Guid(sequence, 1, 0, new byte[8]);
        var manifest = template with
        {
            RelativeArtifactPath = RawIngressFileStore.GetPaths(Path.GetTempPath(), artifactId).PayloadRelativePath,
            Descriptor = template.Descriptor with
            {
                Capture = template.Descriptor.Capture with { CaptureSequence = sequence, CaptureId = new Guid(sequence, 0, 0, new byte[8]) },
                Artifact = template.Descriptor.Artifact with { ArtifactId = artifactId }
            },
            Scene = new SceneProvenance(new string('B', 64), "rig-v1", "catalog", "1", new string('C', 64),
                "EquidistantFisheye", "projection-v1", "astronomy-v1", "sensor-v1",
                ProjectedSceneStageSchemaVersion: schema, ProjectedSceneStageKey: StageKey(sequence), CatalogId: "test-catalog")
        };
        var bytes = CaptureContractJson.Serialize(manifest);
        var descriptor = manifest.Descriptor;
        var entry = new RawIngressJournalEntry(descriptor.Capture.AgentId, sequence, descriptor.Capture.CaptureId, artifactId,
            CaptureContractJson.ComputeDescriptorSha256(descriptor), CaptureContractJson.ComputeManifestSha256(bytes),
            descriptor.Artifact.ChecksumSha256, descriptor.Layout.ByteLength, manifest.RelativeArtifactPath,
            RawIngressFileStore.GetPaths(Path.GetTempPath(), artifactId).SidecarRelativePath, bytes,
            descriptor.Timing.ExposureStartedUtc, descriptor.Timing.DurableIngressUtc);
        await journal.RecoverAsync(entry, [], token).ConfigureAwait(false);
        return descriptor.Capture.CaptureId.ToString("N");
    }

    private sealed class RefusingReconciler : IProjectedSceneStagingReconciler
    {
        public ValueTask<ProjectedSceneStageReconciliationResult> ReconcileAsync(IReadOnlySet<string> ownedStageKeys,
            CancellationToken cancellationToken, CancellationToken interruptionToken = default)
            => ValueTask.FromException<ProjectedSceneStageReconciliationResult>(new IOException("Injected stage failure."));
    }

    private sealed class TimedOwners(IProjectedSceneStageOwnerProvider inner, ExposureTestTimeProvider clock) : IProjectedSceneStageOwnerProvider
    {
        private readonly DateTimeOffset _started = clock.GetUtcNow();
        private readonly List<double> _attempts = [];
        internal double[] Attempts { get { lock (_attempts) return _attempts.ToArray(); } }

        public ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
        {
            lock (_attempts) _attempts.Add((clock.GetUtcNow() - _started).TotalSeconds);
            return inner.GetOwnedStageKeysAsync(cancellationToken);
        }
    }

    private sealed class StageServiceLogger : ILogger<ProjectedSceneStageReconciliationService>
    {
        private readonly List<(LogLevel Level, string Text, string Error)> _events = [];
        internal (LogLevel Level, string Text, string Error)[] Events { get { lock (_events) return _events.ToArray(); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_events) _events.Add((logLevel, formatter(state, exception), exception?.Message ?? string.Empty));
        }
    }
}
