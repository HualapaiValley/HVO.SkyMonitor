using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const int Wave4TakeoverWidth = 1024;
    private const int Wave4TakeoverHeight = 512;
    private const int Wave4TakeoverFrameBytes = Wave4TakeoverWidth * Wave4TakeoverHeight * sizeof(ushort);
    private const string Wave4TakeoverRawRevision = "raw-1";
    private static readonly DateTimeOffset Wave4TakeoverEpoch = new(2026, 11, 28, 4, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("linux")]
    [OSCondition(OperatingSystems.Linux)]
    public async Task Wave4ProductTakeoverReopensEveryCompressedCaptureAndPublishesOffline()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        await WithWave4TakeoverStoresAsync(capped: false, async (lab, token) =>
        {
            var sourceState = Path.Combine(lab.Root, "source-state");
            var backup = Directory.CreateDirectory(Path.Combine(lab.Root, "sealed-opening")).FullName;
            var tar = Path.Combine(backup, "volume.tar");
            var processes = new ProcessRunner();
            var metadata = Path.Combine(".minio.sys", "buckets", lab.Binding.Bucket, ".metadata.bin", "xl.meta");
            byte[] sealedMetadata;
            var rawDb = Path.Combine("journal", "raw-ingress.db");
            var writerDb = Path.Combine(".silo", SiloStateRoot.PublicationDatabaseFileName);
            var sourceSeed = new FirstBootPauseIdentity(Guid.Parse(lab.Settings["CameraAgent:FirstBootPause:Id"]!));
            await FirstBootStateInitializer.InitializeAsync(sourceState, 5, sourceSeed, token).ConfigureAwait(false);
            var captures = new List<Wave4TakeoverCapture>();
            SiloCommittedSegment genesis;
            SiloAnchorRecord anchor;
            SiloCommittedSegment anchorCommit;
            Wave4TakeoverObject checkpoint;
            var retainedReceipts = Path.Combine(lab.Root, "operator-receipts.json");
            using (var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
            {
                await InitializeSiloLaneRecoveryHostAsync(host, lab.Settings, sourceState, new InterruptRawRecovery(), token).ConfigureAwait(false);
                using var scope = host.CreateCameraAgentScope();
                var services = scope.ServiceProvider;
                var source = services.GetRequiredService<SiloInstalledStorage>();
                await source.VerifyReadinessAsync(token).ConfigureAwait(false);
                var opening = await source.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
                Assert.IsNotNull(opening);
                genesis = opening;
                SnapshotColdStateDatabase(sourceState, backup, writerDb);
                SnapshotColdStateDatabase(sourceState, backup, rawDb);
                await lab.Primary.StopAsync(token).ConfigureAwait(false);
                sealedMetadata = await File.ReadAllBytesAsync(Path.Combine(lab.PrimaryData, metadata), token).ConfigureAwait(false);
                var sealedVolume = await processes.RunAsync("tar", ["--create", "--file", tar, "--directory", lab.PrimaryData, "."], token)
                    .ConfigureAwait(false);
                Assert.AreEqual(0, sealedVolume.ExitCode, sealedVolume.StandardError);
                await lab.Primary.StartAsync(token).ConfigureAwait(false);
                await lab.Maintenance.SetupAsync("enable", token).ConfigureAwait(false);

                await ResumeWave4TakeoverCaptureAsync(sourceState, sourceSeed, 1, token).ConfigureAwait(false);

                // Submit out of exposure order so sorting by journal sequence cannot satisfy the history assertion.
                captures.Add(await PublishWave4TakeoverCaptureAsync(services, Wave4TakeoverEpoch.AddSeconds(20), 1, token).ConfigureAwait(false));
                anchor = await new SiloCheckpointWriter(source.Index, new(source.PhysicalState, SiloStateRoot.SpoolDirectoryName),
                    source.Catalog.Stores.Local, source.Binding, TimeProvider.System).WriteAsync(token).ConfigureAwait(false);
                anchorCommit = await source.ArchiveJournal.AppendAsync([anchor], "seal-wave4-catalog", token).ConfigureAwait(false);
                var bytes = await SiloVerifier.ReadExactMetadataAsync(source.Catalog.Stores.Local, anchor.Checkpoint, token).ConfigureAwait(false);
                Assert.IsNotNull(bytes);
                checkpoint = new(anchor.Checkpoint, anchor.CheckpointSha256, bytes);
                captures.Add(await PublishWave4TakeoverCaptureAsync(services, Wave4TakeoverEpoch, 2, token).ConfigureAwait(false));
                captures.Add(await PublishWave4TakeoverCaptureAsync(services, Wave4TakeoverEpoch.AddSeconds(40), 3, token).ConfigureAwait(false));

                var clock = new ArchiveTestClock();
                using var worker = lab.Worker(services, clock);
                var cutoff = await CertifyWave4TakeoverThroughAsync(worker, clock, captures[^1], token).ConfigureAwait(false);
                using var archive = lab.OpenArchive();
                await AssertWave4TakeoverBytesAsync(archive.Objects, checkpoint, token).ConfigureAwait(false);
                var sourceReceipts = new List<CameraAgentSiloArchiveReceipt>();
                long compressedBytes = 0;
                foreach (var capture in captures)
                {
                    var receipt = (await worker.FindAsync(capture.GroupId, Wave4TakeoverRawRevision, token).ConfigureAwait(false))?.Receipt;
                    Assert.IsNotNull(receipt);
                    var proof = await new SiloArchiveVerification(archive, clock).ReadReceiptAsync(Wave4TakeoverReceiptCommit(receipt),
                        new(receipt.GroupId, Wave4TakeoverRawRevision, capture.Position, receipt.PublicationIndex), verifyCopies: true, token).ConfigureAwait(false);
                    CollectionAssert.AreEquivalent(capture.Objects.Select(item => archive.ReplicaOf(item.Locator)).ToArray(),
                        proof.Copies.Select(copy => copy.Locator).ToArray());
                    foreach (var (item, contentType) in new[]
                    {
                        (capture.Raw, "application/octet-stream"),
                        (capture.Evidence, "application/json"),
                        (capture.Manifest, "application/json"),
                    })
                    {
                        var replica = archive.ReplicaOf(item.Locator);
                        var replicaMetadata = await lab.ArchiveAdmin.GetObjectMetadataAsync(new GetObjectMetadataRequest
                        {
                            BucketName = replica.Bucket,
                            Key = replica.Key,
                            VersionId = replica.VersionId,
                        }, token).ConfigureAwait(false);
                        Assert.AreEqual(contentType, replicaMetadata.Headers.ContentType, replica.Key);
                    }
                    sourceReceipts.Add(receipt);
                    var allocated = await lab.Archive.ExecAsync(["du", "-sk", $"/data/{archive.Marker.Bucket}/{capture.Raw.Locator.Key}"], token)
                        .ConfigureAwait(false);
                    Assert.AreEqual(0L, allocated.ExitCode, allocated.Stderr);
                    var physicalBytes = long.Parse(allocated.Stdout.Split('\t')[0], CultureInfo.InvariantCulture) * 1024;
                    compressedBytes += physicalBytes;
                    Assert.IsGreaterThan(0L, physicalBytes);
                    Assert.IsLessThan(capture.Raw.Bytes.LongLength, physicalBytes, "The exact archived frame must occupy fewer blocks than its pixels.");
                }
                Assert.AreEqual(cutoff, sourceReceipts[^1]);
                await File.WriteAllBytesAsync(retainedReceipts, JsonSerializer.SerializeToUtf8Bytes(sourceReceipts, SiloJson.Options), token)
                    .ConfigureAwait(false);
                TestContext.WriteLine(FormattableString.Invariant($"Archived pixels {captures.Sum(c => c.Raw.Bytes.LongLength)} bytes, allocated {compressedBytes} bytes."));
            }

            await lab.Primary.DisposeAsync().ConfigureAwait(false);
            await lab.Maintenance.McAsync(token, "admin", "user", "disable", "archive", lab.ReplicationAccess).ConfigureAwait(false);
            Directory.Delete(sourceState, recursive: true);
            Directory.Delete(lab.PrimaryData, recursive: true);
            var receipts = JsonSerializer.Deserialize<CameraAgentSiloArchiveReceipt[]>(
                await File.ReadAllBytesAsync(retainedReceipts, token).ConfigureAwait(false), SiloJson.Options);
            Assert.IsNotNull(receipts);
            Assert.HasCount(captures.Count, receipts);
            var replacementState = Directory.CreateDirectory(Path.Combine(lab.Root, "replacement-state")).FullName;
            var replacementData = Directory.CreateDirectory(Path.Combine(lab.Root, "replacement-data")).FullName;
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(replacementState).ToArray());
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(replacementData).ToArray());
            SnapshotColdStateDatabase(backup, replacementState, writerDb);
            SnapshotColdStateDatabase(backup, replacementState, rawDb);
            var extracted = await processes.RunAsync("tar", ["--extract", "--file", tar, "--directory", replacementData], token).ConfigureAwait(false);
            Assert.AreEqual(0, extracted.ExitCode, extracted.StandardError);
            CollectionAssert.AreEqual(sealedMetadata, await File.ReadAllBytesAsync(Path.Combine(replacementData, metadata), token).ConfigureAwait(false));
            var replacement = BuildWave4TakeoverPrimary(lab.LocalKeys, lab.Network, lab.Secrets, lab.Owner, replacementData);
            await using var replacementLease = replacement.ConfigureAwait(false);
            await replacement.StartAsync(token).ConfigureAwait(false);
            var docker = new DockerClient(new ProcessRunner());
            Task<ProcessResult> ExecuteAsync(string script) => docker.ExecSiloScriptAsync(replacement.Id, script, token);
            var bucket = lab.Binding.Bucket;
            var replacementEndpoint = new UriBuilder("http", replacement.IpAddress, Port).Uri;
            using (var admin = SiloS3ObjectStore.CreateClient(replacementEndpoint, lab.LocalKeys.Access, lab.LocalKeys.Secret))
            {
                var sealedObjects = await admin.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket }, token).ConfigureAwait(false);
                CollectionAssert.AreEquivalent(new[] { CameraAgentSiloBinding.MarkerKey, CameraAgentSiloBinding.FenceKey, SiloObjectNamespace.SegmentKey(genesis.Position) },
                    sealedObjects.S3Objects.Select(item => item.Key).ToArray());
            }
            var fence = SiloRuntimeProfile.ParseScriptResult(await ExecuteAsync(SiloRuntimeProfile.ReadFenceScript(bucket)).ConfigureAwait(false),
                "current-fence", "sealed writer fence");
            var rotated = await SiloBootstrapStore.ReplaceRecoveredWriterAsync(ExecuteAsync, bucket, 2, lab.LocalKeys.Access,
                lab.Settings["CameraAgent:Silo:AccessKey"]!, token).ConfigureAwait(false);
            lab.Settings["CameraAgent:Silo:AccessKey"] = rotated.AccessKey;
            lab.Settings["CameraAgent:Silo:SecretKey"] = rotated.SecretKey;
            lab.Settings["CameraAgent:Silo:Endpoint"] = replacementEndpoint.AbsoluteUri;
            lab.Settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "false";
            var input = Directory.CreateDirectory(Path.Combine(lab.Root, "takeover")).FullName;
            var witness = Directory.CreateDirectory(Path.Combine(lab.Root, "witness")).FullName;
            await File.WriteAllTextAsync(Path.Combine(input, "archive-admin"), $"{lab.ArchiveKeys.Access}\n{lab.ArchiveKeys.Secret}\n", token)
                .ConfigureAwait(false);
            File.Copy(Path.Combine(lab.Secrets, "root-user"), Path.Combine(input, "root-user"));
            File.Copy(Path.Combine(lab.Secrets, "root-password"), Path.Combine(input, "root-password"));
            var receiptEnd = Wave4TakeoverReceiptCommit(receipts[^1]);
            await File.WriteAllBytesAsync(Path.Combine(input, "input.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                generation = genesis.Position.Generation,
                sequence = genesis.Position.Sequence,
                headSha256 = genesis.Sha256,
                headVersionId = genesis.VersionId,
                lostSourceDaemonId = "wave4-lost-primary",
                receipt = receipts[^1]
            }, SiloJson.Options), token).ConfigureAwait(false);
            var options = new CameraAgentHostOptions { RawIngressRoot = replacementState };
            var activation = DateTimeOffset.UtcNow;
            var configuration = lab.Configuration();
            var opened = JsonSerializer.SerializeToElement(await SiloRecoveryInitializer.OpenAsync(options, configuration, Guid.NewGuid(),
                "wave4-replacement", 1, activation, witness, input, token).ConfigureAwait(false), SiloJson.Options);
            Assert.AreEqual(2, opened.GetProperty("generation").GetInt32());
            Assert.AreEqual(captures.Sum(c => c.Objects.Length), opened.GetProperty("archiveRemaps").GetInt32());
            Assert.AreEqual(receiptEnd.Position, opened.GetProperty("archiveAuthority").GetProperty("prefixEnd")
                .Deserialize<SiloJournalPosition>(SiloJson.Options));
            Assert.IsTrue(opened.GetProperty("archiveAuthority").GetProperty("unknownInterval").GetBoolean());
            var advance = SiloRuntimeProfile.AdvanceFenceScript(bucket, fence.GetProperty("versionId").GetString()!,
                fence.GetProperty("sha256").GetString()!, SiloRuntimeProfile.Fence(Guid.Parse(lab.Binding.InstanceId), rotated.AccessKey, activation, 2));
            SiloRuntimeProfile.ParseScriptResult(await ExecuteAsync(advance).ConfigureAwait(false), "fenced", "replacement writer fence");
            lab.Settings["CameraAgent:Silo:WriterGeneration"] = "2";
            lab.Settings["CameraAgent:Silo:WriterAuthoritySha256"] = opened.GetProperty("authoritySha256").GetString();
            var replacementSeed = new FirstBootPauseIdentity(Guid.NewGuid());
            lab.Settings["CameraAgent:FirstBootPause:Id"] = replacementSeed.Id.ToString("D");
            var paused = await FirstBootStateInitializer.InitializeAsync(options, lab.Configuration(), replacementSeed, token).ConfigureAwait(false);
            Assert.AreEqual(SiloGenerationWitnessRecord.FirstIdentity(2), paused.Version);
            await ResumeWave4TakeoverCaptureAsync(replacementState, replacementSeed, paused.Version, token).ConfigureAwait(false);

            await CheckRequiredWave4TakeoverAnchorAsync(lab, genesis, anchor, anchorCommit.Position, receipts[^1], token).ConfigureAwait(false);
            await lab.Archive.StopAsync(token).ConfigureAwait(false);
            using var reopened = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
            await InitializeSiloLaneRecoveryHostAsync(reopened, lab.Settings, replacementState, new InterruptRawRecovery(), token).ConfigureAwait(false);
            using var reopenedScope = reopened.CreateCameraAgentScope();
            var offline = reopenedScope.ServiceProvider.GetRequiredService<SiloInstalledStorage>();
            await offline.VerifyReadinessAsync(token).ConfigureAwait(false);
            var local = offline.Catalog.Stores.Local;
            await AssertWave4TakeoverBytesAsync(local, checkpoint, token).ConfigureAwait(false);
            foreach (var receipt in receipts)
            {
                var commit = Wave4TakeoverReceiptCommit(receipt);
                Assert.AreEqual(commit, await offline.State.ReadCommittedSegmentAsync(commit.Position, token).ConfigureAwait(false));
                var bytes = await SiloVerifier.ReadExactMetadataAsync(local, new(lab.Binding.StoreId, bucket,
                    SiloObjectNamespace.SegmentKey(commit.Position), commit.VersionId), token).ConfigureAwait(false);
                Assert.IsNotNull(bytes);
                Assert.AreEqual(commit.Sha256, SiloHash.Sha256(bytes));
            }
            var replacementOpening = await offline.State.ReadCommittedSegmentAsync(new(2, 1), token).ConfigureAwait(false);
            Assert.IsNotNull(replacementOpening);
            var openingBytes = await SiloVerifier.ReadExactMetadataAsync(local, new(lab.Binding.StoreId, bucket,
                SiloObjectNamespace.SegmentKey(replacementOpening.Position), replacementOpening.VersionId), token).ConfigureAwait(false);
            Assert.IsNotNull(openingBytes);
            var predecessor = SiloJson.ReadSegment(openingBytes, "replacement opening");
            Assert.AreEqual(receiptEnd.Position, predecessor.Previous);
            Assert.AreEqual(receiptEnd.Sha256, predecessor.PreviousSha256);
            foreach (var capture in captures)
            {
                var result = await offline.Catalog.ReopenAsync(capture.GroupId, Wave4TakeoverRawRevision, token).ConfigureAwait(false);
                Assert.IsTrue(result.Reopenable);
                Assert.IsTrue(result.Items.Where(item => item.Required).All(item => item.ServedFrom?.StoreId == lab.Binding.StoreId));
                foreach (var item in capture.Objects) await AssertWave4TakeoverBytesAsync(local, item, token).ConfigureAwait(false);
            }
            await AssertWave4TakeoverHistoryAsync(offline, captures, token).ConfigureAwait(false);
            var next = await PublishWave4TakeoverCaptureAsync(reopenedScope.ServiceProvider, Wave4TakeoverEpoch.AddSeconds(60), 4, token).ConfigureAwait(false);
            Assert.AreEqual(2L, next.Position.Generation);
            Assert.IsGreaterThanOrEqualTo(paused.Version, next.Sequence);
            await AssertWave4TakeoverHistoryAsync(offline, [.. captures, next], token).ConfigureAwait(false);
        }, deadline.Token).ConfigureAwait(false);
    }

    // Once an earlier journal version is gone, only the independently retained checkpoint can bridge the gap.
    private static async Task CheckRequiredWave4TakeoverAnchorAsync(Wave4TakeoverStores lab, SiloCommittedSegment genesis, SiloAnchorRecord anchor,
        SiloJournalPosition anchorPosition, CameraAgentSiloArchiveReceipt receipt, CancellationToken token)
    {
        using var archive = lab.OpenArchive();
        using var local = new SiloInstalledStore(SiloInstalledSettings.ReadHostConfiguration(lab.Configuration()));
        using var sandbox = SiloStateRoot.Acquire(Path.Combine(lab.Root, "read-only-rebuild"));
        var trusted = new Wave4TakeoverSealedAnchor(anchor, anchorPosition, archive.ReplicaOf(anchor.Checkpoint));
        var writer = SiloWriterEvidence.Empty with { Head = genesis.Position, HeadSha256 = genesis.Sha256 };
        Task<SiloRebuildResult> RebuildAsync(SiloWriterEvidence checkpoint, Wave4TakeoverSealedAnchor seal) =>
            SiloArchiveRecovery.RebuildThroughReceiptAsync(sandbox, lab.Binding, new(local.Store, archive.Objects), archive,
                SiloNoAuthorityEvidence.Instance, seal, checkpoint, receipt, TimeProvider.System, token).AsTask();
        Task DeleteAsync(SiloExactLocator locator) => lab.ArchiveAdmin.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = locator.Bucket,
            Key = locator.Key,
            VersionId = locator.VersionId
        }, token);
        var divergent = await Assert.ThrowsExactlyAsync<SiloConflictException>(() =>
            RebuildAsync(writer with { HeadSha256 = new string('0', 64) }, trusted)).ConfigureAwait(false);
        Assert.AreEqual("silo.archive-recovery-diverged", divergent.Code);
        Assert.IsFalse(File.Exists(sandbox.IndexDatabasePath));
        await DeleteAsync(archive.SegmentLocator(genesis)).ConfigureAwait(false);

        // Reorder the same JSON fields to produce a readable version with the right contents and length but a different digest.
        var original = await SiloVerifier.ReadExactMetadataAsync(archive.Objects, trusted.Copy, token).ConfigureAwait(false);
        Assert.IsNotNull(original);
        using var document = JsonDocument.Parse(original);
        var reordered = document.RootElement.EnumerateObject().Reverse().ToDictionary(property => property.Name, property => property.Value);
        var altered = SiloJson.Serialize(reordered);
        Assert.AreEqual(anchor.CheckpointLength, altered.LongLength);
        Assert.AreNotEqual(anchor.CheckpointSha256, SiloHash.Sha256(altered));
        using var body = new MemoryStream(altered, writable: false);
        var put = await lab.ArchiveAdmin.PutObjectAsync(new PutObjectRequest
        {
            BucketName = trusted.Copy.Bucket,
            Key = trusted.Copy.Key,
            InputStream = body
        }, token).ConfigureAwait(false);
        var substituted = trusted with { Copy = trusted.Copy with { VersionId = put.VersionId } };
        await AssertWave4TakeoverBytesAsync(archive.Objects, new(substituted.Copy, SiloHash.Sha256(altered), altered), token).ConfigureAwait(false);
        var tampered = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => RebuildAsync(writer, substituted)).ConfigureAwait(false);
        Assert.AreEqual("silo.archive-recovery-diverged", tampered.Code);
        Assert.IsFalse(File.Exists(sandbox.IndexDatabasePath));
        var valid = await RebuildAsync(writer, trusted).ConfigureAwait(false);
        Assert.AreEqual("anchor", valid.StartKind);
        Assert.AreEqual(anchor.Covers, valid.Anchor);
        Assert.AreEqual(Wave4TakeoverReceiptCommit(receipt).Position, valid.Authority.PrefixEnd);
        await DeleteAsync(trusted.Copy).ConfigureAwait(false);
        var failure = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => RebuildAsync(writer, trusted)).ConfigureAwait(false);
        Assert.AreEqual("silo.archive-recovery-diverged", failure.Code);
        using var previous = new SiloCatalogIndex(sandbox.IndexDatabasePath, lab.Binding, TimeProvider.System);
        Assert.AreEqual(valid.Authority.PrefixEnd, (await previous.ReadAuthorityAsync(token).ConfigureAwait(false)).PrefixEnd);
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Replacement(sandbox.IndexDatabasePath)));
    }

    private sealed record Wave4TakeoverSealedAnchor(SiloAnchorRecord Anchor, SiloJournalPosition Position, SiloExactLocator Copy) : ISiloAnchorTrust
    {
        public bool IsTrusted(SiloAnchorRecord anchor, SiloJournalPosition position) => Anchor == anchor && Position == position;
        public SiloExactLocator? ReceiptedCopy(SiloAnchorRecord anchor, SiloStoreDescriptor store) =>
            anchor == Anchor && store.StoreId == Copy.StoreId && store.Bucket == Copy.Bucket ? Copy : null;
    }

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("linux")]
    [OSCondition(OperatingSystems.Linux)]
    public async Task Wave4CappedStorageReclaimsOnlyCertifiedCapturesDuringIngestion()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        await WithWave4TakeoverStoresAsync(capped: true, async (lab, token) =>
        {
            await lab.Maintenance.SetupAsync("enable", token).ConfigureAwait(false);
            using var host = new CameraAgentIntegrationFixture();
            var sourceState = Path.Combine(lab.Root, "source-state");
            var seed = new FirstBootPauseIdentity(Guid.Parse(lab.Settings["CameraAgent:FirstBootPause:Id"]!));
            await FirstBootStateInitializer.InitializeAsync(sourceState, 5, seed, token).ConfigureAwait(false);
            await ResumeWave4TakeoverCaptureAsync(sourceState, seed, 1, token).ConfigureAwait(false);
            await InitializeSiloLaneRecoveryHostAsync(host, lab.Settings, sourceState, new InterruptRawRecovery(), token).ConfigureAwait(false);
            using var scope = host.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var storage = services.GetRequiredService<SiloInstalledStorage>();
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
            var local = storage.Catalog.Stores.Local;
            var clock = new ArchiveTestClock();
            var verification = lab.Configuration();
            verification["CameraAgent:SiloArchive:ReplicationEnabled"] = "false";
            using var worker = new SiloArchiveWorker(verification, services, clock, NullLogger<SiloArchiveWorker>.Instance);

            // The actual capped /data mount leaves room for two frames plus journal/metadata growth above the reserves.
            var physical = await ReadPhysicalHeadroomAsync(lab.Primary, token).ConfigureAwait(false);
            Assert.AreEqual(10256L * 1024 * 1024, physical.TotalBytes);
            var targetFree = physical.AvailableBytes - 11 * Wave4TakeoverFrameBytes / 4;
            var reserve = targetFree - SiloDiskBudget.InstallerReserve(physical.TotalBytes);
            Assert.IsGreaterThan(0L, reserve);
            // This budget drives retention reclamation on the capped tmpfs. Admission release checks apply to this budget.
            // Ingress uses storage.DiskBudget and is checked for continued publication during reclamation.
            var budget = new SiloDiskBudget(() => physical, captureReserve: Wave4TakeoverFrameBytes, catalogReserve: reserve, cleanupReserve: 0,
                recoveryMargin: 4096, reclaimCaptureHourBytes: 8 * Wave4TakeoverFrameBytes);
            var retention = new SiloRetention(storage.State, storage.Index, storage.Publisher, storage.Catalog,
                storage.ArchiveJournal, storage.PhysicalState, local, budget, TimeProvider.System);
            await retention.SetPolicyAsync(new(false, [new("raw", ExpireUnderPressure: true, AllowLastCopyExpiry: false)]), token)
                .ConfigureAwait(false);
            static ValueTask<IReadOnlyList<SiloRetentionHold>> NoHolds(CancellationToken _) =>
                ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]);

            var captures = new List<Wave4TakeoverCapture>();
            async Task IngestAsync(int i) =>
                captures.Add(await PublishWave4TakeoverCaptureAsync(services, Wave4TakeoverEpoch.AddSeconds(i * 20), i, token).ConfigureAwait(false));
            async Task ObserveAsync()
            {
                physical = await ReadPhysicalHeadroomAsync(lab.Primary, token).ConfigureAwait(false);
                Assert.IsNotNull(budget.Observe());
            }
            async Task WaitForDrainAsync(long before)
            {
                // Stock Silo drains its trash on service startup. The process restarts on the same mounted tmpfs.
                await lab.Maintenance.McAsync(token, "admin", "service", "restart", "--wait", "source").ConfigureAwait(false);
                await WaitUntilAsync(async () =>
                {
                    await ObserveAsync().ConfigureAwait(false);
                    return physical.TrashBytes == 0 && physical.AvailableBytes > before + Wave4TakeoverFrameBytes / 2;
                }, token).ConfigureAwait(false);
            }

            await IngestAsync(1).ConfigureAwait(false);
            await IngestAsync(2).ConfigureAwait(false);
            await IngestAsync(3).ConfigureAwait(false);
            await ObserveAsync().ConfigureAwait(false);
            Assert.IsLessThan(targetFree, physical.AvailableBytes);
            Assert.IsNotNull(budget.AdmissionRelease);
            var uncertified = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual("disabled", uncertified.State);
            Assert.IsNull(uncertified.VerifiedCutoff);
            using (var archive = lab.OpenArchive())
            {
                // Even a readable native replica is insufficient until the verifier journals its exact copy.
                var last = captures[^1].Raw;
                await WaitUntilAsync(async () =>
                {
                    using var copy = await archive.Objects.OpenVersionAsync(last.Locator.Key, last.Locator.VersionId, token).ConfigureAwait(false);
                    return copy.Status == SiloOpenStatus.Found;
                }, token).ConfigureAwait(false);
                await AssertWave4TakeoverBytesAsync(archive.Objects, last, token).ConfigureAwait(false);
            }
            Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true, NoHolds, worker, token).ConfigureAwait(false));
            foreach (var capture in captures)
                foreach (var item in capture.Objects) await AssertWave4TakeoverBytesAsync(local, item, token).ConfigureAwait(false);

            verification["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
            var certified = await CertifyWave4TakeoverThroughAsync(worker, clock, captures[^1], token).ConfigureAwait(false);
            await IngestAsync(4).ConfigureAwait(false);
            Assert.IsTrue(captures[^1].Position > Wave4TakeoverReceiptCommit(certified).Position);
            Assert.IsNull((await worker.FindAsync(captures[^1].GroupId, Wave4TakeoverRawRevision, token).ConfigureAwait(false))?.Receipt);
            for (var oldest = 0; oldest < 2; oldest++)
            {
                await ObserveAsync().ConfigureAwait(false);
                Assert.IsNotNull(budget.AdmissionRelease);
                var before = physical.AvailableBytes;
                Assert.AreEqual("deleted", await retention.SweepAsync(true, NoHolds, worker, token).ConfigureAwait(false));
                await AssertWave4TakeoverEvictedAsync(storage, worker, captures[oldest], token).ConfigureAwait(false);
                await WaitForDrainAsync(before).ConfigureAwait(false);
            }
            Assert.IsGreaterThanOrEqualTo(targetFree, physical.AvailableBytes);
            Assert.IsNull(budget.AdmissionRelease);
            Assert.IsTrue(budget.IsReclamationPressureActive());
            var beforeSoftReclaim = physical.AvailableBytes;
            Assert.AreEqual("deleted", await retention.SweepAsync(true, NoHolds, worker, token).ConfigureAwait(false));
            Assert.IsNull(budget.AdmissionRelease);
            await AssertWave4TakeoverEvictedAsync(storage, worker, captures[2], token).ConfigureAwait(false);
            await WaitForDrainAsync(beforeSoftReclaim).ConfigureAwait(false);
            // The last capture has reached the archive, but its unverified raw must remain local.
            Assert.IsNull((await worker.FindAsync(captures[^1].GroupId, Wave4TakeoverRawRevision, token).ConfigureAwait(false))?.Receipt);
            Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true, NoHolds, worker, token).ConfigureAwait(false));
            foreach (var capture in captures.Skip(3))
                foreach (var item in capture.Objects) await AssertWave4TakeoverBytesAsync(local, item, token).ConfigureAwait(false);
            await AssertWave4TakeoverHistoryAsync(storage, captures, token, evictedRaw: 3).ConfigureAwait(false);

            certified = await CertifyWave4TakeoverThroughAsync(worker, clock, captures[^1], token).ConfigureAwait(false);
            // Hold the sweep at its real hold-read boundary while the next frame commits through raw ingress.
            var evaluating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ingested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sweep = retention.SweepAsync(true, async ct =>
            {
                evaluating.TrySetResult();
                await ingested.Task.WaitAsync(ct).ConfigureAwait(false);
                return [];
            }, worker, token).AsTask();
            string sweepResult;
            try
            {
                Assert.AreSame(evaluating.Task, await Task.WhenAny(evaluating.Task, sweep).WaitAsync(token).ConfigureAwait(false));
                await IngestAsync(5).ConfigureAwait(false);
                await ObserveAsync().ConfigureAwait(false);
                Assert.IsNull(budget.AdmissionRelease);
                Assert.IsTrue(budget.IsReclamationPressureActive());
                Assert.IsTrue(captures[^1].Position > Wave4TakeoverReceiptCommit(certified).Position);
            }
            finally
            {
                ingested.TrySetResult();
                sweepResult = await sweep.ConfigureAwait(false);
            }
            Assert.AreEqual("deleted", sweepResult);
            await WaitForDrainAsync(physical.AvailableBytes).ConfigureAwait(false);
            Assert.IsGreaterThanOrEqualTo(targetFree, physical.AvailableBytes);
            Assert.IsNull(budget.AdmissionRelease);
            await AssertWave4TakeoverEvictedAsync(storage, worker, captures[3], token).ConfigureAwait(false);
            foreach (var capture in captures.Skip(4))
                foreach (var item in capture.Objects) await AssertWave4TakeoverBytesAsync(local, item, token).ConfigureAwait(false);
            await CertifyWave4TakeoverThroughAsync(worker, clock, captures[^1], token).ConfigureAwait(false);
            await AssertWave4TakeoverHistoryAsync(storage, captures, token, evictedRaw: 4).ConfigureAwait(false);
            TestContext.WriteLine(FormattableString.Invariant($"Retention free bytes {physical.AvailableBytes}, target {targetFree}."));
        }, deadline.Token).ConfigureAwait(false);
    }

    private static async Task ResumeWave4TakeoverCaptureAsync(string stateRoot, FirstBootPauseIdentity seed, long version, CancellationToken token)
    {
        var control = new SqliteCaptureControlStore(Path.Combine(stateRoot, "journal", "raw-ingress.db"), 5, TimeProvider.System);
        await control.BeginAsync(CaptureControlTarget.Running, seed.ResumeKey, version, seed.Actor, FirstBootPauseIdentity.ResumeReason, token,
            firstBootPause: seed).ConfigureAwait(false);
    }

    private static async Task AssertWave4TakeoverEvictedAsync(SiloInstalledStorage storage, SiloArchiveWorker worker, Wave4TakeoverCapture capture,
        CancellationToken token)
    {
        var raw = capture.Raw;
        using var missing = await storage.Catalog.Stores.Local.OpenVersionAsync(raw.Locator.Key, raw.Locator.VersionId, token).ConfigureAwait(false);
        Assert.AreEqual(SiloOpenStatus.NoSuchVersion, missing.Status);
        var role = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Member, capture.RawId, capture.RawRevision), token).ConfigureAwait(false);
        Assert.IsNotNull(role);
        Assert.AreEqual("evicted", role.Locators.Single(copy => copy.Locator == raw.Locator).CopyState);
        var receipt = (await worker.FindAsync(capture.GroupId, Wave4TakeoverRawRevision, token).ConfigureAwait(false))?.Receipt;
        Assert.IsNotNull(receipt);
        using var archived = await worker.ReadAsync(new(receipt, capture.RawId, capture.RawRevision), token).ConfigureAwait(false);
        Assert.AreEqual("reachable", archived.State);
        Assert.AreEqual(raw.Sha256, archived.Sha256);
        Assert.IsNotNull(archived.Content);
        using var bytes = new MemoryStream();
        await archived.Content.CopyToAsync(bytes, token).ConfigureAwait(false);
        var actual = bytes.ToArray();
        Assert.AreEqual(raw.Sha256, SiloHash.Sha256(actual));
        CollectionAssert.AreEqual(raw.Bytes, actual);
        await AssertWave4TakeoverBytesAsync(storage.Catalog.Stores.Local, capture.Manifest, token).ConfigureAwait(false);
        await AssertWave4TakeoverBytesAsync(storage.Catalog.Stores.Local, capture.Evidence, token).ConfigureAwait(false);
    }

    private sealed record Wave4TakeoverObject(SiloExactLocator Locator, string Sha256, byte[] Bytes);
    private sealed record Wave4TakeoverCapture(string GroupId, DateTimeOffset Exposure, long Sequence, SiloJournalPosition Position, string RawId,
        string RawRevision, Wave4TakeoverObject Manifest, Wave4TakeoverObject Raw, Wave4TakeoverObject Evidence)
    {
        internal Wave4TakeoverObject[] Objects => [Manifest, Raw, Evidence];
    }

    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "A fixed seed reproduces each virtual sensor exposure.")]
    private static async Task<Wave4TakeoverCapture> PublishWave4TakeoverCaptureAsync(IServiceProvider services, DateTimeOffset utc, int number,
        CancellationToken token)
    {
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        var accessor = services.GetRequiredService<ICameraAgentConfigurationAccessor>();
        var config = accessor.IsConfigured ? await accessor.WaitForConfigurationAsync(token).ConfigureAwait(false)
            : ConfigureSiloLaneRecovery(services, requireRawFrame: true);
        var color = number % 2 == 0;
        var format = color ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16;
        var sensor = config.Rig.Sensor with
        {
            WidthPixels = Wave4TakeoverWidth,
            HeightPixels = Wave4TakeoverHeight,
            StrideBytes = Wave4TakeoverWidth * 2,
            ColorMode = color ? SensorColorMode.Color : SensorColorMode.Mono,
            PixelFormat = format
        };
        config = config with { Rig = config.Rig with { Sensor = sensor } };
        var pixels = new byte[Wave4TakeoverFrameBytes];
        var random = new Random(number);
        for (var y = 0; y < Wave4TakeoverHeight; y++)
        {
            for (var x = 0; x < Wave4TakeoverWidth; x++)
            {
                var sky = 400 + y / 8 + x / 32 + random.Next(8);
                var bayerOffset = color ? 12 * ((x & 1) + (y & 1)) : 0;
                var sample = sky + bayerOffset + (random.Next(2048) == 0 ? 3000 : 0);
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * Wave4TakeoverWidth + x) * 2), (ushort)sample);
            }
        }
        var exposure = TimeSpan.FromSeconds(1);
        var setpoint = new CaptureSetpoint(exposure, 1, null, null);
        var frame = new CameraFrame(utc, Wave4TakeoverWidth, Wave4TakeoverHeight, format, pixels, new(exposure, setpoint.Gain, 10, "wave4-virtual-sky"));
        var capture = await ingress.AcceptAsync(config, new(new(utc, exposure, CaptureMode.Still, setpoint),
            new(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false), utc, TimeSpan.FromSeconds(20), exposure), token).ConfigureAwait(false);
        Assert.IsNotNull(capture);
        Assert.AreEqual(RawIngressOutcome.Committed, capture.Outcome);
        Assert.AreEqual(format, capture.Manifest.Descriptor.Layout.PixelFormat);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        var id = capture.Manifest.Descriptor.Capture.CaptureId.ToString("N");
        var group = await storage.State.ReadGroupAsync(id, Wave4TakeoverRawRevision, token).ConfigureAwait(false);
        Assert.IsNotNull(group);
        Assert.AreEqual(SiloStagedState.Visible, group.State);
        Assert.IsNotNull(group.JournalPosition);
        var role = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Manifest, id, Wave4TakeoverRawRevision), token).ConfigureAwait(false);
        Assert.IsNotNull(role?.AvailableAt);
        var bytes = await SiloVerifier.ReadExactMetadataAsync(storage.Catalog.Stores.Local, role.AvailableAt, token).ConfigureAwait(false);
        Assert.IsNotNull(bytes);
        Assert.AreEqual(group.ManifestSha256, SiloHash.Sha256(bytes));
        var manifest = SiloJson.ReadManifest(bytes, "wave4 raw capture");
        Assert.AreEqual(utc, manifest.FromUtc);
        Assert.HasCount(2, manifest.Members);
        var raw = manifest.Members.Single(m => m.Role == "raw");
        var evidence = manifest.Members.Single(m => m.Role == "raw-evidence");
        var sidecar = CaptureContractJson.Serialize(capture.Manifest);
        Assert.AreEqual(raw.Sha256, SiloHash.Sha256(pixels));
        Assert.AreEqual(evidence.Sha256, SiloHash.Sha256(sidecar));
        return new(id, utc, group.Draft.Capture!.CaptureSequence, group.JournalPosition.Value, raw.ArtifactId, raw.ArtifactRevision,
            new(role.AvailableAt, group.ManifestSha256!, bytes), new(raw.Locator, raw.Sha256, pixels), new(evidence.Locator, evidence.Sha256, sidecar));
    }

    private static async Task AssertWave4TakeoverBytesAsync(ISiloObjectStore store, Wave4TakeoverObject expected, CancellationToken token)
    {
        var exact = expected.Locator with { StoreId = store.Descriptor.StoreId, Bucket = store.Descriptor.Bucket };
        var proof = await SiloVerifier.ProbeAsync(store, exact, expected.Bytes.LongLength, expected.Sha256, TimeProvider.System,
            captureBytes: true, token).ConfigureAwait(false);
        Assert.AreEqual(SiloProbeStatus.Verified, proof.Status, exact.Key);
        CollectionAssert.AreEqual(expected.Bytes, proof.Bytes, exact.Key);
    }

    private static async Task AssertWave4TakeoverHistoryAsync(SiloInstalledStorage storage, IReadOnlyList<Wave4TakeoverCapture> expected, CancellationToken token,
        int evictedRaw = 0)
    {
        // Drive the installed storage worker's catalog catch-up after the archive worker appended its final receipt.
        var applied = await storage.Catalog.CatchUpAsync(await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false), null, token)
            .ConfigureAwait(false);
        Assert.AreEqual(SiloPrefixEnd.Tail, applied.Reason);
        var rows = await storage.Index.QueryVisibleAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, null, expected.Count + 1, token)
            .ConfigureAwait(false);
        CollectionAssert.AreEqual(expected.OrderBy(c => c.Exposure).Select(c => (c.GroupId, c.Exposure, c.Position, c.Sequence)).ToArray(),
            rows.Select(r => (r.GroupId, r.FromUtc!.Value, r.Position, r.Capture!.CaptureSequence)).ToArray());
        var head = await storage.State.ReadHeadAsync(token).ConfigureAwait(false);
        var authority = await storage.Index.ReadAuthorityAsync(token).ConfigureAwait(false);
        Assert.AreEqual(head.Position, authority.PrefixEnd);
        Assert.IsTrue(authority.CompleteThroughPrefixEnd);
        Assert.IsFalse(authority.UnknownInterval);
        Assert.AreEqual((head.Position, head.Sha256), await storage.Index.ReadCursorAsync(token).ConfigureAwait(false));
        Assert.IsNull(await storage.State.ReadPendingAsync(token).ConfigureAwait(false));
        var verified = await storage.VerifyAsync(token).ConfigureAwait(false);
        Assert.AreEqual(head.Position, new SiloJournalPosition(verified.Generation, verified.Sequence));
        // The installed verifier probes local versions. The catalog can additionally qualify retained archive versions.
        Assert.AreEqual((long)evictedRaw, verified.MissingRoles);
        Assert.AreEqual((long)evictedRaw, verified.FailedRoles);
        Assert.AreEqual(0L, verified.ExpiredRoles + verified.UnavailableRoles + verified.DamagedRoles);
        var roleCount = expected.Sum(capture => (long)capture.Objects.Length);
        Assert.AreEqual(roleCount - evictedRaw, verified.VerifiedRoles);
        if (evictedRaw > 0)
        {
            var allStores = await storage.Index.VerifyHistoryAsync(storage.Catalog.Stores, head.Position!.Value, token).ConfigureAwait(false);
            Assert.AreEqual(roleCount, allStores.VerifiedRoles);
            Assert.AreEqual(0L, allStores.FailedRoles + allStores.ExpiredRoles + allStores.UnavailableRoles);
        }
    }

    private static SiloCommittedSegment Wave4TakeoverReceiptCommit(CameraAgentSiloArchiveReceipt receipt) =>
        new(new(receipt.ReceiptGeneration, receipt.ReceiptSequence), receipt.ReceiptSha256, receipt.ReceiptVersionId);

    private static async Task<CameraAgentSiloArchiveReceipt> CertifyWave4TakeoverThroughAsync(SiloArchiveWorker worker, ArchiveTestClock clock,
        Wave4TakeoverCapture last, CancellationToken token)
    {
        await WaitUntilAsync(async () =>
        {
            clock.AdvanceRetry();
            var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreNotEqual("failed", status.State, status.Reason);
            return status.State == "reachable" && status.BacklogCount == 0 && status.VerifiedCutoff?.GroupId == last.GroupId;
        }, token).ConfigureAwait(false);
        var receipt = worker.Status.VerifiedCutoff!;
        Assert.AreEqual(last.Position, new SiloJournalPosition(receipt.PublicationGeneration, receipt.PublicationSequence));
        return receipt;
    }

    private sealed record Wave4TakeoverStores(string Root, INetwork Network, IContainer Primary, IContainer Archive, string PrimaryData,
        string Secrets, string Owner, (string Access, string Secret) LocalKeys, (string Access, string Secret) ArchiveKeys,
        string ReplicationAccess, SiloStorageBinding Binding, Dictionary<string, string?> Settings, AmazonS3Client ArchiveAdmin, ArchiveMaintenance Maintenance)
    {
        internal IConfigurationRoot Configuration() => new ConfigurationBuilder().AddInMemoryCollection(Settings).Build();
        internal SiloArchiveStore OpenArchive() => SiloArchiveStore.Create(Configuration().GetSection("CameraAgent:SiloArchive"), TimeProvider.System);
        internal SiloArchiveWorker Worker(IServiceProvider services, ArchiveTestClock clock) =>
            new(Configuration(), services, clock, NullLogger<SiloArchiveWorker>.Instance);
    }

    [SupportedOSPlatform("linux")]
    private static async Task WithWave4TakeoverStoresAsync(bool capped, Func<Wave4TakeoverStores, CancellationToken, Task> exercise, CancellationToken token)
    {
        using var directory = new ArchiveTestDirectory();
        var root = directory.Path;
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance), CameraAgentSiloBinding.BucketFor(instance));
        var network = new NetworkBuilder().WithName($"hvo-wave4-{instance:N}").WithCreateParameterModifier(p => p.Internal = true).Build();
        await using var networkLease = network.ConfigureAwait(false);
        await network.CreateAsync(token).ConfigureAwait(false);
        var tls = Directory.CreateDirectory(Path.Combine(root, "archive-tls")).FullName;
        var secrets = Directory.CreateDirectory(Path.Combine(root, "secrets")).FullName;
        var ca = Directory.CreateDirectory(Path.Combine(secrets, "certs", "CAs"));
        var caFile = Path.Combine(ca.FullName, "archive.pem");
        var archiveKeys = ArchiveKeys();
        var archive = Wave4TakeoverStockBuilder(archiveKeys, network, tls)
            .WithEnvironment("MINIO_COMPRESSION_ENABLE", "on")
            .WithEnvironment("MINIO_COMPRESSION_MIME_TYPES", "application/octet-stream,application/json")
            .Build();
        await using var archiveLease = archive.ConfigureAwait(false);
        await archive.StartAsync(token).ConfigureAwait(false);
        var endpoint = new UriBuilder("https", archive.IpAddress, Port).Uri;
        var authority = await CreateArchiveCertificatesAsync(endpoint, tls, caFile, token).ConfigureAwait(false);
        await archive.StopAsync(token).ConfigureAwait(false);
        await archive.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(endpoint.Host, archive.IpAddress);
        using var transport = new SiloArchiveTransport(authority);
        using var archiveAdmin = SiloS3ObjectStore.CreateClient(endpoint, archiveKeys.Access, archiveKeys.Secret, transport);
        var archiveBucket = $"archive-{instance:N}";
        var archiveId = $"silo-archive-{instance:N}";
        await CreateArchiveBucketAsync(archiveAdmin, archiveBucket, token).ConfigureAwait(false);

        var localKeys = ArchiveKeys();
        await File.WriteAllTextAsync(Path.Combine(secrets, "root-user"), localKeys.Access, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(secrets, "root-password"), localKeys.Secret, token).ConfigureAwait(false);
        var data = Directory.CreateDirectory(Path.Combine(root, "primary-data")).FullName;
        var owner = await ReadDirectoryOwnerAsync(data, token).ConfigureAwait(false);
        var primary = BuildWave4TakeoverPrimary(localKeys, network, secrets, owner, capped ? null : data);
        await using var primaryLease = primary.ConfigureAwait(false);
        await primary.StartAsync(token).ConfigureAwait(false);
        var source = new UriBuilder("http", primary.IpAddress, Port).Uri;
        using var primaryAdmin = SiloS3ObjectStore.CreateClient(source, localKeys.Access, localKeys.Secret);
        var docker = new DockerClient(new ProcessRunner());
        var writer = await SiloBootstrapStore.AdoptAsync(script => docker.ExecSiloScriptAsync(primary.Id, script, token), binding.Bucket, 1,
            localKeys.Access, token).ConfigureAwait(false);
        await InstallBindingAsync(primaryAdmin, binding, writer.AccessKey, token).ConfigureAwait(false);
        var reader = ArchiveKeys();
        var replica = ArchiveKeys();
        var maintenance = await ArchiveMaintenance.CreateAsync(primary, root, binding, archiveBucket, archiveId, caFile,
            Origin(source, localKeys), Origin(endpoint, archiveKeys), Origin(endpoint, replica), Origin(endpoint, reader), token).ConfigureAwait(false);
        await maintenance.McAsync(token, "admin", "user", "add", "archive", replica.Access, replica.Secret).ConfigureAwait(false);
        await maintenance.McAsync(token, "admin", "user", "add", "archive", reader.Access, reader.Secret).ConfigureAwait(false);
        var settings = InstalledSettings(binding, source, writer, Guid.NewGuid(), RandomHex(24));
        settings["CameraAgent:SiloArchive:Endpoint"] = endpoint.AbsoluteUri;
        settings["CameraAgent:SiloArchive:AuthorityPem"] = authority;
        settings["CameraAgent:SiloArchive:StoreId"] = archiveId;
        settings["CameraAgent:SiloArchive:Bucket"] = archiveBucket;
        settings["CameraAgent:SiloArchive:SourceBindingId"] = binding.BindingId;
        settings["CameraAgent:SiloArchive:AccessKey"] = reader.Access;
        settings["CameraAgent:SiloArchive:SecretKey"] = reader.Secret;
        settings["CameraAgent:SiloArchive:CustodyAccessKey"] = archiveKeys.Access;
        settings["CameraAgent:SiloArchive:CustodySecretKey"] = archiveKeys.Secret;
        settings["CameraAgent:SiloArchive:ReadScratchRoot"] = root;
        settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
        await exercise(new(root, network, primary, archive, data, secrets, owner, localKeys, archiveKeys, replica.Access, binding, settings, archiveAdmin, maintenance),
            token).ConfigureAwait(false);
    }

    private static IContainer BuildWave4TakeoverPrimary((string Access, string Secret) keys, INetwork network, string secrets, string owner, string? data)
    {
        var builder = Wave4TakeoverStockBuilder(keys, network, Path.Combine(secrets, "certs"))
            .WithBindMount(secrets, "/run/hvo-silo", AccessMode.ReadOnly)
            .WithEnvironment("MC_CONFIG_DIR", "/tmp/mcli");
        return data is null
            ? builder.WithCreateParameterModifier(p => p.HostConfig!.Tmpfs = new Dictionary<string, string> { ["/data"] = "rw,size=10256m" }).Build()
            : builder.WithBindMount(data, "/data").WithCreateParameterModifier(p => p.User = owner).Build();
    }

    private static ContainerBuilder Wave4TakeoverStockBuilder((string Access, string Secret) keys, INetwork network, string certificates) =>
        new ContainerBuilder(StockImage)
            .WithNetwork(network)
            .WithBindMount(certificates, "/tmp/.minio/certs", AccessMode.ReadOnly)
            .WithEnvironment("MINIO_ROOT_USER", keys.Access)
            .WithEnvironment("MINIO_ROOT_PASSWORD", keys.Secret)
            .WithEnvironment("MINIO_BROWSER", "off")
            .WithEnvironment("MINIO_FS_OSYNC", "on")
            .WithEnvironment("MINIO_SCANNER_CYCLE", "1s")
            .WithEnvironment("MINIO_SCANNER_SPEED", "fastest")
            .WithCommand("server", "/data", "--address", ":9000")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(Port));
}
