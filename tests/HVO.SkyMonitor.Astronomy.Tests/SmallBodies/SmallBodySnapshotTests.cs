using System.Collections.Immutable;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy.SmallBodies;

namespace HVO.SkyMonitor.Astronomy.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
public sealed class SmallBodySnapshotTests
{
    internal const string Asteroid = "20999999";
    internal const string Comet = "999990001";
    private static readonly string FixtureRoot = FindFixtures();

    [TestMethod]
    public void SharedCanonicalizerMatchesEveryFrozenVector()
    {
        using var fixture = Open("canonical/jcs-vectors.json");
        foreach (var vector in Items(fixture.RootElement, "accepted"))
        {
            using var json = JsonDocument.Parse(Text(vector, "input"));
            var actual = Rfc8785Json.Encode(json.RootElement);
            Assert.AreEqual(Text(vector, "canonical"), Encoding.UTF8.GetString(actual), Text(vector, "id"));
            CollectionAssert.AreEqual(Convert.FromHexString(Text(vector, "utf8Hex")), actual);
            Assert.AreEqual(Text(vector, "sha256"), SmallBodySnapshotJson.Digest(actual));
            Assert.HasCount(vector.GetProperty("bytes").GetInt32(), actual);
        }
        foreach (var vector in Items(fixture.RootElement, "rejected"))
        {
            var bytes = vector.TryGetProperty("utf8Hex", out var hex)
                ? Convert.FromHexString(hex.GetString()!) : Encoding.UTF8.GetBytes(Text(vector, "input"));
            Assert.Throws<JsonException>(() =>
            {
                using var json = JsonDocument.Parse(bytes);
                _ = Rfc8785Json.Encode(json.RootElement);
            }, Text(vector, "id"));
        }
    }

    [TestMethod]
    [DataRow(1, "7A1AB6CD392C644D7A2B678A1E9346CF1F00020B220BEF9F99462279670C430C")]
    [DataRow(2, "1BA3C8AC9DAEF81380087B622D0C3F0F6430F308E4E748C4A34DA8C3D6A86DFC")]
    public void SnapshotRoundTripsExactBytesAndDigests(int version, string manifestDigest)
    {
        var originalManifest = Read($"snapshots/manifest-v{version}.json");
        var originalPayload = Read($"snapshots/payload-v{version}.json");
        var snapshot = SmallBodySnapshotJson.Read(originalManifest, originalPayload);
        var (manifest, payload) = SmallBodySnapshotJson.Write(SmallBodySnapshotJson.Create(snapshot.Manifest, snapshot.Payload));
        Assert.AreEqual(manifestDigest, snapshot.Manifest.ManifestSha256);
        Assert.AreEqual(SmallBodySnapshotJson.Digest(originalPayload), snapshot.Manifest.NormalizedPayloadSha256);
        CollectionAssert.AreEqual(originalManifest, manifest);
        CollectionAssert.AreEqual(originalPayload, payload);
        Assert.AreEqual(snapshot.Manifest.ObserverBinding, SmallBodySnapshotJson.BindObserver(
            snapshot.Manifest.ObserverBinding.ToObserverLocation(), SmallBodyHeightDatum.AssumedEllipsoidal, "loc-hvo-primary", 3));
        var comet = Body(snapshot, Comet);
        var originalComet = Body(Snapshot(), Comet);
        Assert.AreEqual(originalComet.RecordSha256, comet.RecordSha256);
        Assert.AreEqual(version == 2 ? Snapshot().Manifest.ManifestSha256 : null, comet.OriginManifestSha256);
        Assert.AreEqual(originalComet.ParserVersion, comet.ParserVersion);
        Assert.AreEqual(originalComet.NormalizerVersion, comet.NormalizerVersion);
        Assert.AreEqual(originalComet.SeriesRetrievedUtc, comet.SeriesRetrievedUtc);
        Assert.AreEqual(originalComet.ValidUntilUtc, comet.ValidUntilUtc);
        Assert.AreEqual(version == 2, comet.CarriedForward);
    }

    [TestMethod]
    public void CorruptDigestAndMismatchedPairAreRejected()
    {
        var v1 = Read("snapshots/payload-v1.json");
        var v2 = Read("snapshots/payload-v2.json");
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.Read(Read("snapshots/manifest-corrupt-payload-sha.json"), v2));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.Read(Read("snapshots/manifest-v2.json"), v1));
        RejectSeries(series => series["recordSha256"] = new string('0', 64), reseal: false);
        var manifest = JsonNode.Parse(Read("snapshots/manifest-v1.json"))!.AsObject();
        manifest["manifestSha256"] = new string('0', 64);
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.Read(Canonical(manifest), v1));
    }

    [TestMethod]
    public void RejectsNoncanonicalMalformedOversizedAndUnknownFields()
    {
        var series = Read("snapshots/series-unverified.json");
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries(ReadOnlyMemory<byte>.Empty));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries(new byte[SmallBodySnapshotJson.MaximumPayloadBytes + 1]));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries("null"u8.ToArray()));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries(Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(series))));
        var source = Encoding.UTF8.GetString(series);
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries(Encoding.UTF8.GetBytes(
            source.Replace("\"center\":", "\"center\":\"coord@399\",\"center\":", StringComparison.Ordinal))));
        RejectSeries(value => value["visible"] = true);
        RejectSeries(value => value["knots"]![0]!["detected"] = false);
        RejectSeries(value => value["solution"]!["magnitudeModel"]!["tail"] = true);
        RejectSeries(value => value.Remove("center"));
        RejectSeries(value => value["identity"] = null);
        RejectSeries(value => value["identity"]!["bodyKind"] = "asteroid");
        RejectSeries(value => value["identity"]!["bodyKind"] = 0);
        RejectSeries(value => value["paddedStartUtc"] = "2026-11-26T23:55:00+00:00");
        RejectSeries(value => value["paddedStartUtc"] = "2026-11-26T23:55:00.000Z");
        var parsed = SmallBodySnapshotJson.ReadSeries(series);
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.SealSeries(parsed with
        {
            SeriesRetrievedUtc = parsed.SeriesRetrievedUtc.ToOffset(TimeSpan.FromHours(1))
        }));
    }

    [TestMethod]
    public void ValidatesReducedPrecisionAndOptionalFields()
    {
        var snapshot = Snapshot();
        var binding = SmallBodySnapshotJson.BindObserver(new(15, 0, 0), SmallBodyHeightDatum.Ellipsoidal);
        Assert.IsNull(binding.DeploymentLocationVersion);
        Assert.IsNull(binding.DeploymentLocationId);
        var series = Body(snapshot, Comet);
        var solution = series.Solution with
        {
            SolutionDateSourceRaw = null,
            SolutionDateSourceTimeZone = null,
            SolutionDateUtc = null,
            FirstObsDateRaw = null,
            LastObsDateRaw = "1919-??-??",
            MagnitudeModel = null,
            NonGravitationalModel = new(A1: new(1e-8, "au/d^2")),
            PlanetaryEphemeris = "DE441",
            HorizonsEopFile = null,
            HorizonsEopCoverage = new(null, null, new(2027, 4, 1))
        };
        var valid = SmallBodySnapshotJson.SealSeries(series with
        {
            Solution = solution,
            SeriesRetrievedUtc = series.SeriesRetrievedUtc.AddTicks(1234500)
        });
        var bytes = SmallBodySnapshotJson.Encode(valid);
        StringAssert.Contains(Encoding.UTF8.GetString(bytes), ".12345Z", StringComparison.Ordinal);
        var decoded = SmallBodySnapshotJson.ReadSeries(bytes);
        Assert.AreEqual(valid.Solution, decoded.Solution);
        Assert.AreEqual(valid.SeriesRetrievedUtc, decoded.SeriesRetrievedUtc);
    }

    [TestMethod]
    public void ValidatesSeriesStructureAndScientificDomains()
    {
        RejectSeries(value => value["ephemerisProfile"] = "other");
        RejectSeries(value => value["center"] = "500@399");
        RejectSeries(value => value["refractionApplied"] = true);
        RejectSeries(value => value["carriedForward"] = true, reseal: false);
        RejectSeries(value => value["originManifestSha256"] = new string('A', 64), reseal: false);
        RejectSeries(value => value["stepSeconds"] = 600);
        RejectSeries(value => value["knots"]!.AsArray().RemoveAt(0));
        RejectSeries(value => value["knots"]![1]!["utc"] = "2026-11-27T00:01:00Z");
        RejectSeries(value => value["knots"]![2]!["utc"] = "2026-11-27T00:04:00Z");
        RejectSeries(value => value["knots"]![0]!["utc"] = "2026-11-26T23:55:00.5Z");
        RejectSeries(value => value["minimumRangeAu"] = 0.1);
        RejectSeries(value => value["maxVerifiedMidpointResidualArcsec"] = 0.1);
        RejectSeries(value => value["interpolationVerificationMethod"] = "HalfStepSample");
        RejectSeries(value => value["interpolationBoundVerified"] = true);
        RejectSeries(value => value["knots"]![0]!["astrometricRaDeg"] = 360);
        RejectSeries(value => value["knots"]![0]!["apparentRaDeg"] = -1);
        RejectSeries(value => value["knots"]![0]!["astrometricDecDeg"] = -91);
        RejectSeries(value => value["knots"]![0]!["apparentDecDeg"] = 91);
        RejectSeries(value => value["knots"]![0]!["rangeAu"] = 0);
        RejectSeries(value => value["knots"]![0]!["phaseAngleDeg"] = -1);
        RejectSeries(value => value["knots"]![0]!["solarElongationDeg"] = 181);
        RejectSeries(value => value["knots"]![0]!["ra3SigmaArcsec"] = -0.01);
        RejectSeries(value => value["knots"]![0]!["dec3SigmaArcsec"] = -0.01);
        RejectSeries(value => value["parserVersion"] = "");
        RejectSeries(value =>
        {
            value["interpolationVerificationMethod"] = "HalfStepSample";
            value["maxVerifiedMidpointResidualArcsec"] = 0.01;
            value["interpolationBoundVerified"] = true;
            value["knots"]![2]!["apparentRaDeg"] = 100;
        });
    }

    [TestMethod]
    public void ValidatesIdentityAndOrbitMetadata()
    {
        RejectSeries(value => value["identity"]!["authority"] = "other");
        RejectSeries(value => value["identity"]!["spkId"] = "0999990001");
        RejectSeries(value => value["identity"]!["spkId"] = "N99990001");
        RejectSeries(value => value["identity"]!["primaryDesignation"] = "");
        RejectSeries(value => value["identity"]!["fullName"] = new string('A', 129));
        RejectSeries(value => value["identity"]!["aliases"] = new JsonArray("Z", "A"));
        RejectSeries(value => value["identity"]!["aliases"] = new JsonArray("A", "A"));
        RejectSeries(value => value["identity"]!["aliases"] = new JsonArray("9999P"));
        RejectSeries(value => value["identity"]!["aliases"] = new JsonArray((JsonNode?)null));
        RejectSeries(value => value["identity"]!["shortName"] = "");
        RejectSeries(value => value["solution"]!["solutionAuthority"] = "other");
        RejectSeries(value => value["solution"]!["orbitId"] = "1");
        RejectSeries(value => value["solution"]!["orbitId"] = "JPL#");
        RejectSeries(value => value["solution"]!["solutionDateSourceTimeZone"] = "UTC");
        RejectSeries(value => value["solution"]!["solutionDateSourceRaw"] = "2026-03-08 02:30:00");
        RejectSeries(value => value["solution"]!["solutionDateSourceRaw"] = "yesterday");
        RejectSeries(value => value["solution"]!["solutionDateUtc"] = "2026-01-16T00:30:00Z");
        RejectSeries(value => value["solution"]!["firstObsDateRaw"] = "1919");
        RejectSeries(value => value["solution"]!["lastObsDateRaw"] = "1919");
        RejectSeries(value => value["solution"]!["conditionCode"] = 10);
        RejectSeries(value => value["solution"]!["dataArcDays"] = -1);
        RejectSeries(value => value["solution"]!["observationCount"] = -1);
        RejectSeries(value => value["solution"]!["residualRmsArcsec"] = -1);
        RejectSeries(value =>
        {
            value["solution"]!["notValidBeforeUtc"] = "2026-02-01T00:00:00Z";
            value["solution"]!["notValidAfterUtc"] = "2026-01-01T00:00:00Z";
        });
        RejectSeries(value => value["solution"]!["horizonsEopCoverage"]!["dataBasedStartDate"] = "2028-02-01");
        RejectSeries(value => value["solution"]!["horizonsEopCoverage"]!["predictsEndDate"] = "1900-02-01");
        RejectSeries(value => value["solution"]!["nonGravitationalModel"] = new JsonObject());
        RejectSeries(value => value["solution"]!["nonGravitationalModel"]!["A1"]!["unit"] = "");
        RejectSeries(value => value["solution"]!["planetaryEphemeris"] = "");
    }

    [TestMethod]
    public void ValidatesManifestConsistencyAndObserverBinding()
    {
        var snapshot = Snapshot(2);
        var m = snapshot.Manifest;
        var p = snapshot.Payload;
        Reject(m with { SchemaVersion = "v2" }, p);
        Reject(m, p with { SchemaVersion = "v2" });
        Reject(m with { Provider = "other" }, p);
        Reject(m with { TermsReference = "" }, p);
        Reject(m with { AttributionText = "" }, p);
        Reject(m with { WatchlistCount = 33 }, p);
        Reject(m with { RefreshedCount = 0 }, p);
        Reject(m with { RefreshedCount = 3 }, p);
        Reject(m with { CarriedForwardCount = 32 }, p);
        Reject(m with { WatchlistCount = 3 }, p);
        Reject(m, p with { Series = [] });
        Reject(m, p with { Series = [p.Series[0], p.Series[0]] });
        Reject(m, p with { Series = [p.Series[0], null!] });
        Reject(m with { ParserVersion = "different" }, p);
        Reject(m with { NormalizerVersion = "different" }, p);
        Reject(m with { HorizonsApiVersion = "different" }, p);
        Reject(m with { SbdbApiVersion = "different" }, p);
        Reject(m with { LookupApiVersion = "different" }, p);
        Reject(m with { RetrievedUtc = m.RetrievedUtc.AddSeconds(-1) }, p);
        Reject(m with { ObserverBinding = m.ObserverBinding with { ElevationMeters = 0 } }, p);
        Reject(m, p with { ObserverBinding = SmallBodySnapshotJson.BindObserver(new(0, 0, 0), SmallBodyHeightDatum.Ellipsoidal) });
        Reject(m with { FailedRefreshObjects = [m.FailedRefreshObjects[0] with { CarryForwardApplied = false }] }, p);
        Reject(m with { FailedRefreshObjects = [new(Asteroid, "failure", true)] }, p);
        Reject(m with { FailedRefreshObjects = [new("999", "failure", false)] }, p);
        Reject(m with { FailedRefreshObjects = [new("000", "", true)] }, p);
        Reject(m with { OverallValidFromUtc = m.OverallValidFromUtc.AddSeconds(1) }, p);
        Reject(m with { OverallValidUntilUtc = m.OverallValidUntilUtc.AddSeconds(-1) }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { RawBytes = 0 }] }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { HttpStatus = 700 }] }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { RawSha256 = new string('a', 64) }] }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { QuerySummary = "" }] }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { SpkId = "100" }] }, p);
        Reject(m with { RawSources = [m.RawSources[0] with { SpkId = "00" }] }, p);
        Reject(m with { RawSources = [null!] }, p);
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.BindObserver(new(91, 0, 0), SmallBodyHeightDatum.Ellipsoidal));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.BindObserver(new(0, -181, 0), SmallBodyHeightDatum.Ellipsoidal));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.BindObserver(new(0, 0, 0), SmallBodyHeightDatum.Ellipsoidal, "test"));
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.BindObserver(new(0, 0, 0), SmallBodyHeightDatum.Ellipsoidal, "test", 0));
        Assert.ThrowsExactly<ArgumentNullException>(() => SmallBodySnapshotJson.Write(null!));
    }

    private static void Reject(SmallBodyManifest manifest, SmallBodyEphemerisPayload payload) =>
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.Create(manifest, payload));

    private static void RejectSeries(Action<JsonObject> mutate, bool reseal = true)
    {
        var value = JsonNode.Parse(Read("snapshots/series-unverified.json"))!.AsObject();
        mutate(value);
        if (reseal)
        {
            var content = (JsonObject)value.DeepClone();
            foreach (var omitted in new[] { "recordSha256", "seriesRetrievedUtc", "carriedForward", "originManifestSha256" })
                content.Remove(omitted);
            value["recordSha256"] = SmallBodySnapshotJson.Digest(Canonical(content));
        }
        Assert.ThrowsExactly<JsonException>(() => SmallBodySnapshotJson.ReadSeries(Canonical(value)), value.ToJsonString());
    }

    internal static SmallBodySnapshot Snapshot(int version = 1) =>
        SmallBodySnapshotJson.Read(Read($"snapshots/manifest-v{version}.json"), Read($"snapshots/payload-v{version}.json"));

    internal static SmallBodyEphemerisSeries Body(SmallBodySnapshot snapshot, string spkId) =>
        snapshot.Payload.Series.Single(series => series.Identity.SpkId == spkId);

    internal static SmallBodySnapshot Replace(SmallBodySnapshot snapshot, SmallBodyEphemerisSeries series) =>
        SmallBodySnapshotJson.Create(snapshot.Manifest, snapshot.Payload with
        {
            Series = snapshot.Payload.Series.Select(item => item.Identity.SpkId == series.Identity.SpkId ? series : item).ToImmutableArray()
        });

    private static byte[] Canonical(JsonNode node) => Rfc8785Json.Encode(JsonSerializer.SerializeToElement(node));
    internal static byte[] Read(string file) => File.ReadAllBytes(Path.Combine(FixtureRoot, file));
    internal static JsonDocument Open(string file) => JsonDocument.Parse(Read(file));
    internal static JsonElement.ArrayEnumerator Items(JsonElement element, string name) => element.GetProperty(name).EnumerateArray();
    internal static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;
    internal static double Number(JsonElement element, string name) => element.GetProperty(name).GetDouble();
    internal static DateTimeOffset Instant(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
    internal static DateTimeOffset Instant(JsonElement element, string name) => Instant(Text(element, name));

    private static string FindFixtures()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "HVO.SkyMonitor.v9.slnx")))
                return Path.Combine(directory.FullName, "tests", "fixtures", "small-bodies", "v1");
        throw new DirectoryNotFoundException("Small-body fixtures require the solution checkout.");
    }
}
