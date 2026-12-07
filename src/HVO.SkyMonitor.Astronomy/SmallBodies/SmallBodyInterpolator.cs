using System.Collections.Immutable;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public static class SmallBodyInterpolator
{
    public const double MaximumResidualArcsec = 1;
    public const double MinimumSupportedRangeAu = 0.002;
    private const double MaximumAngularStepDegrees = 2.5;
    private const double RadiansPerDegree = Math.PI / 180;
    private static readonly int[] Steps = [3600, 900, 300, 120, 60];

    public static int? SelectStepSeconds(double minimumRangeAu, double maximumApparentDegreesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumApparentDegreesPerSecond);
        if (!double.IsFinite(minimumRangeAu) || !double.IsFinite(maximumApparentDegreesPerSecond))
            throw new ArgumentOutOfRangeException(nameof(minimumRangeAu), "Range and angular speed must be finite.");

        var ceiling = minimumRangeAu switch
        {
            >= 0.2 => 3600,
            >= 0.01 => 900,
            >= MinimumSupportedRangeAu => 300,
            _ => 0
        };
        foreach (var step in Steps)
        {
            if (step <= ceiling && maximumApparentDegreesPerSecond * step <= MaximumAngularStepDegrees)
                return step;
        }
        return null;
    }

    internal static bool IsSupportedStep(int stepSeconds) => Steps.Contains(stepSeconds);

    internal static bool FitsStep(ImmutableArray<SmallBodyEphemerisKnot> samples, int sampleSpacing, int stepSeconds)
    {
        var minimumRange = samples.Min(static sample => sample.RangeAu);
        var maximumMotion = 0d;
        for (var i = 1; i < samples.Length; i++)
        {
            var angle = AngleRadians(ApparentVector(samples[i - 1]), ApparentVector(samples[i]));
            maximumMotion = Math.Max(maximumMotion, angle / RadiansPerDegree);
        }
        return SelectStepSeconds(minimumRange, maximumMotion / sampleSpacing) >= stepSeconds;
    }

    // This consumes the provider's full half-step grid. Odd rows are never part of a cubic stencil.
    internal static double VerifyHalfSteps(ImmutableArray<SmallBodyEphemerisKnot> samples,
        ImmutableArray<SmallBodyEphemerisKnot> retained)
    {
        var maximum = 0d;
        var midpoint = Weights.At(0.5);
        for (var k = 1; k <= retained.Length - 3; k++)
        {
            var reference = samples[2 * k + 1];
            var astrometric = DirectionAt(retained, k, midpoint, AstrometricVector);
            var apparent = DirectionAt(retained, k, midpoint, ApparentVector);
            var residual = Math.Max(AngleRadians(AstrometricVector(reference), astrometric),
                AngleRadians(ApparentVector(reference), apparent));
            maximum = Math.Max(maximum, residual);
        }
        return maximum / RadiansPerDegree * 3600;
    }

    internal static int Interval(SmallBodyEphemerisSeries series, DateTimeOffset utc)
    {
        var index = (int)((utc - series.PaddedStartUtc).Ticks / (TimeSpan.TicksPerSecond * series.StepSeconds));
        return Math.Min(index, series.Knots.Length - 3);
    }

    internal static SmallBodyEphemerisKnot Evaluate(SmallBodyEphemerisSeries series, DateTimeOffset utc, int k)
    {
        var knots = series.Knots;
        var a = knots[k - 1];
        var b = knots[k];
        var c = knots[k + 1];
        var d = knots[k + 2];
        var fraction = (utc - b.Utc).TotalSeconds / series.StepSeconds;
        var w = Weights.At(fraction);
        var astrometric = DirectionAt(knots, k, w, AstrometricVector);
        var apparent = DirectionAt(knots, k, w, ApparentVector);
        return new(utc, RightAscension(astrometric), Declination(astrometric), RightAscension(apparent), Declination(apparent),
            w.Apply(a.PredictedTotalMagnitude, b.PredictedTotalMagnitude, c.PredictedTotalMagnitude, d.PredictedTotalMagnitude),
            w.Apply(a.PredictedNuclearOrSurface, b.PredictedNuclearOrSurface, c.PredictedNuclearOrSurface, d.PredictedNuclearOrSurface),
            w.Apply(a.RangeAu, b.RangeAu, c.RangeAu, d.RangeAu),
            w.Apply(a.RangeRateKmPerSec, b.RangeRateKmPerSec, c.RangeRateKmPerSec, d.RangeRateKmPerSec),
            Math.Clamp(w.Apply(a.SolarElongationDeg, b.SolarElongationDeg, c.SolarElongationDeg, d.SolarElongationDeg), 0, 180),
            b.SolarElongationSide == c.SolarElongationSide ? b.SolarElongationSide : SmallBodyElongationSide.Unknown,
            Math.Clamp(w.Apply(a.PhaseAngleDeg, b.PhaseAngleDeg, c.PhaseAngleDeg, d.PhaseAngleDeg), 0, 180),
            Envelope(b.Ra3SigmaArcsec, c.Ra3SigmaArcsec), Envelope(b.Dec3SigmaArcsec, c.Dec3SigmaArcsec));
    }

    private static double? Envelope(double? start, double? end) =>
        start.HasValue && end.HasValue ? Math.Max(start.Value, end.Value) : null;

    private static double RightAscension(OrbitalVector3 v) => NormalizeDegrees(Math.Atan2(v.Y, v.X) / RadiansPerDegree);
    private static double Declination(OrbitalVector3 v) => Math.Atan2(v.Z, double.Hypot(v.X, v.Y)) / RadiansPerDegree;

    internal static double NormalizeDegrees(double degrees) => (degrees + 360) % 360;

    private static OrbitalVector3 DirectionAt(ImmutableArray<SmallBodyEphemerisKnot> knots, int k, Weights w,
        Func<SmallBodyEphemerisKnot, OrbitalVector3> toVector)
    {
        var a = toVector(knots[k - 1]);
        var b = toVector(knots[k]);
        var c = toVector(knots[k + 1]);
        var d = toVector(knots[k + 2]);
        var x = w.Apply(a.X, b.X, c.X, d.X);
        var y = w.Apply(a.Y, b.Y, c.Y, d.Y);
        var z = w.Apply(a.Z, b.Z, c.Z, d.Z);
        var length = Math.Sqrt(x * x + y * y + z * z);
        return new(x / length, y / length, z / length);
    }

    private static OrbitalVector3 AstrometricVector(SmallBodyEphemerisKnot knot) => Vector(knot.AstrometricRaDeg, knot.AstrometricDecDeg);
    private static OrbitalVector3 ApparentVector(SmallBodyEphemerisKnot knot) => Vector(knot.ApparentRaDeg, knot.ApparentDecDeg);

    internal static OrbitalVector3 Vector(double ra, double dec)
    {
        var (sinRa, cosRa) = Math.SinCos(ra * RadiansPerDegree);
        var (sinDec, cosDec) = Math.SinCos(dec * RadiansPerDegree);
        return new(cosDec * cosRa, cosDec * sinRa, sinDec);
    }

    private static double AngleRadians(OrbitalVector3 a, OrbitalVector3 b)
    {
        var x = a.Y * b.Z - a.Z * b.Y;
        var y = a.Z * b.X - a.X * b.Z;
        var z = a.X * b.Y - a.Y * b.X;
        return Math.Atan2(Math.Sqrt(x * x + y * y + z * z), a.X * b.X + a.Y * b.Y + a.Z * b.Z);
    }

    private readonly record struct Weights(double A, double B, double C, double D)
    {
        internal static Weights At(double u) => new(-u * (u - 1) * (u - 2) / 6, (u + 1) * (u - 1) * (u - 2) / 2,
            -(u + 1) * u * (u - 2) / 2, (u + 1) * u * (u - 1) / 6);
        internal double Apply(double a, double b, double c, double d) => A * a + B * b + C * c + D * d;
        internal double? Apply(double? a, double? b, double? c, double? d)
        {
            if (!a.HasValue || !b.HasValue || !c.HasValue || !d.HasValue)
                return null;
            var value = Apply(a.Value, b.Value, c.Value, d.Value);
            return double.IsFinite(value) ? value : null;
        }
    }
}
