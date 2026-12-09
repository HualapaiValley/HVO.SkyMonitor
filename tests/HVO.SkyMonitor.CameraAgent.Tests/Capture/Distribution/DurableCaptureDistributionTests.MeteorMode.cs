using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Transients;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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
    [DataRow(false, DisplayName = "Pending causal history")]
    [DataRow(true, DisplayName = "Finalized candidate in causal history")]
    public async Task TurningOffMeteorModeRetiresIdleCausalHistoryOnRestart(bool hasCandidate)
    {
        var root = Directory.CreateTempSubdirectory("hvo-meteor-mode-").FullName;
        var settingsPath = Path.Combine(root, "operator-settings.json");
        var token = CancellationToken.None;
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddHours(1));
        var camera = TransientWorkerRuntimeTests.CreateConfiguration(
            hasCandidate ? TransientWorkerRuntimeTests.CreateOneFrameScenario(epoch) : null);
        var frameCount = hasCandidate ? 5 : 1;
        var finalPhase = hasCandidate ? "finalized" : null;
        bool? released = hasCandidate ? true : null;
        try
        {
            using (var edge = TransientWorkerRuntimeTests.CreateProvider(root, timeProvider: clock, required: false))
            {
                edge.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(camera);
                var admission = edge.GetRequiredService<CaptureAdmissionCoordinator>();
                await admission.InitializeAsync(token).ConfigureAwait(false);
                await TransientWorkerRuntimeTests.StageVirtualFramesAsync(edge, camera, epoch, frameCount).ConfigureAwait(false);
                var worker = edge.GetRequiredService<TransientWorkerService>();
                for (var index = 0; index < frameCount; index++)
                    Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));

                var paused = await admission.PauseAsync("pause-for-off", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
                Assert.AreEqual(CaptureAdmissionState.Paused, paused.State);
                if (hasCandidate)
                {
                    Assert.AreEqual(("history", "candidate_persisted", true, "edge", "candidate_persisted", (bool?)false),
                        await ReadStateAsync().ConfigureAwait(false));
                    var blocked = await admission.DuringMeteorDrainAsync((reason, _) => Task.FromResult(reason), token).ConfigureAwait(false);
                    Assert.Contains("pending or unresolved durable work", blocked ?? string.Empty, StringComparison.Ordinal);
                    Assert.IsFalse(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
                    // With capture paused there are no centered frames. Let the worker finalize at the deadline.
                    var timeout = edge.GetRequiredService<IOptions<CameraAgentHostOptions>>()
                        .Value.TransientDetection.CandidateTimeoutMinutes;
                    clock.Advance(TimeSpan.FromMinutes(timeout + 1));
                    Assert.IsTrue(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
                }

                var retained = await ReadStateAsync().ConfigureAwait(false);
                Assert.AreEqual(("history", hasCandidate ? "candidate_persisted" : "pending", !hasCandidate, "edge", finalPhase, released),
                    retained);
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
            Assert.AreEqual(("completed", "completed", false, "off", finalPhase, released), await ReadStateAsync().ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        async Task<(string Frame, string Work, bool Retained, string Mode, string? CandidatePhase, bool? SourceHoldReleased)> ReadStateAsync()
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
                SELECT f.state, w.state, r.retention_hold, p.mode, c.phase, c.source_hold_released
                FROM transient_worker_frames f
                JOIN transient_capture_work w USING (raw_capture_row_id)
                JOIN raw_captures r USING (raw_capture_row_id)
                LEFT JOIN transient_candidate_sources s USING (raw_capture_row_id)
                LEFT JOIN transient_candidates c ON c.candidate_id = s.candidate_id
                CROSS JOIN transient_runtime_policy p
                WHERE p.policy_key = 1 AND r.capture_sequence = $sequence;
                """;
            command.Parameters.AddWithValue("$sequence", frameCount);
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            var phase = await reader.IsDBNullAsync(4, token).ConfigureAwait(false) ? null : reader.GetString(4);
            var holdReleased = await reader.IsDBNullAsync(5, token).ConfigureAwait(false) ? (bool?)null : reader.GetBoolean(5);
            var state = (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3), phase, holdReleased);
            Assert.IsFalse(await reader.ReadAsync(token).ConfigureAwait(false));
            return state;
        }
    }

    [TestMethod]
    public async Task ChangingEdgeMeteorPolicyPreservesDrainedCausalHistoryOnRestart()
    {
        var root = Directory.CreateTempSubdirectory("hvo-meteor-policy-").FullName;
        var token = CancellationToken.None;
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddHours(1));
        var camera = TransientWorkerRuntimeTests.CreateConfiguration();
        try
        {
            using (var edge = TransientWorkerRuntimeTests.CreateProvider(root, timeProvider: clock))
            {
                edge.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(camera);
                var admission = edge.GetRequiredService<CaptureAdmissionCoordinator>();
                await admission.InitializeAsync(token).ConfigureAwait(false);
                await TransientWorkerRuntimeTests.StageVirtualFramesAsync(edge, camera, epoch, frameCount: 1).ConfigureAwait(false);
                await admission.PauseAsync("pause", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
                Assert.IsNotNull(await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false));
                Assert.IsTrue(await edge.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
                Assert.IsNull(await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false));
            }

            using var restarted = TransientWorkerRuntimeTests.CreateProvider(root, timeProvider: clock, required: true,
                candidateTimeoutMinutes: 20);
            await restarted.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT frame.state, work.state, raw.retention_hold, policy.mode, policy.required, policy.candidate_timeout_minutes
                FROM transient_worker_frames frame
                JOIN transient_capture_work work USING (raw_capture_row_id)
                JOIN raw_captures raw USING (raw_capture_row_id)
                CROSS JOIN transient_runtime_policy policy
                WHERE policy.policy_key = 1;
                """;
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            Assert.AreEqual(("history", "pending", true, "edge", true, 20),
                (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3), reader.GetBoolean(4), reader.GetInt32(5)));
            Assert.IsFalse(await reader.ReadAsync(token).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(true, 10, DisplayName = "Required changes")]
    [DataRow(false, 20, DisplayName = "Candidate timeout changes")]
    public async Task ChangingEdgeMeteorPolicyRefusesRestartWithPendingTransientWork(bool required, int candidateTimeoutMinutes)
    {
        using var fixture = CreateFixture(new(), transient: new TransientDetectionOptions
        {
            Mode = TransientOperatingMode.Edge,
            Required = false,
            CandidateTimeoutMinutes = 10
        });
        await fixture.AcceptAsync(0).ConfigureAwait(false);
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        Assert.AreEqual(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'pending';").ConfigureAwait(false));

        var changed = Options.Create(new CameraAgentHostOptions
        {
            TransientDetection = new()
            {
                Mode = TransientOperatingMode.Edge,
                Required = required,
                CandidateTimeoutMinutes = candidateTimeoutMinutes
            }
        });
        var journal = new SqliteRawCaptureJournal(Path.Combine(fixture.Root, "journal", "raw-ingress.db"), 5,
            transientOptions: changed.Value.TransientDetection);
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            journal.InitializeAsync(new CaptureLanePolicy(changed).Definitions, CancellationToken.None)).ConfigureAwait(false);

        Assert.AreEqual("Transient operating mode, required policy, or candidate timeout cannot change while durable transient state is active.",
            error.Message);
    }
}
