using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.TimeLapses;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Category = HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure.CalendarDayPreviewFailureCategory;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

/// <summary>
/// Induces each failure #1916 must distinguish on the real Calendar-to-day path, with the same synthetic product,
/// sign-in and assertions as the 1440 × 900 partial acceptance row, and verifies the retained evidence names it
/// without any credential, cookie, antiforgery token, circuit token or free-text browser message. The cases share one
/// host and published product; each signs in through its own browser context and sets its own nightly fault.
/// </summary>
[TestClass]
[TestCategory("Integration")]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Browser acceptance test owns all asynchronous resources.")]
public sealed class DailySummaryCalendarPreviewEvidenceTests
{
    /// <summary>Short enough that an induced failure is quick, long enough that an uninduced step still completes.</summary>
    private const float InducedTimeout = 2_500;

    private const string ScriptErrorSentinel = "PAGE_ERROR_SENTINEL_1916";
    private const string ConsoleSentinel = "CONSOLE_SENTINEL_1916";
    private static readonly string[] ExpectedPageErrorSignals = ["dom:nightly-products-unavailable", "script-error:TypeError"];
    private static readonly InducedNightlyDay NightlyDay = new();

    private static readonly string[] OpaqueSentinels =
    [
        "OPAQUE_QUERYNAME_1916", "OPAQUE_VALUE_1916", "OPAQUE_MONTH_1916",
        "OPAQUE_INTERACTIVE_1916", "OPAQUE_NOTICE_CLASS_1916", "OPAQUE_NOTICE_TITLE_1916", "OPAQUE_NOTICE_MESSAGE_1916",
        "OPAQUE_ATTRIBUTE_1916", "OPAQUE_CLASS_1916", "OPAQUE_STATE_ATTR_1916", "OPAQUE_LABEL_1916", "OPAQUE_TITLE_1916",
        "OPAQUE_ID_1916", "OPAQUE_TEXT_1916", "OPAQUE_LINK_SEGMENT_1916", "OPAQUE_LINK_QUERYNAME_1916", "OPAQUE_IMAGE_SEGMENT_1916",
        "OPAQUE_IMAGE_QUERYNAME_1916", "OPAQUE_ALT_1916", "opaque-element-1916", "OPAQUE_CUSTOM_1916", "OPAQUE_COMMENT_1916",
        "OPAQUE_CELL_CLASS_1916", "OPAQUE_CAL_1916", "OPAQUE_BADGE_TITLE_1916", "OPAQUE_RECONNECT_1916", "OPAQUE_CONSOLE_1916",
        "OPAQUE_ERROR_1916", "OPAQUE_FAILURE_LINE_1916", "OPAQUE_SELECTOR_1916", "OPAQUE_CATEGORY_1916", "OPAQUE_EVENT_1916",
        "OPAQUE_STATE_1916", "OPAQUE_EXCEPTION_1916"
    ];

    /// <summary>A product-shaped day page whose every free value is an opaque sentinel.</summary>
    private static string OpaqueDayPage(string appOrigin, string otherOrigin) => $$"""
        <!DOCTYPE html><html><body>
        <div class="app-frame" data-interactive="OPAQUE_INTERACTIVE_1916"><main><div class="content-container"><div class="day-page">
          <section class="page-state page-state--error OPAQUE_NOTICE_CLASS_1916" role="alert"><div><strong>OPAQUE_NOTICE_TITLE_1916</strong><p>OPAQUE_NOTICE_MESSAGE_1916</p></div></section>
          <ol><li class="calendar-day OPAQUE_CELL_CLASS_1916"><a class="calendar-day__link" href="/archive/day/2026-10-01?calendar=OPAQUE_CAL_1916"><time datetime="2026-10-01">1</time><span class="calendar-products"><i class="partial" data-nightly-state="Partial" title="OPAQUE_BADGE_TITLE_1916">D</i></span></a></li></ol>
          <section class="daily-products" aria-busy="false" data-opaque="OPAQUE_ATTRIBUTE_1916">
            <article class="product-slot OPAQUE_CLASS_1916" data-product-kind="daily summary" data-nightly-state="OPAQUE_STATE_ATTR_1916" aria-label="OPAQUE_LABEL_1916" title="OPAQUE_TITLE_1916" id="OPAQUE_ID_1916">
              <button type="button" class="product-slot__media"><span class="product-slot__failed"><i class="bi bi-image"></i>Preview unavailable</span></button>
              <h3>Daily summary</h3><p>OPAQUE_TEXT_1916</p>
              <a href="{{otherOrigin}}/archive/day/OPAQUE_LINK_SEGMENT_1916?OPAQUE_LINK_QUERYNAME_1916=1">open</a>
              <img src="/api/v1/operations/still-products/OPAQUE_IMAGE_SEGMENT_1916/preview?OPAQUE_IMAGE_QUERYNAME_1916=1" alt="OPAQUE_ALT_1916" style="width:10px;height:10px">
              <opaque-element-1916>OPAQUE_CUSTOM_1916</opaque-element-1916>
              <!-- OPAQUE_COMMENT_1916 -->
            </article>
            <a href="{{appOrigin}}/archive/day/OPAQUE_LINK_SEGMENT_1916?OPAQUE_LINK_QUERYNAME_1916=1">open</a>
            <img src="{{appOrigin}}/api/v1/operations/still-products/OPAQUE_IMAGE_SEGMENT_1916/preview?OPAQUE_IMAGE_QUERYNAME_1916=1" loading="lazy" hidden>
          </section>
        </div></div></main></div>
        <dialog id="components-reconnect-modal" class="components-reconnect-show OPAQUE_RECONNECT_1916"></dialog>
        </body></html>
        """;
    private static IPlaywright? playwright;
    private static IBrowser? browser;
    private static CameraAgentKestrelFixture? host;
    private static ServerLogEvidence? serverLog;
    private static string previewPath = null!;

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static async Task InitializeAsync(TestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            playwright = await Playwright.CreateAsync();
            // Browser absence is a failure here, as in the acceptance rows this evidence serves.
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            serverLog = new ServerLogEvidence();
            // Each test host's reload-on-change configuration watchers outlive it, holding inotify instances until the
            // process exits, and this assembly's Integration selection runs close to the 128-instance per-user limit.
            // One shared host that never reloads its settings keeps these cases within that budget. Its settings file
            // and every other path stay in the fixture's own generated root.
            host = await DailySummaryCalendarScenario.CreateHostAsync(serverLog, services =>
            {
                services.AddScoped<CameraAgentNightlyProductUiService>();
                services.Replace(ServiceDescriptor.Scoped<ICameraAgentNightlyProductUiService>(provider =>
                    NightlyDay.Wrap(provider.GetRequiredService<CameraAgentNightlyProductUiService>())));
            }, reloadConfigurationOnChange: false);
            // The opt-out changes only reloading: the host still reads the fixture's own operator settings file.
            var settingsFile = host.Services.GetRequiredService<OperatorSettingsFile>().FilePath;
            Assert.AreEqual(host.SettingsFilePath, settingsFile);
            StringAssert.StartsWith(settingsFile, Path.GetFullPath(host.Root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            var (product, _) = await DailySummaryCalendarScenario.PublishAsync(host, complete: false);
            previewPath = NightlyProductLinks.Preview(product.ProductId);
        }
        catch
        {
            await CleanupAsync();
            throw;
        }
    }

    [ClassCleanup]
    public static async Task CleanupAsync()
    {
        var (ownedHost, ownedBrowser, ownedPlaywright) = (host, browser, playwright);
        (host, browser, playwright) = (null, null, null);
        try
        {
            if (ownedHost is not null) await ownedHost.DisposeAsync();
        }
        finally
        {
            try
            {
                if (ownedBrowser is not null) await ownedBrowser.DisposeAsync();
            }
            finally
            {
                ownedPlaywright?.Dispose();
            }
        }
    }

    [TestCleanup]
    public void ClearNightlyFault() => NightlyDay.Clear();

    [TestMethod]
    public async Task PartialRunStartupClosesItsContextAndPreservesTheStartupFailure()
    {
        var contextsBefore = browser!.Contexts.ToArray();
        var startupFailure = new InvalidOperationException("induced Calendar setup failure");
        IBrowserContext? opened = null;
        var observedFailure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            InducedRun.StartAsync(TestContext, beforeOpenCalendar: page =>
            {
                opened = page.Context;
                throw startupFailure;
            }));

        Assert.AreSame(startupFailure, observedFailure);
        Assert.IsNotNull(opened, "The fault must occur after the context opens.");
        CollectionAssert.AreEqual(contextsBefore, browser.Contexts.ToArray());
        Assert.DoesNotContain(opened, browser.Contexts);
    }

    [TestMethod]
    public async Task DayLinkWaitsForTheInteractiveCalendar()
    {
        var negotiationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNegotiation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = await InducedRun.StartAsync(TestContext, beforeOpenCalendar: page =>
            page.RouteAsync(url => new Uri(url).AbsolutePath == "/_blazor/negotiate", async route =>
            {
                if (route.Request.Headers.TryGetValue("referer", out var referer) &&
                    new Uri(referer).AbsolutePath == "/archive/calendar")
                {
                    negotiationStarted.TrySetResult();
                    await releaseNegotiation.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
                await route.ContinueAsync();
            }));
        try
        {
            await negotiationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await run.Page.EvaluateAsync("""
                () => document.addEventListener('pointerdown', event => {
                    if (event.target instanceof Element && event.target.closest('.calendar-day__link')) {
                        window.calendarInteractivityAtPress = document.querySelector('.app-frame')?.dataset.interactive;
                    }
                }, true)
                """);

            var report = await run.FailAsync(TimeSpan.FromMilliseconds(300), timeout: 1_000);

            Assert.AreEqual("calendar interactivity", report.FailedStep);
            Assert.AreEqual("/archive/calendar?month=2026-10", report.UrlAtFailure);
            Assert.AreEqual("false", report.AtFailure.Interactive);
            Assert.IsNotNull(report.AtFailure.Markup["calendarCell"]);
            Assert.IsNull(await run.Page.EvaluateAsync<string?>("window.calendarInteractivityAtPress"));

            releaseNegotiation.TrySetResult();
            await DailySummaryCalendarScenario.OpenDailySummaryFromCalendarAsync(run.Page, run.Cell, run.Evidence, "partial", run.PreviewPath);

            Assert.AreEqual("true", await run.Page.EvaluateAsync<string>("window.calendarInteractivityAtPress"));
            await run.AssertRetainedEvidenceAsync(report);
        }
        finally
        {
            releaseNegotiation.TrySetResult();
        }
    }

    [TestMethod]
    public async Task SwallowedDayLinkClickIsRetainedAsLostNavigation()
    {
        await using var run = await InducedRun.StartAsync(TestContext);
        // A capture-phase listener consumes the click before both the browser and Blazor's router see it.
        await run.Page.EvaluateAsync("""
            () => document.addEventListener('click', event => {
                if (event.target instanceof Element && event.target.closest('.calendar-day__link')) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                }
            }, true)
            """);

        var report = await run.FailAsync(TimeSpan.FromSeconds(2));

        CollectionAssert.AreEqual(new[] { Category.LostNavigation }, report.Categories.ToArray());
        Assert.AreEqual("day navigation", report.FailedStep);
        Assert.AreEqual("/archive/calendar", report.UrlAtFailure.Split('?')[0]);
        Assert.AreEqual("/archive/calendar", report.UrlAfterSettle.Split('?')[0]);
        Assert.IsNotNull(report.AtFailure.Markup["calendarCell"], "the selected Calendar cell is retained");
        StringAssert.Contains(report.AtFailure.Markup["calendarCell"]!, "datetime=\"2026-10-01\"", StringComparison.Ordinal);
        StringAssert.Contains(report.AtFailure.Markup["calendarCell"]!, "href=\"/archive/day/2026-10-01", StringComparison.Ordinal);
        Assert.IsNull(report.AtFailure.Markup["dayTile"]);
        Assert.IsEmpty(report.Observation.PreviewRequests, "the preview was never requested");
        Assert.IsTrue(report.Observation.Probe!.Available, "the product image itself is available");
        await run.AssertRetainedEvidenceAsync(report);
    }

    [TestMethod]
    public async Task FailedPreviewResponseIsRetainedAsUnavailableProductImage()
    {
        const string previewBody = "PREVIEW_BODY_SENTINEL_1916";
        await using var run = await InducedRun.StartAsync(TestContext);
        Assert.IsNotNull(await run.Cell.Locator("a.calendar-day__link").GetAttributeAsync("aria-label"));
        Assert.IsNotNull(await run.Cell.Locator(".calendar-products i[data-nightly-state='Partial']").GetAttributeAsync("title"));
        // Only the browser's preview responses fail; the authenticated re-read still reaches the real endpoint.
        await run.Page.RouteAsync(
            url => new Uri(url).AbsolutePath == run.PreviewPath,
            route => route.FulfillAsync(new() { Status = 503, ContentType = "text/plain", Body = previewBody }));

        var report = await run.FailAsync(TimeSpan.FromSeconds(2), run.WaitForPreviewFailureAsync);

        CollectionAssert.AreEqual(new[] { Category.UnavailableProductImage }, report.Categories.ToArray());
        Assert.AreEqual(run.DayPath, report.UrlAtFailure.Split('?')[0]);
        Assert.IsTrue(report.Observation.PreviewFailedMarker);
        Assert.IsNull(report.AtFailure.Markup["calendarCell"], "the Calendar is gone after navigation");
        var calendarCell = report.CalendarCellAtClick;
        Assert.IsNotNull(calendarCell, "the clicked Calendar cell is retained across navigation");
        StringAssert.Contains(calendarCell, "datetime=\"2026-10-01\"", StringComparison.Ordinal);
        StringAssert.Contains(calendarCell, "data-nightly-state=\"Partial\"", StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=", calendarCell, StringComparison.Ordinal, "The pre-click snapshot must omit the link's accessible label.");
        Assert.DoesNotContain("title=", calendarCell, StringComparison.Ordinal, "The pre-click snapshot must omit the badge tooltip.");
        Assert.IsTrue(report.Observation.PreviewRequests.Any(static request =>
            request is { Outcome: "response", Route: "/api/v1/operations/still-products/{expected-product}/preview", Status: 503, ContentType: "text/plain" }));
        Assert.IsEmpty(report.PendingPreviewRoutesAtFailure);
        var probe = report.Observation.Probe;
        Assert.IsNotNull(probe, "the failure report retains the authenticated re-read");
        Assert.IsTrue(probe.Available, "the server still serves the image, so the failure was the browser's response");
        var dayTile = report.AtFailure.Markup["dayTile"];
        Assert.IsNotNull(dayTile, "the day tile is retained at failure");
        StringAssert.Contains(dayTile, "product-slot__failed", StringComparison.Ordinal);
        await run.AssertRetainedEvidenceAsync(report, previewBody);
    }

    [TestMethod]
    public async Task AbortedPreviewRequestIsRetainedAndRemovedFromPendingRoutes()
    {
        await using var run = await InducedRun.StartAsync(TestContext);
        await run.Page.RouteAsync(url => new Uri(url).AbsolutePath == run.PreviewPath, static route => route.AbortAsync("failed"));

        var report = await run.FailAsync(TimeSpan.FromSeconds(2), run.WaitForPreviewFailureAsync);

        CollectionAssert.AreEqual(new[] { Category.UnavailableProductImage }, report.Categories.ToArray());
        var requests = report.Observation.PreviewRequests;
        Assert.IsTrue(requests.Any(request => request is { Outcome: "requested" } && request.Route == report.PreviewRoute));
        Assert.IsTrue(requests.Any(request => request is { Outcome: "failed", Failure: "net::ERR_FAILED" } && request.Route == report.PreviewRoute));
        Assert.IsFalse(requests.Any(static request => request.Outcome == "response"));
        Assert.IsEmpty(report.PendingPreviewRoutesAtFailure);
        Assert.IsTrue(report.Observation.Probe!.Available, "The authenticated re-read still reaches the real image endpoint.");
        await run.AssertRetainedEvidenceAsync(report);
    }

    [TestMethod]
    public async Task PendingPreviewIsRetainedWithoutClaimingTheServerReturnedAnError()
    {
        await using var run = await InducedRun.StartAsync(TestContext);
        // Keep the request paused until the browser context closes.
        await run.Page.RouteAsync(url => new Uri(url).AbsolutePath == run.PreviewPath, static _ => Task.CompletedTask);

        var report = await run.FailAsync(TimeSpan.FromMilliseconds(300));

        Assert.AreEqual(DailySummaryCalendarScenario.PreviewLoadStep, report.FailedStep);
        Assert.IsTrue(report.AtFailure.Image.Visible);
        Assert.AreEqual(0, report.AtFailure.Image.NaturalWidth);
        StringAssert.Contains(report.Summary("file.json"), "image@settle=not loaded within 300 ms", StringComparison.Ordinal);
        Assert.IsNotEmpty(report.Observation.PreviewRequests);
        Assert.IsTrue(report.Observation.PreviewRequests.All(static request => request.Outcome == "requested"));
        CollectionAssert.AreEqual(new[] { report.PreviewRoute }, report.PendingPreviewRoutesAtFailure.ToArray());
        Assert.IsTrue(report.Observation.Probe!.Available);
        CollectionAssert.AreEqual(new[] { Category.Unclassified }, report.Categories.ToArray());
        await run.AssertRetainedEvidenceAsync(report);
    }

    [TestMethod]
    public async Task RedirectedPreviewRetainsTheLoginResponseWithoutCredentials()
    {
        const string authorization = "Bearer PREVIEW_AUTH_SENTINEL_1916";
        const string requestCookie = "PREVIEW_REQUEST_COOKIE_SENTINEL_1916";
        const string responseCookie = "PREVIEW_RESPONSE_COOKIE_SENTINEL_1916";
        const string redirectToken = "PREVIEW_REDIRECT_TOKEN_SENTINEL_1916";
        const string typeParameter = "PREVIEW_CONTENT_TYPE_SENTINEL_1916";
        await using var run = await InducedRun.StartAsync(TestContext);
        await run.Page.SetExtraHTTPHeadersAsync(new Dictionary<string, string> { ["Authorization"] = authorization });
        var origin = new Uri(run.Page.Url).GetLeftPart(UriPartial.Authority);
        await run.Page.Context.AddCookiesAsync([new() { Name = "CalendarProbe", Value = requestCookie, Url = origin, HttpOnly = true }]);
        var requestSecrets = new TaskCompletionSource<(bool Authorization, bool Cookie)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await run.Page.RouteAsync(url => new Uri(url).AbsolutePath == run.PreviewPath, async route =>
        {
            var headers = await route.Request.AllHeadersAsync();
            requestSecrets.TrySetResult((
                headers.TryGetValue("authorization", out var auth) && auth == authorization,
                headers.TryGetValue("cookie", out var cookie) && cookie.Contains(requestCookie, StringComparison.Ordinal)));
            await route.FulfillAsync(new()
            {
                Status = 302,
                ContentType = "text/plain; secret=" + typeParameter,
                Headers = new Dictionary<string, string>
                {
                    ["Location"] = "/Account/Login?ReturnUrl=%2F" + redirectToken,
                    ["Set-Cookie"] = "CalendarProbeReply=" + responseCookie + "; Path=/; HttpOnly"
                }
            });
        });

        var report = await run.FailAsync(TimeSpan.FromSeconds(2), run.WaitForPreviewFailureAsync);

        var sent = await requestSecrets.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(sent.Authorization, "the intercepted preview sent the synthetic Authorization header");
        Assert.IsTrue(sent.Cookie, "the intercepted preview sent the synthetic session cookie");
        Assert.IsTrue((await run.Page.Context.CookiesAsync()).Any(static cookie => cookie.Value == responseCookie));
        Assert.AreEqual("preview image", report.FailedStep);
        CollectionAssert.AreEqual(new[] { Category.UnavailableProductImage }, report.Categories.ToArray());
        var requests = report.Observation.PreviewRequests;
        Assert.IsTrue(requests.Any(static request => request is { Outcome: "redirected", Status: 302, ContentType: "text/plain" }));
        Assert.IsTrue(requests.Any(static request =>
            request is { Outcome: "response", Route: "/Account/Login?[other-query]", Status: 200, ContentType: "text/html" }));
        Assert.IsEmpty(report.PendingPreviewRoutesAtFailure);
        Assert.IsTrue(report.Observation.Probe!.Available, "the direct re-read still reaches the real image endpoint");
        await run.AssertRetainedEvidenceAsync(report, "PREVIEW_AUTH_SENTINEL_1916", requestCookie, responseCookie, redirectToken, typeParameter);
    }

    [TestMethod]
    public async Task NightlyFailureAndScriptErrorAreRetainedAsPageErrors()
    {
        NightlyDay.FailWithUnavailable();
        await using var run = await InducedRun.StartAsync(TestContext);
        await run.Page.EvaluateAsync($$"""
            () => {
                console.error('{{ConsoleSentinel}} password=console-secret');
                setTimeout(() => { throw new TypeError('{{ScriptErrorSentinel}} token=script-secret'); }, 0);
            }
            """);

        var report = await run.FailAsync(TimeSpan.FromSeconds(2), () =>
            run.Page.Locator(".daily-products__note--warning").WaitForAsync(new() { Timeout = 20_000 }));

        CollectionAssert.AreEqual(new[] { Category.PageError }, report.Categories.ToArray());
        CollectionAssert.IsSubsetOf(ExpectedPageErrorSignals, report.Observation.PageErrorSignals.ToArray());
        Assert.IsTrue(report.ConsoleLabels.Any(static label => label.Key == "console:other-error"));
        Assert.IsNull(report.AtFailure.Markup["dayTile"], "the failed nightly read shows no Daily Summary tile");
        await run.AssertRetainedEvidenceAsync(report, ScriptErrorSentinel, ConsoleSentinel, "console-secret", "script-secret");
    }

    [TestMethod]
    public async Task DroppedCircuitIsRetainedAsPageErrorWithCircuitSignals()
    {
        await using var run = await InducedRun.StartAsync(TestContext, dropCircuit: true);
        await run.DropCircuitAsync();

        var report = await run.FailAsync(TimeSpan.FromSeconds(2));

        CollectionAssert.Contains(report.Categories.ToArray(), Category.PageError);
        CollectionAssert.Contains(report.Observation.PageErrorSignals.ToArray(), "dom:reconnect-dialog");
        Assert.IsTrue(report.AtFailure.ReconnectOpen);
        // The modal reconnect dialog leaves the Calendar inert, so the day link click itself cannot land.
        Assert.AreEqual("click day link", report.FailedStep);
        await run.AssertRetainedEvidenceAsync(report, "induced-drop");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "late render")]
    [DataRow(true, DisplayName = "late render with unrelated host warning and error")]
    public async Task LateDayRenderIsRetainedAsTestSynchronization(bool unrelatedHostSignals)
    {
        NightlyDay.Delay(TimeSpan.FromSeconds(4));
        await using var run = await InducedRun.StartAsync(TestContext);
        // Host work unrelated to the page logs a warning and an exception after the click, during the late render.
        var unrelated = host!.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HVO.SkyMonitor.CameraAgent.UnrelatedHostWork");
        Func<Task>? afterClick = null;
        if (unrelatedHostSignals)
        {
            afterClick = () =>
            {
                unrelated.Log(LogLevel.Warning, new EventId(1916, "UnrelatedWarning"), "unrelated warning", null, static (state, _) => state);
                unrelated.Log(LogLevel.Error, new EventId(1917, "UnrelatedError"), "unrelated error",
                    new InvalidOperationException("unrelated host failure"), static (state, _) => state);
                return Task.CompletedTask;
            };
        }

        var report = await run.FailAsync(TimeSpan.FromSeconds(20), afterClick, timeout: 1_000);

        CollectionAssert.AreEqual(new[] { Category.TestSynchronization }, report.Categories.ToArray());
        Assert.IsNotNull(report.Observation.ImageReadyAfterSettleMilliseconds, "the preview appeared after the wait gave up");
        Assert.AreEqual(run.DayPath, report.UrlAfterSettle.Split('?')[0]);
        Assert.IsEmpty(report.Observation.PageErrorSignals);
        if (unrelatedHostSignals)
        {
            // Retained as coarse context, never as a cause.
            Assert.IsTrue(report.ServerLog.Any(static entry => entry.Level == LogLevel.Warning && entry.EventId == 1916));
            Assert.IsTrue(report.ServerLog.Any(static entry => entry.Level == LogLevel.Error && entry.EventId == 1917));
        }
        await run.AssertRetainedEvidenceAsync(report);
    }

    [TestMethod]
    public async Task OpaqueValuesNeverReachRetainedEvidence()
    {
        var directory = Path.Combine(TestContext.ResultsDirectory ?? Path.GetTempPath(),
            "opaque-" + Guid.NewGuid().ToString("N"), CalendarDayPreviewEvidence.EvidenceDirectoryName);
        var attached = new List<string>();
        var lines = new List<string>();
        await using var run = await InducedRun.StartAsync(TestContext, store: new CalendarEvidenceStore(directory, attached.Add, lines.Add));
        var page = run.Page;
        await page.Locator(".app-frame[data-interactive='true']").WaitForAsync();

        // Use a second origin for the test page while keeping any request that bypasses browser routing on the fixture's loopback port.
        var appAddress = host!.BaseAddress;
        var appOrigin = appAddress.GetLeftPart(UriPartial.Authority);
        var otherAddress = new UriBuilder(appAddress) { Host = "localhost" }.Uri;
        var otherOrigin = otherAddress.GetLeftPart(UriPartial.Authority);
        await page.RouteAsync(otherOrigin + "/**", route => route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = OpaqueDayPage(appOrigin, otherOrigin) }));
        await page.RouteAsync(otherOrigin + run.PreviewPath, route => route.FulfillAsync(new() { Status = 503 }));
        await run.Evidence.BeforeDayLinkClickAsync();
        await page.GotoAsync(otherOrigin + run.DayPath + "?OPAQUE_QUERYNAME_1916=OPAQUE_VALUE_1916&month=OPAQUE_MONTH_1916");
        serverLog!.CreateLogger("OPAQUE_CATEGORY_1916").Log(LogLevel.Error, new EventId(7, "OPAQUE_EVENT_1916"), "OPAQUE_STATE_1916",
            new InvalidOperationException("OPAQUE_EXCEPTION_1916"), static (state, _) => state);
        await page.EvaluateAsync("""
            () => {
                console.error('OPAQUE_CONSOLE_1916');
                setTimeout(() => { throw new TypeError('OPAQUE_ERROR_1916'); }, 0);
            }
            """);
        Assert.AreEqual(503, await page.EvaluateAsync<int>("async path => (await fetch(path)).status", run.PreviewPath));

        var failure = new TimeoutException(
            "Timeout 30000ms exceeded.\nCall log:\n  - OPAQUE_FAILURE_LINE_1916 waiting for Locator(\"OPAQUE_SELECTOR_1916\")");
        var settleWindow = TimeSpan.FromMilliseconds(300);
        var report = await run.Evidence.RetainAsync(failure, settleWindow);

        Assert.IsNotNull(report);
        Assert.IsTrue(report.Observation.Probe!.Available, "the authenticated re-read must reach the CameraAgent fixture");
        Assert.IsFalse(report.Observation.OnSelectedDayAtFailure);
        Assert.IsFalse(report.Observation.OnSelectedDayAfterSettle);
        Assert.IsEmpty(report.Observation.PreviewRequests, "the foreign response belongs to a different origin");
        Assert.AreEqual("[other-origin]", report.UrlAtFailure);
        Assert.AreEqual("[other-origin]", report.UrlAfterSettle);
        Assert.HasCount(1, attached);
        Assert.AreEqual(report.EvidencePath, attached[0]);
        await run.AssertRetainedEvidenceAsync(report);
        var retained = await File.ReadAllTextAsync(report.EvidencePath!) + "\n" + string.Join('\n', lines);
        Assert.DoesNotContain(otherAddress.Host, retained, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(appAddress.Host, retained, StringComparison.OrdinalIgnoreCase);
        foreach (var opaque in OpaqueSentinels)
        {
            Assert.DoesNotContain(opaque, retained, StringComparison.Ordinal, "an opaque value reached retained evidence");
        }
        // The cause evidence survives the allowlist.
        CollectionAssert.Contains(report.Categories.ToArray(), Category.LostNavigation);
        CollectionAssert.DoesNotContain(report.Categories.ToArray(), Category.UnavailableProductImage);
        CollectionAssert.Contains(report.Categories.ToArray(), Category.PageError);
        CollectionAssert.Contains(report.Observation.PageErrorSignals.ToArray(), "script-error:TypeError");
        CollectionAssert.Contains(report.Observation.PageErrorSignals.ToArray(), "dom:error-notice");
        Assert.IsTrue(report.ServerLog.Any(static entry => entry.EventId == 7 && entry.Category == "other"));
        Assert.IsTrue(report.AtFailure.PreviewFailedMarker);
        Assert.IsFalse(report.Observation.PreviewFailedMarker);
        Assert.AreEqual("[other-origin]", report.AtFailure.Image.Source);
        Assert.AreEqual("[other-origin]", report.AtFailure.Image.CurrentSource);
        var tileMarkup = report.AtFailure.Markup["dayTile"]!;
        StringAssert.Contains(tileMarkup, "src=\"[other-origin]\"", StringComparison.Ordinal);
        StringAssert.Contains(tileMarkup, "href=\"[other-origin]\"", StringComparison.Ordinal);
        var productsMarkup = report.AtFailure.Markup["dailyProducts"]!;
        StringAssert.Contains(productsMarkup, "href=\"/archive/day/{invalid-date}?[other-query]\"", StringComparison.Ordinal);
        StringAssert.Contains(productsMarkup, "src=\"/api/v1/operations/still-products/{invalid-product}/preview?[other-query]\"", StringComparison.Ordinal);
        StringAssert.Contains(report.AtFailure.Markup["calendarCell"]!, "href=\"[other-origin]\"", StringComparison.Ordinal);
        StringAssert.Contains(tileMarkup, "product-slot__failed", StringComparison.Ordinal);
        StringAssert.Contains(tileMarkup, "Preview unavailable", StringComparison.Ordinal);
        StringAssert.Contains(tileMarkup, "data-product-kind=\"daily summary\"", StringComparison.Ordinal);
        StringAssert.Contains(report.AtFailure.Markup["calendarCell"]!, "data-nightly-state=\"Partial\"", StringComparison.Ordinal);

        const string malformedUrl = "http://[::1";
        await page.Locator("[data-product-kind='daily summary']").EvaluateAsync("""
            (tile, url) => {
                tile.querySelector('img').setAttribute('src', url);
                tile.querySelector('a').setAttribute('href', url);
            }
            """, malformedUrl);

        var malformedReport = await run.Evidence.RetainAsync(failure, settleWindow);

        Assert.IsNotNull(malformedReport);
        Assert.AreEqual("[unparsed]", malformedReport.AtFailure.Image.Source);
        var malformedMarkup = malformedReport.AtFailure.Markup["dayTile"]!;
        StringAssert.Contains(malformedMarkup, "src=\"[unparsed]\"", StringComparison.Ordinal);
        StringAssert.Contains(malformedMarkup, "href=\"[unparsed]\"", StringComparison.Ordinal);
        await run.AssertRetainedEvidenceAsync(malformedReport, malformedUrl);
    }

    [TestMethod]
    [DataRow("sync-stall", DisplayName = "writer that stalls synchronously before returning")]
    [DataRow("async-stall", DisplayName = "writer that stalls asynchronously")]
    [DataRow("late-publish", DisplayName = "write that completes after the deadline")]
    [DataRow("throwing-callback", DisplayName = "writer with a throwing cancellation callback that fails immediately")]
    [DataRow("failing-attach", DisplayName = "published file whose registration fails")]
    [DataRow("stalled-attach", DisplayName = "registration that blocks after the file is published")]
    public async Task UnretainableEvidenceKeepsTheOriginalAssertion(string row)
    {
        var budget = TimeSpan.FromSeconds(3);
        var late = budget + TimeSpan.FromSeconds(3);
        var directory = Path.Combine(TestContext.ResultsDirectory ?? Path.GetTempPath(), "unretainable-" + Guid.NewGuid().ToString("N"));
        var attached = new ConcurrentQueue<string>();
        var writer = row switch
        {
            "sync-stall" => SynchronouslyStalledWriter(late),
            "async-stall" => AsynchronouslyStalledWriter(late),
            "late-publish" => LateWriter(late),
            "throwing-callback" => ThrowingCallbackWriter(),
            _ => null
        };
        Action<string> attach = row switch
        {
            "failing-attach" => _ => throw new IOException("ATTACH_FAULT_1916"),
            "stalled-attach" => path =>
            {
                Thread.Sleep(late);
                attached.Enqueue(path);
            }
            ,
            _ => attached.Enqueue
        };
        var store = new CalendarEvidenceStore(directory, attach, _ => { }, writer);
        var unobserved = new ConcurrentQueue<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> observe = (_, args) =>
        {
            if (args.Exception.ToString().Contains("FAULT_1916", StringComparison.Ordinal)) unobserved.Enqueue(args.Exception);
        };
        TaskScheduler.UnobservedTaskException += observe;
        try
        {
            await using var run = await InducedRun.StartAsync(TestContext, store: store, budget: budget);
            var original = new AssertFailedException("ORIGINAL_ASSERTION_1916");
            var started = Stopwatch.StartNew();

            var thrown = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => DailySummaryCalendarScenario.OpenDailySummaryFromCalendarAsync(
                run.Page, run.Cell, run.Evidence, "partial", run.PreviewPath, InducedTimeout, TimeSpan.FromMilliseconds(300), () => throw original));

            var elapsed = started.Elapsed;
            var attachedAtReturn = attached.Count;
            Assert.AreSame(original, thrown, "the original assertion object is rethrown unchanged");
            Assert.IsLessThan(budget + TimeSpan.FromSeconds(2), elapsed, "the whole evidence attempt is bounded");

            // Let any abandoned work finish, then require that it published, attached and left nothing, and that its
            // faults, including the cancellation callback's, were observed.
            await IgnoreOutcome(run.Evidence.LastRetention!.Operation.WaitAsync(TimeSpan.FromSeconds(30)));
            await Task.Delay(200);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.IsEmpty(unobserved, "an abandoned evidence task left an unobserved fault");
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
            Assert.IsFalse(files.Any(static file => file.EndsWith(".partial", StringComparison.Ordinal)), "no unpublished temporary file remains");
            if (row == "stalled-attach")
            {
                // Registration started before the deadline, so it is reported unconfirmed and may complete late.
                Assert.AreEqual(EvidenceRetentionOutcome.AttachmentUnconfirmed, run.Evidence.LastRetention.Outcome);
                Assert.AreEqual(0, attachedAtReturn);
            }
            else
            {
                Assert.AreEqual(attachedAtReturn, attached.Count, "no attachment starts after the original assertion is rethrown");
            }
            if (row is "failing-attach" or "stalled-attach")
            {
                // Publication was confirmed before the registration; the complete file stays published.
                Assert.IsNotNull(run.Evidence.LastReport);
                Assert.HasCount(1, files);
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(files[0]));
                Assert.AreEqual(CalendarDayPreviewEvidence.Schema, document.RootElement.GetProperty("schema").GetString());
            }
            else
            {
                Assert.IsNull(run.Evidence.LastReport);
                Assert.IsEmpty(attached);
                Assert.IsEmpty(files, "an attempt that was not published within its deadline never publishes");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= observe;
        }
    }

    private static Func<string, string, CancellationToken, Task> SynchronouslyStalledWriter(TimeSpan stall) => (_, _, _) =>
    {
        Thread.Sleep(stall);
        return Task.FromException(new IOException("SYNC_WRITE_FAULT_1916"));
    };

    private static Func<string, string, CancellationToken, Task> AsynchronouslyStalledWriter(TimeSpan stall) => async (_, _, _) =>
    {
        await Task.Delay(stall, CancellationToken.None).ConfigureAwait(false);
        throw new IOException("ASYNC_WRITE_FAULT_1916");
    };

    private static Func<string, string, CancellationToken, Task> LateWriter(TimeSpan delay) => async (path, content, _) =>
    {
        await Task.Delay(delay, CancellationToken.None).ConfigureAwait(false);
        await CalendarEvidenceStore.DurableWriteAsync(path, content, CancellationToken.None).ConfigureAwait(false);
    };

    private static Func<string, string, CancellationToken, Task> ThrowingCallbackWriter() => (_, _, token) =>
    {
        token.Register(static () => throw new InvalidOperationException("CALLBACK_FAULT_1916"));
        return Task.FromException(new IOException("IMMEDIATE_WRITE_FAULT_1916"));
    };

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The abandoned operation's own fault is the subject under test, observed separately.")]
    private static async Task IgnoreOutcome(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Only completion matters here.
        }
    }

    /// <summary>One induced Calendar run: its own browser context and signed-in page, and the secrets to exclude.</summary>
    private sealed class InducedRun : IAsyncDisposable
    {
        private readonly ConcurrentBag<string> circuitTokens = [];
        private IBrowserContext? context;
        private IWebSocketRoute? circuitSocket;
        private volatile bool circuitDropped;

        private InducedRun(string previewPath) => PreviewPath = previewPath;

        internal IPage Page { get; private set; } = null!;
        internal ILocator Cell { get; private set; } = null!;
        internal string PreviewPath { get; }
        internal string DayPath { get; } = "/archive/day/2026-10-01";
        internal CalendarDayPreviewEvidence Evidence { get; private set; } = null!;
        private string? Antiforgery { get; set; }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The browser context is transferred to the run, which disposes it.")]
        internal static async Task<InducedRun> StartAsync(
            TestContext testContext, bool dropCircuit = false, CalendarEvidenceStore? store = null, TimeSpan? budget = null,
            Func<IPage, Task>? beforeOpenCalendar = null)
        {
            Assert.IsNotNull(browser, "the class host and browser were initialized");
            Assert.IsNotNull(host);
            var run = new InducedRun(previewPath);
            var started = false;
            try
            {
                var context = await browser.NewContextAsync(new()
                {
                    BaseURL = host.BaseAddress.ToString(),
                    ViewportSize = new() { Width = 1440, Height = 900 }
                });
                run.context = context;
                run.Page = await context.NewPageAsync();
                run.Page.WebSocket += run.OnWebSocket;
                if (dropCircuit)
                {
                    await run.RouteCircuitAsync();
                }
                run.Antiforgery = await DailySummaryCalendarScenario.SignInAsync(run.Page);
                if (beforeOpenCalendar is not null)
                {
                    await beforeOpenCalendar(run.Page);
                }
                await run.Page.GotoAsync("/archive/calendar?month=2026-10");
                run.Cell = run.Page.Locator(".calendar-day").Filter(new() { Has = run.Page.Locator("time[datetime='2026-10-01']") });
                await run.Cell.Locator(".calendar-products i[data-nightly-state='Partial']").Filter(new() { HasText = "D" }).WaitForAsync();
                run.Evidence = CalendarDayPreviewEvidence.Observe(
                    run.Page, testContext, host.BaseAddress, DailySummaryCalendarScenario.SelectedDay, run.PreviewPath,
                    DailySummaryCalendarScenario.RowLabel(1440, 900, complete: false), serverLog, store, budget);
                started = true;
                return run;
            }
            finally
            {
                if (!started) await run.DisposeAsync();
            }
        }

        /// <summary>Runs the shared Calendar-to-day assertions, which must fail, and returns the evidence they retained.</summary>
        internal async Task<CalendarDayPreviewReport> FailAsync(
            TimeSpan settleWindow, Func<Task>? inducedStateAfterClick = null, float timeout = InducedTimeout)
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => DailySummaryCalendarScenario.OpenDailySummaryFromCalendarAsync(
                Page, Cell, Evidence, "partial", PreviewPath, timeout, settleWindow, inducedStateAfterClick));
            var report = Evidence.LastReport;
            Assert.IsNotNull(report, "the failure retained evidence");
            Assert.IsNotNull(report.EvidencePath);
            return report;
        }

        internal async Task DropCircuitAsync()
        {
            await Page.Locator(".app-frame[data-interactive='true']").WaitForAsync();
            circuitDropped = true;
            await circuitSocket!.CloseAsync(new() { Code = 4000, Reason = "induced-drop" });
            await Page.Locator("#components-reconnect-modal[open]").WaitForAsync(new() { Timeout = 20_000 });
        }

        internal async Task WaitForPreviewFailureAsync()
        {
            var media = Page.Locator("[data-product-kind='daily summary'] .product-slot__media");
            await media.ScrollIntoViewIfNeededAsync(new() { Timeout = 20_000 });
            await media.Locator(".product-slot__failed").WaitForAsync(new() { Timeout = 20_000 });
        }

        /// <summary>Checks the retained file against the report and for every credential and session value the run used.</summary>
        internal async Task AssertRetainedEvidenceAsync(CalendarDayPreviewReport report, params string[] sentinels)
        {
            var json = await File.ReadAllTextAsync(report.EvidencePath!);
            using (var document = JsonDocument.Parse(json))
            {
                var root = document.RootElement;
                Assert.AreEqual(CalendarDayPreviewEvidence.Schema, root.GetProperty("schema").GetString());
                Assert.AreEqual("2026-10-01", root.GetProperty("selectedDay").GetString());
                Assert.AreEqual("/api/v1/operations/still-products/{expected-product}/preview", root.GetProperty("previewRoute").GetString());
                CollectionAssert.AreEqual(
                    report.Categories.Select(static category => category.ToString()).ToArray(),
                    root.GetProperty("categories").EnumerateArray().Select(static value => value.GetString()).ToArray());
                Assert.IsTrue(root.GetProperty("navigation").TryGetProperty("routeAtFailure", out _));
                var preview = root.GetProperty("preview");
                Assert.IsTrue(preview.TryGetProperty("authenticatedReRead", out _));
                CollectionAssert.AreEqual(report.PendingPreviewRoutesAtFailure.ToArray(),
                    preview.GetProperty("pendingRoutesAtFailure").EnumerateArray().Select(static value => value.GetString()).ToArray());
                Assert.IsTrue(root.GetProperty("atFailure").TryGetProperty("markup", out _));
            }
            Assert.AreEqual(CalendarDayPreviewEvidence.EvidenceDirectoryName, Path.GetFileName(Path.GetDirectoryName(report.EvidencePath)));

            var secrets = new List<string>
            {
                CameraAgentKestrelFixture.OwnerPassword,
                CameraAgentKestrelFixture.OwnerEmail,
                "__RequestVerificationToken",
                "CfDJ8",
                "<!--Blazor",
                "Blazor:{"
            };
            secrets.AddRange(sentinels);
            if (Antiforgery is { Length: > 0 } antiforgery) secrets.Add(antiforgery);
            secrets.AddRange((await Page.Context.CookiesAsync()).Select(static cookie => cookie.Value).Where(static value => value.Length >= 8));
            secrets.AddRange(circuitTokens);
            Assert.IsGreaterThan(0, circuitTokens.Count, "the run must have observed a circuit token to prove it is excluded");
            Assert.AreEqual(EvidenceRetentionOutcome.Published, Evidence.LastRetention!.Outcome, "the complete file was registered with the run");
            var output = json + "\n" + report.Summary(Path.GetFileName(report.EvidencePath!));
            foreach (var secret in secrets.Distinct(StringComparer.Ordinal))
            {
                Assert.DoesNotContain(secret, output, StringComparison.Ordinal, "retained evidence must exclude credential and session values");
            }
        }

        private async Task RouteCircuitAsync()
        {
            await Page.RouteWebSocketAsync("**/_blazor*", route =>
            {
                RememberCircuitToken(route.Url);
                if (circuitDropped)
                {
                    _ = route.CloseAsync(new() { Code = 4000, Reason = "induced-drop" });
                    return;
                }
                route.ConnectToServer();
                circuitSocket = route;
            });
            // After the drop, negotiation and the long-polling fallback fail as well, so the circuit stays lost.
            await Page.RouteAsync(
                url => new Uri(url).AbsolutePath.StartsWith("/_blazor", StringComparison.Ordinal),
                route => circuitDropped ? route.AbortAsync("connectionrefused") : route.ContinueAsync());
        }

        private void OnWebSocket(object? sender, IWebSocket socket) => RememberCircuitToken(socket.Url);

        private void RememberCircuitToken(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = pair.Split('=', 2);
                    if (parts.Length == 2 && parts[0] == "id" && parts[1].Length >= 8)
                    {
                        circuitTokens.Add(Uri.UnescapeDataString(parts[1]));
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            var ownedContext = Interlocked.Exchange(ref context, null);
            if (ownedContext is null) return;
            try
            {
                Evidence?.Dispose();
            }
            finally
            {
                try
                {
                    if (Page is not null) Page.WebSocket -= OnWebSocket;
                }
                finally
                {
                    await ownedContext.DisposeAsync();
                }
            }
        }
    }
}

/// <summary>
/// Induces a nightly day-read fault for the selected day while every other nightly read stays real. The fault is read
/// at each call, so one host serves every case; the test class clears it after each case.
/// </summary>
internal sealed class InducedNightlyDay
{
    private Fault current = Fault.None;

    internal void FailWithUnavailable() => Volatile.Write(ref current, new Fault(true, null));

    internal void Delay(TimeSpan delay) => Volatile.Write(ref current, new Fault(false, delay));

    internal void Clear() => Volatile.Write(ref current, Fault.None);

    internal ICameraAgentNightlyProductUiService Wrap(ICameraAgentNightlyProductUiService inner) => new Service(inner, this);

    private sealed record Fault(bool Unavailable, TimeSpan? Delay)
    {
        internal static readonly Fault None = new(false, null);
    }

    private sealed class Service(ICameraAgentNightlyProductUiService inner, InducedNightlyDay owner) : ICameraAgentNightlyProductUiService
    {
        public async ValueTask<OperatorUiResult<CameraAgentNightlyDayView>> GetDayAsync(DateOnly observingDate, CancellationToken cancellationToken)
        {
            var fault = Volatile.Read(ref owner.current);
            if (observingDate == DailySummaryCalendarScenario.SelectedDay && fault.Unavailable)
            {
                return OperatorUiResult<CameraAgentNightlyDayView>.Failure(OperatorUiResultKind.Unavailable, "Induced nightly product failure.");
            }
            if (observingDate == DailySummaryCalendarScenario.SelectedDay && fault.Delay is { } wait)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            return await inner.GetDayAsync(observingDate, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<OperatorUiResult<IReadOnlyList<NightlyProductDateSummary>>> SummarizeAsync(
            DateOnly firstDate, DateOnly lastDate, CancellationToken cancellationToken) =>
            inner.SummarizeAsync(firstDate, lastDate, cancellationToken);

        public ValueTask<OperatorUiResult<NightlyProductPresentation>> GetPresentationAsync(Guid productId, CancellationToken cancellationToken) =>
            inner.GetPresentationAsync(productId, cancellationToken);

        public ValueTask<OperatorUiResult<NightlyProductLibraryPage>> ListLibraryAsync(
            NightlyProductLibraryQuery query, CancellationToken cancellationToken) =>
            inner.ListLibraryAsync(query, cancellationToken);

        public ValueTask<OperatorUiResult<CameraAgentTimeLapsePresentation>> GetTimeLapseAsync(Guid productId, CancellationToken cancellationToken) =>
            inner.GetTimeLapseAsync(productId, cancellationToken);

        public ValueTask<OperatorUiResult<IReadOnlyList<CameraAgentTimeLapseSummary>>> ListTimeLapsesAsync(
            DateOnly? before, CancellationToken cancellationToken) =>
            inner.ListTimeLapsesAsync(before, cancellationToken);

        public ValueTask<OperatorUiResult<CameraAgentTimeLapseLibraryPage>> ListTimeLapseLibraryAsync(
            NightlyProductLibraryQuery query, CancellationToken cancellationToken) =>
            inner.ListTimeLapseLibraryAsync(query, cancellationToken);

        public ValueTask<OperatorUiResult<bool>> RetryTimeLapseAsync(
            Guid jobId, long expectedRevision, Guid requestId, CancellationToken cancellationToken) =>
            inner.RetryTimeLapseAsync(jobId, expectedRevision, requestId, cancellationToken);

        public ValueTask<OperatorUiResult<IReadOnlyList<CameraAgentTimeLapseDateSummary>>> SummarizeTimeLapsesAsync(
            DateOnly firstDate, DateOnly lastDate, CancellationToken cancellationToken) =>
            inner.SummarizeTimeLapsesAsync(firstDate, lastDate, cancellationToken);
    }
}
