using System.Text.Json.Nodes;
using System.Text;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class CameraAgentBrowserAcceptanceTests
{
    [TestMethod]
    public async Task BuilderOverlayCanvasDrawsAllSixLayersAndPreservesDeepLinksAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(prepareRoot: ConfigureBuilderPipelineAsync).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await page.GotoAsync("/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-overlay")).ToHaveAttributeAsync("open", "").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".palette-module[data-module]")).ToHaveCountAsync(39).ConfigureAwait(false);
        var download = await page.RunAndWaitForDownloadAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Export", Exact = true }).ClickAsync())
            .ConfigureAwait(false);
        var exported = await File.ReadAllTextAsync(await download.PathAsync().ConfigureAwait(false)).ConfigureAwait(false);
        var document = JsonNode.Parse(exported)!;
        Assert.IsNotNull(document["x-builderLayout"]);
        Assert.IsNull(document["pipeline"]!["x-builderLayout"]);
        await page.Locator("input[type=file][aria-label='Import graph JSON']").SetInputFilesAsync(new FilePayload
        {
            Name = "pipeline-graph.json",
            MimeType = "application/json",
            Buffer = Encoding.UTF8.GetBytes(exported)
        }).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".validation-bar")).ToContainTextAsync("Graph JSON imported.").ConfigureAwait(false);
        foreach (var alias in new[]
        {
            "SceneStylePresentationLayerV1", "FrameFactsPresentationLayerV1", "CloudPresentationLayer",
            "CaptureSatelliteLayer", "WeatherCloudOverlay", "PredictedSmallBodyLayer"
        })
        {
            var node = page.Locator($".canvas-node[data-node-alias='{alias}'] .select-node").First;
            if (await node.CountAsync().ConfigureAwait(false) == 0)
                node = page.Locator($"button[data-module='{alias}']");
            await node.PressAsync("Enter").ConfigureAwait(false);
            var canvas = page.Locator($"canvas[data-preview='{alias}']");
            await Assertions.Expect(canvas).ToBeVisibleAsync().ConfigureAwait(false);
            await Assertions.Expect(page.Locator(".overlay-preview figcaption")).ToContainTextAsync("approximate").ConfigureAwait(false);
            Assert.IsTrue(await canvas.EvaluateAsync<bool>("canvas => canvas.getContext('2d').getImageData(280, 150, 1, 1).data[3] === 255")
                .ConfigureAwait(false), alias);
        }
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task ConfigureBuilderPipelineAsync(string root)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "installer-defaults-4.camera-module.json");
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(fixturePath).ConfigureAwait(false))!;
        var path = Path.Combine(root, "cameraagent.browser.json");
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))!;
        configuration["pipeline"] = fixture["pipeline"]!.DeepClone();
        await File.WriteAllTextAsync(path, configuration.ToJsonString()).ConfigureAwait(false);
    }
}
