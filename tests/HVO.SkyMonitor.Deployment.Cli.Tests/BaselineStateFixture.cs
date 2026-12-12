using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

internal static class BaselineStateFixture
{
    public const string IdentityMigration = "20261128144428_InitialIdentity";
    public const string RawIngressVersion = "1";

    public static string AutomationCountersSql { get; } = ReadSql("BaselineAutomationCounters.sql");

    public static void CreateRawIngress(string path)
    {
        SafeFileSystem.CreateOwnerDirectory(Path.GetDirectoryName(path)!);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        WriteRawIngress(connection);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only the embedded baseline DDL is executed in the disposable test database.")]
    public static void WriteRawIngress(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = ReadSql("BaselineRawIngress.sql");
        command.ExecuteNonQuery();
        Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection), "The fixture must match the installer's raw-ingress baseline fingerprint.");
    }

    private static string ReadSql(string name)
    {
        using var stream = typeof(BaselineStateFixture).Assembly.GetManifestResourceStream(
            $"HVO.SkyMonitor.Deployment.Cli.Tests.{name}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
