using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("linux")]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StockArchiveTakeoverOpensAndReplicatesAnExactNewGeneration(bool primaryLost)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var root = directory.Path;
        var primaryVolume = Directory.CreateDirectory(Path.Combine(root, "primary-volume")).FullName;
        var restoredVolume = Directory.CreateDirectory(Path.Combine(root, "restored-volume")).FullName;
        var sourceState = Directory.CreateDirectory(Path.Combine(root, "primary-state")).FullName;
        var targetState = Directory.CreateDirectory(Path.Combine(root, "replacement-state", ".silo")).Parent!.FullName;
        var input = Directory.CreateDirectory(Path.Combine(root, "takeover")).FullName;
        var witness = Directory.CreateDirectory(Path.Combine(root, "witness")).FullName;
        var instance = Guid.NewGuid();
        var operation = Guid.NewGuid();
        const string sourceDaemon = "primary-daemon";
        const string targetDaemon = "replacement-daemon";
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var archiveId = $"silo-archive-{Guid.NewGuid():N}";
        var archiveBucket = $"archive-{instance:N}";
        var sourceKeys = ArchiveKeys();
        var archiveKeys = ArchiveKeys();
        var formerReplica = ArchiveKeys();
        var reader = ArchiveKeys();
        var replacementReplica = (Access: RandomHex(12), Secret: @"stock-test/+@:#?\-credential");
        var network = new NetworkBuilder().WithName($"hvo-silo-takeover-{instance:N}").Build();
        await using var networkLifetime = network.ConfigureAwait(false);
        await network.CreateAsync(token).ConfigureAwait(false);

        var paths = InstallationPaths.Create(Path.Combine(root, "product"), instance, ProductionCatalog.DefaultCatalogId);
        var cameraSecrets = Path.Combine(paths.ConfigRoot, "secrets");
        SafeFileSystem.CreateOwnerDirectory(cameraSecrets);
        var certificates = Directory.CreateDirectory(Path.Combine(root, "archive-tls")).FullName;
        Directory.CreateDirectory(Path.Combine(certificates, "CAs"));
        var secrets = SiloRuntimeProfile.RootSecretsDirectory(paths);
        var siloCa = Directory.CreateDirectory(Path.Combine(secrets, "certs", "CAs")).FullName;
        var caFile = Path.Combine(siloCa, "archive.pem");
        var target = BuildStockContainer(archiveKeys.Access, archiveKeys.Secret, "on", network, certificates);
        await using var archiveLifetime = target.ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        var archiveEndpoint = new UriBuilder("https", target.IpAddress, Port).Uri;
        var authority = await CreateArchiveCertificatesAsync(archiveEndpoint, certificates, caFile, token).ConfigureAwait(false);
        SafeFileSystem.WriteTextAtomic(Path.Combine(cameraSecrets, "CameraAgent__SiloArchive__AccessKey"), reader.Access);
        SafeFileSystem.WriteTextAtomic(Path.Combine(cameraSecrets, "CameraAgent__SiloArchive__AuthorityPem"), authority);
        var request = new SiloCommandRequest(SiloCommandKind.ActivateRecovery, instance, paths.ProductRoot, Json: true)
        {
            ArchiveAdminCredentialFile = CredentialFile("archive-admin", archiveKeys),
            FormerReplicationCredentialFile = CredentialFile("former-replication", formerReplica),
            ReplacementReplicationCredentialFile = CredentialFile("replacement-replication", replacementReplica)
        };
        var archive = new CameraAgentLifecycleManager.SiloArchiveRetirement(archiveId, archiveBucket,
            archiveEndpoint.GetLeftPart(UriPartial.Authority), SiloArchiveProbe.AuthoritySha256(authority), formerReplica.Access);
        var docker = new DockerClient(new ProcessRunner());
        await target.StopAsync(token).ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        using var transport = new SiloArchiveTransport(authority);
        using var archiveAdmin = SiloS3ObjectStore.CreateClient(archiveEndpoint, archiveKeys.Access, archiveKeys.Secret, transport);
        await CreateArchiveBucketAsync(archiveAdmin, archiveBucket, token).ConfigureAwait(false);

        var user = await ReadDirectoryOwnerAsync(primaryVolume, token).ConfigureAwait(false);
        var source = BuildStockContainer(sourceKeys.Access, sourceKeys.Secret, "on", network, Path.Combine(secrets, "certs"),
            primaryVolume, user, recoverySecrets: secrets);
        await using var sourceLifetime = source.ConfigureAwait(false);
        SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, "root-user"), sourceKeys.Access);
        SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, "root-password"), sourceKeys.Secret);
        await source.StartAsync(token).ConfigureAwait(false);
        var endpoint = new UriBuilder("http", source.IpAddress, Port).Uri;
        using var sourceAdmin = SiloS3ObjectStore.CreateClient(endpoint, sourceKeys.Access, sourceKeys.Secret);
        var seeded = await SiloBootstrapStore.AdoptAsync(script => docker.ExecSiloScriptAsync(source.Id, script, token),
            binding.Bucket, 1, sourceKeys.Access, token).ConfigureAwait(false);
        var writer = (Access: seeded.AccessKey, Secret: seeded.SecretKey);
        await InstallBindingAsync(sourceAdmin, binding, writer.Access, token).ConfigureAwait(false);
        var predecessorFence = SiloRuntimeProfile.Fence(instance, writer.Access, DateTimeOffset.UtcNow, 1);
        using (var bytes = new MemoryStream(predecessorFence))
        {
            var rotated = await sourceAdmin.PutObjectAsync(new PutObjectRequest
            {
                BucketName = binding.Bucket,
                Key = CameraAgentSiloBinding.FenceKey,
                InputStream = bytes
            }, token).ConfigureAwait(false);
            Assert.IsNotNull(rotated.VersionId);
        }
        var lab = await ArchiveMaintenance.CreateAsync(source, root, binding, archiveBucket, archiveId, caFile,
            Origin(endpoint, sourceKeys), Origin(archiveEndpoint, archiveKeys), Origin(archiveEndpoint, formerReplica),
            Origin(archiveEndpoint, reader), token).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", formerReplica.Access, formerReplica.Secret).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", reader.Access, reader.Secret).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", replacementReplica.Access, replacementReplica.Secret).ConfigureAwait(false);
        await lab.SetupAsync("enable", token).ConfigureAwait(false);
        var configuredArchive = new SiloArchiveIdentity(archive.Endpoint, archive.Bucket, archive.AuthoritySha256, reader.Access,
            archive.AuthoritySha256, DateTimeOffset.UtcNow);
        Assert.AreEqual(formerReplica.Access, await CameraAgentLifecycleManager.ReadBackupArchiveKeyAsync(docker, source.Id,
            binding.Bucket, configuredArchive, token).ConfigureAwait(false));

        var pause = Guid.NewGuid();
        var settings = InstalledSettings(binding, endpoint, writer, pause, RandomHex(24));
        settings["CameraAgent:SiloArchive:Endpoint"] = archiveEndpoint.AbsoluteUri;
        settings["CameraAgent:SiloArchive:AuthorityPem"] = authority;
        settings["CameraAgent:SiloArchive:StoreId"] = archiveId;
        settings["CameraAgent:SiloArchive:Bucket"] = archiveBucket;
        settings["CameraAgent:SiloArchive:SourceBindingId"] = binding.BindingId;
        settings["CameraAgent:SiloArchive:AccessKey"] = reader.Access;
        settings["CameraAgent:SiloArchive:SecretKey"] = reader.Secret;
        settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var clock = new ArchiveTestClock();
        using var installed = new SiloInstalledStorage(SiloInstalledSettings.Read(configuration.GetSection("CameraAgent:Silo")),
            Microsoft.Extensions.Options.Options.Create(new CameraAgentHostOptions { RawIngressRoot = sourceState }), TimeProvider.System,
            configuration: configuration);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        var genesis = await installed.State.ReadCommittedSegmentAsync(new(1, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(genesis);
        SnapshotColdStateDatabase(sourceState, targetState, Path.Combine(".silo", SiloStateRoot.PublicationDatabaseFileName));
        await source.StopAsync(token).ConfigureAwait(false);
        var metadata = Path.Combine(".minio.sys", "buckets", binding.Bucket, ".metadata.bin", "xl.meta");
        var metadataBefore = await File.ReadAllBytesAsync(Path.Combine(primaryVolume, metadata), token).ConfigureAwait(false);
        var tar = Path.Combine(root, "cutoff.tar");
        var processes = new ProcessRunner();
        var sealedVolume = await processes.RunAsync("tar", ["--create", "--file", tar, "--directory", primaryVolume, "."], token)
            .ConfigureAwait(false);
        Assert.AreEqual(0, sealedVolume.ExitCode, sealedVolume.StandardError);
        await source.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(endpoint.Host, source.IpAddress);
        using var services = new ServiceCollection().AddSingleton(installed).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(configuration, services, clock, NullLogger<SiloArchiveWorker>.Instance);
        var artifact = await PublishArchiveFixtureAsync(installed, "after-cutoff", "post-cutoff archive evidence"u8.ToArray(), [], token)
            .ConfigureAwait(false);
        await WaitUntilAsync(async () =>
        {
            clock.AdvanceRetry();
            var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
            if (status.State == "failed") Assert.Fail(status.Reason ?? "Archive verification failed.");
            return status.VerifiedCutoff?.GroupId == artifact.GroupId;
        }, token).ConfigureAwait(false);
        var receipt = worker.Status.VerifiedCutoff!;
        Assert.IsGreaterThan(genesis.Position.Sequence, receipt.ReceiptSequence);
        if (primaryLost)
        {
            await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                CameraAgentLifecycleManager.ProveArchiveAccessAsync(request, paths, archive, revoked: true, token)).ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
            await lab.McAsync(token, "admin", "user", "disable", "archive", formerReplica.Access).ConfigureAwait(false);
        }
        else
        {
            await CameraAgentLifecycleManager.RetireArchiveRuleAsync(request, docker, source.Id, paths, binding.Bucket, archive, token)
                .ConfigureAwait(false);
            SnapshotColdStateDatabase(sourceState, input, Path.Combine(".silo", SiloStateRoot.PublicationDatabaseFileName));
            File.Move(Path.Combine(input, ".silo", SiloStateRoot.PublicationDatabaseFileName), Path.Combine(input, "retired.db"));
            await File.WriteAllBytesAsync(Path.Combine(witness, "000001.json"), JsonSerializer.SerializeToUtf8Bytes(
                new SiloGenerationWitnessRecord(binding.BindingId, instance, 1, 0, operation, sourceDaemon, genesis.Sha256,
                    ["backup-target", archiveId]), SiloJson.Options), token).ConfigureAwait(false);
        }
        await source.DisposeAsync().ConfigureAwait(false);
        var baseline = await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket, artifact.Manifest.Key, token).ConfigureAwait(false);
        var receiptKey = SiloObjectNamespace.SegmentKey(new(receipt.ReceiptGeneration, receipt.ReceiptSequence));
        var receiptVersions = await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket, receiptKey, token).ConfigureAwait(false);

        var start = Stopwatch.GetTimestamp();
        var extracted = await processes.RunAsync("tar", ["--extract", "--file", tar, "--directory", restoredVolume], token)
            .ConfigureAwait(false);
        Assert.AreEqual(0, extracted.ExitCode, extracted.StandardError);
        var metadataPath = Path.Combine(restoredVolume, metadata);
        CollectionAssert.AreEqual(metadataBefore, await File.ReadAllBytesAsync(metadataPath, token).ConfigureAwait(false));
        var daemon = await docker.PreflightAsync(token).ConfigureAwait(false);
        var pin = await docker.PrepareSiloImageAsync(daemon.Architecture, allowPull: false, archive: null, token).ConfigureAwait(false);
        var project = ComposeDeployment.ContainerNameFor(instance);
        var siloName = SiloRuntimeProfile.ContainerNameFor(instance);
        var composeFile = Path.Combine(root, "compose.yml");
        var envFile = Path.Combine(root, "instance.env");
        await File.WriteAllTextAsync(composeFile, "services:\n" + SiloRuntimeProfile.ComposeService, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(envFile, $"""
            HVO_CONTAINER_NAME={project}
            HVO_INSTANCE_ID={instance:D}
            HVO_RUNTIME_UID={user.Split(':')[0]}
            HVO_RUNTIME_GID={user.Split(':')[1]}
            HVO_SILO_IMAGE={pin.ImageId}
            HVO_SILO_PLATFORM=linux/{pin.Architecture}
            HVO_SILO_DATA_ROOT={restoredVolume}
            HVO_CONFIG_ROOT={paths.ConfigRoot}

            """, token).ConfigureAwait(false);
        var compose = new ComposeFiles(composeFile, envFile, project, project, "", "", "", "", "", "", "", "", "", null);
        try
        {
            await CameraAgentLifecycleManager.ClearFrozenArchiveRuleAsync(docker, compose, root, siloName, restoredVolume, pin,
                binding.Bucket, token).ConfigureAwait(false);
        }
        finally
        {
            await docker.ComposeAsync(composeFile, envFile, project, ["down"], CancellationToken.None).ConfigureAwait(false);
        }
        var replacement = BuildStockContainer(sourceKeys.Access, sourceKeys.Secret, "on", network, Path.Combine(secrets, "certs"),
            restoredVolume, user, recoverySecrets: secrets);
        await using var replacementLifetime = replacement.ConfigureAwait(false);
        await replacement.StartAsync(token).ConfigureAwait(false);
        await CameraAgentLifecycleManager.RequireArchiveCredentialDisabledAsync(request, docker, replacement.Id, archive, token)
            .ConfigureAwait(false);
        await CameraAgentLifecycleManager.ProveArchiveAccessAsync(request, paths, archive, revoked: true, token).ConfigureAwait(false);
        var fenceBefore = await RunStorageAsync(SiloRuntimeProfile.ReadFenceScript(binding.Bucket), "current-fence").ConfigureAwait(false);
        Assert.AreEqual(SiloHash.Sha256(predecessorFence), fenceBefore.GetProperty("sha256").GetString());
        var recoveredWriter = await SiloBootstrapStore.ReplaceRecoveredWriterAsync(
            script => docker.ExecSiloScriptAsync(replacement.Id, script, token), binding.Bucket, 2, sourceKeys.Access, writer.Access, token)
            .ConfigureAwait(false);
        configuration["CameraAgent:Silo:AccessKey"] = recoveredWriter.AccessKey;
        configuration["CameraAgent:Silo:SecretKey"] = recoveredWriter.SecretKey;
        await File.WriteAllTextAsync(Path.Combine(input, "archive-admin"), $"{archiveKeys.Access}\n{archiveKeys.Secret}\n", token)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(input, "root-user"), sourceKeys.Access, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(input, "root-password"), sourceKeys.Secret, token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(input, "input.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            generation = 1,
            sequence = 1,
            headSha256 = genesis.Sha256,
            headVersionId = genesis.VersionId,
            lostSourceDaemonId = primaryLost ? sourceDaemon : null,
            receipt
        }, SiloJson.Options), token).ConfigureAwait(false);
        configuration["CameraAgent:Silo:Endpoint"] = Endpoint(replacement).AbsoluteUri;
        configuration["CameraAgent:SiloArchive:ReplicationEnabled"] = "false";
        var activationUtc = DateTimeOffset.UtcNow;
        var options = new CameraAgentHostOptions { RawIngressRoot = targetState };

        await target.StopAsync(token).ConfigureAwait(false);
        await Assert.ThrowsAsync<Exception>(() => OpenAsync()).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(Path.Combine(witness, "000002.json")));
        await target.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(archiveEndpoint.Host, target.IpAddress);

        var opened = JsonSerializer.SerializeToElement(await OpenAsync().ConfigureAwait(false), SiloJson.Options);
        Assert.AreEqual(2, opened.GetProperty("generation").GetInt32());
        Assert.IsGreaterThan(0, opened.GetProperty("archiveRemaps").GetInt32());
        var reopened = JsonSerializer.SerializeToElement(await OpenAsync().ConfigureAwait(false), SiloJson.Options);
        Assert.AreEqual(opened.GetProperty("authoritySha256").GetString(), reopened.GetProperty("authoritySha256").GetString());
        var publication = new SiloPublicationState(Path.Combine(targetState, ".silo", SiloStateRoot.PublicationDatabaseFileName),
            binding, TimeProvider.System);
        Assert.AreEqual(2L, (await publication.ReadHeadAsync(token).ConfigureAwait(false)).WriterGeneration);
        Assert.IsNotNull(await publication.ReadGroupAsync(artifact.GroupId, "1", token).ConfigureAwait(false));
        if (primaryLost)
        {
            Assert.IsFalse(File.Exists(Path.Combine(input, "retired.db")));
            Assert.IsNotNull(await publication.ReadOperationAsync(
                FormattableString.Invariant($"archive-recovery:{receipt.ReceiptGeneration}:{receipt.ReceiptSequence}:{receipt.ReceiptSha256}"),
                token).ConfigureAwait(false));
        }

        var fence = SiloRuntimeProfile.Fence(instance, recoveredWriter.AccessKey, activationUtc, 2);
        var predecessorVersion = fenceBefore.GetProperty("versionId").GetString()!;
        var predecessorSha = fenceBefore.GetProperty("sha256").GetString()!;
        var advance = SiloRuntimeProfile.AdvanceFenceScript(binding.Bucket, predecessorVersion, predecessorSha, fence);
        var advanced = await RunStorageAsync(advance, "fenced").ConfigureAwait(false);
        var repeated = await RunStorageAsync(advance, "fenced").ConfigureAwait(false);
        Assert.AreEqual(advanced.GetProperty("versionId").GetString(), repeated.GetProperty("versionId").GetString());

        var intent = new CameraAgentLifecycleManager.SiloActivationIntent(genesis.Sha256, null, targetDaemon,
            witness, pause, activationUtc, receipt.ReceiptSha256, replacementReplica.Access, primaryLost, formerReplica.Access);
        await CameraAgentLifecycleManager.ResumeVerifiedArchiveAsync(request, docker, replacement.Id, paths, binding.Bucket, root, 2,
            archive, intent, token).ConfigureAwait(false);
        await CameraAgentLifecycleManager.ResumeVerifiedArchiveAsync(request, docker, replacement.Id, paths, binding.Bucket, root, 2,
            archive, intent, token).ConfigureAwait(false);
        Assert.IsTrue(File.Exists(Path.Combine(root, "replication-verified.json")));
        var opening = await publication.ReadCommittedSegmentAsync(new(2, 1), token).ConfigureAwait(false);
        Assert.IsNotNull(opening);
        await WaitUntilAsync(async () => (await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket,
            SiloObjectNamespace.SegmentKey(opening.Position), token).ConfigureAwait(false)).Contains(opening.VersionId), token)
            .ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { opening.VersionId }, await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket,
            SiloObjectNamespace.SegmentKey(opening.Position), token).ConfigureAwait(false));
        CollectionAssert.AreEqual(baseline, await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket, artifact.Manifest.Key, token).ConfigureAwait(false));
        CollectionAssert.AreEqual(receiptVersions, await ReadArchiveVersionIdsAsync(archiveAdmin, archiveBucket, receiptKey, token).ConfigureAwait(false));
        TestContext.WriteLine(FormattableString.Invariant(
            $"primary_lost={primaryLost} takeover_and_replication_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} cold_tar_bytes={new FileInfo(tar).Length}"));

        string CredentialFile(string name, (string Access, string Secret) credentials)
        {
            var path = Path.Combine(root, name);
            SafeFileSystem.WriteTextAtomic(path, $"{credentials.Access}\n{credentials.Secret}\n");
            return path;
        }

        Task<object> OpenAsync() => SiloRecoveryInitializer.OpenAsync(options, configuration, operation, targetDaemon, 1,
            activationUtc, witness, input, token);

        async Task<JsonElement> RunStorageAsync(string script, string expected)
        {
            var reply = await docker.ExecSiloScriptAsync(replacement.Id, script, token).ConfigureAwait(false);
            return SiloRuntimeProfile.ParseScriptResult(reply, expected, "fixture archive replication");
        }
    }
}
