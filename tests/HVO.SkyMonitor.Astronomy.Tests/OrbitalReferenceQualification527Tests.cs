using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.Astronomy.Orbital.Propagation;

namespace HVO.SkyMonitor.Astronomy.Tests;

[TestClass]
[TestProperty("Area", "Orbital")]
[TestCategory("Unit")]
public sealed class OrbitalReferenceQualification527Tests
{
    private const string VectorDigest = "2AE742B494FE4106C6373D4B63FCE82E3A85E8A22AC7CFB05478A5D12BAFF408";
    private const string TleDigest = "76727A72FC0D0A1AF115E03AF487C33213BEC8842AE6C32B5F0829454C8A45D7";
    private const string LeapDigest = "DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("00005", 360, 4320)]  // Near Earth, Vanguard 1
    [DataRow("04632", -5184, -4896)] // Deep space, nonresonant
    [DataRow("08195", 720, 2880)]  // Molniya, half-day resonance
    [DataRow("24208", 720, 1440)]  // Geosynchronous, one-day resonance
    [DataRow("06251", 120, 2880)]  // Near Earth, Delta 1 debris
    public void ValladoTemeStatesAtEpochAndSeparateTimes(string catalog, int intermediateMinutes, int finalMinutes)
    {
        using var vectors = JsonDocument.Parse(ReferenceBytes("vallado-afspc-vectors.json", VectorDigest));
        var root = vectors.RootElement;
        Assert.AreEqual("a", root.GetProperty("operationMode").GetString());
        Assert.AreEqual("WGS72", root.GetProperty("gravity").GetString());
        var reference = root.GetProperty("cases").EnumerateArray().Single(row => row.GetProperty("catalogNumber").GetString() == catalog);
        var record = ValladoRecord(catalog);
        Assert.IsTrue(Sgp4ObjectPropagator.TryCreate(record, out var propagator, out var creationFailure), creationFailure.ToString());
        foreach (var minutes in new[] { 0, intermediateMinutes, finalMinutes })
        {
            var sample = reference.GetProperty("samples").EnumerateArray().Single(row => row.GetProperty("minutesSinceEpoch").GetDouble() == minutes);
            Assert.AreEqual(0, sample.GetProperty("expectedError").GetInt32());
            Assert.IsTrue(propagator.TryPropagate(record.EpochUtc.AddMinutes(minutes), out var actual, out var failure), failure.ToString());
            Assert.IsNotNull(actual);
            var position = Distance(actual.PositionKilometers, ReadVector(sample.GetProperty("positionKm")));
            var velocity = Distance(actual.VelocityKilometersPerSecond, ReadVector(sample.GetProperty("velocityKmPerSecond")));
            TestContext.WriteLine(FormattableString.Invariant($"TEME {catalog} {minutes}: {position:R} km, {velocity:R} km/s"));
            Assert.IsLessThanOrEqualTo(1e-6, position);
            Assert.IsLessThanOrEqualTo(1e-8, velocity);
        }
    }

    private static OrbitalRecordV1 ValladoRecord(string catalog)
    {
        // Typed transcriptions of the five fixed-width records in the pinned SGP4-VER.TLE.
        // The epoch inputs are UTC, and DOT/DDOT retain the original GP/TLE field coefficients.
        var (epoch, elements) = catalog switch
        {
            "00005" => ("2000-06-27T18:50:19.733568Z",
                new OrbitalMeanElements(10.82419157, .1859667, 34.2682, 348.7242, 331.7664, 19.3264, .28098e-4, .00000023, 0, 0, "U", 475, 41366)),
            "04632" => ("2004-01-31T21:51:25.308576Z",
                new OrbitalMeanElements(1.20231981, .1450506, 11.4628, 273.1101, 207.6000, 143.9350, .10000e-3, -.00000084, 0, 0, "U", 995, 4414)),
            "06251" => ("2006-06-25T19:46:43.980096Z",
                new OrbitalMeanElements(15.56387291, .0030035, 58.0579, 54.0425, 139.1568, 221.1854, .12808e-3, .00008885, 0, 0, "U", 398, 677)),
            "08195" => ("2006-06-25T07:58:18.143616Z",
                new OrbitalMeanElements(2.00491383, .6877146, 64.1586, 279.0717, 264.7651, 20.2257, .11873e-3, .00000099, 0, 0, "U", 81, 22565)),
            "24208" => ("2006-06-26T00:58:29.343360Z",
                new OrbitalMeanElements(1.00778054, .0026640, 3.8536, 80.0121, 311.0977, 48.3000, .10000e-3, -.00000094, 0, 0, "U", 160, 3611)),
            _ => throw new ArgumentOutOfRangeException(nameof(catalog))
        };
        return OrbitalContract.CreateRecord(OrbitalContractExamples.Record(catalog.TrimStart('0'), dataset: "vallado:sgp4-ver", name: null)
            with
        { EpochUtc = OrbitalCoordinateTestData.Utc(epoch), Elements = elements });
    }

    [TestMethod]
    [DataRow("final-2004", "29F801AC6B5F130F3E506221759F6DAE8B5F7844A860E66D6E02CDD61946E62E",
        "2004-04-06T00:00:00Z", 2453101.5, 0, 32, -.4399620, -.140720, .333270, OrbitalEarthOrientationStatus.Final)]
    [DataRow("leap-2016", "622C6A6FD33796A1DF811D86943F286245DA7C7FB7A32513ECC31CCCC0D3C57E",
        "2016-12-30T12:00:00Z", 2457752.5, 43200, 36, -.4073353, .082121, .263254, OrbitalEarthOrientationStatus.Final)]
    [DataRow("leap-2016", "622C6A6FD33796A1DF811D86943F286245DA7C7FB7A32513ECC31CCCC0D3C57E",
        "2017-01-01T00:00:00Z", 2457754.5, 0, 37, .5912975, .080450, .263074, OrbitalEarthOrientationStatus.Final)]
    [DataRow("predicted-2026", "A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B",
        "2026-10-19T12:00:00Z", 2461332.5, 43200, 37, -.0394303, .1525285, .3203865, OrbitalEarthOrientationStatus.Predicted)]
    public void SplitTimeScalesAndPolarMotionMeetPinnedOffsets(string file, string sha256, string utc,
        double midnightJd, int elapsedUtc, int taiMinusUtc, double dut1, double xp, double yp, OrbitalEarthOrientationStatus status)
    {
        var eop = OrbitalCoordinateTestData.Bytes("time", file + ".finals2000A");
        var leaps = OrbitalCoordinateTestData.Leaps;
        AssertDigest(sha256, eop);
        AssertDigest(LeapDigest, leaps);
        var time = OrbitalTimeData.FromFinals2000A(eop, leaps).Evaluate(OrbitalCoordinateTestData.Utc(utc));
        Assert.AreEqual(status, time.Status);
        Assert.AreEqual(taiMinusUtc, time.TaiMinusUtcSeconds);
        Assert.AreEqual(dut1, time.Dut1Seconds, 1e-12);
        Assert.AreEqual(xp, time.PolarMotionXArcseconds, 1e-12);
        Assert.AreEqual(yp, time.PolarMotionYArcseconds, 1e-12);

        // The orbit model exposes UTC, UT1, and TAI−UTC. Evaluate derived TAI and TT splits
        // with the product's split-date arithmetic and the defining TT−TAI offset of 32.184 s.
        var tai = time.Utc.AddSeconds(time.TaiMinusUtcSeconds);
        double Seconds(OrbitalJulianDate jd) => (jd.Day - midnightJd + jd.Fraction) * 86400;
        var utcResidual = Math.Abs(Seconds(time.Utc) - elapsedUtc);
        var ut1Residual = Math.Abs(Seconds(time.Ut1) - (elapsedUtc + dut1));
        var taiResidual = Math.Abs(Seconds(tai) - (elapsedUtc + taiMinusUtc));
        var ttResidual = Math.Abs(Seconds(tai.AddSeconds(32.184)) - (elapsedUtc + taiMinusUtc + 32.184));
        TestContext.WriteLine(FormattableString.Invariant($"TIME {utc}: {utcResidual:R}, {ut1Residual:R}, {taiResidual:R}, {ttResidual:R} s"));
        foreach (var residual in new[] { utcResidual, ut1Residual, taiResidual, ttResidual })
            Assert.IsLessThanOrEqualTo(3e-11, residual);
    }

    [TestMethod]
    public void LeapInsertionAndExpiredCoverageAreExplicit()
    {
        var leaps = OrbitalTimeData.CreateNominalZeroDiagnostic(OrbitalCoordinateTestData.Leaps);
        var midnight = OrbitalCoordinateTestData.Utc("2017-01-01T00:00:00Z");
        var lastRepresentableTick = midnight.AddTicks(-1);
        Assert.AreEqual(36, leaps.Evaluate(lastRepresentableTick).TaiMinusUtcSeconds);
        Assert.AreEqual(37, leaps.Evaluate(midnight).TaiMinusUtcSeconds);
        Assert.ThrowsExactly<ArgumentException>(() => leaps.ValidatePropagationInterval(lastRepresentableTick, new(midnight, midnight)));
        _ = leaps.Evaluate(leaps.LeapTableExpiresUtc.AddTicks(-1));
        Assert.ThrowsExactly<ArgumentException>(() => leaps.Evaluate(leaps.LeapTableExpiresUtc));

        var actual = OrbitalCoordinateTestData.Load("leap-2016.finals2000A");
        _ = actual.Evaluate(midnight.AddDays(-1));
        Assert.ThrowsExactly<ArgumentException>(() => actual.Evaluate(lastRepresentableTick)); // DUT1 bracket straddles the step.
        _ = actual.Evaluate(midnight);
        var prediction = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var end = prediction.EarthOrientationCoverage!.EndUtc;
        Assert.AreEqual(OrbitalEarthOrientationStatus.Predicted, prediction.Evaluate(end).Status);
        Assert.ThrowsExactly<ArgumentException>(() => prediction.Evaluate(end.AddTicks(1)));
    }

    [TestMethod]
    [DataRow("2000-01-01T12:00:00Z", 0d, 0d, 0d, 280.460618375,
        6378.137, 0d, 0d, -1912.21014459401, 7267.97443328688, -5.73340978733303, -.737961368423141,
        71.7259605410152, -47.2855554961046, 59.2202491401317, 12.2808229743093)]
    [DataRow("2004-04-06T07:51:28Z", 78.2232, 15.6469, 24d, 312.810119619943,
        1257.5798453566, 352.232507182551, 6222.09354042671, 2273.53050270387, 7163.17381146619, -5.23845393584957, 2.44441713561871,
        119.364994775714, -23.7107372614744, 34.3261769484671, -29.03154097307)]
    [DataRow("2017-01-01T00:00:00Z", 31.5, 35.5, -430d, 100.837950542039,
        4431.12121752433, 3160.68804747144, 3313.0623431777, 1864.30440620557, -7280.40995281189, 5.73814540356351, .700187186209598,
        296.411139387346, -43.5052545726, 357.026373123895, -4.85393429134116)]
    [DataRow("2026-10-19T12:00:00Z", -22.953, -67.787, 5100d, 207.977067444073,
        2223.25527354208, -5444.38931046388, -2473.91618909455, -7506.49891206099, 363.969893297846, -1.02189679865266, -5.68966622090947,
        277.993476021801, -56.1074387531762, 357.141185954922, 23.2733727428187)]
    public void ErfaObserverAndSiderealReference(string ut1, double lat, double lon, double height, double gmst,
        double observerX, double observerY, double observerZ, double fixedX, double fixedY, double fixedVx, double fixedVy,
        double az, double el, double raDegrees, double dec)
    {
        // Literal UT1 with zero polar motion isolates GMST82. The existing coordinate pack
        // independently qualifies the additional nonzero DUT1 and polar-motion correction.
        var civilLabel = OrbitalCoordinateTestData.Utc(ut1);
        var julianUt1 = OrbitalJulianDate.FromUtc(civilLabel);
        var frame = OrbitalObserverFrame.Create(new(lat, lon, height));
        var fixedState = OrbitalCoordinateConverter.ToEarthFixed(new(new(6800, 3200, 2400), new(-2, 6, 3)), julianUt1, 0, 0);
        var axis = OrbitalCoordinateConverter.ToEarthFixed(new(new(1, 0, 0), new(0, 0, 0)), julianUt1, 0, 0).PositionKilometers;
        var horizontal = frame.Evaluate(fixedState).Horizontal;
        var equatorial = CoordinateTransforms.HorizontalToEquatorial(horizontal, civilLabel, lat, lon);
        var observer = Distance(frame.PositionKilometers, new(observerX, observerY, observerZ));
        var position = Distance(fixedState.PositionKilometers, new(fixedX, fixedY, 2400));
        var velocity = Distance(fixedState.VelocityKilometersPerSecond, new(fixedVx, fixedVy, 3));
        var rotation = AngleResidual(Math.Atan2(-axis.Y, axis.X) * (180 / Math.PI), gmst);
        var linearGmst = AngleResidual(AstronomyTime.GreenwichMeanSiderealDegrees(civilLabel), gmst);
        var azimuth = AngleResidual(horizontal.AzimuthDegrees, az);
        var elevation = Math.Abs(horizontal.AltitudeDegrees - el);
        var ra = AngleResidual(equatorial.RightAscensionHours * 15, raDegrees);
        var declination = Math.Abs(equatorial.DeclinationDegrees - dec);
        TestContext.WriteLine(FormattableString.Invariant(
            $"OBSERVER {ut1}: {observer:R}, {position:R} km, {velocity:R} km/s, {rotation:R}, {linearGmst:R}, {azimuth:R}, {elevation:R}, {ra:R}, {declination:R} deg"));

        // The omitted GMST82 quadratic term grows with distance from J2000.
        // This bound for linear GMST and RA applies to the fixed 2000–2026 cases.
        const double linearSiderealToleranceDegrees = 4e-5;
        Assert.IsLessThanOrEqualTo(1e-8, observer);
        Assert.IsLessThanOrEqualTo(1e-8, position);
        Assert.IsLessThanOrEqualTo(1e-8, velocity);
        Assert.IsLessThanOrEqualTo(1e-10, rotation);
        Assert.IsLessThanOrEqualTo(linearSiderealToleranceDegrees, linearGmst);
        Assert.IsLessThanOrEqualTo(1e-9, azimuth);
        Assert.IsLessThanOrEqualTo(1e-9, elevation);
        Assert.IsLessThanOrEqualTo(linearSiderealToleranceDegrees, ra);
        Assert.IsLessThanOrEqualTo(1e-9, declination);
    }

    [TestMethod]
    [DataRow("18:06", .305892583634, 270.246827611474, -18, SolarAltitudeRegime.Day)]
    [DataRow("18:08", -.194206987069, 270.247373983749, -18, SolarAltitudeRegime.Twilight)]
    [DataRow("18:30", -5.695287048030, 270.254663185394, -6, SolarAltitudeRegime.Twilight)]
    [DataRow("18:32", -6.195383828454, 270.255446533122, -6, SolarAltitudeRegime.Night)]
    [DataRow("18:54", -11.696432466044, 270.265501979651, -12, SolarAltitudeRegime.Twilight)]
    [DataRow("18:56", -12.196526321668, 270.266554025005, -12, SolarAltitudeRegime.Night)]
    [DataRow("19:18", -17.697541974047, 270.279815020843, -18, SolarAltitudeRegime.Twilight)]
    [DataRow("19:20", -18.197632752146, 270.281184791381, -18, SolarAltitudeRegime.Night)]
    public void AirlessSunBracketsHorizonAndTwilightBoundaries(string time, double elevation, double azimuth,
        int nightThreshold, SolarAltitudeRegime expected)
    {
        var utc = OrbitalCoordinateTestData.Utc($"2024-03-20T{time}:00Z");
        var disk = SolarDiskEphemeris.Get(SolarSystemBody.Sun, utc, new(0, 0, 0));
        var classifier = SolarAltitudeClassifier.Classify(new AstronomyEnginePlanetEphemeris(), utc, 0, 0, 0, nightThreshold);
        var diskEl = Math.Abs(disk.Direction.AltitudeDegrees - elevation);
        var diskAz = AngleResidual(disk.Direction.AzimuthDegrees, azimuth);
        var classifierEl = Math.Abs(classifier.AltitudeDegrees - elevation);
        TestContext.WriteLine(FormattableString.Invariant($"SUN {time}: {diskEl:R}, {diskAz:R}, {classifierEl:R} deg {classifier.Regime}"));
        Assert.AreEqual(expected, classifier.Regime);
        Assert.IsLessThanOrEqualTo(.01, diskEl);
        Assert.IsLessThanOrEqualTo(.01, diskAz);
        Assert.IsLessThanOrEqualTo(.02, classifierEl);
    }

    [TestMethod]
    [DataRow(7000, 6345.9495449870738, 6411.0593201692501)]
    [DataRow(42164, 6183.9180186881154, 6576.0893929655455)]
    public void SphericalEarthReferenceShadowHasDistinctInnerAndOuterContacts(int antiSolarDistance,
        double umbraRadius, double penumbraRadius)
    {
        const double earthRadius = 6378.137;
        const double sunRadius = 695700;
        const double sunDistance = 149597870.7;
        const double oneMeter = .001;

        // Independently compare apparent discs at the two analytic tangent-cone radii.
        // The spacecraft is at (-antiSolarDistance, transverseDistance) in km.
        (double Inner, double Outer) LimbMargins(double transverseDistance)
        {
            var earthDistance = double.Hypot(antiSolarDistance, transverseDistance);
            var solarDistance = double.Hypot(antiSolarDistance + sunDistance, transverseDistance);
            var earthAngularRadius = Math.Asin(earthRadius / earthDistance);
            var sunAngularRadius = Math.Asin(sunRadius / solarDistance);
            var separation = Math.Atan2(transverseDistance, antiSolarDistance)
                - Math.Atan2(transverseDistance, antiSolarDistance + sunDistance);
            return (separation - (earthAngularRadius - sunAngularRadius),
                separation - (earthAngularRadius + sunAngularRadius));
        }

        var inner = LimbMargins(umbraRadius);
        var outer = LimbMargins(penumbraRadius);
        Assert.IsLessThanOrEqualTo(1e-13, Math.Abs(inner.Inner));
        Assert.IsLessThanOrEqualTo(1e-13, Math.Abs(outer.Outer));
        var umbra = LimbMargins(umbraRadius - oneMeter);
        var penumbraInner = LimbMargins(umbraRadius + oneMeter);
        var penumbraOuter = LimbMargins(penumbraRadius - oneMeter);
        var sunlit = LimbMargins(penumbraRadius + oneMeter);
        Assert.IsLessThan(0, umbra.Inner);
        Assert.IsGreaterThan(0, penumbraInner.Inner);
        Assert.IsLessThan(0, penumbraInner.Outer);
        Assert.IsGreaterThan(0, penumbraOuter.Inner);
        Assert.IsLessThan(0, penumbraOuter.Outer);
        Assert.IsGreaterThan(0, sunlit.Outer);
        TestContext.WriteLine(FormattableString.Invariant($"SHADOW {antiSolarDistance}: {Math.Abs(inner.Inner):R}, {Math.Abs(outer.Outer):R} rad"));
    }

    [TestMethod]
    public void RetainedPopulationPinsNamesAndPreservesUnknownGpClassification()
    {
        var active = ReadSnapshot("six-facts", "D31AE9DABE8F3FCEDD2BA6CFC3894B760CC8ADC484771EE2DEFD2AB5CDC000EC");
        var historical = ReadSnapshot("inactive", "8E64CBA61F27BFBFC9D64A8907226DD9454EC8F337495B16B0B0AA887909A3F6");
        foreach (var (snapshot, catalog, name) in new[]
        {
            (active, "25544", "ISS (ZARYA)"),
            (active, "44714", "STARLINK-1008"),
            (active, "25160", "CELESTIS-02 & TAURUS R/B"),
            (historical, "5", "VANGUARD 1")
        })
        {
            var record = Assert.ContainsSingle(snapshot.RecordsFor(new("norad", catalog)));
            Assert.AreEqual(name, record.ObjectName);
            Assert.IsNull(record.SourceAssertedType);
            Assert.IsNull(record.SourceAssertedStatus);
            Assert.AreEqual(OrbitalPopulationCompleteness.Partial, snapshot.Manifest.Coverage.Completeness);
        }
        Assert.IsEmpty(active.RecordsFor(new("norad", "5")));
        Assert.IsEmpty(active.RecordsFor(new("norad", "6251")));
    }

    [TestMethod]
    public void HistoricalDebrisClassificationComesFromReferenceAnnotation()
    {
        var bytes = ReferenceBytes("SGP4-VER.TLE", TleDigest);
        var lines = System.Text.Encoding.ASCII.GetString(bytes).Split('\n');
        var elementLine = Array.FindIndex(lines, line => line.StartsWith("1 06251U 62025E", StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(2, elementLine);
        StringAssert.StartsWith(lines[elementLine - 2], "#   DELTA 1 DEB", StringComparison.Ordinal);
        var record = OrbitalContract.CreateRecord(ValladoRecord("06251") with
        {
            ObjectName = "DELTA 1 DEB",
            InternationalDesignator = "1962-025E",
            SourceAssertedType = "DEBRIS"
        });
        var source = OrbitalContractExamples.Source(record.SourceDataset) with
        {
            Provider = "vallado-verification",
            UnderlyingLineage = "Retained AIAA 2006-6753 SGP4-VER.TLE and its object annotation",
            SourceUri = new("https://celestrak.org/publications/AIAA/2006-6753/"),
            RawSha256 = TleDigest,
            RawLengthBytes = bytes.Length,
            TermsUri = new("https://celestrak.org/publications/AIAA/2006-6753/"),
            TermsReference = "Historical propagation verification fixture."
        };
        var snapshot = OrbitalSnapshot.Create([record], [source],
            new("historical-verification-object", OrbitalPopulationCompleteness.Partial, ["Current population coverage unknown."]));
        var parsed = OrbitalSnapshot.Parse(snapshot.SerializeManifest(), snapshot.SerializePayload());
        Assert.IsNotNull(parsed.Snapshot, parsed.Reason);
        var debris = Assert.ContainsSingle(parsed.Snapshot.RecordsFor(new("norad", "6251")));
        Assert.AreEqual(record, debris);
        Assert.AreEqual("DEBRIS", debris.SourceAssertedType);
        Assert.IsNull(debris.SourceAssertedStatus);
        Assert.AreNotEqual(record.RecordSha256, OrbitalContract.CreateRecord(record with { SourceAssertedType = null }).RecordSha256);
    }

    [TestMethod]
    public void UnapprovedSupplementCannotDisplacePrimaryEvenWithCloserEpoch()
    {
        const string supplementalDataset = "space-track:gp";
        var primary = OrbitalContractExamples.Record();
        var alternative = OrbitalContractExamples.Record(epochHours: 2, dataset: supplementalDataset);
        var snapshot = OrbitalSnapshot.Create([primary, alternative],
            [OrbitalContractExamples.Source(), OrbitalContractExamples.Source(supplementalDataset) with
            {
                Provider = "space-track",
                UnderlyingLineage = "Synthetic precedence test",
                SourceUri = new("https://www.space-track.org/"),
                TermsReference = "Synthetic test data."
            }], OrbitalContractExamples.Coverage);
        var interval = new OrbitalUtcInterval(alternative.EpochUtc, alternative.EpochUtc.AddSeconds(1));
        Assert.AreEqual(primary.RecordSha256, OrbitalRecordSelector.Select(snapshot, primary.ObjectIdentity,
            interval, OrbitalContractExamples.Policy()).SelectedRecord?.RecordSha256);
        Assert.AreEqual(OrbitalSelectionEligibility.UnapprovedSource,
            OrbitalRecordSelector.Select(OrbitalSnapshot.Create([alternative], [snapshot.Manifest.Sources.Single(s => s.DatasetKey == supplementalDataset)],
                OrbitalContractExamples.Coverage), primary.ObjectIdentity, interval, OrbitalContractExamples.Policy()).Eligibility);
    }

    private static byte[] ReferenceBytes(string file, string sha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "orbital-reference-v1", file));
        AssertDigest(sha256, bytes);
        return bytes;
    }

    private static OrbitalSnapshot ReadSnapshot(string name, string manifestDigest)
    {
        var directory = Path.Combine("virtual-camera", "snapshots", name);
        var manifest = OrbitalCoordinateTestData.Bytes(directory, "manifest.json");
        AssertDigest(manifestDigest, manifest);
        var result = OrbitalSnapshot.Parse(manifest, OrbitalCoordinateTestData.Bytes(directory, "records.json"));
        Assert.IsNotNull(result.Snapshot, result.Reason);
        return result.Snapshot;
    }

    private static void AssertDigest(string expected, byte[] bytes) =>
        Assert.AreEqual(expected, Convert.ToHexString(SHA256.HashData(bytes)));

    private static OrbitalVector3 ReadVector(JsonElement value) => new(value[0].GetDouble(), value[1].GetDouble(), value[2].GetDouble());

    private static double Distance(OrbitalVector3 x, OrbitalVector3 y) =>
        double.Hypot(double.Hypot(x.X - y.X, x.Y - y.Y), x.Z - y.Z);

    private static double AngleResidual(double actual, double expected) => Math.Abs(Math.IEEERemainder(actual - expected, 360));
}
