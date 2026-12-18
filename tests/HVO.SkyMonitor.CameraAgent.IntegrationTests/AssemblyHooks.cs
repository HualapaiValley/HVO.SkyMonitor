using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

/// <summary>
/// Assembly-level owner of the shared standalone CameraAgent integration fixture.
/// </summary>
/// <remarks>
/// The shared host starts on first use rather than at assembly initialization, with its ordinary defaults. A run that
/// selects only tests that boot their own isolated hosts, such as the offline Keycloak matrix, therefore starts no
/// shared host and none of its default background services.
/// </remarks>
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[TestClass]
public sealed class AssemblyHooks
{
    internal const string SustainedCadenceOptIn = "HVO_RUN_SILO_SUSTAINED_CADENCE_1395";
    internal const string CombinedCadenceOptIn = "HVO_RUN_SILO_COMBINED_CADENCE_1395";

    private static readonly Lazy<CameraAgentIntegrationFixture> fixture =
        new(CreateSharedFixture, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Whether this test process provides the shared fixture; dedicated cadence processes do not.</summary>
    internal static bool HasSharedFixture => !IsDedicatedCadenceProcess;

    internal static CameraAgentIntegrationFixture Fixture => IsDedicatedCadenceProcess
        ? throw new InvalidOperationException(
            $"The shared CameraAgent fixture is unavailable. {SustainedCadenceOptIn}=1 and {CombinedCadenceOptIn}=1 are reserved for isolated " +
            "Manual cadence tests. Unset them to run tests that require the shared fixture.")
        : fixture.Value;

    private static bool IsDedicatedCadenceProcess =>
        Environment.GetEnvironmentVariable(SustainedCadenceOptIn) == "1" ||
        Environment.GetEnvironmentVariable(CombinedCadenceOptIn) == "1";

    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        try
        {
            if (fixture.IsValueCreated)
                fixture.Value.Dispose();
        }
        finally { SiloInfrastructureFixture.ReleaseTemporaryRoots(); }
    }

    private static CameraAgentIntegrationFixture CreateSharedFixture()
    {
        var created = new CameraAgentIntegrationFixture();
        try
        {
            // Start off any caller's synchronization context; initialization failure is cached and rethrown on every
            // later access, matching the former assembly-initialization failure.
            Task.Run(() => created.InitializeAsync()).GetAwaiter().GetResult();
            return created;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }
}
