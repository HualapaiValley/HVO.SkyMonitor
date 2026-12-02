using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloInMemoryDiskBudgetTests
{
    [TestMethod]
    public void DefaultInfrastructureReportsFixedInMemoryCapacity()
    {
        const long bytesPerGiB = 1024L * 1024 * 1024;
        using var configuration = new ConfigurationManager();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSiloTestInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();

        var observed = provider.GetRequiredService<SiloInstalledStorage>().DiskBudget.Observe();

        Assert.IsNotNull(observed);
        Assert.AreEqual((100 * bytesPerGiB, 80 * bytesPerGiB), (observed.Value.TotalBytes, observed.Value.AvailableBytes));
    }
}
