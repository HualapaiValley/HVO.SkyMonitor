using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloCatalogRoleExpiryTests
{
    [TestMethod]
    public async Task ReadRoleExpiryUsesAcceptedAvailabilityIndexAndReturnsExactSettlement()
    {
        var token = CancellationToken.None;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var published = await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        var capture = silo.PublishRecord(published.GroupId, published.RevisionId);
        var member = capture.Members[0];
        var identity = SiloHarness.Identity(capture, member.ArtifactId);
        var observed = silo.Clock.GetUtcNow();
        const string intentId = "expiry-fixture";
        var expiry = new SiloAvailabilityRecord(SiloAvailabilityScope.Role, identity, SiloAvailabilityState.PolicyExpired,
            observed, "last copy expired", IntentId: intentId);
        Assert.IsNull(await silo.Index.ReadRoleExpiryAsync(identity, token).ConfigureAwait(false));

        await silo.AppendAsync(new SiloExpiryIntentRecord(intentId, SiloExpiryScope.Role, identity, "last-copy-policy:operator",
            [new(member.Locator, "local")], "retention elapsed", LastCopy: true)).ConfigureAwait(false);
        silo.Local.Delete(member.Locator);
        var settlement = await silo.AppendAsync(
            new SiloExpiryDispositionRecord(intentId, member.Locator, SiloExpiryOutcome.Deleted, observed, "NoSuchVersion"), expiry)
            .ConfigureAwait(false);
        await silo.AppendAsync(expiry with { IntentId = "unrecognized-intent" }).ConfigureAwait(false);

        Assert.AreEqual(settlement.Position, await silo.Index.ReadRoleExpiryAsync(identity, token).ConfigureAwait(false));
        Assert.IsNull(await silo.Index.ReadRoleExpiryAsync(identity with { Length = identity.Length + 1 }, token).ConfigureAwait(false));
        Assert.IsNull(await silo.Index.ReadRoleExpiryAsync(SiloHarness.ManifestIdentity(capture), token).ConfigureAwait(false));

        using var connection = await SiloSqlite.OpenAsync(silo.StateRoot.IndexDatabasePath, token).ConfigureAwait(false);
        using var command = SiloSqlite.CreateCommand(connection, null, "EXPLAIN QUERY PLAN " + SiloCatalogIndex.ReadRoleExpirySql,
            ("$kind", "member"), ("$id", identity.Id), ("$revision", identity.Revision),
            ("$sha", identity.Sha256), ("$length", identity.Length));
        using var plan = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var details = new List<string>();
        while (await plan.ReadAsync(token).ConfigureAwait(false))
            details.Add(plan.GetString(3));
        Assert.Contains("USING INDEX journal_records_availability", string.Join(Environment.NewLine, details), StringComparison.Ordinal);
    }
}
