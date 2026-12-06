using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.SpaceWeather;
using HVO.SkyMonitor.Processing.Tests;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceHarness;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Manual")]
[TestProperty("Area", "Capture.Processing")]
[DoNotParallelize]
public sealed class SatelliteCadencePerformanceTests
{
    private const string BaseCommit = "3585a8d9f0ff94469d7cabe08c1e1a6ab9f3bfa1";
    private const double CaptureGain = 1;
    private const int TrialObjectLimit = 1;
    private const int TrialTrackLimit = 1;
    private const int TrialSampleLimit = 256;
    private static readonly TimeSpan Cadence = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Exposure = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(100);
    private static readonly DateTimeOffset SceneEpoch = new(2026, 10, 20, 13, 3, 25, TimeSpan.Zero);
    private const int AcquisitionCapacity = 2;
    private const int DetectorDispatchCapacity = 4;
    private const long WorkingSetLimitBytes = 2L * 1024 * 1024 * 1024;
    private const string NoticePath = "Fixtures/space-weather/swpc-v1/capture-20261019T1857Z/alerts.json";
    private const string PressureManifest = "gp-16754-csv;pass-iss-15min;swpc-alerts;sqlite-4MiB;one-of-each-per-5s";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("W1", false, false)]
    [DataRow("W1", true, false)]
    [DataRow("W1", false, true)]
    [DataRow("W1", true, true)]
    [DataRow("W2", false, false)]
    [DataRow("W2", true, false)]
    [DataRow("W2", false, true)]
    [DataRow("W2", true, true)]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task FiveSecondArrivalComparison(string workload, bool association, bool contention)
    {
        var evidenceRoot = Environment.GetEnvironmentVariable("HVO_1395_EVIDENCE_ROOT");
        if (string.IsNullOrWhiteSpace(evidenceRoot))
            Assert.Inconclusive("Set HVO_1395_EVIDENCE_ROOT to opt in to wall-clock cadence runs.");
        var candidate = Environment.GetEnvironmentVariable("HVO_1395_CANDIDATE");
        Assert.IsTrue(candidate is { Length: 40 } && candidate.All(Uri.IsHexDigit), "Supply the built candidate SHA.");
        var smoke = Environment.GetEnvironmentVariable("HVO_1395_SMOKE") == "1";
        var warmup = smoke ? 2 : 5;
        var measured = smoke ? 3 : 30;
        var variant = workload switch
        {
            "W1" => new Variant("W1-Mono16-5s-v1", "virtual-asi174.full.json", CameraPixelFormat.Mono16, 1936, 1216,
                "3673B97FE789BFF622AB8E0F04413541597AAAC55045D5FE256C7B079A16805B"),
            "W2" => new Variant("W2-RGGB16-5s-v1", "virtual-asi178mc.full.json", CameraPixelFormat.BayerRggb16, 3096, 2080,
                "55BE53AFBFE36845D3367BF09AAE420D3617F623EB2956C6CF40C60E2EDA4A2E"),
            _ => throw new ArgumentOutOfRangeException(nameof(workload))
        };
        var mode = $"{(association ? "on" : "off")}-{(contention ? "contended" : "isolated")}";
        var runId = Guid.NewGuid();
        var token = TestContext.CancellationToken;
        var output = Path.Combine(Path.GetFullPath(evidenceRoot), $"{variant.Name}-{mode}-{runId:N}");
        Directory.CreateDirectory(output);
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("cad1395");
        try
        {
            await RunAsync(root, output, candidate!, variant, association, contention, smoke, warmup, measured, runId, token)
                .ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private async Task RunAsync(string root, string output, string candidate, Variant variant, bool association,
        bool contention, bool smoke, int warmup, int measured, Guid runId, CancellationToken token)
    {
        var nominal = new CaptureOrbitalPredictionFixture();
        var profileSha256 = PayloadChecksum.ComputeSha256(await File.ReadAllBytesAsync(Profile(variant.Profile), token).ConfigureAwait(false));
        Assert.AreEqual(variant.ProfileSha256, profileSha256);
        var configuration = await LoadConfigurationAsync(variant, token).ConfigureAwait(false);
        var moduleClock = new MappedCameraClock();
        var catalog = new InMemoryCelestialCatalog([]);
        var module = new VirtualSkyCameraModule(moduleClock, catalog, new ProjectedSceneStore());
        await using var moduleLifetime = module.ConfigureAwait(false);
        await module.InitializeAsync(configuration, token).ConfigureAwait(false);
        var detector = new TransientDetectorRuntime(catalog);
        var store = new SatelliteCadenceStorage(root);
        await store.InitializeAsync(token).ConfigureAwait(false);
        using var journal = new CausalSatelliteJournal(root);
        await journal.InitializeAsync(token).ConfigureAwait(false);
        var inputs = new RetainedInputs();
        using var coordinator = new CausalSatelliteCoordinator(journal, inputs, Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = root,
            TransientDetection = new() { Mode = TransientOperatingMode.Edge, CausalSatelliteAssociationEnabled = association }
        }), TimeProvider.System, NullLogger<CausalSatelliteCoordinator>.Instance);
        var fit = association ? await LoadFitAsync(token).ConfigureAwait(false) : null;
        var pressure = contention ? await LoadContentionAsync(nominal, store, token).ConfigureAwait(false) : null;

        var baseline = Environment.GetEnvironmentVariable("HVO_1395_BASELINE");
        var manifest = new
        {
            schema = "satellite-cadence-1395-v1",
            runId,
            baseCommit = string.IsNullOrWhiteSpace(baseline) ? BaseCommit : baseline,
            candidate,
            variant.Name,
            variantSha256 = PayloadChecksum.ComputeSha256(Encoding.UTF8.GetBytes(variant.Definition)),
            variant.Definition,
            profileSha256,
            configuration,
            configurationSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(configuration),
            sceneSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(configuration.Module.Options),
            normalization = BuiltInProcessingRecipes.LinearNormalization,
            association,
            contentionSha256 = pressure?.Identity,
            snapshotSha256 = nominal.Snapshot.Manifest.ManifestSha256,
            nominal.Track.Model,
            sourceRecordSha256 = nominal.Track.Lineage.RecordSha256,
            fitFixtureSha256 = fit?.SolutionIdentitySha256,
            fitFixtureMethod = "retained fixture fit and covariance rebound to the exact software capture",
            targetCaptureStride = 60,
            recoveryMilliseconds = CausalSatelliteCoordinator.WorkLifetime.TotalMilliseconds,
            configurationOverlays = "ordinary causal detector, candidate-only ISS assessment and grouped measured/predicted SVG",
            candidateLimit = CausalSatelliteAssociation.MaximumCandidates,
            trackLimit = CausalSatelliteAssociation.MaximumTracks,
            trialObjectLimit = TrialObjectLimit,
            trialTrackLimit = TrialTrackLimit,
            trialSampleLimit = TrialSampleLimit,
            smoke,
            warmup,
            measured,
            sentinel = 1,
            initialPending = 0,
            injectedFaults = Array.Empty<string>(),
            nominalArrivalMilliseconds = Cadence.TotalMilliseconds,
            exposureMilliseconds = Exposure.TotalMilliseconds,
            sampleMilliseconds = SampleInterval.TotalMilliseconds,
            drainMilliseconds = DrainLimit.TotalMilliseconds,
            expectedWorkingSetCeiling = WorkingSetLimitBytes,
            acquisitionBufferCapacity = AcquisitionCapacity,
            detectorDispatchCapacity = DetectorDispatchCapacity,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            runtime = RuntimeInformation.FrameworkDescription,
            logicalProcessors = Environment.ProcessorCount,
            storage = new DriveInfo(Path.GetPathRoot(root)!).DriveFormat,
            topology = "Release, native in-process VirtualSky, local SQLite fixture and causal journal"
        };
        await WriteJsonAsync(Path.Combine(output, "manifest.json"), manifest, token).ConfigureAwait(false);

        var h = new SatelliteCadenceHarness(TimeProvider.System, runId, association);
        var acquisition = Channel.CreateBounded<CompletedCapture>(new BoundedChannelOptions(AcquisitionCapacity)
        {
            SingleWriter = true,
            SingleReader = true
        });
        var jobs = Channel.CreateBounded<ReconstructionDescriptor>(new BoundedChannelOptions(DetectorDispatchCapacity)
        {
            SingleWriter = true,
            SingleReader = true
        });
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var process = Process.GetCurrentProcess();
        var phase = (int)Phase.Warmup;
        var pressureSamples = new ConcurrentQueue<ContentionSample>();
        var processStart = Resources.Read(process, store.Io);
        moduleClock.Start();
        var wallStart = Stopwatch.GetTimestamp();
        var captureStopped = h.Now();
        string? failure = null;
        var sampler = Task.Run(MonitorAsync, token);
        var capture = Task.Run(() => RunStageAsync(CaptureAsync), token);
        var admission = Task.Run(() => RunStageAsync(AdmitAsync), token);
        var worker = Task.Run(() => RunStageAsync(ProcessAsync), token);
        var pressureTask = pressure is null ? Task.CompletedTask : Task.Run(
            () => RunContentionAsync(pressure, pressureSamples, h, monitoring.Token), token);
        try
        {
            await capture.ConfigureAwait(false);
            await Task.WhenAll(admission, worker).WaitAsync(DrainLimit, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failure = "drain-limit";
        }
        finally
        {
            var finished = h.Now();
            await monitoring.CancelAsync().ConfigureAwait(false);
            await pipeline.CancelAsync().ConfigureAwait(false);
            // Read every stage outcome before exporting, including failures in the pressure and sampling loops.
            foreach (var stage in new[] { capture, admission, worker, sampler, pressureTask })
            {
                try
                {
                    await IgnoreCancellationAsync(stage).ConfigureAwait(false);
                }
                catch (Exception error) when (stage.IsFaulted)
                {
                    failure ??= error.ToString();
                }
            }
            await SampleAsync(h.Now(), Phase.Draining, CancellationToken.None).ConfigureAwait(false);
            var report = h.Build(captureStopped, finished, DrainLimit);
            var processEnd = Resources.Read(process, store.Io);
            await WriteJsonAsync(Path.Combine(output, "results.json"), new
            {
                manifestSha256 = PayloadChecksum.ComputeSha256(await File.ReadAllBytesAsync(Path.Combine(output, "manifest.json"),
                    CancellationToken.None).ConfigureAwait(false)),
                failure,
                processStart,
                processEnd,
                cpuMilliseconds = processEnd.CpuMilliseconds - processStart.CpuMilliseconds,
                allocatedBytes = processEnd.AllocatedBytes - processStart.AllocatedBytes,
                contention = pressureSamples.ToArray(),
                report
            }, CancellationToken.None).ConfigureAwait(false);
            TestContext.WriteLine($"Evidence {output}. Measured {report.Summary.Frames}, on time " +
                $"{report.Frames.Count(frame => frame.Deadline == Deadline.OnTime)}, drain {report.Summary.Drain.ElapsedMilliseconds:F1} ms.");
            if (!token.IsCancellationRequested)
            {
                Assert.IsNull(failure);
                Assert.AreEqual(measured, report.Summary.Frames);
                Assert.IsTrue(report.Summary.Drain.WithinBudget);
                Assert.IsTrue(report.Summary.WorkingSetBytes.Maximum is <= WorkingSetLimitBytes);
                if (contention)
                    CollectionAssert.AreEquivalent(pressure!.Jobs.Select(job => job.Name).ToArray(),
                        pressureSamples.Select(sample => sample.Name).Distinct().ToArray());
                Assert.IsTrue(report.Frames.Any(frame => !frame.Warmup && !frame.Sentinel && frame.Candidates > 0),
                    "A comparison with no measured candidates cannot exercise the optional branch.");
                if (association)
                    Assert.IsTrue(report.Frames.Any(frame => !frame.Warmup && frame.Association is
                    { State: CausalState.Published, PredictedTracks: > 0, RenderSha256: not null }),
                        "Expected a measured frame with a reopened exact association, track evidence and rendered overlay.");
            }
        }

        async Task RunStageAsync(Func<Task> stage)
        {
            try { await stage().ConfigureAwait(false); }
            catch
            {
                await pipeline.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        async Task CaptureAsync()
        {
            try
            {
                for (var index = 0; index <= warmup + measured; index++)
                {
                    var scheduled = Cadence * index;
                    var wait = scheduled - Stopwatch.GetElapsedTime(wallStart);
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, pipeline.Token).ConfigureAwait(false);
                    var request = new CaptureRequest(SceneEpoch + scheduled, Cadence, CaptureMode.Still, new(Exposure, CaptureGain, null, null));
                    var captured = await module.CaptureAsync(request, pipeline.Token).ConfigureAwait(false);
                    var arrived = h.Now();
                    var frame = captured.Frame ?? throw new InvalidDataException("VirtualSky returned no completed image.");
                    var timing = captured.AcquisitionTiming ?? throw new InvalidDataException("Fixture camera supplied no acquisition timing.");
                    Assert.AreEqual((variant.Width, variant.Height, variant.Format, variant.Bytes),
                        (frame.Width, frame.Height, frame.PixelFormat, frame.PixelData.Length));
                    var position = 101 + index;
                    var id = Guid.NewGuid();
                    var sentinel = index == warmup + measured;
                    h.Arrived(id, position, timing, frame.PixelData.Length, arrived, sentinel, warmup: index < warmup, layout: frame.Layout);
                    if (sentinel)
                    {
                        captureStopped = arrived;
                        Volatile.Write(ref phase, (int)Phase.Draining);
                        break;
                    }
                    if (index == warmup)
                        Volatile.Write(ref phase, (int)Phase.Capturing);
                    await acquisition.Writer.WriteAsync(new(id, position, new(request, captured, timing.ExposureStartedUtc,
                        Cadence, timing.ReadoutCompletedUtc - timing.ExposureStartedUtc)), pipeline.Token).ConfigureAwait(false);
                }
            }
            finally { acquisition.Writer.TryComplete(); }
        }

        async Task AdmitAsync()
        {
            try
            {
                await foreach (var frame in acquisition.Reader.ReadAllAsync(pipeline.Token).ConfigureAwait(false))
                {
                    var descriptor = await store.AdmitAsync(configuration, frame.Submission, frame.Id, frame.Sequence,
                        h.Now() with { Utc = moduleClock.GetUtcNow() }, pipeline.Token).ConfigureAwait(false);
                    h.Admitted(frame.Id, descriptor.Artifact.ChecksumSha256, h.Now());
                    await jobs.Writer.WriteAsync(descriptor, pipeline.Token).ConfigureAwait(false);
                }
            }
            finally { jobs.Writer.TryComplete(); }
        }

        async Task ProcessAsync()
        {
            await foreach (var descriptor in jobs.Reader.ReadAllAsync(pipeline.Token).ConfigureAwait(false))
            {
                var captureId = descriptor.Capture.CaptureId;
                var sequence = descriptor.Capture.CaptureSequence;
                h.DetectorStarted(captureId, h.Now());
                var raw = await store.ReadCausalWindowAsync(sequence, pipeline.Token).ConfigureAwait(false);
                var result = await SatelliteCadenceDetector.RunAsync(detector, configuration, raw, moduleClock.GetUtcNow(), pipeline.Token)
                    .ConfigureAwait(false);
                var saved = await store.CommitDetectorAsync(sequence, result.Outcome, pipeline.Token).ConfigureAwait(false);
                h.DetectorRead(captureId, descriptor.Artifact.ChecksumSha256,
                    new(saved.State, saved.Reason, saved.Identity, h.Now(), CalibrationSha256: saved.CalibrationSha256), saved.Candidates);
                if (association && result.Input is { } input)
                {
                    await AssociateAsync(h, inputs, journal, coordinator, store, configuration, raw[^1], input, nominal, fit!, pipeline.Token)
                        .ConfigureAwait(false);
                }
            }
        }

        async Task MonitorAsync()
        {
            using var timer = new PeriodicTimer(SampleInterval);
            do
            {
                await SampleAsync(h.Now(), (Phase)Volatile.Read(ref phase), monitoring.Token).ConfigureAwait(false);
            } while (await timer.WaitForNextTickAsync(monitoring.Token).ConfigureAwait(false));
        }

        async Task SampleAsync(Stamp now, Phase current, CancellationToken cancellationToken)
        {
            var occupancy = acquisition.Reader.Count;
            var lanes = await Task.WhenAll(store.ReadDetectorLaneAsync(now, cancellationToken),
                SatelliteCadenceStorage.ReadAssociationLaneAsync(root, now, cancellationToken)).ConfigureAwait(false);
            h.Sample(now, current, occupancy, (long)occupancy * variant.Bytes, lanes, Resources.Read(process, store.Io));
        }
    }

    private static async Task AssociateAsync(SatelliteCadenceHarness harness, RetainedInputs inputs, CausalSatelliteJournal journal,
        CausalSatelliteCoordinator coordinator, SatelliteCadenceStorage storage, CameraModuleConfig config,
        SatelliteCadenceStorage.Raw raw, CausalSatelliteExtractionV1 extraction, CaptureOrbitalPredictionFixture nominal,
        MeasuredAstrometrySolutionV1 fit, CancellationToken token)
    {
        var capture = extraction.Capture;
        var extractionId = extraction.Extraction.ExtractionIdentitySha256;
        await coordinator.AdmitAsync(extraction, token).ConfigureAwait(false);
        var workState = await journal.ReadWorkStateAsync(capture.CaptureId, extractionId, token).ConfigureAwait(false);
        if (workState != CausalSatelliteWorkState.Pending)
        {
            var disposition = workState == CausalSatelliteWorkState.Dropped ? CausalState.Dropped : CausalState.Missing;
            harness.AssociationRead(capture.CaptureId, capture.RawSha256, extractionId,
                new(disposition, workState?.ToString() ?? "association-not-retained", extractionId, harness.Now()));
            return;
        }
        var projection = RigProjectionContextFactory.Create(config.Rig);
        var clock = fit.Uncertainty!.Clock;
        var descriptor = raw.Descriptor;
        var observer = new ObserverLocation(config.Observatory.LatitudeDegrees, config.Observatory.LongitudeDegrees,
            config.Observatory.ElevationMeters);
        var geometry = new OrbitalGeometryFacts(OrbitalGeometryBasis.ConfiguredRig, descriptor.Profiles.Rig.Sha256, capture.ReadoutSha256!,
            descriptor.Layout.Readout!, descriptor.Profiles.Calibration.Sha256, null, null, OrbitalProjectionCoordinates.ReadoutView,
            projection, ProjectedSceneImageTransformV1.Identity(capture.Width, capture.Height), HorizonPolicy.GeometricHorizon);
        var admission = descriptor.Timing.DurableIngressUtc;
        var plan = new CaptureOrbitalPredictionInput(descriptor, observer, geometry,
            new(capture.Exposure, OrbitalTimingBasis.Reported, descriptor.Timing.ReadoutCompletedUtc, OrbitalTimingBasis.Reported,
                "virtual-camera-reported", clock), nominal.Track.Model,
            nominal.Bounds with { MaximumObjects = TrialObjectLimit, MaximumTracks = TrialTrackLimit, MaximumSamples = TrialSampleLimit },
            new(CaptureOrbitalAssessmentMode.OriginalAvailability, admission, admission, SceneEpoch.AddDays(-1)),
            OrbitalSnapshotReadResult.Available(nominal.Snapshot), nominal.Policy, [nominal.Track.Lineage.ObjectIdentity]);
        var request = new CaptureOrbitalPredictionRecipe(plan, nominal.Time);
        var result = await new ProcessingRecipeExecutor([request]).ExecuteAsync(new(CaptureOrbitalPredictionRecipe.Name,
            JsonSerializer.SerializeToElement(new { }), ProcessingInputSelector.Raw(descriptor.Artifact.Variant), [raw.Artifact()],
            "cadence-exact-exposure"), token).ConfigureAwait(false);
        var predictionProduct = result.Products.Single();
        var prediction = CaptureOrbitalPredictionJson.Parse(predictionProduct.Payload.Span, plan);
        var pin = new CausalSatellitePredictionPinV1(plan.IdentitySha256, predictionProduct.ChecksumSha256,
            nominal.Snapshot.Manifest.ManifestSha256, plan.Plan.Availability, plan.Plan.Model);
        var (solution, mapping) = BindFixtureFit(fit, capture, projection, observer);
        inputs.Current = new(capture, new(new(pin, prediction, CausalSatelliteReason.Compared), solution, mapping));

        _ = await coordinator.ProcessNextAsync(token).ConfigureAwait(false);
        workState = await journal.ReadWorkStateAsync(capture.CaptureId, extractionId, token).ConfigureAwait(false);
        Receipt ReceiptFor(CausalState state, string reason, string identity, string? render = null, int? tracks = null) =>
            new(state, reason, identity, harness.Now(), render, PredictedTracks: tracks);

        Receipt receipt;
        if (workState == CausalSatelliteWorkState.Completed)
        {
            var identity = (await journal.ReadAssessmentIdsAsync(capture.CaptureId, null, token).ConfigureAwait(false)).Single();
            var assessment = await journal.ReadAssessmentAsync(identity, token).ConfigureAwait(false);
            if (assessment is null || assessment.Capture != capture || assessment.ExtractionIdentitySha256 != extractionId)
                throw new InvalidDataException("Causal lookup did not reopen the original assessment for this exposure.");
            var complete = assessment.Reason == CausalSatelliteReason.Compared &&
                assessment.Candidates.All(candidate => candidate.Disposition is not (CausalSatelliteDisposition.Unknown or CausalSatelliteDisposition.Unavailable));
            var svg = complete ? await RenderAsync(storage, extraction, identity, prediction, token).ConfigureAwait(false) : null;
            receipt = ReceiptFor(complete ? CausalState.Published : CausalState.Incomplete, assessment.Reason.ToString(),
                identity, svg, assessment.Tracks.Count);
        }
        else
        {
            var state = workState switch
            {
                CausalSatelliteWorkState.Dropped => CausalState.Dropped,
                CausalSatelliteWorkState.Failed => CausalState.Failed,
                CausalSatelliteWorkState.Pending => CausalState.Incomplete,
                _ => CausalState.Missing
            };
            receipt = ReceiptFor(state, workState?.ToString() ?? "association-not-retained", extractionId);
        }
        harness.AssociationRead(capture.CaptureId, capture.RawSha256, extractionId, receipt);
    }

    private static async Task<string> RenderAsync(SatelliteCadenceStorage store, CausalSatelliteExtractionV1 input,
        string assessment, CaptureOrbitalPredictionV1 prediction, CancellationToken token)
    {
        var capture = input.Capture;
        var compatibility = new PresentationCompatibilityDescriptor(capture.Width, capture.Height, capture.DescriptorSha256, capture.RawSha256);
        var baseProduct = new PresentationProductReference(capture.RawArtifactId, capture.RawSha256, "application/octet-stream", compatibility);
        var trails = input.Extraction.Candidates.Where(candidate => candidate.Geometry is not null)
            .Select(candidate => new TransientMeasuredTrail(candidate.Geometry!, input.Detector, false)).ToArray();
        var measured = TransientTrailPresentation.CreatePayload(assessment, capture.Width, capture.Height, trails);
        var payloads = new List<PresentationLayerPayloadV1> { measured };
        var layers = new List<PresentationLayerV1> { Layer(TransientTrailPresentation.LayerKind, measured, 400) };
        if (prediction.Tracks.Count > 0)
        {
            var (predicted, _) = OrbitalTrackPresentation.CreatePayloadAndSourceFacts(capture.Width, capture.Height, prediction.Tracks,
                displayNames: null, queryIncomplete: false, hideObjectLabels: true);
            payloads.Add(predicted);
            layers.Add(Layer("predicted-satellites", predicted, 500));
        }
        var manifest = LayeredPresentationJson.CreateManifest(baseProduct, null, layers);
        var svg = GroupedSvgPresentationRenderer.Render(manifest, payloads, capture.RawSha256);
        var pin = await store.CommitProductAsync(svg.Svg.ToArray(), token).ConfigureAwait(false);
        _ = await store.ReadProductAsync(pin.ArtifactId, pin.PayloadSha256, token).ConfigureAwait(false);
        return pin.PayloadSha256;

        PresentationLayerV1 Layer(string kind, PresentationLayerPayloadV1 payload, int order) => LayeredPresentationJson.CreateLayer(
            kind, new(ProcessingIdentity.CreateArtifactId(payload.ContentIdentitySha256), payload.ContentIdentitySha256,
                "application/json", compatibility), null, PresentationCoordinateSpace.ScenePixels, GroupedSvgPresentationRenderer.RendererVersion,
            "cadence-v1", order, PresentationBlendMode.Normal, 1_000_000, enabledByDefault: false, default);
    }

    private static async Task<MeasuredAstrometrySolutionV1> LoadFitAsync(CancellationToken token)
    {
        var fixture = await MeasuredAstrometryFixture.CreateAtAsync(0, exposureSeconds: Exposure.TotalSeconds, stellarFluxScale: .18)
            .ConfigureAwait(false);
        var context = fixture.Context with { Clock = new("cadence-fixture", AstrometricClockSynchronization.Synchronized, .001, null) };
        var outcome = await new ProcessingRecipeExecutor().ExecuteAsync(fixture.Request(context,
            options: MeasuredAstrometryFixture.Options with { Uncertainty = new(SystematicPixelSigma: .05) }), token).ConfigureAwait(false);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, outcome.ReasonCode);
        var solution = MeasuredAstrometryJson.Parse(outcome.Products.Single().Payload);
        Assert.IsTrue(solution.Uncertainty?.IsAvailable == true, solution.UncertaintyReasonCode);
        return solution;
    }

    private static (MeasuredAstrometrySolutionV1, AstrometricMapping) BindFixtureFit(MeasuredAstrometrySolutionV1 fit,
        CausalSatelliteCaptureV1 capture, ProjectionContext projection, ObserverLocation observer)
    {
        // The numeric fit/uncertainty is a workload fixture, independent of the synthetic streak.
        // Rebind only to the declared virtual optics and this exact capture. The production gates
        // still validate the resulting identity and reject a mismatched shutter, layout or source.
        var calibration = new AstrometricCalibration(projection, "cadence-fixture-fit-v1", capture.MeasuredLayoutSha256);
        var frame = fit.Assessment.Frame with
        {
            CaptureId = capture.CaptureId,
            SourceArtifactId = capture.RawArtifactId,
            SourcePayloadSha256 = capture.RawSha256,
            SourceDescriptorSha256 = capture.DescriptorSha256,
            ExposureStartUtc = capture.Exposure.StartUtc,
            ExposureEndUtc = capture.Exposure.EndUtc,
            Observer = observer,
            ObserverIdentitySha256 = CaptureContractJson.ComputeCanonicalJsonSha256(observer)
        };
        var boresight = CoordinateTransforms.HorizontalToEquatorial(new(projection.BoresightAltitudeDegrees, projection.BoresightAzimuthDegrees),
            frame.MidpointUtc, observer.LatitudeDegrees, observer.LongitudeDegrees);
        var assessment = fit.Assessment with
        {
            IdentitySha256 = string.Empty,
            Frame = frame,
            CalibrationIdentitySha256 = calibration.IdentitySha256,
            Parameters = new(projection.BoresightAltitudeDegrees, projection.BoresightAzimuthDegrees, projection.RollDegrees, 1,
                boresight.RightAscensionHours, boresight.DeclinationDegrees)
        };
        assessment = assessment with { IdentitySha256 = NativeHash(assessment) };
        var covariance = fit.Uncertainty! with
        {
            IdentitySha256 = string.Empty,
            AssessmentIdentitySha256 = assessment.IdentitySha256,
            CalibrationIdentitySha256 = calibration.IdentitySha256,
            ReadoutIdentitySha256 = Convert.ToHexStringLower(Convert.FromHexString(capture.ReadoutSha256!)),
            Conventions = fit.Uncertainty.Conventions with
            {
                ExposureStartUtc = frame.ExposureStartUtc,
                ExposureEndUtc = frame.ExposureEndUtc,
                MidpointUtc = frame.MidpointUtc
            }
        };
        covariance = covariance with { IdentitySha256 = NativeHash(covariance) };
        return (fit with { Assessment = assessment, ReadoutIdentitySha256 = capture.MeasuredLayoutSha256, Uncertainty = covariance },
            new(calibration, assessment));
    }

    private static string NativeHash<T>(T value) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value)));

    private static async Task<CameraModuleConfig> LoadConfigurationAsync(Variant variant, CancellationToken token)
    {
        var location = new ObservatoryLocation(47.6062, -122.3321, 50, "UTC");
        var loader = new FileCameraAgentConfigurationLoader(Options.Create(new CameraAgentHostOptions
        {
            ConfigFilePath = Profile(variant.Profile),
            AgentId = "satellite-cadence-1395",
            Observatory = location
        }), NullLogger<FileCameraAgentConfigurationLoader>.Instance);
        var source = await loader.LoadAsync(token).ConfigureAwait(false);
        var options = JsonNode.Parse(source.Module.Options!.Value.GetRawText())!.AsObject();
        options["fixedSceneUtc"] = JsonValue.Create(SceneEpoch);
        options["fixedSequenceStartUtc"] = JsonValue.Create(SceneEpoch);
        options["illuminationMode"] = "ControlledNight";
        options["maximumResults"] = 1;
        options["transientScenario"] = JsonSerializer.SerializeToNode(new VirtualTransientScenarioDefinition
        {
            ScenarioId = "cadence-1395-optical-control",
            ScenarioVersion = "1",
            Seed = 2025,
            EpochUtc = SceneEpoch,
            TemporalSampleCount = 64,
            SensorTracks = [.. Enumerable.Range(0, 11).Select(index =>
            {
                var seconds = (2 + index * 3) * Cadence.TotalSeconds;
                return new VirtualTransientSensorTrack
                {
                    PrimitiveId = $"cadence-{index:D2}",
                    Keyframes = [
                        new() { OffsetSeconds = seconds, PixelX = variant.Width / 2d - 30, PixelY = variant.Height / 2d,
                            ElectronsPerSecond = 2_000_000, SigmaPixels = 1.1 },
                        new() { OffsetSeconds = seconds + Exposure.TotalSeconds, PixelX = variant.Width / 2d + 30,
                            PixelY = variant.Height / 2d, ElectronsPerSecond = 2_000_000, SigmaPixels = 1.1 }
                    ]
                };
            })]
        }, EvidenceJson);
        return source with
        {
            Observatory = location,
            Module = new("VirtualSky", JsonSerializer.SerializeToElement(options)),
            Rig = source.Rig with
            {
                Pipeline = source.Rig.Pipeline with
                {
                    CaptureInterval = Cadence,
                    DayExposure = Exposure,
                    NightExposure = Exposure,
                    DayGain = CaptureGain,
                    NightGain = CaptureGain
                }
            },
            Schedule = null,
            Pipeline = new([new("Calibration", "normalize", DependsOn: ["$raw"],
                Options: JsonSerializer.SerializeToElement(new { strategy = "None" }))])
        };
    }

    private static Task WriteJsonAsync<T>(string path, T value, CancellationToken token) =>
        File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, EvidenceJson), token);

    private static string Profile(string relative) => Path.Combine(AppContext.BaseDirectory, relative);

    private static async Task<Contention> LoadContentionAsync(CaptureOrbitalPredictionFixture fixture,
        SatelliteCadenceStorage storage, CancellationToken token)
    {
        var refresh = OrbitalPerformanceWorkload.Instance.Raw;
        var alerts = await File.ReadAllBytesAsync(Profile(NoticePath), token).ConfigureAwait(false);
        var storageBytes = new byte[4 * 1024 * 1024];
        var plan = new OrbitalPassQuery(new(OrbitalPredictionUse.Diagnostic, fixture.Snapshot, fixture.Policy,
            new(SceneEpoch, SceneEpoch.AddMinutes(15)), [fixture.Track.Lineage.ObjectIdentity], fixture.Track.Observer,
            fixture.Track.Model, fixture.Bounds with { MaximumWindowSeconds = 900 }), 0);
        var engine = new OrbitalPredictionEngine(fixture.Time);
        var identity = CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            PressureManifest,
            refresh = PayloadChecksum.ComputeSha256(refresh),
            alerts = PayloadChecksum.ComputeSha256(alerts),
            storage = PayloadChecksum.ComputeSha256(storageBytes)
        });
        return new(identity, [
            new("refresh", refresh.Length, _ => Task.FromResult(CelesTrakGpParser.Parse(refresh, OrbitalElementsStoreTestData.Start).ElementSets?.Count
                ?? throw new InvalidDataException("Retained refresh fixture failed parsing."))),
            new("planning", 0, async stop => (await engine.FindPassesAsync(plan, stop).ConfigureAwait(false)).EvaluatedObjects),
            new("notice", alerts.Length, _ =>
            {
                var result = SwpcAlertsParser.Parse(alerts, "application/json");
                return Task.FromResult(result.Accepted ? result.Records.Length :
                    throw new InvalidDataException("Retained notice fixture failed parsing."));
            }),
            new("storage", storageBytes.Length, async stop =>
            {
                await storage.ApplyStorageContentionAsync(storageBytes, stop).ConfigureAwait(false);
                return 1;
            })
        ]);
    }

    private static async Task RunContentionAsync(Contention load, ConcurrentQueue<ContentionSample> samples, SatelliteCadenceHarness h,
        CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Cadence);
        do
        {
            await Task.WhenAll(load.Jobs.Select(job => Task.Run(async () =>
            {
                var started = h.Now();
                var work = await job.Run(token).ConfigureAwait(false);
                samples.Enqueue(new(job.Name, job.Bytes, work, started, h.Now()));
            }, token))).ConfigureAwait(false);
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private sealed class MappedCameraClock : TimeProvider
    {
        private long _origin;
        internal void Start() => _origin = Stopwatch.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => SceneEpoch + Stopwatch.GetElapsedTime(_origin);
    }

    private sealed class RetainedInputs : ICausalSatelliteInputReader
    {
        internal (CausalSatelliteCaptureV1 Capture, CausalSatelliteInputs Inputs)? Current { get; set; }
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Current is not { } current || capture != current.Capture)
                throw new InvalidDataException("Fixture prediction and measured solution are for a different exposure.");
            return ValueTask.FromResult(current.Inputs);
        }
    }

    private sealed record CompletedCapture(Guid Id, int Sequence, CaptureLoopSubmission Submission);
    private sealed record Contender(string Name, int Bytes, Func<CancellationToken, Task<int>> Run);
    private sealed record Contention(string Identity, IReadOnlyList<Contender> Jobs);
    private sealed record ContentionSample(string Name, int Bytes, int Work, Stamp Started, Stamp Ended);

    private sealed record Variant(string Name, string Profile, CameraPixelFormat Format, int Width, int Height, string ProfileSha256)
    {
        internal int Bytes => checked(Width * Height * 2);
        internal string Definition => string.Create(CultureInfo.InvariantCulture,
            $"{Name}|{Profile}|{Width}x{Height}|{Format}|5000ms|750ms|gain{CaptureGain}|2025|cadence-1395-optical-control-v1|5+30+1");
    }
}
