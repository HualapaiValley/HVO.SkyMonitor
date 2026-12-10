#:sdk Microsoft.NET.Sdk.Web
#:project ../src/HVO.SkyMonitor.CameraAgent.Common/HVO.SkyMonitor.CameraAgent.Common.csproj
#:property AssemblyName=HVO.SkyMonitor.CameraAgent.SiloQualificationSeed
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

const int size = 4096;
const int samplesPerWindow = 128;
if (args.Length != 3 || !Path.IsPathFullyQualified(args[0]) ||
    !System.Net.IPAddress.TryParse(args[1], out var address) ||
    !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var intervalSeconds) ||
    intervalSeconds is < 2 or > 10)
    throw new ArgumentException("Expected the owned raw ingress path, Silo IP, and a seed interval from two to ten seconds.");

var raw = args[0];
var minimumInterval = TimeSpan.FromSeconds(intervalSeconds);
const CameraPixelFormat format = CameraPixelFormat.BayerRggb16;
const string sensorName = "GeneratedBayerRggb16";
var deployment = Directory.GetParent(Directory.GetParent(raw)!.FullName)!.FullName;
var settings = Directory.EnumerateFiles(Path.Combine(deployment, "config", "secrets"), "CameraAgent__Silo__*")
    .ToDictionary(file => Path.GetFileName(file)["CameraAgent__Silo__".Length..], file => File.ReadAllText(file).Trim());
settings["Endpoint"] = new UriBuilder("http", address.ToString(), 9000).Uri.AbsoluteUri;
settings["DataRoot"] = Path.Combine(deployment, "silo");
using var configured = new ConfigurationManager();
configured.AddInMemoryCollection(settings.Select(pair => new KeyValuePair<string, string?>("CameraAgent:Silo:" + pair.Key, pair.Value)));
configured.AddInMemoryCollection(Directory.EnumerateFiles(Path.Combine(deployment, "config", "secrets"), "CameraAgent__SiloArchive__*")
    .Select(file => new KeyValuePair<string, string?>(Path.GetFileName(file).Replace("__", ":", StringComparison.Ordinal),
        File.ReadAllText(file).Trim())));
var siloSettings = SiloInstalledSettings.Read(configured.GetSection("CameraAgent:Silo"));
var clock = TimeProvider.System;
var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = raw });
using var storage = new SiloInstalledStorage(siloSettings, options, clock);
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(25));
await storage.VerifyReadinessAsync(stop.Token).ConfigureAwait(false);
// This disposable executable owns one provider for the archive worker.
#pragma warning disable ASP0000
using var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider();
#pragma warning restore ASP0000
using var archive = new SiloArchiveWorker(configured, services, clock, NullLogger<SiloArchiveWorker>.Instance);
await archive.StartAsync(stop.Token).ConfigureAwait(false);
var rawState = new RawIngressState(clock);
using var telemetry = new RawIngressTelemetry(rawState);
using var ingress = new RawCaptureIngress(options, new FileSystemStorageCapacityProvider(), rawState, clock, telemetry,
    NullLogger<RawCaptureIngress>.Instance, new NullRawIngressFaultInjector(), silo: storage,
    siloSettings: siloSettings, siloArtifacts: new SiloArtifactStorage(storage, clock));

var sensor = new SensorProfile(sensorName, size, size, 5.86, SensorColorMode.Color, format, StrideBytes: size * 2);
var optics = new OpticsProfile("EquidistantFisheye", 2.5, 180, 0, LensKind.Fisheye,
    PrincipalPointX: size / 2, PrincipalPointY: size / 2, ImageCircleRadiusPixels: size / 2 - 1,
    FocalLengthXPixels: (size - 2) / Math.PI, FocalLengthYPixels: (size - 2) / Math.PI, CalibrationVersion: "qualification-bayer16");
var pipeline = new PipelineExposureProfile(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1, 1);
var rig = new CameraRigConfig(sensor, optics, new RigOrientation(90, 0, 0), pipeline, ProfileVersion: "generated-history");
var camera = new CameraModuleConfig(new ObservatoryLocation(35.5599378, -113.9119818, 520, "America/Phoenix"),
    new CameraModuleDescriptor("VirtualSky", JsonSerializer.SerializeToElement(new { })), rig, CapturePipelineConfig.Empty,
    "qualification-generated-" + sensorName);
var random = new Random(1974);
var epoch = clock.GetUtcNow();
var duration = TimeSpan.FromMilliseconds(250);
var setpoint = new CaptureSetpoint(duration, 1, null, null);
var seedStarted = Stopwatch.GetTimestamp();
long? previousWrite = null;
foreach (var (name, from) in new[] { ("week", epoch.AddDays(-3)), ("day", epoch.AddHours(-6)), ("hour", epoch.AddMinutes(-55)) })
{
    var origin = name == "hour" ? clock.GetUtcNow().AddMinutes(-45) : from;
    for (var index = 0; index < samplesPerWindow; index++)
    {
        var began = origin.AddSeconds(index * 20);
        var bytes = new byte[size * size * 2];
        // Fixture pixels must be reproducible and carry no security-sensitive randomness.
#pragma warning disable CA5394
        random.NextBytes(bytes);
#pragma warning restore CA5394
        FillMosaic(bytes, index);
        var frame = new CameraFrame(began, size, size, format, bytes, new FrameMetadata(duration, 1, 10, "qualification-generated"));
        var submission = new CaptureLoopSubmission(new CaptureRequest(began, duration, CaptureMode.Still, setpoint),
            new CaptureResult(frame, setpoint, TimeSpan.Zero, CaptureMode.Still, false), began, duration, duration);
        while (previousWrite is { } previous && minimumInterval - Stopwatch.GetElapsedTime(previous) is { Ticks: > 0 } delay)
            await Task.Delay(delay, stop.Token).ConfigureAwait(false);
        var writeStarted = Stopwatch.GetTimestamp();
        previousWrite = writeStarted;
        var accepted = await ingress.AcceptAsync(camera, submission, stop.Token).ConfigureAwait(false);
        if (accepted?.Outcome != RawIngressOutcome.Committed)
            throw new InvalidOperationException("The generated exposure did not enter the normal durable ingress journal.");
        using (var restartBudget = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            restartBudget.CancelAfter(TimeSpan.FromSeconds(45));
            while (true)
            {
                var published = await ingress.PublishSiloAdmissionsAsync(16, restartBudget.Token).ConfigureAwait(false);
                if (published.Status is null) break;
                if (published.Status is not ("silo.store-unavailable" or "silo-store-unavailable"))
                    throw new InvalidOperationException($"Synthetic history publication failed: {published.Status}");
                await Task.Delay(TimeSpan.FromSeconds(1), restartBudget.Token).ConfigureAwait(false);
            }
        }
        var capture = accepted.Manifest.Descriptor.Capture.CaptureId.ToString("N");
        if (index % 8 == 7)
        {
            using var replicationBudget = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            replicationBudget.CancelAfter(TimeSpan.FromSeconds(120));
            while ((await archive.FindAsync(capture, "raw-1", replicationBudget.Token).ConfigureAwait(false))?.Receipt is null)
                await Task.Delay(TimeSpan.FromMilliseconds(250), replicationBudget.Token).ConfigureAwait(false);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { band = name, utc = began, size = bytes.Length,
            capture, sha256 = accepted.Manifest.Descriptor.Artifact.ChecksumSha256,
            writeStartedMs = (long)Stopwatch.GetElapsedTime(seedStarted, writeStarted).TotalMilliseconds }));
    }
}

await archive.StopAsync(stop.Token).ConfigureAwait(false);

static void FillMosaic(byte[] bytes, int index)
{
    var pixels = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
    for (var y = 0; y < size; y++)
    {
        for (var x = 0; x < size; x++)
        {
            var position = y * size + x;
            var sample = pixels[position];
            var gradient = ((x + index * 3) ^ y) / 6;
            var noise = sample & 1023;
            var signal = (sample >> 10) == 63 ? 2048 : 0;
            var channel = ((y & 1) + (x & 1)) * 48;
            pixels[position] = (ushort)(256 + gradient + noise + signal + channel);
        }
    }
}
