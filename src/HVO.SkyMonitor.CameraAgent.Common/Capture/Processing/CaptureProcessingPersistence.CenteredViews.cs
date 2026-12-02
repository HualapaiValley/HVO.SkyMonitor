using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.Processing;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed partial class CaptureProcessingPersistence
{
    private const string CenteredViewPublicationProducer = "centered-view-publication";
    private const string CenteredViewPreviewNode = CenteredViewPublicationProducer + "-preview";

    internal async ValueTask PublishSiloArchiveAsync(ReconstructionDescriptor reference, Guid executionId, string nodeId,
        CancellationToken cancellationToken)
    {
        var copies = await _store.ReadCommittedArchivePublicationsAsync(executionId, nodeId, cancellationToken,
            SiloCaptureProcessingStep.SiloArchiveEvidenceVersion).ConfigureAwait(false);
        if (copies.Count == 0) return;

        var dependencies = new List<SiloManifestDependency>(copies.Count * 2);
        foreach (var (artifact, identity) in copies.Distinct())
        {
            var id = Guid.ParseExact(artifact, "D");
            var output = await RequireOutputAsync(id, reference.Capture.CaptureId, cancellationToken).ConfigureAwait(false);
            var evidenceSha = SiloHash.Sha256(output.EvidenceJson);
            if (output.OutputIdentitySha256 != identity)
                throw new InvalidDataException("The centered archive selection differs from its committed Silo evidence.");
            dependencies.Add(new(artifact, identity, SiloCenteredViews.LowerHex(output.Artifact.ChecksumSha256), SiloDependencyKind.Reopen, true));
            dependencies.Add(new(artifact, SiloArtifactStorage.ProductEvidenceRevision, evidenceSha, SiloDependencyKind.Reopen, true));
        }

        var group = CaptureContractJson.ComputeCanonicalJsonSha256(JsonSerializer.SerializeToElement(new { executionId, nodeId }));
        var draft = new SiloGroupDraft("centered-archive", SiloCenteredViews.LowerHex(group), "1",
            reference.Timing.DurableIngressUtc.ToUniversalTime(), reference.Timing.ExposureStartedUtc.ToUniversalTime(),
            reference.Timing.ExposureEndedUtc.ToUniversalTime(), [], dependencies,
            new([], RetentionCaptureId: reference.Capture.CaptureId.ToString("N")), CameraId: reference.Capture.RigId);
        _faultInjector.Inject(CaptureProcessingFaultPoint.AfterArchiveCopyCommittedBeforeReceipt, nodeId);
        await Silo.PublishAsync(draft, null, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<ProcessingArtifact> ReadCenteredViewProductAsync(Guid captureId, CenteredViewArtifact pin,
        CancellationToken cancellationToken)
    {
        var output = await RequireCenteredViewOutputAsync(captureId, pin, cancellationToken).ConfigureAwait(false);
        return CreateProcessingArtifact(output, await RestoreOutputAsync(output, cancellationToken).ConfigureAwait(false));
    }

    internal async ValueTask<ProcessingProduct> ReadCenteredViewRetainedProductAsync(Guid captureId, CenteredViewArtifact pin,
        CancellationToken cancellationToken)
    {
        var output = await RequireCenteredViewOutputAsync(captureId, pin, cancellationToken).ConfigureAwait(false);
        return (await RestoreOutputAsync(output, cancellationToken).ConfigureAwait(false)).Product;
    }

    internal async ValueTask<ProcessingArtifact> ReadCenteredViewParentAsync(Guid captureId, Guid artifactId,
        CancellationToken token)
    {
        var output = await RequireOutputAsync(artifactId, captureId, token).ConfigureAwait(false);
        return CreateProcessingArtifact(output, await RestoreOutputAsync(output, token).ConfigureAwait(false));
    }

    internal async ValueTask<(ProcessingArtifact Artifact, ExposureMeasurementV1 Measurement)> ReadCenteredViewMeasurementAsync(
        Guid captureId, CenteredViewArtifact pin, CancellationToken cancellationToken)
    {
        var output = await RequireCenteredViewOutputAsync(captureId, pin, cancellationToken).ConfigureAwait(false);
        var restored = await RestoreOutputAsync(output, cancellationToken).ConfigureAwait(false);
        return (CreateProcessingArtifact(output, restored), ExposureMeasurementProducts.Read(restored.Product));
    }

    internal async ValueTask<(ProcessingArtifact Artifact, ExposureMeasurementV1 Measurement)> ReadCenteredViewMeasurementParentAsync(
        Guid captureId, Guid artifactId, CancellationToken cancellationToken)
    {
        var output = await RequireOutputAsync(artifactId, captureId, cancellationToken).ConfigureAwait(false);
        var restored = await RestoreOutputAsync(output, cancellationToken).ConfigureAwait(false);
        return (CreateProcessingArtifact(output, restored), ExposureMeasurementProducts.Read(restored.Product));
    }

    internal async ValueTask<(ProcessingArtifact Artifact, RegionalStellarVisibilityV1 Visibility)> ReadCenteredViewRegionalVisibilityAsync(
        Guid captureId, CenteredViewArtifact pin, CancellationToken cancellationToken)
    {
        var output = await RequireCenteredViewOutputAsync(captureId, pin, cancellationToken).ConfigureAwait(false);
        var restored = await RestoreOutputAsync(output, cancellationToken).ConfigureAwait(false);
        return (CreateProcessingArtifact(output, restored), RegionalStellarVisibilityProducts.Read(restored.Product));
    }

    private async ValueTask<DurableProcessingOutput> RequireCenteredViewOutputAsync(Guid captureId, CenteredViewArtifact pin,
        CancellationToken cancellationToken)
    {
        var output = await RequireOutputAsync(pin.ArtifactId, captureId, cancellationToken).ConfigureAwait(false);
        if (output.OutputIdentitySha256 != pin.IdentitySha256 || output.Artifact.ChecksumSha256 != pin.PayloadSha256)
            throw new InvalidDataException("The retained centered product does not match its execution binding.");
        return output;
    }

    internal ValueTask PersistCenteredViewProductAsync(
        ReconstructionDescriptor reference, ProcessingProduct product, CancellationToken cancellationToken)
    {
        var nodeId = product.Role == FrameArtifactRole.Preview ? CenteredViewPreviewNode : CenteredViewPublicationProducer + "-layer";
        return PersistOnDemandProductsAsync(reference, nodeId, [product], cancellationToken, CenteredViewPublicationProducer);
    }

    internal async ValueTask PersistOnDemandProductsAsync(ReconstructionDescriptor reference, string nodeId,
        IReadOnlyList<ProcessingProduct> products, CancellationToken cancellationToken, string? producer = null)
    {
        foreach (var product in products) ValidateProductForPublication(product);
        var gate = StorageLifecycleLock.ForRoot(_storageRoot);
        await StorageLifecycleLock.WaitAsync(gate, producer ?? nodeId, _logger, cancellationToken).ConfigureAwait(false);
        try
        {
            var outputs = products.Select(product => DescribeMetadataProduct(reference, nodeId, product)).ToList();
            await PersistSiloOutputsAsync(reference, outputs, products, nodeId, null, cancellationToken).ConfigureAwait(false);
            _faultInjector.Inject(CaptureProcessingFaultPoint.AfterOutputsPublishedBeforeNodeCommit, producer ?? nodeId);
            var primary = products[0];
            var node = new CaptureProcessingGraphNode(nodeId, OnDemandMaterializationStep.Instance, [], false,
                primary.Recipe.Descriptor.Name, primary.Role, primary.Variant, primary.Recipe.IdentitySha256);
            await _store.WriteNodeAsync(reference.Capture.CaptureId, node, DurableProcessingNodeStatus.Completed, null, 1,
                reference.Profiles.Processing.Sha256, null, _timeProvider.GetUtcNow(), null,
                ProcessingOutcomeStatus.Produced, [], 0, null, outputs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
