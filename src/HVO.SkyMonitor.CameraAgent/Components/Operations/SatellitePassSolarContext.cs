using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

internal static class SatellitePassSolarContext
{
    internal static SolarAltitudeClassification? At(IPlanetEphemeris? ephemeris, ObserverLocation observer, DateTimeOffset utc)
    {
        if (ephemeris is null) return null;
        try
        {
            var solar = SolarAltitudeClassifier.Classify(ephemeris, utc, observer.LatitudeDegrees, observer.LongitudeDegrees, 0, -18);
            return double.IsFinite(solar.AltitudeDegrees) ? solar : null;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or InvalidOperationException or ArithmeticException)
        {
            return null;
        }
    }

    internal static string Format(SolarAltitudeClassification? context) => context is { } solar
        ? FormattableString.Invariant($"Sun geometric altitude {solar.AltitudeDegrees:0.###}°; sky context {solar.Regime}.")
        : "Sun geometric altitude Unknown; sky context Unknown.";
}
