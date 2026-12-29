using System.Net.Sockets;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "RawIngress")]
public sealed class SqliteInspectionSnapshotTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task InspectAsync_ConcurrentWalCommitKeepsOneReadOnlyImage()
    {
        var root = Directory.CreateTempSubdirectory("hvo-inspection-test-");
        try
        {
            var path = Path.Combine(root.FullName, "test.db");
            using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(writer, "PRAGMA journal_mode=WAL; CREATE TABLE evidence(value INTEGER); INSERT INTO evidence VALUES(1);").ConfigureAwait(false);
            var checks = 0;
            var result = await SqliteInspectionSnapshot.InspectAsync(
                path, 1, () => checks++,
                async (reader, token) =>
                {
                    Assert.AreEqual(1L, await ScalarAsync(reader, "SELECT value FROM evidence;", token).ConfigureAwait(false));
                    await ExecuteAsync(writer, "UPDATE evidence SET value=2;").ConfigureAwait(false);
                    Assert.AreEqual(1L, await ScalarAsync(reader, "SELECT value FROM evidence;", token).ConfigureAwait(false));
                    await Assert.ThrowsExactlyAsync<SqliteException>(() => ExecuteAsync(reader, "UPDATE evidence SET value=3;")).ConfigureAwait(false);
                    Assert.AreEqual(0L, await ScalarAsync(reader, "PRAGMA mmap_size;", token).ConfigureAwait(false));
                    Assert.AreEqual(-2048L, await ScalarAsync(reader, "PRAGMA cache_size;", token).ConfigureAwait(false));
                    return 1;
                }, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(1, result);
            Assert.AreEqual(3, checks);
            Assert.AreEqual(2L, await ScalarAsync(writer, "SELECT value FROM evidence;", CancellationToken.None).ConfigureAwait(false));
            await ExecuteAsync(writer, "PRAGMA wal_checkpoint(TRUNCATE);").ConfigureAwait(false);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task InspectAsync_CancellationInterruptsNativeQueryAndReleasesReader()
    {
        var root = Directory.CreateTempSubdirectory("hvo-inspection-test-");
        try
        {
            var path = Path.Combine(root.FullName, "test.db");
            using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(writer, "PRAGMA journal_mode=WAL; CREATE TABLE evidence(value INTEGER); INSERT INTO evidence VALUES(1);").ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await SqliteInspectionSnapshot.InspectAsync(
                    path, 1, () => { },
                    async (reader, token) =>
                    {
                        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
                        return await ScalarAsync(reader, "WITH RECURSIVE n(value) AS (VALUES(1) UNION ALL SELECT value+1 FROM n WHERE value<1000000000) SELECT sum(value) FROM n;", token).ConfigureAwait(false);
                    }, null, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
            using var checkpoint = writer.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var result = await checkpoint.ExecuteReaderAsync().ConfigureAwait(false);
            Assert.IsTrue(await result.ReadAsync().ConfigureAwait(false));
            Assert.AreEqual(0L, result.GetInt64(0), "The cancelled inspection must release its WAL read lock.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task StartupInspectionPreservesOrphanedRecoveryFiles()
    {
        var root = Directory.CreateTempSubdirectory("hvo-inspection-test-");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "journal"));
            var path = Path.Combine(directory.FullName, "raw-ingress.db");
            var orphan = path + "-wal";
            const string unknownEvidence = "unknown recovery evidence";
            await File.WriteAllTextAsync(orphan, unknownEvidence).ConfigureAwait(false);

            var journal = new SqliteRawCaptureJournal(path, 1);
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                journal.ValidateSchemaForStartupAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual("Raw ingress SQLite recovery files exist without the journal.", error.Message);
            Assert.IsFalse(File.Exists(path));
            Assert.AreEqual(unknownEvidence, await File.ReadAllTextAsync(orphan).ConfigureAwait(false));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [Timeout(15_000, CooperativeCancellation = true)]
    [DataRow("")]
    [DataRow("-wal")]
    [DataRow("-shm")]
    [DataRow("-journal")]
    public async Task StartupInspectionRefusesNonregularJournalPathBeforeOpenAndAllowsRetry(string suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("hvo-jtype-");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "journal"));
            var path = Path.Combine(directory.FullName, "raw-ingress.db");
            var invalidPath = path + suffix;
            if (suffix.Length != 0)
                await File.WriteAllBytesAsync(path, [], token).ConfigureAwait(false);
            var opens = 0;
            var journal = new SqliteRawCaptureJournal(path, 1, inspectionSourceOpenedSeam: () => opens++);

            // A bound socket is a nonregular inode without a FIFO's blocking-open failure mode.
            using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                socket.Bind(new UnixDomainSocketEndPoint(invalidPath));
                Assert.AreEqual(PathEntryKind.Other, SecureFileSystem.InspectPathNoFollow(invalidPath));
                var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                    journal.ValidateSchemaForStartupAsync(token)).ConfigureAwait(false);
                Assert.AreEqual($"Raw ingress SQLite path '{invalidPath}' is not a regular file.", error.Message);

                using var stop = new CancellationTokenSource();
                await stop.CancelAsync().ConfigureAwait(false);
                var canceled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                    journal.ValidateSchemaForStartupAsync(stop.Token)).ConfigureAwait(false);
                Assert.AreEqual(stop.Token, canceled.CancellationToken);
                Assert.AreEqual(0, opens, "Refusal and cancellation must precede SQLite inspection.");
                Assert.AreEqual(PathEntryKind.Other, SecureFileSystem.InspectPathNoFollow(invalidPath));
                if (suffix.Length != 0)
                    Assert.AreEqual(0L, new FileInfo(path).Length);
                Assert.AreEqual(suffix.Length == 0 ? 1 : 2, directory.EnumerateFileSystemInfos().Count());
            }

            File.Delete(invalidPath);
            if (suffix.Length == 0)
                await File.WriteAllBytesAsync(path, [], token).ConfigureAwait(false);
            await journal.ValidateSchemaForStartupAsync(token).ConfigureAwait(false);
            Assert.AreEqual(1, opens);
            Assert.AreEqual(0L, new FileInfo(path).Length);
            await journal.InitializeAsync(token).ConfigureAwait(false);
            await journal.ValidateSchemaForStartupAsync(token).ConfigureAwait(false);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task StartupInspectionRefusesPersistentContentionAndCanRetryAfterRelease()
    {
        var root = Directory.CreateTempSubdirectory("hvo-inspection-test-");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "journal"));
            var path = Path.Combine(directory.FullName, "raw-ingress.db");
            using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(writer, "PRAGMA user_version=0; BEGIN EXCLUSIVE;").ConfigureAwait(false);
            var journal = new SqliteRawCaptureJournal(path, 1);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var error = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
                journal.ValidateSchemaForStartupAsync(deadline.Token)).ConfigureAwait(false);
            Assert.AreEqual(SQLitePCL.raw.SQLITE_BUSY, error.SqliteErrorCode);

            await ExecuteAsync(writer, "ROLLBACK;").ConfigureAwait(false);
            await journal.ValidateSchemaForStartupAsync(deadline.Token).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(writer, "PRAGMA user_version;", deadline.Token).ConfigureAwait(false));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "SQL is fixed test input.")]
    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "SQL is fixed test input.")]
    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
    }
}
