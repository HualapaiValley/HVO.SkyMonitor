using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task SiloScriptCompanionRefusesDifferentNativeDigestBeforeStartingCandidate(bool sameBuild, bool registry)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var release = CandidateRelease(fixture, out var candidateId);
        var build = (sameBuild ? release.Version : "1.1.0") + "+" + ReleaseFixture.Commit;
        var installed = sameBuild
            ? fixture.Manifest.Image with { ImageId = candidateId, SourceRevision = ReleaseFixture.Commit }
            : fixture.Manifest.Image;
        fixture.Runner.Reboot(installed.ImageId, wasRunning: true);
        fixture.Runner.Registry = new FakeRegistry(release.RegistryContent);
        var binding = await AttachScriptCompanionAsync(fixture, installed, build, "sha256:" + new string('4', 64));
        var before = FileSystemActivity.Snapshot(fixture.Root);
        var lifecycle = new FakeLifecycleClient();
        var request = fixture.Request(LifecycleOperationKind.Upgrade) with
        {
            Release = release.Folder,
            ImageSource = registry ? ReleaseImageSource.Registry : ReleaseImageSource.Archive
        };

        foreach (var dryRun in new[] { true, false })
        {
            var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
                request with { DryRun = dryRun }, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
                fixture.Uid, fixture.Gid, CancellationToken.None, readScriptBinding: (_, _) => binding));
            Assert.IsTrue(refusal.IsRefusal, refusal.Message);
            StringAssert.Contains(refusal.Message, "bound to the originally admitted image digest", StringComparison.Ordinal);
        }
        Assert.AreEqual(0, fixture.Runner.ImagePreparationCount);
        Assert.AreEqual(0, fixture.Runner.ComposeStopCount);
        Assert.AreEqual(0, fixture.Runner.ComposeUpCount);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(installed.ImageId, fixture.Runner.ActiveImageId);
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "Refusal changed the installation.");
    }

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("uninterrupted")]
    [DataRow("before-commit")]
    [DataRow("after-commit")]
    [DataRow("before-commit-image-mismatch")]
    [DataRow("before-commit-projection-mismatch")]
    [DataRow("before-commit-model-mismatch")]
    public async Task SiloScriptCompanionMatchingReleaseReapplyAndRollbackKeepVerifiedAttachment(string interruption)
    {
        ArgumentNullException.ThrowIfNull(interruption);
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        fixture.Runner.CandidateLabels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId;
        using var release = CandidateRelease(fixture, out var imageId);
        var platform = $"linux/{fixture.Manifest.DockerDaemon.Architecture}";
        var image = fixture.Manifest.Image with { ImageId = imageId, ImmutableReference = imageId };
        fixture.Runner.ConfigureRuntime(fixture.Paths, imageId, imageId, imageId, imageId, fixture.Uid, fixture.Gid);
        var binding = await AttachScriptCompanionAsync(fixture, image, release.Version + "+" + ReleaseFixture.Commit,
            release.ManifestDigest(platform), retiredConfiguration: true);
        var digest = ScriptBinding.Hash(binding);
        var configurationPath = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        var originalConfiguration = await File.ReadAllTextAsync(configurationPath);
        var lifecycle = new FakeLifecycleClient();
        var upgrade = fixture.Request(LifecycleOperationKind.Upgrade) with { Release = release.Folder };
        if (interruption.StartsWith("before-commit", StringComparison.Ordinal))
        {
            using var captured = new TemporaryDirectory();
            CrashImage? crash = null;
            CameraAgentLifecycleManager.JournalRecorded = state =>
            {
                if (state.Phase != LifecycleOperationPhase.Mutating) return;
                var copy = Path.Combine(captured.Path, "mutating");
                CopyTree(fixture.Root, copy);
                crash = new("journal:Mutating", copy, fixture.Runner.ActiveImageId, fixture.Runner.Running);
            };
            try
            {
                Assert.AreEqual("completed", (await RunAsync(upgrade)).Outcome);
            }
            finally
            {
                CameraAgentLifecycleManager.JournalRecorded = static _ => { };
            }
            Assert.IsNotNull(crash);
            RestoreCrashImage(fixture, crash);
            lifecycle = new FakeLifecycleClient();
            upgrade = upgrade with { Resume = true };
            if (interruption != "before-commit")
            {
                var retained = await CameraAgentLifecycleManager.ReadOperationAsync(
                    fixture.Paths.LifecycleStatePath, CancellationToken.None);
                Assert.IsTrue(retained!.MutationStarted);
                var recoveryRoot = Path.Combine(fixture.Paths.OperationsRoot, "lifecycle", retained.OperationId.ToString("D"));
                var savedCompose = Path.Combine(recoveryRoot, "previous-compose.yml");
                var savedEnvironment = Path.Combine(recoveryRoot, "previous.env");
                var expected = interruption switch
                {
                    "before-commit-image-mismatch" => "differs from the admitted script companion image",
                    "before-commit-projection-mismatch" => "script attachment differs",
                    _ => "differs from the authenticated instance manifest"
                };
                if (interruption == "before-commit-image-mismatch")
                {
                    SafeFileSystem.WriteTextAtomic(savedEnvironment, CameraAgentLifecycleManager.ReplaceEnvironmentValue(
                        await File.ReadAllTextAsync(savedEnvironment), "CAMERAAGENT_IMAGE", "sha256:" + new string('7', 64)));
                }
                else
                {
                    var original = await File.ReadAllTextAsync(savedCompose);
                    SafeFileSystem.WriteTextAtomic(savedCompose, interruption == "before-commit-projection-mismatch"
                        ? original.Replace("/run/hvo-script-ipc", "/run/unrelated", StringComparison.Ordinal)
                        : original.Replace("pids_limit: 256", "pids_limit: 257", StringComparison.Ordinal));
                }
                var activeCompose = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
                var activeEnvironment = Path.Combine(fixture.Paths.ConfigRoot, "compose", "instance.env");
                var originalCompose = await File.ReadAllTextAsync(activeCompose);
                var originalEnvironment = await File.ReadAllTextAsync(activeEnvironment);
                var starts = fixture.Runner.ComposeUpCount;
                var restarts = fixture.Runner.ComposeRestartCount;
                var stops = fixture.Runner.ComposeStopCount;

                var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => RunAsync(upgrade));

                StringAssert.Contains(failure.Message, expected, StringComparison.Ordinal);
                Assert.AreEqual(starts, fixture.Runner.ComposeUpCount);
                Assert.AreEqual(restarts, fixture.Runner.ComposeRestartCount);
                Assert.AreEqual(stops, fixture.Runner.ComposeStopCount);
                Assert.AreEqual(originalCompose, await File.ReadAllTextAsync(activeCompose));
                Assert.AreEqual(originalEnvironment, await File.ReadAllTextAsync(activeEnvironment));
                return;
            }
        }
        else if (interruption == "after-commit")
        {
            lifecycle.WithRunningCapture(fixture.Paths).RejectNextResume = true;
            await Assert.ThrowsExactlyAsync<InstallerException>(() => RunAsync(upgrade));
            var retained = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
            Assert.AreEqual(LifecycleOperationPhase.Committed, retained!.Phase);
            upgrade = upgrade with { Resume = true };
        }
        var completed = await RunAsync(upgrade);
        Assert.AreEqual("completed", completed.Outcome);
        Assert.AreEqual(imageId, completed.Image!.ImageId);
        Assert.AreNotEqual(originalConfiguration, await File.ReadAllTextAsync(configurationPath));

        var rolledBack = await RunAsync(fixture.Request(LifecycleOperationKind.Rollback));
        Assert.AreEqual("completed", rolledBack.Outcome);
        Assert.AreEqual(imageId, rolledBack.Image!.ImageId);
        Assert.AreEqual(originalConfiguration, await File.ReadAllTextAsync(configurationPath));
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None,
            allowSiloLayout: true);
        Assert.AreEqual(digest, manifest.ScriptCompanionSha256);
        Assert.IsNotEmpty(fixture.Runner.StartedModels);
        foreach (var model in fixture.Runner.StartedModels.Concat(fixture.Runner.RestartedModels))
            Assert.IsFalse(ScriptDeployment.HasAttachment(ScriptDeployment.WithoutAttachment(model, fixture.InstanceId, digest)));

        Task<LifecycleResult> RunAsync(LifecycleRequest request) => CameraAgentLifecycleManager.ExecuteAsync(
            request, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, CancellationToken.None, readScriptBinding: (_, _) => binding);
    }

    private static async Task<byte[]> AttachScriptCompanionAsync(LifecycleFixture fixture, ImageInstallationIdentity image,
        string build, string imageDigest, bool retiredConfiguration = false)
    {
        var ct = CancellationToken.None;
        var paths = fixture.Paths;
        var binding = new ScriptBinding(fixture.InstanceId, Guid.NewGuid(), build, imageDigest, CustomScriptSyscallPolicy.Native.Identity,
            new string('A', 64), new string('B', 64), fixture.Uid, fixture.Gid, fixture.Uid + 1, fixture.Gid + 1,
            new string('C', 64), [new("fixture", "fixture." + new string('D', 64), 10, 65_536, 256, 0)]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(binding, ScriptBinding.Strict);
        var digest = ScriptBinding.Hash(bytes);
        var composePath = Path.Combine(paths.ConfigRoot, "compose", "compose.yml");
        var template = await File.ReadAllTextAsync(composePath, ct) +
                       "    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n    volumes:\n" +
                       SiloRuntimeProfile.ComposeService + "\n";
        var compose = ScriptDeployment.Attach(template, fixture.InstanceId, digest);
        SafeFileSystem.WriteTextAtomic(composePath, compose);
        var environment = Path.Combine(paths.ConfigRoot, "compose", "instance.env");
        SafeFileSystem.WriteTextAtomic(environment, CameraAgentLifecycleManager.ReplaceEnvironmentValue(
            await File.ReadAllTextAsync(environment, ct), "CAMERAAGENT_IMAGE", image.ImageId));
        var manifest = fixture.Manifest with
        {
            Image = image,
            ComposeModelSha256 = ComposeDeployment.ComputeSha256(compose),
            ScriptCompanionSha256 = digest
        };
        if (retiredConfiguration)
        {
            var historical = CameraConfiguration.Generate(new InstallRequest { FriendlyName = manifest.FriendlyName },
                fixture.ApplicationIdentity, 2);
            SafeFileSystem.WriteTextAtomic(Path.Combine(paths.ConfigRoot, "camera-module.json"), historical.Json);
            manifest = manifest with
            {
                ConfigurationSha256 = historical.Sha256,
                RigProfileSha256 = historical.RigProfileSha256,
                ScheduleSha256 = historical.ScheduleSha256
            };
            BaselineStateFixture.CreateRawIngress(RawIngressPath(paths));
        }
        var result = await CameraAgentLifecycleManager.ReadResultAsync(paths.ResultPath, ct, allowSiloLayout: true);
        await CameraAgentLifecycleManager.WriteRecoverySnapshotAsync(paths, manifest, result with
        {
            Image = manifest.Image,
            ComposeModelSha256 = manifest.ComposeModelSha256,
            ConfigurationSha256 = manifest.ConfigurationSha256,
            RigProfileSha256 = manifest.RigProfileSha256,
            ScheduleSha256 = manifest.ScheduleSha256
        }, ct);
        fixture.Runner.ScriptCompanionSha256 = digest;
        return bytes;
    }

    private sealed class CompanionNoProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
            => throw new AssertFailedException("Attachment validation and local inventory must precede process launch.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(LifecycleOperationKind.Reinstall)]
    [DataRow(LifecycleOperationKind.Upgrade)]
    [DataRow(LifecycleOperationKind.Rollback)]
    public async Task CompanionChangedRetainedPairRefusesBeforeRuntimeOrJournal(LifecycleOperationKind operation)
    {
        var rollback = operation == LifecycleOperationKind.Rollback;
        using var fixture = await SiloFixtureAsync(operation == LifecycleOperationKind.Reinstall
            ? InstanceLifecycleCondition.Uninstalled : InstanceLifecycleCondition.Installed);
        var paths = fixture.Paths;
        var digest = new string('C', 64);
        const string template = "services:\n  cameraagent:\n    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n    volumes:\n";
        var active = ScriptDeployment.Attach(template, fixture.InstanceId, digest);
        var previous = ScriptDeployment.Attach(template + "  silo:\n    image: fixture\n", fixture.InstanceId, digest);
        var manifest = fixture.Manifest with
        {
            RuntimeUid = 1001,
            RuntimeGid = 1002,
            ScriptCompanionSha256 = digest,
            ComposeModelSha256 = ComposeDeployment.ComputeSha256(active),
            PreviousImage = rollback ? fixture.Manifest.Image : null,
            PreviousComposeModelSha256 = rollback ? ComposeDeployment.ComputeSha256(previous) : null
        };
        var result = await CameraAgentLifecycleManager.ReadResultAsync(paths.ResultPath, CancellationToken.None, allowSiloLayout: true);
        await SafeFileSystem.WriteJsonAtomicAsync(paths.ManifestPath, manifest,
            DeploymentJsonContext.Default.InstanceManifest, CancellationToken.None);
        await SafeFileSystem.WriteJsonAtomicAsync(paths.ResultPath, result with
        {
            RuntimeUid = manifest.RuntimeUid,
            RuntimeGid = manifest.RuntimeGid,
            ComposeModelSha256 = manifest.ComposeModelSha256
        }, DeploymentJsonContext.Default.InstallationResult, CancellationToken.None);

        var composePath = Path.Combine(paths.ConfigRoot, "compose", "compose.yml");
        var environmentPath = Path.Combine(paths.ConfigRoot, "compose", "instance.env");
        var environment = await File.ReadAllTextAsync(environmentPath);
        SafeFileSystem.WriteTextAtomic(composePath, operation == LifecycleOperationKind.Reinstall
            ? active.Replace("/run/hvo-script-ipc", "/run/unrelated", StringComparison.Ordinal) : active);
        SafeFileSystem.WriteTextAtomic(environmentPath, operation == LifecycleOperationKind.Upgrade
            ? environment + "HVO_SCRIPT_COMPANION=stale\n" : environment);
        var files = new List<string> { paths.ManifestPath, paths.ResultPath, composePath, environmentPath };
        if (rollback)
        {
            var previousPath = Path.Combine(paths.DeploymentStateRoot, "rollback", "previous-compose.yml");
            var previousEnvironment = Path.Combine(paths.DeploymentStateRoot, "rollback", "previous.env");
            SafeFileSystem.WriteTextAtomic(previousPath, previous.Replace(digest, new string('D', 64), StringComparison.Ordinal));
            SafeFileSystem.WriteTextAtomic(previousEnvironment, environment);
            files.Add(previousPath);
            files.Add(previousEnvironment);
        }
        var original = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in files) original.Add(path, await File.ReadAllBytesAsync(path));

        var request = fixture.Request(operation);
        if (operation == LifecycleOperationKind.Upgrade)
            request = request with { ImageReference = "fixture@sha256:" + new string('7', 64) };
        var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            request, new CompanionNoProcessRunner(), _ => throw new AssertFailedException(), _ => throw new AssertFailedException(),
            manifest.RuntimeUid, manifest.RuntimeGid, CancellationToken.None));

        Assert.IsTrue(refusal.IsRefusal);
        Assert.AreEqual("The script attachment differs from the authenticated installation.", refusal.Message);
        Assert.IsFalse(File.Exists(paths.LifecycleStatePath));
        foreach (var (path, bytes) in original) CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task CompanionInventoryExposesOnlyInstanceSummaryAndRejectsInvalidRetainedAuthority()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var request = fixture.Request(null) with { InstanceId = null };
        var manifest = fixture.Manifest with { ScriptCompanionSha256 = new string('E', 64), RuntimeUid = 1001, RuntimeGid = 1002 };
        var token = CancellationToken.None;
        await SaveAsync(manifest);
        var inventory = await ListAsync();
        Assert.AreEqual("inventory", inventory.Outcome);
        Assert.AreEqual($"{fixture.InstanceId:D}:Installed:{manifest.Image.ImageId}:{manifest.Catalog.PackageVersion}",
            inventory.PreservedPaths.Single());
        foreach (var invalid in new[]
        {
            manifest with { ScriptCompanionSha256 = new string('e', 64) },
            manifest with { RuntimeGid = 0 },
            manifest with { ComponentSchemaVersion = "cameraagent-install-v1" }
        })
        {
            await SaveAsync(invalid);
            var before = await File.ReadAllBytesAsync(fixture.Paths.ManifestPath);
            var failure = await Assert.ThrowsExactlyAsync<InstallerException>(ListAsync);
            Assert.AreEqual("The retained script companion identity is invalid.", failure.Message);
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(fixture.Paths.ManifestPath));
        }
        Assert.IsFalse(File.Exists(fixture.Paths.LifecycleStatePath));

        Task SaveAsync(InstanceManifest value) => SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, value,
            DeploymentJsonContext.Default.InstanceManifest, token);

        Task<LifecycleResult> ListAsync() => CameraAgentLifecycleManager.ExecuteAsync(request, new CompanionNoProcessRunner(),
            _ => throw new AssertFailedException(), _ => throw new AssertFailedException(), manifest.RuntimeUid, manifest.RuntimeGid, token);
    }
}
