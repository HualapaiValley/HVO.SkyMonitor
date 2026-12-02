using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

internal sealed record CausalReviewSlot(int Ordinal, Guid CandidateId, Guid EventId, Guid ObservationId, string? ReceiptSha256);

internal sealed record CausalReviewBinding(CausalSatelliteCaptureV1 Capture, TransientCandidateExtractionDescriptorV1 Receipt,
    TransientCandidateV1 Candidate, Guid ObservationId, IReadOnlyList<Guid> OrderedObservationIds,
    TransientDetectorInputDescriptorV1? Detector);

internal sealed record CausalReviewFit(MeasuredAstrometrySolutionV1 Solution, AstrometricMapping Mapping, DateTimeOffset CommittedUtc);

internal interface ICausalReviewEvidence
{
    ValueTask<CausalReviewBinding> BindAsync(Guid candidateId, CancellationToken token);
    ValueTask<CausalSatellitePredictionEvidence> ReadPredictionAsync(CausalSatelliteCaptureV1 capture,
        string evidenceSha256, string predictionSha256, CancellationToken token);
    ValueTask<CausalSatellitePredictionEvidence> ProducePredictionAsync(CausalSatelliteAssessmentV1 assessment,
        string snapshotSha256, CausalReviewFit fit, CancellationToken token);
    ValueTask<CausalReviewFit> ReadFitAsync(CausalSatelliteCaptureV1 capture, string solutionSha256, CancellationToken token);
}

internal sealed partial class SqliteCameraAgentTransientOperatorProjection
{
    internal async ValueTask<CausalReviewBinding> ReadCausalReviewBindingAsync(Guid candidateId, CancellationToken token)
    {
        await _rawIngress.InitializeAsync(token).ConfigureAwait(false);
        using var connection = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "transient_candidates", token).ConfigureAwait(false)) throw CausalReviewException.NotFound();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id, candidate_payload_sha256, length(candidate_payload),
                   CASE WHEN length(candidate_payload) <= $limit THEN candidate_payload END
            FROM transient_candidates WHERE candidate_id = $candidate
            """;
        command.Parameters.AddWithValue("$candidate", candidateId.ToString("N"));
        command.Parameters.AddWithValue("$limit", TransientContractJson.MaximumCandidateBytes);
        TransientCandidateV1 candidate;
        using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw CausalReviewException.NotFound();
            var bytes = await ReadPayloadAsync(reader, 1, 2, 3, TransientContractJson.MaximumCandidateBytes, token).ConfigureAwait(false);
            candidate = ParseCandidate(bytes, candidateId, Guid.ParseExact(reader.GetString(0), "N"))
                ?? throw CausalReviewException.Unavailable("The causal candidate receipt is unavailable.");
        }
        var sources = await ReadSourcesAsync(connection, candidateId, token).ConfigureAwait(false);
        var source = sources.SingleOrDefault(value => value.EvidenceId == candidate.CenterEvidenceId);
        if (source?.Role != FrameArtifactRole.Raw || !await RuntimeTableExistsAsync(connection, token).ConfigureAwait(false))
            throw CausalReviewException.Unavailable("The causal raw source or its allocation is unavailable.");
        var manifest = await ReadTrailManifestAsync(connection, source.CaptureId, token).ConfigureAwait(false);
        if (manifest is null) throw CausalReviewException.Unavailable("The raw capture manifest could not be verified.");
        var (extraction, slots) = await SqliteTransientRuntimeStore.ReadCausalReviewAllocationAsync(connection,
            candidateId, source.CaptureId, source.ArtifactId, token).ConfigureAwait(false);
        if (extraction is null) throw CausalReviewException.Unavailable("The causal extraction receipt is unavailable.");
        var center = extraction.OrderedSources.Single(value => value.Position == TransientTemporalPosition.N).Source;
        var slot = slots.SingleOrDefault(value => value.CandidateId == candidateId);
        if (slot is null || slot.EventId != candidate.EventId || slot.Ordinal < 0 || slot.Ordinal >= extraction.Candidates.Count ||
            extraction.Background.Kind != TransientTemporalBackgroundKind.CausalProvisional || extraction.CenteredContextConverged ||
            source.EvidenceId != center.EvidenceId || source.ArtifactId != center.Locator.Artifact.ArtifactId ||
            source.ObservationStartedUtc != center.ObservationStartedUtc || source.ObservationEndedUtc != center.ObservationEndedUtc ||
            candidate.ContextSources.SingleOrDefault(value => value.EvidenceId == candidate.CenterEvidenceId) != center ||
            !MatchesTrailSource(center, manifest) || candidate.AgentId != manifest.Descriptor.Capture.AgentId ||
            extraction.Candidates[slot.Ordinal].CandidateId != candidateId || extraction.Candidates[slot.Ordinal].EventId != candidate.EventId ||
            extraction.Candidates[slot.Ordinal].CenterEvidenceId != center.EvidenceId || slot.ObservationId == Guid.Empty)
            throw CausalReviewException.Unavailable("The candidate, allocation and causal exposure bindings disagree.");

        // A partially retained sibling can prevent a new batch assessment without hiding this candidate's own history.
        var ordered = slots.Count == extraction.Candidates.Count && slots.Count <= CausalSatelliteAssociation.MaximumCandidates &&
            slots.Select((s, i) => s.Ordinal == i && s.CandidateId == extraction.Candidates[i].CandidateId &&
                s.EventId == extraction.Candidates[i].EventId && s.ReceiptSha256 == slot.ReceiptSha256 && s.ObservationId != Guid.Empty).All(valid => valid) &&
            slots.Select(s => s.ObservationId).Distinct().Count() == slots.Count
                ? slots.Select(s => s.ObservationId).ToArray() : [];
        var layout = manifest.Descriptor.Layout;
        TransientDetectorInputDescriptorV1? detector = null;
        if (layout.BlackLevel is >= 0 and <= ushort.MaxValue and { } black && black == Math.Truncate(black) &&
            layout.WhiteLevel is >= 0 and <= ushort.MaxValue and { } white && white == Math.Truncate(white))
            detector = TransientDetectorInputMetadata.Restore(center, layout, new((ushort)black, (ushort)white, (ushort)white),
                CameraAgentRecipeExecutionAdapter.CreateCompatibility(manifest.Descriptor), extraction.SaturationMaskChecksumSha256,
                extraction.TargetDetectorInputIdentitySha256);
        return new(CausalSatelliteCaptureV1.FromDescriptor(manifest.Descriptor), extraction, extraction.Candidates[slot.Ordinal],
            slot.ObservationId, ordered, detector);
    }
}

internal sealed class CausalSatelliteReviewEvidence(SqliteCameraAgentTransientOperatorProjection projection,
    SqliteCaptureProcessingStore processing, SiloArtifactStorage silo, IOrbitalSnapshotReader snapshots,
    ICameraAgentRetainedAstrometryService astrometry, RetrospectiveSatellitePacketProducer producer) : ICausalReviewEvidence
{
    public ValueTask<CausalReviewBinding> BindAsync(Guid candidateId, CancellationToken token) =>
        projection.ReadCausalReviewBindingAsync(candidateId, token);

    public async ValueTask<CausalSatellitePredictionEvidence> ReadPredictionAsync(CausalSatelliteCaptureV1 capture,
        string evidenceSha256, string predictionSha256, CancellationToken token)
    {
        var inputs = await FindAsync(capture.CaptureId, CaptureSatelliteProducts.InputSchema, evidenceSha256, token).ConfigureAwait(false);
        var output = await FindAsync(capture.CaptureId, CaptureOrbitalPredictionJson.SchemaVersion, predictionSha256, token).ConfigureAwait(false);
        if (inputs.NodeId != output.NodeId || inputs.Variant != output.Variant + "-inputs")
            throw CausalReviewException.Unavailable("The selected prediction and input packet have different producers.");
        var bytes = await silo.ReadMetadataAsync(inputs.ArtifactId, inputs.OutputIdentitySha256,
            CaptureSatelliteProducts.MaximumInputBytes, evidenceSha256, token).ConfigureAwait(false);
        if (bytes is null) throw CausalReviewException.Unavailable("The pinned prediction input has expired or failed verification.");
        var (input, plan) = CaptureSatelliteProducts.ReadInputHeader(bytes);
        if (CausalSatelliteCaptureV1.FromDescriptor(input.Descriptor) != capture || plan?.SnapshotManifest is not { } manifest)
            throw CausalReviewException.Unavailable("The prediction input does not verify this raw capture and snapshot.");
        var prediction = await silo.ReadMetadataAsync(output.ArtifactId, output.OutputIdentitySha256,
            CaptureOrbitalPredictionJson.MaximumOutputBytes, predictionSha256, token).ConfigureAwait(false);
        if (prediction is null) throw CausalReviewException.Unavailable("The pinned prediction has expired or failed verification.");
        var snapshot = input.SnapshotRecords is null ? await snapshots.ReadExactAsync(manifest.ManifestSha256, token).ConfigureAwait(false) : null;
        var evidence = CausalSatellitePredictionEvidence.Read(input, ProcessingIdentity.ComputePayloadSha256(bytes), prediction, snapshot);
        if (evidence.Product is null || evidence.Pin.EvidenceSha256 != evidenceSha256 || evidence.Pin.PredictionSha256 != predictionSha256)
            throw CausalReviewException.Unavailable("The pinned prediction packet or its orbital snapshot could not be verified.");
        return evidence;
    }

    private async ValueTask<DurableCaptureProduct> FindAsync(Guid captureId, string schema, string hash, CancellationToken token)
    {
        var matches = await processing.ReadCaptureProductsAsync(captureId, schema, 2, token,
            contentIdentitySha256: hash, includeReassessments: true).ConfigureAwait(false);
        return matches is [{ AvailabilityState: "Available" } product] ? product :
            throw CausalReviewException.Unavailable("The exact pinned product is expired, ambiguous or unavailable.");
    }

    public ValueTask<CausalSatellitePredictionEvidence> ProducePredictionAsync(CausalSatelliteAssessmentV1 assessment,
        string snapshotSha256, CausalReviewFit fit, CancellationToken token) => producer.ProduceAsync(assessment, snapshotSha256, fit, token);

    public async ValueTask<CausalReviewFit> ReadFitAsync(CausalSatelliteCaptureV1 capture, string solutionSha256,
        CancellationToken token)
    {
        var product = await FindAsync(capture.CaptureId, MeasuredAstrometrySolutionV1.CurrentSchemaVersion, solutionSha256, token).ConfigureAwait(false);
        var output = await processing.ReadOutputByArtifactIdAsync(product.ArtifactId, token).ConfigureAwait(false);
        if (output is null || output.OutputIdentitySha256 != product.OutputIdentitySha256 || output.Capture.CaptureId != capture.CaptureId)
            throw CausalReviewException.Unavailable("The selected fit is no longer retained for this capture.");
        var fit = await astrometry.GetExactAsync(capture.CaptureId,
            new(product.ArtifactId, product.OutputIdentitySha256, output.Artifact.ChecksumSha256), token).ConfigureAwait(false);
        if (fit.CaptureId != capture.CaptureId || fit.Solution is not { Assessment.HasMeasuredMapping: true } solution ||
            solution.SolutionIdentitySha256 != solutionSha256 || fit.Mapping?.CreateCalculator() is not { } calculator ||
            calculator.AssessmentIdentitySha256 != solution.Assessment.IdentitySha256 ||
            solution.Assessment.Frame is not { } frame || frame.CaptureId != capture.CaptureId || frame.SourceArtifactId != capture.RawArtifactId ||
            !string.Equals(frame.SourceDescriptorSha256, capture.DescriptorSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(frame.SourcePayloadSha256, capture.RawSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(solution.ReadoutIdentitySha256, capture.MeasuredLayoutSha256, StringComparison.OrdinalIgnoreCase) ||
            frame.ExposureStartUtc != capture.Exposure.StartUtc || frame.ExposureEndUtc != capture.Exposure.EndUtc)
            throw CausalReviewException.Unavailable("The selected accepted astrometric fit cannot be verified for this shutter and readout.");
        return new(solution, fit.Mapping!, product.CommittedUtc);
    }
}
