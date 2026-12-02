using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Gallery;

public sealed partial class CameraAgentArtifactServiceTests
{
    [TestMethod]
    [DataRow(0, 0, CenteredViewReadiness.Ready)]
    [DataRow(1, 0, CenteredViewReadiness.Incompatible)]
    [DataRow(0, 60, CenteredViewReadiness.Incompatible)]
    public async Task CenteredViewLayerProducerPublishesOnlyExactUtcSatelliteShuttersAsync(
        int closingTickDelta, int closingOffsetMinutes, CenteredViewReadiness expectedReadiness)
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
        var end = descriptor.Timing.ExposureEndedUtc.AddTicks(closingTickDelta).ToOffset(TimeSpan.FromMinutes(closingOffsetMinutes));
        var status = new CaptureSatelliteStatusV1(CaptureSatelliteProducts.StatusSchema, descriptorHash, "Complete", "None", 1,
            "ConfiguredRig", new(descriptor.Timing.ExposureStartedUtc, end), new("fixture", OrbitalPopulationCompleteness.Unknown, []),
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

        var published = await layerProducer.PublishAsync(single.Base.BaseId, CenteredViewLayerScope.Contributor,
            new(input.Key, slot, ExposureProductAvailability.Available, 1, reference, null),
            new(OrbitalTrackPresentation.CenteredLayerKind, 400, false), descriptor.Timing.ExposureEndedUtc, cancellationToken: token)
            .ConfigureAwait(false);
        Assert.IsNotNull(published);
        var retained = await views.ReadRevisionAsync(published.Base.BaseId, published.Revision.RevisionId, token).ConfigureAwait(false);
        Assert.IsNotNull(retained);
        var layer = Assert.ContainsSingle(retained.Revision.Layers);
        Assert.AreEqual(expectedReadiness, layer.Readiness);
        if (expectedReadiness == CenteredViewReadiness.Ready)
        {
            Assert.IsNotNull(layer.Drawable);
            Assert.IsNotNull(layer.Satellite);
            CollectionAssert.AreEqual(bytes, OrbitalContract.SerializeCanonical(layer.Satellite));
        }
        else
        {
            Assert.IsNull(layer.Drawable);
            Assert.IsNull(layer.Satellite);
            Assert.AreEqual("centered.satellite-exposure-mismatch", layer.Reason);
        }
    }
}
