using System.Net;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task FailedUpgradeRewindsAdvancedLocationAndVerifiesTheRestoredImage()
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        var location = Path.Combine(fixture.Paths.StateRoot, SnapshotProtectedLocations[0]);
        SafeFileSystem.WriteTextAtomic(location, "location-v2");
        fixture.Runner.OnComposeUp = image =>
        {
            if (image == CandidateImageId) SafeFileSystem.WriteTextAtomic(location, "location-v3");
        };
        var verifiedVersions = new List<long>();
        using var endpoint = new OwnerReadyInstallationEndpoint(fixture)
        {
            CorruptNextField = "configurationSha256",
            CorruptAfter = 2,
            ReadLocation = () =>
            {
                var version = File.ReadAllText(location) == "location-v3" ? 3L : 2L;
                verifiedVersions.Add(version);
                return (version, new string(version == 3 ? 'b' : 'a', 64));
            }
        };
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);
        var manifestBefore = await File.ReadAllBytesAsync(fixture.Paths.ManifestPath);
        var resultBefore = await File.ReadAllBytesAsync(fixture.Paths.ResultPath);

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            UpgradeRequest(fixture), fixture.Runner, _ => new FakeLifecycleClient(), _ => owner, fixture.Uid, fixture.Gid,
            CancellationToken.None, error: TextWriter.Null));

        StringAssert.Contains(failure.Message, "retained journal and diagnostics", StringComparison.Ordinal);
        CollectionAssert.AreEqual(new long[] { 2, 3, 3, 2 }, verifiedVersions);
        Assert.AreEqual("location-v2", await File.ReadAllTextAsync(location));
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        Assert.IsTrue(fixture.Runner.Running);
        CollectionAssert.AreEqual(manifestBefore, await File.ReadAllBytesAsync(fixture.Paths.ManifestPath));
        CollectionAssert.AreEqual(resultBefore, await File.ReadAllBytesAsync(fixture.Paths.ResultPath));
        var operation = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
        Assert.AreEqual(InstallationStatus.Failed, operation!.Status);
        Assert.IsFalse(operation.MutationStarted);
        Assert.IsNotNull(operation.StateSnapshotRestoredUtc);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task BackupVerifiesActiveLocationBeforeDrainAndCommitsTheRestartedSuccessor()
    {
        using var fixture = await BackupFixtureAsync();
        var token = CancellationToken.None;
        var active = fixture.Manifest.DeploymentLocationVersion;
        var successorHash = new string('a', 64);
        var manualPath = CameraAgentStateSnapshot.StorePath(fixture.Paths.StateRoot, SnapshotProtectedLocations[1]);
        SafeFileSystem.CreateOwnerDirectory(Path.GetDirectoryName(manualPath)!);
        SafeFileSystem.WriteTextAtomic(manualPath, "opaque synthetic staged manual record");
        var stagedHash = await SafeFileSystem.ComputeSha256Async(manualPath, token);
        var lifecycle = new FakeLifecycleClient().WithRunningCapture(fixture.Paths);
        var starts = fixture.Runner.ComposeUpCount;
        var stops = fixture.Runner.ComposeStopCount;
        var verifiedVersions = new List<long>();
        using var endpoint = new OwnerReadyInstallationEndpoint(fixture)
        {
            ScrubPendingOnFirstRead = true,
            ReadLocation = () =>
            {
                var restarted = fixture.Runner.ComposeUpCount > starts;
                var version = restarted ? active + 1 : active;
                verifiedVersions.Add(version);
                if (!restarted)
                {
                    Assert.AreEqual(0, lifecycle.PauseCount);
                    Assert.AreEqual(stops, fixture.Runner.ComposeStopCount);
                }
                return (version, restarted ? successorHash : fixture.Manifest.DeploymentLocationSha256);
            }
        };
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);
        var result = await CameraAgentLifecycleManager.ExecuteAsync(fixture.Request(LifecycleOperationKind.Backup),
            fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, token, error: TextWriter.Null);

        Assert.AreEqual("completed", result.Outcome);
        Assert.AreEqual(active, verifiedVersions[0]);
        Assert.IsGreaterThan(1, verifiedVersions.Count);
        Assert.IsTrue(verifiedVersions.Skip(1).All(version => version == active + 1));
        Assert.AreEqual(verifiedVersions.Count + 1, endpoint.VerificationRequests);
        Assert.AreEqual(starts + 1, fixture.Runner.ComposeUpCount);
        Assert.AreEqual(stops + 1, fixture.Runner.ComposeStopCount);
        Assert.AreEqual(1, lifecycle.PauseCount);
        Assert.AreEqual(1, lifecycle.ResumeCount);
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token);
        Assert.AreEqual(active + 1, manifest.DeploymentLocationVersion);
        Assert.AreEqual(successorHash, manifest.DeploymentLocationSha256);
        await using var stream = File.OpenRead(result.Backup!.Path);
        var archive = await BackupArchive.ReadAsync(stream, null, null, token);
        Assert.AreEqual(stagedHash, archive.Entries.Single(entry =>
            entry.Path == BackupArchive.InstancePrefix + "state/" + SnapshotProtectedLocations[1]).Sha256);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(LifecycleOperationKind.Backup, "accepted")]
    [DataRow(LifecycleOperationKind.Rollback, "accepted")]
    [DataRow(LifecycleOperationKind.Rollback, "location-id")]
    [DataRow(LifecycleOperationKind.Rollback, "location-version")]
    [DataRow(LifecycleOperationKind.Rollback, "location-hash")]
    [DataRow(LifecycleOperationKind.Rollback, "recovery-required")]
    [DataRow(LifecycleOperationKind.Reinstall, "accepted")]
    [DataRow(LifecycleOperationKind.Reinstall, "location-id")]
    [DataRow(LifecycleOperationKind.Reinstall, "location-version")]
    [DataRow(LifecycleOperationKind.Reinstall, "location-hash")]
    [DataRow(LifecycleOperationKind.Reinstall, "recovery-required")]
    public async Task ProtectedLifecycleLocationIsCommittedOrRefused(LifecycleOperationKind kind, string scenario)
    {
        using var fixture = kind == LifecycleOperationKind.Reinstall
            ? await LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Uninstalled, installedImage: CurrentStateContract)
            : await BackupFixtureAsync();
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var request = fixture.Request(kind);
        var accepted = scenario == "accepted";
        if (kind == LifecycleOperationKind.Rollback)
        {
            var upgraded = await RunCaptureRecoveryAsync(fixture, UpgradeRequest(fixture), new FakeLifecycleClient());
            Assert.AreEqual(CandidateImageId, upgraded.Image!.ImageId);
        }
        if (kind == LifecycleOperationKind.Reinstall)
        {
            fixture.Runner.Reboot(null, false);
            if (!accepted)
            {
                // A fresh reinstall has to start the preserved image to reach its protected endpoint. An interrupted
                // committed reinstall already has that endpoint available, so --resume can refuse before any mutation.
                await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                    RunCaptureRecoveryAsync(fixture, request, new FakeLifecycleClient { RejectNextResume = true }));
                request = request with { Resume = true };
            }
        }

        using var endpoint = LocationEndpoint(fixture, scenario);
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);
        var lifecycle = new FakeLifecycleClient().WithRunningCapture(fixture.Paths);

        await AssertLocationTransitionAsync(fixture, scenario, endpoint, async () =>
        {
            var result = await CameraAgentLifecycleManager.ExecuteAsync(request, fixture.Runner, _ => lifecycle, _ => owner,
                fixture.Uid, fixture.Gid, CancellationToken.None, error: TextWriter.Null);
            Assert.AreEqual("completed", result.Outcome);
            Assert.AreEqual(fixture.Manifest.Image.ImageId, result.Image!.ImageId);
            if (kind == LifecycleOperationKind.Backup) Assert.IsTrue(File.Exists(result.Backup!.Path));
        }, () => lifecycle.PauseCount + lifecycle.ConfirmCount + lifecycle.ResumeCount);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, "accepted")]
    [DataRow(false, "location-id")]
    [DataRow(false, "location-version")]
    [DataRow(false, "location-hash")]
    [DataRow(false, "recovery-required")]
    [DataRow(true, "accepted")]
    [DataRow(true, "location-id")]
    [DataRow(true, "location-version")]
    [DataRow(true, "location-hash")]
    [DataRow(true, "recovery-required")]
    public async Task ProtectedCatalogLocationIsCommittedOrRefused(bool deepSky, string scenario)
    {
        using var fixture = deepSky ? await DeepSkyFixtureAsync() : await BaselineUpgradeFixtureAsync();
        var candidate = deepSky ? DeepSkyIdentity(fixture) : fixture.Manifest.Catalog with { PackageVersion = "hyg-v4.4-p4-s3-r2" };
        using var endpoint = LocationEndpoint(fixture, scenario, deepSky ? null : candidate);
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);
        var lifecycle = new OwnerReadyCaptureClient(fixture.Paths);

        await AssertLocationTransitionAsync(fixture, scenario, endpoint, async () =>
        {
            var result = deepSky
                ? await OwnerReadyTransitionAsync(fixture, "select", lifecycle, owner)
                : await SelectStarCatalogAsync();
            Assert.AreEqual("completed", result.Outcome);
            Assert.AreEqual(candidate, deepSky ? result.DeepSkyCatalog : result.Catalog);
        }, () => lifecycle.Inner.PauseCount + lifecycle.Inner.ConfirmCount + lifecycle.Inner.ResumeCount);

        async Task<LifecycleResult> SelectStarCatalogAsync()
        {
            var token = CancellationToken.None;
            var request = fixture.Request(LifecycleOperationKind.CatalogSelect) with { CatalogVersion = candidate.PackageVersion };
            var manifest = fixture.Manifest;
            var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token);
            var operation = await CameraAgentLifecycleManager.BeginAsync(request, fixture.Paths, LifecycleOperationKind.CatalogSelect, manifest, token);
            return await CatalogLifecycleManager.SelectAsync(request, fixture.Paths, manifest, result,
                CameraAgentLifecycleManager.ComposeFrom(fixture.Paths, manifest, result), new DockerClient(fixture.Runner),
                _ => lifecycle, _ => owner, "lifecycle-token", "verification-token", candidate, operation, token);
        }
    }

    private static OwnerReadyInstallationEndpoint LocationEndpoint(
        LifecycleFixture fixture, string scenario, CatalogInstallationIdentity? selectedCatalog = null)
        => new(fixture)
        {
            LocationFault = scenario,
            LocationVersion = scenario is "accepted" or "location-id" ? fixture.Manifest.DeploymentLocationVersion + 1 : null,
            LocationSha256 = scenario is "accepted" or "location-id" ? new string('a', 64) : null,
            SelectedCatalog = selectedCatalog
        };

    private static async Task AssertLocationTransitionAsync(
        LifecycleFixture fixture, string scenario, OwnerReadyInstallationEndpoint endpoint, Func<Task> run, Func<int>? captureChanges = null)
    {
        var paths = fixture.Paths;
        var manifestBefore = await File.ReadAllBytesAsync(paths.ManifestPath);
        var resultBefore = await File.ReadAllBytesAsync(paths.ResultPath);
        var composePath = Path.Combine(paths.ConfigRoot, "compose", "compose.yml");
        var composeBefore = await File.ReadAllBytesAsync(composePath);
        var dockerBefore = DockerMutations(fixture.Runner);
        if (scenario == "accepted")
        {
            await run();
            Assert.IsTrue(endpoint.VerificationRequests > 0);
            var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(paths.ManifestPath, CancellationToken.None,
                allowSiloLayout: fixture.Manifest.Silo is not null);
            Assert.AreEqual(fixture.Manifest.DeploymentLocationId, manifest.DeploymentLocationId);
            Assert.AreEqual(fixture.Manifest.DeploymentLocationVersion + 1, manifest.DeploymentLocationVersion);
            Assert.AreEqual(new string('a', 64), manifest.DeploymentLocationSha256);
        }
        else
        {
            if (scenario == "recovery-required")
            {
                var failure = await Assert.ThrowsExactlyAsync<HttpRequestException>(run);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            }
            else
            {
                var failure = await Assert.ThrowsExactlyAsync<InstallerException>(run);
                StringAssert.Contains(failure.Message, "identities that differ", StringComparison.Ordinal);
            }
            Assert.AreEqual(1, endpoint.VerificationRequests);
            if (captureChanges is not null) Assert.AreEqual(0, captureChanges());
            Assert.AreEqual(dockerBefore, DockerMutations(fixture.Runner));
            CollectionAssert.AreEqual(manifestBefore, await File.ReadAllBytesAsync(paths.ManifestPath));
            CollectionAssert.AreEqual(resultBefore, await File.ReadAllBytesAsync(paths.ResultPath));
            CollectionAssert.AreEqual(composeBefore, await File.ReadAllBytesAsync(composePath));
        }

        static (int Stops, int Starts, int Restarts, int Downs) DockerMutations(FakeRunner runner)
            => (runner.ComposeStopCount, runner.ComposeUpCount, runner.ComposeRestartCount, runner.ComposeDownCount);
    }
}
