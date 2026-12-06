using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Sqlite;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>The local SQLite journal for provider policy and raw bytes, independent of the activation pointer.</summary>
internal sealed class SmallBodyRefreshJournal(string rawIngressRoot)
{
    private const string DatabaseFile = "refresh.db";
    private const int MaximumStateBytes = 32 * 1024;
    private const int ApplicationId = 0x48565342;
    private static readonly JsonSerializerOptions StateJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private const string QuarantineOwner = "quarantine";
    private const string CreateSchema = """
                    CREATE TABLE refresh(singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
                        state BLOB NOT NULL CHECK(length(state) BETWEEN 1 AND 32768)) STRICT;
                    CREATE TABLE wire(sha256 TEXT PRIMARY KEY CHECK(length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9A-F]*'),
                        bytes BLOB NOT NULL CHECK(length(bytes) BETWEEN 1 AND 2097152)) STRICT;
                    CREATE TABLE wire_reference(owner TEXT NOT NULL, sha256 TEXT NOT NULL REFERENCES wire(sha256),
                        PRIMARY KEY(owner, sha256)) STRICT;
                    PRAGMA application_id = 1213616962;
                    PRAGMA user_version = 1;
                    """;
    private readonly string _rawIngressRoot = Path.GetFullPath(rawIngressRoot);

    internal SmallBodyRefreshState Read()
    {
        var path = Path.Combine(_rawIngressRoot, SmallBodySnapshotStore.DirectoryName, DatabaseFile);
        if (!File.Exists(path) && new FileInfo(path).LinkTarget is null)
            return new();

        using var connection = Open();
        return Read(connection, null);
    }

    internal (SmallBodyRefreshState State, SmallBodyRefreshOutcome? Skipped) Begin(DateTimeOffset now, TimeSpan interval,
        DateTimeOffset nextPermitted, bool scheduled, string? runKey, string? revisionHash)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var state = Read(connection, transaction);
        if (state.Halt is not null)
            return (state, SmallBodyRefreshOutcome.Halted);
        var minimumInterval = scheduled && interval > SmallBodyOptions.ProviderFloor ? interval : SmallBodyOptions.ProviderFloor;
        if (now - state.LastAttemptUtc < minimumInterval || now < state.NextPermittedUtc)
            return (state, SmallBodyRefreshOutcome.NotDue);

        var next = state with
        {
            LastAttemptUtc = now,
            NextPermittedUtc = nextPermitted,
            InProgress = true,
            PendingManifestSha256 = null,
            LastRunKey = runKey,
            RevisionHash = revisionHash,
            Failures = []
        };
        Write(connection, transaction, next);
        transaction.Commit();
        return (next, null);
    }

    internal void Save(SmallBodyRefreshState state, IReadOnlyList<SmallBodyRawResponse>? quarantine = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (quarantine is not null)
        {
            using var remove = connection.CreateCommand();
            remove.Transaction = transaction;
            remove.CommandText = "DELETE FROM wire_reference WHERE owner = 'quarantine'";
            remove.ExecuteNonQuery();
            StageRaw(connection, transaction, QuarantineOwner, quarantine);
        }
        Write(connection, transaction, state);
        transaction.Commit();
    }

    internal SmallBodyRefreshState? Resume(DateTimeOffset expectedHaltSinceUtc)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = Read(connection, transaction);
        if (current.Halt?.SinceUtc != expectedHaltSinceUtc)
            return null;
        var state = current with
        {
            Halt = null,
            ConsecutiveRateLimits = 0,
            ConsecutiveFormatFailures = 0,
            Outcome = current.Outcome == SmallBodyRefreshOutcome.Halted ? SmallBodyRefreshOutcome.AllFailed : current.Outcome
        };
        Write(connection, transaction, state);
        transaction.Commit();
        return state;
    }

    internal void StageRaw(string attempt, IEnumerable<SmallBodyRawResponse> responses)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        StageRaw(connection, transaction, attempt, responses);
        transaction.Commit();
    }

    private static void StageRaw(SqliteConnection connection, SqliteTransaction transaction, string owner,
        IEnumerable<SmallBodyRawResponse> responses)
    {
        foreach (var response in responses)
        {
            var hash = Convert.ToHexString(SHA256.HashData(response.WireBytes.Span));
            if (hash != response.Descriptor.RawSha256 || response.WireBytes.Length != response.Descriptor.RawBytes)
                throw new InvalidDataException("Small-body wire bytes differ from their descriptor.");
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO wire(sha256, bytes) VALUES($hash, $bytes) ON CONFLICT(sha256) DO NOTHING;
                INSERT INTO wire_reference(owner, sha256) VALUES($owner, $hash) ON CONFLICT DO NOTHING;
                """;
            command.Parameters.AddWithValue("$hash", response.Descriptor.RawSha256);
            command.Parameters.AddWithValue("$bytes", response.WireBytes.ToArray());
            command.Parameters.AddWithValue("$owner", owner);
            command.ExecuteNonQuery();
            command.CommandText = "SELECT bytes = $bytes FROM wire WHERE sha256 = $hash";
            if ((long?)command.ExecuteScalar() != 1)
                throw new InvalidDataException("Retained small-body wire bytes failed verification.");
        }
    }

    internal void SealRaw(string attempt, string manifestHash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO wire_reference(owner, sha256)
                SELECT $manifest, sha256 FROM wire_reference WHERE owner = $attempt ON CONFLICT DO NOTHING;
            """;
        command.Parameters.AddWithValue("$manifest", manifestHash);
        command.Parameters.AddWithValue("$attempt", attempt);
        command.ExecuteNonQuery();
    }

    internal void PruneRaw(IEnumerable<string> retained)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM wire_reference WHERE owner <> 'quarantine' AND owner NOT IN (SELECT value FROM json_each($retained));
            DELETE FROM wire WHERE sha256 NOT IN (SELECT sha256 FROM wire_reference);
            """;
        command.Parameters.AddWithValue("$retained", JsonSerializer.Serialize(retained));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var root = PhysicalRoot.Open(_rawIngressRoot);
        var storage = root.Resolve(SmallBodySnapshotStore.DirectoryName);
        AtomicPublisher.EnsureDirectory(root, storage);
        var directory = PhysicalRoot.Open(storage);
        var path = directory.Resolve(DatabaseFile);
        directory.Resolve(DatabaseFile + "-wal");
        directory.Resolve(DatabaseFile + "-shm");

        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
                ForeignKeys = true,
                DefaultTimeout = 5
            }.ToString());
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA application_id";
            var applicationId = (long)command.ExecuteScalar()!;
            command.CommandText = "PRAGMA user_version";
            var version = (long)command.ExecuteScalar()!;
            if (version == 0 && applicationId == 0)
            {
                command.CommandText = CreateSchema;
                command.ExecuteNonQuery();
            }
            else if (version != 1 || applicationId != ApplicationId)
            {
                throw new InvalidDataException("Invalid small-body refresh journal identity.");
            }
            transaction.Commit();

            var opened = connection;
            SqliteConnectionConfigurationGate.Run(() =>
            {
                using var configuration = opened.CreateCommand();
                configuration.CommandText = "PRAGMA journal_mode = WAL";
                if ((string?)configuration.ExecuteScalar() != "wal")
                    throw new InvalidDataException("Small-body refresh journal cannot enable WAL.");
                configuration.CommandText = "PRAGMA synchronous = FULL";
                configuration.ExecuteNonQuery();
            });
            connection = null; // The caller owns the open connection.
            return opened;
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private static SmallBodyRefreshState Read(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT state FROM refresh WHERE singleton = 1";
        var bytes = (byte[]?)command.ExecuteScalar();
        if (bytes is null)
            return new();
        if (bytes.Length is 0 or > MaximumStateBytes)
            throw new InvalidDataException("Invalid small-body refresh state size.");
        var state = JsonSerializer.Deserialize<SmallBodyRefreshState>(bytes, StateJson);
        if (state is null || !Enum.IsDefined(state.Outcome) || state.ConsecutiveRateLimits < 0 || state.ConsecutiveFormatFailures < 0 ||
            state.InProgress && state.LastAttemptUtc is null || state.NextPermittedUtc < state.LastAttemptUtc ||
            state.PendingManifestSha256 is { } pending && !SmallBodySnapshotStore.IsHash(pending) ||
            state.WatchlistOverride is { } targets && (targets.IsDefault || !SmallBodyOptions.IsValidWatchlist(targets)))
            throw new InvalidDataException("Invalid small-body refresh state.");
        return state;
    }

    private static void Write(SqliteConnection connection, SqliteTransaction transaction, SmallBodyRefreshState state)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO refresh(singleton, state) VALUES(1, $state)
            ON CONFLICT(singleton) DO UPDATE SET state = excluded.state;
            """;
        command.Parameters.AddWithValue("$state", JsonSerializer.SerializeToUtf8Bytes(state, StateJson));
        command.ExecuteNonQuery();
    }
}
