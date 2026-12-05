using FluentAssertions;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using static HVO.SkyMonitor.CameraAgent.Common.Silo.SiloSqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloRestoreTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task PreviewIsHalfOpenAndFreezesTheJournalCutoffAcrossLateCapturesAndRestart()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var calendar = ObservingDayCalendar.ForDeployment(DeploymentLocationSnapshot.Create("test-site", 1, "test",
            null, DateTimeOffset.UnixEpoch, null, 35.2, -114, 1000, "America/Phoenix"));
        var day = calendar.Resolve(new DateOnly(2026, 11, 22));
        var before = Draft(silo, 1, day.StartUtc.AddTicks(-1));
        var first = Draft(silo, 2, day.StartUtc);
        var last = Draft(silo, 3, day.EndUtc.AddTicks(-1));
        var after = Draft(silo, 4, day.EndUtc);

        foreach (var draft in new[] { before, first, last, after })
            await silo.PublishAsync(draft).ConfigureAwait(false);
        var projecting = Draft(silo, 6, day.StartUtc.AddMinutes(10));
        silo.Faults.Armed = SiloFaultPoint.AfterAuthorityRecorded;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => silo.PublishAsync(projecting)).ConfigureAwait(false);

        var selection = new CameraAgentSiloRestoreSelection(ObservingDate: day.Date);
        var request = new CameraAgentSiloRestoreRequest(selection, PageSize: 1);
        CameraAgentSiloRestorePlan firstPage;
        using (var cache = Cache(silo))
        using (var restore = Restore(silo, cache, calendar))
        {
            firstPage = await restore.PlanAsync(request, token).ConfigureAwait(false);
            firstPage.Publications.Select(static p => p.GroupId).Should().Equal(first.GroupId);
            Assert.IsNotNull(firstPage.Next);
            var foreign = request with { Cursor = firstPage.Page with { BindingId = "different-instance" } };
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => restore.PlanAsync(foreign, token).AsTask()).ConfigureAwait(false);
            var utc = await restore.PlanAsync(new(new(FromUtc: day.StartUtc, ToUtc: day.EndUtc)), token).ConfigureAwait(false);
            utc.Publications.Select(static p => p.GroupId).Should().Equal(first.GroupId, last.GroupId);
            var hour = await restore.PlanAsync(new(new(FromUtc: day.StartUtc, ToUtc: day.StartUtc.AddHours(1))), token).ConfigureAwait(false);
            hour.Publications.Select(static p => p.GroupId).Should().Equal(first.GroupId);
            var result = await restore.ExecuteAsync(Batch(request, firstPage), token).ConfigureAwait(false);
            Assert.AreEqual("complete", result.State);
        }

        await silo.Publisher.PublishAsync(projecting.GroupId, projecting.RevisionId, token).ConfigureAwait(false);
        await silo.PublishAsync(Draft(silo, 5, day.StartUtc.AddSeconds(10))).ConfigureAwait(false);
        await silo.RestartAsync().ConfigureAwait(false);
        using var restartedCache = Cache(silo);
        using var restarted = Restore(silo, restartedCache, ObservingDayCalendar.Utc);
        var again = await restarted.ExecuteAsync(Batch(request, firstPage), token).ConfigureAwait(false);
        Assert.AreEqual("complete", again.State);
        Assert.IsTrue(again.Objects.All(static item => item.Reused));
        var second = await restarted.PlanAsync(request with { Cursor = firstPage.Next }, token).ConfigureAwait(false);
        second.Publications.Select(static p => p.GroupId).Should().Equal(last.GroupId);
        Assert.IsNull(second.Next);
    }

    [TestMethod]
    public async Task ArtifactIncludesItsSidecarAndExactCrossCaptureInputsWithoutDuplicatingBytes()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var anchor = SiloHarness.Start;
        var input = Draft(silo, 1, anchor.AddSeconds(-20));
        await silo.PublishAsync(input).ConfigureAwait(false);

        var capture = Draft(silo, 2, anchor);
        var raw = input.Members[0];
        var shared = raw with { ArtifactId = capture.Members[0].ArtifactId };
        var sidecar = SiloDrafts.Member(silo.Payloads, shared.ArtifactId, "raw-evidence", SiloRetentionClass.Metadata,
            "application/json", "{}"u8.ToArray()) with
        { ArtifactRevision = SiloArtifactStorage.RawEvidenceRevision };
        var unbound = Guid.NewGuid().ToString("D");
        capture = capture with
        {
            Members = [shared, sidecar, capture.Members[1] with { Required = false }],
            Dependencies = [new(raw.ArtifactId, raw.ArtifactRevision, raw.Sha256, SiloDependencyKind.Compute, true)],
            Provenance = capture.Provenance with
            {
                ComputeInputs = [new(shared.ArtifactId, shared.ArtifactRevision, [raw.ArtifactId]),
                    new(capture.Members[1].ArtifactId, capture.Members[1].ArtifactRevision, [unbound])]
            }
        };
        await silo.PublishAsync(capture).ConfigureAwait(false);
        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var byCapture = await restore.PlanAsync(new(new(CaptureId: Guid.Parse(capture.GroupId))), token).ConfigureAwait(false);
        Assert.IsTrue(byCapture.Objects.SelectMany(static item => item.Inputs).Any(input => input.Id == capture.Members[2].ArtifactId));
        Assert.AreEqual("unverified", byCapture.Objects.Single(item => item.Inputs[0].Id == unbound).State);
        var request = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(shared.ArtifactId), RevisionId: shared.ArtifactRevision));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        plan.Objects.SelectMany(static item => item.Inputs).Select(static input => input.Id).Should().NotContain(capture.Members[2].ArtifactId);
        plan.Objects.Single(item => item.Inputs.Any(item => item.Id == shared.ArtifactId && item.Revision == shared.ArtifactRevision))
            .Inputs.Select(static input => input.Id).Should().BeEquivalentTo([shared.ArtifactId, raw.ArtifactId]);
        plan.Objects.SelectMany(static item => item.Inputs).Should().Contain(item => item.Id == sidecar.ArtifactId && item.Revision == sidecar.ArtifactRevision);
        Assert.IsFalse(plan.Objects.Any(item => item.Inputs[0].Id == unbound));
        Assert.AreEqual("complete", (await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false)).State);

        var preview = capture.Members[2];
        silo.Local.Delete(silo.MemberLocator(capture.GroupId, preview.ArtifactId));
        var byRole = new CameraAgentSiloRestoreRequest(new(CaptureId: Guid.Parse(capture.GroupId), Roles: [preview.Role],
            Purpose: CameraAgentSiloRestorePurpose.Display));
        var previewPlan = await restore.PlanAsync(byRole, token).ConfigureAwait(false);
        var missing = previewPlan.Objects.Single(item => item.Inputs[0].Id == preview.ArtifactId);
        Assert.AreEqual("missing", missing.State);
        Assert.IsTrue(missing.Inputs[0].Required);
        Assert.AreEqual("incomplete", (await restore.ExecuteAsync(Batch(byRole, previewPlan), token).ConfigureAwait(false)).State);
    }

    [TestMethod]
    public async Task PreviewReportsAbsenceAndOutageBeforeTransferAndRetryRepairsBadContent()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(capture).ConfigureAwait(false);
        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(CaptureId: Guid.Parse(capture.GroupId)));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        var raw = silo.MemberLocator(capture.GroupId, capture.Members[0].ArtifactId);
        var preview = silo.MemberLocator(capture.GroupId, capture.Members[1].ArtifactId);
        var served = silo.Local.BytesServed(raw.Key);
        Assert.IsTrue(plan.OnlineBytes > 0);
        Assert.IsTrue(plan.Objects.All(static o => o.State == "transfer-ready"));
        silo.Local.HeadUnavailable = key => key == raw.Key;
        silo.Local.Delete(preview);
        var degraded = await restore.PlanAsync(request, token).ConfigureAwait(false);
        degraded.Objects.Select(static item => item.State).Should().Contain(["temporarily-unavailable", "missing"]);
        Assert.AreEqual(served, silo.Local.BytesServed(raw.Key), "preview does not GET a payload");
        var interrupted = await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false);
        Assert.AreEqual("incomplete", interrupted.State);
        Assert.IsTrue(interrupted.AvailabilityChanged);
        Assert.IsNull(interrupted.Next);

        var rawRequest = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(capture.Members[0].ArtifactId)));
        silo.Local.HeadUnavailable = null;
        var rawPlan = await restore.PlanAsync(rawRequest, token).ConfigureAwait(false);
        silo.Local.ReadContentOverride = locator => locator == raw ? new MemoryStream(new byte[capture.Members[0].Length]) : null;
        var bad = await restore.ExecuteAsync(Batch(rawRequest, rawPlan), token).ConfigureAwait(false);
        Assert.AreEqual("incomplete", bad.State);
        bad.Objects.Should().Contain(static item => item.State == "integrity-failed");
        silo.Local.ReadContentOverride = null;
        var recovered = await restore.ExecuteAsync(Batch(rawRequest, rawPlan), token).ConfigureAwait(false);
        Assert.AreEqual("complete", recovered.State);
        Assert.IsTrue(recovered.Objects.Single(static item => item.Inputs[0].Kind == "manifest").Reused);
    }

    [TestMethod]
    public async Task ADelayedCopyIsReportedWithoutOpeningIt()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(capture).ConfigureAwait(false);
        var member = capture.Members[0];
        var publish = silo.PublishRecord(capture.GroupId);
        var identity = SiloHarness.Identity(publish, member.ArtifactId);
        var local = silo.MemberLocator(capture.GroupId, member.ArtifactId);
        var cold = new SiloExactLocator("delayed-store", "cold-bucket", local.Key, "archived-version");
        await silo.AppendAsync(new SiloCopyRecord(identity, cold, SiloStoreClass.Cold, SiloRetrieval.RestoreRequired,
            "fixture", silo.Clock.GetUtcNow(), SiloFormats.ExactGetSha256)).ConfigureAwait(false);
        silo.Local.Delete(local);

        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(member.ArtifactId)));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        var delayed = plan.Objects.Single(item => item.State == "retrieval-required");
        Assert.AreEqual(cold.VersionId, delayed.Version!.VersionId);
        Assert.AreEqual(member.Length, delayed.Bytes);
        Assert.IsGreaterThan(0L, plan.OnlineBytes);
        var progress = new List<CameraAgentSiloRestoreProgress>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var batch = Batch(request, plan);
        await Assert.ThrowsAsync<OperationCanceledException>(() => restore.ExecuteAsync(batch, async update =>
        {
            if (update.VerifiedBytes > 0) await cancellation.CancelAsync().ConfigureAwait(false);
        }, cancellation.Token).AsTask()).ConfigureAwait(false);
        var partial = await restore.ExecuteAsync(batch, update =>
        {
            progress.Add(update);
            return ValueTask.CompletedTask;
        }, token).ConfigureAwait(false);
        Assert.AreEqual("incomplete", partial.State);
        Assert.IsNull(partial.Next);
        Assert.IsTrue(partial.Objects.Any(static item => item.Reused));
        Assert.IsTrue(partial.Objects.Any(static item => item.State == "retrieval-required"));
        CollectionAssert.AreEqual(Enumerable.Range(1, plan.Objects.Count).ToArray(),
            progress.Select(static update => update.CompletedObjects).ToArray());
        Assert.AreEqual(plan.OnlineBytes, progress[^1].VerifiedBytes);
    }

    [TestMethod]
    [DataRow(false, "unavailable", "temporarily-unavailable")]
    [DataRow(true, "absent", "integrity-failed")]
    [DataRow(false, "expired", "policy-expired")]
    public async Task TransferReportsTheMostInformativeLocalAndArchiveFailure(bool damageLocal, string archiveFailure, string expected)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(capture).ConfigureAwait(false);
        var member = capture.Members[0];
        var local = silo.MemberLocator(capture.GroupId, member.ArtifactId);
        var fixture = await SiloArchiveFixture.StartAsync(silo.Binding.BindingId, token).ConfigureAwait(false);
        await using var fixtureLease = fixture.ConfigureAwait(false);
        using var archive = SiloArchiveStore.Create(fixture.Settings, silo.Clock);
        var archived = new SiloExactLocator(archive.Marker.StoreId, archive.Marker.Bucket, local.Key, local.VersionId);
        await RecordCopyAsync(silo, capture, archived, SiloStoreClass.Archive, SiloRetrieval.Online).ConfigureAwait(false);
        using var cache = Cache(silo);
        using var restore = new SiloRestore(silo.Index, new(silo.Local, new SiloArchiveCatalogReader(archive)), cache,
            new FixedObservingDayCalendarProvider(ObservingDayCalendar.Utc), static () => true, static () => null);
        var request = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(member.ArtifactId), RevisionId: member.ArtifactRevision));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        Assert.IsTrue(plan.Objects.All(static item => item.State == "transfer-ready"));

        if (damageLocal)
            silo.Local.ReadContentOverride = locator => locator == local ? new MemoryStream(new byte[member.Length]) : null;
        else
            silo.Local.MissOnRead = key => key == local.Key;
        if (archiveFailure == "unavailable")
            fixture.UnavailableKey = archived.Key;
        if (archiveFailure == "expired")
            fixture.WriteExpiry(archived, silo.Clock.GetUtcNow());

        var input = plan.Objects.SelectMany(static item => item.Inputs).Single(input => input.Id == member.ArtifactId);
        var opened = await restore.OpenAsync(new(input, member.Length), token).ConfigureAwait(false);
        using var content = opened.Content;
        Assert.AreEqual(expected, opened.State);
        Assert.IsNull(content);
        var result = await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false);
        Assert.AreEqual("incomplete", result.State);
        Assert.AreEqual(expected, result.Objects.Single(item => item.Inputs.Contains(input)).State);
    }

    [TestMethod]
    [DataRow(true, "retrieval-required")]
    [DataRow(false, "temporarily-unavailable")]
    public async Task ArchiveOnlyReportsTheArchiveRouteEvenWhenTheLocalCopyIsHealthy(bool delayed, string expected)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(capture).ConfigureAwait(false);
        var member = capture.Members[0];
        var local = silo.MemberLocator(capture.GroupId, member.ArtifactId);
        var archived = new SiloExactLocator("unconfigured-store", "archive-bucket", local.Key, "archived-version");
        await RecordCopyAsync(silo, capture, archived, delayed ? SiloStoreClass.Cold : SiloStoreClass.Archive,
            delayed ? SiloRetrieval.RestoreRequired : SiloRetrieval.Online).ConfigureAwait(false);
        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);

        var served = silo.Local.BytesServed(local.Key);
        var file = new CameraAgentSiloRestoreFile(new("member", member.ArtifactId, member.ArtifactRevision, member.Sha256, member.Role, true),
            member.Length);
        var opened = await restore.OpenAsync(file, archiveOnly: true, token).ConfigureAwait(false);
        using var content = opened.Content;
        Assert.AreEqual(expected, opened.State);
        Assert.IsNull(content);
        Assert.AreEqual(served, silo.Local.BytesServed(local.Key));
    }

    private static Task<SiloCommittedSegment> RecordCopyAsync(SiloHarness silo, SiloGroupDraft capture, SiloExactLocator locator,
        SiloStoreClass storeClass, SiloRetrieval retrieval) =>
        silo.AppendAsync(new SiloCopyRecord(SiloHarness.Identity(silo.PublishRecord(capture.GroupId), capture.Members[0].ArtifactId),
            locator, storeClass, retrieval, "fixture", silo.Clock.GetUtcNow(), SiloFormats.ExactGetSha256));

    [TestMethod]
    public async Task FullCadenceWeekSelectsThirtyThousandTwoHundredFortyCapturesInBoundedPages()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var from = SiloHarness.Start;
        var sample = Draft(silo, 1, from);
        var sampleManifest = SiloPublisher.BuildManifest(sample, silo.Binding, 1, sample.Members.Select(m =>
            silo.Local.Locator(SiloObjectNamespace.PayloadKey(m.RetentionClass, m.Sha256), "fixture-version")).ToArray());
        var encoded = System.Text.Encoding.UTF8.GetString(SiloJson.Serialize(sampleManifest));
        using (var connection = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false))
        {
            // A week of generated projected capture metadata. Real journal and object boundaries are tested separately.
            await ExecuteAsync(connection, null, """
                WITH RECURSIVE cadence(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM cadence WHERE n < 30240)
                INSERT INTO publications(group_id, revision_id, group_kind, generation, sequence, record_index, manifest_sha256,
                  manifest_length, manifest_status, state, requires_members, from_utc_ticks, to_utc_ticks, manifest_json)
                SELECT printf('%032x', n + 1), 'r1', 'raw-capture', 1, 1, n + 1, $sha, length($json),
                  'verified', 'visible', 0, $from + n * $step, $from + n * $step + 1,
                  json_set($json, '$.groupId', printf('%032x', n + 1))
                FROM cadence;
                """, token, ("$sha", SiloHash.Sha256(SiloJson.Serialize(sampleManifest))), ("$json", encoded),
                ("$from", from.UtcTicks), ("$step", TimeSpan.FromSeconds(20).Ticks)).ConfigureAwait(false);
        }

        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(FromUtc: from, ToUtc: from.AddDays(7), Roles: ["preview"]), PageSize: 128);
        var count = 0;
        var pages = 0;
        do
        {
            var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
            Assert.IsTrue(plan.Publications.Count is > 0 and <= 128);
            Assert.IsTrue(plan.Objects.Count <= 129);
            count += plan.Publications.Count;
            pages++;
            request = request with { Cursor = plan.Next };
        } while (request.Cursor is not null);
        Assert.AreEqual(30240, count);
        Assert.AreEqual(237, pages);
    }

    internal static SiloGroupDraft Draft(SiloHarness silo, int number, DateTimeOffset anchor)
    {
        static string Id(int number) => new Guid(number, 0, 0, new byte[8]).ToString("D");
        var draft = SiloDrafts.Capture(silo.Payloads, number);
        return draft with
        {
            GroupId = Guid.Parse(Id(number)).ToString("N"),
            GroupKind = "raw-capture",
            FromUtc = anchor,
            ToUtc = anchor.AddSeconds(1),
            PublishedUtc = anchor.AddSeconds(2),
            Members = [draft.Members[0] with { ArtifactId = Id(number * 2 + 1000) },
                draft.Members[1] with { ArtifactId = Id(number * 2 + 1001) }]
        };
    }

    internal static CameraAgentSiloRestoreBatch Batch(CameraAgentSiloRestoreRequest request, CameraAgentSiloRestorePlan plan) =>
        new(request with { Cursor = plan.Page }, plan.SelectionSha256, plan.AvailabilitySha256);

    internal static SiloRestoreCache Cache(SiloHarness silo, long capacity = 64 * 1024,
        SiloRetention? retention = null, ISiloDiskBudget? budget = null) =>
        new(silo.StateRoot.Root, capacity, TimeSpan.FromHours(1),
            budget ?? new SiloDiskBudget(() => new(100 * SiloDiskBudget.GiB, 90 * SiloDiskBudget.GiB), 1000, 1000, 1000, 1000),
            retention ?? SiloRetentionTests.OpenForFixture(silo), silo.Clock);

    internal static SiloRestore Restore(SiloHarness silo, SiloRestoreCache cache, ObservingDayCalendar? calendar = null,
        SiloRetention? retention = null) =>
        new(silo.Index, silo.Stores, cache, new FixedObservingDayCalendarProvider(calendar ?? ObservingDayCalendar.Utc),
            static () => true, (retention ?? SiloRetentionTests.OpenForFixture(silo)).ReadUnsettledTarget);
}
