using System.Buffers;
using System.Runtime.InteropServices;

namespace HVO.SkyMonitor.Imaging;

/// <summary>Parameters for a robust preview-only nonlinear Mono16 stretch.</summary>
public sealed record Mono16DisplayStretchOptions(
    double BlackPercentile = 0.5,
    double WhitePercentile = 0.9999,
    double AsinhStrength = 4)
{
    /// <summary>Validates percentile ordering and finite positive stretch strength.</summary>
    public void Validate()
    {
        if (!double.IsFinite(BlackPercentile) || BlackPercentile is < 0 or >= 1 ||
            !double.IsFinite(WhitePercentile) || WhitePercentile is <= 0 or > 1 ||
            BlackPercentile >= WhitePercentile || !double.IsFinite(AsinhStrength) || AsinhStrength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Mono16DisplayStretchOptions));
        }
    }
}

/// <summary>Creates an 8-bit display derivative without modifying linear Mono16 source data.</summary>
public static class Mono16DisplayStretch
{
    private const int SampleValueCount = ushort.MaxValue + 1;

    public const string AlgorithmVersion = "mono16-display-stretch-v1";

    /// <summary>Applies percentile black/white points and an asinh transfer function.</summary>
    public static byte[] Apply(
        int width,
        int height,
        ReadOnlyMemory<byte> pixelData,
        int? strideBytes = null,
        Mono16DisplayStretchOptions? options = null)
        => Apply(width, height, pixelData, CancellationToken.None, strideBytes, options);

    /// <summary>Applies the display stretch while observing cancellation at row boundaries.</summary>
    public static byte[] Apply(
        int width,
        int height,
        ReadOnlyMemory<byte> pixelData,
        CancellationToken cancellationToken,
        int? strideBytes = null,
        Mono16DisplayStretchOptions? options = null)
    {
        options ??= new Mono16DisplayStretchOptions();
        options.Validate();
        var packedStride = checked(width * 2);
        var stride = strideBytes ?? packedStride;
        if (width <= 0 || height <= 0 || stride < packedStride || pixelData.Length < checked(stride * height))
        {
            throw new ArgumentException("Pixel buffer does not contain the requested Mono16 layout.", nameof(pixelData));
        }

        var histogram = ArrayPool<int>.Shared.Rent(SampleValueCount);
        byte[]? transfer = null;
        try
        {
            Array.Clear(histogram, 0, SampleValueCount);
            var pixels = pixelData.Span;
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = pixels.Slice(y * stride, packedStride);
                if (BitConverter.IsLittleEndian)
                {
                    AccumulateHistogram(MemoryMarshal.Cast<byte, ushort>(row), histogram);
                }
                else
                {
                    for (var x = 0; x < width; x++)
                    {
                        histogram[row[x * 2] | row[x * 2 + 1] << 8]++;
                    }
                }
            }

            var output = new byte[checked(width * height)];
            var activeCount = output.Length - histogram[0];
            if (activeCount == 0)
            {
                return output;
            }

            var black = Percentile(histogram, activeCount, options.BlackPercentile);
            var white = Percentile(histogram, activeCount, options.WhitePercentile);
            if (white <= black)
            {
                white = black;
                black = 0;
            }

            // Production callers pass full frames. On frames of 1,024 pixels or fewer, clearing and filling
            // most of the 64 KiB table can outweigh the savings from evaluating each transfer once.
            var denominator = Math.Asinh(options.AsinhStrength);
            var range = white - black;
            if (range < output.Length)
            {
                transfer = ArrayPool<byte>.Shared.Rent(SampleValueCount);
                // Tiered .NET 10 x64 ClearWithoutReferences can leave upper YMM lanes dirty.
                // Run Math.Asinh before Span.Clear() to avoid the AVX-to-SSE penalty in native libm.
                for (var sample = black + 1; sample <= white; sample++)
                {
                    transfer[sample] = Transfer(sample, black, white, options.AsinhStrength, denominator);
                }
                transfer.AsSpan(0, black + 1).Clear();
                transfer.AsSpan(white + 1, ushort.MaxValue - white).Fill(transfer[white]);
            }

            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = pixels.Slice(y * stride, packedStride);
                var destination = output.AsSpan(y * width, width);
                if (transfer is not null)
                {
                    MapLookupRow(row, destination, transfer);
                    continue;
                }

                for (var x = 0; x < width; x++)
                {
                    var sample = row[x * 2] | row[x * 2 + 1] << 8;
                    if (sample > black)
                    {
                        destination[x] = Transfer(sample, black, white, options.AsinhStrength, denominator);
                    }
                }
            }
            return output;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(histogram);
            if (transfer is not null)
            {
                ArrayPool<byte>.Shared.Return(transfer);
            }
        }
    }

    private static void AccumulateHistogram(ReadOnlySpan<ushort> samples, int[] histogram)
    {
        var counts = histogram.AsSpan(0, SampleValueCount);
        var x = 0;
        for (; x <= samples.Length - 4; x += 4)
        {
            counts[samples[x]]++;
            counts[samples[x + 1]]++;
            counts[samples[x + 2]]++;
            counts[samples[x + 3]]++;
        }
        for (; x < samples.Length; x++)
        {
            counts[samples[x]]++;
        }
    }

    private static void MapLookupRow(ReadOnlySpan<byte> row, Span<byte> destination, byte[] transfer)
    {
        var lookup = transfer.AsSpan(0, SampleValueCount);
        if (BitConverter.IsLittleEndian)
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(row);
            // Use the same length for both spans so the JIT can elide their inner-loop bounds checks.
            destination = destination[..samples.Length];
            var x = 0;
            for (; x <= samples.Length - 4; x += 4)
            {
                destination[x] = lookup[samples[x]];
                destination[x + 1] = lookup[samples[x + 1]];
                destination[x + 2] = lookup[samples[x + 2]];
                destination[x + 3] = lookup[samples[x + 3]];
            }
            for (; x < samples.Length; x++)
            {
                destination[x] = lookup[samples[x]];
            }
        }
        else
        {
            for (var x = 0; x < destination.Length; x++)
            {
                destination[x] = lookup[row[x * 2] | row[x * 2 + 1] << 8];
            }
        }
    }

    private static byte Transfer(int sample, int black, int white, double strength, double denominator)
    {
        var normalized = Math.Clamp((sample - black) / (double)(white - black), 0, 1);
        var stretched = Math.Asinh(strength * normalized) / denominator;
        return (byte)Math.Round(stretched * byte.MaxValue);
    }

    private static int Percentile(int[] histogram, int sampleCount, double percentile)
    {
        var target = Math.Max(1, (int)Math.Ceiling(sampleCount * percentile));
        var cumulative = 0;
        for (var value = 1; value < histogram.Length; value++)
        {
            cumulative += histogram[value];
            if (cumulative >= target)
            {
                return value;
            }
        }
        return ushort.MaxValue;
    }
}
