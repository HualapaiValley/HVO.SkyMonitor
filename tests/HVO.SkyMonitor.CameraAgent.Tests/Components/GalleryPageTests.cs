using AngleSharp.Html.Parser;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.Presentation;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Gallery;
using HVO.SkyMonitor.CameraAgent.Tests.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class GalleryPageTests
{
    internal static CameraAgentGalleryCapture[] MixedPage()
    {
        var captures = Enumerable.Range(1, 50).Select(sequence =>
            OperatorUiTestData.Capture(Guid.NewGuid()) with { CaptureSequence = sequence }).ToArray();
        var capture = captures[24];
        captures[24] = capture with
        {
            ProcessingNodes = [.. capture.ProcessingNodes, capture.ProcessingNodes[0] with { NodeId = Processing.ExposureMeasurementProducts.StepAlias }]
        };
        return captures;
    }

    [TestMethod]
    public void CenteredReadFailurePreservesTheOtherCardsAndBothBatches()
    {
        using var context = new BunitContext();
        var service = Configure(context, configureGrid: false);
        var probe = context.JSInterop.SetupModule("./Components/Pages/GalleryPage.razor.js")
            .SetupVoid("reportFailedPreviews", _ => true);
        probe.SetVoidResult();
        var captures = MixedPage();
        var ids = captures.Select(static capture => capture.CaptureId).ToArray();
        var fixture = new CameraAgentArchiveCardUiServiceTests.Fixture();
        fixture.SetupBatches(ids);
        fixture.Centered.Setup(service => service.ReadArchiveBatchAsync(
            It.Is<IReadOnlyList<Guid>>(requested => requested.Count == 1 && requested[0] == ids[24]), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("archive batch unavailable"));
        fixture.Centered.Setup(service => service.ReadArchiveAsync(ids[24], It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("archive unavailable"));
        context.Services.AddSingleton(fixture.Service);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new(captures, null)));

        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, probe.Invocations));
        var cards = cut.FindAll(".capture-card");
        Assert.HasCount(50, cards);
        Assert.HasCount(49, cut.FindAll(".capture-image img"));
        Assert.HasCount(50, cut.FindAll("a.run-link"));
        Assert.HasCount(50, cut.FindAll(".capture-card-event a"));
        var failed = cards[24];
        StringAssert.Contains(failed.TextContent, "Centered view unavailable", StringComparison.Ordinal);
        Assert.IsNull(failed.QuerySelector("img"));
        StringAssert.StartsWith(failed.QuerySelector(".capture-image")!.GetAttribute("href")!, $"/gallery/{ids[24]:D}?returnUrl=", StringComparison.Ordinal);
        Assert.IsFalse(failed.TextContent.Contains("Processed single frame", StringComparison.Ordinal));
        Assert.IsFalse(cut.Markup.Contains("archive unavailable", StringComparison.Ordinal));
        Assert.AreEqual(3, fixture.AuthorizationReads);
        fixture.Processing.Verify(service => service.ReadLiveExecutionIdsAsync(ids, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Transients.Verify(service => service.ReadCaptureCandidateIdsAsync(ids, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Centered.Verify(service => service.ReadArchiveBatchAsync(
            It.Is<IReadOnlyList<Guid>>(requested => requested.Count == 1 && requested[0] == ids[24]), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Centered.Verify(service => service.ReadArchiveAsync(ids[24], It.IsAny<CancellationToken>()), Times.Once);
        fixture.Centered.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GalleryWithMalformedCenteredEntryKeepsValidRegisteredSiblingCards(bool useJournal)
    {
        var token = CancellationToken.None;
        using var context = new BunitContext();
        using var artifacts = await CameraAgentArtifactServiceTests.ArtifactFixture.CreateAsync().ConfigureAwait(false);
        var views = new SqliteCenteredViews(artifacts.ProcessingStore, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance);
        var service = Configure(context);
        var definitions = Enumerable.Range(0, 3).Select(index => SiloTypedViews.Stack($"malformed-page-{index}").Definition).ToArray();
        var ids = definitions.Select(static definition => definition.Reference.Capture.CaptureId).ToArray();
        var captures = ids.Select(id =>
        {
            var capture = OperatorUiTestData.Capture(id);
            return capture with
            {
                ProcessingNodes = [.. capture.ProcessingNodes, capture.ProcessingNodes[0] with
                    { NodeId = Processing.ExposureMeasurementProducts.StepAlias }]
            };
        }).ToArray();
        var fixture = new CameraAgentArchiveCardUiServiceTests.Fixture();
        fixture.SetupBatches(ids);
        var request = fixture.Centered.Setup(lookup => lookup.ReadArchiveBatchAsync(
            It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()));
        if (useJournal)
        {
            foreach (var definition in definitions)
                await views.RegisterBaseAsync(definition, [], token).ConfigureAwait(false);
            using var connection = await artifacts.ProcessingStore.OpenCenteredViewsAsync(token).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE processing_centered_view_bases SET definition = json_set(definition, '$.reference', NULL)
                WHERE reference_id = $reference;
                """;
            command.Parameters.AddWithValue("$reference", ids[1]);
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => views.ReadArchiveBatchAsync(ids, token).AsTask())
                .ConfigureAwait(false);
            request.Returns((IReadOnlyList<Guid> requested, CancellationToken ct) => views.ReadArchiveBatchAsync(requested, ct));
            fixture.Centered.Setup(lookup => lookup.ReadArchiveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, CancellationToken ct) => views.ReadArchiveAsync(id, ct));
        }
        else
        {
            // The service boundary also isolates malformed data supplied by another lookup implementation.
            var archives = definitions.Select((definition, index) =>
            {
                var viewBase = new CenteredViewBase(SqliteCenteredViews.BaseIdentity(definition),
                    index == 1 ? definition with { Reference = null! } : definition, SiloTypedViews.Registered);
                return (Id: ids[index], Archive: new CenteredViewArchiveBase(viewBase, "first", "last", null));
            }).ToLookup(static entry => entry.Id, static entry => entry.Archive);
            request.ReturnsAsync(archives);
        }
        context.Services.AddSingleton(fixture.Service);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new(captures, null)));

        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() =>
        {
            var cards = cut.FindAll(".capture-card");
            Assert.HasCount(3, cards);
            for (var index = 0; index < cards.Count; index += 2)
            {
                StringAssert.Contains(cards[index].TextContent, "Centered registered stack", StringComparison.Ordinal);
                Assert.IsNotNull(cards[index].QuerySelector("img"));
            }
            StringAssert.Contains(cards[1].TextContent, "Centered view unavailable", StringComparison.Ordinal);
            Assert.IsNull(cards[1].QuerySelector("img"));
            Assert.AreEqual(3, fixture.AuthorizationReads);
        });
    }

    [TestMethod]
    public void EmptyAndError_RenderExplicitStates()
    {
        using var emptyContext = new BunitContext();
        Configure(emptyContext);
        var empty = emptyContext.Render<GalleryPage>();
        empty.WaitForAssertion(() => StringAssert.Contains(empty.Markup, "No retained captures yet", StringComparison.Ordinal));

        using var errorContext = new BunitContext();
        var errorService = Configure(errorContext);
        errorService.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Failure(OperatorUiResultKind.Unavailable, "The gallery is temporarily unavailable."));
        var error = errorContext.Render<GalleryPage>();
        error.WaitForAssertion(() => Assert.AreEqual("alert", error.Find(".gallery-state--error").GetAttribute("role")));
    }

    [TestMethod]
    public void PageSizeAloneStillShowsEmptyHistory()
    {
        using var context = new BunitContext();
        Configure(context);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/gallery?pageSize=50");

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "No retained captures yet", StringComparison.Ordinal);
            Assert.IsTrue(cut.Find(".advanced-filters").HasAttribute("open"));
        });
    }

    [TestMethod]
    public void BoundedPage_RendersImageLedCardsAndCollapsedAdvancedFilters()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var simulated = OperatorUiTestData.Capture();
        var fixture = OperatorUiTestData.Capture(Guid.Parse("00000000-0000-0000-0000-000000000002"), GalleryEvidenceOrigin.DeveloperFixture, annotated: false) with { CaptureSequence = 43 };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new CameraAgentGalleryPage([simulated, fixture], "older-cursor")));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var images = cut.FindAll(".capture-image img");
            Assert.HasCount(2, images);
            StringAssert.Contains(images[0].GetAttribute("src")!, "/api/v1/operations/artifacts/", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Processed single frame", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Capture #42", StringComparison.Ordinal);
            StringAssert.Contains(cut.Markup, "Additional capture history remains unloaded", StringComparison.Ordinal);
            Assert.HasCount(5, cut.FindAll("a[href^='/gallery/']"));
            Assert.HasCount(2, cut.FindAll(".capture-card"));
            Assert.IsFalse(cut.Find(".advanced-filters").HasAttribute("open"));
        });
    }

    [TestMethod]
    public void CardsUseTruthfulFallbackAndRetainFactsWhenNoImageIsDisplayable()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var combinedId = Guid.Parse("00000000-0000-0000-0000-000000000201");
        var combined = OperatorUiTestData.Capture() with
        {
            Artifacts = [new CameraAgentGalleryArtifact(
                combinedId,
                HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined,
                "combined",
                "stack",
                OperatorUiTestData.Now,
                "application/x-hvo-packed-image",
                new string('C', 64),
                1024,
                null,
                [],
                "combined-node",
                PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16,
                PreviewReconstructionSupported: true)]
        };
        var unavailable = OperatorUiTestData.Capture(
            Guid.Parse("00000000-0000-0000-0000-000000000202"),
            GalleryEvidenceOrigin.Unknown) with
        {
            CaptureSequence = 41,
            Artifacts = [],
            ProcessingNodes = []
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([combined, unavailable], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find(".capture-card-heading").TextContent, "Unregistered live mean", StringComparison.Ordinal);
            StringAssert.Contains(cut.FindAll(".capture-card")[1].TextContent, "Capture facts retained", StringComparison.Ordinal);
            StringAssert.Contains(cut.FindAll(".capture-card")[1].TextContent, "No display product", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void FullPageUsesOneGridProbeAndHandlesEachFailedPreviewIndependently()
    {
        using var context = new BunitContext();
        var service = Configure(context, configureGrid: false);
        var probe = context.JSInterop.SetupModule("./Components/Pages/GalleryPage.razor.js")
            .SetupVoid("reportFailedPreviews", _ => true);
        probe.SetVoidResult();
        var captures = Enumerable.Range(1, 50).Select(sequence =>
            OperatorUiTestData.Capture(Guid.NewGuid()) with { CaptureSequence = sequence }).ToArray();
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new(captures, null)));
        service.ProductDetailHandler = (_, _) => throw new AssertFailedException("Unexpected product detail lookup.");
        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, probe.Invocations));
        Assert.HasCount(50, cut.FindAll(".capture-image img"));

        cut.Find(".capture-image img").TriggerEvent("onerror", EventArgs.Empty);
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(1, cut.FindAll(".capture-image-placeholder"));
            Assert.HasCount(49, cut.FindAll(".capture-image img"));
            Assert.HasCount(1, probe.Invocations);
        });
    }

    [TestMethod]
    public void PreviewFailureShowsPlaceholderAndRetainsFacts()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));
        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".capture-image img")));

        cut.Find(".capture-image img").TriggerEvent("onerror", EventArgs.Empty);
        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find(".capture-image-placeholder").TextContent, "Image preview unavailable", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".capture-image-placeholder").TextContent, "Capture facts retained", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find(".capture-image").GetAttribute("aria-label")!, "Image preview unavailable", StringComparison.Ordinal);
        });
        // The detail link remains available even when the thumbnail bytes fail.
        Assert.IsNotNull(cut.Find(".capture-card-actions a").GetAttribute("href"));
    }

    [TestMethod]
    public async Task ParameterChangeShowsLoadingThenErrorStateAsync()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));
        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".capture-card")));
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<OperatorUiResult<CameraAgentGalleryPage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.GalleryHandler = (_, _) =>
        {
            requestStarted.TrySetResult();
            return new ValueTask<OperatorUiResult<CameraAgentGalleryPage>>(pending.Task);
        };
        navigation.NavigateTo("/gallery?cursor=next");
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        try
        {
            cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Loading gallery page", StringComparison.Ordinal));
            Assert.IsTrue(cut.Find("button[type='submit']").HasAttribute("disabled"));
            Assert.IsTrue(cut.Find("fieldset.advanced-filters__grid").HasAttribute("disabled"));
            await cut.Find("form.gallery-toolbar").SubmitAsync().ConfigureAwait(false);
            Assert.IsTrue(navigation.Uri.EndsWith("/gallery?cursor=next", StringComparison.Ordinal));
        }
        finally
        {
            pending.TrySetResult(OperatorUiResult<CameraAgentGalleryPage>.Failure(
                OperatorUiResultKind.Unavailable,
                "The gallery is temporarily unavailable."));
        }
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("alert", cut.Find(".gallery-state--error").GetAttribute("role"));
            Assert.IsFalse(cut.Find("button[type='submit']").HasAttribute("disabled"));
            Assert.IsFalse(cut.Find("fieldset.advanced-filters__grid").HasAttribute("disabled"));
        });
    }

    [TestMethod]
    public void Filters_ArePassedToBoundedQueryAndNavigationClearsCursor()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        CameraAgentGalleryQuery? observed = null;
        service.GalleryHandler = (query, _) =>
        {
            observed = query;
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryPage>.Success(new CameraAgentGalleryPage([], null)));
        };

        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/gallery?from=2026-07-23T10%3A00%3A00&origin=Simulated&role=Preview&recipe=preview&status=completed&rawState=durable&minSequence=40&maxSequence=50&pageSize=50&cursor=cursor-token");
        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(observed);
            Assert.AreEqual(50, observed.PageSize);
            Assert.AreEqual("cursor-token", observed.Cursor);
            Assert.AreEqual(GalleryEvidenceOrigin.Simulated, observed.EvidenceOrigin);
            Assert.AreEqual(HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview, observed.ProcessingRole);
            Assert.AreEqual("preview", observed.Recipe);
            Assert.AreEqual("completed", observed.ProcessingStatus);
            Assert.AreEqual("durable", observed.RawState);
            Assert.AreEqual(40, observed.MinimumSequence);
            Assert.AreEqual(50, observed.MaximumSequence);
            Assert.IsTrue(cut.Find(".advanced-filters").HasAttribute("open"));
        });

        cut.Find("button[type='submit']").Click();
        Assert.IsFalse(navigation.Uri.Contains("cursor=", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DetailLinks_PreserveValidatedGalleryFiltersAndCursor()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new CameraAgentGalleryPage([capture], null)));
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/gallery?origin=Simulated&cursor=safe-cursor&minSequence=10");

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var href = cut.Find(".capture-image").GetAttribute("href");
            Assert.IsNotNull(href);
            StringAssert.Contains(href, "returnUrl=", StringComparison.Ordinal);
            StringAssert.Contains(Uri.UnescapeDataString(href), "/gallery?origin=Simulated&cursor=safe-cursor&minSequence=10", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll("main"));
        });
    }

    [TestMethod]
    public async Task ParameterChange_CancelsPriorGenerationAndIgnoresLateResultAsync()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var first = new TaskCompletionSource<OperatorUiResult<CameraAgentGalleryPage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GalleryHandler = (query, token) =>
        {
            if (query.Cursor is null)
            {
                token.Register(() => firstCancelled.TrySetResult());
                return new ValueTask<OperatorUiResult<CameraAgentGalleryPage>>(first.Task);
            }
            var next = OperatorUiTestData.Capture() with { CaptureSequence = 99 };
            return ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryPage>.Success(new CameraAgentGalleryPage([next], null)));
        };

        var cut = context.Render<GalleryPage>();
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/gallery?cursor=next");
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Capture #99", StringComparison.Ordinal));

        first.SetResult(OperatorUiResult<CameraAgentGalleryPage>.Success(new CameraAgentGalleryPage([
            OperatorUiTestData.Capture() with { CaptureSequence = 1 }
        ], null)));
        await Task.Delay(20).ConfigureAwait(false);
        Assert.IsFalse(cut.Markup.Contains("Capture #1<", StringComparison.Ordinal));
    }

    [TestMethod]
    public void FailedPipelineAndSingleFrameProductAreLabelledHonestly()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        // A calibrated-only capture has no multi-source lineage and must not be labelled a causal mean.
        var calibrated = OperatorUiTestData.Capture() with
        {
            Artifacts =
            [
                new CameraAgentGalleryArtifact(
                    Guid.Parse("00000000-0000-0000-0000-000000000301"),
                    HVO.SkyMonitor.AgentCore.FrameArtifactRole.Calibrated,
                    "calibrated", null, OperatorUiTestData.Now, "image/jpeg", new string('K', 64), 1024, null, [], "cal-node"),
                new CameraAgentGalleryArtifact(
                    Guid.Parse("00000000-0000-0000-0000-000000000302"),
                    HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview,
                    "preview", null, OperatorUiTestData.Now, "application/x-hvo-packed-image", new string('L', 64), 1024, null, [], "preview-node",
                    PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16, PreviewReconstructionSupported: true)
            ],
            ProcessingNodes =
            [
                new CameraAgentGalleryProcessingNode("cal", true, "TerminalFailure", null, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Calibrated, null, [])
            ]
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([calibrated], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var card = cut.Find(".capture-card");
            StringAssert.Contains(card.TextContent, "Processed single frame", StringComparison.Ordinal);
            Assert.IsFalse(card.TextContent.Contains("causal mean", StringComparison.OrdinalIgnoreCase));
            StringAssert.Contains(card.TextContent, "Reference #42 only", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "Failed", StringComparison.Ordinal);
            Assert.HasCount(1, cut.FindAll(".status-icon.failure"));
        });
    }

    [TestMethod]
    public void CombinedArtifactDoesNotMakeASingleFrameDisplayCausal()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        // A multi-source Combined artifact exists, but the displayed Preview is a single frame with no lineage to
        // it. The card must not inherit a causal label from the mere presence of the Combined artifact.
        var capture = OperatorUiTestData.Capture() with
        {
            Artifacts =
            [
                new CameraAgentGalleryArtifact(
                    Guid.Parse("00000000-0000-0000-0000-000000000401"),
                    HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined, "combined", "stack", OperatorUiTestData.Now,
                    "application/x-hvo-packed-image", new string('M', 64), 1024, null,
                    [Guid.Parse("00000000-0000-0000-0000-000000000402"), Guid.Parse("00000000-0000-0000-0000-000000000403")],
                    "comb-node"),
                new CameraAgentGalleryArtifact(
                    Guid.Parse("00000000-0000-0000-0000-000000000404"),
                    HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview, "preview", null, OperatorUiTestData.Now,
                    "application/x-hvo-packed-image", new string('N', 64), 1024, null, [], "preview-node",
                    PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16, PreviewReconstructionSupported: true)
            ]
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([capture], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var card = cut.Find(".capture-card");
            StringAssert.Contains(card.TextContent, "Processed single frame", StringComparison.Ordinal);
            Assert.IsFalse(card.TextContent.Contains("causal mean", StringComparison.OrdinalIgnoreCase));
            // The single-frame display keeps the reference-only source and does not sum integration across frames.
            StringAssert.Contains(card.TextContent, "Reference #42 only", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "Integration1 s", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void AnnotatedLayerDependenciesDoNotCountAsSourceFrames()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var combinedId = Guid.Parse("00000000-0000-0000-0000-000000000601");
        var previewId = Guid.Parse("00000000-0000-0000-0000-000000000602");
        var annotatedId = Guid.Parse("00000000-0000-0000-0000-000000000603");
        var thumbnailId = Guid.Parse("00000000-0000-0000-0000-000000000604");
        var frameIds = Enumerable.Range(610, 5)
            .Select(value => Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}"))
            .ToArray();
        var layerIds = Enumerable.Range(620, 6)
            .Select(value => Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}"))
            .ToArray();
        var capture = OperatorUiTestData.Capture() with
        {
            Artifacts =
            [
                new CameraAgentGalleryArtifact(combinedId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined,
                    "combined", "rolling-mean", OperatorUiTestData.Now, "application/x-hvo-packed-image",
                    new string('A', 64), 1024, null, frameIds, "combine",
                    PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16, PreviewReconstructionSupported: true),
                new CameraAgentGalleryArtifact(previewId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Preview,
                    "preview", "combined-preview", OperatorUiTestData.Now, "image/jpeg",
                    new string('B', 64), 1024, null, [combinedId], "preview"),
                new CameraAgentGalleryArtifact(annotatedId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.AnnotatedPreview,
                    "annotated", "installer-annotated-preview", OperatorUiTestData.Now, "application/x-hvo-packed-image",
                    new string('C', 64), 1024, null, [previewId, .. layerIds], "annotate",
                    PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16, PreviewReconstructionSupported: true),
                new CameraAgentGalleryArtifact(thumbnailId, HVO.SkyMonitor.AgentCore.FrameArtifactRole.AnnotatedPreview,
                    "thumbnail", "annotated-thumbnail-1024-jpeg", OperatorUiTestData.Now, "image/jpeg",
                    new string('E', 64), 1024, null, [annotatedId], "thumbnail", EncodedWidth: 640, EncodedHeight: 480),
                .. layerIds.Select(id => new CameraAgentGalleryArtifact(id, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Metadata,
                    "layer", "layer", OperatorUiTestData.Now, "application/json", new string('D', 64), 128, null, [], "layer"))
            ]
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([capture], null)));

        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() =>
        {
            var card = cut.Find(".capture-card");
            StringAssert.Contains(card.QuerySelector(".capture-card-heading")!.TextContent, "Processed presentation", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "5 frames / endpoint #42", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "IntegrationNot recorded", StringComparison.Ordinal);
            Assert.IsFalse(card.TextContent.Contains("7 source frames", StringComparison.Ordinal));
        });
        var thumbnailPresentation = new CameraAgentCapturePresentation(CameraAgentPresentationStage.Annotated,
        [
            new CameraAgentPresentationSlot(CameraAgentPresentationStage.Annotated, "Processed",
                CameraAgentPresentationSlotAvailability.Available, "Available", thumbnailId,
                HVO.SkyMonitor.AgentCore.FrameArtifactRole.AnnotatedPreview, "annotated-thumbnail-1024-jpeg", "image/jpeg",
                new Uri($"/api/v1/operations/artifacts/{thumbnailId:D}/preview", UriKind.Relative))
        ]);
        Assert.AreEqual(5, ArchiveCardFacts.ProvenSourceCount(capture, thumbnailPresentation));
    }

    [TestMethod]
    public void ProvenCausalMeanIsLabelledWithoutAssumingEqualSourceExposures()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var combined = OperatorUiTestData.Capture() with
        {
            Artifacts =
            [
                new CameraAgentGalleryArtifact(
                    Guid.Parse("00000000-0000-0000-0000-000000000501"),
                    HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined, "combined", "stack", OperatorUiTestData.Now,
                    "application/x-hvo-packed-image", new string('O', 64), 1024, null,
                    [
                        Guid.Parse("00000000-0000-0000-0000-000000000502"),
                        Guid.Parse("00000000-0000-0000-0000-000000000503"),
                        Guid.Parse("00000000-0000-0000-0000-000000000504")
                    ],
                    "comb-node",
                    PixelFormat: HVO.SkyMonitor.AgentCore.CameraPixelFormat.Mono16, PreviewReconstructionSupported: true)
            ],
            ProcessingNodes =
            [
                new CameraAgentGalleryProcessingNode("comb", true, "Completed", null, HVO.SkyMonitor.AgentCore.FrameArtifactRole.Combined, null, [])
            ]
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([combined], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var card = cut.Find(".capture-card");
            StringAssert.Contains(card.TextContent, "Unregistered live mean", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "3 frames / endpoint #42", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "no geometric registration", StringComparison.Ordinal);
            StringAssert.Contains(card.TextContent, "Succeeded", StringComparison.Ordinal);
            // Lineage does not establish the exposure of every source.
            StringAssert.Contains(card.TextContent, "IntegrationNot recorded", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void SearchMatchesTheProductLabelShownOnTheCard()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/gallery?q=Processed%20single%20frame");

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(1, cut.FindAll(".capture-card"));
            StringAssert.Contains(cut.Find(".capture-card-heading").TextContent, "Processed single frame", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void ImageContainsNoHtmlOverlayAndActionsAreConsistentLinks()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));
        var cut = context.Render<GalleryPage>();
        cut.WaitForElement(".capture-image img");

        var card = cut.Find(".capture-card");
        Assert.IsEmpty(card.QuerySelectorAll(".capture-image span, .capture-image button, .capture-image-overlay, .capture-badges"));
        StringAssert.Contains(card.QuerySelector(".capture-card-heading")!.TextContent, "Capture #42", StringComparison.Ordinal);
        StringAssert.Contains(card.QuerySelector(".capture-card-heading")!.TextContent, "Processed single frame", StringComparison.Ordinal);
        Assert.HasCount(1, card.QuerySelectorAll(".capture-card-actions a"));
        Assert.AreEqual("Open image", card.QuerySelector(".capture-card-actions a")!.TextContent.Trim());
        var unavailable = card.QuerySelector(".capture-card-actions [aria-disabled='true']");
        Assert.IsNotNull(unavailable);
        StringAssert.Contains(unavailable.GetAttribute("aria-label"), "not resolved", StringComparison.Ordinal);
    }

    [TestMethod]
    public void CardsLinkOnlyTheirExactLiveRunAndRetainedCandidates()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var executionId = Guid.NewGuid();
        var candidateId = Guid.NewGuid();
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([capture], null)));
        var cards = new Mock<ICameraAgentArchiveCardUiService>(MockBehavior.Strict);
        cards.Setup(card => card.GetLinksAsync(It.Is<IReadOnlyList<Guid>>(ids => ids.Count == 1 && ids[0] == capture.CaptureId), It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Success(
                new Dictionary<Guid, CameraAgentArchiveCardLinks> { [capture.CaptureId] = new(executionId, string.Empty, [candidateId], true) }));
        context.Services.AddSingleton(cards.Object);

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual($"/operations/pipeline/executions/{executionId:D}",
                cut.Find(".capture-card-actions .run-link").GetAttribute("href"));
            Assert.AreEqual($"/transients/{candidateId:D}",
                cut.Find(".capture-card-event a").GetAttribute("href"));
            StringAssert.Contains(cut.Find(".gallery-heading-facts").TextContent, "1 linked local candidates", StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("Owner confirmed", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void MissingLinkEvidenceLeavesCaptureVisibleWithoutInventingZeroCandidates()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(1, cut.FindAll(".capture-card"));
            Assert.HasCount(0, cut.FindAll(".capture-card-event a"));
            Assert.AreEqual("true", cut.Find(".capture-card-actions .run-link").GetAttribute("aria-disabled"));
            StringAssert.Contains(cut.Find(".gallery-heading-facts").TextContent, "Unavailable", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void IntegrationUsesTheExactRetainedOutputTotalInsteadOfEndpointExposure()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var artifact = ArchiveCardFacts.DisplayArtifact(capture, service.Project(capture))!;
        capture = capture with
        {
            Artifacts = capture.Artifacts.Select(item => item with
            {
                TotalIntegration = TimeSpan.FromSeconds(item.ArtifactId == artifact.ArtifactId ? 7.5 : 99)
            }).ToArray()
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([capture], null)));
        service.ProductDetailHandler = (_, _) => throw new AssertFailedException("Cards must not hydrate product details.");

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".capture-card-facts").TextContent,
            "Integration7.5 s", StringComparison.Ordinal));
    }

    [TestMethod]
    public void IntegrationDoesNotBorrowTotalsFromOtherCardsOrSiblingArtifacts()
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        var sibling = capture.Artifacts[0] with { TotalIntegration = TimeSpan.FromSeconds(99) };
        var other = capture with
        {
            CaptureId = Guid.NewGuid(),
            Artifacts = [sibling, capture.Artifacts[1] with { TotalIntegration = TimeSpan.FromSeconds(7.5) }]
        };
        service.GalleryHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentGalleryPage>.Success(
            new([capture with { Artifacts = [sibling, capture.Artifacts[1]] }, other], null)));

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            var cards = cut.FindAll(".capture-card-facts");
            Assert.HasCount(2, cards);
            StringAssert.Contains(cards[0].TextContent, "Integration1 s", StringComparison.Ordinal);
            StringAssert.Contains(cards[1].TextContent, "Integration7.5 s", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void AuthorizationRevokedDuringCardReadsWithholdsTheLoadedPage(int deniedRead)
    {
        using var context = new BunitContext();
        var service = Configure(context);
        var capture = OperatorUiTestData.Capture();
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([capture], null)));
        var fixture = new Services.CameraAgentArchiveCardUiServiceTests.Fixture(deniedRead);
        fixture.Processing.Setup(run => run.ReadLiveExecutionIdsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid> { [capture.CaptureId] = Guid.NewGuid() });
        fixture.Transients.Setup(reader => reader.ReadCaptureCandidateIdsAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Guid>().ToLookup(static id => id));
        context.Services.AddSingleton(fixture.Service);

        var cut = context.Render<GalleryPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri
                .EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
            Assert.HasCount(0, cut.FindAll(".capture-card"));
        });
    }

    [TestMethod]
    public void SiteLocalFilters_PreserveUtcQueryAndConvertBothBoundaries()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(
            ObservingDayCalendar.Create("Asia/Kolkata")));
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/gallery?from=2026-07-23T20%3A00%3A00Z");
        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => Assert.AreEqual("2026-07-24T01:30", cut.Find("#galleryFrom").GetAttribute("value")));
        cut.Find("#galleryFrom").Change("2026-07-24T02:30:00");
        cut.Find("#galleryTo").Change("2026-07-24T04:30:00");
        cut.Find("form.gallery-toolbar").Submit();
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(navigation.Uri).Query);
        Assert.AreEqual("2026-07-23T21:00:00.0000000+00:00", query["from"].ToString());
        Assert.AreEqual("2026-07-23T23:00:00.0000000+00:00", query["to"].ToString());
    }

    [TestMethod]
    public void UnchangedFoldFilter_PreservesUtcOccurrenceAndFractionalSeconds()
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(
            ObservingDayCalendar.Create("America/New_York")));
        var recorded = "2026-11-01T06:30:00.1234567+00:00";
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo(navigation.GetUriWithQueryParameter("from", recorded));
        var cut = context.Render<GalleryPage>();
        Assert.AreEqual("2026-11-01T01:30:00.123", cut.Find("#galleryFrom").GetAttribute("value"));
        cut.Find("form.gallery-toolbar").Submit();
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(navigation.Uri).Query);
        Assert.AreEqual(recorded, query["from"].ToString());
    }

    [TestMethod]
    [DataRow("2026-03-08T02:30:00", "does not exist")]
    [DataRow("2026-11-01T01:30:00", "occurs twice")]
    public void SiteLocalFilter_RejectsDstGapAndFold(string entered, string reason)
    {
        using var context = new BunitContext();
        Configure(context);
        context.Services.AddSingleton<IObservingDayCalendarProvider>(new FixedObservingDayCalendarProvider(
            ObservingDayCalendar.Create("America/New_York")));
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var before = navigation.Uri;
        var cut = context.Render<GalleryPage>();
        cut.Find("#galleryFrom").Change(entered);
        cut.Find("form.gallery-toolbar").Submit();
        Assert.AreEqual(before, navigation.Uri);
        StringAssert.Contains(cut.Markup, reason, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task FiltersStayDisabledInPrerenderedMarkupUntilThePageIsInteractive()
    {
        using var context = new BunitContext();
        Configure(context).GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));

        // Static rendering never reaches OnAfterRender, exactly like the prerendered response.
        var renderer = new PrerenderRenderer(context.Services);
        await using var _ = renderer.ConfigureAwait(false);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(GalleryPage), ParameterView.Empty);
            await root.QuiescenceTask.ConfigureAwait(true);
            return root.ToHtmlString();
        }).ConfigureAwait(false);
        var prerendered = await new HtmlParser().ParseDocumentAsync(html).ConfigureAwait(false);
        Assert.HasCount(1, prerendered.QuerySelectorAll(".capture-card"));
        Assert.IsTrue(prerendered.QuerySelector("button[type='submit']")!.HasAttribute("disabled"));
        Assert.IsTrue(prerendered.QuerySelector("fieldset.advanced-filters__grid")!.HasAttribute("disabled"));

        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.Find("button[type='submit']").HasAttribute("disabled"));
            Assert.IsFalse(cut.Find("fieldset.advanced-filters__grid").HasAttribute("disabled"));
        });
    }

    /// <summary>Renders the page statically where the stock renderer refuses its interactive render mode.</summary>
    private sealed class PrerenderRenderer(IServiceProvider services) : StaticHtmlRenderer(services, NullLoggerFactory.Instance)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode)
            => componentActivator.CreateInstance(componentType);
    }

    private static TestOperatorUiService Configure(BunitContext context, bool configureGrid = true)
    {
        if (configureGrid)
        {
            context.JSInterop.SetupModule("./Components/Pages/GalleryPage.razor.js")
                .SetupVoid("reportFailedPreviews", _ => true).SetVoidResult();
        }
        var service = new TestOperatorUiService();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        context.Services.AddSingleton<ICameraAgentCapturePresentationProjector>(service);
        var cards = new Moq.Mock<ICameraAgentArchiveCardUiService>();
        cards.Setup(card => card.GetLinksAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlySet<Guid>>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Guid> ids, IReadOnlySet<Guid> _, CancellationToken _) =>
                OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Success(ids.ToDictionary(
                    static id => id, static _ => new CameraAgentArchiveCardLinks(null, "The pipeline run identity is not resolved for this card.", [], false))));
        context.Services.AddSingleton(cards.Object);
        context.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(OperatorUiTestData.Now));
        return service;
    }
}
