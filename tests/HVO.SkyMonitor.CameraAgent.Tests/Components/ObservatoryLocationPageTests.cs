using System.Globalization;
using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.SiteProfile;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Services;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class ObservatoryLocationPageTests
{
    private const string OwnerId = "7d3c1f0e-4b2a-4c8d-9e1f-2a3b4c5d6e7f";
    private const string OwnerEmail = "owner@home.lan";
    private const string TileTemplate = "https://tile.example.test/{z}/{x}/{y}.png";
    private const string SettingsPath = "/srv/hvo/App_Data/appsettings.local.json";

    private static readonly DateTimeOffset Instant = new(2026, 3, 1, 4, 0, 0, TimeSpan.Zero);

    private static readonly string[] FixtureStarNames = ["Sirius", "Vega"];
    private static readonly string[] AddedBodyNames = ["Jupiter", "Moon"];
    private static readonly string[] FixturePillTexts = ["Lyra", "Orion, not in the image at this instant"];

    [TestMethod]
    public void ViewerSeesSiteWithoutSettingsPathOrProfileEditor()
    {
        using var context = CreateContext(canMutate: false);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-profile-heading");
        Assert.DoesNotContain(SettingsPath, cut.Markup);
        Assert.DoesNotContain(OwnerEmail, cut.Markup);
        Assert.IsEmpty(cut.FindAll($"#{ObservatoryLocationPage.ProfileTriggerId}, #site-current-sky-refresh, dialog"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DisposedDuringInventoryDoesNotResolveSettingsOrNavigate(bool unauthorized)
    {
        using var context = CreateContext();
        using var provider = new ServiceCollection().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var logger = new Mock<IErrorBoundaryLogger>();
        context.Services.AddSingleton(logger.Object);
        // Forward the optional lookup to a real scope that closes while the last read is pending.
        var resolutions = 0;
        context.Services.AddTransient<CameraAgentSettingsService>(_ =>
        {
            resolutions++;
            return scope.ServiceProvider.GetService<CameraAgentSettingsService>()!;
        });
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant)));
        var inventory = new TaskCompletionSource<OperatorUiResult<NamedRigInventory>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Mock.Get(context.Services.GetRequiredService<ICameraAgentNamedRigUiService>());
        CancellationToken received = default;
        rig.Setup(service => service.GetInventoryAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) =>
            {
                received = token;
                return new ValueTask<OperatorUiResult<NamedRigInventory>>(inventory.Task);
            });
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var original = navigation.Uri;
        var boundary = context.Render<ErrorBoundary>(parameters => parameters.AddChildContent<ObservatoryLocationPage>());
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var renders = page.RenderCount;
        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);
        scope.Dispose();
        inventory.SetResult(unauthorized
            ? OperatorUiResult<NamedRigInventory>.Failure(OperatorUiResultKind.Unauthorized, "Denied")
            : OperatorUiResult<NamedRigInventory>.Success(new([], [])));
        boundary.WaitForState(() => page.RenderCount > renders || logger.Invocations.Count != 0);
        logger.Verify(value => value.LogErrorAsync(It.IsAny<Exception>()), Times.Never);
        Assert.AreEqual(original, navigation.Uri);
        Assert.AreEqual(1, resolutions);
        Assert.IsTrue(received.IsCancellationRequested);
        Assert.Contains("Reading the site.", boundary.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("ignore")]
    [DataRow("live failure")]
    public async Task InitializationOnlyReportsLiveErrorsToTheBoundary(string outcome)
    {
        using var context = CreateContext();
        var logger = new Mock<IErrorBoundaryLogger>();
        context.Services.AddSingleton(logger.Object);
        var sky = new Mock<ICameraAgentSkyMapUiService>(MockBehavior.Strict);
        var read = new TaskCompletionSource<OperatorUiResult<CameraAgentSkyMapProjectionResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken received = default;
        sky.Setup(service => service.GetSkyMapAsync(null, It.IsAny<CancellationToken>()))
            .Returns((DateTimeOffset? _, CancellationToken token) =>
            {
                received = token;
                return new ValueTask<OperatorUiResult<CameraAgentSkyMapProjectionResult>>(
                    outcome == "cancel" ? read.Task.WaitAsync(token) : read.Task);
            });
        context.Services.AddSingleton(sky.Object);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var original = navigation.Uri;
        var boundary = context.Render<ErrorBoundary>(parameters => parameters.AddChildContent<ObservatoryLocationPage>());
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var renders = page.RenderCount;
        if (outcome == "live failure")
        {
            var failure = new ObjectDisposedException("live read");
            read.SetException(failure);
            boundary.WaitForAssertion(() => logger.Verify(value => value.LogErrorAsync(failure), Times.Once));
            return;
        }

        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);
        read.SetResult(OperatorUiResult<CameraAgentSkyMapProjectionResult>.Success(SkyMapTestData.Result(Instant)));
        // Keep the boundary mounted until ComponentBase has processed the completion.
        boundary.WaitForState(() => page.RenderCount > renders || logger.Invocations.Count != 0);
        logger.Verify(value => value.LogErrorAsync(It.IsAny<Exception>()), Times.Never);
        Assert.IsTrue(received.IsCancellationRequested);
        sky.Verify(service => service.GetManualLocationAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.AreEqual(original, navigation.Uri);
        Assert.Contains("Reading the site.", boundary.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("interval", "removed")]
    [DataRow("location", "removed")]
    [DataRow("profile", "removed")]
    [DataRow("interval", "removed conflict")]
    [DataRow("location", "removed conflict")]
    [DataRow("profile", "removed conflict")]
    [DataRow("interval", "removed denial")]
    [DataRow("location", "removed denial")]
    [DataRow("profile", "removed denial")]
    [DataRow("interval", "live")]
    [DataRow("location", "live")]
    [DataRow("profile", "live")]
    [DataRow("interval", "live failure")]
    [DataRow("location", "live failure")]
    [DataRow("profile", "live failure")]
    public async Task HeldSaveOnlyReloadsOnTheLiveRenderer(string command, string outcome)
    {
        using var context = CreateContext();
        var logger = new Mock<IErrorBoundaryLogger>();
        context.Services.AddSingleton(logger.Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<OperatorUiResult<T>> SaveAsync<T>(T saved)
        {
            started.SetResult();
            await release.Task.ConfigureAwait(false);
            return outcome switch
            {
                "removed conflict" => OperatorUiResult<T>.Failure(OperatorUiResultKind.Conflict, "Changed"),
                "removed denial" => OperatorUiResult<T>.Failure(OperatorUiResultKind.Unauthorized, "Denied"),
                _ => OperatorUiResult<T>.Success(saved)
            };
        }

        var sky = new Mock<ICameraAgentSkyMapUiService>(MockBehavior.Strict);
        var readsOnDispatcher = new List<bool>();
        sky.Setup(service => service.GetSkyMapAsync(null, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                readsOnDispatcher.Add(context.Renderer.Dispatcher.CheckAccess());
                return ValueTask.FromResult(OperatorUiResult<CameraAgentSkyMapProjectionResult>.Success(SkyMapTestData.Result(Instant)));
            });
        sky.Setup(service => service.GetManualLocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorUiResult<ManualDeploymentLocationState>.Success(ManualState()));
        sky.Setup(service => service.GetSiteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorUiResult<CameraAgentSiteView>.Success(SiteView()));
        sky.Setup(service => service.SaveCurrentSkyRefreshAsync(120, "v1", CancellationToken.None))
            .Returns(() => SaveAsync(new CameraAgentCurrentSkyRefreshSetting("v2", "120", false)));
        sky.Setup(service => service.SaveSiteProfileAsync(It.IsAny<SiteProfileValues>(), "v1", CancellationToken.None))
            .Returns(() => SaveAsync(new SiteProfileResult(SiteProfileStatus.Applied, null, null, ProfileState("v2"))));
        sky.Setup(service => service.ApplyManualLocationAsync(It.IsAny<double>(), It.IsAny<double>(), It.IsAny<double>(),
                It.IsAny<string>(), 3, 0, It.IsAny<string>(), null, CancellationToken.None))
            .Returns(() => SaveAsync(new ManualDeploymentLocationResult(ManualDeploymentLocationStatus.Applied, null, null, ManualState())));
        context.Services.AddSingleton(sky.Object);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var original = navigation.Uri;
        var boundary = context.Render<ErrorBoundary>(parameters => parameters.AddChildContent<ObservatoryLocationPage>());
        var unhandled = context.Renderer.UnhandledException;
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var save = ClickSaveAsync(page, command);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        // Let the renderer suspend the handler before completing the service call.
        await page.InvokeAsync(() => Assert.IsFalse(save.IsCompleted)).ConfigureAwait(false);
        if (outcome is "removed" or "removed conflict" or "removed denial")
            await context.DisposeComponentsAsync().ConfigureAwait(false);

        var failure = new ObjectDisposedException("live save");
        if (outcome == "live failure")
            release.SetException(failure);
        else
            release.SetResult();
        await save.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (outcome == "live failure")
            logger.Verify(value => value.LogErrorAsync(failure), Times.Once);
        if (outcome == "live")
            Assert.HasCount(1, page.FindAll(".site-message[role='status']"));
        await context.DisposeComponentsAsync().ConfigureAwait(false);
        logger.VerifyNoOtherCalls();
        Assert.IsFalse(unhandled.IsCompleted);
        Assert.AreEqual(original, navigation.Uri);
        Assert.HasCount(outcome == "live" ? 2 : 1, readsOnDispatcher);
        Assert.IsTrue(readsOnDispatcher.All(onDispatcher => onDispatcher));
    }

    [TestMethod]
    [DataRow("interval")]
    [DataRow("location")]
    [DataRow("profile")]
    public async Task HeldSaveReloadDoesNotPublishANoticeAfterDisposal(string command)
    {
        using var context = CreateContext();
        var logger = new Mock<IErrorBoundaryLogger>();
        context.Services.AddSingleton(logger.Object);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant), manual: ManualState(),
            applyResults: [OperatorUiResult<ManualDeploymentLocationResult>.Success(
                new(ManualDeploymentLocationStatus.Applied, null, null, ManualState()))],
            profileResults: [OperatorUiResult<SiteProfileResult>.Success(new(SiteProfileStatus.Applied, null, null, ProfileState()))]));
        var boundary = context.Render<ErrorBoundary>(parameters => parameters.AddChildContent<ObservatoryLocationPage>());
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var unhandled = context.Renderer.UnhandledException;
        var reload = new TaskCompletionSource<OperatorUiResult<NamedRigInventory>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock.Get(context.Services.GetRequiredService<ICameraAgentNamedRigUiService>())
            .Setup(service => service.GetInventoryAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) =>
            {
                started.SetResult(token);
                return new ValueTask<OperatorUiResult<NamedRigInventory>>(reload.Task);
            });

        var save = ClickSaveAsync(page, command);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        // Keep the page mounted so an erroneous late notice would render.
        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);
        Assert.IsTrue(token.IsCancellationRequested);
        reload.SetResult(OperatorUiResult<NamedRigInventory>.Success(new([], [])));
        await save.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsEmpty(page.FindAll(".site-message, .site-dialog-message"));
        logger.VerifyNoOtherCalls();
        Assert.IsFalse(unhandled.IsCompleted);
    }

    private static async Task ClickSaveAsync(IRenderedComponent<ObservatoryLocationPage> page, string command)
    {
        switch (command)
        {
            case "interval":
                await page.Find("#site-current-sky-refresh").ChangeAsync(new() { Value = "120" }).ConfigureAwait(false);
                await SettingsButton(page, "Save interval").ClickAsync().ConfigureAwait(false);
                break;
            case "location":
                await page.Find("#site-create-draft").ClickAsync().ConfigureAwait(false);
                await DialogButton(page, "Save location draft").ClickAsync().ConfigureAwait(false);
                break;
            case "profile":
                await page.Find("#site-edit-profile").ClickAsync().ConfigureAwait(false);
                await DialogButton(page, "Save profile").ClickAsync().ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
    }

    [TestMethod]
    public void Render_ShowsTheProfileLocationCatalogRigAndVisibleSkyWithoutIdentifiers()
    {
        using var context = CreateContext();
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState());
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-profile-heading");
        Assert.AreEqual("Observatory & location", cut.Find("h1").TextContent.Trim());
        var profile = Facts(cut, "site-profile-heading");
        Assert.AreEqual("Hualapai Valley Observatory", profile["Observatory"]);
        Assert.AreEqual("East dome", profile["Camera"]);
        Assert.AreEqual("Pat Example", profile["Owner"]);
        Assert.AreEqual("Not recorded", profile["Contact"]);
        Assert.AreEqual("35.200000° N", profile["Latitude"]);
        Assert.AreEqual("111.650000° W", profile["Longitude"]);
        Assert.AreEqual("2,100 m", profile["Elevation"]);
        Assert.AreEqual("America/Phoenix", profile["Timezone"]);
        Assert.AreEqual("Operator entered / ± 5 m", profile["Source"]);
        var catalog = Facts(cut, "site-catalog-heading");
        Assert.AreEqual("hvo-hyg-v3", catalog["Catalog"]);
        Assert.AreEqual("3.7.0", catalog["Version"]);
        Assert.AreEqual("200 brightest", catalog["Scene object limit"]);
        Assert.Contains("hvo-sky-install catalog select", cut.Markup, StringComparison.Ordinal);
        var rig = cut.Find("section[aria-labelledby='site-rig-heading']");
        Assert.Contains("Installed rig / r1", rig.TextContent, StringComparison.Ordinal);
        Assert.AreEqual("/operations/camera", rig.QuerySelector("a")!.GetAttribute("href"));
        Assert.AreEqual("2 objects", cut.Find("section.site-scene .state-chip").TextContent.Trim());
        Assert.Contains("Sirius", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Lyr", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("carries scene provenance", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Location version 1 is active.", cut.Markup, StringComparison.Ordinal);
        // Operators see names, never the identifiers the stores key on.
        Assert.DoesNotContain(OwnerId, cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("hvo-observatory", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("rig-v1", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("failed import")]
    [DataRow("late success")]
    [DataRow("failed disposal")]
    public async Task ModuleImportReportsFailuresOnceAndDisposesOnlyAcquiredModules(string outcome)
    {
        using var context = CreateContext();
        var (boundary, import, logger, _) = RenderWithPendingImport(context);
        var unhandled = context.Renderer.UnhandledException;
        var failure = new JSException(outcome);
        if (outcome == "failed import")
        {
            import.SetException(failure);
            boundary.WaitForElement(".blazor-error-boundary");
            await context.DisposeComponentsAsync().ConfigureAwait(false);
            logger.Verify(value => value.LogErrorAsync(failure), Times.Once);
            logger.VerifyNoOtherCalls();
            Assert.IsFalse(unhandled.IsCompleted);
            return;
        }

        var module = new Mock<IJSObjectReference>(MockBehavior.Strict);
        module.Setup(value => value.DisposeAsync()).Returns(() => outcome == "failed disposal"
            ? ValueTask.FromException(failure) : ValueTask.CompletedTask);
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var disposal = outcome == "late success"
            ? context.DisposeComponentsAsync()
            : page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask());
        Assert.IsFalse(disposal.IsCompleted);
        import.SetResult(module.Object);
        if (outcome == "failed disposal")
            Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<JSException>(() => disposal).ConfigureAwait(false));
        else
            await disposal.ConfigureAwait(false);
        await context.DisposeComponentsAsync().ConfigureAwait(false);
        module.Verify(value => value.DisposeAsync(), Times.Once);
        module.VerifyNoOtherCalls();
        logger.Verify(value => value.LogErrorAsync(It.IsAny<Exception>()), Times.Never);
        Assert.IsFalse(unhandled.IsCompleted);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OverlappingMapAndDialogRendersShareOneImportAndReportItsFailureOnce(bool fails)
    {
        using var context = CreateContext();
        var (boundary, import, logger, js) = RenderWithPendingImport(context);
        var unhandled = context.Renderer.UnhandledException;
        var page = boundary.FindComponent<ObservatoryLocationPage>();
        var renders = page.RenderCount;
        await page.Find("#site-create-draft").ClickAsync().ConfigureAwait(false);
        page.WaitForElement("dialog.site-dialog");
        Assert.AreEqual(renders + 1, page.RenderCount);
        js.Verify(runtime => runtime.InvokeAsync<IJSObjectReference>("import", It.IsAny<object?[]>()), Times.Once);

        var failure = new JSException("Shared import failed");
        var module = new Mock<IJSObjectReference>();
        if (fails)
            import.SetException(failure);
        else
            import.SetResult(module.Object);

        // Queue the checks behind both render continuations on the dispatcher. The first
        // boundary report alone would be too early to rule out a second one.
        await boundary.InvokeAsync(() =>
        {
            if (fails)
                logger.Verify(value => value.LogErrorAsync(failure), Times.Once);
            else
            {
                module.Verify(value => value.InvokeAsync<It.IsAnyType>("watchTiles", It.IsAny<object?[]>()), Times.Once);
                module.Verify(value => value.InvokeAsync<It.IsAnyType>("showModal", It.IsAny<object?[]>()), Times.Once);
            }
            logger.VerifyNoOtherCalls();
            Assert.IsFalse(unhandled.IsCompleted);
        }).ConfigureAwait(false);

        await context.DisposeComponentsAsync().ConfigureAwait(false);
        module.Verify(value => value.DisposeAsync(), fails ? Times.Never() : Times.Once());
        module.VerifyNoOtherCalls();
        logger.VerifyNoOtherCalls();
        Assert.IsFalse(unhandled.IsCompleted);
    }

    private static (IRenderedComponent<ErrorBoundary> Boundary, TaskCompletionSource<IJSObjectReference> Import,
        Mock<IErrorBoundaryLogger> Logger, Mock<IJSRuntime> Js) RenderWithPendingImport(BunitContext context)
    {
        var logger = new Mock<IErrorBoundaryLogger>();
        context.Services.AddSingleton(logger.Object);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var import = new TaskCompletionSource<IJSObjectReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new Mock<IJSRuntime>(MockBehavior.Strict);
        js.Setup(runtime => runtime.InvokeAsync<IJSObjectReference>("import", It.IsAny<object?[]>()))
            .Returns(new ValueTask<IJSObjectReference>(import.Task));
        context.Services.AddSingleton(js.Object);
        var boundary = context.Render<ErrorBoundary>(parameters => parameters.AddChildContent<ObservatoryLocationPage>());
        boundary.WaitForAssertion(() => js.Verify(runtime =>
            runtime.InvokeAsync<IJSObjectReference>("import", It.IsAny<object?[]>()), Times.Once));
        return (boundary, import, logger, js);
    }

    [TestMethod]
    public void Render_WithTheOnlineMapEnabled_PlacesBrowserLoadedTilesAroundThePin()
    {
        using var context = CreateContext();
        var module = context.JSInterop.SetupModule("./Components/Pages/ObservatoryLocationPage.razor.js");
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement(".site-map-tiles");
        var tiles = cut.FindAll(".site-map-tiles img");
        Assert.HasCount(15, tiles);
        Assert.IsTrue(tiles.All(static tile => tile.GetAttribute("src")!.StartsWith(
            "https://tile.example.test/13/", StringComparison.Ordinal)));
        Assert.HasCount(1, tiles.Where(static tile => tile.GetAttribute("src") == "https://tile.example.test/13/1555/3239.png").ToArray());
        Assert.AreEqual("Hualapai Valley Observatory", cut.Find(".ops-map-label").TextContent);
        var attribution = cut.Find("a.site-map-attribution");
        Assert.AreEqual("https://www.openstreetmap.org/copyright", attribution.GetAttribute("href"));
        Assert.AreEqual("noopener noreferrer", attribution.GetAttribute("rel"));
        Assert.Contains("loaded by your browser from tile.example.test", cut.Markup, StringComparison.Ordinal);
        // The tile watcher is what swaps a blocked or offline mosaic for the schematic.
        module.VerifyInvoke("watchTiles");
    }

    [TestMethod]
    public void Render_WithTheOnlineMapDisabled_ShowsOnlyTheOfflineSchematic()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant), manual: ManualState(), site: SiteView(mapEnabled: false)));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement(".ops-map");
        Assert.IsEmpty(cut.FindAll("img"));
        Assert.IsEmpty(cut.FindAll("iframe"));
        Assert.IsEmpty(cut.FindAll("a.site-map-attribution"));
        Assert.HasCount(1, cut.FindAll(".ops-map-pin"));
        Assert.Contains("online map is turned off", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Render_AtLowZoomsWhereColumnsWrap_KeepsEveryTilePlacedAcrossChanges()
    {
        using var context = CreateContext();
        context.JSInterop.SetupModule("./Components/Pages/ObservatoryLocationPage.razor.js");
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState(), site: SiteView(zoom: 1));
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement(".site-map-tiles");
        AssertEveryPositionPlaced(10);

        // A changed tile set is diffed against the previous one, which is where repeated tile addresses collide.
        service.Site = SiteView(zoom: 2);
        RefreshButton(cut).Click();
        AssertEveryPositionPlaced(15);
        service.Site = SiteView(zoom: 1);
        RefreshButton(cut).Click();
        AssertEveryPositionPlaced(10);

        void AssertEveryPositionPlaced(int expected)
        {
            var tiles = cut.FindAll(".site-map-tiles img");
            Assert.HasCount(expected, tiles);
            // Five columns span more than the whole world at these zooms, so one tile address fills several positions.
            Assert.IsLessThan(expected, tiles.Select(static tile => tile.GetAttribute("src")).Distinct(StringComparer.Ordinal).Count());
            Assert.AreEqual(expected, tiles.Select(static tile => tile.GetAttribute("style")).Distinct(StringComparer.Ordinal).Count());
        }
    }

    [TestMethod]
    public void ComputeTiles_WrapsColumnsAcrossTheAntimeridianAndSkipsRowsOffTheWorld()
    {
        var tiles = ObservatoryLocationPage.ComputeTiles(0, 179.9, "{z}/{x}/{y}", 1);

        // Zoom 1 is two tiles square: the equator is the top of row 1, so the row below it is off the world
        // and the five columns either side of the antimeridian wrap onto the only two that exist.
        Assert.HasCount(10, tiles);
        Assert.IsTrue(tiles.All(static tile => tile.Source.StartsWith("1/", StringComparison.Ordinal)));
        Assert.IsFalse(tiles.Any(static tile => tile.Source.EndsWith("/2", StringComparison.Ordinal)));
        Assert.IsFalse(tiles.Any(static tile => tile.Source.Contains("/-", StringComparison.Ordinal)));
        Assert.HasCount(5, tiles.Where(static tile => tile.Source == "1/0/0" || tile.Source == "1/1/0").ToArray());
        // The pin is at the mosaic origin, so exactly one tile covers it.
        var centre = tiles.Single(static tile => tile.Left <= 0 && tile.Left > -256 && tile.Top <= 0 && tile.Top > -256);
        Assert.AreEqual("1/1/1", centre.Source);
    }

    [TestMethod]
    public void Paging_ShowsTwentyFiveRowsAtATimeAndHighlightsThatPageOnTheDial()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(ManyObjects(30), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("nav.site-pager");

        Assert.HasCount(25, cut.FindAll("section.site-scene tbody tr"));
        Assert.AreEqual("1-25 of 30", cut.Find("nav.site-pager [role='status']").TextContent);
        Assert.IsTrue(PagerButton(cut, "Previous").HasAttribute("disabled"));
        Assert.HasCount(30, cut.FindAll("svg.site-dial circle.site-dial-object"));
        Assert.HasCount(25, cut.FindAll("svg.site-dial circle.site-dial-object.on-page"));
        // Brightest first by default.
        Assert.AreEqual("Star 00", FirstObject(cut));

        PagerButton(cut, "Next").Click();

        Assert.HasCount(5, cut.FindAll("section.site-scene tbody tr"));
        Assert.AreEqual("26-30 of 30", cut.Find("nav.site-pager [role='status']").TextContent);
        Assert.IsTrue(PagerButton(cut, "Next").HasAttribute("disabled"));
        Assert.HasCount(5, cut.FindAll("svg.site-dial circle.site-dial-object.on-page"));
    }

    [TestMethod]
    public void Sorting_TogglesDirectionOnTheSameColumnAndAnnouncesIt()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(ManyObjects(30), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("nav.site-pager");
        PagerButton(cut, "Next").Click();

        SortButton(cut, "Magnitude").Click();

        // Sorting returns to the first page, and the brightest-first order reverses.
        Assert.AreEqual("1-25 of 30", cut.Find("nav.site-pager [role='status']").TextContent);
        Assert.AreEqual("Star 29", FirstObject(cut));
        Assert.AreEqual("descending", SortButton(cut, "Magnitude").ParentElement!.GetAttribute("aria-sort"));
        Assert.Contains("sorted by magnitude, descending", cut.Find("section.site-scene caption").TextContent, StringComparison.Ordinal);

        SortButton(cut, "Altitude").Click();

        Assert.AreEqual("ascending", SortButton(cut, "Altitude").ParentElement!.GetAttribute("aria-sort"));
        Assert.IsNull(SortButton(cut, "Magnitude").ParentElement!.GetAttribute("aria-sort"));
        Assert.AreEqual("Star 29", FirstObject(cut));
    }

    [TestMethod]
    public void Filtering_ByNameAndBrightness_NarrowsTheTableAndResetsThePage()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(ManyObjects(30), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("nav.site-pager");
        PagerButton(cut, "Next").Click();

        cut.Find("#site-scene-search").Input("star 1");

        Assert.AreEqual("1-10 of 10", cut.Find("nav.site-pager [role='status']").TextContent);

        cut.Find("#site-scene-search").Input(string.Empty);
        cut.Find("#site-scene-magnitude").Change("2");

        // Magnitudes run 0.0, 0.2, ... 5.8, so eleven objects are magnitude 2 or brighter.
        Assert.AreEqual("1-11 of 11", cut.Find("nav.site-pager [role='status']").TextContent);

        cut.Find("#site-scene-search").Input("no such object");

        Assert.AreEqual("No matches", cut.Find("nav.site-pager [role='status']").TextContent);
        Assert.Contains("No visible object matches this filter.", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(968d, 48d, 1528d, 608d, "north is up and east is right", "100.00,5.00", "195.00,100.00")]
    [DataRow(968d, 48d, 408d, 608d, "north is up and east is left", "100.00,5.00", "5.00,100.00")]
    [DataRow(1528d, 608d, 968d, 1168d, "north is right and east is down", "195.00,100.00", "100.00,195.00")]
    public void Dial_PlotsTheSceneInImageSpaceWithTheCompassWhereTheOpticsPutIt(
        double northX, double northY, double eastX, double eastY, string orientation, string northLabel, string eastLabel)
    {
        using var context = CreateContext();
        var result = SkyMapTestData.Result(Instant);
        // South and west sit opposite north and east through the principal point (968, 608).
        result = result with
        {
            Geometry = result.Geometry with
            {
                HorizontalFlip = eastX < 968,
                Cardinals =
                [
                    new CameraAgentSkyMapCardinal("North", 0, northX, northY),
                    new CameraAgentSkyMapCardinal("East", 90, eastX, eastY),
                    new CameraAgentSkyMapCardinal("South", 180, 1936 - northX, 1216 - northY),
                    new CameraAgentSkyMapCardinal("West", 270, 1936 - eastX, 1216 - eastY)
                ]
            }
        };
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(result, manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        var dial = cut.WaitForElement("svg.site-dial");
        Assert.AreEqual(
            $"Sky plot of the visible objects as the camera images them: {orientation}.", dial.GetAttribute("aria-label"));
        Assert.Contains($"so {orientation}.", cut.Find(".site-dial-note").TextContent, StringComparison.Ordinal);
        Assert.AreEqual(northLabel, CardinalPosition(cut, "North"));
        Assert.AreEqual(eastLabel, CardinalPosition(cut, "East"));
        // Objects sit at their projected pixel: the image circle (radius 560 px about 968, 608) fills the
        // 92-unit ring about the plot centre, so Sirius at (970.1, 1090.4) is just right of centre, low down.
        var sirius = cut.FindAll("svg.site-dial g.site-dial-item").Single(item => item.TextContent == "Sirius");
        var circle = sirius.QuerySelector("circle.site-dial-object")!;
        Assert.AreEqual(100.345, double.Parse(circle.GetAttribute("cx")!, CultureInfo.InvariantCulture), 0.01);
        Assert.AreEqual(179.252, double.Parse(circle.GetAttribute("cy")!, CultureInfo.InvariantCulture), 0.01);
        // The hover name is in the item itself, so pointing at an object needs no round trip.
        CollectionAssert.AreEquivalent(FixtureStarNames, cut.FindAll("svg.site-dial .site-dial-name").Select(static name => name.TextContent).ToArray());
        // The horizon ring is outside this image; the 30 and 60 degree rings are drawn from the published lines.
        var rings = cut.FindAll("svg.site-dial polyline.site-dial-ring");
        Assert.HasCount(2, rings);
        Assert.StartsWith("100.00,54.00 ", rings[0].GetAttribute("points")!, StringComparison.Ordinal);
        Assert.HasCount(1, cut.FindAll("svg.site-dial circle.site-dial-frame"));
    }

    [TestMethod]
    public void Dial_WithoutCompassLandmarksOrAnEphemeris_SaysWhatItCannotShow()
    {
        using var context = CreateContext();
        var result = SkyMapTestData.Result(Instant);
        result = result with
        {
            EphemerisModelVersion = null,
            Geometry = result.Geometry with
            {
                Aperture = "Rectangular",
                ImageCircleRadiusPixels = null,
                Cardinals = [.. result.Geometry.Cardinals.Select(static cardinal => cardinal with { PixelX = null, PixelY = null })]
            }
        };
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(result, manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        var dial = cut.WaitForElement("svg.site-dial");
        Assert.Contains("publishes no compass landmarks", dial.GetAttribute("aria-label")!, StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-cardinal"));
        Assert.Contains("N, E, S and W are not marked", cut.Markup, StringComparison.Ordinal);
        // A rectangular sensor is framed as a rectangle whose longer side spans the plot.
        var frame = cut.Find("svg.site-dial rect.site-dial-frame");
        Assert.AreEqual("8.00", frame.GetAttribute("x"));
        Assert.AreEqual("184.00", frame.GetAttribute("width"));
        Assert.Contains("No planet ephemeris is installed on this camera", cut.Markup, StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll("svg.site-dial circle.site-dial-object.solar"));
    }

    [TestMethod]
    public void SolarSystemBodies_AreTypedInTheTableAndDrawnApartOnTheDial()
    {
        using var context = CreateContext();
        var result = SkyMapTestData.Result(Instant);
        result = result with
        {
            Objects =
            [
                .. result.Objects,
                new CameraAgentSkyMapObject("solar-system:Jupiter", "Jupiter", "Planet", -2.4, 55.1, 120.4, 1180.2, 700.5, null),
                new CameraAgentSkyMapObject("solar-system:Moon", "Moon", "Moon", -11.2, 30.3, 200.2, 900.4, 950.8, null)
            ]
        };
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(result, manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("svg.site-dial");
        var types = cut.FindAll("section.site-scene tbody tr").ToDictionary(
            static row => row.QuerySelector("td strong")!.TextContent,
            static row => row.QuerySelectorAll("td")[1].TextContent,
            StringComparer.Ordinal);
        Assert.AreEqual("Planet", types["Jupiter"]);
        Assert.AreEqual("Moon", types["Moon"]);
        Assert.AreEqual("Star", types["Sirius"]);
        var solar = cut.FindAll("svg.site-dial g.site-dial-item")
            .Where(static item => item.QuerySelector("circle.solar") is not null)
            .Select(static item => item.TextContent)
            .ToArray();
        CollectionAssert.AreEquivalent(AddedBodyNames, solar);
        // Bodies are drawn after the stars so a body is never hidden under one.
        Assert.AreEqual("Moon", cut.FindAll("svg.site-dial g.site-dial-item")[^1].TextContent);
        Assert.IsTrue(
            cut.FindAll(".site-dial-note").Any(static note => note.TextContent.Contains(
                $"placed by ephemeris {SkyMapTestData.EphemerisModelVersion}", StringComparison.Ordinal)),
            "the plot names the ephemeris that placed the bodies");
        Assert.HasCount(1, cut.FindAll(".site-dial-legend .site-dial-swatch.solar"));
    }

    [TestMethod]
    public void SelectingAnObjectInTheTable_LabelsItOnTheDialUntilItIsCleared()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("svg.site-dial");
        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-selection"));
        Assert.IsTrue(TextButton(cut, "Clear label").HasAttribute("disabled"));

        ObjectButton(cut, "Vega").Click();

        Assert.AreEqual("true", ObjectButton(cut, "Vega").GetAttribute("aria-pressed"));
        Assert.AreEqual("false", ObjectButton(cut, "Sirius").GetAttribute("aria-pressed"));
        Assert.Contains("selected", ObjectButton(cut, "Vega").Closest("tr")!.ClassList);
        Assert.AreEqual("Vega", cut.Find("svg.site-dial .site-dial-selection text").TextContent);
        Assert.StartsWith("Labelled: Vega, star, magnitude 0.03", cut.Find(".site-selection [role='status']").TextContent.Trim(), StringComparison.Ordinal);

        // Selecting the labelled row again removes the label.
        ObjectButton(cut, "Vega").Click();

        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-selection"));
        Assert.AreEqual("false", ObjectButton(cut, "Vega").GetAttribute("aria-pressed"));
        Assert.AreEqual("No object is labelled.", cut.Find(".site-selection [role='status']").TextContent.Trim());

        ObjectButton(cut, "Sirius").Click();
        TextButton(cut, "Clear label").Click();

        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-selection"));
        Assert.IsEmpty(cut.FindAll("section.site-scene tbody tr.selected"));
    }

    [TestMethod]
    public void SelectingAnObjectOnTheDial_PagesTheTableToItsRowEvenWhenAFilterHidIt()
    {
        using var context = CreateContext();
        var module = context.JSInterop.SetupModule("./Components/Pages/ObservatoryLocationPage.razor.js");
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(ManyObjects(30), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("nav.site-pager");
        cut.Find("#site-scene-search").Input("star 0");
        Assert.AreEqual("1-10 of 10", cut.Find("nav.site-pager [role='status']").TextContent);

        DialItem(cut, "Star 28").Click();

        Assert.AreEqual(string.Empty, cut.Find("#site-scene-search").GetAttribute("value") ?? string.Empty);
        Assert.AreEqual("26-30 of 30", cut.Find("nav.site-pager [role='status']").TextContent);
        Assert.AreEqual("Star 28", cut.Find("section.site-scene tbody tr.selected td strong").TextContent);
        Assert.AreEqual("Star 28", cut.Find("svg.site-dial .site-dial-selection text").TextContent);
        // Star 28 is the fourth row of the second page, brought into view inside the table's frame.
        Assert.AreEqual(3, module.VerifyInvoke("revealRow").Arguments[1]);

        // A second click on the same object keeps it labelled rather than toggling it off.
        DialItem(cut, "Star 28").Click();

        Assert.AreEqual("Star 28", cut.Find("svg.site-dial .site-dial-selection text").TextContent);
    }

    [TestMethod]
    public void ConstellationPills_OfferEveryInstalledFigureAndDrawOnlyTheSelectedOnes()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("svg.site-dial");

        var pills = cut.FindAll(".site-constellations button.site-constellation");
        CollectionAssert.AreEqual(FixturePillTexts, pills.Select(static pill => pill.TextContent.Trim()).ToArray());
        Assert.IsFalse(Pill(cut, "Lyr").HasAttribute("disabled"));
        Assert.AreEqual("false", Pill(cut, "Lyr").GetAttribute("aria-pressed"));
        Assert.IsTrue(Pill(cut, "Ori").HasAttribute("disabled"));
        Assert.AreEqual("Orion is not in the image at this instant", Pill(cut, "Ori").GetAttribute("title"));
        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-figure"));
        Assert.IsTrue(TextButton(cut, "Clear figures").HasAttribute("disabled"));

        Pill(cut, "Lyr").Click();

        Assert.AreEqual("true", Pill(cut, "Lyr").GetAttribute("aria-pressed"));
        var figure = cut.Find("svg.site-dial g.site-dial-figure[data-constellation='Lyr']");
        Assert.AreEqual("Lyra", figure.QuerySelector("title")!.TextContent);
        var points = figure.QuerySelector("polyline")!.GetAttribute("points")!.Split(' ');
        Assert.HasCount(3, points);
        // The figure shares the objects' image space, so its first vertex is Vega's plotted position.
        var vega = cut.FindAll("svg.site-dial g.site-dial-item").Single(item => item.TextContent == "Vega").QuerySelector("circle")!;
        Assert.AreEqual($"{vega.GetAttribute("cx")},{vega.GetAttribute("cy")}", points[0]);

        TextButton(cut, "Clear figures").Click();

        Assert.IsEmpty(cut.FindAll("svg.site-dial .site-dial-figure"));
        Assert.AreEqual("false", Pill(cut, "Lyr").GetAttribute("aria-pressed"));
    }

    [TestMethod]
    public void Render_AtTheProjectionBound_SaysOnlyTheBrightestAreShownAndHowToRaiseIt()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant) with { ObjectsAtBound = true, MaximumObjects = 2 },
            manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        var banner = cut.WaitForElement("section.site-scene .ops-note-banner.compact");
        Assert.Contains("Only the 2 brightest objects are projected.", banner.TextContent, StringComparison.Ordinal);
        Assert.IsNotNull(banner.QuerySelector("a[href='/operations/pipeline/scene-settings']"));
        Assert.AreEqual("2 objects", cut.Find("section.site-scene .state-chip.warning").TextContent.Trim());
    }

    [TestMethod]
    public void Project_WithAChosenInstant_RequestsThatInstantAndUseNowClearsIt()
    {
        using var context = CreateContext();
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState());
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("#site-instant");

        cut.Find("#site-instant").Change("2026-03-01T05:30:00");
        cut.Find("form.site-instant").Submit();

        Assert.AreEqual(new DateTimeOffset(2026, 3, 1, 5, 30, 0, TimeSpan.Zero), service.Instants[^1]);

        cut.FindAll("form.site-instant button")
            .Single(static button => button.TextContent.Trim() == "Use now")
            .Click();

        Assert.IsNull(service.Instants[^1]);
    }

    [TestMethod]
    [DataRow("projection")]
    [DataRow("site")]
    [DataRow("rig")]
    public void Render_WhenAnyReadIsUnauthorized_NavigatesToAccessDenied(string read)
    {
        using var context = CreateContext(rigFailure: read == "rig" ? OperatorUiResultKind.Unauthorized : null);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            read == "projection" ? null : SkyMapTestData.Result(Instant),
            manual: ManualState(),
            siteFailure: read == "site"
                ? OperatorUiResult<CameraAgentSiteView>.Failure(OperatorUiResultKind.Unauthorized, "Authorization is required.")
                : null));
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        _ = context.Render<ObservatoryLocationPage>();

        Assert.IsTrue(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Render_WhenTheRequestedInstantIsRejected_OffersTheCurrentInstant()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            null,
            OperatorUiResult<CameraAgentSkyMapProjectionResult>.Failure(
                OperatorUiResultKind.Invalid, CameraAgentSkyMapInstantBounds.RejectionMessage)));

        var cut = context.Render<ObservatoryLocationPage>();

        Assert.Contains("Instant outside the accepted window.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(CameraAgentSkyMapInstantBounds.RejectionMessage, cut.Markup, StringComparison.Ordinal);
        Assert.HasCount(1, cut.FindAll("button").Where(static button =>
            button.TextContent.Contains("Use the current instant", StringComparison.Ordinal)).ToArray());
        Assert.IsEmpty(cut.FindAll("#site-profile-heading"));
    }

    [TestMethod]
    public void Render_WhenTheProjectionIsUnavailable_ShowsTheErrorStateAndDisablesDrafts()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            null,
            OperatorUiResult<CameraAgentSkyMapProjectionResult>.Failure(
                OperatorUiResultKind.Unavailable, "The sky map projection is unavailable."),
            manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        Assert.Contains("Location and projection unavailable.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("The sky map projection is unavailable.", cut.Markup, StringComparison.Ordinal);
        Assert.IsTrue(cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").HasAttribute("disabled"));
    }

    [TestMethod]
    public void Render_WhenTheManualContractIsUnsupported_DisablesDraftsAndSaysWhy()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: null));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-history-heading");
        var trigger = cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}");
        Assert.IsTrue(trigger.HasAttribute("disabled"));
        Assert.Contains("does not accept local drafts", trigger.GetAttribute("title")!, StringComparison.Ordinal);
        Assert.Contains("does not keep a local change history", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Render_History_ReservesAccountNamesForAdministrators(bool canMutate)
    {
        using var context = CreateContext(canMutate: canMutate);
        var site = SiteView();
        if (!canMutate)
        {
            site = site with { ActorNames = new Dictionary<string, string>(StringComparer.Ordinal), OwnerLoginEmail = null };
        }
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(
                manualSequence: 2,
                history:
                [
                    new ManualDeploymentLocationAuditEntry(
                        2, Instant, OwnerId, "moved", "key-2", 3, 31.5, -110.25, 1400, "America/Phoenix"),
                    new ManualDeploymentLocationAuditEntry(
                        1, Instant.AddDays(-2), "a-deleted-account", null, "key-1", 2, 30, -110, 1200, "UTC")
                ]),
            site: site));

        var cut = context.Render<ObservatoryLocationPage>();

        var rows = cut.FindAll("section[aria-labelledby='site-history-heading'] tbody tr");
        Assert.HasCount(2, rows);
        Assert.AreEqual(canMutate ? OwnerEmail : "Name withheld", rows[0].Children[1].TextContent.Trim());
        Assert.AreEqual(canMutate ? "Unrecognized account" : "Name withheld", rows[1].Children[1].TextContent.Trim());
        Assert.Contains("31.500000° N, 110.250000° W / 1,400 m", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("Not recorded", rows[1].TextContent, StringComparison.Ordinal);
        if (!canMutate)
        {
            Assert.DoesNotContain(OwnerEmail, cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Unrecognized account", cut.Markup, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("a-deleted-account", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(OwnerId, cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Render_WhenTheRigCatalogIsUnavailable_StillShowsTheProjectedGeometry()
    {
        using var context = CreateContext(rigFailure: OperatorUiResultKind.Unavailable);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(
            new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        var rig = cut.WaitForElement("section[aria-labelledby='site-rig-heading']");
        Assert.Contains("Rig catalog unavailable", rig.TextContent, StringComparison.Ordinal);
        Assert.Contains("Equidistant Fisheye", rig.TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void LocationDraft_OpensSeededAndCancelsWithoutAnyDurableCommand()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant), manual: ManualState(knownVersion: 4, activeVersion: 3));
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");

        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();

        var dialog = cut.Find("dialog.site-dialog");
        Assert.AreEqual("Create local location draft", dialog.QuerySelector("h2")!.TextContent);
        // The dialog names the version captures keep, which is the active one, not the expected token.
        Assert.Contains("Saving appends location version 5", dialog.TextContent, StringComparison.Ordinal);
        Assert.Contains("keep version 3", dialog.TextContent, StringComparison.Ordinal);
        // The entry fields are seeded from durable state rather than from anything the browser knows.
        Assert.AreEqual("35.200000", cut.Find("#site-latitude").GetAttribute("value"));
        Assert.AreEqual("-111.650000", cut.Find("#site-longitude").GetAttribute("value"));
        Assert.AreEqual("2100.00", cut.Find("#site-elevation").GetAttribute("value"));
        Assert.AreEqual("America/Phoenix", cut.Find("#site-time-zone").GetAttribute("value"));

        cut.Find("#site-latitude").Change("31.500000");
        DialogButton(cut, "Cancel").Click();

        Assert.IsEmpty(cut.FindAll("dialog.site-dialog"));
        Assert.IsEmpty(service.Commands);
    }

    [TestMethod]
    public void LocationDraft_AppliesTheEnteredValuesAndStatesWhichCapturesKeepWhichVersion()
    {
        using var context = CreateContext();
        var applied = ManualState(
            knownVersion: 3,
            manualSequence: 1,
            pending: new ManualDeploymentLocationOverride(
                31.5, -110.25, 1400, "America/Phoenix", PendingRestart: true, Instant, OwnerId, "relocated"));
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            applyResults:
            [
                OperatorUiResult<ManualDeploymentLocationResult>.Success(new ManualDeploymentLocationResult(
                    ManualDeploymentLocationStatus.Applied, null, null, applied))
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();

        cut.Find("#site-latitude").Change("31.500000");
        cut.Find("#site-longitude").Change("-110.250000");
        cut.Find("#site-elevation").Change("1400.00");
        cut.Find("#site-location-reason").Change("relocated");
        DialogButton(cut, "Save location draft").Click();

        var command = service.Commands.Single();
        Assert.AreEqual(31.5, command.LatitudeDegrees);
        Assert.AreEqual(-110.25, command.LongitudeDegrees);
        Assert.AreEqual(1400d, command.ElevationMeters);
        Assert.AreEqual("America/Phoenix", command.TimeZoneId);
        Assert.AreEqual(3L, command.ExpectedVersion);
        Assert.AreEqual(0L, command.ExpectedManualSequence);
        Assert.AreEqual("relocated", command.Reason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(command.IdempotencyKey));
        Assert.IsEmpty(cut.FindAll("dialog.site-dialog"));
        var notice = cut.Find(".site-message[role='status']");
        Assert.Contains("appends it as location version 4", notice.TextContent, StringComparison.Ordinal);
        Assert.Contains("captures already recorded keep version 3", notice.TextContent, StringComparison.Ordinal);
        Assert.Contains("Local draft awaiting restart.", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void LocationDraft_RetryAfterUnavailable_ReusesTheKeyAndAnnouncesInsideTheDialog()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            applyResults:
            [
                OperatorUiResult<ManualDeploymentLocationResult>.Failure(
                    OperatorUiResultKind.Unavailable, "The coordinate change could not be completed.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();
        cut.Find("#site-latitude").Change("31.500000");

        DialogButton(cut, "Save location draft").Click();
        DialogButton(cut, "Save location draft").Click();

        Assert.HasCount(2, service.Commands);
        Assert.AreEqual(service.Commands[0].IdempotencyKey, service.Commands[1].IdempotencyKey);
        Assert.AreEqual(service.Commands[0].ExpectedVersion, service.Commands[1].ExpectedVersion);
        // A modal dialog makes the rest of the document inert, so the outcome has to be announced inside it.
        var alert = cut.Find("dialog.site-dialog [role='alert']");
        Assert.Contains("could not be completed", alert.TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void LocationDraft_RetryAfterEditing_MintsANewKeyWithoutReReading()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(manualSequence: 4),
            applyResults:
            [
                OperatorUiResult<ManualDeploymentLocationResult>.Failure(
                    OperatorUiResultKind.Unavailable, "The coordinate change could not be completed.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();
        cut.Find("#site-latitude").Change("31.500000");
        DialogButton(cut, "Save location draft").Click();

        // Editing the payload makes it a different command, so it must not reuse the previous key.
        cut.Find("#site-longitude").Change("-110.250000");
        DialogButton(cut, "Save location draft").Click();

        Assert.HasCount(2, service.Commands);
        Assert.AreNotEqual(service.Commands[0].IdempotencyKey, service.Commands[1].IdempotencyKey);
        // An unavailable outcome must not re-read, so both commands carry the tokens from the first read.
        Assert.AreEqual(4L, service.Commands[0].ExpectedManualSequence);
        Assert.AreEqual(4L, service.Commands[1].ExpectedManualSequence);
        Assert.AreEqual(1, service.ManualReads);
        Assert.AreEqual(-111.65, service.Commands[0].LongitudeDegrees);
        Assert.AreEqual(-110.25, service.Commands[1].LongitudeDegrees);
    }

    [TestMethod]
    public void LocationDraft_OnConflict_ReReadsStateAndKeepsTheOperatorsValues()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            applyResults:
            [
                OperatorUiResult<ManualDeploymentLocationResult>.Failure(
                    OperatorUiResultKind.Conflict,
                    "The deployment location changed since this page was read. Refresh before retrying.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();
        cut.Find("#site-latitude").Change("31.500000");
        var readsBefore = service.ManualReads;

        DialogButton(cut, "Save location draft").Click();

        Assert.IsTrue(service.ManualReads > readsBefore);
        Assert.Contains("Refresh before retrying", cut.Find("dialog.site-dialog [role='alert']").TextContent, StringComparison.Ordinal);
        Assert.AreEqual("31.500000", cut.Find("#site-latitude").GetAttribute("value"));
    }

    [TestMethod]
    [DataRow("#site-latitude", "not-a-number", "Latitude must be a number between -90 and 90 degrees.")]
    [DataRow("#site-latitude", "500", "Latitude must be a number between -90 and 90 degrees.")]
    [DataRow("#site-longitude", "181", "Longitude must be a number between -180 and 180 degrees, east positive.")]
    [DataRow("#site-time-zone", " ", "Time zone must be an IANA identifier this host can resolve")]
    public void LocationDraft_WithAnInvalidValue_BlocksTheCommandWithTheAdvertisedBounds(
        string field, string value, string message)
    {
        using var context = CreateContext();
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState());
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.LocationTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.LocationTriggerId}").Click();

        cut.Find(field).Change(value);
        DialogButton(cut, "Save location draft").Click();

        Assert.IsEmpty(service.Commands);
        Assert.Contains(message, cut.Find("dialog.site-dialog [role='alert']").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Profile_OffersTheSignInEmailAndSavesTrimmedValuesToTheSettingsFile()
    {
        using var context = CreateContext();
        var saved = ProfileState(
            version: "v2",
            values: new SiteProfileValues("Hualapai Valley Observatory North", null, "Pat Example", OwnerEmail),
            effectiveCameraName: null);
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            profileResults:
            [
                OperatorUiResult<SiteProfileResult>.Success(
                    new SiteProfileResult(SiteProfileStatus.Applied, null, null, saved))
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.ProfileTriggerId}");
        Assert.Contains(
            $"Saved in the operator settings file, {SettingsPath}.",
            cut.Find("section[aria-labelledby='site-profile-heading']").TextContent,
            StringComparison.Ordinal);

        cut.Find($"#{ObservatoryLocationPage.ProfileTriggerId}").Click();

        Assert.AreEqual("Edit site profile", cut.Find("dialog.site-dialog h2").TextContent);
        Assert.AreEqual("Hualapai Valley Observatory", cut.Find("#site-observatory-name").GetAttribute("value"));
        Assert.AreEqual("East dome", cut.Find("#site-camera-name").GetAttribute("value"));
        Assert.IsEmpty(cut.FindAll("#site-profile-reason"));

        DialogButton(cut, $"Use sign-in email {OwnerEmail}").Click();

        Assert.AreEqual(OwnerEmail, cut.Find("#site-owner-contact").GetAttribute("value"));
        Assert.IsEmpty(cut.FindAll("button.site-use-email"));

        cut.Find("#site-observatory-name").Change("  Hualapai Valley Observatory North  ");
        cut.Find("#site-camera-name").Change("   ");
        DialogButton(cut, "Save profile").Click();

        var command = service.ProfileCommands.Single();
        Assert.AreEqual(
            new SiteProfileValues("Hualapai Valley Observatory North", null, "Pat Example", OwnerEmail),
            command.Profile);
        Assert.AreEqual("v1", command.ExpectedVersion);
        Assert.IsEmpty(cut.FindAll("dialog.site-dialog"));
        Assert.Contains(
            "Saved the site profile to the operator settings file.",
            cut.Find(".site-message[role='status']").TextContent,
            StringComparison.Ordinal);
        var profile = Facts(cut, "site-profile-heading");
        Assert.AreEqual("Hualapai Valley Observatory North", profile["Observatory"]);
        Assert.AreEqual("Not named", profile["Camera"]);
        Assert.AreEqual(OwnerEmail, profile["Contact"]);
    }

    [TestMethod]
    public void Profile_BeforeTheFileNamesTheCamera_ShowsTheInstallationName()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            site: SiteView(profile: ProfileState(
                values: new SiteProfileValues("Hualapai Valley Observatory", null, null, null),
                effectiveCameraName: "hvo-cam-01"))));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-profile-heading");
        Assert.AreEqual("hvo-cam-01 from installation", Facts(cut, "site-profile-heading")["Camera"]);
    }

    [TestMethod]
    public void Profile_RetryAfterUnavailable_KeepsTheEditsAndTheExpectedVersion()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            profileResults:
            [
                OperatorUiResult<SiteProfileResult>.Failure(
                    OperatorUiResultKind.Unavailable, "The site profile could not be saved.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.ProfileTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.ProfileTriggerId}").Click();
        cut.Find("#site-owner-name").Change("Sam Example");

        DialogButton(cut, "Save profile").Click();
        DialogButton(cut, "Save profile").Click();

        Assert.HasCount(2, service.ProfileCommands);
        Assert.AreEqual("v1", service.ProfileCommands[1].ExpectedVersion);
        Assert.AreEqual("Sam Example", service.ProfileCommands[1].Profile.OwnerName);
        Assert.AreEqual("Sam Example", cut.Find("#site-owner-name").GetAttribute("value"));
        Assert.Contains("could not be saved", cut.Find("dialog.site-dialog [role='alert']").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Profile_OnConflict_KeepsTheEditsAndSavesAgainstTheFileAsItIsNow()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            profileResults:
            [
                OperatorUiResult<SiteProfileResult>.Failure(
                    OperatorUiResultKind.Conflict, "The site profile changed since this page was read.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement($"#{ObservatoryLocationPage.ProfileTriggerId}");
        cut.Find($"#{ObservatoryLocationPage.ProfileTriggerId}").Click();
        cut.Find("#site-owner-name").Change("Sam Example");
        // Someone edits the file by hand while the dialog is open.
        service.Site = SiteView(profile: ProfileState(version: "v2"));

        DialogButton(cut, "Save profile").Click();

        Assert.Contains("changed since this page was read", cut.Find("dialog.site-dialog [role='alert']").TextContent, StringComparison.Ordinal);
        Assert.AreEqual("Sam Example", cut.Find("#site-owner-name").GetAttribute("value"));

        DialogButton(cut, "Save profile").Click();

        Assert.AreEqual("v1", service.ProfileCommands[0].ExpectedVersion);
        Assert.AreEqual("v2", service.ProfileCommands[1].ExpectedVersion);
        Assert.AreEqual("Sam Example", service.ProfileCommands[1].Profile.OwnerName);
    }

    [TestMethod]
    public void Render_WithoutASettingsFile_SaysSoAndOffersNoEdits()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            site: SiteView(profile: ProfileState(settingsFilePath: null), withoutObjectLimit: true)));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-settings-heading");
        Assert.IsTrue(cut.Find($"#{ObservatoryLocationPage.ProfileTriggerId}").HasAttribute("disabled"));
        var settings = cut.Find("section[aria-labelledby='site-settings-heading']");
        Assert.AreEqual("Not loaded", settings.QuerySelector(".state-chip")!.TextContent.Trim());
        Assert.Contains("This host loads no operator settings file", settings.TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll("#site-object-limit"));
    }

    [TestMethod]
    public void Render_WithAnUnreadableSettingsFile_NamesTheProblem()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            site: SiteView(profile: ProfileState(problem: "The settings file is not valid JSON (line 4)."))));

        var cut = context.Render<ObservatoryLocationPage>();

        var settings = cut.WaitForElement("section[aria-labelledby='site-settings-heading']");
        Assert.AreEqual("Needs correction", settings.QuerySelector(".state-chip")!.TextContent.Trim());
        Assert.Contains("not valid JSON (line 4)", settings.TextContent, StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll("#site-object-limit"));
        Assert.Contains(
            "not valid JSON (line 4)",
            cut.Find("section[aria-labelledby='site-profile-heading']").TextContent,
            StringComparison.Ordinal);
    }

    [TestMethod]
    public void SceneContent_ShowsTheLimitAndLinksToTheEditor()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant), manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-catalog-heading");
        Assert.IsTrue(Facts(cut, "site-catalog-heading").ContainsKey("Scene object limit"));
        Assert.IsNotEmpty(cut.FindAll("a[href='/operations/pipeline/scene-settings']"));
        Assert.IsEmpty(cut.FindAll("#site-object-limit"));
    }

    [TestMethod]
    public void CurrentSkyRefresh_ShowsTheSavedValueWithTheDefaultAndRange()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            site: SiteView(currentSkyRefresh: new CameraAgentCurrentSkyRefreshSetting("v1", "45", false))));

        var cut = context.Render<ObservatoryLocationPage>();

        var input = cut.WaitForElement("#site-current-sky-refresh");
        Assert.AreEqual("45", input.GetAttribute("value"));
        Assert.AreEqual("15", input.GetAttribute("placeholder"));
        Assert.AreEqual("Minimum image refresh (seconds, 15 to 3,600)", input.ParentElement!.TextContent.Trim());
        Assert.AreEqual("Minimum image refresh", input.Closest("fieldset")!.QuerySelector("legend")!.TextContent);
        Assert.IsFalse(SettingsButton(cut, "Use default interval").HasAttribute("disabled"));
        Assert.DoesNotContain("Another setting source supplies the minimum image refresh", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CurrentSkyRefresh_SavesAWholeNumberAndUseDefaultRemovesIt()
    {
        using var context = CreateContext();
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState());
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("#site-current-sky-refresh");
        Assert.IsTrue(SettingsButton(cut, "Use default interval").HasAttribute("disabled"));

        cut.Find("#site-current-sky-refresh").Change(" 60 ");
        SettingsButton(cut, "Save interval").Click();

        Assert.AreEqual(new CurrentSkyRefreshCommand(60, "v1"), service.CurrentSkyRefreshCommands.Single());
        Assert.IsEmpty(service.ObjectLimitCommands);
        Assert.Contains("Saved a minimum image refresh of 60 seconds.", cut.Find(".site-message[role='status']").TextContent, StringComparison.Ordinal);
        Assert.AreEqual("60", cut.Find("#site-current-sky-refresh").GetAttribute("value"));

        SettingsButton(cut, "Use default interval").Click();

        Assert.AreEqual(new CurrentSkyRefreshCommand(null, "v2"), service.CurrentSkyRefreshCommands[1]);
        Assert.Contains("back to its default of 15 seconds.", cut.Find(".site-message[role='status']").TextContent, StringComparison.Ordinal);
        Assert.AreEqual(string.Empty, cut.Find("#site-current-sky-refresh").GetAttribute("value") ?? string.Empty);
    }

    [TestMethod]
    [DataRow("14")]
    [DataRow("3601")]
    [DataRow("0")]
    [DataRow("1.5")]
    [DataRow("soon")]
    public void CurrentSkyRefresh_OutsideTheAdvertisedRange_IsRefusedWithoutACommand(string input)
    {
        using var context = CreateContext();
        var service = new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState());
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("#site-current-sky-refresh");

        cut.Find("#site-current-sky-refresh").Change(input);
        SettingsButton(cut, "Save interval").Click();

        Assert.IsEmpty(service.CurrentSkyRefreshCommands);
        Assert.AreEqual(
            "Minimum image refresh must be a whole number from 15 to 3,600.",
            cut.Find(".site-message[role='alert']").TextContent.Trim());
    }

    [TestMethod]
    public void CurrentSkyRefresh_OnConflict_KeepsTheEntryAndSavesAgainstTheFileAsItIsNow()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            currentSkyRefreshResults:
            [
                OperatorUiResult<CameraAgentCurrentSkyRefreshSetting>.Failure(
                    OperatorUiResultKind.Conflict, "The settings file changed since this page was read. Refresh before retrying.")
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("#site-current-sky-refresh");
        cut.Find("#site-current-sky-refresh").Change("120");
        service.Site = SiteView(currentSkyRefresh: new CameraAgentCurrentSkyRefreshSetting("v2", "90", false));

        SettingsButton(cut, "Save interval").Click();

        Assert.Contains("changed since this page was read", cut.Find(".site-message[role='alert']").TextContent, StringComparison.Ordinal);
        Assert.AreEqual("120", cut.Find("#site-current-sky-refresh").GetAttribute("value"));

        SettingsButton(cut, "Save interval").Click();

        Assert.AreEqual(new CurrentSkyRefreshCommand(120, "v1"), service.CurrentSkyRefreshCommands[0]);
        Assert.AreEqual(new CurrentSkyRefreshCommand(120, "v2"), service.CurrentSkyRefreshCommands[1]);
    }

    [TestMethod]
    public void CurrentSkyRefresh_AnUnchangedSave_SaysNothingChanged()
    {
        using var context = CreateContext();
        var service = new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            site: SiteView(currentSkyRefresh: new CameraAgentCurrentSkyRefreshSetting("v1", "60", false)),
            currentSkyRefreshResults:
            [
                OperatorUiResult<CameraAgentCurrentSkyRefreshSetting>.Success(
                    new CameraAgentCurrentSkyRefreshSetting("v1", "60", false, Unchanged: true))
            ]);
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(service);
        var cut = context.Render<ObservatoryLocationPage>();
        cut.WaitForElement("#site-current-sky-refresh");

        SettingsButton(cut, "Save interval").Click();

        Assert.AreEqual(new CurrentSkyRefreshCommand(60, "v1"), service.CurrentSkyRefreshCommands.Single());
        Assert.AreEqual(
            "The minimum image refresh already has this value, so nothing changed.",
            cut.Find(".site-message[role='status']").TextContent.Trim());
    }

    [TestMethod]
    public void Render_WhenTheSiteCannotBeRead_KeepsTheLocationAndOffersNoProfileEdit()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(
            SkyMapTestData.Result(Instant),
            manual: ManualState(),
            siteFailure: OperatorUiResult<CameraAgentSiteView>.Failure(
                OperatorUiResultKind.Unavailable, "The site profile could not be read.")));

        var cut = context.Render<ObservatoryLocationPage>();

        cut.WaitForElement("#site-profile-heading");
        Assert.IsEmpty(cut.FindAll($"#{ObservatoryLocationPage.ProfileTriggerId}"));
        Assert.Contains("The site profile could not be read. Refresh to try again.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("map settings could not be read", cut.Markup, StringComparison.Ordinal);
        Assert.AreEqual("35.200000° N", Facts(cut, "site-profile-heading")["Latitude"]);
        Assert.AreEqual("Deployment location", cut.Find(".ops-map-label").TextContent);
    }

    [TestMethod]
    public void OrbitalDataNotice_ShowsTheInstalledSnapshotAbovePassPlanningAndOnlyReadsIt()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var orbital = new TestOrbitalUiService();
        context.Services.AddSingleton<ICameraAgentOrbitalUiService>(orbital);

        var cut = context.Render<ObservatoryLocationPage>();

        var notice = cut.WaitForElement("#observatory-orbital-data-notice");
        Assert.Contains("Orbital elements installed.", notice.TextContent, StringComparison.Ordinal);
        Assert.Contains("Requested population:", notice.TextContent, StringComparison.Ordinal);
        Assert.Contains("Orbital data installed now. A completed pass search keeps the snapshot it was computed from.",
            cut.Find(".observatory-orbital-notice-label").TextContent, StringComparison.Ordinal);
        // The notice sits in the pass area, directly before the planner, and is a separate element from it.
        var noticeAt = cut.Markup.IndexOf("id=\"observatory-orbital-data-notice\"", StringComparison.Ordinal);
        var plannerAt = cut.Markup.IndexOf("id=\"satellite-planner-heading\"", StringComparison.Ordinal);
        Assert.IsTrue(noticeAt >= 0 && plannerAt > noticeAt, "The orbital notice must precede the pass planner.");
        Assert.IsEmpty(cut.FindAll("section.satellite-planner #observatory-orbital-data-notice"));
        Assert.AreEqual(1, orbital.Reads);
        Assert.IsEmpty(orbital.RefreshKeys);
        Assert.IsEmpty(orbital.Resumes);
        Assert.DoesNotContain(TestOrbitalUiService.SyntheticEntityTag, cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(TestOrbitalUiService.SyntheticStoreRoot, cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("unavailable")]
    [DataRow("unauthorized")]
    public void OrbitalDataNotice_WhenTheStatusCannotBeRead_SaysSoAndKeepsThePage(string failure)
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        context.Services.AddSingleton<ICameraAgentOrbitalUiService>(new TestOrbitalUiService
        {
            GetHandler = _ => ValueTask.FromResult(OperatorUiResult<OrbitalDataStatusView>.Failure(
                failure == "unauthorized" ? OperatorUiResultKind.Unauthorized : OperatorUiResultKind.Unavailable,
                "Orbital data status is unavailable.")),
        });

        var cut = context.Render<ObservatoryLocationPage>();

        var notice = cut.WaitForElement("#observatory-orbital-data-notice");
        Assert.Contains(OrbitalDataStatusNotice.StatusUnavailableText, notice.TextContent, StringComparison.Ordinal);
        Assert.AreEqual("Observatory & location", cut.Find("h1").TextContent.Trim());
        Assert.HasCount(1, cut.FindAll("#satellite-planner-heading"));
        // The page-level authorization already admitted the operator; a failed notice read never navigates away.
        Assert.DoesNotContain("AccessDenied", context.Services.GetRequiredService<NavigationManager>().Uri, StringComparison.Ordinal);
    }

    [TestMethod]
    public void OrbitalDataNotice_WithoutTheOrbitalService_SaysTheStatusIsUnavailable()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));

        var cut = context.Render<ObservatoryLocationPage>();

        Assert.Contains(OrbitalDataStatusNotice.StatusUnavailableText,
            cut.WaitForElement("#observatory-orbital-data-notice").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void OrbitalDataNotice_WhenTheReadIsCanceledWhileMounted_SaysTheStatusIsUnavailable()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<ICameraAgentSkyMapUiService>(new SiteUiService(SkyMapTestData.Result(Instant), manual: ManualState()));
        var pending = new TaskCompletionSource<OperatorUiResult<OrbitalDataStatusView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Services.AddSingleton<ICameraAgentOrbitalUiService>(new TestOrbitalUiService
        {
            GetHandler = _ => new ValueTask<OperatorUiResult<OrbitalDataStatusView>>(pending.Task),
        });

        var cut = context.Render<ObservatoryLocationPage>();

        // While the read is outstanding the notice makes no claim.
        cut.WaitForElement("#satellite-planner-heading");
        Assert.IsEmpty(cut.FindAll("#observatory-orbital-data-notice"));

        // The read is canceled by something other than the notice's own disposal, while the page is still mounted.
        pending.SetCanceled();

        var notice = cut.WaitForElement("#observatory-orbital-data-notice");
        Assert.Contains(OrbitalDataStatusNotice.StatusUnavailableText, notice.TextContent, StringComparison.Ordinal);
        Assert.AreEqual("Observatory & location", cut.Find("h1").TextContent.Trim());
        Assert.HasCount(1, cut.FindAll("#satellite-planner-heading"));
    }

    private static BunitContext CreateContext(OperatorUiResultKind? rigFailure = null, bool canMutate = true)
    {
        var context = OperatorUiTestData.CreateContext(canMutate);
        context.ComponentFactories.AddStub<MeteorShowerCard>();
        context.ComponentFactories.AddStub<SmallBodyCard>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rig = new Mock<ICameraAgentNamedRigUiService>();
        var profile = SchedulePageTests.Profile();
        var installed = new NamedRigRevision(
            "rig-v1", "rig", 1, "camera-v1", "optics-v1", "mount-v1", profile.Module, profile.Rig, null);
        rig.Setup(service => service.GetAsync(It.IsAny<CancellationToken>())).Returns(() => ValueTask.FromResult(
            rigFailure is { } catalogFailure
                ? OperatorUiResult<NamedRigUiCatalog>.Failure(catalogFailure, "Catalog unavailable")
                : OperatorUiResult<NamedRigUiCatalog>.Success(
                    new(new NamedRigSelection("rig-v1", null, 3), [installed], null, null))));
        rig.Setup(service => service.GetInventoryAsync(It.IsAny<CancellationToken>())).Returns(() => ValueTask.FromResult(
            rigFailure is { } inventoryFailure
                ? OperatorUiResult<NamedRigInventory>.Failure(inventoryFailure, "Inventory unavailable")
                : OperatorUiResult<NamedRigInventory>.Success(new([new NamedRigProfile("rig", "Installed rig")], []))));
        rig.Setup(service => service.GetRestartStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorUiResult<CameraAgentRestartStatus>.Success(new(Supervised: true, CanRequest: true, Restarting: false)));
        context.Services.AddSingleton(rig.Object);
        return context;
    }

    private static Dictionary<string, string> Facts(IRenderedComponent<ObservatoryLocationPage> cut, string headingId)
        => cut.Find($"section[aria-labelledby='{headingId}'] dl.ops-facts")
            .Children
            .ToDictionary(
                static row => row.QuerySelector("dt")!.TextContent,
                static row => row.QuerySelector("dd")!.TextContent.Trim(),
                StringComparer.Ordinal);

    private static AngleSharp.Dom.IElement DialogButton(IRenderedComponent<ObservatoryLocationPage> cut, string text)
        => cut.FindAll("dialog.site-dialog button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement SettingsButton(IRenderedComponent<ObservatoryLocationPage> cut, string text)
        => cut.FindAll("fieldset.site-settings-form button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement PagerButton(IRenderedComponent<ObservatoryLocationPage> cut, string text)
        => cut.FindAll("nav.site-pager button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement SortButton(IRenderedComponent<ObservatoryLocationPage> cut, string text)
        => cut.FindAll("button.site-sort").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement RefreshButton(IRenderedComponent<ObservatoryLocationPage> cut)
        => cut.Find("button[aria-label='Refresh']");

    private static AngleSharp.Dom.IElement TextButton(IRenderedComponent<ObservatoryLocationPage> cut, string text)
        => cut.FindAll("section.site-scene button.text-button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement ObjectButton(IRenderedComponent<ObservatoryLocationPage> cut, string name)
        => cut.FindAll("section.site-scene tbody button.site-object").Single(button => button.QuerySelector("strong")!.TextContent == name);

    private static AngleSharp.Dom.IElement DialItem(IRenderedComponent<ObservatoryLocationPage> cut, string name)
        => cut.FindAll("svg.site-dial g.site-dial-item").Single(item => item.TextContent == name);

    private static AngleSharp.Dom.IElement Pill(IRenderedComponent<ObservatoryLocationPage> cut, string id)
        => cut.Find($".site-constellations button.site-constellation[data-constellation='{id}']");

    private static string CardinalPosition(IRenderedComponent<ObservatoryLocationPage> cut, string name)
    {
        var label = cut.Find($"svg.site-dial .site-dial-cardinal[data-cardinal='{name}'] text");
        return $"{label.GetAttribute("x")},{label.GetAttribute("y")}";
    }

    private static string FirstObject(IRenderedComponent<ObservatoryLocationPage> cut)
        => cut.Find("section.site-scene tbody tr td strong").TextContent;

    /// <summary>Objects named in brightness order, with altitude falling as magnitude rises.</summary>
    private static CameraAgentSkyMapProjectionResult ManyObjects(int count)
        => SkyMapTestData.Result(Instant) with
        {
            Objects = Enumerable.Range(0, count)
                .Select(static index => new CameraAgentSkyMapObject(
                    $"star-{index:00}",
                    $"Star {index:00}",
                    "Star",
                    index / 5d,
                    80 - index * 2,
                    index * 12,
                    900,
                    600,
                    null))
                .Reverse()
                .ToArray()
        };

    private static ManualDeploymentLocationState ManualState(
        long knownVersion = 3,
        long? activeVersion = null,
        long? pendingVersion = null,
        long manualSequence = 0,
        ManualDeploymentLocationOverride? pending = null,
        DateTimeOffset? supersededAtUtc = null,
        IReadOnlyList<ManualDeploymentLocationAuditEntry>? history = null)
        => new(
            Supported: true,
            LocationId: "hvo-observatory",
            ActiveVersion: activeVersion ?? knownVersion,
            KnownVersion: knownVersion,
            NextVersion: knownVersion + 1,
            ManualSequence: manualSequence,
            Override: pending,
            OverrideSupersededAtUtc: supersededAtUtc,
            History: history ?? []);

    private static SiteProfileState ProfileState(
        string version = "v1",
        SiteProfileValues? values = null,
        string? effectiveCameraName = "East dome",
        string? settingsFilePath = SettingsPath,
        string? problem = null)
        => new(
            version,
            values ?? new SiteProfileValues("Hualapai Valley Observatory", "East dome", "Pat Example", null),
            effectiveCameraName,
            settingsFilePath,
            problem);

    private static CameraAgentSiteView SiteView(
        SiteProfileState? profile = null,
        bool mapEnabled = true,
        int zoom = 13,
        CameraAgentObjectLimitSetting? objectLimit = null,
        bool withoutObjectLimit = false,
        CameraAgentCurrentSkyRefreshSetting? currentSkyRefresh = null)
        => new(
            profile ?? ProfileState(),
            OwnerEmail,
            new CameraAgentSiteMapSettings(
                mapEnabled,
                TileTemplate,
                "© OpenStreetMap contributors",
                new Uri("https://www.openstreetmap.org/copyright"),
                zoom),
            withoutObjectLimit ? null : objectLimit ?? new CameraAgentObjectLimitSetting("v1", null, false),
            new Dictionary<string, string>(StringComparer.Ordinal) { [OwnerId] = OwnerEmail },
            withoutObjectLimit ? null : currentSkyRefresh ?? new CameraAgentCurrentSkyRefreshSetting("v1", null, false));

    internal sealed class SiteUiService(
        CameraAgentSkyMapProjectionResult? state,
        OperatorUiResult<CameraAgentSkyMapProjectionResult>? failure = null,
        ManualDeploymentLocationState? manual = null,
        IReadOnlyList<OperatorUiResult<ManualDeploymentLocationResult>>? applyResults = null,
        CameraAgentSiteView? site = null,
        OperatorUiResult<CameraAgentSiteView>? siteFailure = null,
        IReadOnlyList<OperatorUiResult<SiteProfileResult>>? profileResults = null,
        IReadOnlyList<OperatorUiResult<CameraAgentObjectLimitSetting>>? objectLimitResults = null,
        IReadOnlyList<OperatorUiResult<CameraAgentCurrentSkyRefreshSetting>>? currentSkyRefreshResults = null)
        : ICameraAgentSkyMapUiService
    {
        private ManualDeploymentLocationState? _manual = manual;
        private int _applyIndex;
        private int _profileIndex;
        private int _objectLimitIndex;
        private int _currentSkyRefreshIndex;

        internal CameraAgentSiteView Site { get; set; } = site ?? SiteView();

        internal List<DateTimeOffset?> Instants { get; } = [];

        internal List<ManualCommand> Commands { get; } = [];

        internal List<ProfileCommand> ProfileCommands { get; } = [];

        internal List<ObjectLimitCommand> ObjectLimitCommands { get; } = [];

        internal List<CurrentSkyRefreshCommand> CurrentSkyRefreshCommands { get; } = [];

        internal int ManualReads { get; private set; }

        internal int SiteReads { get; private set; }

        public ValueTask<OperatorUiResult<CameraAgentSkyMapProjectionResult>> GetSkyMapAsync(
            DateTimeOffset? atUtc,
            CancellationToken cancellationToken)
        {
            Instants.Add(atUtc);
            return ValueTask.FromResult(state is null
                ? failure ?? OperatorUiResult<CameraAgentSkyMapProjectionResult>.Failure(
                    OperatorUiResultKind.Unauthorized, "Authorization is required.")
                : OperatorUiResult<CameraAgentSkyMapProjectionResult>.Success(state));
        }

        public ValueTask<OperatorUiResult<ManualDeploymentLocationState>> GetManualLocationAsync(
            CancellationToken cancellationToken)
        {
            ManualReads++;
            return ValueTask.FromResult(_manual is null
                ? OperatorUiResult<ManualDeploymentLocationState>.Failure(
                    OperatorUiResultKind.Unavailable, "Manual deployment-location state is unavailable.")
                : OperatorUiResult<ManualDeploymentLocationState>.Success(_manual));
        }

        public ValueTask<OperatorUiResult<ManualDeploymentLocationResult>> ApplyManualLocationAsync(
            double latitudeDegrees,
            double longitudeDegrees,
            double elevationMeters,
            string timeZoneId,
            long expectedVersion,
            long expectedManualSequence,
            string idempotencyKey,
            string? reason,
            CancellationToken cancellationToken)
        {
            Commands.Add(new ManualCommand(
                latitudeDegrees,
                longitudeDegrees,
                elevationMeters,
                timeZoneId,
                expectedVersion,
                expectedManualSequence,
                idempotencyKey,
                reason));
            var results = applyResults ?? [];
            var result = results.Count == 0
                ? OperatorUiResult<ManualDeploymentLocationResult>.Failure(
                    OperatorUiResultKind.Unavailable, "The coordinate change could not be completed.")
                : results[Math.Min(_applyIndex, results.Count - 1)];
            _applyIndex++;
            if (result.IsSuccess && result.Value is { } applied)
            {
                _manual = applied.State;
            }
            return ValueTask.FromResult(result);
        }

        public ValueTask<OperatorUiResult<CameraAgentSiteView>> GetSiteAsync(CancellationToken cancellationToken)
        {
            SiteReads++;
            return ValueTask.FromResult(siteFailure ?? OperatorUiResult<CameraAgentSiteView>.Success(Site));
        }

        public ValueTask<OperatorUiResult<SiteProfileResult>> SaveSiteProfileAsync(
            SiteProfileValues profile,
            string expectedVersion,
            CancellationToken cancellationToken)
        {
            ProfileCommands.Add(new ProfileCommand(profile, expectedVersion));
            var results = profileResults ?? [];
            var result = results.Count == 0
                ? OperatorUiResult<SiteProfileResult>.Failure(
                    OperatorUiResultKind.Unavailable, "The site profile could not be saved.")
                : results[Math.Min(_profileIndex, results.Count - 1)];
            _profileIndex++;
            if (result.IsSuccess && result.Value is { } saved)
            {
                Site = Site with { Profile = saved.State };
            }
            return ValueTask.FromResult(result);
        }

        /// <summary>Without scripted results, each save succeeds and advances the settings file version.</summary>
        public ValueTask<OperatorUiResult<CameraAgentObjectLimitSetting>> SaveObjectLimitAsync(
            int? maximumObjects,
            string expectedVersion,
            CancellationToken cancellationToken)
        {
            ObjectLimitCommands.Add(new ObjectLimitCommand(maximumObjects, expectedVersion));
            var current = Site.ObjectLimit ?? new CameraAgentObjectLimitSetting("v1", null, false);
            var result = objectLimitResults is { Count: > 0 } scripted
                ? scripted[Math.Min(_objectLimitIndex, scripted.Count - 1)]
                : OperatorUiResult<CameraAgentObjectLimitSetting>.Success(current with
                {
                    Version = $"v{ObjectLimitCommands.Count + 1}",
                    SavedValue = maximumObjects?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            _objectLimitIndex++;
            if (result.IsSuccess && result.Value is { } saved)
            {
                Site = Site with { ObjectLimit = saved };
            }
            return ValueTask.FromResult(result);
        }

        /// <summary>Without scripted results, each save succeeds and advances the settings file version.</summary>
        public ValueTask<OperatorUiResult<CameraAgentCurrentSkyRefreshSetting>> SaveCurrentSkyRefreshAsync(
            int? seconds,
            string expectedVersion,
            CancellationToken cancellationToken)
        {
            CurrentSkyRefreshCommands.Add(new CurrentSkyRefreshCommand(seconds, expectedVersion));
            var current = Site.CurrentSkyRefresh ?? new CameraAgentCurrentSkyRefreshSetting("v1", null, false);
            var result = currentSkyRefreshResults is { Count: > 0 } scripted
                ? scripted[Math.Min(_currentSkyRefreshIndex, scripted.Count - 1)]
                : OperatorUiResult<CameraAgentCurrentSkyRefreshSetting>.Success(current with
                {
                    Version = $"v{CurrentSkyRefreshCommands.Count + 1}",
                    SavedValue = seconds?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            _currentSkyRefreshIndex++;
            if (result.IsSuccess && result.Value is { } saved)
            {
                Site = Site with { CurrentSkyRefresh = saved };
            }
            return ValueTask.FromResult(result);
        }

        internal sealed record ManualCommand(
            double LatitudeDegrees,
            double LongitudeDegrees,
            double ElevationMeters,
            string TimeZoneId,
            long ExpectedVersion,
            long ExpectedManualSequence,
            string IdempotencyKey,
            string? Reason);

        internal sealed record ProfileCommand(SiteProfileValues Profile, string ExpectedVersion);
    }

    internal sealed record ObjectLimitCommand(int? MaximumObjects, string ExpectedVersion);

    internal sealed record CurrentSkyRefreshCommand(int? Seconds, string ExpectedVersion);
}
