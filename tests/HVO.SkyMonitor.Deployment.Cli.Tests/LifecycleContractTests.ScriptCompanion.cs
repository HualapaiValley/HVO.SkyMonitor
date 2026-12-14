using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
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
