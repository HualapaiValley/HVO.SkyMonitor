using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class FullResolutionProductionCatalogStandaloneSmokeTests
{
    [TestMethod]
    [Timeout(180_000)]
    public async Task SceneContentFullResolutionDepthQualificationAsync()
    {
        var root = Environment.GetEnvironmentVariable("HVO_2398_CATALOG_ROOT");
        var preset = Environment.GetEnvironmentVariable("HVO_2398_DEPTH");
        if (string.IsNullOrWhiteSpace(root) || preset is null)
            Assert.Inconclusive("Set HVO_2398_CATALOG_ROOT and HVO_2398_DEPTH (Standard, Deep, or Exhaustive).");
        Assert.IsTrue(preset is "Standard" or "Deep" or "Exhaustive");
        var catalog = ResolveApprovedSnapshot(root);
        var depth = SceneContentSettings.DepthPresets[preset];
        var profile = new SceneContentProfile(depth, SceneContentSettings.ConstellationPresets["All"], null);
        var epoch = new DateTimeOffset(2026, 1, 15, 8, 0, 0, TimeSpan.Zero);
        await using var host = await StandaloneCameraAgentKestrelFixture.CreateProductionSmokeAsync(root, epoch, profile)
            .ConfigureAwait(false);
        var startupProfile = host.Services.GetRequiredService<SceneContentSettings>().Running;
        Assert.IsNotNull(startupProfile, "The host must snapshot the fully composed startup configuration.");
        Assert.AreEqual(depth, startupProfile.Depth);
        Assert.HasCount(88, startupProfile.ConstellationIds);
        var config = await host.Services.GetRequiredService<ICameraAgentConfigurationAccessor>()
            .WaitForConfigurationAsync(CancellationToken.None).ConfigureAwait(false);
        var deployment = host.Services.GetRequiredService<CaptureAdmissionCoordinator>();
        using var process = Process.GetCurrentProcess();
        var sampler = new RuntimeSampler(host.Root, process, () => host.UtcNow);

        // Warm the full host first, then observe five more frames under its normal durable admission and processing lanes.
        var warmup = await WaitForCompleteCapturesAsync(host, 2, 0, sampler).ConfigureAwait(false);
        sampler = new RuntimeSampler(host.Root, process, () => host.UtcNow);
        var observations = await WaitForCompleteCapturesAsync(host, 5, warmup[^1].Capture.CaptureSequence, sampler).ConfigureAwait(false);
        var hostFrames = observations.Select(observation =>
        {
            var raw = observation.Capture.Artifacts.Single(item => item.Role == FrameArtifactRole.Raw);
            using var connection = OpenJournal(host.Root);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT manifest_json FROM raw_captures WHERE raw_artifact_id = $id;";
            command.Parameters.AddWithValue("$id", raw.ArtifactId.ToString("N"));
            var parsed = CaptureContractJson.ParseManifest((byte[])command.ExecuteScalar()!);
            Assert.IsTrue(parsed.IsValid);
            var manifest = parsed.Document!.Manifest;
            Assert.AreEqual(raw.ChecksumSha256, manifest.Descriptor.Artifact.ChecksumSha256);
            Assert.HasCount(88, manifest.Scene!.ConstellationIds!);
            Assert.AreEqual(ProductionDatabaseSha256, manifest.Scene.CatalogChecksumSha256);
            Assert.IsNotNull(manifest.CaptureGraphRevisionId);
            Assert.AreEqual(manifest.CaptureGraphRevisionId, manifest.Scene.CaptureGraphRevisionId);
            return new { manifest.Descriptor.Capture.CaptureSequence, manifest.Descriptor.Timing, manifest.Descriptor.Artifact.ChecksumSha256 };
        }).ToArray();
        var paused = await deployment.PauseAsync("scene-content-qualification", deployment.Snapshot.Version,
            "scene-content-qualification", "Measure the stage in isolation", CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, paused.State);
        var drain = await WaitForDurableConvergenceAsync(host.Root, sampler).ConfigureAwait(false);

        // Use the same approved provider, full rig, scene settings, and durable stage with capture admission paused.
        // The camera returns its per-stage counters before downstream RAW publication discards transient diagnostics.
        var staging = host.Services.GetRequiredService<IProjectedSceneStagingStore>();
        var scenes = new ProjectedSceneStore();
        var module = new VirtualSkyCameraModule(TimeProvider.System, host.Services.GetRequiredService<ICelestialCatalog>(),
            scenes, host.Services.GetRequiredService<IConstellationTopology>(), host.Services.GetRequiredService<IPlanetEphemeris>(),
            staging, sceneContent: host.Services.GetRequiredService<SceneContentSettings>());
        await using var ownedModule = module.ConfigureAwait(false);
        await module.InitializeAsync(config, CancellationToken.None).ConfigureAwait(false);
        var samples = new List<object>();
        for (var index = -2; index < 5; index++)
        {
            process.Refresh();
            var beforeCpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var start = Stopwatch.GetTimestamp();
            var result = await module.CaptureAsync(new CaptureRequest(epoch.AddSeconds(index * 2), TimeSpan.FromSeconds(2),
                CaptureMode.Still, new(TimeSpan.FromSeconds(1), 1, null, null)), CancellationToken.None).ConfigureAwait(false);
            var wallMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocationBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
            var frame = result.Frame!;
            Assert.AreEqual((1936, 1216, CameraPixelFormat.Mono16), (frame.Width, frame.Height, frame.PixelFormat));
            var extra = frame.Metadata.Extra!;
            var stageKey = frame.Metadata.Scene!.ProjectedSceneStageKey!;
            try
            {
                var stageBytes = new FileInfo(Path.Combine(host.Root, "staging", "projected-scenes", stageKey + ".json")).Length;
                Assert.IsLessThanOrEqualTo(ProjectedSceneJson.MaximumPayloadBytes, stageBytes);
                Assert.IsTrue(scenes.TryGet(frame.Metadata.Scene.SceneId, out var scene));
                Assert.IsNotNull(scene);
                Assert.HasCount(88, scene.Request.ConstellationIds);
                Assert.IsNotEmpty(scene.Segments);
                Assert.AreEqual(new CatalogQuery(depth.ProjectedSceneMaximumMagnitude, depth.ProjectedSceneMaximumResults), scene.Request.CatalogQuery);
                Assert.IsLessThanOrEqualTo(ProjectedSceneJson.MaximumObjectCount, scene.Objects.Count);
                Assert.AreEqual(depth.VirtualSkyMaximumMagnitude, Read("stellarQueryCeiling"));
                Assert.AreEqual(depth.VirtualSkyMaximumCandidates, Read("stellarMaximumCandidates"));
                Assert.AreEqual(preset == "Exhaustive" ? "Exhaustive" : "BrightestSupported", extra["stellarCandidateSelection"]);
                if (preset == "Exhaustive")
                    Assert.IsLessThanOrEqualTo(depth.VirtualSkyMaximumCandidates, Read("stellarCandidateCount"));
                Assert.IsLessThanOrEqualTo(Read("stellarMaximumDirectionEvaluations"), Read("stellarDirectionEvaluations"));
                Assert.IsLessThanOrEqualTo(Read("stellarSupportedCount") * Read("stellarMaximumTemporalSamples"), Read("stellarTemporalSamples"));
                Assert.IsLessThanOrEqualTo(Read("stellarMaximumKernelCellVisitsPerPlane"), Read("stellarPredictionCellVisits"));
                Assert.IsLessThanOrEqualTo(Read("stellarMaximumKernelCellVisitsPerPlane") * Read("stellarRenderPlanes"), Read("stellarRenderCellVisits"));
                if (index >= 0)
                    samples.Add(new
                    {
                        wallMs,
                        cpuMs,
                        allocationBytes,
                        stageBytes,
                        process.WorkingSet64,
                        process.PeakWorkingSet64,
                        bytes = frame.PixelData.Length,
                        sha256 = Convert.ToHexString(SHA256.HashData(frame.PixelData.Span)),
                        sceneObjects = scene.Objects.Count,
                        segments = scene.Segments.Count,
                        counters = extra.Where(static entry => entry.Key.StartsWith("stellar", StringComparison.Ordinal))
                    });
            }
            finally
            {
                await staging.DeleteAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
            }

            double Read(string key) => double.Parse(extra[key], CultureInfo.InvariantCulture);
        }

        var evidence = Path.Combine(TestContext.ResultsDirectory!, $"2398-{preset}.json");
        await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new
        {
            preset,
            depth,
            catalog,
            sceneUtc = epoch,
            runtime = Environment.Version,
            workload = "1936 × 1216 Mono16, one-second exposure, two-second cadence, all 88",
            sampler.PeakRawCaptureBacklog,
            sampler.PeakLaneBacklog,
            sampler.PeakLaneBacklogBytes,
            sampler.PeakProcessingBacklog,
            sampler.MaximumObservedLaneBacklogAgeMilliseconds,
            sampler.PeakRssBytes,
            drainMilliseconds = drain.TotalMilliseconds,
            final = ReadDurableSnapshot(host.Root),
            hostFrames,
            samples
        }, EvidenceJson)).ConfigureAwait(false);
        TestContext.AddResultFile(evidence);
        Assert.IsLessThanOrEqualTo(3, sampler.PeakLaneBacklog, "Transient lane backlog must remain bounded at the offered rate.");
        Assert.IsLessThan(TimeSpan.FromSeconds(10), drain, "Work must drain promptly after pausing capture.");
    }
}
