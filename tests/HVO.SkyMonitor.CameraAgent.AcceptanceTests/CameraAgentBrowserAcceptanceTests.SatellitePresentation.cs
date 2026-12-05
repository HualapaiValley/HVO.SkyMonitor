using System.Globalization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

[TestProperty("Area", "Browser")]
public sealed partial class CameraAgentBrowserAcceptanceTests
{
    [TestMethod]
    [DataRow("seattle", "six-facts", "25544", "12:55", "25544")]
    [DataRow("hvo", "two-starlinks", "starlink", "03:55", "56838,65283")]
    public async Task SatellitePresentationFrozenPassesAsync(string site, string snapshot, string filter, string start, string objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var instant = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero) + TimeSpan.Parse(start, CultureInfo.InvariantCulture);
        var input = new SatellitePlanningFixture(site, snapshot, instant);
        var settings = input.Configuration;
        var location = settings.Observatory;
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(input.Register, scratchRoot: Path.GetTempPath()).ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new()
        {
            BaseURL = host.BaseAddress.AbsoluteUri,
            ViewportSize = new() { Width = 1200, Height = 1900 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await page.GotoAsync("/operations/site").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var planner = page.Locator(".satellite-planner");
        await planner.Locator("#satellite-filter").FillAsync(filter).ConfigureAwait(false);
        await planner.Locator("#satellite-hours").FillAsync("1").ConfigureAwait(false);
        await planner.Locator("#satellite-elevation").FillAsync("0").ConfigureAwait(false);
        await planner.GetByRole(AriaRole.Button, new() { Name = "Search passes" }).ClickAsync().ConfigureAwait(false);
        var numbers = objects.Split(',');
        await Assertions.Expect(planner.Locator("tbody tr")).ToHaveCountAsync(numbers.Length).ConfigureAwait(false);
        await Assertions.Expect(planner.Locator("tbody")).ToContainTextAsync(site == "hvo" ? "Window start (clipped)" : "Rise").ConfigureAwait(false);
        await Assertions.Expect(planner.Locator(".satellite-window")).ToContainTextAsync(location.TimeZoneId).ConfigureAwait(false);
        foreach (var number in numbers)
        {
            // Above-horizon points in the retained full-sky SVGs for the original frozen passes.
            var (name, projectedPoints) = number switch
            {
                "25544" => ("ISS (ZARYA)", 662),
                "56838" => ("STARLINK-30123", 663),
                "65283" => ("STARLINK-35015", 623),
                _ => throw new InvalidDataException($"Unknown frozen object {number}.")
            };
            await planner.GetByRole(AriaRole.Button, new() { Name = $"NORAD {number}", Exact = false }).ClickAsync().ConfigureAwait(false);
            var detail = planner.Locator(".satellite-detail");
            await Assertions.Expect(detail.Locator("h3")).ToHaveTextAsync($"{name} — full-pass planning detail").ConfigureAwait(false);
            var arc = planner.Locator(".satellite-arc");
            var paths = arc.Locator(":scope > svg .predicted-path");
            await Assertions.Expect(paths.First).ToBeVisibleAsync().ConfigureAwait(false);
            var points = await paths.First.GetAttributeAsync("points").ConfigureAwait(false);
            Assert.AreEqual(projectedPoints, points!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
            await Assertions.Expect(arc.Locator(".anchor-facts")).ToContainTextAsync("sunlight Unknown").ConfigureAwait(false);
            var solar = arc.Locator(".anchor-solar-context");
            await Assertions.Expect(solar).ToHaveCountAsync(3).ConfigureAwait(false);
            await Assertions.Expect(solar.First).ToContainTextAsync(site == "seattle" ? "sky context Twilight" : "sky context Night").ConfigureAwait(false);
            await Assertions.Expect(arc.Locator(".anchor-lunar-context")).ToHaveCountAsync(3).ConfigureAwait(false);
            var labels = arc.Locator(".arc-time-label");
            Assert.IsTrue(await labels.CountAsync().ConfigureAwait(false) is > 0 and <= 3);
            await planner.Locator("#satellite-show-labels").UncheckAsync().ConfigureAwait(false);
            await Assertions.Expect(labels).ToHaveCountAsync(0).ConfigureAwait(false);
            await Assertions.Expect(paths.First).ToHaveAttributeAsync("points", points!).ConfigureAwait(false);
            await planner.Locator("#satellite-show-labels").CheckAsync().ConfigureAwait(false);
            await planner.Locator("#satellite-show-path").UncheckAsync().ConfigureAwait(false);
            await Assertions.Expect(paths).ToHaveCountAsync(0).ConfigureAwait(false);
            await Assertions.Expect(labels.First).ToBeVisibleAsync().ConfigureAwait(false);
            await planner.Locator("#satellite-show-path").CheckAsync().ConfigureAwait(false);
            await Assertions.Expect(paths.First).ToHaveAttributeAsync("points", points!).ConfigureAwait(false);
            await RetainSatelliteScreenshotAsync(detail, $"planning-{number}").ConfigureAwait(false);
        }
        // Reproject the same instant after changing the retained site or calibrated rig.
        // The old pass and its selection belong to the previous context.
        if (site == "seattle")
        {
            input.SetConfiguration(settings with
            {
                DeploymentLocation = DeploymentLocationSnapshot.Create(site, 2, "startup-seed", null, DateTimeOffset.UnixEpoch,
                    null, location.LatitudeDegrees, location.LongitudeDegrees + .01, location.ElevationMeters, "UTC")
            });
        }
        else
        {
            input.SetConfiguration(settings with
            {
                Rig = settings.Rig with { Optics = settings.Rig.Optics with { CalibrationVersion = "browser-calibration-v2" } }
            });
        }
        await page.Locator(".site-instant button[type=submit]").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(planner.Locator(".satellite-arc, tbody tr")).ToHaveCountAsync(0).ConfigureAwait(false);
        var window = planner.Locator(".satellite-window");
        var zoneId = site == "seattle" ? "UTC" : location.TimeZoneId;
        var localOffset = TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zoneId))
            .ToString("zzz", CultureInfo.InvariantCulture);
        var utcTimestamp = instant.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        await Assertions.Expect(planner.GetByRole(AriaRole.Button, new() { Name = "Search passes" })).ToBeEnabledAsync().ConfigureAwait(false);
        await Assertions.Expect(window).ToContainTextAsync($"{localOffset} ({zoneId}) · {utcTimestamp}").ConfigureAwait(false);
        if (site == "seattle")
        {
            // Seattle's ISS pass sets at 13:09 UTC. With a zero-degree threshold the next hour is below the horizon.
            input.Now = instant.AddMinutes(20);
            await page.Locator(".site-instant button[type=submit]").ClickAsync().ConfigureAwait(false);
            await Assertions.Expect(window).ToContainTextAsync("13:15:00 UTC").ConfigureAwait(false);
            await planner.GetByRole(AriaRole.Button, new() { Name = "Search passes" }).ClickAsync().ConfigureAwait(false);
            await Assertions.Expect(planner.Locator(".satellite-summary")).ToContainTextAsync("Computation: Complete").ConfigureAwait(false);
            await Assertions.Expect(planner.Locator(".satellite-summary")).ToContainTextAsync(
                "Evaluated 1 of 1 requested objects; 0 pass products returned; 0 object failures").ConfigureAwait(false);
            await Assertions.Expect(planner.Locator("tbody tr, .satellite-arc")).ToHaveCountAsync(0).ConfigureAwait(false);
        }
        // Shift beyond the fresh element policy while retaining the original catalog and epoch.
        input.Now = instant.AddDays(3);
        await page.Locator(".site-instant button[type=submit]").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(window).ToContainTextAsync("2026-10-23").ConfigureAwait(false);
        await planner.GetByRole(AriaRole.Button, new() { Name = "Search passes" }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(planner).ToContainTextAsync("SelectionWithheld").ConfigureAwait(false);
        await Assertions.Expect(planner.Locator("tbody tr")).ToHaveCountAsync(0).ConfigureAwait(false);
        input.HasCurrentSnapshot = false;
        await planner.GetByRole(AriaRole.Button, new() { Name = "Search passes" }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(planner.Locator(".satellite-arc, .satellite-table")).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(planner.GetByRole(AriaRole.Status).First).ToContainTextAsync("local orbital data is unavailable").ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SatellitePresentationTogglesOnlyTheSelectedArchivedVirtualExposureAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var fixture = new CenteredOperationsFixture();
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync(fixture.Register,
            prepareRoot: CenteredOperationsFixture.PrepareAsync, scratchRoot: Path.GetTempPath()).ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new()
        {
            BaseURL = host.BaseAddress.AbsoluteUri,
            ViewportSize = new() { Width = 1200, Height = 900 }
        }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        var index = host.Services.GetRequiredService<ICenteredViewReadIndex>();
        CenteredView first;
        try
        {
            await fixture.StartAsync(host.Root, deadline.Token).ConfigureAwait(false);
            first = await ReadFifthAsync(CenteredViewReadiness.Waiting).ConfigureAwait(false);
        }
        finally
        {
            fixture.ReleaseSatellite.TrySetResult();
        }
        var view = await ReadFifthAsync(CenteredViewReadiness.Ready).ConfigureAwait(false);
        var reference = view.Base.Definition.Reference;
        Assert.AreEqual(first.Base.BaseId, view.Base.BaseId);
        Assert.AreNotEqual(first.Revision.RevisionId, view.Revision.RevisionId);
        var rawUrl = $"/api/v1/operations/artifacts/{reference.Input.Raw.Artifact.ArtifactId:D}/content";
        var checksum = reference.Input.Raw.Artifact.ChecksumSha256;
        Assert.AreEqual("2B36C8DE5DFA6333DE46E0725A149684DEBF5F41395887F95A1621F78BAAD3C6", checksum);
        await AssertRawAsync().ConfigureAwait(false);
        await page.GotoAsync(CenteredViewLinks.Archive(reference.Capture.CaptureId, view.Base.BaseId, view.Revision.RevisionId)).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var workspace = page.Locator(".sky-layer-workspace");
        await Assertions.Expect(workspace).ToHaveAttributeAsync("data-centered-revision", view.Revision.RevisionId).ConfigureAwait(false);
        var controls = page.Locator(".centered-layer-controls");
        const string readySatellite = "[data-layer-kind='predicted-satellites'][data-layer-readiness='Ready']";
        var row = controls.Locator(readySatellite);
        var satellite = row.Locator("input");
        var measured = controls.Locator("[data-layer-kind='measured-source-markers'] input");
        await Assertions.Expect(measured).ToBeEnabledAsync().ConfigureAwait(false);
        await Assertions.Expect(satellite).ToBeEnabledAsync().ConfigureAwait(false);
        await Assertions.Expect(row).ToContainTextAsync("#105").ConfigureAwait(false);
        await Assertions.Expect(row).ToContainTextAsync("population Unknown").ConfigureAwait(false);
        var evidence = controls.Locator($"{readySatellite} + details");
        await evidence.Locator("summary").ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(evidence).ToContainTextAsync(
            reference.ExposureStartedUtc.UtcDateTime.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        var predictedGroup = workspace.Locator("g[data-layer-kind='predicted-satellites']");
        var predictionLine = predictedGroup.Locator("line");
        var measuredGroup = workspace.Locator("g[data-layer-kind='measured-source-markers']");
        await Assertions.Expect(predictionLine).ToHaveCountAsync(1).ConfigureAwait(false);
        await Assertions.Expect(satellite).ToHaveAttributeAsync("data-layer-target", (await predictedGroup.GetAttributeAsync("id").ConfigureAwait(false))!).ConfigureAwait(false);
        await Assertions.Expect(measured).ToHaveAttributeAsync("data-layer-target", (await measuredGroup.GetAttributeAsync("id").ConfigureAwait(false))!).ConfigureAwait(false);
        await measured.CheckAsync().ConfigureAwait(false);
        await satellite.CheckAsync().ConfigureAwait(false);
        await Assertions.Expect(predictionLine).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(measuredGroup).ToBeVisibleAsync().ConfigureAwait(false);
        await measured.UncheckAsync().ConfigureAwait(false);
        await Assertions.Expect(measuredGroup).ToBeHiddenAsync().ConfigureAwait(false);
        await Assertions.Expect(predictionLine).ToBeVisibleAsync().ConfigureAwait(false);
        await RetainSatelliteScreenshotAsync(page.Locator(".sky-image-stage"), "capture-segment").ConfigureAwait(false);

        var normalInterval = evidence.Locator("dd").First;
        var summaryColor = await evidence.Locator("summary").EvaluateAsync<string>("element => getComputedStyle(element).color").ConfigureAwait(false);
        var intervalColor = await normalInterval.EvaluateAsync<string>("element => getComputedStyle(element).color").ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Open full screen image" }).ClickAsync().ConfigureAwait(false);
        var fullscreen = page.Locator("figure.sky-figure:fullscreen");
        var fullscreenEvidence = fullscreen.Locator($".fullscreen-layer-list {readySatellite} + details");
        var fullscreenSummary = fullscreenEvidence.Locator("summary");
        await fullscreenSummary.ClickAsync().ConfigureAwait(false);
        var fullscreenInterval = fullscreenEvidence.Locator("dd").First;
        await Assertions.Expect(fullscreenInterval).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(fullscreenInterval).ToHaveTextAsync(await normalInterval.InnerTextAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Assertions.Expect(fullscreenSummary).ToHaveCSSAsync("color", summaryColor).ConfigureAwait(false);
        await Assertions.Expect(fullscreenInterval).ToHaveCSSAsync("color", intervalColor).ConfigureAwait(false);
        Assert.IsTrue(await fullscreenEvidence.EvaluateAsync<bool>(
            """
            details => details.getBoundingClientRect().top >= details.previousElementSibling.getBoundingClientRect().bottom
                && details.scrollWidth <= details.clientWidth
            """).ConfigureAwait(false), "Fullscreen prediction evidence must fit beneath its satellite control.");
        await fullscreen.GetByRole(AriaRole.Button, new() { Name = "Close image" }).ClickAsync().ConfigureAwait(false);
        await Assertions.Expect(fullscreen).ToHaveCountAsync(0).ConfigureAwait(false);
        await Assertions.Expect(predictionLine).ToBeVisibleAsync().ConfigureAwait(false);

        await satellite.UncheckAsync().ConfigureAwait(false);
        await measured.CheckAsync().ConfigureAwait(false);
        await Assertions.Expect(measuredGroup).ToBeVisibleAsync().ConfigureAwait(false);
        await Assertions.Expect(predictionLine).ToBeHiddenAsync().ConfigureAwait(false);
        await RetainSatelliteScreenshotAsync(page.Locator(".sky-image-stage"), "capture-measurements").ConfigureAwait(false);
        await Assertions.Expect(workspace).ToHaveAttributeAsync("data-centered-base", view.Base.BaseId).ConfigureAwait(false);
        await AssertRawAsync().ConfigureAwait(false);
        await page.GotoAsync(CenteredViewLinks.Archive(reference.Capture.CaptureId, first.Base.BaseId, first.Revision.RevisionId)).ConfigureAwait(false);
        await Assertions.Expect(controls.Locator("[data-layer-kind='predicted-satellites'][data-layer-readiness='Pending'] input")).ToBeDisabledAsync().ConfigureAwait(false);
        await Assertions.Expect(workspace.Locator("g[data-layer-kind='predicted-satellites'] line")).ToHaveCountAsync(0).ConfigureAwait(false);
        await diagnostics.CompleteAsync().ConfigureAwait(false);

        async Task<CenteredView> ReadFifthAsync(CenteredViewReadiness readiness)
        {
            while (true)
            {
                var current = await index.ReadLastLiveAsync(fixture.Camera, deadline.Token).ConfigureAwait(false);
                if (current is not null &&
                    await index.ReadLatestSingleAsync(current.View.Base.Definition.Stream, deadline.Token).ConfigureAwait(false) is { } single &&
                    single.Base.Definition.Reference.Capture.CaptureSequence == 105 &&
                    single.Revision.Layers.Any(layer => layer.Key.Kind == CenteredOperationsFixture.SatelliteKind && layer.Readiness == readiness) &&
                    single.Revision.Layers.Any(layer => layer.Key.Kind == "measured-source-markers" && layer.Readiness == CenteredViewReadiness.Ready))
                    return single;
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token).ConfigureAwait(false);
            }
        }

        async Task AssertRawAsync()
        {
            var response = await context.APIRequest.GetAsync(rawUrl).ConfigureAwait(false);
            try
            {
                Assert.AreEqual(200, response.Status, rawUrl);
                var bytes = await response.BodyAsync().ConfigureAwait(false);
                Assert.AreEqual(38_400, bytes.Length);
                Assert.AreEqual(checksum, PayloadChecksum.ComputeSha256(bytes));
            }
            finally { await response.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private async Task RetainSatelliteScreenshotAsync(ILocator locator, string name)
    {
        var path = Path.Combine(TestContext.TestResultsDirectory!, $"{name}.png");
        await locator.EvaluateAsync("element => element.scrollIntoView({ block: 'center', behavior: 'instant' })").ConfigureAwait(false);
        await locator.ScreenshotAsync(new() { Path = path, Animations = ScreenshotAnimations.Disabled }).ConfigureAwait(false);
        TestContext.AddResultFile(path);
    }
}
