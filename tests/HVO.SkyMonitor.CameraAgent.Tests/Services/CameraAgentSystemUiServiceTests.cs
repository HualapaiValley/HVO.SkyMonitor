using System.Security.Claims;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Identity;
using HVO.SkyMonitor.CameraAgent.Common.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.TimeSync;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.TimeSync;
using HVO.SkyMonitor.Catalog.Sqlite;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Services;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Services")]
public sealed partial class CameraAgentSystemUiServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task Health_ExposesTheRegisteredStackActionInProcessingChecks()
    {
        const string notice = "Review and apply the pending file draft to use the installed catalog.";
        using var fixture = new Fixture();
        fixture.Report(
            ("registered-stack", new HealthReportEntry(HealthStatus.Degraded, notice, TimeSpan.Zero, null, null)),
            ("capture-processing", new HealthReportEntry(HealthStatus.Unhealthy, "Unprojected details", TimeSpan.Zero, null, null)));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;
        var check = Check(view, "registered-stack");
        Assert.AreEqual(SystemCheckState.Degraded, check.State);
        Assert.AreEqual("Processing", check.Scope);
        Assert.AreEqual("Registered stack", check.Label);
        Assert.AreEqual(notice, check.Detail);
        Assert.IsNull(Check(view, "capture-processing").Detail);
    }

    [TestMethod]
    public async Task Health_IdentifiesCatalogRecoveryRevisionInSignedInProcessingChecks()
    {
        const string notice = "In Revision history, choose Review rollback for the revision that pins the installed catalog.";
        using var fixture = new Fixture();
        fixture.Report(("registered-stack", new HealthReportEntry(HealthStatus.Degraded, notice, TimeSpan.Zero, null,
            new Dictionary<string, object> { ["CatalogHistoryRevisionNumber"] = 12L })));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;
        Assert.AreEqual($"{notice} The matching row is revision 12.", Check(view, "registered-stack").Detail);
    }

    [TestMethod]
    public async Task Health_ReportsTheClockCheckUnderAcquisitionAndTheDriftAsAgentMinusNetwork()
    {
        var monitor = new Mock<IClockSyncMonitor>();
        monitor.SetupGet(value => value.Settings).Returns(TimeSyncSettings.Default);
        // The server's clock is 12 ms ahead of this agent's, so this agent drifts 12 ms behind.
        var snapshot = ClockAssessmentTests.Snapshot(TimeSpan.FromMilliseconds(12));
        monitor.SetupGet(value => value.Latest).Returns(snapshot);
        using var fixture = new Fixture(clockMonitor: monitor.Object);
        fixture.Report(("clock", Entry(HealthStatus.Healthy)));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        var check = Check(view, "clock");
        Assert.AreEqual("Clock", check.Label);
        Assert.AreEqual("Acquisition", check.Scope);
        Assert.AreEqual("/operations/control", check.Href);
        Assert.AreEqual(new SystemClockFact(ClockSyncStatus.InTolerance, TimeSpan.FromMilliseconds(-12), snapshot.MeasuredUtc), view.Clock);
    }

    [TestMethod]
    public async Task Health_ClockFact_HasNoDriftWhenCheckingIsOffOrNothingWasMeasured()
    {
        var monitor = new Mock<IClockSyncMonitor>();
        monitor.SetupGet(value => value.Settings).Returns(TimeSyncSettings.Default with { Enabled = false });
        monitor.SetupGet(value => value.Latest).Returns(ClockAssessmentTests.Snapshot(TimeSpan.FromMilliseconds(12)));
        using var fixture = new Fixture(clockMonitor: monitor.Object);
        fixture.Report(("self", Entry(HealthStatus.Healthy)));

        var disabled = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;
        monitor.SetupGet(value => value.Settings).Returns(TimeSyncSettings.Default);
        monitor.SetupGet(value => value.Latest).Returns((ClockSyncSnapshot?)null);
        var notMeasured = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        Assert.AreEqual(new SystemClockFact(ClockSyncStatus.Disabled, null, null), disabled.Clock);
        Assert.AreEqual(new SystemClockFact(ClockSyncStatus.NotMeasured, null, null), notMeasured.Clock);
    }

    [TestMethod]
    public async Task Health_WithoutAClockMonitor_HasNoClockFact()
    {
        using var fixture = new Fixture();
        fixture.Report(("self", Entry(HealthStatus.Healthy)));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        Assert.IsNull(view.Clock);
    }

    [TestMethod]
    public async Task Health_PresentsOrbitalElementsAsALocalCatalogCheckThatCanBeSwitchedOff()
    {
        using var fixture = new Fixture();
        fixture.Report(
            ("orbital-elements", Entry(HealthStatus.Healthy, availability: "Disabled")),
            ("catalog", Entry(HealthStatus.Degraded)));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        var check = Check(view, "orbital-elements");
        Assert.AreEqual("Orbital elements", check.Label);
        Assert.AreEqual("Local", check.Scope);
        Assert.AreEqual("/operations/software", check.Href);
        Assert.AreEqual(SystemCheckState.Disabled, check.State);
        Assert.AreEqual(Check(view, "catalog").Href, check.Href, "Both catalogs are reported on the software page.");

        fixture.Report(("orbital-elements", Entry(HealthStatus.Degraded)));
        var degraded = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        Assert.AreEqual(SystemCheckState.Degraded, Check(degraded, "orbital-elements").State);
    }

    [TestMethod]
    public async Task Health_PresentsSpaceWeatherAsALocalCheckThatCanBeSwitchedOff()
    {
        using var fixture = new Fixture();
        fixture.Report(("space-weather", Entry(HealthStatus.Healthy, availability: "Disabled")));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        var check = Check(view, "space-weather");
        Assert.AreEqual("Space weather", check.Label);
        Assert.AreEqual("Local", check.Scope);
        Assert.AreEqual("/operations/space-weather", check.Href);
        Assert.AreEqual(SystemCheckState.Disabled, check.State);

        fixture.Report(("space-weather", Entry(HealthStatus.Degraded)));
        var degraded = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        Assert.AreEqual(SystemCheckState.Degraded, Check(degraded, "space-weather").State);
    }

    [TestMethod]
    [DataRow("disabled", "Disabled")]
    [DataRow("reachable", "Healthy")]
    [DataRow("pending", "Degraded")]
    [DataRow("failed", "Degraded")]
    public async Task Health_LinksSiloChecksToStorageAndProjectsArchiveAvailability(string archiveState, string expected)
    {
        var archive = new Mock<ICameraAgentSiloArchive>();
        archive.SetupGet(value => value.Status).Returns(new CameraAgentSiloArchiveStatus(archiveState, null));
        var health = await new SiloArchiveHealthCheck(archive.Object).CheckHealthAsync(new()).ConfigureAwait(false);
        using var fixture = new Fixture();
        fixture.Report(("silo-storage", Entry(HealthStatus.Healthy)),
            ("silo-archive", new HealthReportEntry(health.Status, health.Description, TimeSpan.Zero, health.Exception, health.Data)));

        var view = (await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false)).Value!;

        Assert.AreEqual("Silo storage", Check(view, "silo-storage").Label);
        Assert.AreEqual("Silo archive", Check(view, "silo-archive").Label);
        Assert.AreEqual(expected, Check(view, "silo-archive").State.ToString());
        foreach (var name in new[] { "silo-storage", "silo-archive" })
        {
            Assert.AreEqual("Local", Check(view, name).Scope);
            Assert.AreEqual("/operations/storage", Check(view, name).Href);
        }
    }

    [TestMethod]
    public async Task Health_WithOnlySwitchedOffChecks_IsHealthy()
    {
        using var fixture = new Fixture();
        fixture.Report(("environmental-acquisition", Entry(HealthStatus.Unhealthy, availability: "Disabled")));

        var result = await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(SystemCheckState.Healthy, result.Value!.Overall);
    }

    [TestMethod]
    public async Task Health_WhenTheChecksTimeOut_SaysSoWithoutFailingTheCaller()
    {
        using var fixture = new Fixture();
        fixture.Health.Setup(value => value.CheckHealthAsync(
                It.IsAny<Func<HealthCheckRegistration, bool>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unavailable, result.Kind);
        Assert.AreEqual("The health checks did not finish within 15 seconds.", result.Message);
    }

    [TestMethod]
    public async Task Health_WhenTheCallerCancels_Throws()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        fixture.Health.Setup(value => value.CheckHealthAsync(
                It.IsAny<Func<HealthCheckRegistration, bool>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await fixture.Service.GetHealthAsync(cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task Health_WhenAChecksThrows_ReturnsAFixedMessage()
    {
        using var fixture = new Fixture();
        fixture.Health.Setup(value => value.CheckHealthAsync(
                It.IsAny<Func<HealthCheckRegistration, bool>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("/var/lib/hvo/private/identity.db is locked"));

        var result = await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unavailable, result.Kind);
        Assert.AreEqual("The health checks could not be run.", result.Message);
    }

    [TestMethod]
    public async Task Software_ReportsTheSelectedCatalogWithoutItsPaths()
    {
        using var fixture = new Fixture();

        var result = await fixture.Service.GetSoftwareAsync(CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(result.IsSuccess);
        var view = result.Value!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(view.Version));
        Assert.IsFalse(string.IsNullOrWhiteSpace(view.Runtime));
        Assert.AreEqual(
            new SystemCatalogView("hyg-v44-production", "4.4", "Fixture", "2026.09.1", 2, "3", "4",
                118_218, 52_428_800, new string('a', 64)),
            view.Catalog);
    }

    [TestMethod]
    public async Task EveryRead_IsRefusedWithoutOperationsRead()
    {
        using var fixture = new Fixture(authorized: false);

        var health = await fixture.Service.GetHealthAsync(CancellationToken.None).ConfigureAwait(false);
        var software = await fixture.Service.GetSoftwareAsync(CancellationToken.None).ConfigureAwait(false);
        var receipts = await fixture.Service.GetControlReceiptsAsync(5, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unauthorized, health.Kind);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, software.Kind);
        Assert.AreEqual(OperatorUiResultKind.Unauthorized, receipts.Kind);
        fixture.Health.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Receipts_MergeCaptureCommandsAndOverridesNewestFirst()
    {
        using var fixture = new Fixture();
        var schedule = await fixture.InitializeStoresAsync().ConfigureAwait(false);
        var coordinator = fixture.Coordinator;

        fixture.Clock.Now = Start.AddMinutes(1);
        var paused = await coordinator.PauseAsync("pause-1", 0, "owner-1", "Dome maintenance", CancellationToken.None)
            .ConfigureAwait(false);
        fixture.Clock.Now = Start.AddMinutes(2);
        var closed = new CaptureScheduleOverride("closed", schedule.ActiveRevision.RevisionId,
            schedule.ActiveRevision.ScheduleSha256, CaptureScheduleOverrideMode.ForceClosed,
            Start.AddMinutes(2), Start.AddMinutes(30));
        _ = await fixture.Schedule.AddOverrideAsync(closed, "add-closed", schedule.Version, "owner-1", "Rain",
            CancellationToken.None).ConfigureAwait(false);
        fixture.Clock.Now = Start.AddMinutes(3);
        _ = await coordinator.ResumeAsync("resume-1", paused.Version, "installer-lifecycle:upgrade", null,
            CancellationToken.None).ConfigureAwait(false);
        fixture.Clock.Now = Start.AddMinutes(4);
        _ = await coordinator.ResumeAsync("resume-2", null, "owner-1", null, CancellationToken.None).ConfigureAwait(false);

        var result = await fixture.Service.GetControlReceiptsAsync(
            CameraAgentSystemUiService.MaxReceipts, CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(result.IsSuccess);
        var receipts = result.Value!;
        SystemControlReceiptKind[] expectedKinds =
        [
            SystemControlReceiptKind.ResumeCapture,
            SystemControlReceiptKind.ResumeCapture,
            SystemControlReceiptKind.OverrideCreated,
            SystemControlReceiptKind.PauseCapture,
        ];
        CollectionAssert.AreEqual(expectedKinds, receipts.Select(static receipt => receipt.Kind).ToArray());
        Assert.AreEqual(new SystemControlReceipt(Start.AddMinutes(4), SystemControlReceiptKind.ResumeCapture,
            SystemControlActor.LocalOwner, null, SystemControlOutcome.NoChange, null, null, null), receipts[0]);
        Assert.AreEqual(SystemControlActor.Installer, receipts[1].Actor);
        Assert.AreEqual(SystemControlOutcome.Applied, receipts[1].Outcome);
        Assert.AreEqual(new SystemControlReceipt(Start.AddMinutes(2), SystemControlReceiptKind.OverrideCreated,
            SystemControlActor.LocalOwner, "Rain", SystemControlOutcome.Applied, CaptureScheduleOverrideMode.ForceClosed,
            closed.StartUtc, closed.EndUtc), receipts[2]);
        Assert.AreEqual("Dome maintenance", receipts[3].Reason);
        Assert.AreEqual(Start.AddMinutes(1), receipts[3].OccurredUtc);

        var two = await fixture.Service.GetControlReceiptsAsync(2, CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.AreEqual(expectedKinds[..2], two.Value!.Select(static receipt => receipt.Kind).ToArray());
        var none = await fixture.Service.GetControlReceiptsAsync(0, CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(1, none.Value!);
        var many = await fixture.Service.GetControlReceiptsAsync(500, CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(4, many.Value!);
    }

    [TestMethod]
    public async Task Receipts_WhenTheStoresCannotBeRead_ReturnAFixedMessage()
    {
        using var fixture = new Fixture();
        fixture.Ingress.Setup(value => value.InitializeAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromException(new IOException("/var/lib/hvo/private/raw-ingress.db is locked")));

        var result = await fixture.Service.GetControlReceiptsAsync(5, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(OperatorUiResultKind.Unavailable, result.Kind);
        Assert.AreEqual("Control receipts could not be read.", result.Message);
    }

    [TestMethod]
    [DataRow("installer-lifecycle:upgrade", "Installer")]
    [DataRow("installer-lifecycle:", "Installer")]
    [DataRow("system", "System")]
    [DataRow("System", "LocalOwner")]
    [DataRow("5f0c2a9e-owner", "LocalOwner")]
    public void MapActor_NamesOnlyFixedActors(string actor, string expected)
        => Assert.AreEqual(expected, CameraAgentSystemUiService.MapActor(actor).ToString());

    [TestMethod]
    [DataRow(null, "unknown", null)]
    [DataRow(" ", "unknown", null)]
    [DataRow("1.4.2", "1.4.2", null)]
    [DataRow("1.4.2+abc123", "1.4.2", "abc123")]
    [DataRow("1.4.2+0123456789abcdef0123", "1.4.2", "0123456789ab")]
    [DataRow("0.0.0-dev+unknown", "0.0.0-dev", "unknown")]
    public void SplitVersion_SeparatesAndShortensTheRevision(string? informational, string version, string? revision)
        => Assert.AreEqual((version, revision), CameraAgentSystemUiService.SplitVersion(informational));

    private static SystemHealthCheck Check(SystemHealthView view, string name)
        => view.Checks.Single(check => check.Name == name);

    private static HealthReportEntry Entry(HealthStatus status, string? availability = null)
        => new(
            status,
            "/var/lib/hvo/private must never be shown",
            TimeSpan.FromMilliseconds(7),
            null,
            availability is null
                ? new Dictionary<string, object>()
                : new Dictionary<string, object> { ["Availability"] = availability });

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "hvo-system-ui", Guid.NewGuid().ToString("N"));
        private readonly CaptureControlTelemetry _telemetry = new();
        internal string Root => _root;

        internal Mock<IRawCaptureIngress> Ingress { get; } = new();

        internal Fixture(bool centralEnabled = true, bool authorized = true, IClockSyncMonitor? clockMonitor = null, bool lifecycle = false, bool canMutate = true)
        {
            Directory.CreateDirectory(_root);
            var options = Options.Create(new CameraAgentHostOptions
            {
                RawIngressRoot = _root,
                RawIngressSqliteBusyTimeoutSeconds = 1
            });
            var ingress = Ingress;
            ingress.Setup(value => value.InitializeAsync(It.IsAny<CancellationToken>()))
                .Returns((CancellationToken token) => new ValueTask(new SqliteRawCaptureJournal(
                    Path.Combine(_root, "journal", "raw-ingress.db"), 1).InitializeAsync(token)));
            Controls = lifecycle ? new CameraAgentControlStore(options, Clock) : null;
            Coordinator = new CaptureAdmissionCoordinator(ingress.Object, options, Clock, _telemetry, lifecycleControls: Controls);
            Schedule = new SqliteCaptureScheduleStore(ingress.Object, options, Clock);
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner"),
                new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)], IdentityConstants.ApplicationScheme));
            var authentication = new Mock<AuthenticationStateProvider>();
            authentication.Setup(value => value.GetAuthenticationStateAsync())
                .ReturnsAsync(new AuthenticationState(principal));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(value => value.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsReadV1))
                .ReturnsAsync(authorized ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            authorization.Setup(value => value.AuthorizeAsync(principal, null, CameraAgentAuthorizationPolicyNames.OperationsMutateV1))
                .ReturnsAsync(authorized && canMutate ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            Service = new CameraAgentSystemUiService(
                authentication.Object,
                authorization.Object,
                Health.Object,
                Coordinator,
                Schedule,
                new CatalogSnapshotResult("2026.09.1", CatalogSnapshotPackageKind.Fixture, 2, "hyg-v44-production", "4.4",
                    "3", "4", "/opt/hvo/catalog/manifest.json", "/opt/hvo/catalog/catalog.db",
                    new string('a', 64), 52_428_800, 118_218, null!),
                Clock,
                NullLogger<CameraAgentSystemUiService>.Instance,
                clockMonitor, Controls);
        }

        internal SettableTimeProvider Clock { get; } = new(Start);

        internal Mock<HealthCheckService> Health { get; } = new(MockBehavior.Strict);

        internal CaptureAdmissionCoordinator Coordinator { get; }

        internal SqliteCaptureScheduleStore Schedule { get; }

        internal CameraAgentControlStore? Controls { get; }

        internal CameraAgentSystemUiService Service { get; }

        internal void Report(params (string Name, HealthReportEntry Entry)[] entries)
            => Health.Setup(value => value.CheckHealthAsync(
                    It.IsAny<Func<HealthCheckRegistration, bool>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HealthReport(
                    entries.ToDictionary(static entry => entry.Name, static entry => entry.Entry, StringComparer.Ordinal),
                    TimeSpan.FromMilliseconds(20)));

        internal async Task<CaptureScheduleStoreSnapshot> InitializeStoresAsync()
        {
            await Coordinator.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            return await Schedule.InitializeAsync(Configuration(), CancellationToken.None).ConfigureAwait(false);
        }

        public void Dispose()
        {
            Schedule.Dispose();
            Coordinator.Dispose();
            _telemetry.Dispose();
            Controls?.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private static CameraModuleConfig Configuration()
            => new(
                new ObservatoryLocation(35, -114, 1000, "UTC"),
                new CameraModuleDescriptor("test"),
                new CameraRigConfig(
                    new SensorProfile("test", 2, 2, 5, SensorColorMode.Mono, CameraPixelFormat.Mono16),
                    new OpticsProfile("Perspective", 50, 10, 0),
                    new RigOrientation(90, 0, 0),
                    new PipelineExposureProfile(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), 1, 10),
                    new CameraControlPolicy
                    {
                        ExposureControl = AutomaticControlOwnership.Disabled,
                        GainControl = AutomaticControlOwnership.Disabled
                    }),
                CapturePipelineConfig.Empty)
            {
                Schedule = new CaptureScheduleDefinition(
                    "capture-schedule-v1",
                    [new CaptureScheduleSetpointProfile("night", TimeSpan.FromSeconds(5), 1, TimeSpan.FromSeconds(10))],
                    [new CaptureWeeklyScheduleWindow(
                        "monday",
                        DayOfWeek.Monday,
                        new CaptureScheduleBoundary(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(18, 0)),
                        new CaptureScheduleBoundary(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(6, 0), DayOffset: 1),
                        "night")])
            };
    }

    internal sealed class SettableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
