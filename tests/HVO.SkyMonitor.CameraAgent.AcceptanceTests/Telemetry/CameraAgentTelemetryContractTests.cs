using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Replay;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.CameraAgent.Common.Environmental;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Telemetry;

[TestClass]
[SuppressMessage("Performance", "CA1515", Justification = "MSTest discovers public test classes.")]
[TestProperty("Area", "Telemetry")]
[TestCategory("Unit")]
[DoNotParallelize]
public sealed class CameraAgentTelemetryContractTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string Canary = "private-job/2026-01-01/select-user-1234";
    private const int OtlpFlushTimeoutMilliseconds = 17_000;
    private static readonly TimeSpan OtlpHttpTimeout = TimeSpan.FromSeconds(15);
    private static readonly string[] Forbidden =
        ["job.id", "artifact.id", "file.path", "object.key", "db.statement", "db.query.text", "timestamp",
         "user.id", "enduser.id", "correlation.id", "trace.id", "url.path", "http.route", "server.address", "variant", "recipe", "step"];
    private static readonly double[] Seconds = [0.001, 0.005, 0.025, 0.1, 0.25, 1, 5, 15, 60, 300, double.PositiveInfinity];
    private const string SmallBodyAttempts = "hvo.small_bodies.refresh.attempts";
    private static readonly string[] SmallBodyInstruments = [SmallBodyAttempts, "hvo.small_bodies.refresh.duration"];
    private const string ArchivePrefixLag = "camera_agent.silo.archive.prefix.lag";
    private const string ArchiveOldestDueAge = "camera_agent.silo.archive.receipt.oldest_due.age";
    private const string ArchiveExactVersionMisses = "camera_agent.silo.archive.exact_version.misses";
    private const string ArchiveReadDuration = "camera_agent.silo.archive.read.duration";
    private static readonly string[] ArchiveVerificationInstruments =
    [
        ArchivePrefixLag, ArchiveOldestDueAge, ArchiveExactVersionMisses, ArchiveReadDuration,
        "camera_agent.silo.archive.publication_lock.wait.duration"
    ];

    private static readonly string[] SiloPhases = ["stage", "p1", "p2", "p3", "p4", "release", "open"];
    private static readonly string[] SiloOperations = ["PutObject", "GetObject", "HeadObject", "ListObjectsV2"];

    private static readonly string[] SiloPublicationInstruments =
    [
        "camera_agent.workload.silo_publish.phase.duration",
        "camera_agent.workload.silo_publish.object.requests",
        "camera_agent.workload.silo_publish.sqlite.opens"
    ];

    [TestMethod]
    [DataRow("Baseline")]
    [DataRow("Enabled")]
    public async Task RegisteredProducersExportBoundedPointsAndExplicitTimeBuckets(string mode)
    {
        var instruments = new ConcurrentDictionary<Instrument, byte>();
        using var registry = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name.StartsWith("HVO.SkyMonitor.CameraAgent.", StringComparison.Ordinal))
                    instruments.TryAdd(instrument, 0);
            }
        };
        registry.Start();
        using var exporter = new SnapshotExporter();
        using var reader = new BaseExportingMetricReader(exporter);
        var host = new TelemetryWorkload();
        await using var lifetime = host.ConfigureAwait(false);
        // A standalone Prometheus-only deployment must subscribe to the same application producers.
        await host.InitializeAsync("small", mode, "", services =>
            services.AddOpenTelemetry().WithMetrics(m => m.AddReader(reader))).ConfigureAwait(false);
        ActivateProducers(host.Services);
        var tags = new TagList();
        foreach (var key in Forbidden) tags.Add(key, Canary);

        // Exercise the actual instrument objects including dormant/replay-only producers. Future
        // synchronous instrument kinds require a producer here instead of silently escaping the test.
        using var source = new ActivitySource("HVO.SkyMonitor.CameraAgent.RawIngress");
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        using var sampled = source.StartActivity("record-measurements", ActivityKind.Internal, parent);
        Assert.IsTrue(sampled?.Recorded);
        var expected = new List<Instrument>();
        foreach (var instrument in instruments.Keys)
        {
            if (instrument.IsObservable || mode == "Baseline" && instrument.Meter.Name == CameraAgentWorkloadTelemetry.MeterName) continue;
            switch (instrument)
            {
                case Counter<long> counter:
                    counter.Add(1, tags);
                    if (counter.Name == SmallBodyAttempts)
                        counter.Add(1, new KeyValuePair<string, object?>("outcome", nameof(SmallBodyRefreshOutcome.Activated)));
                    if (counter.Name == ArchiveExactVersionMisses)
                        counter.Add(1, new KeyValuePair<string, object?>("kind", "journal"));
                    break;
                case UpDownCounter<long> counter: counter.Add(1, tags); break;
                case Histogram<int> histogram: histogram.Record(1, tags); break;
                case Histogram<long> histogram: histogram.Record(1, tags); break;
                case Histogram<double> histogram:
                    histogram.Record(1, tags);
                    if (histogram.Name == ArchiveReadDuration)
                        histogram.Record(1, new KeyValuePair<string, object?>("kind", "profile"));
                    break;
                default: Assert.Fail($"Unaudited instrument {instrument.Name}: {instrument.GetType().Name}"); break;
            }
            expected.Add(instrument);
        }

        host.Services.GetRequiredService<DeploymentLocationTelemetry>().Record(Canary, Canary, TimeSpan.FromSeconds(1));
        host.Services.GetRequiredService<CaptureProcessingTelemetry>().RecordRecovered(AgentCore.FrameArtifactRole.Preview, Canary);

        var environment = host.Services.GetRequiredService<EnvironmentalAcquisitionTelemetry>();
        var snapshot = new LocalEnvironmentalObservationSnapshot(0, 0, 0, null, DateTimeOffset.UnixEpoch);
        environment.RecordCommit(Canary, Canary, 1, TimeSpan.Zero, snapshot);
        environment.RecordCommit(EnvironmentalObservationSchemaVersions.V3, "Duplicate", 1, TimeSpan.Zero, snapshot);

        // Exercise the configured lane dimension beyond its per-stream budget and require the SDK
        // to aggregate excess combinations into overflow without losing the measurements.
        var lanes = host.Services.GetRequiredService<CaptureLaneTelemetry>();
        for (var i = 0; i < 160; i++) lanes.RecordWakeup($"configured-{i}", true, true);
        if (mode == "Enabled")
        {
            foreach (var phase in SiloPhases)
            {
                using var measurement = CameraAgentWorkloadTelemetry.BeginSiloPhase(phase);
                foreach (var operation in SiloOperations)
                    CameraAgentWorkloadTelemetry.RecordSiloRequest(operation);
                CameraAgentWorkloadTelemetry.RecordSiloSqliteOpen();
            }
        }

        Assert.IsTrue(reader.Collect(3000));
        if (mode == "Enabled")
        {
            foreach (var phase in SiloPhases)
            {
                Assert.Contains(point => Equals(point.Tags.GetValueOrDefault("phase"), phase),
                    exporter.Points[SiloPublicationInstruments[0]]);
                foreach (var operation in SiloOperations)
                    Assert.Contains(point => Equals(point.Tags.GetValueOrDefault("phase"), phase) &&
                        Equals(point.Tags.GetValueOrDefault("operation"), operation), exporter.Points[SiloPublicationInstruments[1]]);
                Assert.Contains(point => Equals(point.Tags.GetValueOrDefault("phase"), phase),
                    exporter.Points[SiloPublicationInstruments[2]]);
            }
        }
        else
        {
            foreach (var name in SiloPublicationInstruments)
                Assert.IsFalse(exporter.Points.ContainsKey(name));
        }

        Assert.IsTrue(exporter.Points[SmallBodyAttempts].Any(point =>
            Equals(point.Tags.GetValueOrDefault("outcome"), nameof(SmallBodyRefreshOutcome.Activated))));
        Assert.Contains(point => Equals(point.Tags.GetValueOrDefault("kind"), "journal"), exporter.Points[ArchiveExactVersionMisses]);
        Assert.Contains(point => Equals(point.Tags.GetValueOrDefault("kind"), "profile"), exporter.Points[ArchiveReadDuration]);
        Assert.AreEqual(0, exporter.ExemplarsWithTraceId, "Sampled measurements must not export exemplars with trace IDs.");
        foreach (var instrument in expected)
        {
            Assert.IsTrue(exporter.Points.TryGetValue(instrument.Name, out var points), instrument.Name);
            Assert.IsFalse(points.Any(point => point.Tags.Any(tag => Forbidden.Contains(tag.Key) || Equals(Canary, tag.Value))), instrument.Name);
            if (instrument.Unit is "s" or "ms" && instrument.GetType().GetGenericTypeDefinition() == typeof(Histogram<>))
                CollectionAssert.AreEqual(Seconds.Select(b => instrument.Unit == "s" ? b : b * 1000).ToArray(),
                    points[0].Bounds, instrument.Name);
        }
        var census = instruments.Keys.Select(i => (Meter: i.Meter.Name, Instrument: i.Name)).Distinct().ToArray();
        Assert.HasCount(178, census.Where(i => i.Instrument != "causal_satellite.journal.degraded"),
            "Reconcile every added or removed instrument with the documented census.");
        CollectionAssert.IsSubsetOf(SiloPublicationInstruments,
            census.Where(i => i.Meter == CameraAgentWorkloadTelemetry.MeterName).Select(static i => i.Instrument).ToArray());
        CollectionAssert.IsSubsetOf(ArchiveVerificationInstruments,
            census.Where(i => i.Meter == CaptureProcessingTelemetry.MeterName).Select(static i => i.Instrument).ToArray());
        Assert.IsInstanceOfType<ObservableGauge<long>>(instruments.Keys.Single(i => i.Name == ArchivePrefixLag));
        Assert.IsInstanceOfType<ObservableGauge<double>>(instruments.Keys.Single(i => i.Name == ArchiveOldestDueAge));
        foreach (var gauge in new[] { ArchivePrefixLag, ArchiveOldestDueAge })
        {
            Assert.HasCount(1, exporter.Points[gauge]);
            Assert.HasCount(0, exporter.Points[gauge][0].Bounds);
            Assert.HasCount(0, exporter.Points[gauge][0].Tags);
        }
        CollectionAssert.AreEquivalent(SmallBodyInstruments,
            census.Where(i => i.Meter == SmallBodyRefreshService.MeterName).Select(static i => i.Instrument).ToArray());
        var meters = expected.Select(i => i.Meter.Name["HVO.SkyMonitor.CameraAgent.".Length..]).Distinct().ToArray();
        string[] always = ["Automation", "Calibration", "Capture", "CaptureControl", "CaptureLanes", "CausalSatellite",
            "DeploymentLocation", "EnvironmentalAcquisition", "Notifications", "Operator", "OrbitalElements", "ProcessingGraph",
            "RawIngress", "ReplayRunner", "SmallBodies", "SpaceWeather", "Transients"];
        CollectionAssert.AreEquivalent(mode == "Enabled" ? always.Append("Workload").ToArray() : always, meters);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "gc.heap.generation", "cpu.mode", "gc.generation", "http.response.status_code",
            "aspnetcore.routing.match_status", "aspnetcore.routing.is_fallback", "operation", "outcome", "event",
            "mode", "cadence", "regime", "reason", "segment", "root", "result", "phase", "lane", "required", "role",
            "state", "execution.class", "kind", "source", "boundary", "trigger", "schema", "observation_kind",
            "association_status", "disposition", "product", "family", "scope", "direction", "stage", "test", "otel.metric.overflow"
        };
        foreach (var entry in exporter.Points)
            foreach (var point in entry.Value)
                Assert.IsTrue(point.Tags.All(tag => allowed.Contains(tag.Key) && !Equals(Canary, tag.Value)), entry.Key);
        foreach (var group in instruments.Keys.GroupBy(i => i.Meter.Name).OrderBy(g => g.Key))
            TestContext.WriteLine($"{group.Key}: {string.Join(", ", group.Select(i => i.Name).Distinct().Order())}");
        var wakeups = exporter.Points["camera_agent.lanes.wakeups"];
        Assert.IsTrue(wakeups.Count is >= 64 and <= 66, $"Configured points: {wakeups.Count}");
        Assert.IsTrue(wakeups.Any(p => p.Tags.ContainsKey("otel.metric.overflow")));
        Assert.AreEqual(161L, wakeups.Sum(p => p.Sum));
        Assert.IsTrue(exporter.Points["skymonitor.cameraagent.deployment_location.operations"].Any(
            point => Equals(point.Tags.GetValueOrDefault("operation"), "other") && Equals(point.Tags.GetValueOrDefault("outcome"), "other")));
        var commits = exporter.Points["skymonitor.environment.local.journal.commits"];
        Assert.IsTrue(commits.Any(p => Equals(p.Tags.GetValueOrDefault("schema"), "other") && Equals(p.Tags.GetValueOrDefault("outcome"), "other")));
        Assert.IsTrue(commits.Any(p => Equals(p.Tags.GetValueOrDefault("schema"), EnvironmentalObservationSchemaVersions.V3) &&
            Equals(p.Tags.GetValueOrDefault("outcome"), "Duplicate")));
        Assert.IsTrue(exporter.Points["dotnet.gc.last_collection.heap.size"].Any(point => point.Tags.ContainsKey("gc.heap.generation")));
        Assert.IsTrue(exporter.Points["camera_agent.processing.recovered"].Any(point => point.Tags.ContainsKey("role")));
        Assert.IsFalse(exporter.Points.ContainsKey("camera_agent.workload.duration") && mode == "Baseline");

        // Stream admission is a second bound, independent of the per-stream combination limit.
        using var excess = new Meter("HVO.SkyMonitor.CameraAgent.Capture");
        for (var i = 0; i < 550; i++) excess.CreateCounter<long>($"probe.stream.{i}").Add(1);
        Assert.IsTrue(reader.Collect(3000));
        Assert.IsTrue(exporter.Points.ContainsKey("probe.stream.0"));
        Assert.IsFalse(exporter.Points.ContainsKey("probe.stream.549"));
        Assert.IsLessThanOrEqualTo(512, exporter.Points.Count);
    }

    private static void ActivateProducers(IServiceProvider services)
    {
        var camera = typeof(DeploymentLocationTelemetry).Assembly;
        var assemblies = new[] { camera, typeof(CameraAgentOperatorTelemetry).Assembly, typeof(LocalReplayRunnerClient).Assembly };
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()))
        {
            if (type.GetFields(BindingFlags.NonPublic | BindingFlags.Static).Any(f => f.FieldType == typeof(Meter)))
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            if (type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Any(f => f.FieldType == typeof(Meter)) ||
                type.Name == "CaptureTelemetryMetricsRecorder")
                _ = services.GetService(type);
        }
    }

    private sealed record Point(Dictionary<string, object?> Tags, double[] Bounds, long Sum);

    private sealed class SnapshotExporter : BaseExporter<Metric>
    {
        internal Dictionary<string, List<Point>> Points { get; } = new(StringComparer.Ordinal);

        internal int ExemplarsWithTraceId { get; private set; }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            Points.Clear();
            ExemplarsWithTraceId = 0;
            foreach (var metric in batch)
            {
                var result = new List<Point>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var tag in point.Tags) tags.Add(tag.Key, tag.Value);
                    if (point.TryGetExemplars(out var exemplars))
                        foreach (var exemplar in exemplars)
                            if (exemplar.TraceId != default) ExemplarsWithTraceId++;
                    var bounds = new List<double>();
                    if (metric.MetricType == MetricType.Histogram)
                        foreach (var bucket in point.GetHistogramBuckets()) bounds.Add(bucket.ExplicitBound);
                    result.Add(new Point(tags, bounds.ToArray(), metric.MetricType == MetricType.LongSum ? point.GetSumLong() : 0));
                }
                Points[metric.Name] = result;
            }
            return ExportResult.Success;
        }
    }

    [TestMethod]
    [DataRow("Baseline")]
    [DataRow("Enabled")]
    public async Task ShippedReadersAndSamplerHonorTheirOperationalLimits(string mode)
    {
        var host = new TelemetryWorkload();
        await using var lifetime = host.ConfigureAwait(false);
        Sampler? sampler = null;
        await host.InitializeAsync("small", mode, "", services => services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.ConfigureSampler((_, configured) => sampler = configured))).ConfigureAwait(false);
        ActivateProducers(host.Services);
        Assert.IsNotNull(sampler);
        using var source = new ActivitySource("HVO.SkyMonitor.CameraAgent.RawIngress");
        foreach (var remote in new[] { false, true })
            foreach (var recorded in new[] { false, true })
            {
                var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(),
                    recorded ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None, isRemote: remote);
                using var span = source.StartActivity("sample", ActivityKind.Internal, parent);
                Assert.AreEqual(recorded && !remote, span?.Recorded ?? false);
            }
        var rootPolicy = new TraceIdRatioBasedSampler(0.01);
        var sampled = 0;
        for (var i = 0; i < 2048; i++)
        {
            var bytes = SHA256.HashData(BitConverter.GetBytes(i));
            var id = ActivityTraceId.CreateFromBytes(bytes.AsSpan(0, 16));
            var input = new SamplingParameters(default, id, "root", ActivityKind.Internal, null, null);
            var decision = sampler.ShouldSample(input).Decision;
            Assert.AreEqual(rootPolicy.ShouldSample(input).Decision, decision, $"Root trace {id}");
            if (decision == SamplingDecision.RecordAndSample) sampled++;
        }
        Assert.IsTrue(sampled is >= 10 and <= 35, $"Sampled {sampled}/2048 deterministic root trace IDs.");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HVO.SkyMonitor.v9.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        var config = await File.ReadAllTextAsync(Path.Combine(root.FullName, "deploy/observability/cameraagent/prometheus.yml")).ConfigureAwait(false);
        var active = config.Split('\n').Select(line => line.Trim()).Where(line => !line.StartsWith('#')).ToArray();
        CollectionAssert.Contains(active, "scrape_interval: 30s");
        CollectionAssert.Contains(active, "scrape_timeout: 5s");
        CollectionAssert.Contains(active, "sample_limit: 16000");
        CollectionAssert.Contains(active, "body_size_limit: 4MB");
        using var client = await host.CreateClientAsync().ConfigureAwait(false);
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "caller-supplied-private-244");
        using var missing = await client.GetAsync(new Uri("/api/unknown/private-job-244?user=private-user-244", UriKind.Relative)).ConfigureAwait(false);
        var scrape = await client.GetStringAsync(new Uri("/metrics", UriKind.Relative)).ConfigureAwait(false);
        Assert.IsFalse(scrape.Contains("private-job-244", StringComparison.Ordinal));
        Assert.IsFalse(scrape.Contains("private-user-244", StringComparison.Ordinal));
        Assert.IsFalse(scrape.Contains("caller-supplied-private-244", StringComparison.Ordinal));
        Assert.IsTrue(scrape.Split('\n').Any(line => line.StartsWith("http_server_request_duration_seconds_bucket{", StringComparison.Ordinal) &&
            line.Contains("http_response_status_code=", StringComparison.Ordinal) && line.Contains("le=\"0.001\"", StringComparison.Ordinal)));
        var lines = scrape.Split('\n');
        var sampleCount = lines.Count(line => line.Length > 0 && line[0] != '#');
        TestContext.WriteLine($"Authenticated {mode} scrape samples: {sampleCount}/4000.");
        Assert.IsTrue(sampleCount is > 0 and <= 4000);
        foreach (var gauge in new[] { ArchivePrefixLag, ArchiveOldestDueAge })
        {
            var familyPrefix = gauge.Replace('.', '_');
            var type = lines.Single(line => line.StartsWith("# TYPE " + familyPrefix, StringComparison.Ordinal)).Split(' ');
            Assert.AreEqual("gauge", type[3], gauge);
            Assert.AreEqual(1, lines.Count(line => line.StartsWith(familyPrefix, StringComparison.Ordinal)), gauge);
        }
    }

    [TestMethod]
    [Timeout(45_000)]
    public async Task TraceQueueDropsContinuedOverloadAndRecoversAfterCollectorStall()
    {
        const int queueSize = 2048;
        const int offeredSpans = 4096;
        var receiver = new OtlpTestReceiver();
        await using var receiverLifetime = receiver.ConfigureAwait(false);
        await receiver.StartAsync().ConfigureAwait(false);
        var host = new TelemetryWorkload();
        await using var hostLifetime = host.ConfigureAwait(false);
        var optionsUsedByExporters = new ConcurrentBag<OtlpExporterOptions>();
        await host.InitializeAsync("small", "Enabled", receiver.Endpoint, services =>
            ConfigureLoopbackOtlpExporters(services, optionsUsedByExporters)).ConfigureAwait(false);
        var batch = optionsUsedByExporters.Single(o => o.ExportProcessorType == ExportProcessorType.Batch);
        Assert.AreEqual(queueSize, batch.BatchExportProcessorOptions.MaxQueueSize);
        Assert.AreEqual(512, batch.BatchExportProcessorOptions.MaxExportBatchSize);
        Assert.AreEqual(5000, batch.BatchExportProcessorOptions.ExporterTimeoutMilliseconds);
        Assert.AreEqual(5000, batch.TimeoutMilliseconds);

        long dropped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "otel.sdk.experimental" &&
                instrument.Name == "otel.sdk.processor.span.processed")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "error.type" && tag.Value is "queue_full")
                    Interlocked.Add(ref dropped, count);
            }
        });
        listener.Start();

        var tracer = host.Services.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource("HVO.SkyMonitor.CameraAgent.RawIngress");
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        const string warmupSpan = "telemetry-overload-warmup";
        var warmed = receiver.ExpectTrace(warmupSpan);
        OfferSpans(1, warmupSpan);
        Assert.IsTrue(tracer.ForceFlush(OtlpFlushTimeoutMilliseconds), "The warm-up span must flush.");
        await warmed.WaitAsync(OtlpHttpTimeout).ConfigureAwait(false);

        receiver.Stall();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        OfferSpans(1);
        var flush = Task.Run(() => tracer.ForceFlush(OtlpFlushTimeoutMilliseconds));
        long overloadDrops;
        try
        {
            var held = await receiver.WaitForStalledTraceAsync(deadline.Token).ConfigureAwait(false);
            Assert.AreEqual(0L, Volatile.Read(ref dropped), "The warm-up and seed spans fit in the queue.");
            OfferSpans(offeredSpans);
            Assert.IsFalse(held.IsCancellationRequested, "The collector must still hold the original batch.");
            overloadDrops = Volatile.Read(ref dropped);
            Assert.AreEqual(offeredSpans - (long)queueSize, overloadDrops);
        }
        finally
        {
            receiver.Recover();
            await flush.ConfigureAwait(false);
        }

        Assert.IsTrue(tracer.ForceFlush(OtlpFlushTimeoutMilliseconds), "The queued spans must drain after collector recovery.");
        await receiver.WaitForRecoveredTraceAsync(OtlpHttpTimeout).ConfigureAwait(false);
        const string postDrainSpan = "telemetry-overload-post-drain";
        var received = receiver.ExpectTrace(postDrainSpan);
        OfferSpans(1, postDrainSpan);
        Assert.IsTrue(tracer.ForceFlush(OtlpFlushTimeoutMilliseconds), "New spans must flush through the same provider.");
        await received.WaitAsync(OtlpHttpTimeout).ConfigureAwait(false);
        Assert.AreEqual(overloadDrops, Volatile.Read(ref dropped), "A fresh span fits after the queue drains.");
        TestContext.WriteLine($"OTLP trace queue reported {overloadDrops} dropped spans during {offeredSpans} offers with the collector held. The receiver acknowledged the post-drain span.");

        void OfferSpans(int count, string name = "telemetry-overload")
        {
            for (var i = 0; i < count; i++)
            {
                using var span = source.StartActivity(name, ActivityKind.Internal, parent);
                Assert.IsTrue(span?.Recorded);
            }
        }
    }

    [TestMethod]
    [Timeout(45_000)]
    public async Task CaptureAndLocalPublicationCompleteDuringAnUnacknowledgedOtlpRequest()
    {
        var receiver = new OtlpTestReceiver();
        await using var receiverLifetime = receiver.ConfigureAwait(false);
        await receiver.StartAsync().ConfigureAwait(false);
        var host = new TelemetryWorkload();
        await using var hostLifetime = host.ConfigureAwait(false);
        var optionsUsedByExporters = new ConcurrentBag<OtlpExporterOptions>();
        await host.InitializeAsync("small", "Enabled", receiver.Endpoint, services =>
        {
            ConfigureLoopbackOtlpExporters(services, optionsUsedByExporters);
            services.PostConfigure<MetricReaderOptions>(options =>
            {
                options.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 1;
                options.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds = Timeout.Infinite;
            });
        }).ConfigureAwait(false);
        var batch = optionsUsedByExporters.Single(o => o.ExportProcessorType == ExportProcessorType.Batch);
        Assert.AreEqual(2048, batch.BatchExportProcessorOptions.MaxQueueSize);
        Assert.AreEqual(512, batch.BatchExportProcessorOptions.MaxExportBatchSize);
        Assert.AreEqual(5000, batch.BatchExportProcessorOptions.ExporterTimeoutMilliseconds);
        Assert.IsTrue(optionsUsedByExporters.All(o => o.TimeoutMilliseconds == 5000));
        var periodic = host.Services.GetRequiredService<IOptionsMonitor<MetricReaderOptions>>().CurrentValue.PeriodicExportingMetricReaderOptions;
        Assert.AreEqual(15_000, periodic.ExportIntervalMilliseconds);
        Assert.AreEqual(5000, periodic.ExportTimeoutMilliseconds);
        var provider = host.Services.GetRequiredService<MeterProvider>();
        var warm = await host.CaptureAndPublishAsync(0, default).ConfigureAwait(false);
        await host.VerifyPublishedPreviewAsync(warm.Sequence, default).ConfigureAwait(false);
        var tracer = host.Services.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource("HVO.SkyMonitor.CameraAgent.RawIngress");
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        using (var warmup = source.StartActivity("outage-warmup", ActivityKind.Internal, parent))
            Assert.IsTrue(warmup?.Recorded);
        provider.ForceFlush(5_000);
        tracer.ForceFlush(5_000);
        await receiver.WaitForWarmExportsAsync().ConfigureAwait(false);

        // Count delivery of both requests in the stall budget and leave three seconds of HTTP timeout headroom.
        var budget = TimeSpan.FromSeconds(12);
        using var deadline = new CancellationTokenSource();
        long stallStarted;
        using (var seed = source.StartActivity("outage-seed", ActivityKind.Internal, parent))
        {
            Assert.IsTrue(seed?.Recorded);
            stallStarted = Stopwatch.GetTimestamp();
            receiver.Stall();
            deadline.CancelAfter(budget);
        }
        var export = Task.Run(() => provider.ForceFlush(OtlpFlushTimeoutMilliseconds));
        var traceExport = Task.Run(() => tracer.ForceFlush(OtlpFlushTimeoutMilliseconds));
        TelemetryWorkload.FrameResult frame;
        TimeSpan heldAfter;
        TimeSpan publishedAfter;
        try
        {
            var held = await receiver.WaitForStalledExportsAsync(deadline.Token).ConfigureAwait(false);
            heldAfter = Stopwatch.GetElapsedTime(stallStarted);
            using var sampledCapture = source.StartActivity("outage-capture", ActivityKind.Internal, parent);
            frame = await host.CaptureAndPublishAsync(1, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            publishedAfter = Stopwatch.GetElapsedTime(stallStarted);
            Assert.IsLessThan(budget, publishedAfter, "The durable lane must acknowledge local publication within the stall budget.");
            // A batch trace flush can finish when it dequeues spans. Check the two HTTP requests themselves.
            Assert.IsTrue(held.All(token => !token.IsCancellationRequested), "Both held OTLP requests must still be connected.");
            Assert.IsFalse(export.IsCompleted, "The metrics flush must still be waiting for the collector.");
        }
        finally
        {
            receiver.Recover();
            await Task.WhenAll(export, traceExport).ConfigureAwait(false);
        }
        // The pull-only Prometheus reader does not implement push flush. Check the OTLP peer.
        using (var recovered = source.StartActivity("recovered", ActivityKind.Internal, parent))
            Assert.IsTrue(recovered?.Recorded);
        provider.ForceFlush(5_000);
        tracer.ForceFlush(5_000);
        await receiver.WaitForRecoveredExportsAsync().ConfigureAwait(false);
        await host.VerifyPublishedPreviewAsync(frame.Sequence, default).ConfigureAwait(false);
        TestContext.WriteLine(FormattableString.Invariant(
            $"OTLP stall to durable publication: {publishedAfter.TotalMilliseconds:F1} ms (both requests held at {heldAfter.TotalMilliseconds:F1} ms, budget {budget.TotalMilliseconds:F0} ms)."));
    }

    private static void ConfigureLoopbackOtlpExporters(IServiceCollection services, ConcurrentBag<OtlpExporterOptions> optionsUsedByExporters)
    {
        services.PostConfigure<OtlpExporterOptions>(options =>
        {
            options.TimeoutMilliseconds = 60_000;
            options.ExportProcessorType = ExportProcessorType.Simple;
            options.BatchExportProcessorOptions.MaxQueueSize = 8192;
            options.BatchExportProcessorOptions.MaxExportBatchSize = 1024;
            optionsUsedByExporters.Add(options);

            // Give the loopback HTTP requests CI headroom independently of the production option limits.
            // OpenTelemetry applies the 5-second timeout cap to its named IHttpClientFactory clients.
            var createClient = options.HttpClientFactory;
            options.HttpClientFactory = () =>
            {
                var client = createClient();
                client.Timeout = OtlpHttpTimeout;
                return client;
            };
        });
    }
}
