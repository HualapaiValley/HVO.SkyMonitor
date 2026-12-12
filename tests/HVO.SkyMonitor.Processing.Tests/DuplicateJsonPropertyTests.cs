using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Processing.Tests;

[TestClass]
[TestCategory("Unit")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class DuplicateJsonPropertyTests
{
    // Wire digests and domain identities captured before extraction at e6399c1518b6.
    private const string Graph = """
        {"name":"graph","nodes":[],"revision":"1","schemaVersion":"hvo-processing-graph-v1","sources":[{"id":"a","outputs":[]},{"id":"b","outputs":[]}]}
        """;

    private const string DuplicateMessage = "Processing graph JSON contains a duplicate property.";
    private const string SurrogateMessage = "Cannot read incomplete UTF-16 JSON text as string with missing low surrogate.";

    [TestMethod]
    public void EnvironmentalFactPreservesCaseDistinctProviderParametersAndSiblingReuse()
    {
        using var parameters = JsonDocument.Parse("""{"samples":[{"v":1,"V":2},{"v":3}]}""");
        var now = new DateTimeOffset(2026, 1, 15, 6, 0, 0, TimeSpan.Zero);
        var fact = new EnvironmentalObservationFactV1(
            EnvironmentalObservationSchemaVersions.V3,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            new("weather", "station", "1", EnvironmentalObservationSourceKind.Imported,
                new(new("weather", "1"), parameters.RootElement, CaptureContractJson.ComputeCanonicalJsonSha256(parameters.RootElement))),
            now, null, null, now, now.AddMinutes(10), now.AddMinutes(5),
            new(EnvironmentalObservationKind.RelativeHumidity, EnvironmentalObservationUnit.Percent, 45, null, EnvironmentalObservationQuality.Good),
            []);
        var bytes = EnvironmentalObservationFactJson.Serialize(fact);
        var parsed = EnvironmentalObservationFactJson.Parse(Pad(bytes, 65_536));

        Assert.AreEqual(new EnvironmentalObservationValidationResult(true, null, null), parsed.Validation);
        Assert.IsNotNull(parsed.Fact);
        Assert.AreEqual(EnvironmentalObservationSourceKind.Imported, parsed.Fact.Source.Kind);
        Assert.AreEqual("""{"samples":[{"V":2,"v":1},{"v":3}]}""", parsed.Fact.Source.Provenance.Parameters.GetRawText());
        AssertWire(bytes, EnvironmentalObservationFactJson.Serialize(parsed.Fact),
            "4EAB17726DC4BBE4E4596CABF21962DB9EEE9392980A3946B0A222548A4CAEDF");
        Assert.AreEqual("88253D3CB69A48BE00B0C58277AC0DD5045134014A03997F91A3DB78C5C0E010",
            EnvironmentalObservationFactJson.ComputeContentSha256(parsed.Fact));
        Assert.AreEqual("D01B323CEFF1D0F8CDBD0DE7FC35D02D745F4D04E9F030E28F87356E0EE86F6B",
            EnvironmentalObservationFactJson.ComputeSourceIdentitySha256(parsed.Fact));
        Assert.AreEqual("22A6E847B971F1BBE19798290AA277E289121481CFCCA54F41863E282A5E4ED1",
            EnvironmentalObservationFactJson.ComputeSourceContentSha256(parsed.Fact));

        var unsupported = Encoding.UTF8.GetString(bytes).Replace(fact.SchemaVersion, "bad", StringComparison.Ordinal);
        AssertFactFailure(Encoding.UTF8.GetBytes(unsupported), "environment.unsupported-schema", "SchemaVersion");
        var duplicate = unsupported.Replace("\"v\":3", """ "v":3,"\u0076":4 """, StringComparison.Ordinal);
        AssertFactFailure(Encoding.UTF8.GetBytes(duplicate), "environment.invalid-json", "$");
        AssertFactFailure(Pad(Encoding.UTF8.GetBytes(duplicate), 65_537), "environment.payload-too-large", "$");
    }

    [TestMethod]
    public void TransientDeliveryPreservesNestedEvidenceAndReceiptIdentities()
    {
        var candidate = TransientTestData.CreateCandidate();
        var submission = new TransientCandidateSubmissionEnvelopeV1(
            TransientCandidateSubmissionEnvelopeV1.CurrentSchemaVersion, candidate.CandidateId, candidate.EventId,
            candidate, new string('A', 64), "profile", "0713D3BBCBD32FD5E3AEEAD05A071E1463E9D2B13DA279C277AD3CF54FC41BA3");
        var acknowledgement = new TransientCandidateSubmissionAcknowledgementV1(
            TransientCandidateSubmissionAcknowledgementV1.CurrentSchemaVersion, candidate.CandidateId, candidate.EventId,
            submission.SubmissionIdentitySha256, TransientTestData.Epoch, TransientCandidateSubmissionDisposition.Accepted);
        var transientEvent = TransientTestData.CreateEvent();
        var receipt = new TransientFinalizationReceiptV1(
            TransientFinalizationReceiptV1.CurrentSchemaVersion, transientEvent.Observations[0].Extraction.OriginatingCandidateId!.Value,
            transientEvent.EventId, transientEvent, "B14FEB524660830234E95D4541F91EB41163A871009FE3B2434485A78921A234");

        var parsed = AssertDelivery(submission, TransientCandidateDeliveryJson.Serialize, TransientCandidateDeliveryJson.ParseSubmission,
            1_056_768, "8A664C7ACEDDA67E8B09FE22E2E9247915F719B576D6CCE5B888FDD14811CED6");
        var ack = AssertDelivery(acknowledgement, TransientCandidateDeliveryJson.Serialize, TransientCandidateDeliveryJson.ParseAcknowledgement,
            4_096, "AF9D240FEE74C58F39AB1688F0B4962BF7E299C09EEBB287FB50EC99B5548481");
        var finalized = AssertDelivery(receipt, TransientCandidateDeliveryJson.Serialize, TransientCandidateDeliveryJson.ParseFinalization,
            4_198_400, "B891C61AB9AD2013799748E2FE0B45C50617D91A09C711D4B16806447E929327");

        Assert.AreEqual(acknowledgement, ack);
        Assert.AreEqual(submission.SubmissionIdentitySha256, TransientCandidateDeliveryJson.ComputeSubmissionIdentitySha256(parsed));
        Assert.AreEqual(receipt.ReceiptIdentitySha256, TransientCandidateDeliveryJson.ComputeFinalizationIdentitySha256(finalized));
        Assert.AreEqual(2, finalized.Event.Observations.Count);
    }

    [TestMethod]
    public void GraphAcceptsSiblingReuseAndKeepsItsOwnSchemaAndSizeDiagnostics()
    {
        var bytes = Encoding.UTF8.GetBytes(Graph);
        var parsed = ProcessingGraphJson.Parse(Pad(bytes, 2_097_152));

        Assert.IsEmpty(parsed.Diagnostics);
        Assert.IsNotNull(parsed.Definition);
        Assert.AreEqual("a", parsed.Definition.Sources[0].Id);
        Assert.AreEqual("b", parsed.Definition.Sources[1].Id);
        CollectionAssert.AreEqual(bytes, ProcessingGraphJson.SerializeCanonical(parsed.Definition));
        Assert.AreEqual("E394BEC0073365576A2AA52EE744D8EA525EF4DD82AFD60C474E53EF82AD1BD5",
            ProcessingGraphJson.ComputeDefinitionIdentity(parsed.Definition));

        var unsupported = Graph.Replace("hvo-processing-graph-v1", "bad", StringComparison.Ordinal);
        AssertGraphFailure(Encoding.UTF8.GetBytes(unsupported),
            new("processing.graph.unsupported-schema", "schemaVersion", "Processing graph schema 'bad' is unsupported."));
        var duplicate = Encoding.UTF8.GetBytes(unsupported.Insert(1, "\"NAME\":\"other\","));
        AssertGraphFailure(duplicate, new("processing.graph.invalid-json", "$.name", DuplicateMessage));
        AssertGraphFailure(Pad(duplicate, 2_097_153),
            new("processing.graph.limit-exceeded", "$", "Processing graph JSON exceeds 2097152 bytes."));
    }

    // A lone high surrogate is legal to tokenize but throws when the walker reads the name.
    // This distinguishes early duplicate detection from later unmapped-member rejection.
    [TestMethod]
    [DataRow("""{"x":0,"x":1,"\uD800":2}""", "$.x")]
    [DataRow("""{"x":0,"\u0078":1,"\uD800":2}""", "$.x")]
    [DataRow("""{"a":[{},[{"id":0,"\u0069d":1}]],"a":2,"\uD800":3}""", "$.a[1][0].id")]
    public void DuplicateWinsBeforeLaterInvalidNameAndGraphReportsFirstPath(string json, string path)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        AssertInvalidOrdinalPayload(bytes);
        AssertGraphFailure(bytes, new("processing.graph.invalid-json", path, DuplicateMessage));
    }

    [TestMethod]
    public void CaseVariantsOnlyShortCircuitTheGraphWalker()
    {
        var bytes = """{"a":[{"id":1},{"id":2,"ID":3}],"\uD800":0}"""u8.ToArray();

        AssertOrdinalNameFailure(bytes);
        AssertGraphFailure(bytes, new("processing.graph.invalid-json", "$.a[1].ID", DuplicateMessage));
    }

    [TestMethod]
    public void DocumentDepthIsCheckedBeforeReadingPropertyNames()
    {
        var atLimit = new string('[', 63) + """{"\uD800":0}""" + new string(']', 63);
        var bytes = Encoding.UTF8.GetBytes(atLimit);
        AssertOrdinalNameFailure(bytes);
        Assert.AreEqual(SurrogateMessage, Assert.ThrowsExactly<InvalidOperationException>(() => ProcessingGraphJson.Parse(bytes)).Message);

        var overLimit = Encoding.UTF8.GetBytes("[" + atLimit + "]");
        AssertInvalidOrdinalPayload(overLimit);
        AssertGraphFailure(overLimit, new("processing.graph.invalid-json", "$", "Processing graph JSON is invalid."));
    }

    private static void AssertOrdinalNameFailure(byte[] bytes)
    {
        Assert.AreEqual(SurrogateMessage,
            Assert.ThrowsExactly<InvalidOperationException>(() => EnvironmentalObservationFactJson.Parse(bytes)).Message);
        Assert.AreEqual(SurrogateMessage,
            Assert.ThrowsExactly<InvalidOperationException>(() => TransientCandidateDeliveryJson.ParseAcknowledgement(bytes)).Message);
    }

    private static void AssertInvalidOrdinalPayload(byte[] bytes)
    {
        AssertFactFailure(bytes, "environment.invalid-json", "$");
        AssertDeliveryFailure(TransientCandidateDeliveryJson.ParseSubmission(bytes), "transient.invalid-json", "$");
        AssertDeliveryFailure(TransientCandidateDeliveryJson.ParseAcknowledgement(bytes), "transient.invalid-json", "$");
        AssertDeliveryFailure(TransientCandidateDeliveryJson.ParseFinalization(bytes), "transient.invalid-json", "$");
    }

    private static void AssertFactFailure(byte[] bytes, string code, string path)
        => Assert.AreEqual(new EnvironmentalObservationFactParseResult(null, new(false, code, path)),
            EnvironmentalObservationFactJson.Parse(bytes));

    private static void AssertGraphFailure(byte[] bytes, ProcessingGraphDiagnostic diagnostic)
    {
        var parsed = ProcessingGraphJson.Parse(bytes);
        Assert.IsNull(parsed.Definition);
        Assert.AreEqual(diagnostic, parsed.Diagnostics.Single());
    }

    private static T AssertDelivery<T>(T value, Func<T, byte[]> serialize, Func<ReadOnlyMemory<byte>, TransientDeliveryParseResult<T>> parse,
        int limit, string digest) where T : class
    {
        var bytes = serialize(value);
        var parsed = parse(Pad(bytes, limit));
        Assert.AreEqual(new TransientContractValidationResult(true, null, null), parsed.Validation);
        Assert.IsNotNull(parsed.Value);
        AssertWire(bytes, serialize(parsed.Value), digest);

        var document = JsonNode.Parse(bytes)!;
        document["schemaVersion"] = "bad";
        var unsupported = document.ToJsonString();
        AssertDeliveryFailure(parse(Encoding.UTF8.GetBytes(unsupported)), "transient.unsupported-schema", "schemaVersion");
        var duplicate = Encoding.UTF8.GetBytes(unsupported.Insert(1, "\"schemaVersion\":\"other\","));
        AssertDeliveryFailure(parse(duplicate), "transient.invalid-json", "$");
        AssertDeliveryFailure(parse(Pad(duplicate, limit + 1)), "transient.payload-too-large", "$");
        return parsed.Value;
    }

    private static void AssertDeliveryFailure<T>(TransientDeliveryParseResult<T> result, string code, string path) where T : class
        => Assert.AreEqual(new TransientDeliveryParseResult<T>(null, new(false, code, path)), result);

    private static byte[] Pad(byte[] bytes, int length)
    {
        var padded = new byte[length];
        bytes.CopyTo(padded, 0);
        padded.AsSpan(bytes.Length).Fill((byte)' ');
        return padded;
    }

    private static void AssertWire(byte[] bytes, byte[] roundTrip, string digest)
    {
        Assert.AreEqual(digest, Convert.ToHexString(SHA256.HashData(bytes)));
        CollectionAssert.AreEqual(bytes, roundTrip);
    }
}
