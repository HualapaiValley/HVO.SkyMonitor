extern alias InstallerRuntime;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using CameraAgentStateCounters = InstallerRuntime::HVO.SkyMonitor.Deployment.CameraAgentStateCounters;
using CameraAgentStateLayout = InstallerRuntime::HVO.SkyMonitor.Deployment.CameraAgentStateLayout;

namespace HVO.SkyMonitor.CameraAgent.Tests.State;

/// <summary>
/// The guard for #1314 R9: every counter-like column in the CameraAgent lifecycle checkpoint stores is either carried across a snapshot
/// restore (<see cref="CameraAgentStateCounters.All"/>) or audited as one that never leaves the instance and is never
/// sent back (<see cref="CameraAgentStateCounters.Local"/>), exactly once. Stores are created by the current runtime.
/// </summary>
[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Deployment")]
[DoNotParallelize]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed partial class CameraAgentStateCountersAuditTests
{
    private static readonly Regex CounterName = CounterNamePattern();

    [TestMethod]
    public async Task EveryCounterLikeColumnInTheCheckpointStores_IsCarriedOrAuditedAsLocalExactlyOnce()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.InitializeStoresAsync().ConfigureAwait(false);
        var columns = CounterLikeColumns(harness, out var auditedTables);
        string[] newerTables =
        [
            "automation_script_stops", "environmental_location_held_polls", "silo_raw_admissions", "AspNetUserPasskeys",
            "centered_acquisition_owners", "centered_exposure_runs", "centered_exposure_attempts",
            "centered_exposure_products", "centered_exposure_holds",
            "processing_centered_registration_input_failures", "processing_centered_windows",
            "processing_centered_attempt_calendar", "processing_centered_product_clock", "processing_centered_window_holds",
            "processing_centered_output_availability", "processing_centered_view_window_work",
            "processing_centered_view_cursors", "processing_centered_view_retry", "processing_centered_view_trail_work",
            "processing_centered_view_bases", "processing_centered_view_changes", "processing_centered_view_revisions",
            "processing_centered_view_members", "processing_centered_view_intervals", "processing_centered_view_selections"
        ];
        Assert.IsEmpty(newerTables.Where(table => !auditedTables.Contains(table)).ToArray(),
            "The audit must inspect newer runtime tables, including those without counter-like columns.");
        Assert.IsGreaterThan(50, columns.Count, "The DDL scan found too few counter-like columns to be reading the stores.");
        var unclassified = new List<string>();
        var both = new List<string>();
        foreach (var (location, table, column, autoIncrement) in columns)
        {
            var carried = CameraAgentStateCounters.All.Any(counter => counter.Store == location &&
                (counter.Table == table && counter.ValueColumn == column ||
                 autoIncrement && counter.Kind == CameraAgentStateCounters.CounterKind.AutoIncrement && counter.FixedKey == table));
            var local = CameraAgentStateCounters.Local.ContainsKey($"{table}.{column}");
            if (!carried && !local) unclassified.Add($"{location} {table}.{column}");
            if (carried && local) both.Add($"{location} {table}.{column}");
        }

        Assert.IsEmpty(unclassified,
            "These columns may hand out a sequence or version a client holds; carry them in CameraAgentStateCounters.All " +
            "or audit them in CameraAgentStateCounters.Local with why they never leave the instance: " + string.Join("; ", unclassified));
        Assert.IsEmpty(both, "Classified as both carried and local: " + string.Join("; ", both));
    }

    [TestMethod]
    public async Task EveryRegistrationNamesAColumnTheStoresHave()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.InitializeStoresAsync().ConfigureAwait(false);
        var columns = CounterLikeColumns(harness, out _);
        var stale = CameraAgentStateCounters.Local.Keys
            .Where(key => !columns.Any(column => $"{column.Table}.{column.Column}" == key))
            .ToList();
        stale.AddRange(CameraAgentStateCounters.All
            .Where(counter => !columns.Any(column => column.Location == counter.Store &&
                (counter.Kind == CameraAgentStateCounters.CounterKind.AutoIncrement
                    ? column.AutoIncrement && column.Table == counter.FixedKey
                    : column.Table == counter.Table && column.Column == counter.ValueColumn)))
            .Select(static counter => $"{counter.Store} {counter.Name}"));

        Assert.IsEmpty(stale, "Registered for a column no store has: " + string.Join("; ", stale));
    }

    [TestMethod]
    public async Task EveryCarriedCounterKey_MatchesTheBaselineStorageType()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.InitializeStoresAsync().ConfigureAwait(false);
        foreach (var counter in CameraAgentStateCounters.All)
        {
            using var connection = OpenStore(harness, counter.Store);
            // SQLite only creates sqlite_sequence for databases with AUTOINCREMENT tables.
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT type FROM pragma_table_info($table) WHERE name = $column;";
            command.Parameters.AddWithValue("$table", counter.Table);
            command.Parameters.AddWithValue("$column", counter.KeyColumn);
            var type = await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
            Assert.IsNotNull(type, $"{counter.Store} {counter.Table}.{counter.KeyColumn}");
            Assert.AreEqual(counter.IntegerKey, type.Contains("INT", StringComparison.OrdinalIgnoreCase),
                $"{counter.Store} {counter.Name}");
        }
    }

    private static List<(string Location, string Table, string Column, bool AutoIncrement)> CounterLikeColumns(
        CameraAgentStateStoreHarness harness, out HashSet<string> auditedTables)
    {
        auditedTables = new HashSet<string>(StringComparer.Ordinal);
        var columns = new List<(string, string, string, bool)>();
        foreach (var location in CameraAgentStateLayout.SqliteStores)
        {
            using var connection = OpenStore(harness, location);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name, sql FROM sqlite_schema WHERE type = 'table' AND name NOT GLOB 'sqlite_*';";
            using var tables = command.ExecuteReader();
            while (tables.Read())
            {
                var table = tables.GetString(0);
                auditedTables.Add(table);
                var sql = tables.GetString(1);
                var tableBody = sql[(sql.IndexOf('(', StringComparison.Ordinal) + 1)..sql.LastIndexOf(')')];
                foreach (var definition in SplitTopLevel(tableBody))
                {
                    var column = ColumnPattern().Match(definition);
                    if (!column.Success) continue;
                    var name = column.Groups["name"].Value;
                    var rest = column.Groups["rest"].Value;
                    var primaryKey = rest.Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase);
                    var singleton = Regex.IsMatch(rest, $@"CHECK\s*\(\s*""?{Regex.Escape(name)}""?\s*=\s*1\s*\)",
                        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    var timestamp = name.EndsWith("_unix_ms", StringComparison.Ordinal) || name.EndsWith("_ticks", StringComparison.Ordinal);
                    if ((!timestamp && CounterName.IsMatch(name)) || (primaryKey && !singleton))
                        columns.Add((location, table, name, rest.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase)));
                }
            }
        }
        return columns;
    }

    private static SqliteConnection OpenStore(CameraAgentStateStoreHarness harness, string location)
    {
        var path = harness.StorePath(location);
        Assert.IsTrue(File.Exists(path), $"The current runtime did not create {location}.");
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return connection;
    }

    private static List<string> SplitTopLevel(string body)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var index = 0; index < body.Length; index++)
        {
            if (body[index] == '(') depth++;
            else if (body[index] == ')') depth--;
            else if (body[index] == ',' && depth == 0)
            {
                parts.Add(body[start..index].Trim());
                start = index + 1;
            }
        }
        parts.Add(body[start..].Trim());
        return parts;
    }

    [GeneratedRegex("(version|revision|sequence|generation|epoch|serial|next_|last_)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CounterNamePattern();

    [GeneratedRegex("^\"?(?<name>[A-Za-z_][A-Za-z_0-9]*)\"?\\s+(INTEGER|INT)\\b(?<rest>.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnPattern();
}
