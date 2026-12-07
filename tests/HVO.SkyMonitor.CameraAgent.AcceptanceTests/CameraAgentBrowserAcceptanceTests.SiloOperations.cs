using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class CameraAgentBrowserAcceptanceTests
{
    [TestMethod]
    public async Task SiloStorageStartsEmptyAndSupportsAnOwnerPolicyPreviewAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        var archive = new SiloBrowserArchive();
        await using var host = await CameraAgentKestrelFixture.CreateAsync(services =>
        {
            services.AddSingleton<ICameraAgentSiloArchive>(archive);
            var camera = services.Single(static descriptor => descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType == typeof(CameraCaptureService));
            services.Remove(camera);
        }).ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new() { BaseURL = host.BaseAddress.ToString() }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);

        await page.GotoAsync("/gallery").ConfigureAwait(false);
        await page.GetByText("No retained captures yet", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GotoAsync("/operations/storage").ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.GetByText("Local-only Silo", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Active capture storage profile", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Awaiting a recent durable raw capture", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Projected daily storage usage", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Awaiting at least one hour of publication history", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Silo filesystem headroom", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Verified restore cache", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.Locator("#storage-policy").ClickAsync().ConfigureAwait(false);
        var dialog = page.GetByRole(AriaRole.Dialog);
        await dialog.GetByText("No active pins.", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await dialog.GetByLabel("Policy document").FillAsync("""
            {"expiryHeld":true,"roles":[],
              "captureProfiles":[{"name":"night-test","skyConditions":["night"],
                "variants":[{"role":"raw","maximumAge":"1.00:00:00","maximumAgeWithoutDetection":"00:00:00"}]}]}
            """).ConfigureAwait(false);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Dry run", Exact = true }).ClickAsync().ConfigureAwait(false);
        await dialog.GetByText("0 version decisions.", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        var retention = host.Services.GetRequiredService<ICameraAgentSiloRetention>();
        Assert.IsNull((await retention.ReadSettingsAsync(null, TestContext.CancellationToken).ConfigureAwait(false)).Policy.CaptureProfiles);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Apply previewed policy" }).ClickAsync().ConfigureAwait(false);
        await dialog.GetByText("Silo expiry policy applied.", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        var settings = await retention.ReadSettingsAsync(null, TestContext.CancellationToken).ConfigureAwait(false);
        var variant = Assert.ContainsSingle(Assert.ContainsSingle(settings.Policy.CaptureProfiles!).Variants);
        Assert.AreEqual("raw", variant.Role);
        Assert.AreEqual(TimeSpan.Zero, variant.MaximumAgeWithoutDetection);
        Assert.DoesNotContain(host.Root, await page.Locator("body").InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);

        await page.Locator("#storage-policy-close").ClickAsync().ConfigureAwait(false);
        archive.Status = new("reachable", null, ReplicationEnabled: true, BacklogCount: 2, BacklogBytes: 28,
            VerifiedCutoff: new("fixture", "archive", "group", "revision", 1, 23, 0, 1, 24, "receipt", new string('a', 64)));
        await page.Locator("#storage-refresh").ClickAsync().ConfigureAwait(false);
        await page.GetByText("Local Silo with replication", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        await page.GetByText("Generation 1 · sequence 23 · record 0", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        var localReady = page.Locator(".silo-status dl div").Filter(new() { HasText = "Local display" });
        Assert.Contains("Ready", await localReady.InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);
        archive.Status = archive.Status with { State = "blocked", Reason = "archive-verification-unavailable" };
        await page.Locator("#storage-refresh").ClickAsync().ConfigureAwait(false);
        await page.GetByRole(AriaRole.List, new() { Name = "Storage alarms" }).GetByText("Archive blocked").WaitForAsync().ConfigureAwait(false);
        Assert.Contains("Ready", await localReady.InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);

        await using var viewer = await diagnostics.NewContextAsync(new() { BaseURL = host.BaseAddress.ToString() }).ConfigureAwait(false);
        var viewerPage = await viewer.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(viewerPage, CameraAgentKestrelFixture.NonOwnerEmail, CameraAgentKestrelFixture.NonOwnerPassword).ConfigureAwait(false);
        await viewerPage.GotoAsync("/operations/storage").ConfigureAwait(false);
        await viewerPage.WaitForURLAsync("**/Account/AccessDenied**").ConfigureAwait(false);
        Assert.AreEqual(0, await viewerPage.Locator("#silo-status-heading").CountAsync().ConfigureAwait(false));
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SiloCaptureDetailShowsExactVersionsAndRetriesACancelledPartialRestoreAsync()
    {
        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await playwright.EnsureLaunchableOrInconclusiveAsync().ConfigureAwait(false);
        await using var host = await CameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.LaunchOrInconclusiveAsync().ConfigureAwait(false);
        await using var diagnostics = new PlaywrightDiagnostics(browser, TestContext);
        await using var context = await diagnostics.NewContextAsync(new() { BaseURL = host.BaseAddress.ToString() }).ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        await LoginAsync(page, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword).ConfigureAwait(false);
        await WaitForGalleryCapturesAsync(page, minimumCards: 3).ConfigureAwait(false);
        var detail = await page.Locator(".capture-card a[aria-label^='Open capture']").Nth(1).GetAttributeAsync("href").ConfigureAwait(false);
        Assert.IsNotNull(detail);
        var capture = await ReadGalleryCaptureAsync(page, detail).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var restore = host.Services.GetRequiredService<ICameraAgentSiloRestore>();
        var request = new CameraAgentSiloRestoreRequest(new(CaptureId: capture.CaptureId));
        CameraAgentSiloRestorePlan plan;
        CameraAgentSiloRestoreObject? raw;
        do
        {
            plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
            raw = plan.Objects.FirstOrDefault(static item => item.State == "transfer-ready" &&
                item.Inputs.Any(static input => input.Role == "raw"));
            if (raw is null) await Task.Delay(100, token).ConfigureAwait(false);
        } while (raw is null);
        await page.GotoAsync(detail).ConfigureAwait(false);
        await WaitForInteractiveShellAsync(page).ConfigureAwait(false);
        await page.GetByRole(AriaRole.Button, new() { Name = "Inspect capture revisions" }).ClickAsync().ConfigureAwait(false);
        var panel = page.Locator(".silo-restore");
        await panel.GetByText("Estimated online bytes", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        await panel.GetByRole(AriaRole.Cell, new() { Name = "Local", Exact = true }).First.WaitForAsync().ConfigureAwait(false);
        await panel.GetByText("Published groups and revisions", new() { Exact = true }).WaitForAsync().ConfigureAwait(false);
        var rawInput = raw.Inputs.First(static input => input.Role == "raw");
        var local = Locator(raw);
        var storage = host.Services.GetRequiredService<SiloInstalledStorage>();
        await storage.Publisher.WithPublicationLockAsync(async () =>
        {
            var identity = new SiloObjectIdentity(SiloIdentityKind.Member, rawInput.Id, rawInput.Revision, rawInput.Sha256, raw.Bytes!.Value);
            var cold = new SiloExactLocator("fixture-cold", "cold-bucket", local.Key, "fixture-cold-version");
            var committed = await storage.ArchiveJournal.AppendAsync(
                [new SiloCopyRecord(identity, cold, SiloStoreClass.Cold, SiloRetrieval.RestoreRequired, "fixture",
                    DateTimeOffset.UtcNow, SiloFormats.ExactGetSha256)], "browser-cold-fixture", token).ConfigureAwait(false);
            await storage.Catalog.CatchUpAsync(await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false), null, token).ConfigureAwait(false);
            return committed;
        }, token).ConfigureAwait(false);
        var store = host.Services.GetRequiredService<SiloTestStore>();
        store.Delete(local);
        await panel.GetByRole(AriaRole.Button, new() { Name = "Inspect capture revisions" }).ClickAsync().ConfigureAwait(false);
        await panel.GetByRole(AriaRole.Cell, new() { Name = "Archived · retrieval required", Exact = true }).First.WaitForAsync().ConfigureAwait(false);
        var manifest = Locator(plan.Objects.First(static item => item.Inputs.Any(static input => input.Kind == "manifest")));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ReadContentOverride = selected => selected == manifest ? new WaitingRestoreStream(entered) : null;
        try
        {
            await panel.GetByRole(AriaRole.Button, new() { Name = "Restore this page" }).ClickAsync().ConfigureAwait(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            await panel.GetByRole(AriaRole.Button, new() { Name = "Cancel restore" }).ClickAsync().ConfigureAwait(false);
            await panel.GetByText("Restore cancelled.", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        }
        finally
        {
            store.ReadContentOverride = null;
        }
        await panel.GetByRole(AriaRole.Button, new() { Name = "Restore this page" }).ClickAsync().ConfigureAwait(false);
        await panel.GetByText("objects checked", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        await panel.GetByText("Restore is partial.", new() { Exact = false }).WaitForAsync().ConfigureAwait(false);
        await panel.GetByRole(AriaRole.Cell, new() { Name = "Archived · retrieval required", Exact = true }).First.WaitForAsync().ConfigureAwait(false);
        Assert.DoesNotContain(host.Root, await panel.InnerTextAsync().ConfigureAwait(false), StringComparison.Ordinal);
        await diagnostics.CompleteAsync().ConfigureAwait(false);
    }
    private static SiloExactLocator Locator(CameraAgentSiloRestoreObject item)
    {
        var version = item.Version ?? throw new InvalidOperationException("The fixture needs a local exact version.");
        return new(version.StoreId, version.Bucket, version.Key, version.VersionId);
    }

    private sealed class WaitingRestoreStream(TaskCompletionSource entered) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class SiloBrowserArchive : ICameraAgentSiloArchive
    {
        public CameraAgentSiloArchiveStatus Status { get; set; } = new("disabled", null);

        public ValueTask<CameraAgentSiloArchivePublication?> FindAsync(string groupId, string revisionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<CameraAgentSiloArchivePublication?>(null);

        public ValueTask<CameraAgentSiloArchiveContent> ReadAsync(CameraAgentSiloArchiveRead request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
