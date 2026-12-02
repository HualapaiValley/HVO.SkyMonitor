using HVO.SkyMonitor.Astronomy;
using System.Globalization;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.Shared;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class ArchivePagesTests
{
    private static readonly ObservingDayCalendar Phoenix = ObservingDayCalendar.Create("America/Phoenix");

    private sealed class TestObservingDayUiService : ICameraAgentObservingDayUiService
    {
        public Func<DateOnly, CancellationToken, ValueTask<OperatorUiResult<CameraAgentObservingDayView>>> Handler { get; set; } =
            static (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable, "unset"));

        public ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly observingDate, CancellationToken cancellationToken)
            => Handler(observingDate, cancellationToken);
    }

    [TestMethod]
    [DataRow(ObservingDayCalendar.LegacyNoonVersion)]
    [DataRow(SunriseReportingPeriod.CurrentVersion)]
    public void ObservingDay_CalendarReturnAndInvalidDateKeepTheSelectedInterpretation(string version)
    {
        using var context = new BunitContext();
        var captures = Configure(context);
        var events = new RecordingTransientUiService();
        context.Services.AddSingleton<ICameraAgentTransientUiService>(events);
        context.Services.AddSingleton<ICameraAgentEventEvidenceUiService>(new CameraAgentEventEvidenceUiService(
            events, captures, new ProcessingExecutionPagesTests.GraphUiService(), captures));
        var calendar = version == ObservingDayCalendar.LegacyNoonVersion ? Phoenix :
            ObservingDayCalendar.ForDeployment(DeploymentLocationSnapshot.Create("fixture", 1, "Fixture site", null,
                DateTimeOffset.UnixEpoch, null, 35.347, -113.878, 850, "America/Phoenix"));
        var day = calendar.Resolve(new DateOnly(2026, 10, 12));
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 0, 1, null, null), [], TimeSpan.Zero, null, [], true, [], null, null, null)))
        });
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/archive/day/2026-10-12?calendar=" + version);
        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-12"));
        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(cut.Find(".day-facts"));
            Assert.AreEqual("/archive/calendar?month=2026-10&calendar=" + version,
                cut.Find(".day-actions a[href^='/archive/calendar']").GetAttribute("href"));
        });
        var eventsUrl = cut.Find(".day-actions a[href^='/transients']").GetAttribute("href");
        Assert.IsNotNull(eventsUrl);
        StringAssert.Contains(eventsUrl, "&time=observation", StringComparison.Ordinal);
        navigation.NavigateTo(eventsUrl);
        var list = context.Render<TransientPage>();
        list.WaitForAssertion(() =>
        {
            Assert.IsNotNull(events.LastQuery);
            Assert.IsTrue(events.LastQuery.UseObservationTime);
            Assert.AreEqual(day.StartUtc, events.LastQuery.FromUtc);
            Assert.AreEqual(day.EndUtc.AddTicks(-1), events.LastQuery.ToUtc);
            StringAssert.Contains(list.Find(".range-state").TextContent, "Candidate observation range", StringComparison.Ordinal);
        });
        navigation.NavigateTo("/archive/day/yesterday?calendar=" + version);
        var invalid = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "yesterday"));
        invalid.WaitForAssertion(() => Assert.AreEqual("/archive/calendar?calendar=" + version,
            invalid.Find("a[href^='/archive/calendar']").GetAttribute("href")));
    }
    // Affirmative claims that would imply authority CameraAgent does not have over local candidates,
    // matched against visible text so a negated disclaimer is not mistaken for a claim.
    private static readonly string[] ForbiddenCandidateClaims = ["fireball", "ground track", "impact location", "reconstructed event", "validated event", "correlated event", "published event", "multi-site", "entry speed", "peak altitude"];
    private static readonly string[] UnresolvedPhysicalQuantities = ["Ground track", "Impact location"];

    [TestMethod]
    public void Calendar_RendersTheMonthAsAGridOfObservingDays()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        CameraAgentGalleryCalendarQuery? observed = null;
        var night = Phoenix.Resolve(new DateOnly(2026, 7, 21));
        var emptyNight = Phoenix.Resolve(new DateOnly(2026, 7, 22));
        var representative = Guid.NewGuid();
        service.CalendarHandler = (query, _) =>
        {
            observed = query;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(new("America/Phoenix", false,
            [
                new(night, 12, 1, night.StartUtc.AddHours(2), night.EndUtc.AddHours(-3), representative),
                new(emptyNight, 0, 0, null, null)
            ])));
        };

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/archive/calendar?month=2026-07");
        var cut = context.Render<ArchiveCalendarPage>();

        cut.WaitForAssertion(() =>
        {
            // July 2026 starts on a Wednesday and ends on a Friday: the grid covers whole weeks,
            // 28 June through 1 August.
            Assert.AreEqual(new DateOnly(2026, 6, 28), observed?.FromDate);
            Assert.AreEqual(new DateOnly(2026, 8, 1), observed?.ToDate);
            var cells = cut.FindAll(".calendar-day");
            Assert.HasCount(35, cells);
            Assert.HasCount(7, cut.FindAll(".calendar-weekdays span"));
            Assert.IsTrue(cells[0].ClassList.Contains("calendar-day--outside"));
            StringAssert.Contains(cells[0].TextContent, "Jun 28", StringComparison.Ordinal);
            // 21 July is index 23 (3 outside days + 20).
            var observedNight = cells[23];
            Assert.IsFalse(observedNight.ClassList.Contains("calendar-day--empty"));
            StringAssert.Contains(observedNight.TextContent, "12 captures", StringComparison.Ordinal);
            Assert.AreEqual("/archive/day/2026-07-21", observedNight.QuerySelector("a")!.GetAttribute("href"));
            Assert.AreEqual($"/api/v1/operations/gallery/{representative:D}/thumbnail", observedNight.QuerySelector("img.calendar-thumb")!.GetAttribute("src"));
            Assert.IsNotNull(observedNight.QuerySelector(".calendar-products i.event"));
            // The legacy noon view does not share the products' report dates, so it shows no product badges.
            Assert.HasCount(1, observedNight.QuerySelectorAll(".calendar-products i"));
            Assert.AreEqual("true", observedNight.QuerySelector(".calendar-products")!.GetAttribute("aria-hidden"));
            var empty = cells[24];
            Assert.IsTrue(empty.ClassList.Contains("calendar-day--empty"));
            StringAssert.Contains(empty.TextContent, "No retained captures", StringComparison.Ordinal);
            Assert.IsNull(empty.QuerySelector("img"));
            Assert.AreEqual("/archive/day/2026-07-22", empty.QuerySelector("a")!.GetAttribute("href"));
            // Now is 12:00 UTC on 23 July = 05:00 Phoenix, inside the night that began on the 22nd.
            Assert.IsTrue(empty.ClassList.Contains("calendar-day--today"));
            var summary = cut.Find(".calendar-summary").TextContent;
            StringAssert.Contains(summary, "Nights with captures1", StringComparison.Ordinal);
            StringAssert.Contains(summary, "30 without retained captures", StringComparison.Ordinal);
            StringAssert.Contains(summary, "Capture coverageUnavailable", StringComparison.Ordinal);
            StringAssert.Contains(summary, "Expected schedule not projected", StringComparison.Ordinal);
            StringAssert.Contains(summary, "Detected candidates1", StringComparison.Ordinal);
            StringAssert.Contains(summary, "Shown in the sunrise-period view", StringComparison.Ordinal);
            Assert.IsNotNull(cut.Find(".calendar-legend__unavailable"));
            StringAssert.Contains(cut.Find(".calendar-legend__badges").TextContent, "sunrise-period view", StringComparison.Ordinal);
            var hidden = cut.FindAll(".page-state").Single(notice => notice.TextContent.Contains("Nightly products hidden", StringComparison.Ordinal));
            StringAssert.Contains(hidden.QuerySelector("a")!.GetAttribute("href"), "calendar=" + SunriseReportingPeriod.CurrentVersion, StringComparison.Ordinal);
            Assert.IsEmpty(Nightly(context).Summaries);
            Assert.IsFalse(cut.Find(".calendar-legend").ParentElement!.ClassList.Contains("observing-calendar"));
            Assert.IsFalse(cut.Markup.Contains("UTC days", StringComparison.Ordinal));
        });
        var nav = cut.FindAll(".month-nav a").Select(link => link.GetAttribute("href")!).ToArray();
        StringAssert.Contains(nav[0], "month=2026-06", StringComparison.Ordinal);
        StringAssert.Contains(nav[1], "month=2026-08", StringComparison.Ordinal);
        StringAssert.Contains(nav[2], "month=2026-07", StringComparison.Ordinal);
    }

    private static readonly int[] SunriseNights = [19, 20, 21, 22];
    private static readonly int[] BadgeCells = [12, 21, 22, 23, 24];
    private static readonly string[] NightlyKindNames = ["star trail", "keogram"];

    [TestMethod]
    public void Calendar_SunriseViewShowsOnlyRecordedNightlyProductStates()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var calendar = ObservingDayCalendar.ForDeployment(DeploymentLocationSnapshot.Create("site", 1, "test", null,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, 35.347, -113.878, 1000, "America/Phoenix"));
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(calendar));
        service.CalendarHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(new(
            calendar.TimeZoneId, false,
            [.. SunriseNights.Select(day => calendar.Resolve(new DateOnly(2026, 7, day)))
                .Select(night => new CameraAgentGalleryCalendarDay(night, 5, 0, night.StartUtc, night.EndUtc))],
            calendar.CalendarVersion)));
        var nightly = Nightly(context);
        string Period(int day) => calendar.Resolve(new DateOnly(2026, 7, day)).SunrisePeriod!.IdentitySha256;
        var otherSite = new string('9', 64);
        nightly.SummaryHandler = (_, _) => OperatorUiResult<IReadOnlyList<NightlyProductDateSummary>>.Success(
        [
            new(new DateOnly(2026, 7, 10), NightlyProductKind.StarTrail, Period(10), Guid.NewGuid(), NightlyProductWindowDisposition.Produced, null, 0, 0),
            new(new DateOnly(2026, 7, 19), NightlyProductKind.StarTrail, Period(19), Guid.NewGuid(), NightlyProductWindowDisposition.Produced, null, 3, 0),
            new(new DateOnly(2026, 7, 19), NightlyProductKind.Keogram, Period(19), null, NightlyProductWindowDisposition.Rejected, "nightly.output-bound", 0, 0),
            new(new DateOnly(2026, 7, 20), NightlyProductKind.StarTrail, Period(20), null, null, null, 2, 1),
            new(new DateOnly(2026, 7, 20), NightlyProductKind.Keogram, Period(20), null, NightlyProductWindowDisposition.NoSources, "nightly.no-sources", 0, 0),
            new(new DateOnly(2026, 7, 22), NightlyProductKind.StarTrail, Period(22), null, null, null, 1, 0),
            // Evaluations retained under a period resolved for another site never light or count for these dates.
            new(new DateOnly(2026, 7, 20), NightlyProductKind.Keogram, otherSite, Guid.NewGuid(), NightlyProductWindowDisposition.Produced, null, 4, 0),
            new(new DateOnly(2026, 7, 21), NightlyProductKind.StarTrail, otherSite, Guid.NewGuid(), NightlyProductWindowDisposition.Produced, null, 2, 0)
        ]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/archive/calendar?month=2026-07");

        var cut = context.Render<ArchiveCalendarPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual((new DateOnly(2026, 6, 28), new DateOnly(2026, 8, 1)), nightly.Summaries.Last());
            var cells = cut.FindAll(".calendar-day");
            (string State, string Title) Badge(int index, string letter)
            {
                var badge = cells[index].QuerySelectorAll(".calendar-products i[data-nightly-state]").Single(item => item.TextContent == letter);
                return (badge.GetAttribute("data-nightly-state")!, badge.GetAttribute("title")!);
            }
            // 1 July is index 3 of the grid.
            Assert.AreEqual(("Produced", "Nightly star trail produced, 3 hourly star trails"), Badge(21, "S"));
            Assert.AreEqual(("NotProduced", "Keogram not produced: rejected (nightly.output-bound)"), Badge(21, "K"));
            Assert.IsTrue(cells[21].QuerySelector("i[data-nightly-state='NotProduced']")!.ClassList.Contains("not-produced"));
            Assert.AreEqual(("Partial", "Partial: 2 hourly star trails, no nightly star trail"), Badge(22, "S"));
            Assert.AreEqual(("NotProduced", "Keogram not produced: no admitted frames; also recorded under another source period of this date"),
                Badge(22, "K"));
            Assert.AreEqual(("OtherPeriod", "Star trail recorded only under another source period of this date (another site or time-zone rules)"),
                Badge(23, "S"));
            Assert.AreEqual("unavailable", cells[23].QuerySelector("i[data-nightly-state='OtherPeriod']")!.ClassName);
            Assert.AreEqual(("NotGenerated", "Keogram not generated"), Badge(23, "K"));
            // The current period (22 July) cannot have a nightly product before its closing sunrise.
            Assert.AreEqual(("Partial", "1 hourly star trail so far; the nightly star trail is due after the period ends"), Badge(24, "S"));
            Assert.AreEqual(("Pending", "Keogram pending; the period has not ended"), Badge(24, "K"));
            // A product outlives its retained captures and still belongs to its own report date.
            Assert.AreEqual(("Produced", "Nightly star trail produced"), Badge(12, "S"));
            Assert.IsNull(cells[12].QuerySelector(".calendar-products i.event, .calendar-products i[title*='candidate']"));
            Assert.IsEmpty(cells[13].QuerySelectorAll(".calendar-products i"));
            foreach (var index in BadgeCells)
            {
                var timeLapse = cells[index].QuerySelectorAll(".calendar-products i").Single(item => item.TextContent == "T");
                Assert.AreEqual("unavailable", timeLapse.ClassName);
                Assert.AreEqual("Time-lapse not yet generated", timeLapse.GetAttribute("title"));
            }
            StringAssert.Contains(cells[21].QuerySelector("a")!.GetAttribute("aria-label"), "Nightly star trail produced", StringComparison.Ordinal);
            StringAssert.Contains(cells[21].QuerySelector("a")!.GetAttribute("aria-label"), "Time-lapse not yet generated", StringComparison.Ordinal);
            var summary = cut.Find(".calendar-summary").TextContent;
            StringAssert.Contains(summary, "Nights with nightly products2", StringComparison.Ordinal);
            StringAssert.Contains(summary,
                "2 star trail · 0 keogram · 0 daily summary; time-lapse not yet generated. 2 nights have evaluations under another source period, not counted",
                StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("Nightly products hidden", StringComparison.Ordinal));
        });

        nightly.SummaryHandler = (_, _) => OperatorUiResult<IReadOnlyList<NightlyProductDateSummary>>.Failure(
            OperatorUiResultKind.Unavailable, "Nightly products are temporarily unavailable.");
        var unavailable = context.Render<ArchiveCalendarPage>();
        unavailable.WaitForAssertion(() =>
        {
            StringAssert.Contains(unavailable.Find(".page-state--warning").TextContent, "Nightly product status unavailable", StringComparison.Ordinal);
            var badges = unavailable.FindAll(".calendar-products i[data-nightly-state]");
            Assert.IsNotEmpty(badges);
            Assert.IsTrue(badges.All(static badge => badge.GetAttribute("data-nightly-state") == "Unavailable"));
            StringAssert.Contains(unavailable.Find(".calendar-summary").TextContent, "Nightly productsUnavailable", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void Calendar_BrokenRepresentativeFallsBackAndEmptyDaysRemainNavigable()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var night = Phoenix.Resolve(new DateOnly(2026, 7, 21));
        var representative = Guid.NewGuid();
        service.CalendarHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(
            new("America/Phoenix", false, [new(night, 1, 0, night.StartUtc, night.EndUtc, representative)])));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/archive/calendar?month=2026-07");
        var cut = context.Render<ArchiveCalendarPage>();
        var image = cut.WaitForElement($"img[src='/api/v1/operations/gallery/{representative:D}/thumbnail']");
        image.TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        cut.WaitForAssertion(() =>
        {
            var day = cut.Find(".calendar-day:not(.calendar-day--empty)");
            Assert.IsNull(day.QuerySelector("img"));
            Assert.IsNotNull(day.QuerySelector(".calendar-thumb--missing"));
            StringAssert.Contains(day.TextContent, "preview unavailable", StringComparison.Ordinal);
            StringAssert.Contains(day.QuerySelector("a")!.GetAttribute("aria-label"), "preview unavailable", StringComparison.Ordinal);
            Assert.AreEqual("/archive/day/2026-07-21", day.QuerySelector("a")!.GetAttribute("href"));
            StringAssert.Contains(cut.Find(".calendar-day--empty").TextContent, "No retained captures", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".calendar-summary").TextContent, "Capture coverageUnavailable", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void Calendar_DefaultsToTheCurrentObservingMonthAndClampsTheMonth()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        CameraAgentGalleryCalendarQuery? observed = null;
        service.CalendarHandler = (query, _) =>
        {
            observed = query;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(new("America/Phoenix", false, [])));
        };

        var cut = context.Render<ArchiveCalendarPage>();
        // July 2026: the current observing night (22 July) selects its month.
        cut.WaitForAssertion(() => Assert.AreEqual(new DateOnly(2026, 6, 28), observed?.FromDate));

        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/archive/calendar?month=0001-01");
        var clamped = context.Render<ArchiveCalendarPage>();
        clamped.WaitForAssertion(() =>
        {
            // Clamped to February of year 1 so the leading-week arithmetic never underflows:
            // the queried range brackets that month.
            Assert.IsTrue(observed!.FromDate <= new DateOnly(1, 2, 1));
            Assert.IsTrue(observed.ToDate >= new DateOnly(1, 2, 28));
            Assert.IsTrue(observed.ToDate.DayNumber - observed.FromDate.DayNumber < 42);
            Assert.IsNotNull(clamped.Find(".month-nav"));
        });
    }

    [TestMethod]
    public void ObservingDay_RendersFactsTimelineAndHidesNightlyProductsOnTheLegacyView()
    {
        using var context = new BunitContext();
        Configure(context);
        var day = Phoenix.Resolve(new DateOnly(2026, 7, 21));
        var representative = Guid.NewGuid();
        var exposures = Enumerable.Range(0, 3).Select(index => day.StartUtc.AddHours(8).AddMinutes(index * 5)).ToArray();
        var windowStart = day.StartUtc.AddHours(7);
        var windowEnd = day.StartUtc.AddHours(17);
        var candidate = new CameraAgentTransientOperatorCandidate(
            Guid.NewGuid(), Guid.NewGuid(), "Extracted", "None", "CausalRetained", day.StartUtc.AddHours(9), day.StartUtc.AddHours(9), "Retained", "Pending", "Pending", "Pending");
        var olderCandidate = candidate with { CandidateId = Guid.NewGuid(), CreatedUtc = candidate.CreatedUtc.AddMinutes(-1) };
        var dayService = new TestObservingDayUiService
        {
            Handler = (date, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 3, 1, exposures[0], exposures[^1], representative, exposures[^1]),
                exposures,
                TimeSpan.FromSeconds(60),
                new CameraAgentObservingDayScheduleView([(windowStart, windowEnd)], windowEnd - windowStart, TimeSpan.FromMinutes(3), false),
                [candidate, olderCandidate],
                false,
                [],
                representative,
                null,
                null)))
        };
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(dayService);

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-07-21"));

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find("h1").TextContent, "21 July 2026", StringComparison.Ordinal);
            Assert.AreEqual($"/api/v1/operations/gallery/{representative:D}/thumbnail", cut.Find(".day-hero__image img").GetAttribute("src"));
            var facts = cut.Find(".day-facts").TextContent;
            StringAssert.Contains(facts, "Partial", StringComparison.Ordinal);
            StringAssert.Contains(facts, "19:00–05:00", StringComparison.Ordinal);
            StringAssert.Contains(facts, "1% of 10h 00m", StringComparison.Ordinal);
            StringAssert.Contains(facts, "under 90 % of the scheduled window", StringComparison.Ordinal);
            StringAssert.Contains(facts, "overrides and manual pause are not reflected", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".day-hero__caption").TextContent, "Newest capture with a published preview, 2026-07-21 20:10:00 (America/Phoenix)", StringComparison.Ordinal);
            StringAssert.Contains(facts, "Retained captures3", StringComparison.Ordinal);
            StringAssert.Contains(facts, "Cloud qualityNot assessed for this day", StringComparison.Ordinal);
            StringAssert.Contains(facts, "Total integration1m 00s", StringComparison.Ordinal);
            Assert.HasCount(1, cut.FindAll(".timeline-bar--schedule"));
            // Three captures five minutes apart with one-minute bins do not merge.
            Assert.HasCount(3, cut.FindAll(".timeline-bar--captures"));
            Assert.HasCount(2, cut.FindAll(".timeline-marker"));
            Assert.AreEqual("Candidate recorded 21:00", cut.FindAll(".timeline-marker")[0].GetAttribute("title"));
            Assert.AreEqual("/archive/day/2026-07-21?calendar=" + day.CalendarVersion + "#day-candidates",
                cut.Find(".night-timeline__note a").GetAttribute("href"));
            Assert.AreEqual("-1", cut.Find("#day-candidates").GetAttribute("tabindex"));
            var listLinks = cut.FindAll("#day-candidates .candidate-list a");
            CollectionAssert.AreEqual(new[] { candidate, olderCandidate }.Select(item => ArchiveCalendarPage.WithDayReturn($"/transients/{item.CandidateId:D}", day)).ToArray(),
                listLinks.Select(link => link.GetAttribute("href")).ToArray());
            Assert.HasCount(7, cut.FindAll(".timeline-hours span"));
            StringAssert.Contains(cut.Find(".night-timeline__range").TextContent, "21 Jul", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".night-timeline__range").TextContent, "22 Jul", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".timeline-key").TextContent, "Cloud/usable intervals: unavailable", StringComparison.Ordinal);
            Assert.HasCount(3, cut.FindAll(".product-slots > .product-slot"));
            StringAssert.Contains(cut.Find(".daily-products__note").TextContent, "belong to sunrise report dates", StringComparison.Ordinal);
            Assert.AreEqual("/archive/day/2026-07-21?calendar=" + SunriseReportingPeriod.CurrentVersion,
                cut.Find(".daily-products__note a").GetAttribute("href"));
            StringAssert.Contains(cut.Find(".day-events").TextContent, "Extracted", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".day-events").TextContent, "not confirmed meteors", StringComparison.Ordinal);
            Assert.AreEqual("/archive/day/2026-07-20", cut.FindAll(".day-title__step")[0].GetAttribute("href"));
            Assert.AreEqual("/archive/day/2026-07-22", cut.FindAll(".day-title__step")[1].GetAttribute("href"));
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn("/gallery?from=2026-07-21T19:00:00.000&to=2026-07-22T18:59:59.999", day), cut.Find(".day-actions a").GetAttribute("href"));
        });
        Assert.IsEmpty(Nightly(context).Days);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ObservingDay_NavigationDoesNotOfferThePreviousDaysEvidenceWhileLoading(bool nextReadFails)
    {
        using var context = new BunitContext();
        Configure(context);
        var firstDate = new DateOnly(2026, 7, 21);
        var nextDate = firstDate.AddDays(1);
        var firstDay = Phoenix.Resolve(firstDate);
        var nextDay = Phoenix.Resolve(nextDate);
        var nextRead = new TaskCompletionSource<OperatorUiResult<CameraAgentObservingDayView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        static CameraAgentObservingDayView View(ObservingDay day) => new(
            new CameraAgentGalleryCalendarDay(day, 3, 1, day.StartUtc, day.StartUtc),
            [], TimeSpan.FromSeconds(60), null, [], false, [], null, null, null);
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (date, _) => date == firstDate
                ? ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(View(firstDay)))
                : new(nextRead.Task)
        });
        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-07-21"));
        Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(ArchiveCalendarPage.CapturesUrl(firstDay), firstDay), cut.Find(".day-actions a[href^='/gallery']").GetAttribute("href"));
        Assert.AreEqual(ArchiveCalendarPage.ObservedCandidatesUrl(firstDay), cut.Find(".day-actions a[href^='/transients']").GetAttribute("href"));

        cut.Render(parameters => parameters.Add(page => page.DateText, "2026-07-22"));
        try
        {
            cut.WaitForAssertion(() =>
            {
                StringAssert.Contains(cut.Find("h1").TextContent, "22 July 2026", StringComparison.Ordinal);
                StringAssert.Contains(cut.Markup, "Loading observing day", StringComparison.Ordinal);
                Assert.IsEmpty(cut.FindAll(".day-actions a[href^='/gallery'], .day-actions a[href^='/transients']"),
                    "A new date must not offer evidence from the previous date.");
                Assert.IsFalse(cut.Find(".day-lead").TextContent.Contains("21 Jul 2026", StringComparison.Ordinal));
            });
        }
        finally
        {
            nextRead.SetResult(nextReadFails
                ? OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable, "Day read failed.")
                : OperatorUiResult<CameraAgentObservingDayView>.Success(View(nextDay)));
        }

        cut.WaitForAssertion(() =>
        {
            if (nextReadFails)
            {
                StringAssert.Contains(cut.Find(".page-state--error").TextContent, "Day read failed.", StringComparison.Ordinal);
                Assert.IsEmpty(cut.FindAll(".day-actions a[href^='/gallery'], .day-actions a[href^='/transients']"));
            }
            else
            {
                Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(ArchiveCalendarPage.CapturesUrl(nextDay), nextDay), cut.Find(".day-actions a[href^='/gallery']").GetAttribute("href"));
                Assert.AreEqual(ArchiveCalendarPage.ObservedCandidatesUrl(nextDay), cut.Find(".day-actions a[href^='/transients']").GetAttribute("href"));
            }
        });
    }

    [TestMethod]
    public void ObservingDay_SunrisePeriodShowsRecordedNightlyProductsAndALabelledSample()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero)));
        ConfigureFixtureDay(context);
        var dailyOccurrence = NightlyDayFixture.Daily(NightlyProductKind.StarTrail);
        var daily = NightlyDayFixture.Product(dailyOccurrence, NightlyProductKind.StarTrail);
        var producedHour = NightlyDayFixture.Hour(NightlyProductKind.StarTrail, NightlyDayFixture.FirstHourUtc);
        var hourly = NightlyDayFixture.Product(producedHour, NightlyProductKind.StarTrail, sources: 5);
        var emptyHour = NightlyDayFixture.Hour(NightlyProductKind.StarTrail, NightlyDayFixture.FirstHourUtc.AddHours(1));
        Nightly(context).DayHandler = date => OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new NightlyProductDay(date,
        [
            NightlyDayFixture.Produced(dailyOccurrence, daily, candidates: 12, admitted: 12),
            NightlyDayFixture.Produced(producedHour, hourly, candidates: 5, admitted: 5),
            NightlyDayFixture.Without(emptyHour, NightlyProductKind.StarTrail, NightlyProductWindowDisposition.NoSources, candidates: 0),
            NightlyDayFixture.Without(NightlyDayFixture.Daily(NightlyProductKind.Keogram), NightlyProductKind.Keogram,
                NightlyProductWindowDisposition.NoSources, candidates: 0)
        ], [daily, hourly]), new CameraAgentTimeLapseSampleView("/api/v1/operations/time-lapse-sample", "video/mp4", 1280, 1280)));

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));

        cut.WaitForAssertion(() =>
        {
            var starTrail = cut.Find("[data-product-kind='star trail']");
            Assert.AreEqual("available", starTrail.GetAttribute("data-nightly-state"));
            var open = starTrail.QuerySelector("button.product-slot__media")!;
            Assert.AreEqual(ObservingDayPage.TileId(NightlyProductKind.StarTrail), open.Id);
            Assert.AreEqual("dialog", open.GetAttribute("aria-haspopup"));
            Assert.AreEqual($"/api/v1/operations/still-products/{daily.ProductId:D}/preview", open.QuerySelector("img")!.GetAttribute("src"));
            StringAssert.Contains(starTrail.TextContent, "from 12 segment products", StringComparison.Ordinal);
            // The nightly span runs from one local morning to the next, so both endpoints carry their dates.
            var mst = TimeSpan.FromHours(-7);
            StringAssert.Contains(starTrail.TextContent, string.Create(CultureInfo.InvariantCulture,
                $"Frames {daily.FirstObservationUtc.ToOffset(mst):HH:mm} 1 Oct–{daily.LastObservationUtc.ToOffset(mst):HH:mm} 2 Oct from"),
                StringComparison.Ordinal);
            Assert.DoesNotContain("frames admitted", starTrail.TextContent, StringComparison.Ordinal);
            StringAssert.Contains(starTrail.TextContent, "640 × 480", StringComparison.Ordinal);
            StringAssert.Contains(starTrail.QuerySelector(".hvo-chip")!.TextContent, "Produced", StringComparison.Ordinal);
            Assert.AreEqual("Hourly: 1 of 2 completed hours produced", starTrail.QuerySelector(".product-slot__hourly")!.TextContent);
            // The hourly list, links and downloads belong to the viewer, so every tile keeps one size.
            Assert.IsNull(starTrail.QuerySelector(".product-hours"));
            Assert.IsEmpty(cut.FindAll(".product-slots a"));
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn("/archive/products?day=2026-10-01", NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date)),
                cut.FindAll("a").Single(static link => link.TextContent == "View all products").GetAttribute("href"));

            var keogram = cut.Find("[data-product-kind='keogram']");
            Assert.AreEqual("unavailable not-produced", keogram.GetAttribute("data-nightly-state"));
            Assert.IsNull(keogram.QuerySelector("img"));
            // A tile with nothing more to show does not offer a viewer.
            Assert.IsNull(keogram.QuerySelector("button"));
            StringAssert.Contains(keogram.TextContent, "The period was evaluated: no segment window admitted a frame.", StringComparison.Ordinal);
            StringAssert.Contains(keogram.QuerySelector(".hvo-chip")!.TextContent, "Not produced", StringComparison.Ordinal);
            Assert.IsNull(keogram.QuerySelector(".product-slot__hourly"));

            var timeLapse = cut.Find("[data-product-kind='time-lapse']");
            StringAssert.Contains(timeLapse.ClassName, "product-slot--sample", StringComparison.Ordinal);
            StringAssert.Contains(timeLapse.TextContent, "Time-lapse state could not be read.", StringComparison.Ordinal);
            StringAssert.Contains(timeLapse.TextContent, "State unavailable", StringComparison.Ordinal);
            StringAssert.Contains(timeLapse.TextContent, "it was not generated from this night", StringComparison.Ordinal);
            Assert.AreEqual(ObservingDayPage.TimeLapseTileId, timeLapse.QuerySelector("button.product-slot__media")!.Id);
            // The sample is fetched only once its viewer is opened.
            Assert.IsEmpty(cut.FindAll("video, .time-lapse-player"));
            Assert.IsEmpty(cut.FindAll(".large-viewer img, .large-viewer__details"));
        });
        CollectionAssert.AreEqual(new[] { NightlyDayFixture.Date }, Nightly(context).Days);

        cut.Find($"#{ObservingDayPage.TileId(NightlyProductKind.StarTrail)}").Click();

        cut.WaitForAssertion(() =>
        {
            var viewer = cut.Find(".large-viewer");
            Assert.AreEqual("Star trail · 1 October 2026", viewer.QuerySelector("h2")!.TextContent);
            StringAssert.Contains(viewer.QuerySelector("header p")!.TextContent, "Nightly product", StringComparison.Ordinal);
            var image = viewer.QuerySelector(".large-viewer__canvas img")!;
            Assert.AreEqual($"/api/v1/operations/still-products/{daily.ProductId:D}/preview", image.GetAttribute("src"));
            Assert.AreEqual("Nightly star trail of 1 October 2026", image.GetAttribute("alt"));
            var details = viewer.QuerySelector("[data-viewer-kind='star trail']")!;
            StringAssert.Contains(details.QuerySelector(".hvo-chip")!.TextContent, "Produced", StringComparison.Ordinal);
            StringAssert.Contains(details.TextContent, "Composed from12 segment products", StringComparison.Ordinal);
            StringAssert.Contains(details.TextContent, "Encoded size640 × 480", StringComparison.Ordinal);
            Assert.AreEqual("Hourly: 1 of 2 completed hours produced", details.QuerySelector(".product-hours__label")!.TextContent);
            var hours = details.QuerySelectorAll(".product-hours li");
            Assert.HasCount(2, hours);
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(NightlyProductLinks.Detail(hourly.ProductId), NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date)), hours[0].QuerySelector("a")!.GetAttribute("href"));
            Assert.AreEqual("21:00–22:00: produced from 5 segment products", hours[0].QuerySelector("a")!.GetAttribute("title"));
            Assert.AreEqual("21:00", hours[0].QuerySelector("a")!.TextContent);
            Assert.IsNull(hours[1].QuerySelector("a"));
            StringAssert.Contains(hours[1].QuerySelector("span")!.GetAttribute("title"), "not produced, no segment window admitted a frame",
                StringComparison.Ordinal);
            var actions = details.QuerySelectorAll(".product-viewer__actions a");
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(NightlyProductLinks.Detail(daily.ProductId), NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date)), actions[0].GetAttribute("href"));
            Assert.AreEqual($"/api/v1/operations/still-products/{daily.ProductId:D}/preview?download=1", actions[1].GetAttribute("href"));
            Assert.IsNotNull(actions[1].GetAttribute("download"));
        });
        Assert.HasCount(1, context.JSInterop.Invocations.Where(static invocation => invocation.Identifier == "show"));

        cut.Find(".large-viewer__close").Click();
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".large-viewer img, .large-viewer__details")));
        Assert.AreEqual(ObservingDayPage.TileId(NightlyProductKind.StarTrail),
            context.JSInterop.Invocations.Single(static invocation => invocation.Identifier == "close").Arguments[1]);

        cut.Find($"#{ObservingDayPage.TimeLapseTileId}").Click();

        cut.WaitForAssertion(() =>
        {
            var viewer = cut.Find(".large-viewer");
            Assert.AreEqual("Night time-lapse sample", viewer.QuerySelector("h2")!.TextContent);
            StringAssert.Contains(viewer.QuerySelector("header p")!.TextContent, "Sample, not from this night", StringComparison.Ordinal);
            Assert.IsNull(viewer.QuerySelector(".large-viewer__canvas img"));
            Assert.IsNull(viewer.QuerySelector(".large-viewer__modes"));
            StringAssert.Contains(viewer.QuerySelector("figcaption")!.TextContent, "Sample, not generated from this night", StringComparison.Ordinal);
            Assert.AreEqual("/api/v1/operations/time-lapse-sample", viewer.QuerySelector("video source")!.GetAttribute("src"));
            var details = viewer.QuerySelector("[data-viewer-kind='time-lapse']")!;
            StringAssert.Contains(details.TextContent, "not counted as a product", StringComparison.Ordinal);
            StringAssert.Contains(details.TextContent, "Declared size1280 × 1280", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void ObservingDay_AFailedPreviewIsStatedInTheTileAndTheViewer()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero)));
        ConfigureFixtureDay(context);
        var trailOccurrence = NightlyDayFixture.Daily(NightlyProductKind.StarTrail);
        var trail = NightlyDayFixture.Product(trailOccurrence, NightlyProductKind.StarTrail);
        var keogramOccurrence = NightlyDayFixture.Daily(NightlyProductKind.Keogram);
        var keogram = NightlyDayFixture.Product(keogramOccurrence, NightlyProductKind.Keogram);
        Nightly(context).DayHandler = date => OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new NightlyProductDay(date,
        [
            NightlyDayFixture.Produced(trailOccurrence, trail, candidates: 12, admitted: 12),
            NightlyDayFixture.Produced(keogramOccurrence, keogram, candidates: 12, admitted: 12)
        ], [trail, keogram]), null));
        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".product-slots img")));

        // A thumbnail that fails before the viewer opens leaves nothing to enlarge.
        cut.Find("[data-product-kind='keogram'] img").TriggerEvent("onerror", EventArgs.Empty);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find("[data-product-kind='keogram'] .product-slot__failed").TextContent,
            "Preview unavailable", StringComparison.Ordinal));
        cut.Find($"#{ObservingDayPage.TileId(NightlyProductKind.Keogram)}").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.IsNull(cut.Find(".large-viewer").QuerySelector("img"));
            StringAssert.Contains(cut.Find(".product-viewer__empty").TextContent, "No other image has been substituted.", StringComparison.Ordinal);
            Assert.IsNotNull(cut.Find("[data-viewer-kind='keogram'] .product-viewer__actions a[download]"));
        });
        cut.Find(".large-viewer__close").Click();

        // A larger preview that fails inside the viewer is replaced by the statement, and the tile follows it.
        cut.Find($"#{ObservingDayPage.TileId(NightlyProductKind.StarTrail)}").Click();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find(".large-viewer__canvas img")));
        cut.Find(".large-viewer__canvas img").TriggerEvent("onerror", EventArgs.Empty);
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll("img"));
            StringAssert.Contains(cut.Find(".product-viewer__empty").TextContent, "Preview unavailable", StringComparison.Ordinal);
            Assert.IsNull(cut.Find(".large-viewer").QuerySelector(".large-viewer__modes"));
            Assert.HasCount(2, cut.FindAll(".product-slot__failed"));
        });
    }

    [TestMethod]
    public void ObservingDay_HoursWithoutANightlyProductOpenTheirListWithoutSubstitutingAnImage()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero)));
        ConfigureFixtureDay(context);
        var producedHour = NightlyDayFixture.Hour(NightlyProductKind.Keogram, NightlyDayFixture.FirstHourUtc);
        var hourly = NightlyDayFixture.Product(producedHour, NightlyProductKind.Keogram, sources: 5);
        Nightly(context).DayHandler = date => OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new NightlyProductDay(date,
            [NightlyDayFixture.Produced(producedHour, hourly, candidates: 5, admitted: 5)], [hourly]), null));
        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));
        cut.WaitForAssertion(() => Assert.AreEqual("Hourly: 1 of 1 completed hours produced",
            cut.Find("[data-product-kind='keogram'] .product-slot__hourly").TextContent));
        Assert.IsNull(cut.Find("[data-product-kind='keogram']").QuerySelector("img"));

        cut.Find($"#{ObservingDayPage.TileId(NightlyProductKind.Keogram)}").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll("img"));
            StringAssert.Contains(cut.Find(".product-viewer__empty").TextContent, "No nightly product to show", StringComparison.Ordinal);
            var details = cut.Find("[data-viewer-kind='keogram']");
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(NightlyProductLinks.Detail(hourly.ProductId), NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date)), details.QuerySelector(".product-hours a")!.GetAttribute("href"));
            Assert.IsNull(details.QuerySelector(".product-viewer__actions"));
        });
    }

    [TestMethod]
    public void ObservingDay_AnotherSitesPeriodIsListedApartAndNeverShownAsThisPeriodsProduct()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero)));
        ConfigureFixtureDay(context);
        var otherTrail = NightlyDayFixture.Daily(NightlyProductKind.StarTrail, NightlyProductFixture.OtherSite);
        var otherProduct = NightlyDayFixture.Product(otherTrail, NightlyProductKind.StarTrail);
        var otherHour = NightlyDayFixture.Hour(NightlyProductKind.Keogram, NightlyDayFixture.FirstHourUtc, NightlyProductFixture.OtherSite);
        var otherHourly = NightlyDayFixture.Product(otherHour, NightlyProductKind.Keogram, sources: 5);
        Nightly(context).DayHandler = date => OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new NightlyProductDay(date,
        [
            NightlyDayFixture.Produced(otherTrail, otherProduct, candidates: 12, admitted: 12),
            NightlyDayFixture.Produced(otherHour, otherHourly, candidates: 5, admitted: 5),
            NightlyDayFixture.Without(NightlyDayFixture.Daily(NightlyProductKind.Keogram), NightlyProductKind.Keogram,
                NightlyProductWindowDisposition.NoSources, candidates: 0)
        ], [otherProduct, otherHourly]), null));

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));

        cut.WaitForAssertion(() =>
        {
            var starTrail = cut.Find("[data-product-kind='star trail']");
            Assert.AreEqual("unavailable", starTrail.GetAttribute("data-nightly-state"));
            Assert.IsNull(starTrail.QuerySelector("img"));
            Assert.IsNull(starTrail.QuerySelector("a"));
            Assert.AreEqual("Other period only", starTrail.QuerySelector(".hvo-chip")!.TextContent);
            StringAssert.Contains(starTrail.TextContent,
                "Star trail recorded only under another source period of this date (another site or time-zone rules).", StringComparison.Ordinal);

            var keogram = cut.Find("[data-product-kind='keogram']");
            Assert.AreEqual("unavailable not-produced", keogram.GetAttribute("data-nightly-state"));
            Assert.IsNull(keogram.QuerySelector(".product-hours"));
            StringAssert.Contains(keogram.TextContent, "The period was evaluated: no segment window admitted a frame.", StringComparison.Ordinal);
            StringAssert.EndsWith(keogram.QuerySelector(".hvo-chip")!.GetAttribute("title"),
                "; also recorded under another source period of this date", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".product-slots a, .product-slots button"));

            var note = cut.Find(".daily-products__other");
            Assert.AreEqual("note", note.GetAttribute("role"));
            var period = otherTrail.SourceWindow!.ReportingPeriod;
            Assert.AreEqual(ObservingDayPage.OtherPeriodLabel(period), note.QuerySelector("li > span")!.TextContent);
            StringAssert.StartsWith(ObservingDayPage.OtherPeriodLabel(period), "Site nightly-other version 2 (", StringComparison.Ordinal);
            StringAssert.Contains(ObservingDayPage.OtherPeriodLabel(period), "America/Denver), 2026-10-01 ", StringComparison.Ordinal);
            var facts = note.QuerySelectorAll("li li").Select(static item => item.TextContent.Trim()).ToArray();
            Assert.HasCount(3, facts);
            StringAssert.StartsWith(facts[0], "Star trail: nightly star trail produced · Product detail", StringComparison.Ordinal);
            Assert.AreEqual("Keogram: no nightly keogram evaluation; 1 of 1 hourly keograms produced", facts[1]);
            Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(NightlyProductLinks.Detail(otherProduct.ProductId), NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date)), note.QuerySelector("a")!.GetAttribute("href"));
            Assert.HasCount(1, note.QuerySelectorAll("a"));
        });
    }

    [TestMethod]
    public void ObservingDay_OpenPeriodIsPendingAndAnUnavailableCatalogIsStated()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(NightlyDayFixture.FirstHourUtc));
        ConfigureFixtureDay(context);

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));

        cut.WaitForAssertion(() =>
        {
            foreach (var kind in NightlyKindNames)
            {
                var card = cut.Find($"[data-product-kind='{kind}']");
                Assert.AreEqual("unavailable", card.GetAttribute("data-nightly-state"));
                StringAssert.Contains(card.QuerySelector(".hvo-chip")!.TextContent, "Pending", StringComparison.Ordinal);
                StringAssert.Contains(card.TextContent, "pending; the period has not ended", StringComparison.Ordinal);
            }
            var timeLapse = cut.Find("[data-product-kind='time-lapse']");
            StringAssert.Contains(timeLapse.ClassName, "product-slot--pending", StringComparison.Ordinal);
            Assert.IsNull(timeLapse.QuerySelector(".time-lapse-player"));
            StringAssert.Contains(timeLapse.TextContent, "Nothing is substituted for it.", StringComparison.Ordinal);
        });

        Nightly(context).DayHandler = static _ => OperatorUiResult<CameraAgentNightlyDayView>.Failure(
            OperatorUiResultKind.Unavailable, "Nightly products are temporarily unavailable.");
        var unavailable = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));
        unavailable.WaitForAssertion(() =>
        {
            Assert.HasCount(3, unavailable.FindAll(".product-slots > .product-slot"));
            StringAssert.Contains(unavailable.Find(".daily-products__note--warning").TextContent,
                "Nightly product status unavailable. Nightly products are temporarily unavailable.", StringComparison.Ordinal);
            Assert.IsNotNull(unavailable.Find(".day-facts"));
        });
    }

    [TestMethod]
    public void DailySummaryCalendarAndDayKeepPartialAndNotProducedStates()
    {
        var occurrence = NightlyDayFixture.Daily(NightlyProductKind.DailySummary);
        var product = NightlyDayFixture.Product(occurrence, NightlyProductKind.DailySummary);
        var produced = NightlyDayFixture.Produced(occurrence, product, candidates: 2, admitted: 1);
        produced = produced with { Status = produced.Status with { ReasonCode = NightlyProductContract.PartialSummaryReasonCode } };
        var day = new NightlyProductDay(NightlyDayFixture.Date, [produced], [product]);
        var card = ObservingDayPage.Card(day, NightlyProductKind.DailySummary, occurrence.SourceWindow!.ReportingPeriod, false);
        Assert.AreEqual(ArchiveCalendarPage.NightlyBadgeState.Partial, card.Badge.State);
        Assert.AreEqual(product.ProductId, card.Product!.ProductId);
        Assert.AreEqual("D", card.Badge.Letter);
        var missing = NightlyDayFixture.Without(occurrence, NightlyProductKind.DailySummary,
            NightlyProductWindowDisposition.NoSources, candidates: 0);
        var noProduct = ObservingDayPage.Card(new(NightlyDayFixture.Date, [missing], []), NightlyProductKind.DailySummary,
            occurrence.SourceWindow.ReportingPeriod, false);
        Assert.AreEqual(ArchiveCalendarPage.NightlyBadgeState.NotProduced, noProduct.Badge.State);
        Assert.IsNull(noProduct.Product);
    }

    [TestMethod]
    public void ObservingDay_DailySummaryWithoutSourcesNamesPreviewsRatherThanSegmentWindows()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero)));
        ConfigureFixtureDay(context);
        Nightly(context).DayHandler = date => OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new NightlyProductDay(date,
        [
            NightlyDayFixture.Without(NightlyDayFixture.Daily(NightlyProductKind.DailySummary), NightlyProductKind.DailySummary,
                NightlyProductWindowDisposition.NoSources, candidates: 0),
            NightlyDayFixture.Without(NightlyDayFixture.Daily(NightlyProductKind.Keogram), NightlyProductKind.Keogram,
                NightlyProductWindowDisposition.NoSources, candidates: 0)
        ], []), null));

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-10-01"));

        cut.WaitForAssertion(() =>
        {
            var summary = cut.Find("[data-product-kind='daily summary']");
            Assert.AreEqual("unavailable not-produced", summary.GetAttribute("data-nightly-state"));
            StringAssert.Contains(summary.TextContent, "The period was evaluated: no retained preview was admitted.", StringComparison.Ordinal);
            // A daily summary admits previews of the whole period; it has no segment windows to name.
            Assert.DoesNotContain("segment", summary.TextContent, StringComparison.OrdinalIgnoreCase);
            StringAssert.Contains(summary.QuerySelector(".hvo-chip")!.TextContent, "Not produced", StringComparison.Ordinal);
            // The same disposition on a keogram keeps the segment-window wording.
            StringAssert.Contains(cut.Find("[data-product-kind='keogram']").TextContent,
                "The period was evaluated: no segment window admitted a frame.", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void DailySummaryOutcomeChangesOnlyTheNoSourcesWording()
    {
        var occurrence = NightlyDayFixture.Daily(NightlyProductKind.DailySummary);
        NightlyProductWindowStatus Status(NightlyProductKind kind, NightlyProductWindowDisposition disposition, string? reason = null) =>
            NightlyDayFixture.Without(occurrence, kind, disposition, candidates: 0, reason).Status;

        Assert.AreEqual("no retained preview was admitted",
            ObservingDayPage.Outcome(Status(NightlyProductKind.DailySummary, NightlyProductWindowDisposition.NoSources)));
        foreach (var kind in new[] { NightlyProductKind.Keogram, NightlyProductKind.StarTrail })
        {
            Assert.AreEqual("no segment window admitted a frame",
                ObservingDayPage.Outcome(Status(kind, NightlyProductWindowDisposition.NoSources)));
        }
        // Every other disposition reads the same for every kind.
        foreach (var kind in Enum.GetValues<NightlyProductKind>())
        {
            Assert.AreEqual("rejected (nightly.rig-mismatch)",
                ObservingDayPage.Outcome(Status(kind, NightlyProductWindowDisposition.Rejected, "nightly.rig-mismatch")));
            Assert.AreEqual("rejected (no reason recorded)",
                ObservingDayPage.Outcome(Status(kind, NightlyProductWindowDisposition.Rejected)));
            Assert.AreEqual("no current product is recorded",
                ObservingDayPage.Outcome(Status(kind, NightlyProductWindowDisposition.Produced)));
        }

        // Another retained period of the date describes its daily summary the same way.
        var missing = NightlyDayFixture.Without(occurrence, NightlyProductKind.DailySummary,
            NightlyProductWindowDisposition.NoSources, candidates: 0);
        Assert.AreEqual("nightly daily summary not produced, no retained preview was admitted",
            ObservingDayPage.OtherPeriodFacts(new(NightlyDayFixture.Date, [missing], []), occurrence.SourceWindow!.ReportingPeriod,
                NightlyProductKind.DailySummary));
    }

    private static void ConfigureFixtureDay(BunitContext context)
    {
        var day = NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date);
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 0, 0, null, null), [], TimeSpan.Zero, null, [], false, [], null, null, null)))
        });
    }

    [TestMethod]
    public void ObservingDay_InProgressDoesNotClaimCompleteOrPartialCoverage()
    {
        using var context = new BunitContext();
        Configure(context);
        var day = Phoenix.Resolve(new DateOnly(2030, 7, 21));
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(day.StartUtc.AddHours(9)));
        var exposure = day.StartUtc.AddHours(8);
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 1, 0, exposure, exposure), [exposure], TimeSpan.FromSeconds(20),
                new CameraAgentObservingDayScheduleView([(day.StartUtc, day.EndUtc)], day.Duration, TimeSpan.FromMinutes(1), false),
                [], false, [], null, null, null)))
        });

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2030-07-21"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("In progress", cut.Find(".day-facts__state .hvo-chip").TextContent);
            StringAssert.Contains(cut.Find(".day-facts__state").TextContent, "This observing day has not ended", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".day-facts").TextContent, "0% of 24h 00m", StringComparison.Ordinal);
        });

        using var futureContext = new BunitContext();
        Configure(futureContext);
        futureContext.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(day.StartUtc.AddTicks(-1)));
        futureContext.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 1, 0, exposure, exposure), [exposure], TimeSpan.FromSeconds(20),
                null, [], false, [], null, null, null)))
        });
        var upcoming = futureContext.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2030-07-21"));
        upcoming.WaitForAssertion(() =>
        {
            Assert.AreEqual("Upcoming day", upcoming.Find(".day-facts__state .hvo-chip").TextContent);
            StringAssert.Contains(upcoming.Find(".day-facts__state").TextContent, "may reflect clock skew", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void ObservingDay_CurrentDayWithoutCapturesIsInProgress()
    {
        using var context = new BunitContext();
        Configure(context);
        var day = Phoenix.Resolve(new DateOnly(2030, 7, 21));
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(day.StartUtc));
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 0, 0, null, null), [], TimeSpan.Zero, null, [], false, [], null, null, null)))
        });

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2030-07-21"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("In progress", cut.Find(".day-facts__state .hvo-chip").TextContent);
            StringAssert.Contains(cut.Find(".day-facts__state").TextContent, "no captures have been retained yet", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void ObservingDay_ReportsNoSessionAndRejectsMalformedDates()
    {
        using var context = new BunitContext();
        Configure(context);
        var day = Phoenix.Resolve(new DateOnly(2026, 7, 22));
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(day.EndUtc));
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 0, 0, null, null), [], TimeSpan.Zero, null, [], false, [], null, null, null)))
        });

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-07-22"));
        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find(".day-hero__empty").TextContent, "No captures were retained", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".day-facts").TextContent, "No archived session", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".day-facts").TextContent, "Scheduled windowSchedule unavailable", StringComparison.Ordinal);
            Assert.IsNotNull(cut.Find(".timeline-track__empty"));
        });

        var malformed = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "yesterday"));
        malformed.WaitForAssertion(() => StringAssert.Contains(malformed.Markup, "Observing day not recognised", StringComparison.Ordinal));
        // Dates the calendar cannot step from are refused rather than throwing on the step links.
        var edge = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "9999-12-31"));
        edge.WaitForAssertion(() => StringAssert.Contains(edge.Markup, "Observing day not recognised", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ObservingDay_ReportsCapturesOutsideTheScheduledWindow()
    {
        using var context = new BunitContext();
        Configure(context);
        var day = Phoenix.Resolve(new DateOnly(2026, 7, 21));
        var exposures = new[] { day.StartUtc.AddHours(2) };
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(new TestObservingDayUiService
        {
            Handler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentObservingDayView>.Success(new(
                new CameraAgentGalleryCalendarDay(day, 1, 0, exposures[0], exposures[0]), exposures, TimeSpan.FromSeconds(20),
                new CameraAgentObservingDayScheduleView([(day.StartUtc.AddHours(7), day.StartUtc.AddHours(17))], TimeSpan.FromHours(10), TimeSpan.Zero, true),
                [], false, [], null, null, null)))
        });

        var cut = context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText, "2026-07-21"));
        cut.WaitForAssertion(() =>
        {
            var facts = cut.Find(".day-facts").TextContent;
            StringAssert.Contains(facts, "Outside window", StringComparison.Ordinal);
            StringAssert.Contains(facts, "none inside the scheduled window", StringComparison.Ordinal);
            StringAssert.Contains(facts, "predates the active revision", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public async Task NewPages_RedirectToAccessDeniedWhenUnauthorized()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        service.CalendarHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Failure(OperatorUiResultKind.Unauthorized, "denied"));
        service.ProductPageHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentProductPage>.Failure(OperatorUiResultKind.Unauthorized, "denied"));
        service.ProductDetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentProductDetail>.Failure(OperatorUiResultKind.Unauthorized, "denied"));
        Nightly(context).LibraryHandler = static _ => OperatorUiResult<NightlyProductLibraryPage>.Failure(OperatorUiResultKind.Unauthorized, "denied");
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        navigation.NavigateTo("/archive/calendar");
        var calendar = context.Render<ArchiveCalendarPage>();
        calendar.WaitForAssertion(() => StringAssert.EndsWith(navigation.Uri, "/Account/AccessDenied", StringComparison.Ordinal));
        foreach (var view in new[] { "/archive/products", ProductsPage.RetainedPath })
        {
            // bUnit does not route away from a redirected page, so a page left rendered would see the next query
            // change and redirect again from inside that navigation, without end.
            await context.DisposeComponentsAsync().ConfigureAwait(false);
            navigation.NavigateTo(view);
            var products = context.Render<ProductsPage>();
            products.WaitForAssertion(() => StringAssert.EndsWith(navigation.Uri, "/Account/AccessDenied", StringComparison.Ordinal));
        }
        await context.DisposeComponentsAsync().ConfigureAwait(false);
        navigation.NavigateTo("/archive/products/detail");
        var detail = context.Render<ProductDetail>(parameters => parameters.Add(page => page.ArtifactId, Guid.NewGuid()));

        detail.WaitForAssertion(() =>
        {
            StringAssert.EndsWith(navigation.Uri, "/Account/AccessDenied", StringComparison.Ordinal);
            Assert.IsEmpty(detail.FindAll("[role='alert']"));
        });
    }

    [TestMethod]
    public void Calendar_SunriseLabelAndExplicitLegacyLinksPreserveTheirInterpretation()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var site = DeploymentLocationSnapshot.Create("site", 1, "test", null,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, 35.347, -113.878, 1000, "America/Phoenix");
        var calendar = ObservingDayCalendar.ForDeployment(site);
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(calendar));
        CameraAgentGalleryCalendarQuery? observed = null;
        service.CalendarHandler = (query, _) =>
        {
            observed = query;
            var selected = calendar.SelectVersion(query.CalendarVersion);
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(new(
                selected.TimeZoneId, false, [], selected.CalendarVersion)));
        };
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/archive/calendar?month=2026-07");
        var sunrise = context.Render<ArchiveCalendarPage>();
        sunrise.WaitForAssertion(() =>
        {
            StringAssert.Contains(sunrise.Find(".month-nav__label").TextContent, "sunrise-to-sunrise", StringComparison.Ordinal);
            StringAssert.Contains(sunrise.Find(".calendar-legend").TextContent, "starting sunrise", StringComparison.Ordinal);
        });

        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/archive/calendar?month=2026-07&calendar=" + ObservingDayCalendar.LegacyNoonVersion);
        var legacy = context.Render<ArchiveCalendarPage>();
        legacy.WaitForAssertion(() =>
        {
            Assert.AreEqual(ObservingDayCalendar.LegacyNoonVersion, observed!.CalendarVersion);
            StringAssert.Contains(legacy.Find(".month-nav__label").TextContent, "Legacy observing day", StringComparison.Ordinal);
            Assert.IsTrue(legacy.FindAll(".calendar-day__link").All(link => link.GetAttribute("href")!
                .Contains("calendar=" + ObservingDayCalendar.LegacyNoonVersion, StringComparison.Ordinal)));
            Assert.IsTrue(legacy.FindAll(".month-nav a").All(link => link.GetAttribute("href")!
                .Contains("calendar=" + ObservingDayCalendar.LegacyNoonVersion, StringComparison.Ordinal)));
        });
    }

    [TestMethod]
    public void Calendar_UnavailableSiteDoesNotInventALatestPeriod()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new DeploymentObservingDayCalendarProvider());
        service.CalendarHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryCalendar>.Failure(OperatorUiResultKind.Unavailable, "Sunrise period unavailable"));
        var cut = context.Render<ArchiveCalendarPage>();
        cut.WaitForElement(".page-state--error");
        Assert.IsEmpty(cut.FindAll("a[href^='/archive/day/']"));
        Assert.IsEmpty(cut.FindAll(".calendar-day--today"));
        StringAssert.Contains(cut.Find(".month-nav__label").TextContent, "sunrise-to-sunrise", StringComparison.Ordinal);
        Assert.IsNotNull(cut.Find("a[href*='calendar=hvo-noon-observing-day-v1']"));
    }

    [TestMethod]
    public void Calendar_ReportsUtcFallbackEmptyRangeAndErrors()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var utcNight = ObservingDayCalendar.Utc.Resolve(new DateOnly(2026, 7, 23));
        service.CalendarHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCalendar>.Success(
            new(TimeZoneInfo.Utc.Id, true, [new(utcNight, 0, 0, null, null)])));

        var cut = context.Render<ArchiveCalendarPage>();
        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Legacy noon view uses UTC", StringComparison.Ordinal);
            // An empty month reads as zero observed nights, and every cell says so.
            StringAssert.Contains(cut.Find(".calendar-summary").TextContent, "Nights with captures0", StringComparison.Ordinal);
            Assert.IsTrue(cut.FindAll(".calendar-day").All(cell => cell.ClassList.Contains("calendar-day--empty")));
            StringAssert.Contains(cut.Find(".calendar-legend").TextContent, "12:00 to 12:00 UTC", StringComparison.Ordinal);
        });

        service.CalendarHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryCalendar>.Failure(OperatorUiResultKind.Unavailable, "calendar read failed"));
        var failed = context.Render<ArchiveCalendarPage>();
        failed.WaitForAssertion(() =>
        {
            StringAssert.Contains(failed.Find("[role='alert']").TextContent, "calendar read failed", StringComparison.Ordinal);
            Assert.AreEqual("assertive", failed.Find("[role='alert']").GetAttribute("aria-live"));
            Assert.IsNotNull(failed.Find("[role='alert'] button"));
        });
    }

    [TestMethod]
    public void PageStateNotice_AnnouncesAlertsAssertivelyAndStatusPolitely()
    {
        using var context = new BunitContext();
        var unauthorized = context.Render<PageStateNotice>(parameters => parameters
            .Add(static notice => notice.Kind, PageStateNotice.PageStateKind.Unauthorized)
            .Add(static notice => notice.Title, "Owner sign-in required"));
        var stale = context.Render<PageStateNotice>(parameters => parameters
            .Add(static notice => notice.Kind, PageStateNotice.PageStateKind.Stale)
            .Add(static notice => notice.Title, "Stale"));

        var alert = unauthorized.Find("section");
        Assert.AreEqual("alert", alert.GetAttribute("role"));
        Assert.AreEqual("assertive", alert.GetAttribute("aria-live"));
        var status = stale.Find("section");
        Assert.AreEqual("status", status.GetAttribute("role"));
        Assert.AreEqual("polite", status.GetAttribute("aria-live"));
    }

    [TestMethod]
    public void Products_ListsRetainedOutputsWithFiltersAndBoundedPaging()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        CameraAgentProductQuery? observed = null;
        var product = Product(Guid.Parse("00000000-0000-0000-0000-000000000201"));
        service.ProductPageHandler = (query, _) =>
        {
            observed = query;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentProductPage>.Success(
                new([product, product with { ArtifactId = Guid.NewGuid(), NodeId = "gallery-materialization-abc", IsMaterialization = true, Role = FrameArtifactRole.AnnotatedPreview }], "older")));
        };
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/archive/products?role=Combined&availability=Available");

        var cut = context.Render<ProductsPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(FrameArtifactRole.Combined, observed?.Role);
            Assert.AreEqual("Available", observed?.Availability);
            // An explicit Available in the URL maps onto the default option instead of a blank select.
            Assert.AreEqual(string.Empty, cut.Find("#product-availability").GetAttribute("value") ?? string.Empty);
            var rows = cut.FindAll(".product-table tbody tr");
            Assert.HasCount(2, rows);
            StringAssert.Contains(rows[0].TextContent, "Combined", StringComparison.Ordinal);
            StringAssert.Contains(rows[0].TextContent, "#42", StringComparison.Ordinal);
            StringAssert.Contains(rows[0].TextContent, "rolling-mean", StringComparison.Ordinal);
            StringAssert.Contains(rows[1].TextContent, "Saved layer stack", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "This bounded page omits older products", StringComparison.Ordinal);
            var detailLink = rows[0].QuerySelector("a")!.GetAttribute("href")!;
            StringAssert.StartsWith(detailLink, "/archive/products/00000000-0000-0000-0000-000000000201?returnUrl=", StringComparison.Ordinal);
            Assert.AreEqual("/gallery/00000000-0000-0000-0000-000000000001", rows[0].QuerySelectorAll("a")[1].GetAttribute("href"));
        });
        // Every retained action stays in the retained view, including from a link that predates the view switch.
        Assert.AreEqual("page", cut.Find($".product-views a[href='{ProductsPage.RetainedPath}']").GetAttribute("aria-current"));
        cut.Find(".cursor-nav .btn-primary").Click();
        cut.WaitForAssertion(() => StringAssert.EndsWith(navigation.Uri,
            "/archive/products?role=Combined&availability=Available&cursor=older&view=retained", StringComparison.Ordinal));
        navigation.NavigateTo("/archive/products?role=Combined&cursor=older");
        var paged = context.Render<ProductsPage>();
        paged.WaitForElement(".cursor-nav .btn-outline-light").Click();
        StringAssert.EndsWith(navigation.Uri, "/archive/products?role=Combined&view=retained", StringComparison.Ordinal);
        navigation.NavigateTo("/archive/products?role=Combined");
        var filters = context.Render<ProductsPage>();
        filters.WaitForElement(".product-table");
        filters.Find("#product-kind").Change("Metadata");
        filters.Find("form.product-filters").Submit();
        StringAssert.EndsWith(navigation.Uri, "/archive/products?role=Combined&kind=Metadata&view=retained", StringComparison.Ordinal);
        filters.FindAll(".filter-actions button").Single(static button => button.TextContent == "Clear").Click();
        StringAssert.EndsWith(navigation.Uri, ProductsPage.RetainedPath, StringComparison.Ordinal);

        service.ProductPageHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentProductPage>.Success(new([], null)));
        navigation.NavigateTo("/archive/products?role=Metadata");
        var empty = context.Render<ProductsPage>();
        empty.WaitForAssertion(() => StringAssert.Contains(empty.Markup, "No retained products match", StringComparison.Ordinal));

        service.ProductPageHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentProductPage>.Failure(OperatorUiResultKind.Invalid, "The product kind filter is invalid."));
        navigation.NavigateTo("/archive/products?kind=Timelapse");
        var invalid = context.Render<ProductsPage>();
        invalid.WaitForAssertion(() => StringAssert.Contains(invalid.Find(".page-state--info").TextContent, "product kind filter is invalid", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ProductDetail_ShowsIdentitySourcesGenerationAndNotFound()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var product = Product(Guid.Parse("00000000-0000-0000-0000-000000000201"));
        var sourceCapture = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var night = Phoenix.Resolve(OperatorUiTestData.Now.AddSeconds(-5));
        service.ProductDetailHandler = (artifactId, _) => ValueTask.FromResult(artifactId == product.ArtifactId
            ? OperatorUiResult<CameraAgentProductDetail>.Success(new(
                product,
                OperatorUiTestData.Now.AddSeconds(-5),
                night,
                "rig-test",
                [new(0, Guid.NewGuid(), FrameArtifactRole.Raw, sourceCapture, 41), new(1, Guid.NewGuid(), null, null, null)],
                false,
                new("combine", "Completed", 1, OperatorUiTestData.Now.AddSeconds(-4), OperatorUiTestData.Now.AddSeconds(-3), 850, "Produced"),
                [new(Guid.NewGuid(), new string('P', 64), OperatorUiTestData.Now.AddMinutes(-10), "Available")]))
            : OperatorUiResult<CameraAgentProductDetail>.Failure(OperatorUiResultKind.NotFound, "The requested product was not found."));

        var cut = context.Render<ProductDetail>(parameters => parameters.Add(page => page.ArtifactId, product.ArtifactId));

        cut.WaitForAssertion(() =>
        {
            var text = cut.Markup;
            StringAssert.Contains(text, "Combined · window", StringComparison.Ordinal);
            StringAssert.Contains(text, "2026-07-22 (America/Phoenix)", StringComparison.Ordinal);
            StringAssert.Contains(text, new string('K', 64), StringComparison.Ordinal);
            StringAssert.Contains(text, "Capture #41", StringComparison.Ordinal);
            StringAssert.Contains(text, "Unretained artifact", StringComparison.Ordinal);
            StringAssert.Contains(text, "Completed (Produced)", StringComparison.Ordinal);
            StringAssert.Contains(text, "850 ms", StringComparison.Ordinal);
            StringAssert.Contains(text, "Other retained outputs of this step", StringComparison.Ordinal);
            Assert.AreEqual("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000201/content",
                cut.FindAll("a").Single(link => link.TextContent.Contains("Download content", StringComparison.Ordinal)).GetAttribute("href"));
        });

        var missing = context.Render<ProductDetail>(parameters => parameters.Add(page => page.ArtifactId, Guid.NewGuid()));
        missing.WaitForAssertion(() => StringAssert.Contains(missing.Find(".page-state--info").TextContent, "was not found", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Transients_PassCalendarRangeAndLinkSourceCaptures()
    {
        using var context = new BunitContext();
        var captures = Configure(context);
        var transient = new RecordingTransientUiService();
        context.Services.AddSingleton<ICameraAgentTransientUiService>(transient);
        context.Services.AddSingleton<ICameraAgentEventEvidenceUiService>(new CameraAgentEventEvidenceUiService(transient, captures, new ProcessingExecutionPagesTests.GraphUiService(), captures));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/transients?from=2026-07-21T19:00:00&to=2026-07-22T18:59:59");

        var list = context.Render<TransientPage>();

        list.WaitForAssertion(() =>
        {
            Assert.AreEqual(new DateTimeOffset(2026, 7, 21, 19, 0, 0, TimeSpan.Zero), transient.LastQuery?.FromUtc);
            Assert.AreEqual(new DateTimeOffset(2026, 7, 22, 18, 59, 59, TimeSpan.Zero), transient.LastQuery?.ToUtc);
            StringAssert.Contains(list.Find(".range-state").TextContent, "Candidate creation range", StringComparison.Ordinal);
            var visible = list.Find(".event-results").TextContent;
            foreach (var forbidden in ForbiddenCandidateClaims)
            {
                Assert.IsFalse(visible.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
            }
        });

        navigation.NavigateTo("/transients?from=not-a-date");
        var invalid = context.Render<TransientPage>();
        invalid.WaitForAssertion(() => StringAssert.Contains(invalid.Find("[role='alert']").TextContent, "not a valid UTC date", StringComparison.Ordinal));

        var candidateId = Guid.Parse("00000000-0000-0000-0000-000000000301");
        var sourceCapture = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var centerEvidenceId = Guid.NewGuid();
        transient.Detail = OperatorUiResult<CameraAgentTransientOperatorDetail>.Success(new(
            new(candidateId, Guid.NewGuid(), "Provisional", "pending", "candidate_persisted", OperatorUiTestData.Now, OperatorUiTestData.Now, "Available", "Absent", "Absent", "Absent"),
            new("Available", OperatorUiTestData.Now, centerEvidenceId, 1, null, null, []),
            new("Absent"), new("Absent"), new("Absent", ReasonCodes: []), new("Absent"),
            [new(0, centerEvidenceId, Guid.NewGuid(), FrameArtifactRole.Raw, sourceCapture, 41, OperatorUiTestData.Now, OperatorUiTestData.Now, OperatorUiTestData.Now.AddSeconds(2))]));
        var detail = context.Render<TransientDetail>(parameters => parameters.Add(page => page.CandidateId, candidateId));
        detail.WaitForAssertion(() =>
        {
            Assert.AreEqual("Absent", detail.Find(".satellite-assessment strong").TextContent);
            var link = detail.Find(".context-frame a");
            Assert.AreEqual("/gallery/00000000-0000-0000-0000-000000000002", link.GetAttribute("href"));
            StringAssert.Contains(link.TextContent, "Capture #41", StringComparison.Ordinal);
            var text = detail.Find(".transient-detail").TextContent;
            foreach (var forbidden in ForbiddenCandidateClaims.Where(static forbidden => forbidden is not ("ground track" or "impact location")))
            {
                Assert.IsFalse(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
            }
            foreach (var quantity in UnresolvedPhysicalQuantities)
            {
                var label = detail.FindAll(".science-facts dt").Single(element => element.TextContent.Contains(quantity, StringComparison.Ordinal));
                Assert.AreEqual("Requires genuine correlation", label.ParentElement!.QuerySelector("dd")!.TextContent);
            }
        });
    }

    private static TestOperatorUiService Configure(BunitContext context)
    {
        RetainedPreviewImageTestSupport.Configure(context);
        LargeImageViewerTestSupport.Configure(context);
        ProductDetailTestSupport.Configure(context);
        TimeLapsePlayerTestSupport.Configure(context);
        TransientSatelliteReviewTests.ConfigureAbsentReview(context);
        var service = new TestOperatorUiService();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(OperatorUiTestData.Now));
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(Phoenix));
        context.Services.AddSingleton<ICameraAgentNightlyProductUiService>(new TestNightlyProductUiService());
        return service;
    }

    private static TestNightlyProductUiService Nightly(BunitContext context) =>
        (TestNightlyProductUiService)context.Services.GetRequiredService<ICameraAgentNightlyProductUiService>();

    private static CameraAgentProduct Product(Guid artifactId) => new(
        artifactId,
        new string('K', 64),
        Guid.Parse("00000000-0000-0000-0000-000000000001"),
        42,
        "agent-test",
        "combine",
        FrameArtifactRole.Combined,
        "window",
        OperatorUiTestData.Now.AddSeconds(-3),
        OperatorUiTestData.Now.AddSeconds(-3),
        "application/x-hvo-packed-image",
        new string('B', 64),
        4096,
        new CameraAgentGalleryRecipe("rolling-mean", "1.0.0", "build-7", new string('C', 64), new string('D', 64)),
        [new("mean", "v1")],
        null,
        null,
        null,
        "Available",
        null,
        TimeSpan.FromSeconds(3),
        3,
        null,
        null,
        "Live",
        false);

    private sealed class RecordingTransientUiService : ICameraAgentTransientUiService
    {
        public ValueTask<OperatorUiResult<TransientCaptureStageView>> GetCaptureStagesAsync(Guid captureId, CancellationToken cancellationToken)
            => ValueTask.FromResult(OperatorUiResult<TransientCaptureStageView>.Success(new(captureId, [])));

        internal CameraAgentTransientOperatorQuery? LastQuery { get; private set; }
        internal OperatorUiResult<CameraAgentTransientOperatorDetail> Detail { get; set; } =
            OperatorUiResult<CameraAgentTransientOperatorDetail>.Failure(OperatorUiResultKind.NotFound, "The transient candidate was not found.");

        public ValueTask<OperatorUiResult<CameraAgentTransientOperatorPage>> GetPageAsync(CameraAgentTransientOperatorQuery query, CancellationToken cancellationToken)
        {
            LastQuery = query;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentTransientOperatorPage>.Success(new([], null)));
        }

        public ValueTask<OperatorUiResult<CameraAgentTransientOperatorDetail>> GetCandidateAsync(Guid candidateId, CancellationToken cancellationToken)
            => ValueTask.FromResult(Detail);
    }
}
