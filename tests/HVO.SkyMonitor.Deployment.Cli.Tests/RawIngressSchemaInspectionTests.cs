using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class RawIngressSchemaInspectionTests
{
    private const string WildcardTable = "CREATE TABLE sqliteXforeign(value TEXT);";
    private const string ApplicationTable = "CREATE TABLE application_data(value TEXT);";
    private const string Repair = "Restore a verified CameraAgent checkpoint or backup to repair the raw journal.";

    [TestMethod]
    [DataRow(false, null, null, null)]
    [DataRow(false, WildcardTable, "0", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(false, ApplicationTable, "0", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(true, null, null, null)]
    [DataRow(true, WildcardTable, null, null)]
    [DataRow(true, ApplicationTable, "1", Repair)]
    [DataRow(true, "DROP TABLE silo_raw_admissions;", "1", Repair)]
    [DataRow(true, "PRAGMA user_version=2;", "2", CameraAgentStateContract.FreshInstallRequired)]
    [DataRow(true, "PRAGMA application_id=0;", "1", CameraAgentStateContract.FreshInstallRequired)]
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Fixed fixture statements only.")]
    public void PreflightCountsLiteralPrefixesButFingerprintsWithLike(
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
            Assert.IsNotNull(finding);
            Assert.AreEqual("raw-ingress-schema", finding.Code);
            Assert.AreEqual(rejectedVersion, finding.Observed);
            Assert.AreEqual(remediation, finding.Remediation);
        }
        finally { root.Delete(recursive: true); }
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

            // #727. The last writer checkpoints between copying the main file and copying the WAL.
            // Preflight must retry from the new main file, never report the stale copy.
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
        Assert.IsFalse(File.Exists(path + "-shm"));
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
