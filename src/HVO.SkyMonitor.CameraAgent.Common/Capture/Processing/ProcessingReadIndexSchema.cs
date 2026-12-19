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

    internal static IReadOnlyList<(string Name, string Create, string Definition)> Indexes { get; } = CreateSql
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(static sql =>
        {
            const string prefix = "CREATE INDEX IF NOT EXISTS ";
            var on = sql.IndexOf("\n    ON ", StringComparison.Ordinal);
            var tableStart = on + "\n    ON ".Length;
            var table = sql[tableStart..sql.IndexOf('(', tableStart)];
            return (sql[prefix.Length..on], sql, EncodeDefinition("index", table, sql));
        }).ToArray();

    internal static bool ContainsDefinition(string name, string definition)
        => Indexes.Any(index => index.Name == name && index.Definition == definition);

    internal static string EncodeDefinition(string type, string table, string sql)
    {
        var normalized = NormalizeSchemaSql(sql);
        return FormattableString.Invariant($"{type.Length}:{type}{table.Length}:{table}{normalized.Length}:{normalized}");
    }

    internal static string NormalizeSchemaSql(string sql)
    {
        var tokens = new List<string>();
        for (var index = 0; index < sql.Length;)
        {
            if (char.IsWhiteSpace(sql[index]))
            {
                index++;
                continue;
            }
            if (sql[index] is '\'' or '"' or '`' or '[')
            {
                var start = index;
                var closing = sql[index] == '[' ? ']' : sql[index];
                index++;
                while (index < sql.Length)
                {
                    if (sql[index] != closing)
                    {
                        index++;
                        continue;
                    }
                    index++;
                    if (index < sql.Length && sql[index] == closing)
                    {
                        index++;
                        continue;
                    }
                    break;
                }
                tokens.Add(sql[start..index]);
                continue;
            }
            if (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$')
            {
                var start = index++;
                while (index < sql.Length &&
                       (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
                {
                    index++;
                }
                tokens.Add(sql[start..index].ToUpperInvariant());
                continue;
            }
            tokens.Add(sql[index++].ToString());
        }

        var normalized = new System.Text.StringBuilder();
        for (var index = 0; index < tokens.Count; index++)
        {
            if (index + 2 < tokens.Count &&
                tokens[index] == "IF" && tokens[index + 1] == "NOT" && tokens[index + 2] == "EXISTS")
            {
                index += 2;
                continue;
            }
            normalized.Append(tokens[index].Length).Append(':').Append(tokens[index]);
        }
        return normalized.ToString();
    }
}
