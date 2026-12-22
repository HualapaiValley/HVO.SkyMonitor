using System.Buffers;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.Astronomy;
using Microsoft.Extensions.Logging.Abstractions;
using HVO.SkyMonitor.Processing;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture")]
public sealed class CaptureProcessingContextTests
{
    private static CameraAgentRecipeExecutionAdapter Adapter { get; } =
        new(new ProcessingRecipeExecutor());

    [TestMethod]
    public async Task PresentationSceneReusesValidatedBytesAndRejectsMutation()
    {
        var scene = await CreatePresentationSceneAsync().ConfigureAwait(false);
        var payload = ProjectedSceneJson.Serialize(scene);
        var product = CreateSceneProduct(scene, payload, ProcessingIdentity.ComputePayloadSha256(payload));
        var context = CreatePresentationContext();
        var parsed = context.ReadPresentationScene(product);
        Assert.AreEqual(scene.SceneIdentitySha256, parsed.SceneIdentitySha256);
        Assert.AreSame(parsed, context.ReadPresentationScene(product));

        var distinct = product with { };
        var distinctParsed = context.ReadPresentationScene(distinct);
        Assert.AreNotSame(parsed, distinctParsed);
        Assert.AreEqual(parsed.SceneIdentitySha256, distinctParsed.SceneIdentitySha256);
        Assert.AreSame(distinctParsed, context.ReadPresentationScene(distinct));

        payload[0] = (byte)'[';
        Assert.ThrowsExactly<InvalidDataException>(() => context.ReadPresentationScene(distinct));
    }

    [TestMethod]
    public async Task PresentationSceneMissPreservesIdentityWhenOriginalBytesReturn()
    {
        var original = await CreatePresentationSceneAsync().ConfigureAwait(false);
        var alternate = ProjectedSceneJson.WithComputedIdentity(original with
        {
            Catalog = original.Catalog with { Name = $"Q{original.Catalog.Name[1..]}" }
        });
        var originalBytes = ProjectedSceneJson.Serialize(original);
        var alternateBytes = ProjectedSceneJson.Serialize(alternate);
        Assert.HasCount(originalBytes.Length, alternateBytes);
        Assert.AreNotEqual(original.SceneIdentitySha256, alternate.SceneIdentitySha256);

        var borrowed = originalBytes.ToArray();
        using var memory = new InterleavedSceneMemory(borrowed, () => alternateBytes.CopyTo(borrowed, 0));
        var product = CreateSceneProduct(original, memory.Buffer, ProcessingIdentity.ComputePayloadSha256(originalBytes));
        var context = CreatePresentationContext();

        var first = context.ReadPresentationScene(product);
        memory.EndInterleaving();
        originalBytes.CopyTo(borrowed, 0);
        var restored = context.ReadPresentationScene(product);

        Assert.AreEqual(original.SceneIdentitySha256, restored.SceneIdentitySha256);
        Assert.AreSame(first, restored);
    }

    [TestMethod]
    public async Task PresentationSceneMissDoesNotCacheSceneUnderRestoredMalformedBytes()
    {
        var scene = await CreatePresentationSceneAsync().ConfigureAwait(false);
        var valid = ProjectedSceneJson.Serialize(scene);
        var borrowed = valid.ToArray();
        borrowed[0] = (byte)'[';
        using var memory = new InterleavedSceneMemory(borrowed, () => borrowed[0] = valid[0]);
        var product = CreateSceneProduct(scene, memory.Buffer, ProcessingIdentity.ComputePayloadSha256(borrowed));
        var context = CreatePresentationContext();

        var firstRejected = false;
        try
        {
            context.ReadPresentationScene(product);
        }
        catch (InvalidDataException)
        {
            firstRejected = true;
        }
        memory.EndInterleaving();
        borrowed[0] = (byte)'[';

        Assert.ThrowsExactly<InvalidDataException>(() => context.ReadPresentationScene(product));
        Assert.IsTrue(firstRejected);
    }

    [TestMethod]
    public async Task PresentationSceneRejectsOversizeBeforeAccessingBorrowedBytes()
    {
        var scene = await CreatePresentationSceneAsync().ConfigureAwait(false);
        using var memory = new InterleavedSceneMemory(new byte[ProjectedSceneJson.MaximumPayloadBytes + 1]);
        var product = CreateSceneProduct(scene, memory.Buffer, new string('A', 64));

        Assert.ThrowsExactly<InvalidDataException>(() => CreatePresentationContext().ReadPresentationScene(product));
        Assert.AreEqual(0, memory.Reads);
    }

    private static async Task<ProjectedSceneV1> CreatePresentationSceneAsync()
    {
        var visible = await ProjectedSceneStagingStoreTests.CreateSceneAsync(
            new DateTimeOffset(2026, 1, 15, 8, 0, 0, TimeSpan.Zero), 10).ConfigureAwait(false);
        return ProjectedSceneJson.Create(ProjectedSceneKind.Predicted, visible,
            ProjectedSceneImageTransformV1.Identity(64, 64),
            new ProjectedSceneSource(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64)),
            visible.Request.ProjectionVersion, visible.Request.ProjectionVersion);
    }

    private static ProcessingProduct CreateSceneProduct(ProjectedSceneV1 scene, ReadOnlyMemory<byte> payload, string checksum) =>
        new(FrameArtifactRole.Metadata, "projected-scene", scene.SceneIdentitySha256,
            "application/vnd.hvo.projected-scene+json", null, payload, checksum,
            BuiltInProcessingRecipes.CreateExecutionIdentity(BuiltInProcessingRecipes.ProjectedScene,
                JsonSerializer.SerializeToElement(new Dictionary<string, string>()), ProcessingInputSelector.Raw()),
            [], [scene.Source.ArtifactId], TimeSpan.Zero, new("rig", "orientation", "calibration", "mask", "sensor", "setpoint", "profile"));

    private static CaptureProcessingContext CreatePresentationContext() =>
        new(CreateConfig(), CreateSubmission(CreateFrame([1, 2, 3, 4])));

    private sealed class InterleavedSceneMemory(byte[] bytes, Action? onSecondRead = null) : MemoryManager<byte>
    {
        private Action? _onSecondRead = onSecondRead;

        internal ReadOnlyMemory<byte> Buffer => CreateMemory(bytes.Length);
        internal int Reads { get; private set; }
        internal void EndInterleaving() => _onSecondRead = null;

        public override Span<byte> GetSpan()
        {
            // A second borrowed read in the same call can observe a different document.
            if (++Reads == 2) _onSecondRead?.Invoke();
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { }
    }

    [TestMethod]
    public void PublicConstructor_PreservesOriginalThreeParameterClrSignature()
    {
        var constructors = typeof(CaptureProcessingContext).GetConstructors();

        Assert.HasCount(1, constructors);
        CollectionAssert.AreEqual(
            new[]
            {
                typeof(CameraModuleConfig),
                typeof(CaptureLoopSubmission),
                typeof(HVO.SkyMonitor.CameraAgent.Common.RawIngress.RawCaptureReceipt)
            },
            constructors[0].GetParameters().Select(static parameter => parameter.ParameterType).ToArray());
        Assert.IsTrue(constructors[0].GetParameters()[2].HasDefaultValue);
        Assert.IsNull(constructors[0].GetParameters()[2].DefaultValue);
    }

    [TestMethod]
    public void PreviewStep_RejectsInvertedPercentilesDuringConstruction()
    {
        var options = new PreviewProcessingStepOptions
        {
            BlackPercentile = 0.9,
            WhitePercentile = 0.1
        };

        Assert.Throws<System.ComponentModel.DataAnnotations.ValidationException>(() =>
            new PreviewCaptureProcessingStep(
                new CaptureProcessingStepMetadata("Preview", "Preview", 0), options, Adapter));
    }

    [TestMethod]
    public void ReplaceFrame_PreservesRawArtifactAndAddsCalibratedArtifact()
    {
        // Arrange
        var rawFrame = CreateFrame([1, 2, 3, 4]);
        var calibratedFrame = CreateFrame([5, 6, 7, 8]);
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(rawFrame));

        // Act
        context.ReplaceFrame(calibratedFrame);

        // Assert
        var artifacts = context.Artifacts;
        Assert.IsNotNull(artifacts);
        Assert.AreSame(rawFrame, artifacts.Raw.Frame);
        Assert.AreSame(calibratedFrame, artifacts[FrameArtifactRole.Calibrated].Frame);
        CollectionAssert.AreEqual(
            new[] { artifacts.Raw.ArtifactId },
            artifacts[FrameArtifactRole.Calibrated].SourceArtifactIds!.ToArray());
    }

    [TestMethod]
    public void WithDerivative_WhenReplacingRaw_ThrowsAndPreservesRawArtifact()
    {
        // Arrange
        var rawFrame = CreateFrame([1, 2, 3, 4]);
        var artifacts = new FrameArtifactSet(rawFrame);

        // Act
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => artifacts.WithDerivative(FrameArtifactRole.Raw, CreateFrame([5, 6, 7, 8])));

        // Assert
        Assert.AreEqual("role", exception.ParamName);
        Assert.AreSame(rawFrame, artifacts.Raw.Frame);
    }

    [TestMethod]
    public void Constructor_WhenInitialArtifactIsNotRaw_Throws()
    {
        // Arrange
        var calibratedArtifact = new FrameArtifact(
            Guid.NewGuid(),
            FrameArtifactRole.Calibrated,
            CreateFrame([5, 6, 7, 8]));

        // Act
        var exception = Assert.Throws<ArgumentException>(() => new FrameArtifactSet(calibratedArtifact));

        // Assert
        Assert.AreEqual("rawArtifact", exception.ParamName);
    }

    [TestMethod]
    public void ReplaceFrame_WhenSubmissionHasNoFrame_CreatesRawArtifactSet()
    {
        // Arrange
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(frame: null));
        var frame = CreateFrame([5, 6, 7, 8]);

        // Act
        context.ReplaceFrame(frame);

        // Assert
        var artifacts = context.Artifacts;
        Assert.IsNotNull(artifacts);
        Assert.AreSame(frame, artifacts.Raw.Frame);
        Assert.AreSame(artifacts, context.Submission.Result.Artifacts);
    }

    [TestMethod]
    public void Constructor_WhenSubmissionHasArtifacts_ReusesArtifactSet()
    {
        // Arrange
        var rawFrame = CreateFrame([1, 2, 3, 4]);
        var artifacts = new FrameArtifactSet(rawFrame);
        var submission = CreateSubmission(rawFrame) with
        {
            Result = CreateSubmission(rawFrame).Result with { Artifacts = artifacts }
        };

        // Act
        var context = new CaptureProcessingContext(CreateConfig(), submission);

        // Assert
        Assert.AreSame(artifacts, context.Artifacts);
    }

    [TestMethod]
    public void AddDerivative_PreservesRawAndRecordsPreview()
    {
        var raw = CreateFrame([0, 1, 2, 3]);
        var preview = CreateFrame([4, 5, 6, 7]);
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));

        context.AddDerivative(FrameArtifactRole.Preview, preview, "preview-v1");

        Assert.AreSame(raw, context.Artifacts!.Raw.Frame);
        Assert.AreSame(preview, context.Artifacts[FrameArtifactRole.Preview].Frame);
        Assert.AreEqual("preview-v1", context.Artifacts[FrameArtifactRole.Preview].RecipeVersion);
    }

    [TestMethod]
    public async Task PreviewStep_CreatesMono8DerivativeAndPreservesMono16Raw()
    {
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 2, 1, CameraPixelFormat.Mono16,
            new byte[] { 0, 0, 0, 255 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0), new PreviewProcessingStepOptions(), Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        Assert.AreSame(raw, context.Artifacts!.Raw.Frame);
        var preview = context.Artifacts[FrameArtifactRole.Preview].Frame;
        Assert.AreEqual(CameraPixelFormat.Mono8, preview.PixelFormat);
        CollectionAssert.AreEqual(new byte[] { 0, 255 }, preview.PixelData.ToArray());
        Assert.IsNotNull(context.GetProcessingProduct(context.Artifacts[FrameArtifactRole.Preview].ArtifactId));
    }

    [TestMethod]
    public async Task PreviewStep_UsesConfiguredRecipeVersion()
    {
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 0, 255 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0),
            new PreviewProcessingStepOptions { RecipeVersion = "custom-preview-v2" }, Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("custom-preview-v2", context.Artifacts![FrameArtifactRole.Preview].RecipeVersion);
        Assert.AreEqual("default", context.ProcessingProducts.Single().Variant);
    }

    [TestMethod]
    public async Task PreviewStep_UsesSourceStrideForPaddedMono16Rows()
    {
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 2, 2, CameraPixelFormat.Mono16,
            new byte[] { 0, 1, 0, 2, 99, 99, 0, 3, 0, 4, 99, 99 },
            new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0), StrideBytes: 6);
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0), new PreviewProcessingStepOptions(), Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        var preview = context.Artifacts![FrameArtifactRole.Preview].Frame.PixelData.ToArray();
        Assert.AreEqual(0, preview[0]);
        Assert.AreEqual(0, preview[1]);
        Assert.IsGreaterThan(preview[1], preview[2]);
        Assert.AreEqual(byte.MaxValue, preview[3]);
    }

    [TestMethod]
    public async Task PreviewStep_DemosaicsBayerRawWithoutChangingSource()
    {
        var rawBytes = Enumerable.Range(0, 16)
            .SelectMany(index => BitConverter.GetBytes((ushort)(1000 + index * 100)))
            .ToArray();
        var original = rawBytes.ToArray();
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 4, 4, CameraPixelFormat.BayerRggb16,
            rawBytes, new FrameMetadata(TimeSpan.FromSeconds(1), 150, 0));
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0), new PreviewProcessingStepOptions(), Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        CollectionAssert.AreEqual(original, raw.PixelData.ToArray());
        var preview = context.Artifacts![FrameArtifactRole.Preview];
        Assert.AreEqual(CameraPixelFormat.Rgb24, preview.Frame.PixelFormat);
        Assert.AreEqual(4 * 4 * 3, preview.Frame.PixelData.Length);
        CollectionAssert.AreEqual(new[] { context.Artifacts.Raw.ArtifactId }, preview.SourceArtifactIds!.ToArray());
    }

    [TestMethod]
    public async Task PreviewStep_CopiesRgb24WithoutChangingSource()
    {
        var rawBytes = new byte[] { 10, 20, 30, 40, 50, 60 };
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 2, 1, CameraPixelFormat.Rgb24,
            rawBytes, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0), new PreviewProcessingStepOptions(), Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        var preview = context.Artifacts![FrameArtifactRole.Preview];
        Assert.AreEqual(CameraPixelFormat.Rgb24, preview.Frame.PixelFormat);
        CollectionAssert.AreEqual(rawBytes, preview.Frame.PixelData.ToArray());
        CollectionAssert.AreEqual(rawBytes, raw.PixelData.ToArray());
    }

    [TestMethod]
    public async Task PreviewStep_RepacksPaddedRgb24Rows()
    {
        var raw = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 2, CameraPixelFormat.Rgb24,
            new byte[] { 1, 2, 3, 99, 4, 5, 6, 99 },
            new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0), StrideBytes: 4);
        var context = new CaptureProcessingContext(CreateConfig(), CreateSubmission(raw));
        var step = new PreviewCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Preview", "Preview", 0), new PreviewProcessingStepOptions(), Adapter);

        await step.ProcessAsync(context, CancellationToken.None).ConfigureAwait(false);

        var preview = context.Artifacts![FrameArtifactRole.Preview].Frame;
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, preview.PixelData.ToArray());
        Assert.AreEqual(3, preview.StrideBytes);
        Assert.AreEqual(3, preview.Layout!.StrideBytes);
        Assert.AreEqual(6, preview.Layout.ByteLength);
    }

    [TestMethod]
    public async Task RollingCombinationStep_EmitsCombinedDerivativeAfterEveryCapture()
    {
        var step = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2 }, Adapter);
        var first = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 100, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var second = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 44, 1 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var firstContext = new CaptureProcessingContext(CreateConfig(), CreateSubmission(first));
        var secondContext = new CaptureProcessingContext(CreateConfig(), CreateSubmission(second));

        await step.ProcessAsync(firstContext, CancellationToken.None).ConfigureAwait(false);
        await step.ProcessAsync(secondContext, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual((ushort)100, BitConverter.ToUInt16(firstContext.Artifacts![FrameArtifactRole.Combined].Frame.PixelData.Span));
        Assert.AreEqual((ushort)200, BitConverter.ToUInt16(secondContext.Artifacts![FrameArtifactRole.Combined].Frame.PixelData.Span));
        Assert.AreSame(second, secondContext.Artifacts.Raw.Frame);
        Assert.AreEqual(2, step.BufferedFrameCount);
        var selectedWindow = secondContext.GetCurrentInputEvidence();
        Assert.HasCount(2, selectedWindow);
        Assert.IsTrue(selectedWindow.All(static input => input.Selected));

        var ageBoundedStep = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2, MaximumAgeMilliseconds = 500 }, Adapter);
        await ageBoundedStep.ProcessAsync(
            new CaptureProcessingContext(CreateConfig(), CreateSubmission(first)),
            CancellationToken.None).ConfigureAwait(false);
        var later = second with { TimestampUtc = DateTimeOffset.UnixEpoch.AddSeconds(1) };
        var laterContext = new CaptureProcessingContext(CreateConfig(), CreateSubmission(later));
        await ageBoundedStep.ProcessAsync(laterContext, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual((ushort)300, BitConverter.ToUInt16(
            laterContext.Artifacts![FrameArtifactRole.Combined].Frame.PixelData.Span));
        Assert.AreEqual(1, ageBoundedStep.BufferedFrameCount);
        var selectedAgeBounded = laterContext.GetCurrentInputEvidence().Where(static input => input.Selected).ToArray();
        Assert.HasCount(1, selectedAgeBounded);
        Assert.AreEqual(laterContext.Artifacts.Raw.ArtifactId, selectedAgeBounded[0].ArtifactId);
    }

    [TestMethod]
    public async Task RollingCombinationStep_EmitsBayerCombinedDerivative()
    {
        var step = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2 }, Adapter);
        var first = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.BayerRggb16,
            new byte[] { 100, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var second = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.BayerRggb16,
            new byte[] { 44, 1 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var firstContext = new CaptureProcessingContext(CreateConfig(), CreateSubmission(first));
        var secondContext = new CaptureProcessingContext(CreateConfig(), CreateSubmission(second));

        await step.ProcessAsync(firstContext, CancellationToken.None).ConfigureAwait(false);
        await step.ProcessAsync(secondContext, CancellationToken.None).ConfigureAwait(false);

        var combined = secondContext.Artifacts![FrameArtifactRole.Combined].Frame;
        Assert.AreEqual(CameraPixelFormat.BayerRggb16, combined.PixelFormat);
        Assert.AreEqual((ushort)200, BitConverter.ToUInt16(combined.PixelData.Span));
    }

    [TestMethod]
    public async Task RollingCombinationStep_CompatibilityChangeStartsFreshWindow()
    {
        var step = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2 }, Adapter);
        var first = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 100, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var second = new CameraFrame(DateTimeOffset.UnixEpoch.AddSeconds(1), 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 44, 1 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var changed = CreateConfig() with
        {
            Rig = CreateConfig().Rig with { Orientation = new RigOrientation(1, 0, 0) }
        };

        await step.ProcessAsync(
            new CaptureProcessingContext(CreateConfig(), CreateSubmission(first)),
            CancellationToken.None).ConfigureAwait(false);
        var changedContext = new CaptureProcessingContext(changed, CreateSubmission(second));
        await step.ProcessAsync(changedContext, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual((ushort)300, BitConverter.ToUInt16(
            changedContext.Artifacts![FrameArtifactRole.Combined].Frame.PixelData.Span));
        Assert.AreEqual(1, step.BufferedFrameCount);
    }

    [TestMethod]
    public async Task RollingCombinationStep_DeploymentLocationChangeStartsFreshWindow()
    {
        var step = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2 }, Adapter);
        var first = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 100, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var second = new CameraFrame(DateTimeOffset.UnixEpoch.AddSeconds(1), 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 44, 1 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        var hualapai = CreateConfig() with
        {
            DeploymentLocation = DeploymentLocationSnapshot.Create(
                "deployment", 1, "test", null, DateTimeOffset.UnixEpoch, null,
                35.347, -113.878, 0, "America/Phoenix")
        };
        var sidingSpring = CreateConfig() with
        {
            DeploymentLocation = DeploymentLocationSnapshot.Create(
                "deployment", 2, "test", null, DateTimeOffset.UnixEpoch.AddSeconds(1), null,
                -31.2733, 149.0700, 1165, "Australia/Sydney")
        };

        await step.ProcessAsync(
            new CaptureProcessingContext(hualapai, CreateSubmission(first)),
            CancellationToken.None).ConfigureAwait(false);
        var changedContext = new CaptureProcessingContext(sidingSpring, CreateSubmission(second));
        await step.ProcessAsync(changedContext, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual((ushort)300, BitConverter.ToUInt16(
            changedContext.Artifacts![FrameArtifactRole.Combined].Frame.PixelData.Span));
        Assert.AreEqual(1, step.BufferedFrameCount);
    }

    [TestMethod]
    public async Task RollingCombinationStep_CancellationDoesNotCommitTentativeWindow()
    {
        var step = new RollingCombinationCaptureProcessingStep(
            new CaptureProcessingStepMetadata("Rolling", "Rolling", 0),
            new RollingCombinationProcessingStepOptions { WindowSize = 2 }, Adapter);
        var first = new CameraFrame(DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
            new byte[] { 10, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0));
        await step.ProcessAsync(
            new CaptureProcessingContext(CreateConfig(), CreateSubmission(first)),
            CancellationToken.None).ConfigureAwait(false);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await step.ProcessAsync(
                new CaptureProcessingContext(CreateConfig(), CreateSubmission(new CameraFrame(
                    DateTimeOffset.UnixEpoch, 1, 1, CameraPixelFormat.Mono16,
                    new byte[] { 20, 0 }, new FrameMetadata(TimeSpan.FromSeconds(1), 1, 0)))),
                cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(1, step.BufferedFrameCount);
    }

    [TestMethod]
    public async Task FrameProcessingWorker_WhenDownstreamStepFails_PreservesRawArtifactForLaterSteps()
    {
        // Arrange
        var rawFrame = CreateFrame([1, 2, 3, 4]);
        var channel = new FrameProcessingChannel(capacity: 2);
        var observer = new RawArtifactObserverStep();
        var worker = new FrameProcessingWorker(
            channel,
            [new ThrowingProcessingStep(), observer],
            NullLogger.Instance);

        await channel.WriteAsync(
            new FrameProcessingItem(CreateConfig(), CreateSubmission(rawFrame)),
            CancellationToken.None).ConfigureAwait(false);
        channel.Complete();

        // Act
        await worker.RunAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreSame(rawFrame, observer.RawFrame);
    }

    private static CameraFrame CreateFrame(byte[] pixelData)
        => new(
            DateTimeOffset.UnixEpoch,
            Width: 2,
            Height: 2,
            CameraPixelFormat.Mono8,
            pixelData,
            new FrameMetadata(TimeSpan.FromSeconds(1), Gain: 1, TemperatureC: 0));

    private static CameraModuleConfig CreateConfig()
        => new(
            new ObservatoryLocation(0, 0, 0, "UTC"),
            new CameraModuleDescriptor("Test"),
            new CameraRigConfig(
                new SensorProfile("Test", 2, 2, 1, SensorColorMode.Mono, CameraPixelFormat.Mono8),
                new OpticsProfile("Test", 1, 1, 0),
                new RigOrientation(0, 0, 0),
                new PipelineExposureProfile(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1, 1)),
            CapturePipelineConfig.Empty);

    private static CaptureLoopSubmission CreateSubmission(CameraFrame? frame)
        => new(
            new CaptureRequest(DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), CaptureMode.Still),
            new CaptureResult(frame, new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null), TimeSpan.Zero, CaptureMode.Still, false),
            DateTimeOffset.UnixEpoch,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

    private sealed class ThrowingProcessingStep : ICaptureProcessingStep
    {
        public string Name => "Throwing";

        public int Order => 0;

        public ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
            => ValueTask.FromException(new InvalidOperationException("Expected test failure."));
    }


    private sealed class RawArtifactObserverStep : ICaptureProcessingStep
    {
        public string Name => "Observer";

        public int Order => 1;

        public CameraFrame? RawFrame { get; private set; }

        public ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
        {
            RawFrame = context.Artifacts?.Raw.Frame;
            return ValueTask.CompletedTask;
        }
    }
}
