using Bunit;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using Microsoft.Extensions.DependencyInjection;
using static HVO.SkyMonitor.CameraAgent.Tests.MeteorShowers.MeteorShowerSnapshotStoreTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class MeteorShowerSnapshotPanelTests
{
    public Microsoft.VisualStudio.TestTools.UnitTesting.TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("unconfigured", "Unconfigured")]
    [DataRow("invalid", "Unavailable")]
    [DataRow("verified", "Verified")]
    [DataRow("fallback", "Last known good")]
    [DataRow("damaged", "Unavailable")]
    public async Task SoftwareStatusShowsVerifiedMetadataOrAnExplicitAvailabilityStateAsync(string scenario, string state)
    {
        using var scratch = new Scratch();
        var path = Fixture("annual-2027");
        var digest = Digest(path);
        if (scenario is "fallback" or "damaged")
        {
            await Store(scratch, path, digest).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        }

        if (scenario == "damaged")
        {
            await File.WriteAllTextAsync(scratch.Pointer, "{}", TestContext.CancellationToken).ConfigureAwait(false);
        }

        var store = scenario switch
        {
            "unconfigured" or "damaged" => Store(scratch),
            "verified" => Store(scratch, path, digest),
            _ => Store(scratch, path, new string('0', 64))
        };
        await store.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        using var context = new BunitContext();
        context.Services.AddSingleton(store);
        context.Services.AddSingleton<TimeProvider>(new EditionClock());
        var panel = context.Render<MeteorShowerSnapshotPanel>();
        Assert.AreEqual(state, panel.Find(".state-chip").TextContent);
        Assert.IsEmpty(panel.FindAll("button, input"));
        if (scenario is "verified" or "fallback")
        {
            var snapshot = store.Status.Active.Snapshot!;
            Assert.Contains("hvo-meteor-showers-v1", panel.Markup, StringComparison.Ordinal);
            Assert.Contains(digest, panel.Markup, StringComparison.Ordinal);
            Assert.Contains(snapshot.SnapshotSha256, panel.Markup, StringComparison.Ordinal);
            Assert.Contains(snapshot.IdentitySource.CitationText, panel.Markup, StringComparison.Ordinal);
            Assert.Contains(snapshot.ActivitySources!.Value[0].AttributionText, panel.Markup, StringComparison.Ordinal);
            Assert.Contains("2027 (hvo-synthetic-2027) · Valid", panel.Find(".meteor-shower-sources").TextContent, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("No verified local snapshot is available.", panel.Markup, StringComparison.Ordinal);
        }
        if (scenario is "invalid" or "fallback")
        {
            Assert.Contains("HashMismatch", panel.Find("[role=status]").TextContent, StringComparison.Ordinal);
        }
        if (scenario == "damaged")
        {
            Assert.Contains("Retained snapshot could not be verified (ReadFailed).", panel.Find("[role=status]").TextContent,
                StringComparison.Ordinal);
        }
    }

    private sealed class EditionClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 1, 4, 11, 0, 0, TimeSpan.Zero);
    }
}
