using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal sealed partial class SqliteRawCaptureJournal
{
    // Owned by this open journal. Supported restore stops the instance and a new journal rebuilds
    // the inventory from the restored snapshot. The inventory is never published partway through a read.
    private StageExceptionInventory? _stageExceptions;

    /// <summary>The unresolved admissions one open journal can add to its startup inventory.</summary>
    internal int MaximumStageExceptionGrowth { get; init; } = 4096;

    /// <summary>The retained exceptions, or null once this journal reads them from durable rows instead.</summary>
    internal int? StageExceptionCount => Volatile.Read(ref _stageExceptions) is { Overflowed: false } inventory
        ? inventory.Count : null;

    // Compared by reference, so a retried admission is never mistaken for the entry it replaced.
    private sealed class StageException(string manifestSha256, string? stageKey, bool unknownSchema, bool admitted)
    {
        private volatile bool _admissionEnded = admitted;
        internal string ManifestSha256 => manifestSha256;
        internal string? StageKey => stageKey;
        internal bool Unconditional => unknownSchema || stageKey is null;

        /// <summary>
        /// Whether the admission has committed or can no longer commit. A snapshot that starts afterwards shows
        /// its row or proves that there is none.
        /// </summary>
        internal bool AdmissionEnded => _admissionEnded;

        internal void EndAdmission() => _admissionEnded = true;
    }

    /// <summary>Ends after the admission's transaction commit returns or fails.</summary>
    private readonly struct StageAdmission(StageException? exception) : IDisposable
    {
        public void Dispose() => exception?.EndAdmission();
    }

    internal Action? StageAdmissionRegisteredForTest { get; set; }

    private sealed class StageExceptionInventory(ConcurrentDictionary<string, StageException> entries, int maximumGrowth)
    {
        private readonly int _capacity = checked(entries.Count + maximumGrowth);
        private volatile bool _overflowed;

        internal bool Overflowed => _overflowed;
        internal int Count => entries.Count;

        internal void Add(string captureId, StageException exception)
        {
            if (!_overflowed)
            {
                entries[captureId] = exception;
                if (entries.Count <= _capacity) return;
                // Publish the overflow before dropping entries. A reader checks it after enumerating them.
                _overflowed = true;
            }
            entries.Clear();
        }

        /// <summary>Returns every entry, or null when only the durable rows are complete.</summary>
        internal KeyValuePair<string, StageException>[]? Read()
        {
            var read = entries.ToArray();
            return _overflowed ? null : read;
        }

        internal void Retire(KeyValuePair<string, StageException> entry) => entries.TryRemove(entry);
    }

    private const string NoLiveExecution = """
        NOT EXISTS (SELECT 1 FROM processing_executions e WHERE e.capture_id = r.capture_id AND e.execution_class = 'Live')
        """;

    private const string NoCanonicalCompletion = """
        NOT EXISTS (
            SELECT 1 FROM processing_nodes n
            WHERE n.capture_id = r.capture_id AND upper(n.recipe_name) = $recipe AND n.status = 'Completed'
              AND NOT (n.node_id = $prediction_node COLLATE NOCASE AND n.output_variant IS $prediction_variant
                       AND EXISTS (SELECT 1 FROM centered_exposure_attempts a WHERE a.capture_id = n.capture_id)))
        """;

    private const string RecoverableRawEvidence = """
        r.state IN ('committed', 'missing_evidence', 'quarantined')
        AND NOT EXISTS (
            SELECT 1 FROM raw_capture_stage_events disposition
            WHERE disposition.raw_capture_row_id = r.raw_capture_row_id AND disposition.candidate_id = ''
              AND disposition.stage_key = 'raw-evidence-written-off')
        """;

    /// <summary>
    /// Inventory only references that cannot be found via a runnable consumer or an outstanding standard
    /// quarantine. Run once during serialized initialization, outside the projected-scene lifecycle lease.
    /// Read noncommitted rows too, since evidence revalidation can restore them without rewriting the manifest.
    /// </summary>
    [SuppressMessage("Security", "CA2100", Justification = "Only fixed schema capability clauses are interpolated.")]
    internal async Task InitializeStageExceptionsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stageExceptions) is not null) return;
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var snapshot = BeginStageReadSnapshot(connection);
        var (hasExecutions, _) = await ReadStageSchemaAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);
        var exceptions = await ReadStageExceptionsAsync(connection, snapshot, hasExecutions, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _stageExceptions, new StageExceptionInventory(exceptions, MaximumStageExceptionGrowth));
    }

    private static async Task<ConcurrentDictionary<string, StageException>> ReadStageExceptionsAsync(
        SqliteConnection connection, SqliteTransaction snapshot, bool hasExecutions, CancellationToken cancellationToken)
    {
        using var command = CreateStageExceptionInventoryCommand(connection, snapshot, hasExecutions);
        var exceptions = new ConcurrentDictionary<string, StageException>(StringComparer.Ordinal);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var captureId = reader.GetString(0);
            var manifestJson = await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(false);
            if (ReadStageException(captureId, reader.GetString(1), manifestJson, reader.GetBoolean(3), admitted: true) is { } reference)
                exceptions[captureId] = reference;
        }
        return exceptions;
    }

    [SuppressMessage("Security", "CA2100", Justification = "Only fixed schema capability clauses are interpolated.")]
    internal static SqliteCommand CreateStageExceptionInventoryCommand(
        SqliteConnection connection, SqliteTransaction? snapshot, bool hasExecutions)
    {
        var command = connection.CreateCommand();
        command.Transaction = snapshot;
        // Ordinary manifests with consumer metadata are handled by the recurring indexed candidate
        // query. Keep malformed JSON, unknown schemas and legacy rows in the slower inventory.
        // CASE keeps JSON functions off invalid inputs. Check the digest of otherwise ordinary rows
        // so corruption of a retained manifest cannot bypass the full exception validator.
        connection.CreateFunction("stage_manifest_digest_matches",
            static (byte[] bytes, string hash) => CaptureContractJson.ComputeManifestSha256(bytes) == hash,
            isDeterministic: true);
        command.CommandText = $"""
            SELECT r.capture_id, r.manifest_sha256, r.manifest_json, lacks_consumer
            FROM (
                SELECT r.*, ({(hasExecutions ? NoLiveExecution : "1")} AND NOT EXISTS (
                    SELECT 1 FROM capture_lane_work w WHERE w.raw_capture_row_id = r.raw_capture_row_id AND w.lane_name = 'standard'))
                    AS lacks_consumer
                FROM raw_captures r
            ) r
            WHERE CASE
                WHEN substr(r.manifest_json, 1, length($header)) IS NOT $header THEN 1
                WHEN NOT json_valid(CAST(r.manifest_json AS TEXT)) THEN 1
                WHEN json_type(CAST(r.manifest_json AS TEXT), '$.descriptor') IS NOT 'object'
                  OR json_type(CAST(r.manifest_json AS TEXT), '$.relativeArtifactPath') IS NOT 'text'
                  OR replace(lower(json_extract(CAST(r.manifest_json AS TEXT), '$.descriptor.capture.captureId')), '-', '')
                    IS NOT r.capture_id THEN 1
                WHEN EXISTS (
                    SELECT 1 FROM json_each(CAST(r.manifest_json AS TEXT)) property
                    WHERE (property.key = 'schemaVersion' COLLATE NOCASE AND property.value IS NOT $manifest_schema)
                       OR (property.key = 'scene' COLLATE NOCASE AND CASE property.type
                            WHEN 'null' THEN 0
                            WHEN 'object' THEN EXISTS (
                                SELECT 1 FROM json_each(property.value) scene
                                WHERE (scene.key = 'projectedSceneStageSchemaVersion' COLLATE NOCASE
                                       AND scene.value IS NOT $stage_schema)
                                   OR (scene.key = 'projectedSceneStageKey' COLLATE NOCASE AND scene.value IS NOT NULL
                                       AND json_extract(property.value, '$.projectedSceneStageSchemaVersion') IS NOT $stage_schema))
                            ELSE 1 END)) THEN 1
                WHEN lacks_consumer THEN 1
                ELSE NOT stage_manifest_digest_matches(r.manifest_json, r.manifest_sha256)
            END;
            """;
        command.Parameters.AddWithValue("$header", System.Text.Encoding.UTF8.GetBytes(
            $"{{\"schemaVersion\":\"{ArtifactManifestV2.CurrentSchemaVersion}\","));
        command.Parameters.AddWithValue("$manifest_schema", ArtifactManifestV2.CurrentSchemaVersion);
        command.Parameters.AddWithValue("$stage_schema", StagedProjectedSceneDocument.CurrentSchemaVersion);
        return command;
    }

    /// <summary>Registers an exception before its row can commit. The caller disposes the scope after the commit returns.</summary>
    private StageAdmission TrackStageAdmission(RawIngressJournalEntry entry, bool hasLiveExecution, IReadOnlyList<CaptureLaneDefinition> lanes)
    {
        var exceptions = Volatile.Read(ref _stageExceptions);
        if (exceptions is null) return default; // Serialized startup inventories these admissions after raw recovery.
        var captureId = entry.CaptureId.ToString("N");
        var mayLackConsumerMetadata = !hasLiveExecution && !lanes.Any(static lane => lane.Enabled && lane.Name == "standard");
        var reference = ReadStageException(captureId, entry.ManifestSha256, entry.ManifestJson, mayLackConsumerMetadata, admitted: false);
        if (reference is not null) exceptions.Add(captureId, reference);
        StageAdmissionRegisteredForTest?.Invoke();
        return new(reference);
    }

    private static StageException? ReadStageException(
        string captureId, string hash, byte[] json, bool mayLackConsumerMetadata, bool admitted)
    {
        var manifest = ParseStageManifest(captureId, hash, json);
        if (manifest is null) return new(hash, null, false, admitted);
        if (ReadStageKey(manifest) is not { } key) return null;
        var unknown = manifest.Scene!.ProjectedSceneStageSchemaVersion != StagedProjectedSceneDocument.CurrentSchemaVersion;
        return unknown || mayLackConsumerMetadata ? new(hash, key, unknown, admitted) : null;
    }

    [SuppressMessage("Security", "CA2100", Justification = "Only fixed schema capability clauses are interpolated.")]
    internal async Task<IReadOnlySet<string>> ReadOwnedStageKeysAsync(CancellationToken cancellationToken)
    {
        var inventory = Volatile.Read(ref _stageExceptions)
            ?? throw new InvalidDataException("Projected-scene stage ownership has not been inventoried.");
        // Read this before pinning the snapshot, which then shows the outcome of each of these admissions.
        var ended = inventory.Read()?.Where(static entry => entry.Value.AdmissionEnded).Select(static entry => entry.Value).ToHashSet();
        var owned = new HashSet<string>(StringComparer.Ordinal);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var snapshot = BeginStageReadSnapshot(connection);
        var (hasExecutions, hasNodes) = await ReadStageSchemaAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);

        using (var command = CreateStageCandidateCommand(connection, snapshot, hasExecutions, hasNodes))
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifestJson = await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(false);
                var manifest = ParseStageManifest(reader.GetString(0), reader.GetString(1), manifestJson)
                    ?? throw new InvalidDataException(
                        $"The raw manifest of runnable capture '{reader.GetString(0)}' is invalid and prevents projected-scene stage ownership verification.");
                if (ReadStageKey(manifest) is { } key) owned.Add(key);
            }
        }

        // Admission records exceptions before publishing their immutable row. The snapshot above is
        // already pinned, so every exception visible to it has been registered. Match the hash to
        // ignore registrations left by an interrupted transaction. After an overflow, the same
        // snapshot supplies the exceptions from their durable rows.
        var exceptions = inventory.Read();
        var durable = exceptions is null;
        exceptions ??= (await ReadStageExceptionsAsync(connection, snapshot, hasExecutions, cancellationToken).ConfigureAwait(false)).ToArray();
        if (exceptions.Length > 0)
        {
            var retired = durable ? null : exceptions.Where(entry => ended?.Contains(entry.Value) == true)
                .ToDictionary(StringComparer.Ordinal);
            string? invalidCapture = null;
            using var lookup = CreateStageExceptionLookupCommand(connection, snapshot, hasExecutions, hasNodes);
            lookup.Parameters.AddWithValue("$exceptions", JsonSerializer.Serialize(exceptions.Select(static pair => new
            {
                capture = pair.Key,
                hash = pair.Value.ManifestSha256,
                unconditional = pair.Value.Unconditional,
                key = pair.Value.StageKey
            })));
            using (var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var captureId = reader.GetString(0);
                    if (!reader.GetBoolean(3)) retired?.Remove(captureId);
                    if (!reader.GetBoolean(2)) continue;
                    if (await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)) invalidCapture ??= captureId;
                    else owned.Add(reader.GetString(1));
                }
            }
            // What remains has no matching row, or its row reached a disposition that a restart would not inventory.
            if (retired is not null)
                foreach (var entry in retired) inventory.Retire(entry);
            if (invalidCapture is not null)
                throw new InvalidDataException(
                    $"The retained raw manifest of capture '{invalidCapture}' is invalid and prevents projected-scene stage ownership verification.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return owned;
    }

    // Retire only on dispositions that cannot be reversed while this journal is open: a write-off, or consumer
    // metadata that the recurring candidate query follows. Retention can delete a completed node, so canonical
    // completion releases the stage but keeps the entry.
    [SuppressMessage("Security", "CA2100", Justification = "Only fixed schema capability clauses are interpolated.")]
    internal static SqliteCommand CreateStageExceptionLookupCommand(
        SqliteConnection connection, SqliteTransaction? snapshot, bool hasExecutions, bool hasNodes)
    {
        var lookup = connection.CreateCommand();
        lookup.Transaction = snapshot;
        lookup.CommandText = $"""
            SELECT r.capture_id, json_extract(exception.value, '$.key'),
                   {RecoverableRawEvidence} AND (json_extract(exception.value, '$.unconditional') OR (
                       {(hasExecutions ? NoLiveExecution : "1")} AND {(hasNodes ? NoCanonicalCompletion : "1")}
                       AND NOT EXISTS (
                            SELECT 1 FROM capture_lane_work w WHERE w.raw_capture_row_id = r.raw_capture_row_id
                                AND w.lane_name = 'standard' AND w.state IN ('completed', 'abandoned')))) AS owned,
                   NOT ({RecoverableRawEvidence}) OR NOT json_extract(exception.value, '$.unconditional') AND NOT (
                       {(hasExecutions ? NoLiveExecution : "1")} AND NOT EXISTS (
                            SELECT 1 FROM capture_lane_work w WHERE w.raw_capture_row_id = r.raw_capture_row_id
                                AND w.lane_name = 'standard')) AS retired
            FROM json_each($exceptions) exception
            CROSS JOIN raw_captures r ON r.capture_id = json_extract(exception.value, '$.capture')
            WHERE r.manifest_sha256 = json_extract(exception.value, '$.hash');
            """;
        if (hasNodes) BindCanonicalSceneParameters(lookup);
        return lookup;
    }

    [SuppressMessage("Security", "CA2100", Justification = "Only fixed schema capability clauses are interpolated.")]
    internal static SqliteCommand CreateStageCandidateCommand(
        SqliteConnection connection, SqliteTransaction? snapshot, bool hasExecutions, bool hasNodes)
    {
        const string liveCandidates = """
            UNION
            SELECT r.raw_capture_row_id
            FROM processing_executions e INDEXED BY ix_processing_executions_status
            CROSS JOIN raw_captures r ON r.capture_id = e.capture_id
            WHERE e.execution_class = 'Live' AND e.status IN ('Pending', 'Running')
            """;
        // A legacy quarantine is ambiguous until its standard disposition is acknowledged.
        // Keep both raw lookups inside the indexed work sets, even when raw history dwarfs the backlog.
        var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = $"""
            WITH candidates(id) AS (
                SELECT w.raw_capture_row_id FROM capture_lane_work w INDEXED BY ix_capture_lane_work_backlog
                WHERE w.lane_name = 'standard' AND w.state IN ('pending', 'leased', 'retry_wait')
                {(hasExecutions ? liveCandidates : string.Empty)}
                UNION
                SELECT r.raw_capture_row_id
                FROM capture_lane_work w INDEXED BY ix_capture_lane_work_backlog
                CROSS JOIN raw_captures r ON r.raw_capture_row_id = w.raw_capture_row_id
                WHERE w.lane_name = 'standard' AND w.state = 'quarantined' AND {(hasExecutions ? NoLiveExecution : "1")}
            )
            SELECT r.capture_id, r.manifest_sha256, r.manifest_json
            FROM candidates c
            CROSS JOIN raw_captures r ON r.raw_capture_row_id = c.id
            WHERE {RecoverableRawEvidence} AND {(hasNodes ? NoCanonicalCompletion : "1")};
            """;
        if (hasNodes) BindCanonicalSceneParameters(command);
        return command;
    }

    private static SqliteTransaction BeginStageReadSnapshot(SqliteConnection connection)
        => connection.BeginTransaction(deferred: true);

    private static void BindCanonicalSceneParameters(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$recipe", BuiltInProcessingRecipes.ProjectedScene.ToUpperInvariant());
        command.Parameters.AddWithValue("$prediction_node", ExposureCatalogPredictionProducts.StepAlias);
        command.Parameters.AddWithValue("$prediction_variant", ExposureCatalogPredictionProducts.Variant);
    }

    private static async Task<(bool HasExecutions, bool HasNodes)> ReadStageSchemaAsync(
        SqliteConnection connection, SqliteTransaction snapshot, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'processing_executions'),
                   EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'processing_nodes');
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    private static ArtifactManifestV2? ParseStageManifest(string captureId, string hash, byte[] json)
    {
        var parsed = CaptureContractJson.ParseManifest(json);
        return parsed.IsValid && parsed.Document?.Manifest is { } manifest &&
            manifest.Descriptor.Capture.CaptureId.ToString("N") == captureId &&
            CaptureContractJson.ComputeManifestSha256(json) == hash ? manifest : null;
    }

    private static string? ReadStageKey(ArtifactManifestV2 manifest)
        => manifest.Scene?.ProjectedSceneStageKey is { Length: 64 } key && key.All(Uri.IsHexDigit) ? key : null;
}
