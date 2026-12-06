using System.Collections.Immutable;

namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

public static partial class MeteorShowerSnapshotParser
{
    private const int MaximumRecords = 1500;

    private static MeteorShowerSnapshotUnavailableReason Validate(MeteorShowerSnapshot snapshot)
    {
        if (snapshot.SchemaVersion != MeteorShowerSnapshot.Version || !HasText(snapshot.SnapshotId, 64) ||
            !IsValidIdentity(snapshot.IdentitySource) ||
            snapshot.Showers.IsDefault || snapshot.Showers.Length > MaximumRecords ||
            snapshot.RemovedShowers.IsDefault || snapshot.RemovedShowers.Length > MaximumRecords)
        {
            return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
        }

        var sources = snapshot.ActivitySources ?? [];
        if (snapshot.ActivitySources.HasValue && sources.IsDefaultOrEmpty)
        {
            return MeteorShowerSnapshotUnavailableReason.EmptyActivitySources;
        }
        var sourceFailure = ValidateSources(sources);
        if (sourceFailure != MeteorShowerSnapshotUnavailableReason.None)
        {
            return sourceFailure;
        }

        var numbers = new HashSet<int>();
        var activeCodes = new HashSet<string>(StringComparer.Ordinal);
        var previousNumber = 0;
        foreach (var shower in snapshot.Showers)
        {
            if (shower is null || shower.IauNumber <= previousNumber || !HasIauCode(shower.IauCode) ||
                !activeCodes.Add(shower.IauCode) || !IsValidShower(shower))
            {
                return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
            }
            previousNumber = shower.IauNumber;
            numbers.Add(shower.IauNumber);

            var forecastFailure = ValidateForecasts(shower.AnnualForecasts, sources);
            if (forecastFailure != MeteorShowerSnapshotUnavailableReason.None)
            {
                return forecastFailure;
            }
        }

        previousNumber = 0;
        foreach (var tombstone in snapshot.RemovedShowers)
        {
            if (tombstone is null || tombstone.IauNumber <= previousNumber || !numbers.Add(tombstone.IauNumber) ||
                !HasIauCode(tombstone.IauCode) || !HasText(tombstone.FormerName, 96) ||
                !HasText(tombstone.RemovedNote) || tombstone.SupersededByIauNumber is <= 0)
            {
                return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
            }
            previousNumber = tombstone.IauNumber;
        }

        return MeteorShowerSnapshotUnavailableReason.None;
    }

    private static MeteorShowerSnapshotUnavailableReason ValidateSources(ImmutableArray<MeteorShowerActivitySource> sources)
    {
        if (sources.Length > 2)
        {
            return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
        }

        MeteorShowerActivitySource? previous = null;
        foreach (var source in sources)
        {
            if (source is null || !HasText(source.ProviderName) || !HasText(source.EditionId, 64) ||
                source.EditionYear is < 1 or > 9999 || !IsWebUrl(source.SourceUrl) || !IsWebUrl(source.TermsUrl) ||
                !HasText(source.AttributionText) || !IsOptionalReference(source.RedistributionApprovalRef) ||
                source.ValidFromUtc >= source.ValidUntilUtc)
            {
                return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
            }

            if (previous is not null)
            {
                if (source.EditionId == previous.EditionId)
                {
                    return MeteorShowerSnapshotUnavailableReason.DuplicateEditionId;
                }
                if (CompareEditions(previous.EditionYear, previous.EditionId, source.EditionYear, source.EditionId) >= 0)
                {
                    return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
                }
            }
            previous = source;
        }

        return MeteorShowerSnapshotUnavailableReason.None;
    }

    private static MeteorShowerSnapshotUnavailableReason ValidateForecasts(
        ImmutableArray<MeteorShowerAnnualForecast> forecasts, ImmutableArray<MeteorShowerActivitySource> sources)
    {
        if (forecasts.IsDefault || forecasts.Length > 4)
        {
            return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
        }

        MeteorShowerAnnualForecast? previous = null;
        var keys = new HashSet<(string EditionId, int OccurrenceYear)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var forecast in forecasts)
        {
            if (forecast is null || !IsValidForecast(forecast) || !keys.Add((forecast.EditionId, forecast.OccurrenceYear)) ||
                (previous is not null && CompareForecasts(previous, forecast) >= 0))
            {
                return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
            }
            var count = counts.GetValueOrDefault(forecast.EditionId) + 1;
            if (count > 2)
            {
                return MeteorShowerSnapshotUnavailableReason.InvalidSchema;
            }
            counts[forecast.EditionId] = count;
            previous = forecast;

            var source = sources.FirstOrDefault(source => source.EditionId == forecast.EditionId);
            if (source is null)
            {
                return MeteorShowerSnapshotUnavailableReason.UnmatchedEdition;
            }
            if (source.EditionYear != forecast.EditionYear)
            {
                return MeteorShowerSnapshotUnavailableReason.MismatchedEditionYear;
            }
            if (forecast.ValidFromUtc < source.ValidFromUtc || forecast.ValidUntilUtc > source.ValidUntilUtc)
            {
                return MeteorShowerSnapshotUnavailableReason.ForecastValidityOutsideSource;
            }
        }

        return MeteorShowerSnapshotUnavailableReason.None;
    }

    private static bool IsValidIdentity(MeteorShowerIdentitySource source) =>
        HasText(source.ProviderName) && IsWebUrl(source.SourceUrl) && HasText(source.MdcSourceReference) &&
        (source.MdcRawSha256 is null || IsSha256(source.MdcRawSha256)) &&
        IsOptionalReference(source.RedistributionApprovalRef) && HasText(source.CitationText);

    private static bool IsValidShower(MeteorShowerRecord shower) =>
        HasText(shower.Name, 96) && shower.GeocentricVelocityKmPerSec is not <= 0 &&
        shower.ReferenceRadiant.Equinox == "J2000" && IsLongitude(shower.ReferenceRadiant.RaDeg) &&
        shower.ReferenceRadiant.DecDeg is >= -90 and <= 90 && IsLongitude(shower.ReferenceRadiant.ReferenceSolarLongitudeDeg) &&
        (shower.NominalActivity is not { } nominal || IsValidNominal(nominal));

    private static bool IsValidNominal(MeteorShowerNominalActivity nominal) =>
        (nominal.PeakSolarLonDeg is not { } peak || IsLongitude(peak)) &&
        (nominal.ActiveStartSolarLonDeg, nominal.ActiveEndSolarLonDeg) switch
        {
            (null, null) => true,
            ({ } start, { } end) => IsLongitude(start) && IsLongitude(end),
            _ => false
        };

    private static bool IsValidForecast(MeteorShowerAnnualForecast forecast) =>
        HasText(forecast.EditionId, 64) && forecast.EditionYear is >= 1 and <= 9999 &&
        forecast.OccurrenceYear is >= 1 and <= 9999 &&
        forecast.WindowStartUtc < forecast.WindowEndUtc && forecast.ValidFromUtc < forecast.ValidUntilUtc &&
        !(forecast.PeakWindowStartUtc > forecast.PeakWindowEndUtc) &&
        forecast.PeakUncertaintyHours is not < 0 && forecast.PeakUncertaintySolarLongitudeDeg is not < 0 &&
        forecast.IdealizedZhrNominal is not < 0 && forecast.IdealizedZhrMin is not < 0 && forecast.IdealizedZhrMax is not < 0 &&
        !(forecast.IdealizedZhrMin > forecast.IdealizedZhrMax) && HasText(forecast.IdealizedZhrQualifier) &&
        (forecast.Notes is null || (forecast.Notes.Length <= 280 && !forecast.Notes.Contains('<', StringComparison.Ordinal)));

    private static int CompareForecasts(MeteorShowerAnnualForecast left, MeteorShowerAnnualForecast right)
    {
        var year = left.OccurrenceYear.CompareTo(right.OccurrenceYear);
        if (year != 0)
        {
            return year;
        }
        var start = left.WindowStartUtc.CompareTo(right.WindowStartUtc);
        return start != 0 ? start : CompareEditions(left.EditionYear, left.EditionId, right.EditionYear, right.EditionId);
    }

    private static int CompareEditions(int leftYear, string leftId, int rightYear, string rightId)
    {
        var year = leftYear.CompareTo(rightYear);
        return year != 0 ? year : StringComparer.Ordinal.Compare(leftId, rightId);
    }

    private static bool HasText(string? value, int maximum = int.MaxValue) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;

    private static bool IsWebUrl(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    private static bool IsOptionalReference(string? value) => value is null || HasText(value);

    private static bool HasIauCode(string? value) =>
        value is { Length: 3 } && value.All(static letter => letter is >= 'A' and <= 'Z');

    private static bool IsLongitude(double value) => value is >= 0 and < 360;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(static character => character is (>= 'A' and <= 'F') or (>= '0' and <= '9'));
}
