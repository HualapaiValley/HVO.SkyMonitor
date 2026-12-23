using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.Presentation;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed partial class CurrentSkyPageTests
{
    [TestMethod]
    public void ExpiredStagesExplainPolicyOnCurrentSkySelectorAndArchiveCard()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var current = OperatorUiTestData.CurrentImage();
        var expired = new CameraAgentPresentationSlot(CameraAgentPresentationStage.Raw, "Raw",
            CameraAgentPresentationSlotAvailability.Unavailable, "PolicyExpired");
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            current with { Stages = current.Stages.Select(slot => slot.Stage == expired.Stage ? expired : slot).ToArray() }));

        var sky = context.Render<CurrentSkyPage>();
        StringAssert.Contains(sky.WaitForElement("#stage-unavailable").TextContent, "Raw: This stage expired by storage policy.",
            StringComparison.Ordinal);
        var selector = context.Render<ImageStageSelector>(parameters => parameters.Add(component => component.Stages, [expired]));
        StringAssert.Contains(selector.Find(".stage-selector__reason").TextContent, "Raw: This stage expired by storage policy.",
            StringComparison.Ordinal);
        var card = context.Render<ArchiveCard>(parameters => parameters
            .Add(component => component.Capture, OperatorUiTestData.Capture())
            .Add(component => component.Presentation, new CameraAgentCapturePresentation(null, [expired]))
            .Add(component => component.DetailUrl, new Uri("/gallery/capture", UriKind.Relative)));
        StringAssert.Contains(card.Find(".capture-image-placeholder").TextContent, "Preview expired by storage policy", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("ProcessingFailed", "Processing could not create a displayable image")]
    [DataRow("ArtifactUnavailable", "Preview unavailable")]
    [DataRow("ArtifactInvalid", "The produced artifact failed validation")]
    [DataRow("PreviewBoundsExceeded", "The preview exceeds safe display limits")]
    public void ArchiveCardPrioritizesUnexpectedFailuresOverPolicyExpiry(string reason, string title)
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);
        CameraAgentPresentationSlot[] stages =
        [
            new(CameraAgentPresentationStage.Raw, "Raw", CameraAgentPresentationSlotAvailability.Unavailable, "PolicyExpired"),
            new(CameraAgentPresentationStage.Annotated, "Annotated", CameraAgentPresentationSlotAvailability.Unavailable, reason)
        ];
        var card = context.Render<ArchiveCard>(parameters => parameters
            .Add(component => component.Capture, OperatorUiTestData.Capture())
            .Add(component => component.Presentation, new CameraAgentCapturePresentation(null, stages))
            .Add(component => component.DetailUrl, new Uri("/gallery/capture", UriKind.Relative)));

        Assert.AreEqual(title, card.Find(".capture-image-placeholder b").TextContent);
        Assert.AreEqual($"Open capture {card.Instance.Capture.CaptureSequence} detail. {title}.",
            card.Find("a.capture-image").GetAttribute("aria-label"));
    }

    [TestMethod]
    public void ViewerCanReadCurrentSkyWithoutOverlayMutations()
    {
        using var context = OperatorUiTestData.CreateContext(canMutate: false);
        Configure(context);
        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() => Assert.Contains("Current Sky", cut.Find("h1").TextContent, StringComparison.OrdinalIgnoreCase));
        Assert.IsEmpty(cut.FindAll("a[href*='/operations/pipeline/graphs/new'], .save-centered-selection, .sky-layer-save"));
        Assert.DoesNotContain("Save personal view selection", cut.Markup);
        Assert.DoesNotContain("Download selected stack", cut.Markup);
    }

    [TestMethod]
    public void ConstellationSettingsLinkTargetsTheActiveGraphOverlaySection()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);
        var cut = context.Render<CurrentSkyPage>();
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay']"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/new?section=deep-sky#deep-sky']"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/new?section=projected-scene#projected-scene']"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/new?section=cloud-layer#cloud-layer']"));
        Assert.IsNotNull(cut.Find("a[href='/operations/pipeline/graphs/new?section=weather-cloud-overlay#weather-cloud-overlay']"));
    }

    [TestMethod]
    [DataRow("Available", "35.33°, -113.99° / 1100 m")]
    [DataRow("NotRetained", "Location not retained for this capture")]
    [DataRow("Unavailable", "Historical location unavailable")]
    public void SiteFactsShowCapturedCoordinatesAndVersionOrExplicitAbsence(string availability, string expected)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var location = availability == "Available"
            ? new CameraAgentCaptureLocationFacts(availability, 35.33, -113.99, 1100, "America/Phoenix", 7)
            : new CameraAgentCaptureLocationFacts(availability);
        capture = capture with { Detail = capture.Detail! with { Location = location } };
        var facts = CameraAgentCurrentSkyFactsProjector.Project(capture, ObservingDayCalendar.Utc);
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage(), facts, null)));

        var cut = context.Render<CurrentSkyPage>();
        var site = cut.FindAll(".rig-facts dl > div").Single(div => div.QuerySelector("dt")!.TextContent == "Site");

        StringAssert.Contains(site.TextContent, expected, StringComparison.Ordinal);
        if (availability == "Available")
        {
            StringAssert.Contains(site.TextContent, "America/Phoenix / recorded deployment v7", StringComparison.Ordinal);
            Assert.IsFalse(site.QuerySelector("dd")!.ClassList.Contains("fact-unavailable"));
        }
        else
        {
            Assert.IsTrue(site.QuerySelector("dd")!.ClassList.Contains("fact-unavailable"));
            Assert.IsNull(site.QuerySelector("small"));
        }
    }

    [TestMethod]
    [DataRow("absent", "No retained outcome")]
    [DataRow("waiting", "Waiting for detector")]
    [DataRow("unassessed", "Not assessed")]
    [DataRow("clear", "No causal candidates")]
    [DataRow("candidate", "2 causal candidates")]
    [DataRow("failed", "Detector failed")]
    [DataRow("retry", "Detector retrying")]
    [DataRow("unavailable", "Outcome unavailable")]
    [DataRow("foreign", "Outcome unavailable")]
    [DataRow("denied", "")]
    public void TransientCardUsesOnlyTheDisplayedCapturesRetainedOutcome(string scenario, string expected)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.TransientHandler = (id, _) =>
        {
            if (scenario == "unavailable") throw new IOException("private-storage-location");
            if (scenario == "denied") return ValueTask.FromResult(
                OperatorUiResult<CameraAgentCaptureTransientView>.Failure(OperatorUiResultKind.Unauthorized, "Denied"));
            var run = scenario == "absent" ? null : new HVO.SkyMonitor.CameraAgent.Common.Transients.TransientCaptureRunState(
                scenario == "failed" ? "quarantined" : "completed",
                scenario switch { "waiting" => null, "retry" => "retry_wait", "failed" => "quarantined", _ => "completed" },
                scenario is "clear" or "candidate" or "foreign" ? true : null,
                1, scenario == "candidate" ? 2 : 0, scenario == "candidate" ? 1 : 0, 0, OperatorUiTestData.Now);
            return ValueTask.FromResult(OperatorUiResult<CameraAgentCaptureTransientView>.Success(new(
                scenario == "foreign" ? Guid.NewGuid() : id,
                HVO.SkyMonitor.CameraAgent.Common.Options.TransientOperatingMode.Off, run)));
        };

        var cut = context.Render<CurrentSkyPage>();

        if (scenario == "denied")
        {
            var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
            cut.WaitForAssertion(() => Assert.IsTrue(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal)));
            Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
            return;
        }
        cut.WaitForAssertion(() => Assert.AreEqual(expected, cut.Find(".metric-icon.transient + div strong").TextContent));
        Assert.IsNotEmpty(cut.FindAll(".sky-image-stage img"));
        Assert.IsFalse(cut.Markup.Contains("#1005", StringComparison.Ordinal));
        Assert.IsFalse(cut.Markup.Contains("private-storage-location", StringComparison.Ordinal));
        if (scenario == "candidate")
            StringAssert.Contains(cut.Find(".metric-icon.transient + div").TextContent, "Candidates are not confirmed events", StringComparison.Ordinal);
        if (scenario == "absent")
            StringAssert.Contains(cut.Find(".metric-icon.transient + div").TextContent, "now", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AnOptionalTransientReadDoesNotDelayTheImageAndDisposalDiscardsItsResult()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentCaptureTransientView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TransientHandler = (_, _) => new(pending.Task);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-image-stage img");
        Assert.AreEqual("Outcome not loaded", cut.Find(".metric-icon.transient + div strong").TextContent);

        await cut.Instance.DisposeAsync().ConfigureAwait(false);
        pending.SetResult(OperatorUiResult<CameraAgentCaptureTransientView>.Failure(OperatorUiResultKind.Unauthorized, "Denied"));

        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        Assert.IsFalse(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("normal")]
    [DataRow("missing")]
    [DataRow("denied")]
    public void SourceTimingUsesTheExactWindowAndAuthorizationDenialClearsTheImage(string outcome)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var (lineage, product, captures) = Gallery.CameraAgentCombinedSpanProjectorTests.CreateWindow();
        context.JSInterop.SetupModule("./Components/Presentation/RetainedPreviewImage.razor.js")
            .Setup<bool>("hasFailed", _ => true).SetResult(false);
        var endpoint = captures[^1];
        var facts = CameraAgentCurrentSkyFactsProjector.Project(endpoint, ObservingDayCalendar.Utc) with { CombinedLineage = lineage };
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(new(OperatorUiTestData.CurrentImage(), facts, null)));
        service.ProductDetailHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentProductDetail>.Success(product));
        service.DetailHandler = (id, _) => ValueTask.FromResult(outcome == "denied"
            ? OperatorUiResult<CameraAgentGalleryCapture>.Failure(OperatorUiResultKind.Unauthorized, "Denied")
            : outcome == "missing"
                ? OperatorUiResult<CameraAgentGalleryCapture>.Failure(OperatorUiResultKind.NotFound, "Missing")
                : OperatorUiResult<CameraAgentGalleryCapture>.Success(captures.Single(capture => capture.CaptureId == id)));
        var cut = context.Render<CurrentSkyPage>();
        if (outcome == "denied")
        {
            var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
            cut.WaitForAssertion(() => Assert.IsTrue(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal)));
            Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
        }
        else
        {
            cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".lineage-facts").TextContent,
                outcome == "normal" ? "17 seconds (first to last start)" : "complete source timing not retained", StringComparison.Ordinal));
            StringAssert.Contains(cut.Find(".lineage-facts").TextContent, "2 seconds", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("not-found")]
    [DataRow("unavailable")]
    [DataRow("exception")]
    [DataRow("timeout")]
    public async Task FullScreenPinsTheExactBaseUntilLateLayerReadIsAppliedOnClose(string outcome)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        var completed = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PresentationHandler = (_, _) => new(completed.Task);
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        module.Setup<bool>("requestFullScreen", _ => true).SetResult(true);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");
        var source = cut.Find(".capture-image img").GetAttribute("src");
        await cut.Find("#current-sky-view-large").ClickAsync().ConfigureAwait(false);
        var renders = cut.RenderCount;
        if (outcome == "exception") completed.SetException(new InvalidOperationException("Private storage failure"));
        else if (outcome == "timeout") completed.SetException(new OperationCanceledException());
        else completed.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(
            outcome == "not-found" ? OperatorUiResultKind.NotFound : OperatorUiResultKind.Unavailable, "Retained layers unavailable."));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.RenderCount > renders));
        Assert.AreEqual(source, cut.Find(".capture-image img").GetAttribute("src"));
        Assert.IsFalse(cut.Markup.Contains("Private storage failure", StringComparison.Ordinal));
        await cut.Instance.ViewerClosedAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() =>
        {
            if (outcome == "not-found") Assert.AreNotEqual(source, cut.Find(".capture-image img").GetAttribute("src"));
            else Assert.AreEqual(source, cut.Find(".capture-image img").GetAttribute("src"));
            Assert.IsFalse(cut.Markup.Contains("Private storage failure", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task AuthorizationRevocationDuringFullScreenIsNotDeferred()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        var completed = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PresentationHandler = (_, _) => new(completed.Task);
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<bool>("requestFullScreen", _ => true).SetResult(true);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");
        await cut.Find("#current-sky-view-large").ClickAsync().ConfigureAwait(false);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var redirected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.LocationChanged += (_, args) => redirected.TrySetResult(args.Location);
        completed.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unauthorized, "Denied"));
        var location = await redirected.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsTrue(location.EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".sky-image-stage img")));
    }

    [TestMethod]
    public async Task BrowserRejectingFullScreenRestoresRefreshAndReportsTheFailure()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var reads = 0;
        service.CurrentSkyHandler = _ =>
        {
            Interlocked.Increment(ref reads);
            return ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(new(OperatorUiTestData.CurrentImage(), null, null)));
        };
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<bool>("requestFullScreen", _ => true).SetResult(false);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement("#current-sky-view-large");
        await cut.Find("#current-sky-view-large").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "browser could not open full screen", StringComparison.Ordinal));
        var before = reads;
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.IsTrue(reads > before));
    }

    [TestMethod]
    public void CurrentImageLeadsWithIndependentFreshnessAndSystemState()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            OperatorUiTestData.CurrentImage(
                CameraAgentPresentationImageFreshness.Delayed,
                CameraAgentPresentationSystemState.Standby)));

        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Image delayed", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Standby", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Processed sky capture", StringComparison.Ordinal);
            Assert.AreEqual(
                "/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000102/preview",
                cut.Find(".capture-image img").GetAttribute("src"));
        });
    }

    [TestMethod]
    public void CurrentSkyPresentsDurableFactsObservingNightAndCombinedLineage()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var combinedId = Guid.Parse("00000000-0000-0000-0000-000000000103");
        capture = capture with
        {
            Detail = capture.Detail! with { CaptureProfile = new CameraAgentCaptureProfileFacts(3.75, 2.8, 180, "Equidistant", TimeSpan.FromSeconds(5), HVO.SkyMonitor.AgentCore.CaptureCadenceMode.MinimumStartInterval) },
            Artifacts =
            [
                .. capture.Artifacts,
                new CameraAgentGalleryArtifact(combinedId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined, "combine", null, OperatorUiTestData.Now,
                    "application/x-hvo-packed-image", new string('H', 64), 4096,
                    new CameraAgentGalleryRecipe("rolling-mean", "1.0.0", "build-7", new string('C', 64), new string('D', 64)),
                    [capture.Artifacts[0].ArtifactId, Guid.NewGuid(), Guid.NewGuid()], "combine-node")
            ]
        };
        var facts = CameraAgentCurrentSkyFactsProjector.Project(capture, ObservingDayCalendar.Create("America/Phoenix"));
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage() with { StructuredLayersAvailable = true }, facts, null)));

        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() =>
        {
            var summary = cut.Find(".current-sky-summary").TextContent;
            StringAssert.Contains(summary, "Observing night", StringComparison.Ordinal);
            // 11:59 UTC is 04:59 in Phoenix, inside the night that began at local noon on the 22nd.
            StringAssert.Contains(summary, "2026-07-22 (legacy noon, America/Phoenix)", StringComparison.Ordinal);
            StringAssert.Contains(summary, "1 s", StringComparison.Ordinal);
            StringAssert.Contains(summary, "640 x 480", StringComparison.Ordinal);
            StringAssert.Contains(summary, "Quantified, 25% cover", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".rig-facts").TextContent, "3.75 µm", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".rig-facts").TextContent, "2.8 mm · 180° field", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".rig-facts").TextContent, "configured geometry", StringComparison.Ordinal);
            Assert.IsFalse(cut.Find(".rig-facts").TextContent.Contains("rig-test", StringComparison.Ordinal));
            StringAssert.Contains(cut.Find(".dashboard-status").TextContent, "5 s recorded interval", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".stack-lineage").TextContent, "3 source frames", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".stack-lineage").TextContent, "rolling-mean", StringComparison.Ordinal);
            Assert.AreEqual("/gallery/00000000-0000-0000-0000-000000000001", cut.Find(".layers-link").GetAttribute("href"));
        });

        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage(), null, "Capture facts are temporarily unavailable.")));
        var degraded = context.Render<CurrentSkyPage>();
        degraded.WaitForAssertion(() =>
        {
            StringAssert.Contains(degraded.Find(".facts-unavailable").TextContent, "temporarily unavailable", StringComparison.Ordinal);
            StringAssert.Contains(degraded.Find(".current-sky-summary").TextContent, "Observing nightReporting period unavailable", StringComparison.Ordinal);
            Assert.IsNotNull(degraded.Find(".capture-image img"));
        });
    }

    [TestMethod]
    public void AvailableStageCanBeSelectedAndUnavailableStageCannot()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);
        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForElement(".capture-image");
        Assert.IsTrue(cut.Find("button[title='Calibrated: This stage was not produced.']").HasAttribute("disabled"));
        // A disabled button is unfocusable, so the reason must be visible text, not only a title.
        var unavailable = cut.Find(".stage-unavailable");
        StringAssert.Contains(unavailable.TextContent, "Calibrated", StringComparison.Ordinal);
        StringAssert.Contains(unavailable.TextContent, "This stage was not produced.", StringComparison.Ordinal);
        Assert.AreEqual(unavailable.Id, cut.Find(".stage-selector").GetAttribute("aria-describedby"));

        cut.Find("button[title='Show Raw image']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("true", cut.Find("button[title='Show Raw image']").GetAttribute("aria-pressed"));
            StringAssert.Contains(
                cut.Find(".capture-image img").GetAttribute("src"),
                "00000000-0000-0000-0000-000000000101",
                StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Showing Raw", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void RefreshFailurePreservesLastSuccessfulImage()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var read = 0;
        service.CurrentImageHandler = _ => ValueTask.FromResult(Interlocked.Increment(ref read) == 1
            ? OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(OperatorUiTestData.CurrentImage())
            : OperatorUiResult<CameraAgentCurrentImagePresentation>.Failure(OperatorUiResultKind.Unavailable, "projection read failed"));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image");

        cut.Find("button.refresh-link").Click();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "projection read failed", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "last successfully read image", StringComparison.Ordinal);
            Assert.IsNotNull(cut.Find(".capture-image img").GetAttribute("src"));
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FullResolutionLayersToggleAndSaveWithoutChangingSelectedStage(bool canMutate)
    {
        using var context = OperatorUiTestData.CreateContext(canMutate);
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        var captureId = OperatorUiTestData.CurrentImage().DisplayCapture!.CaptureId;
        var identity = new string('D', 64);
        service.PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(
            Layered(id, identity)));
        IReadOnlyList<string>? submitted = null;
        service.MaterializationHandler = (id, selected, _) =>
        {
            Assert.AreEqual(captureId, id);
            submitted = selected;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Success(new(
                id, Guid.NewGuid(), new string('F', 64), new string('A', 64), 1024, false)));
        };
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        module.Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        module.Setup<bool>("requestFullScreen", _ => true).SetResult(true);
        module.SetupVoid("downloadUrl", _ => true).SetVoidResult();
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-layer-canvas img");

        StringAssert.Contains(cut.Find(".current-sky-hero .sky-layer-canvas img").GetAttribute("src"), "/preview", StringComparison.Ordinal);
        Assert.HasCount(1, cut.FindAll(".current-sky-hero .sky-layer-overlay svg"));
        Assert.HasCount(1, cut.FindAll(".sky-figure figcaption .scene-semantics"));
        Assert.IsEmpty(cut.FindAll(".sky-image-stage .scene-semantics"));
        Assert.AreEqual("MeasuredExpectedPredicted", cut.Find(".scene-semantics").TextContent.Trim());
        Assert.IsEmpty(cut.FindAll(".capture-image img"));
        Assert.HasCount(1, cut.FindAll(".sky-layer-controls input[data-layer-target='hvo-layer-0']"));
        Assert.AreEqual("true", cut.Find("button[title='Show Processed image']").GetAttribute("aria-pressed"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "processed base image with selected presentation overlays", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Processed base + selected overlays", StringComparison.Ordinal);
        // The layered figure is itself the full-screen target, so the control is present and acts on the same figure.
        Assert.HasCount(1, cut.FindAll("#current-sky-view-large"));
        Assert.IsEmpty(cut.FindAll(".large-viewer img"));
        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".sky-layer-canvas img"));
        Assert.IsEmpty(cut.FindAll(".sky-layer-overlay svg"));
        Assert.IsEmpty(cut.FindAll(".scene-semantics"));
        Assert.HasCount(1, cut.FindAll(".capture-image img"));
        Assert.HasCount(1, cut.FindAll("#current-sky-view-large"));
        await cut.Find("button[title='Show Processed image']").ClickAsync().ConfigureAwait(false);
        cut.WaitForElement(".sky-layer-canvas img");
        cut.WaitForAssertion(() =>
        {
            var save = cut.FindAll(".sky-layer-save button");
            Assert.HasCount(canMutate ? 1 : 0, save);
            if (canMutate) Assert.IsFalse(save[0].HasAttribute("disabled"));
        });

        await cut.Find("#current-sky-view-large").ClickAsync().ConfigureAwait(false);
        var fullscreen = cut.Find(".fullscreen-controls");
        var downloads = fullscreen.QuerySelectorAll(".overlay-actions button")
            .Where(static button => button.TextContent.StartsWith("Download selected stack", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(canMutate ? 1 : 0, downloads);
        if (canMutate) Assert.IsFalse(downloads[0].HasAttribute("disabled"));
        await cut.Find(".fullscreen-controls input[data-layer-target='hvo-layer-0']").ChangeAsync(false).ConfigureAwait(false);
        Assert.IsFalse(cut.Find(".fullscreen-controls input[data-layer-target='hvo-layer-0']").HasAttribute("checked"));
        await cut.Find(".fullscreen-controls input[data-layer-target='hvo-layer-0']").ChangeAsync(true).ConfigureAwait(false);
        await cut.Instance.ViewerClosedAsync().ConfigureAwait(false);
        Assert.IsTrue(cut.Find(".sky-layer-controls input[data-layer-target='hvo-layer-0']").HasAttribute("checked"));
        if (!canMutate)
        {
            Assert.IsNull(submitted);
            return;
        }
        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { identity }, submitted?.ToArray());
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".sky-layer-result").TextContent, "new immutable artifact", StringComparison.Ordinal));
        StringAssert.Contains(cut.Find(".sky-layer-result").TextContent, "JPEG download started", StringComparison.Ordinal);
        var savedUrl = cut.Find(".sky-layer-result a").GetAttribute("href");
        StringAssert.EndsWith(savedUrl, "/preview?download=1", StringComparison.Ordinal);
        Assert.IsTrue(cut.Find(".sky-layer-result a").HasAttribute("download"));
        StringAssert.Contains(cut.Find(".sky-layer-result").TextContent, "2048 pixels", StringComparison.Ordinal);
        var originalLink = cut.FindAll(".sky-layer-result a")[1];
        StringAssert.EndsWith(originalLink.GetAttribute("href"), "/content", StringComparison.Ordinal);
        StringAssert.Contains(originalLink.TextContent, "full-resolution", StringComparison.Ordinal);
        Assert.AreEqual(savedUrl, module.Invocations["downloadUrl"].Single().Arguments[0]);
    }

    [TestMethod]
    public async Task GroupedProjectionLayersCountAndRestoreDefaultsWithoutClaimingMeasurements()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(
            Layered(id, new string('D', 64))));
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(".restore-layers").HasAttribute("disabled")));

        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Measured", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "not measured associations", StringComparison.Ordinal);
        Assert.AreEqual("Sky annotations", cut.Find(".sky-layer-controls input[data-layer-target]").ParentElement!.QuerySelector("strong")!.TextContent);
        Assert.AreEqual("Sky annotations", cut.Find(".fullscreen-layer-list strong").TextContent);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "may include catalog stars, Sun/Moon outlines and curated deep-sky labels/outlines", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Sky context", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Diagnostics", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "measured product not produced", StringComparison.Ordinal);
        Assert.IsFalse(cut.Find(".scene-panel").TextContent.Contains("arrives with #525", StringComparison.Ordinal));
        Assert.IsFalse(cut.Find(".scene-panel").TextContent.Contains("Sun footprint", StringComparison.Ordinal));
        Assert.IsFalse(cut.Find(".scene-panel").TextContent.Contains("Moon footprint", StringComparison.Ordinal));
        StringAssert.Contains(cut.Find(".astrometry-card").TextContent, "Unavailable", StringComparison.Ordinal);
        await cut.Find(".sky-layer-controls input[data-layer-target]").ChangeAsync(false).ConfigureAwait(false);
        Assert.AreEqual("0 selected", cut.Find(".scene-panel header > span").TextContent);
        await cut.Find(".restore-layers").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("1 selected", cut.Find(".scene-panel header > span").TextContent);
        Assert.IsTrue(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));
    }

    [TestMethod]
    public void RecordedLineageUsesArtifactIdsAndDoesNotInventMissingIntegration()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var source = Guid.Parse("00000000-0000-0000-0000-000000000101");
        var other = Guid.Parse("00000000-0000-0000-0000-000000000111");
        var facts = CameraAgentCurrentSkyFactsProjector.Project(capture with
        {
            Artifacts = [.. capture.Artifacts, new CameraAgentGalleryArtifact(
                Guid.Parse("00000000-0000-0000-0000-000000000103"), HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined,
                "combine", null, OperatorUiTestData.Now, "image/jpeg", new string('A', 64), 1024, null,
                [source, other], "combine")]
        }, ObservingDayCalendar.Create("America/Phoenix"));
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage(), facts, null)));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".source-strip");

        Assert.HasCount(2, cut.FindAll(".source-entry"));
        StringAssert.Contains(cut.Find(".stack-lineage").TextContent, "2", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".stack-lineage").TextContent, "not a registered stack", StringComparison.Ordinal);
        // Integration is never invented: the fact is present but explicitly unavailable without retained source detail.
        var integration = cut.FindAll(".lineage-facts > div")
            .Single(static div => div.QuerySelector("dt")!.TextContent == "Total integration");
        Assert.AreEqual("Unavailable", integration.QuerySelector("dd")!.TextContent);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".stack-lineage").TextContent, "Source details are unavailable", StringComparison.Ordinal));
    }

    [TestMethod]
    public void WithoutRetainedLayersGroupsRemainVisibleButUnselectable()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".scene-panel");
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Measured", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Sky context", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".scene-panel").TextContent, "Diagnostics", StringComparison.Ordinal);
        Assert.HasCount(12, cut.FindAll(".scene-panel input:disabled"));
        var annotations = cut.FindAll(".scene-panel label").Single(label => label.QuerySelector("strong")?.TextContent == "Sky annotations");
        StringAssert.Contains(annotations.TextContent, "expected / not retained for this capture", StringComparison.Ordinal);
        Assert.IsFalse(cut.Find(".scene-panel").TextContent.Contains("Sun footprint", StringComparison.Ordinal));
        Assert.IsFalse(cut.Find(".scene-panel").TextContent.Contains("Moon footprint", StringComparison.Ordinal));
        Assert.IsEmpty(cut.FindAll(".scene-panel input:not(:disabled)"));
    }

    [TestMethod]
    public async Task UnverifiedOrMismatchedLayerPreviewFallsBackAndRetriesOnlyOnManualRefresh()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        var verification = module.Setup<string>("bindLayerToggles", _ => true);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, module.Invocations.Where(static call => call.Identifier == "bindLayerToggles")));
        var invocation = module.Invocations.Single(static call => call.Identifier == "bindLayerToggles");
        Assert.AreEqual(640, invocation.Arguments[1]);
        Assert.AreEqual(480, invocation.Arguments[2]);
        Assert.IsFalse(cut.Find(".sky-layer-canvas").ClassList.Contains("sky-layer-canvas--verified"));
        Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled"));

        verification.SetResult("mismatch");
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll(".sky-layer-canvas"));
            Assert.IsNotNull(cut.Find(".capture-image img"));
            StringAssert.Contains(cut.Find(".sky-layer-unavailable").TextContent, "dimensions do not match", StringComparison.Ordinal);
            Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
        });
        var calls = module.Invocations.Count(static call => call.Identifier == "bindLayerToggles");
        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        await cut.Find("button[title='Show Processed image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(calls, module.Invocations.Count(static call => call.Identifier == "bindLayerToggles"));

        verification.SetResult("valid");
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.HasCount(calls + 1, module.Invocations.Where(static call => call.Identifier == "bindLayerToggles")));
        StringAssert.Contains(cut.Find(".sky-layer-canvas img").GetAttribute("src"), "attempt=1", StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find(".sky-layer-canvas").ClassList.Contains("sky-layer-canvas--verified")));
        Assert.IsEmpty(cut.FindAll(".sky-layer-unavailable"));
    }

    [TestMethod]
    public async Task LayerPreviewLoadFailureUsesStandardImageUntilManualRefresh()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        module.Setup<string>("bindLayerToggles", _ => true).SetResult("unavailable");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".sky-layer-unavailable").TextContent, "could not be verified", StringComparison.Ordinal));
        Assert.IsNotNull(cut.Find(".capture-image img"));
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.HasCount(2, module.Invocations.Where(static call => call.Identifier == "bindLayerToggles")));
    }

    [TestMethod]
    public async Task OptionalLayerFailureRetriesSameCaptureOnRefreshWithoutResettingSelection()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        var reads = 0;
        service.PresentationHandler = (id, _) =>
        {
            return ValueTask.FromResult(Interlocked.Increment(ref reads) == 1
                ? OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unavailable, "Layers unavailable")
                : OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        };
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Layers unavailable", StringComparison.Ordinal));
        Assert.IsNotNull(cut.Find(".capture-image img"));
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForElement(".sky-layer-canvas img");
        Assert.AreEqual(2, reads);
        Assert.IsEmpty(cut.FindAll(".sky-layer-unavailable"));
        await cut.Find(".sky-layer-controls input[data-layer-target]").ChangeAsync(false).ConfigureAwait(false);
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(2, reads);
        Assert.IsFalse(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));
    }

    [TestMethod]
    public async Task PendingLayerReadIsNotDuplicatedAndAuthorizationRevocationStopsRetries()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        service.PresentationHandler = (_, _) =>
        {
            Interlocked.Increment(ref reads);
            return new ValueTask<OperatorUiResult<CameraAgentLayeredPresentation>>(pending.Task);
        };
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.AreEqual(1, reads));
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(1, reads);

        pending.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unauthorized, "revoked"));
        Assert.IsTrue(SpinWait.SpinUntil(() =>
            new Uri(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri).AbsolutePath == "/Account/AccessDenied",
            TimeSpan.FromSeconds(5)));
        Assert.IsEmpty(cut.FindAll("button.refresh-link"));
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public async Task ProcessedLayersPendingThenUnavailableThenLateSuccessNeverShowAnnotatedArtifact()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var presentation = WithStructuredBase();
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        service.PresentationHandler = (id, _) => Interlocked.Increment(ref reads) == 1
            ? new ValueTask<OperatorUiResult<CameraAgentLayeredPresentation>>(pending.Task)
            : ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.AreEqual(1, reads));
        AssertBaseOnly(cut, "pending");
        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000101/preview",
            cut.Find(".capture-image img").GetAttribute("src"));
        await cut.Find("button[title='Show Processed image']").ClickAsync().ConfigureAwait(false);
        AssertBaseOnly(cut, "pending");

        pending.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unavailable, "Layers unavailable"));
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".sky-layer-unavailable").TextContent, "Layers unavailable", StringComparison.Ordinal));
        cut.WaitForAssertion(() => AssertBaseOnly(cut, "unavailable"));
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find(".sky-layer-canvas").ClassList.Contains("sky-layer-canvas--verified")));
        Assert.AreEqual(2, reads);
        Assert.AreEqual($"{CombinedDisplayUrl}&attempt=0",
            cut.Find(".sky-layer-canvas img").GetAttribute("src"));
        Assert.IsEmpty(cut.FindAll(".capture-image img"));
    }

    [TestMethod]
    public void ProcessedBaseMissingFailsOpenRatherThanShowingAnnotatedArtifact()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var presentation = WithStructuredBase() with
        {
            Stages = OperatorUiTestData.CurrentImage().Stages
        };
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unavailable, "Layers unavailable"));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".stage-status").TextContent, "base is unavailable", StringComparison.Ordinal));
        Assert.IsEmpty(cut.FindAll(".capture-image img"));
        Assert.IsEmpty(cut.FindAll("#current-sky-view-large"));
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Processed base unavailable", StringComparison.Ordinal);
    }

    private const string CombinedDisplayUrl = "/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000104/preview?displayReference=00000000-0000-0000-0000-000000000104";

    internal static CameraAgentCurrentImagePresentation WithStructuredBase()
    {
        var source = OperatorUiTestData.CurrentImage();
        return source with
        {
            StructuredLayersAvailable = true,
            Stages = source.Stages.Select(slot => slot.Stage == CameraAgentPresentationStage.Combined
                ? new CameraAgentPresentationSlot(CameraAgentPresentationStage.Combined, "Combined", CameraAgentPresentationSlotAvailability.Available,
                    "Available.", Guid.Parse("00000000-0000-0000-0000-000000000103"), HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined,
                    null, "application/x-hvo-linear-frame", new Uri(CombinedDisplayUrl, UriKind.Relative),
                    Guid.Parse("00000000-0000-0000-0000-000000000104"), CameraAgentPresentationDisplayBasis.RetainedDerivative,
                    "Retained encoded-preview derivative 00000000-0000-0000-0000-000000000104; one configured display stretch applied when it was produced.",
                    Guid.Parse("00000000-0000-0000-0000-000000000104"), CameraAgentPreviewOperation.EncodeOnly)
                : slot).ToArray()
        };
    }

    // C (...103), D (...104), and A (...102) must remain distinct in both pending and loaded-layer tests.
    private static CameraAgentCurrentImagePresentation WithRetainedCombinedDerivative()
        => WithStructuredBase();

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LiveMeanAndPendingProcessedShareRetainedDerivativeWhileDownloadStaysLinear(bool advertisedLayers)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            WithRetainedCombinedDerivative() with { StructuredLayersAvailable = advertisedLayers }));
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PresentationHandler = (_, _) => new ValueTask<OperatorUiResult<CameraAgentLayeredPresentation>>(pending.Task);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");

        // Processed selected, layers pending: the unannotated base is the retained derivative, not the linear frame
        // or the annotated artifact, and the download link names the linear Combined frame.
        Assert.AreEqual(CombinedDisplayUrl,
            cut.Find(".capture-image img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "retained display derivative", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, "Stage artifact 00000000-0000-0000-0000-000000000103", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, "shown pixels from artifact 00000000-0000-0000-0000-000000000104", StringComparison.Ordinal);
        Assert.AreEqual("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000103/content",
            cut.Find(".stage-display-policy a").GetAttribute("href"));
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Display basisRetained display derivative", StringComparison.Ordinal);

        await cut.Find("button[title='Show Combined image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(CombinedDisplayUrl,
            cut.Find(".capture-image img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "Showing Combined (retained display derivative)", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "Causal mean", StringComparison.Ordinal);

        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000101/preview",
            cut.Find(".capture-image img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "Showing Raw (per-image normalization)", StringComparison.Ordinal);
        Assert.AreEqual("/api/v1/operations/artifacts/00000000-0000-0000-0000-000000000101/content",
            cut.Find(".stage-display-policy a").GetAttribute("href"));
        pending.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(OperatorUiResultKind.Unavailable, "Layers unavailable"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LoadedProcessedWithAllOverlaysOffDescribesActualDerivativeAndDownloadsLinearSource(bool advertisedLayers)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var presentation = WithRetainedCombinedDerivative() with { StructuredLayersAvailable = advertisedLayers };
        var combined = presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Combined);
        var annotated = presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        Assert.AreNotEqual(combined.ArtifactId, combined.DisplayArtifactId);
        Assert.AreNotEqual(annotated.ArtifactId, combined.ArtifactId);
        Assert.AreNotEqual(annotated.ArtifactId, combined.DisplayArtifactId);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(
            Layered(id, new string('D', 64), combined.DisplayArtifactId)));
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-layer-canvas--verified");

        foreach (var checkbox in cut.FindAll(".sky-layer-controls input[data-layer-target]"))
            await checkbox.ChangeAsync(false).ConfigureAwait(false);

        Assert.AreEqual("0 selected", cut.Find(".scene-panel header > span").TextContent);
        Assert.IsTrue(cut.FindAll(".sky-layer-controls input[data-layer-target]").All(static input => !input.HasAttribute("checked")));
        Assert.AreEqual("true", cut.Find("button[title='Show Processed image']").GetAttribute("aria-pressed"));
        var shown = cut.Find(".sky-layer-canvas img").GetAttribute("src")!;
        Assert.AreEqual($"{combined.PreviewUrl}&attempt=0", shown);
        var policy = cut.Find(".stage-display-policy");
        StringAssert.Contains(policy.TextContent, $"shown pixels from artifact {combined.DisplayArtifactId:D}", StringComparison.Ordinal);
        StringAssert.Contains(policy.TextContent, $"Stage artifact {combined.ArtifactId:D}", StringComparison.Ordinal);
        Assert.IsFalse(policy.TextContent.Contains(annotated.ArtifactId!.Value.ToString("D"), StringComparison.Ordinal));
        Assert.AreEqual($"/api/v1/operations/artifacts/{combined.ArtifactId:D}/content", policy.QuerySelector("a")!.GetAttribute("href"));
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Display basisRetained display derivative", StringComparison.Ordinal);

        await cut.Find("button[title='Show Combined image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(combined.PreviewUrl!.OriginalString, cut.Find(".capture-image img").GetAttribute("src"));
        await cut.Find("button[title='Show Processed image']").ClickAsync().ConfigureAwait(false);
        cut.WaitForElement(".sky-layer-canvas--verified");
        Assert.AreEqual("0 selected", cut.Find(".scene-panel header > span").TextContent);
        Assert.AreEqual(shown, cut.Find(".sky-layer-canvas img").GetAttribute("src"));
    }

    [TestMethod]
    public async Task RawComparisonUsesOwnArtifactUrlAndExplicitReferencePolicy()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var source = WithRetainedCombinedDerivative();
        var reference = source.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Combined).DisplayArtifactId!.Value;
        var raw = source.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Raw);
        var expected = $"/api/v1/operations/artifacts/{raw.ArtifactId:D}/preview?displayReference={reference:D}";
        source = source with
        {
            Stages = source.Stages.Select(slot => slot.Stage == CameraAgentPresentationStage.Raw ? slot with
            {
                PreviewUrl = new Uri(expected, UriKind.Relative),
                DisplayReferenceId = reference,
                DisplayPolicy = "Capture-bound comparison: same percentile settings, each image's own histogram; not a locked transfer curve."
            } : slot).ToArray()
        };
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(source));
        var cut = context.Render<CurrentSkyPage>();
        await cut.Find("button[title='Show Raw image']").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual(expected, cut.Find(".capture-image img").GetAttribute("src"));
        StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, "not a locked transfer curve", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Capture-bound per-image normalization", StringComparison.Ordinal);
        Assert.AreEqual($"/api/v1/operations/artifacts/{raw.ArtifactId:D}/content", cut.Find(".stage-display-policy a").GetAttribute("href"));
    }

    [TestMethod]
    [DataRow("annotated")]
    [DataRow("linear")]
    [DataRow("unrelated")]
    [DataRow("unresolved")]
    public void LayerManifestMustMatchResolvedCombinedDerivativeBeforeShowingLayers(string scenario)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var presentation = WithRetainedCombinedDerivative();
        var combined = presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Combined);
        var manifestBase = scenario switch
        {
            "annotated" => presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated).ArtifactId,
            "linear" => combined.ArtifactId,
            "unresolved" => combined.DisplayArtifactId,
            _ => Guid.NewGuid()
        };
        if (scenario == "unresolved")
            presentation = presentation with
            {
                Stages = presentation.Stages.Select(slot => slot.Stage == CameraAgentPresentationStage.Combined
                    ? slot with { DisplayBasis = CameraAgentPresentationDisplayBasis.OwnArtifact } : slot).ToArray()
            };
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(
            Layered(id, new string('D', 64), manifestBase)));
        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".sky-layer-unavailable").TextContent,
            "manifest base does not match", StringComparison.Ordinal));
        Assert.AreEqual(combined.PreviewUrl!.OriginalString, cut.Find(".capture-image img").GetAttribute("src"));
        Assert.IsEmpty(cut.FindAll(".sky-layer-canvas, .sky-layer-overlay"));
        Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
        // The interop module is warmed once, but no layer binding may run for a mismatched manifest base.
        Assert.IsFalse(context.JSInterop.Invocations.Any(static call => call.Identifier == "bindLayerToggles"));
        Assert.IsFalse(cut.Find(".stage-status").TextContent.Contains("with selected presentation overlays", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false, true, true)]
    [DataRow(false, false, false)]
    [DataRow(true, true, true)]
    [DataRow(true, false, false)]
    public async Task PendingProcessedDistinguishesConfirmedLegacyAbsenceFromRetainedLayerFailure(
        bool advertisedLayers, bool notRetained, bool showsAnnotated)
    {
        var terminalKind = notRetained ? OperatorUiResultKind.NotFound : OperatorUiResultKind.Unavailable;
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var presentation = WithStructuredBase() with { StructuredLayersAvailable = advertisedLayers };
        var annotated = presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        service.PresentationHandler = (_, _) => new(pending.Task);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");
        AssertBaseOnly(cut, "pending");
        pending.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(terminalKind,
            terminalKind == OperatorUiResultKind.NotFound ? "Structured layers were not retained." : "Retained layer read failed."));
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.AreEqual(showsAnnotated ? annotated.PreviewUrl!.OriginalString : CombinedDisplayUrl,
                cut.Find(".capture-image img").GetAttribute("src"));
            Assert.AreEqual("true", cut.Find("button[title='Show Processed image']").GetAttribute("aria-pressed"));
            if (showsAnnotated)
            {
                StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, annotated.ArtifactId!.Value.ToString("D"), StringComparison.Ordinal);
                Assert.AreEqual($"/api/v1/operations/artifacts/{annotated.ArtifactId:D}/content", cut.Find(".stage-display-policy a").GetAttribute("href"));
                StringAssert.Contains(cut.Find(".stage-status").TextContent, "retained encoded bytes; no display stretch", StringComparison.Ordinal);
            }
            else
                AssertBaseOnly(cut, "unavailable");
        }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        await cut.WaitForAssertionAsync(() => Assert.AreEqual(showsAnnotated ? annotated.PreviewUrl!.OriginalString : CombinedDisplayUrl,
            cut.Find(".capture-image img").GetAttribute("src")), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".sky-layer-overlay"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FreshProcessedWithoutQualifiedDerivativeUsesOwnCombinedUntilConfirmedLayerAbsence(bool notRetained)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var source = WithStructuredBase();
        var combined = source.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Combined);
        combined = combined with
        {
            DisplayArtifactId = combined.ArtifactId,
            DisplayBasis = CameraAgentPresentationDisplayBasis.OwnArtifact,
            DisplayReferenceId = null,
            DisplayOperation = CameraAgentPreviewOperation.PerImageStretch,
            PreviewUrl = new Uri($"/api/v1/operations/artifacts/{combined.ArtifactId:D}/preview", UriKind.Relative),
            DisplayPolicy = "On-demand per-image normalization, global default; retained comparison reference unavailable."
        };
        var presentation = source with
        {
            StructuredLayersAvailable = false,
            Stages = source.Stages.Select(slot => slot.Stage == combined.Stage ? combined : slot).ToArray()
        };
        var annotated = presentation.Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Annotated);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        service.PresentationHandler = (_, _) => new(pending.Task);
        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForElement(".capture-image img");
        Assert.AreEqual(combined.PreviewUrl!.OriginalString, cut.Find(".capture-image img").GetAttribute("src"),
            "Unknown layer state must never expose baked annotations, even without qualified D.");
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "processed layers are pending", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, "global default", StringComparison.Ordinal);
        Assert.AreEqual($"/api/v1/operations/artifacts/{combined.ArtifactId:D}/content", cut.Find(".stage-display-policy a").GetAttribute("href"));
        pending.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Failure(
            notRetained ? OperatorUiResultKind.NotFound : OperatorUiResultKind.Unavailable,
            notRetained ? "No retained layers." : "Retained layer base is unavailable."));
        await cut.WaitForAssertionAsync(() => StringAssert.Contains(cut.Find(".stage-status").TextContent,
            notRetained ? "retained encoded bytes" : "processed layers are unavailable", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        var displayed = notRetained ? annotated : combined;
        Assert.AreEqual(displayed.PreviewUrl!.OriginalString, cut.Find(".capture-image img").GetAttribute("src"));
        Assert.AreEqual($"/api/v1/operations/artifacts/{displayed.ArtifactId:D}/content", cut.Find(".stage-display-policy a").GetAttribute("href"));
        Assert.AreEqual("true", cut.Find("button[title='Show Processed image']").GetAttribute("aria-pressed"));
        Assert.IsEmpty(cut.FindAll(".sky-layer-overlay"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent,
            notRetained ? "retained encoded bytes" : "processed layers are unavailable", StringComparison.Ordinal);
        if (!notRetained)
        {
            StringAssert.Contains(cut.Find(".stage-display-policy").TextContent, "global default", StringComparison.Ordinal);
            Assert.IsFalse(cut.Find(".stage-display-policy").TextContent.Contains(annotated.ArtifactId!.Value.ToString("D"), StringComparison.Ordinal));
        }
    }

    [TestMethod]
    [DataRow(HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono8, false)]
    [DataRow(HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono8, true)]
    [DataRow(HVO.SkyMonitor.AgentCore.CameraPixelFormat.Rgb24, false)]
    [DataRow(HVO.SkyMonitor.AgentCore.CameraPixelFormat.Rgb24, true)]
    public void EightBitStageLabelsDescribeEncodingNotNormalization(HVO.SkyMonitor.AgentCore.CameraPixelFormat format, bool comparison)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var projector = new CameraAgentCapturePresentationProjector(Microsoft.Extensions.Options.Options.Create(
            new HVO.SkyMonitor.CameraAgent.Common.Options.CameraAgentHostOptions()));
        var capture = OperatorUiTestData.Capture() with { RawState = "committed" };
        capture = capture with
        {
            Artifacts = capture.Artifacts.Select(artifact => artifact.Role == HVO.SkyMonitor.AgentCore.FrameArtifactRole.Raw
            ? artifact with { PixelFormat = format, MediaType = "application/x-hvo-packed-image" } : artifact).ToArray()
        };
        var raw = projector.Project(capture).Stages.Single(static slot => slot.Stage == CameraAgentPresentationStage.Raw);
        Assert.AreEqual(CameraAgentPreviewOperation.EncodeOnly, raw.DisplayOperation);
        if (comparison) raw = raw with { DisplayReferenceId = Guid.NewGuid() };
        var presentation = OperatorUiTestData.CurrentImage();
        presentation = presentation with { Stages = presentation.Stages.Select(slot => slot.Stage == raw.Stage ? raw : slot).ToArray() };
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(presentation));
        var cut = context.Render<CurrentSkyPage>();
        cut.Find("button[title='Show Raw image']").Click();
        StringAssert.Contains(cut.Find(".stage-status").TextContent, "encoding only; no display stretch", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Encoding only; no display stretch", StringComparison.Ordinal);
        Assert.IsFalse(cut.Find(".stage-status").TextContent.Contains("normalization", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SameCaptureReferenceOutageRequiresNewBindAndPreservesAllLayersOff()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var original = WithStructuredBase();
        var current = original;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(current));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        var binding = module.Setup<string>("bindLayerToggles", _ => true);
        binding.SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-layer-canvas--verified");
        await cut.Find(".sky-layer-controls input[data-layer-target]").ChangeAsync(false).ConfigureAwait(false);
        current = original with
        {
            Stages = original.Stages.Select(slot => slot.Stage == CameraAgentPresentationStage.Combined ? slot with
            {
                DisplayBasis = CameraAgentPresentationDisplayBasis.OwnArtifact,
                DisplayArtifactId = slot.ArtifactId,
                DisplayReferenceId = null,
                PreviewUrl = new Uri($"/api/v1/operations/artifacts/{slot.ArtifactId:D}/preview", UriKind.Relative)
            } : slot).ToArray()
        };
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".sky-layer-canvas"));
        Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
        var before = module.Invocations.Count(static call => call.Identifier == "bindLayerToggles");
        var rebound = module.Setup<string>("bindLayerToggles", _ => true);
        current = original;
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.AreEqual(before + 1, module.Invocations.Count(static call => call.Identifier == "bindLayerToggles")));
        Assert.IsEmpty(cut.FindAll(".sky-layer-canvas--verified"));
        Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
        Assert.IsFalse(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));
        rebound.SetResult("valid");
        cut.WaitForElement(".sky-layer-canvas--verified");
        Assert.AreEqual("0 selected", cut.Find(".scene-panel header > span").TextContent);
        IReadOnlyList<string>? saved = null;
        service.MaterializationHandler = (id, selected, _) =>
        {
            saved = selected;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Success(
                new(id, Guid.NewGuid(), new string('A', 64), new string('B', 64), 1, false)));
        };
        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);
        Assert.IsNotNull(saved);
        Assert.IsEmpty(saved);
    }

    private static void AssertBaseOnly(IRenderedComponent<CurrentSkyPage> cut, string state)
    {
        Assert.AreEqual(CombinedDisplayUrl,
            cut.Find(".capture-image img").GetAttribute("src"));
        Assert.IsEmpty(cut.FindAll(".sky-layer-overlay svg"));
        StringAssert.Contains(cut.Find(".stage-status").TextContent, $"processed layers are {state}", StringComparison.Ordinal);
        StringAssert.Contains(cut.Find(".current-sky-summary").TextContent, "Unannotated Combined base", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task LayerSelectionSurvivesPollingAndANewCapture()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var first = WithStructuredBase();
        var secondId = Guid.Parse("00000000-0000-0000-0000-000000000021");
        var current = first;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(current));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled")));

        await cut.Find(".sky-layer-controls input[data-layer-target]").ChangeAsync(false).ConfigureAwait(false);
        Assert.IsFalse(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        Assert.IsFalse(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));

        // The next capture's layer of the same kind keeps the operator's choice, not the profile default.
        current = first with { DisplayCapture = first.DisplayCapture! with { CaptureId = secondId } };
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual($"/gallery/{secondId:D}", cut.Find(".layers-link").GetAttribute("href"));
            Assert.IsFalse(cut.Find(".sky-layer-controls input[data-layer-target]").HasAttribute("checked"));
        });
    }

    [TestMethod]
    public async Task CaptureChangeDiscardsStaleLayerReadAndPendingSave()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var first = WithStructuredBase();
        var secondId = Guid.Parse("00000000-0000-0000-0000-000000000021");
        var second = first with { DisplayCapture = first.DisplayCapture! with { CaptureId = secondId } };
        var current = first;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(current));
        var selection = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        selection.Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var firstRead = new TaskCompletionSource<OperatorUiResult<CameraAgentLayeredPresentation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PresentationHandler = (id, _) => id == first.DisplayCapture!.CaptureId
            ? new ValueTask<OperatorUiResult<CameraAgentLayeredPresentation>>(firstRead.Task)
            : ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('E', 64))));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");
        current = second;
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForElement(".sky-layer-workspace");
        firstRead.SetResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(first.DisplayCapture!.CaptureId, new string('D', 64))));
        Assert.AreEqual(new string('E', 64), cut.Find(".sky-layer-controls input[data-layer-target]").GetAttribute("data-layer-identity"));
        var saveCalls = 0;
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentPresentationMaterializationReceipt>>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.MaterializationHandler = (_, _, _) =>
        {
            Interlocked.Increment(ref saveCalls);
            return new ValueTask<OperatorUiResult<CameraAgentPresentationMaterializationReceipt>>(pending.Task);
        };
        var save = cut.Find(".sky-layer-save button").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual(1, saveCalls));
        current = first;
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        pending.SetResult(OperatorUiResult<CameraAgentPresentationMaterializationReceipt>.Success(new(
            secondId, Guid.NewGuid(), new string('F', 64), new string('A', 64), 1024, false)));
        await save.ConfigureAwait(false);
        Assert.AreEqual(1, saveCalls);
        Assert.IsEmpty(cut.FindAll(".sky-layer-result"));
    }

    [TestMethod]
    public async Task StaleJsBindCannotEnableNewCaptureControls()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var first = WithStructuredBase();
        var secondId = Guid.Parse("00000000-0000-0000-0000-000000000021");
        var current = first;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(current));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        var module = context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js");
        var bind = module.Setup<string>("bindLayerToggles", _ => true);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, module.Invocations.Where(static call => call.Identifier == "bindLayerToggles")));

        current = first with { DisplayCapture = first.DisplayCapture! with { CaptureId = secondId } };
        await cut.Find("button.refresh-link").ClickAsync().ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find(".sky-layer-save button").HasAttribute("disabled")));
        bind.SetResult("valid");
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled")));
        Assert.AreEqual($"/gallery/{secondId:D}", cut.Find(".layers-link").GetAttribute("href"));
    }

    [TestMethod]
    public async Task SaveExceptionsAndCancellationShowSanitizedRetryableError()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        service.PresentationHandler = (id, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentLayeredPresentation>.Success(Layered(id, new string('D', 64))));
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled")));

        service.MaterializationHandler = (_, _, _) => throw new InvalidOperationException("sensitive service details");
        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("The presentation stack could not be saved. Please try again.", cut.Find(".sky-layer-result--error").TextContent);
        Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled"));

        service.MaterializationHandler = (_, _, _) => throw new OperationCanceledException();
        await cut.Find(".sky-layer-save button").ClickAsync().ConfigureAwait(false);
        Assert.AreEqual("The presentation stack could not be saved. Please try again.", cut.Find(".sky-layer-result--error").TextContent);
        Assert.IsFalse(cut.Find(".sky-layer-save button").HasAttribute("disabled"));
    }

    internal static CameraAgentLayeredPresentation Layered(Guid captureId, string identity, Guid? baseArtifactId = null) => new(
        captureId, baseArtifactId ?? Guid.Parse("00000000-0000-0000-0000-000000000104"), new string('A', 64),
        new string('B', 64), new string('C', 64), 640, 480,
        [new(identity, "scene-annotation", "hvo-layer-0", 20, true, 1_000_000, "renderer-v1", "style-v1")],
        System.Text.Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 640 480\"><g id=\"hvo-layer-0\"></g></svg>"));

    [TestMethod]
    public void EmptyProjectionExplainsMissingImageWhileReportingSystemState()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            new CameraAgentCurrentImagePresentation(
                OperatorUiTestData.Now,
                CameraAgentPresentationImageFreshness.Empty,
                new CameraAgentPresentationSystemStatus(
                    CameraAgentPresentationSystemState.Unavailable,
                    "Capture status unavailable.",
                    OperatorUiTestData.Now),
                null,
                null,
                false,
                null,
                [],
                false,
                true)));

        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "No sky image is available yet", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "No image", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Camera unavailable", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "bounded history", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".capture-image__actions"));
        });
    }

    [TestMethod]
    public void FullScreenControlPromotesTheSameFigureWithoutASecondViewer()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        Configure(context);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement("#current-sky-view-large");
        // The prototype promotes the figure itself; no separate dialog image is fetched or stretched.
        Assert.IsEmpty(cut.FindComponents<HVO.SkyMonitor.CameraAgent.Components.Presentation.LargeImageViewer>());

        cut.Find("#current-sky-view-large").Click();
        cut.WaitForAssertion(() => Assert.IsTrue(context.JSInterop.Invocations.Any(static invocation =>
            invocation.Identifier == "requestFullScreen")));
    }

    [TestMethod]
    public void SameSourcePreviewFailureRetriesAfterProjectionRefreshAndPreservesDetails()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var first = OperatorUiTestData.CurrentImage();
        var read = 0;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            Interlocked.Increment(ref read) == 1 ? first : first with { ObservedUtc = first.ObservedUtc.AddSeconds(1) }));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image img");

        cut.Find(".capture-image img").TriggerEvent("onerror", EventArgs.Empty);

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Image preview unavailable", StringComparison.Ordinal);
            Assert.AreEqual("/gallery/00000000-0000-0000-0000-000000000001",
                cut.Find(".figure-actions .inline-action").GetAttribute("href"));
        });
        cut.Find("button.refresh-link").Click();
        cut.WaitForElement(".capture-image img");
    }

    [TestMethod]
    public void LatestCaptureFactsAndDetailsRemainWhenNoImageCanBeDisplayed()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var projection = WithoutDisplayImage(OperatorUiTestData.CurrentImage());
        service.CurrentImageHandler = _ => ValueTask.FromResult(
            OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(projection));

        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "No sky image is available yet", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Simulated", StringComparison.Ordinal);
            Assert.AreEqual("/gallery/00000000-0000-0000-0000-000000000001", cut.Find("a[href^='/gallery/']").GetAttribute("href"));
        });
    }

    [TestMethod]
    public void RefreshWithoutDisplayImageRemovesFullScreenControl()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = Configure(context);
        var first = OperatorUiTestData.CurrentImage();
        var read = 0;
        service.CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
            Interlocked.Increment(ref read) == 1 ? first : WithoutDisplayImage(first)));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement("#current-sky-view-large");

        cut.Find("button.refresh-link").Click();

        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("#current-sky-view-large")));
    }

    [TestMethod]
    public async Task DisposalCancelsPendingProjectionRead()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CurrentImageHandler = async token =>
        {
            using var registration = token.Register(() => cancellationObserved.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return OperatorUiResult<CameraAgentCurrentImagePresentation>.Failure(OperatorUiResultKind.Unavailable, "unreachable");
        };
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".capture-image[aria-busy='true']");

        await cut.Instance.DisposeAsync().ConfigureAwait(false);

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task DisposalDuringInitialProjection_DoesNotStartPollingAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var clock = new ManualTimeProvider(OperatorUiTestData.Now);
        context.Services.AddSingleton<TimeProvider>(clock);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentCurrentSkyView>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CurrentSkyHandler = async token =>
        {
            using var registration = token.Register(() => canceled.TrySetResult());
            return await pending.Task.ConfigureAwait(false);
        };

        var cut = context.Render<CurrentSkyPage>();
        var loadingRenderCount = cut.RenderCount;
        var disposal = cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        try
        {
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        finally
        {
            var head = CenteredExposure(1, OperatorUiTestData.Now);
            var view = CenteredSkyView(null, head, CenteredViewLiveState.Warming, OperatorUiTestData.Now);
            pending.TrySetResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(view));
        }
        await disposal.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        cut.WaitForAssertion(() =>
        {
            Assert.IsGreaterThan(loadingRenderCount, cut.RenderCount);
            Assert.IsFalse(clock.HasTimer(TimeSpan.FromSeconds(15)));
        });
    }

    [TestMethod]
    [DataRow("product")]
    [DataRow("source")]
    public async Task LateLineageResponsesCannotStartMoreSourceReadsAfterRevocation(string pendingStage)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var (lineage, product, captures) = Gallery.CameraAgentCombinedSpanProjectorTests.CreateWindow();
        var endpoint = captures[^1];
        var facts = CameraAgentCurrentSkyFactsProjector.Project(endpoint, ObservingDayCalendar.Utc) with { CombinedLineage = lineage };
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage(), facts, null)));
        // Inline continuations let the releasing Task.Run join the actual late workflow,
        // rather than asserting an unchanged call count before that workflow resumes.
        var productResponse = new TaskCompletionSource<OperatorUiResult<CameraAgentProductDetail>>();
        var sourceResponse = new TaskCompletionSource<OperatorUiResult<CameraAgentGalleryCapture>>();
        var transientResponse = new TaskCompletionSource<OperatorUiResult<CameraAgentCaptureTransientView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pendingToken = default;
        var sourceReads = 0;
        service.ProductDetailHandler = (_, token) =>
        {
            pendingToken = token;
            return pendingStage == "product" ? new(productResponse.Task)
                : ValueTask.FromResult(OperatorUiResult<CameraAgentProductDetail>.Success(product));
        };
        service.DetailHandler = (id, token) =>
        {
            pendingToken = token;
            Interlocked.Increment(ref sourceReads);
            return new(sourceResponse.Task);
        };
        service.TransientHandler = (_, _) => new(transientResponse.Task);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-image-stage img");
        var expectedReads = pendingStage == "source" ? 1 : 0;
        Assert.AreEqual(expectedReads, sourceReads);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var redirected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.LocationChanged += (_, _) => redirected.TrySetResult();

        transientResponse.SetResult(OperatorUiResult<CameraAgentCaptureTransientView>.Failure(OperatorUiResultKind.Unauthorized, "revoked"));
        await redirected.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Assert.IsTrue(pendingToken.IsCancellationRequested);
        await Task.Run(() =>
        {
            if (pendingStage == "product") productResponse.SetResult(OperatorUiResult<CameraAgentProductDetail>.Success(product));
            else sourceResponse.SetResult(OperatorUiResult<CameraAgentGalleryCapture>.Success(captures[0]));
        }).ConfigureAwait(false);
        await cut.InvokeAsync(() => { }).ConfigureAwait(false);

        Assert.AreEqual(expectedReads, sourceReads);
        Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
    }

    [TestMethod]
    public void SynchronousRunLinkDenialClearsContentAndPreventsTransientDispatch()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var graph = (ProcessingExecutionPagesTests.GraphUiService)context.Services.GetRequiredService<ICameraAgentProcessingGraphUiService>();
        graph.LiveRunResult = OperatorUiResult<CameraAgentLiveRunLink>.Failure(OperatorUiResultKind.Unauthorized, "revoked");
        var transientReads = 0;
        service.TransientHandler = (_, _) =>
        {
            Interlocked.Increment(ref transientReads);
            return ValueTask.FromResult(OperatorUiResult<CameraAgentCaptureTransientView>.Failure(OperatorUiResultKind.NotFound, "absent"));
        };

        var cut = context.Render<CurrentSkyPage>();

        cut.WaitForAssertion(() => Assert.IsTrue(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal)));
        Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
        Assert.AreEqual(0, transientReads);
    }

    [TestMethod]
    public async Task ARefreshCompletedAfterOptionalAuthorizationRevocationCannotRestoreProtectedContent()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var refreshResult = new TaskCompletionSource<OperatorUiResult<CameraAgentCurrentSkyView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transientResult = new TaskCompletionSource<OperatorUiResult<CameraAgentCaptureTransientView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var view = new CameraAgentCurrentSkyView(OperatorUiTestData.CurrentImage(), null, null);
        service.CurrentSkyHandler = _ => Interlocked.Increment(ref reads) == 1
            ? ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(view))
            : new(refreshResult.Task);
        service.TransientHandler = (_, _) => new(transientResult.Task);
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-image-stage img");
        var refresh = cut.Find("button.refresh-link").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual(2, reads));

        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var redirected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.LocationChanged += (_, args) => redirected.TrySetResult(args.Location);
        transientResult.SetResult(OperatorUiResult<CameraAgentCaptureTransientView>.Failure(OperatorUiResultKind.Unauthorized, "revoked"));
        Assert.IsTrue((await redirected.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            .EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".sky-image-stage img")));
        refreshResult.SetResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(view));
        await refresh.ConfigureAwait(false);

        Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
        Assert.IsEmpty(cut.FindAll("button.refresh-link"));
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PendingRefreshRevokesContentAndRedirectsOnlyWhileLive(bool stop)
    {
        using var stopping = new CancellationTokenSource();
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(host => host.ApplicationStopping).Returns(stopping.Token);
        context.Services.AddSingleton(lifetime.Object);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var original = navigation.Uri;
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".sky-image-stage img");
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentCurrentSkyView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CurrentSkyHandler = _ =>
        {
            started.TrySetResult();
            return new(pending.Task);
        };
        var refresh = cut.Find("button.refresh-link").ClickAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (stop) await stopping.CancelAsync().ConfigureAwait(false);
        pending.SetResult(OperatorUiResult<CameraAgentCurrentSkyView>.Failure(OperatorUiResultKind.Unauthorized, "revoked"));
        await refresh.ConfigureAwait(false);
        Assert.IsEmpty(cut.FindAll(".sky-image-stage img"));
        Assert.AreEqual(stop ? original : navigation.ToAbsoluteUri("/Account/AccessDenied").AbsoluteUri, navigation.Uri);
    }

    [TestMethod]
    public void RefreshReportsBusyStateAndNavigatesOnAuthorizationRevocation()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var reads = 0;
        service.CurrentImageHandler = _ => ValueTask.FromResult(Interlocked.Increment(ref reads) == 1
            ? OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(OperatorUiTestData.CurrentImage())
            : OperatorUiResult<CameraAgentCurrentImagePresentation>.Failure(OperatorUiResultKind.Unauthorized, "revoked"));
        var cut = context.Render<CurrentSkyPage>();
        cut.WaitForElement(".current-sky-summary[aria-live='polite'][aria-atomic='true'][aria-busy='false']");

        cut.Find("button.refresh-link").Click();

        cut.WaitForAssertion(() => Assert.AreEqual(
            "/Account/AccessDenied",
            new Uri(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri).AbsolutePath));
    }

    internal static TestOperatorUiService Configure(BunitContext context)
    {
        var service = new TestOperatorUiService
        {
            CurrentImageHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(
                OperatorUiTestData.CurrentImage()))
        };
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(new ProcessingExecutionPagesTests.GraphUiService());
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(OperatorUiTestData.Now));
        return service;
    }

    private static CameraAgentCurrentImagePresentation WithoutDisplayImage(CameraAgentCurrentImagePresentation source)
        => source with
        {
            DisplayCapture = null,
            SelectedStage = null,
            Stages = source.Stages.Select(static slot => slot with
            {
                Availability = CameraAgentPresentationSlotAvailability.Missing,
                Reason = $"No artifact was produced for {slot.Label}.",
                ArtifactId = null,
                ArtifactRole = null,
                Variant = null,
                MediaType = null,
                PreviewUrl = null
            }).ToArray()
        };
}
