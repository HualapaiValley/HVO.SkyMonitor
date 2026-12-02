using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Telemetry;

[TestClass]
[SuppressMessage("Performance", "CA1515", Justification = "MSTest discovers public test classes.")]
[TestProperty("Area", "Telemetry")]
[TestCategory("Performance")]
[DoNotParallelize]
public sealed class CameraAgentTelemetryOverheadTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("W1", "Disabled", DisplayName = "W1Disabled")]
    [DataRow("W1", "Baseline", DisplayName = "W1Baseline")]
    [DataRow("W1", "Enabled", DisplayName = "W1Enabled")]
    [DataRow("W1", "Refused", DisplayName = "W1Refused")]
    [DataRow("W2", "Disabled", DisplayName = "W2Disabled")]
    [DataRow("W2", "Baseline", DisplayName = "W2Baseline")]
    [DataRow("W2", "Enabled", DisplayName = "W2Enabled")]
    [DataRow("W2", "Refused", DisplayName = "W2Refused")]
    public async Task MeasureStandaloneTelemetry(string workload, string arm)
    {
        var logLevel = Environment.GetEnvironmentVariable("HVO_244_LOG_LEVEL") switch
        {
            null or "Warning" => LogLevel.Warning,
            "Information" => LogLevel.Information,
            _ => throw new InvalidOperationException("HVO_244_LOG_LEVEL must be Warning or Information.")
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var receiver = new OtlpTestReceiver();
        await using var receiverLifetime = receiver.ConfigureAwait(false);
        await receiver.StartAsync().ConfigureAwait(false);
        var local = receiver.Endpoint;
        var external = Environment.GetEnvironmentVariable("HVO_244_OTLP_ENDPOINT");
        var endpoint = arm == "Refused" ? local : external ?? local;
        if (arm == "Refused") await receiver.StopAsync().ConfigureAwait(false);
        var host = new TelemetryWorkload();
        await using var hostLifetime = host.ConfigureAwait(false);
        var siloSettings = Environment.GetEnvironmentVariable("HVO_244_SILO_SETTINGS");
        await host.InitializeAsync(workload, arm == "Refused" ? "Enabled" : arm, endpoint, services =>
        {
            if (siloSettings is null) return;
            // The stock-store runner provisions a fresh versioned bucket and scoped writer before warm-up.
            using var stream = File.OpenRead(siloSettings);
            var settings = new ConfigurationBuilder().AddJsonStream(stream).Build();
            services.AddSingleton(SiloInstalledSettings.ReadHostConfiguration(settings));
            services.AddSingleton<SiloInstalledStorage>();
        }, logLevel).ConfigureAwait(false);
        var provider = host.Services.GetService<MeterProvider>();
        Assert.AreEqual(arm == "Disabled", provider is null);
        using var client = await host.CreateClientAsync().ConfigureAwait(false);
        var bytes = workload == "W1" ? 4_708_352 : 12_879_360;
        for (var i = 0; i < 5; i++)
            await host.CaptureAndPublishAsync(i, token).ConfigureAwait(false);
        var frames = new TelemetryWorkload.FrameResult[30];
        var sampleResources = Environment.GetEnvironmentVariable("HVO_244_OBSERVER_CONTROL") != "1";
        var ingress = host.Services.GetRequiredService<RawIngressTelemetry>();
        var writes = ingress.TransactionCount;
        var writeFailures = ingress.TransactionFailureCount;
        var flushes = ingress.FileFlushCount;
        var syncs = ingress.DirectorySyncCount;
        using var process = Process.GetCurrentProcess();
        using var collector = int.TryParse(Environment.GetEnvironmentVariable("HVO_244_COLLECTOR_PID"),
            CultureInfo.InvariantCulture, out var pid) ? Process.GetProcessById(pid) : null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var allocated = GC.GetTotalAllocatedBytes(true);
        var pauses = GC.GetTotalPauseDuration();
        var cpu = process.TotalProcessorTime;
        var collectorCpu = collector?.TotalProcessorTime;
        var peakRss = process.WorkingSet64;
        var peakLoh = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        var collectorRss = collector?.WorkingSet64;
        var start = Stopwatch.GetTimestamp();
        var observer = ObserveAsync();
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = await host.CaptureAndPublishAsync(i + 5, token).ConfigureAwait(false);
            Assert.AreEqual(bytes, frames[i].Bytes);
            if (!sampleResources) continue;
            process.Refresh();
            peakRss = Math.Max(peakRss, process.WorkingSet64);
            peakLoh = Math.Max(peakLoh, GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes);
            if (collector is not null)
            {
                collector.Refresh();
                collectorRss = Math.Max(collectorRss!.Value, collector.WorkingSet64);
            }
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated;
        var gcPauseMs = (GC.GetTotalPauseDuration() - pauses).TotalMilliseconds;
        var gcCounts = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collections[i]).ToArray();
        var collectorCores = (collector?.TotalProcessorTime - collectorCpu)?.TotalSeconds / elapsed.TotalSeconds;
        var samples = await observer.ConfigureAwait(false);
        var previewSha256 = await host.VerifyPublishedPreviewAsync(frames[^1].Sequence, token).ConfigureAwait(false);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var frame in frames) digest.AppendData(Convert.FromHexString(frame.RawSha256));
        var report = new
        {
            workload,
            arm,
            logLevel = logLevel.ToString(),
            store = siloSettings is null ? "in-memory" : "stock",
            sampleResources,
            modules = new[] { typeof(Program), typeof(RawIngressTelemetry),
                typeof(HVO.SkyMonitor.Common.Observability.SkyMonitorObservabilityExtensions), GetType() }
                .ToDictionary(type => type.Assembly.GetName().Name!, type => type.Module.ModuleVersionId),
            bytes,
            warmup = 5,
            count = frames.Length,
            cpuMs,
            cpuMsPerFrame = cpuMs / frames.Length,
            allocatedBytes,
            allocatedMiBPerSecond = allocatedBytes / elapsed.TotalSeconds / 1_048_576,
            peakRss = sampleResources ? peakRss : (long?)null,
            peakLoh = sampleResources ? peakLoh : (long?)null,
            gcCounts,
            gcPauseMs,
            elapsedMs = elapsed.TotalMilliseconds,
            framesPerSecond = frames.Length / elapsed.TotalSeconds,
            captureP95Ms = P95(f => f.CaptureMs),
            startP95Ms = P95(f => f.StartMs),
            processingP95Ms = P95(f => f.ProcessingMs),
            publicationP95Ms = P95(f => f.PublicationMs),
            peakPending = 1,
            finalPending = 0,
            samples,
            transactions = ingress.TransactionCount - writes,
            transactionFailures = ingress.TransactionFailureCount - writeFailures,
            fileFlushes = ingress.FileFlushCount - flushes,
            directorySyncs = ingress.DirectorySyncCount - syncs,
            collectorCores,
            collectorRss,
            rawSha256 = Convert.ToHexString(digest.GetHashAndReset()),
            previewSha256,
            frames
        };
        var path = Path.Combine(TestContext.TestRunResultsDirectory!, workload + "-" + arm + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report), token).ConfigureAwait(false);
        TestContext.AddResultFile(path);

        double P95(Func<TelemetryWorkload.FrameResult, double> select) =>
            frames.Select(select).Order().ElementAt((int)Math.Ceiling(frames.Length * 0.95) - 1);

        async Task<int> ObserveAsync()
        {
            // Include one scrape and push even in runs shorter than one 30-second production interval.
            var export = Task.Run(() => provider?.ForceFlush(6_000), token);
            using var scrape = await client.GetAsync(new Uri("/metrics", UriKind.Relative), token).ConfigureAwait(false);
            Assert.AreEqual(arm == "Disabled" ? HttpStatusCode.NotFound : HttpStatusCode.OK, scrape.StatusCode);
            var payload = await scrape.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var count = payload.Split('\n').Count(line => line.Length > 0 && line[0] != '#');
            await export.ConfigureAwait(false);
            if (provider is not null) Assert.IsTrue(count is > 0 and <= 4000);
            return provider is null ? 0 : count;
        }
    }
}
