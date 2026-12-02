using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Tests.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    [TestMethod]
    [DataRow(CaptureScheduleIntervalSource.WeeklyWindow, "morning")]
    [DataRow(CaptureScheduleIntervalSource.DateExceptionWindow, "morning")]
    [DataRow(CaptureScheduleIntervalSource.LegacyCompatibility, null)]
    [DataRow(CaptureScheduleIntervalSource.ForceOpenOverride, null)]
    public async Task CaptureConditionUsesOnlyNamedScheduleWindows(CaptureScheduleIntervalSource source, string? expectedWindow)
    {
        var root = CreateRoot();
        try
        {
            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System));
            var descriptor = CaptureConditionDescriptor(source);
            Assert.AreEqual(expectedWindow is null ? null : new SiloCaptureCondition(expectedWindow),
                await ingress.ReadCaptureConditionAsync(descriptor, CancellationToken.None).ConfigureAwait(false));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(true, true, false, "Day")]
    [DataRow(false, true, false, null)]
    [DataRow(true, false, false, null)]
    [DataRow(true, true, true, null)]
    public async Task CaptureConditionUsesVerifiedSolarFallbackOrKeepsOnlyWindow(
        bool hasLocationStore, bool hasEphemeris, bool resolveFails, string? expectedSky)
    {
        var root = CreateRoot();
        try
        {
            var descriptor = CaptureConditionDescriptor(CaptureScheduleIntervalSource.WeeklyWindow);
            var utc = new DateTimeOffset(2026, 6, 21, 12, 0, 0, TimeSpan.Zero);
            var location = DeploymentLocationSnapshot.Create("recorded", 1, "fixture", null, utc.AddDays(-1), null, 0, 0, 0, "UTC");
            descriptor = descriptor with
            {
                Location = location.ToProvenance(),
                Timing = descriptor.Timing with { ExposureStartedUtc = utc },
                CycleEvidence = null
            };
            var services = new ServiceCollection();
            var locations = new Mock<IDeploymentLocationStore>(MockBehavior.Strict);
            var resolve = locations.Setup(store => store.Resolve(location.ToProvenance(), utc));
            if (resolveFails) resolve.Throws(new KeyNotFoundException());
            else resolve.Returns(location);
            if (hasLocationStore) services.AddSingleton(locations.Object);
            if (hasEphemeris) services.AddSingleton<IPlanetEphemeris, AstronomyEnginePlanetEphemeris>();
            using var provider = services.BuildServiceProvider();
            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System), storagePolicyServices: provider);

            Assert.AreEqual(new SiloCaptureCondition("morning", expectedSky),
                await ingress.ReadCaptureConditionAsync(descriptor, CancellationToken.None).ConfigureAwait(false));
            locations.Verify(store => store.Resolve(location.ToProvenance(), utc),
                hasLocationStore && hasEphemeris ? Times.Once() : Times.Never());
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(6, 30, 10.0, -12.0, "Twilight")]
    [DataRow(5, 30, 0.0, -5.0, "Night")]
    public async Task CaptureConditionUsesConfiguredSolarRegimeBounds(
        int hour, int minute, double dayAltitude, double nightAltitude, string expectedSky)
    {
        var root = CreateRoot();
        try
        {
            var utc = new DateTimeOffset(2026, 6, 21, hour, minute, 0, TimeSpan.Zero);
            var location = DeploymentLocationSnapshot.Create("recorded", 1, "fixture", null, utc.AddDays(-1), null, 0, 0, 0, "UTC");
            var descriptor = CaptureConditionDescriptor(CaptureScheduleIntervalSource.WeeklyWindow);
            descriptor = descriptor with
            {
                Location = location.ToProvenance(),
                Timing = descriptor.Timing with { ExposureStartedUtc = utc },
                CenteredAcquisition = null,
                CycleEvidence = null
            };
            var locations = new Mock<IDeploymentLocationStore>(MockBehavior.Strict);
            locations.Setup(store => store.Resolve(location.ToProvenance(), utc)).Returns(location);
            var configuration = CreateConfiguration();
            var accessor = new CameraAgentConfigurationAccessor();
            accessor.SetConfiguration(configuration with
            {
                Rig = configuration.Rig with
                {
                    ControlPolicy = new CameraControlPolicy
                    {
                        SolarRegimes = new CaptureSolarRegimePolicy
                        {
                            DayAltitudeThresholdDegrees = dayAltitude,
                            NightAltitudeThresholdDegrees = nightAltitude
                        }
                    }
                }
            });
            using var provider = new ServiceCollection()
                .AddSingleton(locations.Object)
                .AddSingleton<IPlanetEphemeris, AstronomyEnginePlanetEphemeris>()
                .AddSingleton<ICameraAgentConfigurationAccessor>(accessor)
                .BuildServiceProvider();
            using var ingress = CreateIngress(root, new RawIngressState(TimeProvider.System), storagePolicyServices: provider);

            Assert.AreEqual(new SiloCaptureCondition(SkyCondition: expectedSky),
                await ingress.ReadCaptureConditionAsync(descriptor, CancellationToken.None).ConfigureAwait(false));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    public async Task CaptureConditionPrefersActiveSolarRegimeBoundsAndSkipsUnconfiguredAccessor()
    {
        var root = CreateRoot();
        try
        {
            var token = TestContext.CancellationToken;
            var utc = new DateTimeOffset(2026, 6, 21, 6, 30, 0, TimeSpan.Zero);
            var location = DeploymentLocationSnapshot.Create("recorded", 1, "fixture", null, utc.AddDays(-1), null, 0, 0, 0, "UTC");
            var descriptor = CaptureConditionDescriptor(CaptureScheduleIntervalSource.WeeklyWindow);
            descriptor = descriptor with
            {
                Location = location.ToProvenance(),
                Timing = descriptor.Timing with { ExposureStartedUtc = utc },
                CycleEvidence = null
            };
            var schedule = new CaptureScheduleDefinition("capture-schedule-v1",
                [new("default", TimeSpan.FromSeconds(1), 1, TimeSpan.FromSeconds(2))],
                [new("morning", utc.DayOfWeek, new(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(6, 0)),
                    new(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(8, 0)), "default")]);
            var configuration = CreateConfiguration();
            var startupControl = new CameraControlPolicy
            {
                ExposureControl = AutomaticControlOwnership.Disabled,
                GainControl = AutomaticControlOwnership.Disabled,
                SolarRegimes = new() { DayAltitudeThresholdDegrees = 10, NightAltitudeThresholdDegrees = 0 }
            };
            var startup = configuration with
            {
                DeploymentLocation = location,
                Schedule = schedule,
                Rig = configuration.Rig with { ControlPolicy = startupControl }
            };
            var locations = new Mock<IDeploymentLocationStore>(MockBehavior.Strict);
            locations.Setup(store => store.Resolve(location.ToProvenance(), utc)).Returns(location);
            var accessor = new Mock<ICameraAgentConfigurationAccessor>(MockBehavior.Strict);
            accessor.SetupGet(service => service.IsConfigured).Returns(false);
            var host = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["CameraAgent:RawIngressRoot"] = root }).Build();
            using var provider = new ServiceCollection().AddLogging().AddSiloTestInfrastructure(host)
                .AddSingleton<TimeProvider>(new ExposureTestTimeProvider(utc))
                .AddSingleton(locations.Object)
                .AddSingleton(accessor.Object)
                .AddSingleton(Mock.Of<ICameraModuleConfigurationValidator>())
                .BuildServiceProvider();
            var ingress = provider.GetRequiredService<RawCaptureIngress>();
            var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();

            Assert.AreEqual(new SiloCaptureCondition("morning", "Day"),
                await ingress.ReadCaptureConditionAsync(descriptor, token).ConfigureAwait(false));
            accessor.Verify(service => service.WaitForConfigurationAsync(It.IsAny<CancellationToken>()), Times.Never());

            accessor.SetupGet(service => service.IsConfigured).Returns(true);
            accessor.Setup(service => service.WaitForConfigurationAsync(token)).ReturnsAsync(startup);
            Assert.AreEqual(new SiloCaptureCondition("morning", "Twilight"),
                await ingress.ReadCaptureConditionAsync(descriptor, token).ConfigureAwait(false));

            var activeControl = startupControl with
            {
                SolarRegimes = new() { DayAltitudeThresholdDegrees = 20, NightAltitudeThresholdDegrees = 10 }
            };
            var replacement = startup with { Rig = startup.Rig with { ControlPolicy = activeControl } };
            await runtime.InitializeAsync(startup, token).ConfigureAwait(false);
            var current = await provider.GetRequiredService<SqliteCaptureScheduleStore>().GetSnapshotAsync(token).ConfigureAwait(false);
            var staged = await runtime.StageAsync(LocalCaptureProfileDefinition.CreateV2(replacement, schedule),
                "stage-twilight-profile", current.Version, "owner", null, token).ConfigureAwait(false);
            await runtime.ActivateAsync(staged.PendingRevision!.RevisionId, "activate-twilight-profile", staged.Version,
                "owner", null, token).ConfigureAwait(false);

            Assert.AreEqual(new SiloCaptureCondition("morning", "Night"),
                await ingress.ReadCaptureConditionAsync(descriptor, token).ConfigureAwait(false));
            accessor.Verify(service => service.WaitForConfigurationAsync(It.IsAny<CancellationToken>()), Times.Once());
        }
        finally { DeleteRoot(root); }
    }

    private static ReconstructionDescriptor CaptureConditionDescriptor(CaptureScheduleIntervalSource source)
    {
        var descriptor = ReconstructableCaptureContractTests.CreateManifest(CameraPixelFormat.Mono8, 2, 2, 2, [1, 2, 3, 4]).Descriptor;
        var utc = descriptor.Timing.ExposureStartedUtc;
        var hash = new string('a', 64);
        var admission = new CaptureScheduleAdmissionEvidence(CaptureScheduleAdmissionEvidence.CurrentSchemaVersion,
            "revision", hash, hash, "setpoint", CaptureScheduleAdmissionReason.WeeklyWindow, source,
            utc, utc.AddHours(-1), utc.AddHours(1), "morning", "v1", hash, hash, "recorded", 1);
        return descriptor with
        {
            CenteredAcquisition = new(CaptureCadenceMode.MinimumStartInterval, TimeSpan.FromSeconds(1), utc,
                TimeSpan.Zero, null, false, null, admission)
        };
    }
}
