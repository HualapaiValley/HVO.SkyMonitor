using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Environmental;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class PresentationMetadataFactsBuilderTests
{
    [TestMethod]
    public async Task RetainedCloudEditsReachRealProducerWithoutChangingAssessmentStatus()
    {
        using var store = new SqliteEnvironmentalObservationStore();
        var fixture = await CreateFixtureAsync(store).ConfigureAwait(false);
        var assessment = CloudAssessment();
        var bytes = CloudAssessmentJson.Serialize(assessment);
        fixture.Context.BeginNode("cloud", []);
        fixture.Context.RegisterProcessingProduct(fixture.Stack with
        {
            Role = FrameArtifactRole.Metadata,
            Payload = bytes,
            SchemaVersion = CloudAssessmentV1.CurrentSchemaVersion,
            ChecksumSha256 = ProcessingIdentity.ComputePayloadSha256(bytes),
            ContentIdentitySha256 = assessment.AssessmentIdentitySha256
        });
        var source = JsonSerializer.SerializeToElement(new CloudPresentationLayerProcessingStepOptions
        {
            WidthPixels = 320,
            HeightPixels = 240,
            MaskOutputVariant = "kept-mask",
            LabelOutputVariant = "kept-label"
        });
        async Task<ProcessingProduct[]> Execute(JsonElement json)
        {
            fixture.Context.BeginNode("cloud-layer", ["cloud"]);
            await new CloudPresentationLayerCaptureProcessingStep(new("cloud-layer", "CloudPresentationLayer", 80),
                json.Deserialize<CloudPresentationLayerProcessingStepOptions>(ProductJson)!)
                .ProcessAsync(fixture.Context, CancellationToken.None).ConfigureAwait(false);
            return fixture.Context.ProcessingOutcomes[^1].Products.ToArray();
        }
        var before = await Execute(source).ConfigureAwait(false);
        foreach (var key in new[] { "drawLabels", "lineThickness" })
        {
            var form = new ProcessingNodeOptionsForm(RetainedLayerOptionDescriptors.Cloud, source);
            form.Set(key, key == "drawLabels" ? "False" : "4");
            Assert.IsTrue(form.TryBuild(out var edited, out _));
            var after = await Execute(edited!.Value).ConfigureAwait(false);
            var index = key == "drawLabels" ? 1 : 0;
            Assert.AreNotEqual(before[index].ChecksumSha256, after[index].ChecksumSha256);
            Assert.AreEqual(before[1 - index].ChecksumSha256, after[1 - index].ChecksumSha256);
            var payload = PresentationLayerPayloadJson.Parse(after[index].Payload).Payload!;
            Assert.AreEqual(assessment.AssessmentIdentitySha256, payload.SourceIdentitySha256);
            Assert.AreEqual(320, payload.WidthPixels);
            Assert.AreEqual(240, payload.HeightPixels);
            if (key == "drawLabels") Assert.IsEmpty(payload.TextBlocks);
            else Assert.AreEqual(4, payload.TileMask!.LineThickness);
            CollectionAssert.AreEqual(before[index].SourceArtifactIds.ToArray(), after[index].SourceArtifactIds.ToArray());
        }
        StringAssert.Contains(string.Join(' ', PresentationLayerPayloadJson.Parse(before[1].Payload).Payload!.TextBlocks.SelectMany(static block => block.Lines)), "Precipitation Missing", StringComparison.Ordinal);
        var restored = await Execute(source).ConfigureAwait(false);
        for (var i = 0; i < before.Length; i++)
        {
            Assert.AreEqual(before[i].OutputIdentitySha256, restored[i].OutputIdentitySha256);
            CollectionAssert.AreEqual(before[i].Payload.ToArray(), restored[i].Payload.ToArray());
        }
    }

    private static CloudAssessmentV1 CloudAssessment() => new(
        CloudAssessmentV1.CurrentSchemaVersion, CloudAssessmentStatus.Quantified, CloudAssessmentQuality.Degraded,
        [CloudAssessmentReasonCodes.EnvironmentMissing], 500_000, 750_000, new CloudAssessmentGridV1(2, 1, 750_000, 2, 1, 8, 4),
        [new(0, 0, 0, 0, 2, 2, 4, 4, 0, 1_000_000, false), new(1, 0, 2, 0, 2, 2, 4, 4, 0, 500_000, true)],
        new CloudAssessmentMaskV1(CloudAssessmentMaskV1.RowMajorLsbFirst, 2, 1, new byte[] { 0b0000_0010 }),
        new(Guid.Parse("10000000-0000-0000-0000-000000000001"), FrameArtifactRole.Calibrated, "linear-v1", new string('A', 64)),
        new(Guid.Parse("10000000-0000-0000-0000-000000000002"), FrameArtifactRole.Calibrated, "clear-v1", new string('B', 64)),
        new CloudAssessmentCalibrationV1(0, ushort.MaxValue, ushort.MaxValue, "calibration", "mask", "sensor", "processing"),
        new CloudAssessmentEnvironmentV1(CloudAssessmentEnvironmentV1.CurrentSchemaVersion, CaptureSolarRegime.Night,
            EnvironmentalObservationMatchStatus.Missing, null, null, false),
        new string('C', 64), [new ProcessingAlgorithmIdentity("cloud-transmission", "v1")]);
}
