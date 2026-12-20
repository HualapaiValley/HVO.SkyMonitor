using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    internal sealed record SiloActivationIntent(string ReceiptSha256, string? RetirementSha256, string TargetDaemonId,
        string WitnessDirectory, Guid PauseId, DateTimeOffset StartedUtc, string? ArchiveReceiptSha256 = null,
        string? ReplacementReplicationKey = null, bool PrimaryLoss = false, string? FormerReplicationKey = null,
        string? PathRecoverySha256 = null);

    private sealed record SiloActivationInventory(SiloActivationIntent Intent, SiloBackupVersion Fence);

    private sealed record SiloActivationCredential(string Access, string Secret);

    internal static async Task<JsonObject> ActivateSiloRecoveryAsync(
        SiloCommandRequest request, DockerClient docker, CancellationToken cancellationToken,
        Func<Uri, IOwnerBootstrapClient>? ownerClientFactory = null, Func<Uri, SiloFirstBootClient>? pauseClientFactory = null,
        Action<InstallationPaths, CatalogInstallationIdentity>? validateCatalog = null, InstallRecordLocation? installRecord = null,
        string? userProfile = null, string? sharedBin = null)
    {
        var started = Stopwatch.GetTimestamp();
        var captured = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var (receipt, archive) = await ReadAuthenticatedSiloBackupAsync(request, BackupVault.ForProductRoot(request.ProductRoot),
            cancellationToken, async (entry, directory, _, data, token) =>
            {
                if (directory || data is null || entry is not (InstanceManifestEntry or InstallationResultEntry or
                    ScriptReplacement.ComposeEntry or ScriptReplacement.EnvironmentEntry or
                    ScriptReplacement.RollbackEntry or ScriptReplacement.RollbackEnvironmentEntry)) return;
                await CaptureArchivedRecordAsync(captured, entry, data, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        var point = receipt.Silo!;
        var primaryLoss = request.ConfirmPrimaryLoss is not null;
        if (primaryLoss && (request.ConfirmPrimaryLoss != receipt.InstanceId || !point.HasArchive ||
            request.RetirementDirectory is not null || request.RetirementSha256 is not null))
            throw InstallerException.Refused("Confirmed primary loss requires the exact instance and an independent archive.");
        var retirementRoot = primaryLoss ? null : Path.GetFullPath(request.RetirementDirectory!);
        var retired = retirementRoot is null ? null : await ReadRecoveryFileAsync<SiloRetirementProof>(
            Path.Combine(retirementRoot, RetirementProofFile), cancellationToken, request.RetirementSha256).ConfigureAwait(false);
        var old = retired?.Intent;
        if (old is not null && (old.InstanceId != receipt.InstanceId || old.BackupOperationId != receipt.OperationId ||
            old.ReceiptSha256 != request.ReceiptSha256 || old.BindingId != point.BindingId ||
            old.Generation != point.Generation || old.TargetDaemonId != request.TargetDaemonId))
            throw InstallerException.Refused("The independently authenticated retirement does not authorize this backup and target.");
        if (point.HasArchive != (request.ArchiveReceiptFile is not null) ||
            old is not null && point.HasArchive != (old.Archive is not null))
            throw InstallerException.Refused("Archive activation requires the independently authenticated archive receipt.");
        var newReplicaKey = request.ReplacementReplicationCredentialFile is { } replicaFile
            ? SiloArchiveProbe.ReadCredential(replicaFile).AccessKey : null;
        var retainedManifest = await ArchivedRecordAsync(captured, InstanceManifestEntry,
            DeploymentJsonContext.Default.InstanceManifest, cancellationToken).ConfigureAwait(false);
        var retainedResult = NormalizeSiloOwnerBootstrapState(await ArchivedRecordAsync(captured, InstallationResultEntry,
            DeploymentJsonContext.Default.InstallationResult, cancellationToken).ConfigureAwait(false));
        if (retainedResult.OwnerBootstrapState != InstallTimeOwnerBootstrapState)
            throw InstallerException.Refused("The retained installation result has an unsupported owner bootstrap state.");
        var daemon = await RequireTargetAsync().ConfigureAwait(false);
        ValidateCanonicalManifest(retainedManifest, allowSiloLayout: true);
        if (retainedManifest.Silo is not { } retainedSilo || old is not null && retainedManifest.DockerDaemon.Id != old.SourceDaemonId ||
            primaryLoss && retainedManifest.DockerDaemon.Id == daemon.Id ||
            retainedManifest.DockerDaemon.Architecture != daemon.Architecture || retainedManifest.InstanceId != receipt.InstanceId ||
            retainedSilo.StorageBindingId != point.BindingId || retainedSilo.WriterGeneration != point.Generation)
            throw InstallerException.Refused("The retired source and staged Silo identities do not correlate.");
        EnsureCorrelated(InstallationPaths.Create(retainedManifest.ProductRoot, receipt.InstanceId, retainedManifest.Catalog.CatalogId),
            receipt.InstanceId, retainedManifest, retainedResult, allowTransactionalDrift: false);
        var scriptReplacement = ScriptReplacement.Plan(captured, receipt.InstanceId, retainedManifest.ScriptCompanionSha256,
            hasPrevious: retainedManifest.PreviousImage is not null);
        var siloImage = await docker.PrepareSiloImageAsync(daemon.Architecture, allowPull: false, archive: null, cancellationToken)
            .ConfigureAwait(false);
        var applicationImage = await docker.ResolveRecoveryImageAsync(retainedManifest.Image, cancellationToken).ConfigureAwait(false);
        var paths = InstallationPaths.Create(request.ProductRoot, receipt.InstanceId, retainedManifest.Catalog.CatalogId);
        using var productLock = OperationLock.Acquire(Path.Combine(paths.OperationsRoot, "deployment.lock"),
            cancellationToken: cancellationToken);
        var stage = Path.Combine(paths.OperationsRoot, "recovery", receipt.OperationId.ToString("D"));
        var stagedInstance = Path.Combine(stage, "instance");
        var stageReport = await ReadRecoveryFileAsync<JsonObject>(Path.Combine(stage, "recovery-report.json"), cancellationToken)
            .ConfigureAwait(false);
        if ((string?)stageReport["state"] != "restoring" || (string?)stageReport["receiptSha256"] != request.ReceiptSha256 ||
            (string?)stageReport["targetDaemonId"] != daemon.Id)
            throw InstallerException.Refused("The staged recovery is not authorized for this backup and daemon.");
        var witness = RequireIndependentWitnessDirectory(request, paths);
        if (retired is not null)
        {
            if (!SiloBackupPoint.Digest(retired.GenesisWitnessSha256))
                throw InstallerException.Refused("The retirement does not record the live witness binding.");
            _ = await ReadRecoveryFileAsync<JsonObject>(Path.Combine(witness, GenesisWitnessFile), cancellationToken,
                retired.GenesisWitnessSha256).ConfigureAwait(false);
        }
        var formerKey = request.FormerReplicationCredentialFile is { } formerFile
            ? SiloArchiveProbe.ReadCredential(formerFile).AccessKey : null;
        if (primaryLoss && (point.ArchiveReplicationKey is null || point.ArchiveReplicationKey != formerKey))
            throw InstallerException.Refused("The sealed backup does not bind the former archive replication key supplied for primary loss.");
        var intentPath = Path.Combine(stage, "activation.json");
        var intent = File.Exists(intentPath)
            ? await ReadRecoveryFileAsync<SiloActivationIntent>(intentPath, cancellationToken).ConfigureAwait(false)
            : new(request.ReceiptSha256!, request.RetirementSha256!, daemon.Id, witness, Guid.NewGuid(), DateTimeOffset.UtcNow,
                request.ArchiveReceiptSha256, newReplicaKey, primaryLoss, formerKey);
        if (intent.ReceiptSha256 != request.ReceiptSha256 || intent.RetirementSha256 != request.RetirementSha256 ||
            intent.TargetDaemonId != daemon.Id || intent.WitnessDirectory != witness ||
            intent.ArchiveReceiptSha256 != request.ArchiveReceiptSha256 || intent.ReplacementReplicationKey != newReplicaKey ||
            intent.PrimaryLoss != primaryLoss || intent.FormerReplicationKey != formerKey)
            throw InstallerException.Refused("This staged activation already binds different recovery authority.");

        var crossRoot = retainedManifest.ProductRoot != paths.ProductRoot;
        if (!crossRoot && intent.PathRecoverySha256 is not null)
            throw InstallerException.Refused("The staged PATH recovery belongs to a different product root.");
        if (Directory.Exists(stagedInstance))
        {
            if (!IsAbsentTarget(paths))
                throw InstallerException.Refused("Recovery activation requires an empty instance root.");
            await docker.EnsureNoInstanceReferencesAsync(receipt.InstanceId, paths.InstanceRoot, cancellationToken).ConfigureAwait(false);
            await VerifyStagedInstanceAsync(stage, stagedInstance, receipt, archive, cancellationToken).ConfigureAwait(false);
            if (crossRoot)
            {
                var programs = await PlanProgramsAsync(stagedInstance).ConfigureAwait(false);
                if (File.Exists(intentPath) && intent.PathRecoverySha256 != programs.Digest)
                    throw InstallerException.Refused("The staged PATH recovery intent has changed.");
                intent = intent with { PathRecoverySha256 = programs.Digest };
            }
            if (scriptReplacement is not null)
                await ScriptReplacement.VerifyModelsAsync(docker, stagedInstance, retainedManifest, cancellationToken).ConfigureAwait(false);
            var verifyCatalog = validateCatalog ?? CatalogLifecycleManager.ValidateInstalled;
            verifyCatalog(paths, RebindCatalog(retainedManifest.Catalog));
            if (retainedManifest.DeepSkyCatalog is { } deepSky)
                verifyCatalog(paths, RebindCatalog(deepSky));
            await RequireTargetAsync().ConfigureAwait(false);
            SafeFileSystem.CreateOwnerDirectory(Path.GetDirectoryName(paths.InstanceRoot)!);
            WriteRecoveryFile(intentPath, intent);
            Directory.Move(stagedInstance, paths.InstanceRoot);
            SafeFileSystem.FlushDirectoryChain(Path.GetDirectoryName(paths.InstanceRoot)!, paths.ProductRoot);
            NativeLinux.FlushDirectory(stage);
        }
        else if (!File.Exists(intentPath) || !Directory.Exists(paths.InstanceRoot))
            throw InstallerException.Refused("The authenticated staged instance has not been prepared for activation.");

        using var instanceLock = OperationLock.Acquire(Path.Combine(paths.InstanceRoot, ".deployment.lock"), cancellationToken: cancellationToken);
        var completePath = Path.Combine(stage, "activation-result.json");
        var installation = await CameraAgentInstaller.ReadStateAsync(paths.StatePath, cancellationToken).ConfigureAwait(false)
            ?? throw InstallerException.Refused("The recovered installation journal is missing.");
        if (installation.InstallationId != retainedManifest.InstallationId || installation.InstanceId != receipt.InstanceId)
            throw InstallerException.Refused("The recovered installation journal differs from the authenticated installation.");
        if (File.Exists(completePath))
        {
            // Completion ends recovery authority, including for older activations. A later local
            // publication must never be detached by replaying the original backup.
            await CompleteInstallationAsync().ConfigureAwait(false);
            return await ReadRecoveryFileAsync<JsonObject>(completePath, cancellationToken).ConfigureAwait(false);
        }
        if (crossRoot)
        {
            var programs = await PlanProgramsAsync(paths.InstanceRoot).ConfigureAwait(false);
            await programs.ApplyAsync(intent.PathRecoverySha256, cancellationToken).ConfigureAwait(false);
        }
        var dataRoot = SiloRuntimeProfile.DataRoot(paths);
        var (fileSystem, device) = SiloRuntimeProfile.AdmitRetainedDataRoot(dataRoot,
            await SiloRuntimeProfile.ReadMountInfoAsync(cancellationToken).ConfigureAwait(false),
            receipt.RuntimeUid, receipt.RuntimeGid);
        var passwordFile = retainedResult.PasswordFile.Length == 0 ? string.Empty :
            RebindInstancePath(retainedResult.PasswordFile, retainedResult.InstanceRoot, paths.InstanceRoot);
        var manifest = retainedManifest with
        {
            ProductRoot = paths.ProductRoot,
            ScriptCompanionSha256 = null,
            ConfigRoot = paths.ConfigRoot,
            StateRoot = paths.StateRoot,
            DockerDaemon = daemon,
            Image = applicationImage,
            Catalog = RebindCatalog(retainedManifest.Catalog),
            PreviousCatalog = retainedManifest.PreviousCatalog is { } previous ? RebindCatalog(previous) : null,
            DeepSkyCatalog = retainedManifest.DeepSkyCatalog is { } deep ? RebindCatalog(deep) : null,
            PreviousDeepSkyCatalog = retainedManifest.PreviousDeepSkyCatalog is { } previousDeep ? RebindCatalog(previousDeep) : null,
            Silo = retainedSilo with { ImageId = siloImage.ImageId, DataRoot = dataRoot, DataRootFileSystem = fileSystem, DataRootDevice = device }
        };
        var result = retainedResult with
        {
            ProductRoot = paths.ProductRoot,
            InstanceRoot = paths.InstanceRoot,
            ConfigRoot = paths.ConfigRoot,
            StateRoot = paths.StateRoot,
            DockerDaemon = daemon,
            Image = applicationImage,
            Catalog = manifest.Catalog,
            DeepSkyCatalog = manifest.DeepSkyCatalog,
            PasswordFile = passwordFile
        };
        // Only the replacement copies are rebound. No companion authority follows a backup.
        var detach = scriptReplacement?.Prepare(paths.InstanceRoot, RebindEnvironment);
        if (installation.Status != InstallationStatus.Running)
        {
            installation = installation with { Status = InstallationStatus.Running, UpdatedUtc = DateTimeOffset.UtcNow };
            await SafeFileSystem.WriteJsonAtomicAsync(paths.StatePath, installation,
                DeploymentJsonContext.Default.InstallationState, cancellationToken).ConfigureAwait(false);
        }
        detach?.Invoke();
        var compose = ComposeFrom(paths, manifest, result);
        var takeover = await ReadArchiveRetirementAsync(request, paths, retainedSilo, cancellationToken).ConfigureAwait(false);
        if (point.HasArchive != (takeover is not null) || old is not null && takeover != old.Archive)
            throw InstallerException.Refused("The restored archive binding differs from the retired replication authority.");
        var archiveReceipt = takeover is null ? null :
            await ReadTakeoverArchiveReceiptAsync(request, point, takeover, cancellationToken).ConfigureAwait(false);
        var application = await docker.InspectContainerAsync(compose.ContainerName, cancellationToken).ConfigureAwait(false);
        var openedPath = Path.Combine(stage, "opened.json");
        if (!File.Exists(openedPath) && application.Exists)
            throw InstallerException.Refused("The application already exists before the replacement writer opening.");
        if (!application.Exists && scriptReplacement is null)
        {
            var environment = await File.ReadAllTextAsync(compose.EnvironmentFile, cancellationToken).ConfigureAwait(false);
            SafeFileSystem.WriteTextAtomic(compose.EnvironmentFile, RebindEnvironment(environment, false));
        }
        if (scriptReplacement is not null && manifest.PreviousImage is not null)
        {
            var rollbackFiles = ScriptReplacement.RollbackFiles(paths.InstanceRoot, compose);
            var previousModel = await docker.ComposeAsync(rollbackFiles.ComposeFile, rollbackFiles.EnvironmentFile,
                rollbackFiles.ProjectName, ["config"], cancellationToken).ConfigureAwait(false);
            manifest = manifest with { PreviousComposeModelSha256 = ComposeDeployment.ComputeSha256(previousModel.StandardOutput) };
        }
        var rendered = await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName, ["config"],
            cancellationToken).ConfigureAwait(false);
        var composeSha = ComposeDeployment.ComputeSha256(rendered.StandardOutput);
        manifest = manifest with { ComposeModelSha256 = composeSha };
        result = result with { ComposeModelSha256 = composeSha };
        var verificationToken = await ReadInstallationVerificationTokenAsync(paths, manifest, cancellationToken).ConfigureAwait(false);
        var lifecycleToken = await ReadLifecycleControlTokenAsync(paths, cancellationToken).ConfigureAwait(false);
        ValidateLifecycleControlToken(manifest, lifecycleToken);
        var siloName = SiloRuntimeProfile.ContainerNameFor(receipt.InstanceId);
        await RequireTargetAsync().ConfigureAwait(false);
        await docker.EnsureSiloDataRootExclusiveAsync(dataRoot, siloName, cancellationToken).ConfigureAwait(false);
        var replicationIntentPath = Path.Combine(stage, "replication-intent.json");
        if (takeover is not null)
        {
            await ProveArchiveAccessAsync(request, paths, takeover, revoked: true, cancellationToken).ConfigureAwait(false);
            await ClearFrozenArchiveRuleAsync(docker, compose, stage, siloName, dataRoot, siloImage, retainedSilo.Bucket,
                cancellationToken).ConfigureAwait(false);
        }
        if (!application.Exists)
            await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
                ["up", "--detach", "--no-deps", SiloRuntimeProfile.ServiceName], cancellationToken).ConfigureAwait(false);
        await docker.WaitForSiloHealthyAsync(siloName, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        var storage = await SiloInstallation.VerifyContainerAsync(docker, receipt.InstanceId, siloName, dataRoot, siloImage,
            expectApplication: application.Running, cancellationToken).ConfigureAwait(false);
        var storageId = storage.ContainerId!;
        if (takeover is not null && primaryLoss)
            await RequireArchiveCredentialDisabledAsync(request, docker, storageId, takeover, cancellationToken).ConfigureAwait(false);
        if (takeover is null || !File.Exists(replicationIntentPath))
            await RequireReplicationHeldAsync(docker, storageId, retainedSilo.Bucket, cancellationToken).ConfigureAwait(false);

        var credentialPath = Path.Combine(stage, "writer.json");
        var preparedInventoryPath = Path.Combine(stage, "inventory-verified.json");
        SiloActivationInventory inventory;
        if (!File.Exists(preparedInventoryPath))
        {
            await VerifyRecoveredSiloVersionsAsync(docker, storageId, retainedSilo.Bucket, archive.Silo!.Versions, cancellationToken)
                .ConfigureAwait(false);
            if (retired is not null)
                await CarrySurvivingSiloAuthorityAsync(paths, stage, retirementRoot!, retired, cancellationToken).ConfigureAwait(false);
            var readFence = await docker.ExecSiloScriptAsync(storageId, SiloRuntimeProfile.ReadFenceScript(retainedSilo.Bucket),
                cancellationToken).ConfigureAwait(false);
            var currentFence = SelectSealedFence(readFence, archive.Silo.Versions);
            if (archive.Silo.SealedFence is { } sealedFence && currentFence != sealedFence)
                throw InstallerException.Refused("The restored current writer fence differs from the sealed predecessor.");
            inventory = new(intent, currentFence);
            WriteRecoveryFile(preparedInventoryPath, inventory);
        }
        else
        {
            inventory = await ReadRecoveryFileAsync<SiloActivationInventory>(preparedInventoryPath, cancellationToken).ConfigureAwait(false);
            if (inventory.Intent != intent || !archive.Silo!.Versions.Contains(inventory.Fence) ||
                inventory.Fence.Key != CameraAgentSiloBinding.FenceKey || inventory.Fence.DeleteMarker ||
                archive.Silo.SealedFence is { } sealedFence && inventory.Fence != sealedFence)
                throw InstallerException.Refused("The verified recovery inventory does not bind the sealed predecessor.");
        }
        SiloActivationCredential credential;
        if (File.Exists(credentialPath))
        {
            credential = await ReadRecoveryFileAsync<SiloActivationCredential>(credentialPath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var rootUser = await ReadSecretAsync(Path.Combine(SiloRuntimeProfile.RootSecretsDirectory(paths), "root-user"), cancellationToken)
                .ConfigureAwait(false);
            var frozenAccessKey = await ReadSecretAsync(Path.Combine(paths.ConfigRoot, "secrets", SiloRuntimeProfile.WriterAccessKeySetting),
                cancellationToken).ConfigureAwait(false);
            var (access, secret) = await SiloBootstrapStore.ReplaceRecoveredWriterAsync(ExecuteOnSiloAsync, retainedSilo.Bucket,
                retainedSilo.WriterGeneration + 1, rootUser, frozenAccessKey, cancellationToken).ConfigureAwait(false);
            credential = new(access, secret);
            WriteRecoveryFile(credentialPath, credential);
        }

        JsonObject opening;
        if (File.Exists(openedPath))
        {
            opening = await ReadRecoveryFileAsync<JsonObject>(openedPath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var secretDirectory = Path.Combine(paths.ConfigRoot, "secrets");
            SafeFileSystem.WriteTextAtomic(Path.Combine(secretDirectory, SiloRuntimeProfile.WriterAccessKeySetting), credential.Access);
            SafeFileSystem.WriteTextAtomic(Path.Combine(secretDirectory, SiloRuntimeProfile.WriterSecretKeySetting), credential.Secret);
            var command = new List<string> { "run", "--rm", "--no-deps", "--no-TTY", "--volume", $"{witness}:/run/hvo-silo-witness" };
            var input = archiveReceipt is null ? null : await StageArchiveTakeoverInputAsync(request, paths, stage, retirementRoot,
                retired, point, archiveReceipt, primaryLoss ? retainedManifest.DockerDaemon.Id : null, cancellationToken).ConfigureAwait(false);
            if (input is not null) command.AddRange(["--volume", $"{input}:/run/hvo-silo-takeover:ro"]);
            command.AddRange(["cameraagent", "--hvo-open-recovery-generation", receipt.OperationId.ToString("D"), daemon.Id,
                retainedSilo.WriterGeneration.ToString(CultureInfo.InvariantCulture), intent.StartedUtc.ToString("O", CultureInfo.InvariantCulture)]);
            ProcessResult opened;
            try
            {
                opened = await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName, command,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (input is not null) ClearArchiveTakeoverSecrets(input);
            }
            opening = JsonNode.Parse(SiloRuntimeProfile.ParseScriptResult(opened, "opened", "recovery generation").GetRawText())!.AsObject();
            WriteRecoveryFile(openedPath, opening);
        }
        var generation = (int)opening["generation"]!;
        var nextFence = SiloRuntimeProfile.Fence(receipt.InstanceId, credential.Access, intent.StartedUtc, generation);
        var fence = SiloRuntimeProfile.ParseScriptResult(
            await ExecuteOnSiloAsync(SiloRuntimeProfile.AdvanceFenceScript(retainedSilo.Bucket,
                inventory.Fence.VersionId, inventory.Fence.Sha256!, nextFence)).ConfigureAwait(false),
            "fenced", "writer fence");
        var replacement = manifest.Silo! with
        {
            WriterGeneration = generation,
            WriterAccessKeyId = credential.Access,
            WriterAuthoritySha256 = (string?)opening["authoritySha256"],
            FirstBootPauseId = intent.PauseId,
            FenceVersionId = fence.GetProperty("versionId").GetString()!,
            FenceSha256 = fence.GetProperty("sha256").GetString()!
        };
        manifest = manifest with { Silo = replacement };
        if (takeover is not null)
            await ResumeVerifiedArchiveAsync(request, docker, storageId, paths, retainedSilo.Bucket, stage, generation,
                takeover, intent, cancellationToken).ConfigureAwait(false);
        if (!application.Exists)
        {
            var settings = Path.Combine(paths.ConfigRoot, "secrets");
            foreach (var (key, value) in SiloRuntimeProfile.BindingSettings(replacement))
                SafeFileSystem.WriteTextAtomic(Path.Combine(settings, key), value);
            SafeFileSystem.WriteTextAtomic(Path.Combine(settings, "CameraAgent__FirstBootPause__Id"), intent.PauseId.ToString("D"));
            await SeedRecoveryPauseAsync(docker, compose, intent.PauseId, cancellationToken).ConfigureAwait(false);
            await RequireTargetAsync().ConfigureAwait(false);
        }
        if (!application.Running)
            await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
                ["up", "--detach", "--no-deps", "cameraagent"], cancellationToken).ConfigureAwait(false);
        var owner = ownerClientFactory?.Invoke(result.Url) ?? new OwnerBootstrapClient(result.Url);
        var verifiedInstallation = await VerifyCandidateAsync(owner, docker, compose, paths, manifest, result,
            manifest.Image, verificationToken, receipt.RuntimeUid, receipt.RuntimeGid, cancellationToken).ConfigureAwait(false);
        var pauseClient = pauseClientFactory?.Invoke(result.Url) ?? new SiloFirstBootClient(result.Url);
        var status = await pauseClient.ReadAsync(lifecycleToken, cancellationToken).ConfigureAwait(false);
        if (status.Id != intent.PauseId || !status.InForce || status.Resumed || !status.Seeded)
            throw InstallerException.Refused("The replacement is not held by its own recovery admission pause.");
        var verified = await SiloInstallation.VerifyAsync(docker, paths, receipt.InstanceId, replacement, manifest.Image, manifest, cancellationToken)
            .ConfigureAwait(false);
        if (verified.Readiness == "not-ready")
            throw InstallerException.Refused("The replacement failed Silo readiness and stays paused.");
        await RequireTargetAsync().ConfigureAwait(false);

        var completed = DateTimeOffset.UtcNow;
        manifest = verifiedInstallation.ApplyLocationTo(manifest);
        await SafeFileSystem.WriteJsonAtomicAsync(paths.ManifestPath,
            manifest with { LastLifecycleOperationId = receipt.OperationId, UpdatedUtc = completed },
            DeploymentJsonContext.Default.InstanceManifest, cancellationToken).ConfigureAwait(false);
        await SafeFileSystem.WriteJsonAtomicAsync(paths.ResultPath, result with { CompletedUtc = completed },
            DeploymentJsonContext.Default.InstallationResult, cancellationToken).ConfigureAwait(false);
        if (crossRoot) PathPrograms.RequireDetached(paths);
        await InstallRecordStore.SettleInstanceAsync(installRecord ?? InstallRecordLocation.For(paths.ProductRoot, request.ProductionProductRoot),
            paths, manifest, InstallRecordEvent.Install, cancellationToken).ConfigureAwait(false);
        var report = SiloBackupReport(receipt, request.ReceiptSha256!);
        report["state"] = "resume-ready";
        report["targetDaemonId"] = daemon.Id;
        report["writerGeneration"] = generation;
        report["admissionPaused"] = true;
        report["expiryHeld"] = true;
        report["admissionsAfterCutoff"] = retired is null ? JsonValue.Create("unknown") : JsonValue.Create(retired.AdmissionsAfterCutoff);
        report["lastAdmissionAfterCutoffUtc"] = retired?.LastAdmissionUtc;
        if (retired is not null)
            report["observedAdmissionGapMs"] = retired.LastAdmissionUtc is { } last
                ? Math.Max(0, (last - point.CutoffUtc).TotalMilliseconds) : 0;
        report["primaryLossConfirmed"] = primaryLoss;
        report["verifiedJournal"] = opening["authority"]?.DeepClone();
        if (takeover is not null)
        {
            report["archiveAuthority"] = opening["archiveAuthority"]?.DeepClone();
            report["archiveRemaps"] = opening["archiveRemaps"]?.DeepClone();
            report["archiveReplicationVerified"] = true;
        }
        report["activationDurationMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        WriteRecoveryFile(completePath, report);
        await CompleteInstallationAsync().ConfigureAwait(false);
        return report;

        Task<PathPrograms.RecoveryPlan> PlanProgramsAsync(string instance) =>
            PathPrograms.PlanRecoveryAsync(stage, instance, retainedManifest, paths, request.ProductionProductRoot,
                applicationImage.ImageId, archive.Entries, cancellationToken, userProfile, sharedBin);

        string RebindEnvironment(string environment, bool rollback)
        {
            foreach (var (key, value) in new (string, string)[]
            {
                ("HVO_CONFIG_ROOT", paths.ConfigRoot), ("HVO_STATE_ROOT", paths.StateRoot),
                ("HVO_PASSWORD_FILE", passwordFile), ("HVO_SILO_DATA_ROOT", dataRoot),
                ("CAMERAAGENT_IMAGE", rollback ? retainedManifest.PreviousImage!.ImageId : applicationImage.ImageId),
                ("HVO_SILO_IMAGE", siloImage.ImageId)
            })
                environment = ReplaceEnvironmentValue(environment, key, value);
            if (rollback)
            {
                // A prior image can have a different catalog selection. Preserve its authenticated relative paths.
                environment = RebindPreviousCatalog(environment, "HVO_CATALOG_ROOT", required: true);
                return RebindPreviousCatalog(environment, "HVO_DEEP_SKY_CATALOG_ROOT", required: false);
            }
            environment = ReplaceEnvironmentValue(environment, "HVO_CATALOG_ROOT", paths.CatalogRoot);
            if (manifest.DeepSkyCatalog is { } deepCatalog)
                environment = ReplaceEnvironmentValue(environment, "HVO_DEEP_SKY_CATALOG_ROOT", deepCatalog.InstallRoot);
            return environment;
        }

        string RebindPreviousCatalog(string environment, string key, bool required)
        {
            var prefix = key + "=";
            var line = environment.Split('\n').FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
            if (line is null) return required ? throw ScriptDeployment.InvalidAttachment() : environment;
            var source = line[prefix.Length..];
            if (!Path.IsPathFullyQualified(source)) throw ScriptDeployment.InvalidAttachment();
            var target = RebindInstancePath(source, retainedManifest.ProductRoot, paths.ProductRoot);
            return ReplaceEnvironmentValue(environment, key, target);
        }

        Task CompleteInstallationAsync() => installation.Status == InstallationStatus.Completed ? Task.CompletedTask :
            SafeFileSystem.WriteJsonAtomicAsync(paths.StatePath, installation with
            {
                Phase = InstallationPhase.Completed,
                Status = InstallationStatus.Completed,
                UpdatedUtc = DateTimeOffset.UtcNow
            }, DeploymentJsonContext.Default.InstallationState, cancellationToken);

        Task<ProcessResult> ExecuteOnSiloAsync(string script) => docker.ExecSiloScriptAsync(storageId, script, cancellationToken);

        CatalogInstallationIdentity RebindCatalog(CatalogInstallationIdentity catalog) =>
            catalog with { InstallRoot = RebindInstancePath(catalog.InstallRoot, retainedManifest.ProductRoot, paths.ProductRoot) };

        async Task<DockerDaemonIdentity> RequireTargetAsync()
        {
            var actual = await docker.PreflightAsync(cancellationToken).ConfigureAwait(false);
            return actual.Id == request.TargetDaemonId ? actual :
                throw InstallerException.Refused("The local Docker daemon differs from the authorized recovery target.");
        }
    }

    private static string RebindInstancePath(string path, string sourceRoot, string targetRoot)
    {
        var relative = Path.GetRelativePath(sourceRoot, path);
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative))
            throw InstallerException.Refused("An external mount in the source installation must be staged inside the replacement product root.");
        return Path.Combine(targetRoot, relative);
    }

    private static async Task VerifyStagedInstanceAsync(string stage, string instance, BackupRecord receipt,
        BackupArchiveManifest archive, CancellationToken cancellationToken)
    {
        var expected = archive.Entries.Where(static entry => entry.Type == BackupArchiveEntry.FileType &&
                entry.Path.StartsWith(BackupArchive.InstancePrefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path[BackupArchive.InstancePrefix.Length..], entry => (entry.Size, entry.Sha256!),
                StringComparer.Ordinal);
        var reference = archive.StateSnapshot;
        var snapshots = Path.Combine(stage, "snapshots", reference.OperationId.ToString("D"), reference.SnapshotId.ToString("D"));
        var verified = await CameraAgentStateSnapshot.VerifyDirectoryAsync(snapshots, receipt.InstanceId, reference, cancellationToken)
            .ConfigureAwait(false);
        foreach (var database in verified.Databases.Where(static database => database.Present))
            expected.Add("state/" + database.RelativePath, (database.Length, database.Sha256!));
        var pending = new Stack<string>();
        pending.Push(instance);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                SafeFileSystem.EnsureSafeExistingAncestors(path);
                if (Directory.Exists(path))
                {
                    pending.Push(path);
                    continue;
                }
                if (!expected.Remove(Path.GetRelativePath(instance, path), out var entry) ||
                    new FileInfo(path).Length != entry.Item1 ||
                    await SafeFileSystem.ComputeSha256Async(path, cancellationToken).ConfigureAwait(false) != entry.Item2)
                    throw InstallerException.Refused("A staged recovery file differs from the authenticated backup.");
            }
        }
        if (expected.Count != 0)
            throw InstallerException.Refused("The staged recovery is missing authenticated files.");
    }

    private static async Task VerifyRecoveredSiloVersionsAsync(DockerClient docker, string id, string bucket,
        IReadOnlyList<SiloBackupVersion> versions, CancellationToken cancellationToken)
    {
        var result = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.BackupInventoryScript(bucket), cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 || !SiloBackupInventory.ParseVersions(result.StandardOutput).ToHashSet()
                .SetEquals(versions.Select(static version => version with { Sha256 = null })))
            throw InstallerException.Refused("The restored Silo's exact version census differs from the sealed backup.");
        foreach (var batch in versions.Where(static version => !version.DeleteMarker).Chunk(128))
        {
            var hashes = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.BackupVersionHashesScript(bucket, batch),
                cancellationToken).ConfigureAwait(false);
            if (hashes.ExitCode != 0 || !hashes.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .SequenceEqual(batch.Select(static version => version.Sha256), StringComparer.Ordinal))
                throw InstallerException.Refused("A restored exact Silo version failed its sealed SHA-256.");
        }
    }

    internal static SiloBackupVersion SelectSealedFence(ProcessResult current, IReadOnlyList<SiloBackupVersion> census)
    {
        var fence = SiloRuntimeProfile.ParseScriptResult(current, "current-fence", "writer fence");
        var versionId = fence.GetProperty("versionId").GetString();
        var sha256 = fence.GetProperty("sha256").GetString();
        return census.SingleOrDefault(item => item.Key == CameraAgentSiloBinding.FenceKey && !item.DeleteMarker &&
            item.VersionId == versionId && item.Sha256 == sha256) ??
            throw InstallerException.Refused("The current writer fence is absent from the sealed version census.");
    }

    private static async Task CarrySurvivingSiloAuthorityAsync(InstallationPaths paths, string stage, string retiredRoot,
        SiloRetirementProof retired, CancellationToken cancellationToken)
    {
        var orbital = Path.GetDirectoryName(CameraAgentStateLayout.OrbitalElementsStore)!;
        foreach (var file in retired.ProviderFiles)
        {
            var parent = Path.GetDirectoryName(file.RelativePath);
            if (!OrbitalContentDirectories.Any(name => Path.Combine(orbital, name) == parent) ||
                Path.GetFileName(file.RelativePath) is "." or ".." || Path.GetFileName(file.SavedFile) != file.SavedFile ||
                !SiloBackupPoint.Digest(file.Sha256))
                throw InstallerException.Refused("The retirement record names an invalid orbital provider content file.");
            await CopyVerifiedSurvivorAsync(Path.Combine(retiredRoot, file.SavedFile),
                CameraAgentStateSnapshot.StorePath(paths.StateRoot, file.RelativePath), file.Sha256, sqlite: false).ConfigureAwait(false);
        }

        var floors = retired.Floors;
        var counterStores = floors.Select(static floor => floor.Store).ToHashSet(StringComparer.Ordinal);
        foreach (var store in retired.SurvivingStores)
        {
            if (retired.Intent.Archive is not null && store.RelativePath == SiloPublicationDatabase) continue;
            var isProvider = RecoveryProviderStores.Contains(store.RelativePath, StringComparer.Ordinal);
            if ((!isProvider && !counterStores.Contains(store.RelativePath)) ||
                store.SnapshotFile is not { } name || Path.GetFileName(name) != name ||
                !SiloBackupPoint.Digest(store.Sha256))
                throw InstallerException.Refused("The retirement record names an invalid surviving store.");
            var source = Path.Combine(retiredRoot, name);
            var target = CameraAgentStateSnapshot.StorePath(paths.StateRoot, store.RelativePath);
            if (!isProvider && File.Exists(target)) continue;
            await CopyVerifiedSurvivorAsync(source, target, store.Sha256!, sqlite: true,
                mergeEnvironment: store.RelativePath == CameraAgentStateLayout.EnvironmentalObservationsStore).ConfigureAwait(false);
        }
        var plan = CameraAgentStateCounters.PlanCarry(floors,
            relative => File.Exists(CameraAgentStateSnapshot.StorePath(paths.StateRoot, relative))
                ? CameraAgentStateSnapshot.StorePath(paths.StateRoot, relative) : null,
            Path.Combine(stage, "counter-trial"));
        if (plan.Uncarried.Count != 0)
            throw InstallerException.Refused("A surviving issued-identity floor cannot be carried into the recovered stores.");
        foreach (var store in counterStores)
        {
            var path = CameraAgentStateSnapshot.StorePath(paths.StateRoot, store);
            if (!File.Exists(path))
                throw InstallerException.Refused("A surviving issued-identity floor has no recovered store.");
            CameraAgentStateCounters.CarryStaged(path, store, plan.Floors);
        }

        async Task CopyVerifiedSurvivorAsync(string source, string target, string expected, bool sqlite, bool mergeEnvironment = false)
        {
            var temporary = target + $".recovery-store-{Guid.NewGuid():N}";
            var directory = Path.GetDirectoryName(target)!;
            SafeFileSystem.EnsureSafeExistingAncestors(directory);
            Directory.CreateDirectory(directory);
            try
            {
                var digest = await SafeFileSystem.CopyPrivateFileAsync(source, temporary, cancellationToken).ConfigureAwait(false);
                if (digest != expected)
                    throw InstallerException.Refused("The surviving file failed its retirement digest.");
                if (mergeEnvironment && File.Exists(target))
                {
                    await CarryEnvironmentalPollFloorsAsync(temporary, target, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (sqlite)
                {
                    foreach (var suffix in CameraAgentStateLayout.SqliteSidecarSuffixes)
                        File.Delete(target + suffix);
                }
                File.Move(temporary, target, overwrite: true);
                SafeFileSystem.FlushDirectoryChain(directory, paths.InstanceRoot);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    internal static async Task CarryEnvironmentalPollFloorsAsync(string source, string target, CancellationToken cancellationToken)
    {
        using var restored = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = target,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await restored.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var survivor = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await survivor.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var read = survivor.CreateCommand();
        read.CommandText = """
            SELECT source_id, observation_kind, required, next_poll_unix_ms FROM environmental_source_runtime
            WHERE next_poll_unix_ms IS NOT NULL;
            """;
        await using var floors = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await using var transaction = await restored.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        using var carry = restored.CreateCommand();
        carry.Transaction = (SqliteTransaction)transaction;
        carry.CommandText = """
            INSERT INTO environmental_source_runtime(source_id, observation_kind, required, consecutive_failures, next_poll_unix_ms)
            VALUES ($source, $kind, $required, 0, $floor)
            ON CONFLICT(source_id) DO UPDATE SET next_poll_unix_ms = excluded.next_poll_unix_ms
            WHERE next_poll_unix_ms IS NULL OR next_poll_unix_ms < excluded.next_poll_unix_ms;
            """;
        var id = carry.Parameters.Add("$source", SqliteType.Text);
        var kind = carry.Parameters.Add("$kind", SqliteType.Text);
        var required = carry.Parameters.Add("$required", SqliteType.Integer);
        var floor = carry.Parameters.Add("$floor", SqliteType.Integer);
        while (await floors.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            id.Value = floors.GetString(0);
            kind.Value = floors.GetString(1);
            required.Value = floors.GetInt64(2);
            floor.Value = floors.GetInt64(3);
            await carry.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SeedRecoveryPauseAsync(DockerClient docker, ComposeFiles compose, Guid pause,
        CancellationToken cancellationToken)
    {
        var seeded = await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
            ["run", "--rm", "--no-deps", "--no-TTY", "cameraagent", "--hvo-initialize-first-boot-state"], cancellationToken)
            .ConfigureAwait(false);
        var result = SiloRuntimeProfile.ParseScriptResult(seeded, "seeded", "recovery pause");
        if (result.GetProperty("id").GetGuid() != pause || !result.GetProperty("inForce").GetBoolean())
            throw InstallerException.Refused("The replacement admission pause could not be seeded.");
    }
}
