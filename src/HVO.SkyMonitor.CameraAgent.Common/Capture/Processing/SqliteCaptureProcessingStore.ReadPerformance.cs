using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed partial class SqliteCaptureProcessingStore
{
    private static readonly Lazy<Dictionary<string, string>> SchemaWithReadPerformanceIndexes =
        new(() => CreateSchemaDefinitions(SchemaSql + "\n" + ProcessingReadIndexSchema.CreateSql));

    // Schema 1 predates these indexes. Admit only these exact optional definitions during inspection,
    // then install missing indexes atomically. Tables, evidence and version markers stay intact.
    internal static bool IsReadPerformanceIndex(string name, string definition)
        => name.StartsWith("ix_processing_", StringComparison.Ordinal) &&
           !CanonicalSchemaDefinitions.Value.ContainsKey(name) &&
           SchemaWithReadPerformanceIndexes.Value.TryGetValue(name, out var expected) &&
           definition == expected;

    private async ValueTask InstallReadPerformanceIndexesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
#pragma warning disable CA1849 // Microsoft.Data.Sqlite exposes immediate transactions only through the synchronous overload.
        using var transaction = connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849
        await SqliteRawCaptureJournal.ValidateCanonicalSchemaDefinitionsAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        await ValidateSchemaAsync(connection, cancellationToken, transaction, verifyDatabase: false).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ProcessingReadIndexSchema.CreateSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal const string AvailabilityInventorySql = """
        SELECT COUNT(*) FILTER (WHERE availability_state = 'Missing'),
               COUNT(*) FILTER (WHERE availability_state = 'Quarantined')
        FROM processing_outputs INDEXED BY ix_processing_outputs_unavailable_state
        WHERE availability_state <> 'Available';
        """;

    internal const string GalleryRetentionStatesSql = """
        SELECT output.artifact_id,
               CASE WHEN NOT EXISTS (
                   SELECT 1
                   FROM processing_outputs newer INDEXED BY ix_processing_outputs_retention_order
                   WHERE newer.agent_id = output.agent_id AND newer.node_id = output.node_id
                     AND (newer.capture_sequence, newer.output_identity_sha256) >
                         (output.capture_sequence, output.output_identity_sha256)
                   ORDER BY newer.capture_sequence, newer.output_identity_sha256
                   LIMIT 1 OFFSET $retention_offset)
                 OR EXISTS (
                   SELECT 1 FROM temp_live_output_window_candidates candidate
                   WHERE candidate.artifact_id = output.artifact_id)
                 OR EXISTS (
                   SELECT 1
                   FROM raw_captures raw
                   JOIN capture_lane_work work ON work.raw_capture_row_id = raw.raw_capture_row_id
                   WHERE raw.capture_id = output.capture_id AND work.lane_name = 'standard'
                     AND work.state NOT IN ('completed', 'abandoned'))
               THEN 1 ELSE 0 END
        FROM processing_outputs output
        WHERE output.capture_id = $capture_id
        LIMIT 129;
        """;
}
