using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using static HVO.SkyMonitor.Astronomy.Tests.SmallBodies.SmallBodySnapshotTests;

namespace HVO.SkyMonitor.Astronomy.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
public sealed class SmallBodyProviderTests
{
    [TestMethod]
    [DataRow("asteroid", "asteroid.horizons.json", 1, Asteroid)]
    [DataRow("asteroid", "asteroid.horizons-fractional.json", 1, Asteroid)]
    [DataRow("asteroid", "asteroid.horizons-refreshed.json", 2, Asteroid)]
    [DataRow("comet", "comet.horizons.json", 1, Comet)]
    public void SourceEnvelopesNormalizeToFrozenSeries(string body, string file, int version, string id)
    {
        var snapshot = Snapshot(version);
        var expected = Body(snapshot, id);
        var request = Request(snapshot, expected);
        var result = Normalize(request, Read("providers/" + file), body);
        Assert.IsNull(result.Failure);
        Assert.IsNotNull(result.Series);
        Assert.IsTrue(result.Series.InterpolationBoundVerified);
        Assert.IsTrue(result.MaximumMidpointResidualArcsec <= 1);
        var actual = result.Series;
        // S0's asteroid records also conservatively cover the unrounded analytical trajectory.
        // The parser measures the supplied wire samples, and the v2 fixture represents a later tool release.
        Assert.AreEqual(id == Asteroid ? 0.000030 : 0.000211, actual.MaxVerifiedMidpointResidualArcsec);
        var expectedFromWire = SmallBodySnapshotJson.SealSeries(expected with
        {
            MaxVerifiedMidpointResidualArcsec = actual.MaxVerifiedMidpointResidualArcsec,
            ParserVersion = SmallBodyProviderParser.ParserVersion,
            NormalizerVersion = SmallBodyProviderParser.NormalizerVersion
        });
        CollectionAssert.AreEqual(SmallBodySnapshotJson.Encode(expectedFromWire), SmallBodySnapshotJson.Encode(actual));
        Assert.AreEqual(body == "comet" ? SmallBodyMagnitudeModelKind.CometM1K1M2K2 : SmallBodyMagnitudeModelKind.AsteroidHG,
            actual.Solution.MagnitudeModel!.Kind);
        Assert.IsTrue(actual.Knots.All(knot => knot.PredictedTotalMagnitude.HasValue));
        if (id == Comet)
        {
            Assert.IsTrue(actual.Knots.All(knot => knot.Ra3SigmaArcsec is null && knot.Dec3SigmaArcsec is null));
            Assert.AreEqual("1919-??-??", actual.Solution.FirstObsDateRaw);
            Assert.AreEqual("au/d^2", actual.Solution.NonGravitationalModel!.A1!.Unit);
        }
        else
        {
            Assert.IsTrue(actual.Knots.All(knot => knot.PredictedNuclearOrSurface is null));
            Assert.AreEqual("999999", actual.Identity.PrimaryDesignation);
            CollectionAssert.Contains(actual.Identity.Aliases.ToArray(), "2026 AA");
        }
    }

    [TestMethod]
    public void LookupPreservesAmbiguityAndSolutionChecksAllIdentityFields()
    {
        using var vectors = Open("providers/identity-cases.json");
        var root = vectors.RootElement;
        var ambiguity = root.GetProperty("ambiguous");
        var lookup = SmallBodyProviderParser.ResolveLookup(JsonSerializer.SerializeToUtf8Bytes(ambiguity.GetProperty("lookup")));
        Assert.AreEqual(SmallBodyProviderFailure.AmbiguousDesignation, lookup.Failure);
        CollectionAssert.AreEqual(Items(ambiguity.GetProperty("expected"), "candidateSpkIds").Select(row => row.GetString()).ToArray(),
            lookup.CandidateSpkIds.ToArray());
        Assert.IsNull(SmallBodyProviderParser.ResolveLookup(Read("providers/asteroid.lookup.json")).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.NoMatchingDesignation, SmallBodyProviderParser.ResolveLookup(
            """{"signature":{"version":"1.1"},"count":0}"""u8.ToArray()).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.UnsupportedApiVersion, SmallBodyProviderParser.ResolveLookup(
            """{"signature":{"version":"2.0"},"count":0}"""u8.ToArray()).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, SmallBodyProviderParser.ResolveLookup(
            """{"signature":{"version":"1.1"},"count":2,"result":[{"spkid":"001"}]}"""u8.ToArray()).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, SmallBodyProviderParser.ResolveLookup(
            """{"signature":{"version":"1.1"},"count":"1","result":[{"spkid":"001"}]}"""u8.ToArray()).Failure);

        foreach (var row in Items(root, "solutionDates"))
            Assert.AreEqual(row.GetProperty("utc").GetString(), SmallBodyValidation.ConvertSolutionDate(Text(row, "raw"))
                ?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

        var snapshot = Snapshot();
        var request = Request(snapshot, Body(snapshot, Comet));
        var original = Wire("comet");
        foreach (var row in Items(root, "solutionCrossChecks"))
        {
            var reference = row.GetProperty("horizons");
            var match = row.GetProperty("sbdb");
            var horizons = original.Replace("JPL#7", Text(reference, "sourceToken"), StringComparison.Ordinal)
                .Replace("2026-Jan-15_17:30:00", Text(reference, "solnDate"), StringComparison.Ordinal)
                .Replace("Rec #:", "SPK-ID: " + Text(reference, "spkId") + "\nRec #:", StringComparison.Ordinal);
            var sbdb = JsonNode.Parse(Read("providers/comet.sbdb.json"))!;
            sbdb["object"]!["spkid"] = Text(match, "spkId");
            sbdb["orbit"]!["orbit_id"] = Text(match, "orbitId");
            sbdb["orbit"]!["source"] = Text(match, "source");
            sbdb["orbit"]!["soln_date"] = Text(match, "solnDate");
            var result = SmallBodyProviderParser.Normalize(request, Envelope(horizons), JsonSerializer.SerializeToUtf8Bytes(sbdb),
                Read("providers/comet.lookup.json"));
            Assert.AreEqual(row.GetProperty("reasonCode").GetString(), result.Failure?.ToString(), Text(row, "name"));
        }
    }

    [TestMethod]
    public void DuplicateLookupRowsAreAmbiguousForResolutionAndNormalization()
    {
        var lookup = """{"signature":{"version":"1.1"},"count":2,"result":[{"spkid":"20999999"},{"spkid":"20999999"}]}"""u8.ToArray();
        var snapshot = Snapshot();
        var request = Request(snapshot, Body(snapshot, Asteroid));

        var resolved = SmallBodyProviderParser.ResolveLookup(lookup);
        var normalized = SmallBodyProviderParser.Normalize(request, Read("providers/asteroid.horizons.json"),
            Read("providers/asteroid.sbdb.json"), lookup);

        Assert.AreEqual(SmallBodyProviderFailure.AmbiguousDesignation, resolved.Failure);
        CollectionAssert.AreEqual(new[] { Asteroid }, resolved.CandidateSpkIds.ToArray());
        Assert.AreEqual(resolved.Failure, normalized.Failure);
        Assert.IsNull(normalized.Series);
    }

    [TestMethod]
    public void RejectsMissingOrMalformedGridAndMetadata()
    {
        var snapshot = Snapshot();
        var request = Request(snapshot, Body(snapshot, Asteroid));
        var original = Wire("asteroid");
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse,
            Normalize(request, Read("providers/asteroid.horizons-off-grid.json")).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.UnsupportedApiVersion, Normalize(request, Envelope(original, "2.0")).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Normalize(request, ReadOnlyMemory<byte>.Empty).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Normalize(request, new byte[SmallBodySnapshotJson.MaximumDecodedWireBytes + 1]).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Normalize(request with { KnotCount = 3 }, Envelope(original)).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Normalize(request with { StepSeconds = 59 }, Envelope(original)).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Normalize(request with { SpkId = "0" }, Envelope(original)).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse,
            Normalize(request with { PaddedStartUtc = request.PaddedStartUtc.AddTicks(1) }, Envelope(original)).Failure);
        Assert.AreEqual(SmallBodyProviderFailure.SolutionMetadataMismatch,
            Normalize(request with { SpkId = Comet }, Envelope(original)).Failure);
        Reject("$$EOE", "$$SOE", SmallBodyProviderFailure.MalformedResponse);
        Reject("$$SOE", "$$SOE\n$$SOE", SmallBodyProviderFailure.MalformedResponse);
        Reject("$$SOE", "$$SOE\n", SmallBodyProviderFailure.InterpolationBoundExceeded);
        Reject("$$EOE", original.Split('\n')[12] + "\n$$EOE", SmallBodyProviderFailure.InterpolationBoundExceeded);
        Reject("Date__(UT)__HR:MN:SC", "Date__(UTC)__HH:MM", SmallBodyProviderFailure.MalformedResponse);
        Reject("R.A.___(ICRF)", "wrong", SmallBodyProviderFailure.MalformedResponse);
        Reject("DEC____(ICRF)", "R.A.___(ICRF)", SmallBodyProviderFailure.MalformedResponse);
        Reject("R.A.__(a-app)", "R.A.__(r-app)", SmallBodyProviderFailure.MalformedResponse);
        Reject("23:30:00", "23:30:60", SmallBodyProviderFailure.MalformedResponse);
        Reject(",-3.67069,", ",-3.67069,extra,", SmallBodyProviderFailure.MalformedResponse);
        Reject(",-3.67069,", ",NaN,", SmallBodyProviderFailure.MalformedResponse);
        Reject(",0.219169705936,", ",0.001,", SmallBodyProviderFailure.CloseApproachUnsupported);
        Reject(",0.219169705936,", ",0.17,", SmallBodyProviderFailure.MotionStepExceeded);
        Reject(",/T,", ",invalid,", SmallBodyProviderFailure.MalformedResponse);
        Reject("Target body name:", "Unknown target:", SmallBodyProviderFailure.MalformedResponse);
        Reject("{source: JPL#1}", "JPL#1", SmallBodyProviderFailure.MalformedResponse);
        Reject("999999 Synthetic Demo (2026 AA)", "123456 Other", SmallBodyProviderFailure.SolutionMetadataMismatch);
        Reject("Soln.date: 2026-Jun-15_17:30:00", "", SmallBodyProviderFailure.SolutionMetadataMismatch);
        Reject("Center-site name:", "Non-site:", SmallBodyProviderFailure.MalformedResponse);
        Reject("(coord@399)", "(coord@301)", SmallBodyProviderFailure.ObserverMismatch);
        Reject("-113.9119818", "-115.9119818", SmallBodyProviderFailure.ObserverMismatch);
        Reject("35.5599378", "37.5599378", SmallBodyProviderFailure.ObserverMismatch);
        Reject(", 35.5599378, 1", ", 35.5599378, 2", SmallBodyProviderFailure.ObserverMismatch);
        Reject(", 35.5599378, 1", ", 35.5599378", SmallBodyProviderFailure.MalformedResponse);
        Reject("Planetary ephemeris: DE441", "", SmallBodyProviderFailure.MalformedResponse);
        Reject("EOP coverage    : DATA-BASED", "EOP coverage    : UNRECOGNIZED", SmallBodyProviderFailure.MalformedResponse);
        Reject("EOP file        :", "EOP file: existing\nEOP file:", SmallBodyProviderFailure.MalformedResponse);
        Reject("EOP file        : eop.260601.p260901", "EOP file:", SmallBodyProviderFailure.MalformedResponse);
        Reject("Date__(UT)__HR:MN:SC", "H= 12.4\nH= 15.4\nDate__(UT)__HR:MN:SC", SmallBodyProviderFailure.MalformedResponse);

        void Reject(string from, string to, SmallBodyProviderFailure reason)
        {
            StringAssert.Contains(original, from, StringComparison.Ordinal);
            var result = Normalize(request, Envelope(original.Replace(from, to, StringComparison.Ordinal)));
            Assert.AreEqual(reason, result.Failure, from);
            Assert.IsNull(result.Series);
        }
    }

    [TestMethod]
    public void ParsesAlternateWireFormattingAndOptionalMetadata()
    {
        var snapshot = Snapshot();
        var request = Request(snapshot, Body(snapshot, Asteroid));
        var wire = Wire("asteroid")
            .Replace("HVO synthetic observer (coord@399)",
                "(user defined site below)\nCenter body name: Earth (399) {source: DE441}\nAtmos refraction: NO (AIRLESS)", StringComparison.Ordinal)
            .Replace("Rec #: 999999 (+COV)\nSoln.date: 2026-Jun-15_17:30:00",
                "Rec #: 999999 (+COV) Soln.date: 2026-Jun-15_17:30:00   # obs: 150", StringComparison.Ordinal)
            .Replace("{source: JPL#1}", "{source: jpl#1}", StringComparison.Ordinal)
            .Replace("Small-body perturbers: SB441-N16", "Small-body perts: Yes {source: SB441-N16}", StringComparison.Ordinal)
            .Replace("-113.9119818, 35.5599378, 1", "246.0880182, 35.5599378, 1.0000 {E-lon(deg),Lat(deg),Alt(km)}", StringComparison.Ordinal)
            .Replace("Planetary ephemeris: DE441\n", "", StringComparison.Ordinal)
            .Replace("2026-Nov-26 23:30:00,", "A.D. 2026-Nov-26 23:30:00.0004,", StringComparison.Ordinal)
            .Replace(",/T,", ",n.a.,", StringComparison.Ordinal)
            .Replace("EOP coverage    : DATA-BASED 1970-JAN-01 TO 2026-JUN-01. PREDICTS-> 2026-SEP-01",
                "EOP coverage: DATA-BASED 1970-JAN-01 TO 2026-JUN-01.", StringComparison.Ordinal);
        var sbdb = JsonNode.Parse(Read("providers/asteroid.sbdb.json"))!;
        sbdb["object"]!["neo"] = "Y";
        sbdb["object"]!["pha"] = "N";
        sbdb["object"]!.AsObject().Remove("fullname");
        sbdb["object"]!.AsObject().Remove("orbit_class");
        sbdb["orbit"]!["condition_code"] = "3";
        sbdb["orbit"]!["epoch"] = 2461200.5;
        sbdb["orbit"]!["not_valid_before"] = "2026-01-01T00:00:00Z";
        sbdb["orbit"]!["not_valid_after"] = "2027-01-01T00:00:00Z";
        sbdb["phys_par"] = new JsonArray(new JsonObject { ["name"] = "RMS-other", ["value"] = 5 });
        var result = SmallBodyProviderParser.Normalize(request, Envelope(wire), JsonSerializer.SerializeToUtf8Bytes(sbdb),
            Read("providers/asteroid.lookup.json"));
        Assert.IsNull(result.Failure);
        var series = result.Series!;
        Assert.AreEqual(SmallBodyElongationSide.Unknown, series.Knots[0].SolarElongationSide);
        Assert.AreEqual(SmallBodyMagnitudeModelKind.Unknown, series.Solution.MagnitudeModel!.Kind);
        Assert.AreEqual(new DateOnly(2026, 6, 1), series.Solution.HorizonsEopCoverage!.DataBasedEndDate);
        Assert.IsNull(series.Solution.HorizonsEopCoverage.PredictsEndDate);
        Assert.AreEqual(Instant("2026-01-01T00:00:00Z"), series.Solution.NotValidBeforeUtc);
        Assert.IsTrue(series.Identity.IsNeo);
        Assert.IsFalse(series.Identity.IsPha);
        Assert.AreEqual(3, series.Solution.ConditionCode);
    }

    [TestMethod]
    public void SupportsFragmentIdentityAndAlternateSbdbMetadata()
    {
        var snapshot = Snapshot();
        var request = Request(snapshot, Body(snapshot, Comet));
        var wire = Wire("comet").Replace("9999P/HVO Synthetic Comet", "9999P-C/Synthetic Fragment", StringComparison.Ordinal)
            .Replace("EOP file        : eop.261126.p270301", "", StringComparison.Ordinal)
            .Replace("EOP coverage    : DATA-BASED 1969-DEC-31 TO 2026-NOV-26. PREDICTS-> 2027-MAR-01", "", StringComparison.Ordinal)
            .Replace("A1= 1e-8 [au/d^2]", "AMRAT= 0. A1= 1e-8 A2= -2e-9 DT= 0.25", StringComparison.Ordinal)
            .Replace("DT= 0.25 [d]", "M1= 11. k1= 7.5 PHCOF= .03\nA1= 1e-8 A2= -2e-9 DT= 0.25\nM1= 11. k1= 7.5 PHCOF= .03", StringComparison.Ordinal)
            .Replace("A2= -2e-9 [au/d^2]", "", StringComparison.Ordinal)
            .Replace(",/L,", ",,", StringComparison.Ordinal);
        var sbdb = JsonNode.Parse(Read("providers/comet.sbdb.json"))!;
        var lookup = JsonNode.Parse(Read("providers/comet.lookup.json"))!;
        sbdb["object"]!["des"] = "9999P-C";
        sbdb["object"]!["kind"] = "cu";
        sbdb["object"]!["fullname"] = null;
        sbdb["object"]!["neo"] = "invalid";
        sbdb["orbit"]!["not_valid_before"] = "2026-Nov-25 00:00";
        sbdb["orbit"]!["not_valid_after"] = 2461406.5;
        sbdb["orbit"]!["covariance"] = new JsonObject();
        sbdb["phys_par"] = new JsonArray(new JsonObject { ["name"] = "M1", ["value"] = 9.2 },
            new JsonObject { ["name"] = "PC", ["value"] = "n.a." });
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Parse().Failure);
        sbdb["object"]!["neo"] = false;
        var series = Parse().Series;
        Assert.IsNotNull(series);
        Assert.AreEqual("C", series.Identity.FragmentCode);
        Assert.AreEqual("9999P-C/Synthetic Fragment", series.Identity.FullName);
        Assert.AreEqual(SmallBodyElongationSide.Unknown, series.Knots[0].SolarElongationSide);
        Assert.IsTrue(series.Solution.HasCovariance);
        Assert.IsNull(series.Solution.HorizonsEopFile);
        Assert.IsNull(series.Solution.HorizonsEopCoverage);
        Assert.AreEqual(Instant("2026-11-25T00:00:00Z"), series.Solution.NotValidBeforeUtc);
        Assert.IsGreaterThan(Instant("2026-11-27T00:00:00Z"), series.Solution.NotValidAfterUtc!.Value);
        Assert.AreEqual(9.2, series.Solution.MagnitudeModel!.TotalMagnitudeM1);
        Assert.IsNull(series.Solution.MagnitudeModel.PhaseCoefficient);
        Assert.AreEqual(7.5, series.Solution.MagnitudeModel.TotalSlopeK1);
        Assert.AreEqual(new SmallBodyModelParameter(0.25, "d"), series.Solution.NonGravitationalModel!.Dt);
        sbdb["list"] = new JsonArray();
        Assert.AreEqual(SmallBodyProviderFailure.AmbiguousDesignation, Parse().Failure);
        sbdb.AsObject().Remove("list");
        sbdb["object"]!["kind"] = "not-a-small-body";
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Parse().Failure);
        sbdb["object"]!["kind"] = "cu";
        sbdb["phys_par"]!.AsArray().Add(new JsonObject { ["name"] = "M1", ["value"] = "6" });
        Assert.AreEqual(SmallBodyProviderFailure.MalformedResponse, Parse().Failure);

        SmallBodyProviderResult Parse() => SmallBodyProviderParser.Normalize(request, Envelope(wire),
            JsonSerializer.SerializeToUtf8Bytes(sbdb), JsonSerializer.SerializeToUtf8Bytes(lookup));
    }

    [TestMethod]
    public void FastFlybyAndIndependentOscillationUseProductionCubicAndMotionGate()
    {
        using var flyby = Open("analytical/rectilinear-flyby.json");
        var model = flyby.RootElement;
        var range = Number(model, "minimumRangeAu");
        var rate = Number(model, "transverseSpeedKmPerSecond") / (range * Number(model, "astronomicalUnitKm"));
        var angularSpeed = rate * 180 / Math.PI;
        Assert.AreEqual(120, SmallBodyInterpolator.SelectStepSeconds(range, angularSpeed));
        Assert.AreEqual(3600, SmallBodyInterpolator.SelectStepSeconds(0.2, 0));
        Assert.AreEqual(900, SmallBodyInterpolator.SelectStepSeconds(0.01, 0));
        Assert.AreEqual(300, SmallBodyInterpolator.SelectStepSeconds(range, 0));
        Assert.AreEqual(60, SmallBodyInterpolator.SelectStepSeconds(range, 2.5 / 60));
        Assert.IsNull(SmallBodyInterpolator.SelectStepSeconds(range, 0.1));
        Assert.IsNull(SmallBodyInterpolator.SelectStepSeconds(0.0019999, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SmallBodyInterpolator.SelectStepSeconds(range, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SmallBodyInterpolator.SelectStepSeconds(range, double.NaN));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SmallBodyInterpolator.SelectStepSeconds(double.PositiveInfinity, 0));

        var snapshot = Snapshot();
        var source = Body(snapshot, Asteroid);
        foreach (var entry in Items(model, "steps"))
        {
            var step = entry.GetProperty("stepSeconds").GetInt32();
            var start = source.PaddedStartUtc;
            var samples = Enumerable.Range(0, 65).Select(i => source.Knots[0] with
            {
                Utc = start.AddSeconds(i * step / 2),
                AstrometricRaDeg = Ra((i / 2d - 16) * step),
                ApparentRaDeg = Ra((i / 2d - 16) * step),
                AstrometricDecDeg = 0,
                ApparentDecDeg = 0,
                RangeAu = range
            }).ToImmutableArray();
            var knots = samples.Where(static (_, index) => index % 2 == 0).ToImmutableArray();
            var actual = SmallBodyInterpolator.VerifyHalfSteps(samples, knots);
            Assert.AreEqual(Number(entry.GetProperty("alignedMidpoint"), "errorArcsec"), actual, 3e-10);
            Assert.AreEqual(step == 120, SmallBodyInterpolator.FitsStep(samples, step / 2, step));
        }

        using var oscillation = Open("analytical/oscillation.json");
        var vector = oscillation.RootElement;
        var expected = vector.GetProperty("expected");
        var request = Request(snapshot, source) with
        {
            StepSeconds = vector.GetProperty("stepSeconds").GetInt32(),
            KnotCount = Items(vector, "knotIndices").Count()
        };
        var header = Wire("asteroid").Split("$$SOE", StringSplitOptions.None)[0];
        var rows = Enumerable.Range(0, request.HalfStepIntervals + 1).Select(i =>
        {
            var utc = request.PaddedStartUtc.AddSeconds(i * request.StepSeconds / 2).ToString("yyyy-MMM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var perturbation = (i % 2 == 0 ? 0 : Math.Sin(Math.PI * i / 2) * Number(vector, "amplitudeArcsec") / 3600);
            return FormattableString.Invariant($"{utc},,,21,0,{21 + perturbation:R},0,n.a.,n.a.,1,0,112,/T,42,n.a.,n.a.");
        });
        var result = Normalize(request, Envelope(header + "$$SOE\n" + string.Join('\n', rows) + "\n$$EOE"));
        Assert.AreEqual(Text(expected, "reasonCode"), result.Failure?.ToString());
        Assert.AreEqual(2d, result.MaximumMidpointResidualArcsec!.Value, 1e-9);
        Assert.IsNull(result.Series);
        double Ra(double seconds) => (Math.Atan(seconds * rate) * 180 / Math.PI + 360) % 360;
    }

    private static SmallBodyProviderRequest Request(SmallBodySnapshot snapshot, SmallBodyEphemerisSeries body) =>
        new(body.Identity.SpkId, snapshot.Manifest.ObserverBinding, body.SeriesRetrievedUtc, body.PaddedStartUtc, body.StepSeconds, body.Knots.Length);

    private static SmallBodyProviderResult Normalize(SmallBodyProviderRequest request, ReadOnlyMemory<byte> wire, string body = "asteroid") =>
        SmallBodyProviderParser.Normalize(request, wire, Read($"providers/{body}.sbdb.json"), Read($"providers/{body}.lookup.json"));

    private static string Wire(string body)
    {
        using var document = Open($"providers/{body}.horizons.json");
        return Text(document.RootElement, "result");
    }

    private static byte[] Envelope(string wire, string version = "1.2") =>
        JsonSerializer.SerializeToUtf8Bytes(new { signature = new { version }, result = wire });
}
