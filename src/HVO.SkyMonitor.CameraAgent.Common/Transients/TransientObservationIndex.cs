namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

// The journal accepts ordinary SQLite writers. Keep the derived ticks and their indexes in the
// same transaction as the evidence, including payload-only rows and later source/final receipts.
internal static class TransientObservationIndex
{
    internal const string Position = "coalesce(first_observed_utc_ticks, created_unix_ms * 10000 + 621355968000000000)";
    internal const string LongInterval = "last_observed_utc_ticks - first_observed_utc_ticks > 864000000000";

    // SQLite's date functions round fractional seconds. Convert the whole ISO second (including
    // its offset) separately, then add the seven-digit fraction emitted by System.Text.Json.
    private static string UtcTicks(string stamp) => $"""
        CASE WHEN {stamp} GLOB '????-??-??[T ]??:??:??*'
            AND substr({stamp}, 1, 4) BETWEEN '0001' AND '9999'
            AND date(substr({stamp}, 1, 10), '+0 days') = substr({stamp}, 1, 10)
            AND substr({stamp}, 12, 2) < '24'
            AND (substr({stamp}, 20, 1) IN ('', 'Z', '+', '-') OR
                (substr({stamp}, 20, 2) GLOB '.[0-9]' AND instr(substr({stamp}, 21), '.') = 0)) THEN
            (SELECT (whole_second + 62135596800) * 10000000
                + CASE WHEN substr({stamp}, 20, 1) = '.' THEN CAST(round(CAST(substr({stamp}, 20) AS REAL) * 10000000) AS INTEGER) ELSE 0 END
             FROM (SELECT unixepoch(substr({stamp}, 1, 19) || ltrim(substr({stamp}, 20), '.0123456789')) AS whole_second)
             WHERE whole_second BETWEEN -62135596800 AND 253402300799)
        END
        """;

    private static string Refresh(string ids, bool sourceChanged = false) => $"""
        UPDATE transient_candidates SET (first_observed_utc_ticks, last_observed_utc_ticks) =
            (SELECT first_tick, last_tick FROM transient_observation_bounds b WHERE b.candidate_id = transient_candidates.candidate_id)
        WHERE candidate_id IN ({ids}){(sourceChanged ? " AND candidate_payload IS NOT NULL" : "")};
        """;

    internal static readonly string SchemaSql = $"""
        CREATE VIEW transient_observation_bounds AS
        WITH documents AS (
            SELECT candidate_id,
                CASE WHEN json_valid(CAST(candidate_payload AS TEXT)) THEN CAST(candidate_payload AS TEXT) END AS candidate_json,
                CASE WHEN json_valid(CAST(finalization_payload AS TEXT)) THEN CAST(finalization_payload AS TEXT) END AS final_json
            FROM transient_candidates
        ), evidence AS (
            SELECT c.candidate_id, json_extract(c.final_json, '$.event.firstObservedUtc') AS final_start,
                json_extract(c.final_json, '$.event.lastObservedUtc') AS final_end,
                s.observation_started_utc_ticks AS source_start, s.observation_ended_utc_ticks AS source_end,
                (SELECT src.value FROM json_each(c.candidate_json, '$.contextSources') src
                    WHERE CASE WHEN src.type = 'object' THEN json_extract(src.value, '$.evidenceId') END
                        = json_extract(c.candidate_json, '$.centerEvidenceId') LIMIT 1) AS center_json
            FROM documents c LEFT JOIN transient_candidate_sources s ON s.candidate_id = c.candidate_id
                AND s.evidence_id = replace(json_extract(c.candidate_json, '$.centerEvidenceId'), '-', '')
        ), stamps AS (
            SELECT *, json_extract(center_json, '$.observationStartedUtc') AS center_start,
                json_extract(center_json, '$.observationEndedUtc') AS center_end FROM evidence
        )
        SELECT candidate_id, coalesce({UtcTicks("final_start")}, source_start, {UtcTicks("center_start")}) AS first_tick,
            coalesce({UtcTicks("final_end")}, source_end, {UtcTicks("center_end")}) AS last_tick FROM stamps;

        CREATE TRIGGER tr_observation_candidate_insert AFTER INSERT ON transient_candidates
        WHEN NEW.candidate_payload IS NOT NULL OR NEW.finalization_payload IS NOT NULL BEGIN
            {Refresh("NEW.candidate_id")}
        END;
        CREATE TRIGGER tr_observation_candidate_update AFTER UPDATE OF candidate_payload, finalization_payload ON transient_candidates BEGIN
            {Refresh("NEW.candidate_id")}
        END;
        CREATE TRIGGER tr_observation_source_insert AFTER INSERT ON transient_candidate_sources BEGIN
            {Refresh("NEW.candidate_id", sourceChanged: true)}
        END;
        CREATE TRIGGER tr_observation_source_delete AFTER DELETE ON transient_candidate_sources BEGIN
            {Refresh("OLD.candidate_id", sourceChanged: true)}
        END;
        CREATE TRIGGER tr_observation_source_update AFTER UPDATE OF candidate_id, evidence_id, observation_started_utc_ticks, observation_ended_utc_ticks
        ON transient_candidate_sources BEGIN
            {Refresh("OLD.candidate_id, NEW.candidate_id", sourceChanged: true)}
        END;
        CREATE INDEX ix_transient_observation_position ON transient_candidates({Position}, candidate_id);
        CREATE INDEX ix_transient_observation_long_end ON transient_candidates(last_observed_utc_ticks, first_observed_utc_ticks)
            WHERE {LongInterval};
        """;
}
