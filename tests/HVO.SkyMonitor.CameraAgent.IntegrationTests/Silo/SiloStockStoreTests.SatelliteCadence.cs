using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.S3;
using Amazon.S3.Model;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Configuration;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const int CadenceCaptureCount = 8;
    private const int CadenceMissingOrdinal = 5;
    private const int CadenceSlowOrdinal = 6;
    private const long WorkingSetGrowthTarget = 1_536L * 1024 * 1024;
    private const string CadenceCameraId = "installed-satellite-cadence";
    private const string CadenceObject = "25544";
    private static readonly TimeSpan CadenceInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CadencePoll = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan CadenceCaptureLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CadenceDrainLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstrumentedW2DrainLimit = TimeSpan.FromSeconds(150);
    private static readonly DateTimeOffset CadenceEpoch = new(2026, 10, 20, 13, 3, 20, TimeSpan.Zero);
    private static readonly ObserverLocation CadenceObserver = new(47.6062, -122.3321, 50);

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(false, false, DisplayName = "SatelliteCadenceW1Baseline")]
    [DataRow(false, true, DisplayName = "SatelliteCadenceW1Installed")]
    [DataRow(true, false, DisplayName = "SatelliteCadenceW2Baseline")]
    [DataRow(true, true, DisplayName = "SatelliteCadenceW2Installed")]
    public async Task SatelliteCadencePublishesExactInstalledProducts(bool color, bool satellites)
    {
        var coverageInstrumented = IsCoverletInstrumented(typeof(SiloS3ObjectStore).Assembly.DefinedTypes);
        var drainLimit = GetCadenceDrainLimit(color, coverageInstrumented);
        TestContext.WriteLine(FormattableString.Invariant(
            $"cadence coverage_instrumented={(coverageInstrumented ? "true" : "false")} drain_limit_ms={drainLimit.TotalMilliseconds:F0}"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        // The case timer starts before setup, so leave room for setup and exact readback.
        deadline.CancelAfter(GetCadenceCaseLimit(drainLimit));
        var token = deadline.Token;
        var arrivals = new CadenceArrivals();
        var orbit = await CadenceOrbit.LoadAsync(arrivals, token).ConfigureAwait(false);
        var scenario = await orbit.CreateScenarioAsync(color, token).ConfigureAwait(false);
        var configuration = await CadenceConfigurationAsync(color, satellites, scenario, token).ConfigureAwait(false);
        // The installed binding, versioned bucket and confined writer are the same ones used by the installed recovery tests.
        var access = RandomHex(12);
        var secret = RandomHex(24);
        var stock = BuildStockContainer(access, secret, "on");
        await using var stockLease = stock.ConfigureAwait(false);
        await stock.StartAsync(token).ConfigureAwait(false);
        var endpoint = Endpoint(stock);
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, access, secret);
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"),
            CameraAgentSiloBinding.StoreIdFor(instance), CameraAgentSiloBinding.BucketFor(instance));
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(stock, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(admin, binding, writer.Access, token).ConfigureAwait(false);

        var pause = Guid.NewGuid();
        var lifecycleToken = RandomHex(24);
        var settings = InstalledSettings(binding, endpoint, writer, pause, lifecycleToken);
        settings["CameraAgent:Observatory:LatitudeDegrees"] = CadenceObserver.LatitudeDegrees.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:Observatory:LongitudeDegrees"] = CadenceObserver.LongitudeDegrees.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:Observatory:ElevationMeters"] = CadenceObserver.ElevationMeters.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:TransientDetection:Mode"] = "Edge";
        settings["CameraAgent:TimeSync:Enabled"] = "false";
        settings["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100";
        settings["CameraAgent:TransientDetection:ExposureIntegratedStarMask"] = "true";
        settings["CameraAgent:TransientDetection:StarMaximumMagnitude"] = "-30";
        settings["CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled"] = satellites.ToString(CultureInfo.InvariantCulture);
        var root = Directory.CreateTempSubdirectory("silo-cadence-").FullName;
        using var fixture = new CameraAgentIntegrationFixture();
        var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 5, usesSilo: true);
        var priorKeys = Environment.GetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable);
        var priorLocal = Environment.GetEnvironmentVariable(DeploymentLocalSettings.PathVariable);
        try
        {
            var keys = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
            foreach (var (key, value) in settings)
                await File.WriteAllTextAsync(Path.Combine(keys, key.Replace(":", "__", StringComparison.Ordinal)), value, token)
                    .ConfigureAwait(false);
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, keys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, Path.Combine(root, DeploymentLocalSettings.FileName));

            using var captureDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            captureDeadline.CancelAfter(CadenceCaptureLimit);
            var clock = new CadenceClock();
            CadenceStore? observedStore = null;
            await fixture.InitializeAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<Func<ISiloObjectStore, ISiloObjectStore>>(store => observedStore = new CadenceStore(store));
                services.AddSingleton<ICameraModuleFactory>(provider => new CadenceModuleFactory(
                    provider.GetRequiredService<CameraModuleFactory>(), arrivals));
                services.AddSingleton<ICameraAgentOrbitalTimeSource>(orbit);
                services.AddSingleton<ICameraAgentRetainedAstrometryService>(new CadenceAstrometry(journal, () => orbit.Projection));
                services.AddSingleton<RetainedCausalSatelliteInputReader>();
                services.AddSingleton(provider =>
                    new CadenceCausalReader(provider.GetRequiredService<RetainedCausalSatelliteInputReader>(), arrivals));
                services.AddSingleton<ICausalSatelliteInputReader>(provider => provider.GetRequiredService<CadenceCausalReader>());
            }, settings, root, _ => configuration).ConfigureAwait(false);

            using var scope = fixture.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var config = await services.GetRequiredService<ICameraAgentConfigurationLoader>()
                .LoadAsync(token).ConfigureAwait(false);
            services.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateGraph(config).DisposeSteps();
            orbit.Projection = RigProjectionContextFactory.Create(config.Rig);
            await orbit.InstallAsync(services.GetRequiredService<IOrbitalElementsStore>(), token).ConfigureAwait(false);
            var reader = new CadenceReadback(services, journal, root, binding.StoreId, satellites);
            using var client = fixture.CreateCameraAgentClient();
            client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", lifecycleToken);
            await WaitCadenceAsync(async ct =>
            {
                using var result = await client.GetAsync(VerifyInstallationRoute, ct).ConfigureAwait(false);
                if (result.StatusCode == HttpStatusCode.ServiceUnavailable) return null;
                result.EnsureSuccessStatusCode();
                return result.StatusCode.ToString();
            }, token).ConfigureAwait(false);

            TestContext.WriteLine(FormattableString.Invariant(
                $"cadence workload={(color ? "W2" : "W1")} satellites={satellites} config={PayloadChecksum.ComputeSha256(System.Text.Encoding.UTF8.GetBytes(configuration))} scenario={CaptureContractJson.ComputeCanonicalJsonSha256(scenario)} snapshot={orbit.Snapshot.Manifest.ManifestSha256} time={orbit.Time.EarthOrientationSha256}/{orbit.Time.LeapSecondsSha256}"));
            using var process = Process.GetCurrentProcess();
            await services.GetRequiredService<SqliteTransientRuntimeStore>().InitializeAsync(token).ConfigureAwait(false);
            var initial = await reader.SampleAsync(process, token).ConfigureAwait(false);
            Assert.IsNotNull(observedStore);
            var ioAtStart = observedStore.ReadTotals();
            Assert.AreEqual(0L, initial.ActiveCount);
            var bucketAtStart = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            using var observationsCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var observationToken = observationsCancellation.Token;
            var frames = Enumerable.Range(1, CadenceCaptureCount).Select(ordinal =>
                reader.ReadFrameAsync(arrivals, ordinal, color, observationToken)).ToArray();
            var centered = reader.ReadCenteredAsync(arrivals, observationToken);
            using var sampler = CancellationTokenSource.CreateLinkedTokenSource(token);
            var resources = reader.SampleUntilCancelledAsync(initial, sampler.Token);
            try
            {
                using var resumed = await client.PostAsJsonAsync(LifecyclePrefix + "/first-resume",
                    new { FirstBootId = pause, ExpectedVersion = 1 }, token).ConfigureAwait(false);
                resumed.EnsureSuccessStatusCode();
                var last = await arrivals.ReadLastBufferAsync(captureDeadline.Token, token).ConfigureAwait(false);
                await reader.ReadAdmissionAsync(last.Ordinal, token).ConfigureAwait(false);
                Assert.AreEqual(CaptureAdmissionState.Running, services.GetRequiredService<CaptureAdmissionCoordinator>().Snapshot.State);
                await services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().StopAsync(token)
                    .ConfigureAwait(false);
                var observations = await Task.WhenAll(frames).ConfigureAwait(false);
                var window = await centered.ConfigureAwait(false);
                var end = await WaitCadenceAsync(async ct =>
                {
                    var sample = await reader.SampleAsync(process, ct).ConfigureAwait(false);
                    return sample.ActiveCount == 0 ? sample : null;
                }, token).ConfigureAwait(false);
                var drain = Stopwatch.GetElapsedTime(last.Available, end.Timestamp);
                await sampler.CancelAsync().ConfigureAwait(false);
                var peak = await resources.ConfigureAwait(false);
                process.Refresh();
                var cpuUsed = process.TotalProcessorTime - cpu;
                var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                var added = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false) - bucketAtStart;
                Assert.IsGreaterThanOrEqualTo(8L * (color ? 12_879_360 : 4_708_352), added.Bytes);
                WriteCadenceEvidence(observations, window, initial, peak, end, drain, cpuUsed,
                    allocatedBytes, added, observedStore.ReadTotals() - ioAtStart);
                Assert.IsLessThanOrEqualTo(drainLimit, drain, "The final admission and its downstream work must drain.");
                Assert.IsLessThanOrEqualTo(services.GetRequiredService<SiloInstalledSettings>().MaximumStagedBytes, peak.SpoolBytes);
                Assert.IsLessThanOrEqualTo(2 * CadenceCaptureCount, peak.LaneCount);
                Assert.IsLessThanOrEqualTo(CadenceCaptureCount * CausalSatelliteAssociation.MaximumCandidates, end.CandidateCount);
                Assert.AreEqual(CadenceCaptureCount, (await journal.ReadAllAsync(token).ConfigureAwait(false)).Count);
                // Reopen the observed revisions after the timed drain to avoid competing with capture for Silo reads.
                foreach (var view in window.Revisions)
                    await reader.AssertCenteredExactAsync(view, token).ConfigureAwait(false);
                if (satellites)
                {
                    var slowRead = services.GetRequiredService<CadenceCausalReader>().CancelledReadDuration;
                    Assert.IsGreaterThan(TimeSpan.Zero, slowRead, "The stalled read must reach the worker and observe cancellation.");
                    TestContext.WriteLine(FormattableString.Invariant($"cadence cancelled_read_ms={slowRead.TotalMilliseconds:F1}"));
                    const int firstCausalFrame = 3;
                    var frame = observations[firstCausalFrame - 1];
                    Assert.IsNotNull(frame.Assessment);
                    Assert.IsNotNull(frame.Prediction);
                    var assessmentId = await reader.RecheckRetainedAssessmentAsync(firstCausalFrame, frame.Assessment.Value,
                        frame.Prediction, token).ConfigureAwait(false);
                    TestContext.WriteLine($"cadence retained_recheck_capture={frame.CaptureId:N} assessment={assessmentId}");
                }
            }
            finally
            {
                await sampler.CancelAsync().ConfigureAwait(false);
                await observationsCancellation.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll([resources, centered, .. frames]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, priorKeys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, priorLocal);
        }
    }

    private static TimeSpan GetCadenceCaseLimit(TimeSpan drainLimit) =>
        CadenceCaptureLimit + drainLimit + TimeSpan.FromMinutes(1);

    private static TimeSpan GetCadenceDrainLimit(bool color, bool coverageInstrumented) =>
        color && coverageInstrumented ? InstrumentedW2DrainLimit : CadenceDrainLimit;

    // Coverlet injects a tracker type into each product module it actually instruments.
    private static bool IsCoverletInstrumented(IEnumerable<Type> types) =>
        types.Any(static type => type.Namespace == "Coverlet.Core.Instrumentation.Tracker");

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(false, false, 300)]
    [DataRow(false, true, 300)]
    [DataRow(true, false, 300)]
    [DataRow(true, true, 390)]
    public void SatelliteCadenceCaseDeadlineAllowsCaptureDrainAndReadback(bool color, bool coverageInstrumented, int seconds)
    {
        var caseLimit = GetCadenceCaseLimit(GetCadenceDrainLimit(color, coverageInstrumented));

        Assert.IsGreaterThan(CadenceCaptureLimit, caseLimit);
        Assert.AreEqual(TimeSpan.FromSeconds(seconds), caseLimit);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("Coverlet.Core.Instrumentation.Tracker", true)]
    [DataRow("Coverlet.Core.Instrumentation.Tracker.Other", false)]
    public void SatelliteCadenceDetectsOnlyCoverletTrackerNamespace(string typeNamespace, bool expected) =>
        Assert.AreEqual(expected, IsCoverletInstrumented([typeof(object), new CadenceTypeWithNamespace(typeNamespace)]));

    [TestMethod]
    [TestCategory("Unit")]
    public void SatelliteCadenceIgnoresUninstrumentedAssembly() =>
        Assert.IsFalse(IsCoverletInstrumented(typeof(object).Assembly.DefinedTypes));

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(false, false, 60)]
    [DataRow(false, true, 60)]
    [DataRow(true, false, 60)]
    [DataRow(true, true, 150)]
    public void SatelliteCadenceDrainLimitDependsOnWorkloadAndInstrumentation(bool color, bool coverageInstrumented, int seconds) =>
        Assert.AreEqual(TimeSpan.FromSeconds(seconds), GetCadenceDrainLimit(color, coverageInstrumented));

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SatelliteCadenceCaptureBudgetReportsMissingBuffersAndPreservesCaseCancellation()
    {
        var arrivals = new CadenceArrivals();
        var cancelled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsExactlyAsync<AssertFailedException>(() =>
            arrivals.ReadLastBufferAsync(cancelled, TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.Contains("8 buffers did not return within the 3-minute capture budget", error.Message);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            arrivals.ReadLastBufferAsync(cancelled, cancelled)).ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task SatelliteCadenceW2ScenarioSpansTheCaptureBudget()
    {
        var token = TestContext.CancellationToken;
        var orbit = await CadenceOrbit.LoadAsync(new CadenceArrivals(), token).ConfigureAwait(false);
        var scenario = await orbit.CreateScenarioAsync(color: true, token).ConfigureAwait(false);
        var keyframes = Assert.ContainsSingle(scenario.SkyTracks).Keyframes;
        Assert.AreEqual(0d, keyframes[0].OffsetSeconds);
        Assert.AreEqual(CadenceCaptureLimit.TotalSeconds, keyframes[^1].OffsetSeconds);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void SatelliteCadenceClosureUsesTheFrozenFutureSlot()
    {
        const int center = 4;
        const int observedOrdinal = 7;
        var started = CadenceEpoch.AddSeconds(25);
        var shutterEnded = started.AddSeconds(1);
        var readout = started.AddSeconds(2);
        var arrival = new CadenceArrival(observedOrdinal, Stopwatch.GetTimestamp(), new(started, shutterEnded, readout));
        var arrivals = new CadenceArrivals();
        var slot = new CenteredWindowSlotSnapshot(2, started, null, null, CenteredWindowSlotState.MissingExposure, null);

        arrivals.Record(arrival);
        Assert.IsNull(MeasureCadenceClosure(arrivals, center, slot, shutterEnded, shutterEnded, arrival.Available - 1));
        slot = slot with
        {
            Exposure = new ExposureKey(new CameraKey("cadence-agent", CadenceCameraId), Guid.NewGuid(), Guid.NewGuid()),
            CaptureSequence = observedOrdinal,
            StartedUtc = started,
            State = CenteredWindowSlotState.Eligible
        };
        Assert.AreEqual(TimeSpan.FromSeconds(1),
            MeasureCadenceClosure(arrivals, center, slot, readout, readout, arrival.Available + Stopwatch.Frequency));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SatelliteCadenceEmptyFutureSlotRequiresAMissedExposure()
    {
        var slot = new CenteredWindowSlotSnapshot(2, CadenceEpoch, null, null, CenteredWindowSlotState.MissingExposure, null);
        var arrivals = new CadenceArrivals();
        var deadline = CadenceEpoch.AddSeconds(5);
        var beforeDeadline = deadline.AddTicks(-1);
        TimeSpan? Measure(CenteredWindowSlotSnapshot frozen, DateTimeOffset cutoff) =>
            MeasureCadenceClosure(arrivals, 4, frozen, cutoff, deadline, 0);

        Assert.IsNull(Measure(slot, deadline));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot, beforeDeadline));
        Assert.IsNull(Measure(slot with { Reason = CenteredWindowRuntimeSchedule.NominalSlotMissed }, beforeDeadline));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { State = CenteredWindowSlotState.FailedAttempt }, deadline));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SatelliteCadenceFutureSlotRequiresAMatchingBufferReturnedByClosure()
    {
        const int center = 4;
        const int future = 7;
        const long returned = 100;
        var started = CadenceEpoch;
        var readout = started.AddSeconds(2);
        var timing = new CaptureAcquisitionTiming(started, started.AddSeconds(1), readout);
        var arrivals = new CadenceArrivals();
        // Give the earlier sequences matching timestamps so only their sequence can disqualify them.
        foreach (var ordinal in new[] { center - 1, center, future })
            arrivals.Record(new(ordinal, returned, timing));
        var exposure = new ExposureKey(new CameraKey("cadence-agent", CadenceCameraId), Guid.NewGuid(), Guid.NewGuid());
        var slot = new CenteredWindowSlotSnapshot(2, started, null, exposure, CenteredWindowSlotState.Eligible, null)
        {
            CaptureSequence = future,
            StartedUtc = started
        };
        TimeSpan? Measure(CenteredWindowSlotSnapshot frozen, long closed) =>
            MeasureCadenceClosure(arrivals, center, frozen, readout, readout, closed);

        Assert.AreEqual(TimeSpan.Zero, Measure(slot, returned));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot, returned - 1));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { StartedUtc = started.AddMilliseconds(2) }, returned));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { StartedUtc = null }, returned));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { CaptureSequence = null }, returned));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { CaptureSequence = center - 1 }, returned));
        Assert.ThrowsExactly<AssertFailedException>(() => Measure(slot with { CaptureSequence = center }, returned));
        Assert.ThrowsExactly<AssertFailedException>(() =>
            MeasureCadenceClosure(arrivals, center, slot, readout.AddTicks(-1), readout, returned));
    }

    private static TimeSpan? MeasureCadenceClosure(CadenceArrivals arrivals, int center, CenteredWindowSlotSnapshot slot,
        DateTimeOffset cutoff, DateTimeOffset deadline, long closed)
    {
        // The centered scheduler freezes planned slots. A capture that returns after the cutoff
        // can still be admitted without filling the window's already settled +2 slot.
        if (slot.Exposure is null)
        {
            Assert.AreEqual(CenteredWindowSlotState.MissingExposure, slot.State);
            Assert.IsTrue(cutoff == deadline || slot.Reason == CenteredWindowRuntimeSchedule.NominalSlotMissed,
                "An empty +2 slot must reach the deadline or be recorded as missed.");
            return null;
        }

        Assert.IsNotNull(slot.CaptureSequence);
        Assert.IsGreaterThan((long)center, slot.CaptureSequence.Value, "The +2 slot must reference a capture after the center.");
        Assert.IsNotNull(slot.StartedUtc);
        var later = arrivals.ReadRecorded(checked((int)slot.CaptureSequence.Value));
        Assert.IsTrue((slot.StartedUtc.Value - later.Timing.ExposureStartedUtc).Duration() < TimeSpan.FromMilliseconds(2));
        Assert.IsGreaterThanOrEqualTo(later.Timing.ReadoutCompletedUtc, cutoff, "The frozen exposure was unavailable at the evidence cutoff.");
        Assert.IsGreaterThanOrEqualTo(later.Available, closed, "The +2 buffer must return before its committed closure is observed.");
        return Stopwatch.GetElapsedTime(later.Available, closed);
    }

    private static async Task<string> CadenceConfigurationAsync(bool color, bool satellites,
        VirtualTransientScenarioDefinition scenario, CancellationToken token)
    {
        var file = color ? "virtual-asi178mc.full.json" : "virtual-asi174.full.json";
        var config = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token)
            .ConfigureAwait(false))!;
        const string cadence = "00:00:05";
        const string exposure = "00:00:01";
        config["centeredExposure"] = new JsonObject
        {
            ["cameraId"] = CadenceCameraId,
            ["executionVersion"] = CenteredExposureProfile.CurrentExecutionVersion
        };
        var module = config["module"]!["options"]!;
        module["illuminationMode"] = "ControlledNight";
        module["fixedSceneUtc"] = JsonSerializer.SerializeToNode(CadenceEpoch);
        module["maximumResults"] = 16;
        module["transientScenario"] = JsonSerializer.SerializeToNode(scenario, SiloJson.Options);
        var rig = config["rig"]!["pipeline"]!;
        rig["captureInterval"] = cadence;
        rig["dayExposure"] = exposure;
        rig["nightExposure"] = exposure;
        rig["dayGain"] = 1;
        rig["nightGain"] = 1;
        var setpoint = config["schedule"]!["setpointProfiles"]![0]!;
        setpoint["captureInterval"] = cadence;
        setpoint["exposure"] = exposure;
        setpoint["gain"] = 1;
        var steps = JsonNode.Parse("""
            [
              {
                "id": "Calibration", "type": "Calibration", "order": 10, "dependsOn": ["$raw"],
                "options": { "strategy": "None" }, "publication": { "persistence": "durable-local" }
              },
              {
                "id": "ProjectedScene", "type": "ProjectedScene", "order": 15, "dependsOn": ["$raw"],
                "publication": { "persistence": "durable-local" }
              },
              {
                "id": "LocalStorage", "type": "Storage", "order": 100, "dependsOn": ["Calibration"],
                "options": { "updateLatestFrame": false }
              }
            ]
            """)!.AsArray();
        if (satellites)
        {
            steps.Add(JsonNode.Parse("""
                {
                  "id": "CadenceSatellite", "type": "CaptureSatelliteTracks", "order": 60, "dependsOn": ["$raw"],
                  "required": false, "publication": { "persistence": "durable-local" }
                }
                """));
            steps[^1]!["options"] = JsonSerializer.SerializeToNode(new CaptureSatelliteTracksOptions
            {
                CatalogNumbers = [CadenceObject],
                OverrideTimeDataAvailableUtc = CadenceEpoch.AddDays(-1),
                Bounds = new(1, 10, 4096, 1, 1, 256, 500, .5, .1)
            }, SiloJson.Options);
            steps.Add(JsonNode.Parse("""
                {
                  "id": "CadenceSatelliteLayer", "type": "CaptureSatelliteLayer", "order": 61,
                  "dependsOn": ["CadenceSatellite"], "required": false,
                  "publication": { "persistence": "durable-local" }
                }
                """));
        }
        config["pipeline"]!["steps"] = steps;
        return config.ToJsonString();
    }

    internal static async Task<T> WaitCadenceAsync<T>(Func<CancellationToken, ValueTask<T?>> read, CancellationToken token)
        where T : class
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (await read(token).ConfigureAwait(false) is { } result) return result;
            await Task.Delay(CadencePoll, token).ConfigureAwait(false);
        }
    }

    private sealed class CadenceTypeWithNamespace(string typeNamespace) : TypeDelegator(typeof(object))
    {
        public override string Namespace => typeNamespace;
    }

    private sealed class CadenceClock : TimeProvider
    {
        private readonly long started = Stopwatch.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => CadenceEpoch + Stopwatch.GetElapsedTime(started);
    }

    internal sealed record CadenceArrival(int Ordinal, long Available, CaptureAcquisitionTiming Timing);

    internal sealed class CadenceArrivals
    {
        private readonly TaskCompletionSource<CadenceArrival>[] captures = Enumerable.Range(0, CadenceCaptureCount)
            .Select(static _ => new TaskCompletionSource<CadenceArrival>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();

        public void Record(CadenceArrival arrival) => Assert.IsTrue(captures[arrival.Ordinal - 1].TrySetResult(arrival));

        public Task<CadenceArrival> ReadAsync(int ordinal, CancellationToken token) => captures[ordinal - 1].Task.WaitAsync(token);

        public async Task<CadenceArrival> ReadLastBufferAsync(CancellationToken captureDeadline, CancellationToken caseDeadline)
        {
            try
            {
                return await ReadAsync(CadenceCaptureCount, captureDeadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (captureDeadline.IsCancellationRequested && !caseDeadline.IsCancellationRequested)
            {
                throw new AssertFailedException(FormattableString.Invariant(
                    $"{CadenceCaptureCount} buffers did not return within the {CadenceCaptureLimit.TotalMinutes:F0}-minute capture budget."), error);
            }
        }

        public CadenceArrival ReadRecorded(int ordinal)
        {
            var arrival = captures[ordinal - 1].Task;
            Assert.IsTrue(arrival.IsCompletedSuccessfully, $"Capture {ordinal} has no recorded buffer return.");
            return arrival.Result;
        }

        public bool IsExposure(int ordinal, DateTimeOffset start) =>
            captures[ordinal - 1].Task is { IsCompletedSuccessfully: true } arrival &&
            (arrival.Result.Timing.ExposureStartedUtc - start).Duration() < TimeSpan.FromMilliseconds(2);
    }

    private sealed class CadenceModuleFactory(CameraModuleFactory factory, CadenceArrivals arrivals) : ICameraModuleFactory
    {
        public ICameraModule Create(string moduleType) => new CadenceModule((VirtualSkyCameraModule)factory.Create(moduleType), arrivals);
    }

    private sealed class CadenceModule(VirtualSkyCameraModule camera, CadenceArrivals arrivals)
        : ICameraModule, ICameraBoundExposureCapture, ICameraSetpointController, ICameraSimulatedSkyRegime
    {
        public string Id => camera.Id;
        public string DisplayName => camera.DisplayName;
        public string ModuleType => camera.ModuleType;
        public CameraModuleCapabilities Capabilities => camera.Capabilities;
        public bool EnforcesBoundStartLimit => camera.EnforcesBoundStartLimit;
        public CaptureSolarRegime? SimulatedSolarRegime => ((ICameraSimulatedSkyRegime)camera).SimulatedSolarRegime;

        public Task InitializeAsync(CameraModuleConfig config, CancellationToken cancellationToken) =>
            camera.InitializeAsync(config, cancellationToken);

        public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken) =>
            camera.CaptureAsync(request, cancellationToken);

        public ValueTask<DateTimeOffset> ApplySetpointAsync(CaptureSetpoint setpoint, CancellationToken cancellationToken) =>
            camera.ApplySetpointAsync(setpoint, cancellationToken);

        public async Task<CaptureResult> CaptureBoundAsync(ExposureAttemptKey attempt, CaptureRequest request,
            CancellationToken cancellationToken)
        {
            if (attempt.Ordinal > CadenceCaptureCount)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            var result = await camera.CaptureBoundAsync(attempt, request, cancellationToken).ConfigureAwait(false);
            var available = Stopwatch.GetTimestamp();
            Assert.IsNotNull(result.Frame);
            Assert.IsNotNull(result.AcquisitionTiming);
            arrivals.Record(new(checked((int)attempt.Ordinal), available, result.AcquisitionTiming));
            return result;
        }

        public ValueTask DisposeAsync() => camera.DisposeAsync();
    }

    private sealed class CadenceOrbit(OrbitalSnapshot snapshot, OrbitalTimeData time, OrbitalExposureTrackV1 template,
        CadenceArrivals arrivals) : ICameraAgentOrbitalTimeSource
    {
        public OrbitalSnapshot Snapshot => snapshot;
        public OrbitalTimeData Time => time;
        public ProjectionContext Projection { get; set; } = template.Geometry.Projection;

        public static async Task<CadenceOrbit> LoadAsync(CadenceArrivals arrivals, CancellationToken token)
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(root.FullName, "global.json")))
                root = root.Parent ?? throw new DirectoryNotFoundException("The orbital qualification fixtures require the repository checkout.");
            var orbital = Path.Combine(root.FullName, "tests", "fixtures", "orbital-prediction-v1");
            var virtualCamera = Path.Combine(orbital, "virtual-camera");
            var snapshotRoot = Path.Combine(virtualCamera, "snapshots", "six-facts");
            var manifest = await File.ReadAllBytesAsync(Path.Combine(snapshotRoot, "manifest.json"), token).ConfigureAwait(false);
            var records = await File.ReadAllBytesAsync(Path.Combine(snapshotRoot, "records.json"), token).ConfigureAwait(false);
            var read = OrbitalSnapshot.Parse(manifest, records);
            Assert.IsNotNull(read.Snapshot);
            var earthOrientation = await File.ReadAllBytesAsync(Path.Combine(orbital, "time", "predicted-2026.finals2000A"), token)
                .ConfigureAwait(false);
            var leapSeconds = await File.ReadAllBytesAsync(Path.Combine(orbital, "time", "leap-seconds.list"), token).ConfigureAwait(false);
            var time = OrbitalTimeData.FromFinals2000A(earthOrientation, leapSeconds);
            var template = OrbitalPredictionJson.ParseTrack(await File.ReadAllBytesAsync(
                Path.Combine(virtualCamera, "tracks", "iss", "track-03.json"), token).ConfigureAwait(false));
            var retained = OrbitalSnapshot.Create(read.Snapshot.Records, [read.Snapshot.Manifest.Sources.Single() with
            {
                RawLengthBytes = records.Length,
                RawSha256 = ProcessingIdentity.ComputePayloadSha256(records),
                TermsReference = "Frozen normalized-fact carrier for installed cadence qualification."
            }], read.Snapshot.Manifest.Coverage);
            return new(retained, time, template, arrivals);
        }

        public async Task<VirtualTransientScenarioDefinition> CreateScenarioAsync(bool color, CancellationToken token)
        {
            // The scene uses actual shutter time. Slower full-frame W2 readouts can take
            // the last exposures past the nominal track, especially under coverage.
            var duration = color ? CadenceCaptureLimit : TimeSpan.FromSeconds(75);
            var interval = new OrbitalUtcInterval(CadenceEpoch, CadenceEpoch + duration);
            var engine = new OrbitalPredictionEngine(time);
            var result = await engine.PredictExposureAsync(new(
                new(OrbitalPredictionUse.Diagnostic, snapshot, new([new("celestrak:gp:active", 0)]), interval,
                    [new("norad", CadenceObject)], CadenceObserver, OrbitalPredictionModel.Create(time, assumeEllipsoidalHeight: true),
                    new(1, Math.Max(90, duration.TotalSeconds), 8192, 1, 1, 1024, 5000, 1, .2)), template.Geometry, template.Timing with { Exposure = interval }),
                token).ConfigureAwait(false);
            var track = Assert.ContainsSingle(result.Products);
            Assert.AreEqual(OrbitalExecutionStatus.Complete, track.Status, track.Reason.ToString());
            var count = Math.Min(track.Samples.Count, 100);
            var samples = Enumerable.Range(0, count).Select(index => track.Samples[index * (track.Samples.Count - 1) / (count - 1)]);
            return new()
            {
                ScenarioId = "stock-silo-single-pass-cadence",
                EpochUtc = CadenceEpoch,
                TemporalSampleCount = 32,
                SkyTracks = [new()
                {
                    Keyframes = samples.Select(sample => new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = (sample.Utc - CadenceEpoch).TotalSeconds,
                        AltitudeDegrees = sample.Horizontal.AltitudeDegrees,
                        AzimuthDegrees = sample.Horizontal.AzimuthDegrees,
                        Magnitude = -6,
                        AngularWidthDegrees = .3
                    }).ToArray()
                }]
            };
        }

        public async Task InstallAsync(IOrbitalElementsStore store, CancellationToken token)
        {
            await store.InitializeAsync(token).ConfigureAwait(false);
            var attempt = await store.TryBeginAttemptAsync("cadence-fixture", OrbitalAttemptTrigger.Manual, token).ConfigureAwait(false);
            Assert.AreEqual(OrbitalAdmissionStatus.Admitted, attempt.Status);
            await store.PublishAndActivateAsync(attempt.AttemptId!, snapshot, snapshot.SerializePayload(), token).ConfigureAwait(false);
        }

        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(CancellationToken cancellationToken) =>
            ResolveAsync(template.RequestedInterval, cancellationToken);

        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(OrbitalUtcInterval window, CancellationToken cancellationToken) =>
            ValueTask.FromResult(arrivals.IsExposure(CadenceMissingOrdinal, window.StartUtc)
                ? new CameraAgentOrbitalTimeResolution(CameraAgentOrbitalTimeDataSource.Override, CameraAgentOrbitalTimeDataProblem.Disabled, null)
                : new CameraAgentOrbitalTimeResolution(CameraAgentOrbitalTimeDataSource.Override, CameraAgentOrbitalTimeDataProblem.None, time));
    }

    private sealed class CadenceCausalReader(RetainedCausalSatelliteInputReader inner, CadenceArrivals arrivals)
        : ICausalSatelliteInputReader
    {
        private long cancelledReadTicks;

        public TimeSpan CancelledReadDuration => TimeSpan.FromTicks(Interlocked.Read(ref cancelledReadTicks));

        public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            if (arrivals.IsExposure(CadenceSlowOrdinal, capture.Exposure.StartUtc))
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref cancelledReadTicks, Stopwatch.GetElapsedTime(started).Ticks);
                    throw;
                }
            }
            return await inner.ReadAsync(capture, cancellationToken, waitingPin, cache).ConfigureAwait(false);
        }
    }

    private sealed class CadenceAstrometry(SqliteRawCaptureJournal journal, Func<ProjectionContext> projection)
        : ICameraAgentRetainedAstrometryService
    {
        public async ValueTask<CameraAgentRetainedAstrometry> GetAsync(Guid captureId, CancellationToken cancellationToken)
        {
            var entry = (await journal.ReadAllAsync(cancellationToken).ConfigureAwait(false)).Single(row => row.CaptureId == captureId);
            var descriptor = CadenceDescriptor(entry);
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            var geometry = projection();
            var calibration = new AstrometricCalibration(geometry, "installed-cadence-fit-fixture", capture.MeasuredLayoutSha256);
            var frame = new AstrometricFrameContext(captureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
                CaptureContractJson.ComputeCanonicalJsonSha256(CadenceObserver), CadenceObserver, capture.Exposure.StartUtc,
                capture.Exposure.EndUtc, "fixture-centroids-v1", calibration.IdentitySha256);
            var projector = ProjectorFactory.Create(geometry);
            var stars = new List<CelestialCatalogObject>();
            var detections = new List<AstrometricDetection>();
            // This small measured-fit fixture supplies geometry only. The transient worker still extracts from retained pixels.
            for (var i = 0; i < 32; i++)
            {
                var direction = new AltAzPoint(10 + (i * 37 % 72), i * 137.507764 % 360);
                var point = projector.Project(direction);
                Assert.IsNotNull(point);
                var equatorial = CoordinateTransforms.HorizontalToEquatorial(direction, frame.MidpointUtc,
                    CadenceObserver.LatitudeDegrees, CadenceObserver.LongitudeDegrees);
                var star = EquatorialPrecession.PrecessToJ2000(equatorial, frame.MidpointUtc);
                var name = FormattableString.Invariant($"cadence-star-{i:D2}");
                stars.Add(new(name, name, star.RightAscensionHours, star.DeclinationDegrees, 2 + .1 * i));
                detections.Add(new(i, point.Value, 1000 - i * 15));
            }
            var package = new AstrometricCatalogProvenance("installed-cadence-fit", "1", "fixture", "unspecified");
            var catalog = new AstrometricCatalogData(new(package.CatalogId, "1", new Uri("https://example.test/catalog"),
                CaptureContractJson.ComputeCanonicalJsonSha256(stars), "synthetic", "1"), stars, true, 7, provenance: package);
            var options = new AstrometricSolverOptions(MaximumCatalogMagnitude: 7);
            var fit = AstrometricSolver.Solve(frame, calibration, catalog, detections, options, cancellationToken);
            Assert.IsTrue(fit.Assessment.HasMeasuredMapping,
                $"{fit.Assessment.Reason} {JsonSerializer.Serialize(fit.Assessment.Quality)}");
            var uncertainty = AstrometricUncertaintyEstimator.Estimate(calibration, catalog, options, fit, detections,
                detections.Select(static detection => new AstrometricPixelCovariance(detection.Index, .04, 0, .04)).ToArray(),
                new("installed-cadence-fixture", AstrometricClockSynchronization.Synchronized, .001, null),
                descriptor.Layout.Readout, options: new(SystematicPixelSigma: .08), cancellationToken: cancellationToken);
            Assert.IsTrue(uncertainty.IsAvailable, uncertainty.ReasonCode);
            var quality = fit.Assessment.Quality!;
            var residuals = new MeasuredAstrometryResidualSummaryV1(fit.Associations.Count,
                fit.Associations.Where(static item => !item.Verification).Select(static item => item.DetectionIndex).Order().ToArray(),
                fit.Associations.Where(static item => item.Verification).Select(static item => item.DetectionIndex).Order().ToArray(),
                [], quality.FittingRmsPixels, quality.VerificationRmsPixels, fit.Associations.Max(static item => item.ResidualPixels),
                null, "available", fit.Associations);
            var pin = calibration.IdentitySha256;
            var solution = new MeasuredAstrometrySolutionV1(MeasuredAstrometrySolutionV1.CurrentSchemaVersion,
                pin, capture.DescriptorSha256, capture.RawArtifactId, pin, pin, pin, capture.MeasuredLayoutSha256, package,
                fit.Assessment, residuals, uncertainty, uncertainty.ReasonCode);
            return new(captureId, "Available", "measured-fit-fixture", Solution: solution)
            {
                Mapping = new AstrometricMapping(calibration, fit.Assessment)
            };
        }
    }

    internal static ReconstructionDescriptor CadenceDescriptor(RawIngressJournalEntry entry)
    {
        var parsed = CaptureContractJson.ParseManifest(entry.ManifestJson);
        Assert.IsNotNull(parsed.Document);
        return parsed.Document.Manifest.Descriptor;
    }

    internal sealed class CadenceReadback(IServiceProvider services, SqliteRawCaptureJournal journal, string root,
        string storeId, bool satellites)
    {
        private readonly SiloInstalledStorage storage = services.GetRequiredService<SiloInstalledStorage>();
        private readonly SiloArtifactStorage silo = services.GetRequiredService<SiloArtifactStorage>();
        private readonly ICameraAgentArtifactService artifacts = services.GetRequiredService<ICameraAgentArtifactService>();
        private readonly SqliteCaptureProcessingStore processing = services.GetRequiredService<SqliteCaptureProcessingStore>();
        private readonly IOrbitalSnapshotReader snapshots = services.GetRequiredService<IOrbitalSnapshotReader>();
        private readonly ICausalSatelliteAssessmentJournal assessments = services.GetRequiredService<ICausalSatelliteAssessmentJournal>();
        private readonly ICameraAgentTransientOperatorProjection transients = services.GetRequiredService<ICameraAgentTransientOperatorProjection>();
        private readonly ICenteredWindowReader windows = services.GetRequiredService<ICenteredWindowReader>();
        private readonly SqliteCenteredViews views = services.GetRequiredService<SqliteCenteredViews>();
        private readonly ICenteredViewPresentationReader presentation = services.GetRequiredService<ICenteredViewPresentationReader>();
        private readonly ICaptureLaneStore lanes = services.GetRequiredService<ICaptureLaneStore>();
        private readonly SqliteTransientRuntimeStore transientWork = services.GetRequiredService<SqliteTransientRuntimeStore>();
        private readonly TimeProvider clock = services.GetRequiredService<TimeProvider>();

        public Task<RawIngressJournalEntry> ReadAdmissionAsync(int ordinal, CancellationToken token) =>
            WaitCadenceAsync(async ct => (await journal.ReadAllAsync(ct).ConfigureAwait(false))
                .SingleOrDefault(row => row.CaptureSequence == ordinal), token);

        public async Task<CadenceFrame> ReadFrameAsync(CadenceArrivals arrivals, int ordinal, bool color, CancellationToken token)
        {
            var arrival = await arrivals.ReadAsync(ordinal, token).ConfigureAwait(false);
            var entry = await ReadAdmissionAsync(ordinal, token).ConfigureAwait(false);
            var manifest = CaptureContractJson.ParseManifest(entry.ManifestJson).Document?.Manifest;
            Assert.IsNotNull(manifest);
            Assert.AreEqual(ordinal, manifest.CenteredExposure?.Source.Ordinal);
            var descriptor = manifest.Descriptor;
            Assert.AreEqual(color ? 3096 : 1936, descriptor.Layout.Width);
            Assert.AreEqual(color ? 2080 : 1216, descriptor.Layout.Height);
            Assert.AreEqual(color ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16, descriptor.Layout.PixelFormat);
            Assert.AreEqual(color ? 12_879_360L : 4_708_352L, entry.PayloadLength);
            Assert.IsTrue((descriptor.Timing.ExposureStartedUtc - arrival.Timing.ExposureStartedUtc).Duration() < TimeSpan.FromMilliseconds(2));
            var raw = VerifyRawAsync(entry, token);
            var prediction = satellites ? ReadPredictionAsync(entry, ordinal, token) : Task.FromResult<CadencePrediction?>(null);
            var assessment = satellites && ordinal >= 3 ? ReadAssessmentAsync(descriptor, ordinal, token) : Task.FromResult<CadenceAssessment?>(null);
            await Task.WhenAll(raw, prediction, assessment).ConfigureAwait(false);
            var track = await prediction.ConfigureAwait(false);
            var causal = await assessment.ConfigureAwait(false);
            if (causal is not null)
            {
                Assert.IsNotNull(track);
                var pin = causal.Value.Prediction;
                if (pin.EvidenceSha256 is not null || causal.Value.Reason == CausalSatelliteReason.Compared)
                    Assert.AreEqual(track.InputSha256, pin.EvidenceSha256);
                if (pin.PredictionSha256 is not null || causal.Value.Reason == CausalSatelliteReason.Compared)
                    Assert.AreEqual(track.PredictionSha256, pin.PredictionSha256);
            }
            return new(arrival, descriptor.Capture.CaptureId, entry.PayloadSha256, await raw.ConfigureAwait(false), track, causal);
        }

        private async Task<CadenceRaw> VerifyRawAsync(RawIngressJournalEntry entry, CancellationToken token)
        {
            var reopened = await WaitCadenceAsync(async ct =>
            {
                if (await journal.HasPendingSiloAdmissionAsync(entry.CaptureId, ct).ConfigureAwait(false))
                    return null;
                var result = await storage.Catalog.ReopenAsync(entry.CaptureId.ToString("N"), "raw-1", ct).ConfigureAwait(false);
                return result.Reopenable ? result : null;
            }, token).ConfigureAwait(false);
            var published = Stopwatch.GetTimestamp();
            var member = reopened.Items.Single(item => item.Role.Id == entry.ArtifactId.ToString("D") &&
                item.Role.Revision == entry.DescriptorSha256);
            Assert.AreEqual(storeId, member.ServedFrom?.StoreId);
            Assert.AreEqual(entry.PayloadSha256, member.Sha256, ignoreCase: true);
            Assert.IsFalse(File.Exists(Path.Combine(root, entry.PayloadRelativePath)));
            Assert.IsFalse(File.Exists(Path.Combine(root, entry.SidecarRelativePath)));
            var started = Stopwatch.GetTimestamp();
            var result = await artifacts.OpenContentAsync(entry.ArtifactId, token).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentArtifactReadStatus.Found, result.Status);
            Assert.IsNotNull(result.Content);
            await using var content = result.Content.ConfigureAwait(false);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(result.Content, token).ConfigureAwait(false));
            var retrieved = Stopwatch.GetTimestamp();
            Assert.AreEqual(entry.PayloadSha256, hash, ignoreCase: true);
            Assert.AreEqual(entry.DescriptorSha256, CaptureContractJson.ComputeDescriptorSha256(result.Content.Descriptor!));
            return new(published, retrieved, Stopwatch.GetElapsedTime(started, retrieved));
        }

        private async Task<CadencePrediction?> ReadPredictionAsync(RawIngressJournalEntry entry, int ordinal, CancellationToken token)
        {
            var input = await WaitCadenceAsync(ct => ReadProductAsync(entry.CaptureId, CaptureSatelliteProducts.InputSchema,
                CaptureSatelliteProducts.MaximumInputBytes, ct), token).ConfigureAwait(false);
            var evidence = CaptureSatelliteProducts.ParseInput(input);
            Assert.AreEqual(entry.DescriptorSha256, CaptureContractJson.ComputeDescriptorSha256(evidence.Descriptor));
            var statusBytes = await WaitCadenceAsync(ct => ReadProductAsync(entry.CaptureId, CaptureSatelliteProducts.StatusSchema,
                64 * 1024, ct), token).ConfigureAwait(false);
            var status = CaptureSatelliteProducts.ParseStatus(statusBytes);
            var inputSha = ProcessingIdentity.ComputePayloadSha256(input);
            var node = await WaitCadenceAsync(ct => processing.ReadNodeAsync(entry.CaptureId, "CadenceSatellite", ct), token)
                .ConfigureAwait(false);
            Assert.AreEqual(DurableProcessingNodeStatus.Completed, node.Status);
            Assert.AreEqual(inputSha, status.InputIdentitySha256);
            Assert.AreEqual(new OrbitalUtcInterval(evidence.Descriptor.Timing.ExposureStartedUtc,
                evidence.Descriptor.Timing.ExposureEndedUtc), status.Exposure);
            if (ordinal == CadenceMissingOrdinal)
            {
                Assert.AreEqual("Unavailable", status.Status);
                Assert.AreEqual("TimeInputsUnavailable:Disabled", status.Reason);
                Assert.AreEqual(0, status.TrackCount);
                Assert.HasCount(0, await processing.ReadCaptureProductsAsync(entry.CaptureId,
                    CaptureOrbitalPredictionJson.SchemaVersion, 2, token).ConfigureAwait(false));
                return new(inputSha, null, status.Status, status.Reason, Stopwatch.GetTimestamp(), node.Duration);
            }
            Assert.AreEqual("Complete", status.Status, status.Reason);
            Assert.AreEqual(1, status.TrackCount, status.Reason);
            var prediction = await WaitCadenceAsync(ct => ReadProductAsync(entry.CaptureId, CaptureOrbitalPredictionJson.SchemaVersion,
                CaptureOrbitalPredictionJson.MaximumOutputBytes, ct), token).ConfigureAwait(false);
            var retrieved = Stopwatch.GetTimestamp();
            var snapshot = CaptureSatelliteProducts.ReadSnapshotManifest(evidence);
            Assert.IsNotNull(snapshot);
            var exact = await snapshots.ReadExactAsync(snapshot.ManifestSha256, token).ConfigureAwait(false);
            var result = CaptureOrbitalPredictionJson.Parse(prediction, CaptureSatelliteProducts.Restore(evidence, exact));
            Assert.AreEqual(entry.DescriptorSha256, result.Input.DescriptorSha256);
            Assert.AreEqual(status.Exposure, result.Input.Timing.Exposure);
            Assert.AreEqual(CadenceObject, Assert.ContainsSingle(result.Tracks).Lineage.ObjectIdentity.CatalogNumber);
            return new(inputSha, ProcessingIdentity.ComputePayloadSha256(prediction), status.Status, status.Reason, retrieved, node.Duration);
        }

        private async ValueTask<byte[]?> ReadProductAsync(Guid captureId, string schema, int maximum, CancellationToken token)
        {
            var rows = await processing.ReadCaptureProductsAsync(captureId, schema, 2, token).ConfigureAwait(false);
            if (rows.Count == 0) return null;
            var row = Assert.ContainsSingle(rows);
            Assert.AreEqual("Available", row.AvailabilityState);
            return await silo.ReadMetadataAsync(row.ArtifactId, row.OutputIdentitySha256, maximum, row.ContentIdentitySha256, token)
                .ConfigureAwait(false);
        }

        private async Task<CadenceAssessment?> ReadAssessmentAsync(ReconstructionDescriptor descriptor, int ordinal, CancellationToken token)
        {
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            var result = await WaitCadenceAsync(async ct =>
            {
                var ids = await assessments.ReadAssessmentIdsAsync(capture.CaptureId, null, ct).ConfigureAwait(false);
                return ids.Count == 0 ? null : await assessments.ReadAssessmentAsync(Assert.ContainsSingle(ids), ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            var retrieved = Stopwatch.GetTimestamp();
            Assert.AreEqual(capture, result.Capture);
            Assert.AreEqual(CausalSatelliteWorkState.Completed,
                await assessments.ReadWorkStateAsync(capture.CaptureId, result.ExtractionIdentitySha256, token).ConfigureAwait(false));
            var allowed = ordinal switch
            {
                CadenceMissingOrdinal => result.Reason is CausalSatelliteReason.PredictionUnavailable
                    or CausalSatelliteReason.MissingSnapshot or CausalSatelliteReason.Deadline,
                CadenceSlowOrdinal => result.Reason == CausalSatelliteReason.Deadline,
                _ => result.Reason is CausalSatelliteReason.Compared or CausalSatelliteReason.Deadline
                    or CausalSatelliteReason.MissingSnapshot or CausalSatelliteReason.PredictionUnavailable
            };
            Assert.IsTrue(allowed, $"Capture {ordinal} returned {result.Reason}.");
            Assert.IsNotEmpty(result.Candidates);
            foreach (var candidate in result.Candidates)
            {
                var detail = await transients.GetCandidateAsync(candidate.CandidateId, token).ConfigureAwait(false);
                Assert.IsNotNull(detail);
                Assert.AreEqual(result.ExtractionIdentitySha256, detail.CausalEvidence.IdentitySha256);
                Assert.AreEqual(3, detail.CausalEvidence.SourceCount);
                Assert.IsNotNull(detail.Sources);
                var raw = detail.Sources.Single(source => source.CaptureId == capture.CaptureId);
                Assert.AreEqual(capture.CaptureId, raw.CaptureId);
                Assert.AreEqual(capture.RawArtifactId, raw.ArtifactId);
                CollectionAssert.AreEqual(new long[] { descriptor.Capture.CaptureSequence - 2, descriptor.Capture.CaptureSequence - 1,
                    descriptor.Capture.CaptureSequence }, detail.Sources.Select(static source => source.CaptureSequence).Order().ToArray());
                if (result.Reason == CausalSatelliteReason.Compared)
                    Assert.IsNotEmpty(candidate.Alternatives);
                else
                {
                    Assert.IsTrue(candidate.Disposition is CausalSatelliteDisposition.Unavailable or CausalSatelliteDisposition.Unknown);
                    Assert.IsEmpty(candidate.Alternatives);
                }
            }
            return new(result, retrieved);
        }

        public async Task<string> RecheckRetainedAssessmentAsync(int ordinal, CausalSatelliteAssessmentV1 original,
            CadencePrediction prediction, CancellationToken token)
        {
            // Keep this readback after the timed drain. It verifies that the composed comparison
            // can run on the retained inputs even when the original live job missed its deadline.
            var entry = await ReadAdmissionAsync(ordinal, token).ConfigureAwait(false);
            var loaded = await transientWork.LoadWindowAsync(entry.AgentId, entry.CaptureSequence, [0], token).ConfigureAwait(false);
            var frame = loaded[0];
            var allocations = await transientWork.ReadAllocationsAsync(frame.Runtime.RawCaptureRowId, token).ConfigureAwait(false);
            var extraction = allocations[0].CausalExtraction;
            Assert.IsNotNull(extraction);
            Assert.AreEqual(original.ExtractionIdentitySha256, extraction.ExtractionIdentitySha256);
            var layout = frame.Artifact.Layout;
            Assert.IsNotNull(layout);
            var black = checked((ushort)layout.BlackLevel!.Value);
            var white = checked((ushort)layout.WhiteLevel!.Value);
            var detector = TransientDetectorInputFactory.Create(frame.Artifact, frame.Source, new(black, white, white), token);
            Assert.IsNotNull(detector.Input);
            var input = new CausalSatelliteExtractionV1(CausalSatelliteCaptureV1.FromDescriptor(frame.Manifest.Descriptor),
                extraction, detector.Input.Descriptor, allocations.Select(static row => row.ObservationId).ToArray());

            var reader = services.GetRequiredService<RetainedCausalSatelliteInputReader>();
            var retained = await reader.ReadAsync(input.Capture, token).ConfigureAwait(false);
            Assert.IsNotNull(retained.Prediction);
            var reassessment = services.GetRequiredService<ICausalSatelliteReassessment>();
            var id = await WaitCadenceAsync(async ct =>
            {
                try
                {
                    return await reassessment.AppendAsync(input, retained.Prediction, retained.Solution, retained.Mapping, ct)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException error) when (error.Message == "Causal satellite reassessment is at capacity.")
                {
                    // The hosted worker may hold the execution permit while it processes a journal job.
                    return null;
                }
            }, token).ConfigureAwait(false);
            var rechecked = await assessments.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.IsNotNull(rechecked);
            Assert.AreEqual(CausalSatelliteReason.Compared, rechecked.Reason);
            Assert.AreEqual(original.Capture, rechecked.Capture);
            Assert.AreEqual(original.ExtractionIdentitySha256, rechecked.ExtractionIdentitySha256);
            Assert.AreEqual(prediction.InputSha256, rechecked.Prediction.EvidenceSha256);
            Assert.AreEqual(prediction.PredictionSha256, rechecked.Prediction.PredictionSha256);
            Assert.IsTrue(rechecked.Candidates.Any(static candidate => candidate.Alternatives.Count > 0));

            var originalId = ProcessingIdentity.ComputePayloadSha256(CausalSatelliteAssociationJson.Serialize(original));
            Assert.IsNotNull(await assessments.ReadAssessmentAsync(originalId, token).ConfigureAwait(false));
            return id;
        }

        public async Task<CadenceCentered> ReadCenteredAsync(
            CadenceArrivals arrivals,
            CancellationToken token,
            CadenceCenteredStageTracker? stageTracker = null)
        {
            const int center = 4;
            await arrivals.ReadAsync(center, token).ConfigureAwait(false);
            var entry = await ReadAdmissionAsync(center, token).ConfigureAwait(false);
            stageTracker?.SetCenterCapture(entry.CaptureId);
            var closure = await WaitCadenceAsync(async ct =>
                await windows.ReadAsync(entry.CaptureId, ct).ConfigureAwait(false) is { ClosureIdentity: not null } window
                    ? window : null, token).ConfigureAwait(false);
            var closed = Stopwatch.GetTimestamp();
            Assert.HasCount(5, closure.Slots);
            Assert.AreEqual(entry.CaptureId, closure.Slots.Single(slot => slot.Offset == 0).Exposure?.CaptureId);
            Assert.IsNotNull(closure.EvidenceCutoffUtc);
            var later = closure.Slots.Single(slot => slot.Offset == 2);
            var arrivalToClosure = MeasureCadenceClosure(arrivals, center, later, closure.EvidenceCutoffUtc.Value, closure.DeadlineUtc, closed);
            var settled = await WaitCadenceAsync(async ct => await windows.ReadAsync(entry.CaptureId, ct).ConfigureAwait(false)
                is { IsTerminal: true } window ? window : null, token).ConfigureAwait(false);
            var settledAt = Stopwatch.GetTimestamp();
            if (stageTracker is not null)
            {
                var settledArchive = await views.ReadArchiveAsync(entry.CaptureId, token).ConfigureAwait(false);
                var existingSingle = settledArchive.SingleOrDefault(static candidate => candidate.Base.Definition.Kind == CenteredViewKind.Single);
                stageTracker.RecordSingleBaseStateAtSettled(
                    existingSingle is not null,
                    existingSingle is null ? null : (clock.GetUtcNow() - existingSingle.Base.RegisteredUtc).TotalMilliseconds);
            }
            var current = await WaitCadenceAsync(async ct =>
            {
                var candidates = await views.ReadArchiveAsync(entry.CaptureId, ct).ConfigureAwait(false);
                var selected = settled.StackDisposition == CenteredStackDisposition.Registered
                    ? candidates.SingleOrDefault(candidate => candidate.Base.Definition.Window?.ClosureIdentitySha256 == closure.ClosureIdentity)
                    : candidates.SingleOrDefault(candidate => candidate.Base.Definition.Kind == CenteredViewKind.Single);
                if (selected is null || selected.Base.Definition.Kind == CenteredViewKind.Single &&
                    !await views.IsPublishedSingleFallbackAsync(selected.Base, ct).ConfigureAwait(false))
                    return null;
                stageTracker?.RecordObserverFoundBase();
                return await views.ReadRevisionAsync(selected.Base.BaseId, selected.InitialRevisionId, ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            var baseVisible = Stopwatch.GetTimestamp();
            if (stageTracker is not null)
                await stageTracker.WaitForDurableCommitAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            var stages = stageTracker?.BuildSnapshot(settledAt, baseVisible);
            var definition = current.Base.Definition;
            var contributors = definition.Contributors.Select(contributor => contributor.Exposure.Capture.CaptureId).ToArray();
            Assert.AreEqual(entry.CaptureId, definition.Reference.Capture.CaptureId);
            Assert.Contains(entry.CaptureId, contributors);
            Assert.AreEqual(contributors.Length, contributors.Distinct().Count());
            if (definition.Kind == CenteredViewKind.Stack)
            {
                Assert.AreEqual(closure.ClosureIdentity, definition.Window?.ClosureIdentitySha256);
                CollectionAssert.AreEquivalent(settled.ContributingCaptureIds.ToArray(), contributors);
                Assert.IsTrue(contributors.All(id => closure.Slots.Any(slot => slot.Exposure?.CaptureId == id)));
            }
            else
                CollectionAssert.AreEqual(new[] { entry.CaptureId }, contributors);

            var revisions = new List<CenteredView> { current };
            var layers = new List<CadenceLayer>();
            if (satellites)
            {
                var missing = await ReadAdmissionAsync(CadenceMissingOrdinal, token).ConfigureAwait(false);
                string? observedRevision = null;
                var ready = await WaitCadenceAsync(async ct =>
                {
                    var archive = (await views.ReadArchiveAsync(entry.CaptureId, ct).ConfigureAwait(false))
                        .Single(candidate => candidate.Base.BaseId == current.Base.BaseId);
                    // ReadRevisionAsync reopens the Silo group. Layer changes create a
                    // new immutable revision, so a previously read revision cannot settle.
                    if (archive.LatestRevisionId == observedRevision) return null;
                    var view = await views.ReadRevisionAsync(current.Base.BaseId, archive.LatestRevisionId, ct).ConfigureAwait(false);
                    if (view is null) return null;
                    observedRevision = view.Revision.RevisionId;
                    var timestamp = Stopwatch.GetTimestamp();
                    var finished = new HashSet<Guid>();
                    foreach (var layer in view.Revision.Layers.Where(static layer => layer.Key.Kind == "predicted-satellites"))
                    {
                        Assert.IsNotNull(layer.Key.SourceCaptureId);
                        var source = layer.Key.SourceCaptureId.Value;
                        Assert.Contains(source, contributors);
                        if (layer.Readiness == CenteredViewReadiness.Waiting) continue;
                        finished.Add(source);
                        if (source == missing.CaptureId)
                            Assert.IsNull(layer.Drawable, "A missing orbital input cannot inherit another contributor's drawing.");
                        if (layer.Drawable is not null && layers.All(item => item.Source != source))
                            layers.Add(new(source, view.Revision.RevisionId, Stopwatch.GetElapsedTime(closed, timestamp)));
                    }
                    return finished.Count == contributors.Length && layers.Any(layer => layer.Source == entry.CaptureId) ? view : null;
                }, token).ConfigureAwait(false);
                revisions.Add(ready);
            }
            return new(entry.CaptureId, definition.Kind, later.State, arrivalToClosure,
                Stopwatch.GetElapsedTime(closed, baseVisible), contributors, layers, revisions,
                Stopwatch.GetElapsedTime(closed, settledAt), Stopwatch.GetElapsedTime(settledAt, baseVisible), stages);
        }

        public async Task AssertCenteredExactAsync(CenteredView view, CancellationToken token)
        {
            var exact = await storage.Catalog.ReopenAsync(view.Base.BaseId, view.Revision.RevisionId, token).ConfigureAwait(false);
            Assert.IsTrue(exact.Reopenable);
            Assert.IsTrue(exact.Items.Where(static item => item.Required).All(item => item.ServedFrom?.StoreId == storeId));
            var presented = await presentation.ReadAsync(view.Base.BaseId, view.Revision.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, presented.Status);
            Assert.IsNotNull(presented.Presentation);
            Assert.AreEqual(view.Base.Definition.Reference.Capture.CaptureId, presented.Presentation.CaptureId);
            CollectionAssert.AreEquivalent(
                view.Revision.Layers.Where(static layer => layer.Key.Kind == "predicted-satellites")
                    .Select(static layer => layer.Drawable?.LayerIdentitySha256).OfType<string>().ToArray(),
                presented.Presentation.Layers.Where(static layer => layer.Kind == "predicted-satellites")
                    .Select(static layer => layer.IdentitySha256).ToArray());
        }

        public async ValueTask<CadenceResources> SampleAsync(Process process, CancellationToken token)
        {
            var lane = await lanes.ReadBacklogsAsync(token).ConfigureAwait(false);
            var pending = await journal.ReadPendingSiloAdmissionsAsync(CadenceCaptureCount + 1, token).ConfigureAwait(false);
            var transient = await transientWork.ReadTotalsAsync(token).ConfigureAwait(false);
            var groups = await storage.State.ListOpenAsync(CadenceCaptureCount * 4, token).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var active = lane.Select(static item => item.ActiveWork).OfType<CaptureLaneActiveBacklog>().ToArray();
            var oldest = active.Select(static item => item.OldestUtc).Concat(pending.Select(static item => (DateTimeOffset?)item.DurableIngressUtc)).Min();
            process.Refresh();
            Assert.AreEqual(0L, transient.Quarantined, "The detector quarantined capture evidence.");
            Assert.IsTrue(lane.All(static item => item.QuarantineCount == 0));
            return new(Stopwatch.GetTimestamp(), active.Sum(static item => item.Count), active.Sum(static item => item.Bytes),
                pending.Count, pending.Sum(static item => item.PayloadLength), transient.Frames, transient.Candidates, groups.Count,
                storage.PublicationSpoolBytes ?? throw new AssertFailedException("The installed Silo spool must expose its byte count."), oldest is null ? TimeSpan.Zero : now - oldest.Value, process.WorkingSet64);
        }

        public async Task<CadenceResources> SampleUntilCancelledAsync(CadenceResources initial, CancellationToken token)
        {
            using var process = Process.GetCurrentProcess();
            var peak = initial;
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    var current = await SampleAsync(process, token).ConfigureAwait(false);
                    peak = peak with
                    {
                        LaneCount = Math.Max(peak.LaneCount, current.LaneCount),
                        LaneBytes = Math.Max(peak.LaneBytes, current.LaneBytes),
                        RawCount = Math.Max(peak.RawCount, current.RawCount),
                        RawBytes = Math.Max(peak.RawBytes, current.RawBytes),
                        TransientCount = Math.Max(peak.TransientCount, current.TransientCount),
                        CandidateCount = Math.Max(peak.CandidateCount, current.CandidateCount),
                        SiloGroups = Math.Max(peak.SiloGroups, current.SiloGroups),
                        SpoolBytes = Math.Max(peak.SpoolBytes, current.SpoolBytes),
                        Oldest = peak.Oldest > current.Oldest ? peak.Oldest : current.Oldest,
                        WorkingSet = Math.Max(peak.WorkingSet, current.WorkingSet)
                    };
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Take the maximum observed before the completed run's sampler was stopped.
            }
            return peak;
        }
    }

    internal static async Task<CadenceBucket> ReadCadenceBucketAsync(AmazonS3Client admin, string bucket, CancellationToken token)
    {
        var request = new ListVersionsRequest { BucketName = bucket };
        var versions = 0;
        var bytes = 0L;
        do
        {
            var page = await admin.ListVersionsAsync(request, token).ConfigureAwait(false);
            foreach (var version in page.Versions.Where(static version => version.IsDeleteMarker != true))
            {
                versions++;
                bytes += version.Size.GetValueOrDefault();
            }
            if (page.IsTruncated != true)
                break;
            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = page.NextVersionIdMarker;
        } while (true);
        return new(versions, bytes);
    }

    internal sealed record CadenceBucket(int Versions, long Bytes)
    {
        public static CadenceBucket operator -(CadenceBucket end, CadenceBucket start) =>
            new(end.Versions - start.Versions, end.Bytes - start.Bytes);
    }

    internal sealed record CadenceIo(long Reads, long Heads)
    {
        public static CadenceIo operator -(CadenceIo end, CadenceIo start) =>
            new(end.Reads - start.Reads, end.Heads - start.Heads);
    }

    internal sealed class CadenceStore(ISiloObjectStore store) : ISiloObjectStore, ISiloVersionMetadata
    {
        private long reads;
        private long heads;

        public SiloStoreDescriptor Descriptor => store.Descriptor;

        public CadenceIo ReadTotals() =>
            new(Interlocked.Read(ref reads), Interlocked.Read(ref heads));

        public ValueTask<SiloPutResult> PutCreateOnlyAsync(SiloPutRequest request, CancellationToken cancellationToken) =>
            store.PutCreateOnlyAsync(request, cancellationToken);

        public ValueTask<SiloOpenResult> OpenVersionAsync(string key, string versionId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref reads);
            return store.OpenVersionAsync(key, versionId, cancellationToken);
        }

        public ValueTask<string?> LocateCurrentVersionAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref heads);
            return store.LocateCurrentVersionAsync(key, cancellationToken);
        }

        public ValueTask<long?> ReadVersionLengthAsync(string key, string versionId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref heads);
            return ((ISiloVersionMetadata)store).ReadVersionLengthAsync(key, versionId, cancellationToken);
        }

        public IAsyncEnumerable<string> ListKeysAsync(string prefix, string? startAfter, CancellationToken cancellationToken) =>
            store.ListKeysAsync(prefix, startAfter, cancellationToken);
    }

    internal sealed record CadenceRaw(long Published, long Retrieved, TimeSpan Retrieval);
    internal sealed record CadencePrediction(string InputSha256, string? PredictionSha256, string Status, string Reason, long Retrieved, TimeSpan? NodeDuration);
    internal sealed record CadenceAssessment(CausalSatelliteAssessmentV1 Value, long Retrieved);
    internal sealed record CadenceFrame(CadenceArrival Arrival, Guid CaptureId, string RawSha256, CadenceRaw Raw,
        CadencePrediction? Prediction, CadenceAssessment? Assessment);
    internal sealed record CadenceLayer(Guid Source, string Revision, TimeSpan ClosureToDrawable);
    internal sealed record CadenceCenteredStageSnapshot(
        double? ClosureToRegistrationPickupMs,
        double? RegistrationWorkMs,
        double? SettledJournalToObserverMs,
        double? SettledJournalToBaseMs,
        double? SettledToBasePublishStartMs,
        double? BasePublishWorkMs,
        double? DurableBaseToObserverMs,
        double? ObserverPollWaitMs,
        double? ObserverSiloReopenMs,
        bool? SingleBaseAlreadyExistedAtSettled,
        double? SingleBaseRegisteredBeforeSettledMs);

    internal sealed class CadenceCenteredStageTracker(string journalDatabasePath, CancellationToken runToken)
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _durableCommitObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid _centerCaptureId;
        private string? _centerWindowIdentity;
        private long _closedJournalTs;
        private long _registrationPickupTs;
        private long _settledJournalTs;
        private long _basePublishStartTs;
        private long _durableBaseCommittedTs;
        private long _observerFoundBaseTs;
        private int _watcherStarted;
        private bool? _singleBaseAlreadyExistedAtSettled;
        private double? _singleBaseRegisteredBeforeSettledMs;

        public void SetCenterCapture(Guid captureId)
        {
            lock (_gate)
            {
                _centerCaptureId = captureId;
            }
        }

        public void RecordWindowEvidenceRead(CenteredWindowCheckpoint checkpoint)
        {
            if (checkpoint.ReferenceCapture?.CaptureId is not { } referenceId)
                return;
            lock (_gate)
            {
                if (_centerCaptureId != Guid.Empty && referenceId == _centerCaptureId && _centerWindowIdentity is null)
                    _centerWindowIdentity = checkpoint.Schedule.Identity;
            }
        }

        public void RecordJournalWindowClosed(Guid? referenceCaptureId, string windowIdentity, long? timestampOverride = null)
        {
            lock (_gate)
            {
                if (_centerCaptureId == Guid.Empty || referenceCaptureId != _centerCaptureId)
                    return;
                _centerWindowIdentity ??= windowIdentity;
            }
            Interlocked.CompareExchange(ref _closedJournalTs, timestampOverride ?? Stopwatch.GetTimestamp(), 0);
        }

        public void RecordRegistrationPickup(Guid captureId, long? timestampOverride = null)
        {
            Guid center;
            lock (_gate) center = _centerCaptureId;
            if (center == Guid.Empty || captureId != center || Volatile.Read(ref _closedJournalTs) == 0)
                return;
            Interlocked.CompareExchange(ref _registrationPickupTs, timestampOverride ?? Stopwatch.GetTimestamp(), 0);
        }

        public void RecordJournalWindowSettled(string windowIdentity, long? timestampOverride = null)
        {
            string? target;
            lock (_gate) target = _centerWindowIdentity;
            if (target is null || !string.Equals(windowIdentity, target, StringComparison.Ordinal))
                return;
            var ts = timestampOverride ?? Stopwatch.GetTimestamp();
            Interlocked.CompareExchange(ref _closedJournalTs, ts, 0);
            Interlocked.CompareExchange(ref _settledJournalTs, ts, 0);
        }

        public void RecordBasePublishStart(string? windowIdentity, Guid? captureId, long? timestampOverride = null)
        {
            Guid center;
            string? target;
            lock (_gate)
            {
                center = _centerCaptureId;
                target = _centerWindowIdentity;
            }
            var matchesWindow = windowIdentity is not null && target is not null &&
                string.Equals(windowIdentity, target, StringComparison.Ordinal);
            var matchesCenterFallback = captureId is { } id && center != Guid.Empty && id == center &&
                Volatile.Read(ref _settledJournalTs) != 0;
            if (!matchesWindow && !matchesCenterFallback)
                return;
            Interlocked.CompareExchange(ref _basePublishStartTs, timestampOverride ?? Stopwatch.GetTimestamp(), 0);
        }

        public void RecordDurableBaseCommitted(string? windowIdentity, long? timestampOverride = null)
        {
            if (windowIdentity is not null)
            {
                string? target;
                lock (_gate) target = _centerWindowIdentity;
                if (target is null || !string.Equals(windowIdentity, target, StringComparison.Ordinal))
                    return;
            }
            if (Interlocked.CompareExchange(ref _durableBaseCommittedTs, timestampOverride ?? Stopwatch.GetTimestamp(), 0) == 0)
                _durableCommitObserved.TrySetResult();
        }

        public void OnBeforeResolveMissingCenterWrite()
        {
            if (Volatile.Read(ref _basePublishStartTs) == 0 || Volatile.Read(ref _durableBaseCommittedTs) != 0)
                return;
            string? windowId;
            lock (_gate) windowId = _centerWindowIdentity;
            if (windowId is null || Interlocked.Exchange(ref _watcherStarted, 1) != 0)
                return;

            _ = Task.Run(async () =>
            {
                var connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = journalDatabasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString();
                try
                {
                    while (!runToken.IsCancellationRequested && Volatile.Read(ref _durableBaseCommittedTs) == 0)
                    {
                        try
                        {
                            using var connection = new SqliteConnection(connectionString);
                            await connection.OpenAsync(runToken).ConfigureAwait(false);
                            using var command = connection.CreateCommand();
                            command.CommandText = """
                                SELECT 1
                                FROM processing_centered_view_window_work
                                WHERE window_sha256 = $window
                                  AND live_base_id IS NOT NULL
                                  AND retry_utc IS NULL
                                  AND terminal_reason IS NULL
                                LIMIT 1;
                                """;
                            command.Parameters.AddWithValue("$window", windowId);
                            if (await command.ExecuteScalarAsync(runToken).ConfigureAwait(false) is not null)
                            {
                                RecordDurableBaseCommitted(windowId);
                                return;
                            }
                        }
                        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
                        {
                            // Retry quickly on transient writer lock.
                        }
                        await Task.Delay(TimeSpan.FromMilliseconds(1), runToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (runToken.IsCancellationRequested)
                {
                    // Run ended before watcher finished.
                }
            }, runToken);
        }

        public void RecordSingleBaseStateAtSettled(bool alreadyExisted, double? registeredBeforeSettledMs)
        {
            lock (_gate)
            {
                _singleBaseAlreadyExistedAtSettled = alreadyExisted;
                _singleBaseRegisteredBeforeSettledMs = registeredBeforeSettledMs;
            }
        }

        public void RecordObserverFoundBase(long? timestampOverride = null) =>
            Interlocked.CompareExchange(ref _observerFoundBaseTs, timestampOverride ?? Stopwatch.GetTimestamp(), 0);

        public async Task WaitForDurableCommitAsync(TimeSpan timeout, CancellationToken token)
        {
            if (Volatile.Read(ref _durableBaseCommittedTs) != 0 || Volatile.Read(ref _watcherStarted) == 0)
                return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            try
            {
                await _durableCommitObserved.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Fallback to observer-found timestamp if the fast watcher did not beat observer readback.
            }
        }

        public CadenceCenteredStageSnapshot BuildSnapshot(long settledObservedTs, long baseVisibleTs)
        {
            var closedJournal = Volatile.Read(ref _closedJournalTs);
            var regPickup = Volatile.Read(ref _registrationPickupTs);
            var settledJournal = Volatile.Read(ref _settledJournalTs);
            var publishStart = Volatile.Read(ref _basePublishStartTs);
            var durableCommitted = Volatile.Read(ref _durableBaseCommittedTs);
            var observerFound = Volatile.Read(ref _observerFoundBaseTs);

            var effectiveDurable = durableCommitted != 0 ? durableCommitted : observerFound;
            if (effectiveDurable != 0 && observerFound != 0 && effectiveDurable > observerFound)
                effectiveDurable = observerFound;
            if (effectiveDurable != 0 && publishStart != 0 && effectiveDurable < publishStart)
                effectiveDurable = publishStart;

            static double? Elapsed(long start, long end) =>
                start != 0 && end != 0 ? Stopwatch.GetElapsedTime(start, end).TotalMilliseconds : null;

            bool? singleExisted;
            double? singleAgeMs;
            lock (_gate)
            {
                singleExisted = _singleBaseAlreadyExistedAtSettled;
                singleAgeMs = _singleBaseRegisteredBeforeSettledMs;
            }

            return new(
                Elapsed(closedJournal, regPickup),
                Elapsed(regPickup, settledJournal),
                Elapsed(settledJournal, settledObservedTs),
                Elapsed(settledJournal, baseVisibleTs),
                Elapsed(settledJournal, publishStart),
                Elapsed(publishStart, effectiveDurable),
                Elapsed(effectiveDurable, baseVisibleTs),
                Elapsed(effectiveDurable, observerFound),
                Elapsed(observerFound, baseVisibleTs),
                singleExisted,
                singleAgeMs);
        }
    }

    internal sealed record CadenceCentered(Guid Reference, CenteredViewKind Kind, CenteredWindowSlotState? LaterSlotState,
        TimeSpan? ArrivedToClosure, TimeSpan ClosureToBase, Guid[] Contributors, List<CadenceLayer> Layers, List<CenteredView> Revisions,
        TimeSpan ClosureToSettled, TimeSpan SettledToBase, CadenceCenteredStageSnapshot? Stages = null);
    internal sealed record CadenceResources(long Timestamp, long LaneCount, long LaneBytes, int RawCount, long RawBytes,
        long TransientCount, long CandidateCount, int SiloGroups, long SpoolBytes, TimeSpan Oldest, long WorkingSet)
    {
        public long ActiveCount => LaneCount + RawCount + TransientCount + SiloGroups;
    }

    private void WriteCadenceEvidence(CadenceFrame[] frames, CadenceCentered centered, CadenceResources initial, CadenceResources peak,
        CadenceResources end, TimeSpan drain, TimeSpan cpu, long allocated, CadenceBucket added, CadenceIo io)
    {
        var misses = 0;
        var measured = 0;
        var incomplete = 0;
        var actualLate = 0;
        var healthyLatencies = new List<double>();
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            var start = frame.Arrival.Available;
            TimeSpan? next = i + 1 < frames.Length ? Stopwatch.GetElapsedTime(start, frames[i + 1].Arrival.Available) : null;
            var causal = frame.Assessment;
            var prediction = frame.Prediction;
            long? required = causal is null || prediction is null ? null
                : Math.Max(frame.Raw.Retrieved, Math.Max(causal.Retrieved, prediction.Retrieved));
            var elapsed = required.HasValue ? Stopwatch.GetElapsedTime(start, required.Value) : (TimeSpan?)null;
            if (next is { } nextArrival && causal is not null)
            {
                measured++;
                if (causal.Value.Reason == CausalSatelliteReason.Compared)
                {
                    healthyLatencies.Add(elapsed!.Value.TotalMilliseconds);
                    if (elapsed >= nextArrival) actualLate++;
                    if (elapsed >= nextArrival || elapsed >= CadenceInterval) misses++;
                }
                else
                {
                    incomplete++;
                    misses++;
                }
            }
            TestContext.WriteLine(FormattableString.Invariant(
                $"cadence frame={i + 1} capture={frame.CaptureId:N} sha256={frame.RawSha256} exposure_start_utc={frame.Arrival.Timing.ExposureStartedUtc:O} shutter_ms={(frame.Arrival.Timing.ExposureEndedUtc - frame.Arrival.Timing.ExposureStartedUtc).TotalMilliseconds:F1} readout_ms={(frame.Arrival.Timing.ReadoutCompletedUtc - frame.Arrival.Timing.ExposureEndedUtc).TotalMilliseconds:F1} next_ms={next?.TotalMilliseconds:F1} durable_raw_ms={Stopwatch.GetElapsedTime(start, frame.Raw.Published).TotalMilliseconds:F1} raw_read_ms={frame.Raw.Retrieval.TotalMilliseconds:F1} prediction_ms={(prediction is null ? null : (double?)Stopwatch.GetElapsedTime(start, prediction.Retrieved).TotalMilliseconds):F1} prediction_node_ms={prediction?.NodeDuration?.TotalMilliseconds:F1} causal_ms={elapsed?.TotalMilliseconds:F1} status={prediction?.Status}/{prediction?.Reason} association={causal?.Value.Reason}"));
        }
        TestContext.WriteLine(FormattableString.Invariant(
            $"cadence measured={measured} misses={misses} incomplete={incomplete} complete_late_actual={actualLate} compared_max_ms={(healthyLatencies.Count == 0 ? null : (double?)healthyLatencies.Max()):F1} arrivals_per_second={(frames.Length - 1) / Stopwatch.GetElapsedTime(frames[0].Arrival.Available, frames[^1].Arrival.Available).TotalSeconds:F3} drain_ms={drain.TotalMilliseconds:F1} cpu_ms={cpu.TotalMilliseconds:F1} allocated_bytes={allocated} rss_start_bytes={initial.WorkingSet} rss_peak_bytes={peak.WorkingSet} rss_growth_target_met={peak.WorkingSet - initial.WorkingSet <= WorkingSetGrowthTarget} lane_peak={peak.LaneCount}/{peak.LaneBytes} raw_peak={peak.RawCount}/{peak.RawBytes} transient_peak={peak.TransientCount}/{peak.CandidateCount} transient_end={end.TransientCount}/{end.CandidateCount} silo_peak={peak.SiloGroups}/{peak.SpoolBytes} new_object_versions={added.Versions} new_object_bytes={added.Bytes} exact_reads={io.Reads} heads={io.Heads} oldest_ms={peak.Oldest.TotalMilliseconds:F1}"));
        TestContext.WriteLine(FormattableString.Invariant(
            $"cadence centered_ref={centered.Reference:N} kind={centered.Kind} contributors={centered.Contributors.Length} contributor_ids={string.Join(',', centered.Contributors)} later_slot={centered.LaterSlotState} arrival_to_closure_ms={centered.ArrivedToClosure?.TotalMilliseconds:F1} closure_to_base_ms={centered.ClosureToBase.TotalMilliseconds:F1}"));
        foreach (var layer in centered.Layers)
            TestContext.WriteLine(FormattableString.Invariant(
                $"cadence centered_layer_source={layer.Source:N} revision={layer.Revision} closure_to_drawable_ms={layer.ClosureToDrawable.TotalMilliseconds:F1}"));
    }
}
