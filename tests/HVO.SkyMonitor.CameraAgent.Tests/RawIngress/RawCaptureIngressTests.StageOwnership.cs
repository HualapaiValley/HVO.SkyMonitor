using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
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
    [DataRow(null, false, true)]
    [DataRow(null, true, true)]
    [DataRow("projected-scene-stage-v2", false, true)]
    [DataRow(StagedProjectedSceneDocument.CurrentSchemaVersion, false, false)]
    public async Task ProjectedSceneOwnership_KeyedLegacyAdmissionMatchesReopenedJournal(
        string? schema, bool explicitNull, bool expectedOwner)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            var live = new SqliteRawCaptureJournal(path, 1, usesSilo: true);
            await live.InitializeAsync(token).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            await live.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            var key = new string('A', 64);
            var scene = new SceneProvenance(new string('B', 64), "rig-v1", "catalog", "1", new string('C', 64),
                "EquidistantFisheye", "projection-v1", "astronomy-v1", "sensor-v1",
                ProjectedSceneStageSchemaVersion: schema, ProjectedSceneStageKey: key, CatalogId: "test-catalog");
            var manifest = Contracts.ReconstructableCaptureContractTests.CreateManifest(CameraPixelFormat.Mono16,
                2, 2, 4, new byte[8]) with
            { Scene = scene };
            var bytes = CaptureContractJson.Serialize(manifest);
            if (explicitNull)
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
                json["scene"]!["projectedSceneStageSchemaVersion"] = null;
                bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json);
            }
            Assert.IsTrue(CaptureContractJson.ParseManifest(bytes).IsValid);
            var descriptor = manifest.Descriptor;
            var capture = descriptor.Capture;
            await live.RecoverAsync(new RawIngressJournalEntry(capture.AgentId, capture.CaptureSequence, capture.CaptureId,
                descriptor.Artifact.ArtifactId, CaptureContractJson.ComputeDescriptorSha256(descriptor),
                CaptureContractJson.ComputeManifestSha256(bytes), descriptor.Artifact.ChecksumSha256,
                descriptor.Layout.ByteLength, manifest.RelativeArtifactPath, "frames/raw.json", bytes,
                descriptor.Timing.ExposureStartedUtc, descriptor.Timing.DurableIngressUtc), token).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await SetStageDispositionAsync(db, capture.CaptureId.ToString("N"), null, "abandoned").ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarLongAsync(db, "SELECT COUNT(*) FROM processing_executions;").ConfigureAwait(false));
            var reopened = new SqliteRawCaptureJournal(path, 1, usesSilo: true);
            await reopened.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            using var store = new ProjectedSceneStagingStore(Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }));
            var visible = await ProjectedSceneStagingStoreTests.CreateSceneAsync(Timestamp(9), 10).ConfigureAwait(false);
            foreach (var journal in new[] { live, reopened })
            {
                var owned = await journal.ReadOwnedStageKeysAsync(token).ConfigureAwait(false);
                Assert.AreEqual(expectedOwner, owned.Contains(key));
                await store.StageAsync(key, scene.SceneId, visible, token).ConfigureAwait(false);
                await store.Lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
                Assert.AreEqual(expectedOwner ? 0 : 1, (await store.ReconcileAsync(owned, token).ConfigureAwait(false)).Deleted);
                Assert.AreEqual(expectedOwner, await store.ReadAsync(key, token).ConfigureAwait(false) is not null);
            }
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
    [DataRow("X'7B22736368656D6156657273696F6E223A227632222C'")]
    [DataRow("CAST('{\"schemaVersion\":\"v2\",\"descriptor\":{}}' AS BLOB)")]
    [DataRow("CAST(CAST(manifest_json AS TEXT) || ' ' AS BLOB)")]
    public async Task ProjectedSceneOwnership_StartupInventoryRetainsMalformedTerminalManifest(string manifestSql)
    {
        var root = CreateRoot();
        try
        {
            var (_, _, receipt) = await CommitSceneCaptureAsync(root, new string('A', 64)).ConfigureAwait(false);
            await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
            using var db = await OpenJournalAsync(root).ConfigureAwait(false);
            await SetStageDispositionAsync(db, receipt.Manifest.Descriptor.Capture.CaptureId.ToString("N"),
                "Expired", "abandoned", reason: "processing.live-maximum-age").ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, $"UPDATE raw_captures SET manifest_json = {manifestSql};").ConfigureAwait(false);
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1, usesSilo: true);
            await journal.InitializeStageExceptionsAsync(CancellationToken.None).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.ReadOwnedStageKeysAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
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

            var initial = await MeasureStageCandidateWorkAsync(db, capture).ConfigureAwait(false);
            await PopulateStageHistoryAsync(db, receipt.Manifest, 25_000, expired: false).ConfigureAwait(false);
            await ExecuteTestSqlAsync(db, "ANALYZE;").ConfigureAwait(false);
            var grown = await MeasureStageCandidateWorkAsync(db, capture).ConfigureAwait(false);

            using (var explain = SqliteRawCaptureJournal.CreateStageCandidateCommand(db, null, true, true))
            {
                explain.CommandText = "EXPLAIN QUERY PLAN " + explain.CommandText;
                var plan = await PrintPlanAsync("Recurring candidates after ANALYZE", explain).ConfigureAwait(false);
                Assert.IsTrue(plan.Any(static line => line.Contains("SEARCH w USING INDEX ix_capture_lane_work_backlog", StringComparison.Ordinal)));
                Assert.IsTrue(plan.Any(static line => line.Contains("SEARCH e USING INDEX ix_processing_executions_status", StringComparison.Ordinal)));
                Assert.IsFalse(plan.Any(static line => line.StartsWith("SCAN r", StringComparison.Ordinal)));
            }

            Console.WriteLine($"SQLite {db.ServerVersion}: 1 raw row {initial.Instructions} VM instructions, median {initial.Milliseconds:F4} ms. " +
                $"25,001 raw rows {grown.Instructions} VM instructions, median {grown.Milliseconds:F4} ms.");
            Assert.AreEqual(initial.Instructions, grown.Instructions);
            await MeasurePopulatedSiloStartupAsync(root, db, receipt.Manifest).ConfigureAwait(false);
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProjectedSceneOwnership_SiloStartupPreservesRecoverableRawEvidence(bool writeOff)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var key = new string('E', 64);
            var virtualSky = CreateConfiguration() with { Module = new CameraModuleDescriptor("VirtualSky") };
            var (configuration, submission, receipt) = await CommitSceneCaptureAsync(root, key, configuration: virtualSky).ConfigureAwait(false);
            var payloadPath = receipt.StoredFrame.AbsolutePath;
            var exactPayload = await File.ReadAllBytesAsync(payloadPath, token).ConfigureAwait(false);
            using var silo = SiloInfrastructureFixture.OpenStore(root);
            await silo.GetRequiredService<SiloInstalledStorage>().VerifyReadinessAsync(token).ConfigureAwait(false);
            using (var db = await OpenJournalAsync(root).ConfigureAwait(false))
            {
                await ExecuteTestSqlAsync(db, """
                    INSERT OR IGNORE INTO silo_raw_admissions(raw_capture_row_id, staged_bytes)
                    SELECT raw_capture_row_id, payload_length + length(manifest_json) FROM raw_captures;
                    """).ConfigureAwait(false);
            }

            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
            using var store = new ProjectedSceneStagingStore(options);
            var scene = await ProjectedSceneCaptureProcessingStepTests.CreateSceneAsync(utc: Timestamp(9)).ConfigureAwait(false);
            await store.StageAsync(key, receipt.Manifest.Scene!.SceneId, scene, token).ConfigureAwait(false);
            await store.Lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
            File.Delete(payloadPath);

            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System),
                projectedSceneStaging: store, siloProvider: silo);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await ingress.InitializeAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
            using var journal = await OpenJournalAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarLongAsync(journal, """
                SELECT COUNT(*) FROM raw_captures r JOIN capture_lane_work w USING (raw_capture_row_id)
                WHERE r.state = 'missing_evidence' AND w.lane_name = 'standard' AND w.state = 'pending';
                """).ConfigureAwait(false));
            Assert.IsNotNull(await store.ReadAsync(key, token).ConfigureAwait(false));
            Assert.IsTrue(File.Exists(Path.Combine(root, "journal", "projected-scene-stage.cursor")));

            var page = await ingress.ReadEvidencePageAsync(10, null, token).ConfigureAwait(false);
            var target = page.Items.Single().Target;
            if (writeOff)
            {
                await ingress.ReleaseEvidenceAsync(target, RawEvidenceReleaseAction.WriteOff, "write-off", "test",
                    "irrecoverable-evidence", token).ConfigureAwait(false);
                Assert.IsFalse((await ingress.GetOwnedStageKeysAsync(token).ConfigureAwait(false)).Contains(key));
                await ingress.InitializeAsync(token).ConfigureAwait(false);
                Assert.IsNull(await store.ReadAsync(key, token).ConfigureAwait(false));
                return;
            }

            await File.WriteAllBytesAsync(payloadPath, exactPayload, token).ConfigureAwait(false);
            await ingress.ReleaseEvidenceAsync(target, RawEvidenceReleaseAction.Revalidate, "restore", "test",
                "evidence-restored", token).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarLongAsync(journal, """
                SELECT COUNT(*) FROM raw_captures r JOIN capture_lane_work w USING (raw_capture_row_id)
                WHERE r.state = 'committed' AND w.lane_name = 'standard' AND w.state = 'pending';
                """).ConfigureAwait(false));

            var step = new ProjectedSceneCaptureProcessingStep(
                new CaptureProcessingStepMetadata("projected-scene", "ProjectedScene", 0),
                new ProjectedSceneCaptureProcessingStepOptions(), store, store,
                new CameraAgentRecipeExecutionAdapter(new ProcessingRecipeExecutor()));
            var context = new CaptureProcessingContext(configuration, submission, receipt);
            await step.ProcessAsync(context, token).ConfigureAwait(false);
            var outcome = context.ProcessingOutcomes.Single();
            Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, $"{outcome.ReasonCode}: {outcome.Field}");
            var product = ProjectedSceneJson.Parse(context.ProcessingProducts.Single().Payload);
            Assert.AreEqual(ProjectedSceneKind.VirtualRenderAuthoritative, product.Scene?.Kind);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task ProjectedSceneOwnership_SiloReclaimsFullStageDirectory(bool fillBeforeStartup, bool expiredOwners)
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
            if (expiredOwners)
            {
                // Seed valid retained raw rows through the raw manifest contract, with actual Live and lane
                // dispositions matching the production leak. No pending Silo raw intents back these terminal rows.
                var (_, _, template) = await CommitSceneCaptureAsync(root, new string('B', 64)).ConfigureAwait(false);
                await InitializeStageProcessingSchemaAsync(root).ConfigureAwait(false);
                using var db = await OpenJournalAsync(root).ConfigureAwait(false);
                await SetStageDispositionAsync(db, template.Manifest.Descriptor.Capture.CaptureId.ToString("N"),
                    "Expired", "abandoned", reason: "processing.live-maximum-age").ConfigureAwait(false);
                await PopulateStageHistoryAsync(db, template.Manifest, 128, expired: true).ConfigureAwait(false);
            }
            using var service = new ProjectedSceneStageReconciliationService(ingress, ingress, store, state, telemetry,
                clock, lifecycle, NullLogger<ProjectedSceneStageReconciliationService>.Instance);
            var scene = await ProjectedSceneStagingStoreTests.CreateSceneAsync(clock.GetUtcNow(), 10).ConfigureAwait(false);
            var sceneId = new string(expiredOwners ? 'B' : 'A', 64);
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
                    if (expiredOwners || key != pendingKey) await lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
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
                    while (Directory.GetFiles(stageDirectory, "*.json").Length > (expiredOwners ? 0 : 1))
                        await Task.Delay(10, token).ConfigureAwait(false);
                }

                CollectionAssert.AreEqual(expiredOwners ? Array.Empty<string>() : new[] { pendingKey + ".json" },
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

    private static async Task PopulateStageHistoryAsync(SqliteConnection db, ArtifactManifestV2 template, int count, bool expired)
    {
        var transaction = (SqliteTransaction)await db.BeginTransactionAsync().ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
            VALUES ($capture, $artifact, 'history', $sequence);
            INSERT INTO raw_captures(capture_id, raw_artifact_id, agent_id, capture_sequence, descriptor_sha256,
                manifest_sha256, payload_sha256, payload_length, payload_relative_path, sidecar_relative_path,
                manifest_json, exposure_started_unix_ms, durable_ingress_unix_ms, committed_unix_ms, state)
            VALUES ($capture, $artifact, 'history', $sequence, $descriptor,
                $hash, $payloadHash, 4, $path, $sidecar, $json, $exposed, $ingress, $ingress, 'committed');
            """;
        var captureId = command.Parameters.Add("$capture", SqliteType.Text);
        var artifactId = command.Parameters.Add("$artifact", SqliteType.Text);
        var sequence = command.Parameters.Add("$sequence", SqliteType.Integer);
        var descriptor = command.Parameters.Add("$descriptor", SqliteType.Text);
        var hash = command.Parameters.Add("$hash", SqliteType.Text);
        var path = command.Parameters.Add("$path", SqliteType.Text);
        var sidecar = command.Parameters.Add("$sidecar", SqliteType.Text);
        var json = command.Parameters.Add("$json", SqliteType.Blob);
        command.Parameters.AddWithValue("$payloadHash", template.Descriptor.Artifact.ChecksumSha256);
        command.Parameters.AddWithValue("$exposed", template.Descriptor.Timing.ExposureStartedUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$ingress", template.Descriptor.Timing.DurableIngressUtc.ToUnixTimeMilliseconds());
        for (var i = 1; i <= count; i++)
        {
            var capture = new Guid(i, 0, 0, new byte[8]);
            var artifact = new Guid(i, 1, 0, new byte[8]);
            var paths = RawIngressFileStore.GetPaths(Path.GetTempPath(), artifact);
            var manifest = template with
            {
                RelativeArtifactPath = paths.PayloadRelativePath,
                Descriptor = template.Descriptor with
                {
                    Capture = template.Descriptor.Capture with { AgentId = "history", CaptureSequence = i, CaptureId = capture },
                    Artifact = template.Descriptor.Artifact with { ArtifactId = artifact }
                },
                Scene = template.Scene! with
                {
                    ProjectedSceneStageKey = i.ToString("X64", CultureInfo.InvariantCulture),
                    ProjectedSceneStageSchemaVersion = !expired && i == 1
                        ? "projected-scene-stage-v2" : StagedProjectedSceneDocument.CurrentSchemaVersion
                }
            };
            var bytes = CaptureContractJson.Serialize(manifest);
            captureId.Value = capture.ToString("N");
            artifactId.Value = artifact.ToString("N");
            sequence.Value = i;
            descriptor.Value = manifest.IdempotencyKey;
            hash.Value = CaptureContractJson.ComputeManifestSha256(bytes);
            path.Value = paths.PayloadRelativePath;
            sidecar.Value = paths.SidecarRelativePath;
            json.Value = bytes;
            if (i == 1) Assert.IsTrue(CaptureContractJson.ParseManifest(bytes).IsValid);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        command.CommandText = """
            INSERT INTO capture_lane_work(raw_capture_row_id, lane_name, agent_id, capture_sequence, required, ordered,
                state, available_unix_ms, created_unix_ms, updated_unix_ms)
            SELECT raw_capture_row_id, 'standard', agent_id, capture_sequence, 1, 1, $lane, 1, 1, 1
            FROM raw_captures WHERE agent_id = 'history' AND ($expired OR capture_sequence <> 2);
            INSERT INTO processing_executions(execution_id, execution_class, status, capture_id, primary_artifact_id,
                graph_revision_id, definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
                frozen_plan_json, configuration_json, trigger_kind, priority, payload_bytes,
                accepted_unix_ms, available_unix_ms, deadline_unix_ms, maximum_age_unix_ms, allow_automatic_publication,
                failure_reason)
            SELECT capture_id, 'Live', $status, capture_id, raw_artifact_id, $plan, $plan, $plan, $plan,
                X'7B7D', X'7B7D', 'capture', 0, 4, 1, 1, 2, 2, 1, $reason
            FROM raw_captures WHERE agent_id = 'history' AND ($expired OR capture_sequence <> 2);
            """;
        command.Parameters.AddWithValue("$expired", expired);
        command.Parameters.AddWithValue("$lane", expired ? "abandoned" : "completed");
        command.Parameters.AddWithValue("$status", expired ? "Expired" : "Completed");
        command.Parameters.AddWithValue("$reason", expired ? "processing.live-maximum-age" : DBNull.Value);
        command.Parameters.AddWithValue("$plan", new string('a', 64));
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    [SuppressMessage("Security", "CA2100", Justification = "Explains fixed production queries.")]
    private static async Task MeasurePopulatedSiloStartupAsync(string root, SqliteConnection db, ArtifactManifestV2 manifest)
    {
        using (var inventory = SqliteRawCaptureJournal.CreateStageExceptionInventoryCommand(db, null, true))
        {
            using var rows = await inventory.ExecuteReaderAsync().ConfigureAwait(false);
            var count = 0;
            while (await rows.ReadAsync().ConfigureAwait(false)) count++;
            Assert.AreEqual(2, count, "Only the future schema and missing-consumer rows should reach the C# inventory.");
        }

        using var inventoryPlan = SqliteRawCaptureJournal.CreateStageExceptionInventoryCommand(db, null, true);
        inventoryPlan.CommandText = "EXPLAIN QUERY PLAN " + inventoryPlan.CommandText;
        await PrintPlanAsync("Startup inventory", inventoryPlan).ConfigureAwait(false);
        using var exceptionPlan = SqliteRawCaptureJournal.CreateStageExceptionLookupCommand(db, null, true, true);
        exceptionPlan.Parameters.AddWithValue("$exceptions", "[]");
        exceptionPlan.CommandText = "EXPLAIN QUERY PLAN " + exceptionPlan.CommandText;
        var plan = await PrintPlanAsync("Batched exceptions", exceptionPlan).ConfigureAwait(false);
        Assert.IsTrue(plan.Any(static line => line.Contains("SEARCH r USING INDEX", StringComparison.Ordinal)));
        Assert.IsFalse(plan.Any(static line => line.StartsWith("SCAN r", StringComparison.Ordinal)));

        using var silo = SiloInfrastructureFixture.OpenStore(root);
        var token = CancellationToken.None;
        await silo.GetRequiredService<SiloInstalledStorage>().VerifyReadinessAsync(token).ConfigureAwait(false);
        var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
        using var store = new ProjectedSceneStagingStore(options);
        var activeKey = manifest.Scene!.ProjectedSceneStageKey!;
        var futureKey = 1.ToString("X64", CultureInfo.InvariantCulture);
        var legacyKey = 2.ToString("X64", CultureInfo.InvariantCulture);
        var orphanKey = 3.ToString("X64", CultureInfo.InvariantCulture);
        var scene = await ProjectedSceneStagingStoreTests.CreateSceneAsync(Timestamp(9), 10).ConfigureAwait(false);
        foreach (var key in new[] { activeKey, futureKey, legacyKey })
        {
            await store.StageAsync(key, manifest.Scene.SceneId, scene, token).ConfigureAwait(false);
            await store.Lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
        }

        var inventoryTimes = new double[5];
        var startupTimes = new double[5];
        for (var i = -1; i < startupTimes.Length; i++)
        {
            await store.StageAsync(orphanKey, manifest.Scene.SceneId, scene, token).ConfigureAwait(false);
            await store.Lifecycle.ResolvePendingAsync(orphanKey).ConfigureAwait(false);
            using var restarted = CreateIngress(root, new RawIngressState(TimeProvider.System),
                projectedSceneStaging: store, siloProvider: silo);
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1, usesSilo: true);
            var started = Stopwatch.GetTimestamp();
            await journal.InitializeStageExceptionsAsync(token).ConfigureAwait(false);
            var inventoryTime = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            started = Stopwatch.GetTimestamp();
            await restarted.InitializeAsync(token).ConfigureAwait(false);
            var startupTime = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (i >= 0)
            {
                inventoryTimes[i] = inventoryTime;
                startupTimes[i] = startupTime;
            }
            Assert.IsNull(await store.ReadAsync(orphanKey, token).ConfigureAwait(false));
            foreach (var key in new[] { activeKey, futureKey, legacyKey })
                Assert.IsNotNull(await store.ReadAsync(key, token).ConfigureAwait(false));
        }

        Array.Sort(inventoryTimes);
        Array.Sort(startupTimes);
        var averageBytes = await ScalarLongAsync(db, "SELECT CAST(avg(length(manifest_json)) AS INTEGER) FROM raw_captures;")
            .ConfigureAwait(false);
        Console.WriteLine($"SQLite {db.ServerVersion}: 25,001 retained rows, average manifest {averageBytes} bytes, 2 historical exceptions, 1 active capture. " +
            $"Five warm runs: inventory median {inventoryTimes[2]:F2} ms, end-to-end Silo startup median {startupTimes[2]:F2} ms.");
    }

    private static async Task<List<string>> PrintPlanAsync(string name, SqliteCommand explain)
    {
        using var rows = await explain.ExecuteReaderAsync().ConfigureAwait(false);
        var plan = new List<string>();
        while (await rows.ReadAsync().ConfigureAwait(false)) plan.Add(rows.GetString(3));
        Console.WriteLine(name + Environment.NewLine + string.Join(Environment.NewLine, plan));
        return plan;
    }
}
