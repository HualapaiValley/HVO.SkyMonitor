using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class CaptureSatelliteIntegrationTests
{
    [TestMethod]
    public async Task SiloRetentionWorkerReclaimsSatelliteWorkAndOrbitalReferences()
    {
        var root = CreateRoot();
        try
        {
            var token = TestContext.CancellationToken;
            var f = new CaptureSatelliteFixture();
            var clock = new Clock(f.Descriptor.Timing.DurableIngressUtc);
            using var provider = CreateProvider(root, f, clock);
            var worker = provider.GetRequiredService<SiloRetentionWorker>();
            var config = Configuration(root, f);
            var raw = await CaptureAsync(provider, config, f).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);

            var directory = Path.Combine(root, "journal", "capture-satellites");
            var orphan = Path.Combine(directory, new string('0', 64));
            Directory.CreateDirectory(orphan);
            await File.WriteAllTextAsync(Path.Combine(orphan, "interrupted.tmp"), "interrupted preparation", token).ConfigureAwait(false);
            Directory.SetLastWriteTimeUtc(orphan, clock.Now.AddDays(-2).UtcDateTime);

            var admission = provider.GetRequiredService<CaptureAdmissionCoordinator>();
            await worker.RunAsync(token).ConfigureAwait(false);
            Assert.IsTrue(Directory.Exists(orphan), "Maintenance must wait for capture admission to initialize.");
            await admission.InitializeAsync(token).ConfigureAwait(false);
            Assert.AreEqual(CaptureAdmissionState.Running, admission.Snapshot.State);

            var lifecycle = StorageLifecycleLock.ForRoot(root);
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var sweepDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                sweepDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                await worker.RunAsync(sweepDeadline.Token).ConfigureAwait(false);
                Assert.AreEqual(1, RawIngressLifecycleLock.ForRoot(root).CurrentCount,
                    "A busy storage producer must not make satellite maintenance hold raw ingress.");
                Assert.IsTrue(Directory.Exists(orphan), "The sweep must defer reclamation while a producer owns the storage gate.");
            }
            finally { lifecycle.Release(); }

            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome);
            await worker.RunAsync(token).ConfigureAwait(false);
            Assert.IsFalse(Directory.Exists(orphan));
            var intent = Assert.ContainsSingle(Directory.EnumerateDirectories(directory));
            Assert.IsTrue(File.Exists(Path.Combine(intent, "header.json")));
            var input = CaptureSatelliteProducts.ParseInput(await File.ReadAllBytesAsync(Path.Combine(intent, "input.json"), token)
                .ConfigureAwait(false));
            var source = input.InputManifest();
            Assert.AreEqual(1L, await ReferenceCountAsync(root, source).ConfigureAwait(false));

            // Record expiry of the retained raw payload and all its processing consumers in the Silo catalog.
            var descriptor = raw.Manifest.Descriptor;
            var processing = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            foreach (var nodeId in new[] { "satellite", "satellite-layer", "preview", "manifest" })
            {
                var node = await processing.ReadNodeAsync(descriptor.Capture.CaptureId, nodeId, token).ConfigureAwait(false);
                Assert.IsNotNull(node);
                foreach (var output in node.Outputs)
                    await SiloInfrastructureFixture.ExpireLocalMemberAsync(provider, output.ArtifactId, output.OutputIdentitySha256, token)
                        .ConfigureAwait(false);
            }
            await SiloInfrastructureFixture.ExpireLocalMemberAsync(provider, descriptor.Artifact.ArtifactId,
                CaptureContractJson.ComputeDescriptorSha256(descriptor), token).ConfigureAwait(false);

            await worker.RunAsync(token).ConfigureAwait(false);
            Assert.IsFalse(Directory.Exists(intent));
            Assert.AreEqual(0L, await ReferenceCountAsync(root, source).ConfigureAwait(false));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task CapacityStopsNewIntentsButAllowsInterruptedRetriesAndResumesAfterRetention()
    {
        var root = CreateRoot();
        try
        {
            var f = new CaptureSatelliteFixture();
            var clock = new Clock(f.Descriptor.Timing.DurableIngressUtc);
            using var provider = CreateProvider(root, f, clock, inputFault: true);
            var work = provider.GetRequiredService<CaptureSatelliteWorkStore>();
            work.WorkEntryLimit = 2;
            var directory = Path.Combine(root, "journal", "capture-satellites");
            Directory.CreateDirectory(Path.Combine(directory, new string('0', 64)));
            var config = Configuration(root, f);
            await CaptureAsync(provider, config, f).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.RetryableFailure, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome);
            Assert.HasCount(2, Directory.EnumerateDirectories(directory));
            var inputPath = Directory.GetFiles(directory, "input.json", SearchOption.AllDirectories).Single();
            var frozen = await File.ReadAllBytesAsync(inputPath).ConfigureAwait(false);
            work.BeforeHeaderPublicationForTest = null;
            clock.Now = clock.Now.AddSeconds(130);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome,
                "A retry must adopt its frozen input even when all work slots are occupied.");
            CollectionAssert.AreEqual(frozen, await File.ReadAllBytesAsync(inputPath).ConfigureAwait(false));
            var source = CaptureSatelliteProducts.ParseInput(frozen).InputManifest();
            Assert.AreEqual(1L, await ReferenceCountAsync(root, source).ConfigureAwait(false));
            await CaptureAsync(provider, config, f, 15).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.RetryableFailure, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome);
            Assert.HasCount(2, Directory.EnumerateDirectories(directory), "Capacity refusal creates no third intent.");
            Assert.AreEqual(1L, await ReferenceCountAsync(root, source).ConfigureAwait(false));
            await work.ReconcileAsync(root, CancellationToken.None).ConfigureAwait(false);
            Assert.HasCount(1, Directory.EnumerateDirectories(directory));
            clock.Now = clock.Now.AddSeconds(130);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome);
            Assert.AreEqual(2L, await ReferenceCountAsync(root, source).ConfigureAwait(false));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HeaderlessInputCleanupResumesPastHeldCandidatesAndByteBudgetAfterRestart(bool exhaustBytes)
    {
        var root = CreateRoot();
        try
        {
            var f = new CaptureSatelliteFixture();
            var clock = new Clock(f.Descriptor.Timing.DurableIngressUtc);
            var directory = Path.Combine(root, "journal", "capture-satellites");
            string source;
            var heldCount = exhaustBytes ? 2 : 16;
            using (var provider = CreateProvider(root, f, clock))
            {
                var config = Configuration(root, f);
                await CaptureAsync(provider, config, f).ConfigureAwait(false);
                Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, (await ProcessAsync(provider, config).ConfigureAwait(false)).Outcome);
                var input = await File.ReadAllBytesAsync(Directory.GetFiles(directory, "input.json", SearchOption.AllDirectories).Single()).ConfigureAwait(false);
                source = CaptureSatelliteProducts.ParseInput(input).InputManifest();
                if (exhaustBytes)
                {
                    input = CaptureSatelliteProducts.SerializeInput(CaptureSatelliteProducts.ParseInput(input) with
                    {
                        RequestOptions = System.Text.Json.JsonSerializer.SerializeToElement(new
                        { retainedDiagnostic = new string('A', 34 * 1024 * 1024) })
                    });
                }
                for (var i = 0; i <= heldCount; i++)
                {
                    var entry = Path.Combine(directory, i.ToString("X64", System.Globalization.CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(entry);
                    await File.WriteAllBytesAsync(Path.Combine(entry, i < heldCount ? "input.json" : "interrupted.tmp"),
                        i < heldCount ? input : [0]).ConfigureAwait(false);
                    Directory.SetLastWriteTimeUtc(entry, clock.Now.AddDays(-2).UtcDateTime);
                }
                await provider.GetRequiredService<CaptureSatelliteWorkStore>().ReconcileAsync(root, CancellationToken.None).ConfigureAwait(false);
                Assert.IsTrue(Directory.Exists(Path.Combine(directory, heldCount.ToString("X64", System.Globalization.CultureInfo.InvariantCulture))),
                    "The first sweep must respect its 16-input/64MiB budget.");
            }
            using (var restarted = CreateProvider(root, f, clock))
            {
                var work = restarted.GetRequiredService<CaptureSatelliteWorkStore>();
                await work.ReconcileAsync(root, CancellationToken.None).ConfigureAwait(false);
                Assert.HasCount(heldCount + 1, Directory.EnumerateDirectories(directory),
                    "Later interrupted work must be reclaimed while each live input and the committed intent remain.");
                Assert.AreEqual(1L, await ReferenceCountAsync(root, source).ConfigureAwait(false));
                Assert.IsNotEmpty(await work.GetRetentionHoldsAsync(root, CancellationToken.None).ConfigureAwait(false));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RetentionRecoversTheExactLegacyOverflowWithoutDeletingJournalEvidenceManually()
    {
        var root = CreateRoot();
        try
        {
            var fixture = new CaptureSatelliteFixture();
            using var provider = CreateProvider(root, fixture, new Clock(fixture.Descriptor.Timing.DurableIngressUtc));
            var directory = Path.Combine(root, "journal", "capture-satellites");
            // The reviewed implementation throws on directory 131,073 even when every header is absent.
            for (var i = 0; i < 131073; i++) Directory.CreateDirectory(Path.Combine(directory, i.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)));
            var work = provider.GetRequiredService<CaptureSatelliteWorkStore>();
            for (var sweep = 0; sweep < 2; sweep++)
            {
                Assert.IsEmpty(await work.GetRetentionHoldsAsync(root, CancellationToken.None).ConfigureAwait(false));
                await work.ReconcileAsync(root, CancellationToken.None).ConfigureAwait(false);
            }
            Assert.IsEmpty(Directory.EnumerateDirectories(directory));
        }
        finally { Directory.Delete(root, true); }
    }
}
