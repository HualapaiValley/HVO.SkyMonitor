using System.Diagnostics;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;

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
        var timings = new double[7];
        for (var sample = 0; sample < timings.Length; sample++)
        {
            var start = Stopwatch.GetTimestamp();
            var next = await restarted.Gallery.GetPageAsync(new(PageSize: 12, Cursor: latest.NextCursor), token)
                .ConfigureAwait(false);
            Assert.AreEqual(3989L, next.Items[0].CaptureSequence);
            Assert.IsNotNull(await restarted.Gallery.GetCaptureAsync(id, token).ConfigureAwait(false));
            timings[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(timings);
        TestContext.WriteLine($"Gallery page + capture detail: median={timings[3]:F2} ms, max={timings[^1]:F2} ms.");
        Assert.IsLessThan(100, timings[3], "Median of a paged gallery read plus a capture detail read in milliseconds.");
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
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_index_info('ix_processing_executions_recent');";
        Assert.AreEqual("status", await command.ExecuteScalarAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    private static async Task AssertPlanAsync(SqliteCommand command, string index, CancellationToken token)
    {
        var plan = new List<string>();
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            plan.Add(reader.GetString(3));
        Assert.IsTrue(plan.Any(line => line.Contains(index, StringComparison.Ordinal)), string.Join(Environment.NewLine, plan));
        Assert.IsFalse(plan.Any(line => line is "SCAN processing_outputs" or "SCAN newer" or "SCAN output" or "SCAN raw" or "SCAN work"),
            string.Join(Environment.NewLine, plan));
    }
}
