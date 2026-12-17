using System.Buffers.Binary;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed partial class SiloSchemaInspectionTests
{
    private static readonly SiloSqliteFormat Format = SiloCatalogIndex.Format;
    private static readonly Dictionary<string, string> Metadata = new() { ["binding"] = "original" };
    private const string WildcardTable = "CREATE TABLE sqliteXforeign(value TEXT); INSERT INTO sqliteXforeign VALUES('keep');";
    private const string ApplicationTable = "CREATE TABLE application_data(value TEXT);";
    private const string ApplicationWithRow = ApplicationTable + " INSERT INTO application_data VALUES('keep');";
    private const string Unversioned = "unversioned schema objects";
    private const string WrongVersion = "application_id 0x48534349, user_version 2";

    [TestMethod]
    [DataRow(false, null, null)]
    [DataRow(false, WildcardTable, Unversioned)]
    [DataRow(false, ApplicationTable, Unversioned)]
    [DataRow(true, null, null)]
    [DataRow(true, WildcardTable, "a drifted schema")]
    [DataRow(true, ApplicationTable, "a drifted schema")]
    [DataRow(true, "PRAGMA user_version=2;", WrongVersion)]
    [DataRow(true, "PRAGMA application_id=0;", "application_id 0x00000000, user_version 1")]
    public async Task InspectionAndStartupKeepTheirOwnAdmissionRules(bool baseline, string? sql, string? refusal)
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "catalog.db");
        var token = CancellationToken.None;
        try
        {
            using (var setup = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false))
            {
                if (baseline)
                    await SiloSqlite.EnsureSchemaAsync(setup, Format, Metadata, token).ConfigureAwait(false);
                if (sql is not null)
                    await SiloSqlite.ExecuteAsync(setup, null, sql, token).ConfigureAwait(false);
            }

            var before = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var inspect = () => SiloSqlite.InspectAsync(path, Format, Metadata, root.FullName, token).AsTask();
            if (refusal is null)
                Assert.AreEqual(baseline, await inspect().ConfigureAwait(false));
            else
                await AssertRefusedAsync(inspect, refusal).ConfigureAwait(false);
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            Assert.HasCount(1, root.GetFiles());

            if (refusal is null)
            {
                await OpenAsync(path).ConfigureAwait(false);
                Assert.IsTrue(await inspect().ConfigureAwait(false));
                using var check = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
                Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA user_version;", token).ConfigureAwait(false));
                return;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                await AssertRefusedAsync(() => OpenAsync(path), refusal).ConfigureAwait(false);
                CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
                Assert.HasCount(1, root.GetFiles());
            }
            if (sql == WildcardTable)
            {
                var copy = Path.Combine(root.FullName, "check.db");
                await File.WriteAllBytesAsync(copy, before, token).ConfigureAwait(false);
                using var check = await SiloSqlite.OpenAsync(copy, token).ConfigureAwait(false);
                await AssertSchemaAndRowAsync(check, WildcardTable, adopted: baseline).ConfigureAwait(false);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task MalformedHeaderIsRefusedBeforeOpeningSqlite()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "catalog.db");
        try
        {
            await File.WriteAllTextAsync(path, "not a database").ConfigureAwait(false);
            await AssertRefusedAsync(() => SiloSqlite.InspectAsync(path, Format, Metadata, root.FullName, CancellationToken.None).AsTask(),
                "not an SQLite database").ConfigureAwait(false);
            await AssertRefusedAsync(() => OpenAsync(path), "not an SQLite database").ConfigureAwait(false);
            Assert.AreEqual("not a database", await File.ReadAllTextAsync(path).ConfigureAwait(false));
            Assert.HasCount(1, root.GetFiles());
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    public async Task WalVersionTakesPrecedenceOnPrivateCopy(int mainVersion, int walVersion)
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "catalog.db");
        var token = CancellationToken.None;
        try
        {
            var source = Path.Combine(root.FullName, "writer.db");
            await OpenAsync(source).ConfigureAwait(false);
            using (var writer = await SiloSqlite.OpenAsync(source, token).ConfigureAwait(false))
            {
                if (mainVersion == 2)
                    await SiloSqlite.ExecuteAsync(writer, null, "PRAGMA user_version=2; PRAGMA wal_checkpoint(TRUNCATE);", token).ConfigureAwait(false);
                await SiloSqlite.ExecuteAsync(writer, null, $"PRAGMA user_version={walVersion};", token).ConfigureAwait(false);
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }
            var main = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var log = await File.ReadAllBytesAsync(path + "-wal").ConfigureAwait(false);
            Assert.AreEqual(mainVersion, BinaryPrimitives.ReadInt32BigEndian(main.AsSpan(60, 4)));
            var inspect = () => SiloSqlite.InspectAsync(path, Format, Metadata, root.FullName, token).AsTask();
            if (walVersion == 1)
            {
                Assert.IsTrue(await inspect().ConfigureAwait(false));
                await SiloSqlite.CheckBeforeOpenAsync(path, Format, Metadata, token).ConfigureAwait(false);
            }
            else
            {
                await AssertRefusedAsync(inspect, WrongVersion).ConfigureAwait(false);
                await AssertRefusedAsync(() => OpenAsync(path), WrongVersion).ConfigureAwait(false);
            }
            CollectionAssert.AreEqual(main, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            CollectionAssert.AreEqual(log, await File.ReadAllBytesAsync(path + "-wal").ConfigureAwait(false));
            Assert.HasCount(3, root.GetFiles());
            if (walVersion == 1)
                await OpenAsync(path).ConfigureAwait(false);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow("sqliteXforeign", "")]
    [DataRow("sqliteXforeign", "-shm")]
    [DataRow("sqliteXforeign", "-wal")]
    [DataRow("application_data", "")]
    [DataRow("application_data", "-shm")]
    [DataRow("application_data", "-wal")]
    public async Task UnversionedCatalogRefusesForeignRowsWithOrWithoutRecoveryFiles(string table, string sidecar)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "catalog.db");
            var binding = new SiloStorageBinding("instance-0001", "local-silo", "instance-bucket");
            var token = CancellationToken.None;
            var scratch = root.CreateSubdirectory("references").FullName;
            var foreign = table == "sqliteXforeign" ? WildcardTable : ApplicationWithRow;
            var input = await CreateInputAsync(scratch, foreign, sidecar).ConfigureAwait(false);
            foreach (var (suffix, bytes) in input)
                await File.WriteAllBytesAsync(path + suffix, bytes, token).ConfigureAwait(false);

            var metadata = SiloPublicationState.BindingMetadata(binding);
            var inspect = () => SiloSqlite.InspectAsync(path, Format, metadata, root.FullName, token).AsTask();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await AssertRefusedAsync(inspect, Unversioned).ConfigureAwait(false);
                AssertFiles(input);
                await AssertRefusedAsync(StartAsync, Unversioned).ConfigureAwait(false);
                AssertFiles(input);
                await AssertOriginalAsync(scratch, foreign, input).ConfigureAwait(false);
            }

            // Exercise the exact shape that earlier startup left behind, independently of the refusal above.
            if (table == "sqliteXforeign" && sidecar is "-shm" or "-wal")
            {
                var previous = Path.Combine(scratch, "previous.db");
                await InitializeAsync(previous).ConfigureAwait(false);
                await SiloDatabaseOwnershipTests.ExecuteAsync(previous, WildcardTable, token).ConfigureAwait(false);
                var adopted = await File.ReadAllBytesAsync(previous, token).ConfigureAwait(false);
                await AssertAdoptedAsync(scratch, adopted, binding).ConfigureAwait(false);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await AssertRefusedAsync(() => InitializeAsync(previous), "a drifted schema").ConfigureAwait(false);
                    CollectionAssert.AreEqual(adopted, await File.ReadAllBytesAsync(previous, token).ConfigureAwait(false));
                    Assert.HasCount(1, Directory.GetFiles(scratch, "previous.db*"));
                }
                AssertFiles(input);
            }

            async Task StartAsync()
            {
                using var catalog = new SiloCatalogIndex(path, binding, new SiloTestClock(DateTimeOffset.UnixEpoch));
                await catalog.InitializeAsync(token).ConfigureAwait(false);
            }

            void AssertFiles(Dictionary<string, byte[]> expected)
            {
                Assert.HasCount(expected.Count, root.GetFiles());
                foreach (var (suffix, bytes) in expected)
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path + suffix));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<Dictionary<string, byte[]>> CreateInputAsync(string scratch, string foreign, string sidecar)
    {
        var token = CancellationToken.None;
        var writerPath = Path.Combine(scratch, "writer.db");
        var input = new Dictionary<string, byte[]>();
        using (var writer = new SqliteConnection($"Data Source={writerPath};Pooling=False"))
        {
            await writer.OpenAsync(token).ConfigureAwait(false);
            if (sidecar == "-wal")
                await SiloSqlite.ExecuteAsync(writer, null, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;", token).ConfigureAwait(false);
            await SiloSqlite.ExecuteAsync(writer, null, foreign, token).ConfigureAwait(false);
            input[""] = await File.ReadAllBytesAsync(writerPath, token).ConfigureAwait(false);
            if (sidecar == "-wal")
                input[sidecar] = await File.ReadAllBytesAsync(writerPath + sidecar, token).ConfigureAwait(false);
        }

        // Verify the captured bytes independently. Closing the writer may already have checkpointed its own files.
        var path = Path.Combine(scratch, "input.db");
        await File.WriteAllBytesAsync(path, input[""], token).ConfigureAwait(false);
        if (sidecar == "-wal")
        {
            var main = Path.Combine(scratch, "main-only.db");
            File.Copy(path, main);
            using var bare = new SqliteConnection($"Data Source={main};Pooling=False");
            await bare.OpenAsync(token).ConfigureAwait(false);
            Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(bare, null, "SELECT count(*) FROM sqlite_schema;", token).ConfigureAwait(false));
            await File.WriteAllBytesAsync(path + sidecar, input[sidecar], token).ConfigureAwait(false);
        }
        else if (sidecar == "-shm")
            input[sidecar] = "stray"u8.ToArray();

        using var recovered = new SqliteConnection($"Data Source={path};Pooling=False");
        await recovered.OpenAsync(token).ConfigureAwait(false);
        Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(recovered, null, "PRAGMA application_id;", token).ConfigureAwait(false));
        Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(recovered, null, "PRAGMA user_version;", token).ConfigureAwait(false));
        await AssertSchemaAndRowAsync(recovered, foreign, adopted: false).ConfigureAwait(false);
        return input;
    }

    private static async Task AssertOriginalAsync(string scratch, string foreign, Dictionary<string, byte[]> input)
    {
        // Only observe a disposable copy. Replaying the WAL is required when the main is empty.
        var copy = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".db");
        await File.WriteAllBytesAsync(copy, input[""]).ConfigureAwait(false);
        if (input.TryGetValue("-wal", out var wal))
            await File.WriteAllBytesAsync(copy + "-wal", wal).ConfigureAwait(false);
        using var check = new SqliteConnection($"Data Source={copy};Pooling=False");
        await check.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA application_id;", CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA user_version;", CancellationToken.None).ConfigureAwait(false));
        await AssertSchemaAndRowAsync(check, foreign, adopted: false).ConfigureAwait(false);
    }

    private static async Task AssertAdoptedAsync(string scratch, byte[] adopted, SiloStorageBinding binding)
    {
        var token = CancellationToken.None;
        var path = Path.Combine(scratch, "adopted.db");
        await File.WriteAllBytesAsync(path, adopted, token).ConfigureAwait(false);
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        await check.OpenAsync(token).ConfigureAwait(false);
        await AssertSchemaAndRowAsync(check, WildcardTable, adopted: true).ConfigureAwait(false);
        await AssertBoundCatalogAsync(check, binding, "wal").ConfigureAwait(false);
    }

    private static async Task AssertBoundCatalogAsync(SqliteConnection check, SiloStorageBinding binding, string journalMode)
    {
        var token = CancellationToken.None;
        Assert.AreEqual(0x48534349L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA application_id;", token).ConfigureAwait(false));
        Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA user_version;", token).ConfigureAwait(false));
        Assert.AreEqual(journalMode, await SiloSqlite.ScalarStringAsync(check, null, "PRAGMA journal_mode;", token).ConfigureAwait(false));
        Assert.AreEqual(5L, await SiloSqlite.ScalarLongAsync(check, null, "SELECT count(*) FROM silo_meta;", token).ConfigureAwait(false));
        Assert.AreEqual(5L, await SiloSqlite.ScalarLongAsync(check, null, """
            SELECT count(*) FROM silo_meta WHERE (key, value) IN (
                ('format', 'hvo.cameraagent.silo.catalog-index/1'), ('instance_id', 'instance-0001'),
                ('store_id', 'local-silo'), ('bucket', 'instance-bucket'), ('storage_binding_id', $id));
            """, token, ("$id", binding.BindingId)).ConfigureAwait(false));
        Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null, """
            SELECT count(*) FROM catalog_cursor WHERE generation=0 AND sequence=0 AND sha256 IS NULL;
            """, token).ConfigureAwait(false));
        Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null, """
            SELECT count(*) FROM catalog_authority WHERE start_kind='genesis' AND start_generation IS NULL
            AND start_sequence IS NULL AND end_reason='tail' AND unknown_interval=0 AND evaluated_unix_ms=0;
            """, token).ConfigureAwait(false));
    }

    private static async Task AssertSchemaAndRowAsync(SqliteConnection actual, string foreign, bool adopted)
    {
        var token = CancellationToken.None;
        using var expected = new SqliteConnection("Data Source=:memory:");
        await expected.OpenAsync(token).ConfigureAwait(false);
        await SiloSqlite.ExecuteAsync(expected, null, foreign, token).ConfigureAwait(false);
        if (adopted)
            await SiloSqlite.ExecuteAsync(expected, null, SiloCatalogIndex.SchemaSql, token).ConfigureAwait(false);
        await AssertSameSchemaAsync(expected, actual).ConfigureAwait(false);
        var rows = foreign == WildcardTable ? "SELECT json_group_array(value) FROM sqliteXforeign;" :
            "SELECT json_group_array(value) FROM application_data;";
        Assert.AreEqual("[\"keep\"]", await SiloSqlite.ScalarStringAsync(actual, null, rows, token).ConfigureAwait(false));
    }

    private static async Task AssertSameSchemaAsync(SqliteConnection expected, SqliteConnection actual)
    {
        var token = CancellationToken.None;
        const string schema = "SELECT json_group_array(json_array(type, name, tbl_name, sql) ORDER BY type, name) FROM sqlite_schema;";
        Assert.AreEqual(await SiloSqlite.ScalarStringAsync(expected, null, schema, token).ConfigureAwait(false),
            await SiloSqlite.ScalarStringAsync(actual, null, schema, token).ConfigureAwait(false));
    }

    private static async Task OpenAsync(string path)
    {
        var token = CancellationToken.None;
        await SiloSqlite.CheckBeforeOpenAsync(path, Format, Metadata, token).ConfigureAwait(false);
        using var connection = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
        await SiloSqlite.EnsureSchemaAsync(connection, Format, Metadata, token).ConfigureAwait(false);
    }

    private static async Task AssertRefusedAsync(Func<Task> inspect, string found)
    {
        var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(inspect).ConfigureAwait(false);
        Assert.AreEqual(found, error.Found);
        Assert.AreEqual($"Silo catalog index has format '{found}', which this CameraAgent does not support " +
            "(supported: 'hvo.cameraagent.silo.catalog-index/1'); fresh install required. It was refused read-only and left unchanged.",
            error.Message);
    }
}
