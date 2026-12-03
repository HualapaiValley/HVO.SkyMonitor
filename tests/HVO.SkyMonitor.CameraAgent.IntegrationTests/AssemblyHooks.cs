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

    private static CameraAgentIntegrationFixture? fixture;

    internal static bool HasSharedFixture => fixture is not null;

    internal static CameraAgentIntegrationFixture Fixture => fixture ?? throw new InvalidOperationException(
        $"The shared CameraAgent fixture is unavailable. {SustainedCadenceOptIn}=1 is reserved for isolated " +
        "SatelliteCadenceSustained1395 tests. Unset it to run tests that require the shared fixture.");

    [AssemblyInitialize]
    public static async Task AssemblyInitialize(TestContext context)
    {
        if (Environment.GetEnvironmentVariable(SustainedCadenceOptIn) == "1")
            return;

        fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync().ConfigureAwait(false);
    }

    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        try { fixture?.Dispose(); }
        finally { SiloInfrastructureFixture.ReleaseTemporaryRoots(); }
    }
}
