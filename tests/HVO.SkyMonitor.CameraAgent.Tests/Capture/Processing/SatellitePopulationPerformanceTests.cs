using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml.Linq;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.LocalFiles;
using HVO.SkyMonitor.Processing;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceHarness;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatellitePopulationFixture;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatellitePopulationScene;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Manual")]
[TestProperty("Area", "Capture.Processing")]
[DoNotParallelize]
public sealed class SatellitePopulationPerformanceTests
{
    private const int Capacity = 4;
    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(45);
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task PairedFullPopulationAndConfuserCadence()
    {
        var evidence = Environment.GetEnvironmentVariable("HVO_1395_EVIDENCE_ROOT");
        if (string.IsNullOrWhiteSpace(evidence)) Assert.Inconclusive("Set HVO_1395_EVIDENCE_ROOT to run the paired W1 workload.");
        var candidate = Revision("HVO_1395_CANDIDATE");
        var mergeBase = Revision("HVO_1395_BASELINE");
        var output = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(evidence), $"population-{Guid.NewGuid():N}")).FullName;
        var token = TestContext.CancellationToken;
        var population = new SatellitePopulationFixture(Population);
        Assert.AreEqual(FullCsvSha256, population.Active.Manifest.Sources.Single().RawSha256);
        var (optical, truth) = await CreateAsync(population, token).ConfigureAwait(false);
        var config = SatellitePopulationScene.Configuration(optical);
        var source = Path.Combine(AppContext.BaseDirectory, "virtual-asi174.full.json");
        var truthPath = Path.Combine(output, "truth.json");
        var truthSha = await WriteAsync(truthPath, truth, token).ConfigureAwait(false);
        var csvPath = Path.Combine(output, "population.csv");
        await File.WriteAllBytesAsync(csvPath, population.Csv, token).ConfigureAwait(false);
        var manifest = new
        {
            schema = "satellite-population-cadence-v1",
            baselineCommit = candidate,
            candidateCommit = candidate,
            mergeBase,
            profile = "W1",
            profileSha256 = HashFile(source),
            configuration = config,
            configurationSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(config),
            sceneSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(optical),
            truthSha256 = truthSha,
            seed = Seed,
            populationCsvSha256 = HashFile(csvPath),
            active = population.Active.Manifest,
            inactive = population.Historical.Manifest,
            cameraStarCount = SatelliteCadenceFit.Catalog.Stars.Count,
            stellarCatalogSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(SatelliteCadenceFit.Catalog.Stars),
            detectorStellarMaskCatalogCount = 0,
            horizonCrossings = HorizonCrossings,
            surveyScope = "every enabled exposure with the active catalog; missing and historical inputs replace it",
            model = population.Nominal.Track.Model,
            selectionPolicy = population.Nominal.Policy.IdentitySha256,
            captureBounds = Bounds,
            surveyBatch = SurveyBatch,
            trainSize = TrainSize,
            detector = ExtractionOptions,
            maxAssociationTracks = CausalSatelliteAssociation.MaximumTracks,
            maxAssociationCandidates = CausalSatelliteAssociation.MaximumCandidates,
            maxAssessmentBytes = CausalSatelliteAssociationJson.MaximumAssessmentBytes,
            site = Site,
            epoch = Epoch,
            cadenceSeconds = Cadence.TotalSeconds,
            exposureSeconds = Exposure.TotalSeconds,
            gain = 1,
            rigMethod = "W1 nominal optics; 32 synthetic star centroids solved for each candidate-bearing exposure",
            warmup = Warmup,
            measured = Frames - Warmup,
            sentinel = 1,
            cycles = Cycles,
            cases = Cycle,
            opticalEndpointTolerancePixels = EndpointTolerance,
            cadenceLanes = 1,
            dispatchCapacity = Capacity,
            initialBacklog = 0,
            drainBudgetSeconds = DrainBudget.TotalSeconds,
            workingSetBudgetBytes = 4L << 30,
            samplerMilliseconds = 100,
            jobs = "one acquisition producer, one causal worker; no refresh, centered, or external service",
            baseline = "same executable and inputs; causal calibration and extraction; satellite work disabled",
            enabled = "same causal detector plus capture prediction, association and local grouped SVG readback; crowded diagnostic layers show the configured targets and measured trails",
            directorySync = DurableSync.SupportsDirectorySync,
            storageFormat = new DriveInfo(Path.GetPathRoot(output)!).DriveFormat,
            hardware = Environment.GetEnvironmentVariable("HVO_1395_HARDWARE") ?? "unspecified",
            sdk = "10.0.402",
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            os = RuntimeInformation.OSDescription,
            runtime = RuntimeInformation.FrameworkDescription,
            processors = Environment.ProcessorCount,
            availableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            assemblySha256 = HashFile(typeof(SatellitePopulationPerformanceTests).Assembly.Location)
        };
        var manifestSha = await WriteAsync(Path.Combine(output, "manifest.json"), manifest, token).ConfigureAwait(false);
        var baseline = await RunAsync(output, false, population, config, token).ConfigureAwait(false);
        var enabled = await RunAsync(output, true, population, config, token).ConfigureAwait(false);

        // Load the sidecar only after both arms have issued their final receipts.
        Assert.AreEqual(truthSha, HashFile(truthPath));
        var labels = JsonSerializer.Deserialize<OpticalTruth[][]>(await File.ReadAllBytesAsync(truthPath, token).ConfigureAwait(false), EvidenceJson)!;
        var scores = enabled.Rows.Select((row, i) => Score(labels[i], row.Observations)).ToArray();
        await WriteAsync(Path.Combine(output, "results.json"), new { manifestSha256 = manifestSha, baseline, enabled, scores }, token)
            .ConfigureAwait(false);
        await ExportImagesAsync(output, enabled, token).ConfigureAwait(false);
        await WriteChecksumsAsync(output, token).ConfigureAwait(false);
        TestContext.WriteLine($"Evidence {output}");
        CollectionAssert.AreEqual(baseline.Report.Frames.Select(f => f.RawSha256).ToArray(),
            enabled.Report.Frames.Select(f => f.RawSha256).ToArray(), "Paired arms received different raw pixels.");
        foreach (var arm in new[] { baseline, enabled })
        {
            Assert.AreEqual(Frames - Warmup, arm.Report.Summary.Frames);
            Assert.IsTrue(arm.Report.Frames.Take(Frames).All(f => f.RawSha256 is not null));
            Assert.IsTrue(arm.Report.Summary.Drain.WithinBudget);
            Assert.IsTrue(arm.Report.Summary.WorkingSetBytes.Maximum < 4L << 30);
            Assert.IsEmpty(arm.Report.Windows);
        }
        CheckMatrix(output, enabled, scores);
    }

    private async Task<Arm> RunAsync(string output, bool enabled, SatellitePopulationFixture fixture, CameraModuleConfig cameraConfig,
        CancellationToken token)
    {
        var name = enabled ? "enabled" : "baseline";
        var root = PhysicalRoot.Open(Directory.CreateDirectory(Path.Combine(output, name)).FullName);
        var files = new PopulationFiles(root);
        var h = new SatelliteCadenceHarness(TimeProvider.System, Guid.NewGuid(), enabled);
        var cameraClock = new CameraClock();
        var catalog = new InMemoryCelestialCatalog(SatelliteCadenceFit.Catalog.Stars);
        var camera = new VirtualSkyCameraModule(cameraClock, catalog, new ProjectedSceneStore());
        await using var lifetime = camera.ConfigureAwait(false);
        await camera.InitializeAsync(cameraConfig, token).ConfigureAwait(false);
        // Slice 1 uses an empty star-mask catalog. Fixed-scene camera stars still enter detection through the raw pixels.
        var processing = new SatellitePopulationProcessing(fixture, cameraConfig with { Module = new("VirtualSky") },
            h, files, enabled, new(new InMemoryCelestialCatalog([])));
        var queue = Channel.CreateBounded<int>(new BoundedChannelOptions(Capacity) { SingleReader = true, SingleWriter = true });
        var pending = new ConcurrentDictionary<int, Stamp>();
        var waiting = new ConcurrentDictionary<int, Stamp>();
        var descriptorPins = new string[Frames];
        var rows = new PopulationFrameEvidence[Frames];
        var phase = (int)Phase.Warmup;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sampleLock = new Lock();
        using var process = Process.GetCurrentProcess();
        var resources = Resources.Read(process, files.Io);
        var stopped = h.Now();
        cameraClock.Start();
        var start = Stopwatch.GetTimestamp();
        var worker = Task.Run(() => GuardAsync(ConsumeAsync), token);
        var sampler = Task.Run(SampleLoopAsync, token);
        var capture = GuardAsync(AcquireAsync);
        try
        {
            await capture.ConfigureAwait(false);
            await worker.WaitAsync(DrainBudget, token).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(capture, worker, sampler).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Sample();
        var finished = h.Now();
        var final = Resources.Read(process, files.Io);
        var report = h.Build(stopped, finished, DrainBudget);
        var measured = report.Frames.Where(f => !f.Warmup && !f.Sentinel).ToArray();
        var arm = new Arm(name, report, rows, final.CpuMilliseconds - resources.CpuMilliseconds,
            final.AllocatedBytes - resources.AllocatedBytes, files.Io,
            Tails(measured.Select(f => f.AvailableToPublicationMilliseconds)),
            Tails(measured.Select(f => (double?)TimeSpan.FromTicks(rows[(int)f.Sequence - 1].StatusRead.Ticks - f.Arrived.Ticks).TotalMilliseconds)));
        await WriteAsync(Path.Combine(output, name + ".json"), arm, token).ConfigureAwait(false);
        TestContext.WriteLine($"{name} published {report.Summary.Published}/{report.Summary.Frames} complete causal results.");
        return arm;

        async Task GuardAsync(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); }
            catch { await stop.CancelAsync().ConfigureAwait(false); throw; }
        }

        async Task AcquireAsync()
        {
            try
            {
                for (var index = 0; index <= Frames; index++)
                {
                    var due = Cadence * index;
                    var delay = due - Stopwatch.GetElapsedTime(start);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, stop.Token).ConfigureAwait(false);
                    var request = new CaptureRequest(Epoch + due, Cadence, CaptureMode.Still, new(Exposure, 1, null, null));
                    var result = await camera.CaptureAsync(request, stop.Token).ConfigureAwait(false);
                    var at = h.Now();
                    var frame = result.Frame!;
                    var timing = result.AcquisitionTiming!;
                    var id = Guid.NewGuid();
                    Assert.AreEqual((1936, 1216, CameraPixelFormat.Mono16, 4708352), (frame.Width, frame.Height, frame.PixelFormat, frame.PixelData.Length));
                    h.Arrived(id, index + 1, timing, frame.PixelData.Length, at, index == Frames, index < Warmup, frame.Layout);
                    if (index == Frames)
                    {
                        stopped = at;
                        Volatile.Write(ref phase, (int)Phase.Draining);
                        return;
                    }
                    if (index == Warmup) Volatile.Write(ref phase, (int)Phase.Capturing);
                    Sample();
                    var rawSha = await files.PutAsync(Name(index, "raw"), frame.PixelData, stop.Token).ConfigureAwait(false);
                    var descriptor = RawCaptureDescriptorFactory.Create(cameraConfig,
                        new(request, result, timing.ExposureStartedUtc, Cadence, timing.ReadoutCompletedUtc - timing.ExposureStartedUtc),
                        new(cameraConfig.AgentId!, index + 1, id, RawCaptureDescriptorFactory.CreateRawArtifactId(id)), rawSha, cameraClock.GetUtcNow());
                    descriptorPins[index] = await files.PutAsync(Name(index, "descriptor.json"),
                        JsonSerializer.SerializeToUtf8Bytes(descriptor, EvidenceJson), stop.Token).ConfigureAwait(false);
                    var admitted = h.Now();
                    h.Admitted(id, rawSha, admitted);
                    pending[index] = waiting[index] = admitted;
                    Sample();
                    if (!queue.Writer.TryWrite(index))
                    {
                        // Preserve admitted raw and the capture clock if dispatch is full.
                        waiting.TryRemove(index, out _);
                        pending.TryRemove(index, out _);
                        var dropped = h.Now();
                        h.DetectorStarted(id, dropped);
                        h.DetectorRead(id, rawSha, new(CausalState.Dropped, "dispatch-full", rawSha, dropped), 0);
                        rows[index] = new(Case(index), "dispatch-full", [], null, null, null, 0, 0, 0, 0, null, null,
                            null, 0, 0, [], [], null, null, null, "dispatch-full", dropped);
                    }
                }
            }
            finally { queue.Writer.TryComplete(); }
        }

        async Task ConsumeAsync()
        {
            await foreach (var index in queue.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                var workerStarted = h.Now();
                waiting.TryRemove(index, out _);
                var window = new List<SatelliteCadenceStorage.Raw>();
                for (var i = Math.Max(0, index - 2); i <= index; i++)
                {
                    // Use the dequeue stamp for the target even though its retained descriptor is read last.
                    var bytes = await files.ReadAsync(Name(i, "descriptor.json"), descriptorPins[i], stop.Token).ConfigureAwait(false);
                    var descriptor = JsonSerializer.Deserialize<ReconstructionDescriptor>(bytes, EvidenceJson)!;
                    if (i == index) h.DetectorStarted(descriptor.Capture.CaptureId, workerStarted);
                    window.Add(new(descriptor, await files.ReadAsync(Name(i, "raw"), descriptor.Artifact.ChecksumSha256, stop.Token)
                        .ConfigureAwait(false)));
                }
                rows[index] = await processing.RunAsync(index, [.. window], stop.Token).ConfigureAwait(false);
                pending.TryRemove(index, out _);
                Sample();
            }
        }

        async Task SampleLoopAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false)) Sample();
        }

        void Sample()
        {
            lock (sampleLock)
            {
                var now = h.Now();
                h.Sample(now, (Phase)Volatile.Read(ref phase), 0, 0, [LaneFor("waiting", waiting), LaneFor("unsettled", pending)],
                    Resources.Read(process, files.Io));
                Lane LaneFor(string lane, ConcurrentDictionary<int, Stamp> live)
                {
                    var stamps = live.Values;
                    return new(lane, stamps.Count, (long)stamps.Count * 4708352, stamps.Count == 0 ? null :
                        TimeSpan.FromTicks(Math.Max(0, now.Ticks - stamps.Min(s => s.Ticks))).TotalMilliseconds);
                }
            }
        }
    }

    private static void CheckMatrix(string output, Arm arm, PopulationScore[] scores)
    {
        var measured = arm.Rows.Skip(Warmup).ToArray();
        foreach (var row in measured)
        {
            if (row.Case is PopulationCase.Stale or PopulationCase.Missing) Assert.IsNull(row.Survey);
            else Assert.AreEqual(Population, row.Survey?.Visited);
        }
        Assert.IsTrue(measured.Any(r => r.Case == PopulationCase.Population &&
            r.Observations.Count > 32));
        foreach (var frame in arm.Report.Frames.Where(f => !f.Warmup && !f.Sentinel))
        {
            var index = checked((int)frame.Sequence - 1);
            var row = arm.Rows[index];
            Assert.AreEqual(frame.State == CausalState.Published, row.OverlaySha256 is not null);
            if (frame.State != CausalState.Published) Assert.AreEqual(Deadline.Missed, frame.Deadline);
            if (row.Case == PopulationCase.Population)
            {
                Assert.IsGreaterThan(Bounds.MaximumTracks, row.Survey!.Tracks);
                Assert.AreEqual(TrainSize, row.RequestedObjects);
                Assert.AreEqual(TrainSize, row.EvaluatedObjects);
                Assert.AreEqual(TrainSize, row.Tracks);
                Assert.AreEqual(OrbitalExecutionStatus.Complete, row.PredictionStatus);
                Assert.AreEqual("causal-candidates", row.DetectorReason);
                Assert.AreNotEqual(CausalSatelliteReason.CandidateLimit, row.AssessmentReason);
                Assert.AreNotEqual(CausalSatelliteReason.TrackLimit, row.AssessmentReason);
                Assert.HasCount(TrainSize, row.TrackReasons);
                Assert.IsGreaterThan(0, row.ComparedAlternatives);
                Assert.AreEqual("population-incomplete", row.Disposition);
                Assert.AreEqual(Deadline.Missed, frame.Deadline);
                Assert.IsNull(row.OverlaySha256);
                Assert.IsNotNull(row.ConfiguredOverlaySha256);
                Assert.IsNotNull(frame.NextArrival);
                Assert.IsLessThan(frame.NextArrival.Value.Ticks, row.StatusRead.Ticks);
                var overlay = Path.Combine(output, arm.Name, Name(index, "configured-combined.svg"));
                Assert.AreEqual(row.ConfiguredOverlaySha256, HashFile(overlay));
                var document = XDocument.Load(overlay);
                var kinds = document.Descendants().Attributes("data-layer-kind").Select(attribute => attribute.Value).ToArray();
                CollectionAssert.AreEquivalent(new[] { TransientTrailPresentation.LayerKind, "predicted-satellites" }, kinds);
            }
            else Assert.IsNull(row.ConfiguredOverlaySha256);
            if (row.Case is PopulationCase.MeteorCrossing or PopulationCase.Aircraft)
            {
                var score = scores[index];
                Assert.AreEqual(1, score.OpticalSources);
                Assert.AreEqual(0, score.Satellites);
                Assert.AreEqual(1, score.Detected, row.Case.ToString());
                Assert.AreEqual(0, score.FalseSatelliteMatches, row.Case.ToString());
                Assert.AreEqual(CausalSatelliteDisposition.Unidentified, row.Observations.Single().Disposition, row.Case.ToString());
            }
            if (row.Case == PopulationCase.Empty)
            {
                Assert.AreEqual(0, scores[index].OpticalSources);
                Assert.IsEmpty(row.Observations);
            }
        }
        Assert.IsTrue(measured.Any(r => r.Case == PopulationCase.Train && r.Tracks == 12 && r.Observations.Count >= 6));
        Assert.IsTrue(measured.Any(r => r.Case == PopulationCase.Zenith && r.PeakAltitudeDegrees > 85 && r.PeakAngularSpeedDegreesPerSecond > .8));
        foreach (var row in measured.Where(r => r.Case == PopulationCase.Clipping))
        {
            Assert.AreEqual(Population, row.Survey!.Visited);
            Assert.IsTrue(row.ClippedTracks > 0 && row.TrackReasons.Contains(CausalSatelliteReason.ClippedTrack));
            Assert.IsNull(row.OverlaySha256);
        }
        foreach (var (mode, reason) in new[] { (PopulationCase.Stale, CausalSatelliteReason.StaleSnapshot),
                     (PopulationCase.Missing, CausalSatelliteReason.MissingSnapshot), (PopulationCase.PoorClock, CausalSatelliteReason.ClockUnqualified),
                     (PopulationCase.PoorGeometry, CausalSatelliteReason.UnqualifiedAstrometry) })
        {
            foreach (var row in measured.Where(r => r.Case == mode))
            {
                Assert.AreEqual(reason, row.AssessmentReason, mode.ToString());
                Assert.IsNull(row.OverlaySha256);
                if (mode is PopulationCase.Stale or PopulationCase.Missing) Assert.AreEqual(0, row.Tracks);
            }
        }
        Assert.IsTrue(measured.Any(r => r.OverlaySha256 is not null && r.Observations.Count > 0));
    }

    private static async Task ExportImagesAsync(string root, Arm enabled, CancellationToken token)
    {
        // The measured SVG contains separate detector/prediction groups. Export grayscale raw and each group after timing.
        var frame = Array.FindIndex(enabled.Rows, r => r.Case == PopulationCase.MeteorCrossing && r.OverlaySha256 is not null);
        Assert.IsTrue(frame >= 0, "Expected a complete crossing-scene diagnostic.");
        var raw = await File.ReadAllBytesAsync(Path.Combine(root, "enabled", Name(frame, "raw")), token).ConfigureAwait(false);
        for (var i = 0; i < raw.Length; i += 2) (raw[i], raw[i + 1]) = (raw[i + 1], raw[i]);
        using var pgm = File.Create(Path.Combine(root, "crossing-raw.pgm"));
        await pgm.WriteAsync("P5\n1936 1216\n65535\n"u8.ToArray(), token).ConfigureAwait(false);
        await pgm.WriteAsync(raw, token).ConfigureAwait(false);
        var combined = XDocument.Load(Path.Combine(root, "enabled", Name(frame, "combined.svg")));
        foreach (var kind in new[] { TransientTrailPresentation.LayerKind, "predicted-satellites" })
        {
            var view = new XDocument(combined);
            foreach (var group in view.Descendants().Where(e => e.Attribute("data-layer-kind") is { } layer && layer.Value != kind).ToArray())
                group.Remove();
            Assert.IsTrue(view.Descendants().Any(e => (string?)e.Attribute("data-layer-kind") == kind));
            view.Save(Path.Combine(root, $"crossing-{kind}.svg"));
        }
    }

    private sealed class CameraClock : TimeProvider
    {
        private long _start;
        internal void Start() => _start = Stopwatch.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => Epoch + Stopwatch.GetElapsedTime(_start);
    }

    private static string Revision(string key)
    {
        var value = Environment.GetEnvironmentVariable(key);
        Assert.IsTrue(value is { Length: 40 } && value.All(Uri.IsHexDigit), $"Supply {key} for the built checkout.");
        return value!;
    }

    internal sealed record Distribution(int Count, double? Median, double? P95, double? P99, double? Maximum);
    internal static Distribution Tails(IEnumerable<double?> samples)
    {
        var sorted = samples.OfType<double>().Order().ToArray();
        double? Rank(double p, int minimum) => sorted.Length < minimum ? null : sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
        return new(sorted.Length, Rank(.5, 1), Rank(.95, 20), Rank(.99, 100), Rank(1, 1));
    }

    private static string Name(int i, string suffix) => FormattableString.Invariant($"frame-{i:D2}-{suffix}");
    internal static Task WriteChecksumsAsync(string root, CancellationToken token)
    {
        var destination = Path.Combine(root, "SHA256SUMS");
        // Snapshot the inventory before opening the output. A deferred enumeration could hash its own partial output.
        var lines = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => path != destination).Order(StringComparer.Ordinal)
            .Select(path => $"{HashFile(path)}  {Path.GetRelativePath(root, path)}").ToArray();
        return File.WriteAllLinesAsync(destination, lines, token);
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static async Task<string> WriteAsync<T>(string path, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, EvidenceJson);
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
        return ProcessingIdentity.ComputePayloadSha256(bytes);
    }

    private sealed record Arm(string Name, Report Report, PopulationFrameEvidence[] Rows, double CpuMilliseconds, long AllocatedBytes,
        IoCounters Io, Distribution CompleteMilliseconds, Distribution StatusMilliseconds);
}
