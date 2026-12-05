using System.Runtime.CompilerServices;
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
        for (var x = firstColorX; x < row.Length - 1; x += 2)
        {
            var offset = x * 3;
            rgb[offset + rowColor] = row[x];
            rgb[offset + 1] = AverageFour(above[x], below[x], row[x - 1], row[x + 1]);
            rgb[offset + otherColor] = AverageFour(above[x - 1], above[x + 1], below[x - 1], below[x + 1]);
        }

        for (var x = 3 - firstColorX; x < row.Length - 1; x += 2)
        {
            var offset = x * 3;
            rgb[offset + rowColor] = AverageTwo(row[x - 1], row[x + 1]);
            rgb[offset + 1] = row[x];
            rgb[offset + otherColor] = AverageTwo(above[x], below[x]);
        }
    }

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
