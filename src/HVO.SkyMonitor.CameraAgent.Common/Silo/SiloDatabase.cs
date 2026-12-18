using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Runtime reads and writes must prove the current store. Only explicit initialization can create one.</summary>
internal sealed class SiloDatabase(string path, SiloSqliteFormat format, IReadOnlyDictionary<string, string> metadata)
{
    internal async ValueTask<SqliteConnection> OpenExistingAsync(CancellationToken cancellationToken, bool readOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = SiloFiles.Identity(path) ?? throw Missing();
        // SQLite can validate a read-only snapshot directly. Writable opens must first prove recovery on a copy.
        if (!readOnly && !await SiloSqlite.InspectAsync(path, format, metadata, Path.GetDirectoryName(path)!, cancellationToken).ConfigureAwait(false))
            throw Missing();
        if (SiloFiles.Identity(path) != identity) throw Changed();
        var mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;
        var connection = await SiloSqlite.OpenAsync(path, mode, cancellationToken, protect: true).ConfigureAwait(false);
        try
        {
            using var transaction = SiloSqlite.BeginReadSnapshot(connection);
            if (!await SiloSqlite.ValidateAsync(connection, transaction, format, metadata, cancellationToken).ConfigureAwait(false))
                throw Missing();
            if (SiloFiles.Identity(path) != identity) throw Changed();
            if (!readOnly) SiloSqlite.SetCheckpointOnClose(connection, enabled: true);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private SiloFormatRefusedException Missing() => new(format.Subject, "a missing or empty database", format.Format, sqlite: true);

    private static IOException Changed() => new("The Silo database changed during use. Stop all writers and preserve the complete file set.");
}
