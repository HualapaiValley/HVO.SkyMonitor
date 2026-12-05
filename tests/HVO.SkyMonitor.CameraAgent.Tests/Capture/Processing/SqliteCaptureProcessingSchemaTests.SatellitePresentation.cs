using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class SqliteCaptureProcessingSchemaTests
{
    [TestMethod]
    public async Task SatellitePresentationRequiresAnIntactCommittedRawManifestForStandaloneCaptures()
    {
        using var fixture = await SchemaFixture.CreateAsync(initializeProcessing: true).ConfigureAwait(false);
        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        var views = new SqliteCenteredViews(processing, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance);
        var journal = new SqliteRawCaptureJournal(fixture.DatabasePath, 1);
        var token = TestContext.CancellationToken;
        var raw = ViewDefinition(ViewScope(), 1).Reference.Input.Raw;
        var id = raw.Capture.CaptureId;
        Assert.IsNull(await views.ReadCommittedRawManifestAsync(id, token).ConfigureAwait(false));
        var identity = await journal.ReserveIdentityAsync(raw.Capture.AgentId, id, raw.Artifact.ArtifactId, token).ConfigureAwait(false);
        var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, raw, "frames/raw.bin");
        var bytes = CaptureContractJson.Serialize(manifest);
        var hash = CaptureContractJson.ComputeManifestSha256(bytes);
        await journal.CommitAsync(new RawIngressJournalEntry(identity.AgentId, identity.CaptureSequence, id, identity.ArtifactId,
            CaptureContractJson.ComputeDescriptorSha256(raw), hash, raw.Artifact.ChecksumSha256, raw.Layout.ByteLength,
            manifest.RelativeArtifactPath, "frames/raw.json", bytes, raw.Timing.ExposureStartedUtc, raw.Timing.DurableIngressUtc),
            null, null, [], token).ConfigureAwait(false);
        var retained = await views.ReadCommittedRawManifestAsync(id, token).ConfigureAwait(false);
        Assert.IsNotNull(retained);
        Assert.IsNull(retained.CenteredExposure);
        Assert.AreEqual(hash, CaptureContractJson.ComputeManifestSha256(retained));

        using var connection = await fixture.OpenAsync().ConfigureAwait(false);
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE raw_captures SET state = 'quarantined' WHERE capture_id = $id;";
        update.Parameters.AddWithValue("$id", id.ToString("N"));
        Assert.AreEqual(1, await update.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        Assert.IsNull(await views.ReadCommittedRawManifestAsync(id, token).ConfigureAwait(false));
        update.CommandText = "UPDATE raw_captures SET state = 'committed', manifest_json = X'7B7D' WHERE capture_id = $id;";
        Assert.AreEqual(1, await update.ExecuteNonQueryAsync(token).ConfigureAwait(false));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => views.ReadCommittedRawManifestAsync(id, token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SatellitePresentationEnrichesLegacyEvidenceOnceAndPreservesBothArchiveRevisions()
    {
        using var fixture = await SchemaFixture.CreateAsync(initializeProcessing: true).ConfigureAwait(false);
        using var processing = new SqliteCaptureProcessingStore(fixture.Options);
        var store = new SqliteCenteredViews(processing, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance);
        var token = TestContext.CancellationToken;
        var definition = ViewDefinition(ViewScope(), 103);
        var reference = definition.Reference;
        var initial = ExampleLayer(definition, "predicted-satellites", 3);
        var legacy = initial with { Key = initial.Key with { Scope = CenteredViewLayerScope.Contributor } };
        var first = await store.RegisterBaseAsync(definition, [legacy], token).ConfigureAwait(false);
        var baseId = first.Base.BaseId;
        var status = new CaptureSatelliteStatusV1(CaptureSatelliteProducts.StatusSchema, new string('C', 64),
            "Complete", "None", 1, "ConfiguredRig", new(reference.ExposureStartedUtc, reference.ExposureEndedUtc),
            new("ISS", OrbitalPopulationCompleteness.Partial, ["ISS only"]), reference.ExposureStartedUtc.AddDays(-1),
            30, "Bundled", "Unknown", true, "Stale");
        var enriched = legacy with { Satellite = status };
        var written = await store.PublishLayerAsync(baseId, enriched, token).ConfigureAwait(false);
        Assert.IsNotNull(written);
        Assert.AreNotEqual(first.Revision.RevisionId, written.Revision.RevisionId);
        Assert.AreEqual(written.Revision.RevisionId,
            (await store.PublishLayerAsync(baseId, enriched, token).ConfigureAwait(false))?.Revision.RevisionId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.PublishLayerAsync(baseId, enriched with { Satellite = status with { ElementFreshness = "Fresh" } }, token).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.PublishLayerAsync(baseId, enriched with { Key = initial.Key }, token).AsTask()).ConfigureAwait(false);
        var planningInterval = status.Exposure with { EndUtc = reference.ExposureEndedUtc.AddMinutes(5) };
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.PublishLayerAsync(baseId,
            enriched with { EvidenceOrder = 4, Satellite = status with { Exposure = planningInterval } }, token).AsTask()).ConfigureAwait(false);
        var old = await store.ReadRevisionAsync(baseId, first.Revision.RevisionId, token).ConfigureAwait(false);
        var current = await store.ReadRevisionAsync(baseId, written.Revision.RevisionId, token).ConfigureAwait(false);
        Assert.IsNull(Assert.ContainsSingle(old!.Revision.Layers).Satellite);
        var retained = Assert.ContainsSingle(current!.Revision.Layers);
        Assert.AreEqual(legacy.Drawable!.LayerIdentitySha256, retained.Drawable?.LayerIdentitySha256);
        CollectionAssert.AreEqual(OrbitalContract.SerializeCanonical(status), OrbitalContract.SerializeCanonical(retained.Satellite));
    }

    [TestMethod]
    public void SatellitePresentationRequiresBothExactShutterTicksAndTheCommittedDescriptor()
    {
        var source = ViewDefinition(ViewScope(), 105).Reference;
        var raw = source.Input.Raw;
        var start = source.ExposureStartedUtc.AddTicks(2345);
        var shutter = VirtualExposureProvenance.Create(raw.Timing.RequestedStartUtc, start, start,
            raw.Controls.EffectiveExposure, VirtualExposureTimeMapping.ShutterUtc);
        var parameters = JsonSerializer.SerializeToElement(new { });
        var scenario = new TransientScenarioProvenance("scenario-v1", "fixture", "v1", "v1",
            CaptureContractJson.ComputeCanonicalJsonSha256(parameters), 1, start, start, shutter.ScenarioEndUtc, 2, 1, 0, parameters);
        var scene = new SceneProvenance("scene", "rig", "fixture", "v1", new string('A', 64),
            "projection", "v1", "v1", "v1", CatalogId: "fixture", TransientScenario: scenario,
            VirtualExposure: shutter, SceneUtc: shutter.CelestialMidpointUtc);
        var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, raw, "frames/raw.bin") { Scene = scene };
        var interval = new OrbitalUtcInterval(start, shutter.ScenarioEndUtc);
        var descriptorInterval = new OrbitalUtcInterval(source.ExposureStartedUtc, source.ExposureEndedUtc);
        Assert.IsNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, descriptorInterval, manifest with { Scene = null }));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, descriptorInterval, null));
        var key = source.Input.Key;
        var attempt = new ExposureAttemptKey(key.Camera, key.RunId, 1, Guid.NewGuid());
        var bound = manifest with
        {
            CenteredExposure = new(attempt, attempt with { Ordinal = 2, AttemptId = Guid.NewGuid() }, new string('F', 64))
        };
        Assert.IsNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval, bound));
        var otherRun = source with { Input = source.Input with { Key = key with { RunId = Guid.NewGuid() } } };
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(otherRun, interval, bound));
        var otherCamera = source with { Input = source.Input with { Key = key with { Camera = key.Camera with { CameraId = "other" } } } };
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(otherCamera, interval, bound));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, descriptorInterval, manifest));
        Assert.IsNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval, manifest));
        var nonUtcOffset = TimeSpan.FromHours(1);
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval with { StartUtc = start.ToOffset(nonUtcOffset) }, manifest));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval with { EndUtc = interval.EndUtc.ToOffset(nonUtcOffset) }, manifest));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval with { StartUtc = start.AddTicks(-1) }, manifest));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval with { EndUtc = interval.EndUtc.AddTicks(1) }, manifest));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, new(start.AddMinutes(-3), start.AddMinutes(2)), manifest));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval, manifest with
        {
            Descriptor = raw with
            {
                Artifact = raw.Artifact with { ArtifactId = Guid.NewGuid() }
            }
        }));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval, manifest with { Scene = null }));
        Assert.IsNotNull(CenteredViewLayerProducer.GetSatelliteShutterRejection(source, interval, manifest with
        {
            Scene = scene with { TransientScenario = scenario with { IntegrationEndUtc = interval.EndUtc.AddTicks(1) } }
        }));
    }
}
