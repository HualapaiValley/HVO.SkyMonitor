using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(2, true)]
    [DoNotParallelize]
    public async Task RegisteredStackTransitionAfterPresentationMigration(int generation, bool customCloud)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var image = fixture.Manifest.Image;
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var compose = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var model = await File.ReadAllTextAsync(compose, token) + SiloRuntimeProfile.ComposeService + "\n";
        await File.WriteAllTextAsync(compose, model, token);
        var composeHash = ComposeDeployment.ComputeSha256(model);
        var silo = fixture.Manifest.Silo!;
        Directory.CreateDirectory(silo.DataRoot);
        var retained = Path.Combine(silo.DataRoot, "retained-capture");
        await File.WriteAllTextAsync(retained, "before", token);

        fixture.Runner.CandidateLabels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId;
        fixture.Runner.CandidateLabels[CameraConfiguration.StackLabel] = CenteredExposureProfile.RegisteredStack;
        var install = new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName, StorageLayout = CameraAgentStorageLayout.Silo };
        var historical = CameraConfiguration.Generate(install, fixture.ApplicationIdentity, generation);
        var original = JsonNode.Parse(historical.Json)!;
        if (customCloud)
        {
            // The presentation migration preserves this producer edit and records the migrated
            // hash. Refusal must therefore come from the graph check, rather than file drift.
            var cloud = original["pipeline"]!["steps"]!.AsArray()
                .Single(step => step!["id"]!.GetValue<string>() == "CloudPresentation")!;
            cloud["options"]!["widthPixels"] = 1920;
        }
        var originalText = original.ToJsonString();
        var originalSha = CameraConfigurationDefaultsTests.CanonicalSha256(originalText);
        var path = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        SafeFileSystem.WriteTextAtomic(path, originalText);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
        await CameraAgentLifecycleManager.WriteRecoverySnapshotAsync(fixture.Paths,
            fixture.Manifest with { ComposeModelSha256 = composeHash, ConfigurationSha256 = originalSha, RigProfileSha256 = historical.RigProfileSha256, ScheduleSha256 = historical.ScheduleSha256 },
            result with { ComposeModelSha256 = composeHash, ConfigurationSha256 = originalSha, RigProfileSha256 = historical.RigProfileSha256, ScheduleSha256 = historical.ScheduleSha256 }, token);

        var owner = new FakeOwnerClient(fixture.ApplicationIdentity);
        var services = ProgramServices.Production with
        {
            Parse = args => CommandLine.ParseCommand(args, allowTestProductRoot: true),
            Lifecycle = (request, cancellationToken) => CameraAgentLifecycleManager.ExecuteAsync(
                request, fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, cancellationToken)
        };
        async Task<(int Exit, string Output, string Error)> RunAsync(string command, params string[] args)
        {
            var originalOutput = Console.Out;
            var originalError = Console.Error;
            using var output = new StringWriter();
            using var error = new StringWriter();
            Console.SetOut(output);
            Console.SetError(error);
            try
            {
                var exit = await Program.RunAsync(
                    ["cameraagent", command, "--instance-id", fixture.InstanceId.ToString("D"), "--product-root", fixture.Root, "--json", .. args],
                    services, token);
                return (exit, output.ToString(), error.ToString());
            }
            finally
            {
                Console.SetOut(originalOutput);
                Console.SetError(originalError);
            }
        }

        async Task<LifecycleResult> RunSuccessfullyAsync(string command, params string[] args)
        {
            var (exit, output, error) = await RunAsync(command, args);
            Assert.AreEqual(0, exit, error);
            return JsonSerializer.Deserialize(output, DeploymentJsonContext.Default.LifecycleResult)!;
        }

        var migration = await RunSuccessfullyAsync("upgrade", "--image-ref", image.ImmutableReference);
        Assert.AreEqual("completed", migration.Outcome);
        var migratedBytes = await File.ReadAllBytesAsync(path, token);
        var migratedText = await File.ReadAllTextAsync(path, token);
        var migratedSha = CameraConfigurationDefaultsTests.CanonicalSha256(migratedText);
        var migratedManifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
        Assert.AreNotEqual(originalSha, migratedSha);
        Assert.AreEqual(migratedSha, migratedManifest.ConfigurationSha256);
        string[] presetArgs = ["--image-ref", image.ImmutableReference, "--stack-preset", CenteredExposureProfile.RegisteredStack];
        var beforePlan = FileSystemActivity.Snapshot(fixture.Root);
        if (customCloud)
        {
            var pauses = lifecycle.PauseCount;
            foreach (var args in new[] { presetArgs, [.. presetArgs, "--plan"] })
            {
                var (exit, _, error) = await RunAsync("upgrade", args);
                Assert.AreEqual(3, exit, error);
                StringAssert.Contains(error, "needs the original Silo installer rolling-mean pipeline", StringComparison.Ordinal);
            }
            Assert.AreEqual(pauses, lifecycle.PauseCount);
            FileSystemActivity.AssertUnchanged(beforePlan, FileSystemActivity.Snapshot(fixture.Root), "custom preset refusal");
            return;
        }

        var expectedMigration = CameraAgentLifecycleManager.RecognizeMigratedPresentation(historical);
        Assert.AreEqual(expectedMigration.Sha256, migratedSha);
        var plan = await RunSuccessfullyAsync("upgrade", [.. presetArgs, "--plan"]);
        Assert.AreEqual("planned", plan.Outcome);
        Assert.AreEqual(DeploymentPlanAction.Change, plan.Plan!.Items.Single(item => item.Target == path).Action);
        FileSystemActivity.AssertUnchanged(beforePlan, FileSystemActivity.Snapshot(fixture.Root), "preset plan");
        var upgraded = await RunSuccessfullyAsync("upgrade", presetArgs);
        Assert.AreEqual("completed", upgraded.Outcome);
        Assert.AreEqual(image.ImageId, upgraded.Image!.ImageId);
        var centered = CameraConfiguration.Generate(install with { StackPreset = CenteredExposureProfile.RegisteredStack },
            fixture.ApplicationIdentity, generation);
        Assert.AreEqual(centered.Sha256, CameraConfigurationDefaultsTests.CanonicalSha256(await File.ReadAllTextAsync(path, token)));
        Assert.AreEqual("before", await File.ReadAllTextAsync(retained, token));
        await File.AppendAllTextAsync(retained, "-after", token);

        beforePlan = FileSystemActivity.Snapshot(fixture.Root);
        var rollbackPlan = await RunSuccessfullyAsync("rollback", "--plan");
        Assert.AreEqual("planned", rollbackPlan.Outcome);
        Assert.AreEqual(DeploymentPlanAction.Change, rollbackPlan.Plan!.Items.Single(item => item.Target == path).Action);
        FileSystemActivity.AssertUnchanged(beforePlan, FileSystemActivity.Snapshot(fixture.Root), "rollback plan");
        Assert.AreEqual("completed", (await RunSuccessfullyAsync("rollback")).Outcome);
        CollectionAssert.AreEqual(migratedBytes, await File.ReadAllBytesAsync(path, token));
        Assert.AreEqual("before-after", await File.ReadAllTextAsync(retained, token));
        var restored = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
        Assert.AreEqual(migratedSha, restored.ConfigurationSha256);
        Assert.AreEqual(migratedManifest.RigProfileSha256, restored.RigProfileSha256);
        Assert.AreEqual(migratedManifest.ScheduleSha256, restored.ScheduleSha256);
        Assert.AreEqual(silo, restored.Silo);

        Assert.AreEqual("completed", (await RunSuccessfullyAsync("rollback")).Outcome);
        Assert.AreEqual(centered.Sha256, CameraConfigurationDefaultsTests.CanonicalSha256(await File.ReadAllTextAsync(path, token)));
        Assert.AreEqual("before-after", await File.ReadAllTextAsync(retained, token));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("archive", "supported")]
    [DataRow("registry", "supported")]
    [DataRow("archive", "missing")]
    [DataRow("registry", "missing")]
    [DataRow("archive", "incompatible")]
    [DataRow("registry", "incompatible")]
    [DataRow("archive", "loaded-missing")]
    [DataRow("registry", "loaded-incompatible")]
    [DoNotParallelize]
    public async Task RegisteredStackUpgradeChecksTheReleaseBeforeImportAndThePreparedImage(string sourceName, string scenario)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        var source = sourceName == "registry" ? ReleaseImageSource.Registry : ReleaseImageSource.Archive;
        var runner = fixture.Runner;
        const string preset = CenteredExposureProfile.RegisteredStack;
        runner.CandidateLabels[CameraConfiguration.StackLabel] = scenario switch
        {
            "missing" => null,
            "incompatible" => "rolling-mean",
            _ => preset
        };
        using var release = CandidateRelease(fixture, out var candidateId);
        var original = fixture.Manifest.Image;
        runner.ConfigureRuntime(fixture.Paths, original.ImmutableReference, original.ImageId,
            source == ReleaseImageSource.Registry ? release.DigestReference : candidateId, candidateId, fixture.Uid, fixture.Gid);
        runner.Registry = new FakeRegistry(release.RegistryContent);
        runner.CandidateHeld = [];
        if (scenario == "loaded-missing") runner.CandidateLabels[CameraConfiguration.StackLabel] = null;
        if (scenario == "loaded-incompatible") runner.CandidateLabels[CameraConfiguration.StackLabel] = "rolling-mean";
        var configuration = CameraConfiguration.Generate(new InstallRequest
        {
            FriendlyName = fixture.Manifest.FriendlyName,
            StackPreset = preset
        }, fixture.ApplicationIdentity);
        var path = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        SafeFileSystem.WriteTextAtomic(path, configuration.Json);
        var token = CancellationToken.None;
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token);
        await CameraAgentLifecycleManager.WriteRecoverySnapshotAsync(fixture.Paths,
            fixture.Manifest with { ConfigurationSha256 = configuration.Sha256, RigProfileSha256 = configuration.RigProfileSha256, ScheduleSha256 = configuration.ScheduleSha256 },
            result with { ConfigurationSha256 = configuration.Sha256, RigProfileSha256 = configuration.RigProfileSha256, ScheduleSha256 = configuration.ScheduleSha256 }, token);
        var lifecycle = new FakeLifecycleClient();
        var request = fixture.Request(LifecycleOperationKind.Upgrade) with { Release = release.Folder, ImageSource = source };
        Task<LifecycleResult> ExecuteAsync(bool plan) => CameraAgentLifecycleManager.ExecuteAsync(
            request with { DryRun = plan }, runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, token);

        var before = FileSystemActivity.Snapshot(fixture.Root);
        if (scenario is "missing" or "incompatible")
        {
            foreach (var plan in new[] { true, false })
            {
                var error = await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(plan));
                Assert.IsTrue(error.IsRefusal);
                StringAssert.Contains(error.Message, preset, StringComparison.Ordinal);
            }
            Assert.AreEqual(0, runner.PullCount + runner.LoadCount);
            FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "incompatible release");
            return;
        }

        Assert.AreEqual("planned", (await ExecuteAsync(true)).Outcome);
        Assert.IsEmpty(runner.CandidateHeld);
        Assert.AreEqual(0, runner.PullCount + runner.LoadCount);
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "plan");
        if (scenario == "supported")
        {
            Assert.AreEqual("completed", (await ExecuteAsync(false)).Outcome);
            Assert.AreEqual(candidateId, (await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token)).Image.ImageId);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(false));
            StringAssert.Contains(error.Message, preset, StringComparison.Ordinal);
            Assert.AreEqual(0, lifecycle.PauseCount);
            Assert.AreEqual(original.ImageId, (await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token)).Image.ImageId);
        }
        Assert.IsGreaterThan(0, source == ReleaseImageSource.Registry ? runner.PullCount : runner.LoadCount);
        Assert.AreEqual(configuration.Json, await File.ReadAllTextAsync(path, token));
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("resume")]
    [DataRow("verification-failure")]
    [DataRow("unsupported")]
    [DataRow("edited")]
    [DoNotParallelize]
    public async Task RegisteredStackTransitionPreservesTheInstallationAndRollback(string scenario)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var image = fixture.Manifest.Image;
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var compose = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var model = await File.ReadAllTextAsync(compose, token) + SiloRuntimeProfile.ComposeService + "\n";
        await File.WriteAllTextAsync(compose, model, token);
        var composeHash = ComposeDeployment.ComputeSha256(model);
        var silo = fixture.Manifest.Silo!;
        Directory.CreateDirectory(silo.DataRoot);
        var retained = Path.Combine(silo.DataRoot, "retained-capture");
        await File.WriteAllTextAsync(retained, "before", token);
        const string preset = CenteredExposureProfile.RegisteredStack;
        if (scenario != "unsupported") fixture.Runner.CandidateLabels[CameraConfiguration.StackLabel] = preset;
        var upgrade = UpgradeRequest(fixture) with { ImageReference = image.ImmutableReference, StackPreset = preset };
        var install = new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName };
        var legacy = CameraConfiguration.Generate(install, fixture.ApplicationIdentity, 6);
        StringAssert.Contains(legacy.Json, "installer-virtualsky-v4", StringComparison.Ordinal);
        StringAssert.Contains(legacy.Json, "rolling-mean", StringComparison.Ordinal);
        var path = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        var original = scenario == "edited" ? legacy.Json.Replace("rolling-mean", "custom", StringComparison.Ordinal) : legacy.Json;
        SafeFileSystem.WriteTextAtomic(path, original);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
        await CameraAgentLifecycleManager.WriteRecoverySnapshotAsync(fixture.Paths,
            fixture.Manifest with { ComposeModelSha256 = composeHash, ConfigurationSha256 = legacy.Sha256, RigProfileSha256 = legacy.RigProfileSha256, ScheduleSha256 = legacy.ScheduleSha256 },
            result with { ComposeModelSha256 = composeHash, ConfigurationSha256 = legacy.Sha256, RigProfileSha256 = legacy.RigProfileSha256, ScheduleSha256 = legacy.ScheduleSha256 }, token);

        var owner = new FakeOwnerClient(fixture.ApplicationIdentity) { RejectNextVerification = scenario == "verification-failure" };
        Task<LifecycleResult> ExecuteAsync(LifecycleRequest command) => CameraAgentLifecycleManager.ExecuteAsync(
            command, fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, token);

        if (scenario is "unsupported" or "edited" or "verification-failure")
        {
            await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(upgrade));
            if (scenario != "verification-failure") Assert.AreEqual(0, lifecycle.PauseCount);
            Assert.AreEqual(original, await File.ReadAllTextAsync(path, token));
            Assert.AreEqual(legacy.Sha256, (await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true)).ConfigurationSha256);
            return;
        }

        var plan = await ExecuteAsync(upgrade with { DryRun = true });
        Assert.AreEqual(DeploymentPlanAction.Change, plan.Plan!.Items.Single(item => item.Target == path).Action);
        Assert.AreEqual(original, await File.ReadAllTextAsync(path, token));
        if (scenario == "resume")
        {
            lifecycle.WithRunningCapture(fixture.Paths).RejectNextResume = true;
            await Assert.ThrowsExactlyAsync<InstallerException>(() => ExecuteAsync(upgrade));
        }
        var upgraded = await ExecuteAsync(upgrade with { Resume = scenario == "resume" });
        Assert.AreEqual("completed", upgraded.Outcome);
        var centered = CameraConfiguration.Generate(install with { StackPreset = preset }, fixture.ApplicationIdentity);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(centered.Json), JsonNode.Parse(await File.ReadAllTextAsync(path, token))));
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
        Assert.AreEqual(centered.Sha256, manifest.ConfigurationSha256);
        Assert.AreEqual(legacy.RigProfileSha256, manifest.RigProfileSha256);
        Assert.AreEqual(legacy.ScheduleSha256, manifest.ScheduleSha256);
        Assert.AreEqual(silo, manifest.Silo);
        await File.AppendAllTextAsync(retained, "-after", token);
        var pauses = lifecycle.PauseCount;
        var repeat = await ExecuteAsync(upgrade with { DryRun = true });
        Assert.AreEqual(DeploymentPlanAction.Unchanged, repeat.Plan!.Items.Single(item => item.Target == path).Action);
        Assert.AreEqual("unchanged", (await ExecuteAsync(upgrade)).Outcome);
        Assert.AreEqual(pauses, lifecycle.PauseCount);
        Assert.AreEqual("completed", (await ExecuteAsync(fixture.Request(LifecycleOperationKind.Rollback))).Outcome);
        Assert.AreEqual("before-after", await File.ReadAllTextAsync(retained, token));
        Assert.AreEqual(original, await File.ReadAllTextAsync(path, token));
        Assert.AreEqual(legacy.Sha256, (await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true)).ConfigurationSha256);
    }
}
