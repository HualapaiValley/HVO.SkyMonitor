using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution.DurableCaptureDistributionTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
[DoNotParallelize]
public sealed partial class SiloRawEvidenceRecoveryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LaneEvidenceLookupDoesNotReserveRawJournalWriterAsync(bool settleFailure)
    {
        using var fixture = CreateFixture(new());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, store, new SiloTestFaults(), new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsNotNull(await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false));
        var lane = fixture.Policy.Definitions.Single(definition => definition.Name == "standard");
        var laneStore = new SqliteCaptureLaneStore(fixture.Root, 5, fixture.Options.Value.CaptureDistribution,
            fixture.Policy, fixture.Time, new NullCaptureLaneFaultInjector(), silo: artifacts);
        var existing = settleFailure
            ? await laneStore.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false)
            : null;
        if (settleFailure)
        {
            Assert.IsNotNull(existing);
            Assert.IsFalse(existing.SiloEvidenceVisibleAtClaim);
        }
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        using var inspection = SiloFileLease.TryInspect(storage.Index.Path);
        Assert.IsNotNull(inspection);
        var operation = RunLaneOperationAsync();
        try
        {
            Assert.IsFalse(operation.IsCompleted, "The catalog lookup must still be waiting for the inspection.");
            // Probe the same write reservation replay and centered recovery take. A zero-wait
            // native probe detects ownership immediately, independent of command timeout.
            Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_exec(connection.Handle, "BEGIN IMMEDIATE;"));
            Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_exec(connection.Handle, "ROLLBACK;"));
        }
        finally
        {
            inspection.Dispose();
            await operation.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }

        async Task RunLaneOperationAsync()
        {
            if (existing is null)
            {
                Assert.IsNotNull(await laneStore.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false));
                return;
            }
            var result = await laneStore.FailAsync(existing, CaptureLaneHandlerResult.Terminal("evidence-unavailable"), token)
                .ConfigureAwait(false);
            Assert.AreEqual((CaptureLaneHandlerOutcome.TerminalFailure, false), result);
        }
    }

    [TestMethod]
    public async Task ClaimLeasesEligibleSuccessorWhenWriterExpiresSampledHeadAsync()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-silo-lane-expired-head");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            var clock = new Automation.MutableTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root, new Dictionary<string, string?>
            {
                ["CameraAgent:ProcessingGraphs:LiveDeadlineSeconds"] = "100",
                ["CameraAgent:ProcessingGraphs:LiveMaximumQueueAgeSeconds"] = "10"
            }, clock);
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var configuration = ProcessingGraphOperationsTests.CreateConfiguration();
            var capturedUtc = clock.GetUtcNow().AddMinutes(-1);
            var first = await ingress.AcceptAsync(configuration,
                ProcessingGraphOperationsTests.CreateSubmission(0, capturedUtc: capturedUtc), token).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(6));
            var second = await ingress.AcceptAsync(configuration,
                ProcessingGraphOperationsTests.CreateSubmission(1, capturedUtc: capturedUtc), token).ConfigureAwait(false);
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
            // The first execution passes its maximum queue age between the outside-writer sample and the writer.
            clock.Advance(TimeSpan.FromSeconds(5));

            var standard = provider.GetRequiredService<CaptureLanePolicy>().Definitions.Single(
                static definition => definition.Name == "standard");
            var lease = await provider.GetRequiredService<ICaptureLaneStore>().ClaimAsync(
                standard, "drain", configuration, token).ConfigureAwait(false);

            // A drain treats null as an empty lane, so the successor must be leased by this same claim.
            Assert.IsNotNull(lease, "The claim reported an empty lane while eligible work remained.");
            Assert.AreEqual(second.Manifest.Descriptor.Capture.CaptureId,
                lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
            Assert.IsFalse(lease.SiloEvidenceVisibleAtClaim);
            var executions = (await provider.GetRequiredService<ProcessingGraphOperationsCoordinator>()
                .ReadExecutionsAsync(ProcessingGraphExecutionClass.Live, 10, token).ConfigureAwait(false))
                .ToDictionary(static execution => execution.CaptureId);
            Assert.AreEqual(ProcessingGraphExecutionStatus.Expired,
                executions[first.Manifest.Descriptor.Capture.CaptureId].Status);
            Assert.AreEqual("processing.live-maximum-age",
                executions[first.Manifest.Descriptor.Capture.CaptureId].FailureReason);
            Assert.AreEqual(ProcessingGraphExecutionStatus.Running,
                executions[second.Manifest.Descriptor.Capture.CaptureId].Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task JournalEvidenceIsSettledBeforeSiloFaultIsConsultedAsync(bool corruptJournal)
    {
        using var fixture = CreateFixture(new());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, store, new SiloTestFaults(), new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var first = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(first);
        Assert.IsNotNull(await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(1), token).ConfigureAwait(false));
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        var firstRaw = await ScalarLongAsync(connection, FormattableString.Invariant(
            $"SELECT raw_capture_row_id FROM raw_captures WHERE capture_id = '{first.Manifest.Descriptor.Capture.CaptureId:N}';"))
            .ConfigureAwait(false);
        if (corruptJournal)
        {
            // The manifest stays parseable; only its stored digest proves the journal entry invalid.
            using var corrupt = connection.CreateCommand();
            corrupt.CommandText = "UPDATE raw_captures SET manifest_sha256 = $digest WHERE raw_capture_row_id = $raw;";
            corrupt.Parameters.AddWithValue("$digest", new string('0', 64));
            corrupt.Parameters.AddWithValue("$raw", firstRaw);
            Assert.AreEqual(1, await corrupt.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        }
        var fence = storage.PhysicalState.Resolve("retention-v1.json");
        await File.WriteAllTextAsync(fence, "{", token).ConfigureAwait(false);
        // The Silo-side fault is live for this whole claim.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await artifacts.HasRawEvidenceAsync(first.Manifest.Descriptor, token).ConfigureAwait(false)).ConfigureAwait(false);
        var lane = fixture.Policy.Definitions.Single(definition => definition.Name == "standard");
        var laneStore = new SqliteCaptureLaneStore(fixture.Root, 5, fixture.Options.Value.CaptureDistribution,
            fixture.Policy, fixture.Time, new NullCaptureLaneFaultInjector(), silo: artifacts);

        if (corruptJournal)
        {
            // The journal alone proves the head invalid, so the first claim quarantines it without Silo.
            Assert.IsNull(await laneStore.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                SELECT COUNT(*) FROM capture_lane_work WHERE raw_capture_row_id = {firstRaw} AND lane_name = 'standard'
                    AND state = 'quarantined' AND failure_reason = 'evidence-invalid' AND attempt_count = 0;
                """)).ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                SELECT COUNT(*) FROM raw_captures WHERE raw_capture_row_id = {firstRaw}
                    AND state = 'quarantined' AND failure_reason = 'lane-evidence-invalid';
                """)).ConfigureAwait(false));
            return;
        }

        // Valid journal evidence with a Silo-side fault: the claim surfaces the fault (the distribution
        // service records lane-claim-failed and retries) and leaves both captures pending and unquarantined.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await laneStore.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(2L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'standard' AND state = 'pending'
                AND attempt_count = 0 AND failure_reason IS NULL AND lease_token IS NULL;
            """).ConfigureAwait(false));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM raw_captures WHERE state <> 'committed';")
            .ConfigureAwait(false));

        // Once the Silo fault is repaired, the same work is leased in order.
        File.Delete(fence);
        var lease = await laneStore.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.AreEqual(first.Manifest.Descriptor.Capture.CaptureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
        Assert.AreEqual(1, lease.Attempt);
        Assert.IsFalse(lease.SiloEvidenceVisibleAtClaim);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task PredecessorCenteredDispatchIsSettledBeforeSiloFaultIsConsultedAsync(bool corruptDispatch, bool siloFault)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-silo-lane-centered-dispatch");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            using var provider = ProcessingGraphOperationsTests.CreateProvider(root);
            var ingress = provider.GetRequiredService<RawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var configuration = CreateCenteredConfiguration();
            var setpoint = new CaptureSetpoint(TimeSpan.FromMilliseconds(10), 5, null, null);
            var reservation = await ingress.ReserveCenteredAsync(configuration,
                new CenteredSceneResources(null, null, null, null, "fixture"), null, token).ConfigureAwait(false);
            await ingress.DispatchCenteredAsync(reservation.Pending.Key, setpoint, null, "fixture", token).ConfigureAwait(false);
            var accepted = await ingress.AcceptCenteredAsync(configuration,
                CreateCenteredSubmission(DateTimeOffset.UtcNow.AddMinutes(-1), setpoint), reservation, token).ConfigureAwait(false);
            var captureId = accepted.Manifest.Descriptor.Capture.CaptureId;

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            var rawRow = await ScalarLongAsync(connection, FormattableString.Invariant(
                $"SELECT raw_capture_row_id FROM raw_captures WHERE capture_id = '{captureId:N}';")).ConfigureAwait(false);
            // A live capture whose lane carries a frozen context and an execution, so the claim reaches
            // the predecessor dispatch check rather than the unbound-centered early return.
            Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                SELECT COUNT(*) FROM capture_lane_work w
                JOIN capture_lane_contexts c ON c.raw_capture_row_id = w.raw_capture_row_id
                JOIN processing_executions e ON e.capture_id = '{captureId:N}' AND e.execution_class = 'Live'
                WHERE w.raw_capture_row_id = {rawRow} AND w.lane_name = 'standard';
                """)).ConfigureAwait(false));

            // Store the supported predecessor manifest form, which omits the embedded requested setpoint, with
            // its matching digest. The captured context and rig are kept, so only the dispatch row decides.
            var manifest = accepted.Manifest;
            var acquisition = manifest.Descriptor.CenteredAcquisition!;
            var predecessor = CaptureContractJson.Serialize(manifest with
            {
                Descriptor = manifest.Descriptor with
                {
                    CenteredAcquisition = acquisition with
                    {
                        Module = acquisition.Module! with { RequestedSetpoint = null }
                    }
                }
            });
            using (var store = connection.CreateCommand())
            {
                store.CommandText = """
                    UPDATE raw_captures SET manifest_json = $manifest, manifest_sha256 = $digest
                    WHERE raw_capture_row_id = $raw;
                    """;
                store.Parameters.AddWithValue("$manifest", predecessor);
                store.Parameters.AddWithValue("$digest", CaptureContractJson.ComputeManifestSha256(predecessor));
                store.Parameters.AddWithValue("$raw", rawRow);
                Assert.AreEqual(1, await store.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }
            if (corruptDispatch)
            {
                using var corrupt = connection.CreateCommand();
                corrupt.CommandText = "UPDATE centered_exposure_attempts SET requested_json = $bad WHERE capture_id = $capture;";
                corrupt.Parameters.AddWithValue("$bad", "{"u8.ToArray());
                corrupt.Parameters.AddWithValue("$capture", captureId.ToString("N"));
                Assert.AreEqual(1, await corrupt.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            var artifacts = provider.GetRequiredService<SiloArtifactStorage>();
            var fence = provider.GetRequiredService<SiloInstalledStorage>().PhysicalState.Resolve("retention-v1.json");
            if (siloFault)
            {
                await File.WriteAllTextAsync(fence, "{", token).ConfigureAwait(false);
                // The Silo-side fault is live for this whole claim.
                await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                    await artifacts.HasRawEvidenceAsync(manifest.Descriptor, token).ConfigureAwait(false)).ConfigureAwait(false);
            }
            var lane = provider.GetRequiredService<CaptureLanePolicy>().Definitions.Single(
                static definition => definition.Name == "standard");
            var laneStore = provider.GetRequiredService<ICaptureLaneStore>();

            if (corruptDispatch)
            {
                // The retained dispatch is journal-only evidence, so the first claim quarantines the head
                // without contacting Silo, whether or not Silo is healthy.
                Assert.IsNull(await laneStore.ClaimAsync(lane, "test", configuration, token).ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                    SELECT COUNT(*) FROM capture_lane_work WHERE raw_capture_row_id = {rawRow} AND lane_name = 'standard'
                        AND state = 'quarantined' AND failure_reason = 'evidence-invalid' AND attempt_count = 0;
                    """)).ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                    SELECT COUNT(*) FROM raw_captures WHERE raw_capture_row_id = {rawRow}
                        AND state = 'quarantined' AND failure_reason = 'lane-evidence-invalid';
                    """)).ConfigureAwait(false));
                return;
            }

            // A valid retained dispatch still consults Silo: the fault is surfaced and the work stays pending.
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await laneStore.ClaimAsync(lane, "test", configuration, token).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarLongAsync(connection, FormattableString.Invariant($"""
                SELECT COUNT(*) FROM capture_lane_work WHERE raw_capture_row_id = {rawRow} AND lane_name = 'standard'
                    AND state = 'pending' AND attempt_count = 0 AND failure_reason IS NULL AND lease_token IS NULL;
                """)).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM raw_captures WHERE state <> 'committed';")
                .ConfigureAwait(false));

            // Once the Silo fault is repaired, the predecessor work is leased with its retained request.
            File.Delete(fence);
            var lease = await laneStore.ClaimAsync(lane, "test", configuration, token).ConfigureAwait(false);
            Assert.IsNotNull(lease);
            Assert.AreEqual(captureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
            Assert.AreEqual(1, lease.Attempt);
            Assert.AreEqual(setpoint, lease.Context.Submission.Request.RequestedSetpoint);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static CameraModuleConfig CreateCenteredConfiguration()
    {
        var configuration = ProcessingGraphOperationsTests.CreateConfiguration();
        return configuration with
        {
            Rig = configuration.Rig with
            {
                Sensor = configuration.Rig.Sensor with { PixelFormat = CameraPixelFormat.Mono16, StrideBytes = 4 }
            },
            CenteredExposure = new("camera", CenteredExposureProfile.CurrentExecutionVersion),
            Pipeline = new([
                    new("Calibration", "linear", DependsOn: ["$raw"], Required: false,
                        Publication: new(CaptureProcessingPersistenceMode.MemoryOnly)),
                    new("Storage", "storage", DependsOn: ["$raw"], Options: JsonSerializer.SerializeToElement(
                        new SiloCaptureProcessingStepOptions { UpdateLatestFrame = false }))],
                DependencyPolicy: CapturePipelineDependencyPolicy.RejectEnabledHardDependent),
            DeploymentLocation = DeploymentLocationSnapshot.Create("test-site", 1, "test", null,
                DateTimeOffset.UnixEpoch, null, 35, -113, 500, "UTC")
        };
    }

    private static CaptureLoopSubmission CreateCenteredSubmission(DateTimeOffset utc, CaptureSetpoint setpoint)
    {
        var frame = new CameraFrame(utc, 2, 2, CameraPixelFormat.Mono16,
            new byte[] { 250, 174, 10, 175, 26, 175, 0, 0 },
            new FrameMetadata(setpoint.Exposure, setpoint.Gain, 5, SourceId: "same-model"), 4)
        {
            Layout = new(2, 2, 4, CameraPixelFormat.Mono16, FrameByteOrder.LittleEndian, 12, 16,
                FrameSamplePacking.ByteAligned, ColorFilterArrayPattern.None, 0, 2800, 8)
            {
                LevelCodeSpace = FrameLevelCodeSpace.NativeSample,
                StoredCodeTransform = FrameStoredCodeTransform.FullRangeScaledV1,
                Readout = new(2, 2, 0, 0, 2, 2, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null)
            }
        };
        return new(new(utc, TimeSpan.FromSeconds(1), CaptureMode.Still, setpoint),
            new(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false)
            {
                AcquisitionTiming = new(utc, utc.AddMilliseconds(10), utc.AddMilliseconds(12))
            }, utc, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(12));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SiloEvidenceRecoverySettlesLaneFailuresBeforeOrAfterPublication(bool publishBeforeFailure)
    {
        using var fixture = CreateFixture(new()
        {
            SecondaryLanes = [new SecondaryCaptureLaneOptions { Name = "secondary", Enabled = true, Required = true }]
        });
        var token = CancellationToken.None;
        var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        var faults = new SiloTestFaults();
        using var storage = CreateRecoveryStorage(settings, fixture, store, faults, new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var capture = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(capture);
        var descriptor = capture.Manifest.Descriptor;
        faults.Armed = SiloFaultPoint.AfterSegmentCommitted;
        Assert.AreEqual("silo-raw-admission-failed", (await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        var groupId = descriptor.Capture.CaptureId.ToString("N");
        Assert.AreEqual(SiloStagedState.Recorded, (await storage.State.ReadGroupAsync(groupId, "raw-1", token).ConfigureAwait(false))?.State);

        var standard = await ingress.ClaimAsync(fixture.Policy.Definitions.Single(lane => lane.Name == "standard"),
            "test", fixture.Configuration, token).ConfigureAwait(false);
        var secondaryDefinition = fixture.Policy.Definitions.Single(lane => lane.Name == "secondary");
        var secondary = await ingress.ClaimAsync(secondaryDefinition, "test", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(standard);
        Assert.IsNotNull(secondary);

        File.Delete(capture.StoredFrame.AbsolutePath);
        File.Delete(Path.ChangeExtension(capture.StoredFrame.AbsolutePath, ".json"));
        using var processingStore = new SqliteCaptureProcessingStore(fixture.Options);
        using var processingTelemetry = new CaptureProcessingTelemetry();
        var persistence = new CaptureProcessingPersistence(fixture.Options, processingStore, processingTelemetry,
            NullLogger<CaptureProcessingPersistence>.Instance, artifacts);
        using var handler = new StandardCaptureLaneHandler(new EmptyPipelineFactory(), persistence, processingTelemetry,
            NullLogger<StandardCaptureLaneHandler>.Instance, ingress);
        var standardFailure = await handler.HandleAsync(standard.Context, token).ConfigureAwait(false);
        var secondaryFailure = await new SecondaryEvidenceReader(artifacts).HandleAsync(secondary.Context, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureLaneHandlerResult.Terminal("evidence-unavailable"), standardFailure);
        Assert.AreEqual(CaptureLaneHandlerResult.Terminal("evidence-invalid"), secondaryFailure);

        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        if (publishBeforeFailure)
        {
            await PublishAsync().ConfigureAwait(false);
            Assert.AreEqual(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM capture_lane_work WHERE state = 'leased';")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await CountRestorationsAsync().ConfigureAwait(false));
        }

        Assert.AreEqual(publishBeforeFailure ? CaptureLaneHandlerOutcome.Abandoned : CaptureLaneHandlerOutcome.TerminalFailure,
            await ingress.FailAsync(standard, standardFailure, token).ConfigureAwait(false));
        Assert.AreEqual(publishBeforeFailure ? CaptureLaneHandlerOutcome.RetryableFailure : CaptureLaneHandlerOutcome.TerminalFailure,
            await ingress.FailAsync(secondary, secondaryFailure, token).ConfigureAwait(false));
        if (!publishBeforeFailure)
        {
            Assert.AreEqual(2L, fixture.LaneState.Snapshot.QuarantineCount);
            // Exercise the durable lane gate directly. Raw health can independently refuse admission while files are missing.
            var laneStore = new SqliteCaptureLaneStore(fixture.Root, 5, fixture.Options.Value.CaptureDistribution,
                fixture.Policy, fixture.Time, new NullCaptureLaneFaultInjector());
            await Assert.ThrowsExactlyAsync<CaptureLaneBackpressureException>(() => laneStore.EnsureCanAcceptAsync(4, token).AsTask())
                .ConfigureAwait(false);
            Assert.AreEqual(2L, await ScalarLongAsync(connection,
                "SELECT COUNT(*) FROM capture_lane_definitions WHERE enabled = 1 AND required = 1 AND pressure_state = 2;")
                .ConfigureAwait(false));
            await PublishAsync().ConfigureAwait(false);
        }

        AssertRecoveredLaneHealth(fixture.LaneState);
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT MAX(pressure_state) FROM capture_lane_definitions;")
            .ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'standard' AND state = 'abandoned'
                AND failure_reason = 'raw-evidence-revalidated' AND completed_unix_ms IS NOT NULL AND lease_token IS NULL;
            """).ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'secondary' AND state = 'pending'
                AND failure_reason IS NULL AND attempt_count = 0 AND completed_unix_ms IS NULL AND lease_token IS NULL;
            """).ConfigureAwait(false));
        Assert.AreEqual(publishBeforeFailure ? 2L : 1L, await CountRestorationsAsync().ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT retention_hold FROM raw_captures;").ConfigureAwait(false));

        var retry = await ingress.ClaimAsync(secondaryDefinition, "retry", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(retry);
        Assert.IsTrue(retry.SiloEvidenceVisibleAtClaim);
        Assert.AreEqual(1, retry.Attempt);
        Assert.AreEqual(CaptureLaneHandlerResult.Success,
            await new SecondaryEvidenceReader(artifacts).HandleAsync(retry.Context, token).ConfigureAwait(false));
        if (publishBeforeFailure)
        {
            // Even with a pre-visibility sample, a second failure cannot reuse the lane's restoration.
            Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure,
                await ingress.FailAsync(retry with { SiloEvidenceVisibleAtClaim = false }, secondaryFailure, token)
                    .ConfigureAwait(false));
            Assert.AreEqual(2L, await CountRestorationsAsync().ConfigureAwait(false));
        }

        Task<long> CountRestorationsAsync() => ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM raw_capture_stage_events
            WHERE stage_key GLOB 'raw-evidence-silo-restored.*' AND state = 'evidence-restored' AND source = 'silo-publication';
            """);

        async Task PublishAsync()
        {
            Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
            Assert.AreEqual(SiloStagedState.Visible, (await storage.State.ReadGroupAsync(groupId, "raw-1", token).ConfigureAwait(false))?.State);
            Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM silo_raw_admissions;").ConfigureAwait(false));
        }
    }

    [TestMethod]
    [DataRow("standard", "evidence-unavailable")]
    [DataRow("secondary", "evidence-invalid")]
    public async Task PublishedSiloEvidenceFailureQuarantinesRequiredLane(string name, string reason)
    {
        using var fixture = CreateFixture(new()
        {
            SecondaryLanes = [new SecondaryCaptureLaneOptions { Name = "secondary", Enabled = true, Required = true }]
        });
        var token = CancellationToken.None;
        var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, store, new SiloTestFaults(), new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var capture = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(capture);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        Assert.IsFalse(File.Exists(capture.StoredFrame.AbsolutePath));

        var lane = fixture.Policy.Definitions.Single(lane => lane.Name == name);
        var lease = await ingress.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.IsTrue(lease.SiloEvidenceVisibleAtClaim);
        var result = name == "standard" ? CaptureLaneHandlerResult.Terminal(reason) : CaptureLaneHandlerResult.Retry(reason);
        Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure, await ingress.FailAsync(lease, result, token).ConfigureAwait(false));
        Assert.IsNull(await ingress.ClaimAsync(lane, "retry", fixture.Configuration, token).ConfigureAwait(false));

        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        using var disposition = connection.CreateCommand();
        disposition.CommandText = "SELECT state, failure_reason, attempt_count FROM capture_lane_work WHERE lane_name = $lane;";
        disposition.Parameters.AddWithValue("$lane", name);
        using (var reader = await disposition.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            Assert.AreEqual(("quarantined", reason, 1L), (reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        Assert.AreEqual(0L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key GLOB 'raw-evidence-silo-restored.*';
            """).ConfigureAwait(false));
        Assert.AreEqual(CaptureLaneAvailability.Unhealthy, fixture.LaneState.Snapshot.Availability);
        Assert.AreEqual("required-quarantine", fixture.LaneState.Snapshot.Reason);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SiloAdmissionSettlementClearsRetentionAndPressureWithRequiredTransientLane(bool replayReclaimIntent)
    {
        using var fixture = CreateFixture(new(), transient: RequiredTransient());
        var token = CancellationToken.None;
        var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        var faults = new SiloTestFaults();
        using var storage = CreateRecoveryStorage(settings, fixture, store, faults, new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        var reclaim = new InterruptReclaim();
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await QuarantineAndPublishAsync().ConfigureAwait(false);
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        if (replayReclaimIntent)
        {
            Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM silo_raw_admissions;").ConfigureAwait(false));
            using var restarted = CreateIngress();
            await restarted.InitializeAsync(token).ConfigureAwait(false);
        }

        AssertRecoveredLaneHealth(fixture.LaneState);
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT MAX(pressure_state) FROM capture_lane_definitions;")
            .ConfigureAwait(false));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT retention_hold FROM raw_captures;").ConfigureAwait(false));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM silo_raw_admissions;").ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'standard' AND state = 'abandoned';
            """).ConfigureAwait(false));

        RawCaptureIngress CreateIngress() => new(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, reclaim, fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);

        async Task QuarantineAndPublishAsync()
        {
            using var ingress = CreateIngress();
            var capture = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
            Assert.IsNotNull(capture);
            var transient = await ClaimAsync("transient").ConfigureAwait(false);
            await ingress.CompleteAsync(transient, token).ConfigureAwait(false);
            var standard = await ClaimAsync("standard").ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure,
                await ingress.FailAsync(standard, CaptureLaneHandlerResult.Terminal("evidence-invalid"), token).ConfigureAwait(false));
            await Assert.ThrowsExactlyAsync<CaptureLaneBackpressureException>(() => ingress.EnsureCanAcceptAsync(4, token).AsTask())
                .ConfigureAwait(false);
            using (var before = await OpenAsync(fixture.Root).ConfigureAwait(false))
            {
                Assert.AreEqual(2L, await ScalarLongAsync(before, "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'standard';")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarLongAsync(before, "SELECT retention_hold FROM raw_captures;").ConfigureAwait(false));
            }
            reclaim.Armed = replayReclaimIntent;
            var status = (await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status;
            Assert.AreEqual(replayReclaimIntent ? "silo-raw-admission-failed" : null, status);

            async Task<CaptureLaneLease> ClaimAsync(string name)
            {
                var lane = fixture.Policy.Definitions.Single(lane => lane.Name == name);
                var lease = await ingress.ClaimAsync(lane, "test", fixture.Configuration, token).ConfigureAwait(false);
                Assert.IsNotNull(lease);
                return lease;
            }
        }
    }

    [TestMethod]
    [DataRow(RawEvidenceReleaseAction.Revalidate)]
    [DataRow(RawEvidenceReleaseAction.WriteOff)]
    public async Task OperatorEvidenceReleaseClearsDurableRequiredLanePressure(RawEvidenceReleaseAction action)
    {
        using var fixture = CreateFixture(new()
        {
            SecondaryLanes = [new SecondaryCaptureLaneOptions { Name = "secondary", Enabled = true, Required = true }]
        }, transient: RequiredTransient());
        var token = CancellationToken.None;
        var receipt = await fixture.AcceptAsync(0).ConfigureAwait(false);
        foreach (var name in new[] { "standard", "secondary" })
        {
            var lease = await fixture.ClaimAsync(name).ConfigureAwait(false);
            Assert.IsNotNull(lease);
            await fixture.Ingress.FailAsync(lease, CaptureLaneHandlerResult.Terminal("evidence-invalid"), token).ConfigureAwait(false);
        }
        await Assert.ThrowsExactlyAsync<CaptureLaneBackpressureException>(() => fixture.Ingress.EnsureCanAcceptAsync(4, token).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(CaptureLaneAvailability.Unhealthy, fixture.LaneState.Snapshot.Availability);
        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        Assert.AreEqual(2L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM capture_lane_definitions WHERE enabled = 1 AND required = 1 AND pressure_state = 2;")
            .ConfigureAwait(false));

        var backup = Path.Combine(fixture.Root, "evidence-backup");
        File.Move(receipt.StoredFrame.AbsolutePath, backup);
        fixture.Ingress.InvalidateEvidence();
        var target = (await fixture.Ingress.ReadEvidencePageAsync(10, null, token).ConfigureAwait(false)).Items.Single().Target;
        if (action == RawEvidenceReleaseAction.Revalidate)
            File.Move(backup, receipt.StoredFrame.AbsolutePath);
        var reason = action == RawEvidenceReleaseAction.Revalidate ? "evidence-restored" : "operator-approved-loss";
        await fixture.Ingress.ReleaseEvidenceAsync(target, action, "release-pressure", "operator", reason, token).ConfigureAwait(false);

        AssertRecoveredLaneHealth(fixture.LaneState);
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT MAX(pressure_state) FROM capture_lane_definitions;")
            .ConfigureAwait(false));
    }

    [TestMethod]
    public async Task SiloAdmissionSettlementRecomputesRetentionHoldWhenEvidenceRestoredWithoutLaneRelease()
    {
        using var fixture = CreateFixture(new());
        var token = CancellationToken.None;
        var (settings, store, _) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        var faults = new SiloTestFaults();
        using var storage = CreateRecoveryStorage(settings, fixture, store, faults, new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var capture = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(capture);
        var captureId = capture.Manifest.Descriptor.Capture.CaptureId;
        var standardLane = fixture.Policy.Definitions.Single(static lane => lane.Name == "standard");
        var standardLease = await ingress.ClaimAsync(standardLane, "test", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(standardLease);
        await ingress.CompleteAsync(standardLease, token).ConfigureAwait(false);

        // Interrupt after P3 so Silo has the committed segment while P4 settlement has not run yet.
        faults.Armed = SiloFaultPoint.AfterSegmentCommitted;
        Assert.AreEqual("silo-raw-admission-failed",
            (await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);

        // Lose local staging after standard already acknowledged: raw_captures becomes missing_evidence with retention_hold = 1,
        // while no lane is quarantined (so settlement restores evidence with evidenceRestored=true, lanesReleased=false).
        File.Delete(capture.StoredFrame.AbsolutePath);
        ingress.InvalidateEvidence();
        Assert.IsFalse(await ((IRawCaptureIngress)ingress).InitializeForOperationsAsync(token).ConfigureAwait(false));

        using var connection = await OpenAsync(fixture.Root).ConfigureAwait(false);
        Assert.AreEqual(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM raw_captures WHERE state = 'missing_evidence' AND retention_hold = 1;").ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'standard' AND state = 'completed';").ConfigureAwait(false));

        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);

        Assert.AreEqual(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM raw_captures WHERE state = 'committed' AND failure_reason IS NULL AND retention_hold = 0;")
            .ConfigureAwait(false));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, """
            SELECT COUNT(*) FROM raw_capture_stage_events
            WHERE stage_key GLOB 'raw-evidence-silo-restored.*' AND state = 'evidence-restored' AND source = 'silo-publication';
            """).ConfigureAwait(false));
        var journal = new SqliteRawCaptureJournal(Path.Combine(fixture.Root, "journal", "raw-ingress.db"), 5, usesSilo: true);
        var holds = await journal.ReadRetentionHoldsAsync(token).ConfigureAwait(false);
        Assert.DoesNotContain(capture.Manifest.Descriptor.Artifact.ArtifactId, holds,
            $"Capture {captureId} should not remain retention-held after evidence restoration with no remaining holds.");
    }

    [TestMethod]
    public async Task ProcessingStepCallingEnsureRawFramePropagatesPublishedSiloEvidenceFailure()
    {
        using var fixture = CreateFixture(new());
        var token = CancellationToken.None;
        var (settings, installedStore, testStore) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        using var storage = CreateRecoveryStorage(settings, fixture, installedStore, new SiloTestFaults(),
            new SiloTestPayloads());
        var artifacts = new SiloArtifactStorage(storage, fixture.Time);
        var state = new RawIngressState(fixture.Time);
        using var telemetry = new RawIngressTelemetry(state);
        using var ingress = new RawCaptureIngress(fixture.Options, new FixedCapacityProvider(), state, fixture.Time,
            telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), fixture.Policy,
            laneState: fixture.LaneState, silo: storage, siloSettings: settings, siloArtifacts: artifacts);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

        var capture = await ingress.AcceptAsync(fixture.Configuration, fixture.CreateSubmission(0), token).ConfigureAwait(false);
        Assert.IsNotNull(capture);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        Assert.IsFalse(File.Exists(capture.StoredFrame.AbsolutePath));

        var descriptor = capture.Manifest.Descriptor;
        var payloadMember = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Member,
            descriptor.Artifact.ArtifactId.ToString("D"),
            CaptureContractJson.ComputeDescriptorSha256(descriptor)), token).ConfigureAwait(false);
        Assert.IsNotNull(payloadMember);
        testStore.Delete(payloadMember.Locators.Single(static copy => copy.Eligible && copy.CopyState == "active").Locator);

        var standard = fixture.Policy.Definitions.Single(static lane => lane.Name == "standard");
        var lease = await ingress.ClaimAsync(standard, "test", fixture.Configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(lease);

        using var processingStore = new SqliteCaptureProcessingStore(fixture.Options);
        using var processingTelemetry = new CaptureProcessingTelemetry();
        var persistence = new CaptureProcessingPersistence(fixture.Options, processingStore, processingTelemetry, NullLogger<CaptureProcessingPersistence>.Instance, silo: artifacts);

        var step = new DescriptorOnlyEnsureRawFrameStep();
        var graph = new CaptureProcessingGraph([
            new CaptureProcessingGraphNode("raw-reader", step, [], Required: true, RecipeName: null,
                OutputRole: null, OutputVariant: null, PlanSha256: new string('A', 64))
        ]);
        var item = new FrameProcessingItem(lease.Context.Configuration, lease.Context.Submission,
            lease.Context.RawCapture, lease.Context.WorkId, lease.Context.LeaseToken, lease.Context.Execution);

        await Assert.ThrowsExactlyAsync<PublishedSiloEvidenceException>(() =>
            FrameProcessingWorker.ProcessGraphItemAsync(item, graph, persistence, processingTelemetry,
                lease.Attempt, NullLogger.Instance, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1, step.Invocations);

        using var handler = new StandardCaptureLaneHandler(new SingleGraphPipelineFactory(graph), persistence,
            processingTelemetry, NullLogger<StandardCaptureLaneHandler>.Instance, ingress);
        var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureLaneHandlerOutcome.TerminalFailure, result.Outcome);
        Assert.AreEqual("evidence-unavailable", result.Reason);
        Assert.IsTrue(result.PublishedSiloEvidenceFailed);
    }

    [TestMethod]
    public async Task RecoverySiloHarnessDecouplesHostDiskCapacityWhileHonoringExplicitLowHeadroomProbe()
    {
        var token = CancellationToken.None;
        var lowHeadroom = new StaticCapacityProvider(100 * SiloDiskBudget.GiB, 5 * SiloDiskBudget.GiB);

        using (var pressuredFixture = CreateFixture(new()))
        {
            var (settings, store) = await CreateRecoverySiloAsync().ConfigureAwait(false);
            using var storage = CreateRecoveryStorage(settings, pressuredFixture, store, payloadSpool: new SiloTestPayloads(),
                capacity: lowHeadroom);
            var artifacts = new SiloArtifactStorage(storage, pressuredFixture.Time);
            var state = new RawIngressState(pressuredFixture.Time);
            using var telemetry = new RawIngressTelemetry(state);
            using var ingress = new RawCaptureIngress(pressuredFixture.Options, new FixedCapacityProvider(), state,
                pressuredFixture.Time, telemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(),
                pressuredFixture.Policy, laneState: pressuredFixture.LaneState, silo: storage, siloSettings: settings,
                siloArtifacts: artifacts);
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);

            var failure = await Assert.ThrowsExactlyAsync<CaptureLaneBackpressureException>(() =>
                ingress.AcceptAsync(pressuredFixture.Configuration, pressuredFixture.CreateSubmission(0), token).AsTask())
                .ConfigureAwait(false);
            StringAssert.Contains(failure.Message, "Silo physical headroom cannot admit another capture.", StringComparison.Ordinal);
            Assert.IsNotNull(storage.DiskBudget.AdmissionRelease);
        }

        using var decoupledFixture = CreateFixture(new());
        var (defaultSettings, defaultStore) = await CreateRecoverySiloAsync().ConfigureAwait(false);
        using var defaultStorage = CreateRecoveryStorage(defaultSettings, decoupledFixture, defaultStore,
            payloadSpool: new SiloTestPayloads());
        var observed = defaultStorage.DiskBudget.Observe();
        Assert.IsNotNull(observed);
        Assert.AreEqual(100 * SiloDiskBudget.GiB, observed.Value.TotalBytes);
        Assert.AreEqual(80 * SiloDiskBudget.GiB, observed.Value.AvailableBytes);
        Assert.IsNull(defaultStorage.DiskBudget.AdmissionRelease);

        var defaultArtifacts = new SiloArtifactStorage(defaultStorage, decoupledFixture.Time);
        var defaultState = new RawIngressState(decoupledFixture.Time);
        using var defaultTelemetry = new RawIngressTelemetry(defaultState);
        using var defaultIngress = new RawCaptureIngress(decoupledFixture.Options, new FixedCapacityProvider(), defaultState,
            decoupledFixture.Time, defaultTelemetry, NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(),
            decoupledFixture.Policy, laneState: decoupledFixture.LaneState, silo: defaultStorage, siloSettings: defaultSettings,
            siloArtifacts: defaultArtifacts);
        using var controls = new CaptureControlTelemetry();
        using var coordinator = new CaptureAdmissionCoordinator(defaultIngress, decoupledFixture.Options,
            decoupledFixture.Time, controls);
        await defaultStorage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await coordinator.InitializeAsync(token).ConfigureAwait(false);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var lease = await coordinator.EnterAsync(deadline.Token).ConfigureAwait(false))
        {
            var capture = await defaultIngress.AcceptAsync(decoupledFixture.Configuration, decoupledFixture.CreateSubmission(0),
                deadline.Token).ConfigureAwait(false);
            Assert.IsNotNull(capture);
            lease.MarkPublished();
        }
        Assert.IsNull((await defaultIngress.PublishSiloAdmissionsAsync(16, deadline.Token).ConfigureAwait(false)).Status);
        Assert.IsNull(defaultStorage.DiskBudget.AdmissionRelease);
    }

    private static SiloInstalledStorage CreateRecoveryStorage(
        SiloInstalledSettings settings,
        Fixture fixture,
        SiloInstalledStore store,
        ISiloFaults? faults = null,
        ISiloPayloadSpool? payloadSpool = null,
        IStorageCapacityProvider? capacity = null) =>
        new(settings, fixture.Options, fixture.Time, faults, decorateReadStore: null, store, payloadSpool,
            capacity: capacity ?? SiloInfrastructureFixture.InMemoryCapacity);

    private sealed class StaticCapacityProvider(long totalBytes, long availableBytes) : IStorageCapacityProvider
    {
        public StorageCapacity GetCapacity(string storageRoot) => new(totalBytes, availableBytes);
    }

    private static TransientDetectionOptions RequiredTransient() => new() { Mode = TransientOperatingMode.Edge, Required = true };

    private sealed class InterruptReclaim : IRawIngressFaultInjector
    {
        public bool Armed { get; set; }

        public void Inject(RawIngressFaultPoint point) { }

        public void AfterSiloStagingReclaimed()
        {
            if (!Armed) return;
            Armed = false;
            throw new IOException("Interrupted before Silo admission settlement.");
        }
    }

    private static void AssertRecoveredLaneHealth(CaptureLaneState state)
    {
        Assert.AreEqual(CaptureLaneAvailability.Healthy, state.Snapshot.Availability);
        Assert.AreEqual("accepting", state.Snapshot.Reason);
        Assert.AreEqual(0L, state.Snapshot.QuarantineCount);
    }

    internal static async Task<(SiloInstalledSettings Settings, SiloInstalledStore Store)> CreateRecoverySiloAsync()
    {
        var (settings, installed, _) = await CreateRecoverySiloWithStoreAsync().ConfigureAwait(false);
        return (settings, installed);
    }

    private static async Task<(SiloInstalledSettings Settings, SiloInstalledStore Store, SiloTestStore TestStore)> CreateRecoverySiloWithStoreAsync(
        string? dataRoot = null, int maximumStagedFiles = SiloInstalledSettings.DefaultMaximumStagedFiles)
    {
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        const string accessKey = "fixturewriter0001";
        var section = new Microsoft.Extensions.Configuration.ConfigurationManager();
        section["Silo:StateContract"] = CameraAgentSiloBinding.StateContract;
        section["Silo:StoreId"] = binding.StoreId;
        section["Silo:Bucket"] = binding.Bucket;
        section["Silo:StorageBindingId"] = binding.BindingId;
        section["Silo:WriterGeneration"] = "1";
        section["Silo:Endpoint"] = "http://127.0.0.1";
        section["Silo:DataRoot"] = dataRoot;
        section["Silo:MaximumStagedFiles"] = maximumStagedFiles.ToString(System.Globalization.CultureInfo.InvariantCulture);
        section["Silo:AccessKey"] = accessKey;
        section["Silo:SecretKey"] = "fixturewritersecret";
        var settings = SiloInstalledSettings.Read(section.GetSection("Silo"));
        var store = new SiloTestStore(binding.StoreId, binding.Bucket);
        await PutBindingAsync(CameraAgentSiloBinding.MarkerKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = CameraAgentSiloBinding.MarkerFormat,
            instanceId = binding.InstanceId,
            storeId = binding.StoreId,
            bucket = binding.Bucket,
            storageBindingId = binding.BindingId,
            stateContract = CameraAgentSiloBinding.StateContract
        })).ConfigureAwait(false);
        await PutBindingAsync(CameraAgentSiloBinding.FenceKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = CameraAgentSiloBinding.FenceFormat,
            instanceId = binding.InstanceId,
            storageBindingId = binding.BindingId,
            writerGeneration = 1,
            writerAccessKeyId = accessKey
        })).ConfigureAwait(false);
        return (settings, new SiloInstalledStore(settings, store, _ => ValueTask.FromResult(true)), store);

        async Task PutBindingAsync(string key, byte[] bytes)
        {
            var put = new SiloPutRequest(key, bytes.Length, SiloHash.Sha256(bytes),
                _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)), new Dictionary<string, string>());
            Assert.IsTrue((await store.PutCreateOnlyAsync(put, CancellationToken.None).ConfigureAwait(false)).Created);
        }
    }

    private sealed class DescriptorOnlyEnsureRawFrameStep : IDescriptorOnlyCaptureProcessingStep
    {
        public string Name => "raw-reader";
        public int Order => 1;
        public int Invocations { get; private set; }

        public ValueTask ProcessAsync(CaptureDescriptorProcessingContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        async ValueTask ICaptureProcessingStep.ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
        {
            Invocations++;
            await context.EnsureRawFrameAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SingleGraphPipelineFactory(CaptureProcessingGraph graph) : ICaptureProcessingPipelineFactory
    {
        public CaptureProcessingGraph CreateGraph(CameraModuleConfig config) => graph;

        public CaptureProcessingGraph CreateRetainedGraph(CameraModuleConfig config) => graph;

        public CaptureProcessingPlanPreview PreviewPlan(CameraModuleConfig config) =>
            throw new NotSupportedException();
    }

    private sealed class SecondaryEvidenceReader(SiloArtifactStorage artifacts) : ICaptureLaneHandler
    {
        public string Lane => "secondary";

        public async ValueTask<CaptureLaneHandlerResult> HandleAsync(CaptureLaneHandlerContext context, CancellationToken cancellationToken)
        {
            var capture = context.RawCapture;
            var evidence = await artifacts.ReadRawEvidenceAsync(capture.Manifest.Descriptor.Artifact.ArtifactId,
                capture.CommittedManifestSha256, allowStaged: true, cancellationToken)
                .ConfigureAwait(false);
            return evidence is null ? CaptureLaneHandlerResult.Terminal("evidence-invalid") : CaptureLaneHandlerResult.Success;
        }
    }
}
