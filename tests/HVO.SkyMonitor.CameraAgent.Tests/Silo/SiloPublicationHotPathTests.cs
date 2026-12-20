using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;
using static HVO.SkyMonitor.CameraAgent.Common.Silo.SiloSqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloPublicationHotPathTests
{
    private static readonly string[] RecordedWriterGroups = ["recorded|1"];
    private static readonly string[] PendingPublications = ["pending|1|0"];
    private static readonly string[] RetryablePublications =
        ["member|1|1", "reopen|1|1", "compute|1|1", "optional|1|1", "manifest|1|1", "pending|1|0"];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WriterEvidenceUsesOpenIndexAcrossAllWriterStates()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        using var writer = await silo.State.OpenConnectionAsync(token).ConfigureAwait(false);
        await ExecuteAsync(writer, null, """
            INSERT INTO staged_groups(group_id, revision_id, group_kind, draft_sha256, draft_json, state,
                staged_unix_ms, updated_unix_ms, manifest_sha256, manifest_length, manifest_version_id,
                manifest_verified_unix_ms, journal_generation, journal_sequence)
            SELECT state, '1', 'test', printf('%064d', 0), '{}', state, 0, 0,
                CASE WHEN qualified THEN printf('%064d', 0) END, CASE WHEN qualified THEN 1 END,
                CASE WHEN qualified THEN 'version' END, CASE WHEN qualified THEN 0 END,
                CASE WHEN recorded THEN 1 END, CASE WHEN recorded THEN 1 END
            FROM (SELECT 'staged' AS state, 0 AS qualified, 0 AS recorded UNION ALL
                SELECT 'payloads-qualified', 0, 0 UNION ALL SELECT 'manifest-qualified', 1, 0 UNION ALL
                SELECT 'recorded', 1, 1 UNION ALL SELECT 'visible', 1, 1 UNION ALL SELECT 'abandoned', 0, 0);
            """, token).ConfigureAwait(false);

        var sql = SiloPublicationState.AwaitingFirstP4Sql;
        await AssertPlanAsync(writer, sql, "staged_groups_open", token).ConfigureAwait(false);
        var original = await ReadRowsAsync(writer, null, "SELECT group_id, revision_id FROM staged_groups WHERE state = 'recorded';", token)
            .ConfigureAwait(false);
        CollectionAssert.AreEqual(RecordedWriterGroups, original);
        var evidence = await silo.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        CollectionAssert.AreEqual(original, evidence.AwaitingFirstP4.Select(static row => row.Item1 + "|" + row.Item2).ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task EvaluationUsesOpenIndexAndKeepsRetrySelectionInJournalOrder(int retry)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        using var index = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        await SeedPublicationsAsync(index, token).ConfigureAwait(false);
        var sql = SiloCatalogIndex.EvaluationCandidatesSql;
        var original = sql.Replace("state <> 'visible' AND (state", "state", StringComparison.Ordinal)
            .Replace("'conflict'))", "'conflict')", StringComparison.Ordinal);
        await AssertPlanAsync(index, sql, "publications_open", token, ("$retry", retry)).ConfigureAwait(false);
        var actual = await ReadRowsAsync(index, null, sql, token, ("$retry", retry)).ConfigureAwait(false);
        CollectionAssert.AreEqual(await ReadRowsAsync(index, null, original, token, ("$retry", retry)).ConfigureAwait(false), actual);
        CollectionAssert.AreEqual(retry == 0 ? PendingPublications : RetryablePublications, actual);
    }

    [TestMethod]
    [DataRow("member", "artifact", "1", "member|pending;reopen|pending")]
    [DataRow("member", "artifact", "wrong-revision", "")]
    [DataRow("member", "miss", "1", "")]
    [DataRow("manifest", "manifest", "1", "manifest|pending")]
    [DataRow("manifest", "conflict", "1", "")]
    [DataRow("manifest", "expired", "1", "")]
    public async Task RequeueUsesOpenIndexAndChangesOnlyMatchingRoles(string kind, string id, string revision, string changed)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        using var index = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        await SeedPublicationsAsync(index, token).ConfigureAwait(false);
        var sql = SiloCatalogIndex.RequeueSql;
        var original = sql.Replace("state <> 'visible' AND ", "", StringComparison.Ordinal);
        (string, object?)[] parameters = [("$kind", kind), ("$id", id), ("$revision", revision)];
        await AssertPlanAsync(index, sql, "publications_open", token, parameters).ConfigureAwait(false);

        var originalRows = await ProjectUpdateAsync(original).ConfigureAwait(false);
        var updatedRows = await ProjectUpdateAsync(sql).ConfigureAwait(false);
        CollectionAssert.AreEqual(originalRows, updatedRows);
        var pending = updatedRows.Where(static row => !row.StartsWith("pending|", StringComparison.Ordinal) &&
            row.Contains("|pending|||", StringComparison.Ordinal)).Select(static row => row.Split('|')[0] + "|pending");
        Assert.AreEqual(changed, string.Join(';', pending));

        async Task<string[]> ProjectUpdateAsync(string update)
        {
            using var transaction = BeginImmediate(index);
            await ExecuteAsync(index, transaction, update, token, parameters).ConfigureAwait(false);
            return await ReadRowsAsync(index, transaction, """
                SELECT group_id, state, outcome, outcome_detail, manifest_status FROM publications ORDER BY sequence;
                """, token).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BoundedDirectSuccessorUsesListingOnlyWhenTheKeyMisses(bool missing)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var prior = await silo.WriterEvidenceAsync().ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        var head = await silo.WriterEvidenceAsync().ConfigureAwait(false);
        var key = SiloObjectNamespace.SegmentKey(head.Head!.Value);
        var listCalls = 0;
        if (missing)
        {
            // Make the first lookup miss but leave the key discoverable to the ordinary listing path.
            silo.Local.MissOnRead = candidate => candidate == key && Volatile.Read(ref listCalls) == 0;
        }
        silo.Local.BeforeList = _ =>
        {
            Interlocked.Increment(ref listCalls);
            return Task.CompletedTask;
        };
        var walker = new SiloJournalWalker(silo.Local, silo.Binding, silo.Authority);
        var delivered = new List<SiloJournalPosition>();
        var end = await walker.WalkAsync(prior.Head, prior.HeadSha256, segment =>
        {
            delivered.Add(segment.Position);
            return ValueTask.FromResult(true);
        }, token, SiloJournalBound.Of(head)).ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { head.Head.Value }, delivered);
        Assert.AreEqual(head.HeadSha256, end.LastSha256);
        Assert.AreEqual(missing ? 1 : 0, listCalls);
    }

    [TestMethod]
    public async Task GenerationBoundaryStillListsAndRequiresTheWitness()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var prior = await silo.WriterEvidenceAsync().ConfigureAwait(false);
        var open = new SiloGenerationOpenRecord(2, "restore", 1, new Dictionary<string, long> { ["capture-sequence"] = 100 },
            prior.Head, prior.HeadSha256);
        var committed = await silo.Journal.OpenGenerationAsync(open, token).ConfigureAwait(false);
        var head = await silo.WriterEvidenceAsync().ConfigureAwait(false);
        var listCalls = 0;
        silo.Local.BeforeList = _ =>
        {
            Interlocked.Increment(ref listCalls);
            return Task.CompletedTask;
        };
        var walker = new SiloJournalWalker(silo.Local, silo.Binding, silo.Authority);
        var unproven = await walker.WalkAsync(prior.Head, prior.HeadSha256, _ => ValueTask.FromResult(true), token,
            SiloJournalBound.Of(head)).ConfigureAwait(false);
        Assert.AreEqual(SiloPrefixEnd.UnprovenGeneration, unproven.Reason);
        Assert.IsGreaterThan(0, listCalls);

        silo.Authority.WitnessedOpenings.Add((2, committed.Sha256));
        var end = await walker.WalkAsync(prior.Head, prior.HeadSha256, _ => ValueTask.FromResult(true), token,
            SiloJournalBound.Of(head)).ConfigureAwait(false);
        Assert.AreEqual(committed.Position, end.Last);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConsecutivePublicationsVerifyTheCursorWithoutListingAndRestartStillReadsIt(bool replaceCursorVersion)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        silo.Local.BeforeList = _ => throw new AssertFailedException("A same-generation successor should not require LIST.");
        for (var sequence = 1; sequence <= 2; sequence++)
        {
            var previous = SiloObjectNamespace.SegmentKey(new(1, sequence));
            if (replaceCursorVersion && sequence == 2)
            {
                var version = silo.Local.Current(previous)!;
                Assert.AreNotEqual(version, silo.Local.Plant(previous, silo.Local.Read(previous, version)));
            }
            var previousBytes = silo.Local.BytesServed(previous);
            var draft = SiloDrafts.Capture(silo.Payloads, sequence);
            var outcome = await silo.PublishAsync(draft).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible, outcome.State);
            Assert.IsGreaterThan(previousBytes, silo.Local.BytesServed(previous));

            foreach (var member in draft.Members)
            {
                var key = SiloObjectNamespace.PayloadKey(member.RetentionClass, member.Sha256);
                Assert.AreEqual(3 * member.Length, silo.Local.BytesServed(key), "P1, P3 and P4 each need an exact-version read.");
            }
        }

        var current = SiloObjectNamespace.SegmentKey(new(1, 3));
        var currentBytes = silo.Local.BytesServed(current);
        await silo.RestartAsync().ConfigureAwait(false);
        await silo.CatchUpAsync().ConfigureAwait(false);
        Assert.IsGreaterThan(currentBytes, silo.Local.BytesServed(current));
    }

    [TestMethod]
    [DataRow(false, false, DisplayName = "Same-version cursor body damage")]
    [DataRow(false, true, DisplayName = "Same-version cursor body exceeds the metadata bound")]
    [DataRow(true, false, DisplayName = "Successful cursor HEAD with unavailable GET")]
    public async Task UnreadableIndexedCursorPreventsTheNextP4AndRetainsSpool(bool getUnavailable, bool oversized)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var first = await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, first.State);

        var cursor = await silo.Index.ReadCursorAsync(token).ConfigureAwait(false);
        var key = SiloObjectNamespace.SegmentKey(new(1, 2));
        var version = silo.Local.Current(key)!;
        if (getUnavailable)
            silo.Local.ReadUnavailable = candidate => candidate == key;
        else if (oversized)
        {
            var indexedVersion = silo.Local.Locator(key, version);
            var bytes = new byte[SiloJson.MaximumMetadataObjectBytes + 1];
            silo.Local.ReadContentOverride = locator => locator == indexedVersion ? new MemoryStream(bytes) : null;
        }
        else
            silo.Local.Damage(key, version);
        Assert.AreEqual(version, await silo.Local.LocateCurrentVersionAsync(key, token).ConfigureAwait(false));

        var draft = SiloDrafts.Capture(silo.Payloads, 2);
        if (getUnavailable)
        {
            var result = await silo.PublishAsync(draft).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Recorded, result.State);
            var authority = await silo.Index.ReadAuthorityAsync(token).ConfigureAwait(false);
            Assert.AreEqual(SiloPrefixEnd.SourceUnavailable, authority.EndReason);
            Assert.IsTrue(authority.UnknownInterval);
        }
        else
        {
            var divergence = await Assert.ThrowsExactlyAsync<SiloCatalogDivergedException>(() => silo.PublishAsync(draft))
                .ConfigureAwait(false);
            if (oversized)
                StringAssert.Contains(divergence.Message, "the metadata object exceeds its bound", StringComparison.Ordinal);
        }

        Assert.AreEqual(cursor, await silo.Index.ReadCursorAsync(token).ConfigureAwait(false));
        Assert.IsNull(await silo.Index.ReadPublicationAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false));
        var group = await silo.State.ReadGroupAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(group);
        Assert.AreEqual(SiloStagedState.Recorded, group.State);
        foreach (var member in group.Members)
        {
            Assert.IsFalse(member.Released);
            Assert.IsFalse(silo.Payloads.Released.ContainsKey(member.Draft.SourceToken));
        }
        Assert.IsNotNull(await silo.StateRoot.Spool.ReadAsync(SiloObjectSpool.NameOf(group.ManifestSha256!),
            group.ManifestSha256!, token).ConfigureAwait(false));

        if (getUnavailable)
        {
            silo.Local.ReadUnavailable = null;
            var recovered = await silo.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible, recovered.State);
            Assert.IsFalse((await silo.Index.ReadAuthorityAsync(token).ConfigureAwait(false)).UnknownInterval);
        }
    }

    [TestMethod]
    public async Task InterruptedP4RetainsSpoolWhenTheAlreadyIndexedCursorCannotBeRead()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        silo.Faults.Armed = SiloFaultPoint.AfterIndexApplied;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => silo.PublishAsync(draft)).ConfigureAwait(false);
        var cursor = await silo.Index.ReadCursorAsync(token).ConfigureAwait(false);
        var key = SiloObjectNamespace.SegmentKey(new(1, 2));
        silo.Local.ReadUnavailable = candidate => candidate == key;

        var result = await silo.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);

        Assert.AreEqual(SiloStagedState.Recorded, result.State);
        Assert.AreEqual(cursor, await silo.Index.ReadCursorAsync(token).ConfigureAwait(false));
        Assert.AreEqual(SiloPrefixEnd.SourceUnavailable,
            (await silo.Index.ReadAuthorityAsync(token).ConfigureAwait(false)).EndReason);
        Assert.IsEmpty(silo.Payloads.Released);

        silo.Local.ReadUnavailable = null;
        var recovered = await silo.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, recovered.State);
        Assert.HasCount(draft.Members.Count, silo.Payloads.Released);
    }

    [TestMethod]
    public async Task ScopedConnectionReusesValidatedHandleAndRefusesExternalFormatChange()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var path = silo.StateRoot.PublicationDatabasePath;
        var database = new SiloDatabase(path, SiloPublicationState.Format, SiloPublicationState.BindingMetadata(silo.Binding));
        await database.WithPublicationConnectionAsync(async () =>
        {
            SqliteConnection connection;
            using (var first = await database.RentAsync(token).ConfigureAwait(false))
            {
                connection = first.Connection;
                Assert.AreEqual(2L, await ScalarLongAsync(connection, null, "PRAGMA synchronous;", token).ConfigureAwait(false));
            }
            using (var second = await database.RentAsync(token).ConfigureAwait(false))
            {
                Assert.AreSame(connection, second.Connection);
            }
            using (var external = await silo.State.OpenConnectionAsync(token).ConfigureAwait(false))
                await ExecuteAsync(external, null, "PRAGMA user_version = 999;", token).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(async () =>
            {
                using var rejected = await database.RentAsync(token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ScopedConnectionRefusesAReplacedWalBeforeTheNextBorrow()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var path = silo.StateRoot.PublicationDatabasePath;
        var database = new SiloDatabase(path, SiloPublicationState.Format, SiloPublicationState.BindingMetadata(silo.Binding));
        await database.WithPublicationConnectionAsync(async () =>
        {
            var wal = path + "-wal";
            var parkedWal = wal + ".parked";
            File.Move(wal, parkedWal);
            try
            {
                await Assert.ThrowsExactlyAsync<IOException>(async () =>
                {
                    using var rejected = await database.RentAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            finally
            {
                File.Move(parkedWal, wal);
            }
        }, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PartialPutRetainsEveryUnresolvedMemberUntilTheBatchCanBeQualified()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        var payloadKey = SiloObjectNamespace.PayloadKey(draft.Members[0].RetentionClass, draft.Members[0].Sha256);
        var pendingKey = SiloObjectNamespace.PayloadKey(draft.Members[1].RetentionClass, draft.Members[1].Sha256);
        await silo.Publisher.StageAsync(draft, token).ConfigureAwait(false);

        using var landed = new ManualResetEventSlim();
        silo.Local.AfterLanding = key =>
        {
            if (key == payloadKey) landed.Set();
        };
        silo.Local.CrashBeforeLanding = key => key == pendingKey && landed.Wait(TimeSpan.FromSeconds(10), token);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            silo.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).AsTask()).ConfigureAwait(false);
        var staged = await silo.State.ReadGroupAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(staged);
        Assert.AreEqual(SiloStagedState.Staged, staged.State);
        Assert.IsTrue(staged.Members.All(static member => member.PutUnresolved && member.VersionId is null && !member.Released));
        var landedVersion = silo.Local.Current(payloadKey);
        Assert.IsNotNull(landedVersion);
        Assert.IsNull(silo.Local.Current(pendingKey));

        silo.Local.CrashBeforeLanding = null;
        silo.Local.AfterLanding = null;
        await silo.RestartAsync().ConfigureAwait(false);
        var recovered = await silo.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        Assert.AreEqual("visible", recovered.CatalogState);
        Assert.AreEqual(landedVersion, silo.PublishRecord(draft.GroupId).Members[0].Locator.VersionId);
        var released = await silo.State.ReadGroupAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(released);
        Assert.IsTrue(released.Members.All(static member => !member.PutUnresolved && member.Released));
    }

    [TestMethod]
    public async Task PublicationMeasuresAllSixPhases()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var phases = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "camera_agent.workload.silo_publish.phase.duration" &&
                instrument.Meter.Name == CameraAgentWorkloadTelemetry.MeterName)
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "phase" && tag.Value is string phase && value >= 0)
                    phases.Add(phase);
            }
        });
        listener.Start();

        var result = await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, result.State);
        foreach (var phase in new[] { "stage", "p1", "p2", "p3", "p4", "release" })
            CollectionAssert.Contains(phases.ToArray(), phase);
    }

    private static async Task SeedPublicationsAsync(SqliteConnection index, CancellationToken token) =>
        await ExecuteAsync(index, null, """
            INSERT INTO publications(group_id, revision_id, group_kind, generation, sequence, record_index,
                manifest_sha256, manifest_length, manifest_status, state, requires_members, outcome, outcome_detail)
            SELECT id, '1', 'test', 1, seq, 0, printf('%064d', 0), 1, manifest, state, seq <> 9, outcome, outcome
            FROM (SELECT 'member' AS id, 1 AS seq, 'missing' AS manifest, 'closed' AS state, 'missing' AS outcome UNION ALL
                SELECT 'reopen', 2, 'verified', 'closed', 'temporarily-unavailable' UNION ALL
                SELECT 'compute', 3, 'verified', 'closed', 'unverified' UNION ALL
                SELECT 'optional', 4, 'verified', 'closed', 'unverified' UNION ALL
                SELECT 'manifest', 5, 'unverified', 'closed', 'unverified' UNION ALL
                SELECT 'conflict', 6, 'conflict', 'closed', 'conflict' UNION ALL
                SELECT 'expired', 7, 'verified', 'closed', 'policy-expired' UNION ALL
                SELECT 'manifest-conflict', 8, 'conflict', 'closed', 'missing' UNION ALL
                SELECT 'pending', 9, 'pending', 'pending', NULL UNION ALL
                SELECT 'visible', 10, 'verified', 'visible', NULL);
            INSERT INTO publication_members(group_id, revision_id, ordinal, artifact_id, artifact_revision, sha256, length,
                facts_sha256, required, store_id, bucket, key, version_id)
            SELECT group_id, '1', 0, 'artifact', '1', manifest_sha256, 1, manifest_sha256,
                group_id <> 'optional', 'store', 'bucket', 'key', 'version'
            FROM publications WHERE group_id IN ('member','optional','visible','conflict','expired');
            INSERT INTO dependencies(group_id, revision_id, ordinal, artifact_id, artifact_revision, sha256, kind, required)
            SELECT group_id, '1', 0, 'artifact', '1', manifest_sha256,
                CASE WHEN group_id = 'compute' THEN 'compute' ELSE 'reopen' END, group_id <> 'optional'
            FROM publications WHERE group_id IN ('reopen', 'compute', 'optional');
            """, token).ConfigureAwait(false);

    private async Task AssertPlanAsync(SqliteConnection db, string sql, string expectedIndex, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        var plan = await ReadRowsAsync(db, null, "EXPLAIN QUERY PLAN " + sql, token, parameters).ConfigureAwait(false);
        TestContext.WriteLine(string.Join(Environment.NewLine, plan));
        Assert.IsTrue(plan.Any(line => line.Contains("USING INDEX " + expectedIndex, StringComparison.Ordinal)));
        Assert.IsFalse(plan.Any(line => line.Contains("USE TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal)));
    }

    private static async Task<string[]> ReadRowsAsync(SqliteConnection db, SqliteTransaction? transaction, string sql,
        CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(db, transaction, sql, parameters);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))));
        return [.. rows];
    }
}
