namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

// Source-linked into the installer, which recognizes these exact additions to its schema-1 fingerprint.
internal static class ProcessingReadIndexSchema
{
    // UTF-8 bytes of the quoted normalizationPlans member. SQLite uses this same predicate for the
    // index and reads so it can skip the JSON of plans without normalization evidence.
    internal const string HasNormalizationPlansSql = "instr(frozen_plan_json, X'226E6F726D616C697A6174696F6E506C616E7322') > 0";

    internal const string CreateSql = $$"""
        CREATE INDEX IF NOT EXISTS ix_processing_executions_recent
            ON processing_executions(accepted_unix_ms DESC, execution_id DESC);
        CREATE INDEX IF NOT EXISTS ix_processing_executions_recent_by_class
            ON processing_executions(execution_class, accepted_unix_ms DESC, execution_id DESC);
        CREATE INDEX IF NOT EXISTS ix_processing_executions_normalization_plans
            ON processing_executions(execution_id) WHERE {{HasNormalizationPlansSql}};
        CREATE INDEX IF NOT EXISTS ix_processing_outputs_retention_order
            ON processing_outputs(agent_id, node_id, capture_sequence DESC, output_identity_sha256 DESC,
                                  availability_state, artifact_id, capture_id);
        CREATE INDEX IF NOT EXISTS ix_processing_outputs_unavailable_state
            ON processing_outputs(availability_state) WHERE availability_state <> 'Available';
        CREATE INDEX IF NOT EXISTS ix_processing_outputs_scene_consumers
            ON processing_outputs(capture_id, product_schema_version, artifact_id);
        CREATE INDEX IF NOT EXISTS ix_processing_outputs_scene_lineage
            ON processing_outputs(product_schema_version, capture_id, artifact_id)
            WHERE product_schema_version IN ('projected-scene-v1', 'projected-scene-v2', 'projected-scene-v3');
        """;

    // SQLite removes the IF NOT EXISTS clause from sqlite_schema when it installs an index.
    private static readonly HashSet<string> ExactDefinitions = CreateSql
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(static definition => definition.Replace("CREATE INDEX IF NOT EXISTS ", "CREATE INDEX ", StringComparison.Ordinal))
        .ToHashSet(StringComparer.Ordinal);

    internal static bool ContainsExactDefinition(string type, string name, string table, string sql)
        => type == "index" && ExactDefinitions.Contains(sql) &&
           sql.StartsWith($"CREATE INDEX {name}\n    ON {table}(", StringComparison.Ordinal);
}
