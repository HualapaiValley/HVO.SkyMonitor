using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.MeteorShowers.MeteorShowerSnapshotStoreTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class MeteorShowerCardTests
{
    private static readonly DateTimeOffset JanuaryNight = new(2027, 1, 4, 11, 0, 0, TimeSpan.Zero);
    private static readonly CameraAgentSkyMapObserver Site = new("site", 1, "test-hash", "Manual",
        DeploymentLocationSourceKind.Manual, CameraAgentSkyMapLocationOrigin.StartupSeed,
        35.5599378, -113.9119818, 1000, "America/Phoenix", null, DateTimeOffset.UnixEpoch, null, true);

    [TestMethod]
    public void IdentityOnlyDoesNotInferDatesOrRatesFromTheReferenceRadiant()
    {
        var snapshot = Read("identity-only");
        using var context = Context(snapshot);
        var card = Render(context, JanuaryNight);
        var unknown = card.FindAll("article").Single(row => row.TextContent.Contains("NUL", StringComparison.Ordinal));
        Assert.Contains("Activity window and ZHR unavailable (identity/radiant snapshot only — no annual activity source loaded).",
            unknown.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Peak", unknown.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Idealized source ZHR", unknown.TextContent, StringComparison.Ordinal);
        Assert.Contains("derived locally from J2000 solar longitude", card.Markup, StringComparison.Ordinal);
        Assert.Contains("None (identity/radiant only)", card.Markup, StringComparison.Ordinal);
        Assert.Contains(snapshot.IdentitySource.CitationText, card.Markup, StringComparison.Ordinal);
        Assert.Contains("Unknown", card.Find("dl").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void AnnualOccurrenceWithNullNominalActivityShowsBothTimesQualifiedRateAndAltitude()
    {
        var snapshot = Read("annual-2027");
        using var context = Context(snapshot);
        var card = Render(context, JanuaryNight);
        var quadrantids = card.Find("article");
        Assert.IsNull(snapshot.Showers[0].NominalActivity);
        Assert.Contains("Active occurrence", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("04 Jan 2027 01:40:00 -07:00 (04 Jan 2027 08:40:00 UTC)", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("37 nominal", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("not an expected count for this camera or site", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("35.0°", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("Estimated maximum during darkness", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("No current-year annual activity forecast available for this shower.", card.Markup, StringComparison.Ordinal);
        Assert.Contains("2027 (hvo-synthetic-2027)", card.Markup, StringComparison.Ordinal);
        Assert.Contains(snapshot.ActivitySources!.Value[0].AttributionText, card.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("no annual activity source loaded", card.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ExpiryAndBeforeValidityWithholdTheAnnualRate()
    {
        using var context = Context(Read("annual-2027"));
        var card = Render(context, new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), Site with { LatitudeDegrees = -90 });
        Assert.Contains("Not yet valid", card.Markup, StringComparison.Ordinal);
        Assert.Contains("No astronomical darkness in this observing day", card.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Idealized source ZHR", card.Markup, StringComparison.Ordinal);

        card.Render(parameters => parameters.Add(component => component.AtUtc, new DateTimeOffset(2028, 1, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.Contains("Annual activity forecast expired — no current-year forecast loaded.", card.Find("article").TextContent, StringComparison.Ordinal);
        Assert.Contains("Below horizon at this site", card.Find("article").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Idealized source ZHR", card.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void AnnualRangesCalendarPrecedenceAndWorkingOptInFollowM1()
    {
        using var context = Context(Read("annual-dual"), includeWorking: true);
        var card = Render(context, new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        Assert.Contains("19–54 source range", card.Find("article").TextContent, StringComparison.Ordinal);
        Assert.Contains("Peak window", card.Find("article").TextContent, StringComparison.Ordinal);
        Assert.Contains("Variable or uncertain", card.Find("article").TextContent, StringComparison.Ordinal);
        var working = card.FindAll("article").Single(row => row.QuerySelector(".state-chip")?.TextContent == "Working");
        Assert.Contains("IAU Working List — not yet officially established", working.TextContent, StringComparison.Ordinal);
        card.Render(parameters => parameters.Add(component => component.AtUtc, new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero)));
        Assert.Contains("Active occurrence · hvo-synthetic-2027", card.Find("article").TextContent, StringComparison.Ordinal);

        using var defaultContext = Context(Read("annual-dual"));
        Assert.DoesNotContain("IAU Working List", Render(defaultContext, JanuaryNight).Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("Unknown", MeteorShowerActivityConfidence.Unknown)]
    [DataRow("Variable", MeteorShowerActivityConfidence.ModelPrediction)]
    public void MissingPeakAndRateKeepTheAnnualWindowAndItsSource(string qualifier, MeteorShowerActivityConfidence confidence)
    {
        var snapshot = Read("annual-2027");
        var shower = snapshot.Showers[0];
        var forecast = shower.AnnualForecasts[0] with
        {
            PeakUtc = null,
            PeakTimeSource = MeteorShowerPeakTimeSource.DerivedFromSolarLongitudeUtc,
            PeakUncertaintyHours = null,
            PeakUncertaintySolarLongitudeDeg = null,
            IdealizedZhrNominal = null,
            IdealizedZhrQualifier = qualifier,
            ActivityConfidence = confidence
        };
        using var context = Context(snapshot with { Showers = [shower with { AnnualForecasts = [forecast] }] });
        var card = Render(context, JanuaryNight, Site with { LatitudeDegrees = 90 });
        var row = card.Find("article").TextContent;
        Assert.Contains("Time unknown", row, StringComparison.Ordinal);
        Assert.Contains("Derived from solar longitude", row, StringComparison.Ordinal);
        Assert.Contains(qualifier, row, StringComparison.Ordinal);
        Assert.Contains("Active occurrence", row, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(8, null, "8 source lower bound")]
    [DataRow(null, 25, "25 source upper bound")]
    public void AOneSidedPublishedRateRemainsAQualifiedBound(int? min, int? max, string expected)
    {
        var snapshot = Read("annual-2027");
        var shower = snapshot.Showers[0];
        var forecast = shower.AnnualForecasts[0] with { IdealizedZhrNominal = null, IdealizedZhrMin = min, IdealizedZhrMax = max };
        using var context = Context(snapshot with { Showers = [shower with { AnnualForecasts = [forecast] }] });
        Assert.Contains(expected, Render(context, JanuaryNight).Find("article").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void DarknessCanSpanBothEndsOfTheSelectedLocalObservingDay()
    {
        using var context = Context(Read("identity-only"));
        var observer = Site with { LatitudeDegrees = 0, LongitudeDegrees = 180, TimeZoneId = "UTC" };
        var card = Render(context, JanuaryNight.AddHours(2), observer);
        var darkness = card.FindAll("dt").Single(term => term.TextContent.StartsWith("Local astronomical darkness", StringComparison.Ordinal));
        Assert.HasCount(2, darkness.ParentElement!.QuerySelectorAll("dd"));
    }

    [TestMethod]
    [DataRow(3, 14, 23, "-08:00", "-07:00")]
    [DataRow(11, 7, 25, "-07:00", "-08:00")]
    public async Task ObservingNightCrossesTheLocalDstChangeAsync(
        int month, int day, int observingHours, string eveningOffset, string morningOffset)
    {
        using var context = Context(Read("identity-only"));
        var observer = Site with { TimeZoneId = "America/Los_Angeles" };
        var at = new DateTimeOffset(2027, month, day, 9, 30, 0, TimeSpan.Zero);
        var observingDay = ObservingDayCalendar.Create(observer.TimeZoneId).Resolve(at);
        Assert.AreEqual(TimeSpan.FromHours(observingHours), observingDay.Duration);

        var view = await context.Services.GetRequiredService<MeteorShowerObservingService>()
            .ReadAsync(observer, at, 0).ConfigureAwait(false);
        var window = view!.DarkWindows.Single();
        Assert.IsTrue(observingDay.StartUtc < window.StartUtc && window.EndUtc < observingDay.EndUtc);
        Assert.IsTrue(window.StartUtc < at && at < window.EndUtc);
        var darkness = Render(context, at, observer).FindAll("dt").Single(term =>
            term.TextContent.StartsWith("Local astronomical darkness", StringComparison.Ordinal));
        Assert.Contains($"{eveningOffset} to {day:00} {(month == 3 ? "Mar" : "Nov")} 2027",
            darkness.ParentElement!.TextContent, StringComparison.Ordinal);
        Assert.EndsWith(morningOffset, darkness.ParentElement.QuerySelector("dd")!.TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task FallObservingDayWithSkewedLongitudeUsesBothDawnCrossingsAsync()
    {
        using var context = Context(Read("identity-only"));
        var observer = Site with { LatitudeDegrees = 0, LongitudeDegrees = 137, TimeZoneId = "America/Los_Angeles" };
        var at = new DateTimeOffset(2027, 11, 7, 11, 0, 0, TimeSpan.Zero);
        var day = ObservingDayCalendar.Create(observer.TimeZoneId).Resolve(at);
        var view = await context.Services.GetRequiredService<MeteorShowerObservingService>()
            .ReadAsync(observer, at, 0).ConfigureAwait(false);

        Assert.HasCount(2, view!.DarkWindows);
        var first = view.DarkWindows[0];
        var second = view.DarkWindows[1];
        Assert.AreEqual(day.StartUtc, first.StartUtc);
        Assert.IsTrue(first.StartUtc < first.EndUtc && first.EndUtc < second.StartUtc);
        Assert.IsTrue(second.StartUtc < at && at < second.EndUtc);
        Assert.IsTrue(second.EndUtc < day.EndUtc);
        Assert.AreEqual(24, (second.EndUtc - first.EndUtc).TotalHours, 0.05);
    }

    [TestMethod]
    public void SouthernFixtureShowsQuadrantidsBelowTheHorizon()
    {
        // The south site and QUA altitude are from the qua-southern-site observing fixture.
        using var context = Context(Read("annual-dual"));
        var card = Render(context, JanuaryNight, Site with { LatitudeDegrees = -45 });
        var quadrantids = card.FindAll("article").Single(row => row.TextContent.Contains("QUA", StringComparison.Ordinal));
        Assert.Contains("-24.5°", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("Estimated maximum during darkness", quadrantids.TextContent, StringComparison.Ordinal);
        Assert.Contains("Below horizon at this site", quadrantids.TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void PublishedPageSizeBoundsProjectionAndPagingResetsForNewScene()
    {
        var snapshot = Read("identity-only");
        var reader = new Reader(snapshot with
        {
            Showers = [.. Enumerable.Range(1, 13).Select(number => snapshot.Showers[0] with { IauNumber = number })]
        });
        using var context = Context(reader, enabled: true, includeWorking: false);
        var card = Render(context, JanuaryNight);
        Assert.HasCount(12, card.FindAll("article"));
        var previous = card.Find(".shower-pages button:first-child");
        Assert.IsTrue(previous.HasAttribute("disabled"));
        previous.RemoveAttribute("disabled"); // Deliver a stale click to the handler even at the boundary.
        previous.Click();
        Assert.AreEqual(1, reader.ReadCount);
        Assert.Contains("Page 1 of 2", card.Find("nav").TextContent, StringComparison.Ordinal);

        card.Find(".shower-pages button:last-child").Click();
        Assert.HasCount(1, card.FindAll("article"));
        var next = card.Find(".shower-pages button:last-child");
        Assert.IsTrue(next.HasAttribute("disabled"));
        next.RemoveAttribute("disabled");
        next.Click();
        Assert.AreEqual(2, reader.ReadCount);
        Assert.Contains("Page 2 of 2", card.Find("nav").TextContent, StringComparison.Ordinal);
        card.Find(".shower-pages button:first-child").Click();
        Assert.HasCount(12, card.FindAll("article"));
        card.Find(".shower-pages button:last-child").Click();
        card.Render(parameters => parameters.Add(component => component.AtUtc, JanuaryNight));
        Assert.HasCount(1, card.FindAll("article"));
        card.Render(parameters => parameters.Add(component => component.AtUtc, JanuaryNight.AddMinutes(1)));
        Assert.HasCount(12, card.FindAll("article"));
    }

    [TestMethod]
    public async Task ServiceRejectsNegativePagesAndLargePositivePagesStayEmptyAsync()
    {
        var reader = new Reader(Read("identity-only"));
        using var context = Context(reader, enabled: true, includeWorking: false);
        var observing = context.Services.GetRequiredService<MeteorShowerObservingService>();
        var exception = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            observing.ReadAsync(Site, JanuaryNight, -1).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("page", exception.ParamName);
        Assert.AreEqual(0, reader.ReadCount);

        var view = await observing.ReadAsync(Site, JanuaryNight, int.MaxValue).ConfigureAwait(false);
        Assert.IsEmpty(view!.Rows);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void DisabledOrUnavailableSnapshotOmitsCard(bool enabled, bool hasSnapshot)
    {
        var reader = new Reader(hasSnapshot ? Read("identity-only") : null);
        using var context = Context(reader, enabled, includeWorking: false);
        Assert.IsEmpty(Render(context, JanuaryNight).Markup.Trim());
        Assert.AreEqual(enabled ? 1 : 0, reader.ReadCount);
    }

    [TestMethod]
    public void EmptySnapshotListsNoShowers()
    {
        using var context = Context(Read("identity-only") with { Showers = [] });
        Assert.Contains("No showers match the current status filter.", Render(context, JanuaryNight).Markup, StringComparison.Ordinal);
    }

    private static MeteorShowerSnapshot Read(string name)
    {
        var path = Fixture(name);
        return MeteorShowerSnapshotParser.Parse(File.ReadAllBytes(path), Digest(path)).Snapshot!;
    }

    private static BunitContext Context(MeteorShowerSnapshot snapshot, bool includeWorking = false) =>
        Context(new Reader(snapshot), enabled: true, includeWorking);

    private static BunitContext Context(Reader reader, bool enabled, bool includeWorking)
    {
        var context = new BunitContext();
        context.Services.AddSingleton(new MeteorShowerObservingService(
            Options.Create(new MeteorShowerOptions { Enabled = enabled, IncludeWorking = includeWorking }),
            reader, new AstronomyEnginePlanetEphemeris(), new AstronomyEngineSolarEventCalculator()));
        return context;
    }

    private static IRenderedComponent<MeteorShowerCard> Render(BunitContext context, DateTimeOffset at, CameraAgentSkyMapObserver? site = null) =>
        context.Render<MeteorShowerCard>(parameters => parameters
            .Add(component => component.Observer, site ?? Site)
            .Add(component => component.AtUtc, at));

    private sealed class Reader(MeteorShowerSnapshot? snapshot) : IMeteorShowerSnapshotReader
    {
        public int ReadCount { get; private set; }

        public ValueTask<MeteorShowerSnapshotReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return ValueTask.FromResult(new MeteorShowerSnapshotReadResult(snapshot, MeteorShowerSnapshotUnavailableReason.None));
        }
    }
}
