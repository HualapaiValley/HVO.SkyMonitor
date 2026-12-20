using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Gallery;

public sealed partial class SqliteCameraAgentGalleryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SchemaOneUpgradeKeepsGalleryReadsBoundedOnWideHistory()
    {
        using var fixture = await GalleryFixture.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var first = await fixture.AddRawAsync(Utc(1), "Physical", null).ConfigureAwait(false);
        var preview = await fixture.AddProcessingOutputAsync(first, "preview", DurableProcessingNodeStatus.Completed)
            .ConfigureAwait(false);
        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP INDEX ix_processing_executions_recent;
            DROP INDEX ix_processing_executions_recent_by_class;
            DROP INDEX ix_processing_executions_normalization_plans;
            DROP INDEX ix_processing_outputs_retention_order;
            DROP INDEX ix_processing_outputs_unavailable_state;
            DROP INDEX ix_processing_outputs_scene_lineage;
            DROP INDEX ix_processing_outputs_scene_consumers;
            UPDATE capture_lane_work SET state = 'completed' WHERE lane_name = 'standard';
            CREATE TEMP TABLE history(n INTEGER PRIMARY KEY);
            WITH RECURSIVE captures(n) AS (VALUES(2) UNION ALL SELECT n + 1 FROM captures WHERE n < 4001)
            INSERT INTO history SELECT n FROM captures;
            INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
            SELECT printf('%032x', n), printf('%032x', n + 10000), $agent, n FROM history;
            UPDATE raw_capture_sequences SET last_sequence = 4001 WHERE agent_id = $agent;
            INSERT INTO raw_captures(capture_id, raw_artifact_id, agent_id, capture_sequence,
                descriptor_sha256, manifest_sha256, payload_sha256, payload_length, payload_relative_path,
                sidecar_relative_path, manifest_json, exposure_started_unix_ms, durable_ingress_unix_ms,
                committed_unix_ms, state)
            SELECT printf('%032x', n), printf('%032x', n + 10000), $agent, n,
                printf('%064x', n), printf('%064x', n), printf('%064x', n), 8,
                printf('history/%d.bin', n), printf('history/%d.json', n),
                CAST(json_object('manifest', printf('%07000d', n)) AS BLOB), n, n, n, 'committed'
            FROM history;
            INSERT INTO processing_graph_revisions(revision_id, graph_name, revision_name, lifecycle,
                definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
                pipeline_json, definition_json, frozen_plan_json, nodes_json, created_unix_ms)
            VALUES (printf('%064x', 1), 'test', 'first', 'Active', printf('%064x', 1), printf('%064x', 1),
                printf('%064x', 1), X'7B7D', X'7B7D', X'7B7D', X'5B5D', 1);
            INSERT INTO processing_executions(execution_id, execution_class, status, capture_id, primary_artifact_id,
                graph_revision_id, definition_identity_sha256, shared_plan_identity_sha256, local_plan_identity_sha256,
                frozen_plan_json, configuration_json, trigger_kind, priority, payload_bytes,
                accepted_unix_ms, available_unix_ms, deadline_unix_ms, maximum_age_unix_ms, allow_automatic_publication)
            SELECT printf('%032x', n), 'Live', 'Completed', printf('%032x', n), printf('%032x', n + 10000),
                printf('%064x', 1), printf('%064x', 1), printf('%064x', 1), printf('%064x', 1),
                CAST(json_object('plan', printf('%040000d', n)) AS BLOB),
                CAST(json_object('configuration', printf('%08000d', n)) AS BLOB), 'capture', 0, 8, n, n, n, n, 1
            FROM history;
            INSERT INTO processing_outputs(output_identity_sha256, capture_id, agent_id, node_id, artifact_id,
                role, variant, payload_relative_path, sidecar_relative_path, descriptor_json, recipe_identity_sha256,
                algorithms_json, compatibility_json, total_integration_ticks, capture_sequence, committed_unix_ms,
                availability_state)
            SELECT printf('%064x', n), printf('%032x', n), $agent, $preview_node, printf('%032x', n + 20000),
                'Preview', 'preview', printf('history/%d.jpg', n), printf('history/%d.preview.json', n),
                CAST(json_object('descriptor', printf('%05500d', n)) AS BLOB), printf('%064x', n),
                X'5B5D', X'7B7D', 0, n, n, CASE n WHEN 2 THEN 'Missing' WHEN 3 THEN 'Quarantined' ELSE 'Available' END
            FROM history;
            """;
        command.Parameters.AddWithValue("$agent", first.Descriptor.Capture.AgentId);
        command.Parameters.AddWithValue("$preview_node", preview.Artifact.SourceId);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        var id = first.Descriptor.Capture.CaptureId;
        using var restarted = fixture.OpenRestartedGallery();
        var result = await restarted.Gallery.GetCaptureAsync(id, token).ConfigureAwait(false);
        Assert.IsNotNull(result?.Detail);
        Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
        Assert.AreEqual("Unpinned", result.Detail.ArtifactStates.Single(state => state.ArtifactId == preview.Artifact.ArtifactId).RetentionState);

        using (var inventory = connection.CreateCommand())
        {
            inventory.CommandText = "EXPLAIN QUERY PLAN " + SqliteCaptureProcessingStore.AvailabilityInventorySql;
            await AssertPlanAsync(inventory, "USING COVERING INDEX ix_processing_outputs_unavailable_state", token).ConfigureAwait(false);
            inventory.CommandText = SqliteCaptureProcessingStore.AvailabilityInventorySql;
            using var counts = await inventory.ExecuteReaderAsync(token).ConfigureAwait(false);
            Assert.IsTrue(await counts.ReadAsync(token).ConfigureAwait(false));
            Assert.AreEqual(1L, counts.GetInt64(0));
            Assert.AreEqual(1L, counts.GetInt64(1));
        }

        using (var retention = connection.CreateCommand())
        {
            retention.CommandText = """
                CREATE TEMP TABLE temp_live_output_window_candidates(artifact_id TEXT PRIMARY KEY) WITHOUT ROWID;
                """;
            await retention.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            retention.CommandText = "EXPLAIN QUERY PLAN " + SqliteCaptureProcessingStore.GalleryRetentionStatesSql;
            retention.Parameters.AddWithValue("$capture_id", id.ToString("N"));
            retention.Parameters.AddWithValue("$retention_offset", 99);
            await AssertPlanAsync(retention, "SEARCH newer USING COVERING INDEX ix_processing_outputs_retention_order", token)
                .ConfigureAwait(false);
        }

        var latest = await restarted.Gallery.GetPageAsync(new(PageSize: 12), token).ConfigureAwait(false);
        Assert.AreEqual(4001L, latest.Items[0].CaptureSequence);
        Assert.IsNotNull(latest.NextCursor);
        var next = await restarted.Gallery.GetPageAsync(new(PageSize: 12, Cursor: latest.NextCursor), token)
            .ConfigureAwait(false);
        Assert.AreEqual(3989L, next.Items[0].CaptureSequence);
        Assert.IsNotNull(await restarted.Gallery.GetCaptureAsync(id, token).ConfigureAwait(false));

        await ExplainAsync(connection, SqliteCaptureProcessingStore.RecentExecutionsSql,
            "SCAN processing_executions USING INDEX ix_processing_executions_recent", token, ("$limit", 12)).ConfigureAwait(false);
        await ExplainAsync(connection, SqliteCaptureProcessingStore.RecentExecutionsByClassSql,
            "ix_processing_executions_recent_by_class (execution_class=?)", token, ("$class", "Live"), ("$limit", 12))
            .ConfigureAwait(false);
        await ExplainAsync(connection, SqliteCaptureProcessingStore.LaneHealthSql, "(lane_name=? AND state=?)", token,
            ("$storage_skip_since", 0), ("$storage_mismatch_reason", "test"), ("$scene_unavailable_reason", "test"))
            .ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PolicyExpiryAndSceneHoldPlansSeekRequestedSiloMembers()
    {
        using var fixture = await GalleryFixture.CreateAsync(withSilo: true).ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var raw = await fixture.AddRawAsync(Utc(1), "Physical", null).ConfigureAwait(false);
        var preview = await fixture.AddProcessingOutputAsync(raw, "preview", DurableProcessingNodeStatus.Completed)
            .ConfigureAwait(false);
        await fixture.ExpireSiloArtifactsAsync(raw.Descriptor.Artifact.ArtifactId, preview.Artifact.ArtifactId)
            .ConfigureAwait(false);
        var storage = fixture.SiloServices.GetRequiredService<SiloInstalledStorage>();
        using var catalog = await storage.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        using (var seed = catalog.CreateCommand())
        {
            seed.CommandText = """
                WITH RECURSIVE history(n) AS (VALUES(1) UNION ALL SELECT n + 1 FROM history WHERE n < 4000)
                INSERT INTO roles(kind,id,revision,sha256,length,facts_sha256,generation,sequence,record_index,disposition)
                SELECT 'member', printf('%032x', n), 'payload', printf('%064x', n), 8, printf('%064x', n), 1, n, 0, 'available'
                FROM history;
                INSERT INTO locators(kind,id,revision,store_id,bucket,key,version_id,source,generation,sequence,record_index,
                      eligible,copy_state,entered_generation,entered_sequence,entered_index)
                SELECT kind,id,revision,'test','bucket',id,'1','named',1,sequence,0,1,'active',1,sequence,0
                FROM roles WHERE revision = 'payload';
                """;
            await seed.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var previewId = preview.Artifact.ArtifactId;
        var detail = await fixture.Gallery.GetCaptureAsync(raw.Descriptor.Capture.CaptureId, token).ConfigureAwait(false);
        Assert.AreEqual("Expired", detail!.Artifacts.Single(artifact => artifact.ArtifactId == previewId).Availability);

        await ExplainAsync(catalog, SiloCatalogIndex.PolicyExpiredArtifactsSql, "SEARCH r USING INDEX sqlite_autoindex_roles_1 (kind=? AND id=?)",
            token, ("$artifacts", JsonSerializer.Serialize(new[] { previewId })), ("$raw", SiloArtifactStorage.RawEvidenceRevision),
            ("$product", SiloArtifactStorage.ProductEvidenceRevision)).ConfigureAwait(false);
        await AssertScenePlanAsync().ConfigureAwait(false);

        // With statistics for a high-fanout compute dependency, SQLite can drive the subquery
        // from publication members if just the dependency-to-member join can be reordered.
        using (var seed = catalog.CreateCommand())
        {
            seed.CommandText = """
                WITH RECURSIVE history(n) AS (VALUES(1) UNION ALL SELECT n + 1 FROM history WHERE n < 4000)
                INSERT INTO dependencies
                SELECT printf('history-%d', n), '1', 0, CASE WHEN n % 2 = 0 THEN $raw ELSE 'other-raw' END,
                       '1', printf('%064x', n), 'compute', 1 FROM history;
                INSERT INTO publication_members(group_id, revision_id, ordinal, artifact_id, artifact_revision,
                    sha256, length, facts_sha256, required, store_id, bucket, key, version_id)
                SELECT printf('history-%d', sequence), '1', 0, id, revision, sha256, length,
                       facts_sha256, 1, 'test', 'bucket', id, '1' FROM roles
                WHERE revision = 'payload' AND sequence <= 100;
                ANALYZE dependencies;
                ANALYZE publication_members;
                """;
            seed.Parameters.AddWithValue("$raw", raw.Descriptor.Artifact.ArtifactId.ToString("D"));
            await seed.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await AssertScenePlanAsync().ConfigureAwait(false);

        Task AssertScenePlanAsync() => ExplainAsync(catalog, SiloCatalogIndex.SceneRetentionHoldsSql,
            ["SEARCH r USING INDEX sqlite_autoindex_roles_1 (kind=? AND id=?)",
             "SEARCH d USING INDEX dependencies_artifact (artifact_id=?)"], token,
            ("$scenes", JsonSerializer.Serialize(new[] { new { id = previewId, raw = raw.Descriptor.Artifact.ArtifactId,
                known = true, consumers = new[] { Guid.Empty } } })), ("$unknown", 0));
    }

    [TestMethod]
    public async Task PublishedGalleryEvidenceAndPreviewReadWhileSiloStagesFollowingCapture()
    {
        using var fixture = await GalleryFixture.CreateAsync(withSilo: true).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var raw = await fixture.AddRawAsync(Utc(7), "Physical", null, rawMediaType: "application/x-skymonitor-mono16")
            .ConfigureAwait(false);
        await fixture.PublishRawForPreviewAsync(raw, token).ConfigureAwait(false);
        await fixture.AddCloudAssessmentAsync(raw, CreateCloudAssessment(raw, CloudAssessmentStatus.Quantified, true))
            .ConfigureAwait(false);
        using var artifacts = fixture.OpenArtifactService();
        var services = fixture.SiloServices;
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        var silo = services.GetRequiredService<SiloArtifactStorage>();
        var clock = services.GetRequiredService<TimeProvider>();
        var lifecycle = StorageLifecycleLock.ForRoot(fixture.Root);

        var next = await fixture.AddRawAsync(Utc(8), "Physical", null).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        byte[] payload = [8, 7, 6, 5];
        var member = SiloArtifactStorage.Member(next.Descriptor.Artifact.ArtifactId, "test", "staged-capture",
            SiloRetentionClass.Full, "application/octet-stream", payload.Length, SiloHash.Sha256(payload));
        var draft = new SiloGroupDraft("gallery-test", "following-capture", "1", now, now.AddSeconds(-1), now,
            [member], [], new([]));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await lifecycle.WaitSharedAsync("capture-storage", null, token).ConfigureAwait(false);
        var staging = silo.PublishAsync(draft, async (_, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return await SiloArtifactStorage.OpenMemoryAsync(payload, ct).ConfigureAwait(false);
        }, token).AsTask();
        try
        {
            await entered.Task.WaitAsync(token).ConfigureAwait(false);
            var exclusive = await lifecycle.WaitAsync(0, token).ConfigureAwait(false);
            if (exclusive) lifecycle.Release();
            Assert.IsFalse(exclusive, "Retention must not fence during the active capture publication lease.");

            var detail = await fixture.Gallery.GetCaptureAsync(raw.Descriptor.Capture.CaptureId, token).ConfigureAwait(false);
            Assert.AreEqual("Available", detail!.Detail!.CloudAssessment.Availability);
            Assert.IsTrue(detail.Detail.CloudAssessment.MaskPresent);
            var preview = await artifacts.GetPreviewAsync(raw.Descriptor.Artifact.ArtifactId, token).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentArtifactReadStatus.Found, preview.Status);
            Assert.IsFalse(preview.Content.IsEmpty);
            Assert.AreEqual(2, preview.Width);
            Assert.AreEqual(2, preview.Height);
            Assert.IsFalse(staging.IsCompleted, "Both reads must finish before any of the following capture's payload is staged.");
            var following = await fixture.AddRawAsync(Utc(9), "Physical", null).ConfigureAwait(false);
            Assert.AreEqual(3L, following.Descriptor.Capture.CaptureSequence);
        }
        finally
        {
            release.TrySetResult();
            try { await staging.ConfigureAwait(false); }
            finally { lifecycle.ReleaseShared(); }
        }

        var retention = SiloRetentionTests.OpenForFixture(storage, services.GetRequiredService<SiloTestStore>(), clock);
        await retention.SetPolicyAsync(new(false, [new("staged-capture", TimeSpan.Zero, false, true)]), token).ConfigureAwait(false);
        var target = await SiloInfrastructureFixture.ReadLocalLocatorAsync(services, next.Descriptor.Artifact.ArtifactId, "test", token)
            .ConfigureAwait(false);
        // A read overlaps planning. After its shared lease drains, retention can take the real exclusive fence.
        var planning = true;
        var result = await retention.SweepAsync(true, async ct =>
        {
            if (planning)
            {
                planning = false;
                Assert.IsNotNull(await fixture.Gallery.GetCaptureAsync(raw.Descriptor.Capture.CaptureId, ct).ConfigureAwait(false));
            }
            return [];
        }, null, token, select: locator => locator == target, storageLifecycle: lifecycle).ConfigureAwait(false);
        Assert.AreEqual("deleted", result);
        Assert.AreEqual(CameraAgentArtifactReadStatus.Found,
            (await artifacts.GetPreviewAsync(raw.Descriptor.Artifact.ArtifactId, token).ConfigureAwait(false)).Status);
    }

    [TestMethod]
    public async Task SchemaOneAdmitsEquivalentSingleLineIndexInRuntimeAndInstaller()
    {
        using var fixture = await GalleryFixture.CreateAsync().ConfigureAwait(false);
        await fixture.ExecuteAsync("""
            DROP INDEX ix_processing_executions_recent;
            CREATE INDEX ix_processing_executions_recent ON processing_executions(accepted_unix_ms DESC, execution_id DESC);
            """).ConfigureAwait(false);
        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
        await SqliteRawCaptureJournal.ValidateCanonicalSchemaDefinitionsAsync(connection, null, TestContext.CancellationToken)
            .ConfigureAwait(false);
        using var restarted = fixture.OpenRestartedGallery();
        Assert.IsEmpty((await restarted.Gallery.GetPageAsync(new(PageSize: 1), TestContext.CancellationToken)
            .ConfigureAwait(false)).Items);
    }

    [TestMethod]
    public void NormalizationIndexUsesTheQuotedPlanMemberBytes()
    {
        var member = Convert.ToHexString(Encoding.UTF8.GetBytes("\"" + SqliteCaptureProcessingStore.NormalizationPlansMember + "\""));
        Assert.IsTrue(string.Equals(ProcessingReadIndexSchema.HasNormalizationPlansSql, $"instr(frozen_plan_json, X'{member}') > 0", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RollbackReversesIndexesAndPreservesPostUpgradeRawProcessingAndSiloEvidence()
    {
        using var fixture = await GalleryFixture.CreateAsync(withSilo: true).ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        await fixture.AddRawAsync(Utc(1), "Physical", null).ConfigureAwait(false);
        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        await RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(connection, token).ConfigureAwait(false);
        Assert.IsFalse(RawIngressBaselineSchema.HasReadPerformanceIndexNames(connection));
        Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection, allowReadPerformanceIndexes: false));
        Assert.IsTrue(RawIngressBaselineSchema.HasBeta6ProcessingSchema(connection));

        using var upgraded = fixture.OpenRestartedGallery();
        await upgraded.Gallery.GetPageAsync(new(PageSize: 1), token).ConfigureAwait(false);
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name IN (SELECT value FROM json_each($names));";
            count.Parameters.AddWithValue("$names", JsonSerializer.Serialize(ProcessingReadIndexSchema.Indexes.Select(index => index.Name)));
            Assert.AreEqual(7L, await count.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
        Assert.IsFalse(RawIngressBaselineSchema.IsCanonical(connection, allowReadPerformanceIndexes: false));

        var raw = await fixture.AddRawAsync(Utc(2), "Physical", null).ConfigureAwait(false);
        await fixture.PublishRawForPreviewAsync(raw, token).ConfigureAwait(false);
        var assessment = CreateCloudAssessment(raw, CloudAssessmentStatus.Quantified, true);
        await fixture.AddCloudAssessmentAsync(raw, assessment).ConfigureAwait(false);
        var detail = await fixture.Gallery.GetCaptureAsync(raw.Descriptor.Capture.CaptureId, token).ConfigureAwait(false);
        Assert.AreEqual("Available", detail!.Detail!.CloudAssessment.Availability);
        using var evidence = connection.CreateCommand();
        evidence.CommandText = """
            SELECT hex(raw.manifest_json) || ':' || output.output_identity_sha256 || ':' ||
                   output.artifact_id || ':' || hex(output.descriptor_json)
            FROM raw_captures raw JOIN processing_outputs output USING(capture_id)
            WHERE raw.capture_id = $capture;
            """;
        evidence.Parameters.AddWithValue("$capture", raw.Descriptor.Capture.CaptureId.ToString("N"));
        var before = await evidence.ExecuteScalarAsync(token).ConfigureAwait(false);
        Assert.IsNotNull(before);

        await RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(connection, token).ConfigureAwait(false);
        await RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(connection, token).ConfigureAwait(false);
        Assert.IsFalse(RawIngressBaselineSchema.HasReadPerformanceIndexNames(connection));
        Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection, allowReadPerformanceIndexes: false));
        Assert.IsTrue(RawIngressBaselineSchema.HasBeta6ProcessingSchema(connection));
        Assert.AreEqual(before, await evidence.ExecuteScalarAsync(token).ConfigureAwait(false));
        using var output = connection.CreateCommand();
        output.CommandText = "SELECT artifact_id, output_identity_sha256 FROM processing_outputs WHERE capture_id = $capture;";
        output.Parameters.AddWithValue("$capture", raw.Descriptor.Capture.CaptureId.ToString("N"));
        using var row = await output.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await row.ReadAsync(token).ConfigureAwait(false));
        var bytes = CloudAssessmentJson.Serialize(assessment);
        var preserved = await fixture.SiloServices.GetRequiredService<SiloArtifactStorage>().ReadMemberAsync(
            Guid.ParseExact(row.GetString(0), "N"), row.GetString(1), bytes.Length, SiloHash.Sha256(bytes), token).ConfigureAwait(false);
        CollectionAssert.AreEqual(bytes, preserved);
        var payload = await fixture.SiloServices.GetRequiredService<SiloArtifactStorage>()
            .ReadRawAsync(raw.Descriptor, token).ConfigureAwait(false);
        CollectionAssert.AreEqual(new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 }, payload);
    }

    [TestMethod]
    public async Task SchemaOneRefusesAlteredPerformanceIndexWithoutRepairingIt()
    {
        using var fixture = await GalleryFixture.CreateAsync().ConfigureAwait(false);
        await fixture.ExecuteAsync("""
            DROP INDEX ix_processing_executions_recent;
            CREATE INDEX ix_processing_executions_recent ON processing_executions(status);
            """).ConfigureAwait(false);
        using var restarted = fixture.OpenRestartedGallery();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            restarted.Gallery.GetPageAsync(new(PageSize: 1), TestContext.CancellationToken).AsTask()).ConfigureAwait(false);

        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        Assert.IsFalse(RawIngressBaselineSchema.IsCanonical(connection));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(
            connection, TestContext.CancellationToken)).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_index_info('ix_processing_executions_recent');";
        Assert.AreEqual("status", await command.ExecuteScalarAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task RollbackRefusesForeignObjectsWithAnAlmostReservedPrefix()
    {
        using var fixture = await GalleryFixture.CreateAsync().ConfigureAwait(false);
        await fixture.ExecuteAsync("CREATE TABLE sqliteXforeign(value TEXT);").ConfigureAwait(false);
        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        Assert.IsFalse(RawIngressBaselineSchema.IsCanonical(connection));
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(
            connection, TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreEqual("The stopped raw journal must have canonical Schema 1 before reversing read indexes.", error.Message);
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name IN (SELECT value FROM json_each($indexes));";
        count.Parameters.AddWithValue("$indexes", JsonSerializer.Serialize(ProcessingReadIndexSchema.Indexes.Select(index => index.Name)));
        Assert.AreEqual(7L, await count.ExecuteScalarAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    private static Task ExplainAsync(SqliteConnection connection, string sql, string expected, CancellationToken token,
        params (string Name, object Value)[] parameters) => ExplainAsync(connection, sql, [expected], token, parameters);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Only fixed product SQL is explained.")]
    private static async Task ExplainAsync(SqliteConnection connection, string sql, string[] expected, CancellationToken token,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await AssertPlanAsync(command, expected, token).ConfigureAwait(false);
    }

    private static Task AssertPlanAsync(SqliteCommand command, string index, CancellationToken token) =>
        AssertPlanAsync(command, [index], token);

    private static async Task AssertPlanAsync(SqliteCommand command, string[] indexes, CancellationToken token)
    {
        var plan = new List<string>();
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            plan.Add(reader.GetString(3));
        foreach (var index in indexes)
            Assert.IsTrue(plan.Any(line => line.Contains(index, StringComparison.Ordinal)),
                $"Expected {index}{Environment.NewLine}{string.Join(Environment.NewLine, plan)}");
        Assert.IsFalse(plan.Any(line => line is "SCAN processing_outputs" or "SCAN newer" or "SCAN output" or "SCAN raw" or "SCAN work" or "SCAN r" or "SCAN l"
            or "SEARCH l USING INDEX sqlite_autoindex_locators_1 (kind=?)"
            || line.Contains("TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, plan));
    }
}
