using static HVO.SkyMonitor.CameraAgent.Common.Silo.SiloSqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed partial class SiloCatalogIndex
{
    internal async ValueTask<CameraAgentSiloStorageForecast> ReadStorageForecastAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var authority = await ReadAuthorityAsync(cancellationToken).ConfigureAwait(false);
        if (!authority.CompleteThroughPrefixEnd || authority.UnknownInterval)
            return new(null, null, null, TimeSpan.Zero);

        var policy = await ReadRetentionPolicyAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            WITH recent AS MATERIALIZED (
                SELECT group_id, revision_id, group_kind, from_utc_ticks, published_utc_ticks, manifest_status
                FROM publications ORDER BY generation DESC, sequence DESC, record_index DESC LIMIT 16384
            ), sample AS MATERIALIZED (
                SELECT * FROM recent WHERE manifest_status = 'verified'
                    AND published_utc_ticks BETWEEN $from AND $now
            ), latest_capture AS (
                SELECT group_id, revision_id, from_utc_ticks FROM sample WHERE group_kind = 'raw-capture'
                ORDER BY from_utc_ticks DESC, published_utc_ticks DESC LIMIT 1
            ), local_versions AS (
                SELECT DISTINCT l.key, l.version_id, r.length
                FROM sample s JOIN publication_members m USING(group_id, revision_id)
                JOIN roles r ON r.kind = 'member' AND r.id = m.artifact_id AND r.revision = m.artifact_revision
                JOIN locators l USING(kind, id, revision)
                WHERE l.store_id = $store AND l.bucket = $bucket AND l.eligible = 1 AND l.copy_state = 'active'
                    AND r.journaled IS NOT 'policy-expired'
            )
            SELECT latest_capture.from_utc_ticks,
                json_extract(p.manifest_json, '$.provenance.captureCondition.windowId'),
                json_extract(p.manifest_json, '$.provenance.captureCondition.skyCondition'),
                (SELECT MIN(published_utc_ticks) FROM sample), (SELECT COALESCE(SUM(CAST(length AS REAL)), 0.0) FROM local_versions)
            FROM (SELECT 1) LEFT JOIN latest_capture ON 1 = 1
                LEFT JOIN publications p USING(group_id, revision_id);
            """, ("$from", now.AddDays(-1).UtcTicks), ("$now", now.UtcTicks), ("$store", Binding.StoreId), ("$bucket", Binding.Bucket));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return new(null, null, null, TimeSpan.Zero);

        var captured = NullableLong(reader, 0) is { } ticks ? FromTicks(ticks) : (DateTimeOffset?)null;
        var profile = captured.HasValue
            ? policy.FindCaptureProfile(new(NullableString(reader, 1), NullableString(reader, 2)))?.Name
            : null;
        var period = NullableLong(reader, 3) is { } earliest ? now - FromTicks(earliest) : TimeSpan.Zero;
        long? projected = null;
        if (period >= TimeSpan.FromHours(1))
        {
            var scaled = reader.GetDouble(4) / period.TotalDays;
            if (scaled < long.MaxValue) projected = (long)Math.Ceiling(scaled);
        }
        return new(profile, captured, projected, period);
    }
}
