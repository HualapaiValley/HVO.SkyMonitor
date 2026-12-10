using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Storage;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Storage")]
public sealed class StorageRootIdentityTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void CanonicalPathsPreserveDirectoryCaseWhileKeysUsePlatformComparison()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MiXeD-Root"));
        var alias = Path.Combine(root, ".") + Path.DirectorySeparatorChar;
        Assert.AreEqual(root, StorageRootIdentity.CanonicalPath(alias));
        Assert.AreEqual(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root, StorageRootIdentity.Key(alias));
        var volumeRoot = Path.GetPathRoot(root)!;
        Assert.AreEqual(volumeRoot, StorageRootIdentity.CanonicalPath(volumeRoot));
    }

    [TestMethod]
    [DataRow("trailing")]
    [DataRow("dot")]
    [DataRow("parent")]
    [DataRow("relative")]
    [DataRow("repeated")]
    public void FenceEquivalentSpellingsShareEveryRootGateAndPressureEntry(string spelling)
    {
        var root = Path.Combine(Path.GetTempPath(), "root-identity", Guid.NewGuid().ToString("N"));
        var alias = Alias(root, spelling);
        Assert.AreSame(StorageLifecycleLock.ForRoot(root), StorageLifecycleLock.ForRoot(alias));
        Assert.AreSame(RawIngressLifecycleLock.ForRoot(root), RawIngressLifecycleLock.ForRoot(alias));
        var pressure = new StoragePressureState();
        var first = new StoragePressureSnapshot(alias, new(100, 20), false, 30, DateTimeOffset.UnixEpoch);
        pressure.Set(first);
        Assert.AreSame(first, pressure.Get(root));
        var latest = first with { StorageRoot = root, IsUnderPressure = true };
        pressure.Set(latest);
        Assert.AreSame(latest, pressure.Get(alias));
        Assert.HasCount(1, pressure.Snapshots);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SiloRetentionPublishesDiskPressureForTheMountHoldingAdmission(bool separateStateMount)
    {
        const long gib = SiloDiskBudget.GiB;
        var root = Directory.CreateTempSubdirectory("silo-pressure-");
        try
        {
            var token = TestContext.CancellationToken;
            var rawRoot = Path.Combine(root.FullName, "raw");
            var stateRoot = Path.Combine(rawRoot, ".silo");
            var dataRoot = separateStateMount ? Directory.CreateDirectory(Path.Combine(root.FullName, "data")).FullName : stateRoot;
            var capacity = new MountCapacity(dataRoot);
            var bucket = new SiloInfrastructureFixture.Bucket();
            var settings = new Dictionary<string, string?>(bucket.Configuration)
            {
                ["CameraAgent:RawIngressRoot"] = rawRoot,
                ["CameraAgent:Silo:DataRoot"] = dataRoot
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddCameraAgentInfrastructure(configuration);
            services.AddSingleton<IStorageCapacityProvider>(capacity);
            services.AddSingleton(provider =>
            {
                var installed = provider.GetRequiredService<SiloInstalledSettings>();
                return new SiloInstalledStorage(installed, provider.GetRequiredService<IOptions<CameraAgentHostOptions>>(),
                    provider.GetRequiredService<TimeProvider>(), faults: null, decorateReadStore: null,
                    new SiloInstalledStore(installed, bucket.Store, _ => ValueTask.FromResult(true)), payloadSpool: null, capacity: capacity);
            });

            using var provider = services.BuildServiceProvider();
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
            var worker = provider.GetRequiredService<SiloRetentionWorker>();
            var operations = provider.GetRequiredService<ICameraAgentSiloOperations>();
            var pressure = provider.GetRequiredService<StoragePressureState>();
            var check = new DiskPressureHealthCheck(pressure);
            Assert.AreEqual(HealthStatus.Degraded, (await check.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);

            await AssertPressureAsync(capacity.Silo, held: false).ConfigureAwait(false);
            Assert.AreEqual(separateStateMount ? capacity.State.AvailableBytes : (long?)null,
                operations.ReadStatus().Capacity?.StateAvailableBytes);

            var healthySilo = capacity.Silo;
            capacity.Silo = new(100 * gib, 14 * gib);
            Assert.IsTrue(operations.ReadStatus().Capacity?.PressureReclamationActive);
            Assert.AreEqual(HealthStatus.Healthy, (await check.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
            capacity.Silo = healthySilo;

            if (separateStateMount)
            {
                capacity.State = new(200 * gib, 10 * gib);
                Assert.Contains("disk-pressure", operations.ReadStatus().Alarms);
                Assert.AreEqual(HealthStatus.Unhealthy, (await check.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
                await AssertPressureAsync(capacity.State, held: true).ConfigureAwait(false);
                Assert.AreEqual(capacity.Silo.AvailableBytes, operations.ReadStatus().Capacity?.AvailableBytes);

                capacity.Silo = new(100 * gib, 11 * gib);
                await AssertPressureAsync(capacity.State, held: true).ConfigureAwait(false);

                capacity.Silo = new(100 * gib, 70 * gib);
                capacity.State = new(200 * gib, 11 * gib);
                await AssertPressureAsync(capacity.State, held: true).ConfigureAwait(false);

                capacity.State = new(200 * gib, 140 * gib);
                await AssertPressureAsync(capacity.Silo, held: false).ConfigureAwait(false);

                capacity.Silo = new(100 * gib, 8 * gib);
                capacity.State = new(200 * gib, 10 * gib);
                await AssertPressureAsync(capacity.Silo, held: true).ConfigureAwait(false);

                capacity.State = new(200 * gib, 8 * gib);
                await AssertPressureAsync(capacity.State, held: true).ConfigureAwait(false);

                capacity.Silo = new(100 * gib, 70 * gib);
                await AssertPressureAsync(capacity.State, held: true).ConfigureAwait(false);

                capacity.ProbeFails = true;
                await worker.RunAsync(token).ConfigureAwait(false);
                var failed = Assert.ContainsSingle(pressure.Snapshots);
                Assert.AreEqual("silo-capacity-unavailable", failed.ProbeFailure);
                Assert.AreEqual(default(StorageCapacity), failed.Capacity);
                var failedHealth = await check.CheckHealthAsync(new(), token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Unhealthy, failedHealth.Status);
                Assert.AreEqual("Silo physical capacity could not be measured.", failedHealth.Description);
                capacity.ProbeFails = false;
                capacity.State = new(200 * gib, 140 * gib);
            }

            capacity.Silo = new(100 * gib, 8 * gib);
            await AssertPressureAsync(capacity.Silo, held: true).ConfigureAwait(false);

            capacity.Silo = new(100 * gib, 11 * gib);
            await AssertPressureAsync(capacity.Silo, held: true).ConfigureAwait(false);

            capacity.Silo = new(100 * gib, 70 * gib);
            await AssertPressureAsync(capacity.Silo, held: false).ConfigureAwait(false);

            async Task AssertPressureAsync(StorageCapacity expectedCapacity, bool held)
            {
                await worker.RunAsync(token).ConfigureAwait(false);
                Assert.AreEqual(held, storage.DiskBudget.AdmissionRelease is not null);
                var snapshot = Assert.ContainsSingle(pressure.Snapshots);
                Assert.AreSame(snapshot, pressure.Get(Path.Combine(rawRoot, ".")));
                Assert.AreEqual(rawRoot, snapshot.StorageRoot);
                Assert.AreEqual(held, snapshot.IsUnderPressure);
                Assert.IsNull(snapshot.ProbeFailure);
                var health = await check.CheckHealthAsync(new(), token).ConfigureAwait(false);
                Assert.AreEqual(held ? HealthStatus.Unhealthy : HealthStatus.Healthy, health.Status);
                Assert.AreEqual(held
                    ? $"Silo is holding capture admission for disk pressure ({expectedCapacity.AvailablePercent:F2}% available)."
                    : "Silo has capacity for capture admission.", health.Description);
                Assert.AreEqual(expectedCapacity, snapshot.Capacity);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class MountCapacity(string dataRoot) : IStorageCapacityProvider
    {
        public StorageCapacity Silo { get; set; } = new(100 * SiloDiskBudget.GiB, 70 * SiloDiskBudget.GiB);
        public StorageCapacity State { get; set; } = new(200 * SiloDiskBudget.GiB, 140 * SiloDiskBudget.GiB);
        public bool ProbeFails { get; set; }

        public StorageCapacity GetCapacity(string storageRoot)
        {
            if (storageRoot == dataRoot) return Silo;
            if (ProbeFails) throw new IOException("Fixture State capacity is unavailable.");
            return State;
        }
    }

    [TestMethod]
    public void DistinctRootsKeepSeparateGatesAndPressureEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), "separate-roots", Guid.NewGuid().ToString("N"));
        var other = Path.Combine(root, "other");
        Assert.AreNotSame(StorageLifecycleLock.ForRoot(root), StorageLifecycleLock.ForRoot(other));
        Assert.AreNotSame(RawIngressLifecycleLock.ForRoot(root), RawIngressLifecycleLock.ForRoot(other));
        var state = new StoragePressureState();
        state.Set(new(root, new(100, 20), false, 30, DateTimeOffset.UnixEpoch));
        Assert.IsNull(state.Get(other));
        state.Set(new(other, new(100, 10), true, 1, DateTimeOffset.UnixEpoch));
        Assert.HasCount(2, state.Snapshots);
    }

    private static string Alias(string root, string spelling) => spelling switch
    {
        "trailing" => root + Path.DirectorySeparatorChar,
        "dot" => Path.Combine(root, ".") + Path.DirectorySeparatorChar,
        "parent" => Path.Combine(root, "child", ".."),
        "relative" => Path.GetRelativePath(Environment.CurrentDirectory, root),
        "repeated" => root + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar,
        _ => throw new ArgumentOutOfRangeException(nameof(spelling))
    };
}
