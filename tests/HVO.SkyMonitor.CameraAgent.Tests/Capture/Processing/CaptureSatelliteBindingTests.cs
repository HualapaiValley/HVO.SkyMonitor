using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class CaptureSatelliteBindingTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DescriptorExactSourceReplaysFrozenOrbitalPlan(bool retrospective)
    {
        var fixture = new CaptureOrbitalPredictionFixture();
        var descriptor = fixture.Descriptor;
        var raw = AsFrameArtifact(descriptor, fixture.Raw.Payload);
        var availability = retrospective
            ? fixture.Availability with
            {
                Mode = CaptureOrbitalAssessmentMode.RetrospectiveReassessment,
                AssessmentCutoffUtc = fixture.Availability.OriginalCutoffUtc.AddDays(1)
            }
            : fixture.Availability;
        var input = fixture.Input(availability: availability);
        var frozen = CaptureOrbitalPredictionInput.Restore(input.SerializePlan(),
            OrbitalSnapshotReadResult.Available(fixture.Snapshot));
        var source = CaptureSatelliteTracksProcessingStep.CreateSource(
            ProcessingConformanceFixture.CameraConfig, raw, descriptor);
        var request = fixture.Request(source) with { InputArtifactId = source.ArtifactId };

        var adapter = new CameraAgentRecipeExecutionAdapter(
            new ProcessingRecipeExecutor([new CaptureOrbitalPredictionRecipe(frozen, fixture.Time)]));
        var outcome = await adapter.ExecuteAsync(request, TestContext.CancellationToken).ConfigureAwait(false);
        var (expected, _) = await fixture.Run(input, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(fixture.Raw.Payload, source.Payload, "Binding should keep the input memory.");
        Assert.AreEqual(descriptor.Artifact.CreatedUtc, source.CreatedUtc);
        Assert.AreEqual(descriptor.Artifact.MediaType, source.MediaType);
        Assert.AreEqual(descriptor.Timing.ExposureStartedUtc, source.ObservationStartedUtc);
        Assert.AreEqual(descriptor.Timing.ExposureEndedUtc, source.ObservationEndedUtc);
        Assert.AreEqual(descriptor.Capture.CaptureId, source.CaptureId);
        Assert.AreEqual(descriptor.Capture.CaptureSequence, source.CaptureSequence);
        Assert.AreEqual(CaptureContractJson.ComputeDescriptorSha256(descriptor), source.DescriptorIdentitySha256);
        Assert.AreEqual(descriptor.Layout, source.Layout);
        Assert.AreEqual(ProcessingOutcomeStatus.Produced, outcome.Status, outcome.ReasonCode);
        var result = Assert.ContainsSingle(outcome.Products);
        CollectionAssert.AreEqual(expected.Payload.ToArray(), result.Payload.ToArray());
        CollectionAssert.AreEqual(new[] { descriptor.Artifact.ArtifactId }, result.SourceArtifactIds.ToArray());
        Assert.AreEqual(expected.ChecksumSha256, result.ChecksumSha256);
        Assert.AreEqual(expected.OutputIdentitySha256, result.OutputIdentitySha256);
        Assert.AreEqual(expected.Recipe.IdentitySha256, result.Recipe.IdentitySha256);
    }

    [TestMethod]
    public async Task ShippedPredictionRequestPreservesExactCaptureBinding()
    {
        const string rawVariant = "retained-camera-raw";
        const string outputVariant = "camera-satellite-prediction";
        var fixture = new CaptureSatelliteFixture(rawVariant: rawVariant);
        var descriptor = fixture.Descriptor;
        Assert.AreNotEqual(descriptor.Timing.RequestedStartUtc, descriptor.Timing.ExposureStartedUtc);
        var observedExposure = descriptor.Timing.ExposureEndedUtc - descriptor.Timing.ExposureStartedUtc;
        Assert.AreNotEqual(observedExposure, descriptor.Controls.RequestedExposure);
        Assert.AreNotEqual(observedExposure, descriptor.Controls.EffectiveExposure);
        var raw = AsFrameArtifact(descriptor, fixture.Raw.Payload);
        var source = CaptureSatelliteTracksProcessingStep.CreateSource(fixture.Configuration, raw, descriptor);
        var expected = new ProcessingExecutionRequest(CaptureOrbitalPredictionRecipe.Name,
            JsonSerializer.SerializeToElement(new { }), new(ProcessingInputKind.Raw, FrameArtifactRole.Raw, rawVariant),
            [source], outputVariant, InputArtifactId: descriptor.Artifact.ArtifactId);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var cancellationToken = cancellation.Token;
        ProcessingExecutionRequest? dispatched = null;

        var product = await CaptureSatelliteProducts.PredictAsync(fixture.Evidence, source, outputVariant,
            (recipe, request, token) =>
            {
                Assert.AreEqual(cancellationToken, token, "Prediction must forward the caller's cancellation token.");
                Assert.AreEqual(expected.InputArtifactId, request.InputArtifactId, "The request must pin the exact raw artifact.");
                var dispatchedSource = Assert.ContainsSingle(request.Inputs);
                Assert.AreEqual(descriptor.Timing.ExposureStartedUtc, dispatchedSource.ObservationStartedUtc,
                    "Prediction must use the observed exposure start.");
                Assert.AreEqual(descriptor.Timing.ExposureEndedUtc, dispatchedSource.ObservationEndedUtc,
                    "Prediction must use the observed exposure end.");
                dispatched = request;
                return new ProcessingRecipeExecutor([recipe]).ExecuteAsync(request, token);
            }, cancellationToken).ConfigureAwait(false);

        Assert.IsNotNull(dispatched);
        Assert.IsTrue(JsonElement.DeepEquals(expected.Options, dispatched.Options));
        var actualSource = Assert.ContainsSingle(dispatched.Inputs);
        Assert.AreSame(source, actualSource);
        // Record equality compares JSON and list backing storage, which the assertions above cover by content.
        Assert.AreEqual(expected, dispatched with { Options = expected.Options, Inputs = expected.Inputs });
        Assert.AreEqual(descriptor.Capture.CaptureId, actualSource.CaptureId);
        Assert.AreEqual(descriptor.Capture.CaptureSequence, actualSource.CaptureSequence);
        Assert.AreEqual(CaptureContractJson.ComputeDescriptorSha256(descriptor), actualSource.DescriptorIdentitySha256);
        Assert.AreEqual(descriptor.Artifact.CreatedUtc, actualSource.CreatedUtc);
        Assert.IsNotNull(product);
        Assert.AreEqual(descriptor.Artifact.ArtifactId, Assert.ContainsSingle(product.SourceArtifactIds));

        var publicProduct = await CaptureSatelliteProducts.PredictAsync(fixture.Evidence, source, outputVariant,
            cancellationToken).ConfigureAwait(false);
        Assert.IsNotNull(publicProduct);
        Assert.AreEqual(product.OutputIdentitySha256, publicProduct.OutputIdentitySha256);
        Assert.AreEqual(product.ChecksumSha256, publicProduct.ChecksumSha256);

        await cancellation.CancelAsync().ConfigureAwait(false);
        var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            CaptureSatelliteProducts.PredictAsync(fixture.Evidence, source, outputVariant, cancellationToken).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(cancellationToken, cancelled.CancellationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShippedStepRecordsExactCaptureBindingAndPredictsAtExposureMidpoint(bool qualified)
    {
        const string nodeId = "satellite";
        var fixture = new CaptureSatelliteFixture(rawVariant: "retained-camera-raw");
        var descriptor = fixture.Descriptor;
        var reported = new OrbitalUtcInterval(descriptor.Timing.ExposureStartedUtc, descriptor.Timing.ExposureEndedUtc);
        var exposure = qualified ? new(reported.StartUtc.AddTicks(1_234), reported.EndUtc.AddTicks(1_234)) : reported;
        if (qualified)
        {
            descriptor = descriptor with
            {
                Timing = descriptor.Timing with
                {
                    Provenance = new("shutter-sensor-v1", new(CaptureSensorTimingBasis.Actual, exposure.StartUtc, exposure.EndUtc))
                }
            };
        }
        var duration = exposure.EndUtc - exposure.StartUtc;
        var midpoint = exposure.StartUtc.AddTicks(duration.Ticks / 2);
        var raw = AsFrameArtifact(descriptor, fixture.Raw.Payload, descriptor.Artifact.CreatedUtc);
        Assert.IsTrue(raw.Frame.TimestampUtc > exposure.EndUtc, "The frame timestamp must differ from both shutter bounds.");
        Assert.AreNotEqual(duration, raw.Frame.Metadata.Exposure, "The observed interval must differ from the nominal integration.");

        var submission = CaptureSatelliteIntegrationTests.Submission(fixture);
        var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, descriptor, "raw.bin");
        var receipt = new RawCaptureReceipt(RawIngressOutcome.Committed, manifest, CaptureContractJson.ComputeManifestSha256(manifest));
        var context = new CaptureProcessingContext(fixture.Configuration, submission with
        {
            Result = submission.Result with { Frame = raw.Frame, Artifacts = new FrameArtifactSet(raw), AcquisitionTiming = null }
        }, receipt);
        context.BeginNode(nodeId, [], ["$raw"]);

        var token = TestContext.CancellationToken;
        var snapshot = OrbitalSnapshotReadResult.Available(fixture.Snapshot);
        var manifestSha = fixture.Snapshot.Manifest.ManifestSha256;
        var snapshots = new Mock<IOrbitalSnapshotReader>(MockBehavior.Strict);
        snapshots.Setup(reader => reader.ReadCurrentAsync(token)).ReturnsAsync(snapshot);
        snapshots.Setup(reader => reader.ReadExactAsync(manifestSha, token)).ReturnsAsync(snapshot);
        var orbital = new Mock<IOrbitalElementsStore>(MockBehavior.Strict);
        orbital.Setup(store => store.AddReferenceAsync(manifestSha, It.IsAny<string>(), token)).ReturnsAsync(true);
        var time = new Mock<ICameraAgentOrbitalTimeSource>(MockBehavior.Strict);
        time.Setup(source => source.ResolveAsync(It.IsAny<OrbitalUtcInterval>(), token))
            .Returns((OrbitalUtcInterval window, CancellationToken _) =>
            {
                Assert.AreEqual(exposure, window, "Time data must resolve over the descriptor's exact exposure interval.");
                return ValueTask.FromResult(new CameraAgentOrbitalTimeResolution(CameraAgentOrbitalTimeDataSource.Override,
                    CameraAgentOrbitalTimeDataProblem.None, fixture.Time));
            });

        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-satellite-binding");
        try
        {
            var hostOptions = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root });
            var clock = new CaptureSatelliteIntegrationTests.Clock(descriptor.Timing.DurableIngressUtc);
            using var processing = new SqliteCaptureProcessingStore(hostOptions, clock);
            var work = new CaptureSatelliteWorkStore(hostOptions, processing, orbital.Object, clock);
            var recorded = new List<ProcessingExecutionRequest>();
            var step = new CaptureSatelliteTracksProcessingStep(new(nodeId, CaptureSatelliteTracksProcessingStep.Alias, 0), new()
            {
                CatalogNumbers = ["25544"],
                // Half-second steps put a sample boundary at the midpoint of this five-second exposure.
                Bounds = fixture.Input.Plan.Bounds with { MaximumSampleStepSeconds = .5 },
                OverrideTimeDataAvailableUtc = fixture.Input.Plan.Availability.TimeDataAvailableUtc
            }, work, snapshots.Object, time.Object)
            {
                ExecutionRequestRecordedForTest = recorded.Add
            };

            await step.ProcessAsync(context, token).ConfigureAwait(false);

            var request = Assert.ContainsSingle(recorded);
            var input = Assert.ContainsSingle(request.Inputs);
            Assert.AreEqual(descriptor.Artifact.ArtifactId, request.InputArtifactId, "The recorded request must select the exact raw artifact.");
            Assert.AreEqual(ProcessingInputSelector.Raw(descriptor.Artifact.Variant), request.Input);
            Assert.AreEqual(descriptor.Artifact.ArtifactId, input.ArtifactId);
            Assert.AreEqual(descriptor.Capture.CaptureId, input.CaptureId, "The recorded input must carry the exact capture ID.");
            Assert.AreEqual(descriptor.Capture.CaptureSequence, input.CaptureSequence);
            Assert.AreEqual(CaptureContractJson.ComputeDescriptorSha256(descriptor), input.DescriptorIdentitySha256,
                "The recorded input must retain the exact descriptor identity.");
            Assert.AreEqual(descriptor.Artifact.CreatedUtc, input.CreatedUtc);
            Assert.AreEqual(reported.StartUtc, input.ObservationStartedUtc, "Raw source binding retains the descriptor observations.");
            Assert.AreEqual(reported.EndUtc, input.ObservationEndedUtc, "Raw source binding retains the descriptor observations.");
            var selected = Assert.ContainsSingle(context.GetCurrentInputEvidence().Where(entry => entry.Selected));
            Assert.AreEqual(request.InputArtifactId, selected.ArtifactId);

            var evidence = Assert.ContainsSingle(context.ProcessingProducts.Where(product => product.SchemaVersion == CaptureSatelliteProducts.InputSchema));
            var output = Assert.ContainsSingle(context.ProcessingProducts.Where(product => product.SchemaVersion == CaptureOrbitalPredictionJson.SchemaVersion));
            var plan = CaptureSatelliteProducts.Restore(CaptureSatelliteProducts.ParseInput(evidence.Payload.Span), snapshot);
            var prediction = CaptureOrbitalPredictionJson.Parse(output.Payload.Span, plan);
            var track = Assert.ContainsSingle(prediction.Tracks);
            Assert.AreEqual(exposure, prediction.Input.Timing.Exposure);
            Assert.AreEqual(qualified ? OrbitalTimingBasis.Actual : OrbitalTimingBasis.Reported, track.Timing.ExposureBasis);
            Assert.AreEqual(OrbitalTimingBasis.Reported, track.Timing.ReadoutBasis);
            Assert.AreEqual(AstrometricClockFacts.NotSupplied, track.Timing.Clock);
            Assert.AreEqual(exposure, track.RequestedInterval);
            Assert.AreEqual(exposure, track.CoveredInterval);
            Assert.IsTrue(track.Samples.Any(sample => sample.Utc == midpoint), "The track must sample the exact exposure midpoint.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void RetainedCapturePlanRejectsTimingThatDisagreesWithTheRawDescriptor()
    {
        var f = new CaptureOrbitalPredictionFixture();
        var reported = f.Descriptor.Timing;
        var descriptor = f.Descriptor with
        {
            Timing = reported with
            {
                Provenance = new("shutter-sensor-v1",
                    new(CaptureSensorTimingBasis.Actual, reported.ExposureStartedUtc.AddTicks(1), reported.ExposureEndedUtc),
                    Clock: new("capture-clock", CaptureClockSynchronization.Unsynchronized))
            }
        };
        var timing = CaptureOrbitalPredictionInput.BindTiming(descriptor, null);
        Assert.IsNotNull(f.Input(descriptor: descriptor, timing: timing));
        Assert.ThrowsExactly<ArgumentException>(() => f.Input(timing: f.Track.Timing with { ExposureBasis = OrbitalTimingBasis.Actual }));
        Assert.ThrowsExactly<ArgumentException>(() => f.Input(descriptor: descriptor, timing: timing with
        {
            Exposure = timing.Exposure with { StartUtc = reported.ExposureStartedUtc }
        }));
        Assert.ThrowsExactly<ArgumentException>(() => f.Input(descriptor: descriptor, timing: timing with
        {
            Clock = new("capture-clock", AstrometricClockSynchronization.Synchronized, .001, null)
        }));
    }

    [TestMethod]
    public void QualifiedShutterBeyondTheReportedReadoutLeavesReadoutUnknown()
    {
        var descriptor = new CaptureSatelliteFixture().Descriptor;
        var reported = descriptor.Timing;
        var end = reported.ReadoutCompletedUtc.AddTicks(1);
        var evidence = new CaptureTimingProvenance("shutter-sensor-v1",
            new(CaptureSensorTimingBasis.Actual, reported.ExposureStartedUtc, end));
        Assert.IsTrue(evidence.IsValidFor(reported));
        var bound = CaptureOrbitalPredictionInput.BindTiming(descriptor with { Timing = reported with { Provenance = evidence } }, null);
        Assert.AreEqual(end, bound.Exposure.EndUtc);
        Assert.AreEqual(OrbitalTimingBasis.Actual, bound.ExposureBasis);
        Assert.AreEqual(OrbitalTimingBasis.Unknown, bound.ReadoutBasis);
        Assert.IsNull(bound.ReadoutCompletedUtc);

        var invalidClock = evidence with { Clock = new("clock", CaptureClockSynchronization.Synchronized, double.NaN) };
        var invalidTimestamp = evidence with { Exposure = evidence.Exposure! with { EndedUtc = reported.DurableIngressUtc.AddMilliseconds(1) } };
        Assert.IsFalse(invalidClock.IsValidFor(reported));
        Assert.IsFalse(invalidTimestamp.IsValidFor(reported));
        Assert.IsFalse((descriptor with { Timing = reported with { Provenance = invalidTimestamp } }).Validate().IsValid);

        var zeroClock = new CaptureClockEvidence("clock", CaptureClockSynchronization.Synchronized, -0d) with
        {
            EstimatedErrorSeconds = -0d
        };
        Assert.IsFalse(double.IsNegative(zeroClock.MaximumErrorSeconds!.Value));
        Assert.IsFalse(double.IsNegative(zeroClock.EstimatedErrorSeconds!.Value));
    }

    [TestMethod]
    public async Task GenericRawSourceCannotSubstituteForDescriptorExactSource()
    {
        var fixture = new CaptureOrbitalPredictionFixture();
        var source = CameraAgentRecipeExecutionAdapter.CreateArtifact(
            ProcessingConformanceFixture.CameraConfig, AsFrameArtifact(fixture.Descriptor, fixture.Raw.Payload),
            fixture.Descriptor.Artifact.Variant, reconstructionDescriptor: fixture.Descriptor);
        var adapter = new CameraAgentRecipeExecutionAdapter(
            new ProcessingRecipeExecutor([new CaptureOrbitalPredictionRecipe(fixture.Input(), fixture.Time)]));

        var outcome = await adapter.ExecuteAsync(fixture.Request(source), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual("application/x-hvo-frame", source.MediaType);
        Assert.AreEqual(ProcessingOutcomeStatus.TerminalFailure, outcome.Status);
        Assert.AreEqual("capture-orbital-input-mismatch", outcome.ReasonCode);
        Assert.IsEmpty(outcome.Products);
    }

    private static FrameArtifact AsFrameArtifact(ReconstructionDescriptor descriptor, ReadOnlyMemory<byte> payload,
        DateTimeOffset? frameTimestampUtc = null)
    {
        var layout = descriptor.Layout;
        var frame = new CameraFrame(frameTimestampUtc ?? descriptor.Timing.ExposureStartedUtc, layout.Width, layout.Height,
            layout.PixelFormat, payload,
            new(descriptor.Controls.EffectiveExposure, descriptor.Controls.EffectiveGain, 0), layout.StrideBytes)
        { Layout = layout };
        return new(descriptor.Artifact.ArtifactId, descriptor.Artifact.Role, frame, descriptor.Artifact.SourceArtifactIds);
    }
}
