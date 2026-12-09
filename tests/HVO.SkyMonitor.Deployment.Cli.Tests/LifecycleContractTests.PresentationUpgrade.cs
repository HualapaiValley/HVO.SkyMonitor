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
    [DataRow("custom-wiring")]
    [DataRow("candidate-failure")]
    public async Task UpgradeAsync_MigratesBeta1PresentationWithoutLosingConfiguration(string scenario)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        var token = CancellationToken.None;
        fixture.Runner.CandidateLabels[CameraConfigurationDefaults.ImageLabel] = CameraConfigurationDefaultsVersion.LatestId;
        var request = new InstallRequest { FriendlyName = fixture.Manifest.FriendlyName };
        var historical = CameraConfiguration.Generate(request, fixture.ApplicationIdentity, 2);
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
        if (scenario == "custom-wiring")
            steps.Single(step => step!["id"]!.GetValue<string>() == "OverlayManifest")!["dependsOn"]!.AsArray().RemoveAt(1);

        var path = Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json");
        var originalText = original.ToJsonString();
        SafeFileSystem.WriteTextAtomic(path, originalText);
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
        Task<LifecycleResult> UpgradeAsync() => CameraAgentLifecycleManager.ExecuteAsync(
            UpgradeRequest(fixture), fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, token);

        if (scenario is "custom-wiring" or "candidate-failure")
        {
            var error = await Assert.ThrowsExactlyAsync<InstallerException>(UpgradeAsync);
            if (scenario == "custom-wiring")
            {
                Assert.IsTrue(error.IsRefusal);
                StringAssert.Contains(error.Message, "custom wiring", StringComparison.Ordinal);
                StringAssert.Contains(error.Message, "camera-module.json", StringComparison.Ordinal);
                Assert.AreEqual(0, lifecycle.PauseCount);
            }
            Assert.AreEqual(originalText, await File.ReadAllTextAsync(path, token));
            var recovered = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token);
            Assert.AreEqual(fixture.Manifest.Image, recovered.Image);
            Assert.AreEqual(historical.Sha256, recovered.ConfigurationSha256);
            return;
        }

        var upgraded = await UpgradeAsync();
        Assert.AreEqual("completed", upgraded.Outcome);
        var migratedText = await File.ReadAllTextAsync(path, token);
        var migrated = JsonNode.Parse(migratedText)!;
        var currentDefaults = JsonNode.Parse(CameraConfiguration.Generate(request, fixture.ApplicationIdentity).Json)!;
        var currentSteps = currentDefaults["pipeline"]!["steps"]!.AsArray();
        var expected = original.DeepClone();
        var expectedSteps = expected["pipeline"]!["steps"]!.AsArray();
        for (var index = 0; index < expectedSteps.Count; index++)
        {
            var id = expectedSteps[index]!["id"]!.GetValue<string>();
            if (id is "ScenePresentation" or "EnvironmentPresentation" or "OverlayManifest" or "PresentationMaterializer")
                expectedSteps[index] = currentSteps.Single(step => step!["id"]!.GetValue<string>() == id)!.DeepClone();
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
        var repeated = await UpgradeAsync();
        Assert.AreEqual("completed", repeated.Outcome);
        Assert.AreEqual(pauseCount, lifecycle.PauseCount);
        Assert.AreEqual(migratedText, await File.ReadAllTextAsync(path, token));
    }
}
