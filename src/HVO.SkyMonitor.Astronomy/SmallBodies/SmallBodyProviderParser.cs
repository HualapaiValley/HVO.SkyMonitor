using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public enum SmallBodyProviderFailure
{
    MalformedResponse, UnsupportedApiVersion, NoMatchingDesignation, AmbiguousDesignation, ObserverMismatch,
    SolutionMetadataMismatch, CloseApproachUnsupported, MotionStepExceeded, InterpolationBoundExceeded
}

public sealed record SmallBodyLookupResult(ImmutableArray<string> CandidateSpkIds, SmallBodyProviderFailure? Failure);
public sealed record SmallBodyProviderResult(SmallBodyEphemerisSeries? Series, SmallBodyProviderFailure? Failure,
    double? MaximumMidpointResidualArcsec = null);

public sealed record SmallBodyProviderRequest(string SpkId, SmallBodyObserverBinding Observer, DateTimeOffset RetrievedUtc,
    DateTimeOffset PaddedStartUtc, int StepSeconds, int KnotCount)
{
    public int HalfStepIntervals => 2 * (KnotCount - 1);
}

/// <summary>Normalizes bounded JPL response bytes already retrieved by the caller.</summary>
public static partial class SmallBodyProviderParser
{
    public const string ParserVersion = "jpl-horizons-csv-v1";
    public const string NormalizerVersion = "small-body-normalizer-v1";

    public static SmallBodyLookupResult ResolveLookup(ReadOnlyMemory<byte> lookup)
    {
        try
        {
            using var document = Open(lookup);
            _ = ApiVersion(document.RootElement);
            var rows = LookupRows(document.RootElement);
            var candidates = rows.Select(row => Text(row, "spkid"))
                .Distinct(StringComparer.Ordinal).Take(SmallBodySnapshotJson.MaximumBodies).ToImmutableArray();
            Check(candidates.All(SmallBodyValidation.IsSpkId));
            // A unique ID can still have conflicting rows. Normalization also requires one row for the selected ID.
            return new(candidates, rows.Length switch
            {
                0 => SmallBodyProviderFailure.NoMatchingDesignation,
                1 => null,
                _ => SmallBodyProviderFailure.AmbiguousDesignation
            });
        }
        catch (ProviderException exception)
        {
            return new([], exception.Failure);
        }
        catch (Exception exception) when (IsMalformed(exception))
        {
            return new([], SmallBodyProviderFailure.MalformedResponse);
        }
    }

    public static SmallBodyProviderResult Normalize(SmallBodyProviderRequest request, ReadOnlyMemory<byte> horizons,
        ReadOnlyMemory<byte> sbdb, ReadOnlyMemory<byte> lookup)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            Check(SmallBodyValidation.IsSpkId(request.SpkId) &&
                request.RetrievedUtc.Offset == TimeSpan.Zero && request.PaddedStartUtc.Offset == TimeSpan.Zero &&
                request.PaddedStartUtc.Ticks % TimeSpan.TicksPerSecond == 0 &&
                SmallBodyInterpolator.IsSupportedStep(request.StepSeconds) &&
                request.KnotCount is >= 4 and <= SmallBodySnapshotJson.MaximumKnots);
            SmallBodyValidation.Observer(request.Observer);

            using var lookupDoc = Open(lookup);
            using var sbdbDoc = Open(sbdb);
            using var horizonsDoc = Open(horizons);
            var lookupRoot = lookupDoc.RootElement;
            var sbdbRoot = sbdbDoc.RootElement;
            var horizonsRoot = horizonsDoc.RootElement;
            var lookupVersion = ApiVersion(lookupRoot);
            var sbdbVersion = ApiVersion(sbdbRoot);
            var horizonsVersion = ApiVersion(horizonsRoot);
            var target = LookupRows(lookupRoot).Where(row => Text(row, "spkid") == request.SpkId).ToArray();
            Check(target.Length != 0, SmallBodyProviderFailure.SolutionMetadataMismatch);
            Check(target.Length == 1, SmallBodyProviderFailure.AmbiguousDesignation);

            Check(!sbdbRoot.TryGetProperty("list", out _), SmallBodyProviderFailure.AmbiguousDesignation);
            var obj = sbdbRoot.GetProperty("object");
            var orbit = sbdbRoot.GetProperty("orbit");
            var kind = Text(obj, "kind") switch
            {
                "an" or "au" => SmallBodyKind.Asteroid,
                "cn" or "cu" => SmallBodyKind.Comet,
                _ => throw new ProviderException(SmallBodyProviderFailure.MalformedResponse)
            };
            Check(Text(obj, "spkid") == request.SpkId, SmallBodyProviderFailure.SolutionMetadataMismatch);
            var table = ReadHorizons(Text(horizonsRoot, "result"), request, kind);
            var identity = BuildIdentity(obj, target[0], table.TargetName, kind, request.SpkId);
            VerifyTarget(table, identity);
            var solution = BuildSolution(sbdbRoot, orbit, table, kind);
            var retained = table.Samples.Where(static (_, index) => index % 2 == 0).ToImmutableArray();
            var minimum = retained.Min(static knot => knot.RangeAu);
            if (table.Samples.Min(static sample => sample.RangeAu) < SmallBodyInterpolator.MinimumSupportedRangeAu)
                return new(null, SmallBodyProviderFailure.CloseApproachUnsupported);
            if (!SmallBodyInterpolator.FitsStep(table.Samples, request.StepSeconds / 2, request.StepSeconds))
                return new(null, SmallBodyProviderFailure.MotionStepExceeded);

            var residual = SmallBodyInterpolator.VerifyHalfSteps(table.Samples, retained);
            if (!double.IsFinite(residual) || residual > SmallBodyInterpolator.MaximumResidualArcsec)
                return new(null, SmallBodyProviderFailure.InterpolationBoundExceeded, double.IsFinite(residual) ? residual : null);

            var series = new SmallBodyEphemerisSeries(identity, solution, "", request.RetrievedUtc, false, null,
                ParserVersion, NormalizerVersion, horizonsVersion, sbdbVersion, lookupVersion, SmallBodyValidation.Profile,
                SmallBodyValidation.Center, false, request.StepSeconds, retained[1].Utc, retained[^2].Utc, retained[0].Utc,
                retained[^1].Utc, minimum, SmallBodyInterpolationMethod.HalfStepSample, Math.Ceiling(residual * 1e6) / 1e6, true, retained);
            return new(SmallBodySnapshotJson.SealSeries(series), null, residual);
        }
        catch (ProviderException exception)
        {
            return new(null, exception.Failure);
        }
        catch (Exception exception) when (IsMalformed(exception))
        {
            return new(null, SmallBodyProviderFailure.MalformedResponse);
        }
    }

    private static SmallBodyIdentity BuildIdentity(JsonElement obj, JsonElement lookup, string targetName, SmallBodyKind kind, string spkId)
    {
        var designation = Text(obj, "des");
        var fragment = OptionalText(obj, "fragment") ?? OptionalText(lookup, "fragment");
        if (fragment is null && kind == SmallBodyKind.Comet)
        {
            var separator = designation.LastIndexOf('-');
            if (separator >= 0 && designation[(separator + 1)..] is { Length: > 0 and <= 2 } suffix &&
                suffix.All(static c => c is >= 'A' and <= 'Z'))
                fragment = suffix;
        }

        var aliases = Array(obj, "des_alt")
            .SelectMany(static alternate => alternate.EnumerateObject()
                .Where(static property => property.Name is "pri" or "des" or "rn" or "yl")
                .Select(static property => property.Value.GetString()))
            .Concat(Array(lookup, "alias").Select(static alias => alias.GetString()))
            .Append(OptionalText(lookup, "pdes"))
            .OfType<string>().Where(alias => alias != designation)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        var orbitClass = obj.TryGetProperty("orbit_class", out var classValue) && classValue.ValueKind != JsonValueKind.Null
            ? OptionalText(classValue, "code") : null;
        return new("jpl-spk", spkId, kind, designation, fragment,
            OptionalText(obj, "fullname") ?? targetName, OptionalText(obj, "shortname"),
            OptionalText(obj, "mpc_packed_designation"), aliases, orbitClass, Flag(obj, "neo"), Flag(obj, "pha"));
    }

    private static void VerifyTarget(HorizonsTable table, SmallBodyIdentity identity)
    {
        if (table.SpkId is not null)
        {
            Check(table.SpkId == identity.SpkId, SmallBodyProviderFailure.SolutionMetadataMismatch);
            return;
        }

        // The OBJ_DATA record number is distinct from the canonical SPK ID. In its absence use the
        // independently resolved designation in the target header, including any comet fragment.
        var target = table.TargetName;
        var designation = identity.PrimaryDesignation;
        Check(target == identity.FullName || target == designation ||
            target.StartsWith(designation + " ", StringComparison.Ordinal) ||
            target.StartsWith(designation + "/", StringComparison.Ordinal) ||
            target.EndsWith("(" + designation + ")", StringComparison.Ordinal),
            SmallBodyProviderFailure.SolutionMetadataMismatch);
    }

    private static SmallBodyOrbitSolution BuildSolution(JsonElement root, JsonElement orbit, HorizonsTable table, SmallBodyKind kind)
    {
        var authority = Text(orbit, "source").ToUpperInvariant();
        var orbitId = authority + "#" + Text(orbit, "orbit_id");
        var sourceDate = OptionalText(orbit, "soln_date");
        Check(authority == "JPL" && table.SolutionToken.StartsWith("JPL#", StringComparison.OrdinalIgnoreCase) &&
            table.SolutionToken.AsSpan(4).SequenceEqual(orbitId.AsSpan(4)) && table.NormalizedSolutionDate == sourceDate &&
            sourceDate is not null, SmallBodyProviderFailure.SolutionMetadataMismatch);

        var photometry = table.Photometry;
        var sbdbPhotometry = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in Array(root, "phys_par"))
        {
            var name = Text(parameter, "name");
            if (name == "PC")
                name = "PHCOF";
            if (name is "H" or "G" or "M1" or "K1" or "M2" or "K2" or "PHCOF")
            {
                Check(sbdbPhotometry.Add(name));
                photometry[name] = OptionalNumber(parameter, "value");
            }
        }
        var model = new SmallBodyMagnitudeModel(photometry.Count == 0 ? SmallBodyMagnitudeModelKind.Unknown :
            kind == SmallBodyKind.Asteroid ? SmallBodyMagnitudeModelKind.AsteroidHG : SmallBodyMagnitudeModelKind.CometM1K1M2K2,
            photometry.GetValueOrDefault("H"), photometry.GetValueOrDefault("G"), photometry.GetValueOrDefault("M1"),
            photometry.GetValueOrDefault("K1"), photometry.GetValueOrDefault("M2"), photometry.GetValueOrDefault("K2"),
            photometry.GetValueOrDefault("PHCOF"));
        var parameters = table.Parameters;
        var sbdbParameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in Array(orbit, "model_pars"))
        {
            var name = Text(parameter, "name");
            if (IsNonGravitational(name))
            {
                Check(sbdbParameters.Add(name));
                // SBDB supplies the units and orbit-fit precision for the matched solution.
                parameters[name] = new(Number(parameter.GetProperty("value")), Text(parameter, "units"));
            }
        }

        return new(authority, orbitId, table.RecordNumber, sourceDate, SmallBodyValidation.SolutionZone,
            SmallBodyValidation.ConvertSolutionDate(sourceDate), Number(orbit.GetProperty("epoch")),
            OptionalText(orbit, "first_obs"), OptionalText(orbit, "last_obs"), OptionalInteger(orbit, "data_arc"),
            OptionalInteger(orbit, "n_obs_used"), OptionalInteger(orbit, "condition_code"), OptionalNumber(orbit, "rms"),
            table.HasCovariance || orbit.TryGetProperty("covariance", out var covariance) && covariance.ValueKind == JsonValueKind.Object,
            model, parameters.Count == 0 ? null : new(parameters.GetValueOrDefault("A1"), parameters.GetValueOrDefault("A2"),
                parameters.GetValueOrDefault("A3"), parameters.GetValueOrDefault("DT"), parameters.GetValueOrDefault("S0")),
            OptionalUtc(orbit, "not_valid_before"), OptionalUtc(orbit, "not_valid_after"),
            table.PlanetaryEphemeris, table.SmallBodyPerturbers, table.EopFile, table.EopCoverage);
    }

    private static bool IsNonGravitational(string name) => name is "A1" or "A2" or "A3" or "DT" or "S0";

    private static JsonDocument Open(ReadOnlyMemory<byte> bytes)
    {
        Check(bytes.Length is > 0 and <= SmallBodySnapshotJson.MaximumDecodedWireBytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private static string ApiVersion(JsonElement root)
    {
        var value = Text(root.GetProperty("signature"), "version");
        Check(Version.TryParse(value, out var version) && version.Major == 1, SmallBodyProviderFailure.UnsupportedApiVersion);
        return value;
    }

    private static JsonElement[] LookupRows(JsonElement lookup)
    {
        var rows = Array(lookup, "result").ToArray();
        Check(OptionalInteger(lookup, "count") == rows.Length);
        return rows;
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.EnumerateArray() : default;

    private static string Text(JsonElement value, string name) =>
        value.GetProperty(name).GetString() ?? throw new ProviderException(SmallBodyProviderFailure.MalformedResponse);

    private static string? OptionalText(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) ? property.GetString() : null;

    private static int? OptionalInteger(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
            return null;
        return property.ValueKind == JsonValueKind.Number ? property.GetInt32() :
            int.Parse(property.GetString()!, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static double? OptionalNumber(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null
            ? property.ValueKind == JsonValueKind.String && property.GetString() == "n.a." ? null : Number(property)
            : null;

    private static bool? Flag(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
            return null;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when property.GetString() == "Y" => true,
            JsonValueKind.String when property.GetString() == "N" => false,
            _ => throw new ProviderException(SmallBodyProviderFailure.MalformedResponse)
        };
    }

    private static DateTimeOffset? OptionalUtc(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
            return null;
        if (property.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParseExact(property.GetString(), ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MMM-dd HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc))
            return utc;

        // SBDB's numeric validity values are explicitly UTC Julian dates.
        return DateTimeOffset.UnixEpoch.AddDays(Number(property) - 2440587.5);
    }

    private static double Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? Finite(value.GetDouble()) : Number(value.GetString()!);

    private static double Number(string value) => Finite(double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture));

    private static double Finite(double value)
    {
        Check(double.IsFinite(value));
        return value;
    }

    private static void Check(bool condition, SmallBodyProviderFailure failure = SmallBodyProviderFailure.MalformedResponse)
    {
        if (!condition)
            throw new ProviderException(failure);
    }

    private static bool IsMalformed(Exception exception) =>
        exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or OverflowException;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032", Justification = "Private parser control flow always carries a failure reason.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1064", Justification = "Caught at the public parser boundary and returned as a result.")]
    private sealed class ProviderException(SmallBodyProviderFailure failure) : Exception
    {
        public SmallBodyProviderFailure Failure { get; } = failure;
    }
}
