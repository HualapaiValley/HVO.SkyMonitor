using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class RawIngressSchemaInspectionTests
{
    private const string LookalikeTable = "CREATE TABLE sqliteXforeign(value TEXT);";
    private const string MixedCaseLookalikeTable = "CREATE TABLE SQLiteXforeign(value TEXT);";
    private const string ApplicationTable = "CREATE TABLE application_data(value TEXT);";
    private const string Repair = "Restore a verified CameraAgent checkpoint or backup to repair the raw journal.";

    [TestMethod]
    [DataRow(false, null, null, null)]
    [DataRow(false, LookalikeTable, "0", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(false, ApplicationTable, "0", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(true, null, null, null)]
    [DataRow(true, LookalikeTable, "1", Repair)]
    [DataRow(true, MixedCaseLookalikeTable, "1", Repair)]
    [DataRow(true, ApplicationTable, "1", Repair)]
    [DataRow(true, "DROP TABLE silo_raw_admissions;", "1", Repair)]
    [DataRow(true, "PRAGMA user_version=2;", "2", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(true, "PRAGMA application_id=0;", "1", CameraAgentStateContract.FreshInstallRequired)]
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Fixed fixture statements only.")]
    public void PreflightUsesLiteralSqlitePrefixForEmptyAndVersionedSchemas(
        bool baseline, string? sql, string? rejectedVersion, string? remediation)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "raw.db");
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                if (baseline)
                    BaselineStateFixture.WriteRawIngress(connection);
                if (sql is not null)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    command.ExecuteNonQuery();
                }
            }

            var finding = InspectUnchanged(path);
            if (rejectedVersion is null)
            {
                Assert.IsNull(finding);
                return;
            }
            AssertSchemaRefusal(finding, rejectedVersion, remediation!);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(LookalikeTable, "private-wal")]
    [DataRow(MixedCaseLookalikeTable, "private-wal")]
    [DataRow(LookalikeTable, "live-wal")]
    [DataRow(MixedCaseLookalikeTable, "live-wal")]
    [DataRow(LookalikeTable, "checkpointed")]
    [DataRow(MixedCaseLookalikeTable, "checkpointed")]
    [DataRow(LookalikeTable, "stray-shm")]
    [DataRow(MixedCaseLookalikeTable, "stray-shm")]
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Fixed fixture statements only.")]
    public void PreflightRefusesLookalikeTablesInCommittedSchema(string ddl, string shape)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "raw.db");
            var source = shape == "private-wal" ? Path.Combine(root.FullName, "writer.db") : path;
            using var writer = new SqliteConnection($"Data Source={source};Pooling=False");
            writer.Open();
            BaselineStateFixture.WriteRawIngress(writer);
            using var command = writer.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
            var main = File.ReadAllBytes(source);
            command.CommandText = ddl + " INSERT INTO sqliteXforeign VALUES ('keep-foreign');";
            command.ExecuteNonQuery();
            if (shape == "private-wal")
            {
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }
            if (shape == "checkpointed")
            {
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                Assert.AreEqual(0L, command.ExecuteScalar());
            }
            if (shape != "live-wal")
                writer.Close();
            if (shape == "stray-shm")
                File.WriteAllText(path + "-shm", "stray");

            var hasWal = shape is "private-wal" or "live-wal";
            Assert.AreEqual(hasWal, File.Exists(path + "-wal"));
            if (hasWal)
                CollectionAssert.AreEqual(main, File.ReadAllBytes(path), "The committed table must exist only in the WAL.");
            Assert.AreEqual(shape is "live-wal" or "stray-shm", File.Exists(path + "-shm"));

            AssertSchemaRefusal(InspectUnchanged(path), "1", Repair);
            if (shape == "stray-shm")
                Assert.AreEqual("stray", File.ReadAllText(path + "-shm"));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PreflightAllowsOptionalIndexesOnlyWithTheirExpectedDefinitions(bool drifted)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "raw.db");
            using (var writer = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                writer.Open();
                BaselineStateFixture.WriteRawIngress(writer);
                using var command = writer.CreateCommand();
                command.CommandText = BaselineCaptureProcessingSchema.Sql + ProcessingReadIndexSchema.CreateSql;
                command.ExecuteNonQuery();
                if (drifted)
                {
                    command.CommandText = """
                        DROP INDEX ix_processing_executions_recent;
                        CREATE INDEX ix_processing_executions_recent ON processing_executions(execution_id);
                        """;
                    command.ExecuteNonQuery();
                }
            }

            var finding = InspectUnchanged(path);
            if (drifted)
                AssertSchemaRefusal(finding, "1", Repair);
            else
                Assert.IsNull(finding);
        }
        finally { root.Delete(recursive: true); }
    }

    private static void AssertSchemaRefusal(CameraAgentStatePreflightFinding? finding, string version, string remediation)
    {
        Assert.IsNotNull(finding);
        Assert.AreEqual("raw-ingress-schema", finding.Code);
        Assert.AreEqual(version, finding.Observed);
        Assert.AreEqual(remediation, finding.Remediation);
    }

    [TestMethod]
    public void PreflightReportsMalformedBytesAsUnreadable()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "raw.db");
            File.WriteAllText(path, "not a database");
            var finding = InspectUnchanged(path);
            Assert.IsNotNull(finding);
            Assert.AreEqual("raw-ingress-schema-unreadable", finding.Code);
            StringAssert.Contains(finding.Observed, "file is not a database", StringComparison.Ordinal);
            Assert.AreEqual("Stop the CameraAgent instance and rerun the preflight so the raw-ingress journal can be read.",
                finding.Remediation);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    public void PreflightRecoversVersionOnlyInWalOnAPrivateCopy(int mainVersion, int walVersion)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "raw.db");
            var source = Path.Combine(root.FullName, "writer.db");
            using (var writer = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                writer.Open();
                BaselineStateFixture.WriteRawIngress(writer);
                using var command = writer.CreateCommand();
                if (mainVersion == 1)
                    command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA user_version=2;";
                else
                    command.CommandText = "PRAGMA user_version=2; PRAGMA journal_mode=WAL; PRAGMA user_version=1;";
                command.ExecuteNonQuery();
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }
            Assert.AreEqual(mainVersion, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(path).AsSpan(60, 4)));
            var finding = InspectUnchanged(path);
            if (walVersion == 1)
                Assert.IsNull(finding);
            else
            {
                Assert.IsNotNull(finding);
                Assert.AreEqual("raw-ingress-schema", finding.Code);
                Assert.AreEqual("2", finding.Observed);
                Assert.AreEqual(CameraAgentStateContract.FreshInstallRequired, finding.Remediation);
            }

            // #727. Checkpoint and last close remove the WAL between copies. The committed version
            // survives, but it is the same in the WAL and the checkpointed main file.
            var previous = CameraAgentStatePreflight.SnapshotCopyBarrier;
            try
            {
                CameraAgentStatePreflight.SnapshotCopyBarrier = () =>
                {
                    using var lastWriter = new SqliteConnection($"Data Source={path};Pooling=False");
                    lastWriter.Open();
                    using var checkpoint = lastWriter.CreateCommand();
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    Assert.AreEqual(0L, checkpoint.ExecuteScalar());
                };
                Assert.AreEqual((long)walVersion, CameraAgentStatePreflight.ReadRawIngressVersion(path));
                Assert.IsFalse(File.Exists(path + "-wal"));
                Assert.AreEqual(walVersion, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(path).AsSpan(60, 4)));
            }
            finally { CameraAgentStatePreflight.SnapshotCopyBarrier = previous; }
        }
        finally { root.Delete(recursive: true); }
    }

    private static CameraAgentStatePreflightFinding? InspectUnchanged(string path)
    {
        var main = File.ReadAllBytes(path);
        var wal = File.Exists(path + "-wal") ? File.ReadAllBytes(path + "-wal") : null;
        var hasShm = File.Exists(path + "-shm");
        var root = Path.GetDirectoryName(path)!;
        var instance = Guid.NewGuid();
        // Only the raw boundary is provisioned. No Linux bind mounts or installed catalog are needed.
        var report = CameraAgentStatePreflight.Evaluate(
            InstallationPaths.Create(root, instance, "hyg-v44-production"), instance, null, null,
            new(CameraAgentStateContract.Current, null, 1, null), CameraAgentStateContract.Current,
            1000, 1000, HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess,
            new(Path.Combine(root, "identity.db"), path));

        CollectionAssert.AreEqual(main, File.ReadAllBytes(path));
        Assert.AreEqual(wal is not null, File.Exists(path + "-wal"));
        if (wal is not null)
            CollectionAssert.AreEqual(wal, File.ReadAllBytes(path + "-wal"));
        Assert.AreEqual(hasShm, File.Exists(path + "-shm"));
        Assert.IsFalse(File.Exists(path + "-journal"));
        var finding = report.Findings.SingleOrDefault(item => item.Boundary == "raw-ingress");
        if (finding is not null)
        {
            Assert.IsTrue(finding.Blocking);
            Assert.AreEqual(path, finding.Path);
            Assert.AreEqual("1", finding.Expected);
        }
        return finding;
    }
}
