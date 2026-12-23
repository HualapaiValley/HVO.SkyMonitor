using System.Security.Claims;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Services;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Services")]
public sealed class CameraAgentArchiveCardUiServiceTests
{
    [TestMethod]
    public async Task OneBatchResolvesOnlyExactLiveRunsAndDistinctOrderedLocalCandidatesAsync()
    {
        var fixture = new Fixture();
        var ids = Enumerable.Range(0, 50).Select(static _ => Guid.NewGuid()).ToArray();
        var run = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var other = Guid.NewGuid();
        fixture.Processing.Setup(service => service.ReadLiveExecutionIdsAsync(ids, CancellationToken.None))
            .ReturnsAsync(new Dictionary<Guid, Guid> { [ids[0]] = run, [other] = Guid.NewGuid() });
        fixture.Transients.Setup(service => service.ReadCaptureCandidateIdsAsync(ids, CancellationToken.None))
            .ReturnsAsync(new[] { (ids[0], first), (ids[0], second), (ids[0], first), (ids[1], Guid.Empty), (other, first) }
                .ToLookup(static pair => pair.Item1, static pair => pair.Item2));

        var result = await fixture.Service.GetLinksAsync(ids, new HashSet<Guid>(), CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(result.IsSuccess);
        Assert.IsNotNull(result.Value);
        Assert.HasCount(50, result.Value);
        Assert.AreEqual(run, result.Value[ids[0]].ExecutionId);
        CollectionAssert.AreEqual(new[] { first, second }.Order().ToArray(), result.Value[ids[0]].CandidateIds.ToArray());
        Assert.IsNull(result.Value[ids[1]].ExecutionId);
        Assert.AreEqual("No live pipeline run was recorded for this capture.", result.Value[ids[1]].RunUnavailableReason);
        Assert.IsEmpty(result.Value[ids[1]].CandidateIds);
        Assert.IsTrue(result.Value[ids[1]].CandidateLinksAvailable);
        fixture.Processing.Verify(service => service.ReadLiveExecutionIdsAsync(ids, CancellationToken.None), Times.Once);
        fixture.Transients.Verify(service => service.ReadCaptureCandidateIdsAsync(ids, CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task RegisteredFiftyCardPageUsesOneCenteredLookupWithinModeledLatencyBudgetAsync()
    {
        var fixture = new Fixture();
        const int pageSize = 50;
        var archives = Enumerable.Range(0, pageSize).Select(index =>
        {
            var definition = SiloTypedViews.Stack($"registered-card-{index}").Definition;
            return new CenteredViewArchiveBase(new(SqliteCenteredViews.BaseIdentity(definition), definition, SiloTypedViews.Registered),
                "initial", "latest", "live");
        }).ToLookup(static view => view.Base.Definition.Reference.Capture.CaptureId);
        var ids = archives.Select(static group => group.Key).ToArray();
        fixture.SetupBatches(ids);
        // Charge each lookup a deterministic 125 ms of modeled I/O. Fifty serialized
        // reads exceed the existing five-second page budget even with a free render.
        var ioLatency = TimeSpan.Zero;
        var modeledLookupLatency = TimeSpan.FromMilliseconds(125);
        fixture.Centered.Setup(service => service.ReadArchiveAsync(It.IsAny<Guid>(), CancellationToken.None))
            .ReturnsAsync((Guid id, CancellationToken _) =>
            {
                ioLatency += modeledLookupLatency;
                return archives[id].ToArray();
            });
        fixture.Centered.Setup(service => service.ReadArchiveBatchAsync(ids, CancellationToken.None))
            .ReturnsAsync(() =>
            {
                ioLatency += modeledLookupLatency;
                return archives;
            });

        var result = await fixture.Service.GetLinksAsync(ids, ids.ToHashSet(), CancellationToken.None).ConfigureAwait(false);

        Assert.IsNotNull(result.Value);
        Assert.HasCount(pageSize, result.Value);
        foreach (var id in ids)
        {
            Assert.AreSame(archives[id].Single(), result.Value[id].Centered);
            Assert.IsFalse(result.Value[id].CenteredUnavailable);
        }
        Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(5), ioLatency);
        fixture.Centered.Verify(service => service.ReadArchiveBatchAsync(ids, CancellationToken.None), Times.Once);
        fixture.Centered.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnavailableReadsDegradeIndependentlyWithoutRevealingInternalDetailsAsync(bool missingRuns)
    {
        var fixture = new Fixture();
        var ids = new[] { Guid.NewGuid() };
        var run = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var runs = fixture.Processing.Setup(service => service.ReadLiveExecutionIdsAsync(ids, CancellationToken.None));
        var candidates = fixture.Transients.Setup(service => service.ReadCaptureCandidateIdsAsync(ids, CancellationToken.None));
        if (missingRuns)
        {
            runs.ThrowsAsync(new IOException("/private/state"));
            candidates.ReturnsAsync(ids.ToLookup(static id => id, _ => candidate));
        }
        else
        {
            runs.ReturnsAsync(new Dictionary<Guid, Guid> { [ids[0]] = run });
            candidates.ThrowsAsync(new IOException("/private/state"));
        }

        var result = await fixture.Service.GetLinksAsync(ids, new HashSet<Guid>(), CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(result.Value);
        var links = result.Value[ids[0]];
        Assert.AreEqual(missingRuns ? (Guid?)null : run, links.ExecutionId);
        Assert.AreEqual("The pipeline run identity is unavailable.", links.RunUnavailableReason);
        Assert.AreEqual(missingRuns, links.CandidateLinksAvailable);
        CollectionAssert.AreEqual(missingRuns ? new[] { candidate } : Array.Empty<Guid>(), links.CandidateIds.ToArray());
    }

    [TestMethod]
    public async Task CancellationStopsBeforeTheNextEvidenceReadAsync()
    {
        var fixture = new Fixture();
        var ids = new[] { Guid.NewGuid() };
        using var cancellation = new CancellationTokenSource();
        fixture.Processing.Setup(service => service.ReadLiveExecutionIdsAsync(ids, cancellation.Token))
            .Callback(cancellation.Cancel).ReturnsAsync(new Dictionary<Guid, Guid>());
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await fixture.Service.GetLinksAsync(ids, new HashSet<Guid>(), cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        fixture.Transients.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task CancellationDuringCenteredLookupStopsThePageAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        var ids = new[] { Guid.NewGuid() };
        fixture.SetupBatches(ids);
        fixture.Centered.Setup(service => service.ReadArchiveBatchAsync(ids, cancellation.Token))
            .Callback(cancellation.Cancel).ThrowsAsync(new OperationCanceledException(cancellation.Token));

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await fixture.Service.GetLinksAsync(ids, ids.ToHashSet(), cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
    }

    internal sealed class Fixture
    {
        internal Mock<IProcessingGraphOperations> Processing { get; } = new(MockBehavior.Strict);
        internal Mock<ITransientRuntimeManagement> Transients { get; } = new(MockBehavior.Strict);
        internal ICameraAgentArchiveCardUiService Service { get; }

        internal Mock<ICenteredViewLookup> Centered { get; } = new(MockBehavior.Strict);
        internal int AuthorizationReads { get; private set; }
        internal bool Revoked { get; set; }

        internal void SetupBatches(Guid[] ids)
        {
            Processing.Setup(service => service.ReadLiveExecutionIdsAsync(ids, It.IsAny<CancellationToken>()))
                .ReturnsAsync(ids.ToDictionary(static id => id, static _ => Guid.NewGuid()));
            Transients.Setup(service => service.ReadCaptureCandidateIdsAsync(ids, It.IsAny<CancellationToken>()))
                .ReturnsAsync(ids.ToLookup(static id => id, static _ => Guid.NewGuid()));
        }

        internal Fixture(int denyOnRead = 0)
        {
            var principal = new ClaimsPrincipal();
            var authentication = new Mock<AuthenticationStateProvider>();
            authentication.Setup(service => service.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(service => service.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsReadV1))
                .ReturnsAsync(() => ++AuthorizationReads == denyOnRead || Revoked ? AuthorizationResult.Failed() : AuthorizationResult.Success());
            Service = new CameraAgentArchiveCardUiService(Processing.Object, Transients.Object,
                authentication.Object, authorization.Object, NullLogger<CameraAgentArchiveCardUiService>.Instance, Centered.Object);
        }
    }
}
