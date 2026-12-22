using System.Buffers.Binary;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class BayerRggb16DemosaicerTests
{
    [TestMethod]
    public void DemosaicToRgb24_UsesRggbPhaseAndDoesNotChangeRawSource()
    {
        const int width = 4;
        const int height = 4;
        var samples = new ushort[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                samples[y * width + x] = (y & 1, x & 1) switch
                {
                    (0, 0) => 4000,
                    (1, 1) => 1000,
                    _ => 2000
                };
            }
        }
        var raw = samples.SelectMany(BitConverter.GetBytes).ToArray();
        var original = raw.ToArray();

        var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(
            width, height, raw,
            stretchOptions: new Mono16DisplayStretchOptions(0, 1, 0.01));

        CollectionAssert.AreEqual(original, raw);
        Assert.AreEqual(width * height * 3, rgb.Length);
        var interiorRed = (2 * width + 2) * 3;
        Assert.IsGreaterThan(rgb[interiorRed + 1], rgb[interiorRed]);
        Assert.IsGreaterThan(rgb[interiorRed + 2], rgb[interiorRed + 1]);
    }

    [TestMethod]
    [DataRow(BayerPattern.Rggb, 0, 0)]
    [DataRow(BayerPattern.Grbg, 1, 0)]
    [DataRow(BayerPattern.Gbrg, 0, 1)]
    [DataRow(BayerPattern.Bggr, 1, 1)]
    public void DemosaicToRgb24_PreservesAllDeliveredCfaPhases(BayerPattern pattern, int originX, int originY)
    {
        const int width = 6;
        const int height = 6;
        var raw = new byte[width * height * 2];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var value = ((y + originY) & 1, (x + originX) & 1) switch
                {
                    (0, 0) => (ushort)3900,
                    (1, 1) => (ushort)900,
                    _ => (ushort)2100
                };
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan((y * width + x) * 2), value);
            }
        }

        var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(
            width, height, raw,
            stretchOptions: new Mono16DisplayStretchOptions(0, 1, 0.01),
            pattern: pattern);

        for (var y = 1; y < height - 1; y++)
        {
            for (var x = 1; x < width - 1; x++)
            {
                var offset = (y * width + x) * 3;
                Assert.IsGreaterThan(rgb[offset + 1], rgb[offset], $"Expected R > G at ({x},{y}) for {pattern}.");
                Assert.IsGreaterThan(rgb[offset + 2], rgb[offset + 1], $"Expected G > B at ({x},{y}) for {pattern}.");
            }
        }
    }

    [TestMethod]
    public void DemosaicToRgb24_OddOriginBggrCropPreservesRedAndBlueTargetsAndMismatchedPhaseSwapsThem()
    {
        const int width = 160;
        const int height = 128;
        var raw = new byte[width * height * 2];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var isRedSite = (x & 1) == 1 && (y & 1) == 1;
                var isBlueSite = (x & 1) == 0 && (y & 1) == 0;
                var inRedTarget = x is >= 22 and <= 32 && y is >= 17 and <= 27;
                var inBlueTarget = x is >= 121 and <= 131 && y is >= 35 and <= 45;
                var code = (inRedTarget && isRedSite) || (inBlueTarget && isBlueSite) ? (ushort)3800 : (ushort)90;
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan((y * width + x) * 2), code);
            }
        }

        var bggr = BayerRggb16Demosaicer.DemosaicToRgb24(width, height, raw, pattern: BayerPattern.Bggr);
        var redPatch = SumPatch(bggr, width, 27, 22, radius: 5);
        var bluePatch = SumPatch(bggr, width, 126, 40, radius: 5);
        Assert.IsGreaterThan(redPatch.Blue * 3, redPatch.Red, $"Odd-origin BGGR red target expected R >> B, got {redPatch}.");
        Assert.IsGreaterThan(bluePatch.Red * 3, bluePatch.Blue, $"Odd-origin BGGR blue target expected B >> R, got {bluePatch}.");

        // Prospective negative control: applying RGGB phase to an odd-origin (1,1) BGGR crop swaps R and B.
        var wrongPhase = BayerRggb16Demosaicer.DemosaicToRgb24(width, height, raw, pattern: BayerPattern.Rggb);
        var swappedRed = SumPatch(wrongPhase, width, 27, 22, radius: 5);
        var swappedBlue = SumPatch(wrongPhase, width, 126, 40, radius: 5);
        Assert.IsGreaterThan(swappedRed.Red * 3, swappedRed.Blue, $"Mismatched RGGB phase must invert red target, got {swappedRed}.");
        Assert.IsGreaterThan(swappedBlue.Blue * 3, swappedBlue.Red, $"Mismatched RGGB phase must invert blue target, got {swappedBlue}.");
    }

    [TestMethod]
    public void DemosaicToRgb24_SinglePixelAndInvalidPatternBehaveDeterministically()
    {
        var single = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(single, 1200);
        var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(1, 1, single, pattern: BayerPattern.Bggr);
        Assert.AreEqual(3, rgb.Length);
        Assert.AreEqual(rgb[0], rgb[1]);
        Assert.AreEqual(rgb[1], rgb[2]);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BayerRggb16Demosaicer.DemosaicToRgb24(
            2, 2, new byte[8], pattern: (BayerPattern)99));
    }

    [TestMethod]
    public void ResolvePattern_And_AlgorithmVersionFor_HandleAllCfaOriginsAndDefaults()
    {
        Assert.AreEqual(BayerPattern.Rggb, BayerRggb16Demosaicer.ResolvePattern(null));

        var noReadout = new FrameLayoutDescriptor(
            4, 4, 8, CameraPixelFormat.BayerRggb16, FrameByteOrder.LittleEndian, 12, 16,
            FrameSamplePacking.ByteAligned, ColorFilterArrayPattern.Rggb, 64, 4095, 32);
        Assert.AreEqual(BayerPattern.Rggb, BayerRggb16Demosaicer.ResolvePattern(noReadout));

        var nullOrigin = noReadout with
        {
            Readout = new FrameReadoutDescriptor(4, 4, 0, 0, 4, 4, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null)
        };
        Assert.AreEqual(BayerPattern.Rggb, BayerRggb16Demosaicer.ResolvePattern(nullOrigin));

        foreach (var (originX, originY, expectedPattern, expectedVersion) in new[]
        {
            (0, 0, BayerPattern.Rggb, BayerRggb16Demosaicer.AlgorithmVersion),
            (1, 0, BayerPattern.Grbg, BayerRggb16Demosaicer.GrbgAlgorithmVersion),
            (0, 1, BayerPattern.Gbrg, BayerRggb16Demosaicer.GbrgAlgorithmVersion),
            (1, 1, BayerPattern.Bggr, BayerRggb16Demosaicer.BggrAlgorithmVersion),
            (2, 2, BayerPattern.Rggb, BayerRggb16Demosaicer.AlgorithmVersion),
            (3, 2, BayerPattern.Grbg, BayerRggb16Demosaicer.GrbgAlgorithmVersion),
            (2, 3, BayerPattern.Gbrg, BayerRggb16Demosaicer.GbrgAlgorithmVersion),
            (3, 3, BayerPattern.Bggr, BayerRggb16Demosaicer.BggrAlgorithmVersion)
        })
        {
            var layout = noReadout with
            {
                Readout = new FrameReadoutDescriptor(
                    8, 8, originX, originY, 4, 4, 1, 1, FrameBinningAlgorithm.IdentityV1, originX, originY)
            };
            var resolved = BayerRggb16Demosaicer.ResolvePattern(layout);
            Assert.AreEqual(expectedPattern, resolved, $"Origin ({originX},{originY})");
            Assert.AreEqual(expectedVersion, BayerRggb16Demosaicer.AlgorithmVersionFor(resolved));
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            BayerRggb16Demosaicer.AlgorithmVersionFor((BayerPattern)99));
    }

    [TestMethod]
    public void DemosaicToRgb24_PreCanceledTokenThrows()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => BayerRggb16Demosaicer.DemosaicToRgb24(
            1, 1, new byte[2], cancellation.Token));
    }

    [TestMethod]
    public void DemosaicToRgb24_CancelsAtTheNextRowAfterDemosaicStarts()
    {
        const int size = 35;
        var raw = new byte[size * size * sizeof(ushort)];
        using var cancellation = new CancellationTokenSource();
        var startedRows = new List<int>();

        var exception = Assert.ThrowsExactly<OperationCanceledException>(() =>
            BayerRggb16Demosaicer.DemosaicToRgb24(
                size, size, raw, strideBytes: null, stretchOptions: null,
                pattern: BayerPattern.Rggb, onRowStarting: row =>
                {
                    startedRows.Add(row);
                    if (row == 1)
                    {
                        cancellation.Cancel();
                    }
                }, cancellation.Token));

        int[] expectedRows = [0, 1];
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        CollectionAssert.AreEqual(expectedRows, startedRows);
    }

    [TestMethod]
    [DataRow(BayerPattern.Rggb, "RGGB")]
    [DataRow(BayerPattern.Bggr, "BGGR")]
    [DataRow(BayerPattern.Grbg, "GRBG")]
    [DataRow(BayerPattern.Gbrg, "GBRG")]
    public void DemosaicToRgb24_MatchesScalarNeighborhoodAcrossVectorBoundariesAndPaddedRows(BayerPattern pattern, string tile)
    {
        int[] paddings = [0, 1, 6];
        int[] widths = [1, 2, 3, 4, 5, 6, 7, 8, 16, 17, 18, 19, 31, 32, 33, 34, 35, 48, 50, 65];
        for (var height = 1; height <= 7; height++)
        {
            foreach (var width in widths)
            {
                var packedStride = width * 2;
                var packed = new byte[height * packedStride];
                for (var i = 0; i < width * height; i++)
                {
                    var sample = (i % 7) switch
                    {
                        0 => ushort.MinValue,
                        1 => ushort.MaxValue,
                        _ => (ushort)((1170 + 7919 * i + 31 * i * i) & ushort.MaxValue)
                    };
                    BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(i * 2), sample);
                }
                var mosaic = Mono16DisplayStretch.Apply(width, height, packed);
                var expected = ScalarRgb24(mosaic, width, height, tile);
                foreach (var padding in paddings)
                {
                    var stride = packedStride + padding;
                    var raw = new byte[height * stride];
                    Array.Fill(raw, byte.MaxValue);
                    for (var y = 0; y < height; y++)
                    {
                        packed.AsSpan(y * packedStride, packedStride).CopyTo(raw.AsSpan(y * stride));
                    }
                    var original = raw.ToArray();

                    var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(width, height, raw, stride, pattern: pattern);

                    var layout = $"{pattern}, {width}x{height}, stride {stride}";
                    CollectionAssert.AreEqual(expected, rgb, layout);
                    CollectionAssert.AreEqual(original, raw, layout);
                }
            }
        }
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(10, 10)]
    [DataRow(11, 12)]
    [DataRow(254, 254)]
    public void DemosaicToRgb24_RoundsHalfwayMeansToEvenAtEveryInteriorSite(int lower, int expected)
    {
        const int width = 5;
        const int center = 2 * width + 2;
        var mosaic = new byte[width * width];
        Array.Fill(mosaic, (byte)lower);
        mosaic[center] = 77;
        mosaic[center + 1] = (byte)(lower + 1);
        mosaic.AsSpan(center + width - 1, 3).Fill((byte)(lower + 1));
        // Pin the stretch endpoints. Each horizontal, vertical, axial and diagonal mean at the center is lower + 0.5.
        mosaic[0] = 0;
        mosaic[^1] = 255;
        var raw = new byte[mosaic.Length * 2];
        for (var i = 0; i < mosaic.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(i * 2), (ushort)(1 + mosaic[i]));
        }
        var stretch = new Mono16DisplayStretchOptions(0, 1, 0.01);
        CollectionAssert.AreEqual(mosaic, Mono16DisplayStretch.Apply(width, width, raw, options: stretch));

        foreach (var pattern in Enum.GetValues<BayerPattern>())
        {
            var tile = pattern.ToString().ToUpperInvariant();
            var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(width, width, raw, stretchOptions: stretch, pattern: pattern);

            CollectionAssert.AreEqual(ScalarRgb24(mosaic, width, width, tile), rgb);
            for (var channel = 0; channel < 3; channel++)
            {
                var centerValue = tile[0] == "RGB"[channel] ? mosaic[center] : (byte)expected;
                Assert.AreEqual(centerValue, rgb[center * 3 + channel], $"{pattern}, channel {channel}");
            }
        }
    }

    [TestMethod]
    [DataRow((ushort)0, (byte)0)]
    [DataRow(ushort.MaxValue, byte.MaxValue)]
    public void DemosaicToRgb24_PreservesUniformFramesAtSaturationEndpoints(ushort sample, byte expected)
    {
        const int size = 5;
        var raw = new byte[size * size * sizeof(ushort)];
        for (var offset = 0; offset < raw.Length; offset += sizeof(ushort))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset), sample);
        }
        var expectedRgb = new byte[size * size * 3];
        Array.Fill(expectedRgb, expected);

        foreach (var pattern in Enum.GetValues<BayerPattern>())
        {
            var rgb = BayerRggb16Demosaicer.DemosaicToRgb24(size, size, raw, pattern: pattern);

            CollectionAssert.AreEqual(expectedRgb, rgb, $"{pattern}");
        }
    }

    private static byte[] ScalarRgb24(byte[] mosaic, int width, int height, string tile)
    {
        char Color(int x, int y) => tile[(y % 2) * 2 + x % 2];

        var rgb = new byte[mosaic.Length * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                for (var channel = 0; channel < 3; channel++)
                {
                    var target = "RGB"[channel];
                    var total = 0;
                    var count = 0;
                    if (Color(x, y) != target)
                    {
                        for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                        {
                            for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                            {
                                if (Color(nx, ny) == target)
                                {
                                    total += mosaic[ny * width + nx];
                                    count++;
                                }
                            }
                        }
                    }
                    rgb[index * 3 + channel] = count == 0
                        ? mosaic[index]
                        : (byte)Math.Round((double)total / count, MidpointRounding.ToEven);
                }
            }
        }
        return rgb;
    }

    private static (long Red, long Green, long Blue) SumPatch(byte[] rgb, int width, int centerX, int centerY, int radius)
    {
        long red = 0, green = 0, blue = 0;
        for (var y = centerY - radius; y <= centerY + radius; y++)
        {
            for (var x = centerX - radius; x <= centerX + radius; x++)
            {
                var offset = (y * width + x) * 3;
                red += rgb[offset];
                green += rgb[offset + 1];
                blue += rgb[offset + 2];
            }
        }
        return (red, green, blue);
    }
}
