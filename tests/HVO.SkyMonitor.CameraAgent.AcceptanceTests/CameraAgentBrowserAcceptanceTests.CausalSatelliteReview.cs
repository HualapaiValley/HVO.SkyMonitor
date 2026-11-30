using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class CameraAgentBrowserAcceptanceTests
{
    [TestMethod]
    public async Task CausalSatelliteReviewReopensAnOwnerDecisionOnTheMeasuredExposure()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        Guid captureId = default;
        await using var host = await CameraAgentKestrelFixture.CreateAsync(services =>
        {
            foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                (s.ImplementationType == typeof(CameraCaptureService) || s.ImplementationFactory?.Method.ReturnType == typeof(TransientWorkerService))).ToArray())
                services.Remove(service);
        }, prepareRoot: async root => captureId = await MeasuredTrailBrowserFixture.PrepareAsync(root).ConfigureAwait(false),
            useTransientEvidence: true, settingsOverrides: new Dictionary<string, string?>
            { ["CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled"] = "true" }).ConfigureAwait(false);
        var candidates = await host.Services.GetRequiredService<ICameraAgentTransientOperatorProjection>().GetPageAsync(new(), default).ConfigureAwait(false);
        var candidate = Assert.ContainsSingle(candidates.Items);
        var binding = await host.Services.GetRequiredService<ICausalReviewEvidence>().BindAsync(candidate.CandidateId, default).ConfigureAwait(false);
        Assert.AreEqual(captureId, binding.Capture.CaptureId);
        Assert.IsNotNull(binding.Detector);
        var input = new CausalSatelliteExtractionV1(binding.Capture, binding.Receipt, binding.Detector, binding.OrderedObservationIds);
        var (sha, _) = await host.Services.GetRequiredService<CausalSatelliteJournal>()
            .AppendAssessmentAsync(CausalSatelliteAssociation.Assess(input, null, null, null), default).ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new() { BaseURL = host.BaseAddress.ToString() }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await page.GotoAsync($"/transients/{candidate.CandidateId}").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        var panel = page.Locator(".satellite-assessment");
        await panel.GetByText(sha, new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await panel.GetByLabel("Measured streak").CheckAsync().ConfigureAwait(false);
        await panel.Locator("svg.exposure-grid").WaitForAsync().ConfigureAwait(false);
        var measured = panel.Locator("polyline.measured");
        // A horizontal streak has zero bounding-box height even with a visible stroke.
        await measured.WaitForAsync(new() { State = WaitForSelectorState.Attached }).ConfigureAwait(false);
        Assert.IsTrue(await measured.EvaluateAsync<bool>("line => line.getTotalLength() > 0 && getComputedStyle(line).stroke !== 'none'").ConfigureAwait(false));
        Assert.IsTrue(await panel.GetByLabel("Predicted geometry").IsDisabledAsync().ConfigureAwait(false));
        await panel.GetByLabel("Reason", new() { Exact = true }).FillAsync("Reopen after orbital coverage improves.").ConfigureAwait(false);
        await panel.GetByRole(AriaRole.Button, new() { Name = "Record decision" }).ClickAsync().ConfigureAwait(false);
        await panel.Locator(".decisions li").WaitForAsync().ConfigureAwait(false);
        await page.ReloadAsync().ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await panel.GetByText("Reopen after orbital coverage improves.", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        Assert.AreEqual(1, await panel.Locator(".decisions li").CountAsync().ConfigureAwait(false));
        Assert.IsFalse(await panel.GetByLabel("Measured streak").IsCheckedAsync().ConfigureAwait(false));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }
}
