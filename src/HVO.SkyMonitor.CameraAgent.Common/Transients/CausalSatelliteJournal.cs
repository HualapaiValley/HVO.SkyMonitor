using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Sqlite;
using HVO.SkyMonitor.LocalFiles;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

public enum CausalSatelliteWorkState { Pending, Completed, Dropped, Failed }

/// <summary>Local assessment history. The caller supplies the authenticated operator identity.</summary>
public interface ICausalSatelliteAssessmentJournal
{
    ValueTask<CausalSatelliteWorkState?> ReadWorkStateAsync(Guid captureId, string extractionSha256, CancellationToken cancellationToken);
    ValueTask<CausalSatelliteAssessmentV1?> ReadAssessmentAsync(string sha256, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<string>> ReadAssessmentIdsAsync(Guid captureId, string? afterSha256, CancellationToken cancellationToken);
    ValueTask AppendCorrectionAsync(CausalSatelliteCorrectionV1 correction, CancellationToken cancellationToken);
    ValueTask<CausalSatelliteCorrectionV1?> ReadCorrectionAsync(Guid correctionId, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<Guid>> ReadCorrectionIdsAsync(string assessmentSha256, Guid? afterCorrectionId, CancellationToken cancellationToken);
}

internal sealed record CausalSatelliteJob(CausalSatelliteExtractionV1 Input, DateTimeOffset ExpiresUtc, CausalSatelliteReason? Waiting, CausalSatellitePredictionPinV1? WaitingPin);

/// <summary>Independent V1 journal. The queue and original assessment commit share one FULL SQLite transaction.</summary>
internal sealed partial class CausalSatelliteJournal(string rawIngressRoot) : ICausalSatelliteAssessmentJournal, IDisposable
{
    internal const int QueueCapacity = 16;
    private const string Filename = "journal/causal-satellite-v1.db";
    private const string Store = "Causal satellite journal";
    private const int ApplicationId = 0x48564353; // HVCS
    private const int SchemaVersion = 1;
    private const int BusyTimeoutSeconds = 1;
    private const int MaximumWorkBytes = 1024 * 1024 + 64 * 1024;
    private const int MaximumPinBytes = 64 * 1024;
    private const int PageSize = 100;
    public void Dispose() => initializeGate.Dispose();

    private readonly string root = Path.GetFullPath(rawIngressRoot);
    private readonly SemaphoreSlim initializeGate = new(1);
    private volatile bool initialized;

    internal async ValueTask<(CausalSatelliteWorkState State, bool Inserted)> AdmitAsync(CausalSatelliteExtractionV1 input,
        DateTimeOffset now, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        if (input.Extraction.Background.Kind != TransientTemporalBackgroundKind.CausalProvisional || input.Extraction.CenteredContextConverged)
            throw new ArgumentException("Live satellite work requires a causal extraction.", nameof(input));
        var bytes = HVO.SkyMonitor.Astronomy.OrbitalContract.SerializeCanonical(input);
        if (bytes.Length > MaximumWorkBytes)
            throw new ArgumentException("Causal satellite job exceeds the journal byte limit.", nameof(input));
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var dbTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = (SqliteTransaction)dbTransaction;
        var capture = input.Capture.CaptureId.ToString("N");
        var extraction = input.Extraction.ExtractionIdentitySha256;
        using var existing = Command(connection, transaction, """
            SELECT state, payload FROM work WHERE capture = $capture AND extraction = $extraction
            """, ("$capture", capture), ("$extraction", extraction));
        using var reader = await existing.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = (CausalSatelliteWorkState)reader.GetInt32(0);
            if (state == CausalSatelliteWorkState.Pending && !(await reader.GetFieldValueAsync<byte[]>(1, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("Causal satellite work identity already has different inputs.");
            return (state, false);
        }
        await reader.DisposeAsync().ConfigureAwait(false);
        using var count = Command(connection, transaction, "SELECT COUNT(*) FROM work WHERE state = 0");
        var pending = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        var admitted = pending < QueueCapacity;
        var next = admitted ? CausalSatelliteWorkState.Pending : CausalSatelliteWorkState.Dropped;
        using var insert = Command(connection, transaction, """
            INSERT INTO work(capture, extraction, state, ready_ticks, expires_ticks, payload)
            VALUES($capture, $extraction, $state, $ready, $expires, $payload)
            """, ("$capture", capture), ("$extraction", extraction), ("$state", (int)next),
            ("$ready", now.UtcTicks), ("$expires", expires.UtcTicks), ("$payload", admitted ? bytes : DBNull.Value));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (next, true);
    }

    internal async ValueTask<CausalSatelliteJob?> ReadNextAsync(DateTimeOffset now, CancellationToken cancellationToken, ILogger? logger = null)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            using var command = Command(connection, null, """
                SELECT rowid, capture, extraction, expires_ticks, waiting_reason, waiting_pin IS NOT NULL,
                    CASE WHEN typeof(payload) = 'blob' AND length(payload) BETWEEN 1 AND $work_limit THEN payload END,
                    CASE WHEN typeof(waiting_pin) = 'blob' AND length(waiting_pin) BETWEEN 1 AND $pin_limit THEN waiting_pin END
                FROM work WHERE state = 0 AND ready_ticks <= $now ORDER BY ready_ticks, rowid LIMIT 1
                """, ("$now", now.UtcTicks), ("$work_limit", MaximumWorkBytes), ("$pin_limit", MaximumPinBytes));
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            var rowId = reader.GetInt64(0);
            try
            {
                var payload = await reader.GetFieldValueAsync<byte[]>(6, cancellationToken).ConfigureAwait(false);
                var input = CaptureOrbitalPredictionJson.Deserialize<CausalSatelliteExtractionV1>(payload);
                if (input.Capture is null || input.Extraction is null || input.Detector is null || input.ObservationIds is null ||
                    input.Capture.CaptureId.ToString("N") != reader.GetString(1) || input.Extraction.ExtractionIdentitySha256 != reader.GetString(2))
                    throw new InvalidDataException("Causal satellite work identity mismatch.");
                var expires = new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero);
                var waiting = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                    ? (CausalSatelliteReason?)null : (CausalSatelliteReason)reader.GetInt32(4);
                if (waiting is { } reason && !Enum.IsDefined(reason))
                    throw new InvalidDataException("Invalid causal satellite waiting reason.");
                var pin = reader.GetBoolean(5) ? CaptureOrbitalPredictionJson.Deserialize<CausalSatellitePredictionPinV1>(
                    await reader.GetFieldValueAsync<byte[]>(7, cancellationToken).ConfigureAwait(false)) : null;
                return new(input, expires, waiting, pin);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                using var quarantine = Command(connection, null, """
                    UPDATE work SET state = $failed, payload = NULL, waiting_pin = NULL WHERE rowid = $row AND state = 0
                    """, ("$row", rowId), ("$failed", (int)CausalSatelliteWorkState.Failed));
                if (await quarantine.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 0 && logger is not null)
                    Quarantined(logger, rowId, error);
            }
        }
    }

    [LoggerMessage(EventId = 5753, Level = LogLevel.Warning, Message = "Quarantined corrupt causal satellite work row {RowId}.")]
    private static partial void Quarantined(ILogger logger, long rowId, Exception exception);

    internal async ValueTask FailAsync(CausalSatelliteJob job, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = Command(connection, null, """
            UPDATE work SET state = $failed, payload = NULL, waiting_pin = NULL WHERE capture = $capture AND extraction = $extraction AND state = 0
            """, ("$capture", job.Input.Capture.CaptureId.ToString("N")), ("$extraction", job.Input.Extraction.ExtractionIdentitySha256),
            ("$failed", (int)CausalSatelliteWorkState.Failed));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask DeferAsync(CausalSatelliteJob job, DateTimeOffset until, CausalSatelliteReason reason,
        CausalSatellitePredictionPinV1? pin, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = Command(connection, null, """
            UPDATE work SET ready_ticks = $ready, waiting_reason = $reason, waiting_pin = coalesce($pin, waiting_pin) WHERE capture = $capture AND extraction = $extraction AND state = 0
            """, ("$ready", Math.Min(until.UtcTicks, job.ExpiresUtc.UtcTicks)), ("$reason", (int)reason),
            ("$pin", pin is null ? DBNull.Value : HVO.SkyMonitor.Astronomy.OrbitalContract.SerializeCanonical(pin)),
            ("$capture", job.Input.Capture.CaptureId.ToString("N")), ("$extraction", job.Input.Extraction.ExtractionIdentitySha256));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<string?> CompleteAsync(CausalSatelliteAssessmentV1 assessment, CancellationToken cancellationToken,
        Action? beforeCommit = null)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var dbTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = (SqliteTransaction)dbTransaction;
        using var update = Command(connection, transaction, """
            UPDATE work SET state = 1, payload = NULL, waiting_pin = NULL WHERE capture = $capture AND extraction = $extraction AND state = 0
            """, ("$capture", assessment.Capture.CaptureId.ToString("N")), ("$extraction", assessment.ExtractionIdentitySha256));
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) return null;
        var (id, _) = await AppendAsync(connection, transaction, assessment, cancellationToken).ConfigureAwait(false);
        beforeCommit?.Invoke();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    internal async ValueTask<(string Id, bool Inserted)> AppendAssessmentAsync(CausalSatelliteAssessmentV1 assessment, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await AppendAsync(connection, null, assessment, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<(string Id, bool Inserted)> AppendAsync(SqliteConnection connection, SqliteTransaction? transaction,
        CausalSatelliteAssessmentV1 assessment, CancellationToken cancellationToken)
    {
        var bytes = CausalSatelliteAssociationJson.Serialize(assessment);
        var id = ProcessingIdentity.ComputePayloadSha256(bytes);
        using var command = Command(connection, transaction, """
            INSERT INTO assessment(identity, capture, payload) VALUES($identity, $capture, $payload)
            ON CONFLICT(identity) DO NOTHING
            """, ("$identity", id), ("$capture", assessment.Capture.CaptureId.ToString("N")), ("$payload", bytes));
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 0;
        if (!inserted)
            CheckSame(await ReadAssessmentBytesAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false), bytes);
        return (id, inserted);
    }

    public async ValueTask<CausalSatelliteWorkState?> ReadWorkStateAsync(Guid captureId, string extractionSha256, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = Command(connection, null, "SELECT state FROM work WHERE capture = $capture AND extraction = $extraction",
            ("$capture", captureId.ToString("N")), ("$extraction", extractionSha256));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long result ? (CausalSatelliteWorkState)result : null;
    }

    public async ValueTask<CausalSatelliteAssessmentV1?> ReadAssessmentAsync(string sha256, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAssessmentAsync(connection, null, sha256, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<string>> ReadAssessmentIdsAsync(Guid captureId, string? afterSha256, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadIdsAsync(connection, """
            SELECT identity FROM assessment WHERE capture = $owner AND identity > $after ORDER BY identity LIMIT $limit
            """, captureId.ToString("N"), afterSha256, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CausalSatelliteAssessmentV1?> ReadAssessmentAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string sha256, CancellationToken cancellationToken)
    {
        var bytes = await ReadAssessmentBytesAsync(connection, transaction, sha256, cancellationToken).ConfigureAwait(false);
        if (bytes is null) return null;
        if (ProcessingIdentity.ComputePayloadSha256(bytes) != sha256)
            throw new InvalidDataException("Causal satellite assessment checksum mismatch.");
        return CausalSatelliteAssociationJson.ParseAssessment(bytes);
    }

    private static async ValueTask<byte[]?> ReadAssessmentBytesAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string sha256, CancellationToken cancellationToken)
    {
        using var command = Command(connection, transaction, """
            SELECT CASE WHEN length(payload) BETWEEN 1 AND $limit THEN payload END
            FROM assessment WHERE identity = $id
            """, ("$id", sha256), ("$limit", CausalSatelliteAssociationJson.MaximumAssessmentBytes));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            null => null,
            byte[] bytes => bytes,
            _ => throw new InvalidDataException("Causal satellite assessment exceeds its canonical byte bound.")
        };
    }

    public async ValueTask AppendCorrectionAsync(CausalSatelliteCorrectionV1 correction, CancellationToken cancellationToken)
    {
        var bytes = CausalSatelliteAssociationJson.Serialize(correction);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var dbTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = (SqliteTransaction)dbTransaction;
        var existing = await ReadBytesAsync(connection, transaction, "SELECT payload FROM correction WHERE identity = $id",
            correction.CorrectionId.ToString("N"), cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            CheckSame(existing, bytes);
            return;
        }
        var assessment = await ReadAssessmentAsync(connection, transaction, correction.AssessmentSha256, cancellationToken).ConfigureAwait(false);
        var candidate = assessment?.Candidates.FirstOrDefault(c => c.CandidateId == correction.CandidateId);
        if (candidate is null || correction.TrackSha256 is { } track && !candidate.Alternatives.Any(a => a.TrackSha256 == track))
            throw new InvalidDataException("The correction does not identify a retained candidate and alternative.");
        if (correction.SupersedesCorrectionId is { } preceding)
        {
            var prior = await ReadCorrectionAsync(connection, transaction, preceding, cancellationToken).ConfigureAwait(false);
            if (prior is null || prior.AssessmentSha256 != correction.AssessmentSha256 || prior.CandidateId != correction.CandidateId ||
                prior.RecordedUtc >= correction.RecordedUtc)
                throw new InvalidDataException("The correction requires an earlier decision on the same assessment and candidate.");
        }
        using var command = Command(connection, transaction, """
            INSERT INTO correction(identity, assessment, predecessor, checksum, payload) VALUES($id, $assessment, $previous, $checksum, $payload)
            ON CONFLICT(predecessor) DO NOTHING
            """, ("$id", correction.CorrectionId.ToString("N")), ("$assessment", correction.AssessmentSha256),
            ("$previous", (object?)correction.SupersedesCorrectionId?.ToString("N") ?? DBNull.Value),
            ("$checksum", ProcessingIdentity.ComputePayloadSha256(bytes)), ("$payload", bytes));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            throw new InvalidDataException("The preceding correction already has a superseding decision.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CausalSatelliteCorrectionV1?> ReadCorrectionAsync(Guid correctionId, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadCorrectionAsync(connection, null, correctionId, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CausalSatelliteCorrectionV1?> ReadCorrectionAsync(SqliteConnection connection,
        SqliteTransaction? transaction, Guid correctionId, CancellationToken cancellationToken)
    {
        using var command = Command(connection, transaction, "SELECT checksum, payload FROM correction WHERE identity = $id",
            ("$id", correctionId.ToString("N")));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var bytes = await reader.GetFieldValueAsync<byte[]>(1, cancellationToken).ConfigureAwait(false);
        if (reader.GetString(0) != ProcessingIdentity.ComputePayloadSha256(bytes))
            throw new InvalidDataException("Causal satellite correction checksum mismatch.");
        var correction = CausalSatelliteAssociationJson.ParseCorrection(bytes);
        if (correction.CorrectionId != correctionId) throw new InvalidDataException("Causal satellite correction identity mismatch.");
        return correction;
    }

    public async ValueTask<IReadOnlyList<Guid>> ReadCorrectionIdsAsync(string assessmentSha256, Guid? afterCorrectionId,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var ids = await ReadIdsAsync(connection, """
            SELECT identity FROM correction WHERE assessment = $owner AND identity > $after ORDER BY identity LIMIT $limit
            """, assessmentSha256, afterCorrectionId?.ToString("N"), cancellationToken).ConfigureAwait(false);
        return ids.Select(static id => Guid.ParseExact(id, "N")).ToArray();
    }

    private static async ValueTask<IReadOnlyList<string>> ReadIdsAsync(SqliteConnection connection, string sql, string owner,
        string? after, CancellationToken cancellationToken)
    {
        using var command = Command(connection, null, sql, ("$owner", owner), ("$after", after ?? string.Empty), ("$limit", PageSize));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) ids.Add(reader.GetString(0));
        return ids;
    }

    private static async ValueTask<byte[]?> ReadBytesAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, string id, CancellationToken cancellationToken)
    {
        using var command = Command(connection, transaction, sql, ("$id", id));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    private static void CheckSame(byte[]? existing, byte[] expected)
    {
        if (existing is null || !existing.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Causal satellite journal identity already has a different payload.");
    }

    internal async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (!initialized)
        {
            await initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!initialized)
                {
                    PhysicalRoot.VerifyPath(root, Path.Combine(root, "journal"), "causal-satellite-journal");
                    Directory.CreateDirectory(root);
                    var path = ResolveDatabasePath();
                    SqliteSchemaBaseline.CheckBeforeOpen(path, Store, SchemaVersion, ApplicationId, BusyTimeoutSeconds);
                    Directory.CreateDirectory(Path.Combine(root, "journal"));
                    using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                    using var dbTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                    var transaction = (SqliteTransaction)dbTransaction;
                    if (SqliteSchemaBaseline.NeedsCreation(connection, transaction, Store, SchemaVersion, ApplicationId))
                    {
                        using var schema = Command(connection, transaction, """
                        CREATE TABLE work(
                            capture TEXT NOT NULL, extraction TEXT NOT NULL, state INTEGER NOT NULL,
                            ready_ticks INTEGER NOT NULL, expires_ticks INTEGER NOT NULL, payload BLOB, waiting_reason INTEGER, waiting_pin BLOB,
                            UNIQUE(capture, extraction));
                        CREATE INDEX work_pending ON work(ready_ticks) WHERE state = 0;
                        CREATE TABLE assessment(identity TEXT PRIMARY KEY, capture TEXT NOT NULL, payload BLOB NOT NULL);
                        CREATE INDEX assessment_capture ON assessment(capture, identity);
                        CREATE TABLE correction(
                            identity TEXT PRIMARY KEY, assessment TEXT NOT NULL, predecessor TEXT UNIQUE, checksum TEXT NOT NULL, payload BLOB NOT NULL);
                        CREATE INDEX correction_assessment ON correction(assessment, identity);
                        """ + SqliteSchemaBaseline.Stamp(SchemaVersion, ApplicationId));
                        await schema.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    initialized = true;
                }
            }
            finally { initializeGate.Release(); }
        }
    }

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    private string ResolveDatabasePath()
    {
        var physical = PhysicalRoot.Open(root);
        var path = physical.Resolve(Filename);
        _ = physical.Resolve(Filename + "-wal");
        _ = physical.Resolve(Filename + "-shm");
        _ = physical.Resolve(Filename + "-journal");
        return path;
    }

    private async ValueTask<SqliteConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = ResolveDatabasePath(),
            DefaultTimeout = BusyTimeoutSeconds,
            Pooling = false
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = Command(connection, null, "PRAGMA synchronous = FULL");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only fixed internal SQL literals enter this helper, with parameterized values.")]
    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
