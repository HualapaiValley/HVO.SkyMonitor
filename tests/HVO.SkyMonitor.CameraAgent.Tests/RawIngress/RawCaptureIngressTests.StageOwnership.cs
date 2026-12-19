using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using SQLitePCL;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    [TestMethod]
    [DataRow("Expired", "abandoned", null, "processing.live-maximum-age", false)]
    [DataRow("Expired", "abandoned", null, "processing.live-deadline", false)]
    [DataRow("Failed", "quarantined", "TerminalFailure", "processing.scene-failed", false)]
    [DataRow("Cancelled", "abandoned", null, null, false)]
    [DataRow("Completed", "completed", "Skipped", "processing.dependency-unavailable", false)]
    [DataRow("Completed", "completed", "TerminalFailure", "processing.optional-degraded", false)]
    [DataRow(null, "completed", null, null, false)]
    [DataRow(null, "abandoned", null, "plan-superseded", false)]
    [DataRow("Pending", "abandoned", null, null, true)]
    [DataRow("Running", "completed", null, null, true)]
    [DataRow(null, "pending", null, null, true)]
    [DataRow(null, "leased", null, null, true)]
    [DataRow(null, "retry_wait", null, null, true)]
    [DataRow(null, "quarantined", null, null, true)]
    [DataRow(null, null, null, null, true)]
    [DataRow("Expired", "pending", null, null, true)]
    [DataRow("Failed", "leased", null, null, true)]
    [DataRow("Completed", "retry_wait", null, null, true)]
    [DataRow("Running", "leased", "Completed", null, false)]
    [DataRow("Running", "leased", "PredictionOnly", null, true)]
    public async Task ProjectedSceneOwnership_RequiresARunnableConsumerOrAmbiguousLegacyDisposition(
        string? execution, string? lane, string? node, string? reason, bool expected)
    {
        var root = CreateRoot();
        try
        {
            var key = new string('B', 64);
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, key).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            var capture = receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            await SetStageDispositionAsync(db, capture, execution, lane, node, reason).ConfigureAwait(false);

            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System));
            await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var owned = await ingress.GetOwnedStageKeysAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(expected, owned.Contains(key));
            Assert.IsFalse(owned.Contains(new string('b', 64)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneOwnership_RebuildsAfterOfflineRewindAndAnyProtectedReferenceWins()
    {
        var root = CreateRoot();
        try
        {
            var key = new string('F', 64);
            var (_, _, first) = await CommitSceneCaptureAsync(root, key).ConfigureAwait(false);
            var (_, _, second) = await CommitSceneCaptureAsync(root, key, second: 10, sequence: 2).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            var firstId = first.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            var secondId = second.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            var snapshotPath = Path.Combine(root, "before-terminal.db");
            using (var db = await OpenJournalAsync(root).ConfigureAwait(false))
            {
                await SetStageDispositionAsync(db, firstId, "Expired", "abandoned").ConfigureAwait(false);
                using var copy = new SqliteConnection($"Data Source={snapshotPath};Pooling=False");
                await copy.OpenAsync().ConfigureAwait(false);
                db.BackupDatabase(copy);
                await SetStageDispositionAsync(db, secondId, "Failed", "abandoned").ConfigureAwait(false);
            }

            using (var terminal = CreateIngress(root, new RawIngressState(TimeProvider.System)))
            {
                await terminal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsFalse((await terminal.GetOwnedStageKeysAsync(CancellationToken.None).ConfigureAwait(false)).Contains(key));
            }
            using (var db = await OpenJournalAsync(root).ConfigureAwait(false))
            using (var copy = new SqliteConnection($"Data Source={snapshotPath};Pooling=False"))
            {
                await copy.OpenAsync().ConfigureAwait(false);
                copy.BackupDatabase(db);
                Assert.AreEqual(1L, await ScalarLongAsync(db, "PRAGMA user_version;").ConfigureAwait(false));
            }
            using var restored = CreateIngress(root, new RawIngressState(TimeProvider.System));
            await restored.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue((await restored.GetOwnedStageKeysAsync(CancellationToken.None).ConfigureAwait(false)).Contains(key));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneOwnership_PreservesFutureSchemaEvenAfterCanonicalCompletion()
    {
        var root = CreateRoot();
        try
        {
            var key = new string('E', 64);
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, key, stageSchema: "projected-scene-stage-v2")
                .ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await SetStageDispositionAsync(db, receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N"),
                "Completed", "completed", "Completed").ConfigureAwait(false);

            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System));
            await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue((await ingress.GetOwnedStageKeysAsync(CancellationToken.None).ConfigureAwait(false)).Contains(key));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [SuppressMessage("Security", "CA2100", Justification = "Explains the fixed production ownership query.")]
    public async Task ProjectedSceneOwnership_CandidateQueryWorkIsIndependentOfSettledHistory()
    {
        var root = CreateRoot();
        try
        {
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            var capture = receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            await SetStageDispositionAsync(db, capture, "Pending", "retry_wait").ConfigureAwait(false);

            using (var explain = SqliteRawCaptureJournal.CreateStageCandidateCommand(db, null, true, true))
            {
                explain.CommandText = "EXPLAIN QUERY PLAN " + explain.CommandText;
                using var rows = await explain.ExecuteReaderAsync().ConfigureAwait(false);
                var plan = new List<string>();
                while (await rows.ReadAsync().ConfigureAwait(false)) plan.Add(rows.GetString(3));
                Console.WriteLine(string.Join(Environment.NewLine, plan));
                Assert.IsTrue(plan.Any(static line => line.Contains("SEARCH w USING INDEX ix_capture_lane_work_backlog", StringComparison.Ordinal)));
                Assert.IsTrue(plan.Any(static line => line.Contains("SEARCH e USING INDEX ix_processing_executions_status", StringComparison.Ordinal)));
                Assert.IsFalse(plan.Any(static line => line.StartsWith("SCAN r", StringComparison.Ordinal)));
            }

            var initial = await MeasureStageCandidateWorkAsync(db, capture).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, StageHistorySql).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, "ANALYZE;").ConfigureAwait(false);
            var grown = await MeasureStageCandidateWorkAsync(db, capture).ConfigureAwait(false);
            Console.WriteLine($"SQLite {db.ServerVersion}: 1 raw row {initial.Instructions} VM instructions, median {initial.Milliseconds:F4} ms. " +
                $"25,001 raw rows {grown.Instructions} VM instructions, median {grown.Milliseconds:F4} ms.");
            Assert.IsLessThanOrEqualTo(initial.Instructions + 16, grown.Instructions);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneOwnership_ExpiryRequestsReconciliationAfterSettlement()
    {
        var root = CreateRoot();
        try
        {
            var key = new string('A', 64);
            var (configuration, _, receipt) = await CommitSceneCaptureAsync(root, key).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            var capture = receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            await SetStageDispositionAsync(db, capture, "Pending", "pending").ConfigureAwait(false);
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
            var policy = new CaptureLanePolicy(options);
            var lane = policy.Definitions.Single(static lane => lane.Name == "standard");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            var store = new SqliteCaptureLaneStore(root, 1, options.Value.CaptureDistribution,
                policy, TimeProvider.System, new NullCaptureLaneFaultInjector(),
                stageOwnershipChanged: lifecycle.RequestReconciliation);
            var wake = lifecycle.WaitForReconciliationRequestAsync(TimeSpan.FromMinutes(5),
                TimeProvider.System, timeout.Token).AsTask();
            Assert.IsFalse(wake.IsCompleted);

            Assert.IsNull(await store.ClaimAsync(lane, "expiry", configuration, timeout.Token).ConfigureAwait(false));
            await wake.ConfigureAwait(false);

            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System));
            await ingress.InitializeAsync(timeout.Token).ConfigureAwait(false);
            Assert.IsFalse((await ingress.GetOwnedStageKeysAsync(timeout.Token).ConfigureAwait(false)).Contains(key));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ProjectedSceneOwnership_IncompleteOrCancelledLookupPreventsDeletion()
    {
        var root = CreateRoot();
        try
        {
            await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
            var state = new RawIngressState(TimeProvider.System);
            using var telemetry = new RawIngressTelemetry(state);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            using var staging = new ProjectedSceneStagingStore(options, lifecycle);
            using var ingress = CreateIngress(root, state);
            await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var path = Path.Combine(root, "staging", "projected-scenes", new string('B', 64) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{}").ConfigureAwait(false);
            using var service = new ProjectedSceneStageReconciliationService(ingress, ingress, staging, state, telemetry,
                TimeProvider.System, lifecycle, NullLogger<ProjectedSceneStageReconciliationService>.Instance);

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await service.ReconcileOnceAsync(new CancellationToken(canceled: true)).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(path));

            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, "UPDATE raw_captures SET manifest_json = X'7B7D';").ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await service.ReconcileOnceAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(path));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Silo startup recovers the full staging directory")]
    [DataRow(false, DisplayName = "Silo staging pressure wakes an idle reconciler")]
    public async Task ProjectedSceneOwnership_SiloReclaimsFullStageDirectory(bool fillBeforeStartup)
    {
        var root = CreateRoot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            using var silo = SiloInfrastructureFixture.OpenStore(root);
            var siloStorage = silo.GetRequiredService<SiloInstalledStorage>();
            await siloStorage.VerifyReadinessAsync(token).ConfigureAwait(false);
            var clock = new ExposureTestTimeProvider(Timestamp(9));
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root, RawIngressReserveBytes = 0 });
            var state = new RawIngressState(clock);
            using var telemetry = new RawIngressTelemetry(state);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            using var store = new ProjectedSceneStagingStore(options, lifecycle);
            using var ingress = new RawCaptureIngress(options, new FixedCapacityProvider(long.MaxValue), state, clock,
                telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(),
                projectedSceneStaging: store, projectedSceneLifecycle: lifecycle,
                silo: siloStorage, siloSettings: silo.GetRequiredService<SiloInstalledSettings>(),
                siloArtifacts: silo.GetRequiredService<SiloArtifactStorage>());
            using var service = new ProjectedSceneStageReconciliationService(ingress, ingress, store, state, telemetry,
                clock, lifecycle, NullLogger<ProjectedSceneStageReconciliationService>.Instance);
            var scene = await ProjectedSceneStagingStoreTests.CreateSceneAsync(clock.GetUtcNow(), 10).ConfigureAwait(false);
            var sceneId = new string('A', 64);
            var pendingKey = 1.ToString("X64", CultureInfo.InvariantCulture);
            var newKey = 129.ToString("X64", CultureInfo.InvariantCulture);
            var stageDirectory = Path.Combine(root, "staging", "projected-scenes");

            if (!fillBeforeStartup)
            {
                await service.StartAsync(token).ConfigureAwait(false);
                await clock.TimerCreated.Task.WaitAsync(token).ConfigureAwait(false);
            }
            try
            {
                for (var i = 1; i <= 128; i++)
                {
                    var key = i.ToString("X64", CultureInfo.InvariantCulture);
                    await store.StageAsync(key, sceneId, scene, token).ConfigureAwait(false);
                    if (key != pendingKey) await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
                }
                Assert.HasCount(128, Directory.GetFiles(stageDirectory, "*.json"));
                await Assert.ThrowsExactlyAsync<IOException>(async () =>
                    await store.StageAsync(newKey, sceneId, scene, token).ConfigureAwait(false)).ConfigureAwait(false);

                if (fillBeforeStartup)
                {
                    await ingress.InitializeAsync(token).ConfigureAwait(false);
                }
                else
                {
                    while (clock.TimersCreated < 2) await Task.Delay(10, token).ConfigureAwait(false);
                    clock.Advance(TimeSpan.FromSeconds(5));
                    while (Directory.GetFiles(stageDirectory, "*.json").Length > 1)
                        await Task.Delay(10, token).ConfigureAwait(false);
                }

                CollectionAssert.AreEqual(new[] { pendingKey + ".json" },
                    Directory.GetFiles(stageDirectory, "*.json").Select(Path.GetFileName).ToArray());
                await store.StageAsync(newKey, sceneId, scene, token).ConfigureAwait(false);
                Assert.IsNotNull(await ingress.AcceptAsync(CreateConfiguration(),
                    CreateSubmission(clock.GetUtcNow().AddSeconds(-5), [9, 8, 7, 6]), token).ConfigureAwait(false));
            }
            finally
            {
                if (!fillBeforeStartup)
                {
                    using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await service.StopAsync(stopping.Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static async Task<(int Instructions, double Milliseconds)> MeasureStageCandidateWorkAsync(SqliteConnection db, string capture)
    {
        var instructions = 0;
        using var query = SqliteRawCaptureJournal.CreateStageCandidateCommand(db, null, true, true);
        using (var warmup = await query.ExecuteReaderAsync().ConfigureAwait(false))
        {
            while (await warmup.ReadAsync().ConfigureAwait(false)) { }
        }
        raw.sqlite3_progress_handler(db.Handle, 1, _ => { instructions++; return 0; }, null);
        try
        {
            using var reader = await query.ExecuteReaderAsync().ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync().ConfigureAwait(false));
            Assert.AreEqual(capture, reader.GetString(0));
            Assert.IsFalse(await reader.ReadAsync().ConfigureAwait(false));
        }
        finally
        {
            raw.sqlite3_progress_handler(db.Handle, 0, null, null);
        }
        var times = new double[21];
        for (var i = 0; i < times.Length; i++)
        {
            var started = Stopwatch.GetTimestamp();
            using var reader = await query.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false)) { }
            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        Array.Sort(times);
        return (instructions, times[times.Length / 2]);
    }

    private static async Task InitializeStageProcessingSchemaAsync(string root)
    {
        using var store = new SqliteCaptureProcessingStore(Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }));
        await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task SetStageDispositionAsync(SqliteConnection db, string capture,
        string? execution, string? lane, string? node = null, string? reason = null)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO processing_graph_revisions(revision_id, graph_name, revision_name, lifecycle,
                definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
                pipeline_json, definition_json, frozen_plan_json, nodes_json, created_unix_ms)
            VALUES ($plan, 'test', 'first', 'Active', $plan, $plan, $plan, X'7B7D', X'7B7D', X'7B7D', X'5B5D', 1);
            INSERT INTO processing_executions(execution_id, execution_class, status, capture_id, primary_artifact_id,
                graph_revision_id, definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
                frozen_plan_json, configuration_json, trigger_kind, priority, payload_bytes,
                accepted_unix_ms, available_unix_ms, deadline_unix_ms, maximum_age_unix_ms, allow_automatic_publication,
                started_unix_ms, failure_reason)
            SELECT capture_id, 'Live', $execution, capture_id, raw_artifact_id, $plan, $plan, $plan, $plan,
                X'7B7D', X'7B7D', 'capture', 0, 4, 1, 1, 2, 2, 1,
                CASE WHEN $reason = 'processing.live-deadline' THEN 1 ELSE NULL END, $reason
            FROM raw_captures WHERE capture_id = $capture AND $execution IS NOT NULL;
            UPDATE capture_lane_work SET state = $lane, failure_reason = $reason
            WHERE lane_name = 'standard' AND $lane IS NOT NULL
              AND raw_capture_row_id = (SELECT raw_capture_row_id FROM raw_captures WHERE capture_id = $capture);
            DELETE FROM capture_lane_work WHERE lane_name = 'standard' AND $lane IS NULL
              AND raw_capture_row_id = (SELECT raw_capture_row_id FROM raw_captures WHERE capture_id = $capture);
            INSERT INTO processing_nodes(capture_id, node_id, required, dependencies_json, recipe_name, output_role,
                output_variant, plan_sha256, status, attempt, completed_unix_ms, outcome)
            SELECT $capture, $alias, 1, '["$raw"]', $recipe, 'Metadata', $variant, $plan, $node, 1, 0, 'Produced'
            WHERE $node IS NOT NULL;
            INSERT INTO centered_exposure_runs(run_id, agent_id, camera_id, snapshot_json, snapshot_sha256, closed_reason)
            SELECT $capture, 'fixture', 'test', X'7B7D', $plan, 'test-finished' WHERE $alias = $prediction;
            INSERT INTO centered_exposure_attempts(attempt_id, run_id, ordinal, capture_id, status)
            SELECT $capture, $capture, 1, $capture, 'observed' WHERE $alias = $prediction;
            """;
        var prediction = node == "PredictionOnly";
        command.Parameters.AddWithValue("$capture", capture);
        command.Parameters.AddWithValue("$plan", new string('a', 64));
        command.Parameters.AddWithValue("$execution", (object?)execution ?? DBNull.Value);
        command.Parameters.AddWithValue("$lane", (object?)lane ?? DBNull.Value);
        command.Parameters.AddWithValue("$node", prediction ? "Completed" : (object?)node ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$recipe", BuiltInProcessingRecipes.ProjectedScene);
        command.Parameters.AddWithValue("$alias", prediction ? ExposureCatalogPredictionProducts.StepAlias.ToUpperInvariant() : "scene");
        command.Parameters.AddWithValue("$prediction", ExposureCatalogPredictionProducts.StepAlias.ToUpperInvariant());
        command.Parameters.AddWithValue("$variant", prediction ? ExposureCatalogPredictionProducts.Variant : "custom-canonical");
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private const string StageHistorySql = """
        CREATE TEMP TABLE history(n INTEGER PRIMARY KEY);
        WITH RECURSIVE rows(n) AS (VALUES(2) UNION ALL SELECT n + 1 FROM rows WHERE n < 25001)
        INSERT INTO history SELECT n FROM rows;
        INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
        SELECT printf('%032x', n), printf('%032x', n + 100000), 'history', n FROM history;
        INSERT INTO raw_captures(capture_id, raw_artifact_id, agent_id, capture_sequence, descriptor_sha256,
            manifest_sha256, payload_sha256, payload_length, payload_relative_path, sidecar_relative_path,
            manifest_json, exposure_started_unix_ms, durable_ingress_unix_ms, committed_unix_ms, state)
        SELECT printf('%032x', n), printf('%032x', n + 100000), 'history', n, printf('%064x', n),
            printf('%064x', n), printf('%064x', n), 4, printf('%d.raw', n), printf('%d.json', n),
            zeroblob(4096), n, n, n, 'committed' FROM history;
        INSERT INTO capture_lane_work(raw_capture_row_id, lane_name, agent_id, capture_sequence, required, ordered,
            state, available_unix_ms, created_unix_ms, updated_unix_ms)
        SELECT raw_capture_row_id, 'standard', agent_id, capture_sequence, 1, 1, 'completed', 1, 1, 1
        FROM raw_captures WHERE agent_id = 'history';
        INSERT INTO processing_executions(execution_id, execution_class, status, capture_id, primary_artifact_id,
            graph_revision_id, definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
            frozen_plan_json, configuration_json, trigger_kind, priority, payload_bytes,
            accepted_unix_ms, available_unix_ms, deadline_unix_ms, maximum_age_unix_ms, allow_automatic_publication)
        SELECT capture_id, 'Live', 'Completed', capture_id, raw_artifact_id,
            replace(hex(zeroblob(32)), '0', 'a'), replace(hex(zeroblob(32)), '0', 'a'), replace(hex(zeroblob(32)), '0', 'a'), replace(hex(zeroblob(32)), '0', 'a'),
            X'7B7D', X'7B7D', 'capture', 0, 4, 1, 1, 2, 2, 1
        FROM raw_captures WHERE agent_id = 'history';
        """;
}
