using System.Diagnostics.Metrics;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Logging.Abstractions;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution.DurableCaptureDistributionTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

public sealed partial class SiloRawEvidenceRecoveryTests
{
    [TestMethod]
    public async Task StandardAndCenteredPublicationShareTheStorageBarrierThroughTheCommit()
    {
        using var fixture = CreateFixture(new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var (settings, installed, objects) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, installed);
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var ingressTelemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            ingressTelemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var submission = fixture.CreateSubmission(0);
        var raw = await ingress.AcceptAsync(fixture.Configuration, submission, token).ConfigureAwait(false);
        Assert.IsNotNull(raw);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);

        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        using var telemetry = new CaptureProcessingTelemetry();
        using var fault = new InterruptCenteredProductCommit(token);
        var persistence = new CaptureProcessingPersistence(fixture.Options, processing, telemetry,
            NullLogger<CaptureProcessingPersistence>.Instance, artifacts, fault);
        var descriptor = raw.Manifest.Descriptor;
        var capture = descriptor.Capture.CaptureId;
        var identity = CaptureContractJson.ComputeDescriptorSha256(descriptor);
        var source = new ProcessingArtifact(descriptor.Artifact.ArtifactId, FrameArtifactRole.Raw, descriptor.Artifact.Variant,
            ProcessingIdentity.CreateRecipeIdentity(descriptor.Artifact.Recipe).IdentitySha256, descriptor.Artifact.MediaType,
            descriptor.Layout, submission.Result.Frame!.PixelData, descriptor.Artifact.CreatedUtc, descriptor.Controls.EffectiveExposure,
            CameraAgentRecipeExecutionAdapter.CreateCompatibility(descriptor))
        {
            DescriptorIdentitySha256 = identity,
            CaptureId = capture
        };
        var centered = Layer("centered-test", 1);
        var standard = Layer("standard-test", 2);
        var centeredId = ProcessingIdentity.CreateArtifactId(centered.OutputIdentitySha256);
        var standardId = ProcessingIdentity.CreateArtifactId(standard.OutputIdentitySha256);
        var centeredKey = SiloObjectNamespace.PayloadKey(SiloRetentionClass.Metadata, SiloHash.Sha256(centered.Payload.Span));
        var inSilo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSilo = new ManualResetEventSlim();
        objects.BeforePut = request =>
        {
            if (request.Key != centeredKey || !inSilo.TrySetResult()) return;
            releaseSilo.Wait(token);
        };

        var standardEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meter) =>
            {
                if (instrument.Meter.Name == CaptureProcessingTelemetry.MeterName &&
                    instrument.Name == "camera_agent.storage.lifecycle.wait.duration")
                    meter.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "caller" && tag.Value is "capture-storage") standardEntered.TrySetResult();
        });
        listener.Start();

        var gate = StorageLifecycleLock.ForRoot(fixture.Root);
        var centeredWrite = Task.Run(() => persistence.PersistCenteredViewProductAsync(descriptor, centered, token).AsTask(), token);
        try
        {
            await inSilo.Task.WaitAsync(token).ConfigureAwait(false);
            var node = new CaptureProcessingGraphNode("standard-test", new DescriptorOnlyEnsureRawFrameStep(), [], true,
                standard.Recipe.Descriptor.Name, standard.Role, standard.Variant, standard.Recipe.IdentitySha256);
            var context = new CaptureProcessingContext(fixture.Configuration, submission, raw);
            var standardWrite = persistence.WriteNodeAsync(raw, node, DurableProcessingNodeStatus.Completed, null, 1,
                null, fixture.Time.GetUtcNow(), null, ProcessingOutcomeStatus.Produced, 0, null, [standard], context, token).AsTask();

            await standardEntered.Task.WaitAsync(token).ConfigureAwait(false);
            Assert.IsFalse(standardWrite.IsCompleted, "Silo still owns the journal turn while the centered PUT is held.");
            Assert.IsFalse(await gate.WaitAsync(0, token).ConfigureAwait(false), "Retention cannot fence either in-flight commit.");
            releaseSilo.Set();

            await fault.AtCommit.Task.WaitAsync(token).ConfigureAwait(false);
            await standardWrite.WaitAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(await processing.ReadOutputByArtifactIdAsync(standardId, token).ConfigureAwait(false));
            Assert.IsNull(await processing.ReadOutputByArtifactIdAsync(centeredId, token).ConfigureAwait(false));
            CollectionAssert.AreEqual(centered.Payload.ToArray(), await artifacts.ReadMemberAsync(centeredId,
                centered.OutputIdentitySha256, centered.Payload.Length, centered.ChecksumSha256, token).ConfigureAwait(false));

            var exclusive = gate.WaitAsync(token);
            Assert.IsFalse(exclusive.IsCompleted, "Exclusive maintenance must wait until the publication unwinds.");
            fault.Release.Set();
            await Assert.ThrowsExactlyAsync<IOException>(() => centeredWrite).ConfigureAwait(false);
            await exclusive.WaitAsync(token).ConfigureAwait(false);
            gate.Release();

            var puts = objects.Puts;
            await persistence.PersistCenteredViewProductAsync(descriptor, centered, token).ConfigureAwait(false);
            Assert.AreEqual(puts, objects.Puts, "Recovery adopts the original exact versions.");
            Assert.IsNotNull(await processing.ReadOutputByArtifactIdAsync(centeredId, token).ConfigureAwait(false));
        }
        finally
        {
            releaseSilo.Set();
            fault.Release.Set();
        }

        ProcessingProduct Layer(string variant, double coordinate) =>
            PresentationProcessingProducts.CreateLayerProduct(
                PresentationLayerPayloadJson.Create(identity, descriptor.Layout.Width, descriptor.Layout.Height,
                    segments: [new(new(0, 0), new(coordinate / 3, 0.5), 1, new(255, 200, 100))]),
                variant, [source], "test-publication");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ActiveExactReadHoldsOnlyItsVersionsAndReleasesThemOnExit(bool cancel)
    {
        using var fixture = CreateFixture(new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var (settings, original, objects) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        using var originalLifetime = original;
        var removal = new SiloRetentionTests.TestRemoval(objects);
        using var installed = new SiloInstalledStore(settings, removal, _ => ValueTask.FromResult(true));
        using var storage = CreateRecoveryStorage(settings, fixture, installed);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var (first, bytes) = await PublishAsync("first", 1).ConfigureAwait(false);
        var locator = (await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Member, first.ArtifactId, first.ArtifactRevision), token)
            .ConfigureAwait(false))!.Locators.Single().Locator;
        await storage.Retention.SetPolicyAsync(new(false, [new(first.Role, TimeSpan.Zero, false, true)]), token).ConfigureAwait(false);

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        objects.ReadContentOverride = candidate => candidate == locator ? new HeldSiloBody(bytes, reading, release) : null;
        var read = artifacts.ReadMemberAsync(Guid.Parse(first.ArtifactId), first.ArtifactRevision, first.Length, first.Sha256,
            readCancellation.Token).AsTask();
        try
        {
            await reading.Task.WaitAsync(token).ConfigureAwait(false);
            await PublishAsync("unrelated", 2).ConfigureAwait(false);
            Assert.AreEqual("no-eligible-versions", await SweepAsync().ConfigureAwait(false));
            Assert.AreEqual(0, removal.Deletes);
            Assert.IsFalse(read.IsCompleted);

            if (cancel)
            {
                await readCancellation.CancelAsync().ConfigureAwait(false);
                await Assert.ThrowsAsync<OperationCanceledException>(() => read).ConfigureAwait(false);
            }
            else
            {
                release.TrySetResult();
                CollectionAssert.AreEqual(bytes, await read.WaitAsync(token).ConfigureAwait(false));
            }
        }
        finally
        {
            release.TrySetResult();
            objects.ReadContentOverride = null;
        }

        Assert.AreEqual("deleted", await SweepAsync().ConfigureAwait(false));
        Assert.AreEqual(1, removal.Deletes);

        ValueTask<string> SweepAsync() => storage.Retention.SweepAsync(true,
            _ => ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]), null, token, select: candidate => candidate == locator);

        async Task<(SiloDraftMember Member, byte[] Bytes)> PublishAsync(string group, byte value)
        {
            byte[] payload = [value];
            var member = SiloArtifactStorage.Member(Guid.NewGuid(), "r1", "test-evidence", SiloRetentionClass.Metadata,
                "application/octet-stream", payload.Length, SiloHash.Sha256(payload));
            var now = fixture.Time.GetUtcNow();
            await artifacts.PublishAsync(new("test", group, "r1", now, now, now, [member], [], new([])),
                (_, ct) => SiloArtifactStorage.OpenMemoryAsync(payload, ct), token).ConfigureAwait(false);
            return (member, payload);
        }
    }

    private sealed class HeldSiloBody(byte[] bytes, TaskCompletionSource reading, TaskCompletionSource release)
        : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class InterruptCenteredProductCommit(CancellationToken token) : ICaptureProcessingFaultInjector, IDisposable
    {
        internal TaskCompletionSource AtCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();

        public void Inject(CaptureProcessingFaultPoint point, string nodeId)
        {
            if (point != CaptureProcessingFaultPoint.AfterOutputsPublishedBeforeNodeCommit ||
                nodeId != "centered-view-publication" || !AtCommit.TrySetResult()) return;
            Release.Wait(token);
            throw new IOException("Interrupted after Silo publication and before processing commit.");
        }

        public void Dispose() => Release.Dispose();
    }
}
