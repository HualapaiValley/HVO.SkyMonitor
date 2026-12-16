using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Microsoft.Data.Sqlite;
using static HVO.SkyMonitor.CameraAgent.Tests.Silo.SiloDatabaseOwnershipTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloSchemaStreamingTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SchemaComparisonKeepsFieldBoundariesStorageTypesAndAllBytes()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        using var connection = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        // The third row has the same delimiter-joined text as the first. The fourth has empty SQL.
        using var command = SiloSqlite.CreateCommand(connection, null, """
            SELECT 'index', 'a'||char(31)||'b', 'c', NULL
            UNION ALL SELECT 'index', 'a'||char(31)||'b', 'c', NULL
            UNION ALL SELECT 'index', 'a', 'b'||char(31)||'c', NULL
            UNION ALL SELECT 'index', 'a'||char(31)||'b', 'c', ''
            UNION ALL SELECT 'index', 'a'||char(31)||'b', 'c', NULL
            UNION ALL SELECT 'index', 'a'||char(31)||'b', 'c'||char(0)||'x', NULL
            UNION ALL SELECT 'index', 'a'||char(31)||'b', X'63', NULL
            UNION ALL SELECT 'index', 'a'||char(31)||'b', 'C', NULL;
            """);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        var canonical = new SiloSchemaRow(reader);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        Assert.IsTrue(canonical.Matches(reader));
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        Assert.IsFalse(canonical.Matches(reader));
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        Assert.IsFalse(canonical.Matches(reader));
        var empty = new SiloSchemaRow(reader);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        Assert.IsFalse(empty.Matches(reader));
        for (var i = 0; i < 3; i++)
        {
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            Assert.IsFalse(canonical.Matches(reader));
        }
        Assert.IsFalse(await reader.ReadAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("UTF-8")]
    [DataRow("UTF-16le")]
    [DataRow("UTF-16be")]
    public async Task MultibyteBindingsAreOrdinalAcrossDatabaseEncodings(string encoding)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = Path.Combine(silo.RootPath, "encoded.db");
        var pragma = encoding switch
        {
            "UTF-16le" => "PRAGMA encoding='UTF-16le';",
            "UTF-16be" => "PRAGMA encoding='UTF-16be';",
            _ => "PRAGMA encoding='UTF-8';"
        };
        await ExecuteAsync(path, pragma + "CREATE TABLE seed(x); DROP TABLE seed;", token).ConfigureAwait(false);
        var prefix = new string('x', 127) + "\U0001F52D";
        var binding = new SiloStorageBinding(prefix + "\u00e9", "local-silo", "instance-bucket");
        using var index = new SiloCatalogIndex(path, binding, silo.Clock);
        await index.InitializeAsync(token).ConfigureAwait(false);
        using (var read = await index.OpenConnectionAsync(token).ConfigureAwait(false))
        {
            Assert.AreEqual(encoding, await SiloSqlite.ScalarStringAsync(read, null, "PRAGMA encoding;", token).ConfigureAwait(false));
        }
        var before = SiloDatabaseOwnershipTests.Capture(silo.RootPath);
        using var other = new SiloCatalogIndex(path, new(prefix + "e\u0301", binding.StoreId, binding.Bucket), silo.Clock);
        var error = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => other.InitializeAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("silo.binding-mismatch", error.Code);
        StringAssert.Contains(error.Message, "(instance_id)", StringComparison.Ordinal);
        AssertUnchanged(silo.RootPath, before);
        Assert.IsNull((await index.ReadCursorAsync(token).ConfigureAwait(false)).Position);
    }

    [TestMethod]
    [DataRow("extra", "unexpected binding metadata")]
    [DataRow("missing", null)]
    [DataRow("future", "future/2")]
    [DataRow("oversized", "oversized format value")]
    [DataRow("large-view", "a drifted schema")]
    [DataRow("embedded", "silo.binding-mismatch")]
    [DataRow("different", "silo.binding-mismatch")]
    public async Task InvalidMetadataAndLargeObjectsRefuseBeforeReopen(string variant, string? found)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = Path.Combine(silo.RootPath, "archive.db");
        var marker = new SiloArchiveMarker(SiloArchiveStore.MarkerFormat, "archive-test", "archive",
            silo.Binding.BindingId, SiloArchiveStore.RetentionPolicy);
        var archive = new SiloArchiveIndex(path, marker);
        await archive.InitializeAsync(token).ConfigureAwait(false);
        await archive.SavePrefixAsync(new(2, 1), new string('a', 64), token).ConfigureAwait(false);
        const string extra = "INSERT INTO silo_meta VALUES(printf('%.*c', 131072, 'x'), 'foreign');";
        var sql = variant switch
        {
            "missing" => extra + "DELETE FROM silo_meta WHERE key IN ('format', 'sourceBinding');",
            "future" => extra + "UPDATE silo_meta SET value='future/2' WHERE key IN ('format', 'bucket');",
            "oversized" => "UPDATE silo_meta SET value=printf('%.*c', 131072, 'x') WHERE key='format';",
            "large-view" => "CREATE VIEW zzz AS SELECT '" + new string('x', 131072) + "';",
            "embedded" => "UPDATE silo_meta SET value=value||char(0)||'foreign' WHERE key='sourceBinding';",
            "different" => extra + "DELETE FROM silo_meta WHERE key IN ('bucket', 'sourceBinding');",
            _ => extra
        };
        await ExecuteAsync(path, sql, token).ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(silo.RootPath);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Func<Task> open = attempt == 0
                ? () => archive.ReadPrefixAsync(token).AsTask()
                : () => new SiloArchiveIndex(path, marker).InitializeAsync(token).AsTask();
            if (found == "silo.binding-mismatch")
            {
                var conflict = await Assert.ThrowsExactlyAsync<SiloConflictException>(open).ConfigureAwait(false);
                Assert.AreEqual(found, conflict.Code);
                StringAssert.Contains(conflict.Message, "(sourceBinding)", StringComparison.Ordinal);
            }
            else
            {
                var refusal = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(open).ConfigureAwait(false);
                Assert.AreEqual(found, refusal.Found);
                StringAssert.Contains(refusal.Message, "fresh install required", StringComparison.Ordinal);
            }
            AssertUnchanged(silo.RootPath, before);
        }
    }

    [TestMethod]
    public async Task ClosedConnectionCannotReopenAnotherFileUnderItsLease()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        using var connection = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        var original = connection.ConnectionString;
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => connection.ChangeDatabaseAsync("other", token)).ConfigureAwait(false);
        await connection.CloseAsync().ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(silo.RootPath);
        var alternate = Path.Combine(silo.RootPath, "other.db");
        connection.ConnectionString = new SqliteConnectionStringBuilder { DataSource = alternate, Pooling = false }.ToString();
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => connection.OpenAsync(token)).ConfigureAwait(false);
            AssertUnchanged(silo.RootPath, before);
            using var available = SiloFileLease.Replace(silo.Index.Path);
        }
        connection.ConnectionString = original;
        await connection.OpenAsync(token).ConfigureAwait(false);
        Assert.AreEqual(1L, await SiloSqlite.ScalarLongAsync(connection, null, "SELECT count(*) FROM catalog_cursor;", token)
            .ConfigureAwait(false));
    }
}
