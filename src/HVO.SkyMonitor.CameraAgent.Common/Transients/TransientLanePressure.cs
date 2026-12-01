using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

internal sealed class TransientLanePressure
{
    internal static TransientLanePressure WithHistory { get; } = new(SqliteTransientRuntimeStore.RecentCausalHistorySql);
    private static TransientLanePressure WithoutHistory { get; } = new("SELECT 0 WHERE 0");

    internal static async ValueTask<TransientLanePressure> ForSchemaAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'transient_worker_frames';";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null
            ? WithoutHistory : WithHistory;
    }

    private readonly string _totalsSql;
    private readonly string _sourceChargeSql;
    internal string WaitingWorkSql { get; }
    internal string WaitingCreatedUnixMsSql { get; }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Only the two fixed schema projections can construct these statements; policy and row identity are bound parameters.")]
    internal void Configure(SqliteCommand command, bool required, long? sourceRow = null)
    {
        command.CommandText = sourceRow.HasValue ? _sourceChargeSql : _totalsSql;
        command.Parameters.AddWithValue("$required", required);
        if (sourceRow.HasValue) command.Parameters.AddWithValue("$raw", sourceRow.Value);
    }

    private TransientLanePressure(string recentHistory)
    {
        WaitingWorkSql = $"""
            state IN ('candidate_persisted', 'quarantined') OR
            (state = 'pending' AND ($required OR work.raw_capture_row_id NOT IN ({recentHistory})) AND NOT EXISTS (
                SELECT 1 FROM capture_lane_work lane WHERE lane.work_id = work.lane_work_id
                    AND lane.state IN ('pending', 'leased', 'retry_wait', 'quarantined')))
            """;
        // Keep the required count charge for retained context. Its age does not describe waiting work.
        WaitingCreatedUnixMsSql = $"""
            CASE WHEN $required AND work.state IN ('pending', 'candidate_persisted')
                AND work.raw_capture_row_id IN ({recentHistory}) THEN NULL ELSE work.created_unix_ms END
            """;
        var sources = $"""
        WITH dispatch AS (
            SELECT raw_capture_row_id, created_unix_ms, state FROM capture_lane_work
            WHERE lane_name = 'transient' AND state IN ('pending', 'leased', 'retry_wait', 'quarantined')
        ), charged_stages AS (
            SELECT raw_capture_row_id, {WaitingCreatedUnixMsSql} AS created_unix_ms, state
            FROM transient_capture_work work
            WHERE (state = 'quarantined' OR (state = 'pending' AND ($required OR raw_capture_row_id NOT IN ({recentHistory}))))
              AND raw_capture_row_id NOT IN (SELECT raw_capture_row_id FROM dispatch)
        ), held_sources AS (
            SELECT raw_capture_row_id FROM dispatch
            UNION SELECT raw_capture_row_id FROM transient_capture_work WHERE state IN ('pending', 'quarantined')
            UNION SELECT source.raw_capture_row_id FROM transient_candidate_sources source
                JOIN transient_candidates candidate ON candidate.candidate_id = source.candidate_id WHERE candidate.source_hold_released = 0
        )
        """;

        _sourceChargeSql = sources + """

            SELECT EXISTS(SELECT 1 FROM held_sources WHERE raw_capture_row_id = $raw),
                EXISTS(SELECT 1 FROM charged_stages WHERE raw_capture_row_id = $raw AND state = 'pending');
            """;
        _totalsSql = sources + """

        SELECT COUNT(*), (SELECT COALESCE(SUM(payload_length), 0) FROM raw_captures WHERE raw_capture_row_id IN held_sources),
            MIN(created_unix_ms),
            (SELECT COUNT(*) FROM dispatch WHERE state = 'quarantined') +
                (SELECT COUNT(*) FROM transient_capture_work WHERE state = 'quarantined') +
                (SELECT COUNT(*) FROM transient_candidates WHERE phase = 'quarantined') +
                (SELECT COUNT(*) FROM transient_candidate_conflicts),
            (SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient')
        FROM (SELECT created_unix_ms FROM dispatch UNION ALL SELECT created_unix_ms FROM charged_stages
            UNION ALL SELECT created_unix_ms FROM transient_candidates WHERE source_hold_released = 0);
        """;
    }
}
