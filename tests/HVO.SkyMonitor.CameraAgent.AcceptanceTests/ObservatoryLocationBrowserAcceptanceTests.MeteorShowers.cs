using System.Collections.Concurrent;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class ObservatoryLocationBrowserAcceptanceTests
{
    [TestMethod]
    [DataRow("annual-2027", true)]
    [DataRow("identity-only", true)]
    [DataRow("annual-2027", false)]
    public async Task MeteorShowerCardAndCatalogStatusAreLocalAndReadOnlyAsync(string snapshot, bool showCard)
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "meteor-showers", snapshot + ".json");
        var digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path).ConfigureAwait(false)));
        await using var host = await CameraAgentKestrelFixture.CreateAsync(
            configureServices: services => services.AddSingleton<TimeProvider>(new MeteorClock()),
            settingsOverrides: new Dictionary<string, string?>
            {
                ["CameraAgent:SiteMap:Enabled"] = "false",
                [MeteorShowerOptions.Section + ":Enabled"] = showCard.ToString(),
                [MeteorShowerOptions.Section + ":SnapshotPath"] = path,
                [MeteorShowerOptions.Section + ":SnapshotSha256"] = digest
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
        var card = page.Locator("[data-contract='hvo-meteor-shower-card-v1']");
        if (showCard)
        {
            await Assertions.Expect(card).ToBeVisibleAsync().ConfigureAwait(false);
            await Assertions.Expect(card).ToContainTextAsync("HVO-authored synthetic identities and published contract test inputs.")
                .ConfigureAwait(false);
            if (snapshot == "annual-2027")
            {
                await Assertions.Expect(card).ToContainTextAsync("37 nominal").ConfigureAwait(false);
                await Assertions.Expect(card).ToContainTextAsync("not an expected count for this camera or site").ConfigureAwait(false);
                await Assertions.Expect(card).ToContainTextAsync("HVO-authored synthetic annual activity for offline verification.")
                    .ConfigureAwait(false);
            }
            else
            {
                await Assertions.Expect(card).ToContainTextAsync("Activity window and ZHR unavailable (identity/radiant snapshot only")
                    .ConfigureAwait(false);
                await Assertions.Expect(card.GetByText("Idealized source ZHR", new() { Exact = true })).ToHaveCountAsync(0)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            await Assertions.Expect(card).ToHaveCountAsync(0).ConfigureAwait(false);
        }
        Assert.AreEqual(string.Empty, await page.EvaluateAsync<string>(OverflowingElementsScript).ConfigureAwait(false));
        await CaptureAsync(page, $"meteor-{snapshot}-{(showCard ? "enabled" : "disabled")}").ConfigureAwait(false);

        await page.GotoAsync("/operations/software").ConfigureAwait(false);
        var status = page.GetByRole(AriaRole.Region, new() { Name = "Meteor-shower snapshot" });
        await Assertions.Expect(status).ToContainTextAsync("Verified").ConfigureAwait(false);
        await Assertions.Expect(status).ToContainTextAsync(digest).ConfigureAwait(false);
        await Assertions.Expect(status).ToContainTextAsync(snapshot).ConfigureAwait(false);
        await Assertions.Expect(status.GetByRole(AriaRole.Button)).ToHaveCountAsync(0).ConfigureAwait(false);
        Assert.AreEqual(string.Empty, await page.EvaluateAsync<string>(OverflowingElementsScript).ConfigureAwait(false));
        await CaptureAsync(page, $"meteor-software-{snapshot}").ConfigureAwait(false);
        Assert.IsEmpty(external, $"Unexpected external browser requests: {string.Join(", ", external)}");
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private sealed class MeteorClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 1, 4, 11, 0, 0, TimeSpan.Zero);
    }
}
