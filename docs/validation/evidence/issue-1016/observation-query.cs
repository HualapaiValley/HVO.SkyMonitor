#:package Microsoft.Data.Sqlite@10.0.15
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.Data.Sqlite;

// Run against a built CameraAgent assembly directory from either revision.
var binaries = Path.GetFullPath(args.Single());
AssemblyLoadContext.Default.Resolving += (context, name) =>
    File.Exists(Path.Combine(binaries, name.Name + ".dll")) ? context.LoadFromAssemblyPath(Path.Combine(binaries, name.Name + ".dll")) : null;
var common = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(binaries, "HVO.SkyMonitor.CameraAgent.Common.dll"));
const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
var schema = (string)common.GetType("HVO.SkyMonitor.CameraAgent.Common.RawIngress.SqliteRawCaptureJournal", true)!
    .GetField("TransientSchemaSql", privateStatic)!.GetValue(null)!;
var factory = common.GetType("HVO.SkyMonitor.CameraAgent.Common.Transients.SqliteCameraAgentTransientOperatorProjection", true)!
    .GetMethod("CreateSummaryCommand", privateStatic)!;
var epoch = new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero);
const string center = "00000000-0000-0000-0000-000000000001";
foreach (var size in new[] { 1000, 5000, 20000 })
{
    using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
    db.Open();
    using var ddl = db.CreateCommand();
#pragma warning disable CA2100 // The DDL comes from the selected revision's compiled journal schema.
    ddl.CommandText = schema + """
        CREATE TABLE transient_worker_candidates(candidate_id TEXT PRIMARY KEY, causal_extraction_json BLOB,
            observation_extraction_json BLOB, assessment_execution_json BLOB);
        """;
#pragma warning restore CA2100
    ddl.ExecuteNonQuery();
    using var insert = db.CreateCommand();
    insert.CommandText = """
        INSERT INTO transient_candidates(candidate_id,event_id,agent_id,mode,required,reservation_identity_sha256,
            state,phase,candidate_state,candidate_payload,finalization_payload,timeout_unix_ms,created_unix_ms,updated_unix_ms)
        VALUES($id,$id,'fixture','edge',0,hex(zeroblob(32)),$state,$phase,$candidateState,$candidate,$final,0,$created,$created);
        """;
    insert.Parameters.Add("$id", SqliteType.Text);
    insert.Parameters.Add("$state", SqliteType.Text);
    insert.Parameters.Add("$phase", SqliteType.Text);
    insert.Parameters.Add("$candidateState", SqliteType.Text);
    insert.Parameters.Add("$candidate", SqliteType.Blob);
    insert.Parameters.Add("$final", SqliteType.Blob);
    insert.Parameters.Add("$created", SqliteType.Integer);
    using var source = db.CreateCommand();
    source.CommandText = """
        INSERT INTO transient_candidate_sources VALUES ($id,0,'00000000000000000000000000000001',1,'v1','v1',1,
            $id,1,'raw',hex(zeroblob(32)),hex(zeroblob(32)),$first,$last,1,'fixture','v1');
        """;
    source.Parameters.Add("$id", SqliteType.Text);
    source.Parameters.Add("$first", SqliteType.Integer);
    source.Parameters.Add("$last", SqliteType.Integer);
    var seed = Stopwatch.StartNew();
    using (var transaction = db.BeginTransaction())
    {
        insert.Transaction = source.Transaction = transaction;
        for (var i = 0; i < size; i++)
        {
            var id = (i + 1).ToString("x32", CultureInfo.InvariantCulture);
            var first = epoch.AddHours(i);
            var last = first.AddTicks(2);
            var kind = i % 4;
            var payload = $$"""{"centerEvidenceId":"{{center}}","contextSources":[{"evidenceId":"{{center}}","observationStartedUtc":"{{first:O}}","observationEndedUtc":"{{last:O}}"}]}""";
            var final = $$"""{"event":{"firstObservedUtc":"{{first:O}}","lastObservedUtc":"{{last:O}}"} }""";
            insert.Parameters["$id"].Value = id;
            insert.Parameters["$state"].Value = kind == 0 ? "pending" : kind == 3 ? "validated" : "provisional";
            insert.Parameters["$phase"].Value = kind == 0 ? "reserved" : kind == 3 ? "finalized" : "candidate_persisted";
            insert.Parameters["$candidateState"].Value = kind == 0 ? DBNull.Value : "Provisional";
            insert.Parameters["$candidate"].Value = kind == 0 ? DBNull.Value : Encoding.UTF8.GetBytes(payload);
            insert.Parameters["$final"].Value = kind == 3 ? Encoding.UTF8.GetBytes(final) : DBNull.Value;
            insert.Parameters["$created"].Value = (kind == 0 ? first : first.AddDays(2)).ToUnixTimeMilliseconds();
            insert.ExecuteNonQuery();
            if (kind == 2)
            {
                source.Parameters["$id"].Value = id;
                source.Parameters["$first"].Value = first.UtcTicks;
                source.Parameters["$last"].Value = last.UtcTicks;
                source.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }
    seed.Stop();
    ddl.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()";
    Console.WriteLine(FormattableString.Invariant(
        $"seed {seed.Elapsed.TotalMicroseconds / size:F2} us/candidate, {ddl.ExecuteScalar()} database bytes"));

    var start = epoch.AddHours(size / 2);
    object?[] parameters = [db, null, start.UtcTicks, start.AddDays(1).AddTicks(-1).UtcTicks, 100, true, true];
    // The parent factory also accepts the presence of the normalized sources table.
    using var query = (SqliteCommand)factory.Invoke(null, factory.GetParameters().Length == 8 ? [.. parameters, true] : parameters)!;
    var sql = query.CommandText;
#pragma warning disable CA2100 // Both commands use the production query text with its original parameters.
    query.CommandText = "EXPLAIN QUERY PLAN " + sql;
    using (var reader = query.ExecuteReader())
    {
        Console.WriteLine($"SQLite {db.ServerVersion}, {size} candidates");
        var plan = new List<string>();
        while (reader.Read()) plan.Add(reader.GetString(3));
        foreach (var step in plan) Console.WriteLine(step);
        if (factory.GetParameters().Length == 7 &&
            (!plan.Any(step => step.Contains("SEARCH transient_candidates USING INDEX ix_transient_observation_position", StringComparison.Ordinal)) ||
             !plan.Any(step => step.Contains("SEARCH transient_candidates USING INDEX ix_transient_observation_long_end", StringComparison.Ordinal)) ||
             plan.Any(step => step.StartsWith("SCAN transient_candidates", StringComparison.Ordinal))))
            throw new InvalidDataException("The observation range no longer uses both journal indexes.");
    }
    query.CommandText = sql;
#pragma warning restore CA2100
    var elapsed = new List<double>();
    for (var run = 0; run < 24; run++)
    {
        var timer = Stopwatch.StartNew();
        using var reader = query.ExecuteReader();
        var count = 0;
        while (reader.Read())
        {
            var expected = size / 2 + 24 - count;
            if (reader.GetString(0) != expected.ToString("x32", CultureInfo.InvariantCulture) || reader.GetInt64(14) != 24)
                throw new InvalidDataException("Unexpected candidate identity, order or range count.");
            count++;
        }
        if (count != 24) throw new InvalidDataException("Incomplete result.");
        if (run >= 3) elapsed.Add(timer.Elapsed.TotalMilliseconds);
    }
    elapsed.Sort();
    Console.WriteLine(FormattableString.Invariant($"median {elapsed[10]:F4} ms, 21 reads"));
}
