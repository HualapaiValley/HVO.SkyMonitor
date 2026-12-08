using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

public sealed partial class DurableCaptureDistributionTests
{
    [TestMethod]
    public async Task TurningOffMeteorModeRequiresDurablePauseAndNoActiveWork()
    {
        using var fixture = CreateFixture(new CaptureDistributionOptions(),
            transient: new TransientDetectionOptions { Mode = TransientOperatingMode.Edge });
        using var configuration = new ConfigurationManager();
        configuration[CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Edge";
        using var telemetry = new CaptureControlTelemetry();
        using var admission = new CaptureAdmissionCoordinator(fixture.Ingress, fixture.Options, fixture.Time, telemetry,
            configuration: configuration);
        var token = CancellationToken.None;
        await admission.InitializeAsync(token).ConfigureAwait(false);
        Assert.Contains("Pause capture", await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false) ?? string.Empty, StringComparison.Ordinal);

        var paused = await admission.PauseAsync("pause", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
        var invoked = false;
        var reason = await admission.DuringMeteorDrainAsync((blocked, _) =>
        {
            Assert.IsNull(blocked);
            invoked = true;
            configuration[CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Off";
            return Task.FromResult(blocked);
        }, token).ConfigureAwait(false);
        Assert.IsNull(reason);
        Assert.IsTrue(invoked);
        await Assert.ThrowsExactlyAsync<CaptureControlConflictException>(async () =>
            await admission.ResumeAsync("unsafe-resume", paused.Version, "owner", null, token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, admission.Snapshot.State);

        configuration[CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Edge";
        var resumed = await admission.ResumeAsync("resume", paused.Version, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Running, resumed.State);
        await fixture.AcceptAsync(0).ConfigureAwait(false);
        await admission.PauseAsync("pause-with-work", resumed.Version, "owner", null, token).ConfigureAwait(false);
        Assert.Contains("pending or unresolved durable work",
            await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false) ?? string.Empty, StringComparison.Ordinal);
    }
}
