using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static HVO.SkyMonitor.Astronomy.SmallBodies.SmallBodySnapshotJson;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

internal static partial class SmallBodyValidation
{
    internal const string Profile = "jpl-horizons-observer-airless-v1";
    internal const string Center = "coord@399";
    internal const string SolutionZone = "America/Los_Angeles";
    internal const string SolutionDateFormat = "yyyy-MM-dd HH:mm:ss";

    internal static bool IsSpkId(string? value) => value is { Length: > 0 and <= 12 } && value[0] != '0' &&
        value.All(char.IsAsciiDigit);

    internal static void Observer(SmallBodyObserverBinding binding)
    {
        Require(binding.LatitudeDegrees is >= -90 and <= 90, "Invalid observer latitude.");
        Require(binding.LongitudeDegrees is >= -180 and <= 180, "Invalid observer longitude.");
        Require(double.IsFinite(binding.ElevationMeters), "Invalid observer elevation.");
        Require(Enum.IsDefined(binding.HeightDatum), "Invalid observer height datum.");
        Require(OrbitalContract.OptionalText(binding.DeploymentLocationId, 128), "Invalid deployment location ID.");
        Require(binding.DeploymentLocationVersion is null or > 0, "Invalid deployment location version.");
        Require((binding.DeploymentLocationId is null) == (binding.DeploymentLocationVersion is null), "Incomplete deployment location identity.");
        Require(binding.ObserverBindingSha256 == Hash(binding, "observerBindingSha256"), "Observer binding integrity failure.");
    }

    internal static void Identity(SmallBodyIdentity identity)
    {
        Require(identity.Authority == "jpl-spk", "Invalid object authority.");
        Require(IsSpkId(identity.SpkId), "Invalid SPK ID.");
        Require(Enum.IsDefined(identity.BodyKind), "Invalid body kind.");
        Require(OrbitalContract.Text(identity.PrimaryDesignation, 64), "Invalid primary designation.");
        Require(OrbitalContract.Text(identity.FullName, 128), "Invalid full name.");
        Require(identity.FragmentCode is null || identity.BodyKind == SmallBodyKind.Comet, "Fragments require a comet identity.");
        Require(OrbitalContract.OptionalText(identity.FragmentCode, 64) && OrbitalContract.OptionalText(identity.ShortName, 128) &&
            OrbitalContract.OptionalText(identity.MpcPackedDesignation, 64) &&
            OrbitalContract.OptionalText(identity.OrbitClassCode, 32), "Invalid optional object metadata.");
        Require(!identity.Aliases.IsDefault && identity.Aliases.Length <= 128, "Invalid alias count.");
        string? previous = null;
        foreach (var alias in identity.Aliases)
        {
            Require(OrbitalContract.Text(alias, 128) && alias != identity.PrimaryDesignation &&
                string.CompareOrdinal(previous, alias) < 0, "Aliases must be distinct, sorted and exclude the primary designation.");
            previous = alias;
        }
    }

    internal static DateTimeOffset? ConvertSolutionDate(string? raw)
    {
        if (raw is null)
            return null;

        Require(DateTime.TryParseExact(raw, SolutionDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local),
            "Invalid source solution date.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(SolutionZone);
        Require(!zone.IsInvalidTime(local), "Invalid Pasadena wall time.");
        return zone.IsAmbiguousTime(local) ? null : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    internal static void Series(SmallBodyEphemerisSeries series)
    {
        Identity(series.Identity);
        Solution(series.Solution);
        Versions(series.ParserVersion, series.NormalizerVersion, series.HorizonsApiVersion, series.SbdbApiVersion, series.LookupApiVersion);
        Require(series.EphemerisProfile == Profile && series.Center == Center && !series.RefractionApplied, "Invalid ephemeris conventions.");
        Require(series.CarriedForward ? IsDigest(series.OriginManifestSha256) : series.OriginManifestSha256 is null,
            "Invalid carry-forward origin.");
        Require(SmallBodyInterpolator.IsSupportedStep(series.StepSeconds), "Unsupported ephemeris step.");
        Require(!series.Knots.IsDefault && series.Knots.Length is >= 4 and <= MaximumKnots, "Invalid knot count.");
        Require(series.ValidFromUtc == series.Knots[1].Utc && series.ValidUntilUtc == series.Knots[^2].Utc &&
            series.PaddedStartUtc == series.Knots[0].Utc && series.PaddedEndUtc == series.Knots[^1].Utc, "Invalid knot padding.");
        for (var i = 0; i < series.Knots.Length; i++)
        {
            var knot = series.Knots[i];
            Knot(knot);
            Require((knot.Utc - series.PaddedStartUtc).TotalSeconds == i * series.StepSeconds, "Nonuniform knot grid.");
        }

        Require(series.MinimumRangeAu == series.Knots.Min(static knot => knot.RangeAu), "Invalid minimum range.");
        Require(Enum.IsDefined(series.InterpolationVerificationMethod), "Invalid verification method.");
        var residual = series.MaxVerifiedMidpointResidualArcsec;
        Require(residual is null ? series.InterpolationVerificationMethod == SmallBodyInterpolationMethod.Unverified :
            series.InterpolationVerificationMethod != SmallBodyInterpolationMethod.Unverified &&
            double.IsFinite(residual.Value) && residual.Value >= 0, "Invalid midpoint verification metadata.");
        Require(series.InterpolationBoundVerified == (residual is >= 0 and <= SmallBodyInterpolator.MaximumResidualArcsec),
            "Invalid verification disposition.");
        Require(!series.InterpolationBoundVerified || SmallBodyInterpolator.FitsStep(series.Knots, series.StepSeconds, series.StepSeconds),
            "Verified series exceeds its permitted motion or distance step.");
        Require(series.RecordSha256 == RecordDigest(series), "Series record integrity failure.");
    }

    internal static void Knot(SmallBodyEphemerisKnot knot)
    {
        Require(knot.Utc.Offset == TimeSpan.Zero && knot.Utc.Ticks % TimeSpan.TicksPerSecond == 0, "Knots require whole-second UTC.");
        Require(knot.AstrometricRaDeg is >= 0 and < 360 && knot.ApparentRaDeg is >= 0 and < 360, "Invalid right ascension.");
        Require(knot.AstrometricDecDeg is >= -90 and <= 90 && knot.ApparentDecDeg is >= -90 and <= 90, "Invalid declination.");
        Require(double.IsFinite(knot.RangeAu) && knot.RangeAu > 0 && double.IsFinite(knot.RangeRateKmPerSec), "Invalid distance or rate.");
        Require(knot.SolarElongationDeg is >= 0 and <= 180 && knot.PhaseAngleDeg is >= 0 and <= 180 &&
            Enum.IsDefined(knot.SolarElongationSide), "Invalid elongation or phase.");
        Require(FiniteOrNull(knot.PredictedTotalMagnitude) && FiniteOrNull(knot.PredictedNuclearOrSurface), "Invalid photometry.");
        Require(NonnegativeOrNull(knot.Ra3SigmaArcsec) && NonnegativeOrNull(knot.Dec3SigmaArcsec), "Invalid formal uncertainty.");
    }

    private static void Solution(SmallBodyOrbitSolution solution)
    {
        Require(solution.SolutionAuthority == "JPL" && OrbitalContract.Text(solution.OrbitId, 32) &&
            solution.OrbitId.StartsWith("JPL#", StringComparison.Ordinal) && solution.OrbitId.Length > 4, "Invalid orbit identity.");
        Require(solution.SolutionDateSourceTimeZone == (solution.SolutionDateSourceRaw is null ? null : SolutionZone) &&
            solution.SolutionDateUtc == ConvertSolutionDate(solution.SolutionDateSourceRaw), "Inconsistent solution time.");
        Require(double.IsFinite(solution.EpochTdbJd) && PartialDateOrNull(solution.FirstObsDateRaw) &&
            PartialDateOrNull(solution.LastObsDateRaw), "Invalid orbit epoch or observation dates.");
        Require(solution.DataArcDays is null or >= 0 && solution.ObservationCount is null or >= 0 &&
            solution.ConditionCode is null or >= 0 and <= 9 && NonnegativeOrNull(solution.ResidualRmsArcsec),
            "Invalid orbit quality metadata.");
        Require(solution.NotValidBeforeUtc is null || solution.NotValidAfterUtc is null ||
            solution.NotValidBeforeUtc <= solution.NotValidAfterUtc, "Reversed source validity.");
        Require(OrbitalContract.Text(solution.PlanetaryEphemeris, 64) && OrbitalContract.OptionalText(solution.SmallBodyPerturbers, 64) &&
            OrbitalContract.OptionalText(solution.HorizonsEopFile, 128) && OrbitalContract.OptionalText(solution.HorizonsRecordNumber, 64),
            "Invalid Horizons provenance.");
        if (solution.HorizonsEopCoverage is { } coverage)
        {
            Require(!(coverage.DataBasedStartDate > coverage.DataBasedEndDate ||
                coverage.DataBasedEndDate > coverage.PredictsEndDate || coverage.DataBasedStartDate > coverage.PredictsEndDate),
                "Invalid Horizons EOP coverage.");
        }
        if (solution.MagnitudeModel is { } model)
        {
            Require(Enum.IsDefined(model.Kind) && FiniteOrNull(model.AbsoluteMagnitudeH) && FiniteOrNull(model.SlopeParameterG) &&
                FiniteOrNull(model.TotalMagnitudeM1) && FiniteOrNull(model.TotalSlopeK1) && FiniteOrNull(model.NuclearMagnitudeM2) &&
                FiniteOrNull(model.NuclearSlopeK2) && FiniteOrNull(model.PhaseCoefficient), "Invalid magnitude model.");
        }
        if (solution.NonGravitationalModel is { } nonGravitational)
        {
            SmallBodyModelParameter?[] parameters = [nonGravitational.A1, nonGravitational.A2, nonGravitational.A3, nonGravitational.Dt, nonGravitational.S0];
            Require(parameters.Any(static parameter => parameter is not null), "Empty non-gravitational model.");
            foreach (var parameter in parameters.OfType<SmallBodyModelParameter>())
                Require(double.IsFinite(parameter.Value) && OrbitalContract.Text(parameter.Unit, 32), "Invalid non-gravitational parameter.");
        }
    }

    internal static void Manifest(SmallBodyManifest manifest, SmallBodyEphemerisPayload payload)
    {
        Require(manifest.SchemaVersion == SmallBodyManifest.CurrentSchemaVersion &&
            payload.SchemaVersion == SmallBodyEphemerisPayload.CurrentSchemaVersion, "Unsupported small-body schema.");
        Require(manifest.Provider == "nasa-jpl-ssd" && manifest.TermsReference == "https://ssd-api.jpl.nasa.gov/doc/" &&
            manifest.AttributionText == SmallBodyManifest.JplAttribution, "Invalid provider attribution.");
        Versions(manifest.ParserVersion, manifest.NormalizerVersion, manifest.HorizonsApiVersion, manifest.SbdbApiVersion, manifest.LookupApiVersion);
        Observer(manifest.ObserverBinding);
        Observer(payload.ObserverBinding);
        Require(manifest.ObserverBinding == payload.ObserverBinding, "Manifest and payload observer differ.");
        Require(manifest.ManifestSha256 == Hash(manifest, "manifestSha256"), "Manifest integrity failure.");
        Require(!payload.Series.IsDefault && payload.Series.Length is > 0 and <= MaximumBodies &&
            manifest.WatchlistCount is > 0 and <= MaximumBodies && manifest.RefreshedCount is > 0 and <= MaximumBodies &&
            manifest.CarriedForwardCount is >= 0 and < MaximumBodies && !manifest.FailedRefreshObjects.IsDefault &&
            manifest.FailedRefreshObjects.Length <= MaximumBodies, "Invalid refresh counts.");
        Require(payload.Series.Length == manifest.RefreshedCount + manifest.CarriedForwardCount &&
            manifest.WatchlistCount == manifest.RefreshedCount + manifest.FailedRefreshObjects.Length, "Inconsistent refresh counts.");

        var seriesById = new Dictionary<string, SmallBodyEphemerisSeries>(StringComparer.Ordinal);
        var carried = 0;
        foreach (var series in payload.Series)
        {
            Require(series is not null, "Null series.");
            Series(series!);
            Require(seriesById.TryAdd(series!.Identity.SpkId, series), "Duplicate series SPK ID.");
            if (series.CarriedForward)
            {
                carried++;
                Require(series.OriginManifestSha256 != manifest.ManifestSha256, "Invalid carry-forward lineage.");
            }
            else
            {
                Require(series.ParserVersion == manifest.ParserVersion && series.NormalizerVersion == manifest.NormalizerVersion &&
                    series.HorizonsApiVersion == manifest.HorizonsApiVersion && series.SbdbApiVersion == manifest.SbdbApiVersion &&
                    series.LookupApiVersion == manifest.LookupApiVersion, "Refreshed series provenance differs from manifest.");
            }
            Require(series.SeriesRetrievedUtc <= manifest.RetrievedUtc, "Series retrieval follows manifest retrieval.");
        }

        Require(carried == manifest.CarriedForwardCount, "Inconsistent carried-forward count.");
        var failedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var failure in manifest.FailedRefreshObjects)
        {
            Require(failure is not null && IsSpkId(failure.SpkId) && failedIds.Add(failure.SpkId) &&
                OrbitalContract.Text(failure.ReasonCode, 128), "Invalid refresh failure descriptor.");
            var present = seriesById.TryGetValue(failure!.SpkId, out var series);
            Require(present == failure.CarryForwardApplied && (!present || series!.CarriedForward), "Invalid carry-forward disposition.");
        }
        Require(seriesById.Values.All(series => !series.CarriedForward || failedIds.Contains(series.Identity.SpkId)),
            "Missing carry-forward failure descriptor.");
        Require(manifest.OverallValidFromUtc == payload.Series.Min(static series => series.ValidFromUtc) &&
            manifest.OverallValidUntilUtc == payload.Series.Max(static series => series.ValidUntilUtc), "Invalid aggregate validity.");
        Require(!manifest.RawSources.IsDefault && manifest.RawSources.Length <= 3 * MaximumBodies, "Invalid raw source count.");
        foreach (var source in manifest.RawSources)
        {
            Require(source is not null && IsSpkId(source.SpkId) && seriesById.ContainsKey(source.SpkId) &&
                OrbitalContract.Text(source.QuerySummary, 512) && IsDigest(source.RawSha256) &&
                source.RawBytes is > 0 and <= MaximumWireBytes && source.HttpStatus is >= 100 and <= 599, "Invalid raw source descriptor.");
        }
    }

    private static void Versions(params string[] versions) =>
        Require(versions.All(static version => OrbitalContract.Text(version, 64)), "Invalid producing version.");
    private static bool FiniteOrNull(double? value) => value is null || double.IsFinite(value.Value);
    private static bool NonnegativeOrNull(double? value) => FiniteOrNull(value) && value is null or >= 0;
    private static bool PartialDateOrNull(string? value) => value is null || PartialDate().IsMatch(value);

    [GeneratedRegex(@"\A[0-9]{4}-(?:[0-9]{2}|\?\?)-(?:[0-9]{2}|\?\?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartialDate();
}
