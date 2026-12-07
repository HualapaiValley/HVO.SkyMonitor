using CosineKitty;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

public static class SmallBodyPositionEvaluator
{
    private const double RadiansPerDegree = Math.PI / 180;
    private const double RadiansPerArcsecond = RadiansPerDegree / 3600;
    private const double EraTurnsPerUt1Day = 1.00273781191135448;

    public static SmallBodyEvaluationResult Evaluate(SmallBodySnapshot snapshot, SmallBodyPositionRequest request) =>
        EvaluateCore(snapshot, request, null);

    /// <summary>Recomputes using the exact retained snapshot and non-degraded time-data identities.</summary>
    public static SmallBodyEvaluationResult RecomputeExact(SmallBodySnapshot snapshot, SmallBodyPositionRequest request,
        SmallBodyPositionProvenance pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        return EvaluateCore(snapshot, request, pin);
    }

    private static SmallBodyEvaluationResult EvaluateCore(SmallBodySnapshot snapshot, SmallBodyPositionRequest request,
        SmallBodyPositionProvenance? pin)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Utc.Offset != TimeSpan.Zero || request.ObservedAtUtc.Offset != TimeSpan.Zero ||
            request.MaximumFreshAge < TimeSpan.Zero || !Enum.IsDefined(request.Use))
            throw new ArgumentException("An evaluation requires UTC, a nonnegative freshness age and a known prediction use.", nameof(request));

        var manifest = snapshot.Manifest;
        if (request.Observer != manifest.ObserverBinding)
            return Unavailable(SmallBodyEvaluationUnavailableReason.ObserverMismatch);
        var series = snapshot.Payload.Series.FirstOrDefault(series => series.Identity.SpkId == request.SpkId);
        if (series is null)
            return Unavailable(SmallBodyEvaluationUnavailableReason.UnknownIdentity);
        if (pin is not null && (pin.ManifestSha256 != manifest.ManifestSha256 || pin.RecordSha256 != series.RecordSha256 ||
            pin.ObserverBindingSha256 != manifest.ObserverBinding.ObserverBindingSha256))
            return Unavailable(SmallBodyEvaluationUnavailableReason.SnapshotMismatch);

        var utc = request.Utc;
        if (request.ObservedAtUtc > series.ValidUntilUtc)
            return Unavailable(SmallBodyEvaluationUnavailableReason.Expired);
        if (utc < series.ValidFromUtc || utc > series.ValidUntilUtc)
            return Unavailable(SmallBodyEvaluationUnavailableReason.OutOfRange);
        if (utc < series.Solution.NotValidBeforeUtc || utc > series.Solution.NotValidAfterUtc)
            return Unavailable(SmallBodyEvaluationUnavailableReason.OutsideSourceValidity);
        if (!series.InterpolationBoundVerified)
            return Unavailable(SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded);

        var bundle = request.TimeBundle;
        if (bundle is null || !OrbitalContract.Text(bundle.Id, 128) || bundle.Data is null)
            return Unavailable(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
        var data = bundle.Data;
        if (pin is not null && (pin.EarthOrientationSha256 is null || pin.EarthOrientationSha256 != data.EarthOrientationSha256 ||
            pin.LeapSecondsSha256 != data.LeapSecondsSha256 || pin.TimeDataBundleId != bundle.Id))
            return Unavailable(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);

        var observer = manifest.ObserverBinding.ToObserverLocation();
        var image = request.ImageProjection;
        var measured = request.Use == SmallBodyPredictionUse.MeasuredAssociation || image?.IsMeasured == true;
        var allowFallback = !measured && pin is null;
        var k = SmallBodyInterpolator.Interval(series, utc);
        OrbitalTimePoint time;
        try
        {
            // All four stencil knots must live on the same supported UTC grid.
            data.ValidatePropagationInterval(utc, new(series.Knots[k - 1].Utc, series.Knots[k + 2].Utc));
            if (measured && image?.IsMeasured == true)
                image.ValidateExposureTime(data);
            time = ResolveTime(data, utc, allowFallback);
        }
        catch (ArgumentException exception) when (exception.Message == "unsupported-leap-crossing")
        {
            return Unavailable(SmallBodyEvaluationUnavailableReason.UnsupportedLeapCrossing);
        }
        catch (ArgumentException)
        {
            return Unavailable(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
        }

        var degraded = time.Status == OrbitalEarthOrientationStatus.ApproximateZero;
        if ((degraded && !allowFallback) || (pin is not null && pin.EarthOrientationStatus != time.Status))
            return Unavailable(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable);
        if (measured && image?.MatchesFrame(observer, utc) != true)
            return Unavailable(SmallBodyEvaluationUnavailableReason.MeasuredGeometryUnavailable);

        var ephemeris = SmallBodyInterpolator.Evaluate(series, utc, k);
        if (!double.IsFinite(ephemeris.RangeAu) || ephemeris.RangeAu <= 0 || !double.IsFinite(ephemeris.RangeRateKmPerSec) ||
            !double.IsFinite(ephemeris.ApparentRaDeg) || !double.IsFinite(ephemeris.AstrometricRaDeg))
            return Unavailable(SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded);

        var geometric = Horizontal(ephemeris.ApparentRaDeg, ephemeris.ApparentDecDeg, observer, time);
        var reason = request.Horizon is { } horizon && horizon.Observer != observer
            ? SmallBodyLabelReason.UnknownTerrain : SmallBodyImageProjection.GeometricReason(geometric, request.Horizon);
        var refracted = Refract(geometric, request.DisplayRefraction);
        PixelPoint? pixel = null;
        if (image is not null && reason is null)
            (pixel, reason) = image.Project(geometric, refracted, null);

        var uncertainty = Uncertainty(ephemeris, series.Solution.ConditionCode, observer, time, image, pixel, request.DisplayRefraction);
        var freshness = request.ObservedAtUtc - series.SeriesRetrievedUtc > request.MaximumFreshAge
            ? SmallBodyFreshness.Stale : SmallBodyFreshness.Fresh;
        var label = Label(freshness, uncertainty.UncertaintyStatus, degraded, reason);
        return new(new(series.Identity, ephemeris, geometric, refracted, pixel,
            new(manifest.ManifestSha256, series.RecordSha256, manifest.ObserverBinding.ObserverBindingSha256,
                degraded ? null : data.EarthOrientationSha256, data.LeapSecondsSha256, bundle.Id, time.Status),
            uncertainty, new(ephemeris.PredictedTotalMagnitude, ephemeris.PredictedNuclearOrSurface, series.Solution.MagnitudeModel),
            freshness, label.Disposition, label.Reason), null);
    }

    private static OrbitalTimePoint ResolveTime(OrbitalTimeData data, DateTimeOffset utc, bool allowFallback)
    {
        try
        {
            return data.Evaluate(utc);
        }
        catch (ArgumentException exception) when (allowFallback &&
            exception.Message is "eop-outside-coverage" or "eop-missing-daily-bracket")
        {
            var utcDate = OrbitalJulianDate.FromUtc(utc);
            return new(utcDate, utcDate, 0, 0, 0, data.TaiMinusUtcAt(utc), OrbitalEarthOrientationStatus.ApproximateZero);
        }
    }

    internal static AltAzPoint Horizontal(double ra, double dec, ObserverLocation observer, OrbitalTimePoint time)
    {
        // Evaluate the equinox terms at pinned TT and replace Astronomy Engine's inferred Earth
        // rotation angle with the one for pinned UT1. ERA is linear in UT1.
        var tt = (time.Utc.Day - 2451545) + time.Utc.Fraction + (time.TaiMinusUtcSeconds + 32.184) / 86400;
        var ut1 = (time.Ut1.Day - 2451545) + time.Ut1.Fraction;
        var astroTime = AstroTime.FromTerrestrialTime(tt);
        var gast = CosineKitty.Astronomy.SiderealTime(astroTime) * 15 + (ut1 - astroTime.ut) * EraTurnsPerUt1Day * 360;

        var terrestrial = SmallBodyInterpolator.Vector(ra - gast, dec);
        var (sx, cx) = Math.SinCos(time.PolarMotionXArcseconds * RadiansPerArcsecond);
        var (sy, cy) = Math.SinCos(time.PolarMotionYArcseconds * RadiansPerArcsecond);
        var x = cx * terrestrial.X + sx * terrestrial.Z;
        var z = -sx * terrestrial.X + cx * terrestrial.Z;
        var y = cy * terrestrial.Y - sy * z;
        z = sy * terrestrial.Y + cy * z;

        var (sinLongitude, cosLongitude) = Math.SinCos(observer.LongitudeDegrees * RadiansPerDegree);
        var (sinLatitude, cosLatitude) = Math.SinCos(observer.LatitudeDegrees * RadiansPerDegree);
        var alongMeridian = cosLongitude * x + sinLongitude * y;
        var east = -sinLongitude * x + cosLongitude * y;
        var north = cosLatitude * z - sinLatitude * alongMeridian;
        var up = sinLatitude * z + cosLatitude * alongMeridian;
        return new(Math.Atan2(up, double.Hypot(east, north)) / RadiansPerDegree,
            SmallBodyInterpolator.NormalizeDegrees(Math.Atan2(east, north) / RadiansPerDegree));
    }

    private static AltAzPoint? Refract(AltAzPoint geometric, RefractionOptions? options) =>
        options is { Enabled: true } refraction
            ? geometric with { AltitudeDegrees = AtmosphericRefraction.Apply(geometric.AltitudeDegrees, refraction) }
            : null;

    private static SmallBodyUncertainty Uncertainty(SmallBodyEphemerisKnot ephemeris, int? condition,
        ObserverLocation observer, OrbitalTimePoint time, SmallBodyImageProjection? image, PixelPoint? pixel, RefractionOptions? refraction)
    {
        var ra = ephemeris.Ra3SigmaArcsec;
        var dec = ephemeris.Dec3SigmaArcsec;
        if (ra is > 1800 || dec is > 1800 ||
            (pixel is { } center && ExceedsImageUncertainty(ephemeris, observer, time, image!, center, refraction)))
            return new(ra, dec, condition, SmallBodyUncertaintyStatus.LargeUncertainty);
        return new(ra, dec, condition, ra is null || dec is null
            ? SmallBodyUncertaintyStatus.Unavailable : SmallBodyUncertaintyStatus.Formal3SigmaAvailable);
    }

    private static bool ExceedsImageUncertainty(SmallBodyEphemerisKnot ephemeris, ObserverLocation observer,
        OrbitalTimePoint time, SmallBodyImageProjection image, PixelPoint center, RefractionOptions? refraction)
    {
        var (sinRa, cosRa) = Math.SinCos(ephemeris.ApparentRaDeg * RadiansPerDegree);
        var (sinDec, cosDec) = Math.SinCos(ephemeris.ApparentDecDeg * RadiansPerDegree);
        var direction = new OrbitalVector3(cosDec * cosRa, cosDec * sinRa, sinDec);
        var east = new OrbitalVector3(-sinRa, cosRa, 0);
        var north = new OrbitalVector3(-sinDec * cosRa, -sinDec * sinRa, cosDec);
        return ExceedsAlongAxis(ephemeris.Ra3SigmaArcsec.GetValueOrDefault(), east) ||
            ExceedsAlongAxis(ephemeris.Dec3SigmaArcsec.GetValueOrDefault(), north);

        bool ExceedsAlongAxis(double arcseconds, OrbitalVector3 tangent)
        {
            if (arcseconds <= 0)
                return false;

            // Horizons reports plane-of-sky angles. Step along great circles in the local east and north directions.
            var (sinOffset, cosOffset) = Math.SinCos(arcseconds * RadiansPerArcsecond);
            var positive = ProjectedDistance(tangent, sinOffset, cosOffset);
            if (positive is > 10)
                return true;

            var negative = ProjectedDistance(tangent, -sinOffset, cosOffset);
            return negative is > 10 || (positive is null && negative is null);
        }

        double? ProjectedDistance(OrbitalVector3 tangent, double sinOffset, double cosOffset)
        {
            var x = cosOffset * direction.X + sinOffset * tangent.X;
            var y = cosOffset * direction.Y + sinOffset * tangent.Y;
            var z = cosOffset * direction.Z + sinOffset * tangent.Z;
            var ra = Math.Atan2(y, x) / RadiansPerDegree;
            var dec = Math.Atan2(z, double.Hypot(x, y)) / RadiansPerDegree;
            var horizontal = Horizontal(ra, dec, observer, time);
            return image.Project(horizontal, Refract(horizontal, refraction), null).Pixel is { } point
                ? double.Hypot(point.X - center.X, point.Y - center.Y) : null;
        }
    }

    private static (SmallBodyLabelDisposition Disposition, SmallBodyLabelReason? Reason) Label(SmallBodyFreshness freshness,
        SmallBodyUncertaintyStatus uncertainty, bool degraded, SmallBodyLabelReason? geometricReason)
    {
        if (geometricReason is not null)
            return (SmallBodyLabelDisposition.Withheld, geometricReason);
        if (freshness == SmallBodyFreshness.Stale)
            return (SmallBodyLabelDisposition.Withheld, SmallBodyLabelReason.StaleSnapshot);
        if (uncertainty == SmallBodyUncertaintyStatus.LargeUncertainty)
            return (SmallBodyLabelDisposition.Withheld, SmallBodyLabelReason.LargeSkyUncertainty);
        if (degraded)
            return (SmallBodyLabelDisposition.EligibleWithCaveat, SmallBodyLabelReason.ApproximateEarthOrientation);
        return uncertainty == SmallBodyUncertaintyStatus.Unavailable
            ? (SmallBodyLabelDisposition.EligibleWithCaveat, SmallBodyLabelReason.UncertaintyUnavailable)
            : (SmallBodyLabelDisposition.Eligible, null);
    }

    private static SmallBodyEvaluationResult Unavailable(SmallBodyEvaluationUnavailableReason reason) => new(null, reason);
}
