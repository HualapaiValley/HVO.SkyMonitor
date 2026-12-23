using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SoftwarePageTests
{
    [TestMethod]
    public void SoftwareShowsBothIndependentlySelectedCatalogsAndAttribution()
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var software = TestSystemUiService.Software();
        service.SoftwareHandler = _ => ValueTask.FromResult(OperatorUiResult<SystemSoftwareView>.Success(software with
        {
            DeepSkyCatalog = new("openngc-production", "v20260501", "Production", "openngc-v20260501-p6-s5-r1", 4, "5", "6", 13371, 7086080, new string('a', 64))
        }));
        var cut = context.Render<SoftwarePage>();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".software-packages tbody tr")));
        var row = cut.Find("[data-deep-sky-catalog='openngc-production']");
        StringAssert.Contains(row.TextContent, "Selected independently", StringComparison.Ordinal);
        StringAssert.Contains(row.TextContent, "13,371 deep-sky objects", StringComparison.Ordinal);
        StringAssert.Contains(row.TextContent, "CC BY-SA 4.0", StringComparison.Ordinal);
        StringAssert.Contains(row.TextContent, "Mattia Verga", StringComparison.Ordinal);
        Assert.AreEqual("118,218", Fact(cut, "software-catalog-heading", "Star rows"));
    }

    [TestMethod]
    public void Software_ShowsTheRunningVersionAndTheSelectedCatalog()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);

        var cut = context.Render<SoftwarePage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("1.4.2", Fact(cut, "software-agent-heading", "Version"));
            Assert.AreEqual("0123456789ab", Fact(cut, "software-agent-heading", "Source revision"));
            Assert.AreEqual(".NET 10.0.0 / linux-x64", Fact(cut, "software-agent-heading", "Runtime"));
            Assert.AreEqual("2h 5m", Fact(cut, "software-agent-heading", "Uptime"));
            Assert.AreEqual("23 Jul 2026 10:00:00 +00:00 (UTC (site time zone unavailable))", Fact(cut, "software-agent-heading", "Started"));
            Assert.AreEqual("2026.07.1 / official", Fact(cut, "software-catalog-heading", "Package"));
            Assert.AreEqual("118,218", Fact(cut, "software-catalog-heading", "Star rows"));
            Assert.AreEqual("celestial-v2 (manifest 3)", Fact(cut, "software-catalog-heading", "Schema"));
            Assert.AreEqual("50.0 MiB", Fact(cut, "software-catalog-heading", "Database size"));
            var checksum = cut.Find("section[aria-labelledby='software-catalog-heading'] code");
            Assert.AreEqual("sha256:01234567…89ABCDEF", checksum.TextContent);
            Assert.AreEqual("sha256:" + TestSystemUiService.Software().Catalog.DatabaseSha256, checksum.GetAttribute("title"));
            StringAssert.Contains(cut.Find(".ops-status-rail").TextContent, "hyg-v41-openngc", StringComparison.Ordinal);
            Assert.HasCount(1, cut.FindAll(".software-packages tbody tr"));
            Assert.IsEmpty(cut.FindAll("[role='alert']"));
        });
    }

    [TestMethod]
    public void MissingRevisionAndFixturePackage_ReadPlainly()
    {
        using var context = OperatorUiTestData.CreateContext();
        var system = Configure(context);
        system.SoftwareHandler = _ => ValueTask.FromResult(OperatorUiResult<SystemSoftwareView>.Success(
            TestSystemUiService.Software(revision: null, packageKind: "Fixture")));

        var cut = context.Render<SoftwarePage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Not recorded", Fact(cut, "software-agent-heading", "Source revision"));
            Assert.AreEqual("2026.07.1 / test fixture", Fact(cut, "software-catalog-heading", "Package"));
        });
    }

    [TestMethod]
    public void UnboundedActions_AreDisabledWithTheReason()
    {
        using var context = OperatorUiTestData.CreateContext();
        Configure(context);

        var cut = context.Render<SoftwarePage>();

        string[] reasonIds = ["software-availability-unavailable", "software-verify-unavailable"];
        cut.WaitForAssertion(() =>
        {
            foreach (var id in reasonIds)
            {
                var button = cut.Find($"button[aria-describedby='{id}']");
                Assert.IsTrue(button.HasAttribute("disabled"));
                Assert.AreEqual(cut.Find($"#{id}").TextContent, button.GetAttribute("title"));
            }
            StringAssert.Contains(cut.Find("#software-availability-unavailable").TextContent, "never contacts a package source", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find("#software-verify-unavailable").TextContent, "verified every time CameraAgent starts", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".ops-page-actions button:not([disabled])"));
        });
    }

    [TestMethod]
    public void OrbitalSnapshot_FeedsTheRailAndReplacesTheNoSourceText()
    {
        using var context = OperatorUiTestData.CreateContext();
        var (_, orbital) = ConfigureWithOrbital(context);

        var cut = context.Render<SoftwarePage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Fresh", cut.Find("#software-orbital-state").TextContent);
            Assert.AreEqual("Newest elements 6h 0m old", cut.Find("#software-orbital-detail").TextContent);
            Assert.AreEqual("Fresh", cut.Find("#orbital-state").TextContent);
            Assert.AreEqual("12,345 records / 12,340 objects", cut.Find("#orbital-counts").TextContent);
            var boundary = cut.FindAll(".software-boundary tbody tr")
                .Single(row => row.QuerySelector("strong")!.TextContent == "Orbital refresh / resume");
            StringAssert.Contains(boundary.TextContent, "This page / Automations / API", StringComparison.Ordinal);
            Assert.IsFalse(cut.Markup.Contains("no orbital source", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(cut.Markup.Contains("No orbital source", StringComparison.Ordinal));
        });
        Assert.AreEqual(1, orbital.Reads, "The page reads the orbital status once, through the panel.");
    }

    [TestMethod]
    public void OrbitalReload_UpdatesTheRail()
    {
        using var context = OperatorUiTestData.CreateContext();
        var (_, orbital) = ConfigureWithOrbital(context);
        var cut = context.Render<SoftwarePage>();
        cut.WaitForAssertion(() => Assert.AreEqual("Fresh", cut.Find("#software-orbital-state").TextContent));
        var halted = TestOrbitalUiService.Status() with
        {
            ProviderHalt = new OrbitalProviderHalt(TestOrbitalUiService.Now.AddHours(-1), 429, "orbital.provider-http-429"),
            Reason = OrbitalElementsOperations.ProviderHaltedReasonCode,
            RecoveryAction = OrbitalRefreshRecoveryAction.ResumeProvider,
        };
        orbital.GetHandler = _ => ValueTask.FromResult(OperatorUiResult<OrbitalDataStatusView>.Success(
            TestOrbitalUiService.View(halted, health: OrbitalElementsHealthState.Degraded)));

        cut.Find("#orbital-reload").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Halted", cut.Find("#software-orbital-state").TextContent);
            Assert.AreEqual("Provider halted: HTTP 429", cut.Find("#software-orbital-detail").TextContent);
        });
    }

    [TestMethod]
    public void OrbitalReadFailure_LeavesTheSoftwareFactsAndSaysUnavailable()
    {
        using var context = OperatorUiTestData.CreateContext();
        var (_, orbital) = ConfigureWithOrbital(context);
        orbital.GetHandler = _ => ValueTask.FromResult(OperatorUiResult<OrbitalDataStatusView>.Failure(
            OperatorUiResultKind.Unavailable, "Orbital data status is unavailable."));

        var cut = context.Render<SoftwarePage>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Unavailable", cut.Find("#software-orbital-state").TextContent);
            Assert.AreEqual("Status could not be read", cut.Find("#software-orbital-detail").TextContent);
            Assert.AreEqual("1.4.2", Fact(cut, "software-agent-heading", "Version"));
            Assert.IsNotNull(cut.Find("#orbital-error"));
        });
    }

    [TestMethod]
    public void OrbitalRail_SummarizesEachState()
    {
        var now = TestOrbitalUiService.Now;
        var status = TestOrbitalUiService.Status();
        Assert.AreEqual(("Reading", "Reading the orbital status"), SoftwarePage.OrbitalRail(null, read: false));
        Assert.AreEqual(("Unavailable", "Status could not be read"), SoftwarePage.OrbitalRail(null, read: true));
        Assert.AreEqual(("Fresh", "Newest elements 6h 0m old"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(), read: true));
        Assert.AreEqual(("Stale", "Newest elements 3d 0h old"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            manifest: TestOrbitalUiService.Manifest(TimeSpan.FromHours(72), TimeSpan.FromHours(90))), read: true));
        Assert.AreEqual(("Refresh overdue", "Last retrieval 20h 0m ago"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { LastRetrievalSuccessUtc = now.AddHours(-20), LastActivationUtc = now.AddHours(-20) }), read: true));
        Assert.AreEqual(("No data", "No orbital data installed"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { CurrentManifestSha256 = null, CurrentPayloadSha256 = null }), read: true));
        Assert.AreEqual(("Disabled", "Refresh off; newest elements 6h 0m old"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { Enabled = false, RecoveryAction = OrbitalRefreshRecoveryAction.Configure }), read: true));
        Assert.AreEqual(("Stale", "Element age unknown; treated as stale"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            withManifest: false, manifestUnavailableReason: OrbitalElementsAvailability.IntegrityFailureReasonCode), read: true));
        Assert.AreEqual(("Refresh overdue", "No successful retrieval recorded"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { LastRetrievalSuccessUtc = null, LastActivationUtc = now.AddMinutes(-5) }), read: true));
        Assert.AreEqual(("Halted", "Provider halted: HTTP 403"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { ProviderHalt = new OrbitalProviderHalt(now.AddHours(-1), 403, "orbital.provider-http-403") }), read: true));
        Assert.AreEqual(("Quarantined", "Last download quarantined"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { RecoveryAction = OrbitalRefreshRecoveryAction.InspectQuarantine }), read: true));
        Assert.AreEqual(("Needs repair", "Orbital storage needs attention"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            status with { RecoveryAction = OrbitalRefreshRecoveryAction.RepairStorage }), read: true));
        Assert.AreEqual(("Unavailable", "Orbital store unavailable"), SoftwarePage.OrbitalRail(TestOrbitalUiService.View(
            health: OrbitalElementsHealthState.Unhealthy, healthReason: "orbital.store-unavailable"), read: true));
    }

    [TestMethod]
    [DataRow(OrbitalOperatorText.ProviderOutcomeUnknownReasonCode)]
    [DataRow(OrbitalOperatorText.InvalidHttpStatusReasonCode)]
    public void OrbitalRail_HaltWithoutAValidStatus_SaysSoInsteadOfANumber(string haltReasonCode)
    {
        var status = TestOrbitalUiService.Status() with
        {
            ProviderHalt = new OrbitalProviderHalt(TestOrbitalUiService.Now.AddHours(-1), null, haltReasonCode + ": no valid HTTP status recorded"),
            Reason = OrbitalElementsOperations.ProviderHaltedReasonCode,
            RecoveryAction = OrbitalRefreshRecoveryAction.ResumeProvider,
        };

        var (state, detail) = SoftwarePage.OrbitalRail(TestOrbitalUiService.View(status), read: true);

        Assert.AreEqual("Halted", state);
        Assert.AreEqual("Provider halted: No valid HTTP status recorded", detail);
        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(detail, @"HTTP\s*\d"), detail);
    }

    [TestMethod]
    public void ReadFailure_ShowsAnAlertWithoutAnyFacts()
    {
        using var context = OperatorUiTestData.CreateContext();
        var system = Configure(context);
        system.SoftwareHandler = _ => ValueTask.FromResult(OperatorUiResult<SystemSoftwareView>.Failure(
            OperatorUiResultKind.Unavailable, "The catalog snapshot was not validated."));

        var cut = context.Render<SoftwarePage>();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[role='alert']").TextContent;
            StringAssert.Contains(alert, "Software inventory unavailable.", StringComparison.Ordinal);
            StringAssert.Contains(alert, "The catalog snapshot was not validated.", StringComparison.Ordinal);
            Assert.IsEmpty(cut.FindAll(".ops-facts"));
        });
    }

    [TestMethod]
    public void Unauthorized_NavigatesToAccessDenied()
    {
        using var context = OperatorUiTestData.CreateContext();
        var system = Configure(context);
        system.SoftwareHandler = _ => ValueTask.FromResult(OperatorUiResult<SystemSoftwareView>.Failure(
            OperatorUiResultKind.Unauthorized, "Denied."));

        var cut = context.Render<SoftwarePage>();

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        Assert.IsTrue(navigation.Uri.EndsWith("/Account/AccessDenied", StringComparison.Ordinal));
        Assert.IsEmpty(cut.FindAll(".ops-facts"));
    }

    [TestMethod]
    [DataRow("0123456789abcdef0123456789abcdef", "sha256:01234567…89abcdef")]
    [DataRow("0123456789abcdef0123", "sha256:0123456789abcdef0123")]
    public void ShortChecksum_KeepsBothEnds(string sha256, string expected)
        => Assert.AreEqual(expected, SoftwarePage.ShortChecksum(sha256));

    [TestMethod]
    [DataRow("Production", "official")]
    [DataRow("Fixture", "test fixture")]
    [DataRow("Candidate", "Candidate")]
    public void PackageKindText_ReadsThePackageKind(string kind, string expected)
        => Assert.AreEqual(expected, SoftwarePage.PackageKindText(kind));

    private static TestSystemUiService Configure(BunitContext context) => ConfigureWithOrbital(context).System;

    private static (TestSystemUiService System, TestOrbitalUiService Orbital) ConfigureWithOrbital(BunitContext context)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.ComponentFactories.AddStub<MeteorShowerSnapshotPanel>();
        context.ComponentFactories.AddStub<SmallBodySnapshotPanel>();
        var system = new TestSystemUiService();
        var orbital = new TestOrbitalUiService();
        context.Services.AddSingleton<ICameraAgentSystemUiService>(system);
        context.Services.AddSingleton<ICameraAgentOrbitalUiService>(orbital);
        return (system, orbital);
    }

    private static string Fact(IRenderedComponent<SoftwarePage> cut, string headingId, string term)
        => cut.FindAll($"section[aria-labelledby='{headingId}'] .ops-facts > div")
            .Single(fact => fact.QuerySelector("dt")!.TextContent == term)
            .QuerySelector("dd")!.TextContent;
}
