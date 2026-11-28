using System.Diagnostics;
using System.Formats.Tar;
using System.Text.Json;
using Amazon.S3.Model;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Storage;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task RecoveredStockWriterReopensHistoryAndIssuesInWitnessedGeneration()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Stock writer recovery requires Linux volume ownership.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var dataRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "silo")).FullName;
        var stateRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "state")).FullName;
        var witnessRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "backup-witness")).FullName;
        var recoveredOptions = new CameraAgentHostOptions { RawIngressRoot = stateRoot };
        var orbitalSettings = OrbitalElementsServiceCollectionExtensions.CreateStoreSettings(recoveredOptions);
        var owner = await ReadDirectoryOwnerAsync(dataRoot, token).ConfigureAwait(false);
        var access = RandomHex(12);
        var secret = RandomHex(24);
        var id = Guid.NewGuid();
        var binding = new SiloStorageBinding(id.ToString("D"), CameraAgentSiloBinding.StoreIdFor(id), CameraAgentSiloBinding.BucketFor(id));
        var primary = BuildStockContainer(access, secret, "on", dataRoot: dataRoot, user: owner);
        (string Access, string Secret) formerWriter;
        string first;
        DateTimeOffset? providerFloor;
        await using (primary.ConfigureAwait(false))
        {
            await primary.StartAsync(token).ConfigureAwait(false);
            using var initial = SiloS3ObjectStore.CreateClient(Endpoint(primary), access, secret);
            await CreateVersionedBucketAsync(initial, binding.Bucket, token).ConfigureAwait(false);
            formerWriter = await CreateWriterAsync(primary, binding, token).ConfigureAwait(false);
            await InstallBindingAsync(initial, binding, formerWriter.Access, token).ConfigureAwait(false);
            first = await AcceptColdBackupCaptureAsync(stateRoot,
                InstalledSettings(binding, Endpoint(primary), formerWriter, Guid.NewGuid(), RandomHex(24)), token).ConfigureAwait(false);
            using var orbital = new SqliteOrbitalElementsStore(orbitalSettings, TimeProvider.System, NullLogger<SqliteOrbitalElementsStore>.Instance);
            var attempt = await orbital.TryBeginAttemptAsync("before-replacement", OrbitalAttemptTrigger.Manual, token).ConfigureAwait(false);
            Assert.AreEqual(OrbitalAdmissionStatus.Admitted, attempt.Status);
            await orbital.RecordHaltAsync(attempt.AttemptId!, 503, "provider-rejected-post-cutoff", token).ConfigureAwait(false);
            providerFloor = (await orbital.GetStateAsync(token).ConfigureAwait(false)).NextPermittedAttemptUtc;
            Assert.IsNotNull(providerFloor);
            await primary.StopAsync(token).ConfigureAwait(false);
        }

        var recovered = BuildStockContainer(access, secret, "on", dataRoot: dataRoot, user: owner);
        await using var recoveredLease = recovered.ConfigureAwait(false);
        await recovered.StartAsync(token).ConfigureAwait(false);
        var removed = await recovered.ExecAsync(["/bin/sh", "-c", $$"""
            export MC_HOST_fixture="http://${MINIO_ROOT_USER}:${MINIO_ROOT_PASSWORD}@127.0.0.1:9000"
            mcli admin accesskey rm fixture/ '{{formerWriter.Access}}'
            """], token).ConfigureAwait(false);
        Assert.AreEqual(0L, removed.ExitCode, "The previous writer credential must be removed.");
        var replacementWriter = await CreateWriterAsync(recovered, binding, token).ConfigureAwait(false);
        using var admin = SiloS3ObjectStore.CreateClient(Endpoint(recovered), access, secret);
        var descriptor = new SiloStoreDescriptor(binding.StoreId, binding.Bucket, SiloStoreClass.Local, SiloRetrieval.Online,
            PersistenceQualified: true);
        using var oldClient = SiloS3ObjectStore.CreateClient(Endpoint(recovered), formerWriter.Access, formerWriter.Secret);
        var oldStore = new SiloS3ObjectStore(oldClient, descriptor, TimeSpan.FromSeconds(10));
        await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(() =>
            oldStore.PutCreateOnlyAsync(Put("p/full/retired-writer", "stale writer"u8.ToArray()), token).AsTask()).ConfigureAwait(false);

        string proof;
        var floor = SiloGenerationWitnessRecord.FirstIdentity(2);
        using (var recoveryState = SiloStateRoot.Acquire(Path.Combine(stateRoot, ".silo")))
        using (var client = SiloS3ObjectStore.CreateClient(Endpoint(recovered), replacementWriter.Access, replacementWriter.Secret))
        {
            var state = new SiloPublicationState(recoveryState.PublicationDatabasePath, binding, TimeProvider.System);
            var oldHead = await state.ReadHeadAsync(token).ConfigureAwait(false);
            var genesis = await state.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
            Assert.IsNotNull(genesis);
            var store = new SiloS3ObjectStore(client, descriptor, TimeSpan.FromSeconds(10));
            using var writer = new SiloJournalWriter(state, recoveryState.Spool, store, binding, TimeProvider.System);
            var witnesses = new SiloGenerationWitnesses(binding, Guid.NewGuid(),
                [new SiloBackupGenerationLedger("backup-target", PhysicalRoot.Open(witnessRoot))]);
            await witnesses.ReserveAsync(0, Guid.NewGuid(), "source-daemon", genesis.Sha256, token).ConfigureAwait(false);
            var opened = await witnesses.OpenAfterFenceAsync(writer, oldHead, Guid.NewGuid(), "replacement-daemon",
                new Dictionary<string, long>
                {
                    ["capture-sequence"] = floor,
                    ["capture-control-version"] = floor
                }, token).ConfigureAwait(false);
            Assert.AreEqual(new SiloJournalPosition(2, 1), opened.Opening.Position);
            proof = await SiloLocalGenerationAuthority.WriteAsync(recoveryState.Root, opened.Evidence, token).ConfigureAwait(false);
        }
        await admin.PutObjectAsync(new PutObjectRequest
        {
            BucketName = binding.Bucket,
            Key = CameraAgentSiloBinding.FenceKey,
            ContentBody = JsonSerializer.Serialize(new
            {
                format = CameraAgentSiloBinding.FenceFormat,
                instanceId = binding.InstanceId,
                storageBindingId = binding.BindingId,
                writerGeneration = 2,
                writerAccessKeyId = replacementWriter.Access
            })
        }, token).ConfigureAwait(false);
        var seed = new FirstBootPauseIdentity(Guid.NewGuid());
        var settings = InstalledSettings(binding, Endpoint(recovered), replacementWriter, seed.Id, RandomHex(24));
        settings["CameraAgent:Silo:WriterGeneration"] = "2";
        settings["CameraAgent:Silo:WriterAuthoritySha256"] = proof;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var paused = await FirstBootStateInitializer.InitializeAsync(recoveredOptions, configuration, seed, token).ConfigureAwait(false);
        Assert.AreEqual(floor, paused.Version);
        Assert.IsTrue(paused.InForce);
        Assert.AreEqual(paused,
            await FirstBootStateInitializer.InitializeAsync(recoveredOptions, configuration, seed, token).ConfigureAwait(false));
        using (var orbital = new SqliteOrbitalElementsStore(orbitalSettings, TimeProvider.System, NullLogger<SqliteOrbitalElementsStore>.Instance))
        {
            var attempt = await orbital.TryBeginAttemptAsync("after-replacement", OrbitalAttemptTrigger.Manual, token).ConfigureAwait(false);
            Assert.AreEqual(OrbitalAdmissionStatus.Halted, attempt.Status);
            Assert.AreEqual("provider-rejected-post-cutoff", attempt.Halt!.Reason);
            Assert.AreEqual(providerFloor, attempt.NextPermittedAttemptUtc);
        }
        using (var weather = new SqliteSwpcStore(SpaceWeatherServiceCollectionExtensions.CreateStoreSettings(recoveredOptions),
            NullLogger<SqliteSwpcStore>.Instance))
        {
            var held = await weather.ReadAsync(DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            Assert.AreEqual("space-weather.recovery-provider-authority-unknown", held.ProviderHalt!.ReasonCode);
        }
        var control = new SqliteCaptureControlStore(Path.Combine(stateRoot, "journal", "raw-ingress.db"), 5, TimeProvider.System);
        await Assert.ThrowsExactlyAsync<CaptureControlConflictException>(() =>
            control.BeginAsync(CaptureControlTarget.Running, "stale-source-resume", 1, "operator", null, token, firstBootPause: seed))
            .ConfigureAwait(false);
        await control.BeginAsync(CaptureControlTarget.Running, seed.ResumeKey, floor, seed.Actor,
            FirstBootPauseIdentity.ResumeReason, token, firstBootPause: seed).ConfigureAwait(false);

        var next = await AcceptColdBackupCaptureAsync(stateRoot, settings, token).ConfigureAwait(false);
        Assert.AreNotEqual(first, next);
        using var raw = await OpenRawJournalAsync(stateRoot, token).ConfigureAwait(false);
        using var captures = raw.CreateCommand();
        captures.CommandText = "SELECT MAX(capture_sequence) FROM raw_captures;";
        Assert.AreEqual(floor, await captures.ExecuteScalarAsync(token).ConfigureAwait(false));
        using var rebuiltState = SiloStateRoot.Acquire(Path.Combine(stateRoot, ".silo"));
        using var rebuiltClient = SiloS3ObjectStore.CreateClient(Endpoint(recovered), replacementWriter.Access, replacementWriter.Secret);
        var rebuiltStore = new SiloS3ObjectStore(rebuiltClient, descriptor, TimeSpan.FromSeconds(10));
        var stores = new SiloStoreSet(rebuiltStore);
        var authority = SiloLocalGenerationAuthority.Read(rebuiltState.Root, binding, 2, proof);
        var writerState = new SiloPublicationState(rebuiltState.PublicationDatabasePath, binding, TimeProvider.System);
        var evidence = await writerState.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        var rebuilt = await SiloCatalog.RebuildAsync(rebuiltState, binding, stores, authority, SiloNoAuthorityEvidence.Instance,
            TimeProvider.System, new(rebuiltStore, Writer: evidence), token).ConfigureAwait(false);
        Assert.AreEqual(evidence.Head, rebuilt.Authority.PrefixEnd);
        using var catalogIndex = new SiloCatalogIndex(rebuiltState.IndexDatabasePath, binding, TimeProvider.System);
        var catalog = new SiloCatalog(catalogIndex, stores, authority);
        Assert.IsTrue((await catalog.ReopenAsync(first, "raw-1", token).ConfigureAwait(false)).Reopenable);
        Assert.IsTrue((await catalog.ReopenAsync(next, "raw-1", token).ConfigureAwait(false)).Reopenable);
        TestContext.WriteLine(FormattableString.Invariant($"Witnessed generation 2 admitted capture sequence {floor}."));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task FailedStockReplacementPreservesTheRetainedVolumeAndColdVersionCutoff()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The pinned runtime/volume recovery uses Linux ownership.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var sourceRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "primary")).FullName;
        var emptyRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "replacement")).FullName;
        var owner = await ReadDirectoryOwnerAsync(sourceRoot, token).ConfigureAwait(false);
        var access = RandomHex(12);
        var secret = RandomHex(24);
        var initial = Put(Key, "backed-up-version"u8.ToArray());
        var after = Put("p/full/after-cutoff", "newer-primary-version"u8.ToArray());
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var descriptor = new SiloStoreDescriptor(binding.StoreId, binding.Bucket, SiloStoreClass.Local, SiloRetrieval.Online,
            PersistenceQualified: true);
        var stateRoot = Path.Combine(directory.Path, "state");
        var recoveredState = Directory.CreateDirectory(Path.Combine(directory.Path, "recovered-state")).FullName;

        var primary = BuildStockContainer(access, secret, "on", dataRoot: sourceRoot, user: owner);
        await using var primaryLifetime = primary.ConfigureAwait(false);
        await primary.StartAsync(token).ConfigureAwait(false);
        using var sourceClient = SiloS3ObjectStore.CreateClient(Endpoint(primary), access, secret);
        await CreateVersionedBucketAsync(sourceClient, binding.Bucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(primary, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(sourceClient, binding, writer.Access, token).ConfigureAwait(false);
        var settings = InstalledSettings(binding, Endpoint(primary), writer, Guid.NewGuid(), RandomHex(24));
        var source = new SiloS3ObjectStore(sourceClient, descriptor, TimeSpan.FromSeconds(10));
        var first = await source.PutCreateOnlyAsync(initial, token).ConfigureAwait(false);
        Assert.IsNotNull(first.VersionId);
        var firstCapture = await AcceptColdBackupCaptureAsync(stateRoot, settings, token).ConfigureAwait(false);
        var pause = Stopwatch.StartNew();
        await primary.StopAsync(token).ConfigureAwait(false);
        var coldArchive = Path.Combine(directory.Path, "cutoff.tar");
        await TarFile.CreateFromDirectoryAsync(sourceRoot, coldArchive, includeBaseDirectory: false, token).ConfigureAwait(false);
        var publicationPath = Path.Combine(".silo", SiloStateRoot.PublicationDatabaseFileName);
        var admissionPath = Path.Combine("journal", "raw-ingress.db");
        var stagedDatabaseBytes = SnapshotColdStateDatabase(stateRoot, recoveredState, publicationPath) +
                                  SnapshotColdStateDatabase(stateRoot, recoveredState, admissionPath);
        var cutoff = DateTimeOffset.UtcNow;
        await primary.StartAsync(token).ConfigureAwait(false);
        pause.Stop();
        using var laterClient = SiloS3ObjectStore.CreateClient(Endpoint(primary), access, secret);
        var laterStore = new SiloS3ObjectStore(laterClient, descriptor, TimeSpan.FromSeconds(10));
        var later = await laterStore.PutCreateOnlyAsync(after, token).ConfigureAwait(false);
        Assert.IsNotNull(later.VersionId);
        settings["CameraAgent:Silo:Endpoint"] = Endpoint(primary).AbsoluteUri;
        var newerCapture = await AcceptColdBackupCaptureAsync(stateRoot, settings, token).ConfigureAwait(false);
        var laterUtc = DateTimeOffset.UtcNow;
        await primary.StopAsync(token).ConfigureAwait(false);

        var failed = BuildStockContainer(access, secret, "on", dataRoot: sourceRoot, user: owner, entrypoint: "/hvo-missing-entrypoint");
        await using (failed.ConfigureAwait(false))
        {
            var failure = await Assert.ThrowsAsync<Exception>(() => failed.StartAsync(token)).ConfigureAwait(false);
            StringAssert.Contains(failure.Message, "/hvo-missing-entrypoint", StringComparison.Ordinal);
        }
        var retainedRecovery = Stopwatch.StartNew();
        var repaired = BuildStockContainer(access, secret, "on", dataRoot: sourceRoot, user: owner);
        await using (repaired.ConfigureAwait(false))
        {
            await repaired.StartAsync(token).ConfigureAwait(false);
            using var repairedClient = SiloS3ObjectStore.CreateClient(Endpoint(repaired), access, secret);
            var repairedStore = new SiloS3ObjectStore(repairedClient, descriptor, TimeSpan.FromSeconds(10));
            await VerifyAsync(repairedStore, descriptor, first.VersionId, initial, token).ConfigureAwait(false);
            await VerifyAsync(repairedStore, descriptor, later.VersionId, after, token).ConfigureAwait(false);
            await VerifyColdBackupHistoryAsync(stateRoot, binding, repairedStore, firstCapture, newerCapture, true, token)
                .ConfigureAwait(false);
        }
        retainedRecovery.Stop();

        // No source container is running. Unpack the fixed checkpoint to a separate empty root and compare exact IDs.
        var coldRecovery = Stopwatch.StartNew();
        await TarFile.ExtractToDirectoryAsync(coldArchive, emptyRoot, overwriteFiles: false, token).ConfigureAwait(false);
        var replacement = BuildStockContainer(access, secret, "on", dataRoot: emptyRoot, user: owner);
        await using var replacementLifetime = replacement.ConfigureAwait(false);
        await replacement.StartAsync(token).ConfigureAwait(false);
        using var recoveredClient = SiloS3ObjectStore.CreateClient(Endpoint(replacement), access, secret);
        var recovered = new SiloS3ObjectStore(recoveredClient, descriptor, TimeSpan.FromSeconds(10));
        await VerifyAsync(recovered, descriptor, first.VersionId, initial, token).ConfigureAwait(false);
        using var missing = await recovered.OpenVersionAsync(after.Key, later.VersionId, token).ConfigureAwait(false);
        Assert.AreEqual(SiloOpenStatus.NoSuchVersion, missing.Status);
        await VerifyColdBackupHistoryAsync(recoveredState, binding, recovered, firstCapture, newerCapture, false, token).ConfigureAwait(false);
        TestContext.WriteLine(FormattableString.Invariant(
            $"backup_pause_ms={pause.Elapsed.TotalMilliseconds:F1} retained_repair_ms={retainedRecovery.Elapsed.TotalMilliseconds:F1} empty_volume_recovery_ms={coldRecovery.Elapsed.TotalMilliseconds:F1} cutoff_staleness_ms={(laterUtc - cutoff).TotalMilliseconds:F1} temporary_bytes={new FileInfo(coldArchive).Length + stagedDatabaseBytes} gap_admissions=1"));
    }

    private static long SnapshotColdStateDatabase(string originalRoot, string recoveredRoot, string relative)
    {
        var original = Path.Combine(originalRoot, relative);
        var recovered = Path.Combine(recoveredRoot, relative);
        Assert.IsTrue(File.Exists(original));
        Directory.CreateDirectory(Path.GetDirectoryName(recovered)!);
        using (var live = OpenArchiveCheckpoint(original))
        using (var checkpoint = OpenArchiveCheckpoint(recovered))
            live.BackupDatabase(checkpoint);
        return new FileInfo(recovered).Length;
    }

    private static async Task<string> AcceptColdBackupCaptureAsync(string root, Dictionary<string, string?> settings, CancellationToken token)
    {
        using var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
        await InitializeSiloLaneRecoveryHostAsync(host, settings, root, new InterruptRawRecovery(), token).ConfigureAwait(false);
        using var scope = host.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var config = ConfigureSiloLaneRecovery(services, requireRawFrame: true);
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        var accepted = await ingress.AcceptAsync(config, RecoverySubmission(), token).ConfigureAwait(false);
        Assert.IsNotNull(accepted);
        Assert.AreEqual(RawIngressOutcome.Committed, accepted.Outcome);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        return accepted.Manifest.Descriptor.Capture.CaptureId.ToString("N");
    }

    private static async Task VerifyColdBackupHistoryAsync(string root, SiloStorageBinding binding, SiloS3ObjectStore store,
        string backedUp, string later, bool expectedLater, CancellationToken token)
    {
        using var stateRoot = SiloStateRoot.Acquire(Path.Combine(root, ".silo"));
        var state = new SiloPublicationState(stateRoot.PublicationDatabasePath, binding, TimeProvider.System);
        var writer = await state.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        var stores = new SiloStoreSet(store);
        var authority = SiloNoAuthorityEvidence.Instance;
        var result = await SiloCatalog.RebuildAsync(stateRoot, binding, stores, authority, authority, TimeProvider.System,
            new(store, SourceMayBeIncomplete: !expectedLater, Writer: writer), token).ConfigureAwait(false);
        Assert.AreEqual(writer.Head, result.Authority.PrefixEnd);
        Assert.AreEqual(!expectedLater, result.Authority.UnknownInterval);
        using var index = new SiloCatalogIndex(stateRoot.IndexDatabasePath, binding, TimeProvider.System);
        var catalog = new SiloCatalog(index, stores, authority);
        Assert.IsTrue((await catalog.ReopenAsync(backedUp, "raw-1", token).ConfigureAwait(false)).Reopenable);
        Assert.AreEqual(expectedLater, (await catalog.ReopenAsync(later, "raw-1", token).ConfigureAwait(false)).Reopenable);
        using var db = await OpenRawJournalAsync(root, token).ConfigureAwait(false);
        using var admissions = db.CreateCommand();
        admissions.CommandText = "SELECT COUNT(*) FROM raw_captures";
        Assert.AreEqual(expectedLater ? 2L : 1L, (long)(await admissions.ExecuteScalarAsync(token).ConfigureAwait(false))!);
    }

    private static async Task<string> ReadDirectoryOwnerAsync(string path, CancellationToken token)
    {
        var start = new ProcessStartInfo("stat") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("--format=%u:%g");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not read disposable volume ownership.");
        var owner = await process.StandardOutput.ReadToEndAsync(token).ConfigureAwait(false);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        Assert.AreEqual(0, process.ExitCode);
        return owner.Trim();
    }
}
