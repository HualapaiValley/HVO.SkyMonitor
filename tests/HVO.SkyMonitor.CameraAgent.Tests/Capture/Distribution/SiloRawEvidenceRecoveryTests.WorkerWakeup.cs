using System.Globalization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution.DurableCaptureDistributionTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

public sealed partial class SiloRawEvidenceRecoveryTests
{
    [TestMethod]
    public async Task IdleStorageWorkerWakesForCommittedRawAndCenteredViewAndStopsWhileIdle()
    {
        using var fixture = CreateFixture(new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (settings, installed, store) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        var payloads = new SiloTestPayloads();
        using var storage = CreateRecoveryStorage(settings, fixture, installed, payloadSpool: payloads);
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        var views = new SqliteCenteredViews(processing, fixture.Time, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        var clock = new ExposureTestTimeProvider(fixture.Time.GetUtcNow());
        var timestamp = clock.GetTimestamp();
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await ingress.InitializeAsync(token).ConfigureAwait(false);
        await storage.PublicationWakeup.WaitAsync(TimeSpan.FromSeconds(5), clock, token).ConfigureAwait(false);

        var stack = SiloTypedViews.Stack("worker-wakeup");
        var now = fixture.Time.GetUtcNow();
        await storage.Publisher.StageAsync(new("product", "worker-view-evidence", "r1", now, now, now,
            [.. stack.Products.Select(product => product.Member(payloads))], [], new([])), token).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible,
            (await storage.Publisher.PublishAsync("worker-view-evidence", "r1", token).ConfigureAwait(false)).State);

        using var worker = new SiloStorageWorker(storage, ingress, views, clock, NullLogger<SiloStorageWorker>.Instance);
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            await WaitUntilAsync(() => worker.Status == "silo-ready" && clock.ActiveTimers == 1, token).ConfigureAwait(false);
            var putStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeforePut = _ => putStarted.TrySetResult();
            var receipt = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            await putStarted.Task.WaitAsync(token).ConfigureAwait(false);
            await WaitForSettlementAsync(fixture, receipt, token).ConfigureAwait(false);
            var bytes = await artifacts.ReadRawAsync(receipt.Manifest.Descriptor, token).ConfigureAwait(false);
            Assert.IsNotNull(bytes);
            Assert.AreEqual(receipt.Manifest.Descriptor.Artifact.ChecksumSha256, PayloadChecksum.ComputeSha256(bytes));

            await WaitUntilAsync(() => clock.ActiveTimers == 1, token).ConfigureAwait(false);
            putStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var view = await views.RegisterBaseAsync(stack.Definition, [], token).ConfigureAwait(false);
            await putStarted.Task.WaitAsync(token).ConfigureAwait(false);
            while (await storage.ReadViewCursorAsync(token).ConfigureAwait(false) < view.Revision.Order)
                await Task.Delay(5, token).ConfigureAwait(false);
            Assert.AreEqual("visible",
                (await storage.Index.ReadPublicationAsync(view.Base.BaseId, view.Revision.RevisionId, token).ConfigureAwait(false))?.State);
            Assert.AreEqual(timestamp, clock.GetTimestamp(), "Neither publication should require the fallback timer.");
            await WaitUntilAsync(() => clock.ActiveTimers == 1, token).ConfigureAwait(false);
        }
        finally
        {
            await worker.StopAsync(token).ConfigureAwait(false);
        }
        Assert.IsTrue(worker.ExecuteTask?.IsCompletedSuccessfully);
        Assert.AreEqual(0, clock.ActiveTimers);
    }

    [TestMethod]
    public async Task StagedDrainFailureHoldsUnhealthyUntilThePeriodicSweep()
    {
        const int firstBatchSize = 16;
        using var fixture = CreateFixture(new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var (settings, installed, store) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        var payloads = new SiloTestPayloads();
        using var storage = CreateRecoveryStorage(settings, fixture, installed, payloadSpool: payloads);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: new SiloArtifactStorage(storage, fixture.Time));
        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        var views = new SqliteCenteredViews(processing, fixture.Time, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        var clock = new ExposureTestTimeProvider(fixture.Time.GetUtcNow());
        var timestamp = clock.GetTimestamp();
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await ingress.InitializeAsync(token).ConfigureAwait(false);

        for (var index = 0; index < firstBatchSize; index++)
        {
            var draft = SiloDrafts.Evidence(payloads, $"worker-batch-{index.ToString("D2", CultureInfo.InvariantCulture)}");
            await storage.Publisher.StageAsync(draft, token).ConfigureAwait(false);
        }
        var interrupted = SiloDrafts.Evidence(payloads, "worker-batch-last");
        await storage.Publisher.StageAsync(interrupted, token).ConfigureAwait(false);
        var interruptedPrefix = SiloObjectNamespace.ManifestRevisionPrefix(interrupted.FromUtc, interrupted.GroupId, interrupted.RevisionId);
        store.BeforePut = request =>
        {
            if (!request.Key.StartsWith(interruptedPrefix, StringComparison.Ordinal)) return;
            store.BeforePut = null;
            storage.PublicationWakeup.Signal();
            throw new SiloCatalogDivergedException("Injected divergence in the second staged batch.");
        };

        using var worker = new SiloStorageWorker(storage, ingress, views, clock, NullLogger<SiloStorageWorker>.Instance);
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            // The second wait proves the buffered wakeup was processed while the fake clock stood still.
            await WaitUntilAsync(() => clock.TimersCreated >= 2, token).ConfigureAwait(false);
            await AssertRecoveryRefusedAsync().ConfigureAwait(false);
            var receipt = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            await WaitUntilAsync(() => clock.TimersCreated >= 3, token).ConfigureAwait(false);
            await AssertRecoveryRefusedAsync().ConfigureAwait(false);
            Assert.IsTrue(File.Exists(receipt.StoredFrame.AbsolutePath), "The later admission must remain staged until recovery.");
            Assert.AreEqual(timestamp, clock.GetTimestamp());

            clock.Advance(TimeSpan.FromSeconds(5));
            await WaitForSettlementAsync(fixture, receipt, token).ConfigureAwait(false);
            await WaitUntilAsync(() => worker.Status == "silo-ready", token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible,
                (await storage.State.ReadGroupAsync(interrupted.GroupId, interrupted.RevisionId, token).ConfigureAwait(false))?.State);
            Assert.AreEqual(HealthStatus.Healthy, (await worker.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally
        {
            await worker.StopAsync(token).ConfigureAwait(false);
        }

        async Task AssertRecoveryRefusedAsync()
        {
            var health = await worker.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Unhealthy, health.Status);
            Assert.AreEqual("silo-reconciliation-refused", health.Description);
        }
    }

    [TestMethod]
    public async Task AdmissionWakeupsLeaveInterruptedSettlementForThePeriodicSweep()
    {
        using var fixture = CreateFixture(new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (settings, installed, store) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        var fault = new SiloTestFaults();
        using var storage = CreateRecoveryStorage(settings, fixture, installed, fault, new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        var views = new SqliteCenteredViews(processing, fixture.Time, NullLogger<SqliteCenteredViews>.Instance, silo: storage);
        var clock = new ExposureTestTimeProvider(fixture.Time.GetUtcNow());
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await ingress.InitializeAsync(token).ConfigureAwait(false);

        using var worker = new SiloStorageWorker(storage, ingress, views, clock, NullLogger<SiloStorageWorker>.Instance);
        await worker.StartAsync(token).ConfigureAwait(false);
        try
        {
            await clock.TimerCreated.Task.WaitAsync(token).ConfigureAwait(false);
            fault.Armed = SiloFaultPoint.AfterSegmentCommitted;
            var interrupted = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
            Assert.IsNotNull(interrupted);
            await WaitUntilAsync(() => worker.Status == "silo-raw-admission-failed", token).ConfigureAwait(false);

            for (var burst = 0; burst < 128; burst++) storage.PublicationWakeup.Signal();
            var later = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(15), token).ConfigureAwait(false);
            Assert.IsNotNull(later);
            await WaitForSettlementAsync(fixture, later, token).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(interrupted.StoredFrame.AbsolutePath));
            var groupId = interrupted.Manifest.Descriptor.Capture.CaptureId.ToString("N");
            Assert.AreEqual(SiloStagedState.Recorded, (await storage.State.ReadGroupAsync(groupId, "raw-1", token).ConfigureAwait(false))?.State);

            await WaitUntilAsync(() => clock.ActiveTimers == 1, token).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(5));
            await WaitForSettlementAsync(fixture, interrupted, token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible, (await storage.State.ReadGroupAsync(groupId, "raw-1", token).ConfigureAwait(false))?.State);
            await WaitUntilAsync(() => worker.Status == "silo-ready", token).ConfigureAwait(false);

            using var release = new ManualResetEventSlim();
            var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeforePut = _ =>
            {
                publishing.TrySetResult();
                release.Wait(token);
            };
            var pending = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(30), token).ConfigureAwait(false);
            Assert.IsNotNull(pending);
            try
            {
                await publishing.Task.WaitAsync(token).ConfigureAwait(false);
                await storage.RawLifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var stopped = worker.StopAsync(token);
                    release.Set();
                    await stopped.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    Assert.IsTrue(worker.ExecuteTask?.IsCompletedSuccessfully);
                    Assert.IsTrue(File.Exists(pending.StoredFrame.AbsolutePath));
                }
                finally { storage.RawLifecycle.Release(); }
            }
            finally
            {
                release.Set();
                store.BeforePut = null;
            }

            using var restarted = new SiloStorageWorker(storage, ingress, views, clock, NullLogger<SiloStorageWorker>.Instance);
            await restarted.StartAsync(token).ConfigureAwait(false);
            try { await WaitForSettlementAsync(fixture, pending, token).ConfigureAwait(false); }
            finally { await restarted.StopAsync(token).ConfigureAwait(false); }
        }
        finally
        {
            await worker.StopAsync(token).ConfigureAwait(false);
        }
        Assert.IsTrue(worker.ExecuteTask?.IsCompletedSuccessfully);
        Assert.AreEqual(0, clock.ActiveTimers);
    }

    private static async Task WaitForSettlementAsync(Fixture fixture, RawCaptureReceipt receipt, CancellationToken token)
    {
        var journal = new SqliteRawCaptureJournal(Path.Combine(fixture.Root, "journal", "raw-ingress.db"), 1);
        while (await journal.HasPendingSiloAdmissionAsync(receipt.Manifest.Descriptor.Capture.CaptureId, token).ConfigureAwait(false))
            await Task.Delay(5, token).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(receipt.StoredFrame.AbsolutePath));
    }

    private static async Task WaitUntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(5, token).ConfigureAwait(false);
    }
}
