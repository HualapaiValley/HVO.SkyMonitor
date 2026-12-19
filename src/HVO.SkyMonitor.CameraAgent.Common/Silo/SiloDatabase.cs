using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Runtime reads and writes must prove the current store. Only explicit initialization can create one.</summary>
internal sealed class SiloDatabase(string path, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata)
{
    private readonly AsyncLocal<ReusableConnection?> _publication = new();
    private readonly string _walPath = path + "-wal";
    private readonly string _sharedMemoryPath = path + "-shm";
    private readonly string _rollbackPath = path + "-journal";

    internal async ValueTask<SqliteConnection> OpenExistingAsync(CancellationToken cancellationToken) =>
        (await OpenValidatedAsync(forPublication: false, cancellationToken).ConfigureAwait(false)).Connection;

    internal async ValueTask WithPublicationConnectionAsync(Func<ValueTask> publish, CancellationToken cancellationToken)
    {
        if (_publication.Value is not null)
        {
            await publish().ConfigureAwait(false);
            return;
        }

        ReusableConnection reusable;
        using (CameraAgentWorkloadTelemetry.BeginSiloPhase("open"))
            reusable = await OpenValidatedAsync(forPublication: true, cancellationToken).ConfigureAwait(false);
        using var connection = reusable.Connection;
        // Only reuse a validated WAL file set whose stable identities can be checked without another SQLite open.
        if (reusable.Files is { Wal: not null, SharedMemory: not null, Rollback: null })
            _publication.Value = reusable;
        try
        {
            await publish().ConfigureAwait(false);
        }
        finally
        {
            _publication.Value = null;
        }
    }

    internal async ValueTask<ConnectionLease> RentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // SQLite connections are exclusive to their borrower. Nested or concurrent work gets its own verified open.
        var reusable = _publication.Value;
        if (reusable is null || Interlocked.Exchange(ref reusable.Borrowed, 1) != 0)
            return new(await OpenExistingAsync(cancellationToken).ConfigureAwait(false), null);
        try
        {
            if (ReadFiles() != reusable.Files) throw Changed();
            var connection = reusable.Connection;
            var version = await ReadDataVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
            if (version != reusable.DataVersion)
            {
                // Other connections may have committed schema or binding changes, even without changing the inode.
                SiloSqlite.SetCheckpointOnClose(connection, enabled: false);
                using var transaction = SiloSqlite.BeginReadSnapshot(connection);
                if (!await SiloSqlite.ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
                    throw Missing();
                if (ReadFiles() != reusable.Files) throw Changed();
                SiloSqlite.SetCheckpointOnClose(connection, enabled: true);
                reusable.DataVersion = version;
            }
            return new(connection, reusable);
        }
        catch
        {
            try
            {
                SiloSqlite.SetCheckpointOnClose(reusable.Connection, enabled: false);
            }
            finally
            {
                Volatile.Write(ref reusable.Borrowed, 0);
            }
            throw;
        }
    }

    private async ValueTask<ReusableConnection> OpenValidatedAsync(bool forPublication, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = SiloFiles.Identity(path) ?? throw Missing();
        if (!await SiloSqlite.InspectAsync(path, format, metadata, Path.GetDirectoryName(path)!, cancellationToken).ConfigureAwait(false))
            throw Missing();
        if (SiloFiles.Identity(path) != identity) throw Changed();
        var connection = await SiloSqlite.OpenAsync(path, SqliteOpenMode.ReadWrite, cancellationToken, protect: true).ConfigureAwait(false);
        try
        {
            using var transaction = SiloSqlite.BeginReadSnapshot(connection);
            var retain = forPublication && OperatingSystem.IsLinux();
            var dataVersion = retain
                ? await ReadDataVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
                : 0;
            if (!await SiloSqlite.ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
                throw Missing();
            var files = retain ? ReadFiles() : (DatabaseFiles?)null;
            if ((files?.Main ?? SiloFiles.Identity(path)) != identity) throw Changed();
            SiloSqlite.SetCheckpointOnClose(connection, enabled: true);
            return new(connection, files, dataVersion);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static ValueTask<long> ReadDataVersionAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token) =>
        SiloSqlite.ScalarLongAsync(connection, transaction, "PRAGMA data_version;", token);

    private DatabaseFiles ReadFiles() =>
        new(SiloFiles.Identity(path), SiloFiles.Identity(_walPath), SiloFiles.Identity(_sharedMemoryPath), SiloFiles.Identity(_rollbackPath));

    internal readonly record struct DatabaseFiles(
        (ulong, ulong)? Main, (ulong, ulong)? Wal, (ulong, ulong)? SharedMemory, (ulong, ulong)? Rollback);

    internal sealed class ReusableConnection(SqliteConnection connection, DatabaseFiles? files, long dataVersion)
    {
        internal SqliteConnection Connection { get; } = connection;
        internal DatabaseFiles? Files { get; } = files;
        internal long DataVersion { get; set; } = dataVersion;
        internal int Borrowed;
    }

    internal readonly struct ConnectionLease(SqliteConnection connection, ReusableConnection? reusable) : IDisposable
    {
        internal SqliteConnection Connection { get; } = connection;

        public void Dispose()
        {
            if (reusable is null)
                Connection.Dispose();
            else
                Volatile.Write(ref reusable.Borrowed, 0);
        }
    }

    private SiloFormatRefusedException Missing() => new(format.Subject, "a missing or empty database", format.Format, sqlite: true);

    private static IOException Changed() => new("The Silo database changed during use. Stop all writers and preserve the complete file set.");
}
