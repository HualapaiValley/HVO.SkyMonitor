using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment;

// Frozen fingerprint of the baseline raw journal. The installer stays independent of the runtime.
internal static class RawIngressBaselineSchema
{
    internal const int Version = 1;
    internal const int ApplicationId = 0x48565249; // HVRI
    internal const string Fingerprint = "4f50759d6fd1ed93b5ba498a669456a903f1276d4244f78d2dfe4e5efc32d526";
    // The normalized processing object definitions from v0.10.0-beta.6's SchemaSql.
    private const string Beta6ProcessingFingerprint = "a9579b1ad6debefbbb747b96605a047efd2a935c5c2662def60be04103bc1740";
    private const string SiloAdmissionTable = "silo_raw_admissions";
    private const string SiloAdmissionDefinition = """
        CREATE TABLE silo_raw_admissions (
            raw_capture_row_id INTEGER PRIMARY KEY REFERENCES raw_captures(raw_capture_row_id),
            staged_bytes INTEGER NOT NULL CHECK (staged_bytes >= 0)
        ) STRICT
        """;
    private static readonly HashSet<string> SharedObjects = new(StringComparer.Ordinal)
    {
        "capture_processing_schema", "processing_nodes", "processing_node_inputs", "processing_outputs",
        "processing_output_sources", "processing_lifecycle_operations", "processing_reconciliation_state",
        "processing_output_diagnostics", "processing_graph_revisions", "processing_graph_registry_state",
        "processing_graph_commands", "processing_graph_delivery_proposals", "processing_graph_delivery_facts",
        "processing_executions", "processing_execution_nodes", "processing_node_attempts",
        "processing_execution_inputs", "processing_execution_input_pins", "processing_execution_output_input_pins",
        "processing_execution_outputs", "processing_execution_manifest_counts", "processing_replay_work", "ix_processing_outputs_capture_node",
        "ix_processing_outputs_window", "ix_processing_nodes_status", "ix_processing_nodes_recipe",
        "ix_processing_outputs_role", "ix_processing_outputs_recipe", "ix_processing_outputs_product",
        "ix_processing_outputs_retention_available", "ix_processing_outputs_retention_unavailable",
        "ix_processing_output_sources_artifact", "ix_processing_node_inputs_artifact",
        "ix_processing_graph_revisions_active", "ix_processing_graph_revisions_name",
        "ix_processing_graph_delivery_proposals_lookup", "ix_processing_graph_delivery_facts_pending",
        "ix_processing_graph_delivery_facts_lifecycle", "ix_processing_graph_delivery_facts_settlement",
        "ix_processing_executions_live_capture", "ix_processing_executions_status",
        "ix_processing_replay_work_claim", "ix_processing_node_attempts_history",
        "ix_processing_execution_inputs_window", "ix_processing_execution_pins_active",
        "ix_processing_execution_output_pins_active", "ix_processing_execution_outputs_publication",
        "processing_centered_view_bases", "ix_processing_centered_view_live_bases",
        "ix_processing_centered_view_reference", "ix_processing_centered_view_single",
        "ix_processing_centered_view_capture", "processing_centered_view_members",
        "processing_centered_view_changes", "ix_processing_centered_view_change_stream",
        "processing_centered_view_revisions", "ix_processing_centered_view_revision_order",
        "processing_centered_view_intervals", "ix_processing_centered_view_current",
        "ix_processing_centered_view_history", "processing_centered_view_selections", "ix_processing_centered_view_current_stream",
        "ix_processing_centered_view_changes_base", "ix_processing_centered_view_members_base",
        "ix_processing_centered_view_members_order", "ix_processing_centered_view_intervals_end",
        "ix_processing_centered_view_bases_parent", "ix_processing_centered_view_selections_revision",
        "ix_processing_centered_view_archive_reference", "processing_centered_view_cursors",
        "processing_centered_view_retry", "ix_processing_centered_view_retry_due",
        "processing_centered_view_window_work", "ix_processing_centered_view_window_live_base",
        "ix_processing_centered_view_window_due",
        "processing_centered_view_trail_work", "ix_processing_centered_view_trail_due", "ix_processing_centered_view_trail_capture",
        "processing_centered_windows", "ix_processing_centered_windows_pending", "ix_processing_centered_windows_reference",
        "ix_processing_centered_windows_publication_retention", "processing_centered_registration_input_failures",
        "processing_centered_attempt_calendar", "processing_centered_product_clock", "processing_centered_window_holds",
        "ix_processing_centered_product_clock_pending",
        "processing_centered_output_availability", "ix_processing_centered_output_availability_cutoff",
        "ix_processing_centered_output_availability_pending",
        "transient_worker_frames", "ix_transient_worker_frames_ready", "transient_worker_candidates",
        "ix_transient_worker_candidates_pending"
    };

    internal static long ReadApplicationId(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA application_id;";
        return (long)command.ExecuteScalar()!;
    }

    internal static bool IsCanonical(SqliteConnection connection, SqliteTransaction? transaction = null,
        bool allowReadPerformanceIndexes = true)
    {
        if (ReadApplicationId(connection, transaction) != ApplicationId ||
            !string.Equals(ComputeFingerprint(connection, transaction, allowReadPerformanceIndexes), Fingerprint, StringComparison.Ordinal))
            return false;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'silo_raw_admissions');
            """;
        return command.ExecuteScalar() is 1L;
    }

    internal static bool HasReadPerformanceIndexNames(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema;";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var name = rows.GetString(0);
            if (ProcessingReadIndexSchema.Indexes.Any(index => index.Name == name)) return true;
        }
        return false;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Index names come only from the fixed read-performance schema.")]
    internal static async Task ReverseReadPerformanceIndexesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous = FULL;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1849 // Microsoft.Data.Sqlite exposes immediate transactions only through the synchronous overload.
        using var transaction = connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long version || version != Version ||
            !IsCanonical(connection, transaction))
            throw new InvalidDataException("The stopped raw journal must have canonical Schema 1 before reversing read indexes.");

        foreach (var index in ProcessingReadIndexSchema.Indexes)
        {
            command.CommandText = $"DROP INDEX IF EXISTS main.{index.Name};";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (!IsCanonical(connection, transaction, allowReadPerformanceIndexes: false) ||
            !HasBeta6ProcessingSchema(connection, transaction))
            throw new InvalidDataException("Reversing read indexes did not produce the canonical beta.6 raw and processing schema.");

        command.CommandText = "PRAGMA integrity_check;";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "ok")
            throw new InvalidDataException("The raw journal failed its integrity check after reversing read indexes.");
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM pragma_foreign_key_check);";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 0L)
            throw new InvalidDataException("The raw journal failed its foreign-key check after reversing read indexes.");
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool HasBeta6ProcessingSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Match the beta.6 processing validator's object selection and normalized definitions.
        command.CommandText = """
            SELECT type, name, tbl_name, sql FROM sqlite_schema
            WHERE sql IS NOT NULL AND (
                   name = 'capture_processing_schema'
                OR name LIKE 'processing_%'
                OR name LIKE 'ix_processing_%'
                OR tbl_name IN (
                    'capture_processing_schema', 'processing_nodes', 'processing_node_inputs',
                    'processing_outputs', 'processing_output_sources', 'processing_lifecycle_operations',
                    'processing_reconciliation_state', 'processing_output_diagnostics'))
            ORDER BY type, name;
            """;
        var definition = new StringBuilder();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var name = rows.GetString(1);
                definition.Append(name.Length).Append(':').Append(name);
                definition.Append(ProcessingReadIndexSchema.EncodeDefinition(rows.GetString(0), rows.GetString(2), rows.GetString(3)));
            }
        }
        if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition.ToString()))) != Beta6ProcessingFingerprint)
            return false;
        command.CommandText = "SELECT schema_key, version FROM capture_processing_schema;";
        using var marker = command.ExecuteReader();
        return marker.Read() && marker.GetInt64(0) == 1 && marker.GetInt64(1) == 1 && !marker.Read();
    }

    internal static string ComputeFingerprint(SqliteConnection connection, SqliteTransaction? transaction = null,
        bool allowReadPerformanceIndexes = true)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Regular installer preflight retains its established fingerprint filter. The beta.6 rollback
        // check uses the retained runtime's literal SQLite-object prefix.
        if (allowReadPerformanceIndexes)
            command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name;";
        else
            command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' ORDER BY type, name;";
        using var reader = command.ExecuteReader();
        var definition = new StringBuilder();
        while (reader.Read())
        {
            var name = reader.GetString(1);
            if (SharedObjects.Contains(name))
                continue;
            if (name == AstrometryJournalSchema.LookupIndexName && reader.GetString(0) == "index" &&
                reader.GetString(2) == "processing_outputs" && reader.GetString(3) == AstrometryJournalSchema.LookupIndexDefinition)
                continue;
            if (allowReadPerformanceIndexes && ProcessingReadIndexSchema.ContainsDefinition(name,
                    ProcessingReadIndexSchema.EncodeDefinition(reader.GetString(0), reader.GetString(2), reader.GetString(3))))
                continue;
            if (name == SiloAdmissionTable && reader.GetString(0) == "table" &&
                reader.GetString(2) == SiloAdmissionTable && reader.GetString(3) == SiloAdmissionDefinition)
                continue;
            foreach (var ordinal in new[] { 0, 1, 2, 3 })
            {
                var value = reader.GetString(ordinal);
                definition.Append(value.Length).Append(':').Append(value);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition.ToString())));
    }
}
