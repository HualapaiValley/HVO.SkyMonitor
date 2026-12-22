using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Calibration;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.Imaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

[TestClass]
[TestCategory("Manual")]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Configured async disposal would hide the strongly typed browser and host fixtures used throughout each acceptance scope.")]
public sealed partial class CameraAgentBrowserAcceptanceTests
{
    private const float DefaultTimeoutMilliseconds = 45_000;
    private const string OwnerRecoveryAttestationPurpose = "HVO.SkyMonitor.CameraAgent.OwnerRecovery.Attestation.v1";
    private static readonly ViewportSize[] ResponsiveViewports =
    [
        new() { Width = 1440, Height = 900 },
        new() { Width = 820, Height = 1180 },
        new() { Width = 390, Height = 844 },
        new() { Width = 844, Height = 390 },
        new() { Width = 320, Height = 700 }
    ];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ErrorPagePreservesDiagnosticsAndOffersWorkingNavigationAsync(bool javaScriptEnabled)
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            JavaScriptEnabled = javaScriptEnabled
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);

        await page.GotoAsync("/Error?correlationId=browser-recovery-1223").ConfigureAwait(false);

        await page.Locator(".error-page").WaitForAsync().ConfigureAwait(false);
        Assert.Contains("browser-recovery-1223", await page.Locator(".error-page__meta").InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);
        Assert.AreEqual("false", await page.Locator(".app-frame").GetAttributeAsync("data-interactive").ConfigureAwait(false));
        Assert.AreEqual(0, await page.Locator(".error-page button").CountAsync().ConfigureAwait(false));
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            Assert.IsTrue(await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth <= innerWidth + 1").ConfigureAwait(false),
                $"Error page overflows horizontally at {width}px.");
        }
        await page.GetByRole(AriaRole.Link, new() { Name = "Return home", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath != "/Error").ConfigureAwait(false);
        await page.Locator(".error-page").WaitForAsync(new() { State = WaitForSelectorState.Detached }).ConfigureAwait(false);
        Assert.AreEqual(0, await page.Locator(".error-page").CountAsync().ConfigureAwait(false));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task InteractivePageFailureCanRetryAndNavigateAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(services =>
            services.AddScoped<IComponentActivator>(provider => new RecoveryTestComponentActivator(provider))).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var trigger = page.GetByRole(AriaRole.Button, new() { Name = "Trigger test page failure", Exact = true });

        await trigger.ClickAsync().ConfigureAwait(false);
        await page.Locator(".error-display").WaitForAsync().ConfigureAwait(false);
        Assert.IsFalse((await page.Locator(".error-display").InnerTextAsync().ConfigureAwait(false))
            .Contains("private-error-sentinel", StringComparison.Ordinal));
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            Assert.IsTrue(await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth <= innerWidth + 1").ConfigureAwait(false),
                $"Error recovery overflows horizontally at {width}px.");
        }
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Try again", Exact = true }).ClickAsync().ConfigureAwait(false);
        await trigger.WaitForAsync().ConfigureAwait(false);
        await trigger.ClickAsync().ConfigureAwait(false);
        await page.Locator(".error-display").WaitForAsync().ConfigureAwait(false);
        await page.Locator(".app-frame nav a[href='/operations']").First.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync("**/operations").ConfigureAwait(false);
        await page.Locator(".operations-layout").WaitForAsync().ConfigureAwait(false);
        Assert.AreEqual(0, await page.Locator(".error-display").CountAsync().ConfigureAwait(false));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    // Inject a page event failure or a navigation render failure only in this disposable fixture.
    // The real router, render-mode boundaries, layouts and authentication remain in use.
    private sealed class RecoveryTestComponentActivator(IServiceProvider services, bool failNavigation = false) : IComponentActivator
    {
        public IComponent CreateInstance(Type componentType) =>
            failNavigation && componentType == typeof(HVO.SkyMonitor.CameraAgent.Components.Layout.MainLayoutNavigation)
                ? new RecoveryTestRenderFailure()
                : componentType == typeof(HVO.SkyMonitor.CameraAgent.Components.Pages.CurrentSkyPage)
                ? new RecoveryTestPage()
                : (IComponent)ActivatorUtilities.CreateInstance(services, componentType);
    }

    [TestMethod]
    public async Task StaticShellFailureRetainsOuterRecoveryLinksAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(services =>
            services.AddScoped<IComponentActivator>(provider => new RecoveryTestComponentActivator(provider, failNavigation: true))).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            JavaScriptEnabled = false
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);

        await page.GotoAsync("/Error").ConfigureAwait(false);

        await page.Locator(".error-display").WaitForAsync().ConfigureAwait(false);
        Assert.IsFalse((await page.Locator(".error-display").InnerTextAsync().ConfigureAwait(false))
            .Contains("private-error-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(0, await page.Locator(".error-display button").CountAsync().ConfigureAwait(false));
        Assert.AreEqual("false", await page.GetByRole(AriaRole.Link, new() { Name = "Reload page", Exact = true })
            .GetAttributeAsync("data-enhance-nav").ConfigureAwait(false));
        Assert.AreEqual("/", await page.GetByRole(AriaRole.Link, new() { Name = "Return home", Exact = true })
            .GetAttributeAsync("href").ConfigureAwait(false));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private sealed class RecoveryTestRenderFailure : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
            throw new InvalidOperationException("private-error-sentinel");
    }

    private sealed class RecoveryTestPage : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "onclick", EventCallback.Factory.Create(this, Fail));
            builder.AddContent(2, "Trigger test page failure");
            builder.CloseElement();
        }

        private static void Fail() => throw new InvalidOperationException("private-error-sentinel");
    }

    [TestMethod]
    public async Task SiteTimeInputsAndFooterIgnoreBrowserZoneAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(services =>
            services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(
                ObservingDayCalendar.Create("Asia/Kolkata")))).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            TimezoneId = "America/Los_Angeles",
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await page.GotoAsync("/gallery?from=2026-07-23T20%3A00%3A00.1234567Z").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        Assert.AreEqual("2026-07-24T01:30:00.123", await page.Locator("#galleryFrom").InputValueAsync().ConfigureAwait(false));
        Assert.Contains("Asia/Kolkata", await page.Locator("label:has(#galleryFrom)").InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);
        var footer = page.Locator(".global-footer time");
        Assert.Contains("+05:30 (Asia/Kolkata)", await footer.InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);
        Assert.IsTrue((await footer.GetAttributeAsync("datetime").ConfigureAwait(false))!.EndsWith("+00:00", StringComparison.Ordinal));
        await page.Locator("#gallerySearch").FillAsync("updated filter").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => new URL(location.href).searchParams.get('from') === '2026-07-23T20:00:00.1234567+00:00'").ConfigureAwait(false);
        await page.Locator("#galleryFrom").FillAsync("2026-07-24T02:30").ConfigureAwait(false);
        await page.Locator("#galleryTo").FillAsync("2026-07-24T04:30").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => new URL(location.href).searchParams.get('from') === '2026-07-23T21:00:00.0000000+00:00'").ConfigureAwait(false);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(page.Url).Query);
        Assert.AreEqual("2026-07-23T23:00:00.0000000+00:00", query["to"].ToString());
        var output = Path.Combine(TestContext.TestRunDirectory!, "issue-1053");
        Directory.CreateDirectory(output);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            Assert.IsFalse(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false));
            var screenshot = Path.Combine(output, $"site-clock-{width}.png");
            await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true }).ConfigureAwait(false);
            TestContext.AddResultFile(screenshot);
        }
        // Render the real diagram with the host's site calendar and its actual stylesheets.
        // A browser layout check catches fixed-card overflow that markup tests cannot detect.
        var stylesheets = await page.Locator("link[rel=stylesheet]").EvaluateAllAsync<string[]>(
            "links => links.map(link => link.href)").ConfigureAwait(false);
        await using var renderingScope = host.Services.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(renderingScope.ServiceProvider, host.Services.GetRequiredService<ILoggerFactory>());
        var diagram = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ExecutionRunDiagram>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(ExecutionRunDiagram.Nodes)] = Array.Empty<HVO.SkyMonitor.CameraAgent.Services.CameraAgentProcessingNodeView>(),
                    [nameof(ExecutionRunDiagram.TransientEnabled)] = true,
                    [nameof(ExecutionRunDiagram.TransientEvents)] = new TransientStageEvent[]
                    {
                        new("frame-staged", null, "pending", "recorded", new DateTimeOffset(2026, 7, 23, 20, 0, 0, TimeSpan.Zero))
                    }
                })).ConfigureAwait(false);
            return rendered.ToHtmlString();
        }).ConfigureAwait(false);
        var links = string.Join(string.Empty, stylesheets.Select(static href =>
            $"<link rel=\"stylesheet\" href=\"{System.Net.WebUtility.HtmlEncode(href)}\">"));
        await page.SetContentAsync($"<!doctype html><html data-theme=\"hvo-dark\"><head>{links}</head><body data-theme=\"hvo-dark\">{diagram}</body></html>").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => getComputedStyle(document.querySelector('.graph-node')).width === '204px'").ConfigureAwait(false);
        var recorded = page.Locator(".run-diagram__transient-node time");
        Assert.AreEqual("01:30:00 +05:30", await recorded.InnerTextAsync().ConfigureAwait(false));
        Assert.Contains("24 Jul 2026 01:30:00 +05:30 (Asia/Kolkata)", (await recorded.GetAttributeAsync("title").ConfigureAwait(false))!, StringComparison.Ordinal);
        Assert.IsTrue(await page.EvaluateAsync<bool>("""
            () => {
                const node = document.querySelector('.run-diagram__transient-node');
                const bounds = node.getBoundingClientRect();
                return [...node.querySelectorAll('.node-title strong, .node-title small, time, .requirement')].every(element => {
                    const box = element.getBoundingClientRect();
                    return element.scrollWidth <= element.clientWidth + 1 && box.left >= bounds.left &&
                        box.right <= bounds.right && box.top >= bounds.top && box.bottom <= bounds.bottom;
                });
            }
            """).ConfigureAwait(false), "The site clock, stage title, state and badge must fit their 204px card.");
        var diagramScreenshot = Path.Combine(output, "site-clock-diagram.png");
        await page.ScreenshotAsync(new() { Path = diagramScreenshot, FullPage = true }).ConfigureAwait(false);
        TestContext.AddResultFile(diagramScreenshot);
    }

    [TestMethod]
    public async Task OperationsOverviewIsReadableAtDesktopAndNarrowWidthsAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        var output = Path.Combine(AppContext.BaseDirectory, "TestResults", "issue-992");
        Directory.CreateDirectory(output);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            await page.GotoAsync("/operations").ConfigureAwait(false);
            await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Operations", Level = 1, Exact = true }))
                .ConfigureAwait(false);
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Durable work lanes" }))
                .ConfigureAwait(false);
            await page.Locator(".ops-config-card").First.WaitForAsync().ConfigureAwait(false);
            Assert.AreEqual(4, await page.Locator(".ops-config-card").CountAsync().ConfigureAwait(false));
            await Assertions.Expect(page.Locator(".ops-lane")).ToHaveCountAsync(3).ConfigureAwait(false);
            Assert.IsFalse(await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1")
                .ConfigureAwait(false), $"Horizontal overflow at {width}px.");
            Assert.IsTrue(await page.EvaluateAsync<bool>("""
                () => [...document.querySelectorAll('.operations-content a, .operations-content button')]
                    .filter(element => element.getClientRects().length)
                    .every(element => {
                        const bounds = element.getBoundingClientRect();
                        return bounds.left >= -1 && bounds.right <= document.documentElement.clientWidth + 1;
                    })
                """).ConfigureAwait(false), $"An Operations control is clipped at {width}px.");
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"operations-{width}.png") })
                .ConfigureAwait(false);
            if (width == 1440)
            {
                await page.WaitForTimeoutAsync(5500).ConfigureAwait(false);
                Assert.AreEqual(4, await page.Locator(".ops-config-card").CountAsync().ConfigureAwait(false),
                    "Automatic refresh must keep the active configuration on screen.");
            }
            await page.EvaluateAsync("() => window.scrollTo(0, 0)").ConfigureAwait(false);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"operations-full-{width}.png"), FullPage = true })
                .ConfigureAwait(false);
            if (width == 1440) continue;
            var toggle = page.Locator("button[aria-controls='operations-sections']");
            await toggle.ClickAsync().ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.querySelector('#operations-sections')?.matches(':modal') === true")
                .ConfigureAwait(false);
            await AssertNavigationModalAsync(page, "operations-sections").ConfigureAwait(false);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"operations-drawer-{width}.png") })
                .ConfigureAwait(false);
            await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
            await WaitForFocusAsync(page, toggle).ConfigureAwait(false);
        }
        // Focus idles until the operator starts it: nothing is measured and no preview is shown before Start.
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            await page.GotoAsync("/operations/focus").ConfigureAwait(false);
            await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Focus", Level = 1, Exact = true }))
                .ConfigureAwait(false);
            Assert.AreEqual("page", await page.Locator("nav.operations-navigation a[href='/operations/focus']")
                .GetAttributeAsync("aria-current").ConfigureAwait(false));
            await page.WaitForFunctionAsync(
                "() => document.querySelector('#focus-start')?.disabled === false && document.querySelector('#focus-start').textContent.trim() === 'Start focus session'")
                .ConfigureAwait(false);
            Assert.IsTrue(await page.Locator("#focus-sample").IsDisabledAsync().ConfigureAwait(false));
            Assert.AreEqual(0, await page.Locator(".operations-content img").CountAsync().ConfigureAwait(false));
            await AssertFocusFitsAsync(page, width).ConfigureAwait(false);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"focus-{width}.png"), FullPage = true })
                .ConfigureAwait(false);
        }
        // A real VirtualSky loop: start, measure the tracked star, reject an invalid setting, adjust the simulated
        // position, end, save and export the verified record.
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        Assert.AreEqual("1.000s", await page.Locator("#focus-exposure").InputValueAsync().ConfigureAwait(false));
        await page.Locator("#focus-start").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('#focus-start')?.textContent.trim() === 'End session'")
            .ConfigureAwait(false);
        // The 160x120 fixture frame barely contains the 48 px background annulus, so whether the automatically chosen star
        // measures depends on where the render instant puts it. Either way the sample must say what it is: a width, or
        // its explicit reason with no width. Measured evidence on a full-size frame is the native preview's.
        await VisibleAsync(page.Locator("#focus-sample-detail")).ConfigureAwait(false);
        var metric = (await page.Locator("#focus-metric").TextContentAsync().ConfigureAwait(false))!.Trim();
        if (await page.Locator("#focus-sample-detail.invalid").CountAsync().ConfigureAwait(false) == 0)
        {
            StringAssert.EndsWith(metric, "px", StringComparison.Ordinal);
        }
        else
        {
            StringAssert.Contains(metric, "not measured", StringComparison.Ordinal);
            Assert.IsGreaterThan(0, (await page.Locator("#focus-sample-detail").TextContentAsync().ConfigureAwait(false))!.Length);
            // No selected target means no star crop. The real overview remains available for choosing another field.
            if (await page.Locator(".focus-viewer img").CountAsync().ConfigureAwait(false) == 0)
            {
                await page.Locator("#focus-select-region").ClickAsync().ConfigureAwait(false);
            }
        }
        await VisibleAsync(page.Locator(".focus-viewer img").First).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".focus-simulated")).ConfigureAwait(false);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            await AssertFocusFitsAsync(page, width).ConfigureAwait(false);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"focus-measured-{width}.png"), FullPage = true })
                .ConfigureAwait(false);
        }
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        await page.Locator("#focus-exposure").FillAsync("soon").ConfigureAwait(false);
        await page.Locator("#focus-sample").ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#focus-settings-error[role='alert']")).ConfigureAwait(false);
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "focus-error-1440.png"), FullPage = true })
            .ConfigureAwait(false);
        await page.Locator("#focus-exposure").FillAsync("1s").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Move simulated focus 50 steps out" }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "() => [...document.querySelectorAll('.focus-samples-table tbody tr')].some(row => row.textContent.includes('position 250'))")
            .ConfigureAwait(false);
        await page.Locator("#focus-start").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('#focus-start')?.textContent.trim() === 'Save session result'")
            .ConfigureAwait(false);
        await page.Locator("#focus-start").ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("a#focus-export")).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".focus-history-table .state-chip.success")).ConfigureAwait(false);
        var export = await context.APIRequest.GetAsync(
            (await page.Locator("a#focus-export").GetAttributeAsync("href").ConfigureAwait(false))!).ConfigureAwait(false);
        Assert.AreEqual(200, export.Status);
        var exported = await export.BodyAsync().ConfigureAwait(false);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(exported)), export.Headers["x-artifact-sha256"]);
        StringAssert.Contains(Encoding.UTF8.GetString(exported), "hvo.cameraagent.manual-focus-session.v1", StringComparison.Ordinal);
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "focus-saved-1440.png"), FullPage = true })
            .ConfigureAwait(false);
        // On a phone the drawer reaches Focus by keyboard and closes on arrival.
        await page.SetViewportSizeAsync(320, 844).ConfigureAwait(false);
        await page.GotoAsync("/operations").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator("button[aria-controls='operations-sections']").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('#operations-sections')?.matches(':modal') === true")
            .ConfigureAwait(false);
        await page.Locator("#operations-sections a[href='/operations/focus']").FocusAsync().ConfigureAwait(false);
        await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Focus", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('#operations-sections')?.matches(':modal') === false")
            .ConfigureAwait(false);
        await page.GotoAsync("/operations/control").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "System control", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await VisibleAsync(page.Locator("section[aria-labelledby='control-receipts-heading']")).ConfigureAwait(false);
        await page.GotoAsync("/operations").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Operations", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task FirstOwnerLoginRequiresPasswordReplacementAndRevokesStaleSessionAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(
            requireOwnerPasswordReplacement: true).ConfigureAwait(false);
        using (var installerVerification = await host.CreateOwnerClientAsync().ConfigureAwait(false))
        using (var initialStatus = await installerVerification.GetAsync(
            new Uri("/api/internal/owner-bootstrap/status", UriKind.Relative)).ConfigureAwait(false))
        {
            Assert.AreEqual(System.Net.HttpStatusCode.OK, initialStatus.StatusCode);
            StringAssert.Contains(
                await initialStatus.Content.ReadAsStringAsync().ConfigureAwait(false),
                OwnerBootstrapStates.TemporaryPassword,
                StringComparison.Ordinal);
        }
        await host.RestartWithoutPasswordAuthorityAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var replacingContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        await using var staleContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var replacingPage = await replacingContext.NewPageAsync().ConfigureAwait(false);
        var stalePage = await staleContext.NewPageAsync().ConfigureAwait(false);

        await LoginAsync(replacingPage, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await LoginAsync(stalePage, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await replacingPage.WaitForURLAsync(
            url => url.Contains("/Account/ReplaceTemporaryPassword", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        await stalePage.WaitForURLAsync(
            url => url.Contains("/Account/ReplaceTemporaryPassword", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);

        var pendingStatus = await replacingContext.APIRequest.GetAsync("/api/internal/owner-bootstrap/status")
            .ConfigureAwait(false);
        try
        {
            Assert.AreEqual(200, pendingStatus.Status);
            StringAssert.Contains(
                await pendingStatus.TextAsync().ConfigureAwait(false),
                OwnerBootstrapStates.PasswordChangeRequired,
                StringComparison.Ordinal);
        }
        finally
        {
            await pendingStatus.DisposeAsync().ConfigureAwait(false);
        }

        var denied = await replacingContext.APIRequest.GetAsync("/api/v1/operations/summary").ConfigureAwait(false);
        try
        {
            Assert.AreEqual(403, denied.Status);
            Assert.AreEqual(OwnerBootstrapStates.PasswordChangeRequired,
                denied.Headers["x-hvo-authorization-reason"]);
        }
        finally
        {
            await denied.DisposeAsync().ConfigureAwait(false);
        }

        const string replacementPassword = "BrowserReplacement!418";
        await replacingPage.GetByLabel("Current password").FillAsync(CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await replacingPage.GetByLabel("New password", new() { Exact = true }).FillAsync(replacementPassword)
            .ConfigureAwait(false);
        await replacingPage.GetByLabel("Confirm new password").FillAsync(replacementPassword).ConfigureAwait(false);
        await SubmitPasswordReplacementAsync(replacingPage, replacingContext).ConfigureAwait(false);

        var ownerReady = await replacingContext.APIRequest.GetAsync("/api/internal/owner-bootstrap/status")
            .ConfigureAwait(false);
        try
        {
            Assert.AreEqual(200, ownerReady.Status);
            StringAssert.Contains(await ownerReady.TextAsync().ConfigureAwait(false), OwnerBootstrapStates.Ready, StringComparison.Ordinal);
        }
        finally
        {
            await ownerReady.DisposeAsync().ConfigureAwait(false);
        }

        var stale = await staleContext.APIRequest.GetAsync("/api/v1/operations/summary").ConfigureAwait(false);
        try
        {
            Assert.AreEqual(401, stale.Status);
        }
        finally
        {
            await stale.DisposeAsync().ConfigureAwait(false);
        }

        await host.RestartAsync().ConfigureAwait(false);
        await using var oldCredentialContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var oldCredentialPage = await oldCredentialContext.NewPageAsync().ConfigureAwait(false);
        await oldCredentialPage.GotoAsync("/Account/Login").ConfigureAwait(false);
        await oldCredentialPage.GetByLabel("Username or email").FillAsync(CameraAgentKestrelFixture.OwnerEmail)
            .ConfigureAwait(false);
        await oldCredentialPage.GetByLabel("Password").FillAsync(CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await oldCredentialPage.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true }).ClickAsync()
            .ConfigureAwait(false);
        await VisibleAsync(oldCredentialPage.GetByText("Error: Invalid login attempt.", new() { Exact = true }))
            .ConfigureAwait(false);
        await AssertComputedContrastAsync(
            oldCredentialPage,
            "/Account/Login",
            new ViewportSize { Width = 1280, Height = 720 }).ConfigureAwait(false);
        foreach (var viewport in ResponsiveViewports)
        {
            await oldCredentialPage.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await AssertComputedContrastAsync(oldCredentialPage, "/Account/Login", viewport).ConfigureAwait(false);
        }

        await using var replacementCredentialContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var replacementCredentialPage = await replacementCredentialContext.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(
            replacementCredentialPage,
            CameraAgentKestrelFixture.OwnerEmail,
            replacementPassword).ConfigureAwait(false);
        await replacementCredentialPage.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/").ConfigureAwait(false);
        await VisibleAsync(replacementCredentialPage.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 }))
            .ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task LocalOwnerRecoveryRevokesSessionsAndPreservesCaptureContinuityAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await host.RestartWithoutPasswordAuthorityAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var staleContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var stalePage = await staleContext.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(stalePage, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await stalePage.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/").ConfigureAwait(false);
        await stalePage.GotoAsync("/operations").ConfigureAwait(false);
        await VisibleAsync(stalePage.GetByRole(AriaRole.Heading, new() { Name = "Operations", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        var staleCaptureAction = stalePage.Locator("#capture-action");
        var staleConfirmation = stalePage.Locator("dialog.operations-dialog");
        await OpenDialogAsync(staleCaptureAction, staleConfirmation).ConfigureAwait(false);

        await using var staleReadContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var staleReadPage = await staleReadContext.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(staleReadPage, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await staleReadPage.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/").ConfigureAwait(false);
        await staleReadPage.GotoAsync("/operations").ConfigureAwait(false);
        await VisibleAsync(staleReadPage.GetByRole(AriaRole.Heading, new() { Name = "Operations", Level = 1, Exact = true }))
            .ConfigureAwait(false);

        using var lifecycleClient = new HttpClient
        {
            BaseAddress = host.BaseAddress,
            Timeout = TimeSpan.FromSeconds(15)
        };
        lifecycleClient.DefaultRequestHeaders.Add(
            "X-HVO-Installation-Token",
            CameraAgentKestrelFixture.LifecycleControlToken);
        var before = await ReadLifecycleContinuityAsync(lifecycleClient).ConfigureAwait(false);
        var operationId = Guid.NewGuid();
        var nonce = RandomNumberGenerator.GetBytes(32);
        using (var tcpRequest = new HttpRequestMessage(
                   HttpMethod.Post, "/api/internal/owner-bootstrap/recovery/attestation"))
        {
            tcpRequest.Headers.Add("X-HVO-Recovery-Operation", operationId.ToString("D"));
            tcpRequest.Headers.Add("X-Forwarded-For", "127.0.0.1");
            tcpRequest.Headers.Add("X-Forwarded-Proto", "http");
            tcpRequest.Content = new ByteArrayContent(nonce);
            tcpRequest.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var response = await lifecycleClient.SendAsync(tcpRequest).ConfigureAwait(false);
            Assert.AreEqual(404, (int)response.StatusCode);
        }

        using var recoveryClient = CreateUnixSocketHttpClient(host.RecoverySocketPath);
        recoveryClient.DefaultRequestHeaders.Add(
            "X-HVO-Installation-Token",
            CameraAgentKestrelFixture.LifecycleControlToken);
        using (var request = new HttpRequestMessage(
                   HttpMethod.Post, "/api/internal/owner-bootstrap/recovery/attestation"))
        {
            request.Headers.Add("X-HVO-Recovery-Operation", operationId.ToString("D"));
            request.Content = new ByteArrayContent(nonce);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var response = await recoveryClient.SendAsync(request).ConfigureAwait(false);
            Assert.AreEqual(200, (int)response.StatusCode);
            Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
            var proof = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var expectedProof = CreateOwnerRecoveryAttestationProof(
                CameraAgentKestrelFixture.LifecycleControlToken, operationId, nonce);
            Assert.IsTrue(CryptographicOperations.FixedTimeEquals(proof, expectedProof));
        }
        using var challengeRequest = CreateOwnerRecoveryRequest(
            "/api/internal/owner-bootstrap/recovery/challenge", operationId, []);
        using var challengeResponse = await recoveryClient.SendAsync(challengeRequest).ConfigureAwait(false);
        var challengeBody = await challengeResponse.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        Assert.AreEqual(200, (int)challengeResponse.StatusCode);
        Assert.AreEqual("no-store", challengeResponse.Headers.CacheControl?.ToString());
        var challenge = Encoding.UTF8.GetString(challengeBody);
        Assert.IsFalse(string.IsNullOrWhiteSpace(challenge));

        const string temporaryPassword = "RecoveredBrowserOwner!515";
        using var completeRequest = CreateOwnerRecoveryRequest(
            "/api/internal/owner-bootstrap/recovery/complete",
            operationId,
            CreateOwnerRecoveryCompletionPayload(challenge!, temporaryPassword));
        using var completeResponse = await recoveryClient.SendAsync(completeRequest).ConfigureAwait(false);
        var completeBody = await completeResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(200, (int)completeResponse.StatusCode, completeBody);
        Assert.AreEqual("no-store", completeResponse.Headers.CacheControl?.ToString());
        Assert.IsFalse(Encoding.UTF8.GetString(challengeBody)
            .Contains(CameraAgentKestrelFixture.OwnerEmail, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(completeBody.Contains(temporaryPassword, StringComparison.Ordinal));

        if (!new Uri(stalePage.Url).AbsolutePath.Equals("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
        {
            await staleConfirmation.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true }).ClickAsync()
                .ConfigureAwait(false);
        }
        await stalePage.WaitForURLAsync(url =>
            new Uri(url).AbsolutePath.Equals("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        await staleReadPage.WaitForURLAsync(url =>
            new Uri(url).AbsolutePath.Equals("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);

        var stale = await staleContext.APIRequest.GetAsync("/api/v1/operations/summary").ConfigureAwait(false);
        try
        {
            Assert.AreEqual(401, stale.Status);
        }
        finally
        {
            await stale.DisposeAsync().ConfigureAwait(false);
        }

        LifecycleContinuity after = before;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline && after.CaptureSequence <= before.CaptureSequence)
        {
            await Task.Delay(250).ConfigureAwait(false);
            after = await ReadLifecycleContinuityAsync(lifecycleClient).ConfigureAwait(false);
        }
        Assert.AreEqual(before.CaptureState, after.CaptureState);
        Assert.IsGreaterThan(before.CaptureSequence, after.CaptureSequence);

        await using var oldPasswordContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var oldPasswordPage = await oldPasswordContext.NewPageAsync().ConfigureAwait(false);
        await oldPasswordPage.GotoAsync("/Account/Login").ConfigureAwait(false);
        await oldPasswordPage.GetByLabel("Username or email").FillAsync(CameraAgentKestrelFixture.OwnerEmail).ConfigureAwait(false);
        await oldPasswordPage.GetByLabel("Password").FillAsync(CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await oldPasswordPage.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true }).ClickAsync()
            .ConfigureAwait(false);
        await VisibleAsync(oldPasswordPage.GetByText("Error: Invalid login attempt.", new() { Exact = true }))
            .ConfigureAwait(false);

        await using var recoveredContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var recoveredPage = await recoveredContext.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(recoveredPage, CameraAgentKestrelFixture.OwnerEmail, temporaryPassword).ConfigureAwait(false);
        await recoveredPage.WaitForURLAsync(
            url => url.Contains("/Account/ReplaceTemporaryPassword", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        const string finalPassword = "FinalRecoveredOwner!515";
        await recoveredPage.GetByLabel("Current password").FillAsync(temporaryPassword).ConfigureAwait(false);
        await recoveredPage.GetByLabel("New password", new() { Exact = true }).FillAsync(finalPassword).ConfigureAwait(false);
        await recoveredPage.GetByLabel("Confirm new password").FillAsync(finalPassword).ConfigureAwait(false);
        await SubmitPasswordReplacementAsync(recoveredPage, recoveredContext).ConfigureAwait(false);

        await host.RestartAsync().ConfigureAwait(false);
        await using var finalContext = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false);
        var finalPage = await finalContext.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(finalPage, CameraAgentKestrelFixture.OwnerEmail, finalPassword).ConfigureAwait(false);
        await finalPage.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/").ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ObservatoryShellAndAccountPagesRemainLocalResponsiveAndKeyboardReachableAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var externalRequests = new List<string>();
        page.Request += (_, request) =>
        {
            var requestUri = new Uri(request.Url);
            if (!string.Equals(requestUri.Host, host.BaseAddress.Host, StringComparison.OrdinalIgnoreCase) ||
                requestUri.Port != host.BaseAddress.Port)
            {
                externalRequests.Add(request.Url);
            }
        };

        await page.GotoAsync("/Account/Login").ConfigureAwait(false);
        await VisibleAsync(page.GetByText("HVO SkyMonitor", new() { Exact = true })).ConfigureAwait(false);
        foreach (var retiredRoute in new[]
        {
            "/Account/ForgotPassword",
            "/Account/ForgotPasswordConfirmation",
            "/Account/ResetPassword?code=retired-browser-token",
            "/Account/ResetPasswordConfirmation",
            "/Account/ResendEmailConfirmation",
            "/Account/ConfirmEmail",
            "/Account/ConfirmEmailChange",
            "/Account/InvalidPasswordReset",
            "/Account/Manage/SetPassword",
            "/account/recovery?code=retired-browser-token#fragment"
        })
        {
            await page.GotoAsync(retiredRoute).ConfigureAwait(false);
            var canonicalRecovery = new Uri(page.Url);
            Assert.AreEqual("/Account/Recovery", canonicalRecovery.AbsolutePath, retiredRoute);
            Assert.AreEqual(string.Empty, canonicalRecovery.Query, retiredRoute);
            Assert.AreEqual(string.Empty, canonicalRecovery.Fragment, retiredRoute);
        }
        await page.GotoAsync("/Account/Login").ConfigureAwait(false);
        Assert.IsFalse((await page.ContentAsync().ConfigureAwait(false)).Contains("cdn.jsdelivr", StringComparison.OrdinalIgnoreCase));
        await page.GetByRole(AriaRole.Link, new() { Name = "Recover owner access" }).ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Recover owner access", Level = 1 }))
            .ConfigureAwait(false);
        Assert.IsEmpty(await page.Locator("input").AllAsync().ConfigureAwait(false));
        Assert.IsFalse((await page.Locator("main").InnerTextAsync().ConfigureAwait(false))
            .Contains(CameraAgentKestrelFixture.OwnerEmail, StringComparison.OrdinalIgnoreCase));

        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/").ConfigureAwait(false);
        var currentSkyHeading = page.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 });
        await VisibleAsync(currentSkyHeading).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".current-sky-hero")).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var keyboardPage = await context.NewPageAsync().ConfigureAwait(false);
        try
        {
            await keyboardPage.GotoAsync("/").ConfigureAwait(false);
            await VisibleAsync(keyboardPage.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 }))
                .ConfigureAwait(false);
            await WaitForInteractiveShellAsync(keyboardPage).ConfigureAwait(false);
            var skipLink = keyboardPage.Locator(".skip-link");
            await keyboardPage.EvaluateAsync(
                "() => { document.body.tabIndex = -1; document.body.focus(); }").ConfigureAwait(false);
            await keyboardPage.Keyboard.PressAsync("Tab").ConfigureAwait(false);
            var firstTabTarget = await keyboardPage.EvaluateAsync<string>(
                "() => `${document.activeElement?.tagName ?? ''}#${document.activeElement?.id ?? ''}.${document.activeElement?.className ?? ''}`")
                .ConfigureAwait(false);
            Assert.AreEqual("A#.skip-link", firstTabTarget, $"Unexpected first tab target: {firstTabTarget}");
            await Task.Delay(300).ConfigureAwait(false);
            var skipLinkTop = await skipLink.EvaluateAsync<double>(
                "element => element.getBoundingClientRect().top").ConfigureAwait(false);
            Assert.IsGreaterThanOrEqualTo(0, skipLinkTop);
            await keyboardPage.Keyboard.PressAsync("Enter").ConfigureAwait(false);
            await keyboardPage.WaitForFunctionAsync("() => document.activeElement?.id === 'mainContent'").ConfigureAwait(false);
        }
        finally
        {
            await keyboardPage.CloseAsync().ConfigureAwait(false);
        }

        var menuToggle = page.Locator("button[aria-controls='shell-menu-panel']");
        await VisibleAsync(menuToggle).ConfigureAwait(false);
        await OpenMenuWithKeyboardAsync(menuToggle).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Link, new() { Name = "Operations", Exact = true }).First)
            .ConfigureAwait(false);
        await AssertNavigationModalAsync(page, "shell-menu-panel").ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('button[aria-controls=\"shell-menu-panel\"]')?.getAttribute('aria-expanded') === 'false'")
            .ConfigureAwait(false);
        await WaitForFocusAsync(page, menuToggle).ConfigureAwait(false);
        await OpenMenuWithKeyboardAsync(menuToggle).ConfigureAwait(false);
        var accountToggle = page.Locator("summary.nav-avatar-button");
        await accountToggle.ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('details.nav-account-info')?.open === true")
            .ConfigureAwait(false);
        var accountSettings = page.GetByRole(AriaRole.Link, new() { Name = "Account settings", Exact = true });
        Assert.AreEqual("Account/Manage", await accountSettings.GetAttributeAsync("href").ConfigureAwait(false));
        await page.GotoAsync("/Account/Manage").ConfigureAwait(false);
        // Each Manage route names itself. "Account settings" is the navigation region's name and
        // the link that reaches it, not the page name; asserting it here passed on all three routes.
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Profile", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        var ownerEmail = page.GetByRole(AriaRole.Link, new() { Name = "Owner email", Exact = true });
        Assert.AreEqual("Account/Manage/Email", await ownerEmail.GetAttributeAsync("href").ConfigureAwait(false));
        await page.GotoAsync("/Account/Manage/Email").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Owner email", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        Assert.AreEqual("", await page.Locator("#owner-email").GetAttributeAsync("readonly").ConfigureAwait(false));
        Assert.AreEqual(
            0,
            await page.Locator("[role='alert'], [role='status'], [aria-live]").CountAsync().ConfigureAwait(false));
        Assert.IsFalse(await page.EvaluateAsync<bool>(
            "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false));

        await page.SetViewportSizeAsync(1024, 768).ConfigureAwait(false);
        await page.GotoAsync("/").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var desktopCurrentSky = page.GetByRole(AriaRole.Link, new() { Name = "Current Sky", Exact = true });
        await VisibleAsync(desktopCurrentSky).ConfigureAwait(false);
        Assert.IsFalse(await page.Locator("button[aria-controls='shell-menu-panel']").IsVisibleAsync().ConfigureAwait(false));
        await desktopCurrentSky.FocusAsync().ConfigureAwait(false);
        await WaitForFocusAsync(page, desktopCurrentSky).ConfigureAwait(false);
        await page.GotoAsync("/schedule").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Schedule", Level = 1 }))
            .ConfigureAwait(false);
        await VisibleAsync(page.GetByLabel("Current admission")).ConfigureAwait(false);
        Assert.AreEqual(
            "page",
            await page.GetByRole(AriaRole.Link, new() { Name = "Operations", Exact = true })
                .GetAttributeAsync("aria-current").ConfigureAwait(false));
        await AssertOperationsWorkspaceAsync(page).ConfigureAwait(false);
        await page.Locator(".shell-primary a[href='/transients']").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('.shell-primary a[aria-current=\"page\"]')?.textContent.trim() === 'Events'")
            .ConfigureAwait(false);
        await page.GoBackAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('.shell-primary a[aria-current=\"page\"]')?.textContent.trim() === 'Operations'")
            .ConfigureAwait(false);
        Assert.IsFalse(await page.Locator("#blazor-error-ui").IsVisibleAsync().ConfigureAwait(false));

        foreach (var asset in new[]
        {
            "/vendor/bootstrap/bootstrap.min.css",
            "/vendor/bootstrap-icons/bootstrap-icons.min.css",
            "/vendor/bootstrap-icons/fonts/bootstrap-icons.woff2"
        })
        {
            var response = await context.APIRequest.GetAsync(asset).ConfigureAwait(false);
            try
            {
                Assert.AreEqual(200, response.Status, asset);
                Assert.IsGreaterThan(1000, (await response.BodyAsync().ConfigureAwait(false)).Length, asset);
            }
            finally
            {
                await response.DisposeAsync().ConfigureAwait(false);
            }
        }

        Assert.IsEmpty(externalRequests, string.Join(Environment.NewLine, externalRequests));
        await page.GotoAsync("/").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 }))
            .ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Manual")]
    [DoNotParallelize]
    public async Task SharedShellReviewRegressionsAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var unavailablePreviews = new List<string>();
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (response.Status == 503 && path.StartsWith("/api/v1/operations/artifacts/", StringComparison.Ordinal) &&
                path.EndsWith("/preview", StringComparison.Ordinal))
            {
                unavailablePreviews.Add(path);
            }
        };
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator("button[aria-controls='shell-menu-panel']").ClickAsync().ConfigureAwait(false);
        await page.Locator("#shell-menu-panel a[href='/operations']").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement?.matches('h1') && document.activeElement.textContent === 'Operations'")
            .ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('button[aria-controls=\"shell-menu-panel\"]')?.getAttribute('aria-expanded') === 'false'")
            .ConfigureAwait(false);
        Assert.AreEqual("H1", await page.EvaluateAsync<string>("() => document.activeElement.tagName").ConfigureAwait(false));

        await page.Locator("button[aria-controls='operations-sections']").ClickAsync().ConfigureAwait(false);
        await page.Locator("#operations-sections a[href='/operations/health']").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement?.matches('h1') && document.activeElement.textContent === 'Health & diagnostics'")
            .ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('button[aria-controls=\"operations-sections\"]')?.getAttribute('aria-expanded') === 'false'")
            .ConfigureAwait(false);
        Assert.AreEqual("H1", await page.EvaluateAsync<string>("() => document.activeElement.tagName").ConfigureAwait(false));

        Assert.IsTrue(await page.EvaluateAsync<bool>("""
            async () => {
              const module = await import('./Components/Layout/ResponsiveNavigation.razor.js');
              const panel = document.createElement('dialog');
              const toggle = document.createElement('button');
              const receiver = { invokeMethodAsync() { throw new Error('Detached initialization must not notify .NET'); } };
              module.initialize(null, null, 780, receiver);
              module.initialize(panel, toggle, 780, receiver);
              module.open(panel);
              if (panel.open) return false;
              document.body.append(toggle, panel);
              module.initialize(panel, toggle, 780, { invokeMethodAsync: () => Promise.resolve() });
              module.open(panel);
              const closed = new Promise(resolve => panel.addEventListener('close', resolve, { once: true }));
              module.close(panel, false);
              const heading = document.querySelector('h1');
              heading.focus();
              await closed;
              const retainedHeadingFocus = document.activeElement === heading;
              module.dispose(panel);
              panel.remove();
              toggle.remove();
              return retainedHeadingFocus;
            }
            """).ConfigureAwait(false));

        // Exercise actual theme CSS for both selected-state forms, not a hand-coded ratio.
        await page.EvaluateAsync("""
            () => {
              const controls = document.createElement('section');
              controls.id = 'shell-contrast-regression';
              controls.innerHTML = '<button class="btn btn-primary">Primary action</button>' +
                '<button class="hvo-segmented__option" aria-pressed="true">Selected by aria</button>' +
                '<button class="hvo-segmented__option hvo-segmented__option--selected">Selected by class</button>';
              document.querySelector('main').append(controls);
            }
            """).ConfigureAwait(false);
        await AssertComputedContrastAsync(page, "/operations/health", new ViewportSize { Width = 390, Height = 844 },
            "#shell-contrast-regression button").ConfigureAwait(false);

        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        await AssertOperationsAndCaptureControlAsync(page).ConfigureAwait(false);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            foreach (var route in new[] { "/gallery", "/archive/calendar", "/archive/products" })
            {
                await page.GotoAsync(route).ConfigureAwait(false);
                await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
                await VisibleAsync(page.Locator(".archive-subnav")).ConfigureAwait(false);
                var bounds = await page.Locator(".archive-subnav").BoundingBoxAsync().ConfigureAwait(false);
                Assert.IsNotNull(bounds);
                var expectedX = width == 1440 ? 37.44f : 10.4f;
                var expectedY = width == 1440 ? 65f : 64f;
                TestContext.WriteLine($"{route} at {width}px: archive navigation ({bounds.X}, {bounds.Y}, {bounds.Width}, {bounds.Height})");
                Assert.AreEqual(expectedX, bounds.X, .1f, route);
                Assert.AreEqual(expectedY, bounds.Y, .1f, route);
                Assert.IsFalse(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth").ConfigureAwait(false));
            }
        }
        Assert.IsFalse(await page.Locator("#blazor-error-ui").IsVisibleAsync().ConfigureAwait(false));
        Assert.IsEmpty(unavailablePreviews, string.Join(Environment.NewLine, unavailablePreviews));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Manual")]
    [DoNotParallelize]
    public async Task OwnerOperationsGalleryAndResponsiveAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureLiveArchiveCadenceAsync).ConfigureAwait(false);
        await WaitForLiveArchiveAsync(host, pageSize: 24).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);

        await AssertAnonymousAndNonOwnerAuthorizationAsync(diagnostics, host.BaseAddress).ConfigureAwait(false);

        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        var previewFailures = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (path.Contains("/api/v1/operations/artifacts/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith("/preview", StringComparison.OrdinalIgnoreCase) &&
                !response.Ok && response.Status != 304)
            {
                previewFailures.Add($"{response.Status}:{path}");
            }
        };

        await LoginAsync(
            page,
            CameraAgentKestrelFixture.OwnerEmail,
            CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await AssertCurrentSkyAsync(page).ConfigureAwait(false);
        await AssertOperationsAndCaptureControlAsync(page).ConfigureAwait(false);
        var detailUrl = await AssertGalleryAsync(page, context, host).ConfigureAwait(false);
        await AssertSystemNavigationAsync(page).ConfigureAwait(false);
        await AssertResponsiveAndAccessibleAsync(page, detailUrl).ConfigureAwait(false);

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        Assert.IsEmpty(previewFailures, string.Join(Environment.NewLine, previewFailures));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Manual")]
    [DoNotParallelize]
    public async Task OwnerScheduleAndCalibrationAcceptanceAsync()
    {
        // Schedule and Calibration own their editors and apply flows, so they run apart from the gallery chain
        // and one stale page cannot hide a regression in another. Reference acquisition needs the agent ID and the
        // explicit native readout, so the host enables both.
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(
            useCalibrationLibrary: true).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);

        await LoginAsync(
            page,
            CameraAgentKestrelFixture.OwnerEmail,
            CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await AssertSchedulePreviewAsync(page).ConfigureAwait(false);
        await AssertCalibrationAsync(page).ConfigureAwait(false);

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerCurrentSkyResponsiveAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await AssertAnonymousAndNonOwnerAuthorizationAsync(diagnostics, host.BaseAddress).ConfigureAwait(false);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        var previewFailures = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (path.Contains("/api/v1/operations/artifacts/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith("/preview", StringComparison.OrdinalIgnoreCase) &&
                !response.Ok && response.Status != 304)
            {
                previewFailures.Add($"{response.Status}:{path}");
            }
        };

        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await AssertCurrentSkyAsync(page).ConfigureAwait(false);
        const string stageArtifact = ".stage-display-policy code";
        // Measure the rendered identifier before navigation starts another capture presentation.
        foreach (var viewport in ResponsiveViewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await VisibleAsync(page.Locator(stageArtifact)).ConfigureAwait(false);
            await AssertComputedContrastAsync(page, "/", viewport, stageArtifact).ConfigureAwait(false);
        }
        foreach (var viewport in ResponsiveViewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await page.GotoAsync("/").ConfigureAwait(false);
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 }))
                .ConfigureAwait(false);
            await AssertPageStructureAsync(page, "/").ConfigureAwait(false);
            await AssertComputedContrastAsync(page, "/", viewport).ConfigureAwait(false);
            await AssertCurrentSkyResponsiveAsync(page, viewport).ConfigureAwait(false);
        }

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        Assert.IsEmpty(previewFailures, string.Join(Environment.NewLine, previewFailures));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerArchivePresentationAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureLiveArchiveCadenceAsync).ConfigureAwait(false);
        await WaitForLiveArchiveAsync(host, pageSize: 24).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await AssertAnonymousAndNonOwnerAuthorizationAsync(diagnostics, host.BaseAddress).ConfigureAwait(false);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        var previewFailures = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (path.Contains("/api/v1/operations/artifacts/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith("/preview", StringComparison.OrdinalIgnoreCase) &&
                !response.Ok && response.Status != 304)
            {
                previewFailures.Add($"{response.Status}:{path}");
            }
        };

        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await page.GotoAsync("/gallery").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Captures", Level = 1 })).ConfigureAwait(false);
        var advanced = page.Locator(".advanced-filters");
        Assert.IsFalse(await advanced.EvaluateAsync<bool>("details => details.open").ConfigureAwait(false));
        await CollapsibleSection.EnsureOpenAsync(advanced, page.GetByLabel("Evidence origin")).ConfigureAwait(false);
        await page.GetByLabel("Evidence origin").SelectOptionAsync("Simulated").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("origin=Simulated", StringComparison.Ordinal)).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Button, new() { Name = "Older captures" })).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Older captures" }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("origin=Simulated", StringComparison.Ordinal) &&
            new Uri(url).Query.Contains("cursor=", StringComparison.Ordinal)).ConfigureAwait(false);
        var (resultsUrl, detailUrl) = await ReadGalleryResultsLinkAsync(page).ConfigureAwait(false);
        TestContext.WriteLine($"Older capture results: {resultsUrl}; encoded detail link: {detailUrl}");
        var compactResultsUrl = QueryHelpers.AddQueryString(resultsUrl, "view", "compact");

        foreach (var viewport in new[]
        {
            new ViewportSize { Width = 1440, Height = 900 },
            new ViewportSize { Width = 390, Height = 844 },
            new ViewportSize { Width = 844, Height = 390 },
            new ViewportSize { Width = 320, Height = 844 }
        })
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            foreach (var compact in new[] { false, true })
            {
                var expectedUrl = compact ? compactResultsUrl : resultsUrl;
                var view = compact ? "Compact" : "Grid";
                var viewButton = page.GetByRole(AriaRole.Button, new() { Name = $"{view} view", Exact = true });
                await viewButton.ClickAsync().ConfigureAwait(false);
                await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == expectedUrl).ConfigureAwait(false);
                var (_, viewDetailUrl) = await ReadGalleryResultsLinkAsync(page).ConfigureAwait(false);
                Assert.AreEqual(new Uri(new Uri(page.Url), detailUrl).AbsolutePath,
                    new Uri(new Uri(page.Url), viewDetailUrl).AbsolutePath);
                var viewClass = compact ? ".compact" : ":not(.compact)";
                var image = page.Locator($"#galleryGrid{viewClass} .capture-card a.capture-image[href=\"{viewDetailUrl}\"] img");
                await VisibleAsync(image).ConfigureAwait(false);
                await image.ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
                await image.EvaluateAsync("""
                    async image => {
                        await image.decode();
                        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                    }
                    """).ConfigureAwait(false);
                Assert.AreEqual("contain", await image.EvaluateAsync<string>(
                    "image => getComputedStyle(image).objectFit").ConfigureAwait(false));
                Assert.IsTrue(await image.EvaluateAsync<bool>("""
                    image => {
                        const bounds = image.getBoundingClientRect();
                        const slot = image.closest('.capture-image').getBoundingClientRect();
                        return image.naturalWidth > 0 && image.naturalHeight > 0 &&
                            bounds.width > 0 && bounds.height > 0 &&
                            bounds.left >= slot.left - 1 && bounds.right <= slot.right + 1 &&
                            bounds.top >= slot.top - 1 && bounds.bottom <= slot.bottom + 1;
                    }
                    """).ConfigureAwait(false),
                    $"The complete Archive image must fit in {view} view at {viewport.Width}x{viewport.Height}.");
                Assert.IsFalse(await page.EvaluateAsync<bool>(
                    "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false),
                    $"archive {view} overflowed at {viewport.Width}x{viewport.Height}");
                var bounds = await image.BoundingBoxAsync().ConfigureAwait(false);
                Assert.IsNotNull(bounds);
                TestContext.WriteLine($"{page.Url} at {viewport.Width}x{viewport.Height}: image ({bounds.X}, {bounds.Y}, {bounds.Width}, {bounds.Height})");
                var contrast = await AssertComputedContrastAsync(page, expectedUrl, viewport).ConfigureAwait(false);
                TestContext.WriteLine($"Archive {view} at {viewport.Width}x{viewport.Height}: minimum contrast {contrast:F4}:1");
            }
        }

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        Assert.IsEmpty(previewFailures, string.Join(Environment.NewLine, previewFailures));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerPipelineRunPresentationAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForGalleryCapturesAsync(page, minimumCards: 24).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        // The selected capture must finish its journal before graph inspection starts.
        var runLink = page.Locator(".capture-card .run-link").Nth(3);
        await VisibleAsync(runLink).ConfigureAwait(false);
        var runUrl = await runLink.GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(runUrl);
        var liveId = Guid.Parse(new Uri(host.BaseAddress, runUrl).Segments[^1]);
        await WaitForCompletedExecutionAsync(host, liveId).ConfigureAwait(false);
        await page.GotoAsync(runUrl).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator(".run-graph[data-interactive='true']").WaitForAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator(".run-diagram__node").First).ConfigureAwait(false);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            // Chromium can resolve SetViewportSize before the responsive navigation
            // finishes laying out. Keep the no-overflow assertion after a bounded wait.
            await page.WaitForFunctionAsync(
                """
                () => {
                    const root = document.documentElement;
                    const signature = `${innerWidth}:${root.clientWidth}:${root.scrollWidth}`;
                    const now = performance.now();
                    const previous = window.__hvoRunViewport;
                    if (!previous || previous.signature !== signature) {
                        window.__hvoRunViewport = { signature, since: now };
                        return false;
                    }
                    return root.scrollWidth <= root.clientWidth + 1 && now - previous.since >= 200;
                }
                """,
                options: new() { Timeout = DefaultTimeoutMilliseconds }).ConfigureAwait(false);
            Assert.IsFalse(await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false),
                $"Pipeline run overflowed at {width}px.");
            var node = page.Locator(".run-diagram__node").First;
            await node.FocusAsync().ConfigureAwait(false);
            await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.querySelector('.run-diagram__node')?.getAttribute('aria-pressed') === 'true'")
                .ConfigureAwait(false);
            await page.Locator("#run-tab-stage").FocusAsync().ConfigureAwait(false);
            await page.Keyboard.PressAsync("ArrowRight").ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.querySelector('#run-tab-artifacts')?.getAttribute('aria-selected') === 'true'").ConfigureAwait(false);
            TestContext.WriteLine(await page.EvaluateAsync<string>("() => JSON.stringify({active:document.activeElement?.id,selected:document.querySelector('#run-tab-artifacts')?.getAttribute('aria-selected')})").ConfigureAwait(false));
            await page.WaitForFunctionAsync("() => document.activeElement?.id === 'run-tab-artifacts'").ConfigureAwait(false);
            await VisibleAsync(page.Locator(".artifact-table-wrap")).ConfigureAwait(false);
            await page.Keyboard.PressAsync("ArrowRight").ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.activeElement?.id === 'run-tab-attempts'").ConfigureAwait(false);
            await VisibleAsync(page.Locator(".attempt-list")).ConfigureAwait(false);
        }
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        var fullscreen = page.GetByRole(AriaRole.Button, new() { Name = "Graph fullscreen", Exact = true });
        await fullscreen.FocusAsync().ConfigureAwait(false);
        await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('.run-graph')")
            .ConfigureAwait(false);
        Assert.IsTrue(await page.EvaluateAsync<bool>("""
            () => {
                const graph = document.querySelector('.run-graph').getBoundingClientRect();
                return Math.abs(graph.width - innerWidth) <= 1 && Math.abs(graph.height - innerHeight) <= 1;
            }
            """).ConfigureAwait(false), "Graph fullscreen must use the actual viewport.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Zoom in", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('.run-diagram__zoom')?.textContent.trim() !== '50%'")
            .ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Fit graph", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Exit graph fullscreen", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === null").ConfigureAwait(false);
        await WaitForFocusAsync(page, fullscreen).ConfigureAwait(false);

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerProductDetailPresentationAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForGalleryCapturesAsync(page, 24).ConfigureAwait(false);
        await page.GotoAsync("/archive/products?view=retained").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var link = page.Locator(".product-table tbody tr").Filter(new LocatorFilterOptions { HasText = "Preview" }).First.Locator("a").First;
        await VisibleAsync(link).ConfigureAwait(false);
        var path = await link.GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(path);
        var artifactId = Guid.Parse(new Uri(host.BaseAddress, path).Segments[^1]);
        await page.GotoAsync(path).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator(".generated-media[data-interactive='true']").WaitForAsync().ConfigureAwait(false);
        var image = page.Locator(".generated-media img");
        await image.EvaluateAsync("image => image.decode()").ConfigureAwait(false);
        var exactSource = await image.GetAttributeAsync("src").ConfigureAwait(false);
        Assert.IsNotNull(exactSource);
        StringAssert.Contains(exactSource, artifactId.ToString("D"), StringComparison.Ordinal);
        foreach (var width in new[] { 1440, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, width == 1440 ? 900 : 844).ConfigureAwait(false);
            await WaitForResponsiveShellLayoutAsync(page, width).ConfigureAwait(false);
            Assert.IsFalse(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false),
                $"Product detail overflowed at {width}px: " + await page.EvaluateAsync<string>("""
                    () => [...document.querySelectorAll('*')].filter(element => element.getBoundingClientRect().right > innerWidth + 1)
                        .slice(0,8).map(element => `${element.tagName}.${element.className}:${element.getBoundingClientRect().width}`).join('; ')
                    """).ConfigureAwait(false));
            Assert.AreEqual("contain", await image.EvaluateAsync<string>("image => getComputedStyle(image).objectFit").ConfigureAwait(false));
            Assert.AreEqual(exactSource, await image.GetAttributeAsync("src").ConfigureAwait(false));
        }
        var trigger = page.GetByRole(AriaRole.Button, new() { Name = "Product fullscreen", Exact = true });
        await trigger.FocusAsync().ConfigureAwait(false);
        await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('.generated-media')").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "100%", Exact = false }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('.generated-media')?.classList.contains('generated-media--native')").ConfigureAwait(false);
        Assert.AreEqual(exactSource, await image.GetAttributeAsync("src").ConfigureAwait(false));
        await page.GetByRole(AriaRole.Button, new() { Name = "Fit image", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === null").ConfigureAwait(false);
        await WaitForFocusAsync(page, trigger).ConfigureAwait(false);
        await image.DispatchEventAsync("error").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Product preview unavailable", Exact = true })).ConfigureAwait(false);
        Assert.AreEqual(0, await page.Locator(".generated-media img").CountAsync().ConfigureAwait(false));
        await VisibleAsync(page.GetByText(artifactId.ToString("D"), new() { Exact = true }).First).ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerArchiveCalendarProductsAndCandidatesAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);

        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await WaitForGalleryCapturesAsync(page, minimumCards: 1).ConfigureAwait(false);

        // Calendar opens the selected observing day; that day's capture action preserves the exact archive bounds.
        await page.GotoAsync("/archive/calendar").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Observing calendar", Level = 1 })).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".calendar-day").First).ConfigureAwait(false);
        var populated = page.Locator(".calendar-day:not(.calendar-day--empty)").First;
        await VisibleAsync(populated).ConfigureAwait(false);
        var dayLink = populated.Locator(".calendar-day__link");
        var dayUrl = await dayLink.GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(dayUrl);
        StringAssert.StartsWith(dayUrl, "/archive/day/", StringComparison.Ordinal);
        await AssertPageStructureAsync(page, "/archive/calendar").ConfigureAwait(false);
        await dayLink.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath.StartsWith("/archive/day/", StringComparison.Ordinal)).ConfigureAwait(false);
        var capturesLink = page.Locator(".day-actions a[href^='/gallery?from=']");
        await VisibleAsync(capturesLink).ConfigureAwait(false);
        StringAssert.StartsWith((await capturesLink.GetAttributeAsync("href").ConfigureAwait(false))!, "/gallery?from=", StringComparison.Ordinal);
        await capturesLink.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/gallery" && new Uri(url).Query.Contains("from=", StringComparison.Ordinal)).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".capture-card").First).ConfigureAwait(false);

        // Products: the generated products library, then the retained outputs view, a detail page, and its capture link.
        await page.GotoAsync("/archive/products").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Generated products", Level = 1 })).ConfigureAwait(false);
        await VisibleAsync(page.GetByLabel("Product type")).ConfigureAwait(false);
        await AssertPageStructureAsync(page, "/archive/products").ConfigureAwait(false);
        await page.Locator(".product-views").GetByRole(AriaRole.Link, new() { Name = "Retained outputs", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("view=retained", StringComparison.Ordinal)).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Retained outputs", Level = 1 })).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".product-table tbody tr").First).ConfigureAwait(false);
        await AssertPageStructureAsync(page, "/archive/products?view=retained").ConfigureAwait(false);
        await page.GetByLabel("Role").SelectOptionAsync("Metadata").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("role=Metadata", StringComparison.Ordinal) &&
            new Uri(url).Query.Contains("view=retained", StringComparison.Ordinal)).ConfigureAwait(false);
        await page.GotoAsync("/archive/products?view=retained").ConfigureAwait(false);
        var firstProduct = page.Locator(".product-table tbody tr").First.Locator("a").First;
        await VisibleAsync(firstProduct).ConfigureAwait(false);
        await firstProduct.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).AbsolutePath.StartsWith("/archive/products/", StringComparison.Ordinal)).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Link, new() { Name = "Open capture" })).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Ordered sources", Level = 2 })).ConfigureAwait(false);
        await AssertPageStructureAsync(page, "/archive/products/detail").ConfigureAwait(false);
        var missingProduct = await context.NewPageAsync().ConfigureAwait(false);
        await missingProduct.GotoAsync($"/archive/products/{Guid.NewGuid():D}").ConfigureAwait(false);
        await VisibleAsync(missingProduct.GetByText("Product unavailable", new() { Exact = true })).ConfigureAwait(false);
        await missingProduct.CloseAsync().ConfigureAwait(false);

        // Candidates: the list accepts the calendar range and never claims event authority.
        await page.GotoAsync("/transients?from=2000-01-01T00:00:00&to=2000-01-02T00:00:00").ConfigureAwait(false);
        await VisibleAsync(page.Locator(".range-state")).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Detected events", Level = 1 })).ConfigureAwait(false);
        var candidateText = await page.Locator("main").InnerTextAsync().ConfigureAwait(false);
        foreach (var forbidden in new[] { "ground track", "impact location", "validated event" })
        {
            Assert.IsFalse(candidateText.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
        }
        await AssertPageStructureAsync(page, "/transients").ConfigureAwait(false);

        foreach (var route in new[] { "/archive/calendar", "/archive/products", "/archive/products?view=retained", "/transients" })
        {
            foreach (var viewport in new[]
            {
                new ViewportSize { Width = 1440, Height = 900 },
                new ViewportSize { Width = 390, Height = 844 },
                new ViewportSize { Width = 844, Height = 390 }
            })
            {
                await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
                await page.GotoAsync(route).ConfigureAwait(false);
                await VisibleAsync(page.Locator("main h1")).ConfigureAwait(false);
                Assert.IsFalse(await page.EvaluateAsync<bool>(
                    "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1").ConfigureAwait(false),
                    $"{route} overflowed at {viewport.Width}x{viewport.Height}");
                await AssertComputedContrastAsync(page, route, viewport).ConfigureAwait(false);
            }
        }

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OwnerCaptureDetailPresentationAcceptanceAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureLiveArchiveCadenceAsync).ConfigureAwait(false);
        await WaitForLiveArchiveAsync(host, pageSize: 6).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        var previewFailures = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        page.Response += (_, response) =>
        {
            var path = new Uri(response.Url).AbsolutePath;
            if (path.Contains("/api/v1/operations/artifacts/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith("/preview", StringComparison.OrdinalIgnoreCase) &&
                !response.Ok && response.Status != 304)
            {
                previewFailures.Add($"{response.Status}:{path}");
            }
        };

        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);
        await page.GotoAsync("/gallery").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var returnUrl = new Uri(page.Url).PathAndQuery;
        var detailLinks = page.Locator(".capture-card a[aria-label^='Open capture']");
        await VisibleAsync(detailLinks.Nth(3)).ConfigureAwait(false);
        var hrefs = await detailLinks.EvaluateAllAsync<string[]>(
            "anchors => anchors.slice(3).map(anchor => anchor.getAttribute('href'))").ConfigureAwait(false);
        var gallery = host.Services.GetRequiredService<ICameraAgentGallery>();
        var retained = await gallery.GetPageAsync(
            new CameraAgentGalleryQuery(PageSize: 24, EvidenceOrigin: GalleryEvidenceOrigin.Simulated,
                ProcessingRole: HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview), TestContext.CancellationToken).ConfigureAwait(false);
        var readyIds = retained.Items
            .Where(candidate => candidate.Artifacts.Any(static artifact =>
                artifact.Role == HVO.SkyMonitor.AgentCore.FrameArtifactRole.Raw && artifact.Availability == "Available")
                && candidate.Artifacts.Any(static artifact =>
                    artifact.Role == HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview && artifact.Availability == "Available"))
            .Select(static candidate => $"/gallery/{candidate.CaptureId:D}").ToHashSet(StringComparer.Ordinal);
        var detailUrl = hrefs.FirstOrDefault(href => readyIds.Contains(new Uri(new Uri(page.Url), href).AbsolutePath));
        Assert.IsNotNull(detailUrl);
        var capture = await ReadGalleryCaptureAsync(page, detailUrl).ConfigureAwait(false);
        // Pin a capture whose real Raw and Processed stages have both been published.
        await page.GotoAsync(detailUrl).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = $"Capture #{capture.CaptureSequence}", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var image = page.Locator(".sky-image-stage img");
        await VisibleAsync(image).ConfigureAwait(false);
        await image.EvaluateAsync("image => image.decode()").ConfigureAwait(false);
        var initialStage = page.Locator(".stage-switcher button[aria-pressed='true']");
        await VisibleAsync(initialStage).ConfigureAwait(false);
        TestContext.WriteLine($"Capture #{capture.CaptureSequence} at {page.Url}: decoded initial stage {await initialStage.GetAttributeAsync("title").ConfigureAwait(false)} from {await image.GetAttributeAsync("src").ConfigureAwait(false)}.");
        Assert.AreEqual("true", await page.Locator("#evidence-tab-Overview").GetAttributeAsync("aria-selected")
            .ConfigureAwait(false));
        await VisibleAsync(page.Locator(".current-sky-summary")).ConfigureAwait(false);
        var archivedPathAndQuery = new Uri(page.Url).PathAndQuery;
        foreach (var linkText in new[] { "Evidence and downloads" })
        {
            var evidenceLink = page.GetByRole(AriaRole.Link, new() { Name = linkText, Exact = true });
            Assert.AreEqual(archivedPathAndQuery + "#technical-evidence",
                await evidenceLink.GetAttributeAsync("href").ConfigureAwait(false));
            await evidenceLink.ClickAsync().ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.querySelector('#technical-evidence')?.contains(document.activeElement)")
                .ConfigureAwait(false);
            Assert.AreEqual(archivedPathAndQuery, new Uri(page.Url).PathAndQuery);
            Assert.AreEqual($"Capture #{capture.CaptureSequence}", await page.Locator("h1").InnerTextAsync().ConfigureAwait(false));
        }
        Assert.IsGreaterThanOrEqualTo(2, await page.Locator(".stage-switcher button:not(:disabled)").CountAsync().ConfigureAwait(false));
        Assert.IsGreaterThan(0, await page.Locator(".stage-switcher button:disabled").CountAsync().ConfigureAwait(false));

        var rawStage = page.Locator(".stage-switcher button[title='Show Raw image']");
        var rawArtifact = capture.Artifacts.Single(artifact => artifact.Role == HVO.SkyMonitor.AgentCore.FrameArtifactRole.Raw);
        var rawPreviewPath = $"/api/v1/operations/artifacts/{rawArtifact.ArtifactId:D}/preview";
        await rawStage.ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("""
            path => {
                const image = document.querySelector('.sky-image-stage img');
                return document.querySelector('.stage-switcher button[title="Show Raw image"]')?.getAttribute('aria-pressed') === 'true' &&
                    image?.complete && image.naturalWidth > 0 && new URL(image.src).pathname === path;
            }
            """, rawPreviewPath).ConfigureAwait(false);
        var selectedSource = await image.GetAttributeAsync("src").ConfigureAwait(false);
        Assert.IsNotNull(selectedSource);
        Assert.AreEqual(rawPreviewPath, new Uri(new Uri(page.Url), selectedSource).AbsolutePath);
        Assert.IsNotNull(capture.Detail?.Layout);
        Assert.AreEqual(capture.Detail.Layout.Width, await image.EvaluateAsync<int>("image => image.naturalWidth").ConfigureAwait(false));
        Assert.AreEqual(capture.Detail.Layout.Height, await image.EvaluateAsync<int>("image => image.naturalHeight").ConfigureAwait(false));
        Assert.AreEqual("true", await rawStage.GetAttributeAsync("aria-pressed").ConfigureAwait(false));
        TestContext.WriteLine($"Decoded raw preview {selectedSource} at {capture.Detail.Layout.Width}x{capture.Detail.Layout.Height}.");

        var trigger = page.Locator("#current-sky-view-large");
        var figure = page.Locator("figure.sky-figure");
        await trigger.ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('figure.sky-figure')")
            .ConfigureAwait(false);
        Assert.AreEqual(selectedSource, await figure.Locator("img").GetAttributeAsync("src").ConfigureAwait(false));
        foreach (var viewport in new[]
        {
            new ViewportSize { Width = 390, Height = 844 },
            new ViewportSize { Width = 844, Height = 390 }
        })
        {
            await page.EvaluateAsync("() => document.exitFullscreen()").ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.fullscreenElement === null").ConfigureAwait(false);
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await trigger.ClickAsync().ConfigureAwait(false);
            await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('figure.sky-figure')")
                .ConfigureAwait(false);
            await VisibleAsync(figure).ConfigureAwait(false);
            Assert.IsTrue(await figure.EvaluateAsync<bool>("element => document.fullscreenElement === element")
                .ConfigureAwait(false));
            Assert.AreEqual(selectedSource, await figure.Locator("img").GetAttributeAsync("src").ConfigureAwait(false));
            Assert.AreEqual("contain", await image.EvaluateAsync<string>("image => getComputedStyle(image).objectFit")
                .ConfigureAwait(false));
        }
        // Exit the native browser surface, not the retired large-image dialog.
        await page.EvaluateAsync("() => document.exitFullscreen()").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === null").ConfigureAwait(false);
        await WaitForFocusAsync(page, trigger).ConfigureAwait(false);
        await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('figure.sky-figure')")
            .ConfigureAwait(false);
        Assert.AreEqual(selectedSource, await figure.Locator("img").GetAttributeAsync("src").ConfigureAwait(false));
        await page.GetByRole(AriaRole.Link, new() { Name = "Evidence and downloads", Exact = true })
            .ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.fullscreenElement === null").ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement === document.querySelector('#evidence-tab-Overview')")
            .ConfigureAwait(false);
        Assert.AreEqual(archivedPathAndQuery, new Uri(page.Url).PathAndQuery);

        foreach (var viewport in new[]
        {
            new ViewportSize { Width = 1440, Height = 900 },
            new ViewportSize { Width = 820, Height = 1180 },
            new ViewportSize { Width = 390, Height = 844 },
            new ViewportSize { Width = 844, Height = 390 },
            new ViewportSize { Width = 320, Height = 700 }
        })
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await WaitForResponsiveShellLayoutAsync(page, viewport.Width).ConfigureAwait(false);
            var overflow = await page.EvaluateAsync<string>(
                """
                () => {
                  const root = document.documentElement;
                  if (root.scrollWidth <= root.clientWidth + 1) return '';
                  const describe = selector => {
                    const element = document.querySelector(selector);
                    if (!element) return `${selector}=missing`;
                    const rect = element.getBoundingClientRect();
                    const style = getComputedStyle(element);
                    return `${selector}=[${rect.left.toFixed(1)},${rect.right.toFixed(1)}]` +
                      ` width=${style.width} min=${style.minWidth} padding=${style.paddingInline}` +
                      ` grid=${style.gridTemplateColumns}`;
                  };
                  const offenders = [...document.querySelectorAll('*')]
                    .map(element => ({ element, rect: element.getBoundingClientRect() }))
                    .filter(item => item.rect.right > root.clientWidth + 1 || item.rect.left < -1)
                    .slice(0, 8)
                    .map(item => `${item.element.tagName.toLowerCase()}.${item.element.className || ''} ` +
                      `[${item.rect.left.toFixed(1)},${item.rect.right.toFixed(1)}]`);
                  const structure = [
                    'body', '.app-frame', '.shell-header', '.shell-header__bar',
                    '.shell-brand', '.shell-menu', 'button[aria-controls="shell-menu-panel"]'
                  ].map(describe);
                  return `viewport inner=${innerWidth} outer=${outerWidth} visual=${visualViewport?.width} ` +
                    `mobile=${matchMedia('(max-width: 780px)').matches}; ` +
                    `document ${root.clientWidth}/${root.scrollWidth}; ${structure.join('; ')}; ` +
                    `offenders: ${offenders.join('; ')}`;
                }
                """).ConfigureAwait(false);
            Assert.AreEqual(string.Empty, overflow, $"capture detail overflowed at {viewport.Width}x{viewport.Height}");
            Assert.AreEqual("contain", await image
                .EvaluateAsync<string>("image => getComputedStyle(image).objectFit").ConfigureAwait(false));
            Assert.IsTrue(await image.EvaluateAsync<bool>("""
                image => {
                    const bounds = image.getBoundingClientRect();
                    const container = image.closest('.capture-image').getBoundingClientRect();
                    return bounds.top >= container.top - 1 && bounds.bottom <= container.bottom + 1 &&
                        bounds.left >= container.left - 1 && bounds.right <= container.right + 1;
                }
                """).ConfigureAwait(false), $"The complete raw image must fit at {viewport.Width}x{viewport.Height}.");
            Assert.AreEqual(selectedSource, await image.GetAttributeAsync("src").ConfigureAwait(false));
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = $"Capture #{capture.CaptureSequence}", Level = 1, Exact = true }))
                .ConfigureAwait(false);
        }

        Assert.AreEqual(2, await page.Locator(".capture-navigation__control[href]").CountAsync().ConfigureAwait(false));
        await page.GetByRole(AriaRole.Tab, new() { Name = "Technical", Exact = true }).ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#evidence-panel-Technical").GetByText(capture.CaptureId.ToString("D"), new() { Exact = true }))
            .ConfigureAwait(false);
        await page.Locator("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);
        await AssertDownloadMenuOutsideClicksAsync(page).ConfigureAwait(false);
        await page.Locator("#evidence-panel-Artifacts .download-menu__toggle").First.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#evidence-panel-Artifacts a[download][data-format='original']").First).ConfigureAwait(false);
        var backLink = page.GetByRole(AriaRole.Link, new() { Name = "Back to gallery results", Exact = true });
        Assert.AreEqual(returnUrl, await backLink.GetAttributeAsync("href").ConfigureAwait(false));
        await backLink.PressAsync("Enter").ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == returnUrl).ConfigureAwait(false);
        await page.GoBackAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == archivedPathAndQuery).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = $"Capture #{capture.CaptureSequence}", Level = 1, Exact = true }))
            .ConfigureAwait(false);

        // History navigation removes the page without a click, and its document listener goes with it.
        await page.WaitForFunctionAsync(OutsideClicksWatchedScript).ConfigureAwait(false);
        await page.EvaluateAsync("() => { window.leftPage = document.querySelector('.detail-page'); }").ConfigureAwait(false);
        await page.GoForwardAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => !window.leftPage.isConnected").ConfigureAwait(false);
        Assert.IsFalse(await page.EvaluateAsync<bool>("() => Symbol.for('hvo.outsideClicks') in window.leftPage").ConfigureAwait(false));
        await page.GoBackAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == archivedPathAndQuery).ConfigureAwait(false);
        TestContext.WriteLine($"Keyboard followed the return link to {returnUrl}; browser history restored {archivedPathAndQuery}.");
        await page.GotoAsync($"/gallery/{Guid.NewGuid():D}").ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Capture unavailable", new() { Exact = true })).ConfigureAwait(false);

        await using (var anonymous = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false))
        {
            var anonymousPage = await anonymous.NewPageAsync().ConfigureAwait(false);
            await anonymousPage.GotoAsync(detailUrl).ConfigureAwait(false);
            await anonymousPage.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase) &&
                url.Contains("returnUrl=", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
        }
        await using (var nonOwner = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString()
        }).ConfigureAwait(false))
        {
            var nonOwnerPage = await nonOwner.NewPageAsync().ConfigureAwait(false);
            await LoginAsync(nonOwnerPage, CameraAgentKestrelFixture.NonOwnerEmail, CameraAgentKestrelFixture.NonOwnerPassword)
                .ConfigureAwait(false);
            await nonOwnerPage.GotoAsync(detailUrl).ConfigureAwait(false);
            await nonOwnerPage.WaitForURLAsync(url => url.Contains("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);
        }

        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        Assert.IsEmpty(previewFailures, string.Join(Environment.NewLine, previewFailures));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task CalibrationAcquisitionActivationAndRollbackAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(
            useCalibrationLibrary: true).ConfigureAwait(false);
        var acquisition = host.Services.GetRequiredService<VirtualCalibrationAcquisitionCoordinator>();
        var operations = host.Services.GetRequiredService<CalibrationLibraryOperationsCoordinator>();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1).ToUniversalTime();
        var first = await acquisition.AcquireAsync(
            new VirtualCalibrationAcquisitionRequestV1(
                VirtualCalibrationAcquisitionRequestV1.CurrentSchemaVersion,
                "browser-calibration-first",
                82,
                1,
                -10,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(5),
                effectiveFrom,
                effectiveFrom.AddYears(1),
                new VirtualCalibrationSourceModelV1 { Seed = 675 },
                "browser-owner",
                "browser rollback target"),
            CancellationToken.None).ConfigureAwait(false);
        _ = await operations.ActivateAsync(
            first.BundleId!,
            "browser-calibration-first-activate",
            0,
            "browser-owner",
            "browser rollback target",
            CancellationToken.None).ConfigureAwait(false);

        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        context.SetDefaultTimeout(DefaultTimeoutMilliseconds);
        context.SetDefaultNavigationTimeout(DefaultTimeoutMilliseconds);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        var browserErrors = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        await LoginAsync(
            page,
            CameraAgentKestrelFixture.OwnerEmail,
            CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await page.GotoAsync("/calibration").ConfigureAwait(false);
        await VisibleAsync(page.GetByText(first.BundleId!, new() { Exact = true }).First).ConfigureAwait(false);
        var activeBundle = page.Locator("#calibration-active-bundle");
        Assert.AreEqual(first.BundleId, (await activeBundle.InnerTextAsync().ConfigureAwait(false)).Trim());
        await AssertTableLabelsContainedAsync(page, ".operations-content", "Calibration", TestContext).ConfigureAwait(false);
        var acquireDialog = page.Locator("dialog:has(#calibration-acquire-heading)");
        await OpenDialogAsync(page.Locator("#start-calibration-acquisition"), acquireDialog).ConfigureAwait(false);
        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        await WaitForContainedFocusAsync(page, acquireDialog).ConfigureAwait(false);
        await page.Locator("#calibration-acquire-confirm").ClickAsync().ConfigureAwait(false);
        var resultBanner = page.Locator(".calibration-message");
        try
        {
            await VisibleAsync(resultBanner, 180_000).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Assert.Fail(string.Join(
                Environment.NewLine,
                [.. browserErrors, await page.Locator(".operations-content").InnerTextAsync().ConfigureAwait(false)]));
        }
        Assert.AreEqual(
            "Calibration acquisition published durably.",
            (await resultBanner.InnerTextAsync().ConfigureAwait(false)).Trim());

        var confirmation = page.Locator("dialog:has(#calibration-activation-heading)");
        var activate = page.GetByRole(AriaRole.Button, new() { Name = "Review activate" }).First;
        await VisibleAsync(activate).ConfigureAwait(false);
        await activate.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(confirmation).ConfigureAwait(false);
        await WaitForContainedFocusAsync(page, confirmation).ConfigureAwait(false);
        await page.Locator("#calibration-activation-confirm").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "prior => document.querySelector('#calibration-active-bundle')?.textContent?.trim() !== prior",
            first.BundleId).ConfigureAwait(false);
        var secondBundleId = (await activeBundle.InnerTextAsync().ConfigureAwait(false)).Trim();
        Assert.AreNotEqual(first.BundleId, secondBundleId);
        await VisibleAsync(page.GetByText("Calibration command completed durably.", new() { Exact = true }))
            .ConfigureAwait(false);

        var rollback = page.Locator("#review-calibration-rollback");
        await VisibleAsync(rollback).ConfigureAwait(false);
        await rollback.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(confirmation).ConfigureAwait(false);
        await WaitForContainedFocusAsync(page, confirmation).ConfigureAwait(false);
        await page.Locator("#calibration-activation-confirm").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "expected => document.querySelector('#calibration-active-bundle')?.textContent?.trim() === expected",
            first.BundleId).ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Calibration command completed durably.", new() { Exact = true }))
            .ConfigureAwait(false);
        Assert.AreEqual(first.BundleId, (await activeBundle.InnerTextAsync().ConfigureAwait(false)).Trim());
        Assert.IsEmpty(browserErrors, string.Join(Environment.NewLine, browserErrors));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task AssertAnonymousAndNonOwnerAuthorizationAsync(PlaywrightDiagnostics diagnostics, Uri baseAddress)
    {
        await using (var anonymous = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = baseAddress.ToString()
        }).ConfigureAwait(false))
        {
            var page = await anonymous.NewPageAsync().ConfigureAwait(false);
            await page.GotoAsync("/").ConfigureAwait(false);
            await page.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase) &&
                url.Contains("returnUrl=", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
            Assert.AreEqual("Log in", await page.GetByRole(AriaRole.Heading, new() { Level = 1 }).InnerTextAsync().ConfigureAwait(false));

            var response = await anonymous.APIRequest.GetAsync("/api/v1/operations/gallery").ConfigureAwait(false);
            try
            {
                Assert.AreEqual(401, response.Status);
            }
            finally
            {
                await response.DisposeAsync().ConfigureAwait(false);
            }
        }

        await using var nonOwner = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = baseAddress.ToString()
        }).ConfigureAwait(false);
        var nonOwnerPage = await nonOwner.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(
            nonOwnerPage,
            CameraAgentKestrelFixture.NonOwnerEmail,
            CameraAgentKestrelFixture.NonOwnerPassword).ConfigureAwait(false);
        await nonOwnerPage.GotoAsync("/").ConfigureAwait(false);
        await nonOwnerPage.WaitForURLAsync(url => url.Contains("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        await nonOwnerPage.GotoAsync("/gallery").ConfigureAwait(false);
        await nonOwnerPage.WaitForURLAsync(url => url.Contains("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        Assert.AreEqual(
            "Access denied",
            await nonOwnerPage.GetByRole(AriaRole.Heading, new() { Level = 1 }).InnerTextAsync().ConfigureAwait(false));
        await nonOwnerPage.GotoAsync("/schedule").ConfigureAwait(false);
        await nonOwnerPage.WaitForURLAsync(url => url.Contains("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
        await nonOwnerPage.GotoAsync("/calibration").ConfigureAwait(false);
        await nonOwnerPage.WaitForURLAsync(url => url.Contains("/Account/AccessDenied", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
    }

    private static async Task AssertCalibrationAsync(IPage page)
    {
        await page.GotoAsync("/calibration").ConfigureAwait(false);
        var heading = page.GetByRole(AriaRole.Heading, new() { Name = "Calibration", Level = 1 });
        await VisibleAsync(heading).ConfigureAwait(false);
        await VisibleAsync(page.GetByText("No active references", new() { Exact = true })).ConfigureAwait(false);

        var start = page.Locator("#start-calibration-acquisition");
        var confirmation = page.Locator("dialog:has(#calibration-acquire-heading)");
        await OpenDialogAsync(start, confirmation).ConfigureAwait(false);
        Assert.AreEqual("82", await page.Locator("#cal-gain").InputValueAsync().ConfigureAwait(false));
        Assert.AreEqual("1", await page.Locator("#cal-offset").InputValueAsync().ConfigureAwait(false));
        Assert.AreEqual("-10", await page.Locator("#cal-temperature").InputValueAsync().ConfigureAwait(false));
        Assert.AreEqual("10", await page.Locator("#cal-dark").InputValueAsync().ConfigureAwait(false));
        Assert.AreEqual("5", await page.Locator("#cal-light").InputValueAsync().ConfigureAwait(false));
        await WaitForContainedFocusAsync(page, confirmation).ConfigureAwait(false);
        await AssertDialogCancelIsSynchronouslyGuardedAsync(confirmation).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement?.id === 'start-calibration-acquisition'").ConfigureAwait(false);
    }

    private static async Task AssertSchedulePreviewAsync(IPage page)
    {
        await page.GotoAsync("/schedule").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Schedule", Level = 1 })).ConfigureAwait(false);
        var activeHash = page.Locator("section[aria-labelledby='schedule-history-heading'] tr.current-row code");
        var originalActiveHash = (await activeHash.InnerTextAsync().ConfigureAwait(false)).Trim();
        var editorDialog = page.Locator("dialog.schedule-editor");
        await OpenDialogAsync(page.Locator("#schedule-edit-open"), editorDialog).ConfigureAwait(false);

        await editorDialog.Locator("nav.schedule-steps button:has-text('Processing')").ClickAsync().ConfigureAwait(false);
        await VisibleAsync(editorDialog.GetByRole(AriaRole.Heading, new() { Name = "Desired and effective graph" }))
            .ConfigureAwait(false);
        var desiredGraph = editorDialog.Locator(".pipeline-columns article").First;
        var telemetryToggle = desiredGraph.Locator("li:has(strong:text-is('Telemetry'))")
            .GetByRole(AriaRole.Button, new() { Name = "Disable" });
        await ClickAndWaitForVisibleAsync(
            telemetryToggle,
            editorDialog.GetByText("Processing step updated in the draft. Save the draft to keep it.", new() { Exact = true }))
            .ConfigureAwait(false);
        await desiredGraph.Locator("li:has(strong:text-is('Telemetry'))")
            .GetByRole(AriaRole.Button, new() { Name = "Enable" }).ClickAsync().ConfigureAwait(false);
        var calibrationToggle = desiredGraph.Locator("li:has(strong:text-is('Calibration'))")
            .GetByRole(AriaRole.Button, new() { Name = "Disable" });
        await calibrationToggle.ClickAsync().ConfigureAwait(false);
        var alert = editorDialog.Locator(".schedule-message[role='alert']");
        await VisibleAsync(alert).ConfigureAwait(false);
        await Assertions.Expect(alert).ToHaveTextAsync(
            "Disabled node 'Calibration' is required by: LocalStorage, Preview, Telemetry.").ConfigureAwait(false);
        await VisibleAsync(calibrationToggle).ConfigureAwait(false);

        await editorDialog.Locator("nav.schedule-steps button:has-text('Review')").ClickAsync().ConfigureAwait(false);
        var preview = editorDialog.GetByRole(AriaRole.Button, new() { Name = "Validate and preview" });
        await preview.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(editorDialog.GetByText("The draft is valid. Nothing has been saved yet.", new() { Exact = true }))
            .ConfigureAwait(false);
        Assert.IsGreaterThanOrEqualTo(1, await editorDialog.Locator(".schedule-preview li").CountAsync().ConfigureAwait(false));

        var editor = editorDialog.GetByLabel("Local profile JSON");
        await CollapsibleSection.EnsureOpenAsync(editorDialog.Locator("details.editor-advanced"), editor)
            .ConfigureAwait(false);
        var candidate = await editor.EvaluateAsync<string>("""
            element => {
                const profile = JSON.parse(element.value);
                profile.schedule.setpointProfiles[0].gain += 0.125;
                return JSON.stringify(profile, null, 2);
            }
            """).ConfigureAwait(false);
        await editor.FillAsync(candidate).ConfigureAwait(false);
        await editorDialog.GetByRole(AriaRole.Button, new() { Name = "Save draft", Exact = true }).ClickAsync().ConfigureAwait(false);
        await editorDialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        var reviewApply = page.GetByLabel("Saved draft").GetByRole(AriaRole.Button, new() { Name = "Review apply" });
        await page.WaitForFunctionAsync(
            "element => element === document.activeElement", await reviewApply.ElementHandleAsync().ConfigureAwait(false))
            .ConfigureAwait(false);
        await reviewApply.ClickAsync().ConfigureAwait(false);
        var confirmation = page.Locator("dialog:has(#apply-heading)");
        await VisibleAsync(confirmation).ConfigureAwait(false);
        StringAssert.StartsWith(
            (await page.Locator("#apply-heading").InnerTextAsync().ConfigureAwait(false)).Trim(),
            "Apply revision",
            StringComparison.Ordinal);
        await WaitForContainedFocusAsync(page, confirmation).ConfigureAwait(false);
        await AssertDialogCancelIsSynchronouslyGuardedAsync(confirmation).ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "element => element === document.activeElement", await reviewApply.ElementHandleAsync().ConfigureAwait(false))
            .ConfigureAwait(false);
        await reviewApply.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(confirmation).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm apply" }).ClickAsync().ConfigureAwait(false);
        await confirmation.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement?.id === 'schedule-refresh'").ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Revision applied at the capture boundary.", new() { Exact = true }))
            .ConfigureAwait(false);
        Assert.AreEqual(0, await page.GetByLabel("Saved draft").CountAsync().ConfigureAwait(false));
        Assert.AreNotEqual(originalActiveHash, (await activeHash.InnerTextAsync().ConfigureAwait(false)).Trim());

        // The override dialog takes wall-clock times in the site timezone the page reports.
        var timeZoneId = (await page.Locator("section[aria-label='Current admission'] div:has(> dt:text-is('Local timezone')) dd")
            .InnerTextAsync().ConfigureAwait(false)).Trim();
        var siteNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId));
        var overrideDialog = page.Locator("dialog:has(#schedule-override-heading)");
        await OpenDialogAsync(page.Locator("#schedule-override-open"), overrideDialog).ConfigureAwait(false);
        await overrideDialog.GetByLabel("Starts").FillAsync(
            siteNow.AddMinutes(10).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await overrideDialog.GetByLabel("Ends").FillAsync(
            siteNow.AddMinutes(20).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await overrideDialog.GetByRole(AriaRole.Button, new() { Name = "Create override" }).ClickAsync().ConfigureAwait(false);
        await overrideDialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Override created.", new() { Exact = true })).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Clear override" }).First.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Override cleared.", new() { Exact = true })).ConfigureAwait(false);

        await page.GetByRole(AriaRole.Button, new() { Name = "Review rollback" }).First.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(confirmation).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm rollback" }).ClickAsync().ConfigureAwait(false);
        await confirmation.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            """
            expected => document.querySelector("section[aria-labelledby='schedule-history-heading'] tr.current-row code")
                ?.textContent.trim() === expected
            """,
            originalActiveHash).ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Revision applied at the capture boundary.", new() { Exact = true }))
            .ConfigureAwait(false);

        await OpenDialogAsync(page.Locator("#schedule-edit-open"), editorDialog).ConfigureAwait(false);
        await editorDialog.Locator("nav.schedule-steps button:has-text('Review')").ClickAsync().ConfigureAwait(false);
        await CollapsibleSection.EnsureOpenAsync(editorDialog.Locator("details.editor-advanced"), editor)
            .ConfigureAwait(false);
        await editor.FillAsync("{}").ConfigureAwait(false);
        await preview.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(alert).ConfigureAwait(false);
        Assert.AreEqual(0, await editorDialog.Locator(".schedule-preview li").CountAsync().ConfigureAwait(false));
        Assert.IsTrue((await alert.InnerTextAsync().ConfigureAwait(false)).Contains(
            "invalid", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<LifecycleContinuity> ReadLifecycleContinuityAsync(HttpClient client)
    {
        using var response = await client.GetAsync(
            new Uri("/api/internal/deployment/lifecycle/state", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        Assert.AreEqual(200, (int)response.StatusCode, System.Text.Encoding.UTF8.GetString(body));
        using var json = JsonDocument.Parse(body);
        return new LifecycleContinuity(
            json.RootElement.GetProperty("captureControl").GetProperty("value").GetProperty("state").GetString()
                ?? string.Empty,
            json.RootElement.GetProperty("captureSequence").GetInt64());
    }

    private static byte[] CreateOwnerRecoveryAttestationProof(
        string token,
        Guid operationId,
        ReadOnlySpan<byte> nonce)
    {
        var prefix = Encoding.UTF8.GetBytes($"{OwnerRecoveryAttestationPurpose}\n{operationId:D}\n");
        var payload = new byte[prefix.Length + nonce.Length];
        prefix.CopyTo(payload, 0);
        nonce.CopyTo(payload.AsSpan(prefix.Length));
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), payload);
    }

    private static HttpRequestMessage CreateOwnerRecoveryRequest(string path, Guid operationId, byte[] payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-HVO-Recovery-Operation", operationId.ToString("D"));
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        return request;
    }

    private static byte[] CreateOwnerRecoveryCompletionPayload(string challenge, string password)
    {
        var challengeBytes = Encoding.UTF8.GetBytes(challenge);
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var payload = new byte[9 + challengeBytes.Length + passwordBytes.Length];
        payload[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), challengeBytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(5, 4), passwordBytes.Length);
        challengeBytes.CopyTo(payload, 9);
        passwordBytes.CopyTo(payload, 9 + challengeBytes.Length);
        return payload;
    }

    [TestMethod]
    [TestCategory("Manual")]
    public async Task OwnerObserverCoordinateEditIsConfirmedAndKeyboardCancellableAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1280, Height = 720 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);

        await page.GotoAsync("/operations/site").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Observatory & location", Level = 1 }))
            .ConfigureAwait(false);

        // The draft dialog states which captures keep which version before anything durable is asked for.
        var edit = page.Locator("#site-create-draft");
        await VisibleAsync(edit).ConfigureAwait(false);
        var dialog = page.Locator("dialog.site-dialog");
        await OpenDialogAsync(edit, dialog).ConfigureAwait(false);
        Assert.IsTrue(await page.EvaluateAsync<bool>(
            "() => document.querySelector('dialog.site-dialog')?.contains(document.activeElement) === true")
            .ConfigureAwait(false), "Opening the draft dialog must move focus inside it.");
        var seeded = await page.Locator("#site-latitude").InputValueAsync().ConfigureAwait(false);
        Assert.IsFalse(string.IsNullOrWhiteSpace(seeded), "The entry fields must be seeded from durable state.");
        await page.Locator("#site-latitude").FillAsync("31.500000").ConfigureAwait(false);
        StringAssert.Contains(
            await dialog.InnerTextAsync().ConfigureAwait(false),
            "keep version",
            StringComparison.Ordinal);

        // Escape is guarded, so it cancels through the component and returns focus to the trigger.
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await dialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden })
            .ConfigureAwait(false);
        Assert.AreEqual(
            "site-create-draft",
            await page.EvaluateAsync<string>("() => document.activeElement?.id || ''").ConfigureAwait(false));

        // Cancelling leaves the durable deployment version untouched.
        await page.ReloadAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#site-history-heading")).ConfigureAwait(false);
        StringAssert.Contains(
            await page.Locator("section[aria-labelledby='site-history-heading']").InnerTextAsync().ConfigureAwait(false),
            "No local location draft has been recorded",
            StringComparison.Ordinal);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Manual")]
    public async Task OwnerLocalAutomationSectionRefusesAnUnregisteredTaskTargetAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1280, Height = 720 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);

        await page.GotoAsync("/operations/automations").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Automations", Level = 1 }))
            .ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-definitions")).ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Capture Schedule remains separate.", new() { Exact = true })).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Schedule", Exact = true }).ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-schedule")).ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-schedule").InnerTextAsync().ConfigureAwait(false),
            "Only registered task types run; arbitrary commands are never accepted", StringComparison.Ordinal);
        await page.GetByRole(AriaRole.Button, new() { Name = "Run history", Exact = true }).ClickAsync().ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-runs").InnerTextAsync().ConfigureAwait(false),
            "No automation run has been recorded", StringComparison.Ordinal);
        await page.GetByRole(AriaRole.Button, new() { Name = "Definitions", Exact = true }).ClickAsync().ConfigureAwait(false);

        var store = host.Services.GetRequiredService<ILocalAutomationStore>();
        var unavailable = (await store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Registry
            .Single(item => item.TaskKind == LocalAutomationTaskKind.EnvironmentalOnDemandAcquisition);
        Assert.IsFalse(unavailable.Available, "The original fixture must keep environmental acquisition disabled.");
        Assert.IsEmpty(unavailable.Targets);
        StringAssert.Contains(unavailable.UnavailableReason!,
            "Environmental acquisition is disabled", StringComparison.Ordinal);

        var create = page.Locator("#automation-create");
        Assert.IsFalse(await create.IsDisabledAsync().ConfigureAwait(false),
            "This fixture has other available tasks, so Create must stay enabled.");
        await create.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-id")).ConfigureAwait(false);
        var task = page.Locator("#automation-task");
        var environmentalOption = task.Locator("option[value='EnvironmentalOnDemandAcquisition']");
        // Check the native option property; Playwright's enabled matcher misclassifies this option.
        await Assertions.Expect(environmentalOption).ToHaveJSPropertyAsync("disabled", true).ConfigureAwait(false);
        // A client can tamper with a disabled option; server validation must still reject it.
        await environmentalOption.EvaluateAsync("option => option.disabled = false").ConfigureAwait(false);
        await task.SelectOptionAsync(nameof(LocalAutomationTaskKind.EnvironmentalOnDemandAcquisition)).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => !document.querySelector('#automation-id').readOnly && document.querySelector('#automation-target option')?.value === ''").ConfigureAwait(false);
        Assert.AreEqual("SELECT", await page.Locator("#automation-target").EvaluateAsync<string>("node => node.tagName").ConfigureAwait(false));
        Assert.AreEqual("SELECT", await page.Locator("#automation-trigger").EvaluateAsync<string>("node => node.tagName").ConfigureAwait(false));
        Assert.AreEqual(1, await page.Locator("#automation-target option").CountAsync().ConfigureAwait(false),
            "An unavailable task must offer no target to choose.");
        await page.Locator("#automation-id").FillAsync("browser-acceptance").ConfigureAwait(false);
        await page.Locator("#automation-name").FillAsync("Browser acceptance").ConfigureAwait(false);
        await page.Locator("#automation-save").ClickAsync().ConfigureAwait(false);
        var error = page.Locator(".automation-dialog-message[role='alert']");
        await VisibleAsync(error).ConfigureAwait(false);
        var message = await error.InnerTextAsync().ConfigureAwait(false);
        StringAssert.Contains(message, "Select a registered task target", StringComparison.Ordinal);
        // A forged nonempty target must reach and show the specific unavailable-task reason too.
        await page.Locator("#automation-target").EvaluateAsync("select => select.add(new Option('forged', 'forged'))").ConfigureAwait(false);
        await page.Locator("#automation-target").SelectOptionAsync("forged").ConfigureAwait(false);
        await page.Locator("#automation-save").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(error).ToContainTextAsync(unavailable.UnavailableReason!).ConfigureAwait(false);
        Assert.AreEqual(0, await page.Locator("#automation-confirm").CountAsync().ConfigureAwait(false),
            "No confirmation may be raised for an unavailable/unregistered target.");
        var rejected = await store.GetStateAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(rejected.Definitions);
        Assert.IsEmpty(rejected.Runs);
        await page.ReloadAsync().ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-definitions")).ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-definitions").InnerTextAsync().ConfigureAwait(false),
            "No local automation is defined", StringComparison.Ordinal);
        await page.GetByRole(AriaRole.Button, new() { Name = "Run history", Exact = true }).ClickAsync().ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-runs").InnerTextAsync().ConfigureAwait(false),
            "No automation run has been recorded", StringComparison.Ordinal);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Manual")]
    public async Task OwnerLocalAutomationDefinitionIsConfirmedRecordedAndKeyboardCancellableAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        // This test opts into one on-demand-capable environmental source so the closed registry publishes
        // a target and a definition can actually be recorded through the operator's own surface.
        await using var host = await CameraAgentKestrelFixture.CreateAsync(useEnvironmentalAcquisition: true)
            .ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1280, Height = 720 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword)
            .ConfigureAwait(false);

        await page.GotoAsync("/operations/automations").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Automations", Level = 1 }))
            .ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-definitions")).ConfigureAwait(false);
        await page.Locator("#automation-create").ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-id")).ConfigureAwait(false);
        await page.Locator("#automation-task").SelectOptionAsync(nameof(LocalAutomationTaskKind.EnvironmentalOnDemandAcquisition)).ConfigureAwait(false);
        var target = page.Locator("#automation-target");
        StringAssert.Contains(await target.InnerTextAsync().ConfigureAwait(false),
            CameraAgentKestrelFixture.EnvironmentalSourceId, StringComparison.Ordinal);
        Assert.AreEqual("SELECT", await target.EvaluateAsync<string>("node => node.tagName").ConfigureAwait(false));
        Assert.AreEqual("SELECT", await page.Locator("#automation-trigger").EvaluateAsync<string>("node => node.tagName").ConfigureAwait(false));
        await page.Locator("#automation-id").FillAsync("browser-acceptance").ConfigureAwait(false);
        await page.Locator("#automation-name").FillAsync("Browser acceptance").ConfigureAwait(false);
        await page.Locator("#automation-reason").FillAsync("browser acceptance evidence").ConfigureAwait(false);
        await target.SelectOptionAsync(CameraAgentKestrelFixture.EnvironmentalSourceId).ConfigureAwait(false);
        var store = host.Services.GetRequiredService<ILocalAutomationStore>();
        var save = page.Locator("#automation-save");
        var dialog = page.Locator("dialog.automation-dialog");
        await save.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-confirm")).ConfigureAwait(false);
        Assert.IsTrue(await page.EvaluateAsync<bool>(
            "() => document.querySelector('dialog.automation-dialog')?.contains(document.activeElement) === true").ConfigureAwait(false),
            "Opening the confirmation must move focus inside it.");
        StringAssert.Contains(await dialog.InnerTextAsync().ConfigureAwait(false), "immutable revision", StringComparison.Ordinal);
        Assert.IsEmpty((await store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions,
            "Review cannot write the definition.");
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await page.Locator("#automation-confirm").WaitForAsync(new() { State = WaitForSelectorState.Detached }).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.activeElement?.id === 'automation-save'").ConfigureAwait(false);
        Assert.AreEqual("browser-acceptance", await page.Locator("#automation-id").InputValueAsync().ConfigureAwait(false));
        Assert.IsEmpty((await store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions,
            "Escape returns to the editor without recording anything.");
        await save.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-confirm")).ConfigureAwait(false);
        await page.Locator("#automation-confirm").ClickAsync().ConfigureAwait(false);
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Detached }).ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-remove-browser-acceptance")).ConfigureAwait(false);
        await page.ReloadAsync().ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await VisibleAsync(page.Locator("#automation-definitions")).ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-definitions").InnerTextAsync().ConfigureAwait(false),
            "Browser acceptance", StringComparison.Ordinal);
        Assert.AreEqual("Remove browser-acceptance", await page.Locator("#automation-remove-browser-acceptance").GetAttributeAsync("aria-label").ConfigureAwait(false));
        var history = page.Locator("details.revision-history");
        await VisibleAsync(history).ConfigureAwait(false);
        await CollapsibleSection.EnsureOpenAsync(history, history.Locator("ol")).ConfigureAwait(false);
        StringAssert.Contains(await history.InnerTextAsync().ConfigureAwait(false), "Revision 1", StringComparison.Ordinal);
        StringAssert.Contains(await history.InnerTextAsync().ConfigureAwait(false), "browser acceptance evidence", StringComparison.Ordinal);
        var recorded = (await store.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Definitions.Single();
        Assert.AreEqual(1, recorded.Version);
        Assert.AreEqual("browser-acceptance", recorded.Definition.DefinitionId);
        Assert.AreEqual(CameraAgentKestrelFixture.EnvironmentalSourceId, recorded.Definition.TaskTarget);
        Assert.AreEqual("browser acceptance evidence", recorded.History.Single().Reason);
        await page.GetByRole(AriaRole.Button, new() { Name = "Schedule", Exact = true }).ClickAsync().ConfigureAwait(false);
        StringAssert.Contains(await page.Locator("#automation-schedule").InnerTextAsync().ConfigureAwait(false),
            "Browser acceptance", StringComparison.Ordinal);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task LoginAsync(IPage page, string email, string password)
    {
        await page.GotoAsync("/Account/Login").ConfigureAwait(false);
        await page.GetByLabel("Username or email").FillAsync(email).ConfigureAwait(false);
        await page.GetByLabel("Password").FillAsync(password).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => !url.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
    }

    private sealed record LifecycleContinuity(string CaptureState, long CaptureSequence);

    private static async Task SubmitPasswordReplacementAsync(IPage page, IBrowserContext context)
    {
        var form = page.Locator("form[action='/Account/ReplaceTemporaryPassword']");
        var isValid = await form.EvaluateAsync<bool>("form => form.checkValidity()").ConfigureAwait(false);
        if (!isValid)
        {
            Assert.Fail(await ReadPasswordReplacementDiagnosticsAsync(page, context, "browser-validation")
                .ConfigureAwait(false));
        }

        var responseTask = page.WaitForResponseAsync(response =>
            response.Request.Method == "POST" &&
            new Uri(response.Url).AbsolutePath == "/Account/ReplaceTemporaryPassword");
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Replace password" }).ClickAsync()
                .ConfigureAwait(false);
            var response = await responseTask.ConfigureAwait(false);
            response.Headers.TryGetValue("location", out var location);
            var locationPath = Uri.TryCreate(location, UriKind.Absolute, out var absoluteLocation)
                ? absoluteLocation.AbsolutePath
                : location;
            if (response.Status != 302 || locationPath != "/" || new Uri(page.Url).AbsolutePath != "/")
            {
                Assert.Fail(await ReadPasswordReplacementDiagnosticsAsync(
                    page,
                    context,
                    $"post-status-{response.Status}-location-{locationPath ?? "missing"}").ConfigureAwait(false));
            }
        }
        catch (TimeoutException)
        {
            Assert.Fail(await ReadPasswordReplacementDiagnosticsAsync(page, context, "post-not-observed")
                .ConfigureAwait(false));
        }
    }

    private static async Task<string> ReadPasswordReplacementDiagnosticsAsync(
        IPage page,
        IBrowserContext context,
        string phase)
    {
        var fields = page.Locator("input[type=password]");
        var fieldLengths = new List<int>();
        var fieldNames = new List<string>();
        var browserMessages = new List<string>();
        for (var index = 0; index < await fields.CountAsync().ConfigureAwait(false); index++)
        {
            var field = fields.Nth(index);
            fieldLengths.Add((await field.InputValueAsync().ConfigureAwait(false)).Length);
            fieldNames.Add(await field.GetAttributeAsync("name").ConfigureAwait(false) ?? "missing");
            browserMessages.Add(await field.EvaluateAsync<string>("input => input.validationMessage")
                .ConfigureAwait(false));
        }
        var renderedValidation = await page.Locator("[role=alert]").AllInnerTextsAsync().ConfigureAwait(false);
        var form = page.Locator("form[action='/Account/ReplaceTemporaryPassword']");
        var formState = await form.CountAsync().ConfigureAwait(false) == 1
            ? await form.EvaluateAsync<string>(
                "form => `method=${form.method},submitDisabled=${form.querySelector('button[type=submit]')?.disabled ?? 'missing'}`")
                .ConfigureAwait(false)
            : "form-missing";
        var status = await context.APIRequest.GetAsync("/api/internal/owner-bootstrap/status").ConfigureAwait(false);
        try
        {
            return string.Join(
                "; ",
                $"phase={phase}",
                $"path={new Uri(page.Url).AbsolutePath}",
                $"fieldNames={string.Join(',', fieldNames)}",
                $"fieldLengths={string.Join(',', fieldLengths)}",
                $"browserValidation={string.Join('|', browserMessages.Where(static value => value.Length > 0))}",
                $"renderedValidation={string.Join('|', renderedValidation)}",
                $"form={formState}",
                $"bootstrapStatusCode={status.Status}");
        }
        finally
        {
            await status.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertOperationsAndCaptureControlAsync(IPage page)
    {
        await page.GotoAsync("/operations").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Operations", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await VisibleAsync(page.Locator("header.shell-header")).ConfigureAwait(false);
        await VisibleAsync(page.Locator("main#mainContent")).ConfigureAwait(false);
        await VisibleAsync(page.Locator(".ops-state-deck")).ConfigureAwait(false);
        Assert.IsFalse(string.IsNullOrWhiteSpace(
            await page.Locator(".ops-state-primary strong").InnerTextAsync().ConfigureAwait(false)));

        var action = page.Locator("#capture-action");
        await VisibleAsync(action).ConfigureAwait(false);
        var dialog = page.Locator("dialog.operations-dialog");
        await OpenDialogAsync(action, dialog).ConfigureAwait(false);
        Assert.IsTrue(await dialog.EvaluateAsync<bool>("element => element.matches(':modal') && element.contains(document.activeElement)")
            .ConfigureAwait(false));
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await dialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        Assert.AreEqual("capture-action", await page.EvaluateAsync<string>("() => document.activeElement?.id || ''").ConfigureAwait(false));

        await OpenDialogAsync(action, dialog).ConfigureAwait(false);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true }).ClickAsync().ConfigureAwait(false);
        var toast = page.Locator(".toast[role='status']");
        await VisibleAsync(toast).ConfigureAwait(false);
        StringAssert.Contains(
            await toast.InnerTextAsync().ConfigureAwait(false),
            "Current state: Paused",
            StringComparison.Ordinal);
        await page.WaitForFunctionAsync("() => document.querySelector('#capture-action')?.textContent === 'Resume capture'")
            .ConfigureAwait(false);

        await OpenDialogAsync(action, dialog).ConfigureAwait(false);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => document.querySelector('.toast[role=\"status\"]')?.textContent.includes('Current state: Running') === true")
            .ConfigureAwait(false);
    }

    private static async Task AssertCurrentSkyAsync(IPage page)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await page.GotoAsync("/").ConfigureAwait(false);
            await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Current sky", Level = 1 }))
                .ConfigureAwait(false);
            if (await page.Locator(".capture-image img").CountAsync().ConfigureAwait(false) > 0)
            {
                break;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }

        var image = page.Locator(".capture-image img");
        await VisibleAsync(image).ConfigureAwait(false);
        await page.WaitForFunctionAsync("""
            () => {
                const image = document.querySelector('.capture-image img');
                return image?.complete && image.naturalWidth > 0 && image.naturalHeight > 0;
            }
            """).ConfigureAwait(false);
        // The selector re-renders while the first captures settle, so assert the settled shape in one evaluation.
        await page.WaitForFunctionAsync(
            """
            () => document.querySelectorAll('.stage-selector button').length === 4 &&
                document.querySelectorAll('.stage-selector button[aria-pressed=true]').length === 1 &&
                document.querySelectorAll('.stage-selector button:disabled').length > 0
            """)
            .ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Link, new() { Name = "Open capture details" })).ConfigureAwait(false);

        // The full screen control puts the sky figure itself into browser full screen, and leaving full screen
        // returns focus to the control.
        var trigger = page.Locator("#current-sky-view-large");
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await trigger.ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            """
            () => document.fullscreenElement?.matches('figure.sky-figure') === true &&
                document.fullscreenElement.querySelector('img')?.naturalWidth > 0
            """).ConfigureAwait(false);
        await page.EvaluateAsync("() => document.exitFullscreen()").ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "() => document.fullscreenElement === null && document.activeElement?.id === 'current-sky-view-large'")
            .ConfigureAwait(false);
    }

    private async Task<string> AssertGalleryAsync(
        IPage page,
        IBrowserContext ownerContext,
        CameraAgentKestrelFixture host)
    {
        await page.GotoAsync("/gallery").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await AssertPageStructureAsync(page, "/gallery").ConfigureAwait(false);
        var productLabel = page.Locator(".capture-card-heading > div > span").First;
        await VisibleAsync(productLabel).ConfigureAwait(false);
        Assert.IsFalse(string.IsNullOrWhiteSpace(await productLabel.InnerTextAsync().ConfigureAwait(false)),
            "Every Archive card identifies its display product.");
        await VisibleAsync(page.GetByText("Older captures", new() { Exact = true })).ConfigureAwait(false);

        var advanced = page.Locator(".advanced-filters");
        await CollapsibleSection.EnsureOpenAsync(advanced, page.GetByLabel("Evidence origin")).ConfigureAwait(false);
        await page.GetByLabel("Evidence origin").SelectOptionAsync("Simulated").ConfigureAwait(false);
        await page.GetByLabel("Page size").SelectOptionAsync("24").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("origin=Simulated", StringComparison.Ordinal))
            .ConfigureAwait(false);
        await ReadGalleryResultsLinkAsync(page).ConfigureAwait(false);
        await AssertVisibleImagesDecodeAsync(page).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Older captures" }).ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).Query.Contains("origin=Simulated", StringComparison.Ordinal) &&
            new Uri(url).Query.Contains("cursor=", StringComparison.Ordinal)).ConfigureAwait(false);

        var (resultsUrl, detailUrl) = await ReadGalleryResultsLinkAsync(page).ConfigureAwait(false);
        var capture = await ReadGalleryCaptureAsync(page, detailUrl).ConfigureAwait(false);
        var detailLink = page.Locator($".capture-card a.capture-image[href=\"{detailUrl}\"]");
        await detailLink.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == detailUrl).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = $"Capture #{capture.CaptureSequence}", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);
        var toggle = page.Locator("#evidence-panel-Artifacts .download-menu__toggle").First;
        var download = page.Locator("#evidence-panel-Artifacts a[download][data-format='original']").First;
        await AssertKeyboardDownloadMenuAsync(page, toggle, download).ConfigureAwait(false);
        await toggle.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(download).ConfigureAwait(false);

        var image = page.Locator(".sky-image-stage img");
        await VisibleAsync(image).ConfigureAwait(false);
        Assert.IsTrue(await image.EvaluateAsync<bool>("image => image.complete && image.naturalWidth > 0").ConfigureAwait(false));
        Assert.AreEqual("contain", await image.EvaluateAsync<string>("image => getComputedStyle(image).objectFit").ConfigureAwait(false));
        Assert.IsTrue(await image.EvaluateAsync<bool>("image => image.getBoundingClientRect().width <= innerWidth && image.getBoundingClientRect().height <= innerHeight")
            .ConfigureAwait(false));

        var previewUrl = await image.GetAttributeAsync("src").ConfigureAwait(false);
        var contentUrl = await download.GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(previewUrl);
        Assert.IsNotNull(contentUrl);
        await AssertCookieProtectedContentAsync(ownerContext, previewUrl, "image/jpeg").ConfigureAwait(false);
        await AssertCookieProtectedContentAsync(ownerContext, contentUrl, null).ConfigureAwait(false);

        var bodyText = await page.Locator("body").InnerTextAsync().ConfigureAwait(false);
        foreach (var prohibited in new[]
        {
            host.Root,
            CameraAgentKestrelFixture.OwnerPassword,
            CameraAgentKestrelFixture.NonOwnerPassword,
            "leaseToken",
            "clientSecret",
            "DataProtection-Keys"
        })
        {
            Assert.IsFalse(bodyText.Contains(prohibited, StringComparison.OrdinalIgnoreCase), prohibited);
        }

        var backLink = page.GetByRole(AriaRole.Link, new() { Name = "Back to gallery results", Exact = true });
        Assert.AreEqual(resultsUrl, await backLink.GetAttributeAsync("href").ConfigureAwait(false));
        await backLink.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == resultsUrl).ConfigureAwait(false);
        TestContext.WriteLine($"Desktop pointer opened {detailUrl} (capture #{capture.CaptureSequence}, preview {previewUrl}) and returned to {resultsUrl} with the download menu open.");

        await page.SetViewportSizeAsync(390, 844).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await detailLink.PressAsync("Enter").ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == detailUrl).ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = $"Capture #{capture.CaptureSequence}", Level = 1, Exact = true }))
            .ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.Locator("#evidence-tab-Artifacts").PressAsync("Enter").ConfigureAwait(false);
        await AssertKeyboardDownloadMenuAsync(page, toggle, download).ConfigureAwait(false);
        await toggle.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(download).ConfigureAwait(false);
        await backLink.ClickAsync().ConfigureAwait(false);
        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == resultsUrl).ConfigureAwait(false);
        TestContext.WriteLine($"At 390x844, keyboard reopened {detailUrl}, tabbed to its download, and Escape restored toggle focus. Pointer returned to {resultsUrl} with the menu reopened.");
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
        return detailUrl;
    }

    private static async Task AssertDownloadMenuOutsideClicksAsync(IPage page)
    {
        var toggle = page.Locator("#evidence-panel-Artifacts .download-menu__toggle").First;
        var open = page.Locator("#evidence-panel-Artifacts .download-menu--open");
        async Task OpenAsync()
        {
            await toggle.ClickAsync().ConfigureAwait(false);
            await Assertions.Expect(open).ToHaveCountAsync(1).ConfigureAwait(false);
        }

        // At this width the open menu leaves the first row's identifiers uncovered.
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);

        // The shell footer and the page gutter are both outside .detail-page.
        await OpenAsync().ConfigureAwait(false);
        await page.Locator(".app-frame > footer").ClickAsync(new() { Position = new() { X = 2, Y = 2 } }).ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);
        await OpenAsync().ConfigureAwait(false);
        Assert.IsTrue(await page.EvaluateAsync<bool>(
            "() => !document.elementFromPoint(3, innerHeight / 2).closest('.detail-page')").ConfigureAwait(false));
        await page.Mouse.ClickAsync(3, page.ViewportSize!.Height / 2f).ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);

        // One click both closes the open menu and reaches its own target.
        await OpenAsync().ConfigureAwait(false);
        var identifiers = page.Locator("#evidence-panel-Artifacts .evidence-identifiers").First;
        await identifiers.Locator("summary").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(identifiers).ToHaveAttributeAsync("open", "").ConfigureAwait(false);
        await OpenAsync().ConfigureAwait(false);
        await page.Locator("#evidence-tab-Overview").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);
        await page.Locator("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);

        // Repeating the installation, from a second copy of the module, leaves only the newest receiver.
        await page.EvaluateAsync("""
            async () => {
                window.menuReports = [0, 0];
                for (const copy of [0, 1]) {
                    const url = new URL(`Components/Pages/GalleryDetail.razor.js?copy=${copy}`, document.baseURI).href;
                    (await import(url)).watchOutsideClicks(document.querySelector('.detail-page'),
                        { invokeMethodAsync: async () => { window.menuReports[copy]++; } });
                }
            }
            """).ConfigureAwait(false);
        await page.Locator("#capture-evidence-heading").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("0,0", await page.EvaluateAsync<string>("() => window.menuReports.join()").ConfigureAwait(false));
        await OpenAsync().ConfigureAwait(false);
        await page.Locator(".app-frame > footer").ClickAsync(new() { Position = new() { X = 2, Y = 2 } }).ConfigureAwait(false);
        Assert.AreEqual("0,1", await page.EvaluateAsync<string>("() => window.menuReports.join()").ConfigureAwait(false));

        // The first import fails on a new page instance; opening a menu on that same instance sets the listener up.
        const string moduleRequests = "**/Components/Pages/GalleryDetail*.js*";
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync(moduleRequests, async route =>
        {
            await route.AbortAsync().ConfigureAwait(false);
            failed.TrySetResult();
        }).ConfigureAwait(false);
        await page.ReloadAsync().ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await failed.Task.WaitAsync(TimeSpan.FromMilliseconds(DefaultTimeoutMilliseconds)).ConfigureAwait(false);
        await page.UnrouteAsync(moduleRequests).ConfigureAwait(false);
        await page.Locator("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);
        Assert.IsFalse(await page.EvaluateAsync<bool>(OutsideClicksWatchedScript).ConfigureAwait(false));
        await OpenAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync(OutsideClicksWatchedScript).ConfigureAwait(false);
        await page.Locator(".app-frame > footer").ClickAsync(new() { Position = new() { X = 2, Y = 2 } }).ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);
        await OpenAsync().ConfigureAwait(false);
        await identifiers.Locator("summary").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(open).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(identifiers).ToHaveAttributeAsync("open", "").ConfigureAwait(false);
    }

    private const string OutsideClicksWatchedScript =
        "() => Symbol.for('hvo.outsideClicks') in document.querySelector('.detail-page')";

    private static async Task AssertKeyboardDownloadMenuAsync(IPage page, ILocator toggle, ILocator download)
    {
        // PressAsync can target the button while its Artifacts panel is still hidden.
        await VisibleAsync(toggle).ConfigureAwait(false);
        await OpenMenuWithKeyboardAsync(toggle).ConfigureAwait(false);
        await VisibleAsync(download).ConfigureAwait(false);
        var menuId = await toggle.GetAttributeAsync("aria-controls").ConfigureAwait(false);
        Assert.IsNotNull(menuId);
        var firstDownload = page.Locator($"#{menuId} a[download]").First;
        await page.Keyboard.PressAsync("Tab").ConfigureAwait(false);
        await WaitForFocusAsync(page, firstDownload).ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await download.WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await WaitForFocusAsync(page, toggle).ConfigureAwait(false);
    }

    private static async Task ConfigureLiveArchiveCadenceAsync(string root)
    {
        // Keep acquisition and rendering concurrent without saturating the fixture's
        // projected-scene staging before the retained archive can be exercised.
        var path = Path.Combine(root, "cameraagent.browser.json");
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))!;
        const string interval = "00:00:00.5000000";
        configuration["rig"]!["pipeline"]!["captureInterval"] = interval;
        configuration["schedule"]!["setpointProfiles"]![0]!["captureInterval"] = interval;
        await File.WriteAllTextAsync(path, configuration.ToJsonString()).ConfigureAwait(false);
    }

    private static async Task WaitForLiveArchiveAsync(CameraAgentKestrelFixture host, int pageSize)
    {
        // Seed a full page of processed captures plus an older page before opening the
        // browser. Acquisition continues while navigation and rendering are exercised.
        var gallery = host.Services.GetRequiredService<ICameraAgentGallery>();
        var query = new CameraAgentGalleryQuery(PageSize: pageSize, EvidenceOrigin: GalleryEvidenceOrigin.Simulated,
            ProcessingRole: HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(DefaultTimeoutMilliseconds));
        try
        {
            while (true)
            {
                var results = await gallery.GetPageAsync(query, deadline.Token).ConfigureAwait(false);
                if (results.Items.Count == pageSize && results.NextCursor is not null)
                {
                    return;
                }
                await Task.Delay(500, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Assert.Fail($"VirtualSky did not publish more than {pageSize} processed captures within 45 seconds.");
        }
    }

    private static async Task<(string ResultsUrl, string DetailUrl)> ReadGalleryResultsLinkAsync(IPage page)
    {
        var resultsUrl = new Uri(page.Url).PathAndQuery;
        // The URL changes before the new page's cards have rendered. Select a link whose
        // decoded return target belongs to these results, including the complete cursor.
        var link = await page.WaitForFunctionAsync("""
            results => {
                const anchor = document.querySelector('#galleryGrid .capture-card a.capture-image');
                if (!anchor) return false;
                const url = new URL(anchor.href);
                return url.searchParams.get('returnUrl') === results && anchor.getAttribute('href');
            }
            """, resultsUrl).ConfigureAwait(false);
        var detailUrl = await link.JsonValueAsync<string>().ConfigureAwait(false);
        await link.DisposeAsync().ConfigureAwait(false);
        Assert.AreEqual(resultsUrl, QueryHelpers.ParseQuery(new Uri(new Uri(page.Url), detailUrl).Query)["returnUrl"].ToString());
        return (resultsUrl, detailUrl);
    }

    private static async Task<CameraAgentGalleryCapture> ReadGalleryCaptureAsync(IPage page, string detailUrl)
    {
        var captureId = Guid.Parse(new Uri(new Uri(page.Url), detailUrl).Segments[^1]);
        var response = await page.Context.APIRequest.GetAsync($"/api/v1/operations/gallery/{captureId:D}").ConfigureAwait(false);
        try
        {
            Assert.AreEqual(200, response.Status);
            var capture = JsonSerializer.Deserialize<CameraAgentGalleryCapture>(
                await response.TextAsync().ConfigureAwait(false), JsonSerializerOptions.Web);
            Assert.IsNotNull(capture);
            Assert.AreEqual(captureId, capture.CaptureId);
            return capture;
        }
        finally
        {
            await response.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertCookieProtectedContentAsync(
        IBrowserContext context,
        string relativeUrl,
        string? expectedContentType)
    {
        var response = await context.APIRequest.GetAsync(relativeUrl).ConfigureAwait(false);
        try
        {
            Assert.AreEqual(200, response.Status, relativeUrl);
            Assert.IsGreaterThan(0, (await response.BodyAsync().ConfigureAwait(false)).Length, relativeUrl);
            if (expectedContentType is not null)
            {
                Assert.IsTrue(response.Headers.TryGetValue("content-type", out var contentType));
                StringAssert.StartsWith(contentType, expectedContentType, StringComparison.OrdinalIgnoreCase);
            }
            Assert.IsTrue(response.Headers.TryGetValue("vary", out var vary));
            StringAssert.Contains(vary, "Cookie", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await response.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A hidden header label must be positioned by its table scroller, or it widens a narrow page. Leaves the page at
    /// 1440x900.
    /// </summary>
    internal static async Task AssertTableLabelsContainedAsync(IPage page, string section, string name, TestContext output)
    {
        foreach (var viewport in ResponsiveViewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            await VisibleAsync(page.Locator($"{section} .ops-table-wrap tbody tr").First).ConfigureAwait(false);
            var measured = await page.EvaluateAsync<int[]>("""
                section => {
                  const labels = [...document.querySelectorAll(`${section} .ops-table-wrap th .visually-hidden`)];
                  const escaped = labels.filter(label => !label.closest('.ops-table-wrap').contains(label.offsetParent));
                  return [labels.length, escaped.length,
                    document.documentElement.scrollWidth - document.documentElement.clientWidth];
                }
                """, section).ConfigureAwait(false);
            var description = $"{name} {viewport.Width}x{viewport.Height}";
            output.WriteLine($"{description} labels={measured[0]} escaped={measured[1]} overflow={measured[2]}px");
            Assert.IsGreaterThan(0, measured[0], $"{description} has no hidden table label to check.");
            Assert.AreEqual(0, measured[1], $"{description} has a hidden label outside its table scroller.");
            Assert.AreEqual(0, measured[2], $"{description} overflow");
        }
        await page.SetViewportSizeAsync(1440, 900).ConfigureAwait(false);
    }

    private static async Task AssertSystemNavigationAsync(IPage page)
    {
        await page.GotoAsync("/system").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Health & diagnostics", Level = 1 }))
            .ConfigureAwait(false);
        await VisibleAsync(page.Locator("section[aria-label='Health summary']")).ConfigureAwait(false);
        await AssertPageStructureAsync(page, "/system").ConfigureAwait(false);
    }

    private async Task AssertResponsiveAndAccessibleAsync(IPage page, string detailUrl)
    {
        var capture = await ReadGalleryCaptureAsync(page, detailUrl).ConfigureAwait(false);
        var viewports = new[]
        {
            new ViewportSize { Width = 1440, Height = 900 },
            new ViewportSize { Width = 820, Height = 1180 },
            new ViewportSize { Width = 390, Height = 844 },
            new ViewportSize { Width = 844, Height = 390 },
            new ViewportSize { Width = 320, Height = 700 }
        };
        // Each route is paired with the level-1 heading that names it. Asserting only that some h1
        // exists is what let the three Manage routes share the constant "Account settings": presence
        // was satisfied while none of the three had a name of its own. The operations workspace walk
        // in StandaloneW6DockerAcceptanceTests already pairs routes with names; this is that form.
        var routes = new (string Route, string Heading)[]
        {
            ("/", "Current sky"),
            ("/operations", "Operations"),
            ("/operations/quarantine?kind=RawEvidence", "Quarantine and retry browser"),
            ("/gallery?pageSize=24", "Captures"),
            (detailUrl, $"Capture #{capture.CaptureSequence}"),
            ("/schedule", "Schedule"),
            ("/calibration", "Calibration"),
            ("/operations/focus", "Focus"),
            ("/operations/health", "Health & diagnostics"),
            ("/operations/control", "System control"),
            ("/operations/software", "Software & catalog"),
            ("/operations/camera", "Camera & rig"),
            ("/operations/pipeline", "Pipeline"),
            ("/operations/environment", "Environment"),
            ("/operations/transients", "Transients"),
            ("/operations/automations", "Automations"),
            ("/operations/storage", "Storage & retention"),
            ("/operations/site", "Observatory & location"),
            ("/operations/pipeline/executions", "Processing executions"),
            ("/operations/pipeline/graphs", "Named graphs"),
            ("/operations/pipeline/graphs/new", "Pipeline builder"),
            ("/Account/Login", "Log in"),
            ("/Account/Recovery", "Recover owner access"),
            ("/Account/Manage", "Profile"),
            ("/Account/Manage/Email", "Owner email"),
            ("/Account/Manage/ChangePassword", "Change password"),
            ("/not-found", "Page not found")
        };
        // A heading that names more than one route names none of them, so the table itself is checked
        // before it is used. Without this, restoring a shared constant heading would leave the walk green.
        Assert.AreEqual(
            routes.Length,
            routes.Select(entry => entry.Heading).Distinct(StringComparer.Ordinal).Count(),
            "Two routes in the responsive walk expect the same level-1 heading.");
        foreach (var viewport in viewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height).ConfigureAwait(false);
            foreach (var (route, heading) in routes)
            {
                await page.GotoAsync(route).ConfigureAwait(false);
                if (string.Equals(route, detailUrl, StringComparison.Ordinal))
                {
                    await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
                    await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = heading, Level = 1, Exact = true }))
                        .ConfigureAwait(false);
                }
                await VisibleAsync(page.Locator("main#mainContent h1").First).ConfigureAwait(false);
                Assert.AreEqual(
                    heading,
                    (await page.Locator("main#mainContent h1").First.InnerTextAsync().ConfigureAwait(false)).Trim(),
                    $"Unexpected level-1 heading on {route} at {viewport.Width}x{viewport.Height}.");
                if (route == "/schedule")
                {
                    // The heading can render before the history table, or while Blazor replaces its prerender.
                    await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
                    await VisibleAsync(page.Locator("section[aria-labelledby='schedule-history-heading'] tr.current-row"))
                        .ConfigureAwait(false);
                    var overflow = await page.EvaluateAsync<int>(
                        "() => document.documentElement.scrollWidth - document.documentElement.clientWidth").ConfigureAwait(false);
                    TestContext.WriteLine($"Schedule {viewport.Width}x{viewport.Height} overflow={overflow}px");
                    Assert.AreEqual(0, overflow, $"Schedule overflow at {viewport.Width}x{viewport.Height}");
                }
                var overflowing = await page.EvaluateAsync<string>("""
                    () => {
                      const limit = document.documentElement.clientWidth + 1;
                      if (document.documentElement.scrollWidth <= limit) { return ''; }
                      return [...document.querySelectorAll('body *')]
                        .filter(element => element.getBoundingClientRect().right > limit)
                        .slice(0, 6)
                        .map(element => {
                          const describe = node => `${node.tagName.toLowerCase()}${node.id ? '#' + node.id : ''}${node.className && typeof node.className === 'string' && node.className.trim() ? '.' + node.className.trim().split(/\s+/).join('.') : ''}`;
                          const parents = [element.parentElement, element.parentElement?.parentElement].filter(Boolean).map(describe).join(' < ');
                          return `${describe(element)} "${(element.textContent || '').trim().slice(0, 40)}" in ${parents} right=${Math.round(element.getBoundingClientRect().right)}`;
                        })
                        .join(' | ') || `scrollWidth=${document.documentElement.scrollWidth}`;
                    }
                    """).ConfigureAwait(false);
                Assert.AreEqual(string.Empty, overflowing, $"Horizontal overflow at {viewport.Width}x{viewport.Height} on {route}: {overflowing}");
                await AssertPageStructureAsync(page, route)
                    .ConfigureAwait(false);
                await AssertComputedContrastAsync(page, route, viewport).ConfigureAwait(false);
                if (route == "/operations/quarantine?kind=RawEvidence")
                {
                    const string activeSource = ".source-nav a[aria-current='page']";
                    var link = page.Locator(activeSource);
                    Assert.AreEqual("Raw evidence quarantine and releases", await link.InnerTextAsync().ConfigureAwait(false));
                    var ratio = await AssertComputedContrastAsync(page, route, viewport, activeSource).ConfigureAwait(false);
                    TestContext.WriteLine(FormattableString.Invariant(
                        $"Quarantine active Raw evidence link at {viewport.Width}x{viewport.Height}: {ratio:F4}:1"));
                }
                if (string.Equals(route, "/", StringComparison.Ordinal))
                {
                    await AssertCurrentSkyResponsiveAsync(page, viewport).ConfigureAwait(false);
                }
                if (viewport.Width <= 390 && WorkspaceFormRoutes.Contains(route))
                {
                    var undersized = await page.EvaluateAsync<string>("""
                        () => [...document.querySelectorAll('.operations-content input:not([type=checkbox]), .operations-content select, .operations-content button, .operations-content a.btn')]
                            .filter(element => element.getClientRects().length > 0 && element.getBoundingClientRect().height < 44)
                            .slice(0, 5)
                            .map(element => `${element.tagName.toLowerCase()} "${(element.getAttribute('aria-label') || element.textContent || '').trim().slice(0, 30)}" h=${Math.round(element.getBoundingClientRect().height)}`)
                            .join(' | ')
                        """).ConfigureAwait(false);
                    Assert.AreEqual(string.Empty, undersized, $"Workspace controls under 44 CSS pixels on {route}: {undersized}");
                }
            }
        }
    }

    private static readonly HashSet<string> WorkspaceFormRoutes = new(StringComparer.Ordinal)
    {
        "/schedule", "/operations/camera", "/operations/pipeline", "/operations/automations", "/operations/storage",
        "/operations/site",
        "/operations/pipeline/executions", "/operations/pipeline/graphs", "/operations/pipeline/graphs/new"
    };

    [TestMethod]
    [TestCategory("Manual")]
    public async Task OwnerGraphEditorIsKeyboardOperableEndToEndAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);

        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureBuilderPipelineAsync).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1280, Height = 720 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);

        await page.GotoAsync("/operations/pipeline/graphs/new").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Pipeline builder", Level = 1 })).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await TabToAsync(page, "input", "Graph name").ConfigureAwait(false);
        await page.Keyboard.PressAsync("ControlOrMeta+A").ConfigureAwait(false);
        await page.Keyboard.TypeAsync("keyboard-graph").ConfigureAwait(false);
        await page.Keyboard.PressAsync("Tab").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".band-spine")).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".canvas-node.locked").First).ToBeVisibleAsync().ConfigureAwait(false);
        var palette = page.GetByRole(AriaRole.Textbox, new() { Name = "Search optional modules" });
        await palette.FillAsync("ImageQuality").ConfigureAwait(false);
        var quality = page.Locator("button[data-module='ImageQuality']");
        await quality.PressAsync("Enter").ConfigureAwait(false);
        await VisibleAsync(page.Locator(".builder-inspector").GetByRole(AriaRole.Heading, new() { Name = "Image quality" })).ConfigureAwait(false);
        await page.Locator("#builder-validate").PressAsync("Enter").ConfigureAwait(false);
        await VisibleAsync(page.GetByText("The graph compiles.", new() { Exact = true })).ConfigureAwait(false);
        await page.Locator("#builder-save").PressAsync("Enter").ConfigureAwait(false);
        await VisibleAsync(page.GetByText("Saved as an immutable draft.", new() { Exact = true })).ConfigureAwait(false);
        await page.GotoAsync("/operations/pipeline/graphs").ConfigureAwait(false);
        await VisibleAsync(page.GetByRole(AriaRole.Heading, new() { Name = "Named graphs", Level = 1 })).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var validate = page.Locator("button[id^='graph-VALIDATE-']").First;
        await VisibleAsync(validate).ConfigureAwait(false);
        await validate.FocusAsync().ConfigureAwait(false);
        await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
        var dialog = page.Locator("dialog.confirmation-panel");
        await VisibleAsync(dialog).ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "element => element.contains(document.activeElement)", await dialog.ElementHandleAsync().ConfigureAwait(false))
            .ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => (document.activeElement?.id || '').startsWith('graph-VALIDATE-')").ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task TabToAsync(IPage page, string tagName, string? accessibleName)
    {
        for (var step = 0; step < 80; step++)
        {
            await page.Keyboard.PressAsync("Tab").ConfigureAwait(false);
            var matched = await page.EvaluateAsync<bool>("""
                ([tag, name]) => {
                  const element = document.activeElement;
                  if (!element || element.tagName.toLowerCase() !== tag) { return false; }
                  if (name === null) { return true; }
                  const label = element.getAttribute('aria-label') || element.labels?.[0]?.textContent || element.textContent || '';
                  return label.trim().startsWith(name);
                }
                """, new object?[] { tagName, accessibleName }).ConfigureAwait(false);
            if (matched)
            {
                return;
            }
        }
        Assert.Fail($"No {tagName} named '{accessibleName}' was reachable by Tab.");
    }

    private static async Task AssertOperationsWorkspaceAsync(IPage page)
    {
        var originalViewport = page.ViewportSize;
        // Desktop: the grouped section sidebar is visible, marks the current section, and the drawer toggle is hidden.
        var sidebarNavigation = page.GetByRole(AriaRole.Navigation, new() { Name = "Operations navigation" });
        await VisibleAsync(sidebarNavigation).ConfigureAwait(false);
        Assert.AreEqual(
            "page",
            await sidebarNavigation.GetByRole(AriaRole.Link, new() { Name = "Schedule", Exact = true })
                .GetAttributeAsync("aria-current").ConfigureAwait(false));
        Assert.IsFalse(await page.Locator("button[aria-controls='operations-sections']").IsVisibleAsync().ConfigureAwait(false));
        foreach (var group in new[] { "Setup", "Capture", "Processing", "Automation", "Data", "System" })
        {
            await VisibleAsync(sidebarNavigation.Locator($"#operations-group-{group}")).ConfigureAwait(false);
        }

        // Narrow: the sidebar collapses behind a toggle that opens the drawer, and Escape returns focus to the toggle.
        await page.SetViewportSizeAsync(390, 844).ConfigureAwait(false);
        var toggle = page.Locator("button[aria-controls='operations-sections']");
        await VisibleAsync(toggle).ConfigureAwait(false);
        await sidebarNavigation.WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await toggle.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(sidebarNavigation).ConfigureAwait(false);
        Assert.AreEqual("true", await toggle.GetAttributeAsync("aria-expanded").ConfigureAwait(false));
        await AssertNavigationModalAsync(page, "operations-sections").ConfigureAwait(false);
        await page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await page.WaitForFunctionAsync(
            "() => document.querySelector('button[aria-controls=\"operations-sections\"]')?.getAttribute('aria-expanded') === 'false' && document.activeElement?.getAttribute('aria-controls') === 'operations-sections'")
            .ConfigureAwait(false);
        await sidebarNavigation.WaitForAsync(new() { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        await page.SetViewportSizeAsync(originalViewport?.Width ?? 1440, originalViewport?.Height ?? 900).ConfigureAwait(false);
        await VisibleAsync(sidebarNavigation).ConfigureAwait(false);
    }

    private static async Task AssertNavigationModalAsync(IPage page, string id)
    {
        var dialog = page.Locator($"#{id}");
        Assert.IsTrue(await dialog.EvaluateAsync<bool>("element => element.matches(':modal')").ConfigureAwait(false));
        for (var index = 0; index < 32; index++)
        {
            await page.Keyboard.PressAsync(index < 16 ? "Tab" : "Shift+Tab").ConfigureAwait(false);
            Assert.IsTrue(await dialog.EvaluateAsync<bool>("element => element.contains(document.activeElement)").ConfigureAwait(false), id);
        }
        await page.Locator(".shell-brand").EvaluateAsync("element => element.focus()").ConfigureAwait(false);
        Assert.IsTrue(await dialog.EvaluateAsync<bool>("element => element.contains(document.activeElement)").ConfigureAwait(false), "Background must be inert.");
    }

    private static async Task AssertCurrentSkyResponsiveAsync(IPage page, ViewportSize viewport)
    {
        var image = page.Locator(".capture-image img");
        if (await image.CountAsync().ConfigureAwait(false) > 0)
        {
            await page.WaitForFunctionAsync("""
                () => {
                  const image = document.querySelector('.capture-image img');
                  return image && getComputedStyle(image).getPropertyValue('object-fit') === 'contain' &&
                    image.getBoundingClientRect().right <= document.documentElement.clientWidth + 1;
                }
                """).ConfigureAwait(false);
        }
        if (viewport.Width <= 760 && viewport.Height > viewport.Width)
        {
            Assert.IsTrue(await page.EvaluateAsync<bool>("""
                () => document.querySelector('.current-sky-visual').getBoundingClientRect().top <=
                    document.querySelector('.current-sky-summary').getBoundingClientRect().top
                """).ConfigureAwait(false), "The image must remain visually first in narrow portrait layouts.");
        }
        if (viewport.Width <= 390)
        {
            Assert.IsTrue(await page.EvaluateAsync<bool>("""
                () => [...document.querySelectorAll('.stage-selector button, #current-sky-view-large')]
                    .filter(element => element.getClientRects().length > 0)
                    .every(element => element.getBoundingClientRect().height >= 44)
                """).ConfigureAwait(false), "Current-sky touch controls must remain at least 44 CSS pixels high.");
        }
    }

    private static async Task AssertPageStructureAsync(IPage page, string route)
    {
        Assert.AreEqual(
            1,
            await page.Locator("main").CountAsync().ConfigureAwait(false),
            $"Unexpected main landmark count on {page.Url}.");
        Assert.AreEqual(1, await page.Locator("main h1").CountAsync().ConfigureAwait(false));
        Assert.IsGreaterThan(0, await page.Locator("header").CountAsync().ConfigureAwait(false));
        Assert.IsTrue(await page.EvaluateAsync<bool>("""
            () => {
              const name = element => {
                const labelledBy = (element.getAttribute('aria-labelledby') || '')
                  .split(/\s+/)
                  .filter(Boolean)
                  .map(id => document.getElementById(id)?.textContent || '')
                  .join(' ');
                const descendantAlt = [...element.querySelectorAll('img[alt]')]
                  .map(image => image.getAttribute('alt') || '')
                  .join(' ');
                return (element.getAttribute('aria-label') || labelledBy ||
                  (element.tagName === 'IMG' ? element.getAttribute('alt') : '') ||
                  element.textContent || descendantAlt || '').trim();
              };
              // Explicit empty alt makes an image decorative; its enclosing named link carries the action.
              return [...document.querySelectorAll('a[href], button, img:not([alt=""])')]
                .filter(element => element.getClientRects().length > 0)
                .every(element => Boolean(name(element)));
            }
            """).ConfigureAwait(false));
        Assert.IsTrue(await page.EvaluateAsync<bool>("""
            () => [...document.querySelectorAll('main input, main select, main textarea')]
                .filter(element => element.getClientRects().length > 0)
                .every(element => element.labels?.length > 0 || Boolean(element.getAttribute('aria-label')))
            """).ConfigureAwait(false));
        if (route.StartsWith("/gallery?", StringComparison.Ordinal))
        {
            Assert.IsGreaterThan(0, await page.Locator("form[aria-label]").CountAsync().ConfigureAwait(false));
        }
    }

    private static async Task WaitForGalleryCapturesAsync(IPage page, int minimumCards)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await page.GotoAsync("/gallery").ConfigureAwait(false);
            await page.Locator(".gallery-state, #galleryEmpty, .prototype-gallery-grid").First.WaitForAsync().ConfigureAwait(false);
            if (await page.Locator(".capture-card").CountAsync().ConfigureAwait(false) >= minimumCards &&
                await page.GetByRole(AriaRole.Button, new() { Name = "Older captures" }).CountAsync().ConfigureAwait(false) > 0)
            {
                return;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        Assert.Fail($"The real VirtualSky pipeline did not produce {minimumCards} durable gallery captures within 45 seconds.");
    }

    private static async Task AssertVisibleImagesDecodeAsync(IPage page)
    {
        // Lazy thumbnails below the viewport have layout boxes before a request
        // starts. Scroll through the rendered cards so every image is exercised.
        foreach (var image in await page.Locator(".capture-card img").AllAsync().ConfigureAwait(false))
        {
            await image.ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
        }
        await page.WaitForFunctionAsync("""
            () => {
              const images = [...document.querySelectorAll('.capture-card img')]
                .filter(image => image.getClientRects().length > 0);
              return images.length > 0 && images.every(image => image.complete && image.naturalWidth > 0);
            }
            """).ConfigureAwait(false);
    }

    private static async Task<double> AssertComputedContrastAsync(IPage page, string route, ViewportSize viewport, string? selector = null)
    {
        var result = await page.EvaluateAsync<string>("""
            selector => {
              const parse = value => {
                const channels = (value.match(/[\d.]+/g) || []).map(Number);
                return { rgb: channels.slice(0, 3), alpha: channels.length > 3 ? channels[3] : 1 };
              };
              const over = (top, bottom) => {
                const alpha = top.alpha + bottom.alpha * (1 - top.alpha);
                return {
                  rgb: top.rgb.map((channel, index) =>
                    alpha === 0 ? 0 : (channel * top.alpha + bottom.rgb[index] * bottom.alpha * (1 - top.alpha)) / alpha),
                  alpha
                };
              };
              const backgrounds = element => {
                let colors = [{ rgb: [0, 0, 0], alpha: 0 }];
                for (let current = element; current && colors.some(color => color.alpha < 1); current = current.parentElement) {
                  const style = getComputedStyle(current);
                  const solid = parse(style.backgroundColor);
                  const gradientColors = (style.backgroundImage.match(/rgba?\([^)]+\)/g) || []).map(parse);
                  const layers = gradientColors.length > 0
                    ? gradientColors.map(gradient => over(gradient, solid))
                    : [solid];
                  colors = colors.flatMap(color => layers.map(layer => over(color, layer)));
                }
                return colors.map(color => over(color, { rgb: [255, 255, 255], alpha: 1 }));
              };
              const luminance = color => {
                const linear = color.rgb.map(value => { const c = value / 255; return c <= .04045 ? c / 12.92 : ((c + .055) / 1.055) ** 2.4; });
                return .2126 * linear[0] + .7152 * linear[1] + .0722 * linear[2];
              };
              const measure = element => {
                const style = getComputedStyle(element);
                const candidates = backgrounds(element).map(backdrop => {
                  const foreground = over(parse(style.color), backdrop);
                  const foregroundLuminance = luminance(foreground);
                  const backgroundLuminance = luminance(backdrop);
                  return {
                    ratio: (Math.max(foregroundLuminance, backgroundLuminance) + .05) /
                      (Math.min(foregroundLuminance, backgroundLuminance) + .05),
                    backdrop
                  };
                }).sort((left, right) => left.ratio - right.ratio);
                const worst = candidates[0];
                return {
                  ratio: worst.ratio,
                  foreground: style.color,
                  background: style.backgroundColor,
                  backdrop: worst.backdrop.rgb.map(Math.round).join(',')
                };
              };
              const pairs = [...document.querySelectorAll(selector ||
                'main h1, main h2, main h3, main h4, main a, main p, main dt, main dd, main label, main button:not(:disabled), main input, main select, main textarea, main code, main time, main strong, main span, main .alert, main .state-chip, main .decision-chip')]
                .filter(element => element.getClientRects().length > 0 &&
                  (['INPUT', 'SELECT', 'TEXTAREA'].includes(element.tagName) || (element.textContent || '').trim().length > 0));
              const measured = pairs.map(element => Object.assign(measure(element), {
                  element: `${element.tagName.toLowerCase()}.${[...element.classList].join('.')}`,
                  text: (element.textContent || '').trim().slice(0, 80)
                })).sort((left, right) => left.ratio - right.ratio);
              return JSON.stringify(measured[0] || { ratio: 21, element: 'none', text: '' });
            }
            """, selector).ConfigureAwait(false);
        using var measurement = JsonDocument.Parse(result);
        var minimum = measurement.RootElement.GetProperty("ratio").GetDouble();
        var element = measurement.RootElement.GetProperty("element").GetString();
        var text = measurement.RootElement.GetProperty("text").GetString();
        var foreground = measurement.RootElement.GetProperty("foreground").GetString();
        var background = measurement.RootElement.GetProperty("background").GetString();
        var backdrop = measurement.RootElement.GetProperty("backdrop").GetString();
        Assert.IsGreaterThanOrEqualTo(4.5, minimum,
            $"Visible primary text, status, and control pairs require deterministic 4.5:1 contrast. " +
            $"Route {route} at {viewport.Width}x{viewport.Height}; {element}: '{text}'; " +
            $"foreground {foreground}, background {background}, composited backdrop rgb({backdrop}).");
        return minimum;
    }

    private static async Task OpenDialogAsync(ILocator trigger, ILocator dialog)
    {
        await WaitForInteractiveShellAsync(trigger.Page).ConfigureAwait(false);
        await trigger.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(dialog).ConfigureAwait(false);
    }

    private static async Task WaitForResponsiveShellLayoutAsync(IPage page, int viewportWidth)
    {
        await page.WaitForFunctionAsync(
            """
            expectedMobile => {
              const toggle = document.querySelector('button[aria-controls="shell-menu-panel"]');
              const menu = document.querySelector('.shell-menu');
              if (!toggle || !menu || matchMedia('(max-width: 780px)').matches !== expectedMobile) return false;
              const toggleVisible = getComputedStyle(toggle).display !== 'none';
              return toggleVisible === expectedMobile &&
                (!expectedMobile || toggle.getBoundingClientRect().width <= menu.getBoundingClientRect().width + 1);
            }
            """,
            viewportWidth <= 780).ConfigureAwait(false);
    }

    private static async Task AssertDialogCancelIsSynchronouslyGuardedAsync(ILocator dialog)
    {
        await dialog.EvaluateAsync(
            """
            element => {
              globalThis.hvoLastDialogCancelWasGuarded = false;
              element.addEventListener(
                'cancel',
                event => {
                  globalThis.hvoLastDialogCancelWasGuarded =
                    event.defaultPrevented && element.dataset.hvoCancelGuarded === 'true';
                },
                { capture: true, once: true });
            }
            """).ConfigureAwait(false);
        await dialog.Page.Keyboard.PressAsync("Escape").ConfigureAwait(false);
        await dialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden }).ConfigureAwait(false);
        var guarded = await dialog.Page.EvaluateAsync<bool>(
            "() => globalThis.hvoLastDialogCancelWasGuarded === true").ConfigureAwait(false);
        Assert.IsTrue(guarded, "The native dialog cancel default must be prevented before server dispatch.");
    }

    private static async Task ClickAndWaitForVisibleAsync(ILocator trigger, ILocator result)
    {
        await WaitForInteractiveShellAsync(trigger.Page).ConfigureAwait(false);
        await trigger.ClickAsync().ConfigureAwait(false);
        await VisibleAsync(result).ConfigureAwait(false);
    }

    private static async Task OpenMenuWithKeyboardAsync(ILocator toggle)
    {
        await WaitForInteractiveShellAsync(toggle.Page).ConfigureAwait(false);
        await toggle.PressAsync("Enter").ConfigureAwait(false);
        await toggle.Page.WaitForFunctionAsync(
            "element => element.getAttribute('aria-expanded') === 'true'",
            await toggle.ElementHandleAsync().ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static Task WaitForInteractiveShellAsync(IPage page)
        => page.Locator(".app-frame[data-interactive='true']").WaitForAsync();

    private static async Task AssertFocusFitsAsync(IPage page, int width)
    {
        Assert.IsFalse(await page.EvaluateAsync<bool>(
            "() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1")
            .ConfigureAwait(false), $"Focus overflows horizontally at {width}px.");
        var clipped = await page.EvaluateAsync<string>("""
            () => [...document.querySelectorAll('.focus-workspace button, .focus-workspace input, .focus-workspace select, .operations-content .ops-panel-heading a, .operations-content .ops-panel-heading button')]
                .filter(element => element.getClientRects().length)
                .filter(element => {
                    const bounds = element.getBoundingClientRect();
                    return bounds.left < -1 || bounds.right > document.documentElement.clientWidth + 1;
                })
                .map(element => `${element.tagName}#${element.id}.${element.className} [${Math.round(element.getBoundingClientRect().left)}, ${Math.round(element.getBoundingClientRect().right)}]`)
                .join('; ')
            """).ConfigureAwait(false);
        Assert.AreEqual(string.Empty, clipped, $"Focus controls are clipped at {width}px.");
        var escaped = await page.EvaluateAsync<string>("""
            () => [...document.querySelectorAll('.focus-inspector button, .focus-inspector input, .focus-inspector select')]
                .filter(element => element.getClientRects().length)
                .filter(element => {
                    const bounds = element.getBoundingClientRect();
                    const box = element.closest('fieldset, .focus-inspector').getBoundingClientRect();
                    return bounds.left < box.left - 1 || bounds.right > box.right + 1;
                })
                .map(element => `${element.tagName}#${element.id} ${element.textContent.trim()}`)
                .join('; ')
            """).ConfigureAwait(false);
        Assert.AreEqual(string.Empty, escaped, $"Focus controls leave the inspector at {width}px.");
    }

    private static async Task WaitForFocusAsync(IPage page, ILocator locator)
        => await page.WaitForFunctionAsync(
            "element => element === document.activeElement",
            await locator.ElementHandleAsync().ConfigureAwait(false)).ConfigureAwait(false);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned HttpClient owns and disposes its socket handler.")]
    private static HttpClient CreateUnixSocketHttpClient(string socketPath)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        try
        {
            return new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = new Uri("http://localhost", UriKind.Absolute)
            };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    private static async Task WaitForContainedFocusAsync(IPage page, ILocator locator)
        => await page.WaitForFunctionAsync(
            "element => element.contains(document.activeElement)",
            await locator.ElementHandleAsync().ConfigureAwait(false)).ConfigureAwait(false);

    private static Task VisibleAsync(ILocator locator, float timeout = DefaultTimeoutMilliseconds)
        => locator.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = timeout
        });
}
