using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("installer")]
    [DataRow("operator-edit")]
    [DataRow("generation-one")]
    [DataRow("same-image")]
    [DataRow("same-image-resume")]
    [DataRow("custom-wiring")]
    [DataRow("same-image-custom-wiring")]
    [DataRow("candidate-failure")]
    [DoNotParallelize]
    public async Task UpgradeAsync_MigratesBeta1PresentationWithoutLosingConfiguration(string scenario)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        var token = CancellationToken.None;
        var sameImage = scenario is "same-image" or "same-image-custom-wiring" or "same-image-resume";
        var customWiring = scenario is "custom-wiring" or "same-image-custom-wiring";
        var generation = scenario == "generation-one" ? 1 : 2;
        var upgrade = UpgradeRequest(fixture);
        if (sameImage)
        {
            var image = fixture.Manifest.Image;
            fixture.Runner.ConfigureRuntime(fixture.Paths, image.ImmutableReference, image.ImageId,
                image.ImmutableReference, image.ImageId, fixture.Uid, fixture.Gid);
            upgrade = upgrade with { ImageReference = image.ImmutableReference };
        }
        fixture.Runner.CandidateLabels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId;
        var request = new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName };
        var historical = CameraConfiguration.Generate(request, fixture.ApplicationIdentity, generation);
        var original = JsonNode.Parse(historical.Json)!;
        var steps = original["pipeline"]!["steps"]!.AsArray();
        if (scenario == "operator-edit")
        {
            steps.Single(step => step!["id"]!.GetValue<string>() == "ScenePresentation")!["type"] =
                "Legacy.ScenePresentationLayerCaptureProcessingStep, Legacy";
            steps.Single(step => step!["id"]!.GetValue<string>() == "EnvironmentPresentation")!["type"] =
                "EnvironmentPresentationLayerCaptureProcessingStep";
            steps.Single(step => step!["id"]!.GetValue<string>() == "Calibration")!["order"] = -2000;
            original["module"]!["options"]!["illuminationMode"] = "SolarDriven";
            original["rig"]!["optics"]!["calibrationVersion"] = "operator-calibration";
            original["schedule"]!["setpointProfiles"]![0]!["exposure"] = "00:00:21";
        }
        if (customWiring)
            steps.Single(step => step!["id"]!.GetValue<string>() == "OverlayManifest")!["dependsOn"]!.AsArray().RemoveAt(1);

        var path = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        var originalText = original.ToJsonString();
        SafeFileSystem.WriteTextAtomic(path, originalText);
        if (scenario == "operator-edit")
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var originalBytes = await File.ReadAllBytesAsync(path, token);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token);
        await CameraAgentLifecycleManager.WriteRecoverySnapshotAsync(fixture.Paths,
            fixture.Manifest with
            {
                ConfigurationSha256 = historical.Sha256,
                RigProfileSha256 = historical.RigProfileSha256,
                ScheduleSha256 = historical.ScheduleSha256
            },
            result with
            {
                ConfigurationSha256 = historical.Sha256,
                RigProfileSha256 = historical.RigProfileSha256,
                ScheduleSha256 = historical.ScheduleSha256
            }, token);

        var lifecycle = new FakeLifecycleClient();
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity)
        {
            RejectNextVerification = scenario == "candidate-failure",
            InspectVerification = expectation =>
            {
                var current = JsonNode.Parse(File.ReadAllText(path))!;
                Assert.AreEqual(Convert.ToHexStringLower(Convert.FromHexString(CaptureContractJson.ComputeCanonicalJsonSha256(current))), expectation.ConfigurationSha256);
            }
        };
        Task<LifecycleResult> ExecuteAsync(LifecycleRequest command) => CameraAgentLifecycleManager.ExecuteAsync(
            command, fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, token);

        if (customWiring || scenario == "candidate-failure")
        {
            var before = FileSystemActivity.Snapshot(fixture.Root);
            var error = await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(upgrade));
            if (customWiring)
            {
                Assert.IsTrue(error.IsRefusal);
                StringAssert.Contains(error.Message, "custom wiring", StringComparison.Ordinal);
                StringAssert.Contains(error.Message, "camera-module.json", StringComparison.Ordinal);
                Assert.AreEqual(0, lifecycle.PauseCount);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "custom wiring refusal wrote installation state");
            }
            Assert.AreEqual(originalText, await File.ReadAllTextAsync(path, token));
            var recovered = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token);
            Assert.AreEqual(fixture.Manifest.Image, recovered.Image);
            Assert.AreEqual(historical.Sha256, recovered.ConfigurationSha256);
            return;
        }

        var beforePlan = FileSystemActivity.Snapshot(fixture.Root);
        var plan = await ExecuteAsync(upgrade with { DryRun = true });
        Assert.AreEqual("planned", plan.Outcome);
        Assert.AreEqual(DeploymentPlanAction.Change, plan.Plan!.Items.Single(item => item.Target == path).Action);
        FileSystemActivity.AssertUnchanged(beforePlan, FileSystemActivity.Snapshot(fixture.Root), "the migration plan changed the installation");

        if (scenario == "same-image-resume")
        {
            lifecycle.WithRunningCapture(fixture.Paths).RejectNextResume = true;
            await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(upgrade));
            var retained = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, token);
            Assert.AreEqual(LifecycleOperationPhase.Committed, retained!.Phase);
            upgrade = upgrade with { Resume = true };
        }
        var upgraded = await ExecuteAsync(upgrade);
        upgrade = upgrade with { Resume = false };
        Assert.AreEqual("completed", upgraded.Outcome);
        Assert.AreEqual(sameImage ? fixture.Manifest.Image.ImageId : CandidateImageId, upgraded.Image!.ImageId);
        var migratedText = await File.ReadAllTextAsync(path, token);
        var migratedBytes = await File.ReadAllBytesAsync(path, token);
        var migrated = JsonNode.Parse(migratedText)!;
        var currentDefaults = JsonNode.Parse(CameraConfiguration.Generate(request, fixture.ApplicationIdentity).Json)!;
        var currentSteps = currentDefaults["pipeline"]!["steps"]!.AsArray();
        var expected = original.DeepClone();
        var expectedSteps = expected["pipeline"]!["steps"]!.AsArray();
        for (var index = 0; index < expectedSteps.Count; index++)
        {
            var id = expectedSteps[index]!["id"]!.GetValue<string>();
            if (id is "ScenePresentation" or "EnvironmentPresentation" or "OverlayManifest" or "PresentationMaterializer")
            {
                var replacement = currentSteps.Single(step => step!["id"]!.GetValue<string>() == id)!.DeepClone();
                if (generation == 1 && id is "OverlayManifest" or "PresentationMaterializer")
                {
                    var dependencies = replacement["dependsOn"]!.AsArray();
                    Assert.IsTrue(dependencies.Remove(dependencies.Single(node => node!.GetValue<string>() == "CloudPresentation")));
                }
                expectedSteps[index] = replacement;
            }
        }
        Assert.IsTrue(JsonNode.DeepEquals(expected, migrated));
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token);
        var settled = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token);
        var migratedSha = Convert.ToHexStringLower(Convert.FromHexString(CaptureContractJson.ComputeCanonicalJsonSha256(migrated)));
        Assert.AreEqual(migratedSha, manifest.ConfigurationSha256);
        Assert.AreEqual(migratedSha, settled.ConfigurationSha256);
        Assert.AreEqual(manifest.RigProfileSha256, settled.RigProfileSha256);
        Assert.AreEqual(manifest.ScheduleSha256, settled.ScheduleSha256);
        Assert.AreEqual(scenario == "operator-edit", manifest.RigProfileSha256 != historical.RigProfileSha256);
        Assert.AreEqual(scenario == "operator-edit", manifest.ScheduleSha256 != historical.ScheduleSha256);
        var backup = Path.Combine(fixture.Paths.OperationsRoot, "lifecycle", upgraded.OperationId!.Value.ToString("D"),
            "previous-camera-module.json");
        Assert.AreEqual(originalText, await File.ReadAllTextAsync(backup, token));
        if (scenario == "installer")
        {
            Assert.IsNotNull(CameraConfigurationDefaults.Recognize(request, fixture.ApplicationIdentity,
                migratedSha, historical.RigProfileSha256, historical.ScheduleSha256));
        }

        var pauseCount = lifecycle.PauseCount;
        var beforeRepeat = FileSystemActivity.Snapshot(fixture.Root);
        foreach (var dryRun in new[] { false, true })
        {
            var repeated = await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(upgrade with { DryRun = dryRun }));
            Assert.IsTrue(repeated.IsRefusal);
            Assert.AreEqual("The candidate image is already active.", repeated.Message);
        }
        Assert.AreEqual(pauseCount, lifecycle.PauseCount);
        CollectionAssert.AreEqual(migratedBytes, await File.ReadAllBytesAsync(path, token));
        FileSystemActivity.AssertUnchanged(beforeRepeat, FileSystemActivity.Snapshot(fixture.Root), "the repeated upgrade wrote installation state");

        if (scenario is "installer" or "same-image")
        {
            var rollback = fixture.Request(LifecycleOperationKind.Rollback);
            var edited = JsonNode.Parse(migratedText)!;
            edited["module"]!["options"]!["illuminationMode"] = "SolarDriven";
            SafeFileSystem.WriteTextAtomic(path, edited.ToJsonString());
            var beforeRefusal = FileSystemActivity.Snapshot(fixture.Root);
            foreach (var dryRun in new[] { false, true })
            {
                var (exitCode, error) = await RunProgramAsync(fixture, rollback with { DryRun = dryRun });
                Assert.AreEqual((int)InstallerExitCode.Refused, exitCode, error);
                StringAssert.Contains(error, "camera-module.json changed after the image upgrade", StringComparison.Ordinal);
            }
            FileSystemActivity.AssertUnchanged(beforeRefusal, FileSystemActivity.Snapshot(fixture.Root), "the rollback refusal wrote installation state");
            SafeFileSystem.WriteTextAtomic(path, migratedText);

            var rollbackPlan = await ExecuteAsync(rollback with { DryRun = true });
            Assert.AreEqual("planned", rollbackPlan.Outcome);
            Assert.AreEqual(DeploymentPlanAction.Change, rollbackPlan.Plan!.Items.Single(item => item.Target == path).Action);
            var rolledBack = await ExecuteAsync(rollback);
            Assert.AreEqual("completed", rolledBack.Outcome);
            Assert.AreEqual(fixture.Manifest.Image.ImageId, rolledBack.Image!.ImageId);
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(path, token));
            var restored = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token);
            Assert.AreEqual(historical.Sha256, restored.ConfigurationSha256);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("registry", true)]
    [DataRow("registry", false)]
    [DataRow("archive", true)]
    [DataRow("archive", false)]
    [DoNotParallelize]
    public async Task UpgradeAsync_CustomRetiredWiring_RefusesBeforeImportOrWrites(string sourceName, bool dryRun)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        using var release = CandidateRelease(fixture, out var candidateImageId,
            labels: labels => labels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId);
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            release.DigestReference, candidateImageId, fixture.Uid, fixture.Gid);
        fixture.Runner.Registry = new FakeRegistry(release.RegistryContent);
        fixture.Runner.CandidateHeld = [];
        var historical = CameraConfiguration.Generate(new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName },
            fixture.ApplicationIdentity, 2);
        var custom = JsonNode.Parse(historical.Json)!;
        custom["pipeline"]!["steps"]!.AsArray()
            .Single(step => step!["id"]!.GetValue<string>() == "OverlayManifest")!["dependsOn"]!.AsArray().RemoveAt(1);
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json"), custom.ToJsonString());
        var before = FileSystemActivity.Snapshot(fixture.Root);

        var (exitCode, error) = await RunProgramAsync(fixture, fixture.Request(LifecycleOperationKind.Upgrade) with
        {
            Release = release.Folder,
            ImageSource = sourceName == "registry" ? ReleaseImageSource.Registry : ReleaseImageSource.Archive,
            DryRun = dryRun
        });

        Assert.AreEqual((int)InstallerExitCode.Refused, exitCode, error);
        StringAssert.Contains(error, "custom wiring", StringComparison.Ordinal);
        StringAssert.Contains(error, "camera-module.json", StringComparison.Ordinal);
        if (sourceName == "registry")
            Assert.IsGreaterThan(0, fixture.Runner.Registry.Reads);
        Assert.AreEqual(0, fixture.Runner.PullCount);
        Assert.AreEqual(0, fixture.Runner.LoadCount);
        Assert.IsEmpty(fixture.Runner.CandidateHeld);
        Assert.IsFalse(File.Exists(fixture.Paths.LifecycleStatePath));
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "the refusal wrote installation state");
    }

    private static void WriteModernPresentationConfiguration(LifecycleFixture fixture)
    {
        var config = CameraConfiguration.Generate(new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName },
            fixture.ApplicationIdentity);
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json"), config.Json);
    }
}
