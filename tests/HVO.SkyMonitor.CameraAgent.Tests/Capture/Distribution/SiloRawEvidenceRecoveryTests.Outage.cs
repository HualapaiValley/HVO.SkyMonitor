using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution.DurableCaptureDistributionTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

public sealed partial class SiloRawEvidenceRecoveryTests
{
    [TestMethod]
    [DataRow("standard", false)]
    [DataRow("standard", true)]
    [DataRow("transient", false)]
    public async Task RequiredLaneDefersSiloOutageWithoutSpendingAttempts(string laneName, bool writerConflict)
    {
        var limits = new CaptureDistributionOptions();
        using var fixture = CreateFixture(limits, transient: laneName == "transient" ? RequiredTransient() : null);
        var token = CancellationToken.None;
        var (settings, installed, objects) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, installed);
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var ingressTelemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            ingressTelemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var raw = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(raw);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        Assert.IsFalse(File.Exists(raw.StoredFrame.AbsolutePath));

        using var processingStore = new SqliteCaptureProcessingStore(fixture.Options, fixture.Time);
        using var processingTelemetry = new CaptureProcessingTelemetry();
        var persistence = new CaptureProcessingPersistence(fixture.Options, processingStore, processingTelemetry,
            NullLogger<CaptureProcessingPersistence>.Instance, artifacts);
        var step = new OutageProbeStep();
        var graph = new CaptureProcessingGraph([new CaptureProcessingGraphNode(
            step.Name, step, [], Required: true, RecipeName: null, OutputRole: null, OutputVariant: null, PlanSha256: new string('a', 64))]);
        using var standard = new StandardCaptureLaneHandler(new SingleGraphPipelineFactory(graph), persistence,
            processingTelemetry, NullLogger<StandardCaptureLaneHandler>.Instance, ingress);
        ICaptureLaneHandler handler = laneName == "standard"
            ? standard
            : new TransientCaptureLaneHandler(new SqliteTransientCandidateJournal(fixture.Options, fixture.Time, artifacts));
        var lane = fixture.Policy.Definitions.Single(definition => definition.Name == laneName);
        Assert.IsTrue(lane.Required);
        var priorFailures = laneName == "standard" ? 1 : 0;
        if (priorFailures > 0)
        {
            var first = await ClaimAsync().ConfigureAwait(false);
            Assert.IsNotNull(first);
            var result = await handler.HandleAsync(first.Context, token).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerResult.Retry(OutageProbeStep.RetryReason), result);
            Assert.AreEqual(CaptureLaneHandlerOutcome.RetryableFailure,
                await ingress.FailAsync(first, result, token).ConfigureAwait(false));
            fixture.Time.Advance(TimeSpan.FromSeconds(1));
        }

        objects.Unreachable = true;
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        foreach (var waitSeconds in new[] { 1, 2, 4, 8, 8, 8 })
        {
            var lease = await ClaimAsync().ConfigureAwait(false);
            Assert.IsNotNull(lease);
            Assert.IsTrue(lease.SiloEvidenceVisibleAtClaim);
            Assert.AreEqual(priorFailures + 1, lease.Attempt);
            var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerResult.Wait("silo-store-unavailable"), result);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Deferred,
                await ingress.FailAsync(lease, result, token).ConfigureAwait(false));
            AssertRecoveredLaneHealth(fixture.LaneState);
            Assert.AreEqual((long)priorFailures, await ScalarLongAsync(connection, """
                SELECT attempt_count FROM capture_lane_work
                WHERE state = 'retry_wait' AND failure_reason = 'silo-store-unavailable'
                  AND lease_token IS NULL AND lease_owner IS NULL AND lease_expires_unix_ms IS NULL;
                """).ConfigureAwait(false));
            fixture.Time.Advance(TimeSpan.FromMilliseconds(waitSeconds * 1000 - 1));
            Assert.IsNull(await ClaimAsync().ConfigureAwait(false));
            fixture.Time.Advance(TimeSpan.FromMilliseconds(1));
        }

        objects.Unreachable = false;
        step.WriterConflict = writerConflict;
        for (var attempt = priorFailures + 1; attempt <= limits.MaximumAttempts; attempt++)
        {
            var lease = await ClaimAsync().ConfigureAwait(false);
            Assert.IsNotNull(lease);
            Assert.AreEqual(attempt, lease.Attempt);
            var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
            if (laneName == "transient")
            {
                Assert.AreEqual(CaptureLaneHandlerResult.Success, result);
                await ingress.CompleteAsync(lease, token).ConfigureAwait(false);
                AssertRecoveredLaneHealth(fixture.LaneState);
                return;
            }

            Assert.AreEqual(writerConflict
                ? CaptureLaneHandlerResult.Terminal(OutageProbeStep.ConflictReason)
                : CaptureLaneHandlerResult.Retry(OutageProbeStep.RetryReason), result);
            var terminal = writerConflict || attempt == limits.MaximumAttempts;
            Assert.AreEqual(terminal ? CaptureLaneHandlerOutcome.TerminalFailure : CaptureLaneHandlerOutcome.RetryableFailure,
                await ingress.FailAsync(lease, result, token).ConfigureAwait(false));
            if (terminal)
            {
                Assert.AreEqual("required-quarantine", fixture.LaneState.Snapshot.Reason);
                Assert.AreEqual((long)attempt, await ScalarLongAsync(connection,
                    "SELECT attempt_count FROM capture_lane_work WHERE state = 'quarantined';").ConfigureAwait(false));
                return;
            }
            fixture.Time.Advance(TimeSpan.FromSeconds(limits.RetryMaximumDelaySeconds));
        }
        Assert.Fail("The required lane did not reach the expected disposition.");

        ValueTask<CaptureLaneLease?> ClaimAsync() => ingress.ClaimAsync(lane, "outage-test", fixture.Configuration, token);
    }

    [TestMethod]
    public async Task FullPublicationSpoolDefersRequiredStandardWorkUntilRawDrains()
    {
        const int maximumStagedFiles = 2;
        using var fixture = CreateFixture(new CaptureDistributionOptions());
        var token = CancellationToken.None;
        var (settings, installed, objects) = await CreateRecoverySiloWithStoreAsync(maximumStagedFiles: maximumStagedFiles)
            .ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, installed);
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var ingressTelemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            ingressTelemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var raw = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(raw);
        objects.Unreachable = true;
        Assert.IsNotNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        Assert.HasCount(maximumStagedFiles, await storage.State.ListClaimedPayloadTokensAsync(token).ConfigureAwait(false));
        Assert.IsTrue(File.Exists(raw.StoredFrame.AbsolutePath));
        Assert.IsNotNull(ingress.SiloPressureRelease, "Raw ingress must still hold at the configured pressure threshold.");

        byte[] payload = [42];
        var id = Guid.NewGuid();
        var now = fixture.Time.GetUtcNow();
        var member = SiloArtifactStorage.Member(id, "1", "fixture", SiloRetentionClass.Full,
            "application/octet-stream", payload.Length, SiloHash.Sha256(payload));
        var draft = new SiloGroupDraft("outage-fixture", id.ToString("N"), "1", now, now, now, [member], [], new([]));
        var step = new OutageProbeStep
        {
            Publish = ct => artifacts.PublishAsync(draft, (_, openToken) => SiloArtifactStorage.OpenMemoryAsync(payload, openToken), ct)
        };
        var graph = new CaptureProcessingGraph([new CaptureProcessingGraphNode(
            step.Name, step, [], Required: true, RecipeName: null, OutputRole: null, OutputVariant: null, PlanSha256: new string('a', 64))]);
        using var processingStore = new SqliteCaptureProcessingStore(fixture.Options, fixture.Time);
        using var processingTelemetry = new CaptureProcessingTelemetry();
        var persistence = new CaptureProcessingPersistence(fixture.Options, processingStore, processingTelemetry,
            NullLogger<CaptureProcessingPersistence>.Instance, artifacts);
        using var handler = new StandardCaptureLaneHandler(new SingleGraphPipelineFactory(graph), persistence,
            processingTelemetry, NullLogger<StandardCaptureLaneHandler>.Instance, ingress, timeProvider: fixture.Time);
        var lane = fixture.Policy.Definitions.Single(definition => definition.Name == "standard");
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        foreach (var waitSeconds in new[] { 1, 2, 4, 8, 8, 8 })
        {
            var lease = await ClaimAsync().ConfigureAwait(false);
            Assert.IsNotNull(lease);
            Assert.AreEqual(1, lease.Attempt);
            var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerResult.Wait("silo-staging-pressure"), result);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Deferred,
                await ingress.FailAsync(lease, result, token).ConfigureAwait(false));
            AssertRecoveredLaneHealth(fixture.LaneState);
            Assert.AreEqual(1L, await ScalarLongAsync(connection, """
                SELECT COUNT(*) FROM capture_lane_work
                WHERE state = 'retry_wait' AND attempt_count = 0 AND failure_reason = 'silo-staging-pressure'
                  AND lease_token IS NULL AND lease_owner IS NULL AND lease_expires_unix_ms IS NULL;
                """).ConfigureAwait(false));
            fixture.Time.Advance(TimeSpan.FromMilliseconds(waitSeconds * 1000 - 1));
            Assert.IsNull(await ClaimAsync().ConfigureAwait(false));
            fixture.Time.Advance(TimeSpan.FromMilliseconds(1));
        }

        objects.Unreachable = false;
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        Assert.IsNull(ingress.SiloPressureRelease);
        Assert.IsFalse(File.Exists(raw.StoredFrame.AbsolutePath));
        var recovered = await ClaimAsync().ConfigureAwait(false);
        Assert.IsNotNull(recovered);
        Assert.AreEqual(1, recovered.Attempt);
        Assert.AreEqual(CaptureLaneHandlerResult.Success, await handler.HandleAsync(recovered.Context, token).ConfigureAwait(false));
        await ingress.CompleteAsync(recovered, token).ConfigureAwait(false);
        AssertRecoveredLaneHealth(fixture.LaneState);
        Assert.IsTrue((await storage.Catalog.ReopenAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false)).Reopenable);

        ValueTask<CaptureLaneLease?> ClaimAsync() => ingress.ClaimAsync(lane, "spool-pressure-test", fixture.Configuration, token);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TransientCaptureLaneHandlerDefersPressureAndRetriesOrdinaryIo(bool spoolFull)
    {
        var journal = new Mock<ITransientCandidateJournal>();
        journal.Setup(store => store.StageCaptureAsync(It.IsAny<CaptureLaneHandlerContext>(), It.IsAny<CancellationToken>()))
            .Throws(spoolFull ? new SiloSpoolFullException() : new IOException("Journal I/O failed."));
        var handler = new TransientCaptureLaneHandler(journal.Object);
        var result = await handler.HandleAsync(null!, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(spoolFull ? CaptureLaneHandlerResult.Wait("silo-staging-pressure")
            : CaptureLaneHandlerResult.Retry("transient-journal-io"), result);
    }

    private sealed class OutageProbeStep : ICaptureProcessingStep
    {
        internal const string RetryReason = "test-retry";
        internal const string ConflictReason = "silo.writer-generation-mismatch";

        public string Name => "probe";
        public int Order => 0;
        internal bool WriterConflict { get; set; }
        internal Func<CancellationToken, ValueTask>? Publish { get; init; }

        public ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
        {
            if (WriterConflict)
                throw new SiloConflictException(ConflictReason, "The writer fence changed.");
            if (Publish is not null)
                return Publish(cancellationToken);
            context.AddProcessingOutcome(ProcessingOutcome.RetryableFailure(RetryReason));
            return ValueTask.CompletedTask;
        }
    }
}
