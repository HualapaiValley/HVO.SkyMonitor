using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.Processing;

public enum CausalSatelliteDisposition { Unknown, Unavailable, Unidentified, LikelySatellite, Ambiguous }

public enum CausalSatelliteReason
{
    Compared, NoPlausibleTrack, CompetingTracks, MissingSnapshot, StaleSnapshot, PredictionUnavailable,
    PredictionIncomplete, ExposureNotCovered, MissingMeasuredGeometry, UnqualifiedAstrometry, CaptureMismatch,
    ClockUnqualified, ClippedTrack, ObstructionUnqualified, UnqualifiedSampling, UncertaintyTooLarge, CandidateLimit, TrackLimit,
    SampleLimit, Deadline, NoCandidates
}

public enum CausalSatelliteCorrectionKind { ConfirmAssociation, DisputeAssociation, NeedsReview }

/// <summary>One exact raw capture. The descriptor hash also binds the rig, location and acquisition timing.</summary>
public sealed record CausalSatelliteCaptureV1(Guid CaptureId, Guid RawArtifactId, string RawSha256,
    string DescriptorSha256, string? ReadoutSha256, string MeasuredLayoutSha256, int Width, int Height, OrbitalUtcInterval Exposure)
{
    public static CausalSatelliteCaptureV1 FromDescriptor(ReconstructionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.Validate().IsValid || descriptor.Artifact.Role != FrameArtifactRole.Raw)
            throw new ArgumentException("Association requires a valid raw capture descriptor.", nameof(descriptor));
        return new(descriptor.Capture.CaptureId, descriptor.Artifact.ArtifactId, descriptor.Artifact.ChecksumSha256.ToUpperInvariant(),
            CaptureContractJson.ComputeDescriptorSha256(descriptor), descriptor.Layout.Readout is { } readout
                ? CaptureContractJson.ComputeCanonicalJsonSha256(readout) : null, MeasuredAstrometryJson.ComputeReadoutIdentity(descriptor.Layout), descriptor.Layout.Width, descriptor.Layout.Height,
            new(descriptor.Timing.ExposureStartedUtc, descriptor.Timing.ExposureEndedUtc));
    }
}

/// <summary>Capture-pinned temporal extraction and the authenticated detector-to-raw transform.</summary>
public sealed record CausalSatelliteExtractionV1(CausalSatelliteCaptureV1 Capture,
    TransientCandidateExtractionDescriptorV1 Extraction, TransientDetectorInputDescriptorV1 Detector,
    IReadOnlyList<Guid> ObservationIds);

public sealed record CausalSatellitePredictionPinV1(string? EvidenceSha256, string? PredictionSha256,
    string? SnapshotId, CaptureOrbitalAvailabilityV1? Availability, OrbitalPredictionModelFacts? Model);

public sealed record CausalSatelliteAstrometryPinV1(string SolutionSha256, string AssessmentSha256,
    string CalibrationSha256, string? UncertaintySha256, AstrometricClockFacts? Clock);

public sealed record CausalSatelliteTrackV1(string TrackSha256, string RecordSha256, OrbitalObjectIdentity ObjectIdentity,
    DateTimeOffset EpochUtc, string SourceDataset, double StartEpochAgeHours, double EndEpochAgeHours, OrbitalElementFreshness Freshness, OrbitalSourceValidity SourceValidity,
    OrbitalUtcInterval CoveredInterval, OrbitalPredictionUncertainty Uncertainty, CausalSatelliteReason Reason);

/// <summary>Saturation comes from the measured streak and illumination changes from the predicted track. Neither contributes to the score.</summary>
public sealed record CausalSatelliteResidualV1(double MaximumPathPixels, double MaximumEndpointPixels, double RelativeLengthError,
    double DetectorPixels, double VerificationRmsPixels, double? PosePixels, double ClockPixels, double SamplingPixels,
    double? OrbitPixels, double EnvelopePixels, bool Saturated, bool IlluminationChanges);

public sealed record CausalSatelliteAlternativeV1(string TrackSha256, int ScoreMillionths, bool Plausible,
    CausalSatelliteResidualV1 Residuals);

public sealed record CausalSatelliteCandidateV1(Guid EventId, Guid CandidateId, Guid ObservationId,
    CausalSatelliteDisposition Disposition, CausalSatelliteReason Reason, bool DirectionKnown, bool AngularSpeedKnown,
    int PlausibleTrackCount, int? ScoreSeparationMillionths, IReadOnlyList<CausalSatelliteAlternativeV1> Alternatives);

public sealed record CausalSatelliteAssessmentV1(string SchemaVersion, CausalSatelliteCaptureV1 Capture, string ExtractionIdentitySha256,
    string AlgorithmVersion, string ThresholdVersion, CausalSatellitePredictionPinV1 Prediction,
    CausalSatelliteAstrometryPinV1? Astrometry, CausalSatelliteReason Reason, int CandidateCount, int TrackCount,
    IReadOnlyList<CausalSatelliteTrackV1> Tracks, IReadOnlyList<CausalSatelliteCandidateV1> Candidates);

/// <summary>Operator opinion on one immutable assessment and candidate. Multiple decisions can coexist in history.</summary>
public sealed record CausalSatelliteCorrectionV1(string SchemaVersion, Guid CorrectionId, string AssessmentSha256,
    Guid CandidateId, Guid? SupersedesCorrectionId, DateTimeOffset RecordedUtc, string OperatorId,
    CausalSatelliteCorrectionKind Kind, string? TrackSha256, string Reason);

public static class CausalSatelliteAssociationJson
{
    public const string AssessmentSchema = "causal-satellite-assessment-v1";
    public const string CorrectionSchema = "causal-satellite-correction-v1";
    // A dense assessment can carry 48 × 64 sets of component residuals.
    public const int MaximumAssessmentBytes = 2 * 1024 * 1024;
    private const int PreviousMaximumAssessmentBytes = 512 * 1024;
    private const int PreviousMaximumAlternatives = 4;
    private const int PreviousMaximumCandidates = 32;
    private const int PreviousMaximumTracks = 32;
    public const int MaximumCorrectionBytes = 4096;

    public static byte[] Serialize(CausalSatelliteAssessmentV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var legacy = value.AlgorithmVersion == CausalSatelliteAssociation.PreviousAlgorithmVersion;
        Require(value.SchemaVersion == AssessmentSchema &&
            value.Capture is { } capture && capture.CaptureId != Guid.Empty && capture.RawArtifactId != Guid.Empty &&
            Sha(capture.DescriptorSha256) && Sha(capture.RawSha256) && OptionalSha(capture.ReadoutSha256) && Sha(capture.MeasuredLayoutSha256) &&
            capture.Width > 0 && capture.Height > 0 && Sha(value.ExtractionIdentitySha256) &&
            (legacy || value.AlgorithmVersion == CausalSatelliteAssociation.AlgorithmVersion) &&
            (value.ThresholdVersion == CausalSatelliteAssociation.ThresholdVersion ||
                legacy && value.ThresholdVersion == CausalSatelliteAssociation.PreviousThresholdVersion) &&
            value.Prediction is { } pin && OptionalSha(pin.EvidenceSha256) && OptionalSha(pin.PredictionSha256) && OptionalSha(pin.SnapshotId) &&
            (value.Astrometry is null || Sha(value.Astrometry.SolutionSha256) && Sha(value.Astrometry.AssessmentSha256) &&
                Sha(value.Astrometry.CalibrationSha256) && OptionalSha(value.Astrometry.UncertaintySha256)) &&
            Enum.IsDefined(value.Reason) &&
            value.Tracks is { } trackPins && trackPins.Count <= (legacy ? PreviousMaximumTracks : CausalSatelliteAssociation.MaximumTracks) &&
            value.Candidates is { } candidatePins && candidatePins.Count <= (legacy ? PreviousMaximumCandidates : CausalSatelliteAssociation.MaximumCandidates) &&
            value.TrackCount >= value.Tracks.Count && value.CandidateCount >= value.Candidates.Count, "association-assessment-binding");
        value.Capture.Exposure.Validate();
        var tracks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in value.Tracks)
            Require(track is not null && Sha(track.TrackSha256) && tracks.Add(track.TrackSha256) && Sha(track.RecordSha256) &&
                OrbitalContract.IsObjectIdentity(track.ObjectIdentity) && Enum.IsDefined(track.Reason), "association-track-binding");
        var candidates = new HashSet<Guid>();
        foreach (var candidate in value.Candidates)
        {
            Require(candidate is not null && candidate.EventId != Guid.Empty && candidate.CandidateId != Guid.Empty &&
                candidates.Add(candidate.CandidateId) && candidate.ObservationId != Guid.Empty &&
                !candidate.DirectionKnown && !candidate.AngularSpeedKnown && Enum.IsDefined(candidate.Disposition) &&
                Enum.IsDefined(candidate.Reason) && candidate.PlausibleTrackCount >= 0 &&
                candidate.PlausibleTrackCount <= value.Tracks.Count && candidate.ScoreSeparationMillionths is null or >= 0 and <= 1_000_000 &&
                candidate.Alternatives is not null && candidate.Alternatives.Count <=
                    (legacy ? PreviousMaximumAlternatives : CausalSatelliteAssociation.MaximumAlternatives) &&
                candidate.Alternatives.Select(static alternative => alternative?.TrackSha256).Distinct(StringComparer.Ordinal).Count() ==
                    candidate.Alternatives.Count, "association-candidate-binding");
            foreach (var alternative in candidate.Alternatives)
                Require(alternative is not null && tracks.Contains(alternative.TrackSha256) &&
                    alternative.ScoreMillionths is >= 0 and <= 1_000_000 && alternative.Residuals is not null, "association-alternative-binding");
            Require(legacy || candidate.PlausibleTrackCount == candidate.Alternatives.Count(static a => a.Plausible),
                "association-plausible-track-count");
        }
        return SerializeBounded(value, legacy ? PreviousMaximumAssessmentBytes : MaximumAssessmentBytes);
    }

    public static byte[] Serialize(CausalSatelliteCorrectionV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Require(value.SchemaVersion == CorrectionSchema && value.CorrectionId != Guid.Empty && value.CandidateId != Guid.Empty &&
            value.SupersedesCorrectionId != Guid.Empty && value.SupersedesCorrectionId != value.CorrectionId &&
            Sha(value.AssessmentSha256) && value.RecordedUtc.Offset == TimeSpan.Zero && value.RecordedUtc != default &&
            Enum.IsDefined(value.Kind) && Text(value.OperatorId, 128) && Text(value.Reason, 512) &&
            OptionalSha(value.TrackSha256) && (value.Kind != CausalSatelliteCorrectionKind.ConfirmAssociation || value.TrackSha256 is not null),
            "association-correction-binding");
        return SerializeBounded(value, MaximumCorrectionBytes);
    }

    public static CausalSatelliteAssessmentV1 ParseAssessment(ReadOnlySpan<byte> bytes)
    {
        var result = Parse<CausalSatelliteAssessmentV1>(bytes, MaximumAssessmentBytes);
        Require(bytes.SequenceEqual(Serialize(result)), "association-assessment-noncanonical");
        return result;
    }

    public static CausalSatelliteCorrectionV1 ParseCorrection(ReadOnlySpan<byte> bytes)
    {
        var result = Parse<CausalSatelliteCorrectionV1>(bytes, MaximumCorrectionBytes);
        Require(bytes.SequenceEqual(Serialize(result)), "association-correction-noncanonical");
        return result;
    }

    private static T Parse<T>(ReadOnlySpan<byte> bytes, int maximum)
    {
        Require(bytes.Length > 0 && bytes.Length <= maximum, "association-byte-bound");
        return CaptureOrbitalPredictionJson.Deserialize<T>(bytes);
    }

    private static byte[] SerializeBounded<T>(T value, int maximum)
    {
        var bytes = OrbitalContract.SerializeCanonical(value);
        Require(bytes.Length <= maximum, "association-byte-bound");
        return bytes;
    }

    internal static bool Sha(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool OptionalSha(string? value) => value is null || Sha(value);
    private static bool Text(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !string.IsNullOrWhiteSpace(value);
    internal static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string reason)
    {
        if (!condition) throw new ArgumentException(reason);
    }
}
