using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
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
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const int SustainedCaptureCount = 28;
    private const int SustainedWarmupCount = 2;
    private static readonly TimeSpan SustainedDrainBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SustainedObservationLimit = TimeSpan.FromMinutes(4);

    [TestMethod]
    [TestCategory("Manual")]
    public Task SatelliteCadenceSustained1395W1Baseline() => RunSustainedCadenceAsync(color: false, satellites: false);

    [TestMethod]
    [TestCategory("Manual")]
    public Task SatelliteCadenceSustained1395W1Satellite() => RunSustainedCadenceAsync(color: false, satellites: true);

    [TestMethod]
    [TestCategory("Manual")]
    public Task SatelliteCadenceSustained1395W2Baseline() => RunSustainedCadenceAsync(color: true, satellites: false);

    [TestMethod]
    [TestCategory("Manual")]
    public Task SatelliteCadenceSustained1395W2Satellite() => RunSustainedCadenceAsync(color: true, satellites: true);

    private async Task RunSustainedCadenceAsync(bool color, bool satellites)
    {
        if (Environment.GetEnvironmentVariable(AssemblyHooks.SustainedCadenceOptIn) != "1")
            Assert.Inconclusive($"Set {AssemblyHooks.SustainedCadenceOptIn}=1 to run the installed Docker measurement.");
        Assert.IsFalse(AssemblyHooks.HasSharedFixture, "The sustained run requires a dedicated test process.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        // Use the same 180 s scene for both resolutions. The orbit's short-run fault triggers
        // get no observations, so sustained arms use ordinary time inputs and association.
        var orbit = await CadenceOrbit.LoadAsync(new CadenceArrivals(), token).ConfigureAwait(false);
        var scenario = await orbit.CreateScenarioAsync(color: true, token).ConfigureAwait(false);
        var configuration = await CadenceConfigurationAsync(color, satellites, scenario, token).ConfigureAwait(false);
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

        var root = Directory.CreateTempSubdirectory("silo-sustained-").FullName;
        var priorKeys = Environment.GetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable);
        var priorLocal = Environment.GetEnvironmentVariable(DeploymentLocalSettings.PathVariable);
        try
        {
            using var fixture = new CameraAgentIntegrationFixture();
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 5, usesSilo: true);
            var keys = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
            foreach (var (key, value) in settings)
                await File.WriteAllTextAsync(Path.Combine(keys, key.Replace(":", "__", StringComparison.Ordinal)), value, token)
                    .ConfigureAwait(false);
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, keys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, Path.Combine(root, DeploymentLocalSettings.FileName));

            var clock = new CadenceClock();
            var arrivals = new SustainedArrivals();
            CadenceStore? observedStore = null;
            await fixture.InitializeAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<Func<ISiloObjectStore, ISiloObjectStore>>(store => observedStore = new CadenceStore(store));
                services.AddSingleton<ICameraModuleFactory>(provider => new SustainedCadenceFactory(
                    provider.GetRequiredService<CameraModuleFactory>(), arrivals));
                services.AddSingleton<ICameraAgentOrbitalTimeSource>(orbit);
                services.AddSingleton<ICameraAgentRetainedAstrometryService>(new CadenceAstrometry(journal, () => orbit.Projection));
            }, settings, root, _ => configuration).ConfigureAwait(false);

            using var scope = fixture.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var config = await services.GetRequiredService<ICameraAgentConfigurationLoader>().LoadAsync(token).ConfigureAwait(false);
            services.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateGraph(config).DisposeSteps();
            orbit.Projection = RigProjectionContextFactory.Create(config.Rig);
            await orbit.InstallAsync(services.GetRequiredService<IOrbitalElementsStore>(), token).ConfigureAwait(false);
            using var client = fixture.CreateCameraAgentClient();
            client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", lifecycleToken);
            await WaitCadenceAsync(async ct =>
            {
                using var result = await client.GetAsync(VerifyInstallationRoute, ct).ConfigureAwait(false);
                if (result.StatusCode == HttpStatusCode.ServiceUnavailable) return null;
                result.EnsureSuccessStatusCode();
                return result.StatusCode.ToString();
            }, token).ConfigureAwait(false);

            var transientWork = services.GetRequiredService<SqliteTransientRuntimeStore>();
            await transientWork.InitializeAsync(token).ConfigureAwait(false);
            if (satellites)
                await services.GetRequiredService<CausalSatelliteJournal>().InitializeAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(observedStore);
            var shortReader = new CadenceReadback(services, journal, root, binding.StoreId, satellites: false);
            var reader = new SustainedReadback(services, journal, observedStore, satellites);
            var bucketAtStart = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
            using var metrics = new SustainedMetrics(endpoint, binding.Bucket);
            using var process = Process.GetCurrentProcess();
            var initial = await WaitCadenceAsync(ct => reader.SampleAsync(process, ct), token).ConfigureAwait(false);
            Assert.AreEqual(0L, initial.Queues.ActiveCount);
            Assert.AreEqual(0L, initial.PendingSatellite);
            var storeAtStart = observedStore.ReadTotals();
            var cpuAtStart = process.TotalProcessorTime;
            var allocatedAtStart = GC.GetTotalAllocatedBytes(precise: true);
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"sustained workload={(color ? "W2" : "W1")} satellites={satellites} server_gc={GCSettings.IsServerGC} shared_host=false " +
                $"configuration={PayloadChecksum.ComputeSha256(Encoding.UTF8.GetBytes(configuration))} " +
                $"scenario={CaptureContractJson.ComputeCanonicalJsonSha256(scenario)} snapshot={orbit.Snapshot.Manifest.ManifestSha256} " +
                $"time={orbit.Time.EarthOrientationSha256}/{orbit.Time.LeapSecondsSha256}"));

            using var observe = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var centeredObservation = CancellationTokenSource.CreateLinkedTokenSource(observe.Token);
            Task<TimeSpan>? drainTask = null;
            var frames = Enumerable.Range(1, SustainedCaptureCount).Select(ordinal =>
                reader.ObserveFrameAsync(arrivals, ordinal, observe.Token)).ToArray();
            var centered = reader.ObserveCenteredAsync(shortReader, arrivals, centeredObservation.Token);
            var samples = new List<SustainedSample> { initial };
            var sampling = reader.SampleUntilCancelledAsync(samples, observe.Token);
            try
            {
                using var resumed = await client.PostAsJsonAsync(LifecyclePrefix + "/first-resume",
                    new { FirstBootId = pause, ExpectedVersion = 1 }, token).ConfigureAwait(false);
                resumed.EnsureSuccessStatusCode();
                using var acquisition = CancellationTokenSource.CreateLinkedTokenSource(token);
                acquisition.CancelAfter(CadenceCaptureLimit);
                var captureEnd = await arrivals.WaitForCaptureEndAsync(
                    ct => shortReader.ReadAdmissionAsync(SustainedCaptureCount, ct), acquisition.Token).ConfigureAwait(false);
                var admission = services.GetRequiredService<CaptureAdmissionCoordinator>().Snapshot.State;
                await services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().StopAsync(token).ConfigureAwait(false);
                var last = arrivals.Finish();
                if (last is not null)
                    Assert.IsLessThanOrEqualTo(CadenceEpoch.AddMinutes(3), last.Timing.ExposureEndedUtc,
                        "The rendered track must cover every scored shutter.");
                TestContext.WriteLine(FormattableString.Invariant($"sustained capture_end={captureEnd} admission_state={admission}"));

                using var observationLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
                observationLimit.CancelAfter(SustainedObservationLimit);
                drainTask = reader.ObserveDrainAsync(last?.Available ?? Stopwatch.GetTimestamp(), observe.Token);
                var drain = await drainTask.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                // Centered publication is separate from causal drain. Give its observer a final cadence interval.
                centeredObservation.CancelAfter(CadenceInterval);
                var completed = await Task.WhenAll(frames).WaitAsync(observationLimit.Token).ConfigureAwait(false);
                var window = await centered.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                await observe.CancelAsync().ConfigureAwait(false);
                await sampling.ConfigureAwait(false);
                metrics.Dispose();

                var storeTotals = observedStore.ReadTotals() - storeAtStart;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedAtStart;
                var cpu = process.TotalProcessorTime - cpuAtStart;
                var added = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false) - bucketAtStart;
                WriteSustainedEvidence(completed, satellites, window, samples, last is null ? null : drain, added, storeTotals, cpu,
                    allocated, reader.QueueBusyReads, reader.RawBusyReads, metrics);

                Assert.IsLessThanOrEqualTo(services.GetRequiredService<SiloInstalledSettings>().MaximumStagedBytes,
                    samples.Max(static sample => sample.Queues.SpoolBytes));
                var verified = 0;
                foreach (var frame in completed.Where(static frame => frame.Raw is { Published: true }))
                {
                    await reader.VerifyRawAsync(frame.Entry!, color, root, token).ConfigureAwait(false);
                    verified++;
                }
                TestContext.WriteLine(FormattableString.Invariant($"sustained exact_raw_verified={verified}"));
                if (window.Window is { } published)
                    foreach (var revision in published.Revisions)
                        await shortReader.AssertCenteredExactAsync(revision, token).ConfigureAwait(false);
            }
            finally
            {
                await observe.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll([.. frames, centered, sampling]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (drainTask is not null)
                    await ((Task)drainTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, priorKeys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, priorLocal);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    internal sealed class SustainedArrivals
    {
        private readonly TaskCompletionSource<CadenceArrival?>[] buffers = Enumerable.Range(0, SustainedCaptureCount)
            .Select(static _ => new TaskCompletionSource<CadenceArrival?>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();

        private readonly TaskCompletionSource<string> streamEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CadenceArrival? latest;

        public CadenceArrivals Early { get; } = new();

        public Task<CadenceArrival?> ReadAsync(int ordinal, CancellationToken token) => buffers[ordinal - 1].Task.WaitAsync(token);

        public async Task<string> WaitForCaptureEndAsync(Func<CancellationToken, Task<RawIngressJournalEntry>> admitLast,
            CancellationToken token)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            var admitted = WaitForLastAdmissionAsync(admitLast, wait.Token);
            try
            {
                var observed = await Task.WhenAny(admitted, streamEnded.Task).WaitAsync(token).ConfigureAwait(false);
                if (observed == admitted)
                    return await admitted.ConfigureAwait(false);
                return await streamEnded.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return "acquisition-timeout";
            }
            finally
            {
                await wait.CancelAsync().ConfigureAwait(false);
                await ((Task)admitted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private async Task<string> WaitForLastAdmissionAsync(Func<CancellationToken, Task<RawIngressJournalEntry>> admitLast,
            CancellationToken token)
        {
            await ReadAsync(SustainedCaptureCount, token).ConfigureAwait(false);
            await admitLast(token).ConfigureAwait(false);
            return "last-admitted";
        }

        public CadenceArrival? Finish()
        {
            foreach (var buffer in buffers)
                buffer.TrySetResult(null);
            return latest;
        }

        public void Record(CadenceArrival arrival)
        {
            // Return the actual buffer to the capture loop even when the measured stream restarts.
            if (latest is not null && arrival.Ordinal <= latest.Ordinal)
            {
                streamEnded.TrySetResult(FormattableString.Invariant($"stream-restarted-at-{arrival.Ordinal}"));
                return;
            }

            for (var skipped = (latest?.Ordinal ?? 0) + 1; skipped < arrival.Ordinal; skipped++)
                buffers[skipped - 1].SetResult(null);
            latest = arrival;
            if (arrival.Ordinal <= CadenceCaptureCount)
                Early.Record(arrival);
            buffers[arrival.Ordinal - 1].SetResult(arrival);
        }
    }

    private sealed class SustainedCadenceFactory(CameraModuleFactory factory, SustainedArrivals arrivals) : ICameraModuleFactory
    {
        public ICameraModule Create(string moduleType) =>
            new SustainedCadenceModule((VirtualSkyCameraModule)factory.Create(moduleType), arrivals);
    }

    private sealed class SustainedCadenceModule(VirtualSkyCameraModule camera, SustainedArrivals arrivals)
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
        public ValueTask DisposeAsync() => camera.DisposeAsync();

        public async Task<CaptureResult> CaptureBoundAsync(ExposureAttemptKey attempt, CaptureRequest request,
            CancellationToken cancellationToken)
        {
            if (attempt.Ordinal > SustainedCaptureCount)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            var result = await camera.CaptureBoundAsync(attempt, request, cancellationToken).ConfigureAwait(false);
            var available = Stopwatch.GetTimestamp();
            Assert.IsNotNull(result.Frame);
            Assert.IsNotNull(result.AcquisitionTiming);
            arrivals.Record(new(checked((int)attempt.Ordinal), available, result.AcquisitionTiming));
            return result;
        }
    }

    private sealed class SustainedReadback(IServiceProvider services, SqliteRawCaptureJournal journal, CadenceStore store,
        bool satellites)
    {
        private readonly SiloInstalledStorage storage = services.GetRequiredService<SiloInstalledStorage>();
        private readonly SiloArtifactStorage silo = services.GetRequiredService<SiloArtifactStorage>();
        private readonly ICameraAgentArtifactService artifacts = services.GetRequiredService<ICameraAgentArtifactService>();
        private readonly SqliteCaptureProcessingStore processing = services.GetRequiredService<SqliteCaptureProcessingStore>();
        private readonly SqliteTransientRuntimeStore transients = services.GetRequiredService<SqliteTransientRuntimeStore>();
        private readonly ICausalSatelliteAssessmentJournal assessments = services.GetRequiredService<ICausalSatelliteAssessmentJournal>();
        private readonly SqliteCenteredViews views = services.GetRequiredService<SqliteCenteredViews>();
        private readonly TimeProvider clock = services.GetRequiredService<TimeProvider>();
        private readonly string journalReader = ReadOnlyConnectionString(journal.DatabasePath);
        private readonly string siloReader = ReadOnlyConnectionString(services.GetRequiredService<SiloInstalledStorage>().State.Path);
        private readonly string satellitePath = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "causal-satellite-v1.db");
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int queueBusyReads;
        private int rawBusyReads;

        public int QueueBusyReads => Volatile.Read(ref queueBusyReads);
        public int RawBusyReads => Volatile.Read(ref rawBusyReads);

        private async Task<T?> ObserveUntilDrainedAsync<T>(Func<CancellationToken, ValueTask<T?>> read, CancellationToken token)
            where T : class
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var finalRead = drained.Task.IsCompletedSuccessfully;
                var result = await read(token).ConfigureAwait(false);
                if (result is not null || finalRead)
                    return result;
                await Task.Delay(CadencePoll, token).ConfigureAwait(false);
            }
        }

        public async Task<SustainedFrame> ObserveFrameAsync(SustainedArrivals arrivals, int ordinal, CancellationToken token)
        {
            var arrival = await arrivals.ReadAsync(ordinal, token).ConfigureAwait(false);
            if (arrival is null)
                return new(ordinal, null, null, null, null, null, null, null);

            var availableUtc = clock.GetUtcNow() - Stopwatch.GetElapsedTime(arrival.Available);
            var entry = await ObserveUntilDrainedAsync(async ct => (await journal.ReadAllAsync(ct).ConfigureAwait(false))
                .SingleOrDefault(row => row.CaptureSequence == ordinal), token).ConfigureAwait(false);
            if (entry is null)
                return new(ordinal, arrival, null, availableUtc, null, null, null, null);

            var manifest = CaptureContractJson.ParseManifest(entry.ManifestJson).Document?.Manifest;
            Assert.IsNotNull(manifest);
            Assert.AreEqual(ordinal, manifest.CenteredExposure?.Source.Ordinal);
            var descriptor = manifest.Descriptor;
            Assert.IsTrue((descriptor.Timing.ExposureStartedUtc - arrival.Timing.ExposureStartedUtc).Duration() < TimeSpan.FromMilliseconds(2));
            var raw = ObserveRawAsync(entry, token);
            var scene = ObserveNodeAsync(entry.CaptureId, "ProjectedScene", token);
            var detection = ObserveDetectionAsync(entry.CaptureId, token);
            var satellite = satellites ? ObserveSatelliteAsync(entry, descriptor, detection, token) : Task.FromResult<SustainedSatellite?>(null);
            await Task.WhenAll(raw, scene, detection, satellite).ConfigureAwait(false);
            return new(ordinal, arrival, entry, availableUtc, await raw.ConfigureAwait(false), await scene.ConfigureAwait(false),
                await detection.ConfigureAwait(false), await satellite.ConfigureAwait(false));
        }

        private Task<SustainedRaw?> ObserveRawAsync(RawIngressJournalEntry entry, CancellationToken token) =>
            ObserveUntilDrainedAsync(ct => ReadRawAsync(entry.CaptureId, ct), token);

        private async ValueTask<SustainedRaw?> ReadRawAsync(Guid capture, CancellationToken token)
        {
            // Installed custody is proven after the timed interval by reopening the exact version and hashing it.
            while (true)
            {
                try
                {
                    using var connection = new SqliteConnection(journalReader);
                    await connection.OpenAsync(token).ConfigureAwait(false);
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT EXISTS (SELECT 1 FROM silo_raw_admissions WHERE raw_capture_row_id = raw.raw_capture_row_id),
                               raw.state = 'committed' AND NOT EXISTS (
                                   SELECT 1 FROM raw_capture_stage_events
                                   WHERE raw_capture_row_id = raw.raw_capture_row_id AND stage_key = 'raw-evidence-written-off')
                        FROM raw_captures raw WHERE capture_id = $capture;
                        """;
                    command.Parameters.AddWithValue("$capture", capture.ToString("N"));
                    using var row = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (!await row.ReadAsync(token).ConfigureAwait(false))
                        return null;
                    if (!row.GetBoolean(1))
                        return new SustainedRaw(false, Stopwatch.GetTimestamp());
                    return row.GetBoolean(0) ? null : new SustainedRaw(true, Stopwatch.GetTimestamp());
                }
                catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6) // SQLITE_BUSY or SQLITE_LOCKED
                {
                    Interlocked.Increment(ref rawBusyReads);
                    await Task.Delay(CadencePoll, token).ConfigureAwait(false);
                }
            }
        }

        private Task<SustainedNode?> ObserveNodeAsync(Guid capture, string nodeId, CancellationToken token) =>
            ObserveUntilDrainedAsync<SustainedNode>(async ct =>
                await processing.ReadNodeAsync(capture, nodeId, ct).ConfigureAwait(false) is
                { Status: DurableProcessingNodeStatus.Completed or DurableProcessingNodeStatus.Skipped or DurableProcessingNodeStatus.TerminalFailure } result
                    ? new SustainedNode(result, Stopwatch.GetTimestamp()) : null, token);

        private Task<SustainedDetection?> ObserveDetectionAsync(Guid capture, CancellationToken token)
        {
            // Queued frame rows default causal_succeeded to false before the worker has run.
            return ObserveUntilDrainedAsync<SustainedDetection>(async ct =>
            {
                var run = await transients.ReadCaptureRunAsync(capture, ct).ConfigureAwait(false);
                return run is { FrameState: "history" or "completed" or "quarantined" or "abandoned" } or
                { WorkState: "abandoned" or "quarantined" }
                    ? new SustainedDetection(run, Stopwatch.GetTimestamp()) : null;
            }, token);
        }

        private async Task<SustainedSatellite?> ObserveSatelliteAsync(RawIngressJournalEntry entry, ReconstructionDescriptor descriptor,
            Task<SustainedDetection?> detection, CancellationToken token)
        {
            var prediction = ObserveNodeAsync(entry.CaptureId, "CadenceSatellite", token);
            var layer = ObserveNodeAsync(entry.CaptureId, "CadenceSatelliteLayer", token);
            var compared = ObserveAssessmentAsync(descriptor, detection, token);
            await Task.WhenAll(prediction, layer, compared).ConfigureAwait(false);
            var result = await prediction.ConfigureAwait(false);
            var layerResult = await layer.ConfigureAwait(false);
            var assessment = await compared.ConfigureAwait(false);
            if (result is null || layerResult is null)
                return null;
            var detectionResult = await detection.ConfigureAwait(false);
            var requiresAssessment = detectionResult is { Succeeded: true, Receipt.CandidateCount: > 0 };
            // The assessment journal has no completion time. Use the latest first observation of the durable prerequisites.
            var causalObserved = requiresAssessment ? assessment?.Observed : detectionResult?.Observed;
            long? durableObserved = causalObserved is { } causal
                ? Math.Max(Math.Max(result.Observed, layerResult.Observed), causal) : null;
            var statusBytes = await ReadProductAsync(entry.CaptureId, CaptureSatelliteProducts.StatusSchema, 64 * 1024, token)
                .ConfigureAwait(false);
            var status = statusBytes is null ? null : CaptureSatelliteProducts.ParseStatus(statusBytes);
            if (status is not null)
            {
                Assert.AreEqual(new OrbitalUtcInterval(descriptor.Timing.ExposureStartedUtc, descriptor.Timing.ExposureEndedUtc), status.Exposure);
                if (status.TrackCount > 0)
                {
                    var predictionBytes = await ReadProductAsync(entry.CaptureId, CaptureOrbitalPredictionJson.SchemaVersion,
                        CaptureOrbitalPredictionJson.MaximumOutputBytes, token).ConfigureAwait(false);
                    Assert.IsNotNull(predictionBytes);
                    if (assessment?.Value.Reason == CausalSatelliteReason.Compared)
                    {
                        Assert.AreEqual(status.InputIdentitySha256, assessment.Value.Prediction.EvidenceSha256);
                        Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(predictionBytes), assessment.Value.Prediction.PredictionSha256);
                    }
                }
            }
            return new(result, layerResult, assessment, status?.Status, status?.Reason, durableObserved, Stopwatch.GetTimestamp());
        }

        private async Task<SustainedAssessment?> ObserveAssessmentAsync(ReconstructionDescriptor descriptor,
            Task<SustainedDetection?> detection, CancellationToken token)
        {
            var detectionResult = await detection.ConfigureAwait(false);
            if (detectionResult?.Succeeded != true || detectionResult.Receipt.CandidateCount == 0)
                return null;
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            return await ObserveUntilDrainedAsync<SustainedAssessment>(async ct =>
            {
                var ids = await assessments.ReadAssessmentIdsAsync(capture.CaptureId, null, ct).ConfigureAwait(false);
                if (ids.Count == 0) return null;
                var assessment = await assessments.ReadAssessmentAsync(Assert.ContainsSingle(ids), ct).ConfigureAwait(false);
                Assert.IsNotNull(assessment);
                Assert.AreEqual(capture, assessment.Capture);
                return new SustainedAssessment(assessment, Stopwatch.GetTimestamp());
            }, token).ConfigureAwait(false);
        }

        public async Task<SustainedCentered> ObserveCenteredAsync(CadenceReadback reader, SustainedArrivals arrivals, CancellationToken token)
        {
            CadenceCentered? window = null;
            try
            {
                if (await arrivals.ReadAsync(4, token).ConfigureAwait(false) is null)
                    return new(null, "missing-reference-buffer");
                window = await reader.ReadCenteredAsync(arrivals.Early, token).ConfigureAwait(false);
                if (!satellites)
                    return new(window, "base-published");
                var drawable = await ObserveCenteredLayerAsync(window, token).ConfigureAwait(false);
                return new(window, drawable ? "reference-layer-drawable" : "reference-layer-unavailable");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new(window, window is null ? "base-timeout" : "reference-layer-timeout");
            }
        }

        private async Task<bool> ObserveCenteredLayerAsync(CadenceCentered window, CancellationToken token)
        {
            var baseObserved = Stopwatch.GetTimestamp();
            var initial = window.Revisions[0];
            var baseId = initial.Base.BaseId;
            var lastRevision = initial.Revision.RevisionId;
            if (ReadReferenceLayer(initial) is { Readiness: not CenteredViewReadiness.Waiting } initialLayer)
            {
                if (initialLayer.Drawable is not null)
                    window.Layers.Add(new(window.Reference, lastRevision, window.ClosureToBase));
                return initialLayer.Drawable is not null;
            }

            var observed = await WaitCadenceAsync(async ct =>
            {
                var item = (await views.ReadArchiveAsync(window.Reference, ct).ConfigureAwait(false))
                    .Single(candidate => candidate.Base.BaseId == baseId);
                if (item.LatestRevisionId == lastRevision) return null;
                var revision = await views.ReadRevisionAsync(baseId, item.LatestRevisionId, ct).ConfigureAwait(false);
                if (revision is null) return null;
                lastRevision = revision.Revision.RevisionId;
                return ReadReferenceLayer(revision) is { Readiness: not CenteredViewReadiness.Waiting } layer
                    ? new ObservedCenteredLayer(revision, layer.Drawable is not null, Stopwatch.GetTimestamp()) : null;
            }, token).ConfigureAwait(false);
            window.Revisions.Add(observed.View);
            if (observed.Drawable)
            {
                window.Layers.Add(new(window.Reference, observed.View.Revision.RevisionId,
                    window.ClosureToBase + Stopwatch.GetElapsedTime(baseObserved, observed.Timestamp)));
            }
            return observed.Drawable;

            CenteredViewLayer? ReadReferenceLayer(CenteredView view) =>
                view.Revision.Layers.SingleOrDefault(item => item.Key.Kind == "predicted-satellites" &&
                    item.Key.SourceCaptureId == window.Reference);
        }

        public async Task VerifyRawAsync(RawIngressJournalEntry entry, bool color, string root, CancellationToken token)
        {
            var descriptor = CadenceDescriptor(entry);
            Assert.AreEqual(color ? 3096 : 1936, descriptor.Layout.Width);
            Assert.AreEqual(color ? 2080 : 1216, descriptor.Layout.Height);
            Assert.AreEqual(color ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16, descriptor.Layout.PixelFormat);
            Assert.AreEqual(color ? 12_879_360L : 4_708_352L, entry.PayloadLength);
            var reopened = await storage.Catalog.ReopenAsync(entry.CaptureId.ToString("N"), "raw-1", token).ConfigureAwait(false);
            Assert.IsTrue(reopened.Reopenable);
            var member = reopened.Items.Single(item => item.Role.Id == entry.ArtifactId.ToString("D") &&
                item.Role.Revision == entry.DescriptorSha256);
            Assert.AreEqual(store.Descriptor.StoreId, member.ServedFrom?.StoreId);
            Assert.AreEqual(entry.PayloadSha256, member.Sha256, ignoreCase: true);
            Assert.IsFalse(File.Exists(Path.Combine(root, entry.PayloadRelativePath)));
            Assert.IsFalse(File.Exists(Path.Combine(root, entry.SidecarRelativePath)));
            var result = await artifacts.OpenContentAsync(entry.ArtifactId, token).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentArtifactReadStatus.Found, result.Status);
            Assert.IsNotNull(result.Content);
            await using var content = result.Content.ConfigureAwait(false);
            Assert.AreEqual(entry.PayloadSha256, Convert.ToHexString(await SHA256.HashDataAsync(result.Content, token).ConfigureAwait(false)),
                ignoreCase: true);
            Assert.AreEqual(entry.DescriptorSha256, CaptureContractJson.ComputeDescriptorSha256(result.Content.Descriptor!));
        }

        private async ValueTask<byte[]?> ReadProductAsync(Guid capture, string schema, int maximum, CancellationToken token)
        {
            var rows = await processing.ReadCaptureProductsAsync(capture, schema, 2, token).ConfigureAwait(false);
            if (rows.Count == 0) return null;
            var row = Assert.ContainsSingle(rows);
            if (row.AvailabilityState != "Available")
                return null;
            return await silo.ReadMetadataAsync(row.ArtifactId, row.OutputIdentitySha256, maximum, row.ContentIdentitySha256, token)
                .ConfigureAwait(false);
        }

        public async Task<TimeSpan> ObserveDrainAsync(long lastBuffer, CancellationToken token)
        {
            var empty = await WaitCadenceAsync(async ct =>
            {
                var queues = await ReadQueuesAsync(ct).ConfigureAwait(false);
                return queues is { Counts.ActiveCount: 0, PendingSatellite: 0 } ? queues : null;
            }, token).ConfigureAwait(false);
            drained.SetResult();
            return Stopwatch.GetElapsedTime(lastBuffer, empty.Counts.Timestamp);
        }

        private static string ReadOnlyConnectionString(string path) => new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 1
        }.ToString();

        private async ValueTask<SustainedQueues?> ReadQueuesAsync(CancellationToken token)
        {
            try
            {
                using var journalConnection = new SqliteConnection(journalReader);
                await journalConnection.OpenAsync(token).ConfigureAwait(false);
                using var queueCommand = journalConnection.CreateCommand();
                // A single journal snapshot avoids counting work as drained while it moves between lane stages.
                // Pending candidate contexts can wait for future frames, so count them separately from active work.
                queueCommand.CommandText = """
                    WITH active_lane AS (
                        SELECT raw.payload_length, raw.durable_ingress_unix_ms
                        FROM capture_lane_work lane JOIN raw_captures raw USING (raw_capture_row_id)
                        WHERE lane.state IN ('pending', 'leased', 'retry_wait')
                    ), pending_raw AS (
                        SELECT raw.payload_length, raw.durable_ingress_unix_ms
                        FROM silo_raw_admissions pending JOIN raw_captures raw USING (raw_capture_row_id)
                    )
                    SELECT
                        (SELECT COUNT(*) FROM active_lane),
                        (SELECT COALESCE(SUM(payload_length), 0) FROM active_lane),
                        (SELECT COUNT(*) FROM pending_raw),
                        (SELECT COALESCE(SUM(payload_length), 0) FROM pending_raw),
                        (SELECT COUNT(*) FROM transient_worker_frames WHERE state IN ('queued', 'retry_wait')),
                        (SELECT COUNT(*) FROM transient_worker_candidates WHERE state = 'pending'),
                        (SELECT MIN(durable_ingress_unix_ms) FROM (
                            SELECT durable_ingress_unix_ms FROM active_lane UNION ALL
                            SELECT durable_ingress_unix_ms FROM pending_raw));
                    """;
                using var row = await queueCommand.ExecuteReaderAsync(token).ConfigureAwait(false);
                Assert.IsTrue(await row.ReadAsync(token).ConfigureAwait(false));
                var oldest = await row.IsDBNullAsync(6, token).ConfigureAwait(false) ? TimeSpan.Zero
                    : clock.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6));
                var journalQueues = new CadenceResources(Stopwatch.GetTimestamp(), row.GetInt64(0), row.GetInt64(1),
                    row.GetInt32(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), 0, 0, oldest, 0);
                await row.DisposeAsync().ConfigureAwait(false);

                using var siloConnection = new SqliteConnection(siloReader);
                await siloConnection.OpenAsync(token).ConfigureAwait(false);
                using var groupCommand = siloConnection.CreateCommand();
                groupCommand.CommandText = "SELECT COUNT(*) FROM staged_groups WHERE state NOT IN ('visible', 'abandoned');";
                var openGroups = Convert.ToInt32(await groupCommand.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
                var pendingSatellite = await ReadPendingSatelliteAsync(token).ConfigureAwait(false);
                var counts = journalQueues with
                {
                    Timestamp = Stopwatch.GetTimestamp(),
                    SiloGroups = openGroups,
                    SpoolBytes = storage.PublicationSpoolBytes ?? throw new AssertFailedException("Installed storage must expose its spool bytes.")
                };
                return new(counts, pendingSatellite);
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6) // SQLITE_BUSY or SQLITE_LOCKED
            {
                Interlocked.Increment(ref queueBusyReads);
                return null;
            }
        }

        private async ValueTask<long> ReadPendingSatelliteAsync(CancellationToken token)
        {
            if (!File.Exists(satellitePath))
                return 0;

            using var connection = new SqliteConnection(ReadOnlyConnectionString(satellitePath));
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM work WHERE state = 0;";
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        public async ValueTask<SustainedSample?> SampleAsync(Process process, CancellationToken token)
        {
            var queues = await ReadQueuesAsync(token).ConfigureAwait(false);
            if (queues is null)
                return null;
            process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            return new(queues.Counts with { WorkingSet = process.WorkingSet64 }, queues.PendingSatellite,
                gc.HeapSizeBytes, gc.TotalCommittedBytes, gc.GenerationInfo[3].SizeAfterBytes, gc.GenerationInfo[3].FragmentationAfterBytes,
                GC.CollectionCount(2));
        }

        public async Task SampleUntilCancelledAsync(List<SustainedSample> samples, CancellationToken token)
        {
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    if (await SampleAsync(process, token).ConfigureAwait(false) is { } sample)
                        samples.Add(sample);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    private sealed record ObservedCenteredLayer(CenteredView View, bool Drawable, long Timestamp);
    private sealed record SustainedCentered(CadenceCentered? Window, string Outcome);
    private sealed record SustainedQueues(CadenceResources Counts, long PendingSatellite);
    private sealed record SustainedSample(CadenceResources Queues, long PendingSatellite, long Heap, long GcCommitted, long Loh,
        long LohFragmented, int Gen2);
    private sealed record SustainedNode(DurableProcessingNode Node, long Observed);
    private sealed record SustainedRaw(bool Published, long Observed);
    private sealed record SustainedDetection(TransientCaptureRunState Receipt, long Observed)
    {
        public bool Succeeded => Receipt.CausalSucceeded == true && Receipt.FrameState is "history" or "completed" &&
            Receipt.WorkState is not ("abandoned" or "quarantined");
    }
    private sealed record SustainedAssessment(CausalSatelliteAssessmentV1 Value, long Observed);
    private sealed record SustainedSatellite(SustainedNode Prediction, SustainedNode Layer, SustainedAssessment? Assessment,
        string? Status, string? Reason, long? DurableObserved, long ProductsRead);
    private sealed record SustainedFrame(int Ordinal, CadenceArrival? Arrival, RawIngressJournalEntry? Entry, DateTimeOffset? AvailableUtc,
        SustainedRaw? Raw, SustainedNode? Scene, SustainedDetection? Detection, SustainedSatellite? Satellite);

    private void WriteSustainedEvidence(SustainedFrame[] frames, bool satellites, SustainedCentered centered, IReadOnlyList<SustainedSample> samples,
        TimeSpan? drain, CadenceBucket added, CadenceIo io, TimeSpan cpu, long allocated, int queueBusyReads, int rawBusyReads,
        SustainedMetrics metrics)
    {
        var terminal = new List<double>();
        var complete = new List<double>();
        var misses = 0;
        var scoredCount = SustainedCaptureCount - SustainedWarmupCount - 1;
        for (var index = 0; index < frames.Length; index++)
        {
            var frame = frames[index];
            var scored = index >= SustainedWarmupCount && index < frames.Length - 1;
            if (frame.Arrival is not { } arrival)
            {
                if (scored) misses++;
                TestContext.WriteLine(FormattableString.Invariant(
                    $"sustained frame={frame.Ordinal} outcome=missing-buffer complete=False scored={scored} miss={scored}"));
                continue;
            }

            var start = arrival.Available;
            var timing = arrival.Timing;
            var next = Elapsed(frames.Skip(index + 1).FirstOrDefault(static later => later.Arrival is not null)?.Arrival?.Available);
            var satellite = frame.Satellite;
            var requiresAssessment = satellites && frame.Detection is { Succeeded: true, Receipt.CandidateCount: > 0 };
            var terminalObserved = frame.Raw is not null && frame.Scene is not null && frame.Detection is not null &&
                (!satellites || satellite is not null && (!requiresAssessment || satellite.Assessment is not null));
            var elapsed = terminalObserved ? Elapsed(Math.Max(
                Math.Max(frame.Raw!.Observed, frame.Scene!.Observed), Math.Max(frame.Detection!.Observed, satellite?.ProductsRead ?? start))) : null;
            var success = terminalObserved && frame.Raw is { Published: true } &&
                frame.Scene?.Node.Status == DurableProcessingNodeStatus.Completed && frame.Detection?.Succeeded == true &&
                (!satellites || satellite is { Status: "Complete", Layer.Node.Status: DurableProcessingNodeStatus.Completed } &&
                    (!requiresAssessment || satellite.Assessment?.Value.Reason == CausalSatelliteReason.Compared));
            var missed = scored && (!success || !next.HasValue || elapsed >= next || elapsed >= CadenceInterval.TotalMilliseconds);
            if (scored)
            {
                if (elapsed.HasValue) terminal.Add(elapsed.Value);
                if (success) complete.Add(elapsed!.Value);
                if (missed) misses++;
            }
            var contentPut = frame.Entry is null ? null : metrics.FindContentAddressPut(frame.Entry.PayloadSha256);
            var rawManifestPut = frame.Entry is null ? null : metrics.FindRawManifestPut(frame.Entry);
            var outcome = success ? "complete" : frame.Entry is null ? "missing-admission" : terminalObserved ? "incomplete" : "unsettled-at-drain";
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"sustained frame={frame.Ordinal} capture={frame.Entry?.CaptureId:N} sha256={frame.Entry?.PayloadSha256} " +
                $"exposure_start_utc={timing.ExposureStartedUtc:O} shutter_ms={(timing.ExposureEndedUtc - timing.ExposureStartedUtc).TotalMilliseconds:F1} " +
                $"readout_ms={(timing.ReadoutCompletedUtc - timing.ExposureEndedUtc).TotalMilliseconds:F1} next_ms={next:F1} " +
                $"admission_ms={(frame.Entry?.DurableIngressUtc - frame.AvailableUtc)?.TotalMilliseconds:F1} " +
                $"first_content_address_put_start_ms={Elapsed(contentPut?.Started):F1} first_content_address_put_duration_ms={contentPut?.Duration:F1} " +
                $"raw_manifest_put_start_ms={Elapsed(rawManifestPut?.Started):F1} raw_manifest_put_status={rawManifestPut?.Status} " +
                $"raw_ms={Elapsed(frame.Raw?.Observed):F1} raw_published={frame.Raw?.Published} scene_start_ms={(frame.Scene?.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds:F1} " +
                $"scene_run_ms={frame.Scene?.Node.Duration?.TotalMilliseconds:F1} scene_ms={Elapsed(frame.Scene?.Observed):F1} scene={frame.Scene?.Node.Status} " +
                $"detector_ms={Elapsed(frame.Detection?.Observed):F1} transient={frame.Detection?.Receipt.WorkState}/{frame.Detection?.Receipt.FrameState} candidates={frame.Detection?.Receipt.CandidateCount} " +
                $"prediction_start_ms={(satellite?.Prediction.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds:F1} " +
                $"prediction_run_ms={satellite?.Prediction.Node.Duration?.TotalMilliseconds:F1} prediction_ms={Elapsed(satellite?.Prediction.Observed):F1} " +
                $"layer_ms={Elapsed(satellite?.Layer.Observed):F1} association_ms={Elapsed(satellite?.Assessment?.Observed):F1} " +
                $"satellite_durable_observed_ms={Elapsed(satellite?.DurableObserved):F1} satellite_product_read_done_ms={Elapsed(satellite?.ProductsRead):F1} " +
                $"prediction={satellite?.Status}/{satellite?.Reason} association={satellite?.Assessment?.Value.Reason} " +
                $"terminal_ms={elapsed:F1} outcome={outcome} complete={success} scored={scored} miss={missed}"));

            double? Elapsed(long? timestamp) => timestamp.HasValue ? ElapsedMilliseconds(start, timestamp.Value) : null;
        }
        var first = samples[0];
        var last = samples[^1];
        var peak = samples.MaxBy(static sample => sample.Queues.WorkingSet)!;
        var returned = frames.Select(static frame => frame.Arrival).OfType<CadenceArrival>().ToArray();
        var arrivalRate = returned.Length < 2 ? (double?)null : (returned.Length - 1) /
            Stopwatch.GetElapsedTime(returned[0].Available, returned[^1].Available).TotalSeconds;
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained scored={scoredCount} misses={misses} incomplete={scoredCount - complete.Count} terminal_count={terminal.Count} terminal_ms_p50_p95_max={SustainedPercentiles(terminal)} " +
            $"complete_ms_p50_p95_max={SustainedPercentiles(complete)} buffers={returned.Length} arrivals_per_second={arrivalRate:F4} " +
            $"drain_ms={drain?.TotalMilliseconds:F1} drain_target_met={drain <= SustainedDrainBudget} cpu_ms={cpu.TotalMilliseconds:F1} " +
            $"allocated_bytes={allocated} rss_start_peak_end_bytes={first.Queues.WorkingSet}/{peak.Queues.WorkingSet}/{last.Queues.WorkingSet} " +
            $"rss_growth_target_met={peak.Queues.WorkingSet - first.Queues.WorkingSet <= WorkingSetGrowthTarget} " +
            $"raw_peak={samples.Max(static s => s.Queues.RawCount)}/{samples.Max(static s => s.Queues.RawBytes)} " +
            $"lane_peak={samples.Max(static s => s.Queues.LaneCount)}/{samples.Max(static s => s.Queues.LaneBytes)} " +
            $"transient_peak={samples.Max(static s => s.Queues.TransientCount)}/{samples.Max(static s => s.Queues.CandidateCount)} " +
            $"pending_satellite_peak={samples.Max(static s => s.PendingSatellite)} " +
            $"retained_candidates_end={last.Queues.CandidateCount} silo_peak={samples.Max(static s => s.Queues.SiloGroups)}/{samples.Max(static s => s.Queues.SpoolBytes)} " +
            $"oldest_ms={samples.Max(static s => s.Queues.Oldest).TotalMilliseconds:F1} new_versions={added.Versions} " +
            $"new_bytes={added.Bytes} exact_read_seam_gets={io.Reads} heads={io.Heads} queue_busy_reads={queueBusyReads} raw_busy_reads={rawBusyReads}"));
        for (var ordinal = 1; ordinal <= frames.Length; ordinal += 5)
        {
            if (frames[ordinal - 1].Arrival is { } arrival)
            {
                var sample = samples.Last(s => s.Queues.Timestamp <= arrival.Available);
                WriteSustainedMemory(ordinal.ToString(CultureInfo.InvariantCulture), sample);
            }
        }
        WriteSustainedMemory("peak", peak);
        WriteSustainedMemory("end", last);
        var window = centered.Window;
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained centered_outcome={centered.Outcome} centered_kind={window?.Kind} contributors={window?.Contributors.Length} later_slot={window?.LaterSlotState} " +
            $"arrival_to_closure_ms={window?.ArrivedToClosure?.TotalMilliseconds:F1} closure_to_base_ms={window?.ClosureToBase.TotalMilliseconds:F1} " +
            $"closure_to_reference_layer_ms={window?.Layers.SingleOrDefault()?.ClosureToDrawable.TotalMilliseconds:F1}"));
        foreach (var (operation, durations) in metrics.Durations.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            TestContext.WriteLine(FormattableString.Invariant(
                $"sustained metric={operation} count={durations.Count} total_ms={durations.Sum():F1} ms_p50_p95_max={SustainedPercentiles(durations)}"));
    }

    private void WriteSustainedMemory(string point, SustainedSample sample) =>
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained memory_at={point} rss_bytes={sample.Queues.WorkingSet} heap_bytes={sample.Heap} gc_committed_bytes={sample.GcCommitted} " +
            $"loh_bytes={sample.Loh} loh_fragmented_bytes={sample.LohFragmented} gen2={sample.Gen2} active_raw={sample.Queues.RawCount} " +
            $"active_lane={sample.Queues.LaneCount} active_transient={sample.Queues.TransientCount} active_satellite={sample.PendingSatellite}"));

    private static double ElapsedMilliseconds(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    private static string SustainedPercentiles(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return "-";
        double At(double fraction) => sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
        return FormattableString.Invariant($"{At(.50):F1}/{At(.95):F1}/{sorted[^1]:F1}");
    }

    internal readonly record struct SustainedPut(long Started, long Ended, int Status)
    {
        public double Duration => ElapsedMilliseconds(Started, Ended);
    }

    internal sealed class SustainedMetrics : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ActivityListener http;
        private readonly ConcurrentDictionary<string, SustainedPut> firstPuts = new(StringComparer.Ordinal);
        private bool disposed;

        public ConcurrentDictionary<string, ConcurrentQueue<double>> Durations { get; } = new(StringComparer.Ordinal);

        public SustainedMetrics(Uri endpoint, string bucket)
        {
            // The installed store's decorator sees catalog reads, while the writer uses its own adapter.
            // Observe the actual HTTP operations for this bucket without changing either adapter.
            var bucketPrefix = "/" + bucket + "/";
            http = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "System.Net.Http",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = static activity => activity.SetCustomProperty("cadence.start", Stopwatch.GetTimestamp()),
                ActivityStopped = activity =>
                {
                    var ended = Stopwatch.GetTimestamp();
                    if (activity.GetCustomProperty("cadence.start") is not long started ||
                        activity.GetTagItem("url.full") is not string url ||
                        !Uri.TryCreate(url, UriKind.Absolute, out var request) || request.Authority != endpoint.Authority ||
                        !request.AbsolutePath.StartsWith(bucketPrefix, StringComparison.Ordinal) ||
                        activity.GetTagItem("http.request.method") is not string method)
                        return;

                    Durations.GetOrAdd("silo_http/" + method, static _ => new())
                        .Enqueue(ElapsedMilliseconds(started, ended));
                    if (method != "PUT" || activity.GetTagItem("http.response.status_code") is not int status)
                        return;

                    var key = request.AbsolutePath[bucketPrefix.Length..];
                    if (key.StartsWith("p/full/", StringComparison.Ordinal) && status is >= 200 and < 300)
                        RecordFirstPut(key, new(started, ended, status));
                    // Full-payload keys are shared by groups. Only the manifest key identifies a raw admission.
                    if (key.StartsWith("m/", StringComparison.Ordinal) && key.EndsWith(".json", StringComparison.Ordinal))
                    {
                        var revision = key[..(key.LastIndexOf('/') + 1)];
                        if (revision.EndsWith("/raw-1/", StringComparison.Ordinal))
                            RecordFirstPut(revision, new(started, ended, status));
                    }
                }
            };
            ActivitySource.AddActivityListener(http);
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument is Histogram<double> && instrument.Meter.Name is
                    CameraAgentWorkloadTelemetry.MeterName or TransientWorkerTelemetry.MeterName or "HVO.SkyMonitor.CameraAgent.CausalSatellite")
                    current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                var operation = instrument.Name;
                foreach (var tag in tags)
                {
                    if (tag.Key is "operation" or "stage" or "outcome")
                        operation += $"/{tag.Value}";
                }
                Durations.GetOrAdd(operation, static _ => new()).Enqueue(instrument.Unit == "s" ? value * 1000 : value);
            });
            listener.Start();
        }

        private void RecordFirstPut(string key, SustainedPut put) =>
            firstPuts.AddOrUpdate(key, static (_, current) => current,
                static (_, first, current) => current.Started < first.Started ? current : first, put);

        public SustainedPut? FindContentAddressPut(string sha256) =>
            firstPuts.TryGetValue(SiloObjectNamespace.PayloadKey(SiloRetentionClass.Full, SiloCenteredViews.LowerHex(sha256)), out var put)
                ? put : null;

        public SustainedPut? FindRawManifestPut(RawIngressJournalEntry entry) =>
            firstPuts.TryGetValue(SiloObjectNamespace.ManifestRevisionPrefix(entry.DurableIngressUtc, entry.CaptureId.ToString("N"), "raw-1"),
                out var put) ? put : null;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            http.Dispose();
            listener.Dispose();
        }
    }
}
