using HVO.SkyMonitor.CameraAgent.Common.Transients;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

public sealed partial class SqliteCameraAgentTransientOperatorProjectionTests
{
    [TestMethod]
    public async Task ObservedRangeSelectsFinalBoundsAcrossCreationDaysBeforePagingAndBindsItsCursor()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);
        var evidence = CreateEvidence();
        await fixture.InsertFinalizedAsync(evidence.Candidate, evidence.Finalization).ConfigureAwait(false);
        var start = evidence.Finalization.Event.FirstObservedUtc;
        var end = evidence.Finalization.Event.LastObservedUtc;
        var recorded = start.AddDays(1);
        await fixture.ExecuteAsync("UPDATE transient_candidates SET created_unix_ms=$at, updated_unix_ms=$at;",
            ("$at", recorded.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        var fallback = Guid.NewGuid();
        await fixture.InsertReservedAsync(fallback, start.AddMinutes(1).ToUnixTimeMilliseconds()).ConfigureAwait(false);
        var query = new CameraAgentTransientOperatorQuery(1, FromUtc: start, ToUtc: start.AddHours(1), UseObservationTime: true);
        var first = await fixture.Projection.GetPageAsync(query, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(2L, first.TotalInRange);
        Assert.AreEqual(fallback, first.Items.Single().CandidateId);
        Assert.IsNull(first.Items[0].ObservationStartedUtc);
        Assert.IsNotNull(first.NextCursor);
        var next = await fixture.Projection.GetPageAsync(query with { Cursor = first.NextCursor }, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(start, next.Items.Single().ObservationStartedUtc);
        Assert.AreEqual(end, next.Items[0].ObservationEndedUtc);
        Assert.AreEqual(recorded, next.Items[0].CreatedUtc);
        Assert.IsNull(next.NextCursor);
        var wrongNight = await fixture.Projection.GetPageAsync(query with { FromUtc = recorded, ToUtc = recorded.AddHours(1) },
            CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(wrongNight.Items);
        await Assert.ThrowsExactlyAsync<CameraAgentTransientOperatorQueryException>(async () =>
            await fixture.Projection.GetPageAsync(query with { UseObservationTime = false, Cursor = first.NextCursor },
                CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ObservedRangeFallsBackToCreationWhenStoredBoundsAreUnreadable()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);
        var candidate = CreateCandidate();
        await fixture.InsertCandidateAsync(candidate).ConfigureAwait(false);
        await fixture.ExecuteAsync("""
            UPDATE transient_candidates SET candidate_payload = X'FF',
                finalization_payload = CAST('{"event":{"firstObservedUtc":"unknown"}}' AS BLOB);
            """).ConfigureAwait(false);
        var page = await fixture.Projection.GetPageAsync(new(FromUtc: candidate.CreatedUtc.AddSeconds(-1),
            ToUtc: candidate.CreatedUtc.AddSeconds(1), UseObservationTime: true), CancellationToken.None).ConfigureAwait(false);
        var row = page.Items.Single();
        Assert.IsNull(row.ObservationStartedUtc);
        Assert.AreEqual(row.CreatedUtc, row.TimelineUtc);
    }

    [TestMethod]
    public async Task ObservedRangeUsesOnlyCenterSourceAndIncludesCrossBoundaryIntervalsAtTickPrecision()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);
        var candidate = CreateCandidate();
        await fixture.InsertCandidateAsync(candidate).ConfigureAwait(false);
        var boundary = candidate.CreatedUtc.AddDays(-1);
        await fixture.ExecuteAsync("""
            CREATE TABLE transient_candidate_sources(candidate_id TEXT, evidence_id TEXT, observation_started_utc_ticks INTEGER, observation_ended_utc_ticks INTEGER);
            INSERT INTO transient_candidate_sources VALUES ($id, $center, $start, $end), ($id, $neighbor, $older, $start);
            """, ("$id", candidate.CandidateId.ToString("N")), ("$center", candidate.CenterEvidenceId.ToString("N")),
            ("$neighbor", Guid.NewGuid().ToString("N")), ("$start", boundary.UtcTicks - 1), ("$end", boundary.UtcTicks + 1),
            ("$older", boundary.AddHours(-1).UtcTicks)).ConfigureAwait(false);
        var query = new CameraAgentTransientOperatorQuery(FromUtc: boundary, ToUtc: boundary.AddMinutes(1), UseObservationTime: true);
        var page = await fixture.Projection.GetPageAsync(query, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(boundary.AddTicks(-1), page.Items.Single().ObservationStartedUtc);
        var after = await fixture.Projection.GetPageAsync(query with { FromUtc = boundary.AddTicks(1) },
            CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(after.Items);
        var before = await fixture.Projection.GetPageAsync(query with { FromUtc = boundary.AddHours(-1), ToUtc = boundary.AddTicks(-2) },
            CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(before.Items);
    }
}
