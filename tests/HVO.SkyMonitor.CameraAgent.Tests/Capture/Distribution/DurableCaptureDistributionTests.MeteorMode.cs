using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Transients;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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

    [TestMethod]
    public async Task TurningOffMeteorModeRetiresIdleCausalHistoryOnRestart()
    {
        var root = Directory.CreateTempSubdirectory("hvo-meteor-mode-").FullName;
        var settingsPath = Path.Combine(root, "operator-settings.json");
        var token = CancellationToken.None;
        var camera = TransientWorkerRuntimeTests.CreateConfiguration();
        try
        {
            using (var edge = TransientWorkerRuntimeTests.CreateProvider(root, required: false))
            {
                edge.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(camera);
                var admission = edge.GetRequiredService<CaptureAdmissionCoordinator>();
                await admission.InitializeAsync(token).ConfigureAwait(false);
                await TransientWorkerRuntimeTests.StageVirtualFramesAsync(edge, camera,
                    new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero), frameCount: 1).ConfigureAwait(false);
                Assert.IsTrue(await edge.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
                var retained = await ReadStateAsync().ConfigureAwait(false);
                Assert.AreEqual("history", retained.Frame);
                Assert.AreEqual("pending", retained.Work);
                Assert.AreEqual("edge", retained.Mode);

                var paused = await admission.PauseAsync("pause-for-off", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
                Assert.AreEqual(CaptureAdmissionState.Paused, paused.State);
                Assert.IsNull(await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false));
                using var settings = new OperatorSettingsFile(settingsPath, static () => { }, static _ => [],
                    NullLogger<OperatorSettingsFile>.Instance);
                var version = (await settings.ReadAsync(token).ConfigureAwait(false)).Version;
                var staged = await admission.DuringMeteorDrainAsync(async (blocked, cancellationToken) =>
                {
                    Assert.IsNull(blocked);
                    return await settings.WriteAsync(version, new Dictionary<string, JsonNode?>
                    {
                        [CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Off"
                    }, "owner", cancellationToken).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
                Assert.AreEqual(OperatorSettingsWriteStatus.Applied, staged.Status);
                Assert.AreEqual(retained, await ReadStateAsync().ConfigureAwait(false),
                    "Staging Off leaves the running worker's history intact.");
            }

            var configuration = new ConfigurationBuilder().AddJsonFile(settingsPath).Build();
            var mode = configuration.GetValue<TransientOperatingMode>(CaptureAdmissionCoordinator.MeteorModeConfigurationKey);
            Assert.AreEqual("Off", configuration[CaptureAdmissionCoordinator.MeteorModeConfigurationKey]);
            using var restarted = TransientWorkerRuntimeTests.CreateProvider(root, mode: mode, required: false);
            await restarted.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            Assert.AreEqual(("completed", "completed", false, "off"), await ReadStateAsync().ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        async Task<(string Frame, string Work, bool Retained, string Mode)> ReadStateAsync()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT f.state, w.state, r.retention_hold, p.mode
                FROM transient_worker_frames f
                JOIN transient_capture_work w USING (raw_capture_row_id)
                JOIN raw_captures r USING (raw_capture_row_id)
                CROSS JOIN transient_runtime_policy p
                WHERE p.policy_key = 1;
                """;
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            var state = (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3));
            Assert.IsFalse(await reader.ReadAsync(token).ConfigureAwait(false));
            return state;
        }
    }
}
