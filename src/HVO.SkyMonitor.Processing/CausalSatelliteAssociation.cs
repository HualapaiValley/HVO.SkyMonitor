using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using static HVO.SkyMonitor.Processing.CausalSatelliteAssociationJson;

namespace HVO.SkyMonitor.Processing;

/// <summary>An exact, validated capture prediction or the reason the original product is unavailable.</summary>
public sealed class CausalSatellitePredictionEvidence
{
    internal CausalSatellitePredictionEvidence(CausalSatellitePredictionPinV1 pin, CaptureOrbitalPredictionV1? product,
        CausalSatelliteReason reason)
    {
        Pin = pin;
        Product = product;
        Reason = reason;
    }

    internal CausalSatellitePredictionPinV1 Pin { get; }
    internal CaptureOrbitalPredictionV1? Product { get; }
    internal CausalSatelliteReason Reason { get; }

    public static CausalSatellitePredictionEvidence Read(ReadOnlyMemory<byte> evidenceBytes, ReadOnlyMemory<byte>? predictionBytes,
        OrbitalSnapshotReadResult? exactSnapshot)
    {
        var evidence = CaptureSatelliteProducts.ParseInput(evidenceBytes.Span);
        return Read(evidence, ProcessingIdentity.ComputePayloadSha256(evidenceBytes), predictionBytes, exactSnapshot);
    }

    internal static CausalSatellitePredictionEvidence Read(CaptureSatelliteInputV1 evidence, string hash,
        ReadOnlyMemory<byte>? predictionBytes, OrbitalSnapshotReadResult? exactSnapshot)
    {
        var snapshot = CaptureSatelliteProducts.ReadSnapshotManifest(evidence);
        if (snapshot is null)
            return new(new(hash, null, null, null, null), null, CausalSatelliteReason.MissingSnapshot);
        if (evidence.Plan is null || predictionBytes is null)
            return new(new(hash, null, snapshot.ManifestSha256, null, null), null, CausalSatelliteReason.PredictionUnavailable);
        if (evidence.SnapshotRecords is null && exactSnapshot?.Snapshot is null)
            return new(new(hash, ProcessingIdentity.ComputePayloadSha256(predictionBytes.Value), snapshot.ManifestSha256, null, null),
                null, exactSnapshot?.UnavailableReason == OrbitalSnapshotUnavailableReason.StorageUnavailable
                    ? CausalSatelliteReason.PredictionUnavailable : CausalSatelliteReason.MissingSnapshot);
        var exact = CaptureSatelliteProducts.Restore(evidence, exactSnapshot);
        var product = CaptureOrbitalPredictionJson.Parse(predictionBytes.Value.Span, exact);
        var pin = new CausalSatellitePredictionPinV1(hash, ProcessingIdentity.ComputePayloadSha256(predictionBytes.Value),
            snapshot.ManifestSha256, product.Input.Availability, product.Input.Model);
        return new(pin, product, CausalSatelliteReason.Compared);
    }
}

/// <summary>Compares exact shutter geometry. Results are geometric compatibility evidence, with no authority over the event.</summary>
public static class CausalSatelliteAssociation
{
    public const string AlgorithmVersion = "causal-satellite-polyline-v2";
    internal const string PreviousAlgorithmVersion = "causal-satellite-polyline-v1";
    public const string ThresholdVersion = "causal-satellite-compatibility-v2";
    internal const string PreviousThresholdVersion = "causal-satellite-compatibility-v1";
    public const int MaximumCandidates = TransientCandidateExtractionProfiles.MaximumCrowdedCandidates;
    public const int MaximumTracks = CaptureOrbitalPredictionInput.MaximumTracks;
    public const int MaximumSamplesPerTrack = 256;
    public const int MaximumMeasuredPoints = 64;
    public const int MaximumAlternatives = MaximumTracks;
    private const int AmbiguityMargin = 125_000;
    private const double MaximumClockSeconds = .05;
    private const double MaximumEnvelopePixels = 8;

    public static CausalSatelliteAssessmentV1 Assess(CausalSatelliteExtractionV1 input, CausalSatellitePredictionEvidence? prediction,
        MeasuredAstrometrySolutionV1? solution, AstrometricMapping? mapping, CancellationToken cancellationToken = default) =>
        Assess(input, prediction, solution, mapping, null, cancellationToken);

    internal static CausalSatelliteAssessmentV1 Assess(CausalSatelliteExtractionV1 input, CausalSatellitePredictionEvidence? prediction,
        MeasuredAstrometrySolutionV1? solution, AstrometricMapping? mapping, CausalSatelliteReason? withheld, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var capture = input.Capture;
        var extraction = input.Extraction;
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(extraction);
        var candidateCount = extraction.Candidates.Count;
        var product = prediction?.Product;
        var trackCount = product?.Tracks.Count ?? 0;
        var pin = prediction?.Pin ?? new(null, null, null, null, null);
        var astrometry = solution is null ? null : new CausalSatelliteAstrometryPinV1(solution.SolutionIdentitySha256,
            solution.Assessment.IdentitySha256.ToUpperInvariant(), solution.Assessment.CalibrationIdentitySha256.ToUpperInvariant(),
            solution.Uncertainty?.IdentitySha256.ToUpperInvariant(), solution.Uncertainty?.Clock);

        TransientCandidateExtractionJson.Validate(extraction);
        var detector = input.Detector;
        ArgumentNullException.ThrowIfNull(detector);
        var source = extraction.OrderedSources.Single(static s => s.Position == TransientTemporalPosition.N).Source;
        var transform = detector.SourceToDetectorTransform;
        ArgumentNullException.ThrowIfNull(transform);
        Require(extraction.Background.Kind == TransientTemporalBackgroundKind.CausalProvisional &&
            TransientContractJson.Validate(detector).IsValid && detector.Source == source &&
            detector.InputIdentitySha256 == extraction.TargetDetectorInputIdentitySha256 &&
            MatchesCapture(source, capture) && detector.Layout.Width == capture.Width * transform.ScaleX &&
            detector.Layout.Height == capture.Height * transform.ScaleY &&
            input.ObservationIds.Count == candidateCount && input.ObservationIds.All(static id => id != Guid.Empty) &&
            input.ObservationIds.Distinct().Count() == candidateCount, "association-extraction-binding");

        if (candidateCount > MaximumCandidates)
            return Result(CausalSatelliteReason.CandidateLimit, [], []);
        if (candidateCount == 0)
            return Result(CausalSatelliteReason.NoCandidates, [], []);
        var calculator = mapping?.CreateCalculator();
        if (solution is not null) _ = MeasuredAstrometryJson.Serialize(solution);
        var inputReason = withheld ?? Eligibility(capture, source, prediction, solution, calculator, trackCount);
        if (inputReason != CausalSatelliteReason.Compared)
            return Result(inputReason, TrackPins(product, inputReason), UnknownCandidates(inputReason));

        ArgumentNullException.ThrowIfNull(solution);
        var paths = new List<ProjectedTrack>(trackCount);
        var trackPins = new List<CausalSatelliteTrackV1>(trackCount);
        foreach (var (track, index) in product!.Tracks.Select(static (track, index) => (track, index))
            .OrderBy(static item => item.track.ProductSha256, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var obstruction = product.Obstruction?[index];
            var reason = Project(track, calculator!, mapping!, solution, cancellationToken, out var path);
            if (path is not null && obstruction is not null &&
                (obstruction.Eligibility.Any(static value => value != HorizonObstructionEligibility.Clear) ||
                    obstruction.ClearSegments.Any(static clear => !clear)))
            {
                reason = CausalSatelliteReason.ObstructionUnqualified;
                path = null;
            }
            trackPins.Add(TrackPin(track, reason));
            if (path is not null)
                paths.Add(path);
        }
        var incomplete = trackPins.FirstOrDefault(static t => t.Reason != CausalSatelliteReason.Compared)?.Reason;
        var candidates = new CausalSatelliteCandidateV1[candidateCount];
        for (var i = 0; i < candidates.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = extraction.Candidates[i];
            if (candidate.Geometry is not { Polyline.Count: >= 2 and <= MaximumMeasuredPoints } geometry ||
                candidate.Features is null || geometry.CoordinateWidth != detector.Layout.Width || geometry.CoordinateHeight != detector.Layout.Height)
            {
                candidates[i] = Unknown(candidate, input.ObservationIds[i], CausalSatelliteReason.MissingMeasuredGeometry);
                continue;
            }
            var measured = geometry.Polyline.Select(p => new PixelPoint((p.X - transform.OffsetX) / transform.ScaleX,
                (p.Y - transform.OffsetY) / transform.ScaleY)).ToArray();
            var detectorPixels = Math.Max(1 / transform.ScaleX, 1 / transform.ScaleY) / 2;
            candidates[i] = Compare(candidate.EventId, candidate.CandidateId, input.ObservationIds[i], measured,
                detectorPixels, candidate.Features.SaturatedSampleCount > 0, paths, incomplete, cancellationToken);
        }
        var assessmentReason = incomplete ?? (candidates.Any(static c => c.Reason == CausalSatelliteReason.UncertaintyTooLarge)
            ? CausalSatelliteReason.UncertaintyTooLarge : CausalSatelliteReason.Compared);
        return Result(assessmentReason, trackPins.ToArray(), candidates);

        CausalSatelliteAssessmentV1 Result(CausalSatelliteReason reason, IReadOnlyList<CausalSatelliteTrackV1> tracks,
            IReadOnlyList<CausalSatelliteCandidateV1> result) =>
            new(AssessmentSchema, capture, extraction.ExtractionIdentitySha256, AlgorithmVersion, ThresholdVersion,
                pin, astrometry, reason, candidateCount, trackCount, tracks, result);

        CausalSatelliteCandidateV1[] UnknownCandidates(CausalSatelliteReason reason) =>
            extraction.Candidates.Select((candidate, index) => Unknown(candidate, input.ObservationIds[index], reason)).ToArray();
    }

    private static bool MatchesCapture(TransientSourceEvidenceReferenceV1 source, CausalSatelliteCaptureV1 capture) =>
        source.Locator.Artifact.Role == FrameArtifactRole.Raw && source.Locator.Artifact.ArtifactId == capture.RawArtifactId &&
        string.Equals(source.Locator.Artifact.ChecksumSha256, capture.RawSha256, StringComparison.OrdinalIgnoreCase) &&
        source.ObservationStartedUtc == capture.Exposure.StartUtc && source.ObservationEndedUtc == capture.Exposure.EndUtc;

    private static CausalSatelliteReason Eligibility(CausalSatelliteCaptureV1 capture, TransientSourceEvidenceReferenceV1 source,
        CausalSatellitePredictionEvidence? evidence, MeasuredAstrometrySolutionV1? solution, AstrometricCaptureCalculator? calculator,
        int trackCount)
    {
        if (evidence is { Product: null })
            return evidence.Reason;
        if (solution is null || calculator is null || capture.ReadoutSha256 is null)
            return solution is { Assessment.HasMeasuredMapping: false }
                ? CausalSatelliteReason.UnqualifiedAstrometry : CausalSatelliteReason.MissingMeasuredGeometry;
        var frame = solution.Assessment.Frame;
        if (!solution.Assessment.HasMeasuredMapping || calculator.AssessmentIdentitySha256 != solution.Assessment.IdentitySha256 ||
            solution.Residuals.VerificationRmsPixels is not >= 0)
            return CausalSatelliteReason.UnqualifiedAstrometry;
        if (frame.CaptureId != capture.CaptureId || frame.SourceArtifactId != capture.RawArtifactId ||
            !string.Equals(frame.SourceDescriptorSha256, capture.DescriptorSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(frame.SourcePayloadSha256, capture.RawSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(solution.ReadoutIdentitySha256, capture.MeasuredLayoutSha256, StringComparison.OrdinalIgnoreCase) ||
            frame.ExposureStartUtc != capture.Exposure.StartUtc || frame.ExposureEndUtc != capture.Exposure.EndUtc)
            return CausalSatelliteReason.CaptureMismatch;
        if (source.TimingQuality != TransientTimingQuality.Reported ||
            solution.Uncertainty?.Clock is not { Synchronization: AstrometricClockSynchronization.Synchronized, MaximumErrorSeconds: >= 0 and <= MaximumClockSeconds })
            return CausalSatelliteReason.ClockUnqualified;
        if (evidence?.Product is not { } prediction)
            return evidence?.Reason ?? CausalSatelliteReason.MissingSnapshot;
        if (prediction.Input.DescriptorSha256 != capture.DescriptorSha256 || prediction.Input.Observer != frame.Observer ||
            prediction.Input.Geometry.ReadoutIdentitySha256 != capture.ReadoutSha256)
            return CausalSatelliteReason.CaptureMismatch;
        if (prediction.Input.Timing.Exposure != capture.Exposure || capture.Exposure.StartUtc >= capture.Exposure.EndUtc)
            return CausalSatelliteReason.ExposureNotCovered;
        if (prediction.Input.Timing.ExposureBasis is OrbitalTimingBasis.Unknown or OrbitalTimingBasis.Estimated ||
            prediction.Input.Model.NominalZeroEarthOrientation)
            return CausalSatelliteReason.ClockUnqualified;
        if (trackCount > MaximumTracks)
            return CausalSatelliteReason.TrackLimit;
        if (prediction.Input.Selections.Any(static s =>
            s.SelectedRecord is { } selected
                ? s.Candidates.Any(c => c.RecordSha256 == selected.RecordSha256 && c.Freshness != OrbitalElementFreshness.Fresh)
                : s.Candidates.Any(static c => c.Eligibility is OrbitalSelectionEligibility.StaleWithheld or OrbitalSelectionEligibility.OutsidePolicyWindow)))
            return CausalSatelliteReason.StaleSnapshot;
        if (solution.Uncertainty is not { IsAvailable: true })
            return CausalSatelliteReason.UnqualifiedAstrometry;
        return prediction.Status == OrbitalExecutionStatus.Complete ? CausalSatelliteReason.Compared : CausalSatelliteReason.PredictionIncomplete;
    }

    private static CausalSatelliteTrackV1[] TrackPins(CaptureOrbitalPredictionV1? prediction, CausalSatelliteReason reason) =>
        prediction is { Tracks.Count: <= MaximumTracks } ? prediction.Tracks.OrderBy(static t => t.ProductSha256, StringComparer.Ordinal)
            .Select(t => TrackPin(t, reason)).ToArray() : [];

    private static CausalSatelliteTrackV1 TrackPin(OrbitalExposureTrackV1 track, CausalSatelliteReason reason) =>
        new(track.ProductSha256, track.Lineage.RecordSha256, track.Lineage.ObjectIdentity, track.Lineage.EpochUtc,
            track.Lineage.SourceDataset, track.Lineage.StartEpochAgeHours, track.Lineage.EndEpochAgeHours,
            track.Lineage.Freshness, track.Lineage.SourceValidity, track.CoveredInterval, track.Uncertainty, reason);

    internal sealed record ProjectedTrack(string TrackSha256, PixelPoint[] Points, double VerificationRmsPixels,
        double PosePixels, double ClockPixels, double SamplingPixels, double? OrbitPixels, bool IlluminationChanges);

    private static CausalSatelliteReason Project(OrbitalExposureTrackV1 track, AstrometricCaptureCalculator calculator,
        AstrometricMapping mapping, MeasuredAstrometrySolutionV1 solution, CancellationToken cancellationToken, out ProjectedTrack? path)
    {
        path = null;
        if (track.Lineage.Freshness != OrbitalElementFreshness.Fresh)
            return CausalSatelliteReason.StaleSnapshot;
        if (track.Status != OrbitalExecutionStatus.Complete || track.CoveredInterval != track.RequestedInterval ||
            track.Samples.Count < 2)
            return CausalSatelliteReason.ExposureNotCovered;
        if (track.Samples.Count > MaximumSamplesPerTrack)
            return CausalSatelliteReason.SampleLimit;

        var pixels = new PixelPoint[track.Samples.Count];
        var visible = 0;
        var maxSpeed = 0d;
        var shadowChange = false;
        for (var i = 0; i < pixels.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = track.Samples[i];
            if (calculator.HorizontalToPixel(sample.Horizontal) is { } point)
            {
                visible++;
                pixels[i] = point;
            }
            if (i == 0) continue;
            var earlier = track.Samples[i - 1];
            if (visible == i + 1)
                maxSpeed = Math.Max(maxSpeed, Distance(pixels[i - 1], pixels[i]) / (sample.Utc - earlier.Utc).TotalSeconds);
            shadowChange |= earlier.Illumination != sample.Illumination;
        }
        if (visible == 0)
            return CausalSatelliteReason.Compared;
        if (visible != pixels.Length || track.Segments is not [
            {
                StartSampleIndex: 0, StartReason: OrbitalClipReason.WindowBoundary,
                EndReason: OrbitalClipReason.WindowBoundary
            } segment] || segment.SampleCount != pixels.Length)
            return CausalSatelliteReason.ClippedTrack;
        if (track.Sampling.AchievedChordErrorPixels is not { } sampling || track.Sampling.AchievedMaximumStepSeconds <= 0)
            return CausalSatelliteReason.UnqualifiedSampling;

        // The retained numerical error is in the configured grid. Scale it by the greatest observed
        // change in chord length under the accepted projection and retain its numerical-only meaning.
        var scale = 1d;
        for (var i = 1; i < pixels.Length; i++)
        {
            if (track.Samples[i - 1].Pixel is not { } a || track.Samples[i].Pixel is not { } b)
                return CausalSatelliteReason.UnqualifiedSampling;
            var configured = Distance(a, b);
            if (configured > 1e-9)
                scale = Math.Max(scale, Distance(pixels[i - 1], pixels[i]) / configured);
        }
        var u = solution.Uncertainty!;
        var clock = Math.Max(u.Clock.MaximumErrorSeconds!.Value, track.Uncertainty.Clock.Value ?? 0);
        // The orbit carrier explicitly withholds physical orbit error for existing SGP4 feeds.
        // V1 retains it as an unknown and scores geometric compatibility only.
        var local = mapping.LocalPixelScale(pixels[pixels.Length / 2]);
        if (local.XArcsecondsPerPixel is not > 0 || local.YArcsecondsPerPixel is not > 0)
            return CausalSatelliteReason.UnqualifiedAstrometry;
        var pixelsPerDegree = 3600 / Math.Min(local.XArcsecondsPerPixel.Value, local.YArcsecondsPerPixel.Value);
        double? orbitPixels = track.Uncertainty.Orbit is { Unit: "degrees", Value: { } orbit } ? orbit * pixelsPerDegree : null;
        var center = mapping.PrincipalPoint;
        var radius = pixels.Max(point => Distance(point, center));
        var posePixels = PoseEnvelopePixels(u, pixelsPerDegree, radius);
        path = new(track.ProductSha256, pixels, solution.Residuals.VerificationRmsPixels!.Value,
            posePixels, maxSpeed * clock, sampling * scale, orbitPixels, shadowChange);
        return CausalSatelliteReason.Compared;
    }

    internal static double PoseEnvelopePixels(AstrometricFrameUncertainty uncertainty, double pixelsPerDegree, double radius)
    {
        // Total includes shared calibration when it is known. Otherwise add the independent
        // conditional and systematic variances without assuming a shared contribution.
        var fit = uncertainty.Total.Covariance is not null ? uncertainty.Total : uncertainty.ConditionalFit;
        var direction = fit.BoresightStandardErrorDegrees!.Value;
        var roll = fit.RollStandardErrorDegrees!.Value;
        var focal = fit.FocalScaleStandardError!.Value;
        if (uncertainty.Total.Covariance is null)
        {
            direction = double.Hypot(direction, uncertainty.Systematic.BoresightStandardErrorDegrees!.Value);
            roll = double.Hypot(roll, uncertainty.Systematic.RollStandardErrorDegrees!.Value);
            focal = double.Hypot(focal, uncertainty.Systematic.FocalScaleStandardError!.Value);
        }
        // The estimator reports sigma(scale) at its conditional refit. Pixel radius responds to
        // a fractional change in scale, so d(radius)/d(log scale) is radius, in pixels.
        var fractionalFocalError = focal / uncertainty.Estimate!.FocalScale;
        return 3 * (direction * pixelsPerDegree + radius * (double.DegreesToRadians(roll) + fractionalFocalError));
    }

    internal static CausalSatelliteCandidateV1 Compare(Guid eventId, Guid candidateId, Guid observationId,
        PixelPoint[] measured, double detectorPixels, bool saturated, IReadOnlyList<ProjectedTrack> paths,
        CausalSatelliteReason? coverageReason, CancellationToken cancellationToken)
    {
        // Canonicalize direction even when the outer endpoints coincide.
        for (var i = 0; i < measured.Length / 2; i++)
        {
            var forward = measured[i];
            var backward = measured[^(i + 1)];
            if (forward == backward) continue;
            if (forward.X > backward.X || forward.X == backward.X && forward.Y > backward.Y)
                Array.Reverse(measured);
            break;
        }
        var length = Length(measured);
        if (length <= detectorPixels)
            return new(eventId, candidateId, observationId, CausalSatelliteDisposition.Unknown,
                CausalSatelliteReason.MissingMeasuredGeometry, false, false, 0, null, []);
        var alternatives = new List<CausalSatelliteAlternativeV1>(paths.Count);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = path.Points[0];
            var last = path.Points[^1];
            var endpoint = Math.Min(Math.Max(Distance(measured[0], first), Distance(measured[^1], last)),
                Math.Max(Distance(measured[0], last), Distance(measured[^1], first)));
            var distance = Math.Sqrt(Math.Max(DirectedSquaredDistance(measured, path.Points), DirectedSquaredDistance(path.Points, measured)));
            var predictedLength = Length(path.Points);
            var lengthError = Math.Abs(length - predictedLength) / Math.Max(length, predictedLength);
            var envelope = Math.Max(1, detectorPixels + 2 * path.VerificationRmsPixels + path.PosePixels +
                path.ClockPixels + path.SamplingPixels + (path.OrbitPixels ?? 0));
            if (envelope > MaximumEnvelopePixels)
                coverageReason ??= CausalSatelliteReason.UncertaintyTooLarge;
            var error = Math.Max(Math.Max(distance / envelope, endpoint / (2 * envelope)), lengthError / .25);
            var plausible = error <= 1 && envelope <= MaximumEnvelopePixels;
            var score = (int)Math.Round(1_000_000 / (1 + error), MidpointRounding.ToEven);
            alternatives.Add(new(path.TrackSha256, score, plausible,
                new(distance, endpoint, lengthError, detectorPixels, path.VerificationRmsPixels, path.PosePixels,
                    path.ClockPixels, path.SamplingPixels, path.OrbitPixels, envelope, saturated, path.IlluminationChanges)));
        }

        var ranked = alternatives.OrderByDescending(static a => a.Plausible).ThenByDescending(static a => a.ScoreMillionths)
            .ThenBy(static a => a.TrackSha256, StringComparer.Ordinal).ToArray();
        var plausibleCount = ranked.Count(static a => a.Plausible);
        int? separation = plausibleCount >= 2 ? ranked[0].ScoreMillionths - ranked[1].ScoreMillionths : null;
        // Keep competing candidates even if a strong first alternative separates from the rest.
        var (disposition, reason) = coverageReason is { } incomplete
            ? (CausalSatelliteDisposition.Unknown, incomplete)
            : plausibleCount == 0 ? (CausalSatelliteDisposition.Unidentified, CausalSatelliteReason.NoPlausibleTrack)
            : plausibleCount > 1 && separation <= AmbiguityMargin ? (CausalSatelliteDisposition.Ambiguous, CausalSatelliteReason.CompetingTracks)
            : (CausalSatelliteDisposition.LikelySatellite, CausalSatelliteReason.Compared);
        return new(eventId, candidateId, observationId, disposition, reason, false, false, plausibleCount, separation, ranked);
    }

    private static CausalSatelliteCandidateV1 Unknown(TransientCandidateV1 candidate, Guid observationId, CausalSatelliteReason reason) =>
        new(candidate.EventId, candidate.CandidateId, observationId,
            reason == CausalSatelliteReason.PredictionUnavailable ? CausalSatelliteDisposition.Unavailable : CausalSatelliteDisposition.Unknown,
            reason, false, false, 0, null, []);

    private static double Length(PixelPoint[] points)
    {
        var length = 0d;
        for (var i = 1; i < points.Length; i++)
            length += Distance(points[i - 1], points[i]);
        return length;
    }

    private static double Distance(PixelPoint a, PixelPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private static double DirectedSquaredDistance(PixelPoint[] source, PixelPoint[] target)
    {
        var maximum = 0d;
        foreach (var point in source)
        {
            var nearest = double.PositiveInfinity;
            for (var i = 1; i < target.Length; i++)
            {
                var start = target[i - 1];
                var x = target[i].X - start.X;
                var y = target[i].Y - start.Y;
                var denominator = x * x + y * y;
                var fraction = denominator == 0 ? 0 : Math.Clamp(((point.X - start.X) * x + (point.Y - start.Y) * y) / denominator, 0, 1);
                var dx = point.X - (start.X + fraction * x);
                var dy = point.Y - (start.Y + fraction * y);
                nearest = Math.Min(nearest, dx * dx + dy * dy);
            }
            maximum = Math.Max(maximum, nearest);
        }
        return maximum;
    }
}
