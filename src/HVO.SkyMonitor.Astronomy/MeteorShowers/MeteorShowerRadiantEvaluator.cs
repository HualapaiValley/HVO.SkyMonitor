namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

public enum MeteorShowerRadiantDriftBasis
{
    FixedPeakRadiantDriftUnavailable,
    LinearSolarLongitudeDrift
}

public enum MeteorShowerRadiantVisibility { RadiantBelowHorizon, RadiantAboveHorizon }

public sealed record MeteorShowerRadiantDirection(EquatorialPoint J2000, MeteorShowerRadiantDriftBasis DriftBasis);

public sealed record MeteorShowerHorizontalRadiant(
    MeteorShowerRadiantDirection Direction, EquatorialPoint MeanOfDate, AltAzPoint Geometric, double SolarLongitudeDeg)
{
    public MeteorShowerRadiantVisibility Visibility => Geometric.AltitudeDegrees > 0
        ? MeteorShowerRadiantVisibility.RadiantAboveHorizon
        : MeteorShowerRadiantVisibility.RadiantBelowHorizon;
}

public static class MeteorShowerRadiantEvaluator
{
    public static MeteorShowerHorizontalRadiant Evaluate(
        MeteorShowerRecord shower, DateTimeOffset utc, ObserverLocation observer)
    {
        observer.Validate();
        var longitude = MeteorShowerSolarLongitudeEvaluator.LongitudeAt(utc);
        var direction = DirectionAtLongitude(shower, longitude);
        var ofDate = EquatorialPrecession.PrecessJ2000(direction.J2000, utc);
        var horizontal = CoordinateTransforms.EquatorialToHorizontal(ofDate, utc, observer.LatitudeDegrees, observer.LongitudeDegrees);
        return new(direction, ofDate, horizontal, longitude);
    }

    public static MeteorShowerRadiantDirection DirectionAtLongitude(MeteorShowerRecord shower, double solarLongitudeDeg)
    {
        ArgumentNullException.ThrowIfNull(shower);
        var reference = shower.ReferenceRadiant;
        var active = MeteorShowerSolarLongitudeEvaluator.IsActive(shower.NominalActivity, solarLongitudeDeg);
        if (active != true || shower.RadiantDrift is not { } drift)
        {
            return new(new EquatorialPoint(reference.RaDeg / 15.0, reference.DecDeg),
                MeteorShowerRadiantDriftBasis.FixedPeakRadiantDriftUnavailable);
        }

        var delta = MeteorShowerSolarLongitudeEvaluator.SignedDelta(solarLongitudeDeg, reference.ReferenceSolarLongitudeDeg);
        var raShift = delta * drift.DRaDegPerSolarLonDeg;
        if (double.IsInfinity(raShift))
        {
            // Reduce an extreme but finite coefficient by the right-ascension period before multiplying.
            var period = 360 / Math.Abs(delta);
            raShift = delta * (drift.DRaDegPerSolarLonDeg % period);
        }
        var ra = MeteorShowerSolarLongitudeEvaluator.WrapDegrees(reference.RaDeg + raShift);
        var dec = Math.Clamp(reference.DecDeg + delta * drift.DDecDegPerSolarLonDeg, -90, 90);
        return new(new EquatorialPoint(ra / 15.0, dec), MeteorShowerRadiantDriftBasis.LinearSolarLongitudeDrift);
    }
}
