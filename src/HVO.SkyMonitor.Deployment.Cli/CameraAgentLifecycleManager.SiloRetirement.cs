using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    private const string RetirementProofFile = "retirement.json";
    private const string RetirementIntentFile = "intent.json";
    private const string GenesisWitnessFile = "000001.json";
    private static readonly JsonSerializerOptions RecoveryJson = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };
    private static readonly string[] RecoveryProviderStores =
        [CameraAgentStateLayout.OrbitalElementsStore, CameraAgentStateLayout.SpaceWeatherStore, CameraAgentStateLayout.EnvironmentalObservationsStore];
    private static readonly string[] LocalRecoveryWitnessMembers = ["backup-target"];
    private static readonly string[] OrbitalContentDirectories = ["manifests", "payloads", "raw", "quarantine", "staging"];

    private sealed record SiloRetirementIntent(Guid InstanceId, Guid BackupOperationId, string ReceiptSha256,
        string BindingId, int Generation, string SourceDaemonId, string TargetDaemonId, string WriterAccessKey,
        string ApplicationContainerId, int ApplicationProcessId, string SiloContainerId, int SiloProcessId, string WitnessDirectory,
        SiloArchiveRetirement? Archive = null);

    internal sealed record SiloArchiveRetirement(string StoreId, string Bucket, string Endpoint, string AuthoritySha256,
        string FormerReplicationKey);

    private sealed record SiloRetirementProof(SiloRetirementIntent Intent, DateTimeOffset RetiredUtc,
        IReadOnlyList<StateCounterFloor> Floors, IReadOnlyList<StateSnapshotDatabase> SurvivingStores,
        IReadOnlyList<SiloRetirementFile> ProviderFiles, long AdmissionsAfterCutoff, DateTimeOffset? LastAdmissionUtc,
        string GenesisWitnessSha256);

    private sealed record SiloRetirementFile(string RelativePath, string SavedFile, string Sha256);

    internal static async Task<JsonObject> RetireSiloPrimaryAsync(
        SiloCommandRequest request, DockerClient docker, CancellationToken cancellationToken,
        Func<Uri, ICameraAgentLifecycleClient>? lifecycleClientFactory = null)
    {
        var vault = BackupVault.ForProductRoot(request.ProductRoot);
        var captured = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var (receipt, _) = await ReadAuthenticatedSiloBackupAsync(request, vault, cancellationToken,
            async (entry, directory, _, data, token) =>
            {
                if (directory || data is null || entry != InstanceManifestEntry) return;
                await CaptureArchivedRecordAsync(captured, entry, data, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        var original = await ArchivedRecordAsync(captured, InstanceManifestEntry, DeploymentJsonContext.Default.InstanceManifest,
            cancellationToken).ConfigureAwait(false);
        ValidateCanonicalManifest(original, allowSiloLayout: true);
        var paths = InstallationPaths.Create(request.ProductRoot, receipt.InstanceId, ProductionCatalog.DefaultCatalogId);
        var witness = RequireIndependentWitnessDirectory(request, paths);
        using var productLock = OperationLock.Acquire(Path.Combine(paths.OperationsRoot, "deployment.lock"),
            cancellationToken: cancellationToken);
        using var instanceLock = OperationLock.Acquire(Path.Combine(paths.InstanceRoot, ".deployment.lock"),
            cancellationToken: cancellationToken);
        var manifest = await ReadManifestAsync(paths.ManifestPath, cancellationToken, allowSiloLayout: true).ConfigureAwait(false);
        if (manifest.Silo is not { } silo || silo.StorageBindingId != receipt.Silo!.BindingId ||
            silo.WriterGeneration != receipt.Silo.Generation || manifest.InstanceId != receipt.InstanceId ||
            original.InstanceId != manifest.InstanceId || original.ApplicationIdentity != manifest.ApplicationIdentity ||
            original.InstallationId != manifest.InstallationId || original.DockerDaemon.Id != manifest.DockerDaemon.Id ||
            manifest.LifecycleCondition != InstanceLifecycleCondition.Installed)
            throw InstallerException.Refused("The instance is not the installed writer of this backup's Silo binding and generation.");
        paths = paths.WithCatalog(manifest.Catalog.CatalogId);
        var result = await ReadResultAsync(paths.ResultPath, cancellationToken, allowSiloLayout: true).ConfigureAwait(false);
        EnsureCorrelated(paths, receipt.InstanceId, manifest, result, allowTransactionalDrift: false);
        var archive = await ReadArchiveRetirementAsync(request, paths, silo, cancellationToken).ConfigureAwait(false);
        if (receipt.Silo.HasArchive != (archive is not null))
            throw InstallerException.Refused("The installed archive differs from the sealed backup profile.");
        await CheckDaemonAsync().ConfigureAwait(false);
        var compose = ComposeFrom(paths, manifest, result);
        var siloName = SiloRuntimeProfile.ContainerNameFor(receipt.InstanceId);
        var directory = Path.Combine(paths.OperationsRoot, "silo-retirements", receipt.OperationId.ToString("D"));
        var preparedPath = Path.Combine(directory, RetirementIntentFile);
        var proofPath = Path.Combine(directory, RetirementProofFile);
        SiloRetirementIntent? intent = null;
        if (File.Exists(preparedPath))
        {
            intent = await ReadRecoveryFileAsync<SiloRetirementIntent>(preparedPath, cancellationToken).ConfigureAwait(false);
            if (intent.InstanceId != receipt.InstanceId || intent.BackupOperationId != receipt.OperationId ||
                intent.ReceiptSha256 != request.ReceiptSha256 || intent.BindingId != silo.StorageBindingId ||
                intent.Generation != silo.WriterGeneration || intent.SourceDaemonId != manifest.DockerDaemon.Id ||
                intent.TargetDaemonId != request.TargetDaemonId || intent.WitnessDirectory != witness || intent.Archive != archive)
                throw InstallerException.Refused("The pending retirement names a different recovery target.");
        }

        if (intent is null)
        {
            await ValidateComposeAuthorityAsync(docker, compose, manifest, cancellationToken).ConfigureAwait(false);
            var verification = await SiloInstallation.VerifyAsync(docker, paths, receipt.InstanceId, silo, manifest.Image, manifest, cancellationToken)
                .ConfigureAwait(false);
            var application = await docker.InspectContainerAsync(compose.ContainerName, cancellationToken).ConfigureAwait(false);
            var storage = await docker.InspectContainerAsync(siloName, cancellationToken).ConfigureAwait(false);
            if (application is not { Running: true, ContainerId: { } appId, ProcessId: > 0 } ||
                storage is not { Running: true, ContainerId: { } siloId, ProcessId: > 0 })
                throw InstallerException.Refused("The source writer and Silo process are not both identifiable.");
            if (archive is null)
                await RequireReplicationHeldAsync(docker, siloId, silo.Bucket, cancellationToken).ConfigureAwait(false);
            else
            {
                await RequireQualifiedArchiveRuleAsync(docker, siloId, silo.Bucket, archive, enabled: true, cancellationToken)
                    .ConfigureAwait(false);
                await ProveArchiveAccessAsync(request, paths, archive, revoked: false, cancellationToken).ConfigureAwait(false);
            }
            await SiloBootstrapStore.ProveRetirementWritersAsync(
                script => docker.ExecSiloScriptAsync(siloId, script, cancellationToken), silo.Bucket,
                verification.WriterAccessKeyId, mayBeRevoked: false, cancellationToken).ConfigureAwait(false);
            var token = await ReadLifecycleControlTokenAsync(paths, cancellationToken).ConfigureAwait(false);
            ValidateLifecycleControlToken(manifest, token);
            await EnsureControlSettledAsync(paths, cancellationToken).ConfigureAwait(false);
            await CreateLifecycleClient(result.Url, lifecycleClientFactory).PauseAndDrainAsync(receipt.OperationId, token, cancellationToken).ConfigureAwait(false);
            intent = new(receipt.InstanceId, receipt.OperationId, request.ReceiptSha256!, silo.StorageBindingId,
                silo.WriterGeneration, manifest.DockerDaemon.Id, request.TargetDaemonId!, verification.WriterAccessKeyId,
                appId, application.ProcessId.Value, siloId, storage.ProcessId.Value, witness, archive);
            SafeFileSystem.CreateOwnerDirectory(directory);
            WriteRecoveryFile(preparedPath, intent);
            SafeFileSystem.FlushDirectoryChain(directory, paths.ProductRoot);
        }

        await CheckDaemonAsync().ConfigureAwait(false);
        await docker.RetireContainerAsync(intent.ApplicationContainerId, intent.ApplicationProcessId, cancellationToken).ConfigureAwait(false);
        if (File.Exists(proofPath))
        {
            var previous = await ReadRecoveryFileAsync<SiloRetirementProof>(proofPath, cancellationToken).ConfigureAwait(false);
            if (previous.Intent != intent)
                throw InstallerException.Refused("The completed retirement differs from its prepared authority.");
            await VerifyRetiredAsync().ConfigureAwait(false);
            if (archive is not null)
                await ProveArchiveAccessAsync(request, paths, archive, revoked: true, cancellationToken).ConfigureAwait(false);
            return await ReportAsync(previous).ConfigureAwait(false);
        }

        var (floors, unreadable) = CameraAgentStateCounters.ReadReadable(paths.StateRoot);
        if (unreadable.Count != 0)
            throw InstallerException.Refused("A surviving identity counter store could not be read. The source writer stays fenced.");
        var stores = new List<StateSnapshotDatabase>();
        var counterStores = floors.Select(static floor => floor.Store)
            .Where(static store => store != "raw/journal/raw-ingress.db");
        var archiveStores = archive is null ? Array.Empty<string>() : [SiloPublicationDatabase];
        foreach (var relative in RecoveryProviderStores.Concat(counterStores).Concat(archiveStores).Distinct(StringComparer.Ordinal))
        {
            var source = CameraAgentStateSnapshot.StorePath(paths.StateRoot, relative);
            if (!File.Exists(source)) continue;
            var name = $"survivor-{stores.Count.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}.db";
            stores.Add(await CameraAgentStateSnapshot.SnapshotStoreAsync(source, relative, directory, name, cancellationToken)
                .ConfigureAwait(false));
        }
        var providerFiles = await SnapshotOrbitalContentAsync(paths.StateRoot, directory, cancellationToken).ConfigureAwait(false);
        using var raw = OpenSiloStateDatabase(paths.StateRoot, "raw/journal/raw-ingress.db");
        using var command = raw.CreateCommand();
        command.CommandText = "SELECT COUNT(*), MAX(durable_ingress_unix_ms) FROM raw_captures WHERE capture_sequence > $cutoff";
        command.Parameters.AddWithValue("$cutoff", receipt.Silo.HighestCaptureSequence);
        await using var row = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        _ = await row.ReadAsync(cancellationToken).ConfigureAwait(false);
        var count = row.GetInt64(0);
        var last = await row.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1));
        var witnessSha = await BindRetirementWitnessAsync(paths.StateRoot, witness, intent, cancellationToken).ConfigureAwait(false);

        var revokedPath = Path.Combine(directory, "revoked.json");
        if ((await docker.InspectContainerAsync(intent.SiloContainerId, cancellationToken).ConfigureAwait(false)).Running)
        {
            if (archive is not null)
                await RetireArchiveRuleAsync(request, docker, intent.SiloContainerId, paths, silo.Bucket, archive, cancellationToken)
                    .ConfigureAwait(false);
            await RequireReplicationHeldAsync(docker, intent.SiloContainerId, silo.Bucket, cancellationToken).ConfigureAwait(false);
            await SiloBootstrapStore.ProveRetirementWritersAsync(
                script => docker.ExecSiloScriptAsync(intent.SiloContainerId, script, cancellationToken), silo.Bucket,
                intent.WriterAccessKey, mayBeRevoked: true, cancellationToken).ConfigureAwait(false);
            var revoked = await docker.ExecSiloScriptAsync(intent.SiloContainerId, SiloRuntimeProfile.RevokeWriterScript(intent.WriterAccessKey),
                cancellationToken).ConfigureAwait(false);
            _ = SiloRuntimeProfile.ParseScriptResult(revoked, "revoked", "previous writer revocation");
        }
        else if (!File.Exists(revokedPath) || await ReadRecoveryFileAsync<SiloRetirementIntent>(revokedPath, cancellationToken)
                .ConfigureAwait(false) != intent)
        {
            // A stopped process alone cannot prove that its saved credential was revoked before it stopped.
            throw InstallerException.Refused("The former writer's credential revocation cannot be proved.");
        }
        WriteRecoveryFile(revokedPath, intent);
        await docker.RetireContainerAsync(intent.SiloContainerId, intent.SiloProcessId, cancellationToken).ConfigureAwait(false);
        await VerifyRetiredAsync().ConfigureAwait(false);
        var proof = new SiloRetirementProof(intent, DateTimeOffset.UtcNow, floors, stores, providerFiles, count, last, witnessSha);
        WriteRecoveryFile(proofPath, proof);
        return await ReportAsync(proof).ConfigureAwait(false);

        async Task CheckDaemonAsync() =>
            EnsureDaemon(manifest.DockerDaemon, await docker.PreflightAsync(cancellationToken).ConfigureAwait(false));

        async Task VerifyRetiredAsync()
        {
            await CheckDaemonAsync().ConfigureAwait(false);
            await docker.EnsureNoInstanceReferencesAsync(receipt.InstanceId, paths.InstanceRoot, cancellationToken).ConfigureAwait(false);
            await docker.EnsureSiloDataRootExclusiveAsync(silo.DataRoot, siloName, cancellationToken).ConfigureAwait(false);
        }

        async Task<JsonObject> ReportAsync(SiloRetirementProof proof) => new()
        {
            ["state"] = "retired",
            ["instanceId"] = proof.Intent.InstanceId,
            ["sourceDaemonId"] = proof.Intent.SourceDaemonId,
            ["targetDaemonId"] = proof.Intent.TargetDaemonId,
            ["retirementDirectory"] = directory,
            ["retirementSha256"] = await SafeFileSystem.ComputeSha256Async(proofPath, cancellationToken).ConfigureAwait(false),
            ["admissionsAfterCutoff"] = proof.AdmissionsAfterCutoff,
            ["lastAdmissionAfterCutoffUtc"] = proof.LastAdmissionUtc
        };
    }

    private static async Task<List<SiloRetirementFile>> SnapshotOrbitalContentAsync(
        string stateRoot, string retirementRoot, CancellationToken cancellationToken)
    {
        var files = new List<SiloRetirementFile>();
        var orbital = Path.GetDirectoryName(CameraAgentStateLayout.OrbitalElementsStore)!;
        foreach (var name in OrbitalContentDirectories)
        {
            var root = CameraAgentStateSnapshot.StorePath(stateRoot, Path.Combine(orbital, name));
            SafeFileSystem.EnsureSafeExistingAncestors(root);
            if (!Directory.Exists(root)) continue;
            foreach (var path in Directory.EnumerateFiles(root).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var saved = $"orbital-{Guid.NewGuid():N}";
                var digest = await SafeFileSystem.CopyPrivateFileAsync(path, Path.Combine(retirementRoot, saved), cancellationToken)
                    .ConfigureAwait(false);
                files.Add(new(Path.GetRelativePath(stateRoot, path), saved, digest));
            }
        }
        return files;
    }

    private static string RequireIndependentWitnessDirectory(SiloCommandRequest request, InstallationPaths paths)
    {
        var witness = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WitnessDirectory!));
        SafeFileSystem.EnsureSafeExistingAncestors(witness);
        var relative = Path.GetRelativePath(paths.ProductRoot, witness);
        if (!Directory.Exists(witness) || relative == "." ||
            (relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal)))
            throw InstallerException.Refused("The live witness directory must be available outside this product root.");
        return witness;
    }

    private static async Task<string> BindRetirementWitnessAsync(string stateRoot, string witness, SiloRetirementIntent intent,
        CancellationToken cancellationToken)
    {
        await using var database = OpenSiloStateDatabase(stateRoot, SiloPublicationDatabase);
        await using var genesis = database.CreateCommand();
        genesis.CommandText = "SELECT sha256 FROM journal_operations WHERE generation = 1 AND sequence = 1";
        var opening = await genesis.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (!SiloBackupPoint.Digest(opening))
            throw InstallerException.Refused("The former writer's initial opening is unavailable.");
        var path = Path.Combine(witness, GenesisWitnessFile);
        if (!File.Exists(path))
        {
            if (intent.Generation != 1 || Directory.EnumerateFileSystemEntries(witness).Any())
                throw InstallerException.Refused("The former writer's live witness directory has lost its initial record.");
            var temporary = Path.Combine(witness, $".genesis-{Guid.NewGuid():N}");
            try
            {
                WriteRecoveryFile(temporary, new
                {
                    intent.BindingId,
                    setId = intent.InstanceId,
                    generation = 1,
                    highestPriorGeneration = 0,
                    operationId = intent.BackupOperationId,
                    target = intent.SourceDaemonId,
                    openingSha256 = opening,
                    members = intent.Archive is null ? LocalRecoveryWitnessMembers : ["backup-target", intent.Archive.StoreId]
                });
                File.Move(temporary, path, overwrite: false);
                NativeLinux.FlushDirectory(witness);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        var saved = await ReadRecoveryFileAsync<JsonObject>(path, cancellationToken).ConfigureAwait(false);
        if ((string?)saved["bindingId"] != intent.BindingId || (string?)saved["openingSha256"] != opening ||
            (Guid?)saved["setId"] != intent.InstanceId || (int?)saved["generation"] != 1)
            throw InstallerException.Refused("The live witness names a different instance or initial writer.");
        return await SafeFileSystem.ComputeSha256Async(path, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RequireReplicationHeldAsync(DockerClient docker, string id, string bucket, CancellationToken cancellationToken)
    {
        var result = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationRulesScript(bucket), cancellationToken)
            .ConfigureAwait(false);
        var report = SiloRuntimeProfile.ParseScriptResult(result, "replication-rules", "replication hold");
        using var rules = JsonDocument.Parse(Convert.FromBase64String(report.GetProperty("rules").GetString()!));
        var entries = rules.RootElement.GetProperty("config").GetProperty("Rules");
        if (entries.ValueKind != JsonValueKind.Null &&
            (entries.ValueKind != JsonValueKind.Array || entries.EnumerateArray().Any(rule => rule.GetProperty("Status").GetString() != "Disabled")))
            throw InstallerException.Refused("Native Silo replication is active. The replacement remains fenced.");
    }

    private static void WriteRecoveryFile<T>(string path, T value) =>
        SafeFileSystem.WriteTextAtomic(path, JsonSerializer.Serialize(value, RecoveryJson));

    private static async Task<T> ReadRecoveryFileAsync<T>(string path, CancellationToken cancellationToken, string? sha256 = null)
    {
        await using var stream = SafeFileSystem.OpenOwnerFileRead(path);
        if (stream.Length is < 2 or > 16 * 1024 * 1024)
            throw InstallerException.Refused("A Silo recovery record exceeds its format bounds.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (sha256 is not null && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != sha256)
            throw InstallerException.Refused("The retirement record does not match its independent digest.");
        return JsonSerializer.Deserialize<T>(bytes, RecoveryJson) ??
            throw InstallerException.Refused("A required Silo recovery record is empty.");
    }
}
