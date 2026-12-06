using CosineKitty;

namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

public static class MeteorShowerSolarLongitudeEvaluator
{
    public const string Model = "astronomy-engine-2.1.19-solar-lon-j2000-v1";

    /// <summary>Geometric geocentric solar longitude in the mean J2000 ecliptic.</summary>
    public static double LongitudeAt(DateTimeOffset utc)
    {
        var sun = CosineKitty.Astronomy.GeoVector(Body.Sun, new AstroTime(utc.UtcDateTime), Aberration.None);
        const double meanObliquityRadians = 23.439291111 * Math.PI / 180;
        var (sinObliquity, cosObliquity) = Math.SinCos(meanObliquityRadians);
        var eclipticY = sun.y * cosObliquity + sun.z * sinObliquity;
        return WrapDegrees(Math.Atan2(eclipticY, sun.x) * 180 / Math.PI);
    }

    /// <summary>Tests the supplied circular interval with both endpoints included. Missing bounds give an unknown result.</summary>
    public static bool? IsActive(MeteorShowerNominalActivity? nominal, double longitudeDeg)
    {
        if (!IsLongitude(longitudeDeg))
        {
            throw new ArgumentOutOfRangeException(nameof(longitudeDeg));
        }
        if (nominal?.ActiveStartSolarLonDeg is not { } start || nominal.ActiveEndSolarLonDeg is not { } end)
        {
            return null;
        }
        return start <= end
            ? longitudeDeg >= start && longitudeDeg <= end
            : longitudeDeg >= start || longitudeDeg <= end;
    }

    /// <summary>Finds the earliest nominal solar-longitude crossing that rounds up to a whole UTC second in the given civil year.</summary>
    internal static DateTimeOffset? FindNominalPeakUtc(MeteorShowerRecord shower, int utcYear)
    {
        if (shower.NominalActivity?.PeakSolarLonDeg is not { } peak)
        {
            return null;
        }

        var lower = new DateTimeOffset(utcYear, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var last = new DateTimeOffset(utcYear, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds();
        var lowerDelta = SignedDelta(LongitudeAt(DateTimeOffset.FromUnixTimeSeconds(lower)), peak);
        // A crossing in the preceding fractional second also rounds up to this year's first second.
        if (lowerDelta == 0 || (lowerDelta > 0 && utcYear > 1 &&
            SignedDelta(LongitudeAt(DateTimeOffset.FromUnixTimeSeconds(lower - 1)), peak) < 0))
        {
            return DateTimeOffset.FromUnixTimeSeconds(lower);
        }

        // Within each 30-day bracket the Sun advances well under 180 degrees.
        // Only a negative-to-positive crossing can be the target, rather than the opposite longitude.
        const long bracketSeconds = 30 * 24 * 60 * 60;
        while (lower < last)
        {
            var upper = Math.Min(lower + bracketSeconds, last);
            var upperDelta = SignedDelta(LongitudeAt(DateTimeOffset.FromUnixTimeSeconds(upper)), peak);
            if (lowerDelta < 0 && upperDelta >= 0)
            {
                return BisectCrossing(lower, upper, peak);
            }
            lower = upper;
            lowerDelta = upperDelta;
        }
        return null;
    }

    private static DateTimeOffset BisectCrossing(long lower, long upper, double peak)
    {
        while (upper - lower > 1)
        {
            var midpoint = lower + (upper - lower) / 2;
            if (SignedDelta(LongitudeAt(DateTimeOffset.FromUnixTimeSeconds(midpoint)), peak) < 0)
            {
                lower = midpoint;
            }
            else
            {
                upper = midpoint;
            }
        }
        return DateTimeOffset.FromUnixTimeSeconds(upper);
    }

    internal static double SignedDelta(double longitude, double reference)
    {
        var delta = longitude - reference;
        return delta switch
        {
            >= 180 => delta - 360,
            < -180 => delta + 360,
            _ => delta
        };
    }

    internal static double WrapDegrees(double degrees)
    {
        var wrapped = degrees % 360;
        if (wrapped < 0)
        {
            wrapped += 360;
        }
        return wrapped == 360 ? 0 : wrapped;
    }

    private static bool IsLongitude(double degrees) => degrees is >= 0 and < 360;
}
