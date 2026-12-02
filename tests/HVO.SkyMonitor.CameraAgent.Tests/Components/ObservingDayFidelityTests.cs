using System.Globalization;
using System.Security.Claims;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.TimeLapses;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Video.FFmpeg;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Automation;
using HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class ObservingDayFidelityTests
{
    private static readonly string[] PrimaryKinds = ["star trail", "keogram", "time-lapse"];
    private static readonly ObservingDay Day = NightlyProductFixture.Calendar.Resolve(NightlyDayFixture.Date);

    [TestMethod]
    public void SameDayRetryRecoversAndFailedPreviewRetriesExactlyTheOriginalCapture()
    {
        var capture = Guid.NewGuid();
        var at = Day.StartUtc.AddHours(1);
        var view = EmptyDay() with
        {
            Day = new(Day, 1, 0, at, at, capture, at),
            ExposureInstantsUtc = [at],
            RepresentativeCaptureId = capture
        };
        using var context = Context(view, out var service);
        service.FailNext = true;
        var cut = Render(context);
        cut.Find("[role=alert] button").Click();
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".day-hero__image img")));
        CollectionAssert.AreEqual(new[] { Day.Date, Day.Date }, service.Dates);
        Assert.AreEqual("-1", cut.Find("#day-heading").GetAttribute("tabindex"));
        var hero = cut.Find(".day-hero__image a");
        var destination = new Uri(new Uri("https://example.test"), hero.GetAttribute("href"));
        Assert.AreEqual($"/gallery/{capture:D}", destination.AbsolutePath);
        Assert.AreEqual($"/archive/day/{Day.Date:yyyy-MM-dd}?calendar={Day.CalendarVersion}",
            QueryHelpers.ParseQuery(destination.Query)["returnUrl"].ToString());
        var source = cut.Find(".day-hero__image img").GetAttribute("src");
        cut.Find(".day-hero__image img").TriggerEvent("onerror", EventArgs.Empty);
        var retry = cut.Find("button[aria-label='Retry the representative capture preview']");
        Assert.AreEqual("button", retry.GetAttribute("type"));
        retry.Click();
        cut.WaitForAssertion(() => Assert.AreEqual(source, cut.Find(".day-hero__image img").GetAttribute("src")));
        Assert.IsEmpty(cut.FindAll(".day-hero__retry"));
        Assert.HasCount(2, context.JSInterop.Invocations.Where(call => call.Identifier == "Blazor._internal.domWrapper.focus"));
    }

    [TestMethod]
    public void QualitySamplesAndIncompleteIntegrationStayIndependent()
    {
        var at = Day.StartUtc.AddHours(2);
        var view = EmptyDay() with
        {
            Day = new(Day, 3, 0, at, at.AddHours(2)),
            ExposureInstantsUtc = [at, at.AddHours(1), at.AddHours(2)],
            KnownDurationCount = 2,
            TotalIntegration = TimeSpan.FromSeconds(15),
            QualitySamples = [new(at, true), new(at.AddHours(1), false),
                new(at.AddHours(2), Cloud: new("Available", "Quantified", "Good", 275000, 600000, [], false, null, null, null))],
            QualitySamplesTruncated = true
        };
        using var context = Context(view, out _);
        var cut = Render(context);
        var facts = cut.Find(".day-facts").TextContent;
        StringAssert.Contains(facts, "15s · partial (2 of 3 durations recorded)", StringComparison.Ordinal);
        StringAssert.Contains(facts, "1 of 2 measured for source detection", StringComparison.Ordinal);
        StringAssert.Contains(facts, "27.5% cover", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Partial quality history", StringComparison.Ordinal);
        Assert.HasCount(1, cut.FindAll(".quality-sample--usable"));
        Assert.HasCount(1, cut.FindAll(".quality-sample--cloud"));
    }

    [TestMethod]
    public void CandidateCrossingTheStartHasOneMarkerClippedToTheDayBoundary()
    {
        var crossing = new CameraAgentTransientOperatorCandidate(Guid.NewGuid(), Guid.NewGuid(), "Complete",
            "Validated", "finalized", Day.EndUtc.AddHours(1), Day.EndUtc.AddHours(1), "Available", "Absent", "Absent", "Available")
        {
            ObservationStartedUtc = Day.StartUtc.AddTicks(-1),
            ObservationEndedUtc = Day.StartUtc.AddTicks(1)
        };
        var endsAtStart = crossing with { CandidateId = Guid.NewGuid(), ObservationEndedUtc = Day.StartUtc };
        var startsAtEnd = crossing with { CandidateId = Guid.NewGuid(), ObservationStartedUtc = Day.EndUtc, ObservationEndedUtc = Day.EndUtc };
        using var context = Context(EmptyDay() with { Candidates = [endsAtStart, crossing, startsAtEnd] }, out _);
        var marker = Render(context).FindAll(".timeline-marker").Single();
        Assert.AreEqual("left: 0%", marker.GetAttribute("style"));
        StringAssert.StartsWith(marker.GetAttribute("href"), $"/transients/{crossing.CandidateId:D}?", StringComparison.Ordinal);
        StringAssert.StartsWith(marker.TextContent, "Candidate observed", StringComparison.Ordinal);
    }

    [TestMethod]
    public void UnquantifiedCloudAloneLeavesBothLanesAndTheirLegendUnavailable()
    {
        using var context = Context(EmptyDay() with
        {
            QualitySamples = [new(Day.StartUtc, Cloud: new("Available", "Indeterminate", null, null, null, [], false, null, null, null))]
        }, out _);
        var cut = Render(context);
        Assert.HasCount(2, cut.FindAll(".timeline-track--unavailable"));
        Assert.IsEmpty(cut.FindAll(".quality-sample"));
        StringAssert.Contains(cut.Find(".timeline-key").TextContent, "Cloud/usable intervals: unavailable", StringComparison.Ordinal);
    }

    [TestMethod]
    public void CandidateMediaAssessmentFinalReviewAndCenteredEvidenceCanArriveSeparately()
    {
        var at = Day.StartUtc + Day.Duration / 4;
        var candidate = new CameraAgentTransientOperatorCandidate(Guid.NewGuid(), Guid.NewGuid(), "Complete", "Validated",
            "finalized", Day.EndUtc.AddDays(1), Day.EndUtc.AddDays(1), "Available", "Absent", "Available", "Available")
        { ObservationStartedUtc = at, ObservationEndedUtc = at.AddSeconds(2.14) };
        var second = candidate with
        {
            CandidateId = Guid.NewGuid(),
            EventId = Guid.NewGuid(),
            ObservationStartedUtc = null,
            ObservationEndedUtc = null,
            CreatedUtc = at.AddHours(2)
        };
        var final = new CameraAgentTransientFinalEvidence("Available", "Validated", FirstObservedUtc: at,
            LastObservedUtc: at.AddSeconds(2.14), ReviewCount: 1, LatestReviewDisposition: "Confirmed");
        var detail = new CameraAgentTransientOperatorDetail(candidate, new("Available", at, null, 0, null, null, []),
            new("Available"), new("Absent"), new("Available", Authority: "Authoritative", Classification: "Satellite", ConfidenceMillionths: 600000), final);
        var capture = OperatorUiTestData.Capture();
        var raw = capture.Artifacts[0];
        var source = new CameraAgentTransientOperatorSource(0, Guid.NewGuid(), raw.ArtifactId, raw.Role,
            capture.CaptureId, 1, at, at, at.AddSeconds(2));
        var frame = new CameraAgentEventContextFrame(0, source, new(capture, new(null,
            [new(CameraAgentPresentationStage.Raw, "Raw", CameraAgentPresentationSlotAvailability.Available, "Retained",
                raw.ArtifactId, PreviewUrl: new Uri("/exact-frame", UriKind.Relative))])), null);
        var view = EmptyDay() with
        {
            Day = new(Day, 0, 2, null, null),
            Candidates = [candidate, second],
            EventEvidence = new Dictionary<Guid, CameraAgentEventEvidenceView>
            {
                [candidate.CandidateId] = new(detail, []),
                [second.CandidateId] = new(detail with
                {
                    Candidate = second,
                    AssessmentEvidence = new("Absent"),
                    FinalEvidence = new("Pending"),
                    CenteredEvidence = new("Available", true)
                }, [frame])
            }
        };
        using var context = Context(view, out _);
        var cut = Render(context);
        var rows = cut.FindAll(".candidate-list li");
        StringAssert.Contains(rows[0].TextContent, "Source preview unavailable", StringComparison.Ordinal);
        foreach (var fact in new[] { "Satellite", "60% · local score", "2.14 s", "Confirmed", "Centered evidenceUnavailable" })
            StringAssert.Contains(rows[0].TextContent, fact, StringComparison.Ordinal);
        Assert.AreEqual("/exact-frame", rows[1].QuerySelector("img")!.GetAttribute("src"));
        foreach (var fact in new[] { "Not assessed", "Unmeasured", "Converged", "Recorded reviewsUnavailable" })
            StringAssert.Contains(rows[1].TextContent, fact, StringComparison.Ordinal);
        Assert.AreEqual("left: 25%", cut.FindAll(".timeline-marker")[0].GetAttribute("style"));
        StringAssert.StartsWith(cut.FindAll(".timeline-marker")[1].TextContent, "Candidate recorded", StringComparison.Ordinal);
        Assert.AreEqual(rows[0].QuerySelector("a")!.GetAttribute("href"), cut.FindAll(".timeline-marker")[0].GetAttribute("href"));
        StringAssert.Contains(cut.Find(".day-facts").TextContent, "Reviewed events1 of 1", StringComparison.Ordinal);
    }

    [TestMethod]
    public void ThreePrimarySlotsCarryLineageAndDayFilteredBrowseWithSeparateSummary()
    {
        var occurrence = NightlyDayFixture.Daily(NightlyProductKind.Keogram);
        var product = NightlyDayFixture.Product(occurrence, NightlyProductKind.Keogram, sources: 37);
        using var context = Context(EmptyDay(), out _);
        context.Services.GetRequiredService<TestNightlyProductUiService>().DayHandler = date =>
            OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new(date,
                [NightlyDayFixture.Produced(occurrence, product, candidates: 4, admitted: 3)], [product]), null));
        var cut = Render(context);
        CollectionAssert.AreEqual(PrimaryKinds,
            cut.FindAll(".product-slots > article").Select(slot => slot.GetAttribute("data-product-kind")).ToArray());
        var facts = cut.Find(".product-slots [data-product-kind=keogram] dl").TextContent;
        StringAssert.Contains(facts, "Sources37", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Observation span" + ObservingDayPage.LocalSpan(product.FirstObservationUtc, product.LastObservationUtc, Day.TimeZoneId), StringComparison.Ordinal);
        StringAssert.Contains(facts, "Created" + TimeZoneInfo.ConvertTimeBySystemTimeZoneId(product.CreatedUtc, Day.TimeZoneId)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var summary = cut.Find(".product-slots + .daily-products__summary [data-product-kind='daily summary']");
        Assert.IsNull(summary.Closest("details"));
        var url = new Uri(new Uri("https://example.test"), cut.Find(".daily-products header a").GetAttribute("href"));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.AreEqual(Day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), query["day"].ToString());
        Assert.AreEqual(ArchiveCalendarPage.DayUrl(Day), query["returnUrl"].ToString());
    }

    [TestMethod]
    public void RetainedDailyVideoKeepsItsSegmentsSpanAndPartialCoverageDuringANewerJob()
    {
        var occurrence = NightlyDayFixture.Daily(NightlyProductKind.Keogram);
        var window = occurrence.SourceWindow!;
        var first = window.StartUtc.AddMinutes(10);
        var last = first.AddMinutes(2);
        var sha = new string('A', 64);
        var timeline = TimeLapseTimelinePlanner.Create(window.StartUtc, window.StartUtc.AddHours(1),
            [new(Guid.NewGuid(), sha, first, TimeSpan.FromSeconds(2)), new(Guid.NewGuid(), sha, last, TimeSpan.FromSeconds(3))]);
        var media = new TimeLapseMediaProof(640, 480, 1000000, sha, [new(0, 0, 1000000, sha)]);
        var encoding = new TimeLapseEncodingEvidence(FFmpegTimeLapseEncoder.ProfileVersion, TimeLapseEncoderProfile.Software,
            new(true, null, "6.1.1", sha, sha), sha, sha, new Dictionary<int, string> { [0] = sha }, sha, 1024, media);
        var hour = new CameraAgentTimeLapseProduct(Guid.NewGuid(), sha, Guid.NewGuid(), Day.Date, window.ReportingPeriod.IdentitySha256,
            window.IdentitySha256, timeline.StartUtc, timeline.EndUtc, false, sha, timeline, [], [],
            new Dictionary<string, int>(), encoding, timeline.EndUtc);
        var daily = hour with
        {
            ProductId = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            IsDaily = true,
            EndUtc = window.EndUtc,
            Timeline = null,
            CreatedUtc = window.EndUtc.AddMinutes(5),
            SegmentProductIds = [hour.ProductId],
            HasGaps = true
        };
        var job = new CameraAgentTimeLapseJob(daily.JobId, occurrence, window, null,
            new TimeLapseOptions().Freeze(NightlyProductFixture.Configuration()), CameraAgentTimeLapseState.Produced,
            daily.CreatedUtc, null, daily.ProductId);
        var nextJob = job with
        {
            JobId = Guid.NewGuid(),
            State = CameraAgentTimeLapseState.Queued,
            UpdatedUtc = daily.CreatedUtc.AddMinutes(2),
            ProductId = null
        };
        using var context = Context(EmptyDay(), out _);
        context.Services.GetRequiredService<TestNightlyProductUiService>().DayHandler = date =>
            OperatorUiResult<CameraAgentNightlyDayView>.Success(new(new(date, [], []), null)
            {
                TimeLapses = new(date, [job, nextJob], [hour, daily])
            });
        var cut = Render(context);
        var card = cut.Find(".product-slots [data-product-kind=time-lapse]");
        StringAssert.Contains(card.TextContent, "Latest daily job: Queued", StringComparison.Ordinal);
        StringAssert.Contains(card.TextContent, "Showing the latest retained daily video", StringComparison.Ordinal);
        StringAssert.Contains(card.TextContent, "Partial coverage", StringComparison.Ordinal);
        StringAssert.Contains(card.TextContent, "2 displayed images · 1 segment product", StringComparison.Ordinal);
        StringAssert.Contains(card.TextContent, ObservingDayPage.LocalSpan(first, last.AddSeconds(3), Day.TimeZoneId), StringComparison.Ordinal);
        Assert.AreEqual(ArchiveCalendarPage.WithDayReturn(TimeLapseLinks.Detail(daily.ProductId), Day), card.QuerySelector("a")!.GetAttribute("href"));
        Assert.HasCount(3, cut.FindAll(".product-slots > article"));
    }

    [TestMethod]
    public void MissingDurationsAndUnmeasuredSkyNeverBecomeAZeroMeasurement()
    {
        var view = EmptyDay() with
        {
            Day = new(Day, 1, 0, Day.StartUtc, Day.StartUtc),
            ExposureInstantsUtc = [Day.StartUtc],
            KnownDurationCount = 0
        };
        using var context = Context(view, out _);
        var cut = Render(context);
        var facts = cut.Find(".day-facts").TextContent;
        StringAssert.Contains(facts, "Total integrationUnavailable", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Usable capturesUnmeasured", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Cloud qualityNot assessed", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".quality-sample"));
    }

    [TestMethod]
    public void AutomationRowsPreferFrozenNamesThenMatchingRevisionsAndFinallyTheId()
    {
        var occurrence = NightlyDayFixture.Daily(NightlyProductKind.StarTrail);
        var def = occurrence.Definition;
        var run = new LocalAutomationRun(1, def.DefinitionId, occurrence.RunKey, occurrence.RevisionSha256,
            def.TriggerKind, Day.StartUtc, null, null, LocalAutomationRunOutcome.Succeeded, "", null);
        var current = new LocalAutomationDefinitionState(def with { Name = "Renamed today" }, 2, "new", Day.EndUtc,
            "operator", null, null, null, null, [new(1, run.RevisionSha256, def, false, Day.StartUtc, "operator", null)]);
        var state = LocalAutomationOperatorState.Empty with { Definitions = [current] };
        var runs = new[] { run with { Occurrence = occurrence }, run with { Sequence = 2 }, run with { Sequence = 3, RevisionSha256 = "lost" } };
        var view = EmptyDay() with
        {
            AutomationRuns = runs,
            AutomationNames = runs.ToDictionary(r => r.Sequence,
            r => CameraAgentObservingDayUiService.HistoricalName(r, state))
        };
        using var context = Context(view, out _);
        var cut = Render(context);
        CollectionAssert.AreEqual(new[] { def.Name, def.Name, def.DefinitionId },
            cut.FindAll(".automation-run strong").Select(label => label.TextContent).ToArray());
    }

    [TestMethod]
    public async Task ReopenedAutomationStoreReturnsTheScheduledDaysRunsUnderTheirOriginalName()
    {
        using var fixture = new AutomationWizardFixture();
        var request = AutomationWizardFixture.Request("nightly-archive") with { Name = "Original nightly job" };
        var token = CancellationToken.None;
        var saved = await fixture.Store.SaveAsync(request, token).ConfigureAwait(false);
        Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Status);
        var entry = (await fixture.Store.GetRunnerViewAsync(token).ConfigureAwait(false)).Single();
        var day = ObservingDayCalendar.Create("UTC").SelectVersion(ObservingDayCalendar.LegacyNoonVersion).Resolve(Day.Date);
        foreach (var scheduled in new[] { day.StartUtc.AddMilliseconds(-1), day.StartUtc, day.EndUtc.AddMilliseconds(-1), day.EndUtc })
        {
            await fixture.Store.RecordTerminalRunAsync(entry, scheduled.ToString("O", CultureInfo.InvariantCulture),
                scheduled, LocalAutomationRunOutcome.Skipped, "Recorded outcome", null, token).ConfigureAwait(false);
        }
        var renamed = await fixture.Store.SaveAsync(request with
        {
            Name = "Later name",
            ExpectedVersion = entry.Version,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, token).ConfigureAwait(false);
        Assert.AreEqual(LocalAutomationCommandStatus.Applied, renamed.Status);
        await fixture.RestartAsync().ConfigureAwait(false);

        var archive = new Mock<ICameraAgentArchive>();
        archive.Setup(store => store.GetObservingDayAsync(day.Date, day.CalendarVersion, token))
            .ReturnsAsync(new CameraAgentObservingDayDetail(new(day, 0, 0, null, null), [], TimeSpan.Zero));
        archive.Setup(store => store.GetCalendarAsync(It.IsAny<CameraAgentGalleryCalendarQuery>(), token))
            .ReturnsAsync(new CameraAgentGalleryCalendar(day.TimeZoneId, false, [], day.CalendarVersion));
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(provider => provider.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(service => service.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsReadV1))
            .ReturnsAsync(AuthorizationResult.Success());
        var transients = new Mock<ICameraAgentTransientOperatorProjection>();
        transients.Setup(store => store.GetPageAsync(It.IsAny<CameraAgentTransientOperatorQuery>(), token))
            .ReturnsAsync(new CameraAgentTransientOperatorPage([], null));
        using var schedule = new CaptureScheduleRuntimeCoordinator(null!, null!, null!, null!, null!, TimeProvider.System);
        var service = new CameraAgentObservingDayUiService(authentication.Object, authorization.Object, archive.Object,
            transients.Object, fixture.Store, schedule, NullLogger<CameraAgentObservingDayUiService>.Instance,
            Mock.Of<ICameraAgentEventEvidenceUiService>());
        var read = await service.GetAsync(day.Date, day.CalendarVersion, token).ConfigureAwait(false);
        Assert.IsNotNull(read.Value);
        CollectionAssert.AreEqual(new[] { day.StartUtc, day.EndUtc.AddMilliseconds(-1) },
            read.Value.AutomationRuns.Select(run => run.ScheduledForUtc).ToArray());
        Assert.IsTrue(read.Value.AutomationRuns.All(run => read.Value.AutomationNames[run.Sequence] == request.Name));
    }

    private static CameraAgentObservingDayView EmptyDay() => new(new(Day, 0, 0, null, null), [], TimeSpan.Zero, null, [], false, [], null, null, null);

    private static BunitContext Context(CameraAgentObservingDayView view, out DayService service)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        RetainedPreviewImageTestSupport.Configure(context);
        service = new(view);
        context.Services.AddSingleton<ICameraAgentObservingDayUiService>(service);
        var nightly = new TestNightlyProductUiService();
        context.Services.AddSingleton(nightly);
        context.Services.AddSingleton<ICameraAgentNightlyProductUiService>(nightly);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(Day.EndUtc));
        return context;
    }

    private static IRenderedComponent<ObservingDayPage> Render(BunitContext context)
    {
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(ArchiveCalendarPage.DayUrl(Day));
        return context.Render<ObservingDayPage>(parameters => parameters.Add(page => page.DateText,
            Day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }

    private sealed class DayService(CameraAgentObservingDayView view) : ICameraAgentObservingDayUiService
    {
        public bool FailNext { get; set; }
        public List<DateOnly> Dates { get; } = [];

        public ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly date, CancellationToken token)
        {
            Dates.Add(date);
            var result = FailNext ? OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable, "Read failed")
                : OperatorUiResult<CameraAgentObservingDayView>.Success(view);
            FailNext = false;
            return ValueTask.FromResult(result);
        }
    }
}
