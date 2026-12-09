using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    private const long DiskPressureTestGiB = 1024L * 1024 * 1024;

    // A readiness report with enough preceding content to hide the check in a raw-body diagnostic.
    private static string DiskPressureReport => $$"""
        {"status":"Unhealthy","checks":[{"name":"catalog","status":"Healthy","description":"{{new string('x', 300)}}"},{"name":"disk-pressure","status":"Unhealthy"}]}
        """;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task UpgradeDiskPressure_ActiveHold_RefusesBeforeWriting(bool plan)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        fixture.Runner.ApplicationHealthReport = new(0, DiskPressureReport + "\n503", string.Empty);

        await AssertDiskPressureRefusalAsync(fixture, plan, "reports an unhealthy disk-pressure check");
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task UpgradeDiskPressure_SnapshotWouldCrossReleaseThreshold_ReportsExactShortfall(bool plan, bool splitData)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);

        // 10 GiB minimum + 512 MiB in operating reserves + 1 GiB hysteresis.
        const long releaseBytes = 11 * DiskPressureTestGiB + DiskPressureTestGiB / 2;
        const long shortfall = 123;
        var stores = CameraAgentStateSnapshot.StoreBytes(fixture.Paths.StateRoot, CameraAgentStateInventory.Stores);
        Assert.IsGreaterThan(shortfall, stores);
        var requiredWithSnapshot = releaseBytes + 4 * stores + (stores / 512 + 1) * 8 + DiskPressureTestGiB / 4;
        var previous = CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value;
        CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = new UpgradePressureHost(
            fixture.Manifest.Silo!.DataRoot, requiredWithSnapshot - shortfall, splitData);
        try
        {
            var message = await AssertDiskPressureRefusalAsync(fixture, plan, "short by 123 bytes");
            StringAssert.Contains(message, "with the upgrade's database snapshot and recovery allowance", StringComparison.Ordinal);
        }
        finally
        {
            CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = previous;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task UpgradeDiskPressure_StandaloneSiloVolumeShortfall_ReportsOnlyReleaseThreshold(bool plan)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);

        const long releaseBytes = 11 * DiskPressureTestGiB + DiskPressureTestGiB / 2;
        const long available = releaseBytes - 123;
        var previous = CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value;
        CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = new UpgradePressureHost(
            fixture.Manifest.Silo!.DataRoot, 30 * DiskPressureTestGiB, splitData: true, dataAvailable: available);
        try
        {
            var expected = FormattableString.Invariant(
                $"short by 123 bytes ({available} available, {releaseBytes} required, including the {releaseBytes} byte disk-pressure release threshold).");
            var message = await AssertDiskPressureRefusalAsync(fixture, plan, "The Silo data filesystem");
            StringAssert.Contains(message, expected, StringComparison.Ordinal);
        }
        finally
        {
            CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = previous;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task UpgradeDiskPressure_FailedRecoveryReportsCheckAndResumesAfterSpaceReturns(bool json)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        SeedStores(fixture.Paths);
        SeedCounters(fixture.Paths, captureSequence: 31, environmentRecordId: 4);
        var request = UpgradeRequest(fixture) with { Json = json };
        var lifecycle = new FakeLifecycleClient().WithRunningCapture(fixture.Paths);
        var diskPressure = true;
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity)
        {
            WaitForHealth = (timeout, token) => diskPressure ? WaitForFailedReadinessAsync(timeout!.Value, token) : Task.CompletedTask
        };

        var (exit, error) = await RunDiagnostic1491Async(request, RunAsync);
        Assert.AreEqual((int)InstallerExitCode.Failed, exit);
        var recovery = $"hvo-sky-install cameraagent upgrade --resume --instance-id {fixture.InstanceId:D}";
        var journal = (await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None))!;
        Assert.AreEqual(LifecycleOperationPhase.Restoring, journal.Phase);
        Assert.AreEqual(InstallationStatus.Running, journal.Status);
        Assert.IsTrue(journal.MutationStarted);
        Assert.IsNotNull(journal.StateSnapshotRestoredUtc);
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        Assert.AreEqual(0, lifecycle.ResumeCount);
        var output = error;
        if (json)
        {
            using var parsed = JsonDocument.Parse(error.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
            output = parsed.RootElement.GetProperty("message").GetString()!;
        }
        foreach (var message in new[] { output, journal.FailureMessage! })
        {
            StringAssert.Contains(message, "Candidate: CameraAgent health", StringComparison.Ordinal);
            StringAssert.Contains(message, "Exact rollback: CameraAgent health", StringComparison.Ordinal);
            Assert.AreEqual(2, message.Split("Unhealthy checks: disk-pressure.", StringSplitOptions.None).Length - 1);
            StringAssert.Contains(message, "free space or grow it", StringComparison.Ordinal);
            StringAssert.Contains(message, recovery, StringComparison.Ordinal);
        }

        diskPressure = false;
        // Healthy again, but there is still no room above the release threshold to take a new checkpoint.
        var previous = CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value;
        CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = new UpgradePressureHost(
            fixture.Manifest.Silo!.DataRoot, 11 * DiskPressureTestGiB + DiskPressureTestGiB / 2, splitData: false);
        try
        {
            var insufficient = await Assert.ThrowsExactlyAsync<InstallerException>(
                () => RunAsync(request with { Resume = true }, CancellationToken.None));
            StringAssert.Contains(insufficient.Message, "disk-pressure release threshold", StringComparison.Ordinal);
            StringAssert.Contains(insufficient.Message, recovery, StringComparison.Ordinal);
            AssertDiagnostic1476Safe(insufficient.Message);
            var stillRestoring = (await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None))!;
            Assert.AreEqual(journal.OperationId, stillRestoring.OperationId);
            Assert.AreEqual(LifecycleOperationPhase.Restoring, stillRestoring.Phase);
            Assert.AreEqual(journal.StateSnapshot, stillRestoring.StateSnapshot);
            Assert.AreEqual(journal.StateSnapshotRestoredUtc, stillRestoring.StateSnapshotRestoredUtc);
            Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
            Assert.AreEqual(0, lifecycle.ResumeCount);
        }
        finally
        {
            CameraAgentLifecycleManager.UpgradeStorageHostOverride.Value = previous;
        }

        var resumed = await RunAsync(request with { Resume = true }, CancellationToken.None);
        Assert.AreEqual("completed", resumed.Outcome);
        Assert.AreEqual(journal.OperationId, resumed.OperationId);
        Assert.AreEqual(CandidateImageId, fixture.Runner.ActiveImageId);
        Assert.AreEqual(1, lifecycle.ResumeCount);
        Assert.AreEqual(4, ReadCounter(fixture.Paths, EnvironmentStore, EnvironmentalSequence));

        Task<LifecycleResult> RunAsync(LifecycleRequest input, CancellationToken token) => CameraAgentLifecycleManager.ExecuteAsync(
            input, fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, token, error: TextWriter.Null);
    }

    private static async Task WaitForFailedReadinessAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var watchdog = TimeSpan.FromSeconds(10);
        var clock = new ManualTimerTimeProvider(watchdog);
        using var handler = new ScriptedHandler((request, _, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/health"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(DiskPressureReport) }
            : new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new OwnerBootstrapClient(new Uri("http://camera.invalid"), handler, protectedReadTimeout: null, timeProvider: clock);
        var wait = client.WaitForHealthAsync(ProductionCatalog.Get(HygV44.CatalogId), cancellationToken, timeout);
        var deadline = await clock.NextTimerAsync();
        await clock.NextTimerAsync();
        clock.Advance(deadline, timeout);
        await wait.WaitAsync(watchdog, cancellationToken);
    }

    private static async Task<string> AssertDiskPressureRefusalAsync(LifecycleFixture fixture, bool plan, string expected)
    {
        var request = UpgradeRequest(fixture) with { DryRun = plan };
        var operationDirectoryExisted = Directory.Exists(fixture.Paths.OperationsRoot);
        var lifecycle = new FakeLifecycleClient();
        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            request, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, CancellationToken.None, error: TextWriter.Null));

        Assert.IsTrue(failure.IsRefusal);
        StringAssert.Contains(failure.Message, expected, StringComparison.Ordinal);
        AssertDiagnostic1476Safe(failure.Message);
        Assert.AreEqual(operationDirectoryExisted, Directory.Exists(fixture.Paths.OperationsRoot));
        Assert.IsFalse(File.Exists(fixture.Paths.LifecycleStatePath));
        Assert.IsFalse(File.Exists(Path.Combine(fixture.Paths.OperationsRoot, "deployment.lock")));
        Assert.IsFalse(File.Exists(Path.Combine(fixture.Paths.InstanceRoot, ".deployment.lock")));
        Assert.AreEqual(0, fixture.Runner.ComposeUpCount);
        Assert.AreEqual(0, fixture.Runner.LoadCount);
        Assert.AreEqual(0, fixture.Runner.PullCount);
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        return failure.Message;
    }

    private sealed class UpgradePressureHost(
        string dataRoot, long stateAvailable, bool splitData, long dataAvailable = 30 * DiskPressureTestGiB) : IHostEnvironment
    {
        public HostFileSystemMeasurement MeasureFileSystem(string path)
            => splitData && path == dataRoot
                ? new(path, "data", dataAvailable, 100 * DiskPressureTestGiB)
                : new(Path.Combine(path, HostileDiagnostic1476Name), "state", stateAvailable, 100 * DiskPressureTestGiB);

        public string? ReadCgroupControllers() => null;
    }
}
