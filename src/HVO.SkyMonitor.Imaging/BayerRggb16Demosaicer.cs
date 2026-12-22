using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using HVO.SkyMonitor.AgentCore;

[assembly: InternalsVisibleTo("HVO.SkyMonitor.Imaging.Tests")]

namespace HVO.SkyMonitor.Imaging;

/// <summary>Creates display-only RGB24 derivatives from linear little-endian Bayer RAW16 photosites.</summary>
public static class BayerRggb16Demosaicer
{
    public const string AlgorithmVersion = "bilinear-rggb16-demosaic-v1";
    public const string GrbgAlgorithmVersion = "bilinear-grbg16-demosaic-v1";
    public const string GbrgAlgorithmVersion = "bilinear-gbrg16-demosaic-v1";
    public const string BggrAlgorithmVersion = "bilinear-bggr16-demosaic-v1";

    private static readonly Vector128<byte> OddInteriorColorMask =
        Vector128.Create(255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0);

    /// <summary>Resolves the delivered Bayer phase from readout CFA origin parity, defaulting to RGGB when unspecified.</summary>
    public static BayerPattern ResolvePattern(FrameLayoutDescriptor? layout) =>
        (layout?.Readout?.CfaOriginX, layout?.Readout?.CfaOriginY) switch
        {
            (int originX, int originY) => (originX & 1, originY & 1) switch
            {
                (1, 0) => BayerPattern.Grbg,
                (0, 1) => BayerPattern.Gbrg,
                (1, 1) => BayerPattern.Bggr,
                _ => BayerPattern.Rggb
            },
            _ => BayerPattern.Rggb
        };

    /// <summary>Returns the historical algorithm version for RGGB (0,0) and phase-distinct versions for shifted origins.</summary>
    public static string AlgorithmVersionFor(BayerPattern pattern) => pattern switch
    {
        BayerPattern.Rggb => AlgorithmVersion,
        BayerPattern.Grbg => GrbgAlgorithmVersion,
        BayerPattern.Gbrg => GbrgAlgorithmVersion,
        BayerPattern.Bggr => BggrAlgorithmVersion,
        _ => throw new ArgumentOutOfRangeException(nameof(pattern))
    };

    /// <summary>Applies one global raw stretch, then bilinearly interpolates missing CFA channels.</summary>
    public static byte[] DemosaicToRgb24(
        int width,
        int height,
        ReadOnlyMemory<byte> pixelData,
        int? strideBytes = null,
        Mono16DisplayStretchOptions? stretchOptions = null,
        BayerPattern pattern = BayerPattern.Rggb)
        => DemosaicToRgb24(
            width, height, pixelData, CancellationToken.None, strideBytes, stretchOptions, pattern);

    /// <summary>Demosaics while observing cancellation at row boundaries and honoring the delivered CFA phase.</summary>
    public static byte[] DemosaicToRgb24(
        int width,
        int height,
        ReadOnlyMemory<byte> pixelData,
        CancellationToken cancellationToken,
        int? strideBytes = null,
        Mono16DisplayStretchOptions? stretchOptions = null,
        BayerPattern pattern = BayerPattern.Rggb)
        => DemosaicToRgb24(
            width, height, pixelData, strideBytes, stretchOptions, pattern, onRowStarting: null, cancellationToken);

    internal static byte[] DemosaicToRgb24(
        int width,
        int height,
        ReadOnlyMemory<byte> pixelData,
        int? strideBytes,
        Mono16DisplayStretchOptions? stretchOptions,
        BayerPattern pattern,
        Action<int>? onRowStarting,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(pattern))
        {
            throw new ArgumentOutOfRangeException(nameof(pattern));
        }

        var phaseX = pattern is BayerPattern.Bggr or BayerPattern.Grbg ? 1 : 0;
        var phaseY = pattern is BayerPattern.Bggr or BayerPattern.Gbrg ? 1 : 0;
        var mosaic = Mono16DisplayStretch.Apply(
            width, height, pixelData, cancellationToken, strideBytes, stretchOptions);
        var output = new byte[checked(width * height * 3)];
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onRowStarting?.Invoke(y);
            var rowStart = y * width;
            var rgb = output.AsSpan(rowStart * 3, width * 3);
            if (y == 0 || y == height - 1 || width < 3)
            {
                for (var x = 0; x < width; x++)
                {
                    WriteBorderPixel(mosaic, rgb, width, height, x, y, phaseX, phaseY);
                }
                continue;
            }

            WriteBorderPixel(mosaic, rgb, width, height, 0, y, phaseX, phaseY);
            WriteInteriorRow(mosaic.AsSpan(rowStart - width, width), mosaic.AsSpan(rowStart, width),
                mosaic.AsSpan(rowStart + width, width), rgb, (y + phaseY) & 1, phaseX);
            WriteBorderPixel(mosaic, rgb, width, height, width - 1, y, phaseX, phaseY);
        }
        return output;
    }

    private static void WriteInteriorRow(
        ReadOnlySpan<byte> above, ReadOnlySpan<byte> row, ReadOnlySpan<byte> below,
        Span<byte> rgb, int rowParity, int phaseX)
    {
        // The row alternates green with either red (channel 0) or blue (channel 2).
        var rowColor = rowParity * 2;
        var otherColor = 2 - rowColor;
        var firstColorX = rowParity == phaseX ? 2 : 1;
        var start = 1;
        if (row.Length >= Vector128<byte>.Count + 2 && (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported))
        {
            var colorMask = firstColorX == 1 ? OddInteriorColorMask : ~OddInteriorColorMask;
            start = WriteVectorInterior(above, row, below, rgb, colorMask, rowColor == 0);
        }

        for (var x = start + firstColorX - 1; x < row.Length - 1; x += 2)
        {
            var offset = x * 3;
            rgb[offset + rowColor] = row[x];
            rgb[offset + 1] = AverageFour(above[x], below[x], row[x - 1], row[x + 1]);
            rgb[offset + otherColor] = AverageFour(above[x - 1], above[x + 1], below[x - 1], below[x + 1]);
        }

        for (var x = start + 2 - firstColorX; x < row.Length - 1; x += 2)
        {
            var offset = x * 3;
            rgb[offset + rowColor] = AverageTwo(row[x - 1], row[x + 1]);
            rgb[offset + 1] = row[x];
            rgb[offset + otherColor] = AverageTwo(above[x], below[x]);
        }
    }

    private static int WriteVectorInterior(ReadOnlySpan<byte> above, ReadOnlySpan<byte> row,
        ReadOnlySpan<byte> below, Span<byte> rgb, Vector128<byte> colorMask, bool redRow)
    {
        ref var aboveStart = ref MemoryMarshal.GetReference(above);
        ref var currentStart = ref MemoryMarshal.GetReference(row);
        ref var belowStart = ref MemoryMarshal.GetReference(below);
        ref var destination = ref MemoryMarshal.GetReference(rgb);
        var x = 1;
        for (; x <= row.Length - 1 - Vector128<byte>.Count; x += Vector128<byte>.Count)
        {
            var left = Vector128.LoadUnsafe(ref currentStart, (nuint)(x - 1));
            var right = Vector128.LoadUnsafe(ref currentStart, (nuint)(x + 1));
            var top = Vector128.LoadUnsafe(ref aboveStart, (nuint)x);
            var bottom = Vector128.LoadUnsafe(ref belowStart, (nuint)x);
            var center = Vector128.LoadUnsafe(ref currentStart, (nuint)x);
            var horizontal = AddWidened(left, right);
            var vertical = AddWidened(top, bottom);
            var upperCorners = AddWidened(Vector128.LoadUnsafe(ref aboveStart, (nuint)(x - 1)),
                Vector128.LoadUnsafe(ref aboveStart, (nuint)(x + 1)));
            var lowerCorners = AddWidened(Vector128.LoadUnsafe(ref belowStart, (nuint)(x - 1)),
                Vector128.LoadUnsafe(ref belowStart, (nuint)(x + 1)));
            var cardinal = AverageFour(horizontal, vertical);
            var diagonal = AverageFour(upperCorners, lowerCorners);

            var same = Vector128.ConditionalSelect(colorMask, center, AverageTwo(horizontal));
            var green = Vector128.ConditionalSelect(colorMask, cardinal, center);
            var other = Vector128.ConditionalSelect(colorMask, diagonal, AverageTwo(vertical));
            WriteInterleaved(ref destination, (nuint)(x * 3), redRow ? same : other, green, redRow ? other : same);
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<ushort> Low, Vector128<ushort> High) AddWidened(Vector128<byte> a, Vector128<byte> b)
        => (Vector128.WidenLower(a) + Vector128.WidenLower(b), Vector128.WidenUpper(a) + Vector128.WidenUpper(b));

    private static Vector128<byte> AverageTwo((Vector128<ushort> Low, Vector128<ushort> High) sum)
    {
        var one = Vector128.Create((ushort)1);
        return Vector128.Narrow((sum.Low + ((sum.Low >> 1) & one)) >> 1,
            (sum.High + ((sum.High >> 1) & one)) >> 1);
    }

    private static Vector128<byte> AverageFour(
        (Vector128<ushort> Low, Vector128<ushort> High) a, (Vector128<ushort> Low, Vector128<ushort> High) b)
    {
        var low = a.Low + b.Low;
        var high = a.High + b.High;
        var one = Vector128.Create((ushort)1);
        return Vector128.Narrow((low + one + ((low >> 2) & one)) >> 2,
            (high + one + ((high >> 2) & one)) >> 2);
    }

    // Treat the three channel vectors as a 48-byte table and emit RGB triplets.
    private static void WriteInterleaved(ref byte destination, nuint offset,
        Vector128<byte> red, Vector128<byte> green, Vector128<byte> blue)
    {
        Lookup(red, green, blue, Vector128.Create((byte)0, 16, 32, 1, 17, 33, 2, 18, 34, 3, 19, 35, 4, 20, 36, 5))
            .StoreUnsafe(ref destination, offset);
        Lookup(red, green, blue, Vector128.Create((byte)21, 37, 6, 22, 38, 7, 23, 39, 8, 24, 40, 9, 25, 41, 10, 26))
            .StoreUnsafe(ref destination, offset + 16);
        Lookup(red, green, blue, Vector128.Create((byte)42, 11, 27, 43, 12, 28, 44, 13, 29, 45, 14, 30, 46, 15, 31, 47))
            .StoreUnsafe(ref destination, offset + 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Lookup(Vector128<byte> red, Vector128<byte> green, Vector128<byte> blue,
        Vector128<byte> indexes)
        // Each shuffle contributes zero where its index is outside that channel's 16-byte block.
        => Vector128.Shuffle(red, indexes) |
           Vector128.Shuffle(green, indexes - Vector128.Create((byte)16)) |
           Vector128.Shuffle(blue, indexes - Vector128.Create((byte)32));

    // Match Math.Round's ties-to-even rule. At an exact half, only an odd quotient rounds up.
    private static byte AverageTwo(byte a, byte b)
    {
        var sum = a + b;
        return (byte)((sum + ((sum >> 1) & 1)) >> 1);
    }

    private static byte AverageFour(byte a, byte b, byte c, byte d)
    {
        var sum = a + b + c + d;
        return (byte)((sum + 1 + ((sum >> 2) & 1)) >> 2);
    }

    private static void WriteBorderPixel(
        byte[] mosaic, Span<byte> rgb, int width, int height, int x, int y, int phaseX, int phaseY)
    {
        var sourceChannel = ChannelAt(x, y, phaseX, phaseY);
        for (var channel = 0; channel < 3; channel++)
        {
            rgb[x * 3 + channel] = channel == sourceChannel
                ? mosaic[y * width + x]
                : Interpolate(mosaic, width, height, x, y, channel, phaseX, phaseY);
        }
    }

    private static byte Interpolate(
        byte[] mosaic,
        int width,
        int height,
        int centerX,
        int centerY,
        int channel,
        int phaseX,
        int phaseY)
    {
        var total = 0;
        var count = 0;
        for (var deltaY = -1; deltaY <= 1; deltaY++)
        {
            var y = centerY + deltaY;
            if ((uint)y >= (uint)height)
            {
                continue;
            }
            for (var deltaX = -1; deltaX <= 1; deltaX++)
            {
                var x = centerX + deltaX;
                if ((uint)x < (uint)width && ChannelAt(x, y, phaseX, phaseY) == channel)
                {
                    total += mosaic[y * width + x];
                    count++;
                }
            }
        }
        return count == 0 ? mosaic[centerY * width + centerX] : (byte)Math.Round(total / (double)count);
    }

    private static int ChannelAt(int x, int y, int phaseX, int phaseY) =>
        ((y + phaseY) & 1, (x + phaseX) & 1) switch
        {
            (0, 0) => 0,
            (1, 1) => 2,
            _ => 1
        };
}
