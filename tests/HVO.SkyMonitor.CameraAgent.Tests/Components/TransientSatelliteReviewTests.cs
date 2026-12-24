using System.Security.Claims;
using Bunit;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Tests.Transients;
using HVO.SkyMonitor.Common.Security;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class TransientSatelliteReviewTests
{
    internal static void ConfigureAbsentReview(BunitContext context)
    {
        var review = new Mock<ICausalSatelliteReviewService>();
        review.Setup(r => r.HistoryAsync(It.IsAny<Guid>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CausalReviewPage<CausalReviewSummary>("Absent", null, [], null, false));
        ConfigureReview(context, review.Object);
    }

    internal static void ConfigureReview(BunitContext context, ICausalSatelliteReviewService review, bool canWrite = true)
    {
        var auth = context.AddAuthorization();
        auth.SetAuthorized("owner");
        auth.SetPolicies(canWrite ? [CameraAgentAuthorizationPolicyNames.OperationsReadV1, CameraAgentAuthorizationPolicyNames.OperationsMutateV1]
            : [CameraAgentAuthorizationPolicyNames.OperationsReadV1]);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "review-owner"),
            new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)], IdentityConstants.ApplicationScheme));
        var provider = new Mock<AuthenticationStateProvider>();
        provider.Setup(p => p.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(user));
        context.Services.AddSingleton(provider.Object);
        context.Services.AddSingleton(review);
    }

    [TestMethod]
    public async Task RankedAmbiguityAndIndependentLayersUseOnlyTheExactExposure()
    {
        using var scenario = new CausalReviewScenario();
        var sha = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        var id = scenario.Candidate.CandidateId;
        var detail = await scenario.Service.DetailAsync(id, sha, default).ConfigureAwait(false);
        var mock = new Mock<ICausalSatelliteReviewService>();
        mock.Setup(s => s.HistoryAsync(id, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new CausalReviewPage<CausalReviewSummary>("Available", null, [detail.Summary], null, true));
        mock.Setup(s => s.DetailAsync(id, sha, It.IsAny<CancellationToken>())).ReturnsAsync(detail with
        { Geometry = detail.Geometry with { PredictedUnavailable = null, Predicted = [new(detail.Tracks[0].TrackSha256, [new PixelPoint(2, 3), new PixelPoint(5, 7)])] } });
        mock.Setup(s => s.CorrectionsAsync(id, sha, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new CausalReviewPage<CausalSatelliteCorrectionV1>("Available", null, [], null, true));
        using var context = new BunitContext();
        ConfigureReview(context, mock.Object);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, id).Add(c => c.Preview,
            new CausalSatellitePreview(Guid.NewGuid(), detail.Capture.RawArtifactId, detail.Capture.RawSha256, new Uri("/wrong", UriKind.Relative))));
        Assert.AreEqual(2, cut.FindAll(".hypotheses li").Count);
        StringAssert.Contains(cut.Markup, "Ambiguous", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "500", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "Availability unknown", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "pinned measured fit", StringComparison.Ordinal);
        Assert.IsEmpty(cut.FindAll("svg image, svg polyline"));
        await cut.FindAll(".layers input")[0].ChangeAsync(new ChangeEventArgs { Value = true }).ConfigureAwait(false);
        Assert.HasCount(1, cut.FindAll("polyline.measured"));
        Assert.IsEmpty(cut.FindAll("polyline.predicted"));
        await cut.FindAll(".layers input")[1].ChangeAsync(new ChangeEventArgs { Value = true }).ConfigureAwait(false);
        Assert.HasCount(2, cut.FindAll("polyline"));
        await cut.FindAll(".layers input")[0].ChangeAsync(new ChangeEventArgs { Value = false }).ConfigureAwait(false);
        Assert.HasCount(1, cut.FindAll("polyline.predicted"));
        Assert.IsEmpty(cut.FindAll("polyline.measured"));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task UnavailableGeometryAndWritesStayDisabledWhileHistoryRemainsReadable(bool enabled, bool writePolicy)
    {
        using var scenario = new CausalReviewScenario();
        await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        using var context = new BunitContext();
        ConfigureReview(context, scenario.With(scenario.Journal, enabled), writePolicy);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, scenario.Candidate.CandidateId));
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(2, cut.FindAll(".hypotheses li"));
            StringAssert.Contains(cut.Markup, "expired", StringComparison.Ordinal);
            Assert.IsTrue(cut.FindAll(".layers input")[1].HasAttribute("disabled"));
            Assert.IsFalse(cut.FindAll(".layers input")[0].HasAttribute("disabled"));
            Assert.HasCount(writePolicy ? 2 : 0, cut.FindAll("fieldset[disabled]"));
        });
    }

    [TestMethod]
    public async Task RecordsIndependentAndSupersedingDecisionsAndReopensThem()
    {
        using var scenario = new CausalReviewScenario();
        var id = scenario.Candidate.CandidateId;
        var sha = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        using var context = new BunitContext();
        ConfigureReview(context, scenario.Service);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, id));
        await cut.WaitForElement("textarea").InputAsync(new ChangeEventArgs { Value = "Recheck the ambiguous track" }).ConfigureAwait(false);
        await cut.Find("fieldset button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".decisions").TextContent, "review-owner", StringComparison.Ordinal));
        var prior = (await scenario.Service.CorrectionsAsync(id, sha, null, null, default).ConfigureAwait(false)).Items.Single();
        await cut.FindAll("fieldset select")[0].ChangeAsync(new ChangeEventArgs { Value = "confirm" }).ConfigureAwait(false);
        Assert.IsTrue(cut.Find("fieldset button").HasAttribute("disabled"));
        await cut.FindAll("fieldset select")[1].ChangeAsync(new ChangeEventArgs { Value = scenario.Candidate.Alternatives[0].TrackSha256 }).ConfigureAwait(false);
        await cut.FindAll("fieldset select")[2].ChangeAsync(new ChangeEventArgs { Value = prior.CorrectionId.ToString() }).ConfigureAwait(false);
        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "Inspected both paths" }).ConfigureAwait(false);
        await cut.Find("fieldset button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(".decisions").TextContent, "Supersedes " + prior.CorrectionId, StringComparison.Ordinal));
        await cut.Find("header button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".decisions li")));
    }

    [TestMethod]
    public async Task PagingDecisionsClearsThePredecessorAndKeepsTheDraftReason()
    {
        using var scenario = new CausalReviewScenario();
        var id = scenario.Candidate.CandidateId;
        var sha = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        for (var i = 0; i < 11; i++)
        {
            await scenario.Service.DecideAsync(id, sha, new(Guid.NewGuid(), "needs-review", "Prior decision"), "owner", default).ConfigureAwait(false);
        }

        using var context = new BunitContext();
        ConfigureReview(context, scenario.Service);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, id));
        var predecessor = cut.WaitForElement(".decisions li code").TextContent;
        await cut.FindAll("fieldset select")[2].ChangeAsync(new ChangeEventArgs { Value = predecessor }).ConfigureAwait(false);
        const string reason = "Independent review on the next page";
        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = reason }).ConfigureAwait(false);
        await cut.FindAll("button").Single(button => button.TextContent == "Next decision page").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        Assert.DoesNotContain(predecessor, cut.Find(".decisions").TextContent);
        await cut.Find("fieldset button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);

        var history = await scenario.Service.CorrectionsAsync(id, sha, null, 25, default).ConfigureAwait(false);
        Assert.IsNull(history.Items.Single(decision => decision.Reason == reason).SupersedesCorrectionId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReassessmentOpensTheSelectedRevisionAndLabelsBothAvailabilityPins(bool usePacket)
    {
        using var scenario = new CausalReviewScenario();
        var id = scenario.Candidate.CandidateId;
        var cutoff = scenario.Input.Capture.Exposure.EndUtc;
        var original = new CaptureOrbitalAvailabilityV1(CaptureOrbitalAssessmentMode.OriginalAvailability, cutoff, cutoff, cutoff);
        var later = original with { Mode = CaptureOrbitalAssessmentMode.RetrospectiveReassessment, AssessmentCutoffUtc = cutoff.AddHours(1) };
        var sha = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        var detail = await scenario.Service.DetailAsync(id, sha, default).ConfigureAwait(false);
        detail = detail with { Summary = detail.Summary with { Availability = original }, Prediction = detail.Prediction with { Availability = original } };
        var revision = detail with
        {
            Summary = detail.Summary with { Availability = later, AssessmentSha256 = new string('0', 64) },
            Prediction = detail.Prediction with { Availability = later }
        };
        var selection = usePacket
            ? new CausalReviewReassessment(new string('1', 64), new string('2', 64), detail.Astrometry!.SolutionSha256)
            : new(null, null, detail.Astrometry!.SolutionSha256, new string('4', 64));
        var mock = new Mock<ICausalSatelliteReviewService>(MockBehavior.Strict);
        mock.SetupSequence(s => s.HistoryAsync(id, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CausalReviewPage<CausalReviewSummary>("Available", null, [detail.Summary], null, true))
            .ReturnsAsync(new CausalReviewPage<CausalReviewSummary>("Available", null, [revision.Summary, detail.Summary], null, true));
        mock.Setup(s => s.DetailAsync(id, sha, It.IsAny<CancellationToken>())).ReturnsAsync(detail);
        mock.Setup(s => s.DetailAsync(id, revision.Summary.AssessmentSha256, It.IsAny<CancellationToken>())).ReturnsAsync(revision);
        mock.Setup(s => s.CorrectionsAsync(id, It.IsAny<string>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CausalReviewPage<CausalSatelliteCorrectionV1>("Available", null, [], null, true));
        mock.Setup(s => s.ReassessAsync(id, sha, selection, It.IsAny<CancellationToken>())).ReturnsAsync(new CausalReviewRevision(revision.Summary.AssessmentSha256));
        using var context = new BunitContext();
        ConfigureReview(context, mock.Object);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, id));
        if (usePacket)
        {
            await cut.Find("details select").ChangeAsync(new ChangeEventArgs { Value = "Packet" }).ConfigureAwait(false);
            await cut.FindAll("details input")[0].InputAsync(new ChangeEventArgs { Value = selection.EvidenceSha256 }).ConfigureAwait(false);
            await cut.FindAll("details input")[1].InputAsync(new ChangeEventArgs { Value = selection.PredictionSha256 }).ConfigureAwait(false);
        }
        else
            await cut.FindAll("details input")[0].InputAsync(new ChangeEventArgs { Value = selection.SnapshotSha256 }).ConfigureAwait(false);
        await cut.Find("details button").ClickAsync(new MouseEventArgs()).ConfigureAwait(false);
        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Find("nav button[aria-pressed=true]").TextContent, "Retrospective availability", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find("nav button[aria-pressed=false]").TextContent, "Original availability", StringComparison.Ordinal);
            StringAssert.Contains(cut.Find("p[role=status]").TextContent, revision.Summary.AssessmentSha256, StringComparison.Ordinal);
        });
    }

    [TestMethod]
    public async Task NavigationDiscardsEarlierReadEvenWhenTheProviderIgnoresCancellation()
    {
        using var context = new BunitContext();
        var firstId = Guid.NewGuid();
        var nextId = Guid.NewGuid();
        var pending = new TaskCompletionSource<CausalReviewPage<CausalReviewSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<ICausalSatelliteReviewService>(MockBehavior.Strict);
        service.Setup(s => s.HistoryAsync(firstId, null, null, It.IsAny<CancellationToken>())).Returns(new ValueTask<CausalReviewPage<CausalReviewSummary>>(pending.Task));
        service.Setup(s => s.HistoryAsync(nextId, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new CausalReviewPage<CausalReviewSummary>("Dropped", null, [], null, true));
        ConfigureReview(context, service.Object);
        var cut = context.Render<TransientSatelliteReview>(p => p.Add(c => c.CandidateId, firstId));
        cut.Render(p => p.Add(c => c.CandidateId, nextId));
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "Dropped", StringComparison.Ordinal));
        await cut.InvokeAsync(() => pending.SetResult(new("Failed", "stale candidate", [], null, true))).ConfigureAwait(false);
        cut.WaitForAssertion(() =>
        {
            StringAssert.Contains(cut.Markup, "Dropped", StringComparison.Ordinal);
            Assert.DoesNotContain("stale candidate", cut.Markup);
        });
    }
}
