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

    private const string ShadowImageId = "sha256:7777777777777777777777777777777777777777777777777777777777777777";
    private const string ExportImageAssignment = "export CAMERAAGENT_IMAGE = " + ShadowImageId;
    private const string ColonImageAssignment = "CAMERAAGENT_IMAGE: " + ShadowImageId;
    private const string ExportColonImageAssignment = "export CAMERAAGENT_IMAGE : " + ShadowImageId;
    private const string NbspImageAssignment = "\u00A0CAMERAAGENT_IMAGE\u00A0= " + ShadowImageId;
    private const string BareImageDeclaration = "CAMERAAGENT_IMAGE";
    private const string ExportBareImageDeclaration = "export\u00A0CAMERAAGENT_IMAGE\u3000# inherit";
    private const string BomImageAssignment = "\uFEFF\u00A0CAMERAAGENT_IMAGE=" + ShadowImageId;
    private const string DoubleQuotedTrailingImage = "A=\"x\" CAMERAAGENT_IMAGE=" + ShadowImageId;
    private const string SingleQuotedTrailingImage = "A='x'CAMERAAGENT_IMAGE=" + ShadowImageId;
    private const string MultilineQuotedTrailingImage = "A=\"x\n\" CAMERAAGENT_IMAGE=" + ShadowImageId;
    private const string MultilineHashQuotedTrailingImage = "A=\"x\n#comment-inside-quote\" CAMERAAGENT_IMAGE=" + ShadowImageId;

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, "valid", null)]
    [DataRow(false, "corrupt-binding", null)]
    [DataRow(false, "missing-binding", null)]
    [DataRow(false, "changed-rollback-image", null)]
    [DataRow(false, "duplicate-rollback-image", ExportImageAssignment)]
    [DataRow(false, "duplicate-rollback-image", ColonImageAssignment)]
    [DataRow(false, "duplicate-rollback-image", ExportColonImageAssignment)]
    [DataRow(false, "duplicate-rollback-image", NbspImageAssignment)]
    [DataRow(false, "duplicate-rollback-image", BareImageDeclaration)]
    [DataRow(false, "duplicate-rollback-image", ExportBareImageDeclaration)]
    [DataRow(false, "duplicate-rollback-image", BomImageAssignment)]
    [DataRow(false, "duplicate-rollback-image", DoubleQuotedTrailingImage)]
    [DataRow(false, "duplicate-rollback-image", SingleQuotedTrailingImage)]
    [DataRow(false, "duplicate-rollback-image", MultilineQuotedTrailingImage)]
    [DataRow(false, "duplicate-rollback-image", MultilineHashQuotedTrailingImage)]
    [DataRow(true, "valid", null)]
    [DataRow(true, "corrupt-binding", null)]
    [DataRow(true, "missing-binding", null)]
    [DataRow(true, "corrupt-prior-compose", null)]
    [DataRow(true, "missing-prior-environment", null)]
    [DataRow(true, "changed-rollback-image", null)]
    [DataRow(true, "duplicate-rollback-image", ExportImageAssignment)]
    [DataRow(true, "duplicate-rollback-image", ColonImageAssignment)]
    [DataRow(true, "duplicate-rollback-image", ExportColonImageAssignment)]
    [DataRow(true, "duplicate-rollback-image", NbspImageAssignment)]
    [DataRow(true, "duplicate-rollback-image", BareImageDeclaration)]
    [DataRow(true, "duplicate-rollback-image", ExportBareImageDeclaration)]
    [DataRow(true, "duplicate-rollback-image", BomImageAssignment)]
    [DataRow(true, "duplicate-rollback-image", DoubleQuotedTrailingImage)]
    [DataRow(true, "duplicate-rollback-image", SingleQuotedTrailingImage)]
    [DataRow(true, "duplicate-rollback-image", MultilineQuotedTrailingImage)]
    [DataRow(true, "duplicate-rollback-image", MultilineHashQuotedTrailingImage)]
    [DataRow(true, "duplicate-recovery-image", ExportImageAssignment)]
    [DataRow(true, "duplicate-recovery-image", ColonImageAssignment)]
    [DataRow(true, "duplicate-recovery-image", ExportColonImageAssignment)]
    [DataRow(true, "duplicate-recovery-image", NbspImageAssignment)]
    [DataRow(true, "duplicate-recovery-image", BareImageDeclaration)]
    [DataRow(true, "duplicate-recovery-image", ExportBareImageDeclaration)]
    [DataRow(true, "duplicate-recovery-image", BomImageAssignment)]
    [DataRow(true, "duplicate-recovery-image", DoubleQuotedTrailingImage)]
    [DataRow(true, "duplicate-recovery-image", SingleQuotedTrailingImage)]
    [DataRow(true, "duplicate-recovery-image", MultilineQuotedTrailingImage)]
    [DataRow(true, "duplicate-recovery-image", MultilineHashQuotedTrailingImage)]
    public async Task SiloScriptCompanionRollbackAuthenticatesBindingAndPreservedTarget(bool resume, string damage, string? shadowDeclaration)
    {
        ArgumentNullException.ThrowIfNull(damage);
        var ct = CancellationToken.None;
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var captured = new TemporaryDirectory();
        using var release = CandidateRelease(fixture, out var imageId);
        fixture.Runner.CandidateLabels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId;
        fixture.Runner.ConfigureRuntime(fixture.Paths, imageId, imageId, imageId, imageId, fixture.Uid, fixture.Gid);
        var image = fixture.Manifest.Image with { ImageId = imageId, ImmutableReference = imageId };
        var nativeDigest = release.ManifestDigest($"linux/{fixture.Manifest.DockerDaemon.Architecture}");
        var binding = await AttachScriptCompanionAsync(fixture, image, release.Version + "+" + ReleaseFixture.Commit,
            nativeDigest, retiredConfiguration: true);
        var bindingPath = Path.Combine(captured.Path, "binding.json");
        await File.WriteAllBytesAsync(bindingPath, binding, ct);
        var lifecycle = new FakeLifecycleClient();
        var paths = fixture.Paths;
        var liveCompose = Path.Combine(paths.ConfigRoot, "compose", "compose.yml");
        var liveEnvironment = Path.Combine(paths.ConfigRoot, "compose", "instance.env");
        var configuration = Path.Combine(paths.ConfigRoot, "camera-module.json");
        var originalConfiguration = await File.ReadAllTextAsync(configuration, ct);
        var rollbackRoot = Path.Combine(paths.DeploymentStateRoot, "rollback");
        var sharedCompose = Path.Combine(rollbackRoot, "previous-compose.yml");
        var sharedEnvironment = Path.Combine(rollbackRoot, "previous.env");

        Assert.AreEqual("completed", (await RunAsync(fixture.Request(LifecycleOperationKind.Upgrade) with { Release = release.Folder })).Outcome);
        // Distinguish the env copies without changing the effective Compose model.
        await File.AppendAllTextAsync(liveEnvironment, "ROLLBACK_FIXTURE=outgoing\n", ct);
        var outgoingCompose = await File.ReadAllTextAsync(liveCompose, ct);
        var outgoingEnvironment = await File.ReadAllTextAsync(liveEnvironment, ct);
        var targetCompose = await File.ReadAllTextAsync(sharedCompose, ct);
        var targetEnvironment = await File.ReadAllTextAsync(sharedEnvironment, ct);
        Assert.AreNotEqual(targetCompose, outgoingCompose);
        Assert.AreNotEqual(targetEnvironment, outgoingEnvironment);

        var request = fixture.Request(LifecycleOperationKind.Rollback) with { Resume = resume };
        LifecycleOperationState? interrupted = null;
        var operationRoot = string.Empty;
        if (resume)
        {
            CrashImage? crash = null;
            CameraAgentLifecycleManager.JournalRecorded = state =>
            {
                if (state is { Phase: LifecycleOperationPhase.CandidateVerified, PostMutationContinuity: not null })
                    interrupted = state;
                if (state.Phase != LifecycleOperationPhase.Committed) return;
                var copy = Path.Combine(captured.Path, "before-commit");
                CopyTree(fixture.Root, copy);
                crash = new("before-commit", copy, fixture.Runner.ActiveImageId, fixture.Runner.Running);
            };
            try
            {
                Assert.AreEqual("completed", (await RunAsync(request with { Resume = false })).Outcome);
            }
            finally
            {
                CameraAgentLifecycleManager.JournalRecorded = static _ => { };
            }
            Assert.IsNotNull(crash);
            Assert.IsNotNull(interrupted);
            Assert.IsTrue(interrupted.MutationStarted);
            RestoreCrashImage(fixture, crash);
            // At commit the files have already been published. Restore the last durable pre-commit journal.
            await SafeFileSystem.WriteJsonAtomicAsync(paths.LifecycleStatePath, interrupted with
            {
                Status = InstallationStatus.Failed,
                FailureCode = "lifecycle-failed",
                FailureMessage = "Interrupted before commit."
            },
                DeploymentJsonContext.Default.LifecycleOperationState, ct);
            Assert.AreEqual(outgoingCompose, await File.ReadAllTextAsync(sharedCompose, ct));
            Assert.AreEqual(outgoingEnvironment, await File.ReadAllTextAsync(sharedEnvironment, ct));
            operationRoot = Path.Combine(paths.OperationsRoot, "lifecycle", interrupted.OperationId.ToString("D"));
            Assert.AreEqual(targetCompose, await File.ReadAllTextAsync(Path.Combine(operationRoot, "prior-rollback-compose.yml"), ct));
            Assert.AreEqual(targetEnvironment, await File.ReadAllTextAsync(Path.Combine(operationRoot, "prior-rollback.env"), ct));
            lifecycle = new FakeLifecycleClient();
        }

        if (damage != "valid")
        {
            var damagedPath = damage switch
            {
                "corrupt-prior-compose" => Path.Combine(operationRoot, "prior-rollback-compose.yml"),
                "missing-prior-environment" => Path.Combine(operationRoot, "prior-rollback.env"),
                "changed-rollback-image" or "duplicate-rollback-image" =>
                    resume ? Path.Combine(operationRoot, "prior-rollback.env") : sharedEnvironment,
                "duplicate-recovery-image" => Path.Combine(operationRoot, "previous.env"),
                _ => bindingPath
            };
            var originalBytes = await File.ReadAllBytesAsync(damagedPath, ct);
            if (damage.StartsWith("missing-", StringComparison.Ordinal))
                File.Delete(damagedPath);
            else
                SafeFileSystem.WriteTextAtomic(damagedPath, damage switch
                {
                    "corrupt-binding" => System.Text.Encoding.UTF8.GetString(binding)
                        .Replace(nativeDigest, "sha256:" + new string('7', 64), StringComparison.Ordinal),
                    "changed-rollback-image" => CameraAgentLifecycleManager.ReplaceEnvironmentValue(
                        targetEnvironment, "CAMERAAGENT_IMAGE", "sha256:" + new string('7', 64)),
                    "duplicate-rollback-image" => $"{shadowDeclaration}\n{targetEnvironment}",
                    "duplicate-recovery-image" => $"{shadowDeclaration}\n{outgoingEnvironment}",
                    _ => targetCompose.Replace("pids_limit: 256", "pids_limit: 257", StringComparison.Ordinal)
                });

            var liveFiles = new[] { liveCompose, liveEnvironment, configuration, paths.ManifestPath, paths.ResultPath, sharedCompose, sharedEnvironment };
            var before = await Task.WhenAll(liveFiles.Select(path => File.ReadAllBytesAsync(path, ct)));
            var journal = await File.ReadAllBytesAsync(paths.LifecycleStatePath, ct);
            var starts = fixture.Runner.ComposeUpCount;
            var restarts = fixture.Runner.ComposeRestartCount;
            var stops = fixture.Runner.ComposeStopCount;

            var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() => RunAsync(request));

            StringAssert.Contains(refusal.Message, damage switch
            {
                "corrupt-prior-compose" => "differs from its authenticated identity",
                "missing-prior-environment" => "missing its exact Compose configuration",
                "changed-rollback-image" or "duplicate-rollback-image" => "differs from the admitted predecessor image",
                "duplicate-recovery-image" => "differs from the admitted script companion image",
                _ => "The admitted script companion binding could not be verified."
            }, StringComparison.Ordinal);
            if (damagedPath == bindingPath)
                Assert.IsTrue(refusal.IsRefusal);
            if (resume || damagedPath == bindingPath)
                CollectionAssert.AreEqual(journal, await File.ReadAllBytesAsync(paths.LifecycleStatePath, ct));
            for (var index = 0; index < liveFiles.Length; index++)
                CollectionAssert.AreEqual(before[index], await File.ReadAllBytesAsync(liveFiles[index], ct), liveFiles[index]);
            Assert.AreEqual(starts, fixture.Runner.ComposeUpCount);
            Assert.AreEqual(restarts, fixture.Runner.ComposeRestartCount);
            Assert.AreEqual(stops, fixture.Runner.ComposeStopCount);
            if (!resume && damage is ("changed-rollback-image" or "duplicate-rollback-image"))
            {
                var after = await CameraAgentLifecycleManager.ReadOperationAsync(paths.LifecycleStatePath, ct);
                Assert.IsNotNull(after);
                Assert.IsTrue(CameraAgentLifecycleManager.IsRefused(after));
            }
            SafeFileSystem.WriteTextAtomic(damagedPath, System.Text.Encoding.UTF8.GetString(originalBytes));
        }

        var startIndex = fixture.Runner.StartedModels.Count;
        var result = await RunAsync(request);
        Assert.AreEqual("completed", result.Outcome);
        Assert.AreEqual(imageId, result.Image!.ImageId);
        if (resume)
        {
            Assert.AreEqual(interrupted!.OperationId, result.OperationId);
            Assert.AreEqual(outgoingCompose, fixture.Runner.StartedModels[startIndex]);
            Assert.AreEqual(targetCompose, await File.ReadAllTextAsync(Path.Combine(operationRoot, "prior-rollback-compose.yml"), ct));
            Assert.AreEqual(targetEnvironment, await File.ReadAllTextAsync(Path.Combine(operationRoot, "prior-rollback.env"), ct));
        }
        Assert.AreEqual(targetEnvironment, await File.ReadAllTextAsync(liveEnvironment, ct));
        Assert.AreEqual(originalConfiguration, await File.ReadAllTextAsync(configuration, ct));
        Assert.AreEqual(outgoingCompose, await File.ReadAllTextAsync(sharedCompose, ct));
        Assert.AreEqual(outgoingEnvironment, await File.ReadAllTextAsync(sharedEnvironment, ct));

        Task<LifecycleResult> RunAsync(LifecycleRequest operation) => CameraAgentLifecycleManager.ExecuteAsync(
            operation, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, ct, readScriptBinding: (_, _) => File.ReadAllBytes(bindingPath));
    }

    [TestMethod]
    [DataRow(ExportImageAssignment)]
    [DataRow("  CAMERAAGENT_IMAGE =" + ShadowImageId)]
    [DataRow("export\tCAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("CAMERAAGENT_IMAGE\t=" + ShadowImageId)]
    [DataRow(ColonImageAssignment)]
    [DataRow(ExportColonImageAssignment)]
    [DataRow(NbspImageAssignment)]
    [DataRow(BareImageDeclaration)]
    [DataRow("export\u00A0CAMERAAGENT_IMAGE")]
    [DataRow(ExportBareImageDeclaration)]
    [DataRow(BomImageAssignment)]
    [DataRow(DoubleQuotedTrailingImage)]
    [DataRow(SingleQuotedTrailingImage)]
    [DataRow(MultilineQuotedTrailingImage)]
    [DataRow(MultilineHashQuotedTrailingImage)]
    [DataRow("A=1\rCAMERAAGENT_IMAGE=" + ShadowImageId)]
    public void ReplaceEnvironmentValueRefusesShadowedCameraAgentImage(string declaration)
    {
        const string key = "CAMERAAGENT_IMAGE";
        var canonical = $"{key}=sha256:{new string('8', 64)}\n";
        var replacement = "sha256:" + new string('9', 64);

        foreach (var environment in new[] { $"{declaration}\n{canonical}", $"{canonical}{declaration}\n" })
        {
            var refusal = Assert.ThrowsExactly<InstallerException>(() =>
                CameraAgentLifecycleManager.ReplaceEnvironmentValue(environment, key, replacement));

            StringAssert.Contains(refusal.Message, "Compose environment omitted unique CAMERAAGENT_IMAGE.", StringComparison.Ordinal);
        }
        Assert.AreEqual($"{key}={replacement}\n", CameraAgentLifecycleManager.ReplaceEnvironmentValue(canonical, key, replacement));
    }

    [TestMethod]
    [DataRow("CAMERAAGENT_IMAGE=\"" + ShadowImageId + "\" CAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("CAMERAAGENT_IMAGE=" + ShadowImageId + "\rCAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("CAMERAAGENT_IMAGE=" + ShadowImageId + "\rA=1")]
    [DataRow("CAMERAAGENT_IMAGE=" + ShadowImageId + " #CAMERAAGENT_IMAGE")]
    public void ReplaceEnvironmentValueRefusesShadowedCameraAgentImageOnMatchedLine(string declaration)
    {
        var refusal = Assert.ThrowsExactly<InstallerException>(() =>
            CameraAgentLifecycleManager.ReplaceEnvironmentValue(declaration + "\n", "CAMERAAGENT_IMAGE", ShadowImageId));

        StringAssert.Contains(refusal.Message, "Compose environment omitted unique CAMERAAGENT_IMAGE.", StringComparison.Ordinal);
    }

    // A host product root is any portable path, so a generated value can contain a key name as a path segment.
    [TestMethod]
    [DataRow("/srv/CAMERAAGENT_IMAGE")]
    [DataRow("/srv/HVO_STATE_ROOT")]
    [DataRow("/srv/HVO_CONFIG_ROOT")]
    public void GeneratedEnvironmentUnderKeyNamedProductRootKeepsImageDeclarationAndRebindsInOrder(string productRoot)
    {
        var imageId = "sha256:" + new string('8', 64);
        var replacement = "sha256:" + new string('9', 64);
        var environment = RenderKeyNamedEnvironment(productRoot, imageId, SiloImagePin.Platforms[0].ManifestDigest);
        StringAssert.Contains(environment, $"\nHVO_CONFIG_ROOT={productRoot}/cameraagents/", StringComparison.Ordinal);

        // Rollback and recovery admit the generated predecessor image.
        Assert.IsTrue(CameraAgentLifecycleManager.HasCanonicalImageDeclaration(environment, imageId));
        Assert.IsFalse(CameraAgentLifecycleManager.HasCanonicalImageDeclaration(environment, replacement));
        // Upgrade rebinds only the image line.
        var upgraded = CameraAgentLifecycleManager.ReplaceEnvironmentValue(environment, "CAMERAAGENT_IMAGE", replacement);
        Assert.AreEqual(environment.Replace($"CAMERAAGENT_IMAGE={imageId}\n", $"CAMERAAGENT_IMAGE={replacement}\n",
            StringComparison.Ordinal), upgraded);
        Assert.IsTrue(CameraAgentLifecycleManager.HasCanonicalImageDeclaration(upgraded, replacement));

        // Silo activation rebinds each key in its fixed order, from another root and from the same root.
        var target = RenderKeyNamedEnvironment(productRoot, replacement, "sha256:" + new string('6', 64));
        foreach (var source in new[] { RenderKeyNamedEnvironment("/srv/hvo-source", imageId, SiloImagePin.Platforms[0].ManifestDigest), environment })
        {
            var rebound = source;
            foreach (var key in new[]
                     {
                         "HVO_CONFIG_ROOT", "HVO_STATE_ROOT", "HVO_PASSWORD_FILE", "HVO_SILO_DATA_ROOT", "CAMERAAGENT_IMAGE",
                         "HVO_SILO_IMAGE", "HVO_CATALOG_ROOT", "HVO_DEEP_SKY_CATALOG_ROOT"
                     })
                rebound = CameraAgentLifecycleManager.ReplaceEnvironmentValue(rebound, key, EnvironmentValue(target, key));
            Assert.AreEqual(target, rebound);
        }
    }

    [TestMethod]
    [DataRow("HVO_CONFIG_ROOT=\"/srv/CAMERAAGENT_IMAGE\" CAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("HVO_CONFIG_ROOT='/srv/CAMERAAGENT_IMAGE'CAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("HVO_CONFIG_ROOT=/srv/CAMERAAGENT_IMAGE\rCAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("HVO_CONFIG_ROOT=/srv/CAMERAAGENT_IMAGE #CAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("HVO_CONFIG_ROOT=`/srv/CAMERAAGENT_IMAGE` CAMERAAGENT_IMAGE=" + ShadowImageId)]
    [DataRow("export HVO_CONFIG_ROOT=/srv/CAMERAAGENT_IMAGE")]
    [DataRow("HVO-CONFIG-ROOT=/srv/CAMERAAGENT_IMAGE")]
    public void GeneratedEnvironmentUnderKeyNamedProductRootRefusesShadowedOrNonPlainImageTokens(string declaration)
    {
        var imageId = "sha256:" + new string('8', 64);
        var environment = RenderKeyNamedEnvironment("/srv/CAMERAAGENT_IMAGE", imageId, SiloImagePin.Platforms[0].ManifestDigest);

        foreach (var shadowed in new[] { $"{declaration}\n{environment}", $"{environment}{declaration}\n" })
        {
            Assert.IsFalse(CameraAgentLifecycleManager.HasCanonicalImageDeclaration(shadowed, imageId));
            var refusal = Assert.ThrowsExactly<InstallerException>(() =>
                CameraAgentLifecycleManager.ReplaceEnvironmentValue(shadowed, "CAMERAAGENT_IMAGE", ShadowImageId));
            StringAssert.Contains(refusal.Message, "Compose environment omitted unique CAMERAAGENT_IMAGE.", StringComparison.Ordinal);
        }
    }

    private static string RenderKeyNamedEnvironment(string productRoot, string imageId, string siloImageId)
    {
        var instanceId = Guid.Parse("6f1c1e3c-4b8e-4a39-9a43-6f3cb1a1d2a5");
        var request = new InstallRequest
        {
            AllowTestProductRoot = true,
            ProductRoot = productRoot,
            InstanceId = instanceId,
            FriendlyName = "VirtualSky",
            StorageLayout = CameraAgentStorageLayout.Silo
        };
        var paths = InstallationPaths.Create(productRoot, instanceId, ProductionCatalog.DefaultCatalogId);
        var deepSky = new CatalogInstallationIdentity("openngc", "openngc-v1.0-r1", "1", "1", new string('d', 64), 1, 1,
            Path.Combine(productRoot, "catalogs", "openngc"), new string('d', 64), "local-offline");
        var silo = new SiloComposeInputs(siloImageId, "linux/amd64", SiloRuntimeProfile.DataRoot(paths), Guid.Empty);
        return ComposeDeployment.Render(request, paths, instanceId, Guid.Parse("996df18f-d146-4fb5-9ba4-60568d739447"),
            1001, 1001, imageId, "hyg-v4.4-p4-s3-r1", Path.Combine(paths.StateRoot, "deployment", "owner-password"),
            "verification-token", "lifecycle-token", false, null, deepSkyCatalog: deepSky, silo: silo).EnvironmentText;
    }

    private static string EnvironmentValue(string environment, string key)
        => environment.Split('\n').Single(line => line.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..];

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
