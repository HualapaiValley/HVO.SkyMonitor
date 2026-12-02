using System.Text.Json;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Produces an immutable prediction for an operator-selected snapshot and the original raw shutter.</summary>
internal sealed class RetrospectiveSatellitePacketProducer(SqliteCaptureProcessingStore processing, SqliteCenteredViews captures,
    SiloArtifactStorage silo, IOrbitalSnapshotReader snapshots, CaptureSatelliteWorkStore workStore,
    CaptureProcessingPersistence persistence, TimeProvider clock) : IDisposable
{
    internal const string NodePrefix = "causal-satellite-reassessment-";
    private const string Variant = "retrospective-satellite";
    private readonly SemaphoreSlim execution = new(1);

    public async ValueTask<CausalSatellitePredictionEvidence> ProduceAsync(CausalSatelliteAssessmentV1 assessment,
        string snapshotSha256, CausalReviewFit fit, CancellationToken token)
    {
        if (!await execution.WaitAsync(0, token).ConfigureAwait(false))
            throw new CausalReviewException(CausalReviewFailure.Conflict, "Retrospective prediction is busy. Retry this selection.");
        try
        {
            var capture = assessment.Capture;
            var raw = await captures.ReadCommittedRawManifestAsync(capture.CaptureId, token).ConfigureAwait(false);
            if (raw is null || CausalSatelliteCaptureV1.FromDescriptor(raw.Descriptor) != capture)
                throw CausalReviewException.Unavailable("The retained raw manifest does not verify this capture.");

            var candidates = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureSatelliteProducts.InputSchema, 2, token,
                includeReassessments: false).ConfigureAwait(false);
            if (candidates is not [{ AvailabilityState: "Available", ContentIdentitySha256: { } hash } original] ||
                assessment.Prediction.Availability?.Mode != CaptureOrbitalAssessmentMode.RetrospectiveReassessment &&
                assessment.Prediction.EvidenceSha256 is { } recorded && recorded != hash)
                throw CausalReviewException.Unavailable("The original capture prediction input is missing, ambiguous or mismatched.");
            var bytes = await silo.ReadMetadataAsync(original.ArtifactId, original.OutputIdentitySha256,
                CaptureSatelliteProducts.MaximumInputBytes, hash, token).ConfigureAwait(false)
                ?? throw CausalReviewException.Unavailable("The original capture prediction input could not be verified.");
            var (carrier, originalPlan) = CaptureSatelliteProducts.ReadInputHeader(bytes);
            if (CausalSatelliteCaptureV1.FromDescriptor(carrier.Descriptor) != capture ||
                carrier.Observer is not { } observer || observer != fit.Solution.Assessment.Frame.Observer ||
                carrier.TimeAvailableUtc is null || carrier.EarthOrientation is null || carrier.LeapSeconds is null ||
                originalPlan is not null && originalPlan.Availability.Mode != CaptureOrbitalAssessmentMode.OriginalAvailability)
                throw CausalReviewException.Unavailable("The original shutter, observer or orbital time inputs cannot be verified.");

            var exact = await snapshots.ReadExactAsync(snapshotSha256, token).ConfigureAwait(false);
            if (exact.Snapshot is not { } snapshot || snapshot.Manifest.ManifestSha256 != snapshotSha256)
                throw CausalReviewException.Unavailable("The selected local orbital snapshot could not be verified.");
            var selected = BuildInput(carrier, originalPlan, snapshot, assessment, fit.Solution.SolutionIdentitySha256, fit.CommittedUtc, clock.GetUtcNow());
            var packet = CaptureSatelliteProducts.SerializeInput(selected);
            var packetSha = ProcessingIdentity.ComputePayloadSha256(packet);
            var node = NodePrefix + packetSha;
            var payload = await silo.ReadRawAsync(raw.Descriptor, token).ConfigureAwait(false)
                ?? throw CausalReviewException.Unavailable("The exact retained raw pixels are unavailable.");
            var source = CenteredWindowArtifactHeader.FromRaw(raw.Descriptor) with { Payload = payload };

            // The durable intent acquires the exact snapshot reference before either product becomes visible.
            var work = await workStore.PrepareAsync(raw, node, Variant, () => ValueTask.FromResult(selected), token).ConfigureAwait(false);
            work = await workStore.PinAsync(work, token).ConfigureAwait(false);
            if (work.Input.Plan is null || ProcessingIdentity.ComputePayloadSha256(CaptureSatelliteProducts.SerializeInput(work.Input)) != packetSha)
                throw CausalReviewException.Unavailable("The selected snapshot or its retained work changed before publication.");
            var result = await workStore.ReadOrPredictAsync(work, source, exact, token, requireComplete: true).ConfigureAwait(false)
                ?? throw CausalReviewException.Unavailable("The selected inputs produced no prediction.");
            var products = CaptureSatelliteProducts.Create(work.Input, source, Variant, result, exact)
                .Where(p => p.SchemaVersion is CaptureSatelliteProducts.InputSchema or CaptureOrbitalPredictionJson.SchemaVersion).ToArray();
            var evidence = CausalSatellitePredictionEvidence.Read(work.Input, packetSha, result, exact);
            await persistence.PersistOnDemandProductsAsync(raw.Descriptor, node, products, token).ConfigureAwait(false);
            return evidence;
        }
        finally { execution.Release(); }
    }

    internal static CaptureSatelliteInputV1 BuildInput(CaptureSatelliteInputV1 carrier, CaptureOrbitalPredictionPlanV1? originalPlan,
        OrbitalSnapshot snapshot, CausalSatelliteAssessmentV1 assessment, string solutionSha256, DateTimeOffset fitAvailable, DateTimeOffset now)
    {
        var ingress = carrier.Descriptor.Timing.DurableIngressUtc;
        var snapshotAvailable = snapshot.Manifest.Sources.Max(s => s.ProviderGeneratedUtc is { } generated && generated > s.RetrievedUtc
            ? generated : s.RetrievedUtc);
        var timeAvailable = carrier.TimeAvailableUtc!.Value;
        var cutoff = new[] { fitAvailable, snapshotAvailable, timeAvailable }.Max();
        var changedSnapshot = assessment.Prediction.SnapshotId != snapshot.Manifest.ManifestSha256 || assessment.Prediction.PredictionSha256 is null;
        var changedFit = assessment.Astrometry?.SolutionSha256 != solutionSha256;
        var prior = assessment.Prediction.Availability;
        var retry = prior?.Mode == CaptureOrbitalAssessmentMode.RetrospectiveReassessment && !changedSnapshot && !changedFit;
        if (cutoff <= ingress || cutoff > now || prior is not null && (prior.OriginalCutoffUtc != ingress || prior.AssessmentCutoffUtc > cutoff) ||
            !(retry || changedSnapshot && snapshotAvailable > ingress || changedFit && fitAvailable > ingress))
            throw CausalReviewException.Unavailable("Select a snapshot or accepted fit with verified later availability.");
        var availability = new CaptureOrbitalAvailabilityV1(CaptureOrbitalAssessmentMode.RetrospectiveReassessment, ingress, cutoff, timeAvailable);
        var exact = OrbitalSnapshotReadResult.Available(snapshot);
        var exposure = assessment.Capture.Exposure;
        var time = CaptureSatelliteProducts.RestoreTime(carrier);
        if (time.EarthOrientationCoverage is not { } eop || eop.StartUtc > exposure.StartUtc || eop.EndUtc < exposure.EndUtc ||
            time.LeapTableCoverage.StartUtc > exposure.StartUtc || time.LeapTableCoverage.EndUtc < exposure.EndUtc)
            throw CausalReviewException.Unavailable("The retained orbital time data does not cover the shutter.");

        CaptureOrbitalPredictionInput plan;
        if (originalPlan is not null)
        {
            CheckPopulation(originalPlan.Objects);
            plan = new(carrier.Descriptor, originalPlan.Observer, originalPlan.Geometry, originalPlan.Timing,
                originalPlan.Model, originalPlan.Bounds, availability, exact,
                new(originalPlan.SelectionPolicy.Sources, originalPlan.SelectionPolicy.AllowStaleDiagnostics),
                originalPlan.Objects, originalPlan.ObstructionRig, originalPlan.VirtualShutter);
        }
        else
        {
            // These original outcomes retained the complete geometry, time and population but could not pin a usable snapshot.
            if (carrier.UnavailableReason is not (nameof(CaptureSatelliteReason.SnapshotNotOriginallyAvailable) or
                nameof(CaptureSatelliteReason.SnapshotRetiredBeforePin)) ||
                carrier.RequestOptions?.Deserialize<CaptureSatelliteTracksOptions>() is not { } options)
                throw CausalReviewException.Unavailable("The original packet has no recoverable capture prediction plan.");
            CheckPopulation(options.CatalogNumbers.Select(n => new OrbitalObjectIdentity("norad", n)));
            var timing = CaptureOrbitalPredictionInput.BindTiming(carrier.Descriptor, carrier.VirtualShutter);
            plan = CaptureSatelliteTracksProcessingStep.CreatePlan(carrier.Descriptor, carrier.Rig, carrier.Observer!.Value,
                timing, carrier.VirtualShutter, time, options, availability, exact,
                CaptureSatelliteTracksOptions.CreateSelectionPolicy(options.AllowStaleDiagnostics));
        }
        if (plan.Plan.Timing.Exposure != exposure)
            throw CausalReviewException.Unavailable("The prediction timing window differs from the capture's millisecond-rounded exposure window.");
        if (plan.Plan.Selections.Any(s => s.SelectedRecord is not { } record ||
            !s.Candidates.Any(c => c.RecordSha256 == record.RecordSha256 && c.Freshness == OrbitalElementFreshness.Fresh)))
            throw CausalReviewException.Unavailable("The selected snapshot lacks fresh eligible records for the capture's population and shutter.");
        return carrier with { Plan = plan.SerializePlan(), SnapshotManifest = snapshot.SerializeManifest(), SnapshotRecords = null, UnavailableReason = null };

        void CheckPopulation(IEnumerable<OrbitalObjectIdentity> objects)
        {
            if (objects.Sum(id => (long)snapshot.RecordsFor(id).Count) > CaptureOrbitalPredictionInput.MaximumSelectionCandidates)
                throw CausalReviewException.Unavailable("The selected snapshot exceeds the bounded record selection.");
        }
    }

    public void Dispose() => execution.Dispose();
}
