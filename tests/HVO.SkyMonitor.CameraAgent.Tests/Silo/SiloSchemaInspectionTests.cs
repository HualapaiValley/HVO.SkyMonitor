using System.Buffers.Binary;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloSchemaInspectionTests
{
    private static readonly SiloSqliteFormat Format = SiloCatalogIndex.Format;
    private static readonly Dictionary<string, string> Metadata = new() { ["binding"] = "original" };
    private const string WildcardTable = "CREATE TABLE sqliteXforeign(value TEXT); INSERT INTO sqliteXforeign VALUES('keep');";
    private const string ApplicationTable = "CREATE TABLE application_data(value TEXT);";
    private const string Unversioned = "unversioned schema objects";
    private const string WrongVersion = "application_id 0x48534349, user_version 2";

    [TestMethod]
    [DataRow(false, null, null)]
    [DataRow(false, WildcardTable, null)]
    [DataRow(false, ApplicationTable, Unversioned)]
    [DataRow(true, null, null)]
    [DataRow(true, WildcardTable, null)]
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

            // The sidecar-free pre-open probe uses GLOB. The transaction and recovery copy use LIKE.
            var startupRefusal = !baseline && sql == WildcardTable ? Unversioned : refusal;
            if (startupRefusal is null)
            {
                await OpenAsync(path).ConfigureAwait(false);
                Assert.IsTrue(await inspect().ConfigureAwait(false));
                using var check = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
                Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null, "PRAGMA user_version;", token).ConfigureAwait(false));
                if (sql == WildcardTable)
                    Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(check, null,
                        "SELECT COUNT(*) FROM sqliteXforeign WHERE value='keep';", token).ConfigureAwait(false));
                return;
            }
            await AssertRefusedAsync(() => OpenAsync(path), startupRefusal).ConfigureAwait(false);
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            Assert.HasCount(1, root.GetFiles());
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
