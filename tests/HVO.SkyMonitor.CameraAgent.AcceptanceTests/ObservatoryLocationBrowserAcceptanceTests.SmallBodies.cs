using System.Collections.Concurrent;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class ObservatoryLocationBrowserAcceptanceTests
{
    [TestMethod]
    public async Task SmallBodyLayerIsOptInAndAnOfflineOwnerCanEditTheWatchlistAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(settingsOverrides: new Dictionary<string, string?>
        {
            ["CameraAgent:SiteMap:Enabled"] = "false",
            ["CameraAgent:" + SmallBodyOptions.SectionName + ":Enabled"] = "true"
        }).ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            ColorScheme = ColorScheme.Dark
        }).ConfigureAwait(false);
        var external = new ConcurrentQueue<string>();
        var authority = host.BaseAddress.GetLeftPart(UriPartial.Authority) + "/";
        await context.RouteAsync(url => !url.StartsWith(authority, StringComparison.OrdinalIgnoreCase), route =>
        {
            external.Enqueue(route.Request.Url);
            return route.AbortAsync();
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await OpenSiteAsync(page).ConfigureAwait(false);

        var toggle = page.GetByRole(AriaRole.Checkbox, new() { Name = "Show small-body predictions" });
        await Assertions.Expect(toggle).Not.ToBeCheckedAsync().ConfigureAwait(false);
        var card = page.GetByRole(AriaRole.Region, new() { Name = "Comets and asteroids" });
        await Assertions.Expect(card).Not.ToContainTextAsync("NASA/JPL-Caltech").ConfigureAwait(false);
        await toggle.CheckAsync().ConfigureAwait(false);
        await Assertions.Expect(card).ToContainTextAsync("Offline").ConfigureAwait(false);
        await Assertions.Expect(card).ToContainTextAsync("NASA/JPL-Caltech").ConfigureAwait(false);
        Assert.AreEqual(string.Empty, await page.EvaluateAsync<string>(OverflowingElementsScript).ConfigureAwait(false));
        await CaptureAsync(page, "small-body-offline-observatory").ConfigureAwait(false);

        await card.GetByRole(AriaRole.Link, new() { Name = "Check catalog status" }).ClickAsync().ConfigureAwait(false);
        var panel = page.GetByRole(AriaRole.Region, new() { Name = "Comet and asteroid ephemerides" });
        await Assertions.Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Refresh now" })).ToBeDisabledAsync().ConfigureAwait(false);
        await panel.GetByText("Edit watchlist", new() { Exact = true }).ClickAsync().ConfigureAwait(false);
        await panel.GetByLabel("Watchlist targets").FillAsync("20999999\n999990001 9999P").ConfigureAwait(false);
        await panel.GetByRole(AriaRole.Button, new() { Name = "Save watchlist" }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(panel.GetByText("Watchlist saved.", new() { Exact = true })).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(panel).ToContainTextAsync("2 of 32 targets").ConfigureAwait(false);
        Assert.AreEqual(string.Empty, await page.EvaluateAsync<string>(OverflowingElementsScript).ConfigureAwait(false));
        await CaptureAsync(page, "small-body-offline-software").ConfigureAwait(false);
        Assert.IsEmpty(external);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }
}
