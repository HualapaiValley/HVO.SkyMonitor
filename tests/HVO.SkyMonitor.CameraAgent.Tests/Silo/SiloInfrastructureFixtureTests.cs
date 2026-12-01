using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloInfrastructureFixtureTests
{
    [TestMethod]
    public async Task ParallelRegistrationPreservesBucketBeforeDirectoryCreationAndOnReopen()
    {
        var parent = Directory.CreateTempSubdirectory("hvo-silo-fixture-");
        try
        {
            var root = Path.Combine(parent.FullName, "original");
            var otherRoot = Path.Combine(parent.FullName, "concurrent");
            var bucket = SiloInfrastructureFixture.GetOrCreateBucket(root);
            var instanceId = bucket.Instance;
            Assert.IsFalse(Directory.Exists(root));

            var otherBucket = await Task.Factory.StartNew(() => SiloInfrastructureFixture.GetOrCreateBucket(otherRoot),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            Assert.AreNotEqual(instanceId, otherBucket.Instance);
            Assert.IsFalse(Directory.Exists(root));

            Directory.CreateDirectory(root);
            var reopened = SiloInfrastructureFixture.GetOrCreateBucket(root);
            Assert.AreSame(bucket, reopened);
            Assert.AreEqual(instanceId, reopened.Instance);
            Assert.AreSame(bucket, SiloInfrastructureFixture.GetOrCreateBucket(root + Path.DirectorySeparatorChar));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task ParallelRegistrationPreservesUnopenedProductStoreAcrossRootAliases()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hvo-silo-fixture-{Guid.NewGuid():N}");
        var provider = SiloInfrastructureFixture.ProductStore(root);

        _ = await Task.Run(() => SiloInfrastructureFixture.ProductStore(root + "-other")).ConfigureAwait(false);

        Assert.IsFalse(Directory.Exists(root));
        Assert.AreSame(provider, SiloInfrastructureFixture.ProductStore(root + Path.DirectorySeparatorChar));
    }

    [TestMethod]
    public void BucketRegisterInstalledStorageDecouplesHostDiskWhileHonoringCustomCapacityProvider()
    {
        var parent = Directory.CreateTempSubdirectory("hvo-silo-capacity-");
        try
        {
            var defaultRoot = Path.Combine(parent.FullName, "default");
            var bucket = new SiloInfrastructureFixture.Bucket();
            var defaultOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CameraAgent:RawIngressRoot"] = defaultRoot
            };
            bucket.Configure(defaultOverrides);
            var defaultConfig = new ConfigurationBuilder().AddInMemoryCollection(defaultOverrides).Build();
            var defaultServices = new ServiceCollection();
            defaultServices.AddLogging();
            defaultServices.AddCameraAgentInfrastructure(defaultConfig);
            bucket.RegisterInstalledStorage(defaultServices);

            using (var provider = defaultServices.BuildServiceProvider())
            {
                var storage = provider.GetRequiredService<SiloInstalledStorage>();
                var observed = storage.DiskBudget.Observe();
                Assert.IsNotNull(observed);
                Assert.AreEqual(100 * SiloDiskBudget.GiB, observed.Value.TotalBytes);
                Assert.AreEqual(80 * SiloDiskBudget.GiB, observed.Value.AvailableBytes);
                using var reservation = storage.DiskBudget.TryReserve(SiloSpacePurpose.Capture, 4096);
                Assert.IsNotNull(reservation);
                Assert.IsNull(storage.DiskBudget.AdmissionRelease);
            }

            var pressuredRoot = Path.Combine(parent.FullName, "pressured");
            var pressuredOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CameraAgent:RawIngressRoot"] = pressuredRoot
            };
            bucket.Configure(pressuredOverrides);
            var pressuredConfig = new ConfigurationBuilder().AddInMemoryCollection(pressuredOverrides).Build();
            var pressuredServices = new ServiceCollection();
            pressuredServices.AddLogging();
            pressuredServices.AddCameraAgentInfrastructure(pressuredConfig);
            pressuredServices.AddSingleton<IStorageCapacityProvider>(new TightCapacityProvider());
            bucket.RegisterInstalledStorage(pressuredServices);

            using (var provider = pressuredServices.BuildServiceProvider())
            {
                var storage = provider.GetRequiredService<SiloInstalledStorage>();
                Assert.IsNull(storage.DiskBudget.TryReserve(SiloSpacePurpose.Capture, 4096));
                Assert.IsNotNull(storage.DiskBudget.AdmissionRelease);
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void AddSiloTestInfrastructureUsesRegisteredRawIngressCapacityForSiloAdmission()
    {
        var root = Directory.CreateTempSubdirectory("hvo-silo-capacity-");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CameraAgent:RawIngressRoot"] = root.FullName
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            var capacity = new TightCapacityProvider();
            services.AddSingleton<IStorageCapacityProvider>(capacity);
            services.AddSiloTestInfrastructure(configuration);

            using var provider = services.BuildServiceProvider();
            Assert.AreSame(capacity, provider.GetRequiredService<IStorageCapacityProvider>());
            var budget = provider.GetRequiredService<ISiloDiskBudget>();
            Assert.IsNull(budget.TryReserve(SiloSpacePurpose.Capture, 4096));
            Assert.IsNotNull(budget.AdmissionRelease);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class TightCapacityProvider : IStorageCapacityProvider
    {
        public StorageCapacity GetCapacity(string storageRoot) => new(100 * SiloDiskBudget.GiB, 5 * SiloDiskBudget.GiB);
    }
}
