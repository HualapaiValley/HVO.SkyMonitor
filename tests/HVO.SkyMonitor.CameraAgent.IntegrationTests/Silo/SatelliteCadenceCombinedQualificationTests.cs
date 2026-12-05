using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Fetch;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Configuration;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo.CombinedCadenceQualificationSupport;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

[TestClass]
[TestCategory("Manual")]
[TestProperty("Area", "Silo")]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class SatelliteCadenceCombinedQualificationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task CombinedW1Baseline() => RunCombinedArmAsync(color: false, satellites: false);

    [TestMethod]
    public Task CombinedW1Satellite() => RunCombinedArmAsync(color: false, satellites: true);

    [TestMethod]
    public Task CombinedW2Baseline() => RunCombinedArmAsync(color: true, satellites: false);

    [TestMethod]
    public Task CombinedW2Satellite() => RunCombinedArmAsync(color: true, satellites: true);

    private async Task RunCombinedArmAsync(bool color, bool satellites)
    {
        if (Environment.GetEnvironmentVariable(AssemblyHooks.CombinedCadenceOptIn) != "1")
            Assert.Inconclusive($"Set {AssemblyHooks.CombinedCadenceOptIn}=1 to run the combined installed qualification.");
        Assert.IsFalse(AssemblyHooks.HasSharedFixture, "Each combined arm requires a dedicated test process.");

        var armName = $"{(color ? "w2" : "w1")}-{(satellites ? "satellite" : "baseline")}";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;

        var catalog = await LoadCatalogAsync(token).ConfigureAwait(false);
        var rig = await LoadRigAsync(color, token).ConfigureAwait(false);
        var (scenario, totalKeyframes, injectedSources) = await BuildOpticalScenarioAsync(catalog, rig, color, token).ConfigureAwait(false);
        var configuration = await BuildConfigurationAsync(color, satellites, scenario, catalog.ConfiguredObjects, token).ConfigureAwait(false);
        var geometry = CreateGeometry(rig, color);

        var access = SiloStockStoreTests.RandomHex(12);
        var secret = SiloStockStoreTests.RandomHex(24);
        var stock = SiloStockStoreTests.BuildStockContainer(access, secret, "on");
        await using var stockLease = stock.ConfigureAwait(false);
        await stock.StartAsync(token).ConfigureAwait(false);
        var endpoint = SiloStockStoreTests.Endpoint(stock);
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, access, secret);
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"),
            CameraAgentSiloBinding.StoreIdFor(instance), CameraAgentSiloBinding.BucketFor(instance));
        await SiloStockStoreTests.CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writer = await SiloStockStoreTests.CreateWriterAsync(stock, binding, token).ConfigureAwait(false);
        await SiloStockStoreTests.InstallBindingAsync(admin, binding, writer.Access, token).ConfigureAwait(false);

        var pause = Guid.NewGuid();
        var lifecycleToken = SiloStockStoreTests.RandomHex(24);
        var settings = SiloStockStoreTests.InstalledSettings(binding, endpoint, writer, pause, lifecycleToken);
        settings["CameraAgent:Observatory:LatitudeDegrees"] = Site.LatitudeDegrees.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:Observatory:LongitudeDegrees"] = Site.LongitudeDegrees.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:Observatory:ElevationMeters"] = Site.ElevationMeters.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:TransientDetection:Mode"] = "Edge";
        settings["CameraAgent:TimeSync:Enabled"] = "false";
        settings["CameraAgent:TransientDetection:WorkerPollIntervalMilliseconds"] = "100";
        settings["CameraAgent:TransientDetection:ExposureIntegratedStarMask"] = "true";
        settings["CameraAgent:TransientDetection:StarMaximumMagnitude"] = "-30";
        settings["CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled"] = satellites.ToString(CultureInfo.InvariantCulture);
        settings["CameraAgent:OrbitalElements:Enabled"] = "true";
        settings["CameraAgent:OrbitalElements:RequestTimeoutSeconds"] = "30";
        settings[CameraAgentSatellitePlanningOptions.SectionName + ":Enabled"] = "true";
        settings["CameraAgent:SpaceWeather:Enabled"] = "true";

        var root = Directory.CreateTempSubdirectory("silo-combined-").FullName;
        var priorKeys = Environment.GetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable);
        var priorLocal = Environment.GetEnvironmentVariable(DeploymentLocalSettings.PathVariable);
        var evidenceBase = Environment.GetEnvironmentVariable("HVO_1395_COMBINED_EVIDENCE_ROOT");
        string? evidenceDir = string.IsNullOrWhiteSpace(evidenceBase)
            ? null
            : Directory.CreateDirectory(Path.Combine(Path.GetFullPath(evidenceBase), $"{armName}-{Guid.NewGuid():N}")).FullName;

        try
        {
            using var fixture = new CameraAgentIntegrationFixture();
            var journalPath = Path.Combine(root, "journal", "raw-ingress.db");
            var journal = new SqliteRawCaptureJournal(journalPath, 5, usesSilo: true);
            var keys = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
            foreach (var (key, value) in settings)
                await File.WriteAllTextAsync(Path.Combine(keys, key.Replace(":", "__", StringComparison.Ordinal)), value, token).ConfigureAwait(false);
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, keys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, Path.Combine(root, DeploymentLocalSettings.FileName));

            var clock = new CombinedClock();
            var arrivals = new SiloStockStoreTests.SustainedArrivals();
            var exposureOrdinals = new ConcurrentDictionary<long, int>();
            int? OrdinalForExposure(DateTimeOffset startUtc)
            {
                foreach (var pair in exposureOrdinals)
                {
                    if (Math.Abs(startUtc.UtcTicks - pair.Key) < TimeSpan.FromMilliseconds(5).Ticks)
                        return pair.Value;
                }
                return null;
            }

            var inExternalCaller = new AsyncLocal<bool>();
            var inRegistrationSource = new AsyncLocal<bool>();
            var centeredStages = new SiloStockStoreTests.CadenceCenteredStageTracker(journalPath, token);
            using var refreshHandler = new GatedOrbitalRefreshHandler(HttpStatusCode.TooManyRequests);
            using var weatherHandler = new OfflineSpaceWeatherHandler();
            SiloStockStoreTests.CadenceStore? observedStore = null;
            ProjectionContext currentProjection = geometry.Projection;
            CombinedCausalReader? causalReader = null;

            await fixture.InitializeAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<Func<ISiloObjectStore, ISiloObjectStore>>(store => observedStore = new SiloStockStoreTests.CadenceStore(store));
                services.AddSingleton<ICameraModuleFactory>(provider => new CombinedCameraFactory(
                    provider.GetRequiredService<CameraModuleFactory>(), arrivals));
                services.AddSingleton<ICameraAgentOrbitalTimeSource>(new CombinedOrbitalTimeSource(catalog.Time, OrdinalForExposure));
                services.AddSingleton<IOrbitalSnapshotReader>(provider => new CombinedSnapshotReader(
                    provider.GetRequiredService<OrbitalSnapshotReader>(), catalog.Stale.Manifest.ManifestSha256, journalPath, inExternalCaller));
                services.AddSingleton<ICameraAgentRetainedAstrometryService>(new CombinedAstrometryService(journal, () => currentProjection));
                services.AddSingleton<RetainedCausalSatelliteInputReader>();
                services.AddSingleton(provider => causalReader = new CombinedCausalReader(
                    provider.GetRequiredService<RetainedCausalSatelliteInputReader>(), OrdinalForExposure));
                services.AddSingleton<ICausalSatelliteInputReader>(provider => provider.GetRequiredService<CombinedCausalReader>());
                services.AddSingleton<CenteredWindowRuntimeJournal>();
                services.AddSingleton<ICenteredWindowJournal>(provider => new ObservingCenteredWindowJournal(
                    provider.GetRequiredService<CenteredWindowRuntimeJournal>(), centeredStages));
                services.AddSingleton<CenteredWindowRetainedRegistrationSource>();
                services.AddSingleton<ICenteredWindowRegistrationSource>(provider => new ObservingCenteredRegistrationSource(
                    provider.GetRequiredService<CenteredWindowRetainedRegistrationSource>(), centeredStages, inRegistrationSource));
                services.AddSingleton<IExposureProductReader>(provider => new ObservingExposureProductReader(
                    provider.GetRequiredService<CenteredExposureProductReader>(), centeredStages, inRegistrationSource));
                services.AddSingleton<CenteredViewProducer>();
                services.AddSingleton<ICenteredViewProducer>(provider => new ObservingCenteredViewProducer(
                    provider.GetRequiredService<CenteredViewProducer>(), centeredStages));
                services.AddHttpClient(CelesTrakGpSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => refreshHandler);
                services.AddHttpClient(SwpcSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => weatherHandler);
            }, settings, root, _ => configuration).ConfigureAwait(false);

            using var scope = fixture.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var centeredViews = services.GetRequiredService<SqliteCenteredViews>();
            centeredViews.BeforeResolveMissingCenterWriteForTest = _ =>
            {
                centeredStages.OnBeforeResolveMissingCenterWrite();
                return null;
            };
            var loadedConfig = await services.GetRequiredService<ICameraAgentConfigurationLoader>().LoadAsync(token).ConfigureAwait(false);
            services.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateGraph(loadedConfig).DisposeSteps();
            currentProjection = RigProjectionContextFactory.Create(loadedConfig.Rig);

            // Install stale snapshot first, then full 16,754-object active snapshot so both are retained in SQLite,
            // spaced past the 2-hour CelesTrak attempt floor so live refresh contention can enter at Epoch.
            var orbitalStore = services.GetRequiredService<IOrbitalElementsStore>();
            await orbitalStore.InitializeAsync(token).ConfigureAwait(false);
            await clock.AtFixtureTimeAsync(Epoch.AddHours(-6), async () =>
            {
                var staleAttempt = await orbitalStore.TryBeginAttemptAsync("combined-stale-seed", OrbitalAttemptTrigger.Manual, token).ConfigureAwait(false);
                Assert.AreEqual(OrbitalAdmissionStatus.Admitted, staleAttempt.Status);
                await orbitalStore.PublishAndActivateAsync(staleAttempt.AttemptId!, catalog.Stale, catalog.StaleCsv, token).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            await clock.AtFixtureTimeAsync(Epoch.AddHours(-3), async () =>
            {
                var activeAttempt = await orbitalStore.TryBeginAttemptAsync("combined-active-16754-seed", OrbitalAttemptTrigger.Manual, token).ConfigureAwait(false);
                Assert.AreEqual(OrbitalAdmissionStatus.Admitted, activeAttempt.Status);
                await orbitalStore.PublishAndActivateAsync(activeAttempt.AttemptId!, catalog.Active, catalog.ActiveCsv, token).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            Assert.IsTrue(await services.GetRequiredService<OrbitalSnapshotReader>().PrepareCurrentAsync(token).ConfigureAwait(false));

            // Seed a two-day-old interrupted auxiliary satellite directory for SiloRetentionWorker reclamation.
            var orphanDirectory = Path.Combine(root, "journal", "capture-satellites", new string('0', 64));
            Directory.CreateDirectory(orphanDirectory);
            await File.WriteAllTextAsync(Path.Combine(orphanDirectory, "interrupted.tmp"), "expired-combined-fixture", token).ConfigureAwait(false);
            Directory.SetLastWriteTimeUtc(orphanDirectory, Epoch.AddDays(-2).UtcDateTime);

            using var client = fixture.CreateCameraAgentClient();
            client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", lifecycleToken);
            await SiloStockStoreTests.WaitCadenceAsync(async ct =>
            {
                using var result = await client.GetAsync(SiloStockStoreTests.VerifyInstallationRoute, ct).ConfigureAwait(false);
                if (result.StatusCode == HttpStatusCode.ServiceUnavailable) return null;
                result.EnsureSuccessStatusCode();
                return result.StatusCode.ToString();
            }, token).ConfigureAwait(false);

            var transientWork = services.GetRequiredService<SqliteTransientRuntimeStore>();
            await transientWork.InitializeAsync(token).ConfigureAwait(false);
            if (satellites)
                await services.GetRequiredService<CausalSatelliteJournal>().InitializeAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(observedStore);
            Assert.IsNotNull(causalReader);

            var shortReader = new SiloStockStoreTests.CadenceReadback(services, journal, root, binding.StoreId, satellites: false);
            var observer = new CombinedObserver(services, journal, observedStore, satellites, exposureOrdinals);
            var bucketAtStart = await SiloStockStoreTests.ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
            using var metrics = new SiloStockStoreTests.SustainedMetrics(endpoint, binding.Bucket);
            using var process = Process.GetCurrentProcess();
            var initialSample = await SiloStockStoreTests.WaitCadenceAsync(ct => observer.SampleAsync(process, ct), token).ConfigureAwait(false);
            Assert.AreEqual(0L, initialSample.Queues.ActiveCount);
            Assert.AreEqual(0L, initialSample.PendingSatellite);

            var configurationSha = PayloadChecksum.ComputeSha256(Encoding.UTF8.GetBytes(configuration));
            var scenarioSha = CaptureContractJson.ComputeCanonicalJsonSha256(scenario);
            var storeAtStart = observedStore.ReadTotals();
            var cpuAtStart = process.TotalProcessorTime;
            var userCpuAtStart = process.UserProcessorTime;
            var privilegedCpuAtStart = process.PrivilegedProcessorTime;
            var gcPauseAtStart = GC.GetTotalPauseDuration();
            var allocatedAtStart = GC.GetTotalAllocatedBytes(precise: true);
            var gc0AtStart = GC.CollectionCount(0);
            var gc1AtStart = GC.CollectionCount(1);
            var gc2AtStart = GC.CollectionCount(2);
            var testAssemblySha = HashFile(typeof(SatelliteCadenceCombinedQualificationTests).Assembly.Location);
            var productAssemblySha = HashFile(typeof(SqliteTransientCandidateJournal).Assembly.Location);
            var hardwareDescription = ReadHardwareDescription();

            string? manifestSha = null;
            if (evidenceDir is not null)
            {
                var manifest = new
                {
                    schema = "satellite-combined-installed-cadence-v2",
                    arm = armName,
                    workload = color ? "W2" : "W1",
                    satellites,
                    candidateCommit = Environment.GetEnvironmentVariable("HVO_1395_CANDIDATE") ?? "unspecified",
                    mergeBase = Environment.GetEnvironmentVariable("HVO_1395_BASELINE") ?? "unspecified",
                    hardware = hardwareDescription,
                    siloImage = SiloStockStoreTests.StockImage,
                    minioFsOsync = "on",
                    serverGc = GCSettings.IsServerGC,
                    sdk = "10.0.402",
                    runtime = RuntimeInformation.FrameworkDescription,
                    os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    processors = Environment.ProcessorCount,
                    availableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    assemblySha256 = testAssemblySha,
                    productAssemblySha256 = productAssemblySha,
                    configurationSha256 = configurationSha,
                    scenarioSha256 = scenarioSha,
                    scenarioKeyframes = totalKeyframes,
                    scenarioInjectedSources = injectedSources,
                    populationObjectCount = catalog.Active.ObjectIdentities.Count,
                    populationCsvSha256 = catalog.ActiveCsvSha256,
                    activeSnapshotManifestSha256 = catalog.Active.Manifest.ManifestSha256,
                    activeSnapshotPayloadSha256 = catalog.Active.Manifest.NormalizedPayloadSha256,
                    staleSnapshotManifestSha256 = catalog.Stale.Manifest.ManifestSha256,
                    earthOrientationSha256 = catalog.Time.EarthOrientationSha256,
                    leapSecondsSha256 = catalog.Time.LeapSecondsSha256,
                    configuredObjectCount = catalog.ConfiguredObjects.Length,
                    maxTracks = CaptureOrbitalPredictionInput.MaximumTracks,
                    maxCandidates = TransientCandidateExtractionProfiles.EdgeCrowdedV1.MaximumCandidates,
                    maxAssessmentBytes = CausalSatelliteAssociationJson.MaximumAssessmentBytes,
                    surveyBatchSize = SurveyBatchSize,
                    captureCount = CaptureCount,
                    warmupCount = WarmupCount,
                    scoredCount = ScoredCount,
                    cadenceSeconds = Cadence.TotalSeconds,
                    exposureSeconds = Exposure.TotalSeconds,
                    schedule = Schedule.Select(static (kind, idx) => new { ordinal = idx + 1, kind = kind.ToString() }).ToArray()
                };
                manifestSha = await WriteJsonAsync(Path.Combine(evidenceDir, "manifest.json"), manifest, token).ConfigureAwait(false);
            }

            TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"combined arm={armName} server_gc={GCSettings.IsServerGC} population={catalog.Active.ObjectIdentities.Count} " +
                $"configured_objects={catalog.ConfiguredObjects.Length} max_candidates={TransientCandidateExtractionProfiles.EdgeCrowdedV1.MaximumCandidates} " +
                $"config={configurationSha} scenario={scenarioSha} active_snapshot={catalog.Active.Manifest.ManifestSha256} stale_snapshot={catalog.Stale.Manifest.ManifestSha256}"));

            using var observe = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var centeredObservation = CancellationTokenSource.CreateLinkedTokenSource(observe.Token);
            var surveyQueue = Channel.CreateUnbounded<(int Ordinal, DateTimeOffset ExposureStartUtc)>(new UnboundedChannelOptions { SingleReader = true });
            var surveys = new ConcurrentDictionary<int, FullPopulationSurveySummary>();
            var contentionJobs = new ConcurrentQueue<ContentionJobRecord>();
            var runStartTimestamp = Stopwatch.GetTimestamp();

            var surveyWorker = satellites
                ? Task.Run(async () =>
                {
                    var snapshotReader = services.GetRequiredService<IOrbitalSnapshotReader>();
                    await foreach (var (ordinal, exposureStartUtc) in surveyQueue.Reader.ReadAllAsync(observe.Token).ConfigureAwait(false))
                    {
                        inExternalCaller.Value = true;
                        try
                        {
                            var activeRead = await snapshotReader.ReadCurrentAsync(observe.Token).ConfigureAwait(false);
                            Assert.IsNotNull(activeRead.Snapshot, "Active 16,754-object snapshot must be readable for survey.");
                            var interval = new OrbitalUtcInterval(exposureStartUtc, exposureStartUtc + Exposure);
                            var timing = new OrbitalTimingFacts(interval, OrbitalTimingBasis.Reported, null, OrbitalTimingBasis.Unknown,
                                "combined-survey", new("combined-survey", AstrometricClockSynchronization.Synchronized, .001, null));
                            surveys[ordinal] = await RunFullPopulationSurveyAsync(activeRead.Snapshot, catalog.Time, catalog.Model,
                                geometry, timing, observe.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            inExternalCaller.Value = false;
                        }
                    }
                }, observe.Token)
                : Task.CompletedTask;

            var frames = Enumerable.Range(1, CaptureCount).Select(ordinal =>
                observer.ObserveFrameAsync(arrivals, ordinal, satellites ? surveyQueue.Writer : null, observe.Token)).ToArray();
            var centered = observer.ObserveCenteredAsync(shortReader, arrivals, centeredStages, centeredObservation.Token);
            var samples = new List<CombinedSample> { initialSample };
            var sampling = observer.SampleUntilCancelledAsync(samples, observe.Token);
            var contention = RunContentionAsync(services, arrivals, clock, refreshHandler, weatherHandler,
                catalog, inExternalCaller, satellites, runStartTimestamp, contentionJobs, observe.Token);
            Task<TimeSpan>? drainTask = null;

            try
            {
                clock.Start();
                using var resumed = await client.PostAsJsonAsync(SiloStockStoreTests.LifecyclePrefix + "/first-resume",
                    new { FirstBootId = pause, ExpectedVersion = 1 }, token).ConfigureAwait(false);
                resumed.EnsureSuccessStatusCode();

                using var acquisition = CancellationTokenSource.CreateLinkedTokenSource(token);
                acquisition.CancelAfter(CaptureBudget);
                var captureEnd = await arrivals.WaitForCaptureEndAsync(
                    ct => shortReader.ReadAdmissionAsync(CaptureCount, ct), acquisition.Token).ConfigureAwait(false);
                var admissionState = services.GetRequiredService<CaptureAdmissionCoordinator>().Snapshot.State;
                await services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().StopAsync(token).ConfigureAwait(false);
                var last = arrivals.Finish();
                TestContext.WriteLine(FormattableString.Invariant($"combined capture_end={captureEnd} admission_state={admissionState}"));

                using var observationLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
                observationLimit.CancelAfter(ObservationLimit);
                await contention.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                drainTask = observer.ObserveDrainAsync(last?.Available ?? Stopwatch.GetTimestamp(), observe.Token);
                var drain = await drainTask.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                centeredObservation.CancelAfter(Cadence);
                var completed = await Task.WhenAll(frames).WaitAsync(observationLimit.Token).ConfigureAwait(false);
                surveyQueue.Writer.TryComplete();
                await surveyWorker.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                var window = await centered.WaitAsync(observationLimit.Token).ConfigureAwait(false);
                await observe.CancelAsync().ConfigureAwait(false);
                await sampling.ConfigureAwait(false);
                metrics.Dispose();

                var storeTotals = observedStore.ReadTotals() - storeAtStart;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedAtStart;
                var gc0 = GC.CollectionCount(0) - gc0AtStart;
                var gc1 = GC.CollectionCount(1) - gc1AtStart;
                var gc2 = GC.CollectionCount(2) - gc2AtStart;
                var cpu = process.TotalProcessorTime - cpuAtStart;
                var userCpu = process.UserProcessorTime - userCpuAtStart;
                var privilegedCpu = process.PrivilegedProcessorTime - privilegedCpuAtStart;
                var gcPause = GC.GetTotalPauseDuration() - gcPauseAtStart;
                var centeredWorkCounters = await ReadCenteredWorkCountersAsync(journalPath, token).ConfigureAwait(false);
                var added = await SiloStockStoreTests.ReadCadenceBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false) - bucketAtStart;
                var vmHwmBytes = ReadLinuxVmHwmBytes();

                Assert.IsLessThanOrEqualTo(DrainBudget, drain, "Installed work must drain within 60 s.");
                Assert.IsLessThanOrEqualTo(services.GetRequiredService<SiloInstalledSettings>().MaximumStagedBytes,
                    samples.Max(static s => s.Queues.SpoolBytes));
                Assert.IsFalse(Directory.Exists(orphanDirectory), "SiloRetentionWorker must reclaim the expired interrupted satellite work directory.");

                var verifiedRawCount = 0;
                foreach (var frame in completed.Where(static f => f.Raw is { Published: true }))
                {
                    await observer.VerifyRawAsync(frame.Entry!, color, root, token).ConfigureAwait(false);
                    verifiedRawCount++;
                }
                Assert.AreEqual(CaptureCount, verifiedRawCount, "Every capture must reopen from exact Silo versions with matching SHA-256.");

                if (window.Window is { } publishedWindow)
                {
                    foreach (var revision in publishedWindow.Revisions)
                        await shortReader.AssertCenteredExactAsync(revision, token).ConfigureAwait(false);
                }

                string? retainedRecheckId = null;
                int? retainedRecheckOrdinal = null;
                string? retainedRecheckSceneCase = null;
                if (satellites)
                {
                    var crowdedFrame = completed.FirstOrDefault(f => KindForOrdinal(f.Ordinal) == CombinedExposureKind.Crowded48 &&
                        f.Satellite?.Assessment?.Value.Reason == CausalSatelliteReason.Compared);
                    if (crowdedFrame is not null)
                    {
                        retainedRecheckOrdinal = crowdedFrame.Ordinal;
                        retainedRecheckSceneCase = KindForOrdinal(crowdedFrame.Ordinal).ToString();
                        retainedRecheckId = await RecheckRetainedAsync(services, transientWork, crowdedFrame.Entry!,
                            crowdedFrame.Satellite!.Assessment!.Value, token).ConfigureAwait(false);
                    }
                }

                var report = BuildReport(armName, color, satellites, manifestSha, completed, surveys, window, samples, drain,
                    added, storeTotals, cpu, userCpu, privilegedCpu, gcPause, allocated, allocatedAtStart, gc0, gc1, gc2, vmHwmBytes,
                    centeredWorkCounters, observer.QueueBusyReads, observer.RawBusyReads, verifiedRawCount,
                    causalReader.CancelledReadDuration, retainedRecheckId, retainedRecheckOrdinal, retainedRecheckSceneCase,
                    contentionJobs, metrics);
                LogReport(report);

                if (evidenceDir is not null)
                {
                    await WriteJsonAsync(Path.Combine(evidenceDir, "results.json"), report, token).ConfigureAwait(false);
                    await WriteChecksumsAsync(evidenceDir, token).ConfigureAwait(false);
                    TestContext.WriteLine($"combined evidence_dir={evidenceDir}");
                }

                if (satellites)
                {
                    Assert.IsGreaterThan(TimeSpan.FromSeconds(1.5), causalReader.CancelledReadDuration,
                        "The stalled causal read on ordinal 16 must observe production cancellation (~2 s).");
                    Assert.IsNotNull(retainedRecheckId, "Expected a Compared Crowded48 assessment for post-drain recheck.");
                    AssertDegradedAndCrowdedOutcomes(completed, surveys);
                }
            }
            finally
            {
                centeredViews.BeforeResolveMissingCenterWriteForTest = null;
                refreshHandler.Release();
                surveyQueue.Writer.TryComplete();
                await observe.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll([.. frames, centered, sampling, contention, surveyWorker]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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

    private static async Task RunContentionAsync(
        IServiceProvider services,
        SiloStockStoreTests.SustainedArrivals arrivals,
        CombinedClock clock,
        GatedOrbitalRefreshHandler refreshHandler,
        OfflineSpaceWeatherHandler weatherHandler,
        CombinedPopulationCatalog catalog,
        AsyncLocal<bool> inExternalCaller,
        bool satellites,
        long runStart,
        ConcurrentQueue<ContentionJobRecord> jobs,
        CancellationToken token)
    {
        var retentionWorker = services.GetRequiredService<SiloRetentionWorker>();
        var weatherRefresh = services.GetRequiredService<SpaceWeatherRefreshJob>();
        var weatherOps = services.GetRequiredService<SpaceWeatherOperations>();
        var orbitalRefresh = services.GetRequiredService<OrbitalElementsRefreshJob>();
        var planner = services.GetRequiredService<ICameraAgentSatellitePlanner>();
        var skyMap = services.GetRequiredService<ICameraAgentSkyMapProjection>();
        var orbitalStore = services.GetRequiredService<IOrbitalElementsStore>();
        var activeManifest = catalog.Active.Manifest.ManifestSha256;

        Task RecordJobAsync(string kind, Func<Task<string>> work) => Task.Run(async () =>
        {
            var start = Stopwatch.GetTimestamp();
            var outcome = await work().ConfigureAwait(false);
            var end = Stopwatch.GetTimestamp();
            jobs.Enqueue(new(kind,
                Stopwatch.GetElapsedTime(runStart, start).TotalMilliseconds,
                Stopwatch.GetElapsedTime(runStart, end).TotalMilliseconds,
                Stopwatch.GetElapsedTime(start, end).TotalMilliseconds,
                outcome));
        }, token);

        Task refreshTask = Task.CompletedTask;
        if (satellites)
        {
            refreshTask = RecordJobAsync("orbital-refresh-429", async () =>
            {
                var result = await orbitalRefresh.ExecuteAsync("combined-http-429", OrbitalAttemptTrigger.Scheduled,
                    clock.GetUtcNow(), token).ConfigureAwait(false);
                StringAssert.StartsWith(result.Detail, "orbital.provider-http-429", StringComparison.Ordinal);
                return result.Detail;
            });
            await refreshHandler.Entered.Task.WaitAsync(token).ConfigureAwait(false);
        }

        try
        {
            var running = new List<Task>();
            for (var ordinal = 1; ordinal < CaptureCount; ordinal++)
            {
                var arrival = await arrivals.ReadAsync(ordinal, token).ConfigureAwait(false);
                if (arrival is null) break;

                if (satellites && ordinal == 4)
                    refreshHandler.Release();

                if (ordinal % 3 == 0)
                {
                    running.Add(RecordJobAsync("silo-retention", async () =>
                    {
                        var status = await retentionWorker.RunAsync(token).ConfigureAwait(false);
                        Assert.IsFalse(status is "awaiting-storage" or "deletion-unsupported", status);
                        return status;
                    }));
                }

                running.Add(weatherHandler.RunStepAsync(ordinal, weatherRefresh, weatherOps, clock, RecordJobAsync, token));

                if (satellites && ordinal % 4 == 0)
                {
                    var searchOrdinal = ordinal;
                    running.Add(RecordJobAsync("satellite-planning", async () =>
                    {
                        inExternalCaller.Value = true;
                        try
                        {
                            var startUtc = Epoch.AddMinutes(2).AddSeconds(searchOrdinal);
                            var map = await skyMap.ProjectAsync(startUtc, token).ConfigureAwait(false);
                            var filter = string.Join(',', catalog.ConfiguredObjects.Take(6));
                            var response = await planner.SearchAsync(new CameraAgentSatellitePassSearchRequest(
                                startUtc, startUtc.AddHours(6), filter, 0d, map.Observer.CanonicalSha256, map.Geometry.RigProfileHashSha256), token).ConfigureAwait(false);
                            Assert.AreEqual(CameraAgentSatellitePlanningOutcome.Ready, response.Outcome, response.Message);
                            var pred = response.Value!.Prediction;
                            Assert.AreEqual(activeManifest, pred.SnapshotManifestSha256);
                            return FormattableString.Invariant($"{pred.Status}/{pred.Reason} objs={pred.EvaluatedObjects} evals={pred.PropagationEvaluations} passes={pred.ReturnedProducts}");
                        }
                        finally
                        {
                            inExternalCaller.Value = false;
                        }
                    }));
                }
            }

            await Task.WhenAll(running).ConfigureAwait(false);
            if (satellites)
            {
                refreshHandler.Release();
                await refreshTask.ConfigureAwait(false);
                var state = await orbitalStore.GetStateAsync(token).ConfigureAwait(false);
                Assert.AreEqual(activeManifest, state.CurrentManifestSha256, "HTTP 429 refresh must keep the active 16,754-object manifest intact.");
                Assert.AreEqual(429, state.Halt?.HttpStatusCode, "HTTP 429 refresh must record provider-wide halt state.");
            }
        }
        finally
        {
            refreshHandler.Release();
            try { await refreshTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static void AssertDegradedAndCrowdedOutcomes(CombinedFrame[] frames, ConcurrentDictionary<int, FullPopulationSurveySummary> surveys)
    {
        var crowdedWithManyCandidates = 0;
        var crowdedComparedAlternatives = 0;
        foreach (var frame in frames.Where(static f => IsScoredOrdinal(f.Ordinal)))
        {
            var kind = KindForOrdinal(frame.Ordinal);
            var sat = frame.Satellite;
            Assert.IsNotNull(sat, $"Ordinal {frame.Ordinal} ({kind}) must produce a satellite observation.");

            switch (kind)
            {
                case CombinedExposureKind.DegradedTimeDisabled:
                    Assert.AreEqual("Unavailable", sat.Status);
                    Assert.AreEqual("TimeInputsUnavailable:Disabled", sat.Reason);
                    Assert.AreEqual(0, sat.TrackCount);
                    Assert.AreEqual(CausalSatelliteReason.PredictionUnavailable, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.DegradedStaleSnapshot:
                    Assert.AreEqual("Unavailable", sat.Status);
                    Assert.AreEqual(0, sat.TrackCount);
                    Assert.AreNotEqual(CausalSatelliteReason.Compared, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.DegradedMissingSnapshot:
                    Assert.AreEqual("Unavailable", sat.Status);
                    Assert.AreEqual("NoActiveSnapshot", sat.Reason);
                    Assert.AreEqual(0, sat.TrackCount);
                    Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.DegradedPoorClock:
                    Assert.AreEqual(CausalSatelliteReason.ClockUnqualified, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.DegradedPoorGeometry:
                    Assert.AreEqual(CausalSatelliteReason.UnqualifiedAstrometry, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.DegradedCausalCancellation:
                    Assert.AreEqual(CausalSatelliteReason.Deadline, sat.Assessment?.Value.Reason);
                    break;
                case CombinedExposureKind.Crowded40:
                case CombinedExposureKind.Crowded48:
                    Assert.AreEqual("Complete", sat.Status, $"Crowded ordinal {frame.Ordinal} failed: {sat.Reason}");
                    Assert.IsGreaterThan(32, sat.TrackCount, $"Crowded ordinal {frame.Ordinal} should exceed old 32-track cap.");
                    Assert.AreEqual(CausalSatelliteReason.Compared, sat.Assessment?.Value.Reason);
                    var candCount = frame.Detection?.Receipt.CandidateCount ?? 0;
                    if (candCount > 32) crowdedWithManyCandidates++;
                    crowdedComparedAlternatives += sat.Assessment!.Value.Candidates.Sum(static c => c.Alternatives.Count);
                    Assert.IsTrue(surveys.TryGetValue(frame.Ordinal, out var crowdedSurvey));
                    Assert.AreEqual(PopulationCount, crowdedSurvey.Visited);
                    break;
                case CombinedExposureKind.MeteorCrossing:
                case CombinedExposureKind.Aircraft:
                    Assert.AreEqual("Complete", sat.Status);
                    Assert.AreEqual(CausalSatelliteReason.Compared, sat.Assessment?.Value.Reason);
                    Assert.IsTrue(sat.Assessment!.Value.Candidates.All(static c => c.Disposition != CausalSatelliteDisposition.LikelySatellite),
                        $"Confuser ordinal {frame.Ordinal} ({kind}) produced a false LikelySatellite disposition.");
                    break;
                case CombinedExposureKind.Empty:
                    Assert.AreEqual(0, frame.Detection?.Receipt.CandidateCount ?? -1, $"Empty control ordinal {frame.Ordinal} produced a false candidate.");
                    break;
                default:
                    Assert.AreEqual("Complete", sat.Status, $"Ordinal {frame.Ordinal} ({kind}) failed: {sat.Reason}");
                    Assert.IsTrue(surveys.TryGetValue(frame.Ordinal, out var activeSurvey));
                    Assert.AreEqual(PopulationCount, activeSurvey.Visited);
                    break;
            }
        }
        Assert.IsGreaterThan(0, crowdedWithManyCandidates, "At least one crowded exposure must extract >32 candidates under EdgeCrowdedV1.");
        Assert.IsGreaterThan(1000, crowdedComparedAlternatives, "Crowded exposures must produce >1,000 compared alternatives.");
    }

    private static async Task<string> RecheckRetainedAsync(IServiceProvider services, SqliteTransientRuntimeStore transientWork,
        RawIngressJournalEntry entry, CausalSatelliteAssessmentV1 original, CancellationToken token)
    {
        var loaded = await transientWork.LoadWindowAsync(entry.AgentId, entry.CaptureSequence, [0], token).ConfigureAwait(false);
        var frame = loaded[0];
        var allocations = await transientWork.ReadAllocationsAsync(frame.Runtime.RawCaptureRowId, token).ConfigureAwait(false);
        var extraction = allocations[0].CausalExtraction;
        Assert.IsNotNull(extraction);
        Assert.AreEqual(original.ExtractionIdentitySha256, extraction.ExtractionIdentitySha256);
        var layout = frame.Artifact.Layout!;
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
        var id = await SiloStockStoreTests.WaitCadenceAsync(async ct =>
        {
            try
            {
                return await reassessment.AppendAsync(input, retained.Prediction, retained.Solution, retained.Mapping, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (error.Message == "Causal satellite reassessment is at capacity.")
            {
                return null;
            }
        }, token).ConfigureAwait(false);
        var assessments = services.GetRequiredService<ICausalSatelliteAssessmentJournal>();
        var rechecked = await assessments.ReadAssessmentAsync(id, token).ConfigureAwait(false);
        Assert.IsNotNull(rechecked);
        Assert.AreEqual(CausalSatelliteReason.Compared, rechecked.Reason);
        Assert.AreEqual(original.Capture, rechecked.Capture);
        return id;
    }

    private static CombinedArmReport BuildReport(
        string armName,
        bool color,
        bool satellites,
        string? manifestSha,
        CombinedFrame[] frames,
        ConcurrentDictionary<int, FullPopulationSurveySummary> surveys,
        CombinedCentered centered,
        IReadOnlyList<CombinedSample> samples,
        TimeSpan drain,
        SiloStockStoreTests.CadenceBucket added,
        SiloStockStoreTests.CadenceIo io,
        TimeSpan cpu,
        TimeSpan userCpu,
        TimeSpan privilegedCpu,
        TimeSpan gcPause,
        long allocated,
        long allocatedAtStart,
        int gcGen0,
        int gcGen1,
        int gcGen2,
        long? vmHwmBytes,
        CenteredWorkCounters centeredWorkCounters,
        int queueBusyReads,
        int rawBusyReads,
        int verifiedRawCount,
        TimeSpan cancelledRead,
        string? retainedRecheckId,
        int? retainedRecheckOrdinal,
        string? retainedRecheckSceneCase,
        ConcurrentQueue<ContentionJobRecord> jobs,
        SiloStockStoreTests.SustainedMetrics metrics)
    {
        var rows = new List<CombinedFrameRow>(frames.Length);
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            var kind = KindForOrdinal(frame.Ordinal);
            var scored = IsScoredOrdinal(frame.Ordinal);
            var degradedExpected = satellites && IsDegraded(kind);
            if (frame.Arrival is not { } arrival)
            {
                rows.Add(new(frame.Ordinal, kind.ToString(), scored, degradedExpected, null, null, null, null, null, null,
                    null, null, null, null, null, null, null, null, null, null, null, null, 0, 0, null, null, null,
                    null, null, null, null, null, null, null, null, null, 0, 0, null, null, "missing-buffer", false, scored, satellites && scored));
                continue;
            }

            var start = arrival.Available;
            double? Elapsed(long? ts) => ts.HasValue ? Stopwatch.GetElapsedTime(start, ts.Value).TotalMilliseconds : null;
            var nextArrivalMs = Elapsed(frames.Skip(i + 1).FirstOrDefault(static f => f.Arrival is not null)?.Arrival?.Available);
            var sat = frame.Satellite;
            var requiresAssessment = satellites && frame.Detection is { Succeeded: true, Receipt.CandidateCount: > 0 };
            var terminalObserved = frame.Raw is not null && frame.Scene is not null && frame.Detection is not null &&
                (!satellites || sat is not null && (!requiresAssessment || sat.Assessment is not null));
            var installedTerminalMs = terminalObserved
                ? Elapsed(Math.Max(Math.Max(frame.Raw!.Observed, frame.Scene!.Observed),
                    Math.Max(frame.Detection!.Observed, sat?.ProductsRead ?? start)))
                : null;
            var complete = IsInstalledFrameComplete(
                terminalObserved,
                frame.Raw is { Published: true },
                frame.Scene?.Node.Status == DurableProcessingNodeStatus.Completed,
                frame.Detection?.Succeeded == true,
                satellites,
                sat?.Status,
                sat?.Layer.Node.Status == DurableProcessingNodeStatus.Completed,
                sat?.OverlayVerified == true,
                requiresAssessment,
                sat?.Assessment?.Value.Reason);

            surveys.TryGetValue(frame.Ordinal, out var survey);
            var surveyCompleteMs = survey is null ? (double?)null : Elapsed(survey.CompletedTimestamp);
            var surveyScore = EvaluateCombinedWithSurvey(
                satellites, scored, complete, installedTerminalMs, survey, surveyCompleteMs, nextArrivalMs);
            var missedInstalled = IsCausalMiss(scored, complete, installedTerminalMs, nextArrivalMs);
            var contentPut = frame.Entry is null ? null : metrics.FindContentAddressPut(frame.Entry.PayloadSha256);
            var rawManifestPut = frame.Entry is null ? null : metrics.FindRawManifestPut(frame.Entry);
            var outcome = complete ? "complete" : frame.Entry is null ? "missing-admission" : terminalObserved ? "incomplete" : "unsettled";

            rows.Add(new(
                frame.Ordinal,
                kind.ToString(),
                scored,
                degradedExpected,
                frame.Entry?.CaptureId.ToString("N"),
                frame.Entry?.PayloadSha256,
                arrival.Timing.ExposureStartedUtc.ToString("O", CultureInfo.InvariantCulture),
                (arrival.Timing.ExposureEndedUtc - arrival.Timing.ExposureStartedUtc).TotalMilliseconds,
                (arrival.Timing.ReadoutCompletedUtc - arrival.Timing.ExposureEndedUtc).TotalMilliseconds,
                nextArrivalMs,
                (frame.Entry?.DurableIngressUtc - frame.AvailableUtc)?.TotalMilliseconds,
                Elapsed(contentPut?.Started),
                contentPut?.Duration,
                Elapsed(rawManifestPut?.Started),
                rawManifestPut?.Status,
                Elapsed(frame.Raw?.Observed),
                (frame.Scene?.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds,
                frame.Scene?.Node.Duration?.TotalMilliseconds,
                Elapsed(frame.Scene?.Observed),
                Elapsed(frame.Detection?.Observed),
                frame.Detection?.Receipt.WorkState,
                frame.Detection?.Receipt.FrameState,
                frame.Detection?.Receipt.CandidateCount ?? 0,
                sat?.TrackCount ?? 0,
                (sat?.Prediction.Node.StartedUtc - frame.AvailableUtc)?.TotalMilliseconds,
                sat?.Prediction.Node.Duration?.TotalMilliseconds,
                Elapsed(sat?.Prediction.Observed),
                Elapsed(sat?.OverlayReadObserved),
                sat?.Status,
                sat?.Reason,
                survey is null ? null : Elapsed(survey.StartedTimestamp),
                survey?.DurationMs,
                surveyCompleteMs,
                survey?.Visited,
                survey?.PropagationEvaluations,
                survey?.VisibleTracks,
                sat?.Assessment?.Value.Candidates.Sum(static c => c.Alternatives.Count) ?? 0,
                sat?.AssessmentBytes ?? 0,
                Elapsed(sat?.Assessment?.Observed),
                sat?.Assessment?.Value.Reason.ToString(),
                outcome,
                complete,
                missedInstalled,
                surveyScore.MissedCombinedWithSurvey)
            {
                InstalledTerminalMs = installedTerminalMs,
                CombinedWithSurveyMs = surveyScore.CombinedWithSurveyMs,
                CompleteWithSurvey = surveyScore.CompleteWithSurvey,
                SurveyComplete = surveyScore.SurveyComplete,
                OverlayVerified = sat?.OverlayVerified,
                OverlayBytes = sat?.OverlayBytes,
                OverlayNodeCompletedMs = Elapsed(sat?.Layer.Observed),
                SatelliteDurableObservedMs = Elapsed(sat?.DurableObserved),
                SatelliteProductsReadMs = Elapsed(sat?.ProductsRead),
                FullSurveyIncompleteBatches = survey?.IncompleteBatches,
                FullSurveyIncompleteReasons = survey?.IncompleteBatchReasons
            });
        }

        var scoredRows = rows.Where(static r => r.Scored).ToArray();
        var healthyRows = scoredRows.Where(static r => !r.DegradedExpected).ToArray();
        var crowdedRows = scoredRows.Where(static r => r.SceneCase is nameof(CombinedExposureKind.Crowded40) or nameof(CombinedExposureKind.Crowded48)).ToArray();
        var degradedRows = scoredRows.Where(static r => r.DegradedExpected).ToArray();
        var returned = frames.Select(static f => f.Arrival).OfType<SiloStockStoreTests.CadenceArrival>().ToArray();
        var arrivalRate = returned.Length < 2 ? 0d : (returned.Length - 1) /
            Stopwatch.GetElapsedTime(returned[0].Available, returned[^1].Available).TotalSeconds;
        var first = samples[0];
        var last = samples[^1];
        var peakSample = samples.MaxBy(static s => s.Queues.WorkingSet)!;

        var telemetry = metrics.Durations
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair =>
            {
                var summary = SummarizeLatencies(pair.Value.Select(static v => (double?)v));
                return new TelemetrySummary(pair.Key, pair.Value.Count, pair.Value.Sum(), summary.P50Ms, summary.P95Ms, summary.MaxMs);
            })
            .ToArray();

        return new(
            armName,
            color ? "W2" : "W1",
            satellites,
            manifestSha,
            GCSettings.IsServerGC,
            scoredRows.Length,
            scoredRows.Count(static r => r.Complete),
            scoredRows.Count(static r => !r.Complete),
            scoredRows.Count(static r => r.MissedInstalled),
            scoredRows.Count(static r => r.CompleteWithSurvey),
            scoredRows.Count(static r => r.MissedCombinedWithSurvey),
            healthyRows.Length,
            healthyRows.Count(static r => r.Complete),
            healthyRows.Count(static r => r.MissedInstalled),
            healthyRows.Count(static r => r.CompleteWithSurvey),
            healthyRows.Count(static r => r.MissedCombinedWithSurvey),
            scoredRows.Count(static r => r.FullSurveyIncompleteBatches > 0),
            scoredRows.Select(static r => r.FullSurveyIncompleteBatches ?? 0).DefaultIfEmpty(0).Max(),
            degradedRows.Length,
            crowdedRows.Length,
            arrivalRate,
            SummarizeLatencies(scoredRows.Select(static r => r.NextArrivalMs)),
            SummarizeLatencies(scoredRows.Select(static r => r.ReadoutMs)),
            SummarizeLatencies(scoredRows.Select(static r => r.InstalledTerminalMs)),
            SummarizeLatencies(scoredRows.Where(static r => r.Complete).Select(static r => r.InstalledTerminalMs)),
            SummarizeLatencies(healthyRows.Select(static r => r.InstalledTerminalMs)),
            SummarizeLatencies(crowdedRows.Select(static r => r.InstalledTerminalMs)),
            SummarizeLatencies(scoredRows.Select(static r => r.CombinedWithSurveyMs)),
            SummarizeLatencies(healthyRows.Select(static r => r.CombinedWithSurveyMs)),
            SummarizeLatencies(crowdedRows.Select(static r => r.CombinedWithSurveyMs)),
            SummarizeLatencies(degradedRows.Select(static r => r.InstalledTerminalMs)),
            new StageBreakdown(
                SummarizeLatencies(scoredRows.Select(static r => r.AdmissionMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.DurableSiloRawMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.ProjectedSceneMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.RawPixelExtractionMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.OrbitalPredictionRunMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.OrbitalPredictionMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.FullSurveyDurationMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.PublicationLayerMs)),
                SummarizeLatencies(scoredRows.Select(static r => r.CausalAssociationMs))),
            new CenteredSummary(
                centered.Outcome,
                centered.Window?.Kind.ToString(),
                centered.Window?.Contributors.Length ?? 0,
                centered.Window?.LaterSlotState?.ToString(),
                centered.Window?.ArrivedToClosure?.TotalMilliseconds,
                centered.Window?.ClosureToSettled.TotalMilliseconds,
                centered.Window?.SettledToBase.TotalMilliseconds,
                centered.Window?.ClosureToBase.TotalMilliseconds,
                centered.Window is { ArrivedToClosure: { } arrToClose }
                    ? arrToClose.TotalMilliseconds + centered.Window.ClosureToBase.TotalMilliseconds
                    : null,
                centered.Window?.Layers.SingleOrDefault()?.ClosureToDrawable.TotalMilliseconds,
                centered.Window is { } cw && cw.Layers.SingleOrDefault() is { } layer
                    ? layer.ClosureToDrawable.TotalMilliseconds - cw.ClosureToBase.TotalMilliseconds
                    : null)
            {
                ClosureToRegistrationPickupMs = centered.Window?.Stages?.ClosureToRegistrationPickupMs,
                RegistrationWorkMs = centered.Window?.Stages?.RegistrationWorkMs,
                SettledJournalToObserverMs = centered.Window?.Stages?.SettledJournalToObserverMs,
                SettledJournalToBaseMs = centered.Window?.Stages?.SettledJournalToBaseMs,
                SettledToBasePublishStartMs = centered.Window?.Stages?.SettledToBasePublishStartMs,
                BasePublishWorkMs = centered.Window?.Stages?.BasePublishWorkMs,
                DurableBaseToObserverMs = centered.Window?.Stages?.DurableBaseToObserverMs,
                ObserverPollWaitMs = centered.Window?.Stages?.ObserverPollWaitMs,
                ObserverSiloReopenMs = centered.Window?.Stages?.ObserverSiloReopenMs,
                SingleBaseAlreadyExistedAtSettled = centered.Window?.Stages?.SingleBaseAlreadyExistedAtSettled,
                SingleBaseRegisteredBeforeSettledMs = centered.Window?.Stages?.SingleBaseRegisteredBeforeSettledMs
            },
            new ResourceSummary(
                drain.TotalMilliseconds,
                drain <= DrainBudget,
                cpu.TotalMilliseconds,
                allocated,
                gcGen0,
                gcGen1,
                gcGen2,
                first.Queues.WorkingSet,
                peakSample.Queues.WorkingSet,
                last.Queues.WorkingSet,
                vmHwmBytes,
                samples.Max(static s => s.Queues.RawCount),
                samples.Max(static s => s.Queues.RawBytes),
                samples.Max(static s => s.Queues.LaneCount),
                samples.Max(static s => s.Queues.LaneBytes),
                samples.Max(static s => s.Queues.TransientCount),
                last.Queues.CandidateCount,
                samples.Max(static s => s.PendingSatellite),
                samples.Max(static s => s.Queues.SiloGroups),
                samples.Max(static s => s.Queues.SpoolBytes),
                samples.Max(static s => s.Queues.Oldest).TotalMilliseconds,
                added.Versions,
                added.Bytes,
                io.Reads,
                io.Heads,
                verifiedRawCount,
                queueBusyReads,
                rawBusyReads,
                cancelledRead.TotalMilliseconds,
                retainedRecheckId,
                retainedRecheckOrdinal,
                retainedRecheckSceneCase)
            {
                UserCpuMs = userCpu.TotalMilliseconds,
                PrivilegedCpuMs = privilegedCpu.TotalMilliseconds,
                GcTotalPauseMs = gcPause.TotalMilliseconds,
                AllocatedAtStartBytes = allocatedAtStart,
                TotalExtractedCandidates = rows.Sum(static r => r.ExtractedCandidates),
                TotalCompletedSurveys = surveys.Count,
                CenteredWindowsClosed = centeredWorkCounters.Closed,
                CenteredWindowsTerminal = centeredWorkCounters.Terminal,
                CenteredWindowsRegistered = centeredWorkCounters.Registered,
                CenteredViewBases = centeredWorkCounters.Bases,
                CenteredViewRevisions = centeredWorkCounters.Revisions,
                SiloPublishCount = metrics.Durations.TryGetValue("camera_agent.workload.duration/silo_publish/success", out var pub) ? pub.Count : 0,
                SiloHttpGetCount = metrics.Durations.TryGetValue("silo_http/GET", out var gets) ? gets.Count : 0,
                SiloHttpPutCount = metrics.Durations.TryGetValue("silo_http/PUT", out var puts) ? puts.Count : 0,
                SiloHttpHeadCount = metrics.Durations.TryGetValue("silo_http/HEAD", out var heads) ? heads.Count : 0,
                TransientWorkerCandidateBatches = metrics.Durations.TryGetValue("hvo.transient.worker.duration/causal/candidate", out var batches) ? batches.Count : 0
            },
            jobs.OrderBy(static j => j.StartOffsetMs).ToArray(),
            telemetry,
            rows);
    }

    private void LogReport(CombinedArmReport report)
    {
        static string Fmt(LatencySummary l) => l.Count == 0
            ? "-"
            : FormattableString.Invariant($"{l.P50Ms:F1}/{(l.P95Ms.HasValue ? l.P95Ms.Value.ToString("F1", CultureInfo.InvariantCulture) : "-")}/{l.MaxMs:F1} (n={l.Count})");

        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"combined_summary arm={report.Arm} scored={report.ScoredCount} complete_installed={report.CompleteCount} " +
            $"misses_installed={report.MissesInstalled} complete_with_survey={report.CompleteWithSurveyCount} misses_with_survey={report.MissesCombinedWithSurvey} " +
            $"healthy_installed={report.HealthyCompleteCount}/{report.HealthyCount} healthy_misses_installed={report.HealthyMissesInstalled} " +
            $"healthy_with_survey={report.HealthyCompleteWithSurveyCount}/{report.HealthyCount} healthy_misses_with_survey={report.HealthyMissesCombinedWithSurvey} " +
            $"survey_incomplete_scored={report.FullSurveyIncompleteScoredFrames} (max_batches={report.FullSurveyMaxIncompleteBatches}) " +
            $"arrival_fps={report.ArrivalRateFps:F4} installed_terminal_ms={Fmt(report.InstalledTerminalMs)} crowded_installed_ms={Fmt(report.CrowdedInstalledMs)} " +
            $"combined_survey_ms={Fmt(report.CombinedWithSurveyMs)} crowded_survey_ms={Fmt(report.CrowdedCombinedMs)} degraded_ms={Fmt(report.DegradedTerminalMs)}"));
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"combined_stages arm={report.Arm} admission={Fmt(report.Stages.AdmissionMs)} raw={Fmt(report.Stages.DurableSiloRawMs)} " +
            $"scene={Fmt(report.Stages.ProjectedSceneMs)} extraction={Fmt(report.Stages.RawPixelExtractionMs)} " +
            $"pred_run={Fmt(report.Stages.OrbitalPredictionRunMs)} pred_obs={Fmt(report.Stages.OrbitalPredictionMs)} " +
            $"survey_run={Fmt(report.Stages.FullSurveyDurationMs)} layer_readback={Fmt(report.Stages.PublicationLayerMs)} assoc={Fmt(report.Stages.CausalAssociationMs)}"));
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"combined_resources arm={report.Arm} drain_ms={report.Resources.DrainMs:F1} cpu_ms={report.Resources.CpuMs:F1} " +
            $"alloc_bytes={report.Resources.AllocatedBytes} gc={report.Resources.GcGen0Collections}/{report.Resources.GcGen1Collections}/{report.Resources.GcGen2Collections} " +
            $"rss_peak_bytes={report.Resources.RssPeakSampledBytes} os_hwm_bytes={report.Resources.OsVmHwmBytes} " +
            $"raw_verified={report.Resources.ExactRawVerified}/{CaptureCount} new_versions={report.Resources.NewObjectVersions} new_bytes={report.Resources.NewObjectBytes} " +
            $"gets={report.Resources.ExactReadSeamGets} heads={report.Resources.ExactReadSeamHeads} busy={report.Resources.QueueBusyReads}/{report.Resources.RawBusyReads} " +
            $"cancelled_read_ms={report.Resources.CancelledReadMs:F1} recheck={report.Resources.RetainedRecheckOrdinal}/{report.Resources.RetainedRecheckSceneCase} " +
            $"centered={report.Centered.Outcome}/{report.Centered.Kind}/contrib={report.Centered.Contributors}/base={report.Centered.ClosureToBaseMs:F1}/" +
            $"pickup={report.Centered.SettledToBasePublishStartMs:F1}/work={report.Centered.BasePublishWorkMs:F1}/obs={report.Centered.DurableBaseToObserverMs:F1}/layer={report.Centered.ClosureToReferenceLayerMs:F1}"));
    }

    private sealed class CombinedObserver(
        IServiceProvider services,
        SqliteRawCaptureJournal journal,
        SiloStockStoreTests.CadenceStore store,
        bool satellites,
        ConcurrentDictionary<long, int> exposureOrdinals)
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
                await Task.Delay(TimeSpan.FromMilliseconds(75), token).ConfigureAwait(false);
            }
        }

        public async Task<CombinedFrame> ObserveFrameAsync(
            SiloStockStoreTests.SustainedArrivals arrivals,
            int ordinal,
            ChannelWriter<(int Ordinal, DateTimeOffset ExposureStartUtc)>? surveyWriter,
            CancellationToken token)
        {
            var arrival = await arrivals.ReadAsync(ordinal, token).ConfigureAwait(false);
            if (arrival is null)
                return new(ordinal, null, null, null, null, null, null, null);

            exposureOrdinals[arrival.Timing.ExposureStartedUtc.UtcTicks] = ordinal;
            var kind = KindForOrdinal(ordinal);
            if (surveyWriter is not null && kind is not (CombinedExposureKind.DegradedTimeDisabled
                or CombinedExposureKind.DegradedStaleSnapshot or CombinedExposureKind.DegradedMissingSnapshot
                or CombinedExposureKind.Sentinel))
            {
                surveyWriter.TryWrite((ordinal, arrival.Timing.ExposureStartedUtc));
            }

            var availableUtc = clock.GetUtcNow() - Stopwatch.GetElapsedTime(arrival.Available);
            var entry = await ObserveUntilDrainedAsync(async ct => (await journal.ReadAllAsync(ct).ConfigureAwait(false))
                .SingleOrDefault(row => row.CaptureSequence == ordinal), token).ConfigureAwait(false);
            if (entry is null)
                return new(ordinal, arrival, null, availableUtc, null, null, null, null);

            var manifest = CaptureContractJson.ParseManifest(entry.ManifestJson).Document?.Manifest;
            Assert.IsNotNull(manifest);
            var descriptor = manifest.Descriptor;
            var raw = ObserveRawAsync(entry, token);
            var scene = ObserveNodeAsync(entry.CaptureId, "ProjectedScene", token);
            var detection = ObserveDetectionAsync(entry.CaptureId, token);
            var satellite = satellites ? ObserveSatelliteAsync(entry, descriptor, detection, token) : Task.FromResult<CombinedSatellite?>(null);
            await Task.WhenAll(raw, scene, detection, satellite).ConfigureAwait(false);
            return new(ordinal, arrival, entry, availableUtc, await raw.ConfigureAwait(false), await scene.ConfigureAwait(false),
                await detection.ConfigureAwait(false), await satellite.ConfigureAwait(false));
        }

        private Task<CombinedRaw?> ObserveRawAsync(RawIngressJournalEntry entry, CancellationToken token) =>
            ObserveUntilDrainedAsync(ct => ReadRawAsync(entry.CaptureId, ct), token);

        private async ValueTask<CombinedRaw?> ReadRawAsync(Guid capture, CancellationToken token)
        {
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
                    if (!await row.ReadAsync(token).ConfigureAwait(false)) return null;
                    if (!row.GetBoolean(1)) return new CombinedRaw(false, Stopwatch.GetTimestamp());
                    return row.GetBoolean(0) ? null : new CombinedRaw(true, Stopwatch.GetTimestamp());
                }
                catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
                {
                    Interlocked.Increment(ref rawBusyReads);
                    await Task.Delay(TimeSpan.FromMilliseconds(75), token).ConfigureAwait(false);
                }
            }
        }

        private Task<CombinedNode?> ObserveNodeAsync(Guid capture, string nodeId, CancellationToken token) =>
            ObserveUntilDrainedAsync<CombinedNode>(async ct =>
                await processing.ReadNodeAsync(capture, nodeId, ct).ConfigureAwait(false) is
                { Status: DurableProcessingNodeStatus.Completed or DurableProcessingNodeStatus.Skipped or DurableProcessingNodeStatus.TerminalFailure } result
                    ? new CombinedNode(result, Stopwatch.GetTimestamp()) : null, token);

        private Task<CombinedDetection?> ObserveDetectionAsync(Guid capture, CancellationToken token) =>
            ObserveUntilDrainedAsync<CombinedDetection>(async ct =>
            {
                var run = await transients.ReadCaptureRunAsync(capture, ct).ConfigureAwait(false);
                return run is { FrameState: "history" or "completed" or "quarantined" or "abandoned" } or
                { WorkState: "abandoned" or "quarantined" }
                    ? new CombinedDetection(run, Stopwatch.GetTimestamp()) : null;
            }, token);

        private async Task<CombinedSatellite?> ObserveSatelliteAsync(RawIngressJournalEntry entry, ReconstructionDescriptor descriptor,
            Task<CombinedDetection?> detection, CancellationToken token)
        {
            var prediction = ObserveNodeAsync(entry.CaptureId, "CadenceSatellite", token);
            var layer = ObserveNodeAsync(entry.CaptureId, "CadenceSatelliteLayer", token);
            var compared = ObserveAssessmentAsync(descriptor, detection, token);
            await Task.WhenAll(prediction, layer, compared).ConfigureAwait(false);
            var result = await prediction.ConfigureAwait(false);
            var layerResult = await layer.ConfigureAwait(false);
            var assessment = await compared.ConfigureAwait(false);
            if (result is null || layerResult is null) return null;
            var detectionResult = await detection.ConfigureAwait(false);
            var requiresAssessment = detectionResult is { Succeeded: true, Receipt.CandidateCount: > 0 };
            var causalObserved = requiresAssessment ? assessment?.Observed : detectionResult?.Observed;
            long? durableObserved = causalObserved is { } causal
                ? Math.Max(Math.Max(result.Observed, layerResult.Observed), causal) : null;
            var statusBytes = await ReadProductAsync(entry.CaptureId, CaptureSatelliteProducts.StatusSchema, 64 * 1024, token).ConfigureAwait(false);
            var status = statusBytes is null ? null : CaptureSatelliteProducts.ParseStatus(statusBytes);
            if (status is not null && status.TrackCount > 0)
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

            // Reopen and strictly validate the capture-bound causal overlay artifact inside the timed causal endpoint.
            var overlayVerified = false;
            var overlayByteCount = 0;
            long? overlayReadObserved = null;
            var overlayProduct = await ReadProductWithRowAsync(entry.CaptureId, PresentationLayerPayloadV1.CurrentSchemaVersion,
                PresentationLayerPayloadJson.MaximumPayloadBytes, token, variant: "capture-satellites-v1-layer",
                verifyContentIdentityAsRawSha256: false).ConfigureAwait(false);
            if (overlayProduct is { } overlayArtifact)
            {
                overlayByteCount = overlayArtifact.Bytes.Length;
                var parsedOverlay = PresentationLayerPayloadJson.Parse(overlayArtifact.Bytes);
                if (parsedOverlay.IsValid && parsedOverlay.Payload is { } overlay &&
                    string.Equals(overlay.ContentIdentitySha256, overlayArtifact.Row.ContentIdentitySha256, StringComparison.Ordinal) &&
                    overlay.WidthPixels == descriptor.Layout.Width &&
                    overlay.HeightPixels == descriptor.Layout.Height)
                {
                    if (status?.Renderable == true)
                    {
                        var sourceBytes = await ReadProductAsync(entry.CaptureId, CaptureSatelliteProducts.SourceSchema,
                            PresentationLayerPayloadJson.MaximumPayloadBytes, token, variant: "capture-satellites-v1-source").ConfigureAwait(false);
                        overlayVerified = sourceBytes is not null &&
                            string.Equals(overlay.SourceIdentitySha256, ProcessingIdentity.ComputePayloadSha256(sourceBytes), StringComparison.Ordinal) &&
                            (overlay.Segments.Count > 0 || overlay.Markers.Count > 0);
                    }
                    else if (statusBytes is not null)
                    {
                        overlayVerified = string.Equals(overlay.SourceIdentitySha256, ProcessingIdentity.ComputePayloadSha256(statusBytes), StringComparison.Ordinal);
                    }
                }
                if (overlayVerified)
                {
                    overlayReadObserved = Stopwatch.GetTimestamp();
                }
            }

            var assessmentBytes = assessment is null ? 0 : CausalSatelliteAssociationJson.Serialize(assessment.Value).Length;
            return new(result, layerResult, assessment, assessmentBytes, status?.Status, status?.Reason, status?.TrackCount ?? 0,
                overlayVerified, overlayByteCount, overlayReadObserved, durableObserved, Stopwatch.GetTimestamp());
        }

        private async Task<CombinedAssessment?> ObserveAssessmentAsync(ReconstructionDescriptor descriptor,
            Task<CombinedDetection?> detection, CancellationToken token)
        {
            var detectionResult = await detection.ConfigureAwait(false);
            if (detectionResult?.Succeeded != true || detectionResult.Receipt.CandidateCount == 0) return null;
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            return await ObserveUntilDrainedAsync<CombinedAssessment>(async ct =>
            {
                var ids = await assessments.ReadAssessmentIdsAsync(capture.CaptureId, null, ct).ConfigureAwait(false);
                if (ids.Count == 0) return null;
                var assessment = await assessments.ReadAssessmentAsync(Assert.ContainsSingle(ids), ct).ConfigureAwait(false);
                Assert.IsNotNull(assessment);
                Assert.AreEqual(capture, assessment.Capture);
                return new CombinedAssessment(assessment, Stopwatch.GetTimestamp());
            }, token).ConfigureAwait(false);
        }

        public async Task<CombinedCentered> ObserveCenteredAsync(SiloStockStoreTests.CadenceReadback reader,
            SiloStockStoreTests.SustainedArrivals arrivals, SiloStockStoreTests.CadenceCenteredStageTracker stageTracker, CancellationToken token)
        {
            SiloStockStoreTests.CadenceCentered? window = null;
            try
            {
                if (await arrivals.ReadAsync(4, token).ConfigureAwait(false) is null)
                    return new(null, "missing-reference-buffer");
                window = await reader.ReadCenteredAsync(arrivals.Early, token, stageTracker).ConfigureAwait(false);
                if (!satellites) return new(window, "base-published");
                var drawable = await ObserveCenteredLayerAsync(window, token).ConfigureAwait(false);
                return new(window, drawable ? "reference-layer-drawable" : "reference-layer-unavailable");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new(window, window is null ? "base-timeout" : "reference-layer-timeout");
            }
        }

        private async Task<bool> ObserveCenteredLayerAsync(SiloStockStoreTests.CadenceCentered window, CancellationToken token)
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
            var observed = await SiloStockStoreTests.WaitCadenceAsync(async ct =>
            {
                var item = (await views.ReadArchiveAsync(window.Reference, ct).ConfigureAwait(false))
                    .Single(candidate => candidate.Base.BaseId == baseId);
                if (item.LatestRevisionId == lastRevision) return null;
                var revision = await views.ReadRevisionAsync(baseId, item.LatestRevisionId, ct).ConfigureAwait(false);
                if (revision is null) return null;
                lastRevision = revision.Revision.RevisionId;
                return ReadReferenceLayer(revision) is { Readiness: not CenteredViewReadiness.Waiting } layer
                    ? new ObservedLayer(revision, layer.Drawable is not null, Stopwatch.GetTimestamp()) : null;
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
            var descriptor = SiloStockStoreTests.CadenceDescriptor(entry);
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

        private async ValueTask<byte[]?> ReadProductAsync(Guid capture, string schema, int maximum, CancellationToken token,
            string? variant = null) =>
            (await ReadProductWithRowAsync(capture, schema, maximum, token, variant, verifyContentIdentityAsRawSha256: true)
                .ConfigureAwait(false))?.Bytes;

        private async ValueTask<(DurableCaptureProduct Row, byte[] Bytes)?> ReadProductWithRowAsync(
            Guid capture,
            string schema,
            int maximum,
            CancellationToken token,
            string? variant = null,
            bool verifyContentIdentityAsRawSha256 = true)
        {
            var rows = await processing.ReadCaptureProductsAsync(capture, schema, 8, token).ConfigureAwait(false);
            if (variant is not null)
                rows = rows.Where(r => string.Equals(r.Variant, variant, StringComparison.Ordinal)).ToArray();
            if (rows.Count == 0) return null;
            var row = Assert.ContainsSingle(rows);
            if (row.AvailabilityState != "Available") return null;
            var bytes = await silo.ReadMetadataAsync(row.ArtifactId, row.OutputIdentitySha256, maximum,
                verifyContentIdentityAsRawSha256 ? row.ContentIdentitySha256 : null, token).ConfigureAwait(false);
            return bytes is null ? null : (row, bytes);
        }

        public async Task<TimeSpan> ObserveDrainAsync(long lastBuffer, CancellationToken token)
        {
            var empty = await SiloStockStoreTests.WaitCadenceAsync(async ct =>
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

        private async ValueTask<CombinedQueues?> ReadQueuesAsync(CancellationToken token)
        {
            try
            {
                using var journalConnection = new SqliteConnection(journalReader);
                await journalConnection.OpenAsync(token).ConfigureAwait(false);
                using var queueCommand = journalConnection.CreateCommand();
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
                var journalQueues = new SiloStockStoreTests.CadenceResources(Stopwatch.GetTimestamp(), row.GetInt64(0), row.GetInt64(1),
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
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                Interlocked.Increment(ref queueBusyReads);
                return null;
            }
        }

        private async ValueTask<long> ReadPendingSatelliteAsync(CancellationToken token)
        {
            if (!File.Exists(satellitePath)) return 0;
            using var connection = new SqliteConnection(ReadOnlyConnectionString(satellitePath));
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM work WHERE state = 0;";
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        public async ValueTask<CombinedSample?> SampleAsync(Process process, CancellationToken token)
        {
            var queues = await ReadQueuesAsync(token).ConfigureAwait(false);
            if (queues is null) return null;
            process.Refresh();
            return new(queues.Counts with { WorkingSet = process.WorkingSet64 }, queues.PendingSatellite);
        }

        public async Task SampleUntilCancelledAsync(List<CombinedSample> samples, CancellationToken token)
        {
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    if (await SampleAsync(process, token).ConfigureAwait(false) is { } sample)
                        samples.Add(sample);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private sealed record ObservedLayer(CenteredView View, bool Drawable, long Timestamp);
    private sealed record CombinedCentered(SiloStockStoreTests.CadenceCentered? Window, string Outcome);
    private sealed record CombinedQueues(SiloStockStoreTests.CadenceResources Counts, long PendingSatellite);
    private sealed record CombinedSample(SiloStockStoreTests.CadenceResources Queues, long PendingSatellite);
    private sealed record CombinedNode(DurableProcessingNode Node, long Observed);
    private sealed record CombinedRaw(bool Published, long Observed);
    private sealed record CombinedDetection(TransientCaptureRunState Receipt, long Observed)
    {
        public bool Succeeded => Receipt.CausalSucceeded == true && Receipt.FrameState is "history" or "completed" &&
            Receipt.WorkState is not ("abandoned" or "quarantined");
    }
    private sealed record CombinedAssessment(CausalSatelliteAssessmentV1 Value, long Observed);
    private sealed record CombinedSatellite(CombinedNode Prediction, CombinedNode Layer, CombinedAssessment? Assessment,
        int AssessmentBytes, string? Status, string? Reason, int TrackCount, bool OverlayVerified, int OverlayBytes,
        long? OverlayReadObserved, long? DurableObserved, long ProductsRead);
    private sealed record CombinedFrame(int Ordinal, SiloStockStoreTests.CadenceArrival? Arrival, RawIngressJournalEntry? Entry,
        DateTimeOffset? AvailableUtc, CombinedRaw? Raw, CombinedNode? Scene, CombinedDetection? Detection, CombinedSatellite? Satellite);

    private sealed record StageBreakdown(
        LatencySummary AdmissionMs,
        LatencySummary DurableSiloRawMs,
        LatencySummary ProjectedSceneMs,
        LatencySummary RawPixelExtractionMs,
        LatencySummary OrbitalPredictionRunMs,
        LatencySummary OrbitalPredictionMs,
        LatencySummary FullSurveyDurationMs,
        LatencySummary PublicationLayerMs,
        LatencySummary CausalAssociationMs);

    private sealed record CenteredWorkCounters(int Closed, int Terminal, int Registered, int Bases, int Revisions);

    private static async Task<CenteredWorkCounters> ReadCenteredWorkCountersAsync(string journalPath, CancellationToken token)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = journalPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM processing_centered_windows WHERE closure_json IS NOT NULL),
                (SELECT COUNT(*) FROM processing_centered_windows WHERE terminal = 1),
                (SELECT COUNT(*) FROM processing_centered_windows WHERE publication_json IS NOT NULL),
                (SELECT COUNT(*) FROM processing_centered_view_bases),
                (SELECT COUNT(*) FROM processing_centered_view_revisions);
            """;
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
    }

    private sealed class ObservingCenteredWindowJournal(
        ICenteredWindowJournal inner,
        SiloStockStoreTests.CadenceCenteredStageTracker tracker) : ICenteredWindowJournal
    {
        public ValueTask<CenteredWindowJournalSnapshot> ReadWindowEvidenceAsync(
            SqliteTransaction transaction,
            CenteredWindowCheckpoint checkpoint,
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken)
        {
            tracker.RecordWindowEvidenceRead(checkpoint);
            return inner.ReadWindowEvidenceAsync(transaction, checkpoint, cutoffUtc, cancellationToken);
        }

        public async ValueTask PinClosedInputsAsync(
            SqliteTransaction transaction,
            CenteredWindowClosure closure,
            CancellationToken cancellationToken)
        {
            await inner.PinClosedInputsAsync(transaction, closure, cancellationToken).ConfigureAwait(false);
            tracker.RecordJournalWindowClosed(closure.Center.Input?.Key.CaptureId, closure.Schedule.Identity);
        }

        public async ValueTask ReleaseWindowInputsAsync(
            SqliteTransaction transaction,
            string windowIdentity,
            CancellationToken cancellationToken)
        {
            await inner.ReleaseWindowInputsAsync(transaction, windowIdentity, cancellationToken).ConfigureAwait(false);
            tracker.RecordJournalWindowSettled(windowIdentity);
        }
    }

    private sealed class ObservingCenteredRegistrationSource(
        ICenteredWindowRegistrationSource inner,
        SiloStockStoreTests.CadenceCenteredStageTracker tracker,
        AsyncLocal<bool> inRegistrationSource) : ICenteredWindowRegistrationSource
    {
        public async ValueTask<CenteredStackQualifiedExposure?> ReadLinearAsync(
            ExposureKey key, ProcessingArtifact linear, CancellationToken cancellationToken)
        {
            tracker.RecordRegistrationPickup(key.CaptureId);
            var prior = inRegistrationSource.Value;
            inRegistrationSource.Value = true;
            try
            {
                return await inner.ReadLinearAsync(key, linear, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                inRegistrationSource.Value = prior;
            }
        }

        public async ValueTask<ExposureInputV1?> ReadExposureAsync(ExposureKey key, CancellationToken cancellationToken)
        {
            tracker.RecordRegistrationPickup(key.CaptureId);
            var prior = inRegistrationSource.Value;
            inRegistrationSource.Value = true;
            try
            {
                return await inner.ReadExposureAsync(key, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                inRegistrationSource.Value = prior;
            }
        }

        public async ValueTask<ProcessingArtifact?> ReadArtifactAsync(
            ExposureKey exposure, CenteredStackArtifactPin pin, CancellationToken cancellationToken)
        {
            tracker.RecordRegistrationPickup(exposure.CaptureId);
            var prior = inRegistrationSource.Value;
            inRegistrationSource.Value = true;
            try
            {
                return await inner.ReadArtifactAsync(exposure, pin, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                inRegistrationSource.Value = prior;
            }
        }
    }

    private sealed class ObservingExposureProductReader(
        IExposureProductReader inner,
        SiloStockStoreTests.CadenceCenteredStageTracker tracker,
        AsyncLocal<bool> inRegistrationSource) : IExposureProductReader
    {
        public ValueTask<ExposureInputV1?> ReadExposureAsync(ExposureKey key, CancellationToken cancellationToken) =>
            inner.ReadExposureAsync(key, cancellationToken);

        public ValueTask<LinearExposureLookup?> ReadLinearAsync(ExposureKey key, CancellationToken cancellationToken)
        {
            if (!inRegistrationSource.Value)
                tracker.RecordBasePublishStart(windowIdentity: null, captureId: key.CaptureId);
            return inner.ReadLinearAsync(key, cancellationToken);
        }

        public ValueTask<ExposureProductLookup?> ReadProductAsync(
            ExposureKey key, ExposureProductSlot slot, CancellationToken cancellationToken) =>
            inner.ReadProductAsync(key, slot, cancellationToken);

        public ValueTask<IReadOnlyList<ExposureProductLookup>> ReadProductsAfterAsync(
            CameraKey camera, long afterRevision, int maximumCount, CancellationToken cancellationToken) =>
            inner.ReadProductsAfterAsync(camera, afterRevision, maximumCount, cancellationToken);
    }

    private sealed class ObservingCenteredViewProducer(
        ICenteredViewProducer inner,
        SiloStockStoreTests.CadenceCenteredStageTracker tracker) : ICenteredViewProducer
    {
        public ValueTask<CenteredView?> PublishSingleAsync(
            CenteredViewStream stream, Guid executionId, long referenceOrder, LinearExposureLookup result,
            CenteredViewPreviewOptions options, CancellationToken cancellationToken = default) =>
            inner.PublishSingleAsync(stream, executionId, referenceOrder, result, options, cancellationToken);

        public async ValueTask<CenteredView?> PublishRegisteredStackAsync(
            CenteredViewStream stream, string windowIdentity, Guid registrationEvidenceArtifactId,
            IExposureProductReader exposureProducts, CenteredViewPreviewOptions options,
            CancellationToken cancellationToken = default)
        {
            tracker.RecordBasePublishStart(windowIdentity, captureId: null);
            var view = await inner.PublishRegisteredStackAsync(
                stream, windowIdentity, registrationEvidenceArtifactId, exposureProducts, options, cancellationToken)
                .ConfigureAwait(false);
            if (view is not null)
                tracker.RecordDurableBaseCommitted(windowIdentity);
            return view;
        }
    }

    private sealed record CenteredSummary(string Outcome, string? Kind, int Contributors, string? LaterSlotState,
        double? ArrivalToClosureMs, double? ClosureToSettledMs, double? SettledToBaseMs,
        double? ClosureToBaseMs, double? ArrivalToBaseMs, double? ClosureToReferenceLayerMs, double? BaseToReferenceLayerMs)
    {
        public double? ClosureToRegistrationPickupMs { get; init; }
        public double? RegistrationWorkMs { get; init; }
        public double? SettledJournalToObserverMs { get; init; }
        public double? SettledJournalToBaseMs { get; init; }
        public double? SettledToBasePublishStartMs { get; init; }
        public double? BasePublishWorkMs { get; init; }
        public double? DurableBaseToObserverMs { get; init; }
        public double? ObserverPollWaitMs { get; init; }
        public double? ObserverSiloReopenMs { get; init; }
        public bool? SingleBaseAlreadyExistedAtSettled { get; init; }
        public double? SingleBaseRegisteredBeforeSettledMs { get; init; }
    }

    private sealed record ResourceSummary(
        double DrainMs,
        bool DrainTargetMet,
        double CpuMs,
        long AllocatedBytes,
        int GcGen0Collections,
        int GcGen1Collections,
        int GcGen2Collections,
        long RssStartBytes,
        long RssPeakSampledBytes,
        long RssEndBytes,
        long? OsVmHwmBytes,
        int RawPeakCount,
        long RawPeakBytes,
        long LanePeakCount,
        long LanePeakBytes,
        long TransientPeakCount,
        long RetainedCandidatesEnd,
        long PendingSatellitePeak,
        int SiloOpenGroupsPeak,
        long SpoolPeakBytes,
        double OldestWorkMs,
        int NewObjectVersions,
        long NewObjectBytes,
        long ExactReadSeamGets,
        long ExactReadSeamHeads,
        int ExactRawVerified,
        int QueueBusyReads,
        int RawBusyReads,
        double CancelledReadMs,
        string? RetainedRecheckAssessmentId,
        int? RetainedRecheckOrdinal,
        string? RetainedRecheckSceneCase)
    {
        public double UserCpuMs { get; init; }
        public double PrivilegedCpuMs { get; init; }
        public double GcTotalPauseMs { get; init; }
        public long AllocatedAtStartBytes { get; init; }
        public int TotalExtractedCandidates { get; init; }
        public int TotalCompletedSurveys { get; init; }
        public int CenteredWindowsClosed { get; init; }
        public int CenteredWindowsTerminal { get; init; }
        public int CenteredWindowsRegistered { get; init; }
        public int CenteredViewBases { get; init; }
        public int CenteredViewRevisions { get; init; }
        public int SiloPublishCount { get; init; }
        public int SiloHttpGetCount { get; init; }
        public int SiloHttpPutCount { get; init; }
        public int SiloHttpHeadCount { get; init; }
        public int TransientWorkerCandidateBatches { get; init; }
    }

    private sealed record TelemetrySummary(string Operation, int Count, double TotalMs, double? P50Ms, double? P95Ms, double? MaxMs);

    private sealed record CombinedFrameRow(
        int Ordinal,
        string SceneCase,
        bool Scored,
        bool DegradedExpected,
        string? CaptureId,
        string? RawSha256,
        string? ExposureStartUtc,
        double? ShutterMs,
        double? ReadoutMs,
        double? NextArrivalMs,
        double? AdmissionMs,
        double? FirstContentAddressPutStartMs,
        double? FirstContentAddressPutDurationMs,
        double? RawManifestPutStartMs,
        int? RawManifestPutStatus,
        double? DurableSiloRawMs,
        double? ProjectedSceneStartMs,
        double? ProjectedSceneRunMs,
        double? ProjectedSceneMs,
        double? RawPixelExtractionMs,
        string? TransientWorkState,
        string? TransientFrameState,
        int ExtractedCandidates,
        int ReturnedTracks,
        double? OrbitalPredictionStartMs,
        double? OrbitalPredictionRunMs,
        double? OrbitalPredictionMs,
        double? PublicationLayerMs,
        string? PredictionStatus,
        string? PredictionReason,
        double? FullSurveyStartMs,
        double? FullSurveyDurationMs,
        double? FullSurveyCompleteMs,
        int? FullSurveyVisited,
        int? FullSurveyProbes,
        int? FullSurveyVisibleTracks,
        int ComparedAlternatives,
        int AssessmentBytes,
        double? CausalAssociationMs,
        string? AssessmentReason,
        string Outcome,
        bool Complete,
        bool MissedInstalled,
        bool MissedCombinedWithSurvey)
    {
        public double? InstalledTerminalMs { get; init; }
        public double? CombinedWithSurveyMs { get; init; }
        public bool CompleteWithSurvey { get; init; }
        public bool SurveyComplete { get; init; }
        public bool? OverlayVerified { get; init; }
        public int? OverlayBytes { get; init; }
        public double? OverlayNodeCompletedMs { get; init; }
        public double? SatelliteDurableObservedMs { get; init; }
        public double? SatelliteProductsReadMs { get; init; }
        public int? FullSurveyIncompleteBatches { get; init; }
        public IReadOnlyDictionary<string, int>? FullSurveyIncompleteReasons { get; init; }
    }

    private sealed record CombinedArmReport(
        string Arm,
        string Workload,
        bool Satellites,
        string? ManifestSha256,
        bool ServerGc,
        int ScoredCount,
        int CompleteCount,
        int IncompleteCount,
        int MissesInstalled,
        int CompleteWithSurveyCount,
        int MissesCombinedWithSurvey,
        int HealthyCount,
        int HealthyCompleteCount,
        int HealthyMissesInstalled,
        int HealthyCompleteWithSurveyCount,
        int HealthyMissesCombinedWithSurvey,
        int FullSurveyIncompleteScoredFrames,
        int FullSurveyMaxIncompleteBatches,
        int DegradedCount,
        int CrowdedCount,
        double ArrivalRateFps,
        LatencySummary NextArrivalMs,
        LatencySummary ReadoutMs,
        LatencySummary InstalledTerminalMs,
        LatencySummary InstalledCompleteMs,
        LatencySummary HealthyInstalledMs,
        LatencySummary CrowdedInstalledMs,
        LatencySummary CombinedWithSurveyMs,
        LatencySummary HealthyCombinedMs,
        LatencySummary CrowdedCombinedMs,
        LatencySummary DegradedTerminalMs,
        StageBreakdown Stages,
        CenteredSummary Centered,
        ResourceSummary Resources,
        ContentionJobRecord[] ContentionJobs,
        TelemetrySummary[] Telemetry,
        IReadOnlyList<CombinedFrameRow> Frames);
}
