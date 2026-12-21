using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Operations;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using HVO.SkyMonitor.CameraAgent.Tests.Contracts;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed partial class TransientWorkerRuntimeTests
{
    private static ValueTask<IReadOnlyDictionary<int, TransientTemporalSource>> PrepareDetectorSourcesAsync(
        TransientDetectorRuntime runtime, IReadOnlyDictionary<int, CameraModuleConfig> configurations,
        TransientDetectionOptions options, IReadOnlyDictionary<int, TransientLoadedFrame> frames,
        CancellationToken cancellationToken)
        => runtime.CreateSourcesAsync(new TransientDetectorSourcePreparation().Prepare(
            configurations, frames, options.ExposureIntegratedStarMask), options, cancellationToken);

    [TestMethod]
    public async Task ExposureSweptStarMask_UsesCaptureClockAndIgnoresPoisonedRendererObjects()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-exposure-mask", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var configuration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            await StageVirtualFramesAsync(provider, configuration, epoch, 3).ConfigureAwait(false);
            Assert.IsTrue(await provider.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(CancellationToken.None)
                .ConfigureAwait(false));
            var frames = await provider.GetRequiredService<SqliteTransientRuntimeStore>().LoadWindowAsync(
                configuration.AgentId!, 3, [0], CancellationToken.None).ConfigureAwait(false);
            var frame = frames[0];
            var descriptor = frame.Manifest.Descriptor;
            var start = descriptor.Timing.RequestedStartUtc.AddHours(-6);
            var clock = VirtualExposureProvenance.Create(descriptor.Timing.RequestedStartUtc,
                descriptor.Timing.RequestedStartUtc, start, descriptor.Controls.EffectiveExposure,
                VirtualExposureTimeMapping.FixedCelestialUtc);
            var projection = RigProjectionContextFactory.Create(configuration.Rig);
            var horizontal = ProjectorFactory.Create(projection).Unproject(new(32, 24))!.Value;
            var ofDate = CoordinateTransforms.HorizontalToEquatorial(horizontal, clock.CelestialMidpointUtc,
                configuration.Observatory.LatitudeDegrees, configuration.Observatory.LongitudeDegrees);
            var j2000 = EquatorialPrecession.PrecessToJ2000(ofDate, clock.CelestialMidpointUtc);
            var catalog = new InMemoryCelestialCatalog([new("known", "known", j2000.RightAscensionHours, j2000.DeclinationDegrees, 1)]);
            var runtime = new TransientDetectorRuntime(catalog);
            var options = new TransientDetectionOptions { ExposureIntegratedStarMask = true, StarSupportRadiusSourcePixels = 2 };
            var firstScene = frame.Manifest.Scene! with
            {
                SceneUtc = clock.CelestialMidpointUtc,
                VirtualExposure = clock,
                Objects = [new("poison", "poison", 3, 3, -12)]
            };
            var preparation = new TransientDetectorSourcePreparation();
            var firstInput = preparation.Prepare(new Dictionary<int, CameraModuleConfig> { [0] = configuration },
                new Dictionary<int, TransientLoadedFrame> { [0] = frame with { Manifest = frame.Manifest with { Scene = firstScene } } }, true);
            var alternative = configuration with
            {
                Module = configuration.Module with
                {
                    Options = System.Text.Json.JsonSerializer.SerializeToElement(new { privateOracle = "alternate-satellite-identity-canary" })
                }
            };
            var secondInput = preparation.Prepare(new Dictionary<int, CameraModuleConfig> { [0] = alternative },
                new Dictionary<int, TransientLoadedFrame>
                {
                    [0] = frame with
                    {
                        Manifest = frame.Manifest with
                        {
                            Scene = firstScene with
                            { Objects = [new("alternate-satellite-identity-canary", "alternate-oracle", 55, 30, 30)] }
                        }
                    }
                }, true);
            Assert.AreEqual(firstInput[0], secondInput[0], "Changing private names and positions must not change the measured inputs.");
            var first = await runtime.CreateSourcesAsync(firstInput, options, CancellationToken.None).ConfigureAwait(false);
            var second = await runtime.CreateSourcesAsync(secondInput, options, CancellationToken.None).ConfigureAwait(false);
            var star = first[0].Masks.Single(mask => mask.Kind == TransientDetectorMaskKind.Star);
            var changedTruth = second[0].Masks.Single(mask => mask.Kind == TransientDetectorMaskKind.Star);
            Assert.IsTrue(Linear16MaskOperations.IsExcluded(star.Mask, 31, 23));
            Assert.IsFalse(Linear16MaskOperations.IsExcluded(star.Mask, 3, 3));
            Assert.AreEqual(StellarExposureMask.AlgorithmVersion, star.Algorithm.Name);
            Assert.AreEqual(star.MaskIdentitySha256, changedTruth.MaskIdentitySha256);
            CollectionAssert.AreEqual(star.Mask.Bits.ToArray(), changedTruth.Mask.Bits.ToArray());
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task ChangedMaskPolicyAcrossRestartPreservesCausalEvidenceAndFinalizesNeedsReview()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-mask-policy-restart", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var configuration = CreateConfiguration(CreateOneFrameScenario(epoch));
            string frozen;
            using (var original = CreateProvider(root))
            {
                original.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(original, configuration, epoch, 7).ConfigureAwait(false);
                var worker = original.GetRequiredService<TransientWorkerService>();
                for (var index = 0; index < 7; index++)
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                using var connection = await OpenAsync(root).ConfigureAwait(false);
                frozen = await ScalarStringAsync(connection, "SELECT causal_extraction_json FROM transient_worker_candidates;")
                    .ConfigureAwait(false);
                Assert.IsFalse(string.IsNullOrEmpty(frozen));
            }
            SqliteConnection.ClearAllPools();
            using var recovered = CreateProvider(root, exposureIntegratedStarMask: true);
            recovered.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            Assert.IsTrue(await recovered.GetRequiredService<TransientWorkerService>().ProcessCandidateAsync(CancellationToken.None)
                .ConfigureAwait(false));
            using var after = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("needs_review", await ScalarStringAsync(after, "SELECT state FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual("finalized", await ScalarStringAsync(after, "SELECT phase FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(frozen, await ScalarStringAsync(after, "SELECT observation_extraction_json FROM transient_worker_candidates;")
                .ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public void ResolveObservatory_MigratedLegacyContextFailsClosed()
    {
        var preparation = new TransientDetectorSourcePreparation();
        var descriptor = ReconstructableCaptureContractTests.CreateManifest(
            CameraPixelFormat.Mono16, 2, 2, 4, new byte[8]).Descriptor;
        var configuration = CreateConfiguration() with
        {
            Observatory = new ObservatoryLocation(0, 0, 0, "UTC"),
            DeploymentLocation = null,
            DeploymentLocationRedacted = true
        };

        var exception = Assert.ThrowsExactly<TransientWorkerExecutionException>(() =>
            preparation.ResolveObservatory(descriptor, configuration));

        Assert.AreEqual("transient-runtime.capture-location-missing", exception.Message);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(5)]
    public async Task CaptureTimeRig_QueuedOldNewAndMixedWindowsUseTheirOwnMasks(int switchAt)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-rig-switch", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var old = CreateConfiguration();
            var current = old with { Rig = old.Rig with { ProfileVersion = "rig-after-switch" } };
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(current);
            await StageVirtualFramesAsync(provider, current, epoch, frameCount: 5,
                configurationForFrame: index => index < switchAt ? old : current).ConfigureAwait(false);
            var runtime = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            var frames = await runtime.LoadWindowAsync(old.AgentId!, 3, [-2, -1, 0, 1, 2], CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var (offset, frame) in frames)
            {
                var expected = offset + 2 < switchAt ? old : current;
                Assert.AreEqual(CameraRigProfileIdentity.ComputeSha256(expected.Rig),
                    CameraRigProfileIdentity.ComputeSha256(frame.CaptureConfiguration!.Rig));
                Assert.AreEqual(frame.Manifest.Descriptor.Profiles.Rig.Sha256,
                    CameraRigProfileIdentity.ComputeSha256(frame.CaptureConfiguration.Rig));
            }
            for (var index = 1; index < 5; index++)
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task CaptureTimeRig_MismatchedEnvelopeQuarantinesTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-rig-mismatch", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var old = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(old);
            await StageVirtualFramesAsync(provider, old,
                new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero)).ConfigureAwait(false);
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var update = connection.CreateCommand())
            {
                var wrong = old with { Rig = old.Rig with { ProfileVersion = "wrong-rig" } };
                var (json, sha) = CaptureLaneEnvelopeSerializer.Serialize(wrong,
                    new CaptureLoopSubmission(new CaptureRequest(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1),
                        CaptureMode.Still, new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null)),
                        new CaptureResult(null, new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null),
                            TimeSpan.Zero, CaptureMode.Still, false), DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), TimeSpan.Zero));
                update.CommandText = "UPDATE capture_lane_contexts SET context_json = $json, context_sha256 = $sha WHERE raw_capture_row_id = (SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence = 3);";
                update.Parameters.AddWithValue("$json", json);
                update.Parameters.AddWithValue("$sha", sha);
                Assert.AreEqual(1, await update.ExecuteNonQueryAsync().ConfigureAwait(false));
            }
            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using var verify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("transient-runtime.capture-rig-mismatch", await ScalarStringAsync(verify,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, false, DisplayName = "Retained beta.1 admission")]
    [DataRow(CapturePipelineDependencyPolicy.RejectEnabledHardDependent, false, DisplayName = "Effective beta.2 admission")]
    [DataRow(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, true, DisplayName = "Different persisted profile")]
    public async Task CaptureTimeRig_ScheduleFallbackUsesVerifiedHistoricalIdentity(
        CapturePipelineDependencyPolicy capturePolicy, bool mismatch)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-schedule-fallback", Guid.NewGuid().ToString("N"));
        var token = CancellationToken.None;
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var config = CreateConfiguration();
            var location = DeploymentLocationSnapshot.Create("site", 1, "test", null, DateTimeOffset.UnixEpoch,
                null, config.Observatory.LatitudeDegrees, config.Observatory.LongitudeDegrees, 0, "America/Phoenix");
            var locations = new Mock<IDeploymentLocationStore>();
            locations.SetupGet(store => store.Active).Returns(location);
            locations.Setup(store => store.Resolve(location.ToProvenance(), It.IsAny<DateTimeOffset?>())).Returns(location);
            using var provider = CreateProvider(root, configureServices: services => services.AddSingleton(locations.Object));
            config = config with
            {
                DeploymentLocation = location,
                Schedule = new("capture-schedule-v1",
                    [new("night", TimeSpan.FromSeconds(1), 1, TimeSpan.FromSeconds(5), CaptureCadenceMode.MinimumStartInterval)],
                    [new("weekly", epoch.DayOfWeek, new(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(0, 0)),
                        new(CaptureScheduleBoundaryKind.FixedLocalTime, new TimeOnly(2, 0)), "night")]),
                Rig = config.Rig with
                {
                    ControlPolicy = new()
                    {
                        ExposureControl = AutomaticControlOwnership.Disabled,
                        GainControl = AutomaticControlOwnership.Disabled
                    }
                }
            };
            var store = provider.GetRequiredService<SqliteCaptureScheduleStore>();
            var active = (await store.InitializeAsync(config, token).ConfigureAwait(false)).ActiveRevision;
            var beta1 = active.Profile with { DependencyPolicy = CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent };
            var capturedProfile = active.Profile with { DependencyPolicy = capturePolicy };
            var capturedSha256 = LocalCaptureProfileContract.ComputePersistedRevisionSha256(capturedProfile);
            var effective = active.Profile.ApplyTo(config);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(effective with
            {
                Rig = effective.Rig with { ProfileVersion = "current-rig" }
            });
            // Bind a usable graph while the raw manifest records the capture-time policy and admission.
            var graph = await provider.GetRequiredService<ProcessingGraphOperationsCoordinator>()
                .SelectLiveRevisionAsync(effective, retainedCapture: false, token).ConfigureAwait(false);
            await StageVirtualFramesAsync(provider, capturedProfile.ApplyTo(config), epoch, frameCount: 3,
                cycleEvidence: CreateCycleEvidence, graphBinding: new(graph, AlreadyPublished: false)).ConfigureAwait(false);

            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var command = connection.CreateCommand())
            {
                var persisted = mismatch
                    ? beta1 with { ProcessingSteps = [beta1.ProcessingSteps[0] with { Required = false }] }
                    : beta1;
                command.CommandText = """
                    UPDATE capture_schedule_revisions SET profile_json = $profile, profile_sha256 = $sha WHERE revision_id = $id;
                    DELETE FROM capture_lane_contexts WHERE raw_capture_row_id =
                        (SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence = 3);
                    """;
                command.Parameters.AddWithValue("$profile", Encoding.UTF8.GetBytes(CaptureContractJson.SerializeToElement(persisted).GetRawText()));
                command.Parameters.AddWithValue("$sha", LocalCaptureProfileContract.ComputePersistedRevisionSha256(persisted));
                command.Parameters.AddWithValue("$id", active.RevisionId);
                Assert.AreEqual(2, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            var runtime = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var frame = (await runtime.LoadWindowAsync(config.AgentId!, 3, [0], token).ConfigureAwait(false))[0];
            Assert.IsNull(frame.CaptureConfiguration);
            Assert.AreEqual(capturedSha256, frame.Manifest.Descriptor.CycleEvidence?.ScheduleAdmission?.LocalProfileSha256);

            Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            using var verify = await OpenAsync(root).ConfigureAwait(false);
            if (mismatch)
            {
                Assert.AreEqual("transient-runtime.capture-rig-mismatch", await ScalarStringAsync(verify, """
                    SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id)
                    WHERE r.capture_sequence = 3 AND f.state = 'quarantined';
                    """).ConfigureAwait(false));
            }
            else
            {
                Assert.AreEqual(1L, await ScalarAsync(verify, """
                    SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id)
                    WHERE r.capture_sequence = 3;
                    """).ConfigureAwait(false));
            }

            CaptureCycleEvidence CreateCycleEvidence(CaptureLoopSubmission submission)
            {
                var result = submission.Result;
                var frame = result.Frame!;
                var readout = result.AcquisitionTiming?.ReadoutCompletedUtc ?? frame.TimestampUtc + frame.Metadata.Exposure;
                var start = submission.Request.RequestedStartUtc;
                return new(CaptureCadenceMode.MinimumStartInterval, CaptureStartReason.DeadlineReached,
                    AutomaticControlOwnership.Disabled, AutomaticControlOwnership.Disabled, null, start, null, null,
                    new(readout, readout, frame.Metadata.Exposure, frame.Metadata.Gain,
                        frame.Metadata.Exposure, frame.Metadata.Gain, CaptureControlDecisionReason.Disabled), readout)
                {
                    ScheduleAdmission = new(CaptureScheduleAdmissionEvidence.CurrentSchemaVersion,
                        active.RevisionId, active.ScheduleSha256, capturedSha256, "night",
                        CaptureScheduleAdmissionReason.WeeklyWindow, CaptureScheduleIntervalSource.WeeklyWindow,
                        start, epoch, epoch.AddHours(1), "weekly", "fixture-v1", new string('A', 64), new string('B', 64),
                        location.LocationId, location.Version)
                };
            }
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow("{invalid-json")]
    [DataRow("{\"configuration\":null,\"submission\":null}")]
    public async Task CaptureTimeRig_MalformedChecksummedEnvelopeQuarantinesTarget(string context)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-context-invalid", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var configuration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(provider, configuration,
                new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero)).ConfigureAwait(false);
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var update = connection.CreateCommand())
            {
                var malformed = Encoding.UTF8.GetBytes(context);
                update.CommandText = "UPDATE capture_lane_contexts SET context_json = $json, context_sha256 = $sha WHERE raw_capture_row_id = (SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence = 3);";
                update.Parameters.AddWithValue("$json", malformed);
                update.Parameters.AddWithValue("$sha", Convert.ToHexString(SHA256.HashData(malformed)));
                Assert.AreEqual(1, await update.ExecuteNonQueryAsync().ConfigureAwait(false));
            }
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 3; index++)
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using var verify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("transient-runtime.load-invalid", await ScalarStringAsync(verify,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task CaptureTimeRig_LegacyEnvelopeNormalizesWithoutRejectingOriginalRigHash()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-legacy-rig", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var baseline = CreateConfiguration();
            var configuration = baseline with
            {
                Rig = baseline.Rig with
                {
                    ControlPolicy = new CameraControlPolicy
                    {
                        AutoExposure = CameraFeatureDirective.Enabled,
                        AutoGain = CameraFeatureDirective.Disabled
                    }
                },
                Pipeline = baseline.Pipeline
            };
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(provider, configuration,
                new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero)).ConfigureAwait(false);

            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            {
                var contexts = new List<(long RowId, byte[] Json)>();
                using (var query = connection.CreateCommand())
                {
                    query.CommandText = "SELECT raw_capture_row_id, context_json FROM capture_lane_contexts;";
                    using var reader = await query.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false))
                        contexts.Add((reader.GetInt64(0),
                            await reader.GetFieldValueAsync<byte[]>(1).ConfigureAwait(false)));
                }
                Assert.HasCount(5, contexts);
                foreach (var (rowId, json) in contexts)
                {
                    var envelope = JsonNode.Parse(json)!.AsObject();
                    var captured = envelope["configuration"]!.AsObject();
                    captured["processingSteps"] = captured["pipeline"]!["steps"]!.DeepClone();
                    captured["pipeline"] = null;
                    var legacyJson = Encoding.UTF8.GetBytes(envelope.ToJsonString());
                    using var update = connection.CreateCommand();
                    update.CommandText = "UPDATE capture_lane_contexts SET context_json = $json, context_sha256 = $sha WHERE raw_capture_row_id = $row;";
                    update.Parameters.AddWithValue("$json", legacyJson);
                    update.Parameters.AddWithValue("$sha", Convert.ToHexString(SHA256.HashData(legacyJson)));
                    update.Parameters.AddWithValue("$row", rowId);
                    Assert.AreEqual(1, await update.ExecuteNonQueryAsync().ConfigureAwait(false));
                }
            }

            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            var frames = await provider.GetRequiredService<SqliteTransientRuntimeStore>()
                .LoadWindowAsync(configuration.AgentId!, 3, [-2, -1, 0, 1, 2], CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var frame in frames.Values)
            {
                var normalized = frame.CaptureConfiguration!;
                Assert.AreEqual(CameraRigProfileIdentity.ComputeSha256(configuration.Rig),
                    frame.Manifest.Descriptor.Profiles.Rig.Sha256);
                Assert.AreNotEqual(frame.Manifest.Descriptor.Profiles.Rig.Sha256,
                    CameraRigProfileIdentity.ComputeSha256(normalized.Rig));
                Assert.AreEqual(AutomaticControlOwnership.HostMetered, normalized.Rig.ControlPolicy!.ExposureControl);
                Assert.AreEqual(AutomaticControlOwnership.Disabled, normalized.Rig.ControlPolicy.GainControl);
                Assert.IsNull(normalized.ProcessingSteps);
                Assert.AreEqual(CapturePipelineSchemaVersions.LegacyV1, normalized.Pipeline!.SchemaVersion);
                CollectionAssert.AreEquivalent(configuration.Pipeline.Steps.Select(static step => step.Id).ToArray(),
                    normalized.Pipeline.Steps.Select(static step => step.Id).ToArray());
            }
            for (var index = 1; index < 5; index++)
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using var verify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-scan' AND state = 'succeeded';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(TransientOperatingMode.Edge, "finalized")]
    public async Task VirtualSkyEvent_ConvergesToModeSpecificDurableState(
        TransientOperatingMode mode,
        string expectedPhase)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-events", Guid.NewGuid().ToString("N"));
        try
        {
            var values = new Dictionary<string, string?>
            {
                ["CameraAgent:RawIngressRoot"] = root,
                ["CameraAgent:TransientDetection:Mode"] = mode.ToString(),
                ["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100"
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ICelestialCatalog>(new InMemoryCelestialCatalog([]));
            services.AddSiloTestInfrastructure(configuration);
            using var provider = services.BuildServiceProvider();
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var iteration = 0; iteration < 16; iteration++)
            {
                var worked = await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false) ||
                    await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false);
                if (!worked)
                {
                    break;
                }
            }

            using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}");
            await connection.OpenAsync().ConfigureAwait(false);
            var reasons = await ScalarStringAsync(
                connection,
                "SELECT COALESCE(group_concat(failure_reason, ','), 'none') FROM transient_worker_frames;")
                .ConfigureAwait(false);
            Assert.IsGreaterThanOrEqualTo(1L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false), reasons);
            Assert.AreEqual(expectedPhase, await ScalarStringAsync(
                connection, "SELECT phase FROM transient_candidates ORDER BY created_unix_ms LIMIT 1;").ConfigureAwait(false));
            if (mode == TransientOperatingMode.Edge)
            {
                Assert.AreEqual(1L, await ScalarAsync(
                    connection, "SELECT COUNT(*) FROM transient_candidates WHERE finalization_payload IS NOT NULL;").ConfigureAwait(false));
            }
            else
            {
                Assert.AreEqual(1L, await ScalarAsync(
                    connection, "SELECT COUNT(*) FROM transient_candidates WHERE submission_payload IS NOT NULL AND source_hold_released = 0;").ConfigureAwait(false));
            }
            using var targetQuery = connection.CreateCommand();
            targetQuery.CommandText = """
                SELECT raw.capture_id FROM raw_captures raw
                JOIN transient_worker_candidates candidate ON candidate.target_raw_capture_row_id = raw.raw_capture_row_id
                ORDER BY candidate.allocated_unix_ms LIMIT 1;
                """;
            var targetId = Guid.ParseExact((string)(await targetQuery.ExecuteScalarAsync().ConfigureAwait(false))!, "N");
            var runEvents = await provider.GetRequiredService<ITransientRuntimeManagement>()
                .ReadCaptureStageEventsAsync(targetId, CancellationToken.None).ConfigureAwait(false);
            var runtime = provider.GetRequiredService<ITransientRuntimeManagement>();
            var other = Guid.NewGuid();
            var links = await runtime.ReadCaptureCandidateIdsAsync([targetId, other, targetId], CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(runEvents.Select(static stage => stage.CandidateId).OfType<Guid>().Distinct().ToArray(),
                links[targetId].ToArray());
            Assert.IsEmpty(links[other]);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await runtime.ReadCaptureCandidateIdsAsync(new Guid[101], CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            var expiryEvidence = await provider.GetRequiredService<SqliteTransientRuntimeStore>()
                .ReadCompletedNoDetectionAsync([targetId.ToString("N")], CancellationToken.None).ConfigureAwait(false);
            Assert.IsEmpty(expiryEvidence, "A durable candidate must never qualify for shortened expiry.");
            Assert.IsTrue(runEvents.Any(static stage => stage.StageKey == "frame-staged"));
            Assert.IsTrue(runEvents.Any(static stage => stage.StageKey == "candidate-allocated"));
            Assert.IsTrue(runEvents.Any(static stage => stage.StageKey == "candidate-persisted"));
            Assert.IsTrue(runEvents.Any(stage => stage.StageKey == (mode == TransientOperatingMode.Edge ? "event-finalized" : "relay-pending")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task Edge_NoEventVirtualSkyFramesDrainWithoutCandidateAndRetainOnlyCausalHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var values = new Dictionary<string, string?>
            {
                ["CameraAgent:RawIngressRoot"] = root,
                ["CameraAgent:TransientDetection:Mode"] = "Edge",
                ["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100"
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ICelestialCatalog>(new InMemoryCelestialCatalog([]));
            services.AddSiloTestInfrastructure(configuration);
            using var provider = services.BuildServiceProvider();
            var cameraConfiguration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch).ConfigureAwait(false);

            var runtime = provider.GetRequiredService<ITransientRuntimeManagement>();
            using (var probe = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}"))
            {
                await probe.OpenAsync().ConfigureAwait(false);
                using var captureCommand = probe.CreateCommand();
                captureCommand.CommandText = "SELECT capture_id FROM raw_captures ORDER BY capture_sequence LIMIT 1;";
                var captureId = Guid.ParseExact((string)(await captureCommand.ExecuteScalarAsync().ConfigureAwait(false))!, "N");
                var recorded = await runtime.ReadCaptureRunAsync(captureId, CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(recorded);
                Assert.AreEqual("pending", recorded.WorkState);
                Assert.AreEqual(0, recorded.CandidateCount);
                Assert.IsNull(await runtime.ReadCaptureRunAsync(Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false));
            }

            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 5; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}");
            await connection.OpenAsync().ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-scan' AND state = 'succeeded';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'candidate-allocated';").ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-scan' AND state = 'not-succeeded' AND candidate_id = '';").ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'history';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait');").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE causal_succeeded = 0;").ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE causal_succeeded = 1;").ConfigureAwait(false));
            Assert.IsFalse(await provider.GetRequiredService<SqliteTransientRuntimeStore>()
                .IsCausalWindowCompleteAsync(
                    "transient-runtime-agent", 3, CancellationToken.None).ConfigureAwait(false));

            // The operations outcome read reports each capture newest first: the two frames without both prior
            // frames were not assessed, and the three with a full causal window succeeded without a candidate.
            var outcomes = await runtime.ReadRecentCaptureOutcomesAsync(
                TransientCaptureOutcome.MaximumPageSize, CancellationToken.None).ConfigureAwait(false);
            Assert.HasCount(5, outcomes);
            var sequences = outcomes.Select(static outcome => outcome.CaptureSequence).ToArray();
            CollectionAssert.AreEqual(sequences.OrderDescending().ToArray(), sequences);
            Assert.IsTrue(outcomes.Take(3).All(static outcome =>
                outcome.CausalSucceeded == true && outcome.CandidateCount == 0 &&
                outcome.Reason == TransientCandidateExtractionReasonCodes.NoCandidate));
            Assert.IsTrue(outcomes.Skip(3).All(static outcome =>
                outcome.CausalSucceeded == false && outcome.Reason == "causal-context-pending"));
            var expiryEvidence = await provider.GetRequiredService<SqliteTransientRuntimeStore>().ReadCompletedNoDetectionAsync(
                [.. outcomes.Select(static outcome => outcome.CaptureId.ToString("N")), Guid.NewGuid().ToString("N")],
                CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { outcomes.Single(static outcome => outcome.CaptureSequence == 3).CaptureId.ToString("N") },
                expiryEvidence.ToArray(), "Only the completed negative with retired detector history can authorize early expiry.");
            var newest = await runtime.ReadRecentCaptureOutcomesAsync(2, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                outcomes.Take(2).Select(static outcome => outcome.CaptureId).ToArray(),
                newest.Select(static outcome => outcome.CaptureId).ToArray());
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
                await runtime.ReadRecentCaptureOutcomesAsync(0, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
                await runtime.ReadRecentCaptureOutcomesAsync(
                    TransientCaptureOutcome.MaximumPageSize + 1, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Edge_CandidateLimitCompletesFrameWithoutQuarantineAndReportsOnlyWaitingCaptures(bool required)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-candidate-limit", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root, required: required);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(width: 320, height: 320);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7, crowdedFrameCandidates: 49).ConfigureAwait(false);
            var stagedBacklog = (await provider.GetRequiredService<ICaptureLaneStore>()
                .ReadBacklogsAsync(CancellationToken.None).ConfigureAwait(false))
                .Single(static lane => lane.Lane == "transient");
            Assert.AreEqual(required, stagedBacklog.Required);
            CollectionAssert.AreEqual(
                new long[] { 5, 6, 7 },
                stagedBacklog.PendingCaptures!.Select(static capture => capture.CaptureSequence).ToArray());
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 7; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            var transientBacklog = (await provider.GetRequiredService<ICaptureLaneStore>()
                .ReadBacklogsAsync(CancellationToken.None).ConfigureAwait(false))
                .Single(static lane => lane.Lane == "transient");
            var pendingCaptures = transientBacklog.PendingCaptures
                ?? throw new AssertFailedException("Transient pending capture identities are required.");
            long[] waiting = required ? [6, 7] : [];
            CollectionAssert.AreEqual(
                waiting,
                pendingCaptures.Select(static capture => capture.CaptureSequence).ToArray());
            Assert.IsTrue(pendingCaptures.All(static capture =>
                capture.AgentId == "transient-runtime-agent"));
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, CancellationToken.None).ConfigureAwait(false);
            var operations = await provider.GetRequiredService<CameraAgentOperationsSummaryProvider>()
                .GetAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(0L, operations.RawIngress.Value.PendingCount);
            Assert.AreEqual(waiting.LongLength, operations.CaptureLanes.Value.PendingCount);
            CollectionAssert.AreEqual(
                waiting,
                operations.CaptureLanes.Value.Lanes.Single(static lane => lane.Name == "transient")
                    .PendingCaptures.Select(static capture => capture.CaptureSequence).ToArray());

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            var reasons = await ScalarStringAsync(connection,
                "SELECT COALESCE(group_concat(failure_reason, ','), 'none') FROM transient_worker_frames;")
                .ConfigureAwait(false);
            var candidateCount = await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;")
                .ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE failure_reason = 'transient-extraction.candidate-limit' AND state = 'completed';")
                .ConfigureAwait(false), $"{reasons}; candidates={candidateCount}");
            Assert.AreEqual(0L, candidateCount);
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_capture_work WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_capture_work w JOIN transient_worker_frames f USING(raw_capture_row_id) WHERE f.failure_reason = 'transient-extraction.candidate-limit' AND w.state = 'completed';")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM raw_captures r JOIN transient_worker_frames f USING(raw_capture_row_id) WHERE f.failure_reason = 'transient-extraction.candidate-limit' AND r.retention_hold != 0;")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Hybrid_InputLevelsInvalid_AuditedAbandonReleasesOnlyExactBlockingHold()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-operator", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root, mode: TransientOperatingMode.Edge);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(
                provider, cameraConfiguration, epoch, frameCount: 5, invalidLevels: true).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            var runtime = provider.GetRequiredService<ITransientRuntimeManagement>();
            var pageSizeError = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => runtime
                .ReadQuarantinePageAsync(0, null, CancellationToken.None).AsTask()).ConfigureAwait(false);
            var cursorError = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => runtime
                .ReadQuarantinePageAsync(10, new(1, 0), CancellationToken.None).AsTask()).ConfigureAwait(false);
            Assert.AreEqual("pageSize", pageSizeError.ParamName);
            Assert.AreEqual("cursor", cursorError.ParamName);
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var initial = await runtime.ReadQuarantinePageAsync(10, null, CancellationToken.None).ConfigureAwait(false);
            var blocked = initial.Items.Single();
            Assert.AreEqual(3L, blocked.CaptureSequence);
            Assert.AreEqual("transient-runtime.input-levels-invalid", blocked.FailureReason);
            Assert.AreEqual("completed", blocked.OuterLaneState);
            Assert.AreEqual("quarantined", blocked.WorkState);
            Assert.AreEqual("quarantined", blocked.FrameState);
            Assert.IsTrue(blocked.RetentionHold);

            string payloadPath;
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var payload = connection.CreateCommand())
            {
                payload.CommandText = "SELECT payload_relative_path FROM raw_captures WHERE raw_capture_row_id = $raw;";
                payload.Parameters.AddWithValue("$raw", blocked.RawCaptureRowId);
                payloadPath = Path.Combine(root, Convert.ToString(
                    await payload.ExecuteScalarAsync().ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture)!.Replace('/', Path.DirectorySeparatorChar));
            }
            var retainedBytes = await File.ReadAllBytesAsync(payloadPath).ConfigureAwait(false);
            var changedBytes = retainedBytes.ToArray();
            changedBytes[0] ^= 0xFF;
            await File.WriteAllBytesAsync(payloadPath, changedBytes).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    Target(blocked), "payload-mismatch-key", "owner-id", "operator-approved-loss",
                    CancellationToken.None).AsTask()).ConfigureAwait(false);
            await File.WriteAllBytesAsync(payloadPath, retainedBytes).ConfigureAwait(false);

            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var activeLease = connection.CreateCommand())
            {
                activeLease.CommandText = """
                    UPDATE capture_lane_work
                    SET state = 'leased', lease_token = 'target-token', lease_owner = 'target-worker',
                        lease_expires_unix_ms = 9999999999999
                    WHERE work_id = $work;
                    """;
                activeLease.Parameters.AddWithValue("$work", blocked.OuterLaneWorkId);
                Assert.AreEqual(1, await activeLease.ExecuteNonQueryAsync().ConfigureAwait(false));
            }
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    Target(blocked), "active-lease-key", "owner-id", "operator-approved-loss",
                    CancellationToken.None).AsTask()).ConfigureAwait(false);
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var restore = connection.CreateCommand())
            {
                restore.CommandText = """
                    UPDATE capture_lane_work
                    SET state = 'completed', lease_token = NULL, lease_owner = NULL,
                        lease_expires_unix_ms = NULL, updated_unix_ms = $updated
                    WHERE work_id = $work;
                    """;
                restore.Parameters.AddWithValue("$updated", blocked.OuterLaneUpdatedUtc.ToUnixTimeMilliseconds());
                restore.Parameters.AddWithValue("$work", blocked.OuterLaneWorkId);
                Assert.AreEqual(1, await restore.ExecuteNonQueryAsync().ConfigureAwait(false));
            }

            var unrelatedFrame = await store.ReadFrameAsync(
                (await store.ReadNextAsync(CancellationToken.None).ConfigureAwait(false))!.RawCaptureRowId,
                CancellationToken.None).ConfigureAwait(false);
            await store.QuarantineAsync(
                unrelatedFrame.RawCaptureRowId, "unrelated-quarantine", CancellationToken.None).ConfigureAwait(false);
            var firstPage = await runtime.ReadQuarantinePageAsync(1, null, CancellationToken.None).ConfigureAwait(false);
            Assert.HasCount(1, firstPage.Items);
            Assert.IsNotNull(firstPage.NextCursor);
            var secondPage = await runtime.ReadQuarantinePageAsync(
                1, firstPage.NextCursor, CancellationToken.None).ConfigureAwait(false);
            Assert.HasCount(1, secondPage.Items);
            Assert.AreNotEqual(firstPage.Items[0].RawCaptureRowId, secondPage.Items[0].RawCaptureRowId);
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var lease = connection.CreateCommand())
            {
                lease.CommandText = """
                    UPDATE capture_lane_work
                    SET state = 'leased', lease_token = 'unrelated-token', lease_owner = 'unrelated-worker',
                        lease_expires_unix_ms = 9999999999999
                    WHERE lane_name = 'transient' AND capture_sequence = 5;
                    """;
                Assert.AreEqual(1, await lease.ExecuteNonQueryAsync().ConfigureAwait(false));
            }

            var target = Target(blocked);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    target with { ExternalOwnershipEvidence = null }, "missing-ownership-key", "owner-id",
                    "operator-approved-loss", CancellationToken.None).AsTask()).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    target with { ExternalOwnershipEvidence = new("d331-0821084607", "not-a-sha", true) },
                    "malformed-ownership-key", "owner-id", "operator-approved-loss",
                    CancellationToken.None).AsTask()).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<QuarantineOperationCollisionException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    target with { CaptureSequence = 99 }, "mismatch-key", "owner-id",
                    "operator-approved-loss", CancellationToken.None).AsTask()).ConfigureAwait(false);

            var receipts = await Task.WhenAll(
                runtime.AbandonQuarantinedCaptureAsync(
                    target, "runtime-abandon-key", "owner-id", "operator-approved-loss", CancellationToken.None).AsTask(),
                runtime.AbandonQuarantinedCaptureAsync(
                    target, "runtime-abandon-key", "owner-id", "operator-approved-loss", CancellationToken.None).AsTask())
                .ConfigureAwait(false);
            CollectionAssert.AreEquivalent(
                new[] { TransientRuntimeOperationDisposition.Applied, TransientRuntimeOperationDisposition.Duplicate },
                receipts.Select(static receipt => receipt.Disposition).ToArray());
            Assert.AreEqual(receipts[0].CompletedUtc, receipts[1].CompletedUtc);
            Assert.AreEqual("d331-0821084607", receipts[0].DeploymentRunId);
            Assert.AreEqual(new string('D', 64), receipts[0].InventorySha256);
            await Assert.ThrowsExactlyAsync<QuarantineOperationCollisionException>(() => runtime
                .AbandonQuarantinedCaptureAsync(
                    target with
                    {
                        ExternalOwnershipEvidence = new("d331-0821084608", new string('E', 64), true)
                    },
                    "runtime-abandon-key", "owner-id", "operator-approved-loss",
                    CancellationToken.None).AsTask()).ConfigureAwait(false);

            using var verify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(verify, """
                SELECT COUNT(*) FROM transient_runtime_operations
                WHERE idempotency_key = 'runtime-abandon-key' AND actor = 'owner-id'
                  AND reason_code = 'operator-approved-loss' AND expected_failure_reason = 'transient-runtime.input-levels-invalid'
                  AND deployment_run_id = 'd331-0821084607' AND inventory_sha256 = 'DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD'
                  AND legacy_ownership_externally_established = 1;
                """).ConfigureAwait(false));
            Assert.AreEqual("abandoned", await ScalarStringAsync(verify,
                "SELECT state FROM transient_capture_work WHERE raw_capture_row_id = " + blocked.RawCaptureRowId + ";").ConfigureAwait(false));
            Assert.AreEqual("abandoned", await ScalarStringAsync(verify,
                "SELECT state FROM transient_worker_frames WHERE raw_capture_row_id = " + blocked.RawCaptureRowId + ";").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(verify,
                "SELECT retention_hold FROM raw_captures WHERE raw_capture_row_id = " + blocked.RawCaptureRowId + ";").ConfigureAwait(false));
            Assert.AreEqual("quarantined", await ScalarStringAsync(verify,
                "SELECT state FROM transient_capture_work WHERE raw_capture_row_id = " + unrelatedFrame.RawCaptureRowId + ";").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(verify,
                "SELECT retention_hold FROM raw_captures WHERE raw_capture_row_id = " + unrelatedFrame.RawCaptureRowId + ";").ConfigureAwait(false));
            Assert.AreEqual("leased", await ScalarStringAsync(verify,
                "SELECT state FROM capture_lane_work WHERE lane_name = 'transient' AND capture_sequence = 5;").ConfigureAwait(false));
            using (var removeAudit = verify.CreateCommand())
            {
                removeAudit.CommandText = "DELETE FROM transient_runtime_operations WHERE idempotency_key = 'runtime-abandon-key';";
                Assert.AreEqual(1, await removeAudit.ExecuteNonQueryAsync().ConfigureAwait(false));
            }
            var unsafeBacklog = (await provider.GetRequiredService<ICaptureLaneStore>()
                .ReadBacklogsAsync(CancellationToken.None).ConfigureAwait(false))
                .Single(static lane => lane.Lane == "transient");
            Assert.IsGreaterThanOrEqualTo(2L, unsafeBacklog.QuarantineCount);
            using var holdVerify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(holdVerify,
                "SELECT retention_hold FROM raw_captures WHERE raw_capture_row_id = " + blocked.RawCaptureRowId + ";").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Column names come only from the fixed malformed-audit test matrix; values are parameterized.")]
    public async Task MalformedAbandonmentAudit_RestoresHoldAndProjectsQuarantine()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-malformed-audit", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root, mode: TransientOperatingMode.Edge);
            var cameraConfiguration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(
                provider, cameraConfiguration, new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero),
                frameCount: 5, invalidLevels: true).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            var runtime = provider.GetRequiredService<ITransientRuntimeManagement>();
            var blocked = (await runtime.ReadQuarantinePageAsync(10, null, CancellationToken.None).ConfigureAwait(false))
                .Items.Single();
            var target = Target(blocked);
            await runtime.AbandonQuarantinedCaptureAsync(
                target, "malformed-audit-key", "owner-id", "operator-approved-loss", CancellationToken.None)
                .ConfigureAwait(false);
            string receiptIdentity;
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            {
                receiptIdentity = await ScalarStringAsync(
                    connection,
                    "SELECT receipt_identity_sha256 FROM transient_runtime_operations WHERE idempotency_key = 'malformed-audit-key';")
                    .ConfigureAwait(false);
            }

            var evidence = target.ExternalOwnershipEvidence!;
            (string Column, object Bad, object Good)[] mutations =
            [
                ("outer_lane_work_id", target.OuterLaneWorkId + 1000, target.OuterLaneWorkId),
                ("agent_id", "wrong-agent", target.AgentId),
                ("capture_id", Guid.NewGuid().ToString("N"), target.CaptureId.ToString("N")),
                ("artifact_id", Guid.NewGuid().ToString("N"), target.ArtifactId.ToString("N")),
                ("manifest_sha256", new string('E', 64), target.ManifestSha256),
                ("processing_profile_sha256", new string('E', 64), target.ProcessingProfileSha256),
                ("expected_outer_lane_state", "quarantined", target.ExpectedOuterLaneState),
                ("expected_work_state", "completed", target.ExpectedWorkState),
                ("action", "replay", "abandon"),
                ("deployment_run_id", "wrong-run", evidence.DeploymentRunId),
                ("inventory_sha256", new string('E', 64), evidence.InventorySha256),
                ("legacy_ownership_externally_established", 0, 1),
                ("actor", "wrong-owner", "owner-id"),
                ("reason_code", "configuration-corrected", "operator-approved-loss"),
                ("receipt_identity_sha256", new string('E', 64), receiptIdentity)
            ];

            foreach (var mutation in mutations)
            {
                using (var connection = await OpenAsync(root).ConfigureAwait(false))
                using (var corrupt = connection.CreateCommand())
                {
                    corrupt.CommandText = $"""
                        PRAGMA foreign_keys = OFF;
                        PRAGMA ignore_check_constraints = ON;
                        UPDATE transient_runtime_operations SET {mutation.Column} = $value
                        WHERE idempotency_key = 'malformed-audit-key';
                        UPDATE raw_captures SET retention_hold = 0 WHERE raw_capture_row_id = $raw;
                        """;
                    corrupt.Parameters.AddWithValue("$value", mutation.Bad);
                    corrupt.Parameters.AddWithValue("$raw", target.RawCaptureRowId);
                    await corrupt.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                var backlog = (await provider.GetRequiredService<ICaptureLaneStore>()
                    .ReadBacklogsAsync(CancellationToken.None).ConfigureAwait(false))
                    .Single(static lane => lane.Lane == "transient");
                Assert.IsGreaterThanOrEqualTo(1L, backlog.QuarantineCount, mutation.Column);
                await Assert.ThrowsExactlyAsync<QuarantineOperationCollisionException>(() => runtime
                    .AbandonQuarantinedCaptureAsync(
                        target, "malformed-audit-key", "owner-id", "operator-approved-loss",
                        CancellationToken.None).AsTask()).ConfigureAwait(false);
                using (var verify = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual(1L, await ScalarAsync(verify,
                        $"SELECT retention_hold FROM raw_captures WHERE raw_capture_row_id = {target.RawCaptureRowId};")
                        .ConfigureAwait(false), mutation.Column);
                    using var restore = verify.CreateCommand();
                    restore.CommandText = $"""
                        PRAGMA foreign_keys = OFF;
                        PRAGMA ignore_check_constraints = ON;
                        UPDATE transient_runtime_operations SET {mutation.Column} = $value
                        WHERE idempotency_key = 'malformed-audit-key';
                        """;
                    restore.Parameters.AddWithValue("$value", mutation.Good);
                    await restore.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task RuntimeInitializationRequiresRawIngressAndCanRetryAfterBootstrap()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-bootstrap", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var runtime = provider.GetRequiredService<SqliteTransientRuntimeStore>();

            var missingIngress = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                runtime.InitializeAsync(CancellationToken.None).AsTask()).ConfigureAwait(false);
            StringAssert.Contains(missingIngress.Message, "must initialize before transient runtime state", StringComparison.Ordinal);
            Assert.IsFalse(File.Exists(Path.Combine(root, "journal", "raw-ingress.db")));

            await provider.GetRequiredService<IRawCaptureIngress>()
                .InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var quarantine = await runtime.ReadQuarantinePageAsync(10, null, CancellationToken.None).ConfigureAwait(false);
            Assert.IsEmpty(quarantine.Items);
            Assert.IsNull(quarantine.NextCursor);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task RuntimeReadFrameDistinguishesExistingAndMissingRawCaptures()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-missing-frame", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var configuration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            await StageVirtualFramesAsync(provider, configuration, epoch, frameCount: 1).ConfigureAwait(false);
            var runtime = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            await runtime.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            var rowId = await ScalarAsync(connection, "SELECT raw_capture_row_id FROM raw_captures;").ConfigureAwait(false);

            var frame = await runtime.ReadFrameAsync(rowId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(rowId, frame.RawCaptureRowId);
            Assert.AreEqual(configuration.AgentId, frame.AgentId);

            var missingFrame = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                runtime.ReadFrameAsync(rowId + 1, CancellationToken.None).AsTask()).ConfigureAwait(false);
            Assert.AreEqual("Transient runtime target no longer exists.", missingFrame.Message);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task RawIngressV10_DoesNotCreateRuntimeOperationAuditSchema()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-current-migration", Guid.NewGuid().ToString("N"));
        try
        {
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>()
                    .InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            }
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var downgrade = connection.CreateCommand())
            {
                downgrade.CommandText = """
                    DROP INDEX ix_transient_runtime_operations_target;
                    DROP TABLE transient_runtime_operations;
                    PRAGMA user_version = 10;
                    """;
                await downgrade.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using var restarted = CreateProvider(root);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarted
                .GetRequiredService<IRawCaptureIngress>()
                .InitializeAsync(CancellationToken.None).AsTask()).ConfigureAwait(false);
            using var verify = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(10L, await ScalarAsync(verify, "PRAGMA user_version;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM pragma_table_info('transient_runtime_operations');").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_transient_runtime_operations_target';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow("table")]
    [DataRow("index")]
    [DataRow("unique")]
    [DataRow("check")]
    [DataRow("strict")]
    [DataRow("foreign-key")]
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The test mutates the locally generated canonical schema with fixed replacements to exercise drift detection.")]
    public async Task CurrentRuntimeOperationSchemaDrift_FailsClosed(string drift)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-schema", Guid.NewGuid().ToString("N"));
        try
        {
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>()
                    .InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            }
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var command = connection.CreateCommand())
            {
                if (drift is "unique" or "check" or "strict" or "foreign-key")
                {
                    using var schema = connection.CreateCommand();
                    schema.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'transient_runtime_operations';";
                    var createSql = Convert.ToString(
                        await schema.ExecuteScalarAsync().ConfigureAwait(false),
                        System.Globalization.CultureInfo.InvariantCulture)!;
                    createSql = drift switch
                    {
                        "unique" => createSql.Replace(
                            "idempotency_key TEXT NOT NULL UNIQUE",
                            "idempotency_key TEXT NOT NULL",
                            StringComparison.Ordinal),
                        "check" => createSql.Replace(
                            "CHECK (action = 'abandon')",
                            "CHECK (action IN ('abandon', 'replay'))",
                            StringComparison.Ordinal),
                        "strict" => createSql.Replace(") STRICT", ")", StringComparison.Ordinal),
                        _ => createSql.Replace(
                            "FOREIGN KEY (outer_lane_work_id) REFERENCES capture_lane_work(work_id)",
                            "CHECK (outer_lane_work_id > 0)",
                            StringComparison.Ordinal)
                    };
                    command.CommandText = $"DROP INDEX ix_transient_runtime_operations_target; DROP TABLE transient_runtime_operations; {createSql}; CREATE INDEX ix_transient_runtime_operations_target ON transient_runtime_operations(raw_capture_row_id, operation_id DESC);";
                }
                else
                {
                    command.CommandText = drift == "table"
                        ? "DROP INDEX ix_transient_runtime_operations_target; DROP TABLE transient_runtime_operations;"
                        : "DROP INDEX ix_transient_runtime_operations_target; CREATE INDEX ix_transient_runtime_operations_target ON transient_runtime_operations(operation_id);";
                }
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using var restarted = CreateProvider(root);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => restarted
                .GetRequiredService<IRawCaptureIngress>()
                .InitializeAsync(CancellationToken.None).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Hybrid_BacklogProjectsActiveCentersAcrossDurableLayers()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-active-centers", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 6).ConfigureAwait(false);

            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            using (var command = connection.CreateCommand())
            {
                var candidateId = Guid.NewGuid().ToString("N");
                var eventId = Guid.NewGuid().ToString("N");
                command.CommandText = """
                    UPDATE transient_capture_work
                    SET state = 'completed'
                    WHERE raw_capture_row_id IN (
                        SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence < 6);
                    UPDATE transient_capture_work
                    SET state = 'candidate_persisted'
                    WHERE raw_capture_row_id IN (
                        SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence = 6);
                    UPDATE capture_lane_work
                    SET state = 'pending'
                    WHERE lane_name = 'transient' AND capture_sequence = 5;
                    INSERT INTO transient_event_identities(event_id, agent_id, created_unix_ms)
                    VALUES ($event, 'transient-runtime-agent', 1);
                    INSERT INTO transient_candidates(
                        candidate_id, event_id, agent_id, mode, required, reservation_identity_sha256,
                        state, phase, source_hold_released, timeout_unix_ms, created_unix_ms, updated_unix_ms)
                    VALUES ($candidate, $event, 'transient-runtime-agent', 'hybrid', 1, $identity,
                        'pending', 'handoff_pending', 0, 2, 1, 1);
                    INSERT INTO transient_candidate_sources(
                        candidate_id, source_ordinal, evidence_id, raw_capture_row_id,
                        source_schema, locator_schema, locator_kind, artifact_id, artifact_role,
                        artifact_variant, recipe_identity_sha256, checksum_sha256,
                        observation_started_utc_ticks, observation_ended_utc_ticks,
                        timing_quality, timing_source, timing_version)
                    SELECT $candidate, capture_sequence - 2, 'evidence-' || capture_sequence, raw_capture_row_id,
                           'source-v1', 'locator-v1', 0, raw_artifact_id, 0,
                           'source', $identity, payload_sha256,
                           capture_sequence, capture_sequence, 0, 'test', '1'
                    FROM raw_captures WHERE capture_sequence BETWEEN 2 AND 4;
                    """;
                command.Parameters.AddWithValue("$candidate", candidateId);
                command.Parameters.AddWithValue("$event", eventId);
                command.Parameters.AddWithValue("$identity", new string('A', 64));
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            var backlog = (await provider.GetRequiredService<ICaptureLaneStore>()
                .ReadBacklogsAsync(CancellationToken.None).ConfigureAwait(false))
                .Single(static lane => lane.Lane == "transient");
            var pendingCaptures = backlog.PendingCaptures
                ?? throw new AssertFailedException("Transient pending capture identities are required.");
            Assert.AreEqual(3L, backlog.PendingCount);
            CollectionAssert.AreEqual(
                new long[] { 4, 5, 6 },
                pendingCaptures.Select(static capture => capture.CaptureSequence).ToArray());
            Assert.IsTrue(pendingCaptures.All(static capture =>
                capture.AgentId == "transient-runtime-agent"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_OversizedBatchAdvancesCleanlyWhileSubsequentFramesCompleteAndRespectTemporaryBackpressure()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-oversized-batch", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            using var provider = CreateProvider(
                root,
                timeProvider: time,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 100_000_000);
            var configuration = CreateConfiguration(width: 320, height: 320);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);

            // Seq 1-2: warm-up context (0 candidates).
            // Seq 3 (exposure 1): 12 candidates (> OptionalMaximumPendingCount=8 -> impossible to fit atomically even on empty queue).
            // Seq 4 (exposure 2): 4 candidates (<= 8 -> completes immediately).
            // Seq 5 (exposure 3): 5 candidates (<= 8, but 4 + 5 = 9 > 8 while seq 4 is active -> temporary backpressure, then completes after seq 4 drains).
            await StageVirtualFramesAsync(
                provider,
                configuration,
                epoch,
                frameCount: 5,
                candidatesPerFrame: static index => index switch
                {
                    2 => (12, 0),
                    3 => (4, 16),
                    4 => (5, 24),
                    _ => (0, 0)
                }).ConfigureAwait(false);

            var worker = provider.GetRequiredService<TransientWorkerService>();
            var workerState = provider.GetRequiredService<TransientWorkerState>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

            // Exposure 1 (seq 3, 12 candidates > cap 8): transitions cleanly to explicit incomplete outcome with 0 reservations.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using (var check1 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual("history", await ScalarStringAsync(
                    check1,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    check1,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                    check1,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(check1, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(check1, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(check1, "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            }

            // Exposure 2 (seq 4, 4 candidates <= cap 8): completes normally and reserves all 4 candidates atomically.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using (var check2 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(1L, await ScalarAsync(
                    check2,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 4;")
                    .ConfigureAwait(false));
                Assert.AreEqual(4L, await ScalarAsync(check2, "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
            }

            // Exposure 3 (seq 5, 5 candidates <= cap 8, but 4 active + 5 new = 9 > cap 8): temporary backpressure keeps seq 5 queued with 0 partial reservations.
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.AreNotEqual(TransientWorkerAvailability.Unhealthy, workerState.Snapshot.Availability);
            using (var check3 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual("queued", await ScalarStringAsync(
                    check3,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 5;")
                    .ConfigureAwait(false));
                Assert.AreEqual(4L, await ScalarAsync(check3, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            }

            // Advance past candidate timeout and finalize seq 4's 4 candidates to release capacity.
            time.Advance(TimeSpan.FromMinutes(20));
            for (var index = 0; index < 4; index++)
            {
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            // Exposure 3 (seq 5) now fits atomically and completes normally; seq 3 retires to completed.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            for (var index = 0; index < 5; index++)
            {
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("completed", await ScalarStringAsync(
                finalConnection,
                "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                finalConnection,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (4, 5) AND f.causal_succeeded = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(9L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_candidates WHERE state != 'completed';")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_OversizedByteBatchCleansUpUnreservedAllocationsAndAdvancesSubsequentFrames()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-oversized-bytes", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Stage 4 frames under normal ingress limits (320x320 Mono16 = 204,800 bytes/frame; 3 context frames = 614,400 bytes).
            using (var stagingProvider = CreateProvider(root, timeProvider: time))
            {
                stagingProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    stagingProvider,
                    configuration,
                    epoch,
                    frameCount: 4,
                    candidatesPerFrame: static index => index == 2 ? (2, 0) : (0, 0)).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            // Run worker under OptionalMaximumPendingBytes = 500,000 (< 614,400 bytes for the 3 context sources).
            // Seq 3 has 2 candidates (<= 3 sources), exercising ReserveBatchAsync -> EnsureBatchCapacityAsync -> CompleteCausalCapacityOverflowAsync.
            using var provider = CreateProvider(
                root,
                timeProvider: time,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 500_000);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);

            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3 -> byte cap overflow
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4 -> no-candidate completes
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(
                connection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                connection,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                connection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 4;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_BoundaryCountBatchWithQueuedLaterFrameDoesNotDeadlockAndAdvancesLaterFrame()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-boundary-count", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            using var provider = CreateProvider(
                root,
                timeProvider: time,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 100_000_000);
            var configuration = CreateConfiguration(width: 320, height: 320);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);

            // Seq 1-2: warm-up history (0 candidates).
            // Seq 3: 8 candidates (equal to OptionalMaximumPendingCount=8), while Seq 4 (0 candidates) and Seq 5 (3 candidates) are already queued.
            // With Seq 4/5 queued behind Seq 3 and zero drainable reservations, Seq 3 cannot fit without violating cap 8 and must not deadlock the queue.
            await StageVirtualFramesAsync(
                provider,
                configuration,
                epoch,
                frameCount: 5,
                candidatesPerFrame: static index => index switch
                {
                    2 => (8, 0),
                    4 => (3, 16),
                    _ => (0, 0)
                }).ConfigureAwait(false);

            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

            // Seq 3 must advance cleanly to explicit capacity overflow rather than spinning in backpressure.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using (var afterSeq3 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual("history", await ScalarStringAsync(
                    afterSeq3,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq3,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                    afterSeq3,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(afterSeq3, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(afterSeq3, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
            }

            // Subsequent queued frames (Seq 4 and Seq 5) must progress and complete cleanly.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5 (3 candidates)
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (4, 5) AND f.causal_succeeded = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(finalConnection, "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(finalConnection, "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_TwoCandidateBatchAtExactByteCeilingWithHeldContextDoesNotStall()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-exact-byte-cap", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Stage exactly 3 frames (320x320 Mono16 = 204,800 bytes/frame; 3 held context frames = exact 614,400-byte ceiling), with NO later frame queued.
            using (var stagingProvider = CreateProvider(root, timeProvider: time))
            {
                stagingProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    stagingProvider,
                    configuration,
                    epoch,
                    frameCount: 3,
                    candidatesPerFrame: static index => index == 2 ? (2, 0) : (0, 0)).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            using var provider = CreateProvider(
                root,
                timeProvider: time,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 614_400);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);

            var worker = provider.GetRequiredService<TransientWorkerService>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

            // Confirm hard pressure (level 2) is latched by the 614,400-byte held context before Seq 3 runs.
            using (var beforeSeq3 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(2L, await ScalarAsync(
                    beforeSeq3,
                    "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            }

            // Seq 3 (2 candidates) must NOT stall across repeated polls when zero drainable reservations exist.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var afterSeq3 = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("history", await ScalarStringAsync(
                afterSeq3,
                "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                afterSeq3,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                afterSeq3,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(afterSeq3, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(afterSeq3, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
            Assert.AreEqual("completed", await ScalarStringAsync(
                afterSeq3,
                "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                afterSeq3,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(afterSeq3, "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Edge_SingleCandidateExceedingByteCeilingWithHeldSourcesDoesNotSucceed(bool preAllocateSlot)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-single-byte-cap", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Stage 4 frames under normal limits (320x320 Mono16 = 204,800 bytes/frame; 3 context sources = 614,400 bytes).
            // Seq 3 produces 1 candidate (<= 3 distinct sources, all 3 already held).
            using (var stagingProvider = CreateProvider(root, timeProvider: time))
            {
                stagingProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    stagingProvider,
                    configuration,
                    epoch,
                    frameCount: 4,
                    candidatesPerFrame: static index => index == 2 ? (1, 0) : (0, 0)).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            using var provider = CreateProvider(
                root,
                timeProvider: time,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 500_000);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);

            var worker = provider.GetRequiredService<TransientWorkerService>();
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

            if (preAllocateSlot)
            {
                // Pre-allocate the single candidate slot so ProcessFrameAsync bypasses the pre-allocation fast path
                // and exercises ReserveBatchAsync -> EnsureBatchCapacityAsync with all 3 sources already held.
                var seq3Frame = await store.ReadNextAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(seq3Frame);
                Assert.AreEqual(3L, seq3Frame.CaptureSequence);
                var now = time.GetUtcNow();
                _ = await store.AllocateBatchAsync(
                    seq3Frame.RawCaptureRowId,
                    [new TransientRuntimeCandidate(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        seq3Frame.RawCaptureRowId,
                        0,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        now,
                        false,
                        0,
                        now,
                        null,
                        null,
                        null)],
                    CancellationToken.None).ConfigureAwait(false);
            }

            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3 -> byte cap overflow
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4 -> no-candidate completes
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(
                connection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                connection,
                "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                connection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 4;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_LegacyPartialBatchWithSatelliteAdmissionMarkerRecoversWithoutStallingOrLosingEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-legacy-partial", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Simulate the legacy sequential reservation state:
            // Seq 1-2: warm-up history (0 candidates).
            // Seq 3: 9 allocated candidates under OptionalMaximumPendingCount=8, with 7 of 9 already reserved sequentially
            // and transient_worker_frames.failure_reason = SatelliteAdmissionPending.
            // Seq 4: 0 candidates. Seq 5: 2 candidates.
            Guid[] reservedCandidateIds;
            using (var legacyProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       optionalMaximumPendingCount: 16,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                legacyProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    legacyProvider,
                    configuration,
                    epoch,
                    frameCount: 5,
                    candidatesPerFrame: static index => index switch
                    {
                        2 => (9, 0),
                        4 => (2, 24),
                        _ => (0, 0)
                    }).ConfigureAwait(false);

                var legacyWorker = legacyProvider.GetRequiredService<TransientWorkerService>();
                var legacyStore = legacyProvider.GetRequiredService<SqliteTransientRuntimeStore>();
                var legacyJournal = (SqliteTransientCandidateJournal)legacyProvider.GetRequiredService<ITransientCandidateJournal>();
                var preparation = legacyProvider.GetRequiredService<TransientDetectorSourcePreparation>();
                var detector = legacyProvider.GetRequiredService<TransientDetectorRuntime>();
                var detectionOptions = legacyProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<CameraAgentHostOptions>>().Value.TransientDetection;

                Assert.IsTrue(await legacyWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await legacyWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

                var seq3Frame = await legacyStore.ReadNextAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(seq3Frame);
                Assert.AreEqual(3L, seq3Frame.CaptureSequence);

                var loaded = await legacyStore.LoadWindowAsync(
                    seq3Frame.AgentId, seq3Frame.CaptureSequence, [-2, -1, 0], CancellationToken.None).ConfigureAwait(false);
                var configurations = loaded.ToDictionary(static pair => pair.Key, _ => configuration);
                var inputs = preparation.Prepare(configurations, loaded, false);
                var sources = await detector.CreateSourcesAsync(inputs, detectionOptions, CancellationToken.None).ConfigureAwait(false);
                var background = TransientTemporalBackgroundFactory.Create(new TransientTemporalBackgroundRequest(
                    TransientTemporalBackgroundKind.CausalProvisional,
                    sources[0],
                    [sources[-2], sources[-1]],
                    [],
                    TimeSpan.FromSeconds(120)), CancellationToken.None);
                Assert.AreEqual(TransientTemporalBackgroundStatus.Produced, background.Status);

                var extractionOptions = TransientCandidateExtractionProfiles.EdgeCrowdedV1;
                var allocatedUtc = time.GetUtcNow();
                var slots = Enumerable.Range(0, extractionOptions.MaximumCandidates)
                    .Select(static _ => new TransientCandidateIdentitySlot(Guid.NewGuid(), Guid.NewGuid()))
                    .ToArray();
                var probe = TransientDetectorRuntime.Extract(
                    seq3Frame.AgentId,
                    allocatedUtc,
                    background.Product!,
                    sources,
                    slots,
                    extractionOptions,
                    centered: false,
                    CancellationToken.None);
                Assert.AreEqual(TransientCandidateExtractionStatus.Produced, probe.Status);
                Assert.HasCount(9, probe.Candidates);

                var allocated = await legacyStore.AllocateBatchAsync(
                    seq3Frame.RawCaptureRowId,
                    probe.Candidates.Select((candidate, ordinal) => new TransientRuntimeCandidate(
                        candidate.CandidateId,
                        candidate.EventId,
                        seq3Frame.RawCaptureRowId,
                        ordinal,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        allocatedUtc,
                        false,
                        0,
                        allocatedUtc,
                        null,
                        null,
                        null)).ToArray(),
                    CancellationToken.None,
                    requestSatelliteAdmission: true).ConfigureAwait(false);
                Assert.HasCount(9, allocated);

                var canonical = TransientDetectorRuntime.Extract(
                    seq3Frame.AgentId,
                    allocated[0].AllocatedUtc,
                    background.Product!,
                    sources,
                    slots,
                    extractionOptions,
                    centered: false,
                    CancellationToken.None);
                Assert.AreEqual(TransientCandidateExtractionStatus.Produced, canonical.Status);
                Assert.IsNotNull(canonical.Descriptor);

                var orderedSources = canonical.Descriptor.OrderedSources.Select(static s => s.Source).ToArray();
                var extractionBytes = TransientCandidateExtractionJson.Serialize(canonical.Descriptor);
                var extractionSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(extractionBytes));

                // Reserve 7 of 9 sequentially: persist 0..5 fully, leave slot 6 reserved-only (simulating a mid-loop crash).
                reservedCandidateIds = allocated.Take(7).Select(static c => c.CandidateId).ToArray();
                for (var index = 0; index < 7; index++)
                {
                    var slot = allocated[index];
                    var candidate = canonical.Descriptor.Candidates[index];
                    _ = await legacyJournal.ReserveAsync(
                        new TransientCandidateReservation(slot.CandidateId, slot.EventId, seq3Frame.AgentId, orderedSources),
                        CancellationToken.None).ConfigureAwait(false);
                    if (index < 6)
                    {
                        await legacyStore.PersistCausalExtractionAsync(
                            slot.CandidateId, extractionBytes, extractionSha256, CancellationToken.None).ConfigureAwait(false);
                        _ = await legacyJournal.PersistCandidateAsync(
                            slot.CandidateId, slot.EventId, candidate, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            SqliteConnection.ClearAllPools();

            using (var beforeRestart = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(7L, await ScalarAsync(beforeRestart, "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
                Assert.AreEqual(9L, await ScalarAsync(beforeRestart, "SELECT COUNT(*) FROM transient_worker_candidates;").ConfigureAwait(false));
                Assert.AreEqual(SqliteTransientRuntimeStore.SatelliteAdmissionPending, await ScalarStringAsync(
                    beforeRestart,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
            }

            // Reopen with the batch worker under OptionalMaximumPendingCount = 8 and causalSatellites enabled.
            using var restartedProvider = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: true,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 100_000_000);
            restartedProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var restartedWorker = restartedProvider.GetRequiredService<TransientWorkerService>();

            // Seq 3 settles cleanly to explicit capacity overflow, clearing SatelliteAdmissionPending and preserving all 7 durable reservations.
            Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            using (var afterSeq3 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual("history", await ScalarStringAsync(
                    afterSeq3,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq3,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual("transient-runtime.batch-capacity-exceeded", await ScalarStringAsync(
                    afterSeq3,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(7L, await ScalarAsync(
                    afterSeq3,
                    "SELECT COUNT(*) FROM transient_candidates WHERE candidate_payload IS NOT NULL AND source_hold_released = 0;")
                    .ConfigureAwait(false));
                Assert.AreEqual(7L, await ScalarAsync(
                    afterSeq3,
                    "SELECT COUNT(*) FROM transient_worker_candidates WHERE causal_extraction_json IS NOT NULL;")
                    .ConfigureAwait(false));
            }

            // Seq 4 (0 candidates) proceeds immediately; Seq 5 (2 candidates: 7 active + 2 = 9 > 8) waits in temporary backpressure until the 7 drain.
            Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4
            Assert.IsFalse(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5 temporary backpressure

            // Advance past candidate timeout: all 7 preserved legacy reservations drain cleanly without losing durable evidence.
            time.Advance(TimeSpan.FromMinutes(20));
            for (var index = 0; index < 7; index++)
            {
                Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            // Seq 5 now completes cleanly and reserves its 2 candidates.
            Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            for (var index = 0; index < 2; index++)
            {
                Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(9L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            foreach (var preservedId in reservedCandidateIds)
            {
                Assert.AreEqual("finalized", await ScalarStringAsync(
                    finalConnection,
                    $"SELECT phase FROM transient_candidates WHERE candidate_id = '{preservedId:N}';")
                    .ConfigureAwait(false));
            }
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (4, 5) AND f.causal_succeeded = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Edge_FullyReservedByteOversizedBatchAfterCandidateJournalCommitFailsCapacityOnTightenedCeilingAndDrains(
        bool causalSatellites)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-transient-r5-byte-{(causalSatellites ? "sat" : "nosat")}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Stage 4 frames of 320x320 Mono16 (204,800 bytes each; 3 context sources = 614,400 bytes).
            // Seq 1-2: warm-up history (0 candidates); Seq 3: 1 candidate; Seq 4: 0 candidates.
            var injector = new ThrowingRuntimeFaultInjector(TransientRuntimeFaultPoint.AfterCandidateJournalCommit);
            Guid reservedCandidateId;
            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       faultInjector: injector,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    initialProvider,
                    configuration,
                    epoch,
                    frameCount: 4,
                    candidatesPerFrame: static index => index == 2 ? (1, 0) : (0, 0)).ConfigureAwait(false);

                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);

                using var beforeRestart = await OpenAsync(root).ConfigureAwait(false);
                Assert.AreEqual(1L, await ScalarAsync(
                    beforeRestart,
                    "SELECT COUNT(*) FROM transient_candidates WHERE candidate_payload IS NOT NULL AND source_hold_released = 0;")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    beforeRestart,
                    "SELECT COUNT(*) FROM transient_worker_candidates WHERE causal_extraction_json IS NOT NULL AND state = 'pending';")
                    .ConfigureAwait(false));
                Assert.AreEqual("queued", await ScalarStringAsync(
                    beforeRestart,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    beforeRestart,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                reservedCandidateId = Guid.ParseExact(
                    await ScalarStringAsync(beforeRestart, "SELECT candidate_id FROM transient_candidates;").ConfigureAwait(false),
                    "N");
            }
            SqliteConnection.ClearAllPools();

            // Reopen under tightened 500,000-byte ceiling (< 614,400 bytes held by Seq 3's 3 sources).
            using var restartedProvider = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 500_000);
            restartedProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var restartedWorker = restartedProvider.GetRequiredService<TransientWorkerService>();

            if (causalSatellites)
            {
                // Satellite-admission-pending frame settles through ReserveBatchAsync(newCandidateCount == 0), then Seq 4 advances.
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3 capacity overflow
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4 succeeds
                Assert.IsFalse(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            else
            {
                // Satellite-disabled frame reconciles through ReconcileAsync on startup/ReadNextAsync and immediately advances to Seq 4.
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // reconciles seq 3 + completes seq 4
                Assert.IsFalse(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            using (var afterRestart = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(0L, await ScalarAsync(
                    afterRestart,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(SqliteTransientRuntimeStore.BatchCapacityExceeded, await ScalarStringAsync(
                    afterRestart,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual("not-succeeded", await ScalarStringAsync(
                    afterRestart,
                    "SELECT e.state FROM raw_capture_stage_events e JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3 AND e.stage_key = 'causal-scan';")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    afterRestart,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 4;")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    afterRestart,
                    "SELECT COUNT(*) FROM transient_candidates WHERE candidate_payload IS NOT NULL AND source_hold_released = 0;")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    afterRestart,
                    "SELECT COUNT(*) FROM transient_worker_candidates WHERE causal_extraction_json IS NOT NULL AND state = 'pending';")
                    .ConfigureAwait(false));
            }

            // Advance past candidate timeout: preserved durable reservation drains cleanly.
            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("finalized", await ScalarStringAsync(
                finalConnection,
                $"SELECT phase FROM transient_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                $"SELECT source_hold_released FROM transient_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                .ConfigureAwait(false));
            Assert.AreEqual("completed", await ScalarStringAsync(
                finalConnection,
                $"SELECT state FROM transient_worker_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(true, 1)]
    [DataRow(true, 2)]
    [DataRow(false, 1)]
    [DataRow(false, 2)]
    public async Task Edge_FullyReservedCountOversizedBatchAcrossRestartFailsCapacityOnTightenedCeilingAndAdvancesSubsequentFrame(
        bool causalSatellites,
        int faultOnCommitCall)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-transient-r5-cnt-{(causalSatellites ? "sat" : "nosat")}-{faultOnCommitCall}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            // Stage 6 frames: Seq 1-2 empty, Seq 3 has 2 candidates, Seq 4-5 empty, Seq 6 has 1 candidate.
            var injector = new ThrowingRuntimeFaultInjector(
                TransientRuntimeFaultPoint.AfterCandidateJournalCommit,
                triggerOnCall: faultOnCommitCall);
            Guid[] preservedIds;
            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       faultInjector: injector,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    initialProvider,
                    configuration,
                    epoch,
                    frameCount: 6,
                    candidatesPerFrame: static index => index switch
                    {
                        2 => (2, 0),
                        5 => (1, 16),
                        _ => (0, 0)
                    }).ConfigureAwait(false);

                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2

                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);

                using var beforeRestart = await OpenAsync(root).ConfigureAwait(false);
                Assert.AreEqual(2L, await ScalarAsync(
                    beforeRestart,
                    "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    beforeRestart,
                    "SELECT COUNT(*) FROM transient_worker_candidates WHERE state = 'pending';")
                    .ConfigureAwait(false));
                var ids = new List<Guid>(2);
                using var readIds = beforeRestart.CreateCommand();
                readIds.CommandText = "SELECT candidate_id FROM transient_candidates ORDER BY candidate_id;";
                using var reader = await readIds.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    ids.Add(Guid.ParseExact(reader.GetString(0), "N"));
                }
                preservedIds = [.. ids];
                Assert.HasCount(2, preservedIds);
            }
            SqliteConnection.ClearAllPools();

            // Reopen under tightened count ceiling 1 (< 2 reserved candidates in Seq 3).
            using var restartedProvider = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 1,
                optionalMaximumPendingBytes: 100_000_000);
            restartedProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var restartedWorker = restartedProvider.GetRequiredService<TransientWorkerService>();

            if (!causalSatellites && faultOnCommitCall == 2)
            {
                // Both candidates had extraction + payload persisted without SatelliteAdmissionPending -> ReconcileAsync settles Seq 3, then Seq 4 & Seq 5 complete.
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // reconciles seq 3 + completes seq 4
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5 succeeds
            }
            else
            {
                // Either SatelliteAdmissionPending or only slot 0 persisted -> ReserveBatchAsync(newCandidateCount == 0) settles Seq 3, then Seq 4 & Seq 5 complete.
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3 capacity overflow
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4 succeeds
                Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5 succeeds
            }

            using (var afterSeq5 = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq5,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(SqliteTransientRuntimeStore.BatchCapacityExceeded, await ScalarStringAsync(
                    afterSeq5,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterSeq5,
                    "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (4, 5) AND f.causal_succeeded = 1;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterSeq5,
                    "SELECT COUNT(*) FROM transient_candidates WHERE candidate_payload IS NOT NULL AND source_hold_released = 0;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterSeq5,
                    "SELECT COUNT(*) FROM transient_worker_candidates WHERE causal_extraction_json IS NOT NULL AND state = 'pending';")
                    .ConfigureAwait(false));
            }

            // Drain both preserved reservations on timeout.
            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            // Seq 6 (1 candidate <= ceiling 1) advances cleanly and succeeds.
            Assert.IsTrue(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await restartedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await restartedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(3L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            foreach (var preservedId in preservedIds)
            {
                Assert.AreEqual("finalized", await ScalarStringAsync(
                    finalConnection,
                    $"SELECT phase FROM transient_candidates WHERE candidate_id = '{preservedId:N}';")
                    .ConfigureAwait(false));
            }
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (4, 5, 6) AND f.causal_succeeded = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait', 'quarantined');")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task Edge_FreshIngressAfterByteCeilingTighteningAndDrainAdvancesWithoutOptionalPressure(
        bool causalSatellites,
        bool secondRestartAfterDrain)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-tr-r6-byte-{(causalSatellites ? "sat" : "nosat")}-{(secondRestartAfterDrain ? "r2" : "r1")}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var largeConfig = CreateConfiguration(width: 320, height: 320); // 204,800 B/frame; 3 frames = 614,400 B
            var smallConfig = CreateConfiguration(width: 192, height: 192); // 73,728 B/frame; 409,600 + 73,728 = 483,328 <= 500,000

            // Commit Seq 1-5 under loose limits: Seq 1-2 empty, Seq 3 has 1 candidate (faulting after candidate journal commit),
            // Seq 4-5 empty so that after Seq 3 overflows and Seq 4-5 advance, Seq 4 & Seq 5 remain as the 2 recent history frames
            // holding 409,600 bytes (>= 400,000-byte recovery threshold, < 500,000-byte ceiling).
            var injector = new ThrowingRuntimeFaultInjector(TransientRuntimeFaultPoint.AfterCandidateJournalCommit);
            Guid reservedCandidateId;
            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       faultInjector: injector,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    initialProvider,
                    largeConfig,
                    epoch,
                    frameCount: 5,
                    candidatesPerFrame: static index => index == 2 ? (1, 0) : (0, 0)).ConfigureAwait(false);

                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);

                using var beforeRestart = await OpenAsync(root).ConfigureAwait(false);
                reservedCandidateId = Guid.ParseExact(
                    await ScalarStringAsync(beforeRestart, "SELECT candidate_id FROM transient_candidates;").ConfigureAwait(false),
                    "N");
            }
            SqliteConnection.ClearAllPools();

            // Restart #1 under tightened 500,000-byte ceiling (80% recovery threshold = 400,000 bytes).
            ServiceProvider? activeProvider = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 500_000);
            try
            {
                activeProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                var worker = activeProvider.GetRequiredService<TransientWorkerService>();

                if (causalSatellites)
                {
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3 settles batch-capacity-exceeded
                }
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4 (reconciles seq 3 first when !causalSatellites)
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5 -> leaves seq 4 & seq 5 in history (409,600 B)
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                using (var beforeDrain = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual(SqliteTransientRuntimeStore.BatchCapacityExceeded, await ScalarStringAsync(
                        beforeDrain,
                        "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                        .ConfigureAwait(false));
                    Assert.AreEqual(1L, await ScalarAsync(
                        beforeDrain,
                        "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
                    Assert.AreEqual(2L, await ScalarAsync(
                        beforeDrain,
                        "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
                }

                // Drain the preserved candidate reservation on timeout.
                time.Advance(TimeSpan.FromMinutes(20));
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

                using (var afterDrain = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual("finalized", await ScalarStringAsync(
                        afterDrain,
                        $"SELECT phase FROM transient_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                        .ConfigureAwait(false));
                    Assert.AreEqual(1L, await ScalarAsync(
                        afterDrain,
                        $"SELECT source_hold_released FROM transient_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                        .ConfigureAwait(false));
                    // Two recent history frames (Seq 4 & Seq 5) still hold 409,600 bytes (>= 400,000, < 500,000),
                    // yet pressure must clear out of hard latch (2) to warning (1) once active work has drained.
                    Assert.AreEqual(409_600L, await ScalarAsync(
                        afterDrain,
                        "SELECT COALESCE(SUM(r.payload_length), 0) FROM raw_captures r JOIN transient_capture_work w ON w.raw_capture_row_id = r.raw_capture_row_id WHERE w.state = 'pending';")
                        .ConfigureAwait(false));
                    Assert.AreEqual(1L, await ScalarAsync(
                        afterDrain,
                        "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
                }

                if (secondRestartAfterDrain)
                {
                    await activeProvider.DisposeAsync().ConfigureAwait(false);
                    activeProvider = null;
                    SqliteConnection.ClearAllPools();

                    activeProvider = CreateProvider(
                        root,
                        timeProvider: time,
                        causalSatellites: causalSatellites,
                        optionalMaximumPendingCount: 8,
                        optionalMaximumPendingBytes: 500_000);
                    activeProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(smallConfig);
                }

                // Switch to 192x192 (73,728 B/frame) and admit fresh captures through the normal raw ingress path AFTER tightening + drain.
                var resumedWorker = activeProvider.GetRequiredService<TransientWorkerService>();
                var freshEpoch = time.GetUtcNow().AddSeconds(-30);

                // Fresh Seq 6 (73,728 B; 409,600 + 73,728 = 483,328 <= 500,000): admitted, reaches worker, retires Seq 4 (204,800 B), clears pressure to 0.
                await StageVirtualFramesAsync(
                    activeProvider,
                    smallConfig,
                    freshEpoch,
                    frameCount: 1,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                Assert.IsTrue(await resumedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await resumedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                using (var afterSeq6 = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual(0L, await ScalarAsync(
                        afterSeq6,
                        "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND failure_reason = 'optional-pressure';")
                        .ConfigureAwait(false));
                    Assert.AreEqual("completed", await ScalarStringAsync(
                        afterSeq6,
                        "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 4;")
                        .ConfigureAwait(false));
                    Assert.AreEqual(278_528L, await ScalarAsync(
                        afterSeq6,
                        "SELECT COALESCE(SUM(r.payload_length), 0) FROM raw_captures r JOIN transient_capture_work w ON w.raw_capture_row_id = r.raw_capture_row_id WHERE w.state = 'pending';")
                        .ConfigureAwait(false));
                    Assert.AreEqual(0L, await ScalarAsync(
                        afterSeq6,
                        "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
                }

                // Fresh Seq 7 (73,728 B, 0 candidates) retires Seq 5 (204,800 B).
                await StageVirtualFramesAsync(
                    activeProvider,
                    smallConfig,
                    freshEpoch.AddSeconds(5),
                    frameCount: 1,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                Assert.IsTrue(await resumedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                // Fresh Seq 8 (73,728 B, 1 candidate; 3 x 73,728 = 221,184 <= 500,000) succeeds and reserves cleanly.
                await StageVirtualFramesAsync(
                    activeProvider,
                    smallConfig,
                    freshEpoch.AddSeconds(10),
                    frameCount: 1,
                    candidatesPerFrame: static _ => (1, 0)).ConfigureAwait(false);
                Assert.IsTrue(await resumedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await resumedWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                time.Advance(TimeSpan.FromMinutes(20));
                Assert.IsTrue(await resumedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await resumedWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

                using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
                Assert.AreEqual(0L, await ScalarAsync(
                    finalConnection,
                    "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND failure_reason = 'optional-pressure';")
                    .ConfigureAwait(false));
                Assert.AreEqual("completed", await ScalarStringAsync(
                    finalConnection,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 5;")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    finalConnection,
                    "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 8;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    finalConnection,
                    "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    finalConnection,
                    "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            }
            finally
            {
                if (activeProvider is not null)
                {
                    await activeProvider.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Edge_FreshIngressAfterTighterByteCeilingPreservesActiveHoldsAndRetiresStaleOversizedIdleHistory(
        bool causalSatellites)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-tr-r6-tight-{(causalSatellites ? "sat" : "nosat")}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var largeConfig = CreateConfiguration(width: 320, height: 320); // 204,800 B/frame
            var smallConfig = CreateConfiguration(width: 192, height: 192); // 73,728 B/frame; 3 x 73,728 = 221,184 <= 350,000

            var injector = new ThrowingRuntimeFaultInjector(TransientRuntimeFaultPoint.AfterCandidateJournalCommit);
            Guid reservedCandidateId;
            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       faultInjector: injector,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    initialProvider,
                    largeConfig,
                    epoch,
                    frameCount: 5,
                    candidatesPerFrame: static index => index == 2 ? (1, 0) : (0, 0)).ConfigureAwait(false);

                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);

                using var beforeRestart = await OpenAsync(root).ConfigureAwait(false);
                reservedCandidateId = Guid.ParseExact(
                    await ScalarStringAsync(beforeRestart, "SELECT candidate_id FROM transient_candidates;").ConfigureAwait(false),
                    "N");
            }
            SqliteConnection.ClearAllPools();

            // Tighten ceiling to 350,000 bytes (BELOW the 409,600 bytes of the two idle 320x320 history frames Seq 4 & Seq 5).
            using (var firstRestart = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 350_000))
            {
                firstRestart.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                var worker = firstRestart.GetRequiredService<TransientWorkerService>();
                if (causalSatellites)
                {
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 3
                }
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 4
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 5
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                // While Seq 3's reservation is still held, fresh ingress must be abandoned as optional-pressure
                // and all active candidate holds must remain strictly untouched.
                var duringHoldEpoch = time.GetUtcNow().AddSeconds(-10);
                await AcceptSingleRawCaptureAsync(
                    firstRestart, smallConfig, duringHoldEpoch).ConfigureAwait(false);
                using (var whileHeld = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual(1L, await ScalarAsync(
                        whileHeld,
                        "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                        .ConfigureAwait(false));
                    Assert.AreEqual(1L, await ScalarAsync(
                        whileHeld,
                        "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
                    Assert.AreEqual(3L, await ScalarAsync(
                        whileHeld,
                        "SELECT COUNT(*) FROM raw_captures WHERE capture_sequence IN (1, 2, 3) AND retention_hold = 1;")
                        .ConfigureAwait(false));
                }

                // Drain the preserved candidate reservation on timeout.
                time.Advance(TimeSpan.FromMinutes(20));
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

                using var afterDrain = await OpenAsync(root).ConfigureAwait(false);
                Assert.AreEqual(409_600L, await ScalarAsync(
                    afterDrain,
                    "SELECT COALESCE(SUM(r.payload_length), 0) FROM raw_captures r JOIN transient_capture_work w ON w.raw_capture_row_id = r.raw_capture_row_id WHERE w.state = 'pending';")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterDrain,
                    "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            // Restart #2 under the same 350,000-byte ceiling after drain.
            using var secondRestart = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 350_000);

            // An oversized 320x320 capture (3 x 204,800 = 614,400 > 350,000) must still be rejected as optional-pressure.
            secondRestart.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
            await AcceptSingleRawCaptureAsync(
                secondRestart, largeConfig, time.GetUtcNow().AddSeconds(-40)).ConfigureAwait(false);
            using (var afterLargeAttempt = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(2L, await ScalarAsync(
                    afterLargeAttempt,
                    "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                    .ConfigureAwait(false));
            }

            // Now switch to 192x192 (73,728 B; 3 x 73,728 = 221,184 <= 350,000): stale oversized idle history retires safely
            // so fresh fitting frames are admitted, processed, and produce valid detections.
            var secondWorker = secondRestart.GetRequiredService<TransientWorkerService>();
            var freshEpoch = time.GetUtcNow().AddSeconds(-30);
            for (var index = 0; index < 3; index++)
            {
                var candidateCount = index == 2 ? 1 : 0;
                await StageVirtualFramesAsync(
                    secondRestart,
                    smallConfig,
                    freshEpoch.AddSeconds(index * 5),
                    frameCount: 1,
                    candidatesPerFrame: _ => (candidateCount, 0)).ConfigureAwait(false);
                Assert.IsTrue(await secondWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await secondWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await secondWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await secondWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                .ConfigureAwait(false));
            Assert.AreEqual("finalized", await ScalarStringAsync(
                finalConnection,
                $"SELECT phase FROM transient_candidates WHERE candidate_id = '{reservedCandidateId:N}';")
                .ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 10;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Edge_ContiguousFreshIngressAfterTighterCeilingSkipsExpiredPressureRetiredPredecessorsWithoutQuarantine(
        bool causalSatellites)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-tr-r7-contig-{(causalSatellites ? "sat" : "nosat")}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var largeConfig = CreateConfiguration(width: 320, height: 320); // 204,800 B/frame
            var smallConfig = CreateConfiguration(width: 192, height: 192); // 73,728 B/frame; 3 x 73,728 = 221,184 <= 350,000

            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    initialProvider,
                    largeConfig,
                    epoch,
                    frameCount: 2,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2
                Assert.IsFalse(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            // Restart under tightened 350,000-byte ceiling (< 409,600 B held by contiguous idle predecessors Seq 1 & Seq 2).
            // Do NOT insert an abandoned frame before the fresh sequence: Seq 3 is immediately contiguous after Seq 2.
            using var restarted = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 8,
                optionalMaximumPendingBytes: 350_000);
            restarted.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(smallConfig);
            var worker = restarted.GetRequiredService<TransientWorkerService>();
            var runtimeStore = restarted.GetRequiredService<SqliteTransientRuntimeStore>();
            var freshEpoch = time.GetUtcNow().AddSeconds(-30);

            // Stage contiguous Seq 3 (73,728 B): ingress retires Seq 1 (204,800 B) with retention_hold = 0 and records stage event.
            await StageVirtualFramesAsync(
                restarted,
                smallConfig,
                freshEpoch,
                frameCount: 1,
                candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);

            using (var afterSeq3Ingress = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq3Ingress,
                    "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 1;").ConfigureAwait(false));
                Assert.AreEqual("completed", await ScalarStringAsync(
                    afterSeq3Ingress,
                    "SELECT f.state FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 1;")
                    .ConfigureAwait(false));
                Assert.AreEqual("optional-pressure", await ScalarStringAsync(
                    afterSeq3Ingress,
                    "SELECT e.state FROM raw_capture_stage_events e JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 1 AND e.stage_key = 'causal-history-retired' AND e.candidate_id = '';")
                    .ConfigureAwait(false));
                Assert.AreEqual(1L, await ScalarAsync(
                    afterSeq3Ingress,
                    "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 2;").ConfigureAwait(false));

                // Simulate Silo expiring and deleting the unheld retired Seq 1 files BEFORE the worker's first read.
                var seq1Payload = await ScalarStringAsync(
                    afterSeq3Ingress,
                    "SELECT payload_relative_path FROM raw_captures WHERE capture_sequence = 1;").ConfigureAwait(false);
                var seq1Sidecar = await ScalarStringAsync(
                    afterSeq3Ingress,
                    "SELECT sidecar_relative_path FROM raw_captures WHERE capture_sequence = 1;").ConfigureAwait(false);
                File.Delete(Path.Combine(root, seq1Payload));
                File.Delete(Path.Combine(root, seq1Sidecar));
            }

            // LoadWindowAsync must skip pressure-retired Seq 1 rather than opening its deleted Silo files.
            var seq3Window = await runtimeStore.LoadWindowAsync(
                smallConfig.AgentId!, 3, [-2, -1, 0], CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(seq3Window.ContainsKey(-2));
            Assert.IsTrue(seq3Window.ContainsKey(-1));
            Assert.IsTrue(seq3Window.ContainsKey(0));

            // Worker processes Seq 3 cleanly as a context gap without quarantine or hard-pressure re-latch.
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using (var afterSeq3Process = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq3Process,
                    "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
                Assert.AreEqual(TransientTemporalBackgroundReasonCodes.SequenceGap, await ScalarStringAsync(
                    afterSeq3Process,
                    "SELECT f.failure_reason FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 3;")
                    .ConfigureAwait(false));
                Assert.IsLessThan(2L, await ScalarAsync(
                    afterSeq3Process,
                    "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            }

            // Stage contiguous Seq 4 (73,728 B): 204,800 + 73,728 + 73,728 = 352,256 > 350,000 retires Seq 2.
            await StageVirtualFramesAsync(
                restarted,
                smallConfig,
                freshEpoch.AddSeconds(5),
                frameCount: 1,
                candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);

            using (var afterSeq4Ingress = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(0L, await ScalarAsync(
                    afterSeq4Ingress,
                    "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 2;").ConfigureAwait(false));
                Assert.AreEqual("optional-pressure", await ScalarStringAsync(
                    afterSeq4Ingress,
                    "SELECT e.state FROM raw_capture_stage_events e JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 2 AND e.stage_key = 'causal-history-retired' AND e.candidate_id = '';")
                    .ConfigureAwait(false));

                // Expire and delete unheld retired Seq 2 files BEFORE the worker reads Seq 4.
                var seq2Payload = await ScalarStringAsync(
                    afterSeq4Ingress,
                    "SELECT payload_relative_path FROM raw_captures WHERE capture_sequence = 2;").ConfigureAwait(false);
                var seq2Sidecar = await ScalarStringAsync(
                    afterSeq4Ingress,
                    "SELECT sidecar_relative_path FROM raw_captures WHERE capture_sequence = 2;").ConfigureAwait(false);
                File.Delete(Path.Combine(root, seq2Payload));
                File.Delete(Path.Combine(root, seq2Sidecar));
            }

            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            // Stage contiguous Seq 5 (73,728 B with 1 candidate): window [3, 4, 5] = 221,184 <= 350,000 succeeds cleanly!
            await StageVirtualFramesAsync(
                restarted,
                smallConfig,
                freshEpoch.AddSeconds(10),
                frameCount: 1,
                candidatesPerFrame: static _ => (1, 0)).ConfigureAwait(false);
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired' AND state = 'optional-pressure' AND candidate_id = '';")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 5;")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_AgedOrphanRecoveryRejectionPreservesIdleHistoryCustody()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "hvo-tr-r7-aged-orphan",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var largeConfig = CreateConfiguration(width: 320, height: 320); // 204,800 B/frame
            var smallConfig = CreateConfiguration(width: 192, height: 192); // 73,728 B/frame; 3 x 73,728 <= 350,000

            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    initialProvider,
                    largeConfig,
                    epoch,
                    frameCount: 2,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                var worker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            // Simulate a persisted hard-pressure latch and tighten optional byte cap to 350,000 B (< 409,600 B idle history).
            using (var setup = await OpenAsync(root).ConfigureAwait(false))
            {
                using var cmd = setup.CreateCommand();
                cmd.CommandText = "UPDATE capture_lane_definitions SET pressure_state = 2 WHERE lane_name = 'transient';";
                await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            var distributionOptions = new CaptureDistributionOptions
            {
                OptionalMaximumPendingCount = 8,
                OptionalMaximumPendingBytes = 350_000,
                OptionalMaximumOldestAgeMinutes = 60,
                PressureRecoveryPercent = 80
            };
            var laneDefinitions = new CaptureLanePolicy(Microsoft.Extensions.Options.Options.Create(new CameraAgentHostOptions
            {
                CaptureDistribution = distributionOptions,
                TransientDetection = new TransientDetectionOptions { Mode = TransientOperatingMode.Edge }
            })).Definitions;
            var journal = new SqliteRawCaptureJournal(
                Path.Combine(root, "journal", "raw-ingress.db"),
                busyTimeoutSeconds: 5,
                distributionOptions: distributionOptions,
                utcNow: time.GetUtcNow);

            static RawIngressJournalEntry CreateOrphanEntry(
                string agentId,
                long sequence,
                DateTimeOffset durableIngressUtc)
            {
                var captureId = Guid.NewGuid();
                var artifactId = Guid.NewGuid();
                var manifestJson = Encoding.UTF8.GetBytes($"{{\"seq\":{sequence}}}");
                var payloadHash = Convert.ToHexString(SHA256.HashData(manifestJson));
                return new RawIngressJournalEntry(
                    agentId,
                    sequence,
                    captureId,
                    artifactId,
                    payloadHash,
                    CaptureContractJson.ComputeManifestSha256(manifestJson),
                    payloadHash,
                    PayloadLength: 73_728,
                    PayloadRelativePath: $"raw/2025/01/15/{artifactId:N}.raw",
                    SidecarRelativePath: $"raw/2025/01/15/{artifactId:N}.json",
                    ManifestJson: manifestJson,
                    ExposureStartedUtc: durableIngressUtc.AddSeconds(-1),
                    DurableIngressUtc: durableIngressUtc);
            }

            // Case 1: Orphan aged past OptionalMaximumOldestAgeMinutes (61 min >= 60 min).
            var agedHardEntry = CreateOrphanEntry(smallConfig.AgentId!, 3, time.GetUtcNow().AddMinutes(-61));
            Assert.AreEqual(
                RawIngressOutcome.Committed,
                await journal.RecoverAsync(agedHardEntry, laneDefinitions, CancellationToken.None).ConfigureAwait(false));

            // Case 2: Orphan in the recovery-threshold rejection band while prior pressure_state == 2 (50 min >= 48 min, < 60 min).
            var agedRecoveryEntry = CreateOrphanEntry(smallConfig.AgentId!, 4, time.GetUtcNow().AddMinutes(-50));
            Assert.AreEqual(
                RawIngressOutcome.Committed,
                await journal.RecoverAsync(agedRecoveryEntry, laneDefinitions, CancellationToken.None).ConfigureAwait(false));

            using (var afterAged = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(2L, await ScalarAsync(
                    afterAged,
                    "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND capture_sequence IN (3, 4) AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterAged,
                    "SELECT COUNT(*) FROM raw_captures WHERE capture_sequence IN (1, 2) AND retention_hold = 1;")
                    .ConfigureAwait(false));
                Assert.AreEqual(2L, await ScalarAsync(
                    afterAged,
                    "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence IN (1, 2) AND f.state = 'history';")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    afterAged,
                    "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired';")
                    .ConfigureAwait(false));
            }

            // Case 3: A fresh non-aged fitting capture DOES retire Seq 1 and admits cleanly.
            var freshEntry = CreateOrphanEntry(smallConfig.AgentId!, 5, time.GetUtcNow().AddSeconds(-5));
            Assert.AreEqual(
                RawIngressOutcome.Committed,
                await journal.RecoverAsync(freshEntry, laneDefinitions, CancellationToken.None).ConfigureAwait(false));

            using var afterFresh = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("pending", await ScalarStringAsync(
                afterFresh,
                "SELECT state FROM capture_lane_work WHERE lane_name = 'transient' AND capture_sequence = 5;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                afterFresh,
                "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 1;").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                afterFresh,
                "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 2;").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                afterFresh,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired' AND state = 'optional-pressure';")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_IdleHistoryRetirement_CommitAsyncRollbackSkipsAndLogsEvent2252AfterDurableCommit()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "hvo-tr-d8-evt2252",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var largeConfig = CreateConfiguration(width: 320, height: 320); // 204,800 B/frame
            var smallConfig = CreateConfiguration(width: 192, height: 192); // 73,728 B/frame

            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    initialProvider,
                    largeConfig,
                    epoch,
                    frameCount: 2,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                var worker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 1
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)); // seq 2
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            var distributionOptions = new CaptureDistributionOptions
            {
                OptionalMaximumPendingCount = 8,
                OptionalMaximumPendingBytes = 350_000,
                OptionalMaximumOldestAgeMinutes = 60,
                PressureRecoveryPercent = 80
            };
            var laneDefinitions = new CaptureLanePolicy(Microsoft.Extensions.Options.Options.Create(new CameraAgentHostOptions
            {
                CaptureDistribution = distributionOptions,
                TransientDetection = new TransientDetectionOptions { Mode = TransientOperatingMode.Edge }
            })).Definitions;

            static RawIngressJournalEntry CreateJournalEntry(
                string agentId,
                long sequence,
                long payloadLength,
                DateTimeOffset durableIngressUtc)
            {
                var captureId = Guid.NewGuid();
                var artifactId = Guid.NewGuid();
                var manifestJson = Encoding.UTF8.GetBytes($"{{\"seq\":{sequence}}}");
                var payloadHash = Convert.ToHexString(SHA256.HashData(manifestJson));
                return new RawIngressJournalEntry(
                    agentId,
                    sequence,
                    captureId,
                    artifactId,
                    payloadHash,
                    CaptureContractJson.ComputeManifestSha256(manifestJson),
                    payloadHash,
                    PayloadLength: payloadLength,
                    PayloadRelativePath: $"raw/2025/01/15/{artifactId:N}.raw",
                    SidecarRelativePath: $"raw/2025/01/15/{artifactId:N}.json",
                    ManifestJson: manifestJson,
                    ExposureStartedUtc: durableIngressUtc.AddSeconds(-1),
                    DurableIngressUtc: durableIngressUtc);
            }

            static (long StageEventCount, long RetiredHold, long IncomingCaptureCount) ReadCommittedRetirementStateOnSeparateConnection(string targetDbPath)
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = targetDbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false,
                    DefaultTimeout = 5
                };
                using var separate = new SqliteConnection(builder.ToString());
                separate.Open();
                using var command = separate.CreateCommand();
                command.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired' AND state = 'optional-pressure'),
                        (SELECT retention_hold FROM raw_captures WHERE capture_sequence = 1),
                        (SELECT COUNT(*) FROM raw_captures WHERE capture_sequence = 3);
                    """;
                using var reader = command.ExecuteReader();
                Assert.IsTrue(reader.Read());
                return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
            }

            var dbPath = Path.Combine(root, "journal", "raw-ingress.db");
            var activeDbPath = dbPath;
            var committedVisibilityChecks = new List<(string DbPath, long StageEventCount, long RetiredHold, long IncomingCaptureCount)>();
            var logRecorder = new IdleHistoryLogRecorder(eventId =>
            {
                if (eventId.Id == 2252)
                {
                    // Open a separate SQLite connection from inside the EventId 2252 callback so any
                    // pre-commit log placement is immediately caught by SQLite transaction isolation.
                    var state = ReadCommittedRetirementStateOnSeparateConnection(activeDbPath);
                    committedVisibilityChecks.Add((activeDbPath, state.StageEventCount, state.RetiredHold, state.IncomingCaptureCount));
                }
            });

            // 1. CommitAsync rollback before transaction commit must NOT emit EventId 2252 and must preserve idle history.
            var rollbackJournal = new SqliteRawCaptureJournal(
                dbPath,
                busyTimeoutSeconds: 5,
                faultInjector: new ThrowAtFaultPointInjector(RawIngressFaultPoint.BeforeJournalTransactionCommit),
                distributionOptions: distributionOptions,
                utcNow: time.GetUtcNow,
                logger: logRecorder);
            var entry3 = CreateJournalEntry(smallConfig.AgentId!, 3, 73_728, time.GetUtcNow().AddSeconds(-5));
            var reserved = await rollbackJournal.ReserveIdentityAsync(
                entry3.AgentId, entry3.CaptureId, entry3.ArtifactId, CancellationToken.None).ConfigureAwait(false);
            entry3 = entry3 with { CaptureSequence = reserved.CaptureSequence };
            await Assert.ThrowsExactlyAsync<IOException>(
                () => rollbackJournal.CommitAsync(entry3, null, null, laneDefinitions, CancellationToken.None))
                .ConfigureAwait(false);

            Assert.IsFalse(
                logRecorder.Entries.Any(static item => item.EventId.Id == 2252),
                "EventId 2252 must not be emitted when the journal transaction rolls back.");
            Assert.IsEmpty(committedVisibilityChecks);
            using (var afterRollback = await OpenAsync(root).ConfigureAwait(false))
            {
                Assert.AreEqual(2L, await ScalarAsync(
                    afterRollback,
                    "SELECT COUNT(*) FROM raw_captures WHERE capture_sequence IN (1, 2) AND retention_hold = 1;")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    afterRollback,
                    "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired';")
                    .ConfigureAwait(false));
                Assert.AreEqual(0L, await ScalarAsync(
                    afterRollback,
                    "SELECT COUNT(*) FROM raw_captures WHERE capture_sequence = 3;")
                    .ConfigureAwait(false));
            }

            // 2. Successful CommitAsync emits EventId 2252 once AFTER durable commit (verified via separate connection inside callback).
            var commitJournal = new SqliteRawCaptureJournal(
                dbPath,
                busyTimeoutSeconds: 5,
                distributionOptions: distributionOptions,
                utcNow: time.GetUtcNow,
                logger: logRecorder);
            Assert.AreEqual(
                RawIngressOutcome.Committed,
                await commitJournal.CommitAsync(entry3, null, null, laneDefinitions, CancellationToken.None).ConfigureAwait(false));

            var commitEvents = logRecorder.Entries.Where(static item => item.EventId.Id == 2252).ToList();
            Assert.HasCount(1, commitEvents);
            Assert.AreEqual(LogLevel.Information, commitEvents[0].Level);
            StringAssert.Contains(commitEvents[0].Message, "1 idle transient history frame(s)", StringComparison.Ordinal);
            StringAssert.Contains(commitEvents[0].Message, "204800 bytes", StringComparison.Ordinal);
            StringAssert.Contains(commitEvents[0].Message, "73728-byte capture", StringComparison.Ordinal);
            StringAssert.Contains(commitEvents[0].Message, "350000-byte", StringComparison.Ordinal);
            Assert.HasCount(1, committedVisibilityChecks);
            Assert.AreEqual((dbPath, 1L, 0L, 1L), committedVisibilityChecks[0],
                "EventId 2252 must not fire until the retirement receipt and incoming capture are durably committed.");

            // 3. Successful RecoverAsync on an idle history database also emits EventId 2252 AFTER durable commit
            //    (verified via separate SQLite connection inside the callback; RecoverAsync has no pre-commit fault hook).
            var recoverRoot = Path.Combine(root, "recover");
            using (var recoverProvider = CreateProvider(
                       recoverRoot,
                       timeProvider: time,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                recoverProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(largeConfig);
                await StageVirtualFramesAsync(
                    recoverProvider,
                    largeConfig,
                    epoch,
                    frameCount: 2,
                    candidatesPerFrame: static _ => (0, 0)).ConfigureAwait(false);
                var worker = recoverProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            var recoverDbPath = Path.Combine(recoverRoot, "journal", "raw-ingress.db");
            activeDbPath = recoverDbPath;
            var recoverJournal = new SqliteRawCaptureJournal(
                recoverDbPath,
                busyTimeoutSeconds: 5,
                distributionOptions: distributionOptions,
                utcNow: time.GetUtcNow,
                logger: logRecorder);
            var entry4 = CreateJournalEntry(smallConfig.AgentId!, 3, 73_728, time.GetUtcNow().AddSeconds(-2));
            Assert.AreEqual(
                RawIngressOutcome.Committed,
                await recoverJournal.RecoverAsync(entry4, laneDefinitions, CancellationToken.None).ConfigureAwait(false));

            var allEvents = logRecorder.Entries.Where(static item => item.EventId.Id == 2252).ToList();
            Assert.HasCount(2, allEvents);
            Assert.AreEqual(LogLevel.Information, allEvents[1].Level);
            StringAssert.Contains(allEvents[1].Message, "1 idle transient history frame(s)", StringComparison.Ordinal);
            Assert.HasCount(2, committedVisibilityChecks);
            Assert.AreEqual((recoverDbPath, 1L, 0L, 1L), committedVisibilityChecks[1],
                "RecoverAsync EventId 2252 must not fire until the retirement receipt and recovered capture are durably committed.");
            StringAssert.Contains(allEvents[1].Message, "73728-byte capture", StringComparison.Ordinal);
            using var afterRecover = await OpenAsync(recoverRoot).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(
                afterRecover,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE stage_key = 'causal-history-retired' AND state = 'optional-pressure';")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    private sealed class ThrowAtFaultPointInjector(RawIngressFaultPoint target) : IRawIngressFaultInjector
    {
        public bool IsEnabled(RawIngressFaultPoint point) => point == target;

        public void Inject(RawIngressFaultPoint point)
        {
            if (point == target)
            {
                throw new IOException($"Injected fault at {point}.");
            }
        }
    }

    private sealed class IdleHistoryLogRecorder(Action<EventId>? onLog = null) : ILogger
    {
        private readonly List<(EventId EventId, LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(EventId EventId, LogLevel Level, string Message)> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Add((eventId, logLevel, formatter(state, exception)));
            onLog?.Invoke(eventId);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Edge_FreshIngressAfterCountCeilingTighteningAndDrainAdvancesAcrossRestart(bool causalSatellites)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hvo-tr-r6-cnt-{(causalSatellites ? "sat" : "nosat")}",
            Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var time = new MutableTimeProvider(epoch.AddMinutes(1));
            var configuration = CreateConfiguration(width: 320, height: 320);

            var injector = new ThrowingRuntimeFaultInjector(
                TransientRuntimeFaultPoint.AfterCandidateJournalCommit,
                triggerOnCall: 2);
            using (var initialProvider = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       faultInjector: injector,
                       optionalMaximumPendingCount: 8,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                initialProvider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(
                    initialProvider,
                    configuration,
                    epoch,
                    frameCount: 3,
                    candidatesPerFrame: static index => index == 2 ? (2, 0) : (0, 0)).ConfigureAwait(false);

                var initialWorker = initialProvider.GetRequiredService<TransientWorkerService>();
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsTrue(await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await initialWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);
            }
            SqliteConnection.ClearAllPools();

            // Restart #1 under tightened count ceiling 1 (< 2 reserved candidates).
            using (var firstRestart = CreateProvider(
                       root,
                       timeProvider: time,
                       causalSatellites: causalSatellites,
                       optionalMaximumPendingCount: 1,
                       optionalMaximumPendingBytes: 100_000_000))
            {
                firstRestart.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                var worker = firstRestart.GetRequiredService<TransientWorkerService>();
                if (causalSatellites)
                {
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                }
                Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

                // While both preserved reservations remain held, fresh ingress is abandoned as optional-pressure.
                await AcceptSingleRawCaptureAsync(
                    firstRestart, configuration, time.GetUtcNow().AddSeconds(-10)).ConfigureAwait(false);
                using (var whileHeld = await OpenAsync(root).ConfigureAwait(false))
                {
                    Assert.AreEqual(1L, await ScalarAsync(
                        whileHeld,
                        "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                        .ConfigureAwait(false));
                    Assert.AreEqual(2L, await ScalarAsync(
                        whileHeld,
                        "SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));
                    Assert.AreEqual(2L, await ScalarAsync(
                        whileHeld,
                        "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
                }

                time.Advance(TimeSpan.FromMinutes(20));
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
                Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

                using var afterDrain = await OpenAsync(root).ConfigureAwait(false);
                Assert.AreEqual(0L, await ScalarAsync(
                    afterDrain,
                    "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            }
            SqliteConnection.ClearAllPools();

            // Restart #2 after drain: fresh captures are admitted via normal raw ingress and a 1-candidate frame succeeds.
            using var secondRestart = CreateProvider(
                root,
                timeProvider: time,
                causalSatellites: causalSatellites,
                optionalMaximumPendingCount: 1,
                optionalMaximumPendingBytes: 100_000_000);
            secondRestart.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var secondWorker = secondRestart.GetRequiredService<TransientWorkerService>();
            var freshEpoch = time.GetUtcNow().AddSeconds(-30);
            for (var index = 0; index < 3; index++)
            {
                var candidateCount = index == 2 ? 1 : 0;
                await StageVirtualFramesAsync(
                    secondRestart,
                    configuration,
                    freshEpoch.AddSeconds(index * 5),
                    frameCount: 1,
                    candidatesPerFrame: _ => (candidateCount, 0)).ConfigureAwait(false);
                Assert.IsTrue(await secondWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await secondWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            time.Advance(TimeSpan.FromMinutes(20));
            Assert.IsTrue(await secondWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await secondWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var finalConnection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND state = 'abandoned' AND failure_reason = 'optional-pressure';")
                .ConfigureAwait(false));
            Assert.AreEqual(3L, await ScalarAsync(
                finalConnection,
                "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized' AND source_hold_released = 1;")
                .ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                finalConnection,
                "SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = 7;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                finalConnection,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public void Edge_OnlySceneContentLimitsCompleteWithoutQuarantine()
    {
        static TransientCandidateExtractionOutcome Outcome(string reason, string field) => new(
            TransientCandidateExtractionStatus.LimitExceeded,
            reason,
            field,
            null,
            [],
            0,
            0,
            0,
            0);

        Assert.IsTrue(TransientWorkerService.IsBoundedSceneLimit(Outcome(
            TransientCandidateExtractionReasonCodes.CandidateLimit,
            "options.maximumCandidates")));
        Assert.IsTrue(TransientWorkerService.IsBoundedSceneLimit(Outcome(
            TransientCandidateExtractionReasonCodes.CandidateLimit,
            "descriptor")));
        Assert.IsTrue(TransientWorkerService.IsBoundedSceneLimit(Outcome(
            TransientCandidateExtractionReasonCodes.ResourceLimit,
            "options.maximumForegroundPixels")));
        Assert.IsFalse(TransientWorkerService.IsBoundedSceneLimit(Outcome(
            TransientCandidateExtractionReasonCodes.ResourceLimit,
            "target.input.descriptor.layout")));
    }

    [TestMethod]
    public async Task Edge_StartupBoundaryCandidateDoesNotConvergeCentered()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-boundary", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch, 10));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 5; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_candidates WHERE finalization_payload IS NOT NULL;").ConfigureAwait(false));
            Assert.AreEqual(2L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_worker_frames WHERE causal_succeeded = 0;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_FailedCausalBackgroundIsPersistedAsUnsuccessful()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-background", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root, maximumAdjacentStartIntervalSeconds: 1);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration();
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 5; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(
                connection, "SELECT causal_succeeded FROM transient_worker_frames f JOIN raw_captures r ON r.raw_capture_row_id = f.raw_capture_row_id WHERE r.capture_sequence = 3;")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_QuarantinedContextPreventsCenteredConvergence()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-quarantined-context", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 7; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            var contextRow = await ScalarAsync(
                connection, "SELECT raw_capture_row_id FROM raw_captures WHERE capture_sequence = 6;").ConfigureAwait(false);
            await store.QuarantineAsync(contextRow, "test-context-quarantine", CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(await store.IsCausalWindowCompleteAsync(
                "transient-runtime-agent", 5, CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_candidates WHERE finalization_payload IS NOT NULL;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(9)]
    [DataRow(10)]
    [DataRow(13)]
    [DataRow(14)]
    [DataRow(15)]
    public void SqliteStorageFailures_AreRetryableAndNotIntegrityFailures(int errorCode)
    {
        var exception = new SqliteException("test", errorCode, errorCode);

        Assert.IsTrue(TransientWorkerService.IsRetryableStorageFailure(exception));
        Assert.IsFalse(TransientWorkerService.IsIntegrityFailure(exception));
    }

    [TestMethod]
    [DataRow(11)]
    [DataRow(26)]
    public void SqliteDatabaseCorruption_IsUnavailableRatherThanQuarantineEligible(int errorCode)
    {
        var exception = new SqliteException("test", errorCode, errorCode);

        Assert.IsTrue(TransientWorkerService.IsDatabaseCorruption(exception));
        Assert.IsFalse(TransientWorkerService.IsIntegrityFailure(exception));
        Assert.IsFalse(TransientWorkerService.IsRetryableStorageFailure(exception));
    }

    [TestMethod]
    [DataRow(19)]
    [DataRow(20)]
    [DataRow(24)]
    public void SqliteMalformedRecordFailures_AreQuarantineEligible(int errorCode)
    {
        var exception = new SqliteException("test", errorCode, errorCode);

        Assert.IsTrue(TransientWorkerService.IsIntegrityFailure(exception));
        Assert.IsFalse(TransientWorkerService.IsDatabaseCorruption(exception));
        Assert.IsFalse(TransientWorkerService.IsRetryableStorageFailure(exception));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(9)]
    [DataRow(10)]
    [DataRow(13)]
    [DataRow(14)]
    [DataRow(15)]
    public async Task Edge_SqliteStorageFailureReportsUnhealthyWithoutQuarantiningWork(int errorCode)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-sqlite-full", Guid.NewGuid().ToString("N"));
        try
        {
            var faultInjector = new SqliteRuntimeFaultInjector(
                TransientRuntimeFaultPoint.BeforeIdentityBatchCommit, errorCode);
            using var provider = CreateProvider(root, faultInjector: faultInjector);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 4; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            Assert.IsFalse(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            Assert.AreEqual(
                TransientWorkerAvailability.Unhealthy,
                provider.GetRequiredService<TransientWorkerState>().Snapshot.Availability);
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_capture_work WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_worker_frames f JOIN raw_captures r ON r.raw_capture_row_id = f.raw_capture_row_id WHERE r.capture_sequence = 5 AND f.state = 'queued';")
                .ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task HostedWorker_PersistentStorageFailureRemainsUnhealthyAcrossPollsUntilSuccessfulRead()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-persistent-storage", Guid.NewGuid().ToString("N"));
        try
        {
            var injector = new BlockingSqliteRuntimeFaultInjector(
                TransientRuntimeFaultPoint.BeforeIdentityBatchCommit,
                errorCode: 6);
            using var provider = CreateProvider(root, faultInjector: injector);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            await worker.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await WaitUntilAsync(
                () => injector.CompletedAttempts >= 1 &&
                    provider.GetRequiredService<TransientWorkerState>().Snapshot.Availability ==
                    TransientWorkerAvailability.Unhealthy,
                TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            for (var poll = 0; poll < 3; poll++)
            {
                var expectedAttempt = injector.CompletedAttempts + 1;
                await WaitUntilAsync(
                    () => injector.Attempts >= expectedAttempt,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreEqual(
                    TransientWorkerAvailability.Unhealthy,
                    provider.GetRequiredService<TransientWorkerState>().Snapshot.Availability);
                var health = await new TransientWorkerHealthCheck(provider.GetRequiredService<TransientWorkerState>())
                    .CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Unhealthy, health.Status);
                injector.ReleaseBlockedAttempt();
                await WaitUntilAsync(
                    () => injector.CompletedAttempts >= expectedAttempt,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                injector.BlockNextAttempt();
            }

            injector.Disable();
            injector.ReleaseBlockedAttempt();
            await WaitUntilAsync(
                () => provider.GetRequiredService<TransientWorkerState>().Snapshot.Availability ==
                    TransientWorkerAvailability.Healthy,
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var recoveredHealth = await new TransientWorkerHealthCheck(provider.GetRequiredService<TransientWorkerState>())
                .CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, recoveredHealth.Status);
            await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_MalformedPersistedEvidenceQuarantinesOnlyAffectedWork()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-malformed-evidence", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            using (var connection = await OpenAsync(root).ConfigureAwait(false))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE raw_captures SET manifest_json = X'00' WHERE capture_sequence = 5;";
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
            }
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 4; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));

            using var verified = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM transient_capture_work WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM transient_worker_frames WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_ActualSqliteCorruptionIsUnhealthyAndRestoredDatabaseRecovers()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-database-corruption", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "journal", "raw-ingress.db");
        var backupPath = Path.Combine(root, "raw-ingress.backup.db");
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var cameraConfiguration = CreateConfiguration();
        try
        {
            using (var staged = CreateProvider(root))
            {
                staged.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
                await StageVirtualFramesAsync(staged, cameraConfiguration, epoch).ConfigureAwait(false);
                using var connection = await OpenAsync(root).ConfigureAwait(false);
                using var checkpoint = connection.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await checkpoint.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();
            File.Copy(databasePath, backupPath, overwrite: true);
            using (var stream = new FileStream(databasePath, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(new byte[512]).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }

            using (var corrupted = CreateProvider(root))
            {
                corrupted.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
                var worker = corrupted.GetRequiredService<TransientWorkerService>();
                await worker.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await WaitUntilAsync(
                    () => corrupted.GetRequiredService<TransientWorkerState>().Snapshot.Availability ==
                        TransientWorkerAvailability.Unhealthy,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreEqual(
                    TransientWorkerAvailability.Unhealthy,
                    corrupted.GetRequiredService<TransientWorkerState>().Snapshot.Availability);
                await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            SqliteConnection.ClearAllPools();
            File.Copy(backupPath, databasePath, overwrite: true);
            File.Delete(databasePath + "-wal");
            File.Delete(databasePath + "-shm");
            using var recovered = CreateProvider(root);
            recovered.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            var recoveredWorker = recovered.GetRequiredService<TransientWorkerService>();
            await recoveredWorker.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await WaitUntilAsync(
                () => recovered.GetRequiredService<TransientWorkerState>().Snapshot.Availability ==
                    TransientWorkerAvailability.Healthy,
                TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await recoveredWorker.StopAsync(CancellationToken.None).ConfigureAwait(false);
            using var verified = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("ok", await ScalarStringAsync(verified, "PRAGMA integrity_check;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM transient_capture_work WHERE state = 'quarantined';").ConfigureAwait(false));
            await StageVirtualFramesAsync(
                recovered, cameraConfiguration, epoch.AddHours(1), frameCount: 1).ConfigureAwait(false);
            Assert.IsTrue(await recoveredWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_PostFinalizationCompletionFaultHealsOnNextSameProcessDiscovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-same-process", Guid.NewGuid().ToString("N"));
        try
        {
            var faultInjector = new ThrowingRuntimeFaultInjector(
                TransientRuntimeFaultPoint.BeforeRuntimeCompletionCommit);
            using var provider = CreateProvider(root, faultInjector: faultInjector);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 7; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("completed", await ScalarStringAsync(
                connection, "SELECT state FROM transient_worker_candidates;").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized';").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_StableCloudControlProducesNoCandidate()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-cloud-control", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = CreateProvider(root);
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cloud = new VirtualCloudScenarioDefinition
            {
                ScenarioId = "stable-cloud-control",
                ScenarioVersion = "1",
                Seed = 63,
                EpochUtc = epoch,
                DriftEastCellsPerSecond = 0,
                DriftNorthCellsPerSecond = 0,
                EvolutionCellsPerSecond = 0,
                TemporalSampleCount = 4,
                Keyframes = [new VirtualCloudKeyframe { OffsetSeconds = 0, Coverage = 0.55, MaximumOpacity = 0.55, ScatterFraction = 0.2 }]
            };
            var cameraConfiguration = CreateConfiguration(cloudScenario: cloud);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 7; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(5L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_worker_frames WHERE causal_succeeded = 1;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_ExpiredCenteredDeadlineFinalizesNeedsReviewWithoutConvergence()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-timeout", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var timeProvider = new MutableTimeProvider(epoch.AddHours(1));
            using var provider = CreateProvider(root, timeProvider: timeProvider);
            var cameraConfiguration = CreateConfiguration(CreateOneFrameScenario(epoch, 10));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            for (var index = 0; index < 5; index++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            }
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            timeProvider.Advance(TimeSpan.FromMinutes(11));

            Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual("needs_review", await ScalarStringAsync(
                connection, "SELECT state FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual("finalized", await ScalarStringAsync(
                connection, "SELECT phase FROM transient_candidates;").ConfigureAwait(false));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public void AssociationSplitAndMergeRemainSeparateAmbiguousEvidence()
    {
        var start = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var priorEvent = Guid.NewGuid();
        var previous = CreateAssociationCandidate(priorEvent, start, 0);
        var split = TransientWorkerService.ResolveAssociations(
            [previous],
            [
                CreateAssociationCandidate(Guid.NewGuid(), start.AddSeconds(1), 0),
                CreateAssociationCandidate(Guid.NewGuid(), start.AddSeconds(1), 1)
            ],
            new TransientCandidateAssociationOptions());
        Assert.HasCount(2, split);
        Assert.IsTrue(split.All(static decision => decision.Ambiguous && decision.ExistingEventId is null));

        var merge = TransientWorkerService.ResolveAssociations(
            [previous, CreateAssociationCandidate(Guid.NewGuid(), start, 1)],
            [CreateAssociationCandidate(Guid.NewGuid(), start.AddSeconds(1), 0)],
            new TransientCandidateAssociationOptions());
        Assert.HasCount(1, merge);
        Assert.IsTrue(merge[0].Ambiguous);
        Assert.IsNull(merge[0].ExistingEventId);
    }

    [TestMethod]
    public void AssociationTimeGapResetsToNewEventWithoutGuessing()
    {
        var start = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var decision = TransientWorkerService.ResolveAssociations(
            [CreateAssociationCandidate(Guid.NewGuid(), start, 0)],
            [CreateAssociationCandidate(Guid.NewGuid(), start.AddMinutes(2), 0)],
            new TransientCandidateAssociationOptions { MaximumStartIntervalSeconds = 30 }).Single();

        Assert.IsFalse(decision.Ambiguous);
        Assert.IsNull(decision.ExistingEventId);
    }

    [TestMethod]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeIdentityBatchCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterIdentityBatchCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeCausalExtractionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterCausalExtractionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterCandidateJournalCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeObservationExtractionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterObservationExtractionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeAssessmentCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterAssessmentCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterFinalizationJournalCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeRuntimeCompletionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterRuntimeCompletionCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeRetirementCommit, TransientOperatingMode.Edge, "finalized")]
    [DataRow((int)TransientRuntimeFaultPoint.AfterRetirementCommit, TransientOperatingMode.Edge, "finalized")]
    public async Task HostedWorker_DurableRuntimeFaultMatrix_RestartConvergesExactlyOnce(
        int faultPoint,
        TransientOperatingMode mode,
        string expectedPhase)
    {
        var point = (TransientRuntimeFaultPoint)faultPoint;
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-fault-matrix", Guid.NewGuid().ToString("N"));
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var configuration = CreateConfiguration(CreateOneFrameScenario(epoch));
            var injector = new ThrowingRuntimeFaultInjector(point);
            string interruptedIds;
            using (var interrupted = CreateProvider(root, faultInjector: injector, mode: mode))
            {
                interrupted.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(interrupted, configuration, epoch, 7).ConfigureAwait(false);
                var worker = interrupted.GetRequiredService<TransientWorkerService>();
                var observed = false;
                for (var iteration = 0; iteration < 32 && !observed; iteration++)
                {
                    try
                    {
                        if (!await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false))
                        {
                            _ = await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (InvalidOperationException exception) when (
                        string.Equals(exception.Message, "Injected transient runtime fault.", StringComparison.Ordinal))
                    {
                        observed = true;
                    }
                }
                Assert.IsTrue(observed);
                Assert.IsTrue(injector.WasInjected);
                using var interruptedConnection = await OpenAsync(root).ConfigureAwait(false);
                interruptedIds = await RuntimeIdentityTupleAsync(interruptedConnection).ConfigureAwait(false);
                Assert.IsGreaterThan(0L, await ScalarAsync(
                    interruptedConnection, "SELECT COUNT(*) FROM raw_captures WHERE retention_hold = 1;").ConfigureAwait(false));
                await AssertBacklogMatchesDurableStateAsync(interrupted, interruptedConnection).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            using var recovered = CreateProvider(root, mode: mode);
            recovered.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var recoveredWorker = recovered.GetRequiredService<TransientWorkerService>();
            for (var iteration = 0; iteration < 64; iteration++)
            {
                var worked = await recoveredWorker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false) ||
                    await recoveredWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false);
                if (!worked)
                {
                    break;
                }
            }
            await recovered.GetRequiredService<SqliteTransientRuntimeStore>()
                .RetireBeforeAsync(configuration.AgentId!, long.MaxValue, CancellationToken.None).ConfigureAwait(false);

            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(connection, "SELECT COUNT(DISTINCT candidate_id) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(connection, "SELECT COUNT(DISTINCT event_id) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(expectedPhase, await ScalarStringAsync(connection, "SELECT phase FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual("completed", await ScalarStringAsync(connection, "SELECT state FROM transient_worker_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, """
                SELECT COUNT(*) FROM raw_capture_stage_events
                WHERE stage_key = 'candidate-allocated' AND candidate_id = '';
                """).ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(connection, """
                SELECT COUNT(*) FROM raw_capture_stage_events e
                JOIN transient_worker_candidates c ON c.candidate_id = e.candidate_id
                WHERE e.stage_key = 'candidate-allocated' AND e.raw_capture_row_id = c.target_raw_capture_row_id;
                """).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, """
                SELECT COUNT(*) FROM raw_capture_stage_events e
                JOIN transient_worker_candidates c ON c.candidate_id = e.candidate_id
                WHERE e.raw_capture_row_id != c.target_raw_capture_row_id;
                """).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, """
                SELECT COUNT(*) FROM (
                    SELECT raw_capture_row_id, candidate_id, stage_key, COUNT(*) AS copies
                    FROM raw_capture_stage_events GROUP BY raw_capture_row_id, candidate_id, stage_key
                    HAVING copies > 1);
                """).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_candidates WHERE state = 'quarantined';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_worker_frames WHERE state != 'completed';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM transient_capture_work WHERE state != 'completed';").ConfigureAwait(false));
            var recoveredIds = await RuntimeIdentityTupleAsync(connection).ConfigureAwait(false);
            if (interruptedIds.Length > 0)
            {
                Assert.AreEqual(interruptedIds, recoveredIds, "Restart changed a durably allocated runtime identity.");
            }
            await AssertCanonicalWorkflowAsync(connection, mode).ConfigureAwait(false);
            var finalBacklog = await AssertBacklogMatchesDurableStateAsync(recovered, connection).ConfigureAwait(false);
            if (mode == TransientOperatingMode.Edge)
            {
                Assert.AreEqual(0L, finalBacklog.ActiveCount);
                Assert.AreEqual(0L, finalBacklog.HeldSourceBytes);
                Assert.IsNull(finalBacklog.OldestCreatedUtc);
                Assert.AreEqual(0L, await ScalarAsync(
                    connection, "SELECT COUNT(*) FROM raw_captures WHERE retention_hold = 1;").ConfigureAwait(false));
            }
            else
            {
                Assert.AreEqual(1L, finalBacklog.ActiveCount);
                Assert.IsGreaterThan(0L, finalBacklog.HeldSourceBytes);
                Assert.IsNotNull(finalBacklog.OldestCreatedUtc);
                Assert.AreEqual(
                    await ScalarAsync(connection, "SELECT COUNT(DISTINCT raw_capture_row_id) FROM transient_candidate_sources;").ConfigureAwait(false),
                    await ScalarAsync(connection, "SELECT COUNT(*) FROM raw_captures WHERE retention_hold = 1;").ConfigureAwait(false));
            }
            var scenarioId = point switch
            {
                TransientRuntimeFaultPoint.BeforeIdentityBatchCommit => "transient-runtime-identity-before-commit",
                TransientRuntimeFaultPoint.AfterIdentityBatchCommit => "transient-runtime-identity-after-commit",
                TransientRuntimeFaultPoint.BeforeCausalExtractionCommit => "transient-runtime-causal-before-commit",
                TransientRuntimeFaultPoint.AfterCausalExtractionCommit => "transient-runtime-causal-after-commit",
                TransientRuntimeFaultPoint.BeforeObservationExtractionCommit => "transient-runtime-observation-before-commit",
                TransientRuntimeFaultPoint.AfterObservationExtractionCommit => "transient-runtime-observation-after-commit",
                TransientRuntimeFaultPoint.BeforeAssessmentCommit => "transient-runtime-assessment-before-commit",
                TransientRuntimeFaultPoint.AfterAssessmentCommit => "transient-runtime-assessment-after-commit",
                TransientRuntimeFaultPoint.AfterFinalizationJournalCommit => "transient-runtime-finalization-after-commit",
                TransientRuntimeFaultPoint.AfterHandoffJournalCommit => "transient-runtime-handoff-after-commit",
                TransientRuntimeFaultPoint.BeforeRuntimeCompletionCommit => "transient-runtime-completion-before-commit",
                TransientRuntimeFaultPoint.AfterRuntimeCompletionCommit => "transient-runtime-completion-after-commit",
                TransientRuntimeFaultPoint.BeforeRetirementCommit => "transient-runtime-retirement-before-commit",
                TransientRuntimeFaultPoint.AfterRetirementCommit => "transient-runtime-retirement-after-commit",
                _ => null
            };
            if (scenarioId is not null)
            {
                await Phase14ScenarioEvidence.RecordAsync(
                    scenarioId,
                    $"fault-point-{point}-mode-{mode}-expected-phase-{expectedPhase}",
                    point.ToString(),
                    ["runtime-fault-observed", "restart-converged-one-candidate", "runtime-identity-stable", "durable-backlog-consistent"])
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeFrameHistoryCommit, false)]
    [DataRow((int)TransientRuntimeFaultPoint.AfterFrameHistoryCommit, false)]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeFrameHistoryCommit, true)]
    [DataRow((int)TransientRuntimeFaultPoint.AfterFrameHistoryCommit, true)]
    public async Task FrameHistoryCommitFault_RestartPreservesCausalSuccessAndFailure(
        int faultPoint,
        bool expectedSucceeded)
    {
        var point = (TransientRuntimeFaultPoint)faultPoint;
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-frame-history", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var configuration = CreateConfiguration();
        try
        {
            using (var staged = CreateProvider(root))
            {
                staged.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await StageVirtualFramesAsync(staged, configuration, epoch).ConfigureAwait(false);
                if (expectedSucceeded)
                {
                    var worker = staged.GetRequiredService<TransientWorkerService>();
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                    Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
                }
            }
            SqliteConnection.ClearAllPools();

            var injector = new ThrowingRuntimeFaultInjector(point);
            using (var interrupted = CreateProvider(root, faultInjector: injector))
            {
                interrupted.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await interrupted.GetRequiredService<TransientWorkerService>()
                        .ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);
                using var connection = await OpenAsync(root).ConfigureAwait(false);
                var targetSequence = expectedSucceeded ? 3 : 1;
                var committed = point == TransientRuntimeFaultPoint.AfterFrameHistoryCommit;
                Assert.AreEqual(
                    committed ? "history" : "queued",
                    await ScalarStringAsync(connection,
                        $"SELECT f.state FROM transient_worker_frames f JOIN raw_captures r ON r.raw_capture_row_id = f.raw_capture_row_id WHERE r.capture_sequence = {targetSequence};")
                        .ConfigureAwait(false));
                if (committed)
                {
                    Assert.AreEqual(expectedSucceeded ? 1L : 0L, await ScalarAsync(connection,
                        $"SELECT f.causal_succeeded FROM transient_worker_frames f JOIN raw_captures r ON r.raw_capture_row_id = f.raw_capture_row_id WHERE r.capture_sequence = {targetSequence};")
                        .ConfigureAwait(false));
                }
                Assert.AreEqual(committed ? 1L : 0L, await ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM raw_capture_stage_events e JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = {targetSequence} AND e.stage_key = 'causal-scan' AND e.candidate_id = '' AND e.state = '{(expectedSucceeded ? "succeeded" : "not-succeeded")}';")
                    .ConfigureAwait(false));
                Assert.IsGreaterThan(0L, await ScalarAsync(
                    connection, "SELECT COUNT(*) FROM raw_captures WHERE retention_hold = 1;").ConfigureAwait(false));
                await AssertBacklogMatchesDurableStateAsync(interrupted, connection).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();

            using var recovered = CreateProvider(root);
            recovered.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            var recoveredWorker = recovered.GetRequiredService<TransientWorkerService>();
            for (var iteration = 0; iteration < 16; iteration++)
            {
                if (!await recoveredWorker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    break;
                }
            }
            await recovered.GetRequiredService<SqliteTransientRuntimeStore>()
                .RetireBeforeAsync(configuration.AgentId!, long.MaxValue, CancellationToken.None).ConfigureAwait(false);
            using var verified = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(verified, "SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(verified,
                "SELECT COUNT(*) FROM raw_capture_stage_events WHERE candidate_id != '';").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(verified,
                $"SELECT COUNT(*) FROM raw_capture_stage_events e JOIN raw_captures r USING(raw_capture_row_id) WHERE r.capture_sequence = {(expectedSucceeded ? 3 : 1)} AND e.stage_key = 'causal-scan' AND e.candidate_id = '' AND e.state = '{(expectedSucceeded ? "succeeded" : "not-succeeded")}';")
                .ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM transient_worker_frames WHERE state != 'completed';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(
                verified, "SELECT COUNT(*) FROM raw_captures WHERE retention_hold = 1;").ConfigureAwait(false));
            var backlog = await AssertBacklogMatchesDurableStateAsync(recovered, verified).ConfigureAwait(false);
            Assert.AreEqual(0L, backlog.ActiveCount);
            Assert.AreEqual(0L, backlog.HeldSourceBytes);
            Assert.IsNull(backlog.OldestCreatedUtc);
            await Phase14ScenarioEvidence.RecordAsync(
                point == TransientRuntimeFaultPoint.BeforeFrameHistoryCommit
                    ? "transient-runtime-frame-history-before-commit"
                    : "transient-runtime-frame-history-after-commit",
                $"fault-point-{point}-expected-succeeded-{expectedSucceeded}",
                point.ToString(),
                ["frame-history-fault-observed", "causal-result-preserved", "restart-drained-frames", "source-holds-released"])
                .ConfigureAwait(false);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [TestMethod]
    public async Task Edge_AdjacentEventFramesWaitForCompleteCausalContextAndAccumulateCanonicalWrappers()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo-transient-runtime-context", Guid.NewGuid().ToString("N"));
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CameraAgent:RawIngressRoot"] = root,
                ["CameraAgent:TransientDetection:Mode"] = "Edge",
                ["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100"
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ICelestialCatalog>(new InMemoryCelestialCatalog([]));
            services.AddSiloTestInfrastructure(configuration);
            using var provider = services.BuildServiceProvider();
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
            var cameraConfiguration = CreateConfiguration(CreateAdjacentFrameScenario(epoch));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(cameraConfiguration);
            await StageVirtualFramesAsync(provider, cameraConfiguration, epoch, 8).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();

            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
            Assert.IsTrue(await worker.ProcessCandidateAsync(CancellationToken.None).ConfigureAwait(false));

            using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}");
            await connection.OpenAsync().ConfigureAwait(false);
            Assert.AreEqual(2L, await ScalarAsync(
                connection, "SELECT COUNT(*) FROM transient_candidates WHERE phase = 'finalized';").ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(
                connection, "SELECT COUNT(DISTINCT event_id) FROM transient_candidates;").ConfigureAwait(false));
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.observation_extraction_json, j.finalization_payload
                FROM transient_worker_candidates c
                JOIN transient_candidates j ON j.candidate_id = c.candidate_id
                JOIN raw_captures r ON r.raw_capture_row_id = c.target_raw_capture_row_id
                ORDER BY r.capture_sequence;
                """;
            using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync().ConfigureAwait(false));
            var firstExtraction = TransientCandidateExtractionJson.Parse(await reader.GetFieldValueAsync<byte[]>(0).ConfigureAwait(false));
            var firstReceipt = TransientCandidateDeliveryJson.ParseFinalization(
                await reader.GetFieldValueAsync<byte[]>(1).ConfigureAwait(false));
            Assert.IsTrue(firstExtraction.Background.Sources.Any(
                static source => source.Disposition == TransientTemporalSourceDisposition.ExcludedKnownEvent));
            Assert.IsNotNull(firstReceipt.Value);
            Assert.HasCount(1, firstReceipt.Value.Event.Observations);
            Assert.IsTrue(await reader.ReadAsync().ConfigureAwait(false));
            var secondReceipt = TransientCandidateDeliveryJson.ParseFinalization(
                await reader.GetFieldValueAsync<byte[]>(1).ConfigureAwait(false));
            Assert.IsNotNull(secondReceipt.Value);
            Assert.HasCount(2, secondReceipt.Value.Event.Observations);
            Assert.HasCount(2, secondReceipt.Value.Event.Assessments);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    internal static async Task StageVirtualFramesAsync(
        ServiceProvider provider,
        CameraModuleConfig cameraConfiguration,
        DateTimeOffset epoch,
        int frameCount = 5,
        int? crowdedFrameCandidates = null,
        bool invalidLevels = false,
        Func<int, CameraModuleConfig>? configurationForFrame = null,
        Func<int, (int Count, int Offset)>? candidatesPerFrame = null,
        byte? firstDistinctByte = null,
        Func<CaptureLoopSubmission, CaptureCycleEvidence>? cycleEvidence = null,
        RawCaptureGraphBinding? graphBinding = null)
    {
        var ingress = provider.GetRequiredService<IRawCaptureIngress>();
        await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var clock = new ExposureTestTimeProvider(epoch, true);
        var module = new VirtualSkyCameraModule(
            clock,
            provider.GetRequiredService<ICelestialCatalog>(),
            new ProjectedSceneStore(),
            stagingStore: provider.GetRequiredService<IProjectedSceneStagingStore>());
        await module.InitializeAsync(cameraConfiguration, CancellationToken.None).ConfigureAwait(false);
        var laneStore = provider.GetRequiredService<ICaptureLaneStore>();
        var definitions = provider.GetRequiredService<CaptureLanePolicy>().Definitions;
        var lane = definitions.Single(static value => value.Name == "transient");
        var handler = provider.GetServices<ICaptureLaneHandler>().Single(static value => value.Lane == "transient");
        for (var index = 0; index < frameCount; index++)
        {
            var captureConfiguration = configurationForFrame?.Invoke(index) ?? cameraConfiguration;
            if (configurationForFrame is not null)
                await module.InitializeAsync(captureConfiguration, CancellationToken.None).ConfigureAwait(false);
            var request = new CaptureRequest(
                epoch.AddSeconds(index * 5),
                TimeSpan.FromSeconds(5),
                CaptureMode.Still,
                new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null));
            // Keep the fixture's requested five-second cadence while accelerating the exposure itself.
            var untilStart = request.RequestedStartUtc - clock.GetUtcNow();
            if (untilStart > TimeSpan.Zero) clock.Advance(untilStart);
            var capture = await module.CaptureAsync(request, CancellationToken.None).ConfigureAwait(false);
            var frame = capture.Frame!;
            if (firstDistinctByte is { } first)
            {
                var pixels = frame.PixelData.ToArray();
                pixels[0] = checked((byte)(first + index));
                frame = frame with { PixelData = pixels };
            }
            if (crowdedFrameCandidates is not null || candidatesPerFrame is not null)
            {
                var width = cameraConfiguration.Rig.Sensor.WidthPixels;
                var height = cameraConfiguration.Rig.Sensor.HeightPixels;
                var strideBytes = checked(width * 2);
                var pixels = new byte[checked(strideBytes * height)];
                var (count, offset) = candidatesPerFrame is not null
                    ? candidatesPerFrame(index)
                    : index == 4 ? (crowdedFrameCandidates!.Value, 0) : (0, 0);
                for (var component = 0; component < count; component++)
                {
                    var gridIndex = offset + component;
                    var column = gridIndex % 8;
                    var row = gridIndex / 8;
                    var horizontal = (column + row) % 2 == 0;
                    for (var sample = 0; sample < 4; sample++)
                    {
                        // Keep the grid inside the circular field and each streak beyond the 24-pixel association gap.
                        var x = 48 + column * 32 + (horizontal ? sample + 1 : 3);
                        var y = 64 + row * 32 + (horizontal ? 3 : sample + 1);
                        BinaryPrimitives.WriteUInt16LittleEndian(
                            new Span<byte>(pixels, y * strideBytes + x * 2, 2),
                            10_000);
                    }
                }
                frame = frame with
                {
                    Width = width,
                    Height = height,
                    StrideBytes = strideBytes,
                    PixelData = pixels
                };
            }
            var extra = new Dictionary<string, string>(frame.Metadata.Extra ?? new Dictionary<string, string>(), StringComparer.Ordinal)
            {
                ["sensorAdcBitDepth"] = "16"
            };
            if (invalidLevels)
            {
                extra.Remove("blackLevelAdu");
                extra.Remove("whiteLevelAdu");
            }
            else
            {
                extra["blackLevelAdu"] = "0";
                extra["whiteLevelAdu"] = ushort.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            capture = capture with
            {
                Frame = frame with
                {
                    Metadata = frame.Metadata with { Extra = extra },
                    Layout = frame.Layout! with
                    {
                        BlackLevel = invalidLevels ? null : 0,
                        WhiteLevel = invalidLevels ? null : ushort.MaxValue
                    }
                }
            };
            var submission = new CaptureLoopSubmission(
                request,
                capture,
                request.RequestedStartUtc,
                TimeSpan.FromSeconds(1),
                TimeSpan.Zero);
            if (cycleEvidence is not null)
                submission = submission with { CycleEvidence = cycleEvidence(submission) };
            Assert.IsNotNull(await ingress.AcceptAsync(
                captureConfiguration, submission, graphBinding, CancellationToken.None).ConfigureAwait(false));
            foreach (var completedLane in definitions.Where(static value => value.Name != "transient"))
            {
                var completedLease = await laneStore.ClaimAsync(
                    completedLane, $"{completedLane.Name}-test", cameraConfiguration, CancellationToken.None).ConfigureAwait(false);
                if (completedLease is not null)
                {
                    await laneStore.CompleteAsync(completedLease, CancellationToken.None).ConfigureAwait(false);
                }
            }
            var lease = await laneStore.ClaimAsync(
                lane, "transient-test", cameraConfiguration, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(lease);
            var result = await handler.HandleAsync(lease.Context, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome);
            await laneStore.CompleteAsync(lease, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task AcceptSingleRawCaptureAsync(
        ServiceProvider provider,
        CameraModuleConfig cameraConfiguration,
        DateTimeOffset captureUtc)
    {
        var ingress = provider.GetRequiredService<IRawCaptureIngress>();
        await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var clock = new ExposureTestTimeProvider(captureUtc, true);
        var module = new VirtualSkyCameraModule(
            clock,
            provider.GetRequiredService<ICelestialCatalog>(),
            new ProjectedSceneStore(),
            stagingStore: provider.GetRequiredService<IProjectedSceneStagingStore>());
        await module.InitializeAsync(cameraConfiguration, CancellationToken.None).ConfigureAwait(false);
        var request = new CaptureRequest(
            captureUtc,
            TimeSpan.FromSeconds(5),
            CaptureMode.Still,
            new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null));
        var capture = await module.CaptureAsync(request, CancellationToken.None).ConfigureAwait(false);
        var frame = capture.Frame!;
        var extra = new Dictionary<string, string>(frame.Metadata.Extra ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            ["sensorAdcBitDepth"] = "16",
            ["blackLevelAdu"] = "0",
            ["whiteLevelAdu"] = ushort.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        capture = capture with
        {
            Frame = frame with
            {
                Metadata = frame.Metadata with { Extra = extra },
                Layout = frame.Layout! with
                {
                    BlackLevel = 0,
                    WhiteLevel = ushort.MaxValue
                }
            }
        };
        var submission = new CaptureLoopSubmission(
            request,
            capture,
            request.RequestedStartUtc,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);
        Assert.IsNotNull(await ingress.AcceptAsync(
            cameraConfiguration, submission, CancellationToken.None).ConfigureAwait(false));
        var laneStore = provider.GetRequiredService<ICaptureLaneStore>();
        var definitions = provider.GetRequiredService<CaptureLanePolicy>().Definitions;
        foreach (var completedLane in definitions.Where(static value => value.Name != "transient"))
        {
            var completedLease = await laneStore.ClaimAsync(
                completedLane, $"{completedLane.Name}-test", cameraConfiguration, CancellationToken.None).ConfigureAwait(false);
            if (completedLease is not null)
            {
                await laneStore.CompleteAsync(completedLease, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static TransientRuntimeOperationTarget Target(TransientRuntimeQuarantineRecord item) => new(
        item.RawCaptureRowId, item.LaneWorkId, item.OuterLaneWorkId, item.AgentId, item.CaptureSequence,
        item.CaptureId, item.ArtifactId, item.ManifestSha256, item.PayloadSha256,
        item.ProcessingProfileSha256, item.Mode,
        item.Required, item.OuterLaneState, item.WorkState, item.FrameState, item.FailureReason,
        item.OuterLaneUpdatedUtc, item.WorkUpdatedUtc, item.FrameUpdatedUtc,
        new TransientRuntimeExternalOwnershipEvidence("d331-0821084607", new string('D', 64), true));

    private static async Task<TransientCandidateBacklog> AssertBacklogMatchesDurableStateAsync(
        ServiceProvider provider,
        SqliteConnection connection)
    {
        var backlog = await provider.GetRequiredService<ITransientCandidateJournal>()
            .ReadBacklogAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(
            await ScalarAsync(connection, """
                SELECT (SELECT COUNT(*) FROM transient_capture_work WHERE state IN ('pending', 'quarantined')) +
                    (SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0);
                """).ConfigureAwait(false),
            backlog.ActiveCount);
        Assert.AreEqual(
            await ScalarAsync(connection, """
                SELECT COALESCE(SUM(payload_length), 0) FROM raw_captures WHERE raw_capture_row_id IN (
                    SELECT raw_capture_row_id FROM transient_capture_work WHERE state IN ('pending', 'quarantined')
                    UNION
                    SELECT s.raw_capture_row_id FROM transient_candidate_sources s
                    JOIN transient_candidates c ON c.candidate_id = s.candidate_id
                    WHERE c.source_hold_released = 0);
                """).ConfigureAwait(false),
            backlog.HeldSourceBytes);
        var oldest = await ScalarNullableLongAsync(connection, """
            SELECT MIN(created_unix_ms) FROM (
                SELECT created_unix_ms FROM transient_capture_work WHERE state IN ('pending', 'quarantined')
                UNION ALL
                SELECT created_unix_ms FROM transient_candidates WHERE source_hold_released = 0);
            """).ConfigureAwait(false);
        Assert.AreEqual(
            oldest.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(oldest.Value) : null,
            backlog.OldestCreatedUtc);
        return backlog;
    }

    private static async Task<string> RuntimeIdentityTupleAsync(SqliteConnection connection)
        => await ScalarStringAsync(connection, """
            SELECT COALESCE(group_concat(value, '|'), '') FROM (
                SELECT candidate_id || ':' || event_id || ':' || observation_id || ':' || assessment_id || ':' || event_version_id AS value
                FROM transient_worker_candidates ORDER BY slot_ordinal);
            """).ConfigureAwait(false);

    private static async Task AssertCanonicalWorkflowAsync(
        SqliteConnection connection,
        TransientOperatingMode mode)
    {
        using var identities = connection.CreateCommand();
        identities.CommandText = """
            SELECT c.candidate_id, c.event_id, c.observation_id, c.assessment_id, c.event_version_id,
                   j.candidate_payload, j.finalization_payload, j.submission_payload,
                   j.candidate_payload_sha256, j.finalization_receipt_identity_sha256, j.submission_identity_sha256,
                   j.source_hold_released
            FROM transient_worker_candidates c
            JOIN transient_candidates j ON j.candidate_id = c.candidate_id;
            """;
        using var reader = await identities.ExecuteReaderAsync().ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync().ConfigureAwait(false));
        var candidateId = Guid.ParseExact(reader.GetString(0), "N");
        var eventId = Guid.ParseExact(reader.GetString(1), "N");
        var observationId = Guid.ParseExact(reader.GetString(2), "N");
        var assessmentId = Guid.ParseExact(reader.GetString(3), "N");
        var eventVersionId = Guid.ParseExact(reader.GetString(4), "N");
        var candidateBytes = await reader.GetFieldValueAsync<byte[]>(5).ConfigureAwait(false);
        var candidateIdentity = reader.GetString(8);
        var parsedCandidate = TransientContractJson.ParseCandidate(candidateBytes);
        Assert.IsTrue(parsedCandidate.Validation.IsValid, parsedCandidate.Validation.ReasonCode);
        Assert.IsNotNull(parsedCandidate.Value);
        Assert.AreEqual(candidateId, parsedCandidate.Value.CandidateId);
        Assert.AreEqual(eventId, parsedCandidate.Value.EventId);
        Assert.AreEqual(candidateIdentity, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(candidateBytes)));
        if (mode == TransientOperatingMode.Edge)
        {
            var receiptBytes = await reader.GetFieldValueAsync<byte[]>(6).ConfigureAwait(false);
            var receiptIdentity = reader.GetString(9);
            var parsedReceipt = TransientCandidateDeliveryJson.ParseFinalization(receiptBytes);
            Assert.IsTrue(parsedReceipt.Validation.IsValid, parsedReceipt.Validation.ReasonCode);
            Assert.IsNotNull(parsedReceipt.Value);
            Assert.AreEqual(candidateId, parsedReceipt.Value.CandidateId);
            Assert.AreEqual(eventId, parsedReceipt.Value.EventId);
            Assert.AreEqual(receiptIdentity, parsedReceipt.Value.ReceiptIdentitySha256);
            Assert.AreEqual(eventId, parsedReceipt.Value.Event.EventId);
            Assert.AreEqual(eventVersionId, parsedReceipt.Value.Event.EventVersionId);
            Assert.AreEqual(1, parsedReceipt.Value.Event.Version);
            Assert.IsNull(parsedReceipt.Value.Event.PreviousEventVersionId);
            Assert.IsTrue(parsedReceipt.Value.Event.Observations.Any(value =>
                value.ObservationId == observationId && value.Extraction.OriginatingCandidateId == candidateId));
            Assert.IsTrue(parsedReceipt.Value.Event.Assessments.Any(value => value.AssessmentId == assessmentId));
            Assert.AreEqual(1L, reader.GetInt64(11));
        }
        else
        {
            var submissionBytes = await reader.GetFieldValueAsync<byte[]>(7).ConfigureAwait(false);
            var submissionIdentity = reader.GetString(10);
            var parsedSubmission = TransientCandidateDeliveryJson.ParseSubmission(submissionBytes);
            Assert.IsTrue(parsedSubmission.Validation.IsValid, parsedSubmission.Validation.ReasonCode);
            Assert.IsNotNull(parsedSubmission.Value);
            Assert.AreEqual(candidateId, parsedSubmission.Value.CandidateId);
            Assert.AreEqual(eventId, parsedSubmission.Value.EventId);
            Assert.AreEqual(candidateId, parsedSubmission.Value.Candidate.CandidateId);
            Assert.AreEqual(eventId, parsedSubmission.Value.Candidate.EventId);
            Assert.AreEqual(submissionIdentity, parsedSubmission.Value.SubmissionIdentitySha256);
            Assert.AreEqual(0L, reader.GetInt64(11));
        }
        Assert.IsFalse(await reader.ReadAsync().ConfigureAwait(false));
    }

    internal static CameraModuleConfig CreateConfiguration(
        VirtualTransientScenarioDefinition? scenario = null,
        VirtualCloudScenarioDefinition? cloudScenario = null,
        int width = 64,
        int height = 48)
    {
        var options = JsonSerializer.SerializeToElement(new
        {
            seed = 63,
            maximumResults = 1,
            magnitudeZeroElectronsPerSecond = 1_000d,
            backgroundElectronsPerSecond = 1d,
            psfSigmaPixels = 1d,
            psfRadiusPixels = 4d,
            vignettingStrength = 0.1,
            bias = 0d,
            readNoiseStandardDeviation = 0d,
            shotNoiseEnabled = false,
            transientScenario = scenario,
            cloudScenario
        });
        return new CameraModuleConfig(
            new ObservatoryLocation(35.347, -113.878, 0, "America/Phoenix"),
            new CameraModuleDescriptor("VirtualSky", options),
            new CameraRigConfig(
                new SensorProfile(
                    "TransientRuntimeFixture", width, height, 5.86, SensorColorMode.Mono,
                    CameraPixelFormat.Mono16, SensorResponseMode.Monochrome,
                    SensorRecipeVersion: "transient-runtime-v1"),
                new OpticsProfile(
                    "EquidistantFisheye", 0, 180, 0, LensKind.Fisheye,
                    width / 2d, height / 2d, Math.Min(width, height) / 2d - 1,
                    CalibrationVersion: "transient-runtime-optics-v1"),
                new RigOrientation(90, 0, 0),
                new PipelineExposureProfile(
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(1),
                    1,
                    1)),
            new CapturePipelineConfig([
                new CaptureProcessingStepConfig("ProjectedScene", "scene", 5, DependsOn: ["$raw"])
            ]),
            AgentId: "transient-runtime-agent");
    }

    internal static VirtualTransientScenarioDefinition CreateOneFrameScenario(
        DateTimeOffset epoch,
        double offsetSeconds = 20) => new()
        {
            ScenarioId = "runtime-one-frame",
            ScenarioVersion = "1",
            Seed = 63,
            EpochUtc = epoch,
            TemporalSampleCount = 8,
            SkyTracks =
        [
            new VirtualTransientSkyTrack
            {
                PrimitiveId = "runtime-sky-track",
                Keyframes =
                [
                    new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = offsetSeconds,
                        AltitudeDegrees = 65,
                        AzimuthDegrees = 270,
                        Magnitude = -10,
                        AngularWidthDegrees = 0.25
                    },
                    new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = offsetSeconds + 1,
                        AltitudeDegrees = 65,
                        AzimuthDegrees = 90,
                        Magnitude = -10,
                        AngularWidthDegrees = 0.25
                    }
                ]
            }
        ],
            SensorTracks =
        [
            new VirtualTransientSensorTrack
            {
                PrimitiveId = "runtime-track",
                Keyframes =
                [
                    new VirtualTransientSensorKeyframe
                    {
                        OffsetSeconds = offsetSeconds,
                        PixelX = 16,
                        PixelY = 24,
                        ElectronsPerSecond = 10_000_000
                    },
                    new VirtualTransientSensorKeyframe
                    {
                        OffsetSeconds = offsetSeconds + 1,
                        PixelX = 48,
                        PixelY = 24,
                        ElectronsPerSecond = 10_000_000
                    }
                ]
            }
        ]
        };

    private static VirtualTransientScenarioDefinition CreateAdjacentFrameScenario(DateTimeOffset epoch) => new()
    {
        ScenarioId = "runtime-adjacent-frames",
        ScenarioVersion = "1",
        Seed = 63,
        EpochUtc = epoch,
        TemporalSampleCount = 8,
        SkyTracks =
        [
            new VirtualTransientSkyTrack
            {
                PrimitiveId = "runtime-adjacent-track",
                Keyframes =
                [
                    new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = 20,
                        AltitudeDegrees = 65,
                        AzimuthDegrees = 270,
                        Magnitude = -10,
                        AngularWidthDegrees = 0.25
                    },
                    new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = 26,
                        AltitudeDegrees = 65,
                        AzimuthDegrees = 90,
                        Magnitude = -10,
                        AngularWidthDegrees = 0.25
                    }
                ]
            }
        ]
    };

    internal static ServiceProvider CreateProvider(
        string root,
        int? maximumAdjacentStartIntervalSeconds = null,
        ITransientRuntimeFaultInjector? faultInjector = null,
        ITransientCandidateFaultInjector? candidateFaultInjector = null,
        TimeProvider? timeProvider = null,
        TransientOperatingMode mode = TransientOperatingMode.Edge,
        bool exposureIntegratedStarMask = false, bool causalSatellites = false, bool required = false,
        int? optionalMaximumPendingCount = null,
        long? optionalMaximumPendingBytes = null,
        Action<IServiceCollection>? configureServices = null, TimeLapseOptions? timeLapses = null,
        int? candidateTimeoutMinutes = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["CameraAgent:RawIngressRoot"] = root,
            ["CameraAgent:TransientDetection:Mode"] = mode.ToString(),
            ["CameraAgent:TransientDetection:Required"] = required.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["CameraAgent:TransientDetection:ExposureIntegratedStarMask"] = exposureIntegratedStarMask.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled"] = causalSatellites.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100"
        };
        if (maximumAdjacentStartIntervalSeconds.HasValue)
        {
            values["CameraAgent:TransientDetection:MaximumAdjacentStartIntervalSeconds"] =
                maximumAdjacentStartIntervalSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (candidateTimeoutMinutes.HasValue)
        {
            values["CameraAgent:TransientDetection:CandidateTimeoutMinutes"] =
                candidateTimeoutMinutes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (optionalMaximumPendingCount.HasValue)
        {
            values["CameraAgent:CaptureDistribution:OptionalMaximumPendingCount"] =
                optionalMaximumPendingCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (optionalMaximumPendingBytes.HasValue)
        {
            values["CameraAgent:CaptureDistribution:OptionalMaximumPendingBytes"] =
                optionalMaximumPendingBytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (timeLapses is not null)
        {
            values["CameraAgent:TimeLapses:Enabled"] = timeLapses.Enabled.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values["CameraAgent:TimeLapses:RigProfileSha256"] = timeLapses.RigProfileSha256;
        }
        var services = new ServiceCollection();
        services.AddLogging();
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }
        services.AddSingleton<ICelestialCatalog>(new InMemoryCelestialCatalog([]));
        services.AddSiloTestInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        if (faultInjector is not null)
        {
            services.AddSingleton(faultInjector);
            services.AddSingleton<ITransientRuntimeFaultInjector>(faultInjector);
        }
        if (candidateFaultInjector is not null)
        {
            services.AddSingleton(candidateFaultInjector);
            services.AddSingleton<ITransientCandidateFaultInjector>(candidateFaultInjector);
        }
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static TransientCandidateV1 CreateAssociationCandidate(
        Guid eventId,
        DateTimeOffset startedUtc,
        double yOffset)
    {
        var candidateId = Guid.NewGuid();
        var evidenceId = Guid.NewGuid();
        var source = new TransientSourceEvidenceReferenceV1(
            TransientSourceEvidenceReferenceV1.CurrentSchemaVersion,
            evidenceId,
            new TransientWholeArtifactLocatorV1(
                TransientWholeArtifactLocatorV1.CurrentSchemaVersion,
                TransientSourceLocatorKind.WholeArtifact,
                new TransientArtifactReferenceV1(
                    Guid.NewGuid(), FrameArtifactRole.Raw, "raw", new string('A', 64), new string('B', 64))),
            startedUtc,
            startedUtc.AddSeconds(1),
            TransientTimingQuality.Reported,
            new TransientTimingProvenanceV1("test", "1"));
        return new TransientCandidateV1(
            TransientCandidateV1.CurrentSchemaVersion,
            candidateId,
            eventId,
            "transient-runtime-agent",
            TransientCandidateState.Provisional,
            startedUtc.AddSeconds(1),
            evidenceId,
            [source],
            new TransientObservationProvenanceV1(new string('C', 64), "calibration", "mask", "profile"),
            new TransientObservationExtractionV1(
                candidateId,
                new TransientExtractionProducerV1(
                    TransientExtractionProducerV1.CurrentSchemaVersion,
                    TransientExtractionProducerKind.DeterministicAlgorithm,
                    "test",
                    "1"),
                new string('D', 64)),
            new TransientGeometryV1(
                evidenceId,
                10,
                20,
                new TransientBoundingRegionV1(0, yOffset, 10, 1),
                [new TransientPointV1(0, yOffset), new TransientPointV1(10, yOffset)]),
            null,
            []);
    }

    private static async Task<SqliteConnection> OpenAsync(string root)
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}");
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static void Cleanup(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                Assert.Fail($"Condition was not satisfied within {timeout}.");
            }
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private sealed class SqliteRuntimeFaultInjector(
        TransientRuntimeFaultPoint point,
        int errorCode) : ITransientRuntimeFaultInjector
    {
        private int _thrown;

        public void Inject(TransientRuntimeFaultPoint current)
        {
            if (current == point && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new SqliteException("Injected transient SQLite storage failure.", errorCode, errorCode);
            }
        }
    }

    private sealed class BlockingSqliteRuntimeFaultInjector(
        TransientRuntimeFaultPoint point,
        int errorCode) : ITransientRuntimeFaultInjector, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private int _attempts;
        private int _completedAttempts;
        private int _enabled = 1;

        internal int Attempts => Volatile.Read(ref _attempts);

        internal int CompletedAttempts => Volatile.Read(ref _completedAttempts);

        public void Inject(TransientRuntimeFaultPoint current)
        {
            if (current != point || Volatile.Read(ref _enabled) == 0)
            {
                return;
            }
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt > 1 && !_release.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("The test did not release the blocked SQLite failure.");
            }
            Interlocked.Increment(ref _completedAttempts);
            if (Volatile.Read(ref _enabled) != 0)
            {
                throw new SqliteException("Injected persistent transient SQLite storage failure.", errorCode, errorCode);
            }
        }

        internal void BlockNextAttempt() => _release.Reset();

        internal void ReleaseBlockedAttempt() => _release.Set();

        internal void Disable() => Volatile.Write(ref _enabled, 0);

        public void Dispose() => _release.Dispose();
    }

    private sealed class ThrowingRuntimeFaultInjector(
        TransientRuntimeFaultPoint point,
        int triggerOnCall = 1) : ITransientRuntimeFaultInjector
    {
        private int _calls;
        private int _thrown;

        internal bool WasInjected => Volatile.Read(ref _thrown) != 0;

        public void Inject(TransientRuntimeFaultPoint current)
        {
            if (current == point && Interlocked.Increment(ref _calls) == triggerOnCall && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new InvalidOperationException("Injected transient runtime fault.");
            }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private long _utcTicks = utcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test callers pass internal constant SQL only.")]
    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(
            await command.ExecuteScalarAsync().ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test callers pass internal constant SQL only.")]
    private static async Task<long?> ScalarNullableLongAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
        return value is null or DBNull
            ? null
            : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test callers pass internal constant SQL only.")]
    private static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(
            await command.ExecuteScalarAsync().ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture)!;
    }
}
