using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Imaging")]
public sealed class Linear16ReferenceCalibrationTests
{
    [TestMethod]
    public void Correct_RemovesBiasScaledDarkAndFlatStructureWithoutMutatingSources()
    {
        var lightValues = new ushort[]
        {
            370, 620, 1120,
            370, 65535, 1120,
            370, 620, 1120
        };
        var lightBytes = Bytes(lightValues);
        var original = lightBytes.ToArray();

        var result = Linear16ReferenceCalibration.Correct(
            Frame(3, 3, CameraPixelFormat.Mono16, lightBytes),
            Frame(3, 3, CameraPixelFormat.Mono16, Repeat(100, 9)),
            Frame(3, 3, CameraPixelFormat.Mono16, Repeat(200, 9)),
            Frame(3, 3, CameraPixelFormat.Mono16, Bytes([700, 1200, 2200, 700, 1200, 2200, 700, 1200, 2200])),
            Frame(3, 3, CameraPixelFormat.Mono16, Bytes([0, 0, 0, 0, 1, 0, 0, 0, 0])),
            new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 1000));

        CollectionAssert.AreEqual(original, lightBytes);
        CollectionAssert.AreEqual(Repeat(500, 9), result.PixelData.ToArray());
        Assert.AreEqual(1, result.CorrectedDefectCount);
        Assert.AreEqual(Linear16ReferenceCalibration.AlgorithmVersion, result.AlgorithmVersion);
    }

    [TestMethod]
    public void Correct_BayerUsesSamePhotositeNeighborsAndClamps()
    {
        var values = Enumerable.Repeat((ushort)1120, 25).ToArray();
        values[12] = ushort.MaxValue;
        values[0] = ushort.MaxValue;
        var mask = new ushort[25];
        mask[12] = 1;

        var result = Linear16ReferenceCalibration.Correct(
            Frame(5, 5, CameraPixelFormat.BayerRggb16, Bytes(values)),
            Frame(5, 5, CameraPixelFormat.BayerRggb16, Repeat(100, 25)),
            Frame(5, 5, CameraPixelFormat.BayerRggb16, Repeat(200, 25)),
            Frame(5, 5, CameraPixelFormat.BayerRggb16, Repeat(2100, 25)),
            Frame(5, 5, CameraPixelFormat.BayerRggb16, Bytes(mask)),
            new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), ushort.MaxValue));

        var corrected = Values(result.PixelData.Span);
        Assert.AreEqual(ushort.MaxValue, corrected[0]);
        Assert.AreEqual(34492, corrected[12]);
    }

    [TestMethod]
    public void Correct_RejectsUnsupportedMismatchedAndInvalidFlatInputs()
    {
        var mono = Frame(2, 2, CameraPixelFormat.Mono16, Repeat(100, 4));
        var bayer = Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(100, 4));
        var parameters = new Linear16CalibrationParameters(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1000);

        Assert.ThrowsExactly<ArgumentException>(() => Linear16ReferenceCalibration.Correct(
            mono, mono, bayer, mono, mono, parameters));
        Assert.ThrowsExactly<InvalidDataException>(() => Linear16ReferenceCalibration.Correct(
            mono,
            Frame(2, 2, CameraPixelFormat.Mono16, Repeat(100, 4)),
            Frame(2, 2, CameraPixelFormat.Mono16, Repeat(100, 4)),
            Frame(2, 2, CameraPixelFormat.Mono16, Repeat(100, 4)),
            Frame(2, 2, CameraPixelFormat.Mono16, Repeat(0, 4)),
            parameters));
    }

    [TestMethod]
    public void Correct_ReportsUnrepairableDefect()
    {
        var frame = Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(100, 4));
        var mask = Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(1, 4));

        var exception = Assert.ThrowsExactly<UnrepairableCalibrationDefectException>(() =>
            Linear16ReferenceCalibration.Correct(
                frame,
                Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(0, 4)),
                Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(0, 4)),
                Frame(2, 2, CameraPixelFormat.BayerRggb16, Repeat(1000, 4)),
                mask,
                new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1000)));
        Assert.AreEqual("A marked defect has no compatible replacement neighbors.", exception.Message);
    }

    [TestMethod]
    public void Correct_ExtremeExposureScalingDoesNotOverflow()
    {
        var light = Frame(1, 1, CameraPixelFormat.Mono16, Repeat(ushort.MaxValue, 1));
        var bias = Frame(1, 1, CameraPixelFormat.Mono16, Repeat(0, 1));
        var dark = Frame(1, 1, CameraPixelFormat.Mono16, Repeat(3, 1));
        var flat = Frame(1, 1, CameraPixelFormat.Mono16, Repeat(1000, 1));
        var mask = Frame(1, 1, CameraPixelFormat.Mono16, Repeat(0, 1));

        var result = Linear16ReferenceCalibration.Correct(
            light, bias, dark, flat, mask,
            new(TimeSpan.MaxValue, TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 1000));

        Assert.AreEqual(0, Values(result.PixelData.Span).Single());
    }

    [TestMethod]
    [DataRow(CameraPixelFormat.Mono16, 1, 1)]
    [DataRow(CameraPixelFormat.Mono16, 1, 7)]
    [DataRow(CameraPixelFormat.Mono16, 7, 1)]
    [DataRow(CameraPixelFormat.Mono16, 7, 5)]
    [DataRow(CameraPixelFormat.BayerRggb16, 1, 1)]
    [DataRow(CameraPixelFormat.BayerRggb16, 1, 7)]
    [DataRow(CameraPixelFormat.BayerRggb16, 7, 1)]
    [DataRow(CameraPixelFormat.BayerRggb16, 7, 5)]
    public void Correct_MatchesScalarReferenceForPaddedAndDegenerateFrames(CameraPixelFormat format, int width, int height)
    {
        var indices = Enumerable.Range(0, width * height).ToArray();
        var bias = indices.Select(index => (ushort)(100 + (index * 7 % 23))).ToArray();
        var frames = PaddedFrames(width, height, format,
            indices.Select(index => (ushort)(47 + index * 117)).ToArray(),
            bias,
            indices.Select(index => (ushort)(bias[index] + (index % 5) - 2)).ToArray(),
            indices.Select(index => (ushort)(800 + (index * 43 % 317))).ToArray(),
            new ushort[indices.Length]);

        AssertMatchesScalar(frames, new(TimeSpan.FromTicks(7), TimeSpan.FromTicks(3), TimeSpan.FromTicks(5), 1379));
    }

    [TestMethod]
    [DataRow(3, 2, 1, 2)]
    [DataRow(1, 2, 1, 1)]
    [DataRow(1, 3, 1, 0)]
    [DataRow(2, 3, 1, 1)]
    [DataRow(32767, 65535, 1, 0)]
    [DataRow(32768, 65535, 1, 1)]
    [DataRow(65535, 65535, 65535, 65535)]
    [DataRow(65535, 1, 65535, 65535)]
    public void Correct_RoundsFlatDivisionAndClampsAtUInt16Bounds(int light, int flat, int normalization, int expected)
    {
        var frames = PaddedFrames(1, 1, CameraPixelFormat.Mono16, [(ushort)light], [0], [0], [(ushort)flat], [0]);
        var result = AssertMatchesScalar(frames, new(TimeSpan.MaxValue, TimeSpan.FromTicks(1), TimeSpan.MaxValue, (ushort)normalization));

        Assert.AreEqual((ushort)expected, BinaryPrimitives.ReadUInt16LittleEndian(result.PixelData.Span));
    }

    [TestMethod]
    [DataRow(5L, 10L, 15L, 1, 1, 2)]
    [DataRow(2L, 5L, 3L, 1, 0, 1)]
    [DataRow(5L, 5L, 3L, 4, 4, 2)]
    [DataRow(3L, 5L, 5L, 4, 2, 4)]
    [DataRow(long.MaxValue, long.MaxValue, long.MaxValue, 11, 11, 11)]
    [DataRow(4L, 2L, 6L, 4, 8, 12)]
    [DataRow(200003L, 400009L, 200005L, 1, 0, 1)]
    [DataRow(long.MaxValue / 2, long.MaxValue, long.MaxValue / 2 + 1, 1, 0, 1)]
    [DataRow(long.MaxValue / 2, long.MaxValue - 1, long.MaxValue / 2 - 1, 1, 1, 0)]
    [DataRow(long.MaxValue - 3, long.MaxValue - 1, long.MaxValue - 2, 4000, 4000, 4000)]
    public void Correct_RoundsLightAndFlatDarkScalingByTheOriginalRatio(
        long lightTicks, long darkTicks, long flatTicks, int darkSignal, int expectedLightDark, int expectedFlatDark)
    {
        // Corrected flats of 50 and 1 make one-ADU errors in either dark scale visible in the output.
        var frames = PaddedFrames(2, 1, CameraPixelFormat.Mono16,
            [20000, (ushort)(expectedLightDark + 2)],
            [0, 0],
            [(ushort)darkSignal, (ushort)darkSignal],
            [(ushort)(50 + expectedFlatDark), (ushort)(1 + expectedFlatDark)],
            [0, 0]);
        var result = AssertMatchesScalar(frames,
            new(TimeSpan.FromTicks(lightTicks), TimeSpan.FromTicks(darkTicks), TimeSpan.FromTicks(flatTicks), 50));

        CollectionAssert.AreEqual(Bytes([(ushort)(20000 - expectedLightDark), 100]), result.PixelData.ToArray());
    }

    [TestMethod]
    [DataRow(65536L, 65537L)]
    [DataRow(65537L, 65538L)]
    public void Correct_RoundsMaximumDarkSampleOnEitherSideOfUInt32Limit(long lightTicks, long darkTicks)
    {
        var frames = PaddedFrames(1, 1, CameraPixelFormat.Mono16, [65535], [0], [65535], [2], [0]);
        var result = AssertMatchesScalar(frames, new(TimeSpan.FromTicks(lightTicks), TimeSpan.FromTicks(darkTicks), TimeSpan.FromTicks(1), 100));

        Assert.AreEqual((ushort)100, BinaryPrimitives.ReadUInt16LittleEndian(result.PixelData.Span));
    }

    [TestMethod]
    public void Correct_ClampsNegativeAndZeroSignalsBeforeFlatDivision()
    {
        var frames = PaddedFrames(5, 1, CameraPixelFormat.Mono16,
            [80, 100, 105, 65535, 60], [100, 100, 100, 0, 5], [98, 100, 99, 0, 6],
            [1000, 1000, 1000, 1, 1000], [0, 0, 0, 0, 0]);
        var result = AssertMatchesScalar(frames, new(TimeSpan.MaxValue, TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), ushort.MaxValue));

        CollectionAssert.AreEqual(Bytes([0, 0, 364, 65535, 0]), result.PixelData.ToArray());
    }

    [TestMethod]
    [DataRow(100, 99, 100, 1L)]
    [DataRow(100, 99, 99, 1L)]
    [DataRow(100, 110, 109, 1L)]
    [DataRow(100, 110, 110, 1L)]
    [DataRow(0, 3, 65535, long.MaxValue)]
    public void Correct_ReportsNonPositiveCorrectedFlat(int bias, int dark, int flat, long flatTicks)
    {
        var frames = PaddedFrames(1, 1, CameraPixelFormat.Mono16, [200], [(ushort)bias], [(ushort)dark], [(ushort)flat], [0]);
        var parameters = new Linear16CalibrationParameters(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(flatTicks), 100);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => frames.Correct(parameters));

        Assert.AreEqual("The corrected flat response must be positive at every usable sample.", exception.Message);
    }

    [TestMethod]
    [DataRow(CameraPixelFormat.Mono16, 131)]
    [DataRow(CameraPixelFormat.BayerRggb16, 162)]
    public void Correct_RepairsAdjacentAndBorderDefectsFromUsableNeighbors(CameraPixelFormat format, int expectedCorner)
    {
        const int width = 7;
        const int height = 5;
        var indices = Enumerable.Range(0, width * height).ToArray();
        var mask = new ushort[indices.Length];
        foreach (var index in new[] { 0, 1, 2, 2 * width + 3, 2 * width + 5, 3 * width + 3 })
        {
            mask[index] = ushort.MaxValue;
        }

        var frames = PaddedFrames(width, height, format,
            indices.Select(index => (ushort)(100 + 31 * (index / width) + 9 * (index % width))).ToArray(),
            new ushort[indices.Length],
            new ushort[indices.Length],
            indices.Select(index => mask[index] == 0 ? (ushort)100 : (ushort)0).ToArray(),
            mask);
        var result = AssertMatchesScalar(frames, new(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100));

        Assert.AreEqual(6, result.CorrectedDefectCount);
        Assert.AreEqual((ushort)expectedCorner, BinaryPrimitives.ReadUInt16LittleEndian(result.PixelData.Span));
    }

    [TestMethod]
    [DataRow(CameraPixelFormat.Mono16, 1, 3, 1)]
    [DataRow(CameraPixelFormat.Mono16, 3, 1, 1)]
    [DataRow(CameraPixelFormat.BayerRggb16, 1, 5, 2)]
    [DataRow(CameraPixelFormat.BayerRggb16, 5, 1, 2)]
    public void Correct_RoundsDefectMeanAtMidpoint(CameraPixelFormat format, int width, int height, int defectIndex)
    {
        var count = width * height;
        var light = Enumerable.Repeat((ushort)1000, count).ToArray();
        light[0] = 10;
        light[^1] = 11;
        var mask = new ushort[count];
        mask[defectIndex] = 1;
        var frames = PaddedFrames(width, height, format, light, new ushort[count], new ushort[count],
            Enumerable.Repeat((ushort)100, count).ToArray(), mask);
        var result = AssertMatchesScalar(frames, new(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100));

        Assert.AreEqual((ushort)11, Values(result.PixelData.Span)[defectIndex]);
    }

    [TestMethod]
    public void Correct_BayerDefectCannotUseAnUnmaskedNeighborFromAnotherLane()
    {
        var frames = PaddedFrames(3, 1, CameraPixelFormat.BayerRggb16, [10, 11, 12], [0, 0, 0], [0, 0, 0],
            [100, 100, 100], [1, 0, 1]);

        var exception = Assert.ThrowsExactly<UnrepairableCalibrationDefectException>(() =>
            frames.Correct(new(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100)));

        Assert.AreEqual("A marked defect has no compatible replacement neighbors.", exception.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Correct_ObservesCancellationAfterBorrowingInputs(bool hasDefect)
    {
        using var cancellation = new CancellationTokenSource();
        var height = hasDefect ? 1 : 2;
        var mask = Bytes(hasDefect ? [1, 0] : [0, 0, 0, 0]);
        using var maskBuffer = new CancelOnBorrowMemory(mask, cancellation);
        var mono = CameraPixelFormat.Mono16;
        var frames = new CalibrationFrames(
            Frame(2, height, mono, Repeat(100, 2 * height)),
            Frame(2, height, mono, Repeat(0, 2 * height)),
            Frame(2, height, mono, Repeat(0, 2 * height)),
            Frame(2, height, mono, Bytes(hasDefect ? [100, 100] : [100, 100, 0, 0])),
            new Linear16Frame(2, height, 4, mono, maskBuffer.UnborrowedMemory));

        // The entry check sees a live token. Cancellation must win before a later invalid flat or returning a repair.
        var exception = Assert.ThrowsExactly<OperationCanceledException>(() =>
            frames.Correct(new(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100), cancellation.Token));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        CollectionAssert.AreEqual(Bytes(hasDefect ? [1, 0] : [0, 0, 0, 0]), mask);
    }

    private static Linear16CalibrationResult AssertMatchesScalar(CalibrationFrames frames, Linear16CalibrationParameters parameters)
    {
        ReadOnlyMemory<byte>[] buffers = [frames.Light.PixelData, frames.Bias.PixelData, frames.Dark.PixelData,
            frames.Flat.PixelData, frames.Mask.PixelData];
        var originals = buffers.Select(buffer => buffer.ToArray()).ToArray();
        var (expected, defectCount) = CorrectScalar(frames, parameters);
        var result = frames.Correct(parameters);

        CollectionAssert.AreEqual(expected, result.PixelData.ToArray());
        Assert.AreEqual(defectCount, result.CorrectedDefectCount);
        Assert.AreEqual(frames.Light.Width, result.Width);
        Assert.AreEqual(frames.Light.Height, result.Height);
        Assert.AreEqual(frames.Light.Width * 2, result.StrideBytes);
        Assert.AreEqual(frames.Light.PixelFormat, result.PixelFormat);
        Assert.AreEqual("linear16-reference-calibration-v1", result.AlgorithmVersion);
        for (var index = 0; index < buffers.Length; index++)
        {
            CollectionAssert.AreEqual(originals[index], buffers[index].ToArray(), $"Input buffer {index} changed.");
        }

        return result;
    }

    private static (byte[] Bytes, int DefectCount) CorrectScalar(CalibrationFrames frames, Linear16CalibrationParameters parameters)
    {
        var (width, height, _, format, _) = frames.Light;
        var samples = new ushort[width * height];
        var defects = new List<(int X, int Y)>();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (ReadScalar(frames.Mask, x, y) != 0)
                {
                    defects.Add((x, y));
                    continue;
                }

                var bias = ReadScalar(frames.Bias, x, y);
                var dark = (BigInteger)Math.Max(0, ReadScalar(frames.Dark, x, y) - bias);
                var lightDark = RoundScalar(dark * parameters.LightExposure.Ticks, parameters.DarkExposure.Ticks);
                var flatDark = RoundScalar(dark * parameters.FlatExposure.Ticks, parameters.DarkExposure.Ticks);
                var light = BigInteger.Max(0, ReadScalar(frames.Light, x, y) - bias - lightDark);
                var flat = ReadScalar(frames.Flat, x, y) - bias - flatDark;
                Assert.IsTrue(flat > 0, "Scalar equivalence fixtures need a positive flat at usable samples.");
                var corrected = RoundScalar(light * parameters.FlatNormalizationAdu, flat);
                samples[y * width + x] = (ushort)BigInteger.Min(corrected, ushort.MaxValue);
            }
        }

        var distance = format == CameraPixelFormat.BayerRggb16 ? 2 : 1;
        foreach (var (x, y) in defects)
        {
            (int X, int Y)[] neighbors = [(x - distance, y), (x + distance, y), (x, y - distance), (x, y + distance)];
            var values = neighbors.Where(neighbor => (uint)neighbor.X < (uint)width && (uint)neighbor.Y < (uint)height &&
                ReadScalar(frames.Mask, neighbor.X, neighbor.Y) == 0)
                .Select(neighbor => (int)samples[neighbor.Y * width + neighbor.X]).ToArray();
            Assert.IsNotEmpty(values, "Scalar equivalence fixtures need a replacement neighbor at every defect.");
            samples[y * width + x] = (ushort)RoundScalar(values.Sum(), values.Length);
        }

        return (Bytes(samples), defects.Count);
    }

    private static BigInteger RoundScalar(BigInteger numerator, BigInteger denominator)
    {
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        return remainder * 2 >= denominator ? quotient + 1 : quotient;
    }

    private static ushort ReadScalar(Linear16Frame frame, int x, int y)
        => BinaryPrimitives.ReadUInt16LittleEndian(frame.PixelData.Span.Slice(y * frame.StrideBytes + 2 * x, 2));

    private static CalibrationFrames PaddedFrames(int width, int height, CameraPixelFormat format,
        ushort[] light, ushort[] bias, ushort[] dark, ushort[] flat, ushort[] mask)
        => new(PaddedFrame(width, height, format, light, 1), PaddedFrame(width, height, format, bias, 2),
            PaddedFrame(width, height, format, dark, 3), PaddedFrame(width, height, format, flat, 4),
            PaddedFrame(width, height, format, mask, 5));

    private static Linear16Frame PaddedFrame(int width, int height, CameraPixelFormat format, ushort[] samples, int padding)
    {
        var stride = width * 2 + padding;
        var storage = new byte[1 + stride * height];
        Array.Fill(storage, (byte)0xA5);
        var pixels = storage.AsMemory(1);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.Span.Slice(y * stride + 2 * x), samples[y * width + x]);
            }
        }

        return new Linear16Frame(width, height, stride, format, pixels);
    }

    private sealed record CalibrationFrames(Linear16Frame Light, Linear16Frame Bias, Linear16Frame Dark,
        Linear16Frame Flat, Linear16Frame Mask)
    {
        public Linear16CalibrationResult Correct(Linear16CalibrationParameters parameters, CancellationToken cancellationToken = default)
            => Linear16ReferenceCalibration.Correct(Light, Bias, Dark, Flat, Mask, parameters, cancellationToken);
    }

    private sealed class CancelOnBorrowMemory(byte[] bytes, CancellationTokenSource cancellation) : MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> UnborrowedMemory => CreateMemory(bytes.Length);

        public override Span<byte> GetSpan()
        {
            cancellation.Cancel();
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private static Linear16Frame Frame(int width, int height, CameraPixelFormat format, byte[] bytes)
        => new(width, height, width * 2, format, bytes);

    private static byte[] Repeat(ushort value, int count)
        => Bytes(Enumerable.Repeat(value, count));

    private static byte[] Bytes(IEnumerable<ushort> values)
    {
        var source = values.ToArray();
        var bytes = new byte[source.Length * 2];
        for (var index = 0; index < source.Length; index++)
        {
            bytes[index * 2] = (byte)source[index];
            bytes[index * 2 + 1] = (byte)(source[index] >> 8);
        }
        return bytes;
    }

    private static ushort[] Values(ReadOnlySpan<byte> bytes)
    {
        var values = new ushort[bytes.Length / 2];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = (ushort)(bytes[index * 2] | bytes[index * 2 + 1] << 8);
        }
        return values;
    }
}
