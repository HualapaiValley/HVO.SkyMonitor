using System.Globalization;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SiloRestorePanelTests
{
    private static readonly string[] AvailabilityLabels = ["Local", "Archived", "Temporarily unavailable", "Expired by policy", "Missing"];

    public Microsoft.VisualStudio.TestTools.UnitTesting.TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SiloViewerReadsPolicyAndPinsWithoutRestoreOrRetentionCommands(bool canMutate)
    {
        using var context = new BunitContext();
        var retention = new Mock<ICameraAgentSiloRetention>();
        retention.SetupGet(service => service.Ready).Returns(true);
        retention.Setup(service => service.ReadSettingsAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CameraAgentSiloRetentionSettings(new(true, []), [new("test-pin", "member", "artifact", "1")], null));
        ConfigureSiloUi(context, retention: retention.Object, canMutate: canMutate);
        var policy = context.Render<SiloRetentionPanel>();
        policy.WaitForAssertion(() => Assert.Contains("test-pin", policy.Markup));
        Assert.HasCount(canMutate ? 1 : 0, policy.FindAll("#silo-policy-json"));
        Assert.HasCount(canMutate ? 1 : 0, policy.FindAll("button[aria-label='Release pin test-pin']"));
        var restore = context.Render<SiloRestorePanel>(parameters => parameters.Add(component => component.CaptureId, Guid.NewGuid()));
        Assert.HasCount(canMutate ? 1 : 0, restore.FindAll("#silo-restore-heading"));
    }

    [TestMethod]
    public async Task InvalidRetentionStateReturnsSanitizedUnavailableResult()
    {
        using var context = new BunitContext();
        var retention = new Mock<ICameraAgentSiloRetention>(MockBehavior.Strict);
        retention.SetupGet(service => service.Ready).Returns(true);
        retention.Setup(service => service.ReadSettingsAsync(null, CancellationToken.None))
            .ThrowsAsync(new InvalidDataException("private retention path"));
        ConfigureSiloUi(context, retention: retention.Object);
        var service = context.Services.GetRequiredService<SiloOperatorUiService>();

        var result = await service.ReadRetentionAsync(null, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unavailable, result.Kind);
        Assert.AreEqual("Silo evidence is temporarily unavailable.", result.Message);
    }

    [TestMethod]
    [DataRow("manifest", "day", "Capture profile variants cannot use the 'manifest' role.")]
    [DataRow("MaNiFeSt", "day", "Capture profile variants cannot use the 'manifest' role.")]
    [DataRow("raw", "rain", "Each supported sky condition can select only one capture profile.")]
    public async Task SiloOperatorUiService_SavingInvalidCaptureProfileSurfacesDiagnostic(
        string role, string skyCondition, string message)
    {
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("hvo-silo-ui-policy-");
        try
        {
            using var services = SiloInfrastructureFixture.OpenStore(root.FullName);
            await services.GetRequiredService<RawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            using var context = new BunitContext();
            ConfigureSiloUi(context, retention: services.GetRequiredService<ICameraAgentSiloRetention>());
            var service = context.Services.GetRequiredService<SiloOperatorUiService>();
            var policy = new CameraAgentSiloRetentionPolicy(false, [],
                [new("day", [new(role, TimeSpan.Zero)], SkyConditions: [skyCondition])]);

            var result = await service.SetPolicyAsync(policy, token).ConfigureAwait(false);

            Assert.AreEqual(OperatorUiResultKind.Invalid, result.Kind);
            StringAssert.StartsWith(result.Message, message, StringComparison.Ordinal);
            var saved = await service.ReadRetentionAsync(null, token).ConfigureAwait(false);
            Assert.AreEqual(OperatorUiResultKind.Success, saved.Kind);
            Assert.IsTrue(saved.Value!.Policy.ExpiryHeld);
            Assert.IsNull(saved.Value.Policy.CaptureProfiles);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void StoragePanelFormatsStagingFileLimitInvariantly()
    {
        var savedCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            using var context = new BunitContext();
            var operations = new Mock<ICameraAgentSiloOperations>(MockBehavior.Strict);
            operations.Setup(service => service.ReadStatus()).Returns(new CameraAgentSiloOperationsStatus(
                "local-only", "silo-ready", true, "silo-ready", null, 0, 0, 1024, 1234, 0, 1024,
                "idle", null, new("disabled", null), []));
            ConfigureSiloUi(context, operations: operations.Object);

            var panel = context.Render<SiloStorageStatus>();

            panel.WaitForAssertion(() =>
                StringAssert.Contains(panel.Find(".silo-status").TextContent, "1,234 file limit", StringComparison.Ordinal));
        }
        finally
        {
            CultureInfo.CurrentCulture = savedCulture;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void StoragePanelShowsExactThresholdBytesInTooltips(bool hasStateThreshold)
    {
        using var context = new BunitContext();
        var capacity = new CameraAgentSiloCapacity(64 << 20, 32 << 20, 1024, 32 << 20, 1024, 0, 0, 0, 0, 0, 0, 0)
        {
            PressureReclamationThresholdBytes = 7169,
            AdmissionHoldFloorBytes = 2051,
            AdmissionReleaseFloorBytes = 4098,
            StateAdmissionHoldFloorBytes = hasStateThreshold ? 3076 : null
        };
        var operations = new Mock<ICameraAgentSiloOperations>();
        operations.Setup(service => service.ReadStatus()).Returns(new CameraAgentSiloOperationsStatus(
            "local-only", "silo-ready", true, "accepting", capacity, 0, 0, 1024, 32, 0, 1024,
            "idle", null, new("disabled", null), []));
        ConfigureSiloUi(context, operations: operations.Object);

        var panel = context.Render<SiloStorageStatus>();

        panel.WaitForAssertion(() =>
        {
            var rows = panel.FindAll(".silo-capacity > div")
                .ToDictionary(row => row.QuerySelector("dt")!.TextContent, StringComparer.Ordinal);
            var pressure = rows["Pressure reclamation"].QuerySelector("span")!;
            var floors = rows["Admission hold / release floors"].QuerySelectorAll("span");
            var stateFloor = rows["State admission hold floor"].QuerySelector("dd")!;
            Assert.AreEqual("7.0 KiB", pressure.TextContent);
            Assert.AreEqual("7,169 B", pressure.GetAttribute("title"));
            Assert.AreEqual("2.0 KiB", floors[0].TextContent);
            Assert.AreEqual("2,051 B", floors[0].GetAttribute("title"));
            Assert.AreEqual("4.0 KiB", floors[1].TextContent);
            Assert.AreEqual("4,098 B", floors[1].GetAttribute("title"));
            Assert.AreEqual(hasStateThreshold ? "3.0 KiB" : "Unavailable", stateFloor.TextContent);
            Assert.AreEqual(hasStateThreshold ? "3,076 B" : null, stateFloor.GetAttribute("title"));
        });
    }

    [TestMethod]
    public void StoragePanelShowsActiveCaptureProfileAndRefreshesProjection()
    {
        using var context = new BunitContext();
        var now = new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero);
        var operations = new Mock<ICameraAgentSiloOperations>();
        operations.Setup(service => service.ReadStatus()).Returns(new CameraAgentSiloOperationsStatus(
            "local-only", "silo-ready", true, "silo-ready", null, 0, 0, 1024, 32, 0, 1024,
            "idle", null, new("disabled", null), []));
        var retention = new Mock<ICameraAgentSiloRetention>(MockBehavior.Strict);
        retention.SetupGet(service => service.Ready).Returns(true);
        retention.SetupSequence(service => service.ReadStorageForecastAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CameraAgentSiloStorageForecast("night-events", now, 2048, TimeSpan.FromHours(24)))
            .ThrowsAsync(new InvalidDataException("private error"));
        ConfigureSiloUi(context, operations.Object, retention.Object);

        var panel = context.Render<SiloStorageStatus>(p => p.Add(component => component.RefreshUtc, now));
        panel.WaitForAssertion(() =>
        {
            StringAssert.Contains(panel.Markup, "night-events", StringComparison.Ordinal);
            StringAssert.Contains(panel.Markup, "/day", StringComparison.Ordinal);
            StringAssert.Contains(panel.Markup, "24 hours", StringComparison.Ordinal);
        });

        panel.Render(p => p.Add(component => component.RefreshUtc, now.AddMinutes(1)));
        panel.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("night-events", panel.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("private error", panel.Markup, StringComparison.Ordinal);
            StringAssert.Contains(panel.Markup, "Unavailable", StringComparison.Ordinal);
        });
    }

    [TestMethod]
    [DataRow(null, "Awaiting at least one hour of publication history")]
    [DataRow(0L, "0 B/day")]
    [DataRow(1024L, "1.0 KiB/day")]
    public void StoragePanelReportsForecastIndependentlyOfRecentRawCapture(long? dailyBytes, string expected)
    {
        using var context = new BunitContext();
        var operations = new Mock<ICameraAgentSiloOperations>();
        operations.Setup(service => service.ReadStatus()).Returns(new CameraAgentSiloOperationsStatus(
            "local-only", "silo-ready", true, "silo-ready", null, 0, 0, 1024, 32, 0, 1024,
            "idle", null, new("disabled", null), []));
        var retention = new Mock<ICameraAgentSiloRetention>();
        retention.SetupGet(service => service.Ready).Returns(true);
        var period = dailyBytes.HasValue ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(30);
        retention.Setup(service => service.ReadStorageForecastAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CameraAgentSiloStorageForecast(null, null, dailyBytes, period));
        ConfigureSiloUi(context, operations.Object, retention.Object);

        var panel = context.Render<SiloStorageStatus>();

        panel.WaitForAssertion(() =>
        {
            var facts = panel.Find(".silo-status").TextContent;
            StringAssert.Contains(facts, "Awaiting a recent durable raw capture", StringComparison.Ordinal);
            StringAssert.Contains(facts, expected, StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public void StoragePanelIgnoresOlderForecastWithTheSameRefreshTime()
    {
        using var context = new BunitContext();
        var now = new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero);
        var operations = new Mock<ICameraAgentSiloOperations>();
        operations.Setup(service => service.ReadStatus()).Returns(new CameraAgentSiloOperationsStatus(
            "local-only", "silo-ready", true, "silo-ready", null, 0, 0, 1024, 32, 0, 1024,
            "idle", null, new("disabled", null), []));
        var older = new TaskCompletionSource<CameraAgentSiloStorageForecast>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retention = new Mock<ICameraAgentSiloRetention>();
        retention.SetupGet(service => service.Ready).Returns(true);
        retention.SetupSequence(service => service.ReadStorageForecastAsync(It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<CameraAgentSiloStorageForecast>(older.Task))
            .ReturnsAsync(new CameraAgentSiloStorageForecast("new-profile", now, 1024, TimeSpan.FromHours(24)));
        ConfigureSiloUi(context, operations.Object, retention.Object);

        var panel = context.Render<SiloStorageStatus>(p => p.Add(component => component.RefreshUtc, now));
        retention.Verify(service => service.ReadStorageForecastAsync(It.IsAny<CancellationToken>()), Times.Once);
        panel.Render(p => p.Add(component => component.RefreshUtc, now));
        panel.WaitForAssertion(() => StringAssert.Contains(panel.Markup, "new-profile", StringComparison.Ordinal));

        var renders = panel.RenderCount;
        older.SetResult(new("old-profile", now, 2048, TimeSpan.FromHours(24)));
        panel.WaitForAssertion(() =>
        {
            Assert.IsGreaterThan(renders, panel.RenderCount);
            StringAssert.Contains(panel.Markup, "new-profile", StringComparison.Ordinal);
            Assert.DoesNotContain("old-profile", panel.Markup, StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public async Task RestoreProgressAfterDisposalCompletesWithoutRendering()
    {
        using var context = new BunitContext();
        var request = new CameraAgentSiloRestoreRequest(new(CaptureId: Guid.NewGuid()));
        var plan = new CameraAgentSiloRestorePlan(new("binding", "selection", 1, 1, 0, "", "", null, null), null,
            [], [Raw("transfer-ready", "local")], 8, "available", "selection", "availability");
        var restore = new Mock<ICameraAgentSiloRestore>(MockBehavior.Strict);
        restore.Setup(service => service.PlanAsync(request, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        Func<CameraAgentSiloRestoreProgress, ValueTask>? callback = null;
        restore.Setup(service => service.ExecuteAsync(It.IsAny<CameraAgentSiloRestoreBatch>(),
                It.IsAny<Func<CameraAgentSiloRestoreProgress, ValueTask>>(), It.IsAny<CancellationToken>()))
            .Returns(async (CameraAgentSiloRestoreBatch _, Func<CameraAgentSiloRestoreProgress, ValueTask> progress, CancellationToken _) =>
            {
                callback = progress;
                await progress(new(1, 2, 8)).ConfigureAwait(false);
                throw new InvalidDataException("private retention path");
            });
        ConfigureSiloUi(context, restore: restore.Object);
        var panel = context.Render<SiloRestorePanel>(parameters => parameters.Add(p => p.CaptureId, request.Selection.CaptureId!.Value));
        await panel.Find("button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        await panel.FindAll("button").Single(button => button.TextContent == "Restore this page")
            .ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        panel.WaitForAssertion(() =>
        {
            Assert.AreEqual("1", panel.Find("progress").GetAttribute("value"));
            Assert.AreEqual("Silo evidence is temporarily unavailable.", panel.Find("p[role='status']").TextContent);
        });

        await panel.Instance.DisposeAsync().ConfigureAwait(false);
        using var releaseDispatcher = new ManualResetEventSlim();
        var dispatcherEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.CancellationToken;
        var busyDispatcher = Task.Run(() => panel.InvokeAsync(() =>
        {
            dispatcherEntered.SetResult();
            releaseDispatcher.Wait(token);
        }), token);
        ValueTask lateProgress;
        try
        {
            await dispatcherEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            lateProgress = callback!(new(2, 2, 16));
            Assert.IsTrue(lateProgress.IsCompletedSuccessfully);
        }
        finally
        {
            releaseDispatcher.Set();
            await busyDispatcher.ConfigureAwait(false);
        }
        await lateProgress.ConfigureAwait(false);
    }

    [TestMethod]
    public void SelectedExactViewKeepsBothIdentifiersAndDistinguishesRawAvailability()
    {
        using var context = new BunitContext();
        var capture = Guid.NewGuid();
        const string baseId = "base-123";
        const string revision = "revision-456";
        var request = new CameraAgentSiloRestoreRequest(new(BaseId: baseId, RevisionId: revision));
        var plan = new CameraAgentSiloRestorePlan(new("binding", "selection", 1, 1, 0, "", "", null, null), null,
            [new(baseId, revision, "centered-view", "available")],
            [Raw("transfer-ready", "local"), Raw("transfer-ready", "archive"), Raw("temporarily-unavailable", "archive"),
             Raw("policy-expired", null), Raw("missing", null)], 16, "available", "selection", "availability");
        var restore = new Mock<ICameraAgentSiloRestore>(MockBehavior.Strict);
        restore.Setup(service => service.PlanAsync(request, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        ConfigureSiloUi(context, restore: restore.Object);

        var panel = context.Render<SiloRestorePanel>(parameters => parameters.Add(p => p.CaptureId, capture)
            .Add(p => p.BaseId, baseId).Add(p => p.RevisionId, revision));
        panel.FindAll("button").Single(button => button.TextContent == "Inspect selected exact view").Click();
        panel.WaitForAssertion(() =>
        {
            Assert.AreEqual($"/gallery/{capture:D}?base={baseId}&revision={revision}", panel.Find("a").GetAttribute("href"));
            CollectionAssert.AreEqual(AvailabilityLabels,
                panel.FindAll("tbody td:nth-child(3)").Select(static cell => cell.TextContent.Trim()).ToArray());
        });
    }

    private static CameraAgentSiloRestoreObject Raw(string state, string? tier) =>
        new([new("member", Guid.NewGuid().ToString("D"), "raw-revision", "checksum", "raw", true)], 8, state,
            tier is null ? null : new("fixture", "bucket", "key", "version", tier, "copy"));

    private static void ConfigureSiloUi(BunitContext context, ICameraAgentSiloOperations? operations = null,
        ICameraAgentSiloRetention? retention = null, ICameraAgentSiloRestore? restore = null, bool canMutate = true)
    {
        var auth = context.AddAuthorization();
        auth.SetAuthorized("owner");
        auth.SetPolicies(canMutate
            ? [CameraAgentAuthorizationPolicyNames.OperationsReadV1, CameraAgentAuthorizationPolicyNames.OperationsMutateV1]
            : [CameraAgentAuthorizationPolicyNames.OperationsReadV1]);
        context.Services.AddScoped(services => new SiloOperatorUiService(
            services.GetRequiredService<AuthenticationStateProvider>(), services.GetRequiredService<IAuthorizationService>(),
            operations ?? Mock.Of<ICameraAgentSiloOperations>(), retention ?? Mock.Of<ICameraAgentSiloRetention>(),
            restore ?? Mock.Of<ICameraAgentSiloRestore>()));
    }
}
