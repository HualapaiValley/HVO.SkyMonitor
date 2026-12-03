using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class Linear16TransientExtractionTests
{
    private static readonly Linear16TransientExtractionOptions Options = new(
        MinimumResidualAdu: 20,
        MinimumComponentPixels: 2,
        MinimumIntegratedSignalAdu: 40,
        MaximumCandidates: 8,
        ProfileSampleCount: 4,
        MaximumSaturationBridgePixels: 8,
        MaximumForegroundPixels: 1_000,
        MaximumFragmentGapPixels: 0,
        MinimumFragmentAlignmentCosine: 0.95);

    [TestMethod]
    public void ExtractsElongatedComponentWithDeterministicGeometryAndProfiles()
    {
        var background = Enumerable.Repeat((ushort)10, 40).ToArray();
        var target = background.ToArray();
        for (var x = 1; x <= 6; x++)
        {
            target[2 * 8 + x] = (ushort)(100 + x * 10);
        }

        var result = Extract(target, background, 8, 5);

        Assert.AreEqual(1, result.Components.Count);
        var component = result.Components[0];
        Assert.AreEqual(17, component.FirstPixelIndex);
        Assert.AreEqual(1, component.BoundsX);
        Assert.AreEqual(2, component.BoundsY);
        Assert.AreEqual(6, component.BoundsWidth);
        Assert.AreEqual(1, component.BoundsHeight);
        Assert.AreEqual(6, component.LengthPixels, 1e-12);
        Assert.AreEqual(1, component.MeanWidthPixels, 1e-12);
        Assert.AreEqual(1, component.MaximumWidthPixels, 1e-12);
        Assert.AreEqual(0, component.SaturatedSampleCount);
        Assert.AreEqual(1, component.FragmentCount);
        Assert.AreEqual(4, component.WidthProfile.Count);
        Assert.AreEqual(0, component.WidthProfile[0].PositionMillionths);
        Assert.AreEqual(1_000_000, component.WidthProfile[^1].PositionMillionths);
        Assert.IsGreaterThan(0, component.StartX);
        Assert.IsGreaterThan(component.StartX, component.EndX);
        Assert.AreEqual(Linear16TransientExtraction.AlgorithmVersion, result.AlgorithmVersion);
    }

    [TestMethod]
    public void SaturatedCoreBridgesFragmentsWithoutSeedingAnIsolatedCandidate()
    {
        var background = new ushort[10];
        var target = new ushort[10];
        target[1] = 100;
        target[2] = 100;
        target[5] = 100;
        target[6] = 100;
        var saturation = Mask(10, 1, 3, 4, 9);

        var result = Linear16TransientExtraction.Extract(
            Frame(target, 10, 1),
            Frame(background, 10, 1),
            Linear16MaskOperations.Empty(10, 1),
            saturation,
            Options);

        Assert.AreEqual(1, result.Components.Count);
        Assert.AreEqual(2, result.Components[0].SaturatedSampleCount);
        Assert.AreEqual(2, result.Components[0].FragmentCount);
        Assert.AreEqual(6, result.Components[0].BoundsWidth);
        Assert.AreEqual(6, result.Components[0].LengthPixels, 1e-12);
        Assert.AreEqual(1, result.Components[0].MaximumWidthPixels, 1e-12);
        CollectionAssert.AreEqual(
            new double[] { 200, 0, 0, 200 },
            result.Components[0].BrightnessProfile.Select(static sample => sample.Value).ToArray());
        Assert.AreEqual(3, result.SaturatedPixelCount);
    }

    [TestMethod]
    public void HardExclusionWinsOverSaturationAndPositiveResiduals()
    {
        var background = new ushort[5];
        var target = new ushort[] { 100, 100, 100, 100, 100 };

        var result = Linear16TransientExtraction.Extract(
            Frame(target, 5, 1),
            Frame(background, 5, 1),
            Mask(5, 1, 2),
            Mask(5, 1, 2),
            Options);

        Assert.AreEqual(2, result.Components.Count);
        Assert.AreEqual(1, result.HardMaskedPixelCount);
        Assert.AreEqual(0, result.SaturatedPixelCount);
        Assert.IsTrue(result.Components.Select(static value => value.FirstPixelIndex).SequenceEqual([0, 3]));
    }

    [TestMethod]
    public void HardMaskRemovesSaturationOnlyBitsButPreservesPersistentOverlapAndNoSupport()
    {
        var effective = Mask(8, 1, 1, 2, 3, 4);
        var saturation = Mask(8, 1, 2, 3);
        var persistent = Mask(8, 1, 1, 2);

        var noSupport = Mask(8, 1, 3, 4);

        var hard = Linear16TransientExtraction.CreateHardExclusionMask(effective, saturation, noSupport, [persistent]);

        Assert.IsTrue(Linear16MaskOperations.IsExcluded(hard, 1, 0));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(hard, 2, 0));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(hard, 3, 0));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(hard, 4, 0));
    }

    [TestMethod]
    public void OrdersByFirstForegroundPixelWhenSaturationBridgeLeadsBounds()
    {
        var first = Linear16TransientExtraction.Extract(
            Frame([0, 0, 100, 100, 0, 0, 100, 100], 8, 1),
            Frame(new ushort[8], 8, 1),
            Linear16MaskOperations.Empty(8, 1),
            Mask(8, 1, 1),
            Options);

        Assert.HasCount(2, first.Components);
        Assert.AreEqual(2, first.Components[0].FirstPixelIndex);
        Assert.AreEqual(6, first.Components[1].FirstPixelIndex);
        Assert.AreEqual(1, first.Components[0].BoundsX);
        Assert.AreEqual(2, first.Components[0].LengthPixels, 1e-12);
        Assert.AreEqual(1, first.Components[0].MeanWidthPixels, 1e-12);
    }

    [TestMethod]
    public void ReturnsNoCandidateForNoiseAndReportsDeterministicLimitOverflow()
    {
        var noEvent = Extract([19, 0, 19], [0, 0, 0], 3, 1);
        Assert.IsEmpty(noEvent.Components);

        var limited = Linear16TransientExtraction.Extract(
            Frame([100, 100, 0, 100, 100], 5, 1),
            Frame(new ushort[5], 5, 1),
            Linear16MaskOperations.Empty(5, 1),
            Linear16MaskOperations.Empty(5, 1),
            Options with { MaximumCandidates = 1 });
        Assert.IsEmpty(limited.Components);
        Assert.IsTrue(limited.CandidateLimitExceeded);
        Assert.AreEqual(Linear16TransientExtractionLimit.Candidates, limited.Limit);
    }

    [TestMethod]
    [DataRow(64, false)]
    [DataRow(65, true)]
    public void MaximumSupportedCandidateBudgetSucceedsOrWithholdsTheWholeResult(int count, bool exceedsLimit)
    {
        var width = count * 3;
        var target = new ushort[width];
        for (var i = 0; i < count; i++)
            target[i * 3] = target[i * 3 + 1] = 100;
        var mask = Linear16MaskOperations.Empty(width, 1);
        var result = Linear16TransientExtraction.Extract(Frame(target, width, 1), Frame(new ushort[width], width, 1),
            mask, mask, Options with { MaximumCandidates = 64 });
        Assert.AreEqual(exceedsLimit, result.CandidateLimitExceeded);
        Assert.HasCount(exceedsLimit ? 0 : count, result.Components);
    }

    [TestMethod]
    public void GroupsNearbyAlignedFragmentsBeforeApplyingCandidateLimit()
    {
        var target = new ushort[] { 100, 100, 0, 0, 100, 100 };
        var result = Linear16TransientExtraction.Extract(
            Frame(target, 6, 1),
            Frame(new ushort[6], 6, 1),
            Linear16MaskOperations.Empty(6, 1),
            Linear16MaskOperations.Empty(6, 1),
            Options with { MaximumCandidates = 1, MaximumFragmentGapPixels = 2 });

        Assert.IsFalse(result.CandidateLimitExceeded);
        Assert.HasCount(1, result.Components);
        Assert.AreEqual(2, result.Components[0].FragmentCount);
        Assert.AreEqual(6, result.Components[0].BoundsWidth);
    }

    [TestMethod]
    public void RejectsMalformedInputsAndHonorsCancellationBeforeAllocation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => Linear16TransientExtraction.Extract(
            Frame([100, 100], 2, 1),
            Frame([0, 0], 2, 1),
            Linear16MaskOperations.Empty(2, 1),
            Linear16MaskOperations.Empty(2, 1),
            Options,
            cancellation.Token));
        Assert.ThrowsExactly<ArgumentException>(() => Linear16TransientExtraction.Extract(
            Frame([100, 100], 2, 1),
            Frame([0, 0, 0], 3, 1),
            Linear16MaskOperations.Empty(2, 1),
            Linear16MaskOperations.Empty(2, 1),
            Options));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Linear16TransientExtraction.Extract(
            Frame([100, 100], 2, 1),
            Frame([0, 0], 2, 1),
            Linear16MaskOperations.Empty(2, 1),
            Linear16MaskOperations.Empty(2, 1),
            Options with { ProfileSampleCount = 1 }));

        var dense = Linear16TransientExtraction.Extract(
            Frame([100, 100, 100], 3, 1),
            Frame([0, 0, 0], 3, 1),
            Linear16MaskOperations.Empty(3, 1),
            Linear16MaskOperations.Empty(3, 1),
            Options with { MaximumForegroundPixels = 2 });
        Assert.IsTrue(dense.CandidateLimitExceeded);
        Assert.IsEmpty(dense.Components);
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(7, 20)]
    [DataRow(8, 65_535)]
    [DataRow(9, 255)]
    [DataRow(13, 32_768)]
    [DataRow(16, 1)]
    [DataRow(31, 65_535)]
    [DataRow(65, 20)]
    public void PaddedRowsAndBitPackedMasksMatchScalarResiduals(int width, int threshold)
    {
        const int height = 5;
        var count = width * height;
        var target = new ushort[count];
        var background = new ushort[count];
        var residuals = new ushort[count];
        var hard = new List<int>();
        var saturated = new List<int>();
        var visibleSaturation = new List<int>();
        for (var i = 0; i < count; i++)
        {
            background[i] = (ushort)((i * 40_507 + width * 317) & 0xffff);
            target[i] = (ushort)((i * 19_001 + width * 8_719) & 0xffff);
            if (i % 5 == 0)
            {
                background[i] = 0;
                target[i] = (ushort)(threshold - (i & 1));
            }
            var isHard = i % 47 is 7 or 8 or 22;
            var isSaturated = i % 47 is 8 or 15 or 16;
            if (isHard)
            {
                hard.Add(i);
            }
            if (isSaturated)
            {
                saturated.Add(i);
                if (!isHard)
                {
                    visibleSaturation.Add(i);
                }
            }
            var difference = target[i] - background[i];
            if (!isHard && !isSaturated && difference >= threshold)
            {
                residuals[i] = (ushort)difference;
            }
        }

        var options = Options with { MinimumComponentPixels = 1, MinimumIntegratedSignalAdu = 1, MaximumCandidates = 64 };
        var expected = Linear16TransientExtraction.Extract(
            Frame(residuals, width, height), Frame(new ushort[count], width, height),
            Mask(width, height), Mask(width, height, [.. visibleSaturation]), options with { MinimumResidualAdu = 1 });
        var actual = Linear16TransientExtraction.Extract(
            Frame(target, width, height, padding: 3), Frame(background, width, height, padding: 1),
            Mask(width, height, [.. hard]), Mask(width, height, [.. saturated]),
            options with { MinimumResidualAdu = (ushort)threshold });

        AssertResult(expected with
        {
            ForegroundPixelCount = residuals.Count(static value => value > 0),
            HardMaskedPixelCount = hard.Count,
            SaturatedPixelCount = visibleSaturation.Count,
            BytesScanned = (4 * width + 4) * height + 2 * ((count + 7) / 8)
        }, actual);
    }

    [TestMethod]
    public void SaturationBridgeAndThreeFragmentGroupsMatchTheCompleteV1Result()
    {
        const int width = 25;
        const int height = 3;
        var values = new ushort[width * height];
        foreach (var x in new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 14, 15 })
        {
            values[width + x] = 100;
        }

        var actual = Linear16TransientExtraction.Extract(
            Frame(values, width, height, padding: 1), Frame(new ushort[values.Length], width, height, padding: 3),
            Mask(width, height, width + 7, width + 8), Mask(width, height, width + 4, width + 7, 20),
            Options with { MaximumCandidates = 1, MaximumFragmentGapPixels = 3 });

        var component = new Linear16TransientComponent(
            27, 2, 1, 14, 1, 2.5, 1.5, 15.5, 1.5, 14, 8d / 14, 1, 800, 100, 1, 4,
            [new(0, 1), new(333_333, 1), new(666_666, 1), new(1_000_000, 1)],
            [new(0, 300), new(333_333, 100), new(666_666, 200), new(1_000_000, 200)]);
        AssertResult(new([component], 8, 2, 2, false, null, 332, "linear16-transient-components-pca-v1"), actual);
    }

    [TestMethod]
    [DataRow(30, 2, 0)]
    [DataRow(31, 1, 31)]
    public void SaturatedIslandCanUseTheWholeQueueBeforeItsBridgeLimitIsKnown(
        int maximumBridge, int components, int bridgedSamples)
    {
        const int width = 33;
        var values = new ushort[width];
        values[0] = values[^1] = 100;
        var result = Linear16TransientExtraction.Extract(
            Frame(values, width, 1), Frame(new ushort[width], width, 1), Mask(width, 1),
            Mask(width, 1, [.. Enumerable.Range(1, 31)]),
            Options with { MinimumComponentPixels = 1, MaximumSaturationBridgePixels = maximumBridge });
        Assert.HasCount(components, result.Components);
        Assert.AreEqual(31, result.SaturatedPixelCount);
        Assert.AreEqual(2, result.ForegroundPixelCount);
        Assert.AreEqual(bridgedSamples, result.Components.Sum(static value => value.SaturatedSampleCount));
        Assert.AreEqual(2, result.Components.Sum(static value => value.FragmentCount));
        Assert.AreEqual(200, result.Components.Sum(static value => value.IntegratedSignalAdu));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EmptyAndSaturatedFramesIgnorePreviousScratch(bool saturatedOnly)
    {
        const int width = 19;
        var signal = Frame(Enumerable.Repeat((ushort)100, width).ToArray(), width, 1);
        var dark = Frame(new ushort[width], width, 1);
        var empty = Mask(width, 1);
        var isolated = Mask(width, 1, 0, 7, 8, 15, 16, 18);
        _ = Linear16TransientExtraction.Extract(signal, dark, empty, isolated, Options);

        var quiet = Linear16TransientExtraction.Extract(dark, dark, Mask(width, 1, 7),
            saturatedOnly ? isolated : empty, Options);
        AssertResult(new([], 0, 1, saturatedOnly ? 5 : 0, false, null, 82, "linear16-transient-components-pca-v1"), quiet);

        // The next nonempty call searches the same bucket, including the previous frame's saturated positions.
        var single = new ushort[width];
        single[18] = 100;
        var next = Linear16TransientExtraction.Extract(Frame(single, width, 1), dark, empty, empty,
            Options with { MinimumComponentPixels = 1 });
        Assert.HasCount(1, next.Components);
        Assert.AreEqual(18, next.Components[0].FirstPixelIndex);
        Assert.AreEqual(1d, next.Components[0].BoundsWidth);
        Assert.AreEqual(0, next.Components[0].SaturatedSampleCount);
    }

    [TestMethod]
    public void ForegroundLimitCountsOnlyThroughTheFirstOverflowingLane()
    {
        const int width = 17;
        var bright = Enumerable.Repeat((ushort)100, width * 2).ToArray();
        var result = Linear16TransientExtraction.Extract(
            Frame(bright, width, 2, padding: 1), Frame(new ushort[bright.Length], width, 2, padding: 3),
            Mask(width, 2, 0, 5, 8, 16), Mask(width, 2, 0, 2, 6, 15), Options with { MaximumForegroundPixels = 2 });
        AssertResult(new([], 3, 1, 1, true, Linear16TransientExtractionLimit.ForegroundPixels, 154,
            "linear16-transient-components-pca-v1"), result);
    }

    [TestMethod]
    [DataRow(16, Linear16TransientExtractionLimit.Candidates)]
    [DataRow(17, Linear16TransientExtractionLimit.RawComponents)]
    public void ReturnsTheExactLimitForSeparatedSeeds(int seeds, Linear16TransientExtractionLimit limit)
    {
        var width = 2 * seeds - 1;
        var values = Enumerable.Range(0, width).Select(static i => (ushort)((i & 1) == 0 ? 100 : 0)).ToArray();
        var result = Linear16TransientExtraction.Extract(
            Frame(values, width, 1), Frame(new ushort[width], width, 1), Mask(width, 1), Mask(width, 1),
            Options with { MinimumComponentPixels = 1, MaximumCandidates = 1 });
        AssertResult(new([], seeds, 0, 0, true, limit, width * 4 + 2 * ((width + 7) / 8),
            "linear16-transient-components-pca-v1"), result);
    }

    [TestMethod]
    [DataRow(19, false)]
    [DataRow(19, true)]
    [DataRow(4095, false)]
    public void CancellationDuringTheLastRowPrecedesAQuietResultOrForegroundLimit(int width, bool saturatedOnly)
    {
        using var cancellation = new CancellationTokenSource();
        var values = new ushort[2 * width];
        if (width == 4095)
        {
            // A global 4096-pixel checkpoint falls inside this row, before the second foreground pixel.
            values[width + 3] = values[width + 4] = 100;
        }
        var target = Frame(values, width, 2);
        using var memory = new CancelOnSecondSpan(target.PixelData.ToArray(), cancellation);
        var exception = Assert.ThrowsExactly<OperationCanceledException>(() => Linear16TransientExtraction.Extract(
            target with { PixelData = memory.Rows }, Frame(new ushort[values.Length], width, 2),
            Mask(width, 2), saturatedOnly ? Mask(width, 2, 7, 8) : Mask(width, 2),
            Options with { MaximumForegroundPixels = 1 }, cancellation.Token));
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
    }

    [TestMethod]
    public void CancelledComponentCanBeRetriedWithCleanScratch()
    {
        var target = Frame([0, 100, 110, 0, 120, 130], 6, 1);
        var background = Frame(new ushort[6], 6, 1);
        var hard = Mask(6, 1);
        var saturated = Mask(6, 1, 3);
        var expected = Linear16TransientExtraction.Extract(target, background, hard, saturated, Options);
        using var cancellation = new CancellationTokenSource();
        // The second span is requested for component signal, after both scratch buffers have been rented.
        using var memory = new CancelOnSecondSpan(target.PixelData.ToArray(), cancellation);
        var exception = Assert.ThrowsExactly<OperationCanceledException>(() => Linear16TransientExtraction.Extract(
            target with { PixelData = memory.Rows }, background, hard, saturated, Options, cancellation.Token));
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        AssertResult(expected, Linear16TransientExtraction.Extract(target, background, hard, saturated, Options));
    }

    [TestMethod]
    public void HardMaskPreservesUnionPaddingAndInputOwnership()
    {
        var effective = Mask(9, 1, 0, 6, 7, 8);
        var saturation = Mask(9, 1, 6, 7, 8);
        var noSupport = Mask(9, 1, 8);
        var persistent = Mask(9, 1, 7);
        var extra = Mask(9, 1, 1);
        var singleton = Linear16TransientExtraction.CreateHardExclusionMask(effective, saturation, noSupport, [persistent]);
        var union = Linear16TransientExtraction.CreateHardExclusionMask(effective, saturation, noSupport, [persistent, extra]);
        CollectionAssert.AreEqual(new byte[] { 0x81, 1 }, singleton.Bits.ToArray());
        CollectionAssert.AreEqual(new byte[] { 0x83, 1 }, union.Bits.ToArray());
        CollectionAssert.AreEqual(new byte[] { 0x80, 0 }, persistent.Bits.ToArray());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    public void RejectsNonpositiveBridgeLimitsEvenOnQuietFrames(int limit)
    {
        var frame = Frame([0], 1, 1);
        var mask = Mask(1, 1);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Linear16TransientExtraction.Extract(
            frame, frame, mask, mask, Options with { MaximumSaturationBridgePixels = limit }));
    }

    // Record equality compares profile arrays by identity. Round-trip JSON also compares their values and signed zeros.
    private static void AssertResult(Linear16TransientExtractionResult expected, Linear16TransientExtractionResult actual)
        => Assert.AreEqual(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    private sealed class CancelOnSecondSpan(byte[] bytes, CancellationTokenSource cancellation) : MemoryManager<byte>
    {
        private int spanReads;

        public ReadOnlyMemory<byte> Rows => CreateMemory(bytes.Length);

        public override Span<byte> GetSpan()
        {
            if (++spanReads == 2)
            {
                cancellation.Cancel();
            }
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }

    private static Linear16TransientExtractionResult Extract(
        IReadOnlyList<ushort> target,
        IReadOnlyList<ushort> background,
        int width,
        int height)
        => Linear16TransientExtraction.Extract(
            Frame(target, width, height),
            Frame(background, width, height),
            Linear16MaskOperations.Empty(width, height),
            Linear16MaskOperations.Empty(width, height),
            Options);

    private static Linear16Frame Frame(IReadOnlyList<ushort> values, int width, int height, int padding = 0)
    {
        var stride = width * 2 + padding;
        var bytes = new byte[stride * height];
        bytes.AsSpan().Fill(0xff);
        for (var index = 0; index < values.Count; index++)
        {
            var offset = index / width * stride + index % width * 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), values[index]);
        }
        return new Linear16Frame(width, height, stride, CameraPixelFormat.Mono16, bytes);
    }

    private static Linear16PixelMask Mask(int width, int height, params int[] pixels)
    {
        var bits = new byte[Linear16MaskOperations.RequiredByteLength(width, height)];
        foreach (var pixel in pixels)
        {
            bits[pixel >> 3] |= (byte)(1 << (pixel & 7));
        }
        return new Linear16PixelMask(width, height, bits);
    }
}

[TestClass]
[TestCategory("Performance")]
[TestProperty("Area", "Transients")]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class Linear16TransientExtractionAllocationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WarmExtractionAllocatesLessThanOneLargeObjectPerCall(bool active)
    {
        const int width = 1024;
        const int height = 1024;
        var bytes = new byte[width * height * 2];
        if (active)
        {
            bytes[2] = bytes[4] = 100;
        }
        var target = new Linear16Frame(width, height, width * 2, CameraPixelFormat.Mono16, bytes);
        var background = target with { PixelData = new byte[bytes.Length] };
        var mask = Linear16MaskOperations.Empty(width, height);
        var options = new Linear16TransientExtractionOptions(20, 2, 40, 8, 4, 8, 1_000, 0, 0.95);
        var warm = Linear16TransientExtraction.Extract(target, background, mask, mask, options);
        Assert.AreEqual(active ? 1 : 0, warm.Components.Count);

        const int repetitions = 8;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var call = 0; call < repetitions; call++)
        {
            _ = Linear16TransientExtraction.Extract(target, background, mask, mask, options);
        }
        var bytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - before) / repetitions;
        Assert.IsLessThan(85_000L, bytesPerCall, $"Warm extraction allocated {bytesPerCall} bytes/call.");
    }
}
