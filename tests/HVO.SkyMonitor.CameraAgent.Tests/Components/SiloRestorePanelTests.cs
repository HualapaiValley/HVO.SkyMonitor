using Bunit;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SiloRestorePanelTests
{
    private static readonly string[] AvailabilityLabels = ["Local", "Archived", "Temporarily unavailable", "Expired by policy", "Missing"];

    [TestMethod]
    public void SelectedExactViewKeepsBothIdentifiersAndDistinguishesRawAvailability()
    {
        using var context = new BunitContext();
        var auth = context.AddAuthorization();
        auth.SetAuthorized("owner");
        auth.SetPolicies(CameraAgentAuthorizationPolicyNames.OperationsReadV1);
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
        context.Services.AddScoped(services => new SiloOperatorUiService(
            services.GetRequiredService<AuthenticationStateProvider>(), services.GetRequiredService<IAuthorizationService>(),
            Mock.Of<ICameraAgentSiloOperations>(), Mock.Of<ICameraAgentSiloRetention>(), restore.Object));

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
}
