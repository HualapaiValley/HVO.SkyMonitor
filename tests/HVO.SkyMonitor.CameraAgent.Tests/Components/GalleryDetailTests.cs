using Bunit;
using Bunit.JSInterop;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Imaging;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.JSInterop;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class GalleryDetailTests
{
    private static readonly string[] ScientificFormats = ["fits", "fits.fz", "xisf"];

    private static void ConfigureGraphService(BunitContext context)
    {
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(new ProcessingExecutionPagesTests.GraphUiService());
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(OperatorUiTestData.Now));
        SetupMenuModule(context).SetVoidResult();
    }

    internal static JSRuntimeInvocationHandler SetupMenuModule(BunitContext context)
    {
        var module = context.JSInterop.SetupModule("./Components/Pages/GalleryDetail.razor.js");
        module.SetupVoid("unwatchOutsideClicks", _ => true).SetVoidResult();
        return module.SetupVoid("watchOutsideClicks", _ => true);
    }

    /// <summary>Delivers the call the browser makes for a click outside the open menu.</summary>
    private static void Dismiss(IRenderedComponent<GalleryDetail> cut, Guid artifactId) =>
        cut.InvokeAsync(() => cut.Instance.DismissDownloadMenu(artifactId)).GetAwaiter().GetResult();

    private static BunitJSModuleInterop SetupViewerModule(BunitContext context)
    {
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        module.SetupVoid("disconnect", _ => true).SetVoidResult();
        return module;
    }

    internal static CameraAgentCapturePresentation LayeredStages(CameraAgentGalleryCapture capture)
    {
        var stages = new TestOperatorUiService().Project(capture);
        return stages with
        {
            Stages = stages.Stages.Select(slot => slot.Stage == CameraAgentPresentationStage.Combined
                ? slot with
                {
                    Availability = CameraAgentPresentationSlotAvailability.Available,
                    ArtifactId = Guid.Parse("00000000-0000-0000-0000-000000000103"),
                    DisplayArtifactId = Guid.Parse("00000000-0000-0000-0000-000000000102"),
                    DisplayBasis = CameraAgentPresentationDisplayBasis.RetainedDerivative,
                    PreviewUrl = new Uri("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000102/preview", UriKind.Relative)
                } : slot).ToArray()
        };
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DetailReusesDashboardWithExactStageFactsAndFullscreen(bool canMutate)
    {
        using var context = OperatorUiTestData.CreateContext(canMutate);
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = OperatorUiTestData.Capture();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement(".sky-image-stage img");

        Assert.AreEqual(
            "/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000102/preview",
            cut.Find(".sky-image-stage img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Processed", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "1 s", StringComparison.Ordinal);
        Assert.AreEqual("true", cut.Find("#evidence-tab-Overview").GetAttribute("aria-selected"));
        Assert.IsTrue(cut.Find("#evidence-panel-Artifacts").HasAttribute("hidden"));
        Assert.AreEqual("Capture #42", cut.Find("h1").TextContent);
        cut.Find("#evidence-tab-Replay").Click();
        Assert.IsFalse(cut.Find("#evidence-panel-Replay").HasAttribute("hidden"));
        var replay = cut.FindAll("#evidence-panel-Replay a[href*='/operations/pipeline/replays/new']");
        Assert.HasCount(canMutate ? 1 : 0, replay);
        if (canMutate) Assert.AreEqual("Replay this capture", replay[0].TextContent);
        cut.Find("#evidence-tab-Overview").Click();
        Assert.IsEmpty(cut.FindAll(".image-heading .eyebrow"));
        Assert.IsNotNull(cut.Find(".sky-primary > #technical-evidence"));
        Assert.IsNotNull(cut.Find(".sky-primary > .operations-strip"));
        Assert.IsEmpty(cut.FindAll(".current-sky-summary .layers-link"));
        Assert.IsEmpty(cut.FindAll(".current-sky-summary .summary-copy"));
        Assert.HasCount(1, cut.FindComponents<CurrentSkyPage>());
        Assert.IsEmpty(cut.FindAll(".layered-workspace"));

        cut.Find("button[title='Show Raw image']").Click();

        Assert.AreEqual(
            "/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000101/preview",
            cut.Find(".sky-image-stage img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Raw", StringComparison.Ordinal);
        cut.Find("#current-sky-view-large").Click();
        cut.WaitForAssertion(() => Assert.IsTrue(context.JSInterop.Invocations.Any(static invocation =>
            invocation.Identifier == "requestFullScreen")));
        Assert.HasCount(1, cut.FindAll(".sky-image-stage img"));

        cut.Find(".sky-image-stage img").TriggerEvent("onerror", EventArgs.Empty);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Image preview unavailable", StringComparison.Ordinal));
        Assert.IsNotEmpty(cut.FindAll("#technical-evidence a[download]"));
    }

    [TestMethod]
    public void DetailNavigationStaysWithinOriginatingBoundedArchivePage()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var current = OperatorUiTestData.Capture();
        var newer = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-000000000011")) with { CaptureSequence = 43 };
        var older = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-000000000012")) with { CaptureSequence = 41 };
        CameraAgentGalleryQuery? observedQuery = null;
        var service = new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(current)),
            NeighboursHandler = (captureId, filters, _) =>
            {
                observedQuery = filters;
                return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryNeighbours>.Success(
                    new(captureId, newer.CaptureId, older.CaptureId)));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        var returnUrl = "/gallery?origin=Simulated&pageSize=3&cursor=bounded-cursor";
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
            $"/gallery/{current.CaptureId:D}",
            "returnUrl",
            returnUrl));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, current.CaptureId));

        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".capture-navigation__control[href]")));
        Assert.IsEmpty(cut.FindAll(".breadcrumb"));
        Assert.AreEqual("All captures", cut.Find(".capture-navigation__archive").TextContent);
        Assert.AreEqual("current-sky-heading", cut.Find(".capture-navigation").PreviousElementSibling?.QuerySelector("h1")?.Id);
        Assert.AreEqual("site-heading current-sky-heading", cut.Find(".capture-navigation").ParentElement?.ClassName);
        Assert.AreEqual(GalleryEvidenceOrigin.Simulated, observedQuery?.EvidenceOrigin);
        Assert.IsNull(observedQuery?.PageSize);
        Assert.IsNull(observedQuery?.Cursor);
        var links = cut.FindAll(".capture-navigation__control[href]");
        StringAssert.Contains(links[0].GetAttribute("href"), older.CaptureId.ToString(), StringComparison.Ordinal);
        StringAssert.Contains(links[1].GetAttribute("href"), newer.CaptureId.ToString(), StringComparison.Ordinal);
        Assert.IsTrue(links.All(link => link.GetAttribute("href")?.Contains("returnUrl=", StringComparison.Ordinal) == true));

        service.NeighboursHandler = (captureId, _, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryNeighbours>.Success(new(captureId, null, older.CaptureId)));
        var boundary = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, current.CaptureId));
        boundary.WaitForAssertion(() => Assert.HasCount(1, boundary.FindAll(".capture-navigation__control[href]")));
        Assert.HasCount(1, boundary.FindAll(".capture-navigation__control--disabled"));
        StringAssert.Contains(boundary.Find(".capture-navigation__control--disabled").TextContent, "Next capture unavailable", StringComparison.Ordinal);
    }

    [TestMethod]
    public void CaptureDetailPresentsOneProcessedStageWithItsExactPreviewBackingRole()
    {
        var previewId = Guid.Parse("00000000-0000-0000-0000-000000000221");
        var durableProjection = new CameraAgentCapturePresentation(
            CameraAgentPresentationStage.Preview,
            [
                new(CameraAgentPresentationStage.Raw, "Raw", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Calibrated, "Calibrated", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Combined, "Combined", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Preview, "Preview", CameraAgentPresentationSlotAvailability.Available,
                    "Available", previewId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview, "display", "image/jpeg",
                    new Uri($"/api/v1/operations/artifacts/{previewId:D}/preview", UriKind.Relative)),
                new(CameraAgentPresentationStage.Annotated, "Processed", CameraAgentPresentationSlotAvailability.Missing, "NotProduced")
            ]);

        var detailProjection = CameraAgentOperatorUiService.ProjectCaptureDetailPresentation(durableProjection);

        Assert.HasCount(4, detailProjection.Stages);
        Assert.IsFalse(detailProjection.Stages.Any(static slot => slot.Stage == CameraAgentPresentationStage.Preview));
        var processed = detailProjection.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        Assert.AreEqual("Processed", processed.Label);
        Assert.AreEqual(HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview, processed.ArtifactRole);
        Assert.AreEqual(previewId, processed.ArtifactId);
        Assert.AreEqual(CameraAgentPresentationStage.Annotated, detailProjection.SelectedStage);
    }

    [TestMethod]
    public void CaptureDetailPreservesUnavailableAnnotatedEvidenceWhenProcessedFallbackIsMissing()
    {
        var durableProjection = new CameraAgentCapturePresentation(
            null,
            [
                new(CameraAgentPresentationStage.Raw, "Raw", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Calibrated, "Calibrated", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Combined, "Combined", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Preview, "Preview", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Annotated, "Processed", CameraAgentPresentationSlotAvailability.Unavailable, "ArtifactInvalid")
            ]);

        var detailProjection = CameraAgentOperatorUiService.ProjectCaptureDetailPresentation(durableProjection);

        var processed = detailProjection.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        Assert.AreEqual(CameraAgentPresentationSlotAvailability.Unavailable, processed.Availability);
        Assert.AreEqual("ArtifactInvalid", processed.Reason);
    }

    [TestMethod]
    [DataRow("ProcessingFailed")]
    [DataRow("ProcessingSkipped")]
    public void CaptureDetailPrioritizesExplicitProcessedFailureOverUnavailableAnnotatedEvidence(string reason)
    {
        var durableProjection = new CameraAgentCapturePresentation(
            null,
            [
                new(CameraAgentPresentationStage.Raw, "Raw", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Calibrated, "Calibrated", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Combined, "Combined", CameraAgentPresentationSlotAvailability.Missing, "NotProduced"),
                new(CameraAgentPresentationStage.Preview, "Preview", CameraAgentPresentationSlotAvailability.Unavailable, reason),
                new(CameraAgentPresentationStage.Annotated, "Processed", CameraAgentPresentationSlotAvailability.Unavailable, "ArtifactInvalid")
            ]);

        var detailProjection = CameraAgentOperatorUiService.ProjectCaptureDetailPresentation(durableProjection);

        var processed = detailProjection.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        Assert.AreEqual(CameraAgentPresentationSlotAvailability.Unavailable, processed.Availability);
        Assert.AreEqual(reason, processed.Reason);
    }

    [TestMethod]
    public void LayeredDetailRendersOneBaseOneGroupedSvgAndLocalToggleControls()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = OperatorUiTestData.Capture();
        var service = new TestOperatorUiService
        {
            DetailPresentationHandler = LayeredStages,
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture)),
            PresentationHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(new(
                capture.CaptureId,
                Guid.Parse("00000000-0000-0000-0000-000000000102"),
                new string('A', 64),
                new string('B', 64),
                new string('C', 64),
                640,
                480,
                [
                    new(new string('D', 64), "scene-annotation", "hvo-layer-0", 20, true, 1_000_000, "renderer-v1", "style-v1"),
                    new(new string('E', 64), "cloud-mask", "hvo-layer-1", 30, false, 500_000, "renderer-v1", "style-v1")
                ],
                System.Text.Encoding.UTF8.GetBytes(
                    "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 640 480\"><g id=\"hvo-layer-0\"></g><g id=\"hvo-layer-1\" display=\"none\"></g></svg>"))))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        SetupViewerModule(context)
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(1, cut.FindAll(".sky-layer-canvas > img"));
            Assert.HasCount(1, cut.FindAll(".sky-layer-overlay svg"));
            Assert.HasCount(2, cut.FindAll(".sky-layer-controls input[data-layer-target]"));
            Assert.IsEmpty(cut.FindAll(".layered-workspace"));
            StringAssert.Contains(cut.Markup, "/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000102/preview", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll("script"));
        });
    }

    [TestMethod]
    public async Task ArchivedAndLiveViewsKeepSeparateLayerChoices()
    {
        const string liveKey = "hvo.currentSky.layerVisibility.v1:/";
        const string archivedKey = "hvo.archivedCapture.layerVisibility.v1:/";
        const string toggle = ".sky-layer-controls input[data-layer-target]";
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var archived = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-000000000051"));
        var service = new TestOperatorUiService
        {
            CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
                CurrentSkyPageTests.WithStructuredBase())),
            DetailPresentationHandler = LayeredStages,
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(archived)),
            PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(
                CurrentSkyPageTests.Layered(id, new string('D', 64),
                    id == archived.CaptureId ? Guid.Parse("00000000-0000-0000-0000-000000000102") : null)))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var module = SetupViewerModule(context);
        module.Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        module.Setup<string?>("readLayerVisibility", call => Equals(call.Arguments[0], liveKey)).SetResult("{\"scene-annotation\":false}");
        module.Setup<string?>("readLayerVisibility", call => Equals(call.Arguments[0], archivedKey)).SetResult(null);
        module.SetupVoid("writeLayerVisibility", _ => true).SetVoidResult();

        var live = context.Render<CurrentSkyPage>();
        var detail = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, archived.CaptureId));
        live.WaitForAssertion(() => Assert.IsFalse(live.Find(".restore-layers").HasAttribute("disabled")));
        detail.WaitForAssertion(() => Assert.IsFalse(detail.Find(".restore-layers").HasAttribute("disabled")));

        // The live view's remembered choice does not reach the archived view.
        Assert.IsFalse(live.Find(toggle).HasAttribute("checked"));
        Assert.IsTrue(detail.Find(toggle).HasAttribute("checked"));
        CollectionAssert.AreEquivalent(
            new object?[] { liveKey, archivedKey },
            module.Invocations["readLayerVisibility"].Select(static call => call.Arguments[0]).ToArray());

        // An archived choice is kept under its own key, and restoring defaults there clears only that key.
        await detail.Find(toggle).ChangeAsync(false).ConfigureAwait(false);
        await detail.Find(".restore-layers").ClickAsync().ConfigureAwait(false);

        detail.WaitForAssertion(() => CollectionAssert.AreEqual(
            new object?[] { archivedKey, "{\"scene-annotation\":false}", archivedKey, null },
            module.Invocations["writeLayerVisibility"].SelectMany(static call => call.Arguments).ToArray()));
        Assert.IsTrue(detail.Find(toggle).HasAttribute("checked"));
        Assert.IsFalse(live.Find(toggle).HasAttribute("checked"));
    }

    [TestMethod]
    public async Task SaveSelectedStackUsesLocalSelectionAndReportsSuccessOrFailure()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var capture = OperatorUiTestData.Capture();
        var selectedIdentity = new string('D', 64);
        var presentation = new CameraAgentLayeredPresentation(
            capture.CaptureId,
            Guid.Parse("00000000-0000-0000-0000-000000000102"),
            new string('A', 64),
            new string('B', 64),
            new string('C', 64),
            640,
            480,
            [new(selectedIdentity, "scene-annotation", "hvo-layer-0", 20, true, 1_000_000, "renderer-v1", "style-v1")],
            System.Text.Encoding.UTF8.GetBytes(
                "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 640 480\"><g id=\"hvo-layer-0\"></g></svg>"));
        IReadOnlyList<string>? submitted = null;
        var fail = false;
        var service = new TestOperatorUiService
        {
            DetailPresentationHandler = LayeredStages,
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture)),
            PresentationHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(presentation)),
            MaterializationHandler = (captureId, selected, _) =>
            {
                submitted = selected;
                return ValueTask.FromResult(fail
                    ? OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Failure(
                        OperatorUiResultKind.Conflict, "The retained presentation conflicts with the selected stack.")
                    : OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Success(new(
                        captureId, Guid.Parse("00000000-0000-0000-0000-000000000104"), new string('F', 64),
                        new string('A', 64), 1024, false)));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var module = SetupViewerModule(context);
        module.Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        module.SetupVoid("downloadUrl", _ => true).SetVoidResult();
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement(".sky-layer-canvas--verified");
        Assert.HasCount(1, cut.FindAll(".sky-figure figcaption .scene-semantics"));
        Assert.IsEmpty(cut.FindAll(".sky-image-stage .scene-semantics"));

        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { selectedIdentity }, submitted?.ToArray());
        cut.WaitForAssertion(() => StringAssert.Contains(
            cut.Find(".sky-layer-result[role='status']").TextContent, "new immutable artifact", StringComparison.Ordinal));

        fail = true;
        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);

        cut.WaitForAssertion(() => StringAssert.Contains(
            cut.Find("[role='alert']").TextContent, "conflicts with the selected stack", StringComparison.Ordinal));
        Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task NavigatingDuringSaveNeverShowsReceiptOnAnotherCaptureAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var first = OperatorUiTestData.Capture();
        var second = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-000000000021"));
        var selectedIdentity = new string('D', 64);
        var materializationCalls = 0;
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentPresentationMaterializationReceipt>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new TestOperatorUiService
        {
            DetailPresentationHandler = LayeredStages,
            DetailHandler = (captureId, _) => ValueTask.FromResult(
                OperatorUiResult<CameraAgentGalleryCapture>.Success(captureId == first.CaptureId ? first : second)),
            PresentationHandler = (captureId, _) => ValueTask.FromResult(
                OperatorUiResult<CameraAgentLayeredPresentation>.Success(new(
                    captureId,
                    Guid.Parse("00000000-0000-0000-0000-000000000102"),
                    new string('A', 64),
                    new string('B', 64),
                    new string('C', 64),
                    640,
                    480,
                    [new(selectedIdentity, "scene-annotation", "hvo-layer-0", 20, true, 1_000_000, "renderer-v1", "style-v1")],
                    System.Text.Encoding.UTF8.GetBytes(
                        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 640 480\"><g id=\"hvo-layer-0\"></g></svg>")))),
            MaterializationHandler = (captureId, _, _) =>
            {
                Assert.AreEqual(first.CaptureId, captureId);
                Interlocked.Increment(ref materializationCalls);
                return new(pending.Task);
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var module = SetupViewerModule(context);
        module.Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, first.CaptureId));
        cut.WaitForElement(".sky-layer-canvas--verified");

        var save = cut.Find(".sky-layer-save button").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual(1, materializationCalls));
        cut.Render(parameters => parameters.Add(page => page.CaptureId, second.CaptureId));
        pending.SetResult(OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Success(new(
            first.CaptureId, Guid.NewGuid(), new string('F', 64), new string('A', 64), 1024, false)));
        await save.ConfigureAwait(false);

        Assert.AreEqual(1, materializationCalls);
        Assert.IsEmpty(cut.FindAll(".sky-layer-result"));
        Assert.IsEmpty(cut.FindAll("[role='alert']"));
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled")));
    }

    [TestMethod]
    public void Detail_RetainsExactLineageRecipesNodesAndDirectEndpointsInTechnicalDisclosure()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var service = new TestOperatorUiService();
        var capture = OperatorUiTestData.Capture();
        service.DetailHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<HVO.SkyMonitor.CameraAgent.Common.Gallery.CameraAgentGalleryCapture>.Success(capture));
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, capture.CaptureId.ToString(), StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Source artifact IDs", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Identity SHA-256", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "preview-node", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Manifest schema", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Raw retention hold", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Dependencies", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Cloud assessment", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Mask SHA-256", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Node ID", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "selected=yes", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Raw frame", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Annotated preview", StringComparison.Ordinal);
            Assert.HasCount(2, cut.FindAll("#evidence-panel-Artifacts a[href$='/preview']"));
            Assert.HasCount(2, cut.FindAll("#evidence-panel-Artifacts a[download][href$='/content']"));
            Assert.HasCount(2, cut.FindAll("#evidence-panel-Artifacts a[download][data-format='jpeg'][href$='/preview?download=1']"));
            var raw = capture.Artifacts[0];
            foreach (var format in ScientificFormats)
            {
                Assert.AreEqual($"/api/v1/operations/gallery/{capture.CaptureId:D}/artifacts/{raw.ArtifactId:D}/export/{format}",
                    cut.Find($"#evidence-panel-Artifacts a[download][data-format='{format}']").GetAttribute("href"));
                StringAssert.Contains(cut.Find($"#evidence-panel-Artifacts [data-format='{format}'][aria-disabled='true']").TextContent,
                    "Choose the raw capture artifact", StringComparison.Ordinal);
            }
            StringAssert.Contains(cut.Markup, "raw 16-bit mono (.bin)", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".comparison-grid"));
            Assert.HasCount(5, cut.FindAll("[role='tab']"));
            Assert.IsFalse(cut.Markup.Contains("/tmp/", StringComparison.Ordinal));
            Assert.IsFalse(cut.Markup.Contains("optionsJson", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(cut.Markup.Contains("secret", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(cut.Markup.Contains("sensitive processing failure", StringComparison.OrdinalIgnoreCase));
            Assert.IsEmpty(cut.FindAll("main"));
        });
        cut.Find("#evidence-tab-Artifacts").Click();
        Assert.AreEqual("true", cut.Find("#evidence-tab-Artifacts").GetAttribute("aria-selected"));
        Assert.IsFalse(cut.Find("#evidence-panel-Artifacts").HasAttribute("hidden"));
        Assert.IsTrue(cut.Find("#evidence-panel-Overview").HasAttribute("hidden"));
        cut.Find("#evidence-tab-Artifacts").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "End" });
        Assert.AreEqual("true", cut.Find("#evidence-tab-Replay").GetAttribute("aria-selected"));
        cut.Find("#evidence-tab-Replay").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowRight" });
        Assert.AreEqual("true", cut.Find("#evidence-tab-Overview").GetAttribute("aria-selected"));
    }

    [TestMethod]
    [DataRow("missing_evidence", CameraPixelFormat.Mono16, false, "The raw capture artifact is missing.")]
    [DataRow("quarantined", CameraPixelFormat.Mono16, false, "The raw capture artifact is quarantined.")]
    [DataRow("committed", CameraPixelFormat.Rgb24, false, "This raw pixel format is unsupported.")]
    [DataRow("committed", null, false, "The raw capture layout could not be verified.")]
    [DataRow("committed", CameraPixelFormat.Mono16, true, "The raw capture exceeds the scientific export size limit.")]
    public void ScientificDownloadsExplainUnavailableRawEvidence(string state, CameraPixelFormat? format, bool tooLarge, string reason)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var sample = OperatorUiTestData.Capture();
        var capture = sample with
        {
            RawState = state,
            Artifacts =
            [
                sample.Artifacts[0] with
                {
                    PixelFormat = format,
                    ByteLength = tooLarge ? ScientificCaptureExport.MaximumSourceBytes + 1 : sample.Artifacts[0].ByteLength
                },
                sample.Artifacts[1]
            ]
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement("#evidence-tab-Artifacts").Click();
        cut.Find(".download-menu__toggle").Click();
        foreach (var extension in ScientificFormats)
        {
            Assert.IsEmpty(cut.FindAll($"a[data-format='{extension}']"));
            Assert.HasCount(2, cut.FindAll($"[data-format='{extension}'][aria-disabled='true']"));
            StringAssert.Contains(cut.Find($"[data-format='{extension}']").TextContent, reason, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("Expired", null)]
    [DataRow("Unavailable", "policy-expired")]
    public void PolicyExpiredRawDisablesOriginalAndScientificDownloads(string availability, string? reason)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var sample = OperatorUiTestData.Capture();
        var capture = sample with
        {
            Artifacts = [sample.Artifacts[0] with { Availability = availability, AvailabilityReason = reason }, sample.Artifacts[1]]
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement("#evidence-tab-Artifacts").Click();
        cut.Find(".download-menu__toggle").Click();
        foreach (var format in ScientificFormats.Append("original").Append("jpeg"))
        {
            var option = cut.Find($"[data-format='{format}']");
            Assert.AreEqual("true", option.GetAttribute("aria-disabled"));
            Assert.IsNull(option.GetAttribute("href"));
            StringAssert.Contains(option.TextContent, "Policy expired", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void DownloadMenuClosesOnOutsideClickSelectionEscapeAndTabChange()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = OperatorUiTestData.Capture();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement("#evidence-tab-Artifacts").Click();
        AngleSharp.Dom.IElement Toggle() => cut.FindAll(".download-menu__toggle")[0];
        void AssertClosed()
        {
            Assert.AreEqual("false", Toggle().GetAttribute("aria-expanded"));
            Assert.IsTrue(cut.FindAll(".download-menu ul")[0].HasAttribute("hidden"));
        }

        AssertClosed();
        Toggle().Click();
        Assert.AreEqual("true", Toggle().GetAttribute("aria-expanded"));
        Assert.IsFalse(cut.FindAll(".download-menu ul")[0].HasAttribute("hidden"));
        Dismiss(cut, capture.Artifacts[0].ArtifactId);
        AssertClosed();

        Toggle().Click();
        cut.FindAll(".download-menu ul")[0].QuerySelector("a[data-format='original']")!.Click();
        AssertClosed();

        Toggle().Click();
        Toggle().Click();
        AssertClosed();

        Toggle().Click();
        cut.FindAll(".download-menu")[0].KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        AssertClosed();

        Toggle().Click();
        cut.FindAll(".download-menu__toggle")[1].Click();
        Assert.AreEqual("false", Toggle().GetAttribute("aria-expanded"));
        Assert.AreEqual("true", cut.FindAll(".download-menu__toggle")[1].GetAttribute("aria-expanded"));
        cut.Find("#evidence-tab-Processing").Click();
        cut.Find("#evidence-tab-Artifacts").Click();
        Assert.IsEmpty(cut.FindAll(".download-menu--open"));
    }

    [TestMethod]
    public void OutsideClicksReachTheServerOnlyFromTheBrowserListener()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var watch = SetupMenuModule(context);
        watch.SetVoidResult();
        var capture = OperatorUiTestData.Capture();
        var (first, second) = (capture.Artifacts[0].ArtifactId, capture.Artifacts[1].ArtifactId);
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement("#evidence-tab-Artifacts").Click();
        cut.WaitForAssertion(() => Assert.HasCount(1, watch.Invocations));

        // The page itself has no server click handler, so a click with every menu closed costs nothing.
        Assert.Throws<MissingEventHandlerException>(() => cut.Find(".detail-page").Click());

        // The listener reads the open menu's artifact from its markup.
        cut.FindAll(".download-menu__toggle")[0].Click();
        Assert.AreEqual(first.ToString(), cut.Find(".download-menu--open").GetAttribute("data-artifact-id"));
        Dismiss(cut, first);
        Assert.IsEmpty(cut.FindAll(".download-menu--open"));

        // A late dismissal of the previous menu leaves the one opened since alone.
        cut.FindAll(".download-menu__toggle")[1].Click();
        var renders = cut.RenderCount;
        Dismiss(cut, first);
        Assert.AreEqual(second.ToString(), cut.Find(".download-menu--open").GetAttribute("data-artifact-id"));
        Assert.AreEqual(renders, cut.RenderCount);

        cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        Dismiss(cut, second);
        Assert.AreEqual(renders, cut.RenderCount);
        Assert.HasCount(1, watch.Invocations);
    }

    [TestMethod]
    [DataRow("import", false)]
    [DataRow("import", true)]
    [DataRow("watchOutsideClicks", false)]
    [DataRow("watchOutsideClicks", true)]
    public async Task FailedOutsideClickSetupRecoversWhenAMenuOpens(string failingCall, bool timesOut)
    {
        using var context = OperatorUiTestData.CreateContext();
        var (js, capture) = ConfigureMenuJs(context);
        js.Intercept = call => call != failingCall ? Task.CompletedTask : Task.FromException(
            timesOut ? new TaskCanceledException("The JS call timed out.") : new JSException("The JS call failed."));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        await cut.Find("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);
        var artifactId = capture.Artifacts[0].ArtifactId;
        Task ToggleAsync() => cut.FindAll(".download-menu__toggle")[0].ClickAsync();

        // Nothing retries, and no click reaches the server, while every menu is closed.
        Assert.HasCount(1, js.Imports);
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => cut.Find(".detail-page").ClickAsync()).ConfigureAwait(false);

        // While setup keeps failing, a click inside the page still closes the menu.
        await ToggleAsync().ConfigureAwait(false);
        Assert.HasCount(2, js.Imports);
        await cut.Find(".detail-page").ClickAsync().ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".download-menu--open"));
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => cut.Find(".detail-page").ClickAsync()).ConfigureAwait(false);

        // The next open succeeds with one live receiver, which dismisses the menu.
        js.Intercept = null;
        await ToggleAsync().ConfigureAwait(false);
        Assert.HasCount(3, js.Imports);
        // A failed import is not asked for again at an address the browser may remember as failed.
        Assert.HasCount(failingCall == "import" ? 3 : 1, js.Imports.Distinct(StringComparer.Ordinal));
        var receiver = js.LiveReceivers.Single();
        await cut.InvokeAsync(() => receiver.Value.DismissDownloadMenu(artifactId)).ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".download-menu--open"));

        // The browser listener takes over from the page handler and is not installed again.
        await ToggleAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => cut.Find(".detail-page").ClickAsync()).ConfigureAwait(false);
        Assert.HasCount(3, js.Imports);

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);
        Assert.IsEmpty(js.LiveReceivers);
        Assert.AreEqual(js.Watches, js.Unwatches);
        Assert.AreEqual(js.LoadedModules, js.ModuleDisposals);
    }

    [TestMethod]
    public async Task MenuOpenedDuringAFailingSetupIsWatchedWithoutAnotherRender()
    {
        using var context = OperatorUiTestData.CreateContext();
        var (js, capture) = ConfigureMenuJs(context);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        js.Intercept = _ => js.Imports.Count == 1 ? first.Task : Task.CompletedTask;
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        await cut.Find("#evidence-tab-Artifacts").ClickAsync().ConfigureAwait(false);
        await cut.FindAll(".download-menu__toggle")[0].ClickAsync().ConfigureAwait(false);
        Assert.HasCount(1, js.Imports);

        first.SetException(new JSException("The first import failed."));

        // No render follows the failure, so wait for the call itself rather than for markup.
        await js.Watched.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await cut.InvokeAsync(static () => { }).ConfigureAwait(false);
        Assert.HasCount(1, js.LiveReceivers);
        Assert.HasCount(2, js.Imports);
        Assert.HasCount(1, cut.FindAll(".download-menu--open"));
    }

    [TestMethod]
    [DataRow("import")]
    [DataRow("watchOutsideClicks")]
    public async Task DisposalDuringOutsideClickSetupReleasesItWhenItCompletes(string delayedCall)
    {
        using var context = OperatorUiTestData.CreateContext();
        var (js, capture) = ConfigureMenuJs(context);
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        js.Intercept = call => call == delayedCall ? delay.Task : Task.CompletedTask;
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).ConfigureAwait(false);
        Assert.AreEqual(0, js.ModuleDisposals, "The pending setup owns its resources until it completes.");
        var watches = delayedCall == "import" ? 0 : 1;
        Assert.HasCount(watches, js.LiveReceivers, "A pending call must not receive a disposed callback reference.");
        delay.SetResult();

        await js.Released.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await cut.InvokeAsync(static () => { }).ConfigureAwait(false);
        Assert.AreEqual(1, js.ModuleDisposals);
        Assert.IsEmpty(js.LiveReceivers);
        Assert.HasCount(1, js.Imports);
        Assert.AreEqual(watches, js.Watches, "Nothing registers after disposal.");
        Assert.AreEqual(watches, js.Unwatches);
    }

    private static (MenuJs Js, CameraAgentGalleryCapture Capture) ConfigureMenuJs(BunitContext context)
    {
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = new MenuJs(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(js);
        var capture = OperatorUiTestData.Capture();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        return (js, capture);
    }

    /// <summary>Serves the page's own module, with calls a test can fail or delay, and leaves the rest to bUnit.</summary>
    private sealed class MenuJs(IJSRuntime inner) : IJSRuntime, IJSObjectReference
    {
        private readonly List<DotNetObjectReference<GalleryDetail>> _receivers = [];

        internal Func<string, Task>? Intercept { get; set; }
        internal TaskCompletionSource Watched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<string> Imports { get; } = [];
        internal int LoadedModules { get; private set; }
        internal int Watches => _receivers.Count;
        internal int Unwatches { get; private set; }
        internal int ModuleDisposals { get; private set; }
        internal IReadOnlyList<DotNetObjectReference<GalleryDetail>> LiveReceivers => _receivers.Where(static receiver =>
        {
            try { return receiver.Value is not null; }
            catch (ObjectDisposedException) { return false; }
        }).ToArray();

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "import" && args?[0] is string url && url.Contains("/GalleryDetail.razor.js", StringComparison.Ordinal))
                Imports.Add(url);
            else if (identifier == "watchOutsideClicks")
            {
                _receivers.Add((DotNetObjectReference<GalleryDetail>)args![1]!);
                Watched.TrySetResult();
            }
            else if (identifier == "unwatchOutsideClicks")
                Unwatches++;
            else
                return await inner.InvokeAsync<TValue>(identifier, args).ConfigureAwait(false);
            if (Intercept is { } intercept) await intercept(identifier).ConfigureAwait(false);
            if (identifier != "import") return default!;
            LoadedModules++;
            return (TValue)(object)this;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync()
        {
            ModuleDisposals++;
            Released.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public void StagedRawDownloadsReportPendingPublication()
    {
        const string pending = "The raw capture is waiting to be published.";
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var sample = OperatorUiTestData.Capture();
        var capture = sample with
        {
            Artifacts =
            [
                sample.Artifacts[0] with { Availability = "Unavailable", AvailabilityReason = "raw-evidence-not-visible" },
                sample.Artifacts[1]
            ]
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForElement("#evidence-tab-Artifacts").Click();

        var menus = cut.FindAll(".download-menu");
        Assert.IsEmpty(menus[0].QuerySelectorAll("a[download]"));
        foreach (var format in ScientificFormats.Append("original").Append("jpeg"))
        {
            var option = menus[0].QuerySelector($"[data-format='{format}'][aria-disabled='true']");
            Assert.AreEqual(pending, option?.QuerySelector("small")?.TextContent, format);
        }
        // The published derivative keeps its own bytes; only the exports that need the raw capture wait.
        Assert.IsNotNull(menus[1].QuerySelector("a[download][data-format='original']"));
        foreach (var format in ScientificFormats)
            Assert.AreEqual(pending, menus[1].QuerySelector($"[data-format='{format}'] small")?.TextContent, format);
        Assert.IsFalse(cut.Markup.Contains("layout could not be verified", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MetadataArtifactsOfferOnlyJsonDownload()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var baseline = OperatorUiTestData.Capture();
        var metadata = baseline.Artifacts[0] with
        {
            ArtifactId = Guid.Parse("00000000-0000-0000-0000-000000000109"),
            Role = HVO.SkyMonitor.AgentCore.FrameArtifactRole.Metadata,
            Variant = "overlay-manifest-v1",
            MediaType = "application/vnd.hvo.overlay-manifest+json",
            PreviewReconstructionSupported = false
        };
        var capture = baseline with { Artifacts = [.. baseline.Artifacts, metadata] };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        });

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            var row = cut.FindAll("#evidence-panel-Artifacts .evidence-rows > li")
                .Single(item => item.TextContent.Contains("Capture metadata", StringComparison.Ordinal));
            var options = row.QuerySelectorAll(".download-menu [data-format]");
            Assert.HasCount(1, options);
            Assert.AreEqual("original", options[0].GetAttribute("data-format"));
            StringAssert.Contains(options[0].TextContent, "JSON file", StringComparison.Ordinal);
            StringAssert.Contains(options[0].TextContent, "Overlay layer manifest (.json)", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void ReturnUrl_AllowsGalleryQueryAndRejectsExternalOrNonGalleryTargets()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var service = new TestOperatorUiService();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var capture = OperatorUiTestData.Capture();
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        navigation.NavigateTo(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
            "/gallery/capture",
            "returnUrl",
            "/gallery?origin=Simulated&cursor=abc"));
        var local = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        local.WaitForAssertion(() => Assert.AreEqual(
            "/gallery?origin=Simulated&cursor=abc",
             local.Find(".capture-navigation__archive").GetAttribute("href")));

        navigation.NavigateTo(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
            "/gallery/capture",
            "returnUrl",
            "https://attacker.example/gallery"));
        var rejected = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        rejected.WaitForAssertion(() => Assert.AreEqual("/gallery", rejected.Find(".capture-navigation__archive").GetAttribute("href")));
    }

    [TestMethod]
    public void MissingExtendedDetail_RendersExplicitUnavailableStates()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var capture = OperatorUiTestData.Capture() with { Detail = null };
        var service = new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(
                OperatorUiResult<HVO.SkyMonitor.CameraAgent.Common.Gallery.CameraAgentGalleryCapture>.Success(capture))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Extended capture evidence is unavailable", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Cloud assessment is unavailable", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void DetailWithoutDisplayableArtifact_KeepsOriginalAndScientificDownloads()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var service = new TestOperatorUiService();
        var capture = OperatorUiTestData.Capture() with
        {
            Artifacts = [OperatorUiTestData.Capture().Artifacts[0] with
            {
                MediaType = "application/octet-stream",
                PreviewReconstructionSupported = false
            }]
        };
        service.DetailHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<HVO.SkyMonitor.CameraAgent.Common.Gallery.CameraAgentGalleryCapture>.Success(capture));
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "This capture cannot be displayed", StringComparison.Ordinal));
        Assert.HasCount(4, cut.FindAll("#evidence-panel-Artifacts a[download]"));
        Assert.HasCount(1, cut.FindAll("#evidence-panel-Artifacts a[download][data-format='original']"));
        foreach (var format in ScientificFormats)
            Assert.HasCount(1, cut.FindAll($"#evidence-panel-Artifacts a[download][data-format='{format}']"));
        Assert.HasCount(1, cut.FindAll("#evidence-panel-Artifacts [data-format='jpeg'][aria-disabled='true']"));
        Assert.IsEmpty(cut.FindAll("#evidence-panel-Artifacts a[href$='/preview']"));
    }

    [TestMethod]
    public void CurrentEvidenceDistinguishesInfrastructureAndUnexecutedNodesFromLegacyRecords()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var baseline = OperatorUiTestData.Capture();
        var completedUtc = OperatorUiTestData.Now;
        var detail = baseline.Detail! with
        {
            ProcessingNodes =
            [
                new CameraAgentGalleryProcessingNodeDetail(
                    "infrastructure", [], 1, completedUtc, null, new string('A', 64),
                    completedUtc.AddMilliseconds(-2), 2, null, []),
                new CameraAgentGalleryProcessingNodeDetail(
                    "blocked", ["source"], 1, completedUtc, "dependency-unavailable", new string('A', 64),
                    null, null, "Skipped", [])
            ]
        };
        var capture = baseline with
        {
            ProcessingNodes =
            [
                new CameraAgentGalleryProcessingNode("infrastructure", true, "Completed", null, null, null, []),
                new CameraAgentGalleryProcessingNode("blocked", false, "Skipped", "preview", null, null, [])
            ],
            Detail = detail
        };
        var service = new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);

        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Not applicable (infrastructure node)", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Not executed", StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("Unavailable for legacy processing record", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task ArchivedWorkspaceNeverPollsLatestAndKeepsSelectionOnRetry()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.Services.AddSingleton<TimeProvider>(new NoPollingTimeProvider());
        var service = new TestOperatorUiService();
        var capture = OperatorUiTestData.Capture();
        var currentReads = 0;
        var exactReads = 0;
        service.CurrentSkyHandler = _ =>
        {
            currentReads++;
            throw new AssertFailedException("An archived view must not read Current Sky.");
        };
        service.DetailHandler = (id, _) =>
        {
            Assert.AreEqual(capture.CaptureId, id);
            exactReads++;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(capture));
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(QueryHelpers.AddQueryString($"/gallery/{capture.CaptureId:D}", "returnUrl", "/gallery?cursor=retained"));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        var source = cut.Find(".sky-image-stage img").GetAttribute("src");
        await cut.Find(".refresh-link").ClickAsync().ConfigureAwait(false);

        Assert.AreEqual(0, currentReads);
        Assert.AreEqual(1, exactReads);
        Assert.AreEqual("Capture #42", cut.Find("h1").TextContent);
        Assert.AreEqual(source, cut.Find(".sky-image-stage img").GetAttribute("src"));
        Assert.AreEqual("true", cut.Find("button[title='Show Raw image']").GetAttribute("aria-pressed"));
        Assert.IsEmpty(cut.FindAll(".live-indicator"));
        Assert.AreEqual(new Uri(navigation.Uri).PathAndQuery + "#technical-evidence",
            cut.Find(".figure-actions a").GetAttribute("href"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingOrMismatchedCaptureNeverRendersAnotherCapture(bool mismatched)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var requested = Guid.NewGuid();
        var service = new TestOperatorUiService
        {
            DetailHandler = (_, _) => ValueTask.FromResult(mismatched
                ? OperatorUiResult<CameraAgentGalleryCapture>.Success(OperatorUiTestData.Capture())
                : OperatorUiResult<CameraAgentGalleryCapture>.Failure(OperatorUiResultKind.NotFound, "Capture not found."))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, requested));
        Assert.HasCount(1, cut.FindAll(".detail-state--error"));
        Assert.IsEmpty(cut.FindComponents<CurrentSkyPage>());
        Assert.IsEmpty(cut.FindAll("img"));
    }

    [TestMethod]
    public async Task LateNeighbourResponseCannotReplaceNewCaptureNavigation()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var first = OperatorUiTestData.Capture();
        var second = first with { CaptureId = Guid.NewGuid(), CaptureSequence = 99 };
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentGalleryNeighbours>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new TestOperatorUiService
        {
            DetailHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(id == first.CaptureId ? first : second)),
            NeighboursHandler = (id, _, _) => id == first.CaptureId ? new(pending.Task)
                : ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryNeighbours>.Success(new(id, null, first.CaptureId)))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, first.CaptureId));
        cut.Render(parameters => parameters.Add(page => page.CaptureId, second.CaptureId));
        var unrelated = Guid.NewGuid();
        pending.SetResult(OperatorUiResult<CameraAgentGalleryNeighbours>.Success(new(first.CaptureId, unrelated, unrelated)));
        await cut.InvokeAsync(() => Task.CompletedTask).ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.AreEqual("Capture #99", cut.Find("h1").TextContent));
        var link = cut.Find(".capture-navigation__control[href]");
        StringAssert.Contains(link.GetAttribute("href"), first.CaptureId.ToString("D"), StringComparison.Ordinal);
        Assert.IsFalse(cut.Markup.Contains(unrelated.ToString("D"), StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("product=Combined&outcome=TerminalFailure", true)]
    [DataRow("q=single&product=Combined", false)]
    public void NeighbourQueryKeepsArchiveFiltersOrDisablesPageLocalSearch(string query, bool expectedRead)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        CameraAgentGalleryQuery? observed = null;
        var service = new TestOperatorUiService
        {
            NeighboursHandler = (id, filters, _) =>
            {
                observed = filters;
                return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryNeighbours>.Success(new(id, null, null)));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(QueryHelpers.AddQueryString(
            $"/gallery/{OperatorUiTestData.Capture().CaptureId:D}", "returnUrl", $"/gallery?{query}"));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, OperatorUiTestData.Capture().CaptureId));
        Assert.AreEqual(expectedRead, observed is not null);
        if (expectedRead)
        {
            Assert.AreEqual(HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined, observed!.ProcessingRole);
            Assert.AreEqual("TerminalFailure", observed.ProcessingStatus);
        }
        Assert.AreEqual($"/gallery?{query}", cut.Find(".capture-navigation__archive").GetAttribute("href"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DisclosureInteropFailurePreservesCaptureAndManualEvidence(bool importFails)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var capture = OperatorUiTestData.Capture();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService());
        if (importFails)
            context.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FailingImportRuntime());
        else
            SetupViewerModule(context)
                .SetupVoid("openTechnicalEvidence", _ => true).SetException(new Microsoft.JSInterop.JSException("private browser diagnostic"));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        await cut.Find(".figure-actions a").ClickAsync().ConfigureAwait(false);
        StringAssert.Contains(cut.Find(".technical-evidence-error").TextContent, "below the image", StringComparison.Ordinal);
        Assert.AreEqual("Capture #42", cut.Find("h1").TextContent);
        Assert.HasCount(5, cut.FindAll("#technical-evidence [role='tab']"));
        Assert.IsFalse(cut.Markup.Contains("private browser diagnostic", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DisposalCancelsPendingCaptureRead()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(new TestOperatorUiService
        {
            DetailHandler = async (_, token) =>
            {
                using var registration = token.Register(() => cancellationObserved.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return OperatorUiResult<CameraAgentGalleryCapture>.Failure(OperatorUiResultKind.Unavailable, "unreachable");
            }
        });
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, Guid.NewGuid()));
        cut.WaitForElement(".detail-state[role='status']");

        await cut.Instance.DisposeAsync().ConfigureAwait(false);

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    [TestMethod]
    public void DetailBindsCenteredBaseRevisionLegacyAndSelectionQueryParameters()
    {
        var capture = OperatorUiTestData.Capture();
        var primaryBase = new string('A', 64);
        var legacyBase = new string('B', 64);
        var primaryRev = new string('C', 64);
        var legacyRev = new string('D', 64);
        var selectionId = Guid.Parse("19230000-0000-0000-0000-000000007777");

        AssertRequest($"/gallery/{capture.CaptureId:D}?base={primaryBase}&revision={primaryRev}",
            expectedBase: primaryBase, expectedRevision: primaryRev, expectedSelection: null);
        AssertRequest($"/gallery/{capture.CaptureId:D}?baseId={legacyBase}&revisionId={legacyRev}",
            expectedBase: legacyBase, expectedRevision: legacyRev, expectedSelection: null);
        AssertRequest($"/gallery/{capture.CaptureId:D}?base={primaryBase}&baseId={legacyBase}&revision={primaryRev}&revisionId={legacyRev}",
            expectedBase: primaryBase, expectedRevision: primaryRev, expectedSelection: null);
        AssertRequest($"/gallery/{capture.CaptureId:D}?selection={selectionId:D}",
            expectedBase: null, expectedRevision: null, expectedSelection: selectionId);

        void AssertRequest(string url, string? expectedBase, string? expectedRevision, Guid? expectedSelection)
        {
            using var context = OperatorUiTestData.CreateContext();
            ConfigureGraphService(context);
            context.JSInterop.Mode = JSRuntimeMode.Loose;
            CameraAgentCenteredArchiveRequest? observed = null;
            var service = new TestOperatorUiService
            {
                CenteredDetailViewHandler = (id, request, _) =>
                {
                    Assert.AreEqual(capture.CaptureId, id);
                    observed = request;
                    return ValueTask.FromResult(OperatorUiResult<CameraAgentCaptureDetailView>.Success(
                        new(capture, new(CameraAgentPresentationStage.Raw, OperatorUiTestData.CurrentImage().Stages))));
                }
            };
            context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
            var navigation = context.Services.GetRequiredService<NavigationManager>();
            navigation.NavigateTo(url);

            var cut = context.Render<GalleryDetail>(parameters =>
                parameters.Add(page => page.CaptureId, capture.CaptureId));

            cut.WaitForAssertion(() => Assert.IsNotNull(observed));
            Assert.AreEqual(expectedBase, observed!.BaseId);
            Assert.AreEqual(expectedRevision, observed.RevisionId);
            Assert.AreEqual(expectedSelection, observed.SelectionId);
        }
    }

    [TestMethod]
    public void DetailHandlesMalformedSelectionQueryParameterWithExplicitUnavailableNotice()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = OperatorUiTestData.Capture();
        CameraAgentCenteredArchiveRequest? observed = null;
        var service = new TestOperatorUiService
        {
            CenteredDetailViewHandler = (id, request, _) =>
            {
                Assert.AreEqual(capture.CaptureId, id);
                observed = request;
                var archive = new CameraAgentCenteredArchiveView(
                    id,
                    [],
                    null,
                    null,
                    CameraAgentLayeredPresentationStatus.NotRetained,
                    null,
                    null,
                    "The requested saved personal selection is invalid.",
                    null);
                return ValueTask.FromResult(OperatorUiResult<CameraAgentCaptureDetailView>.Success(
                    new(capture, new(CameraAgentPresentationStage.Raw, OperatorUiTestData.CurrentImage().Stages))
                    {
                        CenteredArchive = archive
                    }));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/gallery/{capture.CaptureId:D}?selection=not-a-guid");

        var cut = context.Render<GalleryDetail>(parameters =>
            parameters.Add(page => page.CaptureId, capture.CaptureId));

        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(observed);
            Assert.IsTrue(observed!.HasExplicitTarget);
            Assert.AreEqual(Guid.Empty, observed.SelectionId);
            StringAssert.Contains(cut.Find(".centered-selection-error").TextContent, "saved personal selection is invalid", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".sky-layer-workspace"));
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GalleryDetailSkipsAndCancelsArchiveLoadWhenHostApplicationIsStopping(bool alreadyStopping)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var stopping = new CancellationTokenSource();
        if (alreadyStopping) await stopping.CancelAsync().ConfigureAwait(false);
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        context.Services.AddSingleton(lifetime.Object);

        var capture = OperatorUiTestData.Capture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = new TestOperatorUiService
        {
            CenteredDetailViewHandler = async (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
                using var _ = token.Register(() => canceled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return OperatorUiResult<CameraAgentCaptureDetailView>.Failure(OperatorUiResultKind.Unauthorized, "Denied");
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = $"/gallery/{capture.CaptureId:D}?base={new string('a', 64)}&revision={new string('b', 64)}";
        navigation.NavigateTo(initialUri);

        var cut = context.Render<GalleryDetail>(parameters =>
            parameters.Add(page => page.CaptureId, capture.CaptureId));

        if (alreadyStopping)
        {
            Assert.AreEqual(0, Volatile.Read(ref calls));
            StringAssert.Contains(cut.Find(".detail-state[role='status']").TextContent, "CameraAgent is stopping", StringComparison.Ordinal);
        }
        else
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await stopping.CancelAsync().ConfigureAwait(false);
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreEqual(1, Volatile.Read(ref calls));
            cut.WaitForAssertion(() =>
                StringAssert.Contains(cut.Find(".detail-state[role='status']").TextContent, "CameraAgent is stopping", StringComparison.Ordinal));
        }

        Assert.AreEqual(navigation.ToAbsoluteUri(initialUri).ToString(), navigation.Uri);
        Assert.IsEmpty(cut.FindAll(".detail-state--error"));
        Assert.IsEmpty(cut.FindAll("[role='alert']"));
        Assert.IsEmpty(cut.FindAll(".centered-selection-error"));
        Assert.IsEmpty(cut.FindComponents<CurrentSkyPage>());
        Assert.IsEmpty(cut.FindAll("#technical-evidence"));
        Assert.IsEmpty(cut.FindAll("a[href*='/operations/pipeline/replays/new']"));
    }

    [TestMethod]
    public async Task GalleryDetailClearsStaleCaptureAndSuppressesActionsWhenParametersChangeAfterHostStop()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        context.Services.AddSingleton(lifetime.Object);

        var captureA = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-0000000000a1")) with { CaptureSequence = 42 };
        var captureB = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-0000000000b2")) with { CaptureSequence = 99 };
        var calls = 0;
        var service = new TestOperatorUiService
        {
            DetailHandler = (id, _) =>
            {
                Interlocked.Increment(ref calls);
                Assert.AreEqual(captureA.CaptureId, id);
                return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(captureA));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = $"/gallery/{captureA.CaptureId:D}";
        navigation.NavigateTo(initialUri);

        var cut = context.Render<GalleryDetail>(parameters =>
            parameters.Add(page => page.CaptureId, captureA.CaptureId));
        cut.WaitForElement("#technical-evidence");
        Assert.AreEqual("Capture #42", cut.Find("h1").TextContent);
        Assert.AreEqual(1, Volatile.Read(ref calls));

        await stopping.CancelAsync().ConfigureAwait(false);
        var updatedUri = $"/gallery/{captureB.CaptureId:D}?base={new string('c', 64)}&revision={new string('d', 64)}";
        navigation.NavigateTo(updatedUri);
        cut.Render(parameters => parameters.Add(page => page.CaptureId, captureB.CaptureId));

        Assert.AreEqual(1, Volatile.Read(ref calls));
        StringAssert.Contains(cut.Find(".detail-state[role='status']").TextContent, "CameraAgent is stopping", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll(".detail-state--error"));
        Assert.IsEmpty(cut.FindAll("[role='alert']"));
        Assert.IsEmpty(cut.FindComponents<CurrentSkyPage>());
        Assert.IsEmpty(cut.FindAll("#technical-evidence"));
        Assert.IsEmpty(cut.FindAll("a[href*='/operations/pipeline/replays/new']"));
        Assert.IsFalse(cut.Markup.Contains("Capture #42", StringComparison.Ordinal));
        Assert.IsFalse(cut.Markup.Contains(captureA.CaptureId.ToString("D"), StringComparison.Ordinal));
        Assert.IsFalse(cut.Markup.Contains(captureB.CaptureId.ToString("D"), StringComparison.Ordinal));
        Assert.AreEqual(navigation.ToAbsoluteUri(updatedUri).ToString(), navigation.Uri);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GalleryDetailIgnoresLateUncanceledResultOnHostStop(bool returnUnauthorized)
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        context.Services.AddSingleton(lifetime.Object);

        var capture = OperatorUiTestData.Capture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<OperatorUiResult<CameraAgentCaptureDetailView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new TestOperatorUiService
        {
            CenteredDetailViewHandler = (_, _, _) =>
            {
                started.TrySetResult();
                return new ValueTask<OperatorUiResult<CameraAgentCaptureDetailView>>(completion.Task);
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = $"/gallery/{capture.CaptureId:D}?base={new string('a', 64)}&revision={new string('b', 64)}";
        navigation.NavigateTo(initialUri);

        var cut = context.Render<GalleryDetail>(parameters =>
            parameters.Add(page => page.CaptureId, capture.CaptureId));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await stopping.CancelAsync().ConfigureAwait(false);

        completion.SetResult(returnUnauthorized
            ? OperatorUiResult<CameraAgentCaptureDetailView>.Failure(OperatorUiResultKind.Unauthorized, "Denied")
            : OperatorUiResult<CameraAgentCaptureDetailView>.Success(
                new(capture, new TestOperatorUiService().Project(capture))));

        cut.WaitForAssertion(() =>
            StringAssert.Contains(cut.Find(".detail-state[role='status']").TextContent, "CameraAgent is stopping", StringComparison.Ordinal));
        Assert.AreEqual(navigation.ToAbsoluteUri(initialUri).ToString(), navigation.Uri);
        Assert.IsEmpty(cut.FindAll(".detail-state--error"));
        Assert.IsEmpty(cut.FindAll("[role='alert']"));
        Assert.IsEmpty(cut.FindComponents<CurrentSkyPage>());
        Assert.IsEmpty(cut.FindAll("#technical-evidence"));
    }

    [TestMethod]
    public async Task GalleryDetailSupersededGenerationNeverClearsNewerCaptureState()
    {
        using var context = OperatorUiTestData.CreateContext();
        ConfigureGraphService(context);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        context.Services.AddSingleton(lifetime.Object);

        var captureA = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-0000000000c1")) with { CaptureSequence = 42 };
        var captureB = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-0000000000d2")) with { CaptureSequence = 99 };
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCompletion = new TaskCompletionSource<OperatorUiResult<CameraAgentGalleryCapture>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new TestOperatorUiService
        {
            DetailHandler = (id, _) =>
            {
                if (id == captureA.CaptureId)
                {
                    firstStarted.TrySetResult();
                    return new ValueTask<OperatorUiResult<CameraAgentGalleryCapture>>(firstCompletion.Task);
                }
                return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(captureB));
            }
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = $"/gallery/{captureA.CaptureId:D}";
        navigation.NavigateTo(initialUri);

        var cut = context.Render<GalleryDetail>(parameters =>
            parameters.Add(page => page.CaptureId, captureA.CaptureId));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        cut.Render(parameters => parameters.Add(page => page.CaptureId, captureB.CaptureId));
        cut.WaitForAssertion(() => Assert.AreEqual("Capture #99", cut.Find("h1").TextContent));

        firstCompletion.SetResult(OperatorUiResult<CameraAgentGalleryCapture>.Failure(OperatorUiResultKind.Unauthorized, "Denied"));
        await Task.Delay(50).ConfigureAwait(false);

        Assert.AreEqual("Capture #99", cut.Find("h1").TextContent);
        Assert.IsEmpty(cut.FindAll(".detail-state--error"));
        Assert.AreEqual(navigation.ToAbsoluteUri(initialUri).ToString(), navigation.Uri);
    }

    private sealed class NoPollingTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => OperatorUiTestData.Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => throw new AssertFailedException("Historical capture must not start a polling timer.");
    }

    private sealed class FailingImportRuntime : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromException<TValue>(new Microsoft.JSInterop.JSException("private browser diagnostic"));
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);
    }
}
