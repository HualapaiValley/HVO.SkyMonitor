using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
public sealed class Linear16TemporalBackgroundTests
{
    [TestMethod]
    public void ComputesRoundedNormalizedMeanAndMarksUnsupportedPixels()
    {
        var firstMask = Mask(2, 1, 1);
        var secondMask = Mask(2, 1, 1);
        var result = Linear16TemporalBackground.Compute(
        [
            new Linear16TemporalFrame(Frame(110, 130), firstMask, 10, 2, 1),
            new Linear16TemporalFrame(Frame(210, 230), secondMask, 10, 1, 1)
        ], 20);

        CollectionAssert.AreEqual(U16(220, 20), result.PixelData.ToArray());
        Assert.AreEqual(2, result.IncludedSamples);
        Assert.AreEqual(2, result.MaskedSamples);
        Assert.IsFalse(Linear16MaskOperations.IsExcluded(result.NoSupportMask, 0, 0));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(result.NoSupportMask, 1, 0));
        Assert.AreEqual(Linear16TemporalBackground.AlgorithmVersion, result.AlgorithmVersion);
    }

    [TestMethod]
    public void UsesAvailableUnmaskedSupportWithoutAllocatingAccumulatorPlane()
    {
        var result = Linear16TemporalBackground.Compute(
        [
            new Linear16TemporalFrame(Frame(10, 20), Mask(2, 1, 0), 0),
            new Linear16TemporalFrame(Frame(12, 22), Mask(2, 1, 1), 0),
            new Linear16TemporalFrame(Frame(14, 24), Mask(2, 1), 0)
        ], 0);

        CollectionAssert.AreEqual(U16(13, 22), result.PixelData.ToArray());
        Assert.AreEqual(4, result.IncludedSamples);
        Assert.AreEqual(2, result.MaskedSamples);
    }

    [TestMethod]
    public void PinsNormalizationAndMeanTieRoundingAndRejectsOverflow()
    {
        var result = Linear16TemporalBackground.Compute(
        [
            new Linear16TemporalFrame(Frame(11, 9, ushort.MaxValue), Mask(3, 1), 10, 1, 2),
            new Linear16TemporalFrame(Frame(13, 10, ushort.MaxValue), Mask(3, 1), 10, 1, 2)
        ], 10);

        CollectionAssert.AreEqual(U16(12, 10, 32773), result.PixelData.ToArray());

        var overflow = Linear16TemporalBackground.Compute(
        [
            new Linear16TemporalFrame(Frame(ushort.MaxValue, 0), Mask(2, 1), 0, uint.MaxValue, 1)
        ], 0);
        CollectionAssert.AreEqual(U16(0, 0), overflow.PixelData.ToArray());
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(overflow.NoSupportMask, 0, 0));
        Assert.IsFalse(Linear16MaskOperations.IsExcluded(overflow.NoSupportMask, 1, 0));
    }

    [TestMethod]
    public void SaturationAndRggbReductionUseInclusiveAnyPhotositeSemantics()
    {
        var source = new Linear16Frame(2, 2, 4, CameraPixelFormat.BayerRggb16, U16(10, 20, 30, 4000));
        var saturation = Linear16MaskOperations.CreateSaturationMask(source, 4000);
        var detector = Linear16MaskOperations.ReduceRggb16ToDetector(saturation);

        Assert.IsTrue(Linear16MaskOperations.IsExcluded(saturation, 1, 1));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(detector, 0, 0));
        Assert.AreEqual(1, detector.Width);
        Assert.AreEqual(1, detector.Height);
    }

    [TestMethod]
    public void CombinesMasksAndRasterizesPersistentCircularSupportsDeterministically()
    {
        var stars = Linear16MaskOperations.CreateCircularSupportMask(
            8,
            4,
            [new Linear16CircularMaskRegion(2.5, 1.5, 1), new Linear16CircularMaskRegion(4.5, 1.5, 1)]);
        var obstruction = Mask(8, 4, 31);
        var combined = Linear16MaskOperations.Combine([stars, obstruction]);
        var repeated = Linear16MaskOperations.Combine([stars, obstruction]);

        CollectionAssert.AreEqual(combined.Bits.ToArray(), repeated.Bits.ToArray());
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(combined, 2, 1));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(combined, 4, 1));
        Assert.IsTrue(Linear16MaskOperations.IsExcluded(combined, 7, 3));
        Assert.AreEqual(4, combined.Bits.Length);
    }

    [TestMethod]
    public void EncodingSpansRowsWithoutRowPaddingAndClearsFinalPadding()
    {
        var mask = Mask(5, 2, 0, 4, 5, 7, 8, 9);

        CollectionAssert.AreEqual(new byte[] { 0b1011_0001, 0b0000_0011 }, mask.Bits.ToArray());
    }

    [TestMethod]
    public void RejectsInvalidMasksNormalizationAndCancellation()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Linear16MaskOperations.Combine([]));
        Assert.ThrowsExactly<ArgumentException>(() => Linear16MaskOperations.Combine(
            [new Linear16PixelMask(2, 2, new byte[] { 0b1111_0000 })]));
        Assert.ThrowsExactly<ArgumentException>(() => Linear16TemporalBackground.Compute(
            [new Linear16TemporalFrame(Frame(1), Mask(1, 1), 0, 0, 1)], 0));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => Linear16TemporalBackground.Compute(
            [new Linear16TemporalFrame(Frame(1), Mask(1, 1), 0)], 0, cancellation.Token));
    }

    [TestMethod]
    [DataRow(9, 3, 3, 3)]
    [DataRow(256, 2, 0, 1)]
    [DataRow(257, 3, 1, 2)]
    [DataRow(513, 3, 3, 5)]
    [DataRow(777, 5, 4, 9)]
    public void MatchesExactReferenceAcrossRowsTilesAndNormalizations(int width, int height, int padding, int count)
    {
        (uint Numerator, uint Denominator, ushort BlackLevel)[] factors =
        [
            (1, 1, 32768),
            (uint.MaxValue, uint.MaxValue, 64),
            (1, 2, 32768),
            (2, 3, 0),
            (65537, 65535, 0),
            (65538, 65535, ushort.MaxValue),
            (uint.MaxValue, uint.MaxValue - 1, 32768),
            (uint.MaxValue, 1, 0),
            (1, uint.MaxValue, ushort.MaxValue)
        ];
        var pixelCount = width * height;
        var sources = new List<Linear16TemporalFrame>(count);
        for (var frameIndex = 0; frameIndex < count; frameIndex++)
        {
            var (numerator, denominator, blackLevel) = factors[frameIndex];
            ushort[] boundarySamples = [0, 1, (ushort)(blackLevel / 2), blackLevel, 32767, 32768, 32769, 65534, 65535];
            var stride = width * 2 + padding;
            var storage = new byte[stride * height + 1].AsMemory(1);
            storage.Span.Fill(byte.MaxValue);
            var mask = new byte[(pixelCount + 7) / 8];
            for (var index = 0; index < pixelCount; index++)
            {
                var sample = index % 3 == 0
                    ? boundarySamples[(index / 3 + frameIndex) % boundarySamples.Length]
                    : (ushort)(2025 + index * 40503 + frameIndex * 7919);
                BinaryPrimitives.WriteUInt16LittleEndian(storage.Span[(index / width * stride + index % width * 2)..], sample);
                if (index == pixelCount - 1 || ((index + frameIndex) % 17 == 0) || index % 257 == 255)
                {
                    mask[index / 8] |= (byte)(1 << (index % 8));
                }
            }
            sources.Add(new(new(width, height, stride, CameraPixelFormat.Mono16, storage),
                new(width, height, mask), blackLevel, numerator, denominator));
        }

        AssertMatchesExactReference(sources, 32768);
        AssertMatchesExactReference(sources.ToArray(), 64);
        AssertMatchesExactReference(sources.AsReadOnly(), ushort.MaxValue);
    }

    [TestMethod]
    [DataRow(65536)]
    [DataRow(65537)]
    public void PreservesMaximumSampleAtAccumulatorBoundary(int count)
    {
        const int Width = 256;
        var samples = Enumerable.Repeat(ushort.MaxValue, Width).ToArray();
        var source = new Linear16TemporalFrame(Frame(samples), Mask(Width, 1), 0);
        var frames = Enumerable.Repeat(source, count).ToArray();

        var result = Linear16TemporalBackground.Compute(frames, 0);

        CollectionAssert.AreEqual(U16(samples), result.PixelData.ToArray());
        CollectionAssert.AreEqual(new byte[Width / 8], result.NoSupportMask.Bits.ToArray());
        Assert.AreEqual((long)Width * count, result.IncludedSamples);
        Assert.AreEqual(0L, result.MaskedSamples);
    }

    [TestMethod]
    public void PinsWideRationalMidpointsAndOverflowOnBothSidesOfBlack()
    {
        const int Width = 257;
        ushort[] boundary = [0, 1, 2, 32766, 32767, 32768, 32769, 32770, 65533, 65534, 65535];
        var samples = Enumerable.Range(0, Width).Select(index => boundary[index % boundary.Length]).ToArray();
        var source = Frame(samples);
        var mask = Mask(Width, 1, 7, 8, 255, 256);
        Linear16TemporalFrame[] frames =
        [
            new(source, mask, 32768, uint.MaxValue, uint.MaxValue - 1),
            new(source, mask, 32768, uint.MaxValue, 2),
            new(source, mask, 32768, 1, 2),
            new(source, mask, 32768, 3, 2),
            new(source, mask, 32768, uint.MaxValue - 1, uint.MaxValue)
        ];
        foreach (var outputBlack in new ushort[] { 0, 1, 32768, 65534, 65535 })
        {
            AssertMatchesExactReference(frames, outputBlack);
            foreach (var frame in frames)
            {
                AssertMatchesExactReference(new[] { frame }, outputBlack);
            }
        }
    }

    [TestMethod]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(129)]
    [DataRow(32767)]
    [DataRow(32768)]
    [DataRow(32769)]
    [DataRow(33027)]
    public void CombinesOwnedMasksAcrossVectorAndCancellationBlocks(int width)
    {
        var a = new byte[(width + 7) / 8];
        var b = new byte[a.Length];
        for (var index = 0; index < a.Length; index++)
        {
            a[index] = (byte)(index * 181 + 0x51);
            b[index] = (byte)(((index >> 3) ^ index) * 83 + 0x2b);
        }
        var validBits = (byte)(byte.MaxValue >> ((8 - width % 8) % 8));
        a[^1] &= validBits;
        b[^1] &= validBits;
        var expected = a.Zip(b, static (left, right) => (byte)(left | right)).ToArray();

        var result = Linear16MaskOperations.Combine([new(width, 1, a), new(width, 1, b)]);
        Array.Clear(a);
        Array.Clear(b);

        Assert.AreEqual(width, result.Width);
        Assert.AreEqual(1, result.Height);
        CollectionAssert.AreEqual(expected, result.Bits.ToArray());
        Assert.AreEqual(0, result.Bits.Span[^1] & ~validBits);
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(6)]
    [DataRow(8)]
    [DataRow(14)]
    [DataRow(16)]
    [DataRow(24)]
    [DataRow(34)]
    [DataRow(256)]
    public void ReducesAllPhotositePhasesAcrossUnalignedAndAlignedRows(int width)
    {
        const int Height = 10;
        var storage = new byte[(width * Height + 7) / 8];
        for (var index = 0; index < width * Height; index++)
        {
            if ((index * 37 + index / width * 11) % 17 < 3 || index == width * Height - 1)
            {
                storage[index / 8] |= (byte)(1 << (index % 8));
            }
        }
        var outputWidth = width / 2;
        var outputHeight = Height / 2;
        var expected = new byte[(outputWidth * outputHeight + 7) / 8];
        for (var index = 0; index < width * Height; index++)
        {
            if ((storage[index / 8] & (1 << (index % 8))) != 0)
            {
                var cell = index / width / 2 * outputWidth + index % width / 2;
                expected[cell / 8] |= (byte)(1 << (cell % 8));
            }
        }

        var result = Linear16MaskOperations.ReduceRggb16ToDetector(new(width, Height, storage));

        Assert.AreEqual(outputWidth, result.Width);
        Assert.AreEqual(outputHeight, result.Height);
        CollectionAssert.AreEqual(expected, result.Bits.ToArray());
    }

    [TestMethod]
    public void CircularMasksAgreeWithBruteForceAtTangenciesEdgesAndPadding()
    {
        const int Width = 259;
        const int Height = 7;
        Linear16CircularMaskRegion[] regions =
        [
            new(-2.5, -1.5, 4), new(7.5, 2.5, 5), new(8.25, 2.75, 2.375),
            new(258.5, 6.5, 1), new(270, -4, 2), new(128.5, 20.5, 15)
        ];
        var expected = new byte[(Width * Height + 7) / 8];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (regions.Any(region =>
                {
                    var dx = x + 0.5 - region.CenterX;
                    var dy = y + 0.5 - region.CenterY;
                    return dx * dx + dy * dy <= region.RadiusPixels * region.RadiusPixels;
                }))
                {
                    var index = y * Width + x;
                    expected[index / 8] |= (byte)(1 << (index % 8));
                }
            }
        }

        var result = Linear16MaskOperations.CreateCircularSupportMask(Width, Height, regions);

        CollectionAssert.AreEqual(expected, result.Bits.ToArray());
    }

    [TestMethod]
    public void SaturationIgnoresOddStridePaddingAndIncludesThreshold()
    {
        var storage = new byte[] { 0, 0, 0xff, 0, 0, 1, 0xff, 0xff, 0xff, 1, 1, 0xfe, 0, 0xff };
        var frame = new Linear16Frame(3, 2, 7, CameraPixelFormat.Mono16, storage);
        var result = Linear16MaskOperations.CreateSaturationMask(frame, 256);

        CollectionAssert.AreEqual(new byte[] { 0b0001_1100 }, result.Bits.ToArray());
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, true)]
    public void ObservesMidRowCancellationAtTheNextRowOnly(int height, bool shouldCancel)
    {
        const int Width = 257;
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        using var pixels = new ObservedMemory(new byte[Width * height * 2], () =>
        {
            if (++reads == 1)
            {
                cancellation.Cancel();
            }
        });
        var source = new Linear16TemporalFrame(
            new(Width, height, Width * 2, CameraPixelFormat.Mono16, pixels.Buffer), Mask(Width, height), 0);
        var frames = new List<Linear16TemporalFrame> { source };
        if (shouldCancel)
        {
            var exception = Assert.ThrowsExactly<OperationCanceledException>(() =>
                Linear16TemporalBackground.Compute(frames, 0, cancellation.Token));
            Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        }
        else
        {
            var result = Linear16TemporalBackground.Compute(frames, 0, cancellation.Token);
            Assert.AreEqual((long)Width, result.IncludedSamples);
            CollectionAssert.AreEqual(new byte[Width * 2], result.PixelData.ToArray());
        }
        Assert.AreEqual(Width, reads);
    }

    [TestMethod]
    public void InvalidInputsPreserveExceptionDetailsAndCancellationPrecedence()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var first = new Linear16TemporalFrame(Frame(new ushort[257]), Mask(257, 1), 0);
        var differentStride = first with { Frame = first.Frame with { StrideBytes = 515, PixelData = new byte[515] } };
        var invalidStride = first with { Frame = first.Frame with { StrideBytes = 513 } };
        var invalidStorage = first with { Frame = first.Frame with { PixelData = new byte[513] } };
        var invalidFormat = first with { Frame = first.Frame with { PixelFormat = CameraPixelFormat.BayerRggb16 } };
        var invalidMask = first with { ExclusionMask = Mask(1, 1) };
        var badPadding = new Linear16PixelMask(257, 1, new byte[32].Append((byte)0x80).ToArray());
        AssertArgument(() => Linear16TemporalBackground.Compute(null!, 0, cancellation.Token), new ArgumentNullException("frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([], 0), new ArgumentException("At least one temporal source is required.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, null!], 0), new ArgumentException("Temporal sources must not contain null entries.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, differentStride], 0), new ArgumentException("All temporal sources must have compatible dimensions.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, invalidStride], 0), new ArgumentException("Temporal source layout is invalid.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, invalidStorage], 0), new ArgumentException("Temporal source storage must exactly match its layout.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, invalidFormat], 0), new ArgumentException("Temporal sources require Mono16 pixels and a positive normalization factor.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, first with { NormalizationDenominator = 0 }], 0), new ArgumentException("Temporal sources require Mono16 pixels and a positive normalization factor.", "frames"));
        AssertArgument(() => Linear16TemporalBackground.Compute([first, invalidMask], 0), new ArgumentException("Temporal source mask dimensions do not match its frame.", "frames"));
        AssertArgument(() => Linear16MaskOperations.Combine([first.ExclusionMask, badPadding]), new ArgumentException("Mask storage or padding bits are invalid.", "masks"));
        AssertArgument(() => Linear16MaskOperations.Combine([first.ExclusionMask, Mask(1, 1)]), new ArgumentException("All masks must have compatible dimensions.", "masks"));
        AssertArgument(() => Linear16MaskOperations.ReduceRggb16ToDetector(badPadding, cancellation.Token), new ArgumentException("Mask storage or padding bits are invalid.", "sourceMask"));
        AssertArgument(() => Linear16MaskOperations.CreateCircularSupportMask(257, 1, [new(0, 0, double.NaN)]), new ArgumentOutOfRangeException("regions"));
        var exception = Assert.ThrowsExactly<OperationCanceledException>(() => Linear16TemporalBackground.Compute([first, invalidMask], 0, cancellation.Token));
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.ThrowsExactly<OperationCanceledException>(() => Linear16MaskOperations.Combine([], cancellation.Token));
        Assert.ThrowsExactly<OperationCanceledException>(() => Linear16MaskOperations.ReduceRggb16ToDetector(Mask(1, 1), cancellation.Token));
    }

    [TestMethod]
    public void ReadsFirstSourceBeforeValidatingLaterSource()
    {
        const int Width = 257;
        using var pixels = new ObservedMemory(new byte[Width * 2], () =>
            throw new InvalidOperationException("Pixel buffer unavailable."));
        var first = new Linear16TemporalFrame(
            new(Width, 1, Width * 2, CameraPixelFormat.Mono16, pixels.Buffer), Mask(Width, 1), 0);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
            Linear16TemporalBackground.Compute([first, first with { NormalizationNumerator = 0 }], 0));

        Assert.AreEqual("Pixel buffer unavailable.", exception.Message);
    }

    [TestMethod]
    public void CombineChecksCancellationAfterAcquiringTheSourceSpan()
    {
        const int Width = 32776;
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        using var bits = new ObservedMemory(new byte[Width / 8], () =>
        {
            if (++reads == 3)
            {
                cancellation.Cancel();
            }
        });
        var mask = new Linear16PixelMask(Width, 1, bits.Buffer);

        var exception = Assert.ThrowsExactly<OperationCanceledException>(() =>
            Linear16MaskOperations.Combine([mask, null!], cancellation.Token));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.AreEqual(3, reads);
    }

    private static void AssertArgument<T>(Action action, T expected) where T : ArgumentException
    {
        var actual = Assert.ThrowsExactly<T>(action);
        Assert.AreEqual(expected.Message, actual.Message);
        Assert.AreEqual(expected.ParamName, actual.ParamName);
    }

    private static void AssertMatchesExactReference(IReadOnlyList<Linear16TemporalFrame> frames, ushort outputBlack)
    {
        var width = frames[0].Frame.Width;
        var height = frames[0].Frame.Height;
        var expectedPixels = new byte[width * height * 2];
        var expectedMask = new byte[(width * height + 7) / 8];
        long included = 0;
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            var sum = BigInteger.Zero;
            var count = 0;
            foreach (var source in frames)
            {
                if ((source.ExclusionMask.Bits.Span[pixel / 8] & (1 << (pixel % 8))) != 0)
                {
                    continue;
                }
                var offset = (pixel / width * source.Frame.StrideBytes) + (pixel % width * 2);
                var sample = BinaryPrimitives.ReadUInt16LittleEndian(source.Frame.PixelData.Span[offset..]);
                var scaled = RoundNearest(new BigInteger(sample - source.BlackLevel) * source.NormalizationNumerator,
                    source.NormalizationDenominator);
                var value = outputBlack + scaled;
                if (value >= 0 && value <= ushort.MaxValue)
                {
                    sum += value;
                    count++;
                }
            }
            included += count;
            var mean = count == 0 ? outputBlack : (ushort)RoundNearest(sum, count);
            BinaryPrimitives.WriteUInt16LittleEndian(expectedPixels.AsSpan(pixel * 2), mean);
            if (count == 0)
            {
                expectedMask[pixel / 8] |= (byte)(1 << (pixel % 8));
            }
        }

        var result = Linear16TemporalBackground.Compute(frames, outputBlack);

        Assert.AreEqual(width, result.Width);
        Assert.AreEqual(height, result.Height);
        Assert.AreEqual(width * 2, result.StrideBytes);
        Assert.AreEqual(width, result.NoSupportMask.Width);
        Assert.AreEqual(height, result.NoSupportMask.Height);
        Assert.AreEqual(frames.Count, result.SourceCount);
        Assert.AreEqual(included, result.IncludedSamples);
        Assert.AreEqual((long)width * height * frames.Count - included, result.MaskedSamples);
        Assert.AreEqual("linear16-masked-normalized-temporal-mean-v1", result.AlgorithmVersion);
        CollectionAssert.AreEqual(expectedPixels, result.PixelData.ToArray());
        CollectionAssert.AreEqual(expectedMask, result.NoSupportMask.Bits.ToArray());

        static BigInteger RoundNearest(BigInteger dividend, BigInteger divisor)
        {
            var quotient = BigInteger.DivRem(dividend, divisor, out var remainder);
            return BigInteger.Abs(remainder) * 2 >= divisor ? quotient + dividend.Sign : quotient;
        }
    }

    private sealed class ObservedMemory(byte[] storage, Action onRead) : MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> Buffer => CreateMemory(storage.Length);

        public override Span<byte> GetSpan()
        {
            onRead();
            return storage;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }

    private static Linear16Frame Frame(params ushort[] values)
        => new(values.Length, 1, values.Length * 2, CameraPixelFormat.Mono16, U16(values));

    private static Linear16PixelMask Mask(int width, int height, params int[] excluded)
    {
        var bits = new byte[Linear16MaskOperations.RequiredByteLength(width, height)];
        foreach (var index in excluded)
        {
            bits[index >> 3] |= (byte)(1 << (index & 7));
        }
        return new Linear16PixelMask(width, height, bits);
    }

    private static byte[] U16(params ushort[] values)
    {
        var output = new byte[values.Length * 2];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(index * 2), values[index]);
        }
        return output;
    }
}
