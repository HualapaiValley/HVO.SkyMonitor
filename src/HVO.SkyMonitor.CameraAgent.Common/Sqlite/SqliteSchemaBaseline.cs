using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Sqlite;

internal static class SqliteSchemaBaseline
{
    // Used during pre-open inspection and again under the schema creation transaction.
    internal static bool NeedsCreation(SqliteConnection connection, SqliteTransaction? transaction,
        string store, int version, int applicationId = 0, Func<string, Exception>? unsupportedSchema = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT (SELECT user_version FROM pragma_user_version), (SELECT application_id FROM pragma_application_id);
            """;
        long foundVersion;
        long foundApplicationId;
        using (var row = command.ExecuteReader())
        {
            row.Read();
            foundVersion = row.GetInt64(0);
            foundApplicationId = row.GetInt64(1);
        }
        if (foundVersion == version && foundApplicationId == applicationId)
            return false;
        if (foundVersion == 0 && foundApplicationId == 0)
        {
            command.CommandText = "SELECT NOT EXISTS (SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*');";
            if (command.ExecuteScalar() is 1L)
                return true;
        }
        var message = $"{store} SQLite schema {foundVersion} (application ID {foundApplicationId}) is unsupported; fresh install required.";
        throw unsupportedSchema?.Invoke(message) ?? new InvalidDataException(message);
    }

    internal static bool CheckBeforeOpen(string path, string store, int version, int applicationId, int timeoutSeconds,
        Func<string, Exception>? unsupportedSchema = null)
        => InspectExisting(path, timeoutSeconds,
            connection => NeedsCreation(connection, null, store, version, applicationId, unsupportedSchema));

    // Missing files need no inspection. Inspect recovery pages on a private copy so even opening a
    // refused database cannot replay its rollback journal or create SQLite sidecars.
    internal static bool InspectExisting(string path, int timeoutSeconds, Func<SqliteConnection, bool> inspect)
    {
        if (!File.Exists(path)) return true;
        DirectoryInfo? scratch = null;
        try
        {
            var recoveryPaths = new[] { path + "-wal", path + "-journal" };
            var recovery = recoveryPaths.Select(GetFileState).ToArray();
            var immutable = recovery.All(file => !file.Exists) && !File.Exists(path + "-shm");
            string dataSource;
            if (immutable)
            {
                var fullPath = Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/');
                var escapedPath = string.Join('/', fullPath.Split('/').Select(Uri.EscapeDataString));
                dataSource = $"file:{escapedPath}?immutable=1";
            }
            else
            {
                scratch = Directory.CreateTempSubdirectory("hvo-sqlite-inspect-");
                dataSource = Path.Combine(scratch.FullName, Path.GetFileName(path));
                var database = GetFileState(path);
                CopyForRecovery(path, dataSource);
                // The shared-memory index is rebuilt from the copied WAL by SQLite.
                foreach (var file in recovery)
                    if (file.Exists) CopyForRecovery(file.Path, dataSource + file.Path[path.Length..]);
                if (database != GetFileState(path) || !recovery.SequenceEqual(recoveryPaths.Select(GetFileState)))
                    throw new IOException("SQLite files changed during schema inspection.");
            }
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dataSource,
                Mode = immutable ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = timeoutSeconds
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF;";
            command.ExecuteNonQuery();
            return inspect(connection);
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }

    internal static string Stamp(int version, int applicationId = 0)
        => string.Create(CultureInfo.InvariantCulture,
            $"PRAGMA application_id = {applicationId}; PRAGMA user_version = {version};");

    private static (string Path, bool Exists, long Length, DateTime ModifiedUtc) GetFileState(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (path, true, info.Length, info.LastWriteTimeUtc) : (path, false, 0, default);
    }

    private static void CopyForRecovery(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }
}

// InvalidDataException is sealed. Retained-ledger readers distinguish this refusal from recoverable I/O failures.
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "This internal exception always carries the unsupported schema diagnostic.")]
internal sealed class UnsupportedSqliteSchemaException(string message) : IOException(message);
