using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const string SustainedCadenceOptIn = "HVO_RUN_SILO_SUSTAINED_CADENCE_1395";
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
        if (Environment.GetEnvironmentVariable(SustainedCadenceOptIn) != "1")
            Assert.Inconclusive($"Set {SustainedCadenceOptIn}=1 to run the installed Docker measurement.");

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
            Assert.IsNotNull(observedStore);
            var shortReader = new CadenceReadback(services, journal, root, binding.StoreId, satellites: false);
            var reader = new SustainedReadback(services, journal, observedStore, satellites);
            var bucketAtStart = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
            using var metrics = new SustainedMetrics(endpoint, binding.Bucket);
            using var process = Process.GetCurrentProcess();
            var initial = await reader.SampleAsync(process, token).ConfigureAwait(false);
            Assert.AreEqual(0L, initial.Queues.ActiveCount);
            var storeAtStart = observedStore.ReadTotals();
            var cpuAtStart = process.TotalProcessorTime;
            var allocatedAtStart = GC.GetTotalAllocatedBytes(precise: true);
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"sustained workload={(color ? "W2" : "W1")} satellites={satellites} configuration={PayloadChecksum.ComputeSha256(Encoding.UTF8.GetBytes(configuration))} " +
                $"scenario={CaptureContractJson.ComputeCanonicalJsonSha256(scenario)} snapshot={orbit.Snapshot.Manifest.ManifestSha256} " +
                $"time={orbit.Time.EarthOrientationSha256}/{orbit.Time.LeapSecondsSha256}"));

            using var observe = CancellationTokenSource.CreateLinkedTokenSource(token);
            var frames = Enumerable.Range(1, SustainedCaptureCount).Select(ordinal =>
                reader.ObserveFrameAsync(arrivals, ordinal, observe.Token)).ToArray();
            var centered = reader.ObserveCenteredAsync(shortReader, arrivals, observe.Token);
            var samples = new List<SustainedSample> { initial };
            var sampling = reader.SampleUntilCancelledAsync(samples, observe.Token);
            try
            {
                using var resumed = await client.PostAsJsonAsync(LifecyclePrefix + "/first-resume",
                    new { FirstBootId = pause, ExpectedVersion = 1 }, token).ConfigureAwait(false);
                resumed.EnsureSuccessStatusCode();
                using var acquisition = CancellationTokenSource.CreateLinkedTokenSource(token);
                acquisition.CancelAfter(CadenceCaptureLimit);
                var last = await arrivals.ReadLastBufferAsync(acquisition.Token).ConfigureAwait(false);
                Assert.IsLessThanOrEqualTo(CadenceEpoch.AddMinutes(3), last.Timing.ExposureEndedUtc,
                    "The rendered track must cover every scored shutter.");
                await shortReader.ReadAdmissionAsync(last.Ordinal, token).ConfigureAwait(false);
                Assert.AreEqual(CaptureAdmissionState.Running, services.GetRequiredService<CaptureAdmissionCoordinator>().Snapshot.State);
                await services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().StopAsync(token).ConfigureAwait(false);
                using var observationLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
                observationLimit.CancelAfter(SustainedObservationLimit);
                var drainTask = reader.ObserveDrainAsync(last.Available, observe.Token);
                await Task.WhenAll([.. frames, centered, drainTask]).WaitAsync(observationLimit.Token).ConfigureAwait(false);
                await observe.CancelAsync().ConfigureAwait(false);
                await sampling.ConfigureAwait(false);

                var storeTotals = observedStore.ReadTotals() - storeAtStart;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedAtStart;
                var cpu = process.TotalProcessorTime - cpuAtStart;
                var added = await ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false) - bucketAtStart;
                var completed = await Task.WhenAll(frames).ConfigureAwait(false);
                var window = await centered.ConfigureAwait(false);
                WriteSustainedEvidence(completed, window, samples, await drainTask.ConfigureAwait(false), added, storeTotals, cpu, allocated, metrics);

                Assert.AreEqual(SustainedCaptureCount, (await journal.ReadAllAsync(token).ConfigureAwait(false)).Count);
                Assert.IsLessThanOrEqualTo(services.GetRequiredService<SiloInstalledSettings>().MaximumStagedBytes,
                    samples.Max(static sample => sample.Queues.SpoolBytes));
                foreach (var frame in completed)
                    await reader.VerifyRawAsync(frame.Entry, color, root, token).ConfigureAwait(false);
                foreach (var revision in window.Revisions)
                    await shortReader.AssertCenteredExactAsync(revision, token).ConfigureAwait(false);
            }
            finally
            {
                await observe.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll([.. frames, centered, sampling]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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

    private sealed class SustainedArrivals
    {
        private readonly TaskCompletionSource<CadenceArrival>[] buffers = Enumerable.Range(0, SustainedCaptureCount)
            .Select(static _ => new TaskCompletionSource<CadenceArrival>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();

        private readonly TaskCompletionSource<int> restart = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CadenceArrivals Early { get; } = new();

        public Task<CadenceArrival> ReadAsync(int ordinal, CancellationToken token) => buffers[ordinal - 1].Task.WaitAsync(token);

        public async Task<CadenceArrival> ReadLastBufferAsync(CancellationToken token)
        {
            var last = buffers[^1].Task;
            var observed = await Task.WhenAny(last, restart.Task).WaitAsync(token).ConfigureAwait(false);
            if (observed == restart.Task)
            {
                var ordinal = await restart.Task.ConfigureAwait(false);
                var captured = buffers.Count(static buffer => buffer.Task.IsCompletedSuccessfully);
                Assert.Fail($"The camera returned stream ordinal {ordinal} again after {captured} distinct buffers.");
            }

            return await last.ConfigureAwait(false);
        }

        public void Record(CadenceArrival arrival)
        {
            // Return the actual buffer to the capture loop even when the measured stream restarts.
            if (buffers[arrival.Ordinal - 1].Task.IsCompleted)
            {
                restart.TrySetResult(arrival.Ordinal);
                return;
            }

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
        private readonly ICaptureLaneStore lanes = services.GetRequiredService<ICaptureLaneStore>();
        private readonly SqliteCenteredViews views = services.GetRequiredService<SqliteCenteredViews>();
        private readonly TimeProvider clock = services.GetRequiredService<TimeProvider>();

        public async Task<SustainedFrame> ObserveFrameAsync(SustainedArrivals arrivals, int ordinal, CancellationToken token)
        {
            var arrival = await arrivals.ReadAsync(ordinal, token).ConfigureAwait(false);
            var entry = await WaitCadenceAsync(async ct => (await journal.ReadAllAsync(ct).ConfigureAwait(false))
                .SingleOrDefault(row => row.CaptureSequence == ordinal), token).ConfigureAwait(false);
            var manifest = CaptureContractJson.ParseManifest(entry.ManifestJson).Document?.Manifest;
            Assert.IsNotNull(manifest);
            Assert.AreEqual(ordinal, manifest.CenteredExposure?.Source.Ordinal);
            var descriptor = manifest.Descriptor;
            Assert.IsTrue((descriptor.Timing.ExposureStartedUtc - arrival.Timing.ExposureStartedUtc).Duration() < TimeSpan.FromMilliseconds(2));
            var availableUtc = clock.GetUtcNow() - Stopwatch.GetElapsedTime(arrival.Available);
            var raw = ObserveRawAsync(entry, token);
            var scene = ObserveNodeAsync(entry.CaptureId, "ProjectedScene", token);
            var detection = ObserveDetectionAsync(entry.CaptureId, token);
            var satellite = satellites ? ObserveSatelliteAsync(entry, descriptor, detection, token) : Task.FromResult<SustainedSatellite?>(null);
            await Task.WhenAll(raw, scene, detection, satellite).ConfigureAwait(false);
            return new(arrival, entry, availableUtc, await raw.ConfigureAwait(false), await scene.ConfigureAwait(false),
                await detection.ConfigureAwait(false), await satellite.ConfigureAwait(false));
        }

        private async Task<long> ObserveRawAsync(RawIngressJournalEntry entry, CancellationToken token)
        {
            // Installed custody is proven after the timed interval by reopening the exact version and hashing it.
            var timestamp = await WaitCadenceAsync(async ct =>
                await journal.HasPendingSiloAdmissionAsync(entry.CaptureId, ct).ConfigureAwait(false)
                    ? null : new ObservedTimestamp(Stopwatch.GetTimestamp()), token).ConfigureAwait(false);
            return timestamp.Value;
        }

        private async Task<SustainedNode> ObserveNodeAsync(Guid capture, string nodeId, CancellationToken token)
        {
            var node = await WaitCadenceAsync(async ct =>
                await processing.ReadNodeAsync(capture, nodeId, ct).ConfigureAwait(false) is
                { Status: DurableProcessingNodeStatus.Completed or DurableProcessingNodeStatus.Skipped or DurableProcessingNodeStatus.TerminalFailure } result
                    ? result : null, token).ConfigureAwait(false);
            return new(node, Stopwatch.GetTimestamp());
        }

        private async Task<SustainedDetection> ObserveDetectionAsync(Guid capture, CancellationToken token)
        {
            // Queued frame rows default causal_succeeded to false before the worker has run.
            var receipt = await WaitCadenceAsync(async ct =>
                await transients.ReadCaptureRunAsync(capture, ct).ConfigureAwait(false) is
                { FrameState: "history" or "completed" or "quarantined" } run
                    ? run : null, token).ConfigureAwait(false);
            return new(receipt, Stopwatch.GetTimestamp());
        }

        private async Task<SustainedSatellite?> ObserveSatelliteAsync(RawIngressJournalEntry entry, ReconstructionDescriptor descriptor,
            Task<SustainedDetection> detection, CancellationToken token)
        {
            var prediction = ObserveNodeAsync(entry.CaptureId, "CadenceSatellite", token);
            var layer = ObserveNodeAsync(entry.CaptureId, "CadenceSatelliteLayer", token);
            var compared = ObserveAssessmentAsync(descriptor, detection, token);
            await Task.WhenAll(prediction, layer, compared).ConfigureAwait(false);
            var result = await prediction.ConfigureAwait(false);
            var layerResult = await layer.ConfigureAwait(false);
            var assessment = await compared.ConfigureAwait(false);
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
            return new(result, layerResult, assessment, status?.Status, status?.Reason, Stopwatch.GetTimestamp());
        }

        private async Task<SustainedAssessment?> ObserveAssessmentAsync(ReconstructionDescriptor descriptor,
            Task<SustainedDetection> detection, CancellationToken token)
        {
            var detectionResult = await detection.ConfigureAwait(false);
            if (detectionResult.Receipt.CausalSucceeded != true || detectionResult.Receipt.CandidateCount == 0)
                return null;
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            return await WaitCadenceAsync(async ct =>
            {
                var ids = await assessments.ReadAssessmentIdsAsync(capture.CaptureId, null, ct).ConfigureAwait(false);
                if (ids.Count == 0) return null;
                var assessment = await assessments.ReadAssessmentAsync(Assert.ContainsSingle(ids), ct).ConfigureAwait(false);
                Assert.IsNotNull(assessment);
                Assert.AreEqual(capture, assessment.Capture);
                return new SustainedAssessment(assessment, Stopwatch.GetTimestamp());
            }, token).ConfigureAwait(false);
        }

        public async Task<CadenceCentered> ObserveCenteredAsync(CadenceReadback reader, SustainedArrivals arrivals, CancellationToken token)
        {
            var window = await reader.ReadCenteredAsync(arrivals.Early, token).ConfigureAwait(false);
            if (!satellites) return window;

            var baseObserved = Stopwatch.GetTimestamp();
            var baseId = window.Revisions[0].Base.BaseId;
            var lastRevision = window.Revisions[0].Revision.RevisionId;
            var observed = await WaitCadenceAsync(async ct =>
            {
                var item = (await views.ReadArchiveAsync(window.Reference, ct).ConfigureAwait(false))
                    .Single(candidate => candidate.Base.BaseId == baseId);
                if (item.LatestRevisionId == lastRevision) return null;
                var revision = await views.ReadRevisionAsync(baseId, item.LatestRevisionId, ct).ConfigureAwait(false);
                if (revision is null) return null;
                lastRevision = revision.Revision.RevisionId;
                var layer = revision.Revision.Layers.SingleOrDefault(item => item.Key.Kind == "predicted-satellites" &&
                    item.Key.SourceCaptureId == window.Reference);
                return layer is { Readiness: not CenteredViewReadiness.Waiting }
                    ? new ObservedCenteredLayer(revision, layer.Drawable is not null, Stopwatch.GetTimestamp()) : null;
            }, token).ConfigureAwait(false);
            window.Revisions.Add(observed.View);
            if (observed.Drawable)
            {
                window.Layers.Add(new(window.Reference, observed.View.Revision.RevisionId,
                    window.ClosureToBase + Stopwatch.GetElapsedTime(baseObserved, observed.Timestamp)));
            }
            return window;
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
            Assert.AreEqual("Available", row.AvailabilityState);
            return await silo.ReadMetadataAsync(row.ArtifactId, row.OutputIdentitySha256, maximum, row.ContentIdentitySha256, token)
                .ConfigureAwait(false);
        }

        public async Task<TimeSpan> ObserveDrainAsync(long lastBuffer, CancellationToken token)
        {
            using var process = Process.GetCurrentProcess();
            var drained = await WaitCadenceAsync(async ct =>
            {
                var sample = await SampleAsync(process, ct).ConfigureAwait(false);
                return sample.Queues.ActiveCount == 0 ? sample : null;
            }, token).ConfigureAwait(false);
            return Stopwatch.GetElapsedTime(lastBuffer, drained.Queues.Timestamp);
        }

        public async ValueTask<SustainedSample> SampleAsync(Process process, CancellationToken token)
        {
            var lane = await lanes.ReadBacklogsAsync(token).ConfigureAwait(false);
            var pending = await journal.ReadPendingSiloAdmissionsAsync(SustainedCaptureCount + 1, token).ConfigureAwait(false);
            var transient = await transients.ReadTotalsAsync(token).ConfigureAwait(false);
            var groups = await storage.State.ListOpenAsync(SustainedCaptureCount * 8, token).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var active = lane.Select(static item => item.ActiveWork).OfType<CaptureLaneActiveBacklog>().ToArray();
            var oldest = active.Select(static item => item.OldestUtc)
                .Concat(pending.Select(static item => (DateTimeOffset?)item.DurableIngressUtc)).Min();
            Assert.AreEqual(0L, transient.Quarantined);
            Assert.IsTrue(lane.All(static item => item.QuarantineCount == 0));
            process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            var queues = new CadenceResources(Stopwatch.GetTimestamp(), active.Sum(static item => item.Count),
                active.Sum(static item => item.Bytes), pending.Count, pending.Sum(static item => item.PayloadLength),
                transient.Frames, transient.Candidates, groups.Count, storage.PublicationSpoolBytes ??
                throw new AssertFailedException("Installed storage must expose its spool bytes."),
                oldest is null ? TimeSpan.Zero : now - oldest.Value, process.WorkingSet64);
            return new(queues, gc.HeapSizeBytes, gc.TotalCommittedBytes, gc.GenerationInfo[3].SizeAfterBytes,
                gc.GenerationInfo[3].FragmentationAfterBytes, GC.CollectionCount(2));
        }

        public async Task SampleUntilCancelledAsync(List<SustainedSample> samples, CancellationToken token)
        {
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    samples.Add(await SampleAsync(process, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    private sealed record ObservedTimestamp(long Value);
    private sealed record ObservedCenteredLayer(CenteredView View, bool Drawable, long Timestamp);
    private sealed record SustainedSample(CadenceResources Queues, long Heap, long GcCommitted, long Loh, long LohFragmented, int Gen2);
    private sealed record SustainedNode(DurableProcessingNode Node, long Observed);
    private sealed record SustainedDetection(TransientCaptureRunState Receipt, long Observed);
    private sealed record SustainedAssessment(CausalSatelliteAssessmentV1 Value, long Observed);
    private sealed record SustainedSatellite(SustainedNode Prediction, SustainedNode Layer, SustainedAssessment? Assessment,
        string? Status, string? Reason, long Observed);
    private sealed record SustainedFrame(CadenceArrival Arrival, RawIngressJournalEntry Entry, DateTimeOffset AvailableUtc,
        long RawPublished, SustainedNode Scene, SustainedDetection Detection, SustainedSatellite? Satellite);

    private void WriteSustainedEvidence(SustainedFrame[] frames, CadenceCentered window, IReadOnlyList<SustainedSample> samples,
        TimeSpan drain, CadenceBucket added, CadenceIo io, TimeSpan cpu, long allocated,
        SustainedMetrics metrics)
    {
        var terminal = new List<double>();
        var complete = new List<double>();
        var misses = 0;
        var incomplete = 0;
        for (var index = 0; index < frames.Length; index++)
        {
            var frame = frames[index];
            var start = frame.Arrival.Available;
            var timing = frame.Arrival.Timing;
            var next = index + 1 < frames.Length ? ElapsedMilliseconds(start, frames[index + 1].Arrival.Available) : (double?)null;
            var satellite = frame.Satellite;
            var observed = Math.Max(Math.Max(frame.RawPublished, frame.Scene.Observed), frame.Detection.Observed);
            if (satellite is not null) observed = Math.Max(observed, satellite.Observed);
            var elapsed = ElapsedMilliseconds(start, observed);
            var causal = frame.Detection.Receipt;
            var success = causal.CausalSucceeded == true && frame.Scene.Node.Status == DurableProcessingNodeStatus.Completed &&
                (satellite is null || satellite.Status == "Complete" && satellite.Layer.Node.Status == DurableProcessingNodeStatus.Completed &&
                    (causal.CandidateCount == 0 || satellite.Assessment?.Value.Reason == CausalSatelliteReason.Compared));
            var scored = index >= SustainedWarmupCount && next.HasValue;
            if (scored)
            {
                terminal.Add(elapsed);
                if (success) complete.Add(elapsed);
                else incomplete++;
                if (!success || elapsed >= next || elapsed >= CadenceInterval.TotalMilliseconds) misses++;
            }
            var put = metrics.FindRawPut(frame.Entry.PayloadSha256);
            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"sustained frame={frame.Arrival.Ordinal} capture={frame.Entry.CaptureId:N} sha256={frame.Entry.PayloadSha256} " +
                $"exposure_start_utc={timing.ExposureStartedUtc:O} shutter_ms={(timing.ExposureEndedUtc - timing.ExposureStartedUtc).TotalMilliseconds:F1} " +
                $"readout_ms={(timing.ReadoutCompletedUtc - timing.ExposureEndedUtc).TotalMilliseconds:F1} next_ms={next:F1} " +
                $"admission_ms={(frame.Entry.DurableIngressUtc - frame.AvailableUtc).TotalMilliseconds:F1} raw_put_start_ms={(put is null ? null : (double?)ElapsedMilliseconds(start, put.Value.Started)):F1} " +
                $"raw_put_ms={(put is null ? null : (double?)ElapsedMilliseconds(put.Value.Started, put.Value.Ended)):F1} " +
                $"raw_ms={ElapsedMilliseconds(start, frame.RawPublished):F1} scene_start_ms={(frame.Scene.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds:F1} " +
                $"scene_run_ms={frame.Scene.Node.Duration?.TotalMilliseconds:F1} scene_ms={ElapsedMilliseconds(start, frame.Scene.Observed):F1} " +
                $"detector_ms={ElapsedMilliseconds(start, frame.Detection.Observed):F1} candidates={causal.CandidateCount} " +
                $"prediction_start_ms={(satellite?.Prediction.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds:F1} " +
                $"prediction_run_ms={satellite?.Prediction.Node.Duration?.TotalMilliseconds:F1} prediction_ms={(satellite is null ? null : (double?)ElapsedMilliseconds(start, satellite.Prediction.Observed)):F1} " +
                $"layer_ms={(satellite is null ? null : (double?)ElapsedMilliseconds(start, satellite.Layer.Observed)):F1} " +
                $"association_ms={(satellite?.Assessment is { } assessment ? (double?)ElapsedMilliseconds(start, assessment.Observed) : null):F1} " +
                $"prediction={satellite?.Status}/{satellite?.Reason} association={satellite?.Assessment?.Value.Reason} " +
                $"terminal_ms={elapsed:F1} complete={success} scored={scored}"));
        }
        var first = samples[0];
        var last = samples[^1];
        var peak = samples.MaxBy(static sample => sample.Queues.WorkingSet)!;
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained scored={terminal.Count} misses={misses} incomplete={incomplete} terminal_ms_p50_p95_max={SustainedPercentiles(terminal)} " +
            $"complete_ms_p50_p95_max={SustainedPercentiles(complete)} arrivals_per_second={(frames.Length - 1) / Stopwatch.GetElapsedTime(frames[0].Arrival.Available, frames[^1].Arrival.Available).TotalSeconds:F4} " +
            $"drain_ms={drain.TotalMilliseconds:F1} drain_target_met={drain <= SustainedDrainBudget} cpu_ms={cpu.TotalMilliseconds:F1} " +
            $"allocated_bytes={allocated} rss_start_peak_end_bytes={first.Queues.WorkingSet}/{peak.Queues.WorkingSet}/{last.Queues.WorkingSet} " +
            $"rss_growth_target_met={peak.Queues.WorkingSet - first.Queues.WorkingSet <= WorkingSetGrowthTarget} " +
            $"raw_peak={samples.Max(static s => s.Queues.RawCount)}/{samples.Max(static s => s.Queues.RawBytes)} " +
            $"lane_peak={samples.Max(static s => s.Queues.LaneCount)}/{samples.Max(static s => s.Queues.LaneBytes)} " +
            $"transient_peak={samples.Max(static s => s.Queues.TransientCount)}/{samples.Max(static s => s.Queues.CandidateCount)} " +
            $"retained_candidates_end={last.Queues.CandidateCount} silo_peak={samples.Max(static s => s.Queues.SiloGroups)}/{samples.Max(static s => s.Queues.SpoolBytes)} " +
            $"oldest_ms={samples.Max(static s => s.Queues.Oldest).TotalMilliseconds:F1} new_versions={added.Versions} " +
            $"new_bytes={added.Bytes} exact_read_seam_gets={io.Reads} heads={io.Heads}"));
        for (var ordinal = 1; ordinal <= frames.Length; ordinal += 5)
        {
            var timestamp = frames[ordinal - 1].Arrival.Available;
            var sample = samples.Last(s => s.Queues.Timestamp <= timestamp);
            WriteSustainedMemory(ordinal.ToString(CultureInfo.InvariantCulture), sample);
        }
        WriteSustainedMemory("peak", peak);
        WriteSustainedMemory("end", last);
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained centered_kind={window.Kind} contributors={window.Contributors.Length} later_slot={window.LaterSlotState} " +
            $"arrival_to_closure_ms={window.ArrivedToClosure?.TotalMilliseconds:F1} closure_to_base_ms={window.ClosureToBase.TotalMilliseconds:F1} " +
            $"closure_to_reference_layer_ms={window.Layers.SingleOrDefault()?.ClosureToDrawable.TotalMilliseconds:F1}"));
        foreach (var (operation, durations) in metrics.Durations.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            TestContext.WriteLine(FormattableString.Invariant(
                $"sustained metric={operation} count={durations.Count} total_ms={durations.Sum():F1} ms_p50_p95_max={SustainedPercentiles(durations)}"));
    }

    private void WriteSustainedMemory(string point, SustainedSample sample) =>
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sustained memory_at={point} rss_bytes={sample.Queues.WorkingSet} heap_bytes={sample.Heap} gc_committed_bytes={sample.GcCommitted} " +
            $"loh_bytes={sample.Loh} loh_fragmented_bytes={sample.LohFragmented} gen2={sample.Gen2} active_raw={sample.Queues.RawCount} " +
            $"active_lane={sample.Queues.LaneCount} active_transient={sample.Queues.TransientCount}"));

    private static double ElapsedMilliseconds(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    private static string SustainedPercentiles(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return "-";
        double At(double fraction) => sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
        return FormattableString.Invariant($"{At(.50):F1}/{At(.95):F1}/{sorted[^1]:F1}");
    }

    private sealed class SustainedMetrics : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ActivityListener http;
        private readonly ConcurrentDictionary<string, (long Started, long Ended)> rawPuts = new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<string, ConcurrentQueue<double>> Durations { get; } = new(StringComparer.Ordinal);

        public SustainedMetrics(Uri endpoint, string bucket)
        {
            // The installed store's decorator sees catalog reads, while the writer uses its own adapter.
            // Observe the actual HTTP operations for this bucket without changing either adapter.
            var bucketPrefix = "/" + bucket + "/";
            var rawPrefix = bucketPrefix + "p/full/";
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
                    if (method == "PUT" && request.AbsolutePath.StartsWith(rawPrefix, StringComparison.Ordinal) &&
                        activity.GetTagItem("http.response.status_code") is int status && status is >= 200 and < 300)
                    {
                        var key = request.AbsolutePath;
                        rawPuts.TryAdd(key[(key.LastIndexOf('/') + 1)..], (started, ended));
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

        public (long Started, long Ended)? FindRawPut(string sha256) => rawPuts.TryGetValue(sha256, out var put) ? put : null;

        public void Dispose()
        {
            http.Dispose();
            listener.Dispose();
        }
    }
}
