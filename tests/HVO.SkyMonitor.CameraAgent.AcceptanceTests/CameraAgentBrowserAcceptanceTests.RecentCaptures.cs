using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class CameraAgentBrowserAcceptanceTests
{
    [TestMethod]
    public async Task RecentCaptureTitleFitsBesideCheckAndAboveSiteTimeAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureLiveArchiveCadenceAsync).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new() { BaseURL = host.BaseAddress.AbsoluteUri }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForGalleryCapturesAsync(page, minimumCards: 4).ConfigureAwait(false);
        var route = await page.Locator(".capture-card .run-link").Nth(3).GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(route);
        await WaitForCompletedExecutionAsync(host, Guid.Parse(new Uri(host.BaseAddress, route).Segments[^1])).ConfigureAwait(false);
        await page.GotoAsync(route).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var card = page.Locator(".run-list .run-item:has(.status-icon.success)").First;
        await Assertions.Expect(card.Locator("strong")).ToContainTextAsync("Capture #").ConfigureAwait(false);

        // VirtualSky starts at small sequence numbers. Use the reported strings on the real run card.
        var failures = new List<string>();
        foreach (var (width, height) in new[] { (1280, 800), (1440, 900), (820, 1180), (320, 700), (390, 844) })
        {
            await page.SetViewportSizeAsync(width, height).ConfigureAwait(false);
            var result = await card.EvaluateAsync<JsonElement>("""
                async card => {
                    const title = card.querySelector('strong');
                    const time = card.querySelector('time');
                    title.textContent = 'Capture #26728';
                    time.textContent = '20 Dec 2026 07:40:40 -07:00 (America/Phoenix)';
                    await document.fonts.ready;
                    const lines = element => {
                        const range = document.createRange();
                        range.selectNodeContents(element);
                        return [...range.getClientRects()];
                    };
                    const box = card.getBoundingClientRect();
                    const icon = card.querySelector('.status-icon').getBoundingClientRect();
                    const heading = title.getBoundingClientRect();
                    const status = card.querySelector('small').getBoundingClientRect();
                    const stamp = time.getBoundingClientRect();
                    const inside = rect => rect.width > 0 && rect.height > 0 &&
                        rect.left >= box.left && rect.right <= box.right && rect.top >= box.top && rect.bottom <= box.bottom;
                    const titleLines = lines(title);
                    const timeLines = lines(time);
                    const overflow = [title, time, card, card.parentElement, card.closest('aside'), document.documentElement]
                        .filter(e => e.scrollWidth > e.clientWidth).map(e => [e.tagName, e.className, e.scrollWidth, e.clientWidth]);
                    const fits = titleLines.length === 1 && timeLines.length > 0 && overflow.length === 0 &&
                        [icon, heading, status, stamp, ...titleLines, ...timeLines].every(inside) &&
                        title.scrollHeight <= title.clientHeight && time.scrollHeight <= time.clientHeight &&
                        icon.right <= heading.left && icon.right <= stamp.left &&
                        heading.bottom <= status.top && status.bottom <= stamp.top;
                    return { fits, width: heading.width, height: heading.height, titleLines: titleLines.length,
                        timeLines: timeLines.length, cardWidth: box.width, overflow };
                }
                """).ConfigureAwait(false);
            var contrast = await AssertComputedContrastAsync(page, route, new() { Width = width, Height = height },
                ".run-item strong, .run-item small, .run-item time").ConfigureAwait(false);
            TestContext.WriteLine($"{width}x{height} {result} minimum contrast {contrast:F2}");
            if (!result.GetProperty("fits").GetBoolean()) failures.Add($"{width}x{height} {result}");
        }
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }
}
