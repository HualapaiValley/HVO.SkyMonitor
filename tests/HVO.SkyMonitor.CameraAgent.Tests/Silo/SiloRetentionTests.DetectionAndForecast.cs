using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloRetentionTests
{
    [TestMethod]
    public async Task NightDetectionExpiryRequiresVerifiedAssociationAndFreshNegativeEvidence()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var removal = new TestRemoval(silo.Local);
        var retention = Open(silo, removal);
        var negative = CaptureForPolicy(silo, 1, new("scheduled", "Night"));
        var detected = CaptureForPolicy(silo, 2, new("scheduled", "Night"));
        var daytime = CaptureForPolicy(silo, 3, new("scheduled", "Day"));
        var unknown = CaptureForPolicy(silo, 4, new("scheduled"));
        foreach (var capture in new[] { negative, detected, daytime, unknown })
            await silo.PublishAsync(capture).ConfigureAwait(false);

        var rule = new SiloCaptureVariantRetention("raw", TimeSpan.FromDays(7), MaximumAgeWithoutDetection: TimeSpan.FromHours(1));
        var policy = new SiloRetentionPolicy(false, [], [new("scheduled", [rule], WindowIds: ["scheduled"])]);
        await retention.SetPolicyAsync(policy, token).ConfigureAwait(false);
        await silo.CatchUpAsync().ConfigureAwait(false);
        var target = silo.MemberLocator(negative.GroupId, negative.Members[0].ArtifactId);
        var prior = await retention.DryRunAsync(silo.Clock.GetUtcNow(), false, [], token, readNoDetection: Negative).ConfigureAwait(false);
        Assert.AreEqual("within-policy", prior.Single(item => item.Locator == target).Decision);
        silo.Clock.Advance(TimeSpan.FromHours(2));
        var now = silo.Clock.GetUtcNow();
        var plan = await retention.DryRunAsync(now, true, [], token, readNoDetection: Negative).ConfigureAwait(false);
        Assert.AreEqual("expire-role", plan.Single(item => item.Locator == target).Decision);
        foreach (var capture in new[] { detected, daytime, unknown })
        {
            var locator = silo.MemberLocator(capture.GroupId, capture.Members[0].ArtifactId);
            Assert.AreEqual("within-policy", plan.Single(item => item.Locator == locator).Decision);
        }

        var reads = 0;
        ValueTask<SiloDetectionExpiryEvidence> Unstable(IReadOnlyCollection<string> ids,
            IReadOnlyDictionary<string, DateTimeOffset> exposures, DateTimeOffset asOfUtc, CancellationToken ct) =>
            ++reads == 1 ? Negative(ids, exposures, asOfUtc, ct) : ValueTask.FromResult(new SiloDetectionExpiryEvidence(
                new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)));
        Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true, NoHolds, null, token,
            select: locator => locator == target, readNoDetection: Unstable).ConfigureAwait(false));
        Assert.AreEqual(2, reads);
        Assert.AreEqual(0, removal.Deletes);

        Assert.AreEqual("deleted", await retention.SweepAsync(true, NoHolds, null, token,
            select: locator => locator == target, readNoDetection: Negative).ConfigureAwait(false));
        Assert.AreEqual("capture-profile:scheduled:no-detection",
            Assert.ContainsSingle(silo.JournalRecords().OfType<SiloExpiryIntentRecord>()).PolicyReason);
        await silo.DeleteCatalogAndRebuildAsync().ConfigureAwait(false);
        var raw = negative.Members[0];
        var reopened = await silo.Index.ReadRoleAsync(new(SiloIdentityKind.Member, raw.ArtifactId, raw.ArtifactRevision), token)
            .ConfigureAwait(false);
        Assert.AreEqual("policy-expired", reopened?.Journaled);
        Assert.AreEqual(TimeSpan.FromHours(1), Assert.ContainsSingle(Assert.ContainsSingle(
            (await silo.Index.ReadRetentionPolicyAsync(token).ConfigureAwait(false)).CaptureProfiles!).Variants).MaximumAgeWithoutDetection);

        ValueTask<SiloDetectionExpiryEvidence> Negative(IReadOnlyCollection<string> ids,
            IReadOnlyDictionary<string, DateTimeOffset> exposures, DateTimeOffset asOfUtc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(silo.Clock.GetUtcNow(), asOfUtc);
            Assert.DoesNotContain(daytime.GroupId, ids);
            Assert.DoesNotContain(unknown.GroupId, ids);
            Assert.AreEqual(negative.FromUtc, exposures[negative.GroupId]);
            return ValueTask.FromResult(new SiloDetectionExpiryEvidence(new HashSet<string>(StringComparer.Ordinal) { negative.GroupId },
                new HashSet<string>(StringComparer.Ordinal)));
        }
    }

    [TestMethod]
    public async Task StorageForecastUsesNonRawPublicationsAndReportsZeroAfterPayloadExpiry()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = SiloDrafts.Capture(silo.Payloads, 1);
        var preview = draft.Members[1];
        await silo.PublishAsync(draft with { Members = [preview] }).ConfigureAwait(false);
        var retention = OpenForFixture(silo);
        await retention.SetPolicyAsync(new(false, [new("preview", TimeSpan.Zero, AllowLastCopyExpiry: true)]), token).ConfigureAwait(false);
        await silo.CatchUpAsync().ConfigureAwait(false);

        var recent = await silo.Index.ReadStorageForecastAsync(draft.PublishedUtc.AddMinutes(30), token).ConfigureAwait(false);
        Assert.IsNull(recent.CaptureUtc);
        Assert.IsNull(recent.ActiveProfile);
        Assert.IsNull(recent.ProjectedDailyBytes);
        Assert.AreEqual(TimeSpan.FromMinutes(30), recent.ObservationPeriod);

        var now = draft.PublishedUtc.AddHours(1);
        silo.Clock.Advance(now - silo.Clock.GetUtcNow());
        var estimate = await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false);
        Assert.IsNull(estimate.CaptureUtc);
        Assert.IsNull(estimate.ActiveProfile);
        Assert.AreEqual(24 * preview.Length, estimate.ProjectedDailyBytes);

        Assert.AreEqual("deleted", await SweepAsync(retention, token).ConfigureAwait(false));
        estimate = await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false);
        Assert.AreEqual(TimeSpan.FromHours(1), estimate.ObservationPeriod);
        Assert.AreEqual(0L, estimate.ProjectedDailyBytes);
    }

    [TestMethod]
    public async Task StorageForecastUsesWindowPrecedenceAndDistinctRetainedVersions()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var retention = OpenForFixture(silo);
        await retention.SetPolicyAsync(new(false, [],
            [new("schedule", [new("raw", TimeSpan.Zero)], WindowIds: ["before-dawn"]),
             new("sky", [new("raw", TimeSpan.Zero)], SkyConditions: ["Night"])]), token).ConfigureAwait(false);
        await silo.CatchUpAsync().ConfigureAwait(false);
        var now = silo.Clock.GetUtcNow();
        Assert.IsNull((await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false)).CaptureUtc);

        var capture = CaptureForPolicy(silo, 1, new("before-dawn", "Night"));
        var next = CaptureForPolicy(silo, 2, new("before-dawn", "Night"));
        await silo.PublishAsync(capture).ConfigureAwait(false);
        // A second publication references the first raw's identical object bytes.
        await silo.PublishAsync(next with
        {
            Members = [capture.Members[0] with { ArtifactId = next.Members[0].ArtifactId }, next.Members[1]]
        }).ConfigureAwait(false);
        silo.Clock.Advance(next.PublishedUtc - now);
        now = silo.Clock.GetUtcNow();
        Assert.IsNull((await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false)).ProjectedDailyBytes);
        silo.Clock.Advance(capture.PublishedUtc.AddHours(12) - now);
        now = silo.Clock.GetUtcNow();
        var estimate = await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false);
        Assert.AreEqual("schedule", estimate.ActiveProfile);
        Assert.AreEqual(next.FromUtc, estimate.CaptureUtc);
        Assert.AreEqual(TimeSpan.FromHours(12), estimate.ObservationPeriod);
        var distinctBytes = capture.Members.Sum(static member => member.Length) + next.Members[1].Length;
        Assert.AreEqual(2 * distinctBytes, estimate.ProjectedDailyBytes);

        Assert.AreEqual("deleted", await SweepAsync(retention, token).ConfigureAwait(false));
        var settled = await silo.Index.ReadStorageForecastAsync(now, token).ConfigureAwait(false);
        Assert.AreEqual("schedule", settled.ActiveProfile);
        Assert.AreEqual(2 * (distinctBytes - capture.Members[0].Length), settled.ProjectedDailyBytes);
        Assert.IsNull((await silo.Index.ReadStorageForecastAsync(now.AddDays(1), token).ConfigureAwait(false)).ProjectedDailyBytes);
    }

    private static SiloGroupDraft CaptureForPolicy(SiloHarness silo, int number, SiloCaptureCondition condition)
    {
        var draft = SiloDrafts.Capture(silo.Payloads, number);
        return draft with { GroupKind = "raw-capture", Provenance = draft.Provenance with { CaptureCondition = condition } };
    }
}
