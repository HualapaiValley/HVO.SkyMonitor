using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("owner-password-change-required", false)]
    [DataRow("owner-ready", false)]
    [DataRow("owner-ready", true)]
    [DataRow("owner-password-change-required", true)]
    public Task SiloReplacementRetriesTheFenceAndResumesAfterTheRestoredCutoff(string liveOwnerState, bool beta1Result)
        => VerifySiloReplacementAsync(liveOwnerState, beta1Result);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloActivationRejectsUnsupportedArchivedOwnerStateBeforeMutation()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, unsupportedArchivedOwnerState: true);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public Task SiloReplacementDetachesOnlyAuthenticatedScriptsBeforeStartingCapture(bool corruptAttachment, bool staleRollback)
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true,
            corruptAttachment: corruptAttachment, staleRollback: staleRollback);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("empty")]
    [DataRow("same-hash")]
    [DataRow("shared")]
    [DataRow("no-records")]
    [DataRow("same-root")]
    [DataRow("image-only-upgrade")]
    [DataRow("revisit-evicted")]
    [DataRow("revisit-retained")]
    [DataRow("revisit-evicted-then-next")]
    [DataRow("revisit-retained-then-next")]
    public Task SiloReplacementPathOwnershipAllowsNormalUninstall(string scenario)
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: scenario);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("revisit-evicted")]
    [DataRow("revisit-retained")]
    [DataRow("revisit-evicted-then-next")]
    [DataRow("revisit-retained-then-next")]
    public Task SiloReplacementAllowsNormalUninstallAfterCatalogRollback(string scenario)
    {
        var bundle = Environment.GetEnvironmentVariable("HVO_OPENNGC_CATALOG_BUNDLE");
        if (string.IsNullOrEmpty(bundle)) Assert.Inconclusive("Set HVO_OPENNGC_CATALOG_BUNDLE for the OpenNGC lifecycle.");
        return VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: scenario, openNgcBundle: bundle);
    }

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloReplacementRefusesMissingPathCacheBeforeMovingOrOpening()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: "missing-cache");

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("active-hash")]
    [DataRow("active-version")]
    [DataRow("active-role")]
    [DataRow("foreign-saved")]
    [DataRow("substituted-current")]
    public Task SiloReplacementRefusesUnboundPathRecordsBeforeOpening(string scenario)
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: scenario);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("production-roots")]
    [DataRow("production-foreign-user")]
    [DataRow("production-foreign-shared")]
    public Task SiloReplacementAcceptsDifferentProductionRootsWithoutPublishingPrograms(string scenario)
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: scenario);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("production-foreign-user")]
    [DataRow("production-foreign-shared")]
    public async Task SiloReplacementSearchesForeignHomeWithoutListingOrPublishingPrograms(string scenario)
    {
        if (NativeLinux.getuid() == 0) Assert.Inconclusive("Directory search permissions require a non-root test user.");
        using var homes = new TemporaryDirectory();
        var bin = Directory.CreateDirectory(Path.Combine(homes.Path, "deployer", ".local", "bin")).FullName;
        var mode = File.GetUnixFileMode(homes.Path);
        try
        {
            File.SetUnixFileMode(homes.Path, UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Directory.GetDirectories(homes.Path));
            Assert.IsTrue(Directory.Exists(bin));
            await VerifySiloReplacementAsync("owner-ready", beta1Result: false, programScenario: scenario, foreignBin: bin);
            Assert.IsEmpty(Directory.GetFileSystemEntries(bin));
        }
        finally { File.SetUnixFileMode(homes.Path, mode); }
    }

    private static async Task ContradictActiveSetAsync(LifecycleFixture fixture, string scenario)
    {
        var file = Path.Combine(fixture.Paths.DeploymentStateRoot, $"path-programs-{fixture.Manifest.Image.ImageId[7..]}.json");
        var set = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file), DeploymentJsonContext.Default.PathProgramSet)!;
        var installer = set.Programs.First(program => program.Name == "hvo-sky-install");
        var client = set.Programs.Single(program => program.Name == "hvo-sky");
        Assert.AreNotEqual(installer.Sha256, client.Sha256);
        var shared = PathPrograms.Locations.Isolated(fixture.Root).SharedBin;
        var changed = scenario switch
        {
            "active-hash" => client with { Sha256 = installer.Sha256 },
            "active-role" => client with { Target = Path.Combine(shared, client.Name) },
            _ => client
        };
        await SafeFileSystem.WriteJsonAtomicAsync(file, set with
        {
            Version = scenario == "active-version" ? "1.1.0" : set.Version,
            Programs = set.Programs.Select(program => program == client ? changed : program).ToArray()
        }, DeploymentJsonContext.Default.PathProgramSet, CancellationToken.None);
    }

    private static async Task<(string[] Source, string[] Destination)> RecordProductionTargetsAsync(
        LifecycleFixture fixture, string scenario, string foreignBin, string userProfile, string destinationSharedBin)
    {
        // Keep publication inside the fixture. Only the two archived records name host paths.
        var locations = PathPrograms.Locations.Production(Path.Combine(userProfile, ".local", "bin"));
        var sourceBin = scenario == "production-roots" ? locations.UserBin : foreignBin;
        if (scenario != "production-roots")
            Assert.AreNotEqual(locations.UserBin, sourceBin);
        string[] Targets(string bin, string sharedBin) =>
        [
            Path.Combine(scenario == "production-foreign-shared" ? sharedBin : bin, "hvo-sky"),
            Path.Combine(bin, "hvo-sky-install"), locations.MachineInstaller
        ];
        var targets = Targets(sourceBin, locations.SharedBin);
        var image = $"path-programs-{fixture.Manifest.Image.ImageId[7..]}.json";
        foreach (var name in new[] { PathPrograms.RecordName, image })
        {
            var file = Path.Combine(fixture.Paths.DeploymentStateRoot, name);
            var set = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file), DeploymentJsonContext.Default.PathProgramSet)!;
            var programs = set.Programs.Select((program, index) => program with { Target = targets[index] }).ToArray();
            await SafeFileSystem.WriteJsonAtomicAsync(file, set with { Programs = programs },
                DeploymentJsonContext.Default.PathProgramSet, CancellationToken.None);
        }
        return (targets, Targets(locations.UserBin, destinationSharedBin));
    }

    private static async Task<InstanceManifest> UpgradeWithoutReleaseAsync(LifecycleFixture fixture, ReleaseFixture release)
    {
        var token = CancellationToken.None;
        var acquired = await ReleaseAcquirer.AcquireImageAsync(release.Folder, ReleaseImageSource.Registry,
            fixture.Manifest.DockerDaemon.Architecture, token);
        Assert.IsNotNull(acquired);
        await ReleaseRecords.SettleAsync(fixture.Paths, acquired, fixture.Manifest.Image, token);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var upgraded = await RunSiloLifecycleAsync(fixture, new FakeLifecycleClient(), UpgradeRequest(fixture));
        Assert.AreEqual("completed", upgraded.Outcome);
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
        Assert.AreEqual(CandidateImageId, manifest.Image.ImageId);
        Assert.AreEqual(fixture.Manifest.Image.ImageId, manifest.PreviousImage!.ImageId);
        Assert.IsNull(await ReleaseRecords.VersionOfAsync(fixture.Paths, manifest.Image.ImageId, token));
        Assert.AreEqual(release.Version, await ReleaseRecords.VersionOfAsync(fixture.Paths, manifest.PreviousImage.ImageId, token));
        var retained = await PathPrograms.ProjectAsync(fixture.Paths, token);
        Assert.AreEqual(2, retained.Count);
        Assert.IsTrue(retained.All(program => program.Name == "hvo-sky-install"));
        return manifest;
    }

    private static async Task<(InstanceManifest Manifest, string PublicationId)> RevisitReleaseAsync(
        LifecycleFixture fixture, bool evicted, bool subsequentUpgrade, string? openNgcBundle)
    {
        var token = CancellationToken.None;
        if (openNgcBundle is not null)
        {
            var compose = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
            var text = await File.ReadAllTextAsync(compose, token) + "    volumes:\n      - ${HVO_CATALOG_ROOT:?catalog root required}:/app/catalog:ro\n";
            SafeFileSystem.WriteTextAtomic(compose, text);
            var digest = ComposeDeployment.ComputeSha256(text);
            var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, fixture.Manifest with { ComposeModelSha256 = digest },
                DeploymentJsonContext.Default.InstanceManifest, token);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result with { ComposeModelSha256 = digest },
                DeploymentJsonContext.Default.InstallationResult, token);
        }
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        var running = fixture.Manifest.Image;
        var releases = new List<(string Version, string Reference, string Id)>();
        foreach (var version in new[] { "1.2.0-dev.1", "1.2.0-dev.2", "1.2.0-dev.3" })
        {
            using var release = CandidateRelease(fixture, out var id, version: version);
            await UpgradeAsync(fixture.Request(LifecycleOperationKind.Upgrade) with { Release = release.Folder }, id, id);
            releases.Add((version, release.DigestReference, id));
        }

        // Release history holds C and B. Both A and B still have their own PATH set.
        var (a, b, c) = (releases[0], releases[1], releases[2]);
        Assert.IsNull(await ReleaseRecords.VersionOfAsync(fixture.Paths, a.Id, token));
        Assert.AreEqual(b.Version, await ReleaseRecords.VersionOfAsync(fixture.Paths, b.Id, token));
        var revisit = evicted ? a : b;
        fixture.Runner.CandidateLabels["org.opencontainers.image.version"] = revisit.Version;
        await UpgradeAsync(UpgradeRequest(fixture) with { ImageReference = revisit.Reference }, revisit.Reference, revisit.Id);
        Assert.AreEqual(3, (await PathPrograms.ProjectAsync(fixture.Paths, token)).Count);

        fixture.Runner.CandidateLabels.Clear();
        if (openNgcBundle is not null)
            fixture.Runner.CandidateLabels["io.hvo.skymonitor.catalog-manifest-version"] = "4";
        await UpgradeAsync(UpgradeRequest(fixture), CandidateReference, CandidateImageId);
        if (subsequentUpgrade)
        {
            var reference = "ghcr.io/example/cameraagent@sha256:" + new string('6', 64);
            await UpgradeAsync(UpgradeRequest(fixture) with { ImageReference = reference }, reference, "sha256:" + new string('7', 64));
        }
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
        Assert.AreEqual(subsequentUpgrade ? CandidateImageId : revisit.Id, manifest.PreviousImage!.ImageId);
        if (openNgcBundle is not null)
        {
            var install = fixture.Request(LifecycleOperationKind.CatalogInstall) with { InstanceId = null, CatalogBundle = openNgcBundle };
            var installed = await RunSiloLifecycleAsync(fixture, new FakeLifecycleClient(), install);
            Assert.AreEqual("openngc-production", installed.Catalog!.CatalogId);
            var select = fixture.Request(LifecycleOperationKind.CatalogSelect) with { CatalogVersion = installed.Catalog.PackageVersion };
            var selected = await RunSiloLifecycleAsync(fixture, new FakeLifecycleClient(), select);
            Assert.AreEqual("completed", selected.Outcome);
            Assert.AreEqual(installed.Catalog, selected.DeepSkyCatalog);
            var rollback = fixture.Request(LifecycleOperationKind.CatalogRollback) with { CatalogFamily = "deep-sky" };
            var reverted = await RunSiloLifecycleAsync(fixture, new FakeLifecycleClient(), rollback);
            Assert.AreEqual("completed", reverted.Outcome);
            manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
            Assert.IsNull(manifest.PreviousImage);
            Assert.IsNull(manifest.PreviousComposeModelSha256);
            Assert.IsNull(manifest.DeepSkyCatalog);
            Assert.AreEqual(installed.Catalog, manifest.PreviousDeepSkyCatalog);
        }
        Assert.AreEqual(running.ImageId, manifest.Image.ImageId);
        var directory = fixture.Paths.DeploymentStateRoot;
        var history = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Path.Combine(directory, ReleaseRecords.RecordsFileName), token),
            DeploymentJsonContext.Default.CameraAgentImageReleaseRecords)!;
        Assert.AreEqual(evicted ? c.Id : b.Id, history.Records.Single().ImageId);
        var publication = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Path.Combine(directory, PathPrograms.RecordName), token),
            DeploymentJsonContext.Default.PathProgramSet)!;
        Assert.AreEqual(revisit.Id, publication.ImageId);
        Assert.AreEqual(revisit.Version, publication.Version);
        var retained = await PathPrograms.ProjectAsync(fixture.Paths, token);
        Assert.AreEqual(2, retained.Count);
        Assert.IsTrue(retained.All(program => program.Name == "hvo-sky-install"));
        return (manifest, revisit.Id);

        async Task UpgradeAsync(LifecycleRequest request, string reference, string id)
        {
            fixture.Runner.ConfigureRuntime(fixture.Paths, running.ImmutableReference, running.ImageId,
                reference, id, fixture.Uid, fixture.Gid);
            var upgraded = await RunSiloLifecycleAsync(fixture, new FakeLifecycleClient(), request);
            Assert.AreEqual("completed", upgraded.Outcome);
            Assert.AreEqual(id, upgraded.Image!.ImageId);
            running = upgraded.Image;
        }
    }

    private static async Task VerifySiloReplacementAsync(string liveOwnerState, bool beta1Result, bool unsupportedArchivedOwnerState = false,
        bool withScripts = false, bool corruptAttachment = false, bool staleRollback = false,
        ScriptHistory? history = null, string? programScenario = null, string? openNgcBundle = null,
        string foreignBin = "/home/hvo-source-deployer/.local/bin")
    {
        var crossRoot = programScenario is not (null or "same-root");
        var installPrograms = programScenario is not (null or "no-records");
        using var original = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var sourceHarness = new SiloHarness(original.Paths, original.InstanceId, architecture: original.Manifest.DockerDaemon.Architecture).Defaults();
        var harness = sourceHarness;
        history?.PrepareCutoff(original.Paths);
        using var witness = new RecoveryWitnessDirectory();
        using var appProcess = Process.Start("sleep", "60")!;
        using var siloProcess = Process.Start("sleep", "60")!;
        var token = CancellationToken.None;
        var manifest = original.Manifest with { Silo = harness.Identity with { ImageId = harness.Platform.ConfigDigest } };
        using var fixture = original.WithManifest(manifest);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
        result = result with { PasswordFile = Path.Combine(fixture.Paths.InstanceRoot, "owner-password") };
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        await WriteSiloManifestAsync(fixture, manifest.Silo!);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json"), "{}");
        foreach (var source in CameraAgentStateLayout.WritableBindSources(fixture.Paths.StateRoot,
                     HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess))
            SafeFileSystem.CreateRuntimeDirectory(source.HostPath, fixture.Uid, fixture.Gid);
        var env = Path.Combine(fixture.Paths.ConfigRoot, "compose", "instance.env");
        await File.AppendAllTextAsync(env, $"""
            HVO_CONFIG_ROOT={fixture.Paths.ConfigRoot}
            HVO_STATE_ROOT={fixture.Paths.StateRoot}
            HVO_PASSWORD_FILE={result.PasswordFile}
            HVO_SILO_DATA_ROOT={harness.DataRoot}
            HVO_SILO_IMAGE={manifest.Silo!.ImageId}

            """, token);
        var volume = Directory.CreateDirectory(Path.Combine(harness.DataRoot, ".minio.sys"));
        await File.WriteAllTextAsync(Path.Combine(volume.FullName, "format.json"), """{"format":"xl"}""", token);
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var ownerVerifications = 0;
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity)
        {
            CurrentOwnerBootstrapState = liveOwnerState,
            InspectVerification = expectation =>
            {
                ownerVerifications++;
                Assert.AreEqual(result.OwnerEmail, expectation.OwnerEmail);
                Assert.AreEqual(result.OwnerBootstrapState, expectation.OwnerBootstrapState);
                Assert.IsTrue(expectation.AllowCompletedPasswordReplacement);
            }
        };
        if (beta1Result)
            await WriteBeta1ReplacementResultAsync(fixture);
        if (unsupportedArchivedOwnerState)
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result with { OwnerBootstrapState = "owner-unsupported" },
                DeploymentJsonContext.Default.InstallationResult, token);
        // Model a protected attachment at the backup cutoff. The live scripted daemon has no such mounts,
        // so return its independent configuration before exercising the ordinary retirement checks.
        var composePath = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var prior = withScripts ? await File.ReadAllTextAsync(composePath, token) : null;
        const string standardTemplate = "services:\n  cameraagent:\n    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n" +
            "    volumes:\n      - /fixture/catalog:/app/catalog:ro\n  silo:\n    image: fixture\n";
        var rollbackRoot = Path.Combine(fixture.Paths.DeploymentStateRoot, "rollback");
        var rollbackPath = Path.Combine(rollbackRoot, "previous-compose.yml");
        var rollbackEnv = Path.Combine(rollbackRoot, "previous.env");
        var previousCatalog = Path.Combine(fixture.Root, "catalogs", "previous-selection");
        const string rollbackTemplate = standardTemplate + "# earlier version\n";
        if (withScripts)
        {
            var digest = new string('C', 64);
            var attached = ScriptDeployment.Attach(standardTemplate, fixture.InstanceId, digest);
            SafeFileSystem.WriteTextAtomic(env, await File.ReadAllTextAsync(env, token));
            SafeFileSystem.WriteTextAtomic(composePath, corruptAttachment
                ? attached.Replace("/run/hvo-script-ipc", "/run/foreign", StringComparison.Ordinal) : attached);
            var previous = ScriptDeployment.Attach(rollbackTemplate, fixture.InstanceId, digest);
            SafeFileSystem.WriteTextAtomic(rollbackPath, previous);
            SafeFileSystem.WriteTextAtomic(rollbackEnv, CameraAgentLifecycleManager.ReplaceEnvironmentValue(
                await File.ReadAllTextAsync(env, token), "HVO_CATALOG_ROOT", previousCatalog));
            var archived = manifest with
            {
                ScriptCompanionSha256 = digest,
                ComposeModelSha256 = ComposeDeployment.ComputeSha256(attached),
                PreviousImage = manifest.Image,
                PreviousComposeModelSha256 = staleRollback ? new string('0', 64) : ComposeDeployment.ComputeSha256(previous)
            };
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, archived,
                DeploymentJsonContext.Default.InstanceManifest, token);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result with { ComposeModelSha256 = archived.ComposeModelSha256 },
                DeploymentJsonContext.Default.InstallationResult, token);
        }
        var revisit = programScenario?.StartsWith("revisit-", StringComparison.Ordinal) == true;
        var imageOnly = revisit || programScenario == "image-only-upgrade";
        using var release = installPrograms && !revisit ? ReleaseFixture.Create(archivePlatforms: imageOnly ? [] : null) : null;
        if (release is not null)
            await PathPrograms.SettleAsync(fixture.Paths, InstallRequest.DefaultProductRoot, release.Folder, manifest.Image.ImageId, token);
        if (programScenario == "missing-cache")
            File.Delete(Directory.EnumerateFiles(Path.Combine(fixture.Paths.DeploymentStateRoot, "programs")).First());
        var contradictory = programScenario is "active-hash" or "active-version" or "active-role";
        if (contradictory)
            await ContradictActiveSetAsync(fixture, programScenario!);
        var productionRoots = programScenario?.StartsWith("production-", StringComparison.Ordinal) == true;
        // Keep the archived shared role at /usr/local/bin. Plan both destination bins under
        // absent paths so trust checks reach / without depending on the runner's bins or /tmp.
        var userProfile = productionRoots ? $"/hvo-recovery-{Guid.NewGuid():N}" : null;
        var sharedBin = productionRoots ? $"/hvo-shared-{Guid.NewGuid():N}/bin" : null;
        (string[] sourceTargets, string[] destinationTargets) = userProfile is not null && sharedBin is not null
            ? await RecordProductionTargetsAsync(fixture, programScenario!, foreignBin, userProfile, sharedBin) : ([], []);
        var hostTargets = sourceTargets.Union(destinationTargets).ToArray();
        var hostBefore = hostTargets.Select(NativeLinux.TryGetNodeIdentity).ToArray();
        var publicationId = manifest.Image.ImageId;
        if (revisit)
            (manifest, publicationId) = await RevisitReleaseAsync(fixture,
                programScenario!.Contains("evicted", StringComparison.Ordinal), programScenario.EndsWith("-then-next", StringComparison.Ordinal),
                openNgcBundle);
        else if (imageOnly)
            manifest = await UpgradeWithoutReleaseAsync(fixture, release!);
        using var cutoffFixture = fixture.WithManifest(manifest);
        var backup = await SealSiloFixtureAsync(cutoffFixture, vault, 50, token, rotated: true, baselineIngress: imageOnly);
        if (withScripts)
        {
            SafeFileSystem.WriteTextAtomic(composePath, prior!);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, manifest,
                DeploymentJsonContext.Default.InstanceManifest, token);
        }
        // Keep the unsupported state confined to the archive so retirement can verify the live installation.
        if (unsupportedArchivedOwnerState)
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        if (imageOnly)
            AdmitBaselineCapture(RawIngressPath(fixture.Paths), DateTimeOffset.UtcNow, 51);
        else
            ExecuteSql(RawIngressPath(fixture.Paths), "INSERT INTO raw_captures VALUES (1, 51)");
        var request = new SiloCommandRequest(SiloCommandKind.RetirePrimary, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            ProductionProductRoot = productionRoots ? fixture.Root : InstallRequest.DefaultProductRoot,
            Backup = backup.Name,
            ReceiptSha256 = backup.ReceiptSha256(),
            TargetDaemonId = manifest.DockerDaemon.Id,
            WitnessDirectory = witness.Path
        };
        var sourceExists = true;
        var storageExists = true;
        var activating = false;
        var interrupted = false;
        var fencesWritten = 0;
        var openings = 0;
        using var destination = crossRoot ? await LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Installed) : null;
        var target = destination is null ? fixture.Paths :
            InstallationPaths.Create(destination.Root, fixture.InstanceId, manifest.Catalog.CatalogId);
        var stage = Path.Combine(target.OperationsRoot, "recovery", backup.OperationId.ToString("D"));
        var lifecycle = new FakeLifecycleClient();
        Guid pauseId = default;
        using var camera = new FirstBootCamera(() => pauseId);
        const string newWriter = "NEWWRITERKEY00000001";
        const string newSecret = "replacementWriterSecret0000000000000";
        harness.CameraAgentImageId = manifest.Image.ImageId;
        fixture.Runner.ConfigureRuntime(fixture.Paths, manifest.Image.ImmutableReference, manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var runner = new ScriptedDocker(Answer);
        var docker = new DockerClient(runner);
        try
        {
            if (history is not null)
            {
                await history.IssueAfterCutoffAsync(fixture, vault, backup);
                if (history.InvalidRevision)
                {
                    var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                        CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle));
                    Assert.IsTrue(refusal.IsRefusal);
                    Assert.AreEqual("A surviving identity counter store could not be read. The source writer stays fenced.", refusal.Message);
                    Assert.AreEqual(1, lifecycle.PauseCount);
                    Assert.AreEqual(0, lifecycle.ResumeCount);
                    Assert.IsFalse(sourceExists);
                    Assert.IsTrue(storageExists);
                    await history.CheckStoppedRetirementAsync(fixture.Paths, backup);
                    return;
                }
            }
            var retired = await CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle);
            Assert.AreEqual("retired", (string?)retired["state"]);
            Assert.AreEqual(1L, (long?)retired["admissionsAfterCutoff"]);
            Assert.IsFalse(sourceExists);
            Assert.IsFalse(storageExists);
            Assert.AreEqual(1, lifecycle.PauseCount);
            var retirement = (string)retired["retirementDirectory"]!;
            var repeat = await CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle);
            Assert.AreEqual((string?)retired["retirementSha256"], (string?)repeat["retirementSha256"]);
            var sourceBefore = crossRoot ? FileSystemActivity.Snapshot(fixture.Root) : [];
            var programs = Path.Combine(target.ProductRoot, "programs");
            var registry = Path.Combine(target.OperationsRoot, PathPrograms.RecordName);
            var clientPath = Path.Combine(PathPrograms.Locations.For(target, InstallRequest.DefaultProductRoot).UserBin, "hvo-sky");
            if (programScenario == "same-hash")
            {
                PathPrograms.CreateProgramDirectories(Path.GetDirectoryName(clientPath)!, PathPrograms.ProgramMode);
                File.Copy(Path.Combine(PathPrograms.Locations.For(fixture.Paths, InstallRequest.DefaultProductRoot).UserBin,
                    "hvo-sky"), clientPath);
            }
            if (programScenario == "shared")
                await PathPrograms.SettleAsync(destination!.Paths, InstallRequest.DefaultProductRoot, release!.Folder,
                    destination.Manifest.Image.ImageId, token);
            var programsBefore = FileSystemActivity.Snapshot(programs);
            var registryBefore = await PathPrograms.HashAsync(registry, token);
            using var replacement = crossRoot
                ? new SiloHarness(target, fixture.InstanceId, seed: false, architecture: manifest.DockerDaemon.Architecture).Defaults()
                : null;
            if (replacement is not null)
            {
                harness = replacement;
                harness.CameraAgentImageId = manifest.Image.ImageId;
                harness.CameraAgentExists = false;
                harness.NetworkMembers.Remove(harness.CameraAgentId);
                var copy = Path.Combine(target.ProductRoot, BackupVault.FolderName);
                SafeFileSystem.CreateOwnerDirectory(copy);
                foreach (var name in new[] { backup.Name, backup.Name + BackupVaultFiles.RecordSuffix })
                    File.Copy(Path.Combine(fixture.Root, BackupVault.FolderName, name), Path.Combine(copy, name));
                request = request with
                {
                    ProductRoot = target.ProductRoot,
                    ProductionProductRoot = productionRoots ? target.ProductRoot : InstallRequest.DefaultProductRoot
                };
                fixture.Runner.ConfigureRuntime(target, manifest.Image.ImmutableReference, manifest.Image.ImageId,
                    CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid, exists: false);
                env = Path.Combine(target.ConfigRoot, "compose", "instance.env");
            }
            else
                Directory.Move(fixture.Paths.InstanceRoot, Path.Combine(fixture.Root, "former-instance"));
            await CameraAgentLifecycleManager.StageSiloRecoveryAsync(request with { Kind = SiloCommandKind.StageRecovery }, docker, token);
            activating = true;
            var activation = request with
            {
                Kind = SiloCommandKind.ActivateRecovery,
                RetirementDirectory = retirement,
                RetirementSha256 = (string?)retired["retirementSha256"]
            };
            if (history is not null)
            {
                activation = activation with { RetirementDirectory = await history.TransferAsync(retirement, stage) };
                if (history.DamagedTransfer)
                {
                    var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                    Assert.IsTrue(refusal.IsRefusal);
                    Assert.AreEqual("The surviving file failed its retirement digest.", refusal.Message);
                    Assert.IsFalse(sourceExists);
                    Assert.AreEqual(0, openings);
                    Assert.AreEqual(0, fencesWritten);
                    Assert.AreEqual(0, ownerVerifications);
                    await CheckDetachedModelsAsync();
                    await history.CheckStoppedActivationAsync(fixture, stage);
                    return;
                }
            }
            if (corruptAttachment || staleRollback)
            {
                var before = FileSystemActivity.Snapshot(fixture.Root);
                var refused = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                Assert.IsTrue(refused.IsRefusal);
                Assert.Contains("script attachment", refused.Message, StringComparison.Ordinal);
                Assert.AreEqual(0, openings);
                Assert.AreEqual(0, fencesWritten);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root),
                    "A foreign attachment must leave the entire staged recovery untouched.");
                return;
            }
            if (unsupportedArchivedOwnerState)
            {
                var before = FileSystemActivity.Snapshot(fixture.Root);
                var dockerCalls = runner.Calls.Count;
                var invalidOwnerState = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                Assert.IsTrue(invalidOwnerState.IsRefusal);
                Assert.AreEqual("The retained installation result has an unsupported owner bootstrap state.", invalidOwnerState.Message);
                Assert.AreEqual(dockerCalls, runner.Calls.Count);
                Assert.AreEqual(0, openings);
                Assert.AreEqual(0, fencesWritten);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root),
                    "An unsupported archived owner state must leave the staged replacement untouched");
                return;
            }
            var saved = Path.Combine(stage, "source-" + PathPrograms.RecordName);
            if (programScenario == "foreign-saved")
                SafeFileSystem.WriteTextAtomic(saved, "foreign publication");
            if (contradictory || programScenario is "missing-cache" or "foreign-saved")
            {
                var before = FileSystemActivity.Snapshot(stage);
                var invalidPrograms = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                Assert.Contains("PATH", invalidPrograms.Message, StringComparison.Ordinal);
                Assert.IsFalse(File.Exists(Path.Combine(stage, "activation.json")));
                Assert.IsFalse(Directory.Exists(target.InstanceRoot));
                Assert.AreEqual(0, openings);
                Assert.AreEqual(0, fencesWritten);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(stage), "Invalid PATH inputs changed the stage");
                return;
            }
            if (programScenario is "empty" or "substituted-current")
            {
                var image = $"path-programs-{manifest.Image.ImageId[7..]}.json";
                var savedImage = Path.Combine(stage, "source-" + image);
                await InterruptAsync(() => Directory.Exists(target.InstanceRoot));
                if (programScenario == "substituted-current")
                {
                    // A byte-identical replacement still passes archive authentication. Only the
                    // persisted pre-move intent can distinguish it from the extracted inode.
                    var intent = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(stage, "activation.json"), token))!;
                    Assert.IsTrue(SiloBackupPoint.Digest((string?)intent["pathRecoverySha256"]));
                    var current = Path.Combine(target.DeploymentStateRoot, PathPrograms.RecordName);
                    var originalIdentity = NativeLinux.GetNodeIdentity(current);
                    SafeFileSystem.WriteTextAtomic(current, await File.ReadAllTextAsync(current, token));
                    Assert.AreNotEqual(originalIdentity.Inode, NativeLinux.GetNodeIdentity(current).Inode);
                    var refused = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                    Assert.AreEqual("The PATH recovery plan differs from the staged activation.", refused.Message);
                    Assert.IsFalse(File.Exists(saved));
                    Assert.IsTrue(File.Exists(current));
                    Assert.AreEqual(0, openings);
                    Assert.AreEqual(0, fencesWritten);
                    return;
                }
                await InterruptAsync(() => File.Exists(saved));
                await InterruptAsync(() => File.Exists(savedImage));
                await InterruptAsync(() => File.Exists(Path.Combine(target.DeploymentStateRoot, image)));
                foreach (var name in new[] { PathPrograms.RecordName, image })
                    Assert.AreEqual(await PathPrograms.HashAsync(Path.Combine(fixture.Paths.DeploymentStateRoot, name), token),
                        await PathPrograms.HashAsync(Path.Combine(stage, "source-" + name), token));

                async Task InterruptAsync(Func<bool> reached)
                {
                    Assert.IsFalse(reached());
                    var previous = NativeLinux.DirectoryFlushed;
                    try
                    {
                        NativeLinux.DirectoryFlushed = _ =>
                        {
                            if (reached()) throw new OperationCanceledException("Interrupted PATH recovery.");
                        };
                        await Assert.ThrowsExactlyAsync<OperationCanceledException>(ActivateAsync);
                    }
                    finally { NativeLinux.DirectoryFlushed = previous; }
                    Assert.IsTrue(reached());
                    Assert.AreEqual(0, openings);
                    Assert.AreEqual(0, fencesWritten);
                }
            }
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(ActivateAsync);
            Assert.AreEqual(1, openings);
            Assert.AreEqual(1, fencesWritten);
            Assert.IsFalse(sourceExists);
            if (history is not null)
            {
                await CheckDetachedModelsAsync();
                await history.CheckInterruptedCarryAsync(fixture.Paths, stage);
            }
            owner.RejectNextVerification = true;
            var failure = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
            StringAssert.Contains(failure.Message, "simulated candidate verification failure", StringComparison.Ordinal);
            Assert.IsFalse(File.Exists(Path.Combine(stage, "activation-result.json")));
            Assert.AreEqual(InstallationStatus.Running, (await CameraAgentInstaller.ReadStateAsync(target.StatePath, token))!.Status);
            if (history is not null)
            {
                await CheckDetachedModelsAsync();
                await history.CheckRetryAsync(fixture);
            }
            var report = await ActivateAsync();
            Assert.AreEqual("resume-ready", (string?)report["state"]);
            Assert.IsTrue((bool)report["admissionPaused"]!);
            Assert.AreEqual(2, (int?)report["writerGeneration"]);
            Assert.AreEqual(1, openings);
            Assert.AreEqual(1, fencesWritten);
            var completed = await CameraAgentLifecycleManager.ReadManifestAsync(target.ManifestPath, token, allowSiloLayout: true);
            if (withScripts)
            {
                Assert.IsNull(completed.ScriptCompanionSha256);
                Assert.AreEqual(standardTemplate, await File.ReadAllTextAsync(composePath, token));
                Assert.AreEqual(rollbackTemplate, await File.ReadAllTextAsync(rollbackPath, token));
                Assert.Contains("HVO_CATALOG_ROOT=" + previousCatalog, await File.ReadAllTextAsync(rollbackEnv, token),
                    StringComparison.Ordinal);
                Assert.AreEqual(ComposeDeployment.ComputeSha256(rollbackTemplate), completed.PreviousComposeModelSha256);
                Assert.AreEqual(manifest.Image, completed.PreviousImage);
                Assert.DoesNotContain(new string('C', 64), await File.ReadAllTextAsync(target.ManifestPath, token),
                    StringComparison.Ordinal);
            }
            Assert.AreEqual(harness.Platform.ManifestDigest, completed.Silo!.ImageId);
            Assert.AreEqual("new-fence", completed.Silo.FenceVersionId);
            StringAssert.Contains(await File.ReadAllTextAsync(env, token), "HVO_SILO_IMAGE=" + harness.Platform.ManifestDigest, StringComparison.Ordinal);
            Assert.AreEqual((string?)report["state"], (string?)(await ActivateAsync())["state"]);
            Assert.AreEqual(2, ownerVerifications, "Activation must verify the restored owner again before recording completion.");

            var restoredResult = await CameraAgentLifecycleManager.ReadResultAsync(target.ResultPath, token, allowSiloLayout: true);
            CameraAgentLifecycleManager.EnsureCorrelated(target, fixture.InstanceId, completed, restoredResult, allowTransactionalDrift: false);
            Assert.AreEqual(result.OwnerBootstrapState, restoredResult.OwnerBootstrapState);
            using var retainedJson = JsonDocument.Parse(await File.ReadAllBytesAsync(target.ResultPath, token));
            Assert.AreEqual(result.OwnerBootstrapState, retainedJson.RootElement.GetProperty("ownerBootstrapState").GetString());
            var journal = await CameraAgentInstaller.ReadStateAsync(target.StatePath, token);
            Assert.IsNotNull(journal);
            Assert.AreEqual(restoredResult.InstallationId, journal.InstallationId);
            Assert.AreEqual(restoredResult.InstanceId, journal.InstanceId);
            Assert.AreEqual(InstallationStatus.Completed, journal.Status);
            Assert.AreEqual(InstallationPhase.Completed, journal.Phase);

            if (productionRoots)
            {
                Assert.AreNotEqual(fixture.Root, target.ProductRoot);
                var image = Path.Combine(target.DeploymentStateRoot, $"path-programs-{completed.Image.ImageId[7..]}.json");
                var set = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(image, token), DeploymentJsonContext.Default.PathProgramSet)!;
                CollectionAssert.AreEquivalent(destinationTargets, set.Programs.Select(program => program.Target).ToArray());
                CollectionAssert.AreEqual(hostBefore, hostTargets.Select(NativeLinux.TryGetNodeIdentity).ToArray());
                Assert.IsFalse(File.Exists(Path.Combine(target.DeploymentStateRoot, PathPrograms.RecordName)));
                Assert.IsEmpty(await PathPrograms.ProjectAsync(target, token));
                Assert.AreEqual(registryBefore, await PathPrograms.HashAsync(registry, token));
                Assert.IsFalse(File.Exists(Path.Combine(target.OperationsRoot, InstallRecordStore.ProgramsFileName)));
                FileSystemActivity.AssertUnchanged(programsBefore, FileSystemActivity.Snapshot(programs), "Activation published a program");
                FileSystemActivity.AssertUnchanged(sourceBefore, FileSystemActivity.Snapshot(fixture.Root), "Recovery modified the source");
                return;
            }
            if (programScenario is not null)
            {
                await VerifyProgramLifecycleAsync();
                return;
            }

            async Task VerifyProgramLifecycleAsync()
            {
                if (imageOnly)
                {
                    Assert.AreEqual(manifest.Image.ImageId, completed.Image.ImageId);
                    Assert.AreEqual(manifest.PreviousImage?.ImageId, completed.PreviousImage?.ImageId);
                    Assert.IsFalse(File.Exists(Path.Combine(target.DeploymentStateRoot, ReleaseRecords.CurrentFileName)));
                    foreach (var id in new[] { CandidateImageId, completed.Image.ImageId }.Distinct(StringComparer.Ordinal))
                    {
                        Assert.IsFalse(File.Exists(Path.Combine(target.DeploymentStateRoot, $"path-programs-{id[7..]}.json")));
                        Assert.IsNull(await ReleaseRecords.VersionOfAsync(target, id, token));
                    }
                    Assert.IsTrue(File.Exists(Path.Combine(target.DeploymentStateRoot, $"path-programs-{publicationId[7..]}.json")));
                    await PathPrograms.VerifyRollbackAsync(target, InstallRequest.DefaultProductRoot, publicationId, token);
                    RecordChangedPause(target, "paused", "first-boot", 2);
                }
                else
                {
                    // Model the replacement's first-boot pause in the minimal backup fixture.
                    ExecuteSql(RawIngressPath(target), """
                        CREATE TABLE capture_control_state(state_key INTEGER PRIMARY KEY, state TEXT, version INTEGER);
                        CREATE TABLE capture_control_commands(actor TEXT, idempotency_key TEXT, reason TEXT, target_state TEXT,
                            result_state TEXT, status TEXT, changed INTEGER, result_version INTEGER);
                        INSERT INTO capture_control_state VALUES(1, 'paused', 2);
                        INSERT INTO capture_control_commands VALUES('first-boot', 'paused', '', 'paused', 'paused', 'completed', 1, 2);
                        """);
                }
                var uninstall = fixture.Request(LifecycleOperationKind.Uninstall) with { ProductRoot = target.ProductRoot };
                var client = new FakeLifecycleClient();
                Task<LifecycleResult> RunAsync(LifecycleRequest command) => CameraAgentLifecycleManager.ExecuteAsync(
                    command, fixture.Runner, _ => client, null, fixture.Uid, fixture.Gid, token);
                var current = Path.Combine(target.DeploymentStateRoot, PathPrograms.RecordName);
                if (crossRoot)
                {
                    Assert.IsFalse(File.Exists(current));
                    Assert.IsEmpty(await PathPrograms.ProjectAsync(target, token));
                    FileSystemActivity.AssertUnchanged(programsBefore, FileSystemActivity.Snapshot(programs), "Activation published a program");
                    Assert.AreEqual(registryBefore, await PathPrograms.HashAsync(registry, token));
                }
                var plan = await RunAsync(uninstall with { DryRun = true });
                Assert.AreEqual(crossRoot ? 0 : 3, plan.Plan!.Items.Count(item => item.Kind == "program"));
                Assert.AreEqual(0, fixture.Runner.ComposeDownCount);
                Assert.IsTrue(fixture.Runner.Running);
                var removed = await RunAsync(uninstall);
                Assert.AreEqual("completed", removed.Outcome);
                Assert.AreEqual(InstanceLifecycleCondition.Uninstalled, removed.LifecycleCondition);
                Assert.AreEqual(1, fixture.Runner.ComposeDownCount);
                Assert.IsFalse(fixture.Runner.Running);
                var purge = await RunAsync(PurgeRequest(fixture) with { ProductRoot = target.ProductRoot, DryRun = true });
                if (crossRoot)
                {
                    Assert.IsFalse(purge.Plan!.Items.Any(item => item.Kind == "program"));
                    FileSystemActivity.AssertUnchanged(programsBefore, FileSystemActivity.Snapshot(programs), "Uninstall changed unrelated tools");
                    Assert.AreEqual(registryBefore, await PathPrograms.HashAsync(registry, token));
                    Assert.AreEqual(backup.ArchiveSha256, await SafeFileSystem.ComputeSha256Async(
                        Path.Combine(target.ProductRoot, BackupVault.FolderName, backup.Name), token));
                    FileSystemActivity.AssertUnchanged(sourceBefore, FileSystemActivity.Snapshot(fixture.Root), "Recovery modified the source");
                }
                else
                    Assert.IsFalse(File.Exists(clientPath));

                if (programScenario == "same-hash")
                {
                    await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                        PathPrograms.SettleAsync(target, InstallRequest.DefaultProductRoot, null, completed.Image.ImageId, token));
                    Assert.IsFalse(File.Exists(current));
                    FileSystemActivity.AssertUnchanged(programsBefore, FileSystemActivity.Snapshot(programs), "Reinstall adopted an unowned copy");
                }
                if (programScenario == "empty")
                {
                    var reinstalled = await CameraAgentLifecycleManager.ExecuteAsync(
                        fixture.Request(LifecycleOperationKind.Reinstall) with { ProductRoot = target.ProductRoot },
                        fixture.Runner, _ => client, _ => owner, fixture.Uid, fixture.Gid, token);
                    Assert.AreEqual("completed", reinstalled.Outcome);
                    Assert.AreEqual(3, (await PathPrograms.ProjectAsync(target, token)).Count);
                    var published = NativeLinux.GetNodeIdentity(current);
                    await ActivateAsync();
                    Assert.AreEqual(published, NativeLinux.GetNodeIdentity(current));
                    Assert.IsTrue(File.Exists(clientPath));

                    // A completed pre-fix activation has no PATH intent. Replaying it cannot safely
                    // distinguish the stale source record from a subsequent local change.
                    var intentFile = Path.Combine(stage, "activation.json");
                    var oldIntent = JsonNode.Parse(await File.ReadAllTextAsync(intentFile, token))!.AsObject();
                    Assert.IsTrue(oldIntent.Remove("pathRecoverySha256"));
                    SafeFileSystem.WriteTextAtomic(intentFile, oldIntent.ToJsonString());
                    File.Copy(Path.Combine(stage, "source-" + PathPrograms.RecordName), current, overwrite: true);
                    var stale = await PathPrograms.HashAsync(current, token);
                    await ActivateAsync();
                    Assert.AreEqual(stale, await PathPrograms.HashAsync(current, token));
                    await Assert.ThrowsExactlyAsync<InstallerException>(() => RunAsync(uninstall));
                    Assert.AreEqual(1, fixture.Runner.ComposeDownCount);
                    Assert.IsTrue(fixture.Runner.Running);
                }
                Assert.AreEqual(1, openings);
                Assert.AreEqual(1, fencesWritten);
            }

            var cutoff = backup.Silo!;
            using var raw = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = CameraAgentStateLayout.RawIngressDatabasePath(target.StateRoot),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await raw.OpenAsync(token);
            using var read = raw.CreateCommand();
            read.CommandText = "SELECT MAX(capture_sequence) FROM raw_captures";
            Assert.AreEqual(cutoff.HighestCaptureSequence, (long?)await read.ExecuteScalarAsync(token));
            const long replacementCaptureSequence = 2L << 40;
            Assert.IsFalse(await TryAdmitFromScriptedCameraAsync(), "Replacement activation must leave capture held.");

            if (history is not null)
            {
                await history.CheckRetryAsync(fixture);
                Assert.AreEqual(1, openings);
                Assert.AreEqual(1, fencesWritten);
                Assert.AreEqual(1, lifecycle.PauseCount);
                Assert.AreEqual(0, lifecycle.ResumeCount);
                await CheckDetachedModelsAsync();
                var replayed = await CameraAgentLifecycleManager.ReadManifestAsync(target.ManifestPath, token, allowSiloLayout: true);
                Assert.IsNull(replayed.ScriptCompanionSha256);
            }
            var (exitCode, output, error) = await FirstResumeCliAsync(fixture, docker, camera);
            Assert.AreEqual((int)InstallerExitCode.Done, exitCode, error);
            Assert.AreEqual("resumed", (string?)JsonNode.Parse(output)!["outcome"]);
            Assert.IsTrue(await TryAdmitFromScriptedCameraAsync());
            Assert.IsTrue((long?)await read.ExecuteScalarAsync(token) > cutoff.HighestCaptureSequence);
            read.CommandText = "SELECT durable_ingress_unix_ms FROM raw_captures ORDER BY capture_sequence DESC LIMIT 1";
            Assert.IsTrue((long?)await read.ExecuteScalarAsync(token) > cutoff.CutoffUtc.ToUnixTimeMilliseconds());

            Task<JsonObject> ActivateAsync() => CameraAgentLifecycleManager.ActivateSiloRecoveryAsync(activation, docker, token,
                _ => owner, url => new SiloFirstBootClient(url, camera), (paths, catalog) =>
                {
                    Assert.AreEqual(target.CatalogRoot, paths.CatalogRoot);
                    Assert.AreEqual(manifest.Catalog with { InstallRoot = target.CatalogRoot }, catalog);
                }, installRecord: productionRoots ? InstallRecordLocation.For(target.ProductRoot, InstallRequest.DefaultProductRoot) : null,
                userProfile: userProfile, sharedBin: sharedBin);

            async Task CheckDetachedModelsAsync()
            {
                Assert.AreEqual(standardTemplate, await File.ReadAllTextAsync(composePath, token));
                Assert.AreEqual(rollbackTemplate, await File.ReadAllTextAsync(rollbackPath, token));
            }

            async Task<bool> TryAdmitFromScriptedCameraAsync()
            {
                if (camera.State != "running") return false;
                using var admit = raw.CreateCommand();
                admit.CommandText = "INSERT INTO raw_captures VALUES ($admitted, $sequence)";
                admit.Parameters.AddWithValue("$admitted", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                admit.Parameters.AddWithValue("$sequence", replacementCaptureSequence);
                return await admit.ExecuteNonQueryAsync(token) == 1;
            }
        }
        finally
        {
            Stop(appProcess);
            Stop(siloProcess);
        }

        ProcessResult? Answer(IReadOnlyList<string> args, string? input)
        {
            if (args is ["image", "inspect", var id] && id == harness.Platform.ConfigDigest)
                return ScriptedDocker.NoSuch("image", id);
            if (args is ["image", "inspect", var child] && child == harness.Platform.ManifestDigest)
                return ScriptedDocker.Ok(JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        Id = child, Os = "linux", Architecture = harness.Platform.Architecture, Descriptor = new { digest = child },
                        Config = new { Labels = new Dictionary<string, string>
                        {
                            ["org.opencontainers.image.version"] = SiloImagePin.Release,
                            ["org.opencontainers.image.revision"] = SiloImagePin.SourceRevision,
                            ["org.opencontainers.image.licenses"] = SiloImagePin.License
                        } }
                    }
                }));
            if (args is ["container", "ls", "--all", "--quiet", ..])
                return ScriptedDocker.Ok((storageExists ? harness.SiloId + "\n" : "") + (sourceExists ? harness.CameraAgentId + "\n" : ""));
            if (args is ["container", "stop", "--timeout", "30", var stop])
            {
                Stop(stop == harness.CameraAgentId ? appProcess : siloProcess);
                return ScriptedDocker.Ok(stop);
            }
            if (args is ["container", "rm", var remove])
            {
                if (remove == harness.CameraAgentId)
                {
                    sourceExists = false;
                    harness.CameraAgentExists = false;
                    harness.NetworkMembers.Remove(harness.CameraAgentId);
                }
                else
                {
                    storageExists = false;
                }
                return ScriptedDocker.Ok(remove);
            }
            if (args is ["container", "inspect", var name] && (name == harness.SiloId || name == harness.SiloName))
            {
                if (!storageExists) return ScriptedDocker.NoSuch("container", name);
                var row = harness.SiloContainer();
                SetProcess(row, activating ? null : siloProcess);
                return ScriptedDocker.Ok(new JsonArray(row));
            }
            if (args is ["container", "inspect", var appName] && (appName == harness.CameraAgentId || appName == harness.Project))
            {
                if (!sourceExists) return ScriptedDocker.NoSuch("container", appName);
                var row = harness.CameraAgentContainer();
                SetProcess(row, activating ? null : appProcess);
                if (activating)
                {
                    var observed = fixture.Runner.RunAsync("docker", args, token).GetAwaiter().GetResult();
                    var app = JsonNode.Parse(observed.StandardOutput)![0]!;
                    foreach (var mount in app["Mounts"]!.AsArray())
                    {
                        if ((string?)mount!["Destination"] == SiloRuntimeProfile.CameraAgentSettingsMount) continue;
                        var bind = mount.DeepClone();
                        bind["Type"] = "bind";
                        row["Mounts"]!.AsArray().Add(bind);
                    }
                    row["Config"]!["User"] = app["Config"]!["User"]!.DeepClone();
                    row["HostConfig"] = app["HostConfig"]!.DeepClone();
                }
                return ScriptedDocker.Ok(new JsonArray(row));
            }
            if (args is ["compose", ..] && args.Contains("up", StringComparer.Ordinal))
            {
                if (args[^1] == "silo")
                {
                    storageExists = true;
                    harness.SiloImage = harness.Platform.ManifestDigest;
                }
                else
                {
                    sourceExists = true;
                    harness.CameraAgentExists = true;
                    harness.NetworkMembers.Add(harness.CameraAgentId);
                    fixture.Runner.Reboot(manifest.Image.ImageId, wasRunning: true);
                }
                return ScriptedDocker.Ok("");
            }
            if (args is ["compose", ..] && args.Contains("--hvo-open-recovery-generation", StringComparer.Ordinal))
            {
                openings++;
                return ScriptedDocker.Ok($$"""{"outcome":"opened","generation":2,"authoritySha256":"{{new string('c', 64)}}"}""");
            }
            if (args is ["compose", ..] && args.Contains("--hvo-initialize-first-boot-state", StringComparer.Ordinal))
            {
                if (!interrupted)
                {
                    interrupted = true;
                    throw new OperationCanceledException("Lost activation immediately after advancing the fence.");
                }
                pauseId = Guid.Parse(File.ReadAllText(Path.Combine(target.ConfigRoot, "secrets", "CameraAgent__FirstBootPause__Id")));
                return ScriptedDocker.Ok($$"""{"outcome":"seeded","id":"{{pauseId:D}}","inForce":true}""");
            }
            if (args is ["exec", "--interactive", _, "bash", "-s"] && input is not null)
                return Store(input);
            if (args is ["compose", ..] or ["image", "inspect", ..] or ["info", ..] and not ["info", "--format", "{{.DockerRootDir}}"])
                return fixture.Runner.RunAsync("docker", args, token).GetAwaiter().GetResult();
            return harness.Answer(args, input);
        }

        ProcessResult Store(string script)
        {
            if (script.Contains("replication-rules", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"replication-rules","rules":"{{B64("""{"config":{"Rules":null}}""")}}"}""");
            if (script.Contains("hvo-bootstrap: apply", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"created","accessKey":"{{newWriter}}","secretKey":"{{newSecret}}"}""");
            if (script.Contains("hvo-bootstrap: inventory", StringComparison.Ordinal))
            {
                var buckets = B64($$"""{"status":"success","type":"folder","key":"{{harness.Bucket}}/"}""");
                var versioning = B64("""{"status":"success","versioning":{"status":"Enabled"}}""");
                var keys = B64(activating || !sourceExists
                    ? """{"status":"success","svcaccs":[]}"""
                    : $$"""{"status":"success","svcaccs":[{"accessKey":"{{SiloHarness.Access}}","impliedPolicy":false}]}""");
                return ScriptedDocker.Ok($$"""{"outcome":"inventory","buckets":"{{buckets}}","objects":"","versioning":"{{versioning}}","keys":"{{keys}}"}""");
            }
            if (script.Contains("writer-revocation-failed", StringComparison.Ordinal))
                return ScriptedDocker.Ok("""{"outcome":"revoked"}""");
            if (script.Contains("HVO_EXACT_VERSIONS", StringComparison.Ordinal))
                return ScriptedDocker.Ok(string.Join('\n', backup.Silo!.HeadSha256, new string('d', 64), backup.Silo.FenceSha256, manifest.Silo!.MarkerSha256));
            if (script.Contains("head -c 16777217", StringComparison.Ordinal))
                return ScriptedDocker.Ok("""
                    {"status":"success","type":"file","key":"j/g000001/000000000004.json","versionId":"head","size":100}
                    {"status":"success","type":"file","key":"meta/fence.json","versionId":"aaa-old-fence","size":150}
                    {"status":"success","type":"file","key":"meta/fence.json","versionId":"fence","size":150}
                    {"status":"success","type":"file","key":"meta/namespace.json","versionId":"marker","size":160}
                    """.Replace("meta/namespace.json", CameraAgentSiloBinding.MarkerKey, StringComparison.Ordinal));
            if (script.Contains("current-fence", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"current-fence","versionId":"fence","sha256":"{{backup.Silo!.FenceSha256}}"}""");
            StringAssert.Contains(script, $"[ \"$version\" = 'fence' ] && [ \"${{hash%% *}}\" = '{backup.Silo!.FenceSha256}' ]", StringComparison.Ordinal);
            if (fencesWritten == 0)
            {
                fencesWritten++;
                harness.LiveAccess = newWriter;
                harness.LiveSecret = newSecret;
                using var intent = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage, "activation.json")));
                harness.Fence = SiloRuntimeProfile.Fence(fixture.InstanceId, newWriter,
                    intent.RootElement.GetProperty("startedUtc").GetDateTimeOffset(), 2);
                harness.Identity = harness.Identity with { FenceVersionId = "new-fence" };
            }
            return ScriptedDocker.Ok($$"""{"outcome":"fenced","versionId":"new-fence","sha256":"{{SiloHarness.Sha(harness.Fence)}}"}""");
        }

        static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        static void SetProcess(JsonObject row, Process? process)
        {
            if (process is null) return;
            row["State"]!["Running"] = !process.HasExited;
            row["State"]!["Pid"] = process.HasExited ? 0 : process.Id;
        }
        static void Stop(Process process)
        {
            if (process.HasExited) return;
            process.Kill();
            process.WaitForExit();
        }
    }

    private sealed class RecoveryWitnessDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("hvo-witness-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
