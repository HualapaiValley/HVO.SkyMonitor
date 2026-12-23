using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "bUnit InvokeAsync must retain its renderer synchronization context.")]
public sealed class AuthorizationRevocationComponentTests
{
    [TestMethod]
    public void RevocationDuringFailedCenteredReadWithholdsTheWholeGallery()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var captures = GalleryPageTests.MixedPage();
        var fixture = new CameraAgentArchiveCardUiServiceTests.Fixture();
        fixture.SetupBatches(captures.Select(static capture => capture.CaptureId).ToArray());
        fixture.Centered.Setup(service => service.ReadArchiveAsync(captures[24].CaptureId, It.IsAny<CancellationToken>()))
            .Callback(() => fixture.Revoked = true).ThrowsAsync(new IOException("archive unavailable"));
        context.Services.AddSingleton(fixture.Service);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new(captures, null)));

        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.AreEqual(3, fixture.AuthorizationReads);
            Assert.IsEmpty(cut.FindAll(".capture-card"));
            Assert.IsFalse(cut.Markup.Contains("Capture #", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task LiveRefreshClearsOperationsGallerySystemAndQuarantineData()
    {
        await AssertOperationsRevocationAsync().ConfigureAwait(false);
        await AssertGalleryRevocationAsync().ConfigureAwait(false);
        await AssertSystemRevocationAsync().ConfigureAwait(false);
        await AssertQuarantineRevocationAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task LiveRefreshClearsGalleryDetailData()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        GalleryDetailTests.SetupMenuModule(context).SetVoidResult();
        var capture = OperatorUiTestData.Capture();
        service.DetailHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryCapture>.Success(capture));
        var cut = context.Render<GalleryDetail>(parameters => parameters.Add(page => page.CaptureId, capture.CaptureId));
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, capture.CaptureId.ToString(), StringComparison.Ordinal));
        service.DetailHandler = (_, _) => ValueTask.FromResult(Denied<CameraAgentGalleryCapture>());

        await cut.InvokeAsync(cut.Instance.RefreshAuthorizationAsync);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.IsFalse(cut.Markup.Contains(capture.CaptureId.ToString(), StringComparison.Ordinal));
        });
    }

    private static async Task AssertOperationsRevocationAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = OperationsPageTests.ConfigureOverview(context);
        var cut = context.Render<OperationsPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Raw ingress", StringComparison.Ordinal));
        service.OperationsHandler = _ => ValueTask.FromResult(Denied<CameraAgentOperationsView>());

        await cut.InvokeAsync(cut.Instance.RefreshNowAsync);

        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.IsFalse(cut.Markup.Contains("Raw ingress", StringComparison.Ordinal));
        });
    }

    private static async Task AssertGalleryRevocationAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        service.GalleryHandler = (_, _) => ValueTask.FromResult(
            OperatorUiResult<CameraAgentGalleryPage>.Success(new([OperatorUiTestData.Capture()], null)));
        var cut = context.Render<GalleryPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Capture #42", StringComparison.Ordinal));
        service.GalleryHandler = (_, _) => ValueTask.FromResult(Denied<CameraAgentGalleryPage>());

        await cut.InvokeAsync(cut.Instance.RefreshAuthorizationAsync);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.IsFalse(cut.Markup.Contains("Capture #42", StringComparison.Ordinal));
        });
    }

    private static async Task AssertSystemRevocationAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);
        var system = new TestSystemUiService();
        context.Services.AddSingleton<ICameraAgentSystemUiService>(system);
        var cut = context.Render<HealthPage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Capture processing", StringComparison.Ordinal));
        system.HealthHandler = _ => ValueTask.FromResult(Denied<SystemHealthView>());

        await cut.Find("#health-refresh").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.IsFalse(cut.Markup.Contains("Capture processing", StringComparison.Ordinal));
        });
    }

    private static async Task AssertQuarantineRevocationAsync()
    {
        using var context = OperatorUiTestData.CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var service = Configure(context);
        var cut = context.Render<QuarantinePage>();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Quarantine and retry browser", StringComparison.Ordinal));
        service.QuarantineHandler = (_, _, _, _, _) => ValueTask.FromResult(Denied<OperatorQuarantinePage>());

        await cut.InvokeAsync(cut.Instance.RefreshAuthorizationAsync);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            AssertAccessDenied(context);
            Assert.IsFalse(cut.Markup.Contains("Artifact quarantine /", StringComparison.Ordinal));
        });
    }

    private static TestOperatorUiService Configure(BunitContext context)
    {
        context.JSInterop.SetupModule("./Components/Pages/GalleryPage.razor.js")
            .SetupVoid("reportFailedPreviews", _ => true).SetVoidResult();
        RetainedPreviewImageTestSupport.Configure(context);
        var service = new TestOperatorUiService();
        context.Services.AddSingleton<ICameraAgentOperatorUiService>(service);
        var cards = new Mock<ICameraAgentArchiveCardUiService>();
        cards.Setup(card => card.GetLinksAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Success(
                new Dictionary<Guid, CameraAgentArchiveCardLinks>()));
        context.Services.AddSingleton(cards.Object);
        context.Services.AddSingleton<ICameraAgentProcessingGraphUiService>(new ProcessingExecutionPagesTests.GraphUiService());
        context.Services.AddSingleton<ICameraAgentCapturePresentationProjector>(service);
        context.Services.AddSingleton(TimeProvider.System);
        return service;
    }

    private static OperatorUiResult<T> Denied<T>() =>
        OperatorUiResult<T>.Failure(OperatorUiResultKind.Unauthorized, "Authorization revoked.");

    private static void AssertAccessDenied(BunitContext context)
    {
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        Assert.IsTrue(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
    }
}
