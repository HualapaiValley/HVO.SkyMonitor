using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class ObservatoryLocationBrowserAcceptanceTests
{
    [TestMethod]
    public async Task SceneSettingsBrowserPutPersistsCustomDepthAndConstellationsAcrossRestartAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: async root =>
        {
            var path = Path.Combine(root, "cameraagent.browser.json");
            var config = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))!;
            config["module"]!["options"]!["constellationIds"] = new System.Text.Json.Nodes.JsonArray("ORI");
            var projected = config["pipeline"]!["steps"]!.AsArray().Single(node => node!["type"]!.GetValue<string>() == "ProjectedScene")!;
            projected["options"] ??= new System.Text.Json.Nodes.JsonObject();
            projected["options"]!["constellationIds"] = new System.Text.Json.Nodes.JsonArray("CYG");
            await File.WriteAllTextAsync(path, config.ToJsonString()).ConfigureAwait(false);
        }).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var context = await browser.NewContextAsync(new() { BaseURL = host.BaseAddress.ToString() }).ConfigureAwait(false);
        await context.RouteAsync(url => !url.StartsWith(host.BaseAddress.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal),
            route => route.AbortAsync()).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await OpenSiteAsync(page).ConfigureAwait(false);
        Assert.AreEqual(0, await page.Locator("#site-object-limit").CountAsync().ConfigureAwait(false));
        await page.GetByRole(AriaRole.Link, new() { Name = "Pipeline → Scene settings", Exact = true }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("[aria-labelledby='scene-running-heading']"))
            .ToContainTextAsync("Pipeline constellation IDsCYG").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("[aria-labelledby='scene-running-heading']"))
            .ToContainTextAsync("VirtualSky constellation IDsORI").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-restart-required")).ToHaveCountAsync(0).ConfigureAwait(false);
        await page.Locator("#scene-depth-preset").SelectOptionAsync("Exhaustive").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-readout")).ToContainTextAsync("65536 candidates").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-readout")).ToContainTextAsync("ProjectedScene").ConfigureAwait(false);
        await page.GetByText("Advanced depth settings", new() { Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.Locator("[id='sceneContent.projectedSceneMaximumResults']").FillAsync("7500").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-preset")).ToHaveValueAsync("Custom").ConfigureAwait(false);
        await page.Locator("#scene-constellation-preset").SelectOptionAsync("Custom").ConfigureAwait(false);
        await page.Locator("#scene-constellation-ids").FillAsync("ORI, LYR").ConfigureAwait(false);
        await page.Locator("#scene-restrict-presentation").CheckAsync().ConfigureAwait(false);
        await page.Locator("#scene-presentation-ids").FillAsync("OCT").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-presentation-count")).ToHaveTextAsync("0 figures eligible for presentation").ConfigureAwait(false);

        var missingToken = await page.APIRequest.PutAsync("/api/v1/operations/settings/sceneContent", new()
        {
            DataObject = new { expectedVersion = "invalid", values = new { } }
        }).ConfigureAwait(false);
        Assert.AreEqual(400, missingToken.Status);
        Assert.IsFalse((await missingToken.TextAsync().ConfigureAwait(false)).Contains("settings.invalid", StringComparison.Ordinal),
            "Antiforgery rejects the request before group validation.");

        var put = page.WaitForResponseAsync(response => response.Request.Method == "PUT" &&
            new Uri(response.Url).AbsolutePath == "/api/v1/operations/settings/sceneContent");
        await page.Locator("#scene-save").ClickAsync().ConfigureAwait(false);
        var response = await put.ConfigureAwait(false);
        var receipt = (await response.JsonAsync().ConfigureAwait(false))!.Value;
        Assert.AreEqual(200, response.Status, receipt.ToString());
        Assert.AreEqual("PendingRestart", receipt.GetProperty("status").GetString());
        var command = JsonDocument.Parse(response.Request.PostData!);
        using (command)
        {
            var values = command.RootElement.GetProperty("values");
            Assert.AreEqual(JsonValueKind.Array, values.GetProperty("sceneContent.constellationIds").ValueKind);
            Assert.AreEqual(7500, values.GetProperty("sceneContent.projectedSceneMaximumResults").GetInt32());
        }
        await Assertions.Expect(page.Locator("#scene-restart-required")).ToBeVisibleAsync().ConfigureAwait(false);

        await host.RestartAsync().ConfigureAwait(false);
        await page.GotoAsync(new Uri(host.BaseAddress, "/operations/pipeline/scene-settings").AbsoluteUri).ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-save")).ToBeEnabledAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-restart-required")).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-preset")).ToHaveValueAsync("Custom").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-readout")).ToContainTextAsync("7500 results").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-constellation-count")).ToContainTextAsync("2 active · LYR, ORI").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-presentation-count")).ToHaveTextAsync("0 figures eligible for presentation").ConfigureAwait(false);
        await page.GotoAsync(new Uri(host.BaseAddress, "/observatory").AbsoluteUri).ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#site-active-constellations")).ToHaveTextAsync("LYR, ORI").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#site-object-limit")).ToHaveCountAsync(0).ConfigureAwait(false);
    }
}
