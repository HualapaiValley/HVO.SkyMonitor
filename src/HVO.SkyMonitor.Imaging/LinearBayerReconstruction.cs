using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HVO.SkyMonitor.Imaging;

/// <summary>Color filter arrangement in the top-left 2-by-2 cell of the supplied image.</summary>
public enum BayerPattern
{
    Rggb,
    Bggr,
    Grbg,
    Gbrg
}

/// <summary>Owned full-resolution floating-point linear RGB planes and a true-means-valid mask.</summary>
/// <remarks>No white balance, color calibration, gamma, stretch, clamping, or integer quantization is applied.</remarks>
public sealed class LinearStellarRgbImage
{
    internal LinearStellarRgbImage(int width, int height, double[] red, double[] green, double[] blue, bool[] validMask)
    {
        Width = width;
        Height = height;
        Red = red;
        Green = green;
        Blue = blue;
        ValidMask = validMask;
    }

    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<double> Red { get; }
    public ReadOnlyMemory<double> Green { get; }
    public ReadOnlyMemory<double> Blue { get; }
    public ReadOnlyMemory<bool> ValidMask { get; }
    public string AlgorithmVersion { get; } = LinearBayerReconstruction.AlgorithmVersion;

    /// <summary>Creates the linear proxy 0.2126 R + 0.7152 G + 0.0722 B after reconstruction.</summary>
    /// <remarks>The fixed Rec.709 weights are a detection proxy, not a calibrated sensor color or photometry model.</remarks>
    public LinearStellarLuminanceImage ToLuminance(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pixels = new double[Red.Length];
        var red = Red.Span;
        var green = Green.Span;
        var blue = Blue.Span;
        var valid = ValidMask.Span;
        for (var index = 0; index < pixels.Length; index++)
        {
            if ((index & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (valid[index])
            {
                pixels[index] = 0.2126 * red[index] + 0.7152 * green[index] + 0.0722 * blue[index];
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(Width, Height, pixels, ValidMask);
    }
}

/// <summary>Owned full-resolution linear luminance samples with the reconstruction's read-only validity mask.</summary>
public sealed class LinearStellarLuminanceImage
{
    internal LinearStellarLuminanceImage(int width, int height, double[] pixels, ReadOnlyMemory<bool> validMask)
    {
        Width = width;
        Height = height;
        Pixels = pixels;
        ValidMask = validMask;
    }

    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<double> Pixels { get; }
    public ReadOnlyMemory<bool> ValidMask { get; }
}

/// <summary>Scientific linear bilinear reconstruction of Bayer mosaics without a display transform.</summary>
/// <remarks>
/// The declared CFA phase is relative to the supplied image origin. The one-pixel border and every output whose
/// 3-by-3 input neighborhood contains an invalid sample remain invalid and zero. Rectangular and odd-size inputs
/// are supported. Known samples are preserved exactly. Callers must not modify input buffers during a call.
/// </remarks>
public static class LinearBayerReconstruction
{
    public const string AlgorithmVersion = "linear-bayer-bilinear-v1";
    public const int MaximumSupportedPixels = StellarDetector.MaximumSupportedPixels;

    public static LinearStellarRgbImage Reconstruct(
        ReadOnlySpan<double> raw,
        ReadOnlySpan<bool> validMask,
        int width,
        int height,
        BayerPattern pattern = BayerPattern.Rggb,
        CancellationToken cancellationToken = default)
    {
        Validate(raw, validMask, width, height, pattern, cancellationToken);
        var red = new double[raw.Length];
        var green = new double[raw.Length];
        var blue = new double[raw.Length];
        var outputMask = new bool[raw.Length];
        ReconstructCore<double, double>(raw, validMask, width, height, pattern, red, green, blue, default, outputMask, cancellationToken);
        return new(width, height, red, green, blue, outputMask);
    }

    /// <summary>Applies the same RGB reconstruction and Rec.709 proxy without retaining full RGB planes.</summary>
    public static LinearStellarLuminanceImage ReconstructLuminance(
        ReadOnlySpan<double> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        CancellationToken cancellationToken = default)
    {
        Validate(raw, validMask, width, height, pattern, cancellationToken);
        return ReconstructLuminanceCore(raw, validMask, width, height, pattern, cancellationToken);
    }

    /// <summary>Reconstructs the luminance proxy directly from packed unsigned sensor samples.</summary>
    public static LinearStellarLuminanceImage ReconstructLuminance(
        ReadOnlySpan<ushort> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        CancellationToken cancellationToken = default)
    {
        ValidatePattern(pattern, cancellationToken);
        LinearStellarInput.ValidateDimensions(raw.Length, validMask.Length, width, height, 3, MaximumSupportedPixels);
        return ReconstructLuminanceCore(raw, validMask, width, height, pattern, cancellationToken);
    }

    private static LinearStellarLuminanceImage ReconstructLuminanceCore<T>(
        ReadOnlySpan<T> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        CancellationToken cancellationToken) where T : INumberBase<T>
    {
        var luminance = new double[raw.Length];
        var outputMask = new bool[raw.Length];
        ReconstructCore<T, double>(raw, validMask, width, height, pattern, default, default, default, luminance, outputMask, cancellationToken);
        return new(width, height, luminance, outputMask);
    }

    /// <summary>Reconstructs into nonoverlapping caller-owned planes, which may be reused for another image.</summary>
    public static void ReconstructInto(
        ReadOnlySpan<double> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        Span<double> red, Span<double> green, Span<double> blue, Span<bool> outputMask,
        CancellationToken cancellationToken = default)
    {
        Validate(raw, validMask, width, height, pattern, cancellationToken);
        ReconstructIntoCore(raw, validMask, width, height, pattern, red, green, blue, outputMask, cancellationToken);
    }

    /// <summary>Reconstructs unsigned sensor codes into exact single-precision RGB planes.</summary>
    /// <remarks>Each reconstructed code is an integer multiple of one quarter and lies within the unsigned 16-bit range.</remarks>
    public static void ReconstructInto(
        ReadOnlySpan<ushort> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        Span<float> red, Span<float> green, Span<float> blue, Span<bool> outputMask,
        CancellationToken cancellationToken = default)
    {
        ValidatePattern(pattern, cancellationToken);
        LinearStellarInput.ValidateDimensions(raw.Length, validMask.Length, width, height, 3, MaximumSupportedPixels);
        ReconstructIntoCore(raw, validMask, width, height, pattern, red, green, blue, outputMask, cancellationToken);
    }

    private static void ReconstructIntoCore<TInput, TOutput>(
        ReadOnlySpan<TInput> raw, ReadOnlySpan<bool> validMask, int width, int height, BayerPattern pattern,
        Span<TOutput> red, Span<TOutput> green, Span<TOutput> blue, Span<bool> outputMask, CancellationToken cancellationToken)
        where TInput : unmanaged, INumberBase<TInput>
        where TOutput : unmanaged, IFloatingPointIeee754<TOutput>
    {
        var rawBytes = MemoryMarshal.AsBytes(raw);
        if (red.Length != raw.Length || green.Length != raw.Length || blue.Length != raw.Length ||
            outputMask.Length != raw.Length || rawBytes.Overlaps(MemoryMarshal.AsBytes(red)) ||
            rawBytes.Overlaps(MemoryMarshal.AsBytes(green)) || rawBytes.Overlaps(MemoryMarshal.AsBytes(blue)) ||
            red.Overlaps(green) || red.Overlaps(blue) || green.Overlaps(blue) || validMask.Overlaps(outputMask))
        {
            throw new ArgumentException("Reconstruction requires exact, nonoverlapping output planes.");
        }
        red.Clear();
        green.Clear();
        blue.Clear();
        outputMask.Clear();
        ReconstructCore(raw, validMask, width, height, pattern, red, green, blue, default, outputMask, cancellationToken);
    }

    private static void Validate(ReadOnlySpan<double> raw, ReadOnlySpan<bool> validMask,
        int width, int height, BayerPattern pattern, CancellationToken cancellationToken)
    {
        ValidatePattern(pattern, cancellationToken);
        LinearStellarInput.Validate(raw, validMask, width, height, 3, MaximumSupportedPixels, cancellationToken);
    }

    private static void ValidatePattern(BayerPattern pattern, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(pattern))
        {
            throw new ArgumentOutOfRangeException(nameof(pattern));
        }
    }

    // Full-frame callers need the optimized loop on the first exposure.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReconstructCore<TInput, TRgb>(ReadOnlySpan<TInput> raw, ReadOnlySpan<bool> validMask, int width, int height,
        BayerPattern pattern, Span<TRgb> red, Span<TRgb> green, Span<TRgb> blue, Span<double> luminance, Span<bool> outputMask,
        CancellationToken cancellationToken)
        where TInput : INumberBase<TInput>
        where TRgb : IFloatingPointIeee754<TRgb>
    {
        var phaseX = pattern is BayerPattern.Bggr or BayerPattern.Grbg ? 1 : 0;
        var phaseY = pattern is BayerPattern.Bggr or BayerPattern.Gbrg ? 1 : 0;
        for (var y = 1; y < height - 1; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var redRow = ((y + phaseY) & 1) == 0;
            for (var x = 1; x < width - 1; x++)
            {
                if ((x & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                var index = y * width + x;
                var above = index - width;
                var below = index + width;
                if (!validMask[above - 1] || !validMask[above] || !validMask[above + 1] ||
                    !validMask[index - 1] || !validMask[index] || !validMask[index + 1] ||
                    !validMask[below - 1] || !validMask[below] || !validMask[below + 1])
                {
                    continue;
                }

                // Preserve the row-major sum and scale each tap before adding, even at extreme finite input values.
                var center = double.CreateChecked(raw[index]);
                var top = double.CreateChecked(raw[above]);
                var bottom = double.CreateChecked(raw[below]);
                var left = double.CreateChecked(raw[index - 1]);
                var right = double.CreateChecked(raw[index + 1]);
                double r, g, b;
                if ((((x + phaseX) & 1) == 0) == redRow)
                {
                    var diagonal = 0d + double.CreateChecked(raw[above - 1]) / 4 + double.CreateChecked(raw[above + 1]) / 4
                        + double.CreateChecked(raw[below - 1]) / 4 + double.CreateChecked(raw[below + 1]) / 4;
                    g = 0d + top / 4 + left / 4 + right / 4 + bottom / 4;
                    r = redRow ? center : diagonal;
                    b = redRow ? diagonal : center;
                }
                else
                {
                    var horizontal = 0d + left / 2 + right / 2;
                    var vertical = 0d + top / 2 + bottom / 2;
                    g = center;
                    r = redRow ? horizontal : vertical;
                    b = redRow ? vertical : horizontal;
                }
                if (luminance.IsEmpty)
                {
                    red[index] = TRgb.CreateChecked(r);
                    green[index] = TRgb.CreateChecked(g);
                    blue[index] = TRgb.CreateChecked(b);
                }
                else
                    luminance[index] = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                outputMask[index] = true;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }
}
