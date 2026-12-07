using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Endpoints;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class ProcessingGraphAuthoringTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NormalizeRejectsSelfReferencesAndCycles(bool selfReference)
    {
        var pipeline = new CapturePipelineConfig(selfReference
            ? [new("Splitter", "s1", DependsOn: ["s1"])]
            : [new("Splitter", "s1", DependsOn: ["s2"]), new("Splitter", "s2", DependsOn: ["S1"])]);

        var error = Assert.ThrowsExactly<ProcessingGraphRoutingException>(() => ProcessingGraphAuthoring.Normalize(pipeline));

        StringAssert.Contains(error.Message, "Splitter dependency cycle", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NormalizeRejectsMissingProducerEvenWhenSplitterIsUnused(bool consumed)
    {
        var splitter = new CaptureProcessingStepConfig("Splitter", "s1", DependsOn: ["missing"]);
        var pipeline = new CapturePipelineConfig(consumed ? [splitter, new("Preview", DependsOn: ["s1"])] : [splitter]);

        var error = Assert.ThrowsExactly<ProcessingGraphRoutingException>(() => ProcessingGraphAuthoring.Normalize(pipeline));

        StringAssert.Contains(error.Message, "references a missing processing node", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true, null)]
    [DataRow(true, new string[] { })]
    [DataRow(true, new[] { "$raw", "cal" })]
    [DataRow(false, new[] { "$raw" })]
    public void NormalizeRequiresAnEnabledSplitterWithExactlyOneInput(bool enabled, string[]? inputs)
    {
        var pipeline = new CapturePipelineConfig(
            [new("Calibration", "cal", DependsOn: ["$raw"]), new("Splitter", "s1", DependsOn: inputs, Enabled: enabled)]);

        var error = Assert.ThrowsExactly<ProcessingGraphRoutingException>(() => ProcessingGraphAuthoring.Normalize(pipeline));

        StringAssert.Contains(error.Message, "must be enabled and have exactly one input", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("s1", " S1 ")]
    [DataRow("s1", " $RAW ")]
    [DataRow(" $RAW ", "cal")]
    public void NormalizeRequiresUniqueIdsAndReservesTheRawId(string splitterId, string nodeId)
    {
        var pipeline = new CapturePipelineConfig(
            [new("Splitter", splitterId, DependsOn: ["$raw"]), new("Calibration", nodeId, DependsOn: ["$raw"])]);

        var error = Assert.ThrowsExactly<ProcessingGraphRoutingException>(() => ProcessingGraphAuthoring.Normalize(pipeline));

        StringAssert.Contains(error.Message, "requires unique processing node IDs and reserves '$raw'", StringComparison.Ordinal);
    }

    [TestMethod]
    public void NormalizeRemovesSplitterAndRoutesItsConsumerToRaw()
    {
        var pipeline = new CapturePipelineConfig(
            [new("Splitter", "s1", DependsOn: [" $raw "]), new("Calibration", "cal", DependsOn: ["s1"])]);

        var node = Assert.ContainsSingle(ProcessingGraphAuthoring.Normalize(pipeline).Steps);

        Assert.AreEqual("cal", node.Id);
        Assert.AreEqual("$raw", Assert.ContainsSingle(node.DependsOn!));
    }

    [TestMethod]
    public void NormalizeTrimsDirectDependenciesBeforeDeduplicatingRoutedDependencies()
    {
        var pipeline = new CapturePipelineConfig(
        [
            new("Calibration", DependsOn: ["$raw"]),
            new("Splitter", "split1", DependsOn: ["calibration"]),
            new("Preview", DependsOn: [" Calibration ", "split1"])
        ]);

        var normalized = ProcessingGraphAuthoring.Normalize(pipeline);

        Assert.HasCount(2, normalized.Steps);
        Assert.AreEqual("Calibration", Assert.ContainsSingle(normalized.Steps[1].DependsOn!));
    }
}
