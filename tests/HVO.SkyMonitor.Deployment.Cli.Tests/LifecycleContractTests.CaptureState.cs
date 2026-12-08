using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BackupUpgradeAndRollbackRestoreTheOriginalCaptureState(bool running)
    {
        using var fixture = await BackupFixtureAsync();
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var lifecycle = new FakeLifecycleClient();
        if (running) lifecycle.WithRunningCapture(fixture.Paths);
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity);

        Assert.IsNotNull((await RunAsync(fixture.Request(LifecycleOperationKind.Backup))).Backup);
        await AssertCompletedAsync(expectedCommands: 1);
        Assert.AreEqual(CandidateImageId, (await RunAsync(UpgradeRequest(fixture))).Image!.ImageId);
        await AssertCompletedAsync(expectedCommands: 2);
        Assert.AreEqual(fixture.Manifest.Image, (await RunAsync(fixture.Request(LifecycleOperationKind.Rollback))).Image);
        await AssertCompletedAsync(expectedCommands: 3);

        Task<LifecycleResult> RunAsync(LifecycleRequest request) => CameraAgentLifecycleManager.ExecuteAsync(request,
            fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, CancellationToken.None);

        async Task AssertCompletedAsync(int expectedCommands)
        {
            var journal = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
            Assert.AreEqual(InstallationStatus.Completed, journal!.Status);
            Assert.IsFalse(journal.MutationStarted);
            Assert.AreEqual(running, journal.CaptureWasRunning);
            Assert.AreEqual(running ? expectedCommands : 0, lifecycle.PauseCount);
            Assert.AreEqual(running ? expectedCommands : 0, lifecycle.ResumeCount);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task UpgradeCommitsTheVerifiedLocationVersionAndHash()
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        var hash = new string('a', 64);
        using var endpoint = new OwnerReadyInstallationEndpoint(fixture) { LocationVersion = 2, LocationSha256 = hash };
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);

        var result = await CameraAgentLifecycleManager.ExecuteAsync(UpgradeRequest(fixture), fixture.Runner,
            _ => new FakeLifecycleClient(), _ => owner, fixture.Uid, fixture.Gid, CancellationToken.None);

        Assert.AreEqual("completed", result.Outcome);
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None);
        Assert.AreEqual(fixture.Manifest.DeploymentLocationId, manifest.DeploymentLocationId);
        Assert.AreEqual(2L, manifest.DeploymentLocationVersion);
        Assert.AreEqual(hash, manifest.DeploymentLocationSha256);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, null)]
    [DataRow(true, null)]
    [DataRow(true, true)]
    public async Task BackupRecoveryResumesOnlyItsOwnChangedPause(bool owned, bool? captureWasRunning)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var operation = await CameraAgentLifecycleManager.BeginAsync(fixture.Request(LifecycleOperationKind.Backup), fixture.Paths,
            LifecycleOperationKind.Backup, manifest, CancellationToken.None);
        operation = await CameraAgentLifecycleManager.RecordAsync(fixture.Paths, operation with
        {
            Phase = LifecycleOperationPhase.BackupRecorded,
            MutationStarted = true,
            CaptureWasRunning = captureWasRunning,
            PreMutationContinuity = CameraAgentLifecycleManager.ToBoundary(lifecycle.RecoveryContinuity),
            BackupManifestSha256 = new string('a', 64)
        }, CancellationToken.None);
        SeedSiloPause(fixture, "retained-pause", owned ? $"installer-lifecycle:{operation.OperationId:D}" : "operator", 42);
        if (!owned)
        {
            // The old backup could accept a no-op pause even though it never owned the pause.
            ExecuteSql(RawIngressPath(fixture.Paths), $"""
                INSERT INTO capture_control_commands
                  (idempotency_key, target_state, actor, payload_sha256, status, result_state, result_version, changed,
                   requested_unix_ms, completed_unix_ms)
                VALUES ('backup-pause', 'paused', 'installer-lifecycle:{operation.OperationId:D}', '{new string('0', 64)}',
                        'completed', 'paused', 42, 0, 3, 3);
                """);
        }
        var retained = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
        Assert.AreEqual(captureWasRunning, retained!.CaptureWasRunning);

        await CameraAgentLifecycleManager.RestoreCaptureAsync(lifecycle, fixture.Paths, manifest, retained, "lifecycle-token", CancellationToken.None);

        Assert.AreEqual(owned ? 1 : 0, lifecycle.ResumeCount);
    }
}
