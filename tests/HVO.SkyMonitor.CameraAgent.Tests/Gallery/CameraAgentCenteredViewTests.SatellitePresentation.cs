using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Gallery;

public sealed partial class CameraAgentArtifactServiceTests
{
    [TestMethod]
    [DataRow("exact", null)]
    [DataRow("shifted-end", "centered.satellite-exposure-mismatch")]
    [DataRow("non-utc-start", "centered.satellite-interval-not-utc")]
    [DataRow("non-utc-end", "centered.satellite-interval-not-utc")]
    [DataRow("uncommitted", "centered.satellite-raw-manifest-unavailable")]
    [DataRow("foreign-descriptor", "centered.satellite-raw-manifest-mismatch")]
    [DataRow("foreign-camera", "centered.satellite-camera-run-mismatch")]
    [DataRow("foreign-run", "centered.satellite-camera-run-mismatch")]
    [DataRow("unreadable-shutter", "centered.satellite-named-shutter-unavailable")]
    [DataRow("legacy-replay", "centered.satellite-exposure-mismatch")]
    [DataRow("quarantine-replay", "centered.satellite-camera-run-mismatch")]
    [DataRow("restore-replay", "centered.satellite-raw-manifest-unavailable")]
    [DataRow("ready-quarantine-replay", null)]
    public async Task SatellitePresentationPublishesOnlyExactUtcShuttersAndRetainsRejectionReasonsAsync(
        string evidenceCase, string? expectedReason)
    {
        using var fixture = await ArtifactFixture.CreateAsync().ConfigureAwait(false);
        var token = CancellationToken.None;
        var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = fixture.Root });
        using var telemetry = new CaptureProcessingTelemetry();
        var persistence = new CaptureProcessingPersistence(options, fixture.ProcessingStore, telemetry,
            NullLogger<CaptureProcessingPersistence>.Instance, silo: fixture.Storage);
        var views = new SqliteCenteredViews(fixture.ProcessingStore, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance);
        var baseProducer = new CenteredViewProducer(persistence, fixture.Service, views, options, fixture.ProcessingStore);
        var layerProducer = new CenteredViewLayerProducer(views, persistence);

        var raw = await fixture.AddRawAsync().ConfigureAwait(false);
        var descriptor = raw.Manifest.Descriptor;
        var capture = descriptor.Capture;
        var stream = new CenteredViewStream(new(capture.AgentId, "satellite-camera"), Guid.NewGuid(), "satellite-test");
        var input = new ExposureInputV1(new(stream.Camera, stream.RunId, capture.CaptureId), descriptor,
            new(descriptor.Layout, new RigOrientation(0, 0, 0), descriptor.Profiles.Rig.Sha256, "optics", null));
        var execution = Guid.NewGuid();
        var single = await baseProducer.PublishSingleAsync(stream, execution, capture.CaptureSequence,
            new(input, LinearExposureDisposition.Unsupported, 1, null, null, "raw-fallback"), new(), token).ConfigureAwait(false);
        Assert.IsNotNull(single);

        var rawPin = descriptor.Artifact;
        var descriptorHash = CaptureContractJson.ComputeDescriptorSha256(descriptor);
        var rawArtifact = new ProcessingArtifact(rawPin.ArtifactId, FrameArtifactRole.Raw, rawPin.Variant,
            ProcessingIdentity.CreateRecipeIdentity(rawPin.Recipe).IdentitySha256, rawPin.MediaType, descriptor.Layout, raw.Payload,
            rawPin.CreatedUtc, descriptor.Controls.EffectiveExposure, CameraAgentRecipeExecutionAdapter.CreateCompatibility(descriptor));
        var offset = TimeSpan.FromHours(1);
        var start = descriptor.Timing.ExposureStartedUtc;
        var end = descriptor.Timing.ExposureEndedUtc;
        var interval = evidenceCase switch
        {
            "shifted-end" or "restore-replay" => new OrbitalUtcInterval(start, end.AddTicks(1)),
            "non-utc-start" => new OrbitalUtcInterval(start.ToOffset(offset), end),
            "non-utc-end" or "legacy-replay" => new OrbitalUtcInterval(start, end.ToOffset(offset)),
            _ => new OrbitalUtcInterval(start, end)
        };
        var status = new CaptureSatelliteStatusV1(CaptureSatelliteProducts.StatusSchema, descriptorHash, "Complete", "None", 1,
            "ConfiguredRig", interval, new("fixture", OrbitalPopulationCompleteness.Unknown, []),
            null, null, "Bundled", "Unknown", true, "Unknown");
        var bytes = OrbitalContract.SerializeCanonical(status);
        var checksum = ProcessingIdentity.ComputePayloadSha256(bytes);
        const string version = "satellite-test-v1";
        var recipe = ProcessingIdentity.CreateRecipeIdentity(
            new ProcessingRecipeDefinition("satellite-test-status", "1.0.0", version, ProcessingOperationKind.Analyzer),
            JsonSerializer.SerializeToElement(new { checksum }));
        var statusProduct = ProcessingRecipeSupport.CreateProduct(FrameArtifactRole.Metadata, "satellite-test-status",
            CaptureSatelliteProducts.StatusMediaType, null, bytes, recipe, [new("satellite-test-status", version)], [rawArtifact],
            rawArtifact.Integration, rawArtifact.Compatibility, ProcessingProductKind.Metadata, CaptureSatelliteProducts.StatusSchema, checksum);
        await persistence.PersistCenteredViewProductAsync(descriptor, statusProduct, token).ConfigureAwait(false);
        var parent = await persistence.ReadCenteredViewParentAsync(capture.CaptureId,
            ProcessingIdentity.CreateArtifactId(statusProduct.OutputIdentitySha256), token).ConfigureAwait(false);
        var payload = PresentationLayerPayloadJson.Create(checksum, descriptor.Layout.Width, descriptor.Layout.Height,
            segments: [new(new(.5, .5), new(1.5, 1.5), 1, new(255, 220, 64))]);
        var product = PresentationProcessingProducts.CreateLayerProduct(payload, "satellite-test-layer", [parent], version);
        await persistence.PersistCenteredViewProductAsync(descriptor, product, token).ConfigureAwait(false);
        var slot = new ExposureProductSlot(execution, "satellite-test", payload.SchemaVersion, product.Variant);
        var reference = new ExposureProductRef(input.Key, slot, ProcessingIdentity.CreateArtifactId(product.OutputIdentitySha256),
            product.OutputIdentitySha256, product.ChecksumSha256, payload.ContentIdentitySha256);

        var manifestCase = evidenceCase switch
        {
            "quarantine-replay" => "foreign-camera",
            "restore-replay" => "uncommitted",
            _ => evidenceCase
        };
        if (manifestCase == "uncommitted")
            await fixture.ExecuteAsync("UPDATE raw_captures SET state = 'quarantined';").ConfigureAwait(false);
        else if (manifestCase is "foreign-descriptor" or "foreign-camera" or "foreign-run" or "unreadable-shutter")
            await ReplaceSatelliteRawManifestAsync(fixture, raw.Manifest, stream, manifestCase, token).ConfigureAwait(false);

        CenteredView? legacy = null;
        if (evidenceCase == "legacy-replay")
        {
            legacy = await views.PublishLayerAsync(single.Base.BaseId,
                new(new(OrbitalTrackPresentation.CenteredLayerKind, CenteredViewLayerScope.Contributor, capture.CaptureId),
                    1, new(reference.ArtifactId, reference.OutputIdentitySha256, reference.PayloadSha256), end,
                    CenteredViewReadiness.Incompatible, "centered.satellite-exposure-mismatch", null), token).ConfigureAwait(false);
            Assert.IsNotNull(legacy);
        }

        ValueTask<CenteredView?> PublishAsync() => layerProducer.PublishAsync(single.Base.BaseId, CenteredViewLayerScope.Contributor,
            new(input.Key, slot, ExposureProductAvailability.Available, 1, reference, null),
            new(OrbitalTrackPresentation.CenteredLayerKind, 400, false), end, cancellationToken: token);

        var published = await PublishAsync().ConfigureAwait(false);
        Assert.IsNotNull(published);
        if (legacy is not null)
            Assert.AreEqual(legacy.Revision.RevisionId, published.Revision.RevisionId);
        var retained = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(retained);
        var layer = Assert.ContainsSingle(retained.Revision.Layers);
        if (expectedReason is null)
        {
            Assert.AreEqual(CenteredViewReadiness.Ready, layer.Readiness);
            Assert.IsNotNull(layer.Drawable);
            Assert.IsNotNull(layer.Satellite);
            CollectionAssert.AreEqual(bytes, OrbitalContract.SerializeCanonical(layer.Satellite));
        }
        else
        {
            Assert.AreEqual(CenteredViewReadiness.Incompatible, layer.Readiness);
            Assert.IsNull(layer.Drawable);
            Assert.IsNull(layer.Satellite);
            Assert.AreEqual(expectedReason, layer.Reason);
        }

        if (evidenceCase is not ("quarantine-replay" or "restore-replay" or "ready-quarantine-replay"))
            return;

        await fixture.ExecuteAsync(evidenceCase == "restore-replay"
            ? "UPDATE raw_captures SET state = 'committed';"
            : "UPDATE raw_captures SET state = 'quarantined';").ConfigureAwait(false);
        if (evidenceCase == "ready-quarantine-replay")
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => PublishAsync().AsTask()).ConfigureAwait(false);
            Assert.AreEqual("The evidence order was already committed with different content.", error.Message);
            return;
        }

        var replay = await PublishAsync().ConfigureAwait(false);
        Assert.IsNotNull(replay);
        Assert.AreEqual(published.Revision.RevisionId, replay.Revision.RevisionId);
        Assert.AreEqual(expectedReason, Assert.ContainsSingle(replay.Revision.Layers).Reason);
    }

    private static async Task ReplaceSatelliteRawManifestAsync(ArtifactFixture fixture, ArtifactManifestV2 manifest,
        CenteredViewStream stream, string evidenceCase, CancellationToken token)
    {
        var descriptor = manifest.Descriptor;
        var camera = evidenceCase == "foreign-camera" ? stream.Camera with { CameraId = "other-camera" } : stream.Camera;
        var runId = evidenceCase == "foreign-run" ? Guid.NewGuid() : stream.RunId;
        var attempt = new ExposureAttemptKey(camera, runId, 1, Guid.NewGuid());
        manifest = evidenceCase switch
        {
            "foreign-descriptor" => manifest with { Descriptor = descriptor with { Artifact = descriptor.Artifact with { ArtifactId = Guid.NewGuid() } } },
            "unreadable-shutter" => manifest with { Scene = NamedSatelliteSceneWithoutScenario(descriptor) },
            _ => manifest with
            {
                CaptureGraphRevisionId = new string('A', 64),
                CenteredExposure = new(attempt, attempt with { Ordinal = 2, AttemptId = Guid.NewGuid() }, new string('B', 64))
            }
        };
        Assert.IsTrue(manifest.Validate().IsValid);
        var bytes = CaptureContractJson.Serialize(manifest);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(fixture.Root, "journal", "raw-ingress.db")}");
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE raw_captures SET manifest_json = $manifest, manifest_sha256 = $checksum WHERE capture_id = $id;";
        command.Parameters.AddWithValue("$manifest", bytes);
        command.Parameters.AddWithValue("$checksum", CaptureContractJson.ComputeManifestSha256(bytes));
        command.Parameters.AddWithValue("$id", descriptor.Capture.CaptureId.ToString("N"));
        Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
    }

    private static SceneProvenance NamedSatelliteSceneWithoutScenario(ReconstructionDescriptor descriptor)
    {
        var start = descriptor.Timing.ExposureStartedUtc;
        var shutter = VirtualExposureProvenance.Create(descriptor.Timing.RequestedStartUtc, start, start,
            descriptor.Controls.EffectiveExposure, VirtualExposureTimeMapping.ShutterUtc);
        return new("scene", "rig", "fixture", "v1", new string('A', 64), "projection", "v1", "v1", "v1",
            CatalogId: "fixture", SceneUtc: shutter.CelestialMidpointUtc, VirtualExposure: shutter);
    }
}
