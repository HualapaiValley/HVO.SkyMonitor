using System.Buffers.Binary;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    [TestMethod]
    public async Task SchemaInspection_EmptyFileCreatesBaselineOnceAndRestartKeepsItsFingerprint()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, []).ConfigureAwait(false);
            var creations = new List<bool>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var journal = new SqliteRawCaptureJournal(path, 1, transactionRecorder: (operation, committed) =>
                {
                    if (operation == "schema-initialization") creations.Add(committed);
                });
                await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual(1L, await ScalarLongAsync(connection, "PRAGMA user_version;").ConfigureAwait(false));
                Assert.AreEqual("wal", await ScalarStringAsync(connection, "PRAGMA journal_mode;").ConfigureAwait(false));
                Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
            }
            Assert.HasCount(1, creations);
            Assert.IsTrue(creations[0]);
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(false, "CREATE TABLE sqliteXforeign(value TEXT);")]
    [DataRow(false, "CREATE TABLE application_data(value TEXT);")]
    [DataRow(true, "CREATE TABLE sqliteXforeign(value TEXT);")]
    [DataRow(true, "CREATE TABLE application_data(value TEXT);")]
    public async Task SchemaInspection_LiteralPrefixKeepsBothForeignTablesVisible(bool baseline, string sql)
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (baseline)
                await new SqliteRawCaptureJournal(path, 1).InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            using (var setup = await OpenJournalAsync(root).ConfigureAwait(false))
                await ExecuteTestSqlAsync(setup, sql).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            var before = ReadDatabaseFiles(path);
            var transactions = new List<string>();
            var journal = new SqliteRawCaptureJournal(path, 1, transactionRecorder: (name, _) => transactions.Add(name));
            var initialize = () => journal.InitializeAsync(CancellationToken.None);

            if (baseline)
            {
                var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(initialize).ConfigureAwait(false);
                Assert.AreEqual("Raw ingress SQLite schema is not the canonical schema 1 definition; fresh install required.", error.Message);
            }
            else
            {
                var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(initialize).ConfigureAwait(false);
                Assert.AreEqual("Raw ingress SQLite schema 0 is unsupported (application ID 0); fresh install required.", error.Message);
            }
            Assert.IsEmpty(transactions);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    public async Task SchemaInspection_MalformedFilePropagatesSqliteFailure()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "not a database").ConfigureAwait(false);
            var before = ReadDatabaseFiles(path);
            var error = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
                new SqliteRawCaptureJournal(path, 1).InitializeAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual(SQLitePCL.raw.SQLITE_NOTADB, error.SqliteErrorCode);
            StringAssert.Contains(error.Message, "file is not a database", StringComparison.Ordinal);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    public async Task SchemaInspection_UsesCommittedWalVersionBeforeOpeningForWrites(int mainVersion, int walVersion)
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            var source = Path.Combine(root, "journal", "writer.db");
            await new SqliteRawCaptureJournal(source, 1).InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            using (var writer = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await writer.OpenAsync().ConfigureAwait(false);
                if (mainVersion == 2)
                    await ExecuteTestSqlAsync(writer, "PRAGMA user_version=2; PRAGMA wal_checkpoint(TRUNCATE);").ConfigureAwait(false);
                await ExecuteTestSqlAsync(writer, $"PRAGMA user_version={walVersion};").ConfigureAwait(false);
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }

            var before = ReadDatabaseFiles(path);
            Assert.AreEqual(mainVersion, BinaryPrimitives.ReadInt32BigEndian(before["raw-ingress.db"].AsSpan(60, 4)));
            var journal = new SqliteRawCaptureJournal(path, 1);
            if (walVersion == 1)
            {
                await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual(1L, await ScalarLongAsync(connection, "PRAGMA user_version;").ConfigureAwait(false));
                Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
                return;
            }
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                journal.InitializeAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual($"Raw ingress SQLite schema 2 is unsupported (application ID {SqliteRawCaptureJournal.ApplicationId}); fresh install required.",
                error.Message);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }
}
