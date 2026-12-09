using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

internal sealed class TransientLanePressure
{
    internal const string IdleHistoryRetiredStageKey = "causal-history-retired";
    internal const string IdleHistoryRetiredState = "optional-pressure";

    internal readonly record struct IdleHistoryRetirementResult(int RetiredCount, long RetiredBytes);

    internal static TransientLanePressure WithHistory { get; } = new(SqliteTransientRuntimeStore.RecentCausalHistorySql);
    private static TransientLanePressure WithoutHistory { get; } = new("SELECT 0 WHERE 0");

    internal static int ComputeNextPressureState(
        bool required,
        long count,
        long bytes,
        TimeSpan age,
        long quarantined,
        int prior,
        CaptureDistributionOptions limits)
    {
        var maximumCount = required
            ? limits.RequiredMaximumPendingCount
            : limits.OptionalMaximumPendingCount;
        var maximumBytes = required
            ? limits.RequiredMaximumPendingBytes
            : limits.OptionalMaximumPendingBytes;
        var maximumAge = required
            ? limits.RequiredMaximumOldestAgeMinutes
            : limits.OptionalMaximumOldestAgeMinutes;
        var hard = quarantined > 0 || count >= maximumCount || bytes >= maximumBytes ||
                   age >= TimeSpan.FromMinutes(maximumAge);
        var recovered = IsRecovered(
            required,
            count,
            bytes,
            age,
            quarantined,
            maximumCount,
            maximumBytes,
            maximumAge,
            limits.PressureRecoveryPercent);
        var warning = count * 100 >= (long)maximumCount * limits.PressureRecoveryPercent ||
                      CaptureLanePressureMath.IsAtOrAbovePercentage(
                          bytes, maximumBytes, limits.PressureRecoveryPercent) ||
                      age.TotalMinutes * 100 >= (double)maximumAge * limits.PressureRecoveryPercent;
        return hard || prior == 2 && !recovered ? 2 : warning ? 1 : 0;
    }

    internal static bool IsRecovered(
        bool required,
        long count,
        long bytes,
        TimeSpan age,
        long quarantined,
        int maximumCount,
        long maximumBytes,
        int maximumAgeMinutes,
        int recoveryPercent)
    {
        if (quarantined != 0)
        {
            return false;
        }

        if (CaptureLanePressureMath.IsAtOrAbovePercentage(count, maximumCount, recoveryPercent) ||
            age.TotalMinutes * 100 >= (double)maximumAgeMinutes * recoveryPercent)
        {
            return false;
        }

        // On the optional transient lane, count == 0 && quarantined == 0 means every active
        // dispatch, waiting stage, and candidate reservation has drained; any remaining held bytes
        // belong solely to the up-to-2 recent causal history frames, which cannot advance or retire
        // until a fresh capture is admitted. Do not keep hard-pressure hysteresis latched on idle
        // history bytes alone.
        if (!required && count == 0)
        {
            return true;
        }

        return !CaptureLanePressureMath.IsAtOrAbovePercentage(bytes, maximumBytes, recoveryPercent);
    }

    internal static bool CanCausalWindowFit(long payloadLength, long maximumBytes)
        => payloadLength >= 0 && maximumBytes > 0 && payloadLength <= maximumBytes / 3;

    internal static async ValueTask<string> GetExecutionPinHoldClauseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var checkPins = connection.CreateCommand();
        checkPins.Transaction = transaction;
        checkPins.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'processing_execution_input_pins';";
        var hasExecutionPins = Convert.ToInt64(
            await checkPins.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) > 0;
        return hasExecutionPins
            ? "OR EXISTS (SELECT 1 FROM processing_execution_input_pins WHERE raw_capture_row_id = $raw AND released_flag = 0)"
            : string.Empty;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The optional clause is selected from a fixed internal schema capability and values remain parameterized.")]
    internal static async ValueTask RetireHistoryFrameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawCaptureRowId,
        long nowUnixMs,
        string executionPinClause,
        CancellationToken cancellationToken)
    {
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = $"""
            UPDATE transient_worker_frames SET state = 'completed', updated_unix_ms = $now WHERE raw_capture_row_id = $raw;
            UPDATE transient_capture_work SET state = 'completed', updated_unix_ms = $now
                WHERE raw_capture_row_id = $raw AND state IN ('pending', 'candidate_persisted');
            UPDATE raw_captures SET retention_hold = CASE WHEN
                EXISTS (SELECT 1 FROM capture_lane_work WHERE raw_capture_row_id = $raw
                    AND ((required = 1 AND state NOT IN ('completed', 'abandoned')) OR state = 'leased'))
                OR EXISTS (SELECT 1 FROM transient_candidate_sources s JOIN transient_candidates c
                    ON c.candidate_id = s.candidate_id WHERE s.raw_capture_row_id = $raw AND c.source_hold_released = 0)
                {executionPinClause}
                THEN 1 ELSE 0 END WHERE raw_capture_row_id = $raw;
            """;
        update.Parameters.AddWithValue("$now", nowUnixMs);
        update.Parameters.AddWithValue("$raw", rawCaptureRowId);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // The startup policy transaction has already verified that all remaining history is idle.
    internal static async ValueTask RetireDrainedHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        if (await ForSchemaAsync(read, cancellationToken).ConfigureAwait(false) != WithHistory)
            return;

        read.CommandText = "SELECT raw_capture_row_id FROM transient_worker_frames WHERE state = 'history';";
        var rows = new List<long>();
        using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add(reader.GetInt64(0));
        }
        if (rows.Count == 0)
            return;

        var executionPinClause = await GetExecutionPinHoldClauseAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in rows)
        {
            await RetireHistoryFrameAsync(connection, transaction, row, now.ToUnixTimeMilliseconds(),
                executionPinClause, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async ValueTask<IdleHistoryRetirementResult> RetireIdleOversizedHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long currentBytes,
        long incomingPayloadLength,
        long maximumBytes,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidates = new List<(long RawCaptureRowId, long PayloadLength)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT f.raw_capture_row_id, r.payload_length
                FROM transient_worker_frames f
                JOIN transient_capture_work w ON w.raw_capture_row_id = f.raw_capture_row_id
                JOIN raw_captures r ON r.raw_capture_row_id = f.raw_capture_row_id
                WHERE f.state = 'history'
                  AND w.state = 'pending'
                  AND NOT EXISTS (
                      SELECT 1 FROM capture_lane_work lane
                      WHERE lane.raw_capture_row_id = f.raw_capture_row_id
                        AND lane.lane_name = 'transient'
                        AND lane.state IN ('pending', 'leased', 'retry_wait', 'quarantined'))
                  AND NOT EXISTS (
                      SELECT 1 FROM transient_candidate_sources s
                      JOIN transient_candidates c ON c.candidate_id = s.candidate_id
                      WHERE s.raw_capture_row_id = f.raw_capture_row_id
                        AND c.source_hold_released = 0)
                ORDER BY f.raw_capture_row_id ASC;
                """;
            using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
        }
        if (candidates.Count == 0)
        {
            return default;
        }

        var toRetireCount = 0;
        var remainingBytes = currentBytes;
        while (toRetireCount < candidates.Count &&
               CaptureLanePressureMath.ExceedsAfterAdding(remainingBytes, incomingPayloadLength, maximumBytes))
        {
            remainingBytes = Math.Max(0L, remainingBytes - candidates[toRetireCount].PayloadLength);
            toRetireCount++;
        }
        if (toRetireCount == 0 ||
            CaptureLanePressureMath.ExceedsAfterAdding(remainingBytes, incomingPayloadLength, maximumBytes))
        {
            return default;
        }

        var executionPinClause = await GetExecutionPinHoldClauseAsync(
            connection, transaction, cancellationToken).ConfigureAwait(false);
        var retiredBytes = 0L;
        var nowUnixMs = now.ToUnixTimeMilliseconds();
        for (var index = 0; index < toRetireCount; index++)
        {
            var (rawCaptureRowId, payloadLength) = candidates[index];
            await RetireHistoryFrameAsync(
                connection, transaction, rawCaptureRowId, nowUnixMs, executionPinClause, cancellationToken)
                .ConfigureAwait(false);
            await TransientStageEventWriter.RecordAsync(
                connection,
                transaction,
                rawCaptureRowId,
                IdleHistoryRetiredStageKey,
                candidateId: null,
                IdleHistoryRetiredState,
                "transient_worker_frames",
                now,
                cancellationToken).ConfigureAwait(false);
            retiredBytes += payloadLength;
        }
        return new IdleHistoryRetirementResult(toRetireCount, retiredBytes);
    }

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
