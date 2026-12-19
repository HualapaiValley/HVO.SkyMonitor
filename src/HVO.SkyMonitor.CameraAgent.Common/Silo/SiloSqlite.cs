using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using HVO.SkyMonitor.CameraAgent.Common.Sqlite;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Identity of one application-owned SQLite format: application ID, user version and format row.</summary>
internal sealed record SiloSqliteFormat(string Format, int ApplicationId, int UserVersion, string SchemaSql, string Subject)
{
    private readonly Lazy<IReadOnlyList<SiloSchemaRow>> _definitions = new(() => SiloSqlite.CanonicalDefinitions(SchemaSql));

    public IReadOnlyList<SiloSchemaRow> Definitions => _definitions.Value;

    internal string? OptionalMetadataKey { get; init; }
}

/// <summary>Only the trusted in-memory DDL supplies cached rows. Compare each field independently.</summary>
internal sealed class SiloSchemaRow(SqliteDataReader canonical)
{
    private readonly byte[] _type = Text(canonical, 0).ToArray();
    private readonly byte[] _name = Text(canonical, 1).ToArray();
    private readonly byte[] _table = Text(canonical, 2).ToArray();
    private readonly byte[]? _sql = canonical.IsDBNull(3) ? null : Text(canonical, 3).ToArray();

    internal bool Matches(SqliteDataReader reader) =>
        Matches(reader, 0, _type) && Matches(reader, 1, _name) && Matches(reader, 2, _table) &&
        (_sql is null ? reader.IsDBNull(3) : Matches(reader, 3, _sql));

    private static bool Matches(SqliteDataReader reader, int column, ReadOnlySpan<byte> expected) =>
        raw.sqlite3_column_type(reader.Handle, column) == raw.SQLITE_TEXT && Text(reader, column).SequenceEqual(expected);

    // SQLite owns these bytes. Request UTF-8 even for a UTF-16 database, then compare the entire
    // length (including embedded NULs) before stepping or disposing the current statement.
    internal static ReadOnlySpan<byte> Text(SqliteDataReader reader, int column)
    {
        var statement = reader.Handle;
        _ = raw.sqlite3_column_bytes(statement, column);
        return raw.sqlite3_column_blob(statement, column);
    }
}

internal static class SiloSqlite
{
    private const int BusyTimeoutSeconds = 5;

    internal static async ValueTask CheckBeforeOpenAsync(string path, SiloSqliteFormat format,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        _ = await InspectAsync(path, format, metadata, Path.GetDirectoryName(path)!, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<SqliteConnection> OpenForInitializationAsync(string path, SiloSqliteFormat format,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = SiloFiles.Capture(path, path + "-wal", path + "-shm", path + "-journal");
        var exists = File.Exists(path);
        await CheckBeforeOpenAsync(path, format, metadata, cancellationToken).ConfigureAwait(false);
        files.RequireUnchanged();
        cancellationToken.ThrowIfCancellationRequested();
        if (!exists) SiloFiles.CreateNew(path);
        return await OpenAsync(path, SqliteOpenMode.ReadWrite, cancellationToken, protect: true).ConfigureAwait(false);
    }

    internal static ValueTask<SqliteConnection> OpenImmutableAsync(string path, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/');
        var escapedPath = string.Join('/', fullPath.Split('/').Select(Uri.EscapeDataString));
        return OpenAsync(path, SqliteOpenMode.ReadOnly, cancellationToken, immutableUri: $"file:{escapedPath}?immutable=1");
    }

    /// <summary>
    /// Check the header only when there is no recovery file that could supersede it.
    /// </summary>
    private static void CheckHeader(string path, SiloSqliteFormat format)
    {
        if (!File.Exists(path))
        {
            return;
        }
        var header = new byte[100];
        int read;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (stream.Length == 0)
            {
                return;
            }
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        }
        if (read < header.Length || !header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
        {
            throw new SiloFormatRefusedException(format.Subject, "not an SQLite database", format.Format, sqlite: true);
        }
        var applicationId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(68, 4));
        var userVersion = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(60, 4));
        if ((applicationId, userVersion) is (0, 0))
        {
            return;
        }
        if (applicationId != format.ApplicationId || userVersion != format.UserVersion)
        {
            throw new SiloFormatRefusedException(format.Subject,
                string.Create(CultureInfo.InvariantCulture, $"application_id 0x{applicationId:X8}, user_version {userVersion}"),
                format.Format, sqlite: true);
        }
    }

    private static readonly string BusyTimeoutPragma =
        string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout = {BusyTimeoutSeconds * 1000};");

    public static ValueTask<SqliteConnection> OpenAsync(string path, CancellationToken cancellationToken) =>
        OpenAsync(path, SqliteOpenMode.ReadWriteCreate, cancellationToken);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only internal constant PRAGMA statements with a constant numeric bound are executed.")]
    internal static async ValueTask<SqliteConnection> OpenAsync(string path, SqliteOpenMode mode, CancellationToken cancellationToken,
        bool protect = false, string? immutableUri = null)
    {
        var connection = new SiloConnection(path, new SqliteConnectionStringBuilder
        {
            DataSource = immutableUri ?? path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = BusyTimeoutSeconds
        }.ToString(), immutableUri is not null);
        await SqliteConnectionConfigurationGate.OpenAndConfigureAsync(connection, async (configured, token) =>
        {
            // A close after a refused or cancelled validation must not checkpoint committed WAL pages.
            if (protect) SetCheckpointOnClose(configured, enabled: false);
            using var command = configured.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema = OFF;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = BusyTimeoutPragma;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = "PRAGMA synchronous = FULL;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = "PRAGMA foreign_keys = ON;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        CameraAgentWorkloadTelemetry.RecordSiloSqliteOpen();
        return connection;
    }

    internal static void SetCheckpointOnClose(SqliteConnection connection, bool enabled)
    {
        const int NoCheckpointOnClose = 1006;
        var flag = enabled ? 0 : 1;
        if (SQLitePCL.raw.sqlite3_db_config(connection.Handle, NoCheckpointOnClose, flag, out var actual) != SQLitePCL.raw.SQLITE_OK ||
            actual != flag)
            throw new InvalidOperationException("Could not protect the Silo WAL during validation.");
    }

    /// <summary>
    /// Create the schema in an empty database, or prove an existing one is exactly this format and binding, then enable
    /// WAL. Verification precedes every write, so an unsupported database is refused unchanged.
    /// </summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only internal constant schema and PRAGMA statements are executed.")]
    public static async ValueTask EnsureSchemaAsync(
        SqliteConnection connection, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        using (var transaction = BeginImmediate(connection))
        {
            if (!await ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
            {
                await ExecuteAsync(connection, transaction, format.SchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, string.Create(CultureInfo.InvariantCulture,
                    $"PRAGMA application_id = {format.ApplicationId};"), cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, string.Create(CultureInfo.InvariantCulture,
                    $"PRAGMA user_version = {format.UserVersion};"), cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, "INSERT INTO silo_meta(key, value) VALUES('format', $value);",
                    cancellationToken, ("$value", format.Format)).ConfigureAwait(false);
                foreach (var (key, value) in metadata)
                {
                    await ExecuteAsync(connection, transaction, "INSERT INTO silo_meta(key, value) VALUES($key, $value);",
                        cancellationToken, ("$key", key), ("$value", value)).ConfigureAwait(false);
                }
                if (!await ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidDataException(format.Subject + " did not validate after creation.");
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        SetCheckpointOnClose(connection, enabled: true);
        string? mode = null;
        await SqliteConnectionConfigurationGate.RunAsync(async () =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            mode = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(format.Subject + " could not enable write-ahead logging.");
        }
    }

    /// <summary>
    /// Prove a database is exactly this format and binding. False means it is empty and may be created; any other
    /// content is refused. It reads through the connection, so committed pages still in a WAL are what it judges.
    /// </summary>
    internal static async ValueTask<bool> ValidateAsync(
        SqliteConnection connection, SqliteTransaction transaction, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        var applicationId = await ScalarLongAsync(connection, transaction, "PRAGMA application_id;", cancellationToken).ConfigureAwait(false);
        var userVersion = await ScalarLongAsync(connection, transaction, "PRAGMA user_version;", cancellationToken).ConfigureAwait(false);
        if ((applicationId, userVersion) == (0, 0))
        {
            return await MatchesSchemaAsync(connection, transaction, [], cancellationToken).ConfigureAwait(false)
                ? false
                : throw new SiloFormatRefusedException(format.Subject, "unversioned schema objects", format.Format, sqlite: true);
        }
        if (applicationId != format.ApplicationId || userVersion != format.UserVersion)
        {
            throw new SiloFormatRefusedException(format.Subject,
                string.Create(CultureInfo.InvariantCulture, $"application_id 0x{applicationId:X8}, user_version {userVersion}"),
                format.Format, sqlite: true);
        }
        if (!await MatchesSchemaAsync(connection, transaction, format.Definitions, cancellationToken).ConfigureAwait(false))
            throw new SiloFormatRefusedException(format.Subject, "a drifted schema", format.Format, sqlite: true);
        await ValidateMetadataAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Judge the committed image. Inspect unopened databases immutably or recover on a private copy.
    /// When a local client is open use SQLite's own read-only snapshot and preserve its locks. Returns false
    /// when there is no database or it is empty; refuses any other format or binding. SQLite never opens the original for writing. The
    /// copy is named for the file it inspects (<c>&lt;file&gt;.inspect-&lt;id&gt;</c>), so scratch a crash leaves is
    /// attributable and recovery removes it. A WAL still beside another name, as an interrupted retirement leaves it, is
    /// named explicitly. Copy callbacks can reopen the source. A callback that only reads the supplied snapshot can
    /// opt out of reopening to keep the reservation and read an immutable main directly when there are no sidecars.
    /// </summary>
    public static async ValueTask<bool> InspectAsync(
        string path, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata, string scratchDirectory,
        CancellationToken cancellationToken, string? walPath = null,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask>? inspect = null,
        Func<string, CancellationToken, ValueTask>? inspectCopy = null, string? journalPath = null,
        bool inspectMayReopenSource = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wal = walPath ?? path + "-wal";
        var journal = journalPath ?? path + "-journal";
        using var inspection = SiloFileLease.BeginInspection(path, wal, journal, out var files);
        if (!File.Exists(path))
        {
            if (File.Exists(wal) || File.Exists(journal) || File.Exists(path + "-shm"))
                throw new SiloFormatRefusedException(format.Subject, "recovery files without a database", format.Format, sqlite: true);
            return false;
        }
        if (File.Exists(wal) && File.Exists(journal) ||
            new FileInfo(path).Length == 0 && (File.Exists(wal) && new FileInfo(wal).Length > 0 ||
                File.Exists(journal) && new FileInfo(journal).Length > 0))
            throw new SiloFormatRefusedException(format.Subject, "ambiguous recovery files", format.Format, sqlite: true);
        if (inspection.UsesSqlite)
        {
            // SQLite's own VFS coordinates descriptor lifetime with the live client. A raw header
            // read, immutable open or File.Copy here could silently unlock its transaction.
            if (wal != path + "-wal" || journal != path + "-journal" || inspectCopy is not null)
                throw SiloFileLease.Busy();
            using var live = await OpenAsync(path, SqliteOpenMode.ReadOnly, cancellationToken, protect: true).ConfigureAwait(false);
            using var snapshot = BeginReadSnapshot(live);
            var valid = await ValidateAsync(live, snapshot, format, metadata, cancellationToken).ConfigureAwait(false);
            if (valid && inspect is not null)
                await inspect(live, snapshot, cancellationToken).ConfigureAwait(false);
            return valid;
        }
        if (!File.Exists(wal) && !File.Exists(journal) && !File.Exists(path + "-shm"))
        {
            CheckHeader(path, format);
            if (inspectCopy is null && (inspect is null || !inspectMayReopenSource))
            {
                // No recovery page can supersede the main. Read the snapshot directly.
                using var read = await OpenImmutableAsync(path, cancellationToken).ConfigureAwait(false);
                using var snapshot = BeginReadSnapshot(read);
                var valid = await ValidateAsync(read, snapshot, format, metadata, cancellationToken).ConfigureAwait(false);
                if (valid && inspect is not null)
                    await inspect(read, snapshot, cancellationToken).ConfigureAwait(false);
                files.RequireUnchanged();
                return valid;
            }
        }
        Directory.CreateDirectory(scratchDirectory);
        var copy = Path.Combine(scratchDirectory, Path.GetFileName(path) + SiloCatalogFiles.InspectionInfix + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(path, copy);
            if (File.Exists(wal))
            {
                File.Copy(wal, copy + "-wal");
            }
            if (File.Exists(journal))
            {
                File.Copy(journal, copy + "-journal");
            }
            files.RequireUnchanged();
            // Keep local opens from changing the source sidecars before the final stamp check.
            // Callbacks can reopen the source, so release before them and still check for changes.
            if (inspectCopy is not null || inspect is not null && inspectMayReopenSource) inspection.Dispose();
            var connection = await OpenAsync(copy, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                using var transaction = BeginImmediate(connection);
                if (!await ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
                {
                    files.RequireUnchanged();
                    return false;
                }
                if (inspect is not null)
                    await inspect(connection, transaction, cancellationToken).ConfigureAwait(false);
            }
            if (inspectCopy is not null)
                await inspectCopy(copy, cancellationToken).ConfigureAwait(false);
            files.RequireUnchanged();
            return true;
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
            {
                File.Delete(copy + suffix);
            }
        }
    }

    internal static IReadOnlyList<SiloSchemaRow> CanonicalDefinitions(string schemaSql)
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using (var command = CreateCommand(connection, null, schemaSql))
        {
            command.ExecuteNonQuery();
        }
        using var definitions = CreateCommand(connection, null, DefinitionsSql);
        using var reader = definitions.ExecuteReader();
        var result = new List<SiloSchemaRow>();
        while (reader.Read())
        {
            result.Add(new SiloSchemaRow(reader));
        }
        return result;
    }

    // Compare even implicit indexes (NULL sql) with those SQLite creates from the canonical DDL.
    // ANALYZE and a dropped AUTOINCREMENT table can leave engine-owned tables behind. Neither a
    // name prefix nor NULL sql alone proves that an object is one of them.
    private const string DefinitionsSql = """
        SELECT type, name, tbl_name, sql FROM sqlite_schema
        WHERE NOT (type = 'table' AND name = tbl_name AND rootpage > 0 AND sql IS NOT NULL AND (
            (name = 'sqlite_sequence' AND sql = 'CREATE TABLE sqlite_sequence(name,seq)') OR
            (name = 'sqlite_stat1' AND sql = 'CREATE TABLE sqlite_stat1(tbl,idx,stat)') OR
            (name = 'sqlite_stat4' AND sql = 'CREATE TABLE sqlite_stat4(tbl,idx,neq,nlt,ndlt,sample)')))
        ORDER BY type, name;
        """;

    private static async ValueTask<bool> MatchesSchemaAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<SiloSchemaRow> expected, CancellationToken cancellationToken)
    {
        using var command = CreateCommand(connection, transaction, DefinitionsSql);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var index = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (index == expected.Count || !expected[index++].Matches(reader))
                return false;
        }
        return index == expected.Count;
    }

    private static async ValueTask ValidateMetadataAsync(SqliteConnection connection, SqliteTransaction transaction,
        SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        // Track only the owner's required rows. Preserve diagnostic priority regardless of storage order.
        var expected = metadata.ToArray();
        var matched = new bool[expected.Length];
        var hasFormat = false;
        var extra = false;
        using var command = CreateCommand(connection, transaction, "SELECT key, value FROM silo_meta;");
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = SiloSchemaRow.Text(reader, 0);
            if (key.SequenceEqual("format"u8))
            {
                var value = SiloSchemaRow.Text(reader, 1);
                if (!EqualsOrdinal(value, format.Format))
                {
                    // The catalog and writer allow 512 characters. Never echo an unbounded foreign value.
                    var found = value.Length <= 4 * 512 ? Encoding.UTF8.GetString(value) : "oversized format value";
                    throw new SiloFormatRefusedException(format.Subject, found, format.Format, sqlite: true);
                }
                hasFormat = true;
                continue;
            }
            if (format.OptionalMetadataKey is { } optional && EqualsOrdinal(key, optional)) continue;
            var index = 0;
            while (index < expected.Length && !EqualsOrdinal(key, expected[index].Key)) index++;
            if (index == expected.Length) extra = true;
            else matched[index] = EqualsOrdinal(SiloSchemaRow.Text(reader, 1), expected[index].Value);
        }

        if (!hasFormat)
            throw new SiloFormatRefusedException(format.Subject, null, format.Format, sqlite: true);
        for (var i = 0; i < expected.Length; i++)
        {
            if (!matched[i])
                throw new SiloConflictException("silo.binding-mismatch", string.Create(CultureInfo.InvariantCulture,
                    $"{format.Subject} belongs to another instance or storage binding ({expected[i].Key}); it was left unchanged."));
        }
        if (extra)
            throw new SiloFormatRefusedException(format.Subject, "unexpected binding metadata", format.Format, sqlite: true);
    }

    private static bool EqualsOrdinal(ReadOnlySpan<byte> text, ReadOnlySpan<char> expected)
    {
        Span<char> buffer = stackalloc char[128];
        while (true)
        {
            var status = Utf8.ToUtf16(text, buffer, out var consumed, out var written, replaceInvalidSequences: false);
            if (!expected.StartsWith(buffer[..written])) return false;
            if (status != OperationStatus.DestinationTooSmall)
                return status == OperationStatus.Done && written == expected.Length;
            text = text[consumed..];
            expected = expected[written..];
        }
    }

    [SuppressMessage("Reliability", "CA1849:Call async methods when in an async method",
        Justification = "Microsoft.Data.Sqlite exposes immediate transactions only through the synchronous overload.")]
    public static SqliteTransaction BeginImmediate(SqliteConnection connection) => connection.BeginTransaction(deferred: false);

    [SuppressMessage("Reliability", "CA1849:Call async methods when in an async method",
        Justification = "Only this overload lets a read snapshot defer locking until its first read.")]
    internal static SqliteTransaction BeginReadSnapshot(SqliteConnection connection) => connection.BeginTransaction(deferred: true);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only internal constant statement text is passed; values remain parameterized.")]
    public static SqliteCommand CreateCommand(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    public static async ValueTask<int> ExecuteAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<long> ScalarLongAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public static async ValueTask<string?> ScalarStringAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    public static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static long? NullableLong(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static long Ticks(DateTimeOffset value) => value.UtcTicks;

    public static DateTimeOffset FromTicks(long ticks) => new(ticks, TimeSpan.Zero);
}
