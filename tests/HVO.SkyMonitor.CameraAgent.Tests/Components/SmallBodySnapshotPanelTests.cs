using System.Security.Claims;
using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SmallBodySnapshotPanelTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task VerifiedCatalogShowsHaltAndQuarantineAndOwnerCanResumeThenQueueRefresh(bool canMutate)
    {
        using var directory = new TempDirectory();
        using var snapshots = new SmallBodySnapshotStore(directory.Root);
        var active = await ImportAsync(snapshots, version: 2).ConfigureAwait(false);
        var clock = new Clock(Start.AddMinutes(1));
        var nextPermitted = Start.AddHours(6);
        var quarantineHash = new string('A', 64);
        var journal = new SmallBodyRefreshJournal(directory.Root);
        journal.Save(new()
        {
            Outcome = SmallBodyRefreshOutcome.Halted,
            LastAttemptUtc = Start,
            NextPermittedUtc = nextPermitted,
            Halt = new(Start, 403, "HttpFailure"),
            Quarantine = new(Start, quarantineHash, "MalformedResponse")
        });
        using var refresh = new SmallBodyRefreshService(snapshots, journal,
            new ScriptClient((_, _, _) => throw new AssertFailedException("The panel must use queued refresh.")),
            new Locations(Site()), Options.Create(EnabledOptions(AsteroidTarget, CometTarget)), clock);
        await refresh.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var definition = new LocalAutomationDefinition(SmallBodyRefreshService.DefinitionId, "Small-body ephemeris refresh", true,
            LocalAutomationTaskKind.SmallBodyEphemerisRefresh, SmallBodyRefreshService.TaskTarget, LocalAutomationTriggerKind.Periodic,
            86_400, Start.AddDays(-1));
        var automationView = LocalAutomationOperatorState.Empty with
        {
            Definitions = [new(definition, 1, LocalAutomationContract.ComputeRevisionSha256(definition),
                Start, "owner", null, Start.AddMinutes(2), null, null, [])]
        };
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        store.Setup(x => x.GetStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(automationView);
        var occurrences = store.As<ILocalAutomationOccurrenceStore>();
        occurrences.Setup(x => x.FindRunNowReplayAsync(It.IsAny<LocalAutomationRunNowRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((LocalAutomationCommandResult?)null);
        occurrences.Setup(x => x.RunNowAsync(It.IsAny<LocalAutomationRunNowRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LocalAutomationCommandResult(LocalAutomationCommandStatus.Applied, null, null, automationView));

        using var context = OperatorUiTestData.CreateContext(canMutate);
        context.Services.AddSingleton<AuthenticationStateProvider>(new OwnerAuthentication());
        context.Services.AddSingleton<TimeProvider>(clock);
        context.Services.AddSingleton(new SmallBodyOperations(refresh, store.Object, Options.Create(new CameraAgentHostOptions()),
            clock, NullLogger<SmallBodyOperations>.Instance));
        var panel = context.Render<SmallBodySnapshotPanel>();

        Assert.Contains(active.Manifest.ManifestSha256, panel.Markup, StringComparison.Ordinal);
        Assert.Contains(active.Manifest.NormalizedPayloadSha256, panel.Markup, StringComparison.Ordinal);
        Assert.Contains("Matches active site", panel.Markup, StringComparison.Ordinal);
        Assert.Contains("Carried forward", panel.Markup, StringComparison.Ordinal);
        Assert.Contains("Provider refresh halted", panel.Markup, StringComparison.Ordinal);
        Assert.Contains(quarantineHash, panel.Markup, StringComparison.Ordinal);
        var scheduleLinks = panel.FindAll("a[href='/operations/automations?setup=small-bodies']");
        Assert.HasCount(canMutate ? 1 : 0, scheduleLinks);
        Assert.HasCount(canMutate ? 1 : 0, panel.FindAll("#small-body-watchlist"));
        if (!canMutate)
        {
            Assert.IsEmpty(panel.FindAll(".small-body-controls button"));
            return;
        }
        Assert.AreEqual("Manage the small-body refresh schedule", scheduleLinks[0].TextContent);
        Assert.IsTrue(Button("Refresh now").HasAttribute("disabled"));
        await Button("Resume provider refresh").ClickAsync().ConfigureAwait(false);
        Assert.Contains("Provider refresh resumed", panel.Markup, StringComparison.Ordinal);
        Assert.IsNull(journal.Read().Halt);
        Assert.AreEqual(nextPermitted, journal.Read().NextPermittedUtc);
        Assert.IsTrue(Button("Refresh now").HasAttribute("disabled"));

        clock.Now = nextPermitted;
        await Button("Reload status").ClickAsync().ConfigureAwait(false);
        Assert.IsFalse(Button("Refresh now").HasAttribute("disabled"));
        await Button("Refresh now").ClickAsync().ConfigureAwait(false);
        Assert.Contains("Refresh queued in Local Automations", panel.Markup, StringComparison.Ordinal);
        occurrences.Verify(x => x.RunNowAsync(It.Is<LocalAutomationRunNowRequest>(request =>
            request.DefinitionId == SmallBodyRefreshService.DefinitionId && request.Actor == "owner" &&
            request.IdempotencyKey.Length == 32), It.IsAny<CancellationToken>()), Times.Once);

        await panel.Find("textarea").ChangeAsync(new ChangeEventArgs { Value = "not-an-spk" }).ConfigureAwait(false);
        await Button("Save watchlist").ClickAsync().ConfigureAwait(false);
        Assert.Contains("Use up to 32 distinct JPL SPK IDs", panel.Markup, StringComparison.Ordinal);
        Assert.HasCount(2, refresh.GetWatchlist().Targets);

        AngleSharp.Dom.IElement Button(string label) =>
            panel.FindAll("button").Single(button => button.TextContent.Trim() == label);
    }

    private sealed class OwnerAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "owner"),
                    new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)],
                IdentityConstants.ApplicationScheme);
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }
}
