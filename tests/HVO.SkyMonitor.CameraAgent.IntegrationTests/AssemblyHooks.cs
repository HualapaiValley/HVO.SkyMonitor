using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

/// <summary>
/// Assembly-level bootstrapper for the standalone CameraAgent integration fixture.
/// </summary>
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[TestClass]
public sealed class AssemblyHooks
{
    internal const string SustainedCadenceOptIn = "HVO_RUN_SILO_SUSTAINED_CADENCE_1395";

    internal static CameraAgentIntegrationFixture Fixture { get; private set; } = null!;

    [AssemblyInitialize]
    public static async Task AssemblyInitialize(TestContext context)
    {
        if (Environment.GetEnvironmentVariable(SustainedCadenceOptIn) == "1")
            return;

        Fixture = new CameraAgentIntegrationFixture();
        await Fixture.InitializeAsync().ConfigureAwait(false);
    }

    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        try { Fixture?.Dispose(); }
        finally { SiloInfrastructureFixture.ReleaseTemporaryRoots(); }
    }
}
