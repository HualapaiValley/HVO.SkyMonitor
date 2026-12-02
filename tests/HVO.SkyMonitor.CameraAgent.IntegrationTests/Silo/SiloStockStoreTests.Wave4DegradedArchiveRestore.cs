using System.Buffers.Binary;
using System.Globalization;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.NightlyProducts;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

[TestProperty("Area", "Silo")]
public sealed partial class SiloStockStoreTests
{
    private const string Wave4RawRevision = "raw-1";
    private static readonly DateTimeOffset Wave4CaptureEpoch = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Wave4DegradedArchiveRestoreCompressionPreservesExactCaptureGroups()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var uncompressed = await MeasureAsync("off", deadline.Token).ConfigureAwait(false);
        var compressed = await MeasureAsync("on", deadline.Token).ConfigureAwait(false);

        Assert.AreEqual(uncompressed.LogicalBytes, compressed.LogicalBytes);
        Assert.IsGreaterThanOrEqualTo(uncompressed.LogicalBytes, uncompressed.AllocatedBytes);
        Assert.IsGreaterThan(0L, compressed.AllocatedBytes);
        Assert.IsLessThan(uncompressed.AllocatedBytes, compressed.AllocatedBytes,
            "Stock compression must reduce the archive's allocated blocks for the same raw pixels.");

        Task<(long LogicalBytes, long AllocatedBytes)> MeasureAsync(string mode, CancellationToken token) =>
            WithWave4ArchiveAsync(mode, async (lab, ct) =>
            {
                using var storage = lab.OpenPrimary();
                using var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider();
                using var worker = lab.CreateWorker(services);
                var captures = await CaptureWave4Async(storage, lab, firstSlot: 0, count: 2, ct).ConfigureAwait(false);
                await WaitForWave4ArchiveAsync(worker, lab.Clock, captures, ct).ConfigureAwait(false);
                var logical = await AssertWave4ArchiveAsync(lab, captures, ct).ConfigureAwait(false);

                // du reports allocated KiB for the raw object tree, including that tree's Silo metadata.
                var allocation = await lab.Archive.ExecAsync(["du", "-sk", $"/data/{lab.ArchiveBucket}/p/full"], ct)
                    .ConfigureAwait(false);
                Assert.AreEqual(0L, allocation.ExitCode, allocation.Stderr);
                var allocated = checked(1024 * long.Parse(allocation.Stdout.Split('\t')[0], CultureInfo.InvariantCulture));
                TestContext.WriteLine(FormattableString.Invariant(
                    $"archive_compression={mode} raw_logical_bytes={logical} raw_allocated_bytes={allocated}"));
                return (logical, allocated);
            }, token);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Wave4DegradedArchiveRestoreCatchesUpAndRebuildsAfterPrimaryWipe()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        await WithWave4ArchiveAsync("on", async (lab, token) =>
        {
            Wave4Capture[] captures;
            CameraAgentSiloArchiveReceipt restorePoint;
            using (var storage = lab.OpenPrimary())
            using (var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider())
            using (var worker = lab.CreateWorker(services))
            {
                var before = await CaptureWave4Async(storage, lab, firstSlot: 0, count: 1, token).ConfigureAwait(false);
                var beforeOutage = await WaitForWave4ArchiveAsync(worker, lab.Clock, before, token).ConfigureAwait(false);
                await lab.Archive.StopAsync(token).ConfigureAwait(false);

                using var outage = CancellationTokenSource.CreateLinkedTokenSource(token);
                outage.CancelAfter(TimeSpan.FromSeconds(25));
                var during = await CaptureWave4Async(storage, lab, firstSlot: 1, count: 2, outage.Token).ConfigureAwait(false);
                var unavailable = await worker.RunCycleAsync(outage.Token).ConfigureAwait(false);
                Assert.AreEqual("blocked", unavailable.State);
                Assert.IsTrue(unavailable.Reason is "archive-unreachable" or "archive-verification-unavailable", unavailable.Reason);
                Assert.AreEqual(beforeOutage, unavailable.VerifiedCutoff);
                foreach (var capture in during)
                    Assert.IsNull((await worker.FindAsync(capture.GroupId, Wave4RawRevision, outage.Token).ConfigureAwait(false))?.Receipt);
                Assert.IsTrue(storage.BindingVerified);
                var health = await new SiloArchiveHealthCheck(worker).CheckHealthAsync(new HealthCheckContext(), outage.Token)
                    .ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, health.Status);

                await lab.Archive.StartAsync(token).ConfigureAwait(false);
                Assert.AreEqual(lab.ArchiveEndpoint.Host, lab.Archive.IpAddress);
                var after = await CaptureWave4Async(storage, lab, firstSlot: 3, count: 1, token).ConfigureAwait(false);
                captures = [.. before, .. during, .. after];
                restorePoint = await WaitForWave4ArchiveAsync(worker, lab.Clock, captures, token).ConfigureAwait(false);
                await AssertWave4ArchiveAsync(lab, captures, token).ConfigureAwait(false);
            }

            await lab.Primary.DisposeAsync().ConfigureAwait(false);
            Directory.Delete(lab.PrimaryState, recursive: true);
            Assert.IsFalse(Directory.Exists(lab.PrimaryState));
            await RestoreWave4ArchiveAsync(lab, restorePoint, captures, token).ConfigureAwait(false);
            return true;
        }, deadline.Token).ConfigureAwait(false);
    }

    private static async Task<T> WithWave4ArchiveAsync<T>(string compression,
        Func<Wave4ArchiveLab, CancellationToken, Task<T>> exercise, CancellationToken token)
    {
        using var directory = new ArchiveTestDirectory();
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var archiveId = $"silo-archive-{Guid.NewGuid():N}";
        var archiveBucket = $"archive-{instance:N}";
        var primaryKeys = ArchiveKeys();
        var archiveKeys = ArchiveKeys();
        var replicaKeys = ArchiveKeys();
        var readerKeys = ArchiveKeys();

        var network = new NetworkBuilder().WithName($"hvo-silo-wave4-{instance:N}").Build();
        await using var networkLease = network.ConfigureAwait(false);
        await network.CreateAsync(token).ConfigureAwait(false);
        var targetCerts = Directory.CreateDirectory(Path.Combine(directory.Path, "archive-tls", "CAs")).Parent!.FullName;
        var sourceCAs = Directory.CreateDirectory(Path.Combine(directory.Path, "source-tls", "CAs"));
        var target = BuildStockContainer(archiveKeys.Access, archiveKeys.Secret, "on", network, targetCerts);
        await using var targetLease = target.ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        var endpoint = new UriBuilder("https", target.IpAddress, Port).Uri;
        var caFile = Path.Combine(sourceCAs.FullName, "archive.pem");
        var authority = await CreateArchiveCertificatesAsync(endpoint, targetCerts, caFile, token).ConfigureAwait(false);
        await target.StopAsync(token).ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(endpoint.Host, target.IpAddress);

        var primary = BuildStockContainer(primaryKeys.Access, primaryKeys.Secret, "on", network, sourceCAs.Parent!.FullName);
        await using var primaryLease = primary.ConfigureAwait(false);
        await primary.StartAsync(token).ConfigureAwait(false);
        var primaryEndpoint = Endpoint(primary);
        using var sourceAdmin = SiloS3ObjectStore.CreateClient(primaryEndpoint, primaryKeys.Access, primaryKeys.Secret);
        using var transport = new SiloArchiveTransport(authority);
        using var archiveAdmin = SiloS3ObjectStore.CreateClient(endpoint, archiveKeys.Access, archiveKeys.Secret, transport);
        await CreateVersionedBucketAsync(sourceAdmin, binding.Bucket, token).ConfigureAwait(false);
        await CreateArchiveBucketAsync(archiveAdmin, archiveBucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(primary, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(sourceAdmin, binding, writer.Access, token).ConfigureAwait(false);

        var maintenance = await ArchiveMaintenance.CreateAsync(primary, directory.Path, binding, archiveBucket, archiveId, caFile,
            Origin(primaryEndpoint, primaryKeys), Origin(endpoint, archiveKeys), Origin(endpoint, replicaKeys),
            Origin(endpoint, readerKeys), token).ConfigureAwait(false);
        // Stock Silo's raw payload keys have no extension. Include them regardless of the replication PUT's media type.
        await maintenance.McAsync(token, "admin", "config", "set", "archive", "compression", $"enable={compression}", "extensions=*")
            .ConfigureAwait(false);
        await target.StopAsync(token).ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(endpoint.Host, target.IpAddress);
        await maintenance.McAsync(token, "admin", "user", "add", "archive", replicaKeys.Access, replicaKeys.Secret).ConfigureAwait(false);
        await maintenance.McAsync(token, "admin", "user", "add", "archive", readerKeys.Access, readerKeys.Secret).ConfigureAwait(false);
        await maintenance.SetupAsync("enable", token).ConfigureAwait(false);

        var settings = InstalledSettings(binding, primaryEndpoint, writer, Guid.NewGuid(), RandomHex(24));
        settings["CameraAgent:SiloArchive:Endpoint"] = endpoint.AbsoluteUri;
        settings["CameraAgent:SiloArchive:AuthorityPem"] = authority;
        settings["CameraAgent:SiloArchive:StoreId"] = archiveId;
        settings["CameraAgent:SiloArchive:Bucket"] = archiveBucket;
        settings["CameraAgent:SiloArchive:SourceBindingId"] = binding.BindingId;
        settings["CameraAgent:SiloArchive:AccessKey"] = readerKeys.Access;
        settings["CameraAgent:SiloArchive:SecretKey"] = readerKeys.Secret;
        settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
        settings["CameraAgent:SiloArchive:ReadScratchRoot"] = directory.Path;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var reader = SiloS3ObjectStore.CreateClient(endpoint, readerKeys.Access, readerKeys.Secret, transport);
        var lab = new Wave4ArchiveLab(primary, target, directory.Path, binding, endpoint, archiveBucket, archiveAdmin, reader,
            configuration, new ArchiveTestClock());
        return await exercise(lab, token).ConfigureAwait(false);
    }

    private static async Task<Wave4Capture[]> CaptureWave4Async(SiloInstalledStorage storage, Wave4ArchiveLab lab,
        int firstSlot, int count, CancellationToken token)
    {
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var state = new RawIngressState(TimeProvider.System);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(Options.Create(new CameraAgentHostOptions { RawIngressRoot = lab.PrimaryState }),
            new FileSystemStorageCapacityProvider(), state, TimeProvider.System, telemetry, NullLogger<RawCaptureIngress>.Instance,
            new NullRawIngressFaultInjector(), silo: storage,
            siloSettings: SiloInstalledSettings.Read(lab.Configuration.GetSection("CameraAgent:Silo")),
            siloArtifacts: new SiloArtifactStorage(storage, TimeProvider.System));
        var config = NightlyProductFixture.Configuration();
        var captures = new Wave4Capture[count];
        for (var index = 0; index < count; index++)
        {
            var slot = firstSlot + index;
            var submission = Wave4Submission(slot, out var pixels);
            var accepted = await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false);
            Assert.IsNotNull(accepted);
            Assert.AreEqual(RawIngressOutcome.Committed, accepted.Outcome);
            var capture = accepted.Manifest.Descriptor.Capture;
            var layout = accepted.Manifest.Descriptor.Layout;
            var frame = submission.Result.Frame!;
            Assert.AreEqual(frame.PixelFormat, layout.PixelFormat);
            Assert.AreEqual(frame.Width, layout.Width);
            Assert.AreEqual(frame.Height, layout.Height);
            Assert.AreEqual(frame.Width * 2, layout.StrideBytes);

            var published = await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false);
            Assert.IsNull(published.Status);
            var groupId = capture.CaptureId.ToString("N");
            var manifestRole = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Manifest, groupId, Wave4RawRevision), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(manifestRole?.AvailableAt);
            var manifestBytes = await SiloVerifier.ReadExactMetadataAsync(storage.Catalog.Stores.Local, manifestRole.AvailableAt, token)
                .ConfigureAwait(false);
            Assert.IsNotNull(manifestBytes);
            Assert.AreEqual(manifestRole.Sha256, SiloHash.Sha256(manifestBytes));
            var manifest = SiloJson.ReadManifest(manifestBytes, groupId);
            Assert.AreEqual(groupId, manifest.GroupId);
            Assert.AreEqual(Wave4RawRevision, manifest.RevisionId);
            Assert.AreEqual("raw-capture", manifest.GroupKind);
            Assert.AreEqual(capture.RigId, manifest.CameraId);
            Assert.AreEqual(lab.Binding.BindingId, manifest.StorageBindingId);
            Assert.AreEqual(frame.TimestampUtc, manifest.FromUtc);
            var provenance = manifest.Provenance.Capture!.Value;
            Assert.AreEqual(capture.CaptureId, provenance.GetProperty("CaptureId").GetGuid());
            Assert.AreEqual(capture.CaptureSequence, provenance.GetProperty("CaptureSequence").GetInt64());
            Assert.HasCount(2, manifest.Members);

            var raw = CaptureMember("raw", pixels);
            var evidence = CaptureMember("raw-evidence", CaptureContractJson.Serialize(accepted.Manifest));
            var expected = new Wave4Capture(groupId,
                [new(manifestRole.AvailableAt, manifestRole.Sha256, manifestBytes), raw, evidence]);
            var reopened = await storage.Catalog.ReopenAsync(groupId, Wave4RawRevision, token).ConfigureAwait(false);
            Assert.IsTrue(reopened.Reopenable);
            Assert.HasCount(expected.Objects.Length, reopened.Items);
            Assert.IsTrue(reopened.Items.All(item => item.ServedFrom?.StoreId == lab.Binding.StoreId));
            foreach (var item in expected.Objects)
            {
                var proof = await SiloVerifier.ProbeAsync(storage.Catalog.Stores.Local, item.Locator, item.Bytes.LongLength, item.Sha256,
                    TimeProvider.System, captureBytes: true, token).ConfigureAwait(false);
                Assert.AreEqual(SiloProbeStatus.Verified, proof.Status, proof.Detail);
                CollectionAssert.AreEqual(item.Bytes, proof.Bytes);
            }
            captures[index] = expected;

            Wave4Object CaptureMember(string role, byte[] bytes)
            {
                var member = manifest.Members.Single(item => item.Role == role);
                Assert.IsTrue(member.Required);
                Assert.AreEqual(accepted.Manifest.Descriptor.Artifact.ArtifactId.ToString("D"), member.ArtifactId);
                Assert.AreEqual(bytes.LongLength, member.Length);
                Assert.AreEqual(SiloHash.Sha256(bytes), member.Sha256);
                return new(member.Locator, member.Sha256, bytes);
            }
        }
        return captures;
    }

    private static CaptureLoopSubmission Wave4Submission(int slot, out byte[] pixels)
    {
        const int width = 640;
        const int height = 480;
        var bayer = slot % 2 != 0;
        pixels = new byte[width * height * 2];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var channelOffset = bayer ? 512 * ((x & 1) + (y & 1)) : 0;
                var sample = (ushort)(1024 + 8 * (x / 8) + 20 * (y / 8) + ((x ^ y) & 3) + channelOffset + slot);
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * width + x) * 2, 2), sample);
            }
        }
        var started = Wave4CaptureEpoch.AddSeconds(20 * slot);
        var exposure = TimeSpan.FromSeconds(1);
        var setpoint = new CaptureSetpoint(exposure, 1, null, null);
        var format = bayer ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16;
        var frame = new CameraFrame(started, width, height, format, pixels, new FrameMetadata(exposure, 1, 10, "wave4-archive"));
        return new(new CaptureRequest(started, exposure, CaptureMode.Still, setpoint),
            new CaptureResult(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false), started, exposure, exposure);
    }

    private static async Task<CameraAgentSiloArchiveReceipt> WaitForWave4ArchiveAsync(SiloArchiveWorker worker, ArchiveTestClock clock,
        Wave4Capture[] captures, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        try
        {
            await WaitUntilAsync(async () =>
            {
                clock.AdvanceRetry();
                var status = await worker.RunCycleAsync(deadline.Token).ConfigureAwait(false);
                Assert.AreNotEqual("failed", status.State, status.Reason);
                return status is { State: "reachable", BacklogCount: 0, BacklogBytes: 0 } &&
                    status.VerifiedCutoff?.GroupId == captures[^1].GroupId;
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Archive did not catch up through {captures[^1].GroupId}. Last status: {worker.Status}", exception);
        }
        foreach (var capture in captures)
        {
            var receipt = await worker.FindAsync(capture.GroupId, Wave4RawRevision, deadline.Token).ConfigureAwait(false);
            Assert.AreEqual("reachable", receipt?.State, receipt?.Reason);
            Assert.AreEqual(capture.GroupId, receipt?.Receipt?.GroupId);
        }
        return worker.Status.VerifiedCutoff!;
    }

    private static async Task<long> AssertWave4ArchiveAsync(Wave4ArchiveLab lab, Wave4Capture[] captures, CancellationToken token)
    {
        foreach (var item in captures.SelectMany(static capture => capture.Objects))
            await AssertWave4VersionAsync(lab.ArchiveReader, lab.ArchiveBucket, lab.Binding.BindingId, item, token).ConfigureAwait(false);
        return await AssertWave4VersionsAsync(lab.ArchiveAdmin, lab.ArchiveBucket, captures, token).ConfigureAwait(false);
    }

    private static async Task RestoreWave4ArchiveAsync(Wave4ArchiveLab lab, CameraAgentSiloArchiveReceipt receipt,
        Wave4Capture[] expected, CancellationToken token)
    {
        using var root = SiloStateRoot.Acquire(Path.Combine(lab.Root, "replacement-state"));
        Assert.IsFalse(File.Exists(root.IndexDatabasePath));
        Assert.IsFalse(File.Exists(root.PublicationDatabasePath));
        var keys = ArchiveKeys();
        var replacement = BuildStockContainer(keys.Access, keys.Secret, "on");
        await using var replacementLease = replacement.ConfigureAwait(false);
        await replacement.StartAsync(token).ConfigureAwait(false);
        var endpoint = Endpoint(replacement);
        var binding = lab.Binding;
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, keys.Access, keys.Secret);
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var empty = await admin.ListVersionsAsync(new ListVersionsRequest { BucketName = binding.Bucket }, token).ConfigureAwait(false);
        Assert.IsTrue(empty.Versions is null or { Count: 0 });
        var local = new SiloS3ObjectStore(admin, new(binding.StoreId, binding.Bucket, SiloStoreClass.Local,
            SiloRetrieval.Online, PersistenceQualified: true), TimeSpan.FromSeconds(10));

        using var archive = SiloArchiveStore.Create(lab.Configuration.GetSection("CameraAgent:SiloArchive"), lab.Clock);
        using var intake = new SiloReplicaIntake(endpoint, keys.Access, keys.Secret);
        await archive.VerifyAsync(token).ConfigureAwait(false);
        var cutoff = new SiloCommittedSegment(new(receipt.ReceiptGeneration, receipt.ReceiptSequence),
            receipt.ReceiptSha256, receipt.ReceiptVersionId);
        var publication = new SiloPublicationRef(receipt.GroupId, receipt.RevisionId,
            new(receipt.PublicationGeneration, receipt.PublicationSequence), receipt.PublicationIndex);
        await new SiloArchiveVerification(archive, lab.Clock).ReadReceiptAsync(cutoff, publication, verifyCopies: true, token)
            .ConfigureAwait(false);
        // The retained receipt authenticates the chain. The old primary's State and catalog are gone.
        var evidence = SiloWriterEvidence.Empty with { Head = cutoff.Position, HeadSha256 = cutoff.Sha256 };
        var walker = new SiloJournalWalker(archive.Objects, binding, SiloNoAuthorityEvidence.Instance);
        var end = await walker.WalkAsync(null, null, async entry =>
        {
            var segment = new SiloCommittedSegment(entry.Position, entry.Sha256, entry.VersionId);
            var locator = archive.SegmentLocator(segment);
            var length = await archive.Objects.ReadVersionLengthAsync(locator.Key, locator.VersionId, token).ConfigureAwait(false);
            Assert.IsNotNull(length);
            await TransferAsync(locator, length.Value, segment.Sha256).ConfigureAwait(false);
            foreach (var record in entry.Segment.Records.OfType<SiloPublishRecord>())
            {
                await TransferAsync(archive.ReplicaOf(record.Manifest.Locator), record.Manifest.Length, record.Manifest.Sha256)
                    .ConfigureAwait(false);
                foreach (var member in record.Members)
                    await TransferAsync(archive.ReplicaOf(member.Locator), member.Length, member.Sha256).ConfigureAwait(false);
            }
            return true;
        }, token, SiloJournalBound.Of(evidence)).ConfigureAwait(false);
        Assert.AreEqual(SiloPrefixEnd.Tail, end.Reason);
        Assert.AreEqual(cutoff.Position, end.Last);
        Assert.AreEqual(cutoff.Sha256, end.LastSha256);
        Assert.AreEqual(cutoff.VersionId,
            await local.LocateCurrentVersionAsync(SiloObjectNamespace.SegmentKey(cutoff.Position), token).ConfigureAwait(false));

        await lab.Archive.StopAsync(token).ConfigureAwait(false);
        var stores = new SiloStoreSet(local);
        var authority = SiloNoAuthorityEvidence.Instance;
        var rebuilt = await SiloCatalog.RebuildAsync(root, binding, stores, authority, authority, lab.Clock,
            new(local, SourceMayBeIncomplete: true, Writer: evidence, RequireVerifiedPrefix: true), token).ConfigureAwait(false);
        Assert.AreEqual("genesis", rebuilt.StartKind);
        Assert.AreEqual(cutoff.Position, rebuilt.Authority.PrefixEnd);
        Assert.IsTrue(rebuilt.Authority.UnknownInterval);
        using var index = new SiloCatalogIndex(root.IndexDatabasePath, binding, lab.Clock);
        var catalog = new SiloCatalog(index, stores, authority);
        var rows = await index.QueryVisibleAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, null, 100, token)
            .ConfigureAwait(false);
        CollectionAssert.AreEqual(expected.Select(static capture => capture.GroupId).ToArray(),
            rows.Select(static row => row.GroupId).ToArray());
        foreach (var capture in expected)
        {
            var reopened = await catalog.ReopenAsync(capture.GroupId, Wave4RawRevision, token).ConfigureAwait(false);
            Assert.IsTrue(reopened.Reopenable);
            Assert.HasCount(capture.Objects.Length, reopened.Items);
            Assert.IsTrue(reopened.Items.All(item => item.ServedFrom?.StoreId == binding.StoreId));
            foreach (var item in capture.Objects)
                await AssertWave4VersionAsync(admin, binding.Bucket, binding.BindingId, item, token).ConfigureAwait(false);
        }
        await AssertWave4VersionsAsync(admin, binding.Bucket, expected, token).ConfigureAwait(false);

        ValueTask<SiloExactLocator> TransferAsync(SiloExactLocator locator, long length, string sha) =>
            intake.RestoreAsync(archive.Objects, locator, local, length, sha, binding.BindingId,
                root.Root.Resolve(SiloStateRoot.SpoolDirectoryName), lab.Clock, token);
    }

    private static async Task AssertWave4VersionAsync(AmazonS3Client client, string bucket, string binding,
        Wave4Object expected, CancellationToken token)
    {
        using var found = await client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = expected.Locator.Key,
            VersionId = expected.Locator.VersionId
        }, token).ConfigureAwait(false);
        Assert.AreEqual(expected.Locator.VersionId, found.VersionId);
        Assert.AreEqual(expected.Bytes.LongLength, found.ContentLength);
        Assert.AreEqual(expected.Sha256, found.Metadata[SiloObjectHeaders.Sha256]);
        Assert.AreEqual(binding, found.Metadata[SiloObjectHeaders.Binding]);
        using var buffer = new MemoryStream();
        await found.ResponseStream.CopyToAsync(buffer, token).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        Assert.AreEqual(expected.Sha256, SiloHash.Sha256(bytes));
        CollectionAssert.AreEqual(expected.Bytes, bytes);
    }

    private static async Task<long> AssertWave4VersionsAsync(AmazonS3Client client, string bucket, Wave4Capture[] captures,
        CancellationToken token)
    {
        var listed = await client.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket }, token).ConfigureAwait(false);
        Assert.IsFalse(listed.IsTruncated == true);
        var objects = (listed.Versions ?? []).Where(static version =>
            version.Key.StartsWith("m/", StringComparison.Ordinal) || version.Key.StartsWith("p/", StringComparison.Ordinal)).ToArray();
        Assert.IsFalse(objects.Any(static version => version.IsDeleteMarker == true));
        CollectionAssert.AreEquivalent(captures.SelectMany(static capture => capture.Objects)
                .Select(static item => (item.Locator.Key, item.Locator.VersionId, Size: (long?)item.Bytes.LongLength)).ToArray(),
            objects.Select(static version => (version.Key, version.VersionId, version.Size)).ToArray());
        return objects.Where(static version => version.Key.StartsWith("p/full/", StringComparison.Ordinal))
            .Sum(static version => version.Size ?? 0);
    }

    private sealed record Wave4Object(SiloExactLocator Locator, string Sha256, byte[] Bytes);
    private sealed record Wave4Capture(string GroupId, Wave4Object[] Objects);

    private sealed record Wave4ArchiveLab(IContainer Primary, IContainer Archive, string Root, SiloStorageBinding Binding,
        Uri ArchiveEndpoint, string ArchiveBucket, AmazonS3Client ArchiveAdmin, AmazonS3Client ArchiveReader,
        IConfiguration Configuration, ArchiveTestClock Clock)
    {
        internal string PrimaryState => Path.Combine(Root, "primary-state");

        internal SiloInstalledStorage OpenPrimary() =>
            new(SiloInstalledSettings.Read(Configuration.GetSection("CameraAgent:Silo")),
                Options.Create(new CameraAgentHostOptions { RawIngressRoot = PrimaryState }), TimeProvider.System, configuration: Configuration);

        internal SiloArchiveWorker CreateWorker(IServiceProvider services) =>
            new(Configuration, services, Clock, NullLogger<SiloArchiveWorker>.Instance);
    }
}
