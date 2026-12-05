using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Imaging;

/// <summary>A row-major, LSB-first detector-pixel exclusion mask.</summary>
public sealed record Linear16PixelMask(
    int Width,
    int Height,
    ReadOnlyMemory<byte> Bits);

/// <summary>One circular detector-space exclusion support.</summary>
public readonly record struct Linear16CircularMaskRegion(
    double CenterX,
    double CenterY,
    double RadiusPixels);

/// <summary>One masked linear frame and its exact rational normalization to the target response.</summary>
public sealed record Linear16TemporalFrame(
    Linear16Frame Frame,
    Linear16PixelMask ExclusionMask,
    ushort BlackLevel,
    uint NormalizationNumerator = 1,
    uint NormalizationDenominator = 1);

/// <summary>An owned packed background and a mask whose set pixels had no usable source samples.</summary>
public sealed record Linear16TemporalBackgroundResult(
    int Width,
    int Height,
    int StrideBytes,
    ReadOnlyMemory<byte> PixelData,
    Linear16PixelMask NoSupportMask,
    int SourceCount,
    long IncludedSamples,
    long MaskedSamples,
    string AlgorithmVersion);

/// <summary>Creates and combines deterministic detector-pixel masks.</summary>
public static class Linear16MaskOperations
{
    public const string AlgorithmVersion = "linear16-exclusion-mask-lsb-v1";
    public const string RggbReductionAlgorithmVersion = "linear16-rggb-any-excluded-cell-mask-v1";
    public const string CircularSupportAlgorithmVersion = "linear16-circular-support-mask-v1";

    /// <summary>Returns the exact byte count for a bit-packed mask.</summary>
    public static int RequiredByteLength(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        var pixelCount = checked((long)width * height);
        return checked((int)((pixelCount + 7) / 8));
    }

    /// <summary>Creates an empty exclusion mask.</summary>
    public static Linear16PixelMask Empty(int width, int height)
        => new(width, height, new byte[RequiredByteLength(width, height)]);

    /// <summary>Combines compatible masks with bitwise OR without retaining their buffers.</summary>
    public static Linear16PixelMask Combine(
        IReadOnlyList<Linear16PixelMask> masks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(masks);
        cancellationToken.ThrowIfCancellationRequested();
        if (masks.Count == 0)
        {
            throw new ArgumentException("At least one mask is required.", nameof(masks));
        }

        var first = masks[0] ?? throw new ArgumentException("Masks must not contain null entries.", nameof(masks));
        Validate(first, nameof(masks));
        var output = new byte[first.Bits.Length];
        for (var maskIndex = 0; maskIndex < masks.Count; maskIndex++)
        {
            var mask = masks[maskIndex] ?? throw new ArgumentException("Masks must not contain null entries.", nameof(masks));
            Validate(mask, nameof(masks));
            if (mask.Width != first.Width || mask.Height != first.Height)
            {
                throw new ArgumentException("All masks must have compatible dimensions.", nameof(masks));
            }

            var source = mask.Bits.Span;
            const int CancellationBlockBytes = 4096;
            for (var index = 0; index < output.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(CancellationBlockBytes, output.Length - index);
                CombineBlock(source.Slice(index, length), output.AsSpan(index, length));
                index += length;
            }
        }

        ClearPaddingBits(output, checked(first.Width * first.Height));
        return new Linear16PixelMask(first.Width, first.Height, output);
    }

    private static void CombineBlock(ReadOnlySpan<byte> source, Span<byte> output)
    {
        if (Vector.IsHardwareAccelerated)
        {
            var inputVectors = MemoryMarshal.Cast<byte, Vector<byte>>(source);
            var outputVectors = MemoryMarshal.Cast<byte, Vector<byte>>(output);
            for (var index = 0; index < outputVectors.Length; index++)
            {
                outputVectors[index] |= inputVectors[index];
            }

            var combinedBytes = outputVectors.Length * Vector<byte>.Count;
            source = source[combinedBytes..];
            output = output[combinedBytes..];
        }
        for (var index = 0; index < output.Length; index++)
        {
            output[index] |= source[index];
        }
    }

    /// <summary>Creates a detector-space mask from circular supports, including projected star paths.</summary>
    public static Linear16PixelMask CreateCircularSupportMask(
        int width,
        int height,
        IReadOnlyList<Linear16CircularMaskRegion> regions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(regions);
        cancellationToken.ThrowIfCancellationRequested();
        var output = new byte[RequiredByteLength(width, height)];
        for (var regionIndex = 0; regionIndex < regions.Count; regionIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var region = regions[regionIndex];
            if (!double.IsFinite(region.CenterX) || !double.IsFinite(region.CenterY) ||
                !double.IsFinite(region.RadiusPixels) || region.RadiusPixels <= 0 || region.RadiusPixels > 256)
            {
                throw new ArgumentOutOfRangeException(nameof(regions));
            }

            var minimumX = Math.Max(0, (int)Math.Floor(region.CenterX - region.RadiusPixels));
            var maximumX = Math.Min(width - 1, (int)Math.Ceiling(region.CenterX + region.RadiusPixels));
            var minimumY = Math.Max(0, (int)Math.Floor(region.CenterY - region.RadiusPixels));
            var maximumY = Math.Min(height - 1, (int)Math.Ceiling(region.CenterY + region.RadiusPixels));
            var radiusSquared = region.RadiusPixels * region.RadiusPixels;
            for (var y = minimumY; y <= maximumY; y++)
            {
                var dy = y + 0.5 - region.CenterY;
                var dySquared = dy * dy;
                if (dySquared > radiusSquared)
                {
                    continue;
                }

                var rowOffset = (long)y * width;
                for (var x = minimumX; x <= maximumX; x++)
                {
                    var dx = x + 0.5 - region.CenterX;
                    if (dx * dx + dySquared <= radiusSquared)
                    {
                        Set(output, checked((int)(rowOffset + x)));
                    }
                }
            }
        }

        return new Linear16PixelMask(width, height, output);
    }

    /// <summary>Marks detector pixels at or above an inclusive saturation threshold.</summary>
    public static Linear16PixelMask CreateSaturationMask(
        Linear16Frame frame,
        ushort saturationLevel,
        CancellationToken cancellationToken = default)
    {
        ValidateFrame(frame, nameof(frame));
        cancellationToken.ThrowIfCancellationRequested();
        var output = new byte[RequiredByteLength(frame.Width, frame.Height)];
        var source = frame.PixelData.Span;
        for (var y = 0; y < frame.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = y * frame.StrideBytes;
            for (var x = 0; x < frame.Width; x++)
            {
                if (Read(source, row + x * 2) >= saturationLevel)
                {
                    Set(output, checked(y * frame.Width + x));
                }
            }
        }

        return new Linear16PixelMask(frame.Width, frame.Height, output);
    }

    /// <summary>Reduces a source RGGB mask; any excluded photosite excludes its derived detector cell.</summary>
    public static Linear16PixelMask ReduceRggb16ToDetector(
        Linear16PixelMask sourceMask,
        CancellationToken cancellationToken = default)
    {
        Validate(sourceMask, nameof(sourceMask));
        cancellationToken.ThrowIfCancellationRequested();
        if ((sourceMask.Width & 1) != 0 || (sourceMask.Height & 1) != 0)
        {
            throw new ArgumentException("RGGB mask dimensions must be even.", nameof(sourceMask));
        }

        var outputWidth = sourceMask.Width / 2;
        var outputHeight = sourceMask.Height / 2;
        var output = new byte[RequiredByteLength(outputWidth, outputHeight)];
        var source = sourceMask.Bits.Span;
        var sourceRowBytes = sourceMask.Width / 8;
        for (var y = 0; y < outputHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((sourceMask.Width & 7) == 0)
            {
                var topRowOffset = y * 2 * sourceRowBytes;
                ReduceAlignedRows(
                    source.Slice(topRowOffset, sourceRowBytes),
                    source.Slice(topRowOffset + sourceRowBytes, sourceRowBytes),
                    output,
                    y * sourceRowBytes);
                continue;
            }

            for (var x = 0; x < outputWidth; x++)
            {
                var sourceX = x * 2;
                var sourceY = y * 2;
                if (Contains(source, sourceY * sourceMask.Width + sourceX) ||
                    Contains(source, sourceY * sourceMask.Width + sourceX + 1) ||
                    Contains(source, (sourceY + 1) * sourceMask.Width + sourceX) ||
                    Contains(source, (sourceY + 1) * sourceMask.Width + sourceX + 1))
                {
                    Set(output, y * outputWidth + x);
                }
            }
        }

        return new Linear16PixelMask(outputWidth, outputHeight, output);
    }

    private static void ReduceAlignedRows(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, Span<byte> output, int nibbleOffset)
    {
        // One source byte from each row becomes four detector bits. The output row may start halfway through a byte.
        for (var index = 0; index < top.Length; index++)
        {
            var pairs = top[index] | bottom[index];
            pairs = (pairs | (pairs >> 1)) & 0x55;
            pairs = (pairs | (pairs >> 1)) & 0x33;
            pairs = (pairs | (pairs >> 2)) & 0x0f;
            var nibble = nibbleOffset + index;
            output[nibble >> 1] |= (byte)(pairs << ((nibble & 1) * 4));
        }
    }

    /// <summary>Returns whether the specified detector pixel is excluded.</summary>
    public static bool IsExcluded(Linear16PixelMask mask, int x, int y)
    {
        Validate(mask, nameof(mask));
        if ((uint)x >= (uint)mask.Width || (uint)y >= (uint)mask.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }
        return Contains(mask.Bits.Span, checked(y * mask.Width + x));
    }

    internal static void Validate(Linear16PixelMask mask, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(mask, parameterName);
        int required;
        try
        {
            required = RequiredByteLength(mask.Width, mask.Height);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException("Mask dimensions are invalid.", parameterName, exception);
        }
        catch (OverflowException exception)
        {
            throw new ArgumentException("Mask dimensions are invalid.", parameterName, exception);
        }
        if (mask.Bits.Length != required || HasSetPaddingBits(mask.Bits.Span, checked(mask.Width * mask.Height)))
        {
            throw new ArgumentException("Mask storage or padding bits are invalid.", parameterName);
        }
    }

    private static void ValidateFrame(Linear16Frame frame, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(frame, parameterName);
        if (frame.PixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16))
        {
            throw new ArgumentException("Mask creation supports only linear 16-bit frames.", parameterName);
        }
        try
        {
            var layout = new ImageLayout(frame.Width, frame.Height, frame.PixelFormat, frame.StrideBytes);
            layout.Validate();
            if (frame.PixelData.Length != layout.RequiredByteLength)
            {
                throw new ArgumentException("Frame storage does not exactly match its layout.", parameterName);
            }
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException("Frame layout is invalid.", parameterName, exception);
        }
    }

    private static bool Contains(ReadOnlySpan<byte> bits, int index)
        => (bits[index >> 3] & 1 << (index & 7)) != 0;

    private static void Set(Span<byte> bits, int index)
        => bits[index >> 3] |= (byte)(1 << (index & 7));

    private static ushort Read(ReadOnlySpan<byte> source, int offset)
        => (ushort)(source[offset] | source[offset + 1] << 8);

    private static bool HasSetPaddingBits(ReadOnlySpan<byte> bits, int pixelCount)
    {
        var usedBits = pixelCount & 7;
        return usedBits != 0 && (bits[^1] & ~((1 << usedBits) - 1)) != 0;
    }

    private static void ClearPaddingBits(Span<byte> bits, int pixelCount)
    {
        var usedBits = pixelCount & 7;
        if (usedBits != 0)
        {
            bits[^1] &= (byte)((1 << usedBits) - 1);
        }
    }
}

/// <summary>Computes deterministic masked and normalized temporal backgrounds in one source scan.</summary>
public static class Linear16TemporalBackground
{
    public const string AlgorithmVersion = "linear16-masked-normalized-temporal-mean-v1";

    private const int TileWidth = 256;
    // The rounded sum is at most count * 65535 + floor(count / 2).
    private const int MaximumNarrowSourceCount = 65536;

    /// <summary>
    /// Produces one tightly packed background. Normalization is applied to black-subtracted samples using each
    /// source's exact rational factor; midpoint rounding is away from zero and the final mean rounds to nearest.
    /// </summary>
    public static Linear16TemporalBackgroundResult Compute(
        IReadOnlyList<Linear16TemporalFrame> frames,
        ushort outputBlackLevel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        cancellationToken.ThrowIfCancellationRequested();
        if (frames.Count == 0)
        {
            throw new ArgumentException("At least one temporal source is required.", nameof(frames));
        }

        var first = frames[0] ?? throw new ArgumentException("Temporal sources must not contain null entries.", nameof(frames));
        Validate(first, nameof(frames));
        var width = first.Frame.Width;
        var height = first.Frame.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 2));
        var noSupport = new byte[Linear16MaskOperations.RequiredByteLength(width, height)];
        var arrayBacked = BitConverter.IsLittleEndian && width >= TileWidth
            ? GetArrayBackedSources(frames)
            : default;
        var (includedSamples, maskedSamples) = arrayBacked.IsEmpty
            ? ComputeScalar(frames, first, outputBlackLevel, output, noSupport, cancellationToken)
            : ComputeTiled(arrayBacked, first, outputBlackLevel, output, noSupport, cancellationToken);

        return new Linear16TemporalBackgroundResult(
            width,
            height,
            checked(width * 2),
            output,
            new Linear16PixelMask(width, height, noSupport),
            frames.Count,
            includedSamples,
            maskedSamples,
            AlgorithmVersion);
    }

    private static ReadOnlySpan<Linear16TemporalFrame> GetArrayBackedSources(IReadOnlyList<Linear16TemporalFrame> frames)
    {
        // Custom lists and memory managers may execute code during indexing or span access. Use the scalar
        // access order for those inputs, including when such code cancels the token or throws.
        ReadOnlySpan<Linear16TemporalFrame> sources = frames switch
        {
            Linear16TemporalFrame[] array => array,
            List<Linear16TemporalFrame> list when list.GetType() == typeof(List<Linear16TemporalFrame>) => CollectionsMarshal.AsSpan(list),
            _ => default
        };
        if (sources.Length > MaximumNarrowSourceCount)
        {
            return default;
        }
        foreach (var source in sources)
        {
            if (source?.Frame is not { } frame || source.ExclusionMask is not { } mask ||
                MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(frame.PixelData, out _) ||
                MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(mask.Bits, out _))
            {
                return default;
            }
        }
        return sources;
    }

    private static (long Included, long Masked) ComputeTiled(
        ReadOnlySpan<Linear16TemporalFrame> frames,
        Linear16TemporalFrame first,
        ushort outputBlackLevel,
        Span<byte> output,
        Span<byte> noSupport,
        CancellationToken cancellationToken)
    {
        var width = first.Frame.Width;
        var height = first.Frame.Height;
        var stride = first.Frame.StrideBytes;
        var outputPixels = MemoryMarshal.Cast<byte, ushort>(output);
        Span<uint> sums = stackalloc uint[TileWidth];
        Span<uint> counts = stackalloc uint[TileWidth];
        long included = 0;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (y == 0)
            {
                foreach (var source in frames)
                {
                    ValidateCompatibleSource(source, first, nameof(frames));
                }
            }
            for (var x = 0; x < width;)
            {
                var length = Math.Min(TileWidth, width - x);
                var pixelOffset = y * width + x;
                var sourceOffset = y * stride + x * sizeof(ushort);
                var tileSums = sums[..length];
                var tileCounts = counts[..length];
                tileSums.Clear();
                tileCounts.Clear();
                foreach (var source in frames)
                {
                    var pixels = source.Frame.PixelData.Span.Slice(sourceOffset, length * sizeof(ushort));
                    AccumulateTileSource(source, MemoryMarshal.Cast<byte, ushort>(pixels), pixelOffset, outputBlackLevel, tileSums, tileCounts);
                }

                var destination = outputPixels.Slice(pixelOffset, length);
                for (var index = 0; index < destination.Length; index++)
                {
                    var count = tileCounts[index];
                    if (count == 0)
                    {
                        var pixel = pixelOffset + index;
                        noSupport[pixel >> 3] |= (byte)(1 << (pixel & 7));
                        destination[index] = outputBlackLevel;
                        continue;
                    }

                    destination[index] = (ushort)((tileSums[index] + count / 2) / count);
                    included += count;
                }
                x += length;
            }
        }

        return (included, (long)width * height * frames.Length - included);
    }

    // Short windows may finish before tier promotion. Compile this per-tile loop without profiling instrumentation.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AccumulateTileSource(
        Linear16TemporalFrame source,
        ReadOnlySpan<ushort> pixels,
        int pixelOffset,
        ushort outputBlackLevel,
        Span<uint> sums,
        Span<uint> counts)
    {
        var mask = source.ExclusionMask.Bits.Span;
        var blackLevel = source.BlackLevel;
        var numerator = source.NormalizationNumerator;
        var denominator = source.NormalizationDenominator;
        if (numerator == denominator && blackLevel == outputBlackLevel)
        {
            for (var index = 0; index < pixels.Length; index++)
            {
                var pixel = pixelOffset + index;
                if ((mask[pixel >> 3] & (1 << (pixel & 7))) == 0)
                {
                    sums[index] += pixels[index];
                    counts[index]++;
                }
            }
            return;
        }

        for (var index = 0; index < pixels.Length; index++)
        {
            var pixel = pixelOffset + index;
            if ((mask[pixel >> 3] & (1 << (pixel & 7))) != 0)
            {
                continue;
            }
            var normalized = Normalize(pixels[index] - blackLevel, outputBlackLevel, numerator, denominator);
            if ((ulong)normalized <= ushort.MaxValue)
            {
                sums[index] += (uint)normalized;
                counts[index]++;
            }
        }
    }

    private static (long Included, long Masked) ComputeScalar(
        IReadOnlyList<Linear16TemporalFrame> frames,
        Linear16TemporalFrame first,
        ushort outputBlackLevel,
        Span<byte> output,
        Span<byte> noSupport,
        CancellationToken cancellationToken)
    {
        var width = first.Frame.Width;
        var height = first.Frame.Height;
        long includedSamples = 0;
        long maskedSamples = 0;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                ulong sum = 0;
                var support = 0;
                var pixelIndex = y * width + x;
                for (var frameIndex = 0; frameIndex < frames.Count; frameIndex++)
                {
                    var source = frames[frameIndex]
                        ?? throw new ArgumentException("Temporal sources must not contain null entries.", nameof(frames));
                    if (y == 0 && x == 0)
                    {
                        ValidateCompatibleSource(source, first, nameof(frames));
                    }
                    if ((source.ExclusionMask.Bits.Span[pixelIndex >> 3] & 1 << (pixelIndex & 7)) != 0)
                    {
                        maskedSamples++;
                        continue;
                    }

                    var sourceOffset = y * source.Frame.StrideBytes + x * 2;
                    var pixels = source.Frame.PixelData.Span;
                    var sample = (ushort)(pixels[sourceOffset] | pixels[sourceOffset + 1] << 8);
                    var normalized = Normalize(
                        sample - source.BlackLevel,
                        outputBlackLevel,
                        source.NormalizationNumerator,
                        source.NormalizationDenominator);
                    if ((ulong)normalized > ushort.MaxValue)
                    {
                        maskedSamples++;
                        continue;
                    }
                    sum += (ulong)normalized;
                    support++;
                    includedSamples++;
                }

                var outputOffset = pixelIndex * 2;
                if (support == 0)
                {
                    noSupport[pixelIndex >> 3] |= (byte)(1 << (pixelIndex & 7));
                    output[outputOffset] = (byte)outputBlackLevel;
                    output[outputOffset + 1] = (byte)(outputBlackLevel >> 8);
                    continue;
                }

                var mean = (ushort)((sum + (ulong)support / 2) / (ulong)support);
                output[outputOffset] = (byte)mean;
                output[outputOffset + 1] = (byte)(mean >> 8);
            }
        }

        return (includedSamples, maskedSamples);
    }

    private static void ValidateCompatibleSource(Linear16TemporalFrame source, Linear16TemporalFrame first, string parameterName)
    {
        Validate(source, parameterName);
        if (source.Frame.Width != first.Frame.Width || source.Frame.Height != first.Frame.Height ||
            source.Frame.StrideBytes != first.Frame.StrideBytes)
        {
            throw new ArgumentException("All temporal sources must have compatible dimensions.", parameterName);
        }
    }

    private static void Validate(Linear16TemporalFrame source, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(source, parameterName);
        ArgumentNullException.ThrowIfNull(source.Frame, parameterName);
        if (source.Frame.PixelFormat != CameraPixelFormat.Mono16 || source.NormalizationNumerator == 0 ||
            source.NormalizationDenominator == 0)
        {
            throw new ArgumentException("Temporal sources require Mono16 pixels and a positive normalization factor.", parameterName);
        }
        try
        {
            var layout = new ImageLayout(source.Frame.Width, source.Frame.Height, source.Frame.PixelFormat, source.Frame.StrideBytes);
            layout.Validate();
            if (source.Frame.PixelData.Length != layout.RequiredByteLength)
            {
                throw new ArgumentException("Temporal source storage must exactly match its layout.", parameterName);
            }
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException("Temporal source layout is invalid.", parameterName, exception);
        }
        Linear16MaskOperations.Validate(source.ExclusionMask, parameterName);
        if (source.ExclusionMask.Width != source.Frame.Width || source.ExclusionMask.Height != source.Frame.Height)
        {
            throw new ArgumentException("Temporal source mask dimensions do not match its frame.", parameterName);
        }
    }

    private static long Normalize(int signal, ushort outputBlackLevel, uint numerator, uint denominator)
    {
        if (numerator == denominator && denominator != 0)
        {
            return signal + outputBlackLevel;
        }

        // The product and rounding bias fit in 48 bits (16-bit magnitude times a 32-bit factor).
        var scaled = (long)(((ulong)Math.Abs(signal) * numerator + denominator / 2u) / denominator);
        return outputBlackLevel + (signal < 0 ? -scaled : scaled);
    }
}
