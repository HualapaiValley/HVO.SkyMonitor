using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

[TestClass]
[TestProperty("Area", "Silo")]
[TestCategory("Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class PausedSiloStockStoreTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Wave4ArchiveOutageHardeningRecoversVerifiedDownloads()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        await SiloStockStoreTests.VerifyPausedArchiveRecoveryAsync(TestContext, deadline.Token).ConfigureAwait(false);
    }
}

public sealed partial class SiloStockStoreTests
{
    internal static async Task VerifyPausedArchiveRecoveryAsync(TestContext context, CancellationToken token)
    {
        var readRoute = new Uri("/api/internal/deployment/lifecycle/silo/archive/read", UriKind.Relative);
        using var root = new ArchiveTestDirectory();
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var archiveId = $"silo-archive-{Guid.NewGuid():N}";
        var archiveBucket = $"archive-{instance:N}";
        var sourceKeys = ArchiveKeys();
        var archiveKeys = ArchiveKeys();
        var replicaKeys = ArchiveKeys();
        var readerKeys = ArchiveKeys();
        var network = new NetworkBuilder().WithName($"hvo-silo-outage-{instance:N}").Build();
        await using var networkLease = network.ConfigureAwait(false);
        await network.CreateAsync(token).ConfigureAwait(false);
        var certificates = Directory.CreateDirectory(Path.Combine(root.Path, "archive-tls")).FullName;
        var trusted = Directory.CreateDirectory(Path.Combine(root.Path, "source-tls", "CAs"));
        var caFile = Path.Combine(trusted.FullName, "archive.pem");
        var target = BuildStockContainer(archiveKeys.Access, archiveKeys.Secret, "on", network, certificates);
        await using var targetLease = target.ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        var endpoint = new UriBuilder("https", target.IpAddress, Port).Uri;
        var authority = await CreateArchiveCertificatesAsync(endpoint, certificates, caFile, token).ConfigureAwait(false);
        await target.StopAsync(token).ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        var primary = BuildStockContainer(sourceKeys.Access, sourceKeys.Secret, "on", network, trusted.Parent!.FullName);
        await using var primaryLease = primary.ConfigureAwait(false);
        await primary.StartAsync(token).ConfigureAwait(false);
        using var sourceAdmin = SiloS3ObjectStore.CreateClient(Endpoint(primary), sourceKeys.Access, sourceKeys.Secret);
        using var transport = new SiloArchiveTransport(authority);
        using var archiveAdmin = SiloS3ObjectStore.CreateClient(endpoint, archiveKeys.Access, archiveKeys.Secret, transport);
        await CreateVersionedBucketAsync(sourceAdmin, binding.Bucket, token).ConfigureAwait(false);
        await CreateArchiveBucketAsync(archiveAdmin, archiveBucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(primary, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(sourceAdmin, binding, writer.Access, token).ConfigureAwait(false);
        var lab = await ArchiveMaintenance.CreateAsync(primary, root.Path, binding, archiveBucket, archiveId, caFile,
            Origin(Endpoint(primary), sourceKeys), Origin(endpoint, archiveKeys), Origin(endpoint, replicaKeys),
            Origin(endpoint, readerKeys), token).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", replicaKeys.Access, replicaKeys.Secret).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", readerKeys.Access, readerKeys.Secret).ConfigureAwait(false);
        await lab.SetupAsync("enable", token).ConfigureAwait(false);

        var settings = InstalledSettings(binding, Endpoint(primary), writer, Guid.NewGuid(), RandomHex(24));
        var agentRoot = Path.Combine(root.Path, "cameraagent");
        settings["CameraAgent:SiloArchive:Endpoint"] = endpoint.AbsoluteUri;
        settings["CameraAgent:SiloArchive:AuthorityPem"] = authority;
        settings["CameraAgent:SiloArchive:ReadScratchRoot"] = agentRoot;
        settings["CameraAgent:SiloArchive:StoreId"] = archiveId;
        settings["CameraAgent:SiloArchive:Bucket"] = archiveBucket;
        settings["CameraAgent:SiloArchive:SourceBindingId"] = binding.BindingId;
        settings["CameraAgent:SiloArchive:AccessKey"] = readerKeys.Access;
        settings["CameraAgent:SiloArchive:SecretKey"] = readerKeys.Secret;
        settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
        using var host = new CameraAgentIntegrationFixture();
        await InitializeSiloLaneRecoveryHostAsync(host, settings, agentRoot, new InterruptRawRecovery(), token).ConfigureAwait(false);
        using var scope = host.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var source = services.GetRequiredService<SiloInstalledStorage>();
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        var config = ConfigureSiloLaneRecovery(services, requireRawFrame: true);
        var worker = services.GetRequiredService<SiloArchiveWorker>();
        using var client = host.CreateCameraAgentClient();
        client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", settings["LifecycleControl:Token"]);

        var seed = await PublishRawCaptureAsync().ConfigureAwait(false);
        var seedReceipt = await WaitForCutoffAsync(seed.GroupId).ConfigureAwait(false);
        var seedRead = new CameraAgentSiloArchiveRead(seedReceipt, seed.ArtifactId, seed.Revision);
        await target.PauseAsync(token).ConfigureAwait(false);
        (string GroupId, string ArtifactId, string Revision, byte[] Pixels) during;
        try
        {
            // A fresh connection to the paused listener stalls during TLS. Prove the SDK actually raised a timeout.
            using var probeTransport = new SiloArchiveTransport(authority);
            using var probe = SiloS3ObjectStore.CreateClient(endpoint, readerKeys.Access, readerKeys.Secret, probeTransport);
            var elapsed = Stopwatch.StartNew();
            try
            {
                await probe.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = archiveBucket }, token).ConfigureAwait(false);
                Assert.Fail("The paused archive answered the S3 request.");
            }
            catch (Exception exception) when (ContainsTimeout(exception))
            {
                token.ThrowIfCancellationRequested();
                context.WriteLine($"Paused archive SDK timeout after {elapsed.Elapsed.TotalSeconds:F2} s ({exception.GetType().Name}).");
            }
            var empty = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual("blocked", empty.State);
            Assert.AreEqual("archive-unreachable", empty.Reason);
            Assert.AreEqual(0L, empty.BacklogCount);
            during = await PublishRawCaptureAsync().ConfigureAwait(false);
            var blocked = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual("blocked", blocked.State);
            Assert.AreEqual("archive-unreachable", blocked.Reason);
            Assert.AreEqual(1L, blocked.BacklogCount);
            Assert.IsGreaterThan(during.Pixels.LongLength, blocked.BacklogBytes);
            Assert.IsTrue(blocked.OldestBacklogAgeSeconds is >= 0);
            Assert.AreEqual(seedReceipt, blocked.VerifiedCutoff);
            context.WriteLine($"Blocked archive has {blocked.BacklogCount} pending capture, {blocked.BacklogBytes} bytes, oldest {blocked.OldestBacklogAgeSeconds} s.");
            using var response = await client.PostAsJsonAsync(readRoute, seedRead, token).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
            Assert.AreEqual("blocked", body.GetProperty("state").GetString());
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await target.UnpauseAsync(cleanup.Token).ConfigureAwait(false);
        }

        var duringReceipt = await WaitForCutoffAsync(during.GroupId).ConfigureAwait(false);
        Assert.AreEqual(0L, worker.Status.BacklogBytes);
        Assert.IsNull(worker.Status.OldestBacklogAgeSeconds);
        await AssertDownloadAsync(seedRead, seed.Pixels).ConfigureAwait(false);
        await AssertDownloadAsync(new(duringReceipt, during.ArtifactId, during.Revision), during.Pixels).ConfigureAwait(false);

        async Task<(string GroupId, string ArtifactId, string Revision, byte[] Pixels)> PublishRawCaptureAsync()
        {
            var submission = RecoverySubmission();
            var frame = submission.Result.Frame;
            Assert.IsNotNull(frame);
            var pixels = RandomNumberGenerator.GetBytes(frame.PixelData.Length);
            var capture = await ingress.AcceptAsync(config, submission with
            {
                Result = submission.Result with { Frame = frame with { PixelData = pixels } }
            }, token).ConfigureAwait(false);
            Assert.IsNotNull(capture);
            Assert.AreEqual(RawIngressOutcome.Committed, capture.Outcome);
            Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
            var descriptor = capture.Manifest.Descriptor;
            return (descriptor.Capture.CaptureId.ToString("N"), descriptor.Artifact.ArtifactId.ToString("D"),
                capture.Manifest.IdempotencyKey, pixels);
        }

        async Task<CameraAgentSiloArchiveReceipt> WaitForCutoffAsync(string group)
        {
            await WaitUntilAsync(async () =>
            {
                var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
                Assert.AreNotEqual("failed", status.State, status.Reason);
                return status is { State: "reachable", BacklogCount: 0 } && status.VerifiedCutoff?.GroupId == group;
            }, token).ConfigureAwait(false);
            return worker.Status.VerifiedCutoff!;
        }

        async Task AssertDownloadAsync(CameraAgentSiloArchiveRead request, byte[] expected)
        {
            using var response = await client.PostAsJsonAsync(readRoute, request, token).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            CollectionAssert.AreEqual(expected, bytes);
            Assert.AreEqual(SiloHash.Sha256(expected), response.Headers.GetValues("X-HVO-Content-Sha256").Single());
        }
    }

    private static bool ContainsTimeout(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is TimeoutException) return true;
        }
        return false;
    }
}
