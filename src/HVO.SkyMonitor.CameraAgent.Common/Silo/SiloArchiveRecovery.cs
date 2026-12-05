using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Read-only recovery authority from a receipt authenticated outside the primary.</summary>
internal static class SiloArchiveRecovery
{
    /// <summary>
    /// Rebuild only as far as a separately trusted receipt that still verifies. The old SQLite checkpoint can certify
    /// its own commits and settled publications. The receipt can extend that prefix but cannot certify completeness or
    /// authorize capture, replication, retention, or a new writer generation.
    /// </summary>
    internal static async ValueTask<SiloRebuildResult> RebuildThroughReceiptAsync(
        SiloStateRoot root, SiloStorageBinding binding, SiloStoreSet stores, SiloArchiveStore archive,
        ISiloGenerationWitness witness, ISiloAnchorTrust anchorTrust, SiloWriterEvidence checkpoint,
        CameraAgentSiloArchiveReceipt authenticatedReceipt, TimeProvider clock, CancellationToken cancellationToken)
    {
        var position = new SiloJournalPosition(authenticatedReceipt.ReceiptGeneration, authenticatedReceipt.ReceiptSequence);
        var publication = new SiloPublicationRef(authenticatedReceipt.GroupId, authenticatedReceipt.RevisionId,
            new(authenticatedReceipt.PublicationGeneration, authenticatedReceipt.PublicationSequence), authenticatedReceipt.PublicationIndex);
        if (archive.Marker.SourceBindingId != binding.BindingId || archive.Marker.StoreId != authenticatedReceipt.StoreId ||
            archive.Marker.Bucket != authenticatedReceipt.Bucket || checkpoint.Head is not { } cutoff || position <= cutoff)
            throw new SiloConflictException("silo.archive-recovery-binding", "The receipted archive is not a successor to this Silo checkpoint.");

        await archive.VerifyAsync(cancellationToken).ConfigureAwait(false);
        var receipt = new SiloCommittedSegment(position, authenticatedReceipt.ReceiptSha256, authenticatedReceipt.ReceiptVersionId);
        _ = await new SiloArchiveVerification(archive, clock).ReadReceiptAsync(receipt, publication, verifyCopies: true, cancellationToken)
            .ConfigureAwait(false);

        var evidence = checkpoint with { Head = position, HeadSha256 = receipt.Sha256 };
        var walker = new SiloJournalWalker(archive.Objects, binding, witness);
        var bound = SiloJournalBound.Of(evidence);
        var end = await walker.WalkAsync(cutoff, checkpoint.HeadSha256, static _ => ValueTask.FromResult(true), cancellationToken, bound)
            .ConfigureAwait(false);
        if (end.Reason != SiloPrefixEnd.Tail || !bound.IsReachedBy(end.Last, end.LastSha256))
            throw new SiloConflictException("silo.archive-recovery-diverged", "The archive receipt does not extend the authenticated SQLite checkpoint.");

        return await SiloCatalog.RebuildAsync(root, binding, stores, witness, anchorTrust, clock,
            new(archive.Objects, SourceMayBeIncomplete: true, Writer: evidence, RequireVerifiedPrefix: true), cancellationToken)
            .ConfigureAwait(false);
    }
}
