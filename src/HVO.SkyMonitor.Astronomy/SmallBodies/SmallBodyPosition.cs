namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public enum SmallBodyPredictionUse { Planning, MeasuredAssociation }
public enum SmallBodyFreshness { Fresh, Stale }
public enum SmallBodyUncertaintyStatus { Formal3SigmaAvailable, Unavailable, LargeUncertainty }
public enum SmallBodyLabelDisposition { Eligible, EligibleWithCaveat, Withheld }
public enum SmallBodyEvaluationUnavailableReason
{
    UnknownIdentity, ObserverMismatch, OutOfRange, Expired, OutsideSourceValidity, UnsupportedLeapCrossing,
    InterpolationBoundExceeded, TimeDataUnavailable, SnapshotMismatch, MeasuredGeometryUnavailable
}

public enum SmallBodyLabelReason
{
    BelowHorizon, HorizonObstructed, UnknownTerrain, OutsideSensorBounds, StaleSnapshot,
    LargeSkyUncertainty, UncertaintyUnavailable, ApproximateEarthOrientation
}

public enum SmallBodyTimeDegradation { EarthOrientationUnavailable }

public sealed record SmallBodyTimeBundle(string Id, OrbitalTimeData Data);

public sealed record SmallBodyPositionProvenance(string ManifestSha256, string RecordSha256, string ObserverBindingSha256,
    string? EarthOrientationSha256, string LeapSecondsSha256, string TimeDataBundleId,
    OrbitalEarthOrientationStatus EarthOrientationStatus)
{
    public string TimingBasis => EarthOrientationSha256 is null ? "ut1-approximated-by-utc-v1" : "eop-gast-polar-motion-v1";
    public SmallBodyTimeDegradation? DegradedReason => EarthOrientationSha256 is null
        ? SmallBodyTimeDegradation.EarthOrientationUnavailable : null;
    public double? TimingBasisUncertaintyArcsec => EarthOrientationSha256 is null ? 15 : null;
}

public enum SmallBodyPhotometryQualification { UncertainSourcePredictionNotDetection }

public sealed record SmallBodyPhotometry(double? PredictedTotalMagnitude, double? PredictedNuclearOrSurface,
    SmallBodyMagnitudeModel? MagnitudeModel,
    SmallBodyPhotometryQualification PhotometryQualification = SmallBodyPhotometryQualification.UncertainSourcePredictionNotDetection);

public sealed record SmallBodyUncertainty(double? Ra3SigmaArcsec, double? Dec3SigmaArcsec, int? ConditionCode,
    SmallBodyUncertaintyStatus UncertaintyStatus);

public sealed record SmallBodyPositionProduct(SmallBodyIdentity Identity, SmallBodyEphemerisKnot Ephemeris,
    AltAzPoint GeometricDirection, AltAzPoint? ApparentDirection, PixelPoint? Pixel, SmallBodyPositionProvenance Provenance,
    SmallBodyUncertainty Uncertainty, SmallBodyPhotometry Photometry, SmallBodyFreshness Freshness,
    SmallBodyLabelDisposition LabelDisposition, SmallBodyLabelReason? LabelReason);

public sealed record SmallBodyEvaluationResult(SmallBodyPositionProduct? Position, SmallBodyEvaluationUnavailableReason? Reason);

public sealed record SmallBodyPositionRequest(string SpkId, SmallBodyObserverBinding Observer, DateTimeOffset Utc,
    DateTimeOffset ObservedAtUtc, TimeSpan MaximumFreshAge, SmallBodyPredictionUse Use, SmallBodyTimeBundle? TimeBundle,
    SmallBodyImageProjection? ImageProjection = null, HorizonObstructionEvaluator? Horizon = null,
    RefractionOptions? DisplayRefraction = null);
