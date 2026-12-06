using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy.MeteorShowers;

namespace HVO.SkyMonitor.Astronomy.Tests;

public sealed partial class MeteorShowerGoldenFixtureTests
{
    [TestMethod]
    public void ProductionCanonicalizerMatchesBothSkyLayerCorpora()
    {
        foreach (var vector in Array(Read(CanonicalVectors), "vectors"))
        {
            var input = String(vector, "input");
            VerifyCanonical(Parse(Encoding.UTF8.GetBytes(input)), String(vector, "expectedCanonical"),
                String(vector, "expectedUtf8Hex"), String(vector, "expectedSha256"), input);
        }

        var smallBodyVectors = Parse(File.ReadAllBytes(Path.Combine(FixtureRoot, "..", "..",
            "small-bodies", "v1", "canonical", "jcs-vectors.json")));
        foreach (var vector in Array(smallBodyVectors, "accepted"))
        {
            VerifyCanonical(Parse(Encoding.UTF8.GetBytes(String(vector, "input"))), String(vector, "canonical"),
                String(vector, "utf8Hex"), String(vector, "sha256"), String(vector, "id"));
        }
        foreach (var vector in Array(smallBodyVectors, "rejected"))
        {
            var bytes = vector.TryGetProperty("input", out var input)
                ? Encoding.UTF8.GetBytes(input.GetString()!)
                : Convert.FromHexString(String(vector, "utf8Hex"));
            Assert.Throws<JsonException>(() => Rfc8785Json.Encode(Parse(bytes)), String(vector, "id"));
        }
    }

    [TestMethod]
    public void ProductionParserVerifiesEveryAcceptedSnapshotAndRetainsProvenance()
    {
        var entries = Read(Manifest).GetProperty("files").EnumerateObject()
            .Where(entry => String(entry.Value, "kind") == "snapshot").ToArray();
        Assert.HasCount(5, entries);
        foreach (var entry in entries)
        {
            var rawSha = String(entry.Value, "sha256");
            var bytes = File.ReadAllBytes(Path.Combine(FixtureRoot, entry.Name));
            var result = MeteorShowerSnapshotParser.Parse(bytes, rawSha);
            Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, result.UnavailableReason, entry.Name);
            Assert.AreEqual(rawSha, result.RawSha256);
            Assert.IsNotNull(result.Snapshot);
            Assert.AreEqual(Path.GetFileNameWithoutExtension(entry.Name), result.Snapshot.SnapshotId);
            var fixture = Read(entry.Name);
            Assert.AreEqual(String(fixture, "snapshotSha256"), result.Snapshot.SnapshotSha256);
            var identity = fixture.GetProperty("identitySource");
            Assert.AreEqual(String(identity, "citationText"), result.Snapshot.IdentitySource.CitationText);
            Assert.AreEqual(String(identity, "sourceUrl"), result.Snapshot.IdentitySource.SourceUrl.OriginalString);
            Assert.IsNull(result.Snapshot.IdentitySource.RedistributionApprovalRef);
            Assert.AreEqual(IsNull(fixture, "activitySources"), result.Snapshot.ActivitySources is null);
            foreach (var edition in result.Snapshot.ActivitySources ?? [])
            {
                var expected = Sources(fixture).Single(source => String(source, "editionId") == edition.EditionId);
                Assert.AreEqual(String(expected, "attributionText"), edition.AttributionText);
                Assert.AreEqual(String(expected, "termsUrl"), edition.TermsUrl.OriginalString);
                Assert.IsNull(edition.RedistributionApprovalRef);
            }
        }
    }

    [TestMethod]
    public void ProductionParserAcceptsBothPublishedContractExamples()
    {
        var contractPath = Path.Combine(FixtureRoot, "..", "..", "..", "..", "docs", "contracts",
            "meteor-shower-context-v1.md");
        var examples = File.ReadAllText(contractPath).Split("```json\n").Skip(1)
            .Select(part => part[..part.IndexOf("\n```", StringComparison.Ordinal)]).ToArray();
        Assert.HasCount(2, examples);
        foreach (var example in examples)
        {
            var bytes = Encoding.UTF8.GetBytes(example);
            var result = MeteorShowerSnapshotParser.Parse(bytes, Hash(bytes));
            Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, result.UnavailableReason);
            Assert.IsNotNull(result.Snapshot);
            Assert.IsNull(result.Snapshot.IdentitySource.RedistributionApprovalRef);
            Assert.AreEqual("https://www.iaumeteordatacenter.org/", result.Snapshot.IdentitySource.SourceUrl.OriginalString);
        }
    }

    [TestMethod]
    public void ProductionParserRejectsBadDigestsDuplicatePropertiesAndOversizeInput()
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureRoot, "identity-only.json"));
        var json = Encoding.UTF8.GetString(bytes);
        var embeddedHash = String(Read("identity-only.json"), "snapshotSha256");
        var edited = Encoding.UTF8.GetBytes(json.Replace(embeddedHash, new string('A', 64), StringComparison.Ordinal));
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.SnapshotHashMismatch,
            MeteorShowerSnapshotParser.Parse(edited, Hash(edited)).UnavailableReason);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.HashMismatch,
            MeteorShowerSnapshotParser.Parse(bytes, embeddedHash).UnavailableReason);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.SizeLimitExceeded,
            MeteorShowerSnapshotParser.Parse(new byte[MeteorShowerSnapshot.MaximumBytes + 1], "").UnavailableReason);

        var duplicate = Encoding.UTF8.GetBytes(json.Insert(1, """ "snapshotId":"duplicate", """));
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.InvalidJson,
            MeteorShowerSnapshotParser.Parse(duplicate, Hash(duplicate)).UnavailableReason);
        var invalidUtf8 = Encoding.UTF8.GetBytes(json);
        invalidUtf8[System.Array.IndexOf(invalidUtf8, (byte)'H')] = 0xFF;
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.InvalidJson,
            MeteorShowerSnapshotParser.Parse(invalidUtf8, Hash(invalidUtf8)).UnavailableReason);
    }

    [TestMethod]
    [DataRow("unknownNested", """{"unexpected":2}""")]
    [DataRow("invalidRa", "360")]
    [DataRow("invalidDec", "-90.001")]
    [DataRow("wrongEquinox", "\"OfDate\"")]
    [DataRow("wrongStatusCase", "\"established\"")]
    [DataRow("unknownStatus", "0")]
    [DataRow("nonUtc", "\"2027-01-01T00:00:00+00:00\"")]
    [DataRow("nullRecord", "null")]
    [DataRow("oneSidedBounds", "1")]
    [DataRow("missingRequired", "null")]
    [DataRow("invalidReferenceLongitude", "360")]
    [DataRow("invalidPeakLongitude", "360")]
    public void ProductionParserRejectsRehashedSchemaViolations(string change, string valueJson)
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        var value = JsonNode.Parse(valueJson);
        var showers = snapshot["showers"]!.AsArray();
        var first = showers[0]!.AsObject();
        var radiant = first["referenceRadiant"]!.AsObject();
        switch (change)
        {
            case "unknownNested": radiant["extra"] = value; break;
            case "invalidRa": radiant["raDeg"] = value; break;
            case "invalidDec": radiant["decDeg"] = value; break;
            case "wrongEquinox": radiant["equinox"] = value; break;
            case "wrongStatusCase":
            case "unknownStatus": first["status"] = value; break;
            case "nonUtc": snapshot["generatedUtc"] = value; break;
            case "nullRecord": showers[0] = null; break;
            case "oneSidedBounds": showers[1]!["nominalActivity"]!["activeStartSolarLonDeg"] = value; break;
            case "missingRequired": first.Remove("status"); break;
            case "invalidReferenceLongitude": radiant["referenceSolarLongitudeDeg"] = value; break;
            case "invalidPeakLongitude": showers[1]!["nominalActivity"]!["peakSolarLonDeg"] = value; break;
            default: Assert.Fail(change); break;
        }

        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("showers", "nominalActivity")]
    [DataRow("removedShowers", "supersededByIauNumber")]
    public void ProductionParserRequiresExplicitNullableKeys(string collection, string property)
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        var record = snapshot[collection]![0]!.AsObject();
        record[property] = null;
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, ParseRehashedSnapshot(snapshot).UnavailableReason);

        Assert.IsTrue(record.Remove(property));
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("schemaVersion", "hvo-meteor-showers-v2")]
    [DataRow("snapshotId", " ")]
    public void ProductionParserRejectsInvalidSnapshotMetadata(string property, string value)
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        snapshot[property] = value;
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserEnforcesSnapshotIdLength()
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        snapshot["snapshotId"] = new string('x', 64);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, ParseRehashedSnapshot(snapshot).UnavailableReason);

        snapshot["snapshotId"] = new string('x', 65);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("sourceUrl", "ftp://example.org/identity")]
    [DataRow("mdcRawSha256", "invalid-hash")]
    public void ProductionParserRejectsInvalidIdentitySource(string property, string value)
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        snapshot["identitySource"]![property] = value;
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("showers")]
    [DataRow("removedShowers")]
    public void ProductionParserEnforcesRecordCountLimit(string property)
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        var records = new JsonArray();
        var template = snapshot[property]![0]!;
        snapshot[property] = records;
        for (var index = 0; index < 1500; index++)
        {
            var record = template.DeepClone();
            record["iauNumber"] = 100000 + index;
            record["iauCode"] = $"{(char)('A' + index / 676)}{(char)('A' + index / 26 % 26)}{(char)('A' + index % 26)}";
            records.Add(record);
        }
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, ParseRehashedSnapshot(snapshot).UnavailableReason);

        var extra = template.DeepClone();
        extra["iauNumber"] = 101500;
        extra["iauCode"] = "ZZZ";
        records.Add(extra);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("iauCode", "\"NUL\"")]
    [DataRow("iauNumber", "99001")]
    [DataRow("iauNumber", "99000")]
    public void ProductionParserRejectsDuplicateOrUnsortedActiveIdentities(string property, string valueJson)
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        snapshot["showers"]![1]![property] = JsonNode.Parse(valueJson);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("iauNumber", "10")]
    [DataRow("iauCode", "\"ret\"")]
    [DataRow("formerName", "\"\"")]
    [DataRow("removedNote", "\"\"")]
    [DataRow("supersededByIauNumber", "0")]
    public void ProductionParserRejectsInvalidTombstone(string property, string valueJson)
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        snapshot["removedShowers"]![0]![property] = JsonNode.Parse(valueJson);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsUnsortedTombstones()
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        var removed = snapshot["removedShowers"]!.AsArray();
        var earlier = removed[0]!.DeepClone();
        earlier["iauNumber"] = 98999;
        earlier["iauCode"] = "OLD";
        removed.Add(earlier);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("sourceUrl", "ftp://example.org/2026")]
    [DataRow("sourceUrl", "https://user@example.org/2026")]
    [DataRow("attributionText", " ")]
    [DataRow("validFromUtc", "2027-01-15T00:00:00Z")]
    public void ProductionParserRejectsInvalidActivitySource(string property, string value)
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        snapshot["activitySources"]![0]![property] = value;
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsMoreThanTwoActivitySources()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        var sources = snapshot["activitySources"]!.AsArray();
        var third = sources[1]!.DeepClone();
        third["editionId"] = "synthetic-2028";
        third["editionYear"] = 2028;
        sources.Add(third);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsUnsortedActivitySources()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        var sources = snapshot["activitySources"]!.AsArray();
        var earlier = sources[0];
        sources.RemoveAt(0);
        sources.Add(earlier);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsForecastsWithoutActivitySources()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        snapshot["activitySources"] = null;
        AssertRehashedSnapshotRejected(snapshot, MeteorShowerSnapshotUnavailableReason.UnmatchedEdition);
    }

    [TestMethod]
    public void ProductionParserEnforcesTotalForecastCountLimit()
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        var forecasts = snapshot["showers"]![1]!["annualForecasts"]!.AsArray();
        var fourth = forecasts[2]!.DeepClone();
        fourth["occurrenceYear"] = 2028;
        fourth["windowStartUtc"] = "2028-01-02T00:00:00Z";
        fourth["windowEndUtc"] = "2028-01-12T00:00:00Z";
        fourth["peakUtc"] = "2028-01-04T00:00:00Z";
        forecasts.Add(fourth);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, ParseRehashedSnapshot(snapshot).UnavailableReason);

        var fifth = fourth.DeepClone();
        fifth["occurrenceYear"] = 2029;
        forecasts.Add(fifth);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsMoreThanTwoForecastsForOneEdition()
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        var forecasts = snapshot["showers"]![1]!["annualForecasts"]!.AsArray();
        var thirdForEdition = forecasts[1]!.DeepClone();
        thirdForEdition["occurrenceYear"] = 2028;
        forecasts.Add(thirdForEdition);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsDuplicateEditionOccurrence()
    {
        var snapshot = ReadSnapshotJson("annual-dual.json");
        snapshot["showers"]![1]!["annualForecasts"]![1]!["occurrenceYear"] = 2026;
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsUnsortedForecasts()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        var forecasts = snapshot["showers"]![0]!["annualForecasts"]!.AsArray();
        var earlier = forecasts[0];
        forecasts.RemoveAt(0);
        forecasts.Add(earlier);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow("windowEndUtc", "\"2026-12-30T00:00:00Z\"")]
    [DataRow("validUntilUtc", "\"2025-11-30T00:00:00Z\"")]
    [DataRow("peakUncertaintyHours", "-1")]
    [DataRow("peakUncertaintySolarLongitudeDeg", "-1")]
    [DataRow("idealizedZhrNominal", "-1")]
    [DataRow("idealizedZhrMin", "-1")]
    [DataRow("idealizedZhrMax", "-1")]
    [DataRow("notes", "\"<b>\"")]
    public void ProductionParserRejectsInvalidForecastField(string property, string valueJson)
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        snapshot["showers"]![0]!["annualForecasts"]![0]![property] = JsonNode.Parse(valueJson);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsInvertedZhrRange()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        var forecast = snapshot["showers"]![0]!["annualForecasts"]![0]!;
        forecast["idealizedZhrMin"] = 30;
        forecast["idealizedZhrMax"] = 20;
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    public void ProductionParserEnforcesForecastNotesLength()
    {
        var snapshot = ReadSnapshotJson("annual-cutoff.json");
        var forecast = snapshot["showers"]![0]!["annualForecasts"]![0]!;
        forecast["notes"] = new string('x', 280);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, ParseRehashedSnapshot(snapshot).UnavailableReason);

        forecast["notes"] = new string('x', 281);
        AssertRehashedSnapshotRejected(snapshot);
    }

    [TestMethod]
    [DataRow('a')]
    [DataRow('G')]
    public void ProductionParserRejectsNonCanonicalSnapshotHash(char character)
    {
        var snapshot = ReadSnapshotJson("identity-only.json");
        snapshot["snapshotSha256"] = new string(character, 64);
        var bytes = Encoding.UTF8.GetBytes(snapshot.ToJsonString());
        var result = MeteorShowerSnapshotParser.Parse(bytes, Hash(bytes));
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.InvalidSchema, result.UnavailableReason);
        Assert.IsNull(result.Snapshot);
    }

    [TestMethod]
    public void ProductionParserRejectsNullSnapshotRoot()
    {
        var bytes = "null"u8.ToArray();
        var result = MeteorShowerSnapshotParser.Parse(bytes, Hash(bytes));
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.InvalidSchema, result.UnavailableReason);
        Assert.IsNull(result.Snapshot);
    }

    [TestMethod]
    public void ProductionOccurrenceSelectorMatchesFrozenWindowsModesAndFallbacks()
    {
        foreach (var vector in Array(Read(Occurrences), "cases"))
        {
            var id = String(vector, "id");
            var query = Utc(vector, "queryUtc");
            var snapshot = ReadProductionSnapshot(String(vector, "snapshot"));
            var result = MeteorShowerOccurrenceEvaluator.Evaluate(snapshot, query, includeWorking: true,
                lookahead: TimeSpan.FromDays(Int(vector, "lookaheadDays")))
                .Single(activity => activity.Shower.IauCode == String(vector, "iauCode"));
            Assert.AreEqual(String(vector, "expectedMode"), result.Mode.ToString(), id);
            var expected = Array(vector, "expectedDecisions");
            Assert.HasCount(expected.Length, result.Forecasts, id);
            for (var index = 0; index < expected.Length; index++)
            {
                var actual = result.Forecasts[index];
                Assert.AreEqual(String(expected[index], "editionId"), actual.Forecast.EditionId, id);
                Assert.AreEqual(Int(expected[index], "occurrenceYear"), actual.Forecast.OccurrenceYear, id);
                Assert.AreEqual(String(expected[index], "decision"), actual.Decision.ToString(), id);
            }
            if (vector.TryGetProperty("expectedForecast", out var forecast))
            {
                VerifyProductionForecast(forecast, result.Forecasts.Single(item => item.IsListed).Forecast, id);
                Assert.IsNull(result.FindNominalPeakUtc(query.Year), id);
            }
            if (vector.TryGetProperty("expectedFallback", out var fallback))
            {
                Assert.AreEqual(OptionalUtc(fallback, "derivedPeakUtc"), result.FindNominalPeakUtc(query.Year), id);
                Assert.AreEqual((bool?)null, MeteorShowerSolarLongitudeEvaluator.IsActive(result.Shower.NominalActivity,
                    MeteorShowerSolarLongitudeEvaluator.LongitudeAt(query)), id);
                Assert.IsFalse(result.Forecasts.Any(item => item.IsListed), id);
            }
        }
    }

    [TestMethod]
    public void ProductionOccurrenceSelectorFiltersWorkingRecordsAndKeepsRemovedTombstone()
    {
        var statuses = Read(Occurrences).GetProperty("statuses");
        var snapshot = ReadProductionSnapshot(String(statuses, "snapshot"));
        foreach (var includeWorking in new[] { false, true })
        {
            var result = MeteorShowerOccurrenceEvaluator.Evaluate(snapshot, Utc(statuses, "queryUtc"), includeWorking);
            var expected = Array(statuses, includeWorking ? "optInCodes" : "defaultCodes").Select(code => code.GetString()).ToArray();
            CollectionAssert.AreEqual(expected, result.Where(activity => activity.Forecasts.Any(item => item.IsListed))
                .Select(activity => activity.Shower.IauCode).ToArray());
            Assert.IsFalse(result.Any(activity => activity.Shower.IauCode == String(statuses, "removedCode")));
        }
        var removed = snapshot.RemovedShowers.Single(tombstone => tombstone.IauCode == String(statuses, "removedCode"));
        Assert.AreEqual(String(statuses, "removedName"), removed.FormerName);
        Assert.AreEqual(String(statuses, "removedNote"), removed.RemovedNote);
        Assert.AreEqual(snapshot.Showers.Single(shower => shower.IauCode == String(statuses, "supersededByCode")).IauNumber,
            removed.SupersededByIauNumber);
    }

    [TestMethod]
    public void ProductionOccurrenceSelectorResolvesOrdinalTiesAfterDiscardingPastOccurrences()
    {
        var snapshot = ReadProductionSnapshot("annual-cutoff.json");
        var query = Utc(Read(Occurrences).GetProperty("statuses"), "queryUtc");
        var earlier = snapshot.ActivitySources!.Value[0];
        var later = snapshot.ActivitySources.Value[1] with { EditionYear = earlier.EditionYear };
        var shower = snapshot.Showers.Single();
        var first = shower.AnnualForecasts[0] with { WindowStartUtc = query.AddDays(-1), WindowEndUtc = query.AddDays(1) };
        var second = shower.AnnualForecasts[1] with
        {
            EditionYear = earlier.EditionYear,
            WindowStartUtc = query.AddDays(1),
            WindowEndUtc = query.AddDays(2)
        };
        snapshot = snapshot with { ActivitySources = [earlier, later], Showers = [shower with { AnnualForecasts = [first, second] }] };

        var decisions = MeteorShowerOccurrenceEvaluator.Evaluate(snapshot, query).Single().Forecasts;
        Assert.AreEqual(MeteorShowerForecastDecision.Superseded, decisions[0].Decision);
        Assert.AreEqual(MeteorShowerForecastDecision.Upcoming, decisions[1].Decision);

        snapshot = snapshot with { Showers = [shower with { AnnualForecasts = [first, second with { WindowEndUtc = query, WindowStartUtc = query.AddDays(-1) }] }] };
        decisions = MeteorShowerOccurrenceEvaluator.Evaluate(snapshot, query).Single().Forecasts;
        Assert.AreEqual(MeteorShowerForecastDecision.Active, decisions[0].Decision);
        Assert.AreEqual(MeteorShowerForecastDecision.Past, decisions[1].Decision);
    }

    [TestMethod]
    public void ProductionParserAndRuntimeRejectTheFrozenInvalidEditionCases()
    {
        foreach (var vector in Array(Read(Occurrences), "rejected"))
        {
            var file = String(vector, "snapshot");
            var bytes = File.ReadAllBytes(Path.Combine(FixtureRoot, file));
            var result = MeteorShowerSnapshotParser.Parse(bytes, Hash(bytes));
            Assert.AreEqual(String(vector, "importReason"), result.UnavailableReason.ToString(), file);
            Assert.IsNull(result.Snapshot, file);

            var inconsistent = MeteorShowerSnapshotParser.Deserialize(bytes);
            Assert.IsNotNull(inconsistent, file);
            var evaluation = MeteorShowerOccurrenceEvaluator.Evaluate(inconsistent, Utc(vector, "queryUtc"), includeWorking: true)
                .Single(activity => activity.Shower.IauCode == String(vector, "iauCode"));
            Assert.AreEqual(String(vector, "stage1Reason"), evaluation.Forecasts.Single().Decision.ToString(), file);
            Assert.IsFalse(evaluation.Forecasts.Any(item => item.IsListed), file);
        }
    }

    [TestMethod]
    public void ProductionOccurrenceSelectorRejectsEmptyEffectiveValidity()
    {
        var snapshot = ReadProductionSnapshot("annual-cutoff.json");
        var source = snapshot.ActivitySources!.Value[0];
        var shower = snapshot.Showers.Single();
        var forecast = shower.AnnualForecasts[0] with
        {
            ValidFromUtc = source.ValidUntilUtc,
            ValidUntilUtc = source.ValidUntilUtc.AddDays(1)
        };
        var inconsistent = snapshot with { ActivitySources = [source], Showers = [shower with { AnnualForecasts = [forecast] }] };

        var result = MeteorShowerOccurrenceEvaluator.Evaluate(inconsistent, source.ValidUntilUtc).Single();
        var evaluation = result.Forecasts.Single();
        Assert.AreEqual(MeteorShowerForecastDecision.EmptyEffectiveValidity, evaluation.Decision);
        Assert.IsFalse(evaluation.IsListed);
        Assert.AreEqual(MeteorShowerActivityMode.AnnualForecastExpired, result.Mode);
    }

    [TestMethod]
    public void ProductionParserAndEvaluatorDistinguishCorruptionAndExpiredForecasts()
    {
        foreach (var vector in Array(Read(Observing), "availability"))
        {
            var id = String(vector, "id");
            var path = Path.Combine(FixtureRoot, String(vector, "snapshot"));
            var expected = String(vector, "expectedStatus");
            if (expected == "Absent")
            {
                Assert.IsFalse(File.Exists(path), id);
                continue;
            }
            var result = MeteorShowerSnapshotParser.Parse(File.ReadAllBytes(path), String(vector, "expectedRawSha256"));
            if (expected is "InvalidJson" or "HashMismatch")
            {
                Assert.IsNull(result.Snapshot, id);
                Assert.AreEqual(expected, result.UnavailableReason.ToString(), id);
                continue;
            }
            Assert.IsNotNull(result.Snapshot, id);
            Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, result.UnavailableReason, id);
            var activity = MeteorShowerOccurrenceEvaluator.Evaluate(result.Snapshot, Utc(vector, "queryUtc"));
            Assert.IsNotEmpty(activity, id);
            Assert.AreEqual(expected == "AnnualForecastExpired",
                activity.All(shower => shower.Mode == MeteorShowerActivityMode.AnnualForecastExpired), id);
        }
    }

    [TestMethod]
    public void ProductionSolarLongitudeAndDriftMatchFrozenEquinoxAndPolarCases()
    {
        var fixture = Read(Observing).GetProperty("solar");
        var snapshot = ReadProductionSnapshot(String(fixture, "snapshot"));
        var shower = snapshot.Showers.Single(record => record.IauCode == String(fixture, "iauCode"));
        Assert.AreEqual(MeteorShowerSolarLongitudeEvaluator.Model, String(fixture, "model"));
        foreach (var vector in Array(fixture, "ephemeris"))
        {
            var longitude = MeteorShowerSolarLongitudeEvaluator.LongitudeAt(Utc(vector, "queryUtc"));
            Assert.AreEqual(Number(vector, "longitudeDeg"), longitude, 1e-9);
            Assert.AreEqual(vector.GetProperty("expectedActive").GetBoolean(),
                MeteorShowerSolarLongitudeEvaluator.IsActive(shower.NominalActivity, longitude));
        }
        foreach (var vector in Array(fixture, "boundaries"))
        {
            Assert.AreEqual(vector.GetProperty("expectedActive").GetBoolean(),
                MeteorShowerSolarLongitudeEvaluator.IsActive(shower.NominalActivity, Number(vector, "longitudeDeg")));
        }
        foreach (var vector in Array(fixture, "drift"))
        {
            var record = snapshot.Showers.Single(record => record.IauCode == String(vector, "iauCode"));
            var direction = MeteorShowerRadiantEvaluator.DirectionAtLongitude(record, Number(vector, "longitudeDeg"));
            Assert.AreEqual(Number(vector, "expectedRaDeg"), direction.J2000.RightAscensionHours * 15, 1e-10);
            Assert.AreEqual(Number(vector, "expectedDecDeg"), direction.J2000.DeclinationDegrees, 1e-10);
            Assert.AreEqual(String(vector, "expectedBasis"), direction.DriftBasis.ToString());
        }
    }

    [TestMethod]
    [DataRow(2027, -500)]
    [DataRow(2028, -500)]
    [DataRow(2028, 0)]
    public void ProductionNominalPeakRoundsToFirstSecondOfCivilYear(int year, int offsetMilliseconds)
    {
        var januaryFirst = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var activity = NominalActivityWithPeakAt(januaryFirst.AddMilliseconds(offsetMilliseconds));

        Assert.AreEqual(januaryFirst, activity.FindNominalPeakUtc(year));
    }

    [TestMethod]
    public void ProductionNominalPeakReturnsNullForYearWithoutCrossing()
    {
        // The preceding crossing is in December 2026. This crossing rounds to January 2028.
        var activity = NominalActivityWithPeakAt(new DateTimeOffset(2027, 12, 31, 23, 59, 59, 500, TimeSpan.Zero));

        Assert.IsNull(activity.FindNominalPeakUtc(2027));
    }

    [TestMethod]
    [DataRow(-0.01)]
    [DataRow(360.0)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    public void ProductionIsActiveRejectsInvalidLongitude(double longitudeDeg)
    {
        var error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => MeteorShowerSolarLongitudeEvaluator.IsActive(null, longitudeDeg));
        Assert.AreEqual("longitudeDeg", error.ParamName);
    }

    [TestMethod]
    public void ProductionRadiantReducesOverflowingFiniteRaDrift()
    {
        var original = ReadProductionSnapshot("identity-only.json").Showers[1];
        var shower = original with
        {
            ReferenceRadiant = new MeteorShowerReferenceRadiant(15, -5, 0, "J2000"),
            NominalActivity = original.NominalActivity! with { ActiveStartSolarLonDeg = 0, ActiveEndSolarLonDeg = 10 },
            RadiantDrift = new MeteorShowerRadiantDrift(double.MaxValue, double.MaxValue)
        };

        var direction = MeteorShowerRadiantEvaluator.DirectionAtLongitude(shower, 3);

        // The coefficient leaves 8 modulo 120, so the 3-degree solar step adds 24 degrees of RA.
        Assert.AreEqual(39d / 15, direction.J2000.RightAscensionHours, 1e-12);
        Assert.AreEqual(90d, direction.J2000.DeclinationDegrees);
        Assert.AreEqual(MeteorShowerRadiantDriftBasis.LinearSolarLongitudeDrift, direction.DriftBasis);
    }

    [TestMethod]
    public void ProductionRadiantMatchesFrozenGeometricDirectionsAndHorizonForBothHemispheres()
    {
        var fixture = Read(Observing);
        foreach (var vector in Array(fixture, "radiants"))
        {
            var id = String(vector, "id");
            var site = fixture.GetProperty("sites").GetProperty(String(vector, "site"));
            var observer = new ObserverLocation(Number(site, "latitudeDegrees"), Number(site, "longitudeDegrees"),
                Number(site, "elevationMeters"));
            var snapshot = ReadProductionSnapshot(String(vector, "snapshot"));
            var shower = snapshot.Showers.Single(record => record.IauCode == String(vector, "iauCode"));
            var actual = MeteorShowerRadiantEvaluator.Evaluate(shower, Utc(vector, "queryUtc"), observer);
            var expected = vector.GetProperty("expected");
            Assert.AreEqual(Number(expected, "raHours"), actual.Direction.J2000.RightAscensionHours, 5e-10, id);
            Assert.AreEqual(Number(expected, "ofDateRaHours"), actual.MeanOfDate.RightAscensionHours, 5e-10, id);
            Assert.AreEqual(Number(expected, "ofDateDecDeg"), actual.MeanOfDate.DeclinationDegrees, 5e-7, id);
            Assert.AreEqual(Number(expected, "altitudeDeg"), actual.Geometric.AltitudeDegrees, 5e-7, id);
            Assert.AreEqual(Number(expected, "azimuthDeg"), actual.Geometric.AzimuthDegrees, 5e-7, id);
            Assert.AreEqual(String(expected, "driftBasis"), actual.Direction.DriftBasis.ToString(), id);
            Assert.AreEqual(String(expected, "horizon"), actual.Visibility.ToString(), id);
        }
    }

    private static void VerifyCanonical(JsonElement value, string canonical, string hex, string digest, string id)
    {
        var bytes = Rfc8785Json.Encode(value);
        Assert.AreEqual(canonical, Encoding.UTF8.GetString(bytes), id);
        Assert.AreEqual(hex, Convert.ToHexStringLower(bytes), id);
        Assert.AreEqual(digest, Hash(bytes), id);
    }

    private static MeteorShowerActivity NominalActivityWithPeakAt(DateTimeOffset crossing)
    {
        var shower = ReadProductionSnapshot("identity-only.json").Showers[1];
        var nominal = shower.NominalActivity! with { PeakSolarLonDeg = MeteorShowerSolarLongitudeEvaluator.LongitudeAt(crossing) };
        return new(shower with { NominalActivity = nominal }, MeteorShowerActivityMode.IdentityRadiantOnly, []);
    }

    private static JsonObject ReadSnapshotJson(string file) =>
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(FixtureRoot, file)))!.AsObject();

    private static MeteorShowerSnapshotReadResult ParseRehashedSnapshot(JsonObject snapshot)
    {
        var unhashed = JsonSerializer.SerializeToElement(snapshot);
        snapshot["snapshotSha256"] = Hash(MeteorShowerFixtureCanonicalJson.Encode(unhashed, "snapshotSha256"));
        var bytes = Encoding.UTF8.GetBytes(snapshot.ToJsonString());
        return MeteorShowerSnapshotParser.Parse(bytes, Hash(bytes));
    }

    private static void AssertRehashedSnapshotRejected(JsonObject snapshot,
        MeteorShowerSnapshotUnavailableReason reason = MeteorShowerSnapshotUnavailableReason.InvalidSchema)
    {
        var result = ParseRehashedSnapshot(snapshot);
        Assert.AreEqual(reason, result.UnavailableReason);
        Assert.IsNull(result.Snapshot);
    }

    private static MeteorShowerSnapshot ReadProductionSnapshot(string file)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureRoot, file));
        var result = MeteorShowerSnapshotParser.Parse(bytes, String(Read(Manifest).GetProperty("files").GetProperty(file), "sha256"));
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.None, result.UnavailableReason, file);
        Assert.IsNotNull(result.Snapshot, file);
        return result.Snapshot;
    }

    private static DateTimeOffset? OptionalUtc(JsonElement obj, string name) => IsNull(obj, name) ? null : Utc(obj, name);

    private static double? OptionalNumber(JsonElement obj, string name) => IsNull(obj, name) ? null : Number(obj, name);

    private static int? OptionalInt(JsonElement obj, string name) => IsNull(obj, name) ? null : Int(obj, name);

    private static void VerifyProductionForecast(JsonElement expected, MeteorShowerAnnualForecast actual, string id)
    {
        Assert.AreEqual(Utc(expected, "windowStartUtc"), actual.WindowStartUtc, id);
        Assert.AreEqual(Utc(expected, "windowEndUtc"), actual.WindowEndUtc, id);
        Assert.AreEqual(OptionalUtc(expected, "peakUtc"), actual.PeakUtc, id);
        Assert.AreEqual(String(expected, "peakTimeSource"), actual.PeakTimeSource.ToString(), id);
        Assert.AreEqual(OptionalUtc(expected, "peakWindowStartUtc"), actual.PeakWindowStartUtc, id);
        Assert.AreEqual(OptionalUtc(expected, "peakWindowEndUtc"), actual.PeakWindowEndUtc, id);
        Assert.AreEqual(OptionalNumber(expected, "peakUncertaintyHours"), actual.PeakUncertaintyHours, id);
        Assert.AreEqual(OptionalNumber(expected, "peakUncertaintySolarLongitudeDeg"), actual.PeakUncertaintySolarLongitudeDeg, id);
        Assert.AreEqual(String(expected, "peakProfile"), actual.PeakProfile.ToString(), id);
        Assert.AreEqual(String(expected, "activityConfidence"), actual.ActivityConfidence.ToString(), id);
        Assert.AreEqual(OptionalInt(expected, "idealizedZhrNominal"), actual.IdealizedZhrNominal, id);
        Assert.AreEqual(OptionalInt(expected, "idealizedZhrMin"), actual.IdealizedZhrMin, id);
        Assert.AreEqual(OptionalInt(expected, "idealizedZhrMax"), actual.IdealizedZhrMax, id);
        Assert.AreEqual(String(expected, "idealizedZhrQualifier"), actual.IdealizedZhrQualifier, id);
    }
}
