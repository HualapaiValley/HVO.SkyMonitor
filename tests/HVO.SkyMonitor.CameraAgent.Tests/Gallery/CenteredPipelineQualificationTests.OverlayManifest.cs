using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Tests.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Gallery;

public sealed partial class CenteredPipelineQualificationTests
{
    private static readonly Guid ClearReferenceId = Guid.Parse("f6dbc66f-9436-4a23-a3f7-4ba7fa5dd898");
    private static readonly DateTimeOffset OverlayUtc = new(2026, 11, 21, 8, 30, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(CameraPixelFormat.BayerRggb16, 3096, 2080, false, null)]
    [DataRow(CameraPixelFormat.Mono16, 1936, 1216, false, null)]
    [DataRow(CameraPixelFormat.Mono16, 484, 304, false, null)]
    [DataRow(CameraPixelFormat.Mono16, 484, 304, true, null)]
    [DataRow(CameraPixelFormat.Mono16, 484, 304, false, "EnvironmentPresentation")]
    [DataRow(CameraPixelFormat.Mono16, 484, 304, true, "CloudPresentation")]
    public async Task InstallerOverlayManifestUsesCenteredCombinedPreviewGeometryAsync(
        CameraPixelFormat format, int width, int height, bool quantifyCloud, string? fixedLayer)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-2454-overlay");
        var token = CancellationToken.None;
        try
        {
            var clock = new QualificationClock { UtcNow = OverlayUtc };
            var deviceClock = new ExposureTestTimeProvider(OverlayUtc, autoAdvance: true);
            var log = new OverlayCaptureLog();
            using var provider = CreateProvider(root, clock, services => services.AddSingleton<ILogger<StandardCaptureLaneHandler>>(log));
            var profile = await LoadOverlayProfileAsync(root, format, width, quantifyCloud, fixedLayer).ConfigureAwait(false);
            var active = await StoragePolicyRawIngressIntegrationTests.InitializeAsync(provider, profile).ConfigureAwait(false);
            var schedule = await ReadScheduleAsync(provider, token).ConfigureAwait(false);
            var ingress = provider.GetRequiredService<RawCaptureIngress>();
            var laneStore = provider.GetRequiredService<ICaptureLaneStore>();
            var standardLane = provider.GetRequiredService<CaptureLanePolicy>().Definitions.Single(lane => lane.Name == "standard");
            var handler = provider.GetRequiredService<StandardCaptureLaneHandler>();
            var processing = provider.GetRequiredService<SqliteCaptureProcessingStore>();
            var camera = ActivatorUtilities.CreateInstance<VirtualSkyCameraModule>(provider, deviceClock);
            await using var cameraLifetime = camera.ConfigureAwait(false);
            await camera.InitializeAsync(active, token).ConfigureAwait(false);

            for (var index = 0; index < (fixedLayer is null ? 3 : 1); index++)
            {
                var started = OverlayUtc + index * Cadence;
                clock.UtcNow = started;
                deviceClock.Advance(started - deviceClock.GetUtcNow());
                var reservation = await ingress.ReserveCenteredAsync(
                    active, new(null, null, null, null, "overlay-fixture"), null, token, schedule: schedule).ConfigureAwait(false);
                var setpoint = new CaptureSetpoint(ExposureDuration, 1, null, null);
                var request = new CaptureRequest(started, Cadence, CaptureMode.Still, setpoint)
                {
                    BoundGraphRevisionId = reservation.Revision.State.RevisionId,
                    BoundGraph = reservation.Revision.Pipeline
                };
                await ingress.DispatchCenteredAsync(reservation.Pending.Key, setpoint, null, "overlay-fixture",
                    token, started, Cadence).ConfigureAwait(false);
                var captured = await camera.CaptureBoundAsync(reservation.Pending.Key, request, token).ConfigureAwait(false);
                Assert.IsNotNull(captured.Frame);
                var readoutEnd = captured.AcquisitionTiming!.ReadoutCompletedUtc;
                clock.UtcNow = readoutEnd.AddMilliseconds(1);
                var raw = await ingress.AcceptCenteredAsync(active,
                    new(request, captured, started, Cadence, readoutEnd - started), reservation, token).ConfigureAwait(false);
                var descriptor = raw.Manifest.Descriptor;
                Assert.AreEqual((width, height, format), (descriptor.Layout.Width, descriptor.Layout.Height, descriptor.Layout.PixelFormat));
                await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
                if (quantifyCloud && index == 0)
                    await PublishClearReferenceAsync(provider, descriptor, captured.Frame.PixelData, token).ConfigureAwait(false);

                var captureId = descriptor.Capture.CaptureId;
                var lease = await laneStore.ClaimAsync(standardLane, "overlay-fixture", active, token).ConfigureAwait(false);
                Assert.IsNotNull(lease);
                var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
                var manifestNode = await processing.ReadNodeAsync(captureId, "OverlayManifest", token).ConfigureAwait(false);
                if (fixedLayer is not null)
                {
                    Assert.AreEqual(CaptureLaneHandlerOutcome.RetryableFailure, result.Outcome);
                    Assert.AreEqual(DurableProcessingNodeStatus.RetryableFailure, manifestNode?.Status, log.DescribeFailures());
                    var failure = Assert.ContainsSingle(log.Failures.Where(entry => entry.Step == "OverlayManifest")).Error;
                    Assert.AreEqual(typeof(ArgumentException), failure.GetType());
                    var exception = (ArgumentException)failure;
                    Assert.AreEqual("orderedLayers", exception.ParamName);
                    StringAssert.Contains(exception.Message, "Manifest inputs do not match product references.", StringComparison.Ordinal);
                    continue;
                }

                Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, log.DescribeFailures());
                await laneStore.CompleteAsync(lease, token).ConfigureAwait(false);
                Assert.AreEqual(DurableProcessingNodeStatus.Completed, manifestNode?.Status);
                var manifestBytes = await SiloInfrastructureFixture.ReadProductBytesAsync(
                    provider, Assert.ContainsSingle(manifestNode!.Outputs), token).ConfigureAwait(false);
                var manifest = LayeredPresentationJson.ParseManifest(manifestBytes).Document;
                Assert.IsNotNull(manifest);
                Assert.AreEqual((width, height), (manifest.BaseProduct.Compatibility.WidthPixels, manifest.BaseProduct.Compatibility.HeightPixels));
                var layerKinds = manifest.Layers.Select(layer => layer.LayerKind).ToArray();
                CollectionAssert.Contains(layerKinds, "environment");

                var materialization = await processing.ReadNodeAsync(captureId, "PresentationMaterializer", token).ConfigureAwait(false);
                Assert.AreEqual(DurableProcessingNodeStatus.Completed, materialization?.Status);
                var output = Assert.ContainsSingle(materialization!.Outputs);
                Assert.AreEqual("installer-annotated-preview", output.Artifact.Variant);
                Assert.AreEqual((width, height), (output.Descriptor!.Layout.Width, output.Descriptor.Layout.Height));

                if (quantifyCloud)
                {
                    var assessmentNode = await processing.ReadNodeAsync(captureId, "CloudAssessment", token).ConfigureAwait(false);
                    var assessmentBytes = await SiloInfrastructureFixture.ReadProductBytesAsync(
                        provider, Assert.ContainsSingle(assessmentNode!.Outputs), token).ConfigureAwait(false);
                    var assessment = CloudAssessmentJson.Parse(assessmentBytes).Assessment;
                    Assert.AreEqual(CloudAssessmentStatus.Quantified, assessment?.Status, string.Join(", ", assessment?.ReasonCodes ?? []));
                    CollectionAssert.Contains(layerKinds, "cloud-mask");
                    CollectionAssert.Contains(layerKinds, "cloud-labels");
                }
            }

            if (fixedLayer is null)
            {
                var backlogs = await laneStore.ReadBacklogsAsync(token).ConfigureAwait(false);
                var standard = backlogs.Single(lane => lane.Lane == "standard");
                Assert.IsTrue(standard.Required);
                Assert.AreEqual((0L, 0L, 0L, 0L), (standard.PendingCount, standard.LeasedCount, standard.RetryCount, standard.QuarantineCount));
                var state = provider.GetRequiredService<CaptureLaneState>();
                state.Update(backlogs);
                Assert.AreEqual(CaptureLaneAvailability.Healthy, state.Snapshot.Availability);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<CameraModuleConfig> LoadOverlayProfileAsync(
        string root, CameraPixelFormat format, int width, bool quantifyCloud, string? fixedLayer)
    {
        var fixture = Path.Combine(CameraAgentStateContractLabelTests.RepositoryRoot(), "tests", "fixtures",
            "installer-configuration-defaults", $"{CameraConfigurationDefaultsVersion.LatestId}.camera-module.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(fixture).ConfigureAwait(false))!;
        if (format == CameraPixelFormat.BayerRggb16)
        {
            var bayer = JsonNode.Parse(await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "virtual-asi178mc.full.json")).ConfigureAwait(false))!;
            json["rig"] = bayer["rig"]!.DeepClone();
            json["module"] = bayer["module"]!.DeepClone();
        }
        else if (width == 484)
        {
            var readout = json["rig"]!["readout"]!;
            readout["binX"] = 4;
            readout["binY"] = 4;
            readout["binningAlgorithm"] = "DigitalAverageV1";
            readout["strideBytes"] = width * sizeof(ushort);
        }
        var moduleOptions = json["module"]!["options"]!;
        moduleOptions["illuminationMode"] = "ControlledNight";
        moduleOptions["fixedSceneUtc"] = OverlayUtc;
        var steps = json["pipeline"]!["steps"]!.AsArray();
        if (quantifyCloud)
        {
            var cloud = steps.Single(node => (string?)node?["id"] == "CloudAssessment")!["options"]!;
            cloud["clearReferenceManifestPath"] = SiloArtifactStorage.RawReference(ClearReferenceId, ".json");
            cloud["minimumReferenceSignal"] = 1;
        }
        if (fixedLayer is not null)
        {
            var options = steps.Single(node => (string?)node?["id"] == fixedLayer)!["options"]!;
            options["widthPixels"] = 1936;
            options["heightPixels"] = 1216;
        }

        var path = Path.Combine(root, "camera-module.json");
        await File.WriteAllTextAsync(path, json.ToJsonString()).ConfigureAwait(false);
        var loader = new FileCameraAgentConfigurationLoader(Options.Create(new CameraAgentHostOptions
        {
            ConfigFilePath = path,
            Observatory = new ObservatoryLocation(35.347, -113.878, 0, "America/Phoenix")
        }), NullLogger<FileCameraAgentConfigurationLoader>.Instance);
        var profile = await loader.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        return profile with
        {
            CenteredExposure = new("overlay-fixture", CenteredExposureProfile.CurrentExecutionVersion),
            DeploymentLocation = DeploymentLocationSnapshot.Create("overlay-site", 1, "fixture",
                null, DateTimeOffset.UnixEpoch, null, 35.347, -113.878, 0, "America/Phoenix")
        };
    }

    private static ValueTask PublishClearReferenceAsync(
        IServiceProvider provider, ReconstructionDescriptor raw, ReadOnlyMemory<byte> pixels, CancellationToken token)
    {
        var reference = raw with { Artifact = raw.Artifact with { ArtifactId = ClearReferenceId } };
        var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, reference,
            SiloArtifactStorage.RawReference(ClearReferenceId, ".bin"));
        return SiloInfrastructureFixture.PublishArtifactAsync(provider.GetRequiredService<SiloArtifactStorage>(), reference,
            CaptureContractJson.ComputeDescriptorSha256(reference), pixels, SiloArtifactStorage.RawEvidenceRevision,
            CaptureContractJson.Serialize(manifest), token);
    }

    private sealed class OverlayCaptureLog : ILogger<StandardCaptureLaneHandler>
    {
        public List<(string Step, Exception Error)> Failures { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null && state is IReadOnlyList<KeyValuePair<string, object?>> properties &&
                properties.FirstOrDefault(property => property.Key == "Step").Value is string step)
                Failures.Add((step, exception));
        }

        public string DescribeFailures() =>
            string.Join(Environment.NewLine, Failures.Select(failure => $"{failure.Step} {failure.Error}"));
    }
}
