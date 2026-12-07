using System.Collections.Immutable;

namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

public enum MeteorShowerStatus { Established, Working }
public enum MeteorShowerNominalActivitySource { IauMdc, AnnualActivitySource, OperatorCurated }
public enum MeteorShowerPeakTimeSource { SourceCalendarUtc, DerivedFromSolarLongitudeUtc }
public enum MeteorShowerPeakProfile { Unknown, Sharp, Broad, Variable, OutburstSuspected }
public enum MeteorShowerActivityConfidence { Unknown, NominalAnnual, VariableOrUncertain, ModelPrediction }

public sealed record MeteorShowerIdentitySource(
    string ProviderName,
    Uri SourceUrl,
    DateOnly MdcExportDate,
    string MdcSourceReference,
    string? MdcRawSha256,
    string? RedistributionApprovalRef,
    string CitationText);

public sealed record MeteorShowerActivitySource(
    string ProviderName,
    string EditionId,
    int EditionYear,
    Uri SourceUrl,
    string AttributionText,
    Uri TermsUrl,
    string? RedistributionApprovalRef,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset ValidUntilUtc);

public sealed record MeteorShowerReferenceRadiant(
    double RaDeg, double DecDeg, double ReferenceSolarLongitudeDeg, string Equinox);

public sealed record MeteorShowerRadiantDrift(double DRaDegPerSolarLonDeg, double DDecDegPerSolarLonDeg);

public sealed record MeteorShowerNominalActivity(
    MeteorShowerNominalActivitySource Source,
    double? PeakSolarLonDeg,
    double? ActiveStartSolarLonDeg,
    double? ActiveEndSolarLonDeg);

public sealed record MeteorShowerAnnualForecast(
    string EditionId,
    int EditionYear,
    int OccurrenceYear,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset? PeakUtc,
    DateTimeOffset WindowEndUtc,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset ValidUntilUtc,
    MeteorShowerPeakTimeSource PeakTimeSource,
    DateTimeOffset? PeakWindowStartUtc,
    DateTimeOffset? PeakWindowEndUtc,
    double? PeakUncertaintyHours,
    double? PeakUncertaintySolarLongitudeDeg,
    MeteorShowerPeakProfile PeakProfile,
    MeteorShowerActivityConfidence ActivityConfidence,
    int? IdealizedZhrNominal,
    int? IdealizedZhrMin,
    int? IdealizedZhrMax,
    string IdealizedZhrQualifier,
    double? PopulationIndexR,
    string? Notes);

public sealed record MeteorShowerRecord(
    int IauNumber,
    string IauCode,
    string Name,
    MeteorShowerStatus Status,
    string? ShowerGroupId,
    string? MdcDatasetRef,
    MeteorShowerReferenceRadiant ReferenceRadiant,
    MeteorShowerRadiantDrift? RadiantDrift,
    double? GeocentricVelocityKmPerSec,
    string? ParentBodyName,
    ImmutableArray<MeteorShowerAnnualForecast> AnnualForecasts,
    MeteorShowerNominalActivity? NominalActivity);

public sealed record RemovedMeteorShowerTombstone(
    int IauNumber, string IauCode, string FormerName, string RemovedNote, int? SupersededByIauNumber);

public sealed record MeteorShowerSnapshot(
    string SchemaVersion,
    string SnapshotId,
    string SnapshotSha256,
    DateTimeOffset GeneratedUtc,
    MeteorShowerIdentitySource IdentitySource,
    ImmutableArray<MeteorShowerActivitySource>? ActivitySources,
    ImmutableArray<MeteorShowerRecord> Showers,
    ImmutableArray<RemovedMeteorShowerTombstone> RemovedShowers)
{
    public const string Version = "hvo-meteor-showers-v1";
    public const int MaximumBytes = 2 * 1024 * 1024;
}

public enum MeteorShowerSnapshotUnavailableReason
{
    None,
    Absent,
    Disabled,
    SizeLimitExceeded,
    HashMismatch,
    InvalidJson,
    InvalidSchema,
    SnapshotHashMismatch,
    EmptyActivitySources,
    DuplicateEditionId,
    UnmatchedEdition,
    MismatchedEditionYear,
    ForecastValidityOutsideSource,
    ReadFailed,
    WriteFailed
}

/// <summary>Outcome of reading one immutable snapshot, with the exact file digest when bytes were read.</summary>
public sealed record MeteorShowerSnapshotReadResult(
    MeteorShowerSnapshot? Snapshot,
    MeteorShowerSnapshotUnavailableReason UnavailableReason,
    string? RawSha256 = null);

public interface IMeteorShowerSnapshotReader
{
    ValueTask<MeteorShowerSnapshotReadResult> ReadAsync(CancellationToken cancellationToken = default);
}
