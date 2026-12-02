using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HVO.SkyMonitor.CameraAgent.Data;

internal static class CameraAgentIdentitySchema
{
    // Run during startup before other SQLite connections to this database can open or be pooled.
    internal static async Task InitializeAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder(context.Database.GetConnectionString());
        if (File.Exists(connectionString.DataSource))
        {
            try
            {
                await InspectExistingAsync(context, connectionString, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB)
            {
                throw new InvalidDataException("CameraAgent Identity database is corrupt or is not a SQLite database. Fresh install required.", exception);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == SQLitePCL.raw.SQLITE_ERROR)
            {
                throw FreshInstallRequired(exception);
            }
        }

        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InspectExistingAsync(
        ApplicationDbContext context, SqliteConnectionStringBuilder connectionString, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = connectionString.DataSource;
        var recoveryPaths = new[] { path + "-wal", path + "-journal" };
        var recovery = recoveryPaths.Select(GetFileState).ToArray();
        var immutable = recovery.All(file => !file.Exists) && !File.Exists(path + "-shm");
        DirectoryInfo? scratch = null;
        try
        {
            if (immutable)
            {
                var fullPath = Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/');
                var escapedPath = string.Join('/', fullPath.Split('/').Select(Uri.EscapeDataString));
                connectionString.DataSource = $"file:{escapedPath}?immutable=1";
            }
            else
            {
                // Closing a FileStream on a live SQLite file can release this process's POSIX locks on that file.
                if (context.Database.GetDbConnection().State != ConnectionState.Closed)
                    throw new InvalidOperationException("CameraAgent Identity recovery inspection requires a closed startup connection.");

                scratch = Directory.CreateTempSubdirectory("hvo-identity-inspect-");
                var copy = Path.Combine(scratch.FullName, Path.GetFileName(path));
                var database = GetFileState(path);
                await CopyForRecoveryAsync(path, copy, cancellationToken).ConfigureAwait(false);
                // SQLite rebuilds the shared-memory index from the WAL in the private directory.
                foreach (var file in recovery)
                    if (file.Exists)
                        await CopyForRecoveryAsync(file.Path, copy + file.Path[path.Length..], cancellationToken).ConfigureAwait(false);
                if (database != GetFileState(path) || !recovery.SequenceEqual(recoveryPaths.Select(GetFileState)))
                    throw new IOException("SQLite files changed during schema inspection.");
                connectionString.DataSource = copy;
            }

            connectionString.Mode = immutable ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;
            connectionString.Pooling = false;
            using var inspection = new SqliteConnection(connectionString.ToString());
            await inspection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await InspectMigrationHistoryAsync(context, inspection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }

    private static async Task InspectMigrationHistoryAsync(
        ApplicationDbContext context, SqliteConnection inspection, CancellationToken cancellationToken)
    {
        // EF treats unknown migration IDs as applied migrations from another lineage and
        // can try to apply its initial migration over them. Inspect before EF opens for write.
        using var command = inspection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema=OFF; BEGIN DEFERRED;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = """
            SELECT name, type FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' AND name <> '__EFMigrationsLock';
            """;
        var hasHistory = false;
        var hasApplicationObjects = false;
        using (var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rows.GetString(0) == "__EFMigrationsHistory")
                {
                    if (rows.GetString(1) != "table")
                        throw FreshInstallRequired();
                    hasHistory = true;
                }
                else
                    hasApplicationObjects = true;
            }
        }
        if (hasHistory)
        {
            command.CommandText = """
                SELECT typeof(history."MigrationId"), history."MigrationId", typeof(history."ProductVersion")
                FROM "__EFMigrationsHistory" history ORDER BY history."MigrationId";
                """;
            var knownMigrations = context.Database.GetMigrations().ToArray();
            using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var index = 0;
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (index == knownMigrations.Length || rows.GetString(0) != "text" || rows.GetString(2) != "text" ||
                    rows.GetString(1) != knownMigrations[index++])
                    throw FreshInstallRequired();
            }
            if (index == 0 && hasApplicationObjects)
                throw FreshInstallRequired();
        }
        else if (hasApplicationObjects)
        {
            throw FreshInstallRequired();
        }
    }

    private static (string Path, bool Exists, long Length, DateTime ModifiedUtc) GetFileState(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (path, true, info.Length, info.LastWriteTimeUtc) : (path, false, 0, default);
    }

    private static async Task CopyForRecoveryAsync(string source, string destination, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static InvalidDataException FreshInstallRequired(SqliteException? cause = null)
        => new("CameraAgent Identity database has an unsupported migration history; fresh install required.", cause);
}
