using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public static partial class SmallBodyProviderParser
{
    private const string WireTimeFormat = "yyyy-MMM-dd HH:mm:ss";
    private const long GridToleranceTicks = TimeSpan.TicksPerMillisecond / 2;
    private static readonly string[] WireTimeFormats = [WireTimeFormat, WireTimeFormat + ".FFFFFFF"];

    private static HorizonsTable ReadHorizons(string text, SmallBodyProviderRequest request, SmallBodyKind kind)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries);
        var start = System.Array.IndexOf(lines, "$$SOE");
        var end = System.Array.IndexOf(lines, "$$EOE");
        Check(start > 0 && end > start && System.Array.LastIndexOf(lines, "$$SOE") == start &&
            System.Array.LastIndexOf(lines, "$$EOE") == end);
        Check(end - start - 1 == request.HalfStepIntervals + 1, SmallBodyProviderFailure.InterpolationBoundExceeded);

        var header = lines[..start];
        var target = TargetToken().Match(RequiredHeader(header, "Target body name"));
        Check(target.Success);
        var targetName = target.Groups[1].Value.Trim();
        var solutionToken = target.Groups[2].Value;
        var record = OptionalHeader(header, "Rec #");
        var inlineDate = InlineSolutionDate().Match(record ?? "");
        var separateDate = OptionalHeader(header, "Soln.date");
        Check(!inlineDate.Success || separateDate is null);
        var sourceDate = inlineDate.Success ? inlineDate.Groups[1].Value : separateDate;
        var normalizedDate = sourceDate is null ? null : DateTime.ParseExact(sourceDate,
            "yyyy-MMM-dd_HH:mm:ss", CultureInfo.InvariantCulture).ToString(SmallBodyValidation.SolutionDateFormat, CultureInfo.InvariantCulture);
        var recordNumber = record?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var centerSite = RequiredHeader(header, "Center-site name");
        var center = TargetToken().Match(OptionalHeader(header, "Center body name") ?? "");
        Check(centerSite.EndsWith("(coord@399)", StringComparison.Ordinal) ||
            centerSite == "(user defined site below)" && center.Success &&
            center.Groups[1].Value.TrimEnd().EndsWith("(399)", StringComparison.Ordinal), SmallBodyProviderFailure.ObserverMismatch);
        var refraction = OptionalHeader(header, "Atmos refraction");
        Check(refraction is null or "NO (AIRLESS)");
        var coordinates = RequiredHeader(header, "Center geodetic").Split('{')[0].Split(',', StringSplitOptions.TrimEntries);
        Check(coordinates.Length == 3);
        var observer = request.Observer;
        var longitude = Number(coordinates[0]);
        // Horizons can echo a nonnegative east longitude and prints a finite-resolution geodetic header.
        Check(Math.Abs(Math.IEEERemainder(longitude - observer.LongitudeDegrees, 360)) <= PrintTolerance(coordinates[0]) &&
            Math.Abs(Number(coordinates[1]) - observer.LatitudeDegrees) <= PrintTolerance(coordinates[1]) &&
            Math.Abs(Number(coordinates[2]) - observer.ElevationMeters / 1000) <= PrintTolerance(coordinates[2]),
            SmallBodyProviderFailure.ObserverMismatch);

        var layout = Csv(header.Last(line => line.Length > 0 && line[0] != '*'));
        Check(layout[0] is "Date__(UT)__HR:MN:SC" or "Date__(UT)__HR:MN:SC.fff" or "Date__(UT)__HR:MN:SC.sss");
        string[] columns =
        [
            "R.A.___(ICRF)", "DEC____(ICRF)", "R.A.__(a-app)", "DEC___(a-app)",
            kind == SmallBodyKind.Asteroid ? "APmag" : "T-mag", kind == SmallBodyKind.Asteroid ? "S-brt" : "N-mag",
            "delta", "deldot", "S-O-T", "/r", "S-T-O", "RA_3sigma", "DEC_3sigma"
        ];
        var index = columns.Select(column => System.Array.IndexOf(layout, column)).ToArray();
        Check(index.All(i => i >= 0 && System.Array.LastIndexOf(layout, layout[i]) == i));

        var knots = ImmutableArray.CreateBuilder<SmallBodyEphemerisKnot>(end - start - 1);
        for (var i = start + 1; i < end; i++)
        {
            var cells = Csv(lines[i]);
            Check(cells.Length == layout.Length);
            var stamp = cells[0];
            if (stamp.StartsWith("A.D. ", StringComparison.Ordinal))
                stamp = stamp[5..];
            Check(DateTimeOffset.TryParseExact(stamp, WireTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var utc));
            var expected = request.PaddedStartUtc.AddSeconds((i - start - 1) * (request.StepSeconds / 2));
            Check(Math.Abs((utc - expected).Ticks) < GridToleranceTicks);
            var knot = new SmallBodyEphemerisKnot(expected, Number(cells[index[0]]), Number(cells[index[1]]),
                Number(cells[index[2]]), Number(cells[index[3]]), NullableCell(cells[index[4]]), NullableCell(cells[index[5]]),
                Number(cells[index[6]]), Number(cells[index[7]]), Number(cells[index[8]]), Elongation(cells[index[9]]),
                Number(cells[index[10]]), NullableCell(cells[index[11]]), NullableCell(cells[index[12]]));
            SmallBodyValidation.Knot(knot);
            knots.Add(knot);
        }

        var eopCoverage = OptionalHeader(header, "EOP coverage");
        var (photometry, parameters) = ReadModelMetadata(header);
        var ephemeris = OptionalHeader(header, "Planetary ephemeris") ?? Source(center);
        Check(ephemeris is not null);
        var perturbers = OptionalHeader(header, "Small-body perturbers") ??
            Source(TargetToken().Match(OptionalHeader(header, "Small-body perts") ?? ""));
        return new(targetName, OptionalHeader(header, "SPK-ID"), solutionToken, normalizedDate, recordNumber,
            record?.Contains("(+COV)", StringComparison.Ordinal) == true, ephemeris!,
            perturbers, OptionalHeader(header, "EOP file"),
            eopCoverage is null ? null : ReadEopCoverage(eopCoverage), photometry, parameters, knots.MoveToImmutable());
    }

    private static (Dictionary<string, double?> Photometry, Dictionary<string, SmallBodyModelParameter> Parameters)
        ReadModelMetadata(string[] header)
    {
        var photometry = new Dictionary<string, double?>(StringComparer.Ordinal);
        var parameters = new Dictionary<string, SmallBodyModelParameter>(StringComparer.Ordinal);
        foreach (var line in header)
        {
            var matches = ModelToken().Matches(line);
            if (matches.Count == 0 || matches[0].Index != 0)
                continue;
            foreach (Match match in matches)
            {
                var name = match.Groups[1].Value.ToUpperInvariant();
                if (name == "AMRAT")
                    continue;
                var value = NullableCell(match.Groups[2].Value);
                if (!IsNonGravitational(name))
                {
                    Check(photometry.TryAdd(name, value) || photometry[name] == value);
                    continue;
                }
                var unit = match.Groups[3];
                var unitText = unit.Success ? unit.Value : name switch
                {
                    "A1" or "A2" or "A3" => "au/d^2",
                    "DT" => "d",
                    _ => null
                };
                if (value.HasValue && unitText is not null)
                {
                    var parameter = new SmallBodyModelParameter(value.Value, unitText);
                    Check(parameters.TryAdd(name, parameter) || parameters[name] == parameter);
                }
            }
        }
        return (photometry, parameters);
    }

    private static SmallBodyEopCoverage ReadEopCoverage(string text)
    {
        var match = CoverageToken().Match(text);
        Check(match.Success);
        return new(Date(match.Groups[1]), Date(match.Groups[2]), Date(match.Groups[3]));

        static DateOnly? Date(Group group) => group.Success
            ? DateOnly.ParseExact(group.Value, "yyyy-MMM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? Source(Match match) => match.Success ? match.Groups[2].Value : null;

    private static string[] Csv(string line) => line.Split(',', StringSplitOptions.TrimEntries);

    private static string RequiredHeader(string[] lines, string name) =>
        OptionalHeader(lines, name) ?? throw new ProviderException(SmallBodyProviderFailure.MalformedResponse);

    private static string? OptionalHeader(string[] lines, string name)
    {
        string? value = null;
        foreach (var line in lines)
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator < 0 || !line.AsSpan(0, separator).TrimEnd().SequenceEqual(name))
                continue;
            Check(value is null);
            value = line[(separator + 1)..].Trim();
            Check(value.Length != 0);
        }
        return value;
    }

    private static double PrintTolerance(string number)
    {
        // Integer echoes are exact. Decimal echoes may round by half their last displayed place.
        var dot = number.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? 1e-12 : Math.Min(5e-5, 0.5 * Math.Pow(10, dot + 1 - number.Length)) + 1e-12;
    }

    private static double? NullableCell(string cell) => cell == "n.a." ? null : Number(cell);
    private static SmallBodyElongationSide Elongation(string cell) => cell switch
    {
        "/L" => SmallBodyElongationSide.Leading,
        "/T" => SmallBodyElongationSide.Trailing,
        "" or "n.a." => SmallBodyElongationSide.Unknown,
        _ => throw new ProviderException(SmallBodyProviderFailure.MalformedResponse)
    };

    [GeneratedRegex(@"\A(.+?)\s*\{source:\s*([^}]+?)\s*\}\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TargetToken();

    [GeneratedRegex(@"(?:\A|\s)Soln\.date:\s*(\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineSolutionDate();

    [GeneratedRegex(@"\ADATA-BASED\s+(\S+)\s+TO\s+(\S+?)\.?(?:\s+PREDICTS\s*->\s*(\S+?))?\.?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CoverageToken();

    [GeneratedRegex(@"(?:\A|(?<=\s))(H|G|M1|K1|M2|K2|PHCOF|A[123]|DT|S0|AMRAT)\s*=\s*(n\.a\.|[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:e[+-]?[0-9]+)?)(?:\s*\[([^\]]+)\])?(?=\s|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ModelToken();

    private sealed record HorizonsTable(string TargetName, string? SpkId, string SolutionToken, string? NormalizedSolutionDate,
        string? RecordNumber, bool HasCovariance, string PlanetaryEphemeris, string? SmallBodyPerturbers, string? EopFile,
        SmallBodyEopCoverage? EopCoverage, Dictionary<string, double?> Photometry, Dictionary<string, SmallBodyModelParameter> Parameters,
        ImmutableArray<SmallBodyEphemerisKnot> Samples);
}
