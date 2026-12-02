using System.Globalization;
using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.Processing.Tests;

public sealed partial class ProcessingNodeOptionsTests
{
    [TestMethod]
    public void ProjectedSceneOutlineDefaultsMatchTheOpenNgcQuery()
    {
        var descriptor = ProjectedSceneOptionDescriptors.Descriptor;
        var query = new OpenNgcDeepSkyOptions();
        var source = Json("{}");
        var decoded = ProcessingNodeOptionsCodec.Decode(descriptor, source);
        var maximum = decoded.Get("deepSkyMaximumOutlines");
        var preferred = decoded.Get("deepSkyPreferredOutlineLevel");

        Assert.IsTrue(decoded.IsValid);
        Assert.IsFalse(maximum.IsExplicit);
        Assert.IsFalse(preferred.IsExplicit);
        Assert.AreEqual((long)query.MaximumOutlines, maximum.Value.AsWholeNumber());
        Assert.AreEqual((long?)query.PreferredOutlineLevel, preferred.Value.AsNullableWholeNumber());
        Assert.AreEqual(DeepSkyOutline.WidestLevel, query.ToSelection().PreferredOutlineLevel);
        var encoded = ProcessingNodeOptionsCodec.Encode(descriptor, source, new Dictionary<string, ProcessingOptionValue>
        {
            ["deepSkyMaximumOutlines"] = maximum.Value,
            ["deepSkyPreferredOutlineLevel"] = preferred.Value
        });
        Assert.IsTrue(encoded.IsValid);
        Assert.AreEqual("{}", encoded.Options!.Value.GetRawText());
    }

    [TestMethod]
    [DataRow(0, null)]
    [DataRow(32, 1)]
    [DataRow(32, 2)]
    [DataRow(32, 3)]
    public void ProjectedSceneOutlineOptionsRoundTripWithoutRewritingOtherJson(int maximum, int? preferred)
    {
        var descriptor = ProjectedSceneOptionDescriptors.Descriptor;
        var source = Json("""{ "DeepSkyMaximumOutlines": 4, "DeepSkyPreferredOutlineLevel": 2, "future": { "number": 1e+02, "text": "\u0041" } }""");
        var edits = new Dictionary<string, ProcessingOptionValue>
        {
            ["deepSkyMaximumOutlines"] = ProcessingOptionValue.FromWholeNumber(maximum),
            ["deepSkyPreferredOutlineLevel"] = ProcessingOptionValue.FromNullableWholeNumber(preferred)
        };
        var encoded = ProcessingNodeOptionsCodec.Encode(descriptor, source, edits);
        Assert.IsTrue(encoded.IsValid);
        var expected = source.GetRawText()
            .Replace("Outlines\": 4", $"Outlines\": {maximum.ToString(CultureInfo.InvariantCulture)}", StringComparison.Ordinal)
            .Replace("Level\": 2", $"Level\": {preferred?.ToString(CultureInfo.InvariantCulture) ?? "null"}", StringComparison.Ordinal);
        var saved = encoded.Options!.Value;
        Assert.AreEqual(expected, saved.GetRawText());

        var decoded = ProcessingNodeOptionsCodec.Decode(descriptor, saved);
        Assert.IsTrue(decoded.IsValid);
        Assert.IsTrue(decoded.Get("deepSkyMaximumOutlines").IsExplicit);
        Assert.IsTrue(decoded.Get("deepSkyPreferredOutlineLevel").IsExplicit);
        Assert.AreEqual((long)maximum, decoded.Get("deepSkyMaximumOutlines").Value.AsWholeNumber());
        Assert.AreEqual((long?)preferred, decoded.Get("deepSkyPreferredOutlineLevel").Value.AsNullableWholeNumber());
        Assert.AreEqual(expected, ProcessingNodeOptionsCodec.Encode(descriptor, saved, edits).Options!.Value.GetRawText());
    }

    [TestMethod]
    [DataRow("deepSkyMaximumOutlines", "-1", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("deepSkyMaximumOutlines", "33", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("deepSkyMaximumOutlines", "1.5", ProcessingOptionReasonCodes.WrongType)]
    [DataRow("deepSkyMaximumOutlines", "null", ProcessingOptionReasonCodes.WrongType)]
    [DataRow("deepSkyPreferredOutlineLevel", "0", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("deepSkyPreferredOutlineLevel", "4", ProcessingOptionReasonCodes.OutOfRange)]
    [DataRow("deepSkyPreferredOutlineLevel", "2.5", ProcessingOptionReasonCodes.WrongType)]
    public void ProjectedSceneOutlineOptionsRejectInvalidGraphJson(string key, string token, string reason)
    {
        var descriptor = ProjectedSceneOptionDescriptors.Descriptor;
        var json = $$"""{"{{key}}":{{token}}}""";
        var decoded = ProcessingNodeOptionsCodec.Decode(descriptor, Json(json));
        Assert.IsFalse(decoded.IsValid);
        Assert.AreEqual(reason, decoded.Diagnostics.Single().Code);
        var graph = Graph(Node("query", descriptor.StepAlias, descriptor.StepVersion, json));
        Assert.AreEqual(reason, ProcessingNodeOptionsCatalog.BuiltIn.Validate(graph).Single().Code);
    }
}
