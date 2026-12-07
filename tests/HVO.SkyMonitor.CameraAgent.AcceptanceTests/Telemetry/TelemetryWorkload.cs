using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Telemetry;

internal sealed class TelemetryWorkload : IAsyncDisposable
{
    private static readonly DateTimeOffset Epoch = new(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private CameraAgentKestrelFixture? fixture;
    private IServiceScope? scope;
    private VirtualSkyCameraModule? module;
    private CameraModuleConfig configuration = null!;
    private CaptureLaneDefinition lane = null!;
    internal IServiceProvider Services => scope!.ServiceProvider;
    internal Task<HttpClient> CreateClientAsync() => fixture!.CreateOwnerClientAsync();

    internal async Task InitializeAsync(string workload, string mode, string endpoint,
        Action<IServiceCollection>? observe = null, LogLevel logLevel = LogLevel.Warning)
    {
        // Program reads these while constructing its builder, before TestServer applies service overrides.
        // Restore on startup failure too. Both callers are nonparallel, with a private host per arm.
        Dictionary<string, string?> settings = new()
        {
            ["Telemetry__ProductionProfiling"] = mode,
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["Logging__LogLevel__HVO.SkyMonitor.CameraAgent.Common"] = logLevel.ToString()
        };
        var saved = settings.ToDictionary(pair => pair.Key, pair => Environment.GetEnvironmentVariable(pair.Key));
        try
        {
            foreach (var pair in settings) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            fixture = await CameraAgentKestrelFixture.CreateAsync(configureServices: services =>
            {
                // Drive one acquisition and one durable consumer ourselves, at known boundaries.
                foreach (var descriptor in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                    s.ImplementationType?.Namespace?.StartsWith("Microsoft.AspNetCore.Hosting", StringComparison.Ordinal) != true).ToArray())
                    services.Remove(descriptor);
                observe?.Invoke(services);
            }, settingsOverrides: new Dictionary<string, string?>
            {
                ["CameraAgent:TransientDetection:Mode"] = "Off",
                ["CameraAgent:EnvironmentalAcquisition:Enabled"] = "false"
            }, prepareRoot: async root =>
            {
                var path = Path.Combine(root, "cameraagent.browser.json");
                var small = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                await File.WriteAllTextAsync(path, Profile(workload, small)).ConfigureAwait(false);
            }, scratchRoot: Path.GetTempPath(), reloadConfigurationOnChange: false).ConfigureAwait(false);
            scope = fixture.Services.CreateScope();
            if (mode != "Disabled")
            {
                _ = Services.GetRequiredService<MeterProvider>();
                _ = Services.GetRequiredService<TracerProvider>();
            }
        }
        finally
        {
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }

        await Services.GetRequiredService<SiloInstalledStorage>().VerifyReadinessAsync(default).ConfigureAwait(false);
        configuration = await Services.GetRequiredService<ICameraAgentConfigurationLoader>().LoadAsync(default).ConfigureAwait(false);
        module = new VirtualSkyCameraModule(TimeProvider.System, Services.GetRequiredService<ICelestialCatalog>(),
            Services.GetRequiredService<IProjectedSceneStore>(), stagingStore: Services.GetRequiredService<IProjectedSceneStagingStore>());
        await module.InitializeAsync(configuration, default).ConfigureAwait(false);
        var ingress = Services.GetRequiredService<RawCaptureIngress>();
        lane = Services.GetRequiredService<CaptureLanePolicy>().Definitions.Single(l => l.Name == "standard");
        await ingress.InitializeAsync(default).ConfigureAwait(false);
        await ingress.InitializeLanesAsync(default).ConfigureAwait(false);
    }

    private static string Profile(string workload, string integration)
    {
        var json = workload switch
        {
            "small" => integration,
            "W1" => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "virtual-asi174.full.json")),
            "W2" => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "virtual-asi178mc.full.json")),
            _ => throw new ArgumentOutOfRangeException(nameof(workload))
        };
        var profile = JsonNode.Parse(json)!;
        // Same shipped preview recipe in every arm. No rolling history or optional subscriptions.
        profile["pipeline"]!["steps"] = JsonNode.Parse("""[{"id":"scene","type":"ProjectedScene","order":5,"dependsOn":["$raw"]},{"id":"preview","type":"Preview","order":10,"dependsOn":["$raw"]}]""");
        profile["pipeline"]!["schemaVersion"] = "cameraagent-capture-pipeline-v2";
        profile["pipeline"]!["dependencyPolicy"] = "reject-enabled-hard-dependent-v1";
        var options = profile["module"]!["options"]!;
        options["fixedSceneUtc"] = Epoch;
        options["fixedSequenceStartUtc"] = Epoch;
        options.AsObject().Remove("transientScenario");
        options.AsObject().Remove("cloudScenario");
        return profile.ToJsonString();
    }

    internal async Task<FrameResult> CaptureAndPublishAsync(int sequence, CancellationToken token)
    {
        var ingress = Services.GetRequiredService<RawCaptureIngress>();
        var handler = Services.GetRequiredService<StandardCaptureLaneHandler>();
        var requested = DateTimeOffset.UtcNow;
        var request = new CaptureRequest(requested, TimeSpan.FromSeconds(1), CaptureMode.Still,
            new CaptureSetpoint(TimeSpan.FromMilliseconds(5), 1, null, null));
        var calledUtc = requested;
        var start = Stopwatch.GetTimestamp();
        var capture = await module!.CaptureAsync(request, token).ConfigureAwait(false);
        var acquired = Stopwatch.GetTimestamp();
        Assert.IsNotNull(capture.Frame);
        var submission = new CaptureLoopSubmission(request, capture, requested, request.TargetInterval, TimeSpan.Zero);
        var receipt = await ingress.AcceptAsync(configuration, submission, token).ConfigureAwait(false);
        Assert.IsNotNull(receipt);
        Assert.AreEqual(RawIngressOutcome.Committed, receipt.Outcome);
        await SiloInfrastructureFixture.SettleRawAdmissionsAsync(ingress, token).ConfigureAwait(false);
        var pending = (await ingress.ReadBacklogsAsync(token).ConfigureAwait(false)).Single(b => b.Lane == lane.Name);
        Assert.AreEqual(1L, pending.PendingCount);
        var lease = await ingress.ClaimAsync(lane, "telemetry-workload", configuration, token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        var processing = Stopwatch.GetTimestamp();
        var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);
        await ingress.CompleteAsync(lease, token).ConfigureAwait(false);
        var published = Stopwatch.GetTimestamp();
        var backlog = (await ingress.ReadBacklogsAsync(token).ConfigureAwait(false)).Single(b => b.Lane == lane.Name);
        Assert.AreEqual(0L, backlog.PendingCount + backlog.LeasedCount + backlog.QuarantineCount + backlog.RetryCount);
        var descriptor = receipt.Manifest.Descriptor;
        Assert.AreEqual(sequence + 1L, descriptor.Capture.CaptureSequence);
        return new(Stopwatch.GetElapsedTime(start, acquired).TotalMilliseconds,
            (capture.AcquisitionTiming!.ExposureStartedUtc - calledUtc).TotalMilliseconds,
            Stopwatch.GetElapsedTime(processing, published).TotalMilliseconds,
            Stopwatch.GetElapsedTime(acquired, published).TotalMilliseconds, descriptor.Artifact.ChecksumSha256,
            descriptor.Capture.CaptureSequence, capture.Frame.PixelData.Length);
    }

    internal async Task<string> VerifyPublishedPreviewAsync(long sequence, CancellationToken token)
    {
        var store = Services.GetRequiredService<SqliteCaptureProcessingStore>();
        var outputs = await store.ReadRecentOutputsAsync(configuration.AgentId!, sequence, "preview",
            FrameArtifactRole.Preview, 1, token).ConfigureAwait(false);
        var output = outputs.Single();
        Assert.AreEqual(sequence, output.CaptureSequence);
        var bytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(Services, output.ArtifactId, token).ConfigureAwait(false);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.AreEqual(output.Descriptor!.Artifact.ChecksumSha256, hash, true);
        return hash;
    }

    public async ValueTask DisposeAsync()
    {
        if (module is not null) await module.DisposeAsync().ConfigureAwait(false);
        scope?.Dispose();
        if (fixture is not null) await fixture.DisposeAsync().ConfigureAwait(false);
    }

    internal sealed record FrameResult(double CaptureMs, double StartMs, double ProcessingMs, double PublicationMs,
        string RawSha256, long Sequence, int Bytes);
}
