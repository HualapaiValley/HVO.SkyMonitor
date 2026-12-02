using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceContentionFixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Performance")]
[TestProperty("Area", "Capture.Processing")]
[DoNotParallelize]
[OSCondition(OperatingSystems.Linux)]
public sealed class SatelliteCadenceContentionPerformanceTests
{
    private const int FrameCount = 10;
    private const int WarmUpCount = 2;
    private const int ResumeTransientAtIndex = 6;
    private const long WorkingSetLimit = 2_684_354_560;
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task W1Baseline() => RunCadenceAsync("w1-baseline");

    [TestMethod]
    public Task W1Satellite() => RunCadenceAsync("w1-satellite");

    [TestMethod]
    public Task W1Contention() => RunCadenceAsync("w1-contention");

    [TestMethod]
    public Task W0Overload() => RunCadenceAsync("w0-overload");

    private async Task RunCadenceAsync(string arm)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(105));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("satellite-cadence-");
        try
        {
            var input = new CaptureSatelliteFixture();
            var clock = new CadenceClock(Epoch.AddHours(-3), wallTime: true);
            var overload = arm == "w0-overload";
            var satellites = arm != "w1-baseline";
            var contended = arm == "w1-contention";
            using var transport = new HeldTransport(HttpStatusCode.TooManyRequests);
            using var weather = contended ? new SatelliteCadenceSpaceWeather() : null;
            var host = Open(root.FullName, clock, input, contended ? transport : null, enableCausal: satellites,
                optionalLaneLimit: overload ? OptionalLaneLimit : 128, supplyMeasuredPose: satellites && !overload,
                exerciseRetention: true, spaceWeather: weather);
            await using var hostDisposal = host.ConfigureAwait(false);
            var scenario = await CreateSceneAsync(input, token).ConfigureAwait(false);
            var profile = Profile(input, fullFrame: !overload, satellites, scenario);
            await host.InitializeAsync(profile, token).ConfigureAwait(false);
            var snapshot = await host.SeedSnapshotAsync(input, token).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromHours(3));
            var camera = await host.OpenCameraAsync(clock, token).ConfigureAwait(false);
            await using var cameraDisposal = camera.ConfigureAwait(false);
            using var fit = contended ? await SatelliteCadenceFit.CreateAsync(null, token).ConfigureAwait(false) : null;
            var expiredIntent = Path.Combine(root.FullName, "journal", "capture-satellites", new string('0', 64));
            if (contended)
            {
                Directory.CreateDirectory(expiredIntent);
                await File.WriteAllTextAsync(Path.Combine(expiredIntent, "interrupted.tmp"), "expired work fixture", token).ConfigureAwait(false);
                Directory.SetLastWriteTimeUtc(expiredIntent, clock.GetUtcNow().AddDays(-2).UtcDateTime);
            }
            var store = host.Get<CausalSatelliteJournal>();
            _ = await store.ReadAssessmentIdsAsync(Guid.Empty, null, token).ConfigureAwait(false);
            var coordinator = host.Get<CausalSatelliteCoordinator>();
            var transient = host.Get<TransientWorkerService>();
            var frames = Enumerable.Range(0, FrameCount).Select(_ => new FrameSample()).ToArray();
            var jobs = new ConcurrentQueue<JobSample>();
            var depths = new List<QueueSample>();
            using var process = Process.GetCurrentProcess();
            var resourcesBefore = Resources.Read(process);
            var started = Stopwatch.GetTimestamp();
            var startUtc = clock.GetUtcNow();
            using var sampling = CancellationTokenSource.CreateLinkedTokenSource(token);
            var sampler = Task.Run(async () =>
            {
                while (true)
                {
                    var lanes = await host.Ingress.ReadBacklogsAsync(sampling.Token).ConfigureAwait(false);
                    var causal = await host.ReadCausalBacklogAsync(sampling.Token).ConfigureAwait(false);
                    var optional = await host.ReadOptionalDispatchBacklogAsync(sampling.Token).ConfigureAwait(false);
                    var raw = host.Get<RawIngressState>().Snapshot;
                    process.Refresh();
                    var time = clock.GetUtcNow();
                    depths.Add(new(process.WorkingSet64, [
                        .. lanes.Select(lane => new LaneSample(lane.Lane, lane.ActiveWork?.Count ?? lane.PendingCount,
                            lane.ActiveWork?.Bytes ?? lane.PendingBytes, Age(lane.ActiveWork?.OldestUtc ?? lane.OldestPendingUtc))),
                        new("transient-dispatch", optional.Count, optional.Bytes, Age(optional.OldestUtc)),
                        new("raw-ingress", raw.PendingCount, raw.PendingBytes, Age(raw.OldestPendingUtc)),
                        new("causal-association", causal.Count, causal.Bytes, Age(causal.OldestUtc))
                    ]));

                    double Age(DateTimeOffset? due) => due is null ? 0 : Math.Max(0, (time - due.Value).TotalMilliseconds);
                    await Task.Delay(200, sampling.Token).ConfigureAwait(false);
                }
            }, token);
            try
            {
                var producer = Task.Run(async () =>
                {
                    for (var index = 0; index < frames.Length; index++)
                    {
                        var next = index * Cadence - Stopwatch.GetElapsedTime(started);
                        if (next > TimeSpan.Zero) await Task.Delay(next, token).ConfigureAwait(false);
                        var captured = await host.CaptureAsync(camera, startUtc + index * Cadence, token).ConfigureAwait(false);
                        frames[index].Capture.TrySetResult(captured);
                    }
                }, token);

                var rawWriter = Task.Run(async () =>
                {
                    foreach (var frame in frames)
                    {
                        var captured = await frame.Capture.Task.WaitAsync(token).ConfigureAwait(false);
                        await SiloInfrastructureFixture.SettleRawAdmissionsAsync(host.Services, token).ConfigureAwait(false);
                        frame.RawPublished.TrySetResult();
                        await host.AssertExactRawAsync(captured, token).ConfigureAwait(false);
                        frame.RawRead.TrySetResult(Stopwatch.GetTimestamp());
                    }
                }, token);
                var predictions = Task.Run(async () =>
                {
                    foreach (var frame in frames)
                    {
                        var captured = await frame.Capture.Task.WaitAsync(token).ConfigureAwait(false);
                        await frame.RawPublished.Task.WaitAsync(token).ConfigureAwait(false);
                        var lease = await host.ClaimAsync("standard", token).ConfigureAwait(false);
                        Assert.IsNotNull(lease);
                        Assert.AreEqual(captured.CaptureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
                        frame.Leased = Stopwatch.GetTimestamp();
                        await host.ProcessAsync(lease, token).ConfigureAwait(false);
                        frame.Processed = Stopwatch.GetTimestamp();
                        await frame.RawRead.Task.WaitAsync(token).ConfigureAwait(false);
                        frame.Satellite = await host.ReadViewAsync(captured, token).ConfigureAwait(false);
                        Assert.AreEqual(satellites, frame.Satellite is not null);
                        frame.ViewRead = Stopwatch.GetTimestamp();
                    }
                }, token);
                var detector = Task.Run(async () =>
                {
                    if (overload) await frames[ResumeTransientAtIndex - 1].Capture.Task.WaitAsync(token).ConfigureAwait(false);
                    foreach (var frame in frames)
                    {
                        var captured = await frame.Capture.Task.WaitAsync(token).ConfigureAwait(false);
                        frame.DetectorLane = await host.ReadTransientDispositionAsync(captured.CaptureId, token).ConfigureAwait(false);
                        if (frame.DetectorLane.State == "abandoned")
                        {
                            Assert.AreEqual("optional-pressure", frame.DetectorLane.Reason);
                            frame.Detection.TrySetResult(null);
                            continue;
                        }
                        await frame.RawRead.Task.WaitAsync(token).ConfigureAwait(false);
                        var lease = await host.ClaimAsync("transient", token).ConfigureAwait(false);
                        Assert.IsNotNull(lease);
                        Assert.AreEqual(captured.CaptureId, lease.Context.RawCapture.Manifest.Descriptor.Capture.CaptureId);
                        await host.ProcessAsync(lease, token).ConfigureAwait(false);
                        Assert.IsTrue(await transient.ProcessFrameAsync(token).ConfigureAwait(false));
                        var state = await host.Get<SqliteTransientRuntimeStore>().ReadCaptureRunAsync(captured.CaptureId, token)
                            .ConfigureAwait(false);
                        Assert.IsNotNull(state);
                        frame.DetectorRead = Stopwatch.GetTimestamp();
                        frame.Detection.TrySetResult(state);
                    }
                }, token);
                await coordinator.StartAsync(token).ConfigureAwait(false);
                var assessment = Task.Run(async () =>
                {
                    foreach (var frame in frames)
                    {
                        var state = await frame.Detection.Task.WaitAsync(token).ConfigureAwait(false);
                        if (!satellites || state is not { CandidateCount: > 0 }) continue;
                        var capture = await frame.Capture.Task.ConfigureAwait(false);
                        var stoppedAt = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetElapsedTime(stoppedAt) < DrainLimit)
                        {
                            var ids = await store.ReadAssessmentIdsAsync(capture.CaptureId, null, token).ConfigureAwait(false);
                            if (ids.Count != 0)
                            {
                                var read = await store.ReadAssessmentAsync(Assert.ContainsSingle(ids), token).ConfigureAwait(false);
                                Assert.IsNotNull(read);
                                Assert.AreEqual(CausalSatelliteCaptureV1.FromDescriptor(capture.Receipt.Manifest.Descriptor), read.Capture);
                                frame.Assessment = read.Reason;
                                frame.AssessmentRead = Stopwatch.GetTimestamp();
                                break;
                            }
                            await Task.Delay(50, token).ConfigureAwait(false);
                        }
                    }
                }, token);

                var contenders = contended ? RunContendersAsync(fit!, snapshot, token) : Task.CompletedTask;
                var workers = new[] { producer, rawWriter, predictions, detector, assessment, contenders };
                try
                {
                    await foreach (var completed in Task.WhenEach(workers).ConfigureAwait(false))
                        await completed.ConfigureAwait(false);
                }
                catch
                {
                    await deadline.CancelAsync().ConfigureAwait(false);
                    await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    throw;
                }
                var ended = Stopwatch.GetTimestamp();
                var drained = await host.Ingress.ReadBacklogsAsync(token).ConfigureAwait(false);
                Assert.IsTrue(drained.All(lane => (lane.ActiveWork?.Count ?? 0) == 0 && lane.QuarantineCount == 0));
                Assert.IsNull(await host.ClaimAsync("transient", token).ConfigureAwait(false));
                Assert.AreEqual(0L, (await host.ReadCausalBacklogAsync(token).ConfigureAwait(false)).Count);
                Assert.AreEqual(0L, host.Get<RawIngressState>().Snapshot.QuarantineCount);
                await sampling.CancelAsync().ConfigureAwait(false);
                await StopSamplerAsync().ConfigureAwait(false);
                var resourcesAfter = Resources.Read(process);
                var captures = await Task.WhenAll(frames.Select(frame => frame.Capture.Task)).ConfigureAwait(false);
                var rawReads = await Task.WhenAll(frames.Select(frame => frame.RawRead.Task)).ConfigureAwait(false);
                var detections = await Task.WhenAll(frames.Select(frame => frame.Detection.Task)).ConfigureAwait(false);
                var rows = frames.Select((frame, index) => CreateRow(frame, captures[index], rawReads[index],
                    detections[index], index, index + 1 == frames.Length ? null : captures[index + 1], satellites)).ToArray();
                var scored = rows.Skip(WarmUpCount).Take(FrameCount - WarmUpCount - 1).ToArray();
                var drainMilliseconds = Stopwatch.GetElapsedTime(captures[^1].Available, ended).TotalMilliseconds;
                var peakRss = Math.Max(resourcesBefore.Rss, Math.Max(resourcesAfter.Rss, depths.Max(sample => sample.Rss)));
                Assert.IsLessThanOrEqualTo(WorkingSetLimit, peakRss);
                Assert.IsLessThanOrEqualTo(DrainLimit.TotalMilliseconds, drainMilliseconds);
                Assert.IsTrue(rows.All(row => row.QueueWaitMilliseconds >= 0 && row.OverlayMilliseconds >= row.AdmissionMilliseconds));
                Assert.IsTrue(rows.All(row => row.NextArrivalMilliseconds is null or > 0));
                Assert.IsTrue(depths.SelectMany(sample => sample.Lanes).Where(lane => lane.Name == "causal-association")
                    .All(lane => lane.Count <= CausalSatelliteJournal.QueueCapacity));
                if (satellites && !overload)
                {
                    Assert.IsTrue(scored.Any(row => row.Renderable == true), "The W1 workload must exercise drawable satellite prediction.");
                    Assert.IsTrue(scored.Any(row => row.Result == nameof(CausalSatelliteReason.Compared)),
                        "The W1 workload must exercise causal comparison with the supplied measured pose.");
                }
                if (overload)
                {
                    var abandoned = rows[OptionalLaneLimit..ResumeTransientAtIndex];
                    Assert.IsTrue(abandoned.All(row => row.TransientLaneState == "abandoned" && row.TransientLaneReason == "optional-pressure" &&
                        row.DetectorMilliseconds is null && row.Result == "optional-pressure" && row.Missed == true));
                    Assert.AreEqual((long)OptionalLaneLimit, depths.SelectMany(sample => sample.Lanes).Where(lane => lane.Name == "transient-dispatch")
                        .Max(lane => lane.Count));
                    Assert.IsTrue(rows[ResumeTransientAtIndex..].All(row => row.TransientLaneState == "pending" && row.DetectorMilliseconds is not null));
                    var recovered = rows[ResumeTransientAtIndex + 2];
                    Assert.AreEqual(true, recovered.DetectorSucceeded);
                    Assert.IsTrue(recovered.DetectorMilliseconds < Math.Min(Cadence.TotalMilliseconds, recovered.NextArrivalMilliseconds!.Value));
                }
                if (contended)
                {
                    Assert.AreEqual(1, transport.Calls);
                    Assert.IsFalse(Directory.Exists(expiredIntent), "A retention sweep must reclaim expired incomplete work.");
                    foreach (var kind in new[] { "orbital-refresh", "planning", "orbital-status", "retention", "full-fit",
                        "space-weather-refresh", "space-weather-notice-update", "space-weather-notice-ack", "space-weather-notice-expiry" })
                        Assert.IsTrue(jobs.Any(job => job.Kind == kind && rows.Any(row => row.ArrivalMilliseconds < job.End &&
                            row.ArrivalMilliseconds + row.OverlayMilliseconds > job.Start)), $"No observed live result overlap for {kind}.");
                }

                var evidence = new
                {
                    arm,
                    source = typeof(SatelliteCadenceContentionPerformanceTests).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
                    environment = new
                    {
                        RuntimeInformation.OSDescription,
                        RuntimeInformation.ProcessArchitecture,
                        RuntimeInformation.FrameworkDescription,
                        Environment.ProcessorCount,
                        ServerGc = System.Runtime.GCSettings.IsServerGC
                    },
                    snapshot,
                    input.Time.EarthOrientationSha256,
                    input.Time.LeapSecondsSha256,
                    SceneSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(scenario),
                    OpticsSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(profile.Rig.Optics),
                    ProfileSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(profile),
                    FitCatalogSha256 = SatelliteCadenceFit.Catalog.Metadata.Checksum,
                    FrameCount,
                    WarmUpCount,
                    Scored = scored.Length,
                    NominalMilliseconds = Cadence.TotalMilliseconds,
                    ShutterMilliseconds = Shutter.TotalMilliseconds,
                    RawBytes = captures.Sum(frame => frame.Receipt.Manifest.Descriptor.Layout.ByteLength),
                    LocalFixtureVersionPuts = host.Objects.Puts,
                    LocalFixtureVersionBytes = host.Objects.BytesStored,
                    ArrivalFramesPerSecond = (FrameCount - 1) / ((rows[^1].ArrivalMilliseconds - rows[0].ArrivalMilliseconds) / 1000),
                    Overlay = Distribution(scored.Select(row => row.OverlayMilliseconds)),
                    Complete = Distribution(scored.Where(row => row.Complete).Select(row => row.RequiredMilliseconds!.Value)),
                    DeadlineMisses = scored.Count(row => row.Missed == true),
                    MaximumShutterStartSlipMilliseconds = rows.Max(row => row.StartSlipMilliseconds),
                    DrainMilliseconds = drainMilliseconds,
                    WorkingSetLimit,
                    PeakRss = peakRss,
                    ResourcesBefore = resourcesBefore,
                    ResourcesAfter = resourcesAfter,
                    Lanes = depths.SelectMany(sample => sample.Lanes).GroupBy(lane => lane.Name)
                        .Select(lane => new LaneSample(lane.Key, lane.Max(sample => sample.Count), lane.Max(sample => sample.Bytes), lane.Max(sample => sample.OldestMilliseconds))),
                    QueueSamples = depths.Count,
                    TransientRetainedAtDrain = (await host.Get<ITransientCandidateJournal>().ReadBacklogAsync(token).ConfigureAwait(false)).ActiveCount,
                    Jobs = jobs.OrderBy(job => job.Start).ToArray(),
                    Rows = rows
                };
                var directory = Environment.GetEnvironmentVariable("HVO_SATELLITE_CADENCE_EVIDENCE_DIR") ?? TestContext.TestRunDirectory!;
                Directory.CreateDirectory(directory);
                var report = Path.Combine(directory, $"satellite-cadence-contention-{arm}.json");
                await File.WriteAllBytesAsync(report, JsonSerializer.SerializeToUtf8Bytes(evidence, Json), token).ConfigureAwait(false);
                TestContext.WriteLine($"{arm}: {scored.Length} scored, {evidence.DeadlineMisses} missed, peak RSS={peakRss}, drain={drainMilliseconds:F1} ms. Evidence: {report}");
            }
            finally
            {
                transport.Gate.Release();
                await sampling.CancelAsync().ConfigureAwait(false);
                await StopSamplerAsync().ConfigureAwait(false);
                await coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            async Task StopSamplerAsync()
            {
                try { await sampler.ConfigureAwait(false); }
                catch (OperationCanceledException) when (sampling.IsCancellationRequested) { }
            }

            async Task RunContendersAsync(SatelliteCadenceFit calibration, string installed, CancellationToken ct)
            {
                var refresh = RunJobAsync("orbital-refresh", async () =>
                {
                    var result = await host.Get<OrbitalElementsRefreshJob>()
                        .ExecuteAsync("cadence-http-429", OrbitalAttemptTrigger.Scheduled, clock.GetUtcNow(), ct).ConfigureAwait(false);
                    StringAssert.StartsWith(result.Detail, "orbital.provider-http-429", StringComparison.Ordinal);
                    return result.Detail;
                });
                try
                {
                    await transport.Gate.Entered.Task.WaitAsync(ct).ConfigureAwait(false);
                    var core = frames.Select((frame, index) => (frame, index)).Take(FrameCount - 1);
                    foreach (var (frame, index) in core)
                    {
                        await frame.Capture.Task.WaitAsync(ct).ConfigureAwait(false);
                        if (index == 3) transport.Gate.Release();
                        var search = RunJobAsync("planning", async () =>
                        {
                            var request = await host.SearchRequestAsync(index, ct, string.Join(',', input.Snapshot.ObjectIdentities.Select(identity => identity.CatalogNumber))).ConfigureAwait(false);
                            var result = await host.Get<ICameraAgentSatellitePlanner>().SearchAsync(request, ct).ConfigureAwait(false);
                            Assert.AreEqual(CameraAgentSatellitePlanningOutcome.Ready, result.Outcome, result.Message);
                            var prediction = result.Value!.Prediction;
                            Assert.AreEqual(installed, prediction.SnapshotManifestSha256);
                            Assert.IsTrue(prediction.PropagationEvaluations > 0);
                            return FormattableString.Invariant($"{prediction.Status}/{prediction.Reason}, {prediction.EvaluatedObjects} objects, {prediction.PropagationEvaluations} evaluations, {prediction.ReturnedProducts} passes");
                        });
                        var orbitalStatus = RunJobAsync("orbital-status", async () =>
                        {
                            var view = await host.ReadOrbitalStatusAsync(ct).ConfigureAwait(false);
                            Assert.AreEqual(installed, view.Manifest?.ManifestSha256);
                            return view.Status.ProviderHalt is { } halt ? $"{view.Status.Reason}/{halt.HttpStatusCode}" : view.Status.Reason;
                        });
                        var retention = RunJobAsync("retention", async () =>
                        {
                            var outcome = await host.Get<SiloRetentionWorker>().RunAsync(ct).ConfigureAwait(false);
                            Assert.IsFalse(outcome is "awaiting-storage" or "deletion-unsupported", outcome);
                            return outcome;
                        });
                        var alignment = index == WarmUpCount ? RunJobAsync("full-fit", async () =>
                        {
                            var proposal = await calibration.RunAsync(ct).ConfigureAwait(false);
                            Assert.IsTrue(proposal.Result.IsAccepted, proposal.Result.Reason);
                            Assert.HasCount(1, proposal.Result.Validations);
                            return $"{proposal.Result.Status}/{proposal.Result.IdentitySha256}";
                        }) : Task.CompletedTask;
                        var notices = weather!.RunAsync(index, host, clock, RunJobAsync, ct);
                        await Task.WhenAll(search, orbitalStatus, notices, retention, alignment).ConfigureAwait(false);
                    }
                    await refresh.ConfigureAwait(false);
                    var halted = await host.ReadOrbitalStatusAsync(ct).ConfigureAwait(false);
                    Assert.AreEqual(429, halted.Status.ProviderHalt?.HttpStatusCode);
                    Assert.AreEqual(installed, halted.Status.CurrentManifestSha256);
                }
                finally
                {
                    transport.Gate.Release();
                    try { await refresh.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
            }

            Task RunJobAsync(string kind, Func<Task<string>> action) => Task.Run(async () =>
            {
                var begin = Offset(Stopwatch.GetTimestamp());
                var state = await action().ConfigureAwait(false);
                jobs.Enqueue(new(kind, begin, Offset(Stopwatch.GetTimestamp()), state));
            }, token);

            double Offset(long timestamp) => Stopwatch.GetElapsedTime(started, timestamp).TotalMilliseconds;

            Row CreateRow(FrameSample frame, Captured capture, long rawRead, TransientCaptureRunState? detection,
                int index, Captured? next, bool requiredSatellites)
            {
                var explicitReason = frame.DetectorLane!.Reason ?? frame.Assessment?.ToString() ??
                    (detection?.CausalSucceeded == true && detection.CandidateCount == 0 ? "no-candidate" :
                        detection?.CausalSucceeded == true ? "assessment-missing" : "detector-incomplete");
                var complete = detection?.CausalSucceeded == true && (!requiredSatellites ||
                    frame.Satellite is { Status: "Complete" } status && (status.TrackCount == 0 || status.Renderable) &&
                    (detection.CandidateCount == 0 || frame.Assessment == CausalSatelliteReason.Compared));
                var resultAt = Math.Max(frame.ViewRead, Math.Max(frame.DetectorRead ?? 0, frame.AssessmentRead ?? 0));
                var latency = Stopwatch.GetElapsedTime(capture.Available, resultAt).TotalMilliseconds;
                var nextGap = next is null ? (double?)null : Stopwatch.GetElapsedTime(capture.Available, next.Available).TotalMilliseconds;
                var missed = nextGap is null ? (bool?)null : !complete || latency >= Math.Min(Cadence.TotalMilliseconds, nextGap.Value);
                return new(index + 1, capture.CaptureId, capture.RawId, capture.RawSha256, capture.Timing.ExposureStartedUtc,
                    (capture.Timing.ExposureStartedUtc - (startUtc + index * Cadence)).TotalMilliseconds,
                    (capture.Timing.ExposureEndedUtc - capture.Timing.ExposureStartedUtc).TotalMilliseconds,
                    (capture.Timing.ReadoutCompletedUtc - capture.Timing.ExposureEndedUtc).TotalMilliseconds, Offset(capture.Available),
                    nextGap, Elapsed(capture.Admitted), Elapsed(rawRead),
                    Stopwatch.GetElapsedTime(capture.Admitted, frame.Leased).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(frame.Leased, frame.Processed).TotalMilliseconds, Elapsed(frame.ViewRead),
                    frame.DetectorRead is { } detectorAt ? Elapsed(detectorAt) : null, detection?.CausalSucceeded, detection?.CandidateCount ?? 0,
                    frame.DetectorLane.State, frame.DetectorLane.Reason, frame.Satellite?.Status, frame.Satellite?.Reason,
                    frame.Satellite?.Renderable, frame.Satellite?.TrackCount, explicitReason,
                    frame.AssessmentRead is { } causalAt ? Elapsed(causalAt) : null, complete, complete ? latency : null, missed);

                double Elapsed(long timestamp) => Stopwatch.GetElapsedTime(capture.Available, timestamp).TotalMilliseconds;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<VirtualTransientScenarioDefinition> CreateSceneAsync(CaptureSatelliteFixture input, CancellationToken token)
    {
        var interval = new OrbitalUtcInterval(Epoch, Epoch.AddSeconds(75));
        var plan = input.Input.Plan;
        var track = Assert.ContainsSingle((await new OrbitalPredictionEngine(input.Time).PredictExposureAsync(new(
            new(OrbitalPredictionUse.Diagnostic, input.Snapshot, new([new(CelesTrakGpSource.DatasetKey, 0)]), interval,
                [new("norad", CatalogNumber)], plan.Observer, plan.Model, new(1, 90, 8192, 1, 1, 1024, 5000, 1, .2)),
            plan.Geometry, plan.Timing with { Exposure = interval }), token).ConfigureAwait(false)).Products);
        Assert.AreEqual(OrbitalExecutionStatus.Complete, track.Status);
        var count = Math.Min(96, track.Samples.Count);
        Assert.IsGreaterThan(1, count);
        return new()
        {
            ScenarioId = "satellite-cadence-contention-v1",
            EpochUtc = Epoch,
            TemporalSampleCount = 32,
            SkyTracks = [new()
            {
                PrimitiveId = "iss-synthetic-brightness",
                Keyframes = Enumerable.Range(0, count).Select(index => track.Samples[index * (track.Samples.Count - 1) / (count - 1)])
                    .Select(sample => new VirtualTransientSkyKeyframe
                    {
                        OffsetSeconds = (sample.Utc - Epoch).TotalSeconds,
                        AltitudeDegrees = sample.Horizontal.AltitudeDegrees,
                        AzimuthDegrees = sample.Horizontal.AzimuthDegrees,
                        Magnitude = -6,
                        AngularWidthDegrees = .3
                    }).ToArray()
            }]
        };
    }

    private static object Distribution(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return new { Count = ordered.Length, P50 = Percentile(.5), P95 = Percentile(.95), Maximum = Percentile(1) };
        double? Percentile(double probability) => ordered.Length == 0 ? null : ordered[(int)Math.Ceiling(probability * ordered.Length) - 1];
    }

    private sealed class FrameSample
    {
        internal TaskCompletionSource<Captured> Capture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RawPublished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<long> RawRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<TransientCaptureRunState?> Detection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Leased { get; set; }
        internal long Processed { get; set; }
        internal long ViewRead { get; set; }
        internal long? DetectorRead { get; set; }
        internal LaneDisposition? DetectorLane { get; set; }
        internal CaptureSatelliteStatusV1? Satellite { get; set; }
        internal CausalSatelliteReason? Assessment { get; set; }
        internal long? AssessmentRead { get; set; }
    }

    private sealed record QueueSample(long Rss, LaneSample[] Lanes);
    private sealed record LaneSample(string Name, long Count, long Bytes, double OldestMilliseconds);
    private sealed record JobSample(string Kind, double Start, double End, string Outcome);

    private sealed record Row(int Ordinal, Guid CaptureId, Guid RawArtifactId, string RawSha256, DateTimeOffset ShutterUtc,
        double StartSlipMilliseconds, double ShutterMilliseconds, double ReadoutMilliseconds, double ArrivalMilliseconds,
        double? NextArrivalMilliseconds, double AdmissionMilliseconds, double ExactRawMilliseconds, double QueueWaitMilliseconds,
        double StandardMilliseconds, double OverlayMilliseconds, double? DetectorMilliseconds, bool? DetectorSucceeded, int Candidates,
        string TransientLaneState, string? TransientLaneReason, string? SatelliteStatus, string? SatelliteReason, bool? Renderable,
        int? Tracks, string Result, double? AssessmentMilliseconds, bool Complete, double? RequiredMilliseconds, bool? Missed);

    private sealed record Resources(double CpuMilliseconds, long Allocated, long Rss, long Heap, long LohSize,
        Dictionary<string, long> Io)
    {
        internal static Resources Read(Process process)
        {
            process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            var io = File.ReadLines("/proc/self/io").Select(line => line.Split(':', 2))
                .ToDictionary(pair => pair[0], pair => long.Parse(pair[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);
            return new(process.TotalProcessorTime.TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: true),
                process.WorkingSet64, gc.HeapSizeBytes, gc.GenerationInfo[3].SizeAfterBytes, io);
        }
    }
}
