using System.Text.Json.Nodes;
using System.Text;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        var path = Path.Combine(root, "cameraagent.browser.json");
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))!;
        configuration["pipeline"] = await ReadInstallerPipelineAsync().ConfigureAwait(false);
        await File.WriteAllTextAsync(path, configuration.ToJsonString()).ConfigureAwait(false);
    }

    private static async Task<JsonNode> ReadInstallerPipelineAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", $"{CameraConfigurationDefaultsVersion.LatestId}.camera-module.json");
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))!;
        return fixture["pipeline"]!.DeepClone();
    }

    [TestMethod]
    public async Task PipelineBuilderUsesInstallerDefaultsAndRealAutomationsAsync()
    {
        const string ownerEmail = "owner@example.com";
        var expectedPipeline = await ReadInstallerPipelineAsync().ConfigureAwait(false);
        using var stream = typeof(Program).Assembly.GetManifestResourceStream(
            $"HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder.{CameraConfigurationDefaultsVersion.LatestId}.pipeline.json");
        Assert.IsNotNull(stream);
        Assert.IsTrue(JsonNode.DeepEquals(expectedPipeline, await JsonNode.ParseAsync(stream).ConfigureAwait(false)));

        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(
            prepareRoot: ConfigureBuilderPipelineAsync, scratchRoot: Path.GetTempPath(),
            settingsOverrides: new Dictionary<string, string?> { ["LocalIdentity:AdminEmail"] = ownerEmail }).ConfigureAwait(false);
        await ConfigureBuilderAutomationsAsync(host).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync(
            ["--disable-gpu", "--disable-lcd-text", "--force-color-profile=srgb"]).ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.BaseAddress.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            DeviceScaleFactor = 1,
            ColorScheme = ColorScheme.Dark,
            Locale = "en-US",
            TimezoneId = "UTC",
            ReducedMotion = ReducedMotion.Reduce
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, ownerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await OpenBuilderAsync(page).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".palette-module[data-module='TimeLapse'] small"))
            .ToHaveTextAsync("TimeLapse · Automations").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".palette-module[data-module='NightlyProducts'] small"))
            .ToHaveTextAsync("NightlyProducts · Automations").ConfigureAwait(false);

        var apiResponse = await page.APIRequest.GetAsync("/api/v1/operations/automations/usage").ConfigureAwait(false);
        Assert.IsTrue(apiResponse.Ok, await apiResponse.TextAsync().ConfigureAwait(false));
        var usage = JsonNode.Parse(await apiResponse.TextAsync().ConfigureAwait(false))!;
        var activeRevisionId = usage["graphRevisionId"]!.GetValue<string>();
        var rows = usage["usages"]!.AsArray();
        Assert.HasCount(3, rows);
        var links = new[]
        {
            (Id: "hourly-video", Node: "$raw", Product: "Time-lapse", Name: "Hourly sky video"),
            (Id: "nightly-keogram", Node: "NightlyPreview", Product: "Keogram", Name: "Nightly horizon"),
            (Id: "nightly-trails", Node: "NightlyPreview", Product: "Star trail", Name: "Nightly trails")
        };
        foreach (var (id, node, product, name) in links)
        {
            var href = "/operations/automations?definition=" + id;
            var row = rows.Single(item => item!["definitionId"]!.GetValue<string>() == id)!;
            Assert.AreEqual(node, row["nodeId"]!.GetValue<string>());
            Assert.AreEqual(product, row["product"]!.GetValue<string>());
            Assert.AreEqual(name, row["name"]!.GetValue<string>());
            Assert.IsTrue(row["enabled"]!.GetValue<bool>());
            Assert.AreEqual(href, row["href"]!.GetValue<string>());
            var pin = page.Locator($".canvas-node[data-node-id='{node}'] a.product-pin[href='{href}']");
            await Assertions.Expect(pin).ToHaveAttributeAsync("aria-label", $"Used by {name} ({product}, enabled) on the active graph").ConfigureAwait(false);
        }
        await Assertions.Expect(page.Locator(".node-pins a")).ToHaveCountAsync(3).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".automation-breaks")).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".band-spine")).ToContainTextAsync("fixed order").ConfigureAwait(false);

        var download = await page.RunAndWaitForDownloadAsync(() => BuilderButton(page, "Export").ClickAsync()).ConfigureAwait(false);
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(await download.PathAsync().ConfigureAwait(false)).ConfigureAwait(false))!;
        Assert.IsTrue(JsonNode.DeepEquals(expectedPipeline, exported["pipeline"]), exported["pipeline"]!.ToJsonString());
        await CaptureBuilderAsync(page, "01-default-canvas-overview.png").ConfigureAwait(false);

        var search = page.GetByRole(AriaRole.Textbox, new() { Name = "Search optional modules" });
        await search.FillAsync("Splitter").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".palette-module[data-module]")).ToHaveCountAsync(1).ConfigureAwait(false);
        await search.FillAsync("i").ConfigureAwait(false);
        var splitter = page.Locator("button[data-module='Splitter']");
        await splitter.ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
        await Assertions.Expect(splitter).ToBeInViewportAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "02-palette-and-search.png").ConfigureAwait(false);
        await search.ClearAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".palette-module[data-module]")).ToHaveCountAsync(39).ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "EnvironmentPresentation").ConfigureAwait(false);
        await page.Locator(".builder-inspector").GetByText("Connections", new() { Exact = true }).ClickAsync().ConfigureAwait(false);
        await page.Locator(".builder-inspector select").Last.SelectOptionAsync("ScenePresentation").ConfigureAwait(false);
        await page.Locator(".band-presentation .band-title").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".builder-inspector")).ToContainTextAsync("Prior layer · ScenePresentation").ConfigureAwait(false);
        await CaptureBuilderAsync(page, "03-presentation-group-layers.png").ConfigureAwait(false);
        await BuilderButton(page, "Undo").ClickAsync().ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "ProjectedScene").ConfigureAwait(false);
        await page.Locator("#scene-depth-preset").ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#scene-depth-preset")).ToBeInViewportAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "04-projected-scene-embedded-settings.png").ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "CloudPresentation").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("canvas[data-preview='CloudPresentationLayer']")).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".overlay-preview figcaption")).ToContainTextAsync("approximate").ConfigureAwait(false);
        await CaptureBuilderAsync(page, "05-overlay-approximate-preview.png").ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "EnvironmentPresentation").ConfigureAwait(false);
        await page.Locator("#frame-facts > summary").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#frame-facts textarea").First).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("canvas[data-preview='FrameFactsPresentationLayerV1']")).ToBeVisibleAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "06-frame-facts-inspector-preview.png").ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "OrbitalElements").ConfigureAwait(false);
        var minimumRetention = page.Locator("#host-setting-orbitalElements\\.minimumRetentionHours");
        await Assertions.Expect(minimumRetention).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".builder-inspector")).ToContainTextAsync("Instance settings").ConfigureAwait(false);
        await CaptureBuilderAsync(page, "07-host-module-settings-lane.png").ConfigureAwait(false);
        await minimumRetention.FillAsync("49").ConfigureAwait(false);
        var settingsResponse = await page.RunAndWaitForResponseAsync(
            () => BuilderButton(page, "Save instance settings").ClickAsync(),
            response => response.Request.Method == "PUT" && new Uri(response.Url).AbsolutePath == "/api/v1/operations/settings/orbitalElements")
            .ConfigureAwait(false);
        Assert.IsTrue(settingsResponse.Ok, await settingsResponse.TextAsync().ConfigureAwait(false));
        await BuilderButton(page, "Close inspector").ClickAsync().ConfigureAwait(false);

        var sourceToggle = BuilderButton(page, "Enable NightlyPreview");
        var warnings = page.GetByRole(AriaRole.Status, new() { Name = "Scheduled automation warnings" });
        await sourceToggle.ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(warnings).ToContainTextAsync("NightlyPreview is disabled").ConfigureAwait(false);
        await Assertions.Expect(warnings.Locator("a")).ToHaveCountAsync(2).ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#builder-save")).ToBeEnabledAsync().ConfigureAwait(false);
        for (var step = 0; step < 4; step++)
            await BuilderButton(page, "Zoom in").ClickAsync().ConfigureAwait(false);
        await page.WaitForFunctionAsync("() => parseFloat(document.querySelector('.canvas-inner').style.transform.slice(6)) > 0.75").ConfigureAwait(false);
        await page.Locator(".canvas-node[data-node-id='$raw']").ScrollIntoViewIfNeededAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "08-used-by-chips-and-break-warning.png").ConfigureAwait(false);
        await warnings.GetByRole(AriaRole.Link, new() { Name = "Nightly horizon (Keogram)" }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#automation-definition-nightly-keogram")).ToHaveAttributeAsync("aria-current", "true").ConfigureAwait(false);
        await OpenBuilderAsync(page).ConfigureAwait(false);

        await SelectBuilderNodeAsync(page, "NightlyPreview").ConfigureAwait(false);
        await BuilderButton(page, "Expand").ClickAsync().ConfigureAwait(false);
        var variant = page.Locator(".builder-inspector input[id$='-outputVariant']");
        await variant.FillAsync("edited-nightly-preview").ConfigureAwait(false);
        await variant.PressAsync("Tab").ConfigureAwait(false);
        await Assertions.Expect(warnings).ToContainTextAsync("no longer produces the pinned still output").ConfigureAwait(false);
        await BuilderButton(page, "Undo").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(warnings).ToHaveCountAsync(0).ConfigureAwait(false);
        await BuilderButton(page, "Close inspector").ClickAsync().ConfigureAwait(false);

        await BuilderButton(page, "Enable CloudAssessment").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".validation-details")).ToContainTextAsync("CloudAssessment is disabled. Required by CloudPresentation").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#builder-save")).ToBeDisabledAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "09-validation-overlap-and-disabled-dep.png").ConfigureAwait(false);

        var overlap = exported.DeepClone();
        var layout = overlap["x-builderLayout"]!["nodes"]!.AsArray();
        layout.Single(item => item!["id"]!.GetValue<string>() == "CloudPresentation")!["cell"] =
            layout.Single(item => item!["id"]!.GetValue<string>() == "ScenePresentation")!["cell"]!.DeepClone();
        await ImportBuilderAsync(page, overlap).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".validation-details")).ToContainTextAsync("Presentation layers overlap").ConfigureAwait(false);
        await Assertions.Expect(page.Locator("#builder-save")).ToBeDisabledAsync().ConfigureAwait(false);

        var retired = exported.DeepClone();
        var steps = retired["pipeline"]!["steps"]!.AsArray();
        steps.Remove(steps.Single(item => item!["id"]!.GetValue<string>() == "Calibration"));
        steps.Add(JsonNode.Parse("""{"id":"RetiredAnnotation","type":"Annotation","dependsOn":["$raw"]}"""));
        await ImportBuilderAsync(page, retired).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".validation-details")).ToContainTextAsync("Ignored unsupported module 'Annotation'").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".canvas-node.locked[data-node-id='Calibration']")).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(BuilderButton(page, "Acknowledge restored spine")).ToBeVisibleAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "10-retired-module-import-notice.png").ConfigureAwait(false);

        await ImportBuilderAsync(page, exported).ConfigureAwait(false);
        await page.Locator("#builder-validate").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".validation-bar")).ToContainTextAsync("The graph compiles.").ConfigureAwait(false);
        if (await BuilderButton(page, "Show details").IsVisibleAsync().ConfigureAwait(false))
            await BuilderButton(page, "Show details").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Effective graph" })).ToBeVisibleAsync().ConfigureAwait(false);
        await CaptureBuilderAsync(page, "11-export-import-and-preview-diff.png").ConfigureAwait(false);

        await OpenBuilderAsync(page, "?from=" + Uri.EscapeDataString(activeRevisionId) + "&node=NightlyPreview").ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".builder-inspector .node-id")).ToContainTextAsync("NightlyPreview").ConfigureAwait(false);
        await Assertions.Expect(warnings).ToHaveCountAsync(0).ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    private static Task SelectBuilderNodeAsync(IPage page, string id)
        => page.Locator($".canvas-node[data-node-id='{id}'] .select-node").ClickAsync();

    private static ILocator BuilderButton(IPage page, string name)
        => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    private static async Task OpenBuilderAsync(IPage page, string query = "")
    {
        await page.GotoAsync("/operations/pipeline/graphs/new" + query).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await Assertions.Expect(page.Locator(".canvas-inner[style*='transform']")).ToBeVisibleAsync().ConfigureAwait(false);
    }

    private static Task ImportBuilderAsync(IPage page, JsonNode document)
        => page.GetByLabel("Import graph JSON").SetInputFilesAsync(new FilePayload
        {
            Name = "pipeline-graph.json",
            MimeType = "application/json",
            Buffer = Encoding.UTF8.GetBytes(document.ToJsonString())
        });

    private static async Task CaptureBuilderAsync(IPage page, string name)
    {
        var directory = Environment.GetEnvironmentVariable("HVO_PIPELINE_BUILDER_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(directory))
            return;

        Directory.CreateDirectory(directory);
        await page.Mouse.MoveAsync(0, 0).ConfigureAwait(false);
        await page.EvaluateAsync("""
            async () => {
                await document.fonts.ready;
                window.scrollTo(0, 0);
                await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            }
            """).ConfigureAwait(false);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Pipeline builder", Exact = true })).ToBeInViewportAsync().ConfigureAwait(false);
        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(directory, name),
            Animations = ScreenshotAnimations.Disabled,
            Caret = ScreenshotCaret.Hide
        }).ConfigureAwait(false);
    }

    private async Task ConfigureBuilderAutomationsAsync(CameraAgentKestrelFixture host)
    {
        var token = TestContext.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await host.Services.GetRequiredService<ICameraAgentConfigurationAccessor>().WaitForConfigurationAsync(timeout.Token).ConfigureAwait(false);
        var catalogue = host.Services.GetRequiredService<NightlyProductSourceCatalogue>();
        var source = (await catalogue.ReadAsync(token).ConfigureAwait(false)).Sources.Single(choice => choice.NodeId == "NightlyPreview");
        var settings = host.Services.GetRequiredService<OperatorSettingsFile>();
        var current = await settings.ReadAsync(token).ConfigureAwait(false);
        var write = await settings.WriteAsync(current.Version, new Dictionary<string, JsonNode?>
        {
            ["CameraAgent:TimeLapses:Enabled"] = true,
            ["CameraAgent:TimeLapses:RigProfileSha256"] = source.RigProfileSha256,
            ["CameraAgent:NightlyProducts:Enabled"] = true,
            ["CameraAgent:NightlyProducts:RigProfileSha256"] = source.RigProfileSha256,
            ["CameraAgent:NightlyProducts:SourceNodeId"] = source.NodeId,
            ["CameraAgent:NightlyProducts:SourceGraphRevisionId"] = source.GraphRevisionId,
            ["CameraAgent:NightlyProducts:SourceOutputVariant"] = source.OutputVariant,
            ["CameraAgent:NightlyProducts:SourceRecipeIdentitySha256"] = source.RecipeIdentitySha256
        }, "browser-fixture", token).ConfigureAwait(false);
        Assert.AreEqual(OperatorSettingsWriteStatus.Applied, write.Status, write.Snapshot.Problem);
        await host.RestartAsync().ConfigureAwait(false);

        var options = host.Services.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value;
        var store = host.Services.GetRequiredService<ILocalAutomationStore>();
        await SaveDefinitionAsync("hourly-video", "Hourly sky video", LocalAutomationTaskKind.TimeLapseGeneration, options.TimeLapses.Target,
            LocalAutomationSourceWindowKind.CompletedCivilHour).ConfigureAwait(false);
        await SaveDefinitionAsync("nightly-keogram", "Nightly horizon", LocalAutomationTaskKind.StillImageGeneration,
            NightlyProductPreset.Target(NightlyProductKind.Keogram, options.NightlyProducts), LocalAutomationSourceWindowKind.SunriseDay).ConfigureAwait(false);
        await SaveDefinitionAsync("nightly-trails", "Nightly trails", LocalAutomationTaskKind.StillImageGeneration,
            NightlyProductPreset.Target(NightlyProductKind.StarTrail, options.NightlyProducts), LocalAutomationSourceWindowKind.SunriseDay,
            LocalAutomationSourceSelection.DarkNightActualSources).ConfigureAwait(false);

        async Task SaveDefinitionAsync(string id, string name, LocalAutomationTaskKind kind, string target, LocalAutomationSourceWindowKind window,
            LocalAutomationSourceSelection selection = LocalAutomationSourceSelection.AllActualSources)
        {
            var result = await store.SaveAsync(new(id, name, true, kind, target, LocalAutomationTriggerKind.SourceWindowClosed, 1,
                0, id, "browser-fixture", null, new(LocalAutomationSourceWindowPolicy.CurrentVersion, window,
                    selection, TimeSpan.FromHours(3))), token).ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationCommandStatus.Applied, result.Status, $"{result.ReasonCode} {result.FieldPath}");
        }
    }
}
