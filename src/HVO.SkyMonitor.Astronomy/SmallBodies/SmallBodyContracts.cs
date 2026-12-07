using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public enum SmallBodyKind { Asteroid, Comet }
public enum SmallBodyHeightDatum { Ellipsoidal, AssumedEllipsoidal }
public enum SmallBodyMagnitudeModelKind { AsteroidHG, CometM1K1M2K2, Unknown }
public enum SmallBodyElongationSide { Leading, Trailing, Unknown }
public enum SmallBodyInterpolationMethod { HalfStepSample, AnalyticalDerivativeBound, Unverified }

public sealed record SmallBodyIdentity(string Authority, string SpkId, SmallBodyKind BodyKind, string PrimaryDesignation,
    string? FragmentCode, string FullName, string? ShortName, string? MpcPackedDesignation, ImmutableArray<string> Aliases,
    string? OrbitClassCode, bool? IsNeo, bool? IsPha);

public sealed record SmallBodyMagnitudeModel(SmallBodyMagnitudeModelKind Kind, double? AbsoluteMagnitudeH,
    double? SlopeParameterG, double? TotalMagnitudeM1, double? TotalSlopeK1, double? NuclearMagnitudeM2,
    double? NuclearSlopeK2, double? PhaseCoefficient);

public sealed record SmallBodyModelParameter(double Value, string Unit);

public sealed record SmallBodyNonGravitationalModel(
    [property: JsonPropertyName("A1"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmallBodyModelParameter? A1 = null,
    [property: JsonPropertyName("A2"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmallBodyModelParameter? A2 = null,
    [property: JsonPropertyName("A3"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmallBodyModelParameter? A3 = null,
    [property: JsonPropertyName("DT"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmallBodyModelParameter? Dt = null,
    [property: JsonPropertyName("S0"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SmallBodyModelParameter? S0 = null);

public sealed record SmallBodyEopCoverage(DateOnly? DataBasedStartDate, DateOnly? DataBasedEndDate, DateOnly? PredictsEndDate);

public sealed record SmallBodyOrbitSolution(string SolutionAuthority, string OrbitId, string? HorizonsRecordNumber,
    string? SolutionDateSourceRaw, string? SolutionDateSourceTimeZone, DateTimeOffset? SolutionDateUtc, double EpochTdbJd,
    string? FirstObsDateRaw, string? LastObsDateRaw, int? DataArcDays, int? ObservationCount, int? ConditionCode,
    double? ResidualRmsArcsec, bool HasCovariance, SmallBodyMagnitudeModel? MagnitudeModel,
    SmallBodyNonGravitationalModel? NonGravitationalModel, DateTimeOffset? NotValidBeforeUtc, DateTimeOffset? NotValidAfterUtc,
    string PlanetaryEphemeris, string? SmallBodyPerturbers, string? HorizonsEopFile, SmallBodyEopCoverage? HorizonsEopCoverage);

public sealed record SmallBodyObserverBinding(double LatitudeDegrees, double LongitudeDegrees, double ElevationMeters,
    SmallBodyHeightDatum HeightDatum, string ObserverBindingSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeploymentLocationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DeploymentLocationVersion = null)
{
    public ObserverLocation ToObserverLocation() => new(LatitudeDegrees, LongitudeDegrees, ElevationMeters);
}

public sealed record SmallBodyEphemerisKnot(DateTimeOffset Utc, double AstrometricRaDeg, double AstrometricDecDeg,
    double ApparentRaDeg, double ApparentDecDeg, double? PredictedTotalMagnitude, double? PredictedNuclearOrSurface,
    double RangeAu, double RangeRateKmPerSec, double SolarElongationDeg, SmallBodyElongationSide SolarElongationSide,
    double PhaseAngleDeg, double? Ra3SigmaArcsec, double? Dec3SigmaArcsec);

public sealed record SmallBodyEphemerisSeries(SmallBodyIdentity Identity, SmallBodyOrbitSolution Solution, string RecordSha256,
    DateTimeOffset SeriesRetrievedUtc, bool CarriedForward, string? OriginManifestSha256, string ParserVersion,
    string NormalizerVersion, string HorizonsApiVersion, string SbdbApiVersion, string LookupApiVersion,
    string EphemerisProfile, string Center, bool RefractionApplied, int StepSeconds, DateTimeOffset ValidFromUtc,
    DateTimeOffset ValidUntilUtc, DateTimeOffset PaddedStartUtc, DateTimeOffset PaddedEndUtc, double MinimumRangeAu,
    SmallBodyInterpolationMethod InterpolationVerificationMethod, double? MaxVerifiedMidpointResidualArcsec,
    bool InterpolationBoundVerified, ImmutableArray<SmallBodyEphemerisKnot> Knots);

public sealed record SmallBodyEphemerisPayload(string SchemaVersion, SmallBodyObserverBinding ObserverBinding,
    ImmutableArray<SmallBodyEphemerisSeries> Series)
{
    public const string CurrentSchemaVersion = "hvo-small-body-ephemeris-v1";
}

public sealed record SmallBodyRefreshFailure(string SpkId, string ReasonCode, bool CarryForwardApplied);
public sealed record SmallBodyRawSource(string SpkId, string QuerySummary, string RawSha256, int RawBytes, int HttpStatus);

public sealed record SmallBodyManifest(string SchemaVersion, string ManifestSha256, string NormalizedPayloadSha256,
    int NormalizedPayloadBytes, string Provider, string HorizonsApiVersion, string SbdbApiVersion, string LookupApiVersion,
    string ParserVersion, string NormalizerVersion, string TermsReference, string AttributionText,
    SmallBodyObserverBinding ObserverBinding, DateTimeOffset RetrievedUtc, int WatchlistCount, int RefreshedCount,
    int CarriedForwardCount, ImmutableArray<SmallBodyRefreshFailure> FailedRefreshObjects, DateTimeOffset OverallValidFromUtc,
    DateTimeOffset OverallValidUntilUtc, ImmutableArray<SmallBodyRawSource> RawSources)
{
    public const string CurrentSchemaVersion = "hvo-small-body-manifest-v1";
    public const string JplAttribution = "Small-body ephemerides and orbit metadata: NASA/JPL-Caltech Solar System Dynamics (Horizons / Small-Body Database). Displayed by HVO SkyMonitor; not endorsed by NASA, JPL, or Caltech.";
}

public sealed class SmallBodySnapshot
{
    internal SmallBodySnapshot(SmallBodyManifest manifest, SmallBodyEphemerisPayload payload) =>
        (Manifest, Payload) = (manifest, payload);

    public SmallBodyManifest Manifest { get; }
    public SmallBodyEphemerisPayload Payload { get; }
}

public enum SmallBodySnapshotUnavailableReason
{
    InvalidIdentity, NotConfigured, NoActiveSnapshot, UnknownIdentity, Retired, IntegrityFailure, StorageUnavailable
}

public sealed record SmallBodySnapshotReadResult(SmallBodySnapshot? Snapshot, SmallBodySnapshotUnavailableReason? Reason);

public interface ISmallBodySnapshotReader
{
    ValueTask<SmallBodySnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken);

    /// <summary>Requires an uppercase SHA-256 identity before I/O and returns only the requested snapshot.</summary>
    ValueTask<SmallBodySnapshotReadResult> ReadExactAsync(string manifestSha256, CancellationToken cancellationToken);
}
