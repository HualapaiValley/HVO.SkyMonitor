using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Imaging;

/// <summary>
/// One input to <see cref="Linear16GainNormalizedMean"/>: packed row-major planes with one value per photosite, and
/// the input's own saturation code and coefficient.
/// </summary>
/// <param name="Light">Stored light codes.</param>
/// <param name="Bias">Bias in stored codes. It is the only bias subtracted from the light.</param>
/// <param name="Dark">Bias-subtracted dark signal at the light exposure, in stored codes, within ±65535.</param>
/// <param name="Flat">
/// Unity-normalized flat response as a count of 10^-6 (<see cref="Linear16GainNormalizedMean.FlatRepresentationVersion"/>).
/// </param>
/// <param name="DefectMask">Empty for no mask; otherwise one byte per photosite, and non-zero marks a defect.</param>
/// <param name="SaturationCode">The lowest stored light code that is saturated, tested before any correction.</param>
/// <param name="ElectronsPerAduScaled">The input's coefficient in <see cref="ElectronsPerAduFixedPoint"/> form.</param>
public sealed record GainNormalizedMeanInput(
    ReadOnlyMemory<ushort> Light,
    ReadOnlyMemory<ushort> Bias,
    ReadOnlyMemory<int> Dark,
    ReadOnlyMemory<int> Flat,
    ReadOnlyMemory<byte> DefectMask,
    ushort SaturationCode,
    long ElectronsPerAduScaled);

/// <summary>
/// A packed little-endian linear 16-bit mean at the reference coefficient and output scale, with the number of valid
/// samples behind each photosite and a mask of photosites that had none.
/// </summary>
public sealed record GainNormalizedMeanResult(
    int Width,
    int Height,
    int StrideBytes,
    CameraPixelFormat PixelFormat,
    ReadOnlyMemory<byte> PixelData,
    ReadOnlyMemory<ushort> ValidCounts,
    ReadOnlyMemory<byte> NoCoverageMask,
    int SourceCount,
    int NoCoverageCount,
    int ClippedLowCount,
    int ClippedHighCount,
    int OutputScale,
    string AlgorithmVersion);

/// <summary>
/// Calibrates each input at its own gain, converts it to electrons, and averages the valid samples of each photosite
/// with equal weights. The mean is encoded once, at a fixed reference coefficient.
/// </summary>
/// <remarks>
/// <para>
/// For input <c>i</c> and photosite <c>p</c>, <c>E_i(p) = k_i × (L_i(p) − B_i(p) − D_i(p)) / F_i(p)</c>, and the
/// output code is <c>s × Σ E_i(p) / (n(p) × k_reference)</c> over the <c>n(p)</c> valid samples, where <c>s</c> is the
/// integer output scale: at <c>s = 16</c> one output code is a sixteenth of a reference-gain stored code. A sample contributes
/// neither signal nor weight when it is marked defective, when its stored light code is at or above its saturation
/// code, or when its flat is not between 1 and <see cref="MaximumFlatScaledValue"/> (10^-6 to 16.0).
/// </para>
/// <para>
/// The arithmetic is integer only. The corrected signal stays signed, within ±131070 codes, so negative noise reaches
/// the mean. Each sample's electrons are rounded once to a 10^-12 e⁻ grid, ties to even, and stay below 1.32 × 10^29
/// grid units in magnitude. Up to <see cref="MaximumInputCount"/> of them sum below 8.7 × 10^33, so an <see cref="Int128"/> sum
/// cannot overflow for any legal input, and scaled by at most <see cref="MaximumOutputScale"/> they stay below
/// 2.3 × 10^36. The scaled mean is rounded once to an output code, ties to even,
/// then clamped to UInt16: a negative mean is written as 0 and one above 65535 as 65535, never wrapped, and each
/// clamp is counted. Integer sums are exact, so the result does not
/// depend on reduction order or working size; inputs are summed in their given order.
/// </para>
/// <para>
/// A photosite with no valid sample is marked in the no-coverage mask and encoded as 0; that 0 is not a zero-flux
/// measurement. Photosites never borrow from neighbours, so a CFA frame is processed per photosite, before debayering.
/// </para>
/// </remarks>
public static class Linear16GainNormalizedMean
{
    public const string AlgorithmVersion = "linear16-gain-normalized-mean-v2";
    public const string FlatRepresentationVersion = "unity-flat-fixed-e6-v1";
    public const int FlatScale = 1_000_000;
    public const int MaximumFlatScaledValue = 16 * FlatScale;
    public const int MaximumDarkMagnitude = ushort.MaxValue;
    public const int MaximumInputCount = ushort.MaxValue;
    public const int DefaultWorkingPhotosites = 65_536;
    public const int MaximumOutputScale = 256;

    private const int MaximumSignalMagnitude = 2 * ushort.MaxValue;
    private const long MaximumScaledSignal = (long)FlatScale * MaximumSignalMagnitude;
    private const long MaximumDirectCoefficient = long.MaxValue / MaximumScaledSignal;
    private const long MaximumSplitCoefficient = long.MaxValue / MaximumSignalMagnitude;
    // A remainder's magnitude is strictly less than its positive denominator.
    private const long MaximumLongRoundingDenominator = long.MaxValue / 2 + 1;

    /// <summary>
    /// Computes the mean in working blocks of at most <paramref name="workingPhotosites"/> photosites, which bounds
    /// the working memory and never changes the result. Cancellation is observed before each input of each block.
    /// Source buffers are borrowed and never modified.
    /// </summary>
    public static GainNormalizedMeanResult Compute(
        int width,
        int height,
        CameraPixelFormat pixelFormat,
        IReadOnlyList<GainNormalizedMeanInput> inputs,
        long referenceElectronsPerAduScaled,
        int outputScale,
        int workingPhotosites = DefaultWorkingPhotosites,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        cancellationToken.ThrowIfCancellationRequested();
        if (pixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16))
        {
            throw new ArgumentException("The gain-normalized mean supports only Mono16 and BayerRggb16 output.", nameof(pixelFormat));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if ((long)width * height > Array.MaxLength / 2)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "The frame is too large for one 16-bit buffer.");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(workingPhotosites, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputScale, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outputScale, MaximumOutputScale);
        if (!ElectronsPerAduFixedPoint.IsValid(referenceElectronsPerAduScaled))
        {
            throw new ArgumentOutOfRangeException(nameof(referenceElectronsPerAduScaled));
        }
        if (inputs.Count is 0 or > MaximumInputCount)
        {
            throw new ArgumentException($"Between 1 and {MaximumInputCount} inputs are required.", nameof(inputs));
        }
        var photosites = width * height;
        var maximumSumMagnitude = Int128.Zero;
        for (var inputIndex = 0; inputIndex < inputs.Count; inputIndex++)
        {
            var input = inputs[inputIndex]
                ?? throw new ArgumentException("Inputs must not contain null entries.", nameof(inputs));
            if (input.Light.Length != photosites || input.Bias.Length != photosites || input.Dark.Length != photosites ||
                input.Flat.Length != photosites || input.DefectMask.Length is not 0 && input.DefectMask.Length != photosites)
            {
                throw new ArgumentException("Every input plane must hold exactly one value per photosite.", nameof(inputs));
            }
            if (input.SaturationCode == 0 || !ElectronsPerAduFixedPoint.IsValid(input.ElectronsPerAduScaled))
            {
                throw new ArgumentException(
                    "Every input needs a positive saturation code and a valid electrons-per-ADU coefficient.",
                    nameof(inputs));
            }

            // Flat responses are at least 1 when admitted. The rounded sample cannot have a greater
            // magnitude than its integer numerator. Sum the bounds to cover every partial sum as well.
            maximumSumMagnitude += (Int128)input.ElectronsPerAduScaled * MaximumScaledSignal;
        }

        var output = GC.AllocateUninitializedArray<byte>(photosites * 2);
        var validCounts = GC.AllocateUninitializedArray<ushort>(photosites);
        var noCoverage = GC.AllocateUninitializedArray<byte>(photosites);
        var blockLength = Math.Min(workingPhotosites, photosites);
        var useLongSums = maximumSumMagnitude <= long.MaxValue / outputScale &&
            (Int128)inputs.Count * referenceElectronsPerAduScaled <= MaximumLongRoundingDenominator;
        var (noCoverageCount, clippedLowCount, clippedHighCount) = useLongSums
            ? FillOutput<long>(
                inputs, referenceElectronsPerAduScaled, outputScale, blockLength, output, validCounts, noCoverage, cancellationToken)
            : FillOutput<Int128>(
                inputs, referenceElectronsPerAduScaled, outputScale, blockLength, output, validCounts, noCoverage, cancellationToken);

        return new GainNormalizedMeanResult(
            width,
            height,
            width * 2,
            pixelFormat,
            output,
            validCounts,
            noCoverage,
            inputs.Count,
            noCoverageCount,
            clippedLowCount,
            clippedHighCount,
            outputScale,
            AlgorithmVersion);
    }

    internal static (int NoCoverageCount, int ClippedLowCount, int ClippedHighCount) FillOutput<TSum>(
        IReadOnlyList<GainNormalizedMeanInput> inputs,
        long referenceElectronsPerAduScaled,
        int outputScale,
        int blockLength,
        Span<byte> output,
        Span<ushort> validCounts,
        Span<byte> noCoverage,
        CancellationToken cancellationToken)
        where TSum : struct, IBinaryInteger<TSum>
    {
        var reference = TSum.CreateChecked(referenceElectronsPerAduScaled);
        var scale = TSum.CreateChecked(outputScale);
        var maximumCode = TSum.CreateChecked(ushort.MaxValue);
        var codes = BitConverter.IsLittleEndian ? MemoryMarshal.Cast<byte, ushort>(output) : default;
        var noCoverageCount = 0;
        var clippedLowCount = 0;
        var clippedHighCount = 0;
        var rented = ArrayPool<TSum>.Shared.Rent(blockLength);
        try
        {
            for (var start = 0; start < validCounts.Length; start += blockLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(blockLength, validCounts.Length - start);
                var sums = rented.AsSpan(0, length);
                sums.Clear();
                var counts = validCounts.Slice(start, length);
                // Accumulation increments counts and only missing photosites set a mask byte.
                counts.Clear();
                noCoverage.Slice(start, length).Clear();
                for (var inputIndex = 0; inputIndex < inputs.Count; inputIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Accumulate(inputs[inputIndex], start, sums, counts);
                }

                for (var index = 0; index < length; index++)
                {
                    var photosite = start + index;
                    var count = counts[index];
                    if (count == 0)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(output[(photosite * 2)..], 0);
                        noCoverage[photosite] = 1;
                        noCoverageCount++;
                        continue;
                    }

                    // The bounds used to select TSum cover both products and the rounding intermediate.
                    var mean = RoundMean(sums[index] * scale, TSum.CreateChecked(count) * reference);
                    ushort code = 0;
                    if (mean < TSum.Zero)
                    {
                        clippedLowCount++;
                    }
                    else if (mean > maximumCode)
                    {
                        code = ushort.MaxValue;
                        clippedHighCount++;
                    }
                    else
                    {
                        code = ushort.CreateTruncating(mean);
                    }

                    if (BitConverter.IsLittleEndian)
                    {
                        codes[photosite] = code;
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(output[(photosite * 2)..], code);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<TSum>.Shared.Return(rented);
        }

        return (noCoverageCount, clippedLowCount, clippedHighCount);
    }

    private static void Accumulate<TSum>(GainNormalizedMeanInput input, int start, Span<TSum> sums, Span<ushort> counts)
        where TSum : IBinaryInteger<TSum>
    {
        if (input.ElectronsPerAduScaled <= MaximumDirectCoefficient)
        {
            Accumulate<TSum, DirectSample<TSum>>(input, start, sums, counts);
        }
        else if (input.ElectronsPerAduScaled <= MaximumSplitCoefficient)
        {
            Accumulate<TSum, SplitSample<TSum>>(input, start, sums, counts);
        }
        else
        {
            Accumulate<TSum, WideSample<TSum>>(input, start, sums, counts);
        }
    }

    private static void Accumulate<TSum, TSample>(
        GainNormalizedMeanInput input, int start, Span<TSum> sums, Span<ushort> counts)
        where TSum : IBinaryInteger<TSum>
        where TSample : struct, ISampleCalibration<TSum>
    {
        var length = sums.Length;
        var light = input.Light.Span.Slice(start, length);
        var bias = input.Bias.Span.Slice(start, length);
        var dark = input.Dark.Span.Slice(start, length);
        var flat = input.Flat.Span.Slice(start, length);
        var defects = input.DefectMask.IsEmpty ? default : input.DefectMask.Span.Slice(start, length);
        var coefficient = input.ElectronsPerAduScaled;
        var saturationCode = input.SaturationCode;
        if (defects.IsEmpty)
        {
            for (var index = 0; index < length; index++)
            {
                var darkSignal = ValidateDark(dark[index]);
                var lightCode = light[index];
                var flatResponse = flat[index];
                if (lightCode < saturationCode && flatResponse is >= 1 and <= MaximumFlatScaledValue)
                {
                    var signal = lightCode - bias[index] - darkSignal;
                    sums[index] += TSample.Calibrate(coefficient, signal, flatResponse);
                    counts[index]++;
                }
            }
            return;
        }

        for (var index = 0; index < length; index++)
        {
            var darkSignal = ValidateDark(dark[index]);
            var lightCode = light[index];
            var flatResponse = flat[index];
            if (lightCode < saturationCode && flatResponse is >= 1 and <= MaximumFlatScaledValue && defects[index] == 0)
            {
                var signal = lightCode - bias[index] - darkSignal;
                sums[index] += TSample.Calibrate(coefficient, signal, flatResponse);
                counts[index]++;
            }
        }
    }

    private static int ValidateDark(int darkSignal)
    {
        if (darkSignal is < -MaximumDarkMagnitude or > MaximumDarkMagnitude)
        {
            throw new InvalidDataException("A bias-subtracted dark sample is outside ±65535 stored codes.");
        }
        return darkSignal;
    }

    private interface ISampleCalibration<TSum>
    {
        static abstract TSum Calibrate(long coefficient, int signal, int flatResponse);
    }

    private readonly struct DirectSample<TSum> : ISampleCalibration<TSum> where TSum : IBinaryInteger<TSum>
    {
        public static TSum Calibrate(long coefficient, int signal, int flatResponse)
        {
            // The direct coefficient bound fits both products in long. A unity flat cancels the scale exactly.
            var electrons = coefficient * signal;
            return TSum.CreateChecked(flatResponse == FlatScale
                ? electrons
                : DivideRoundingToEven(electrons * FlatScale, flatResponse));
        }
    }

    private readonly struct SplitSample<TSum> : ISampleCalibration<TSum> where TSum : IBinaryInteger<TSum>
    {
        public static TSum Calibrate(long coefficient, int signal, int flatResponse)
        {
            var electrons = coefficient * signal;
            if (flatResponse == FlatScale)
            {
                return TSum.CreateChecked(electrons);
            }

            // (q * flat + r) * FlatScale / flat = q * FlatScale + r * FlatScale / flat.
            // The first term is even, so translation preserves ties-to-even. Only that term can need Int128:
            // |r| < flat <= 16 * FlatScale, so |r * FlatScale| < 16 trillion and doubling the final remainder is safe.
            var (whole, remainder) = Math.DivRem(electrons, flatResponse);
            var fractional = DivideRoundingToEven(remainder * FlatScale, flatResponse);
            return TSum.CreateChecked((Int128)whole * FlatScale + fractional);
        }
    }

    private readonly struct WideSample<TSum> : ISampleCalibration<TSum> where TSum : IBinaryInteger<TSum>
    {
        public static TSum Calibrate(long coefficient, int signal, int flatResponse)
        {
            var electrons = (Int128)coefficient * signal;
            return TSum.CreateChecked(flatResponse == FlatScale
                ? electrons
                : DivideRoundingToEven(electrons * FlatScale, flatResponse));
        }
    }

    private static TSum RoundMean<TSum>(TSum numerator, TSum positiveDenominator)
        where TSum : IBinaryInteger<TSum>
        => typeof(TSum) == typeof(long)
            ? TSum.CreateChecked(DivideRoundingToEven(long.CreateChecked(numerator), long.CreateChecked(positiveDenominator)))
            : TSum.CreateChecked(DivideRoundingToEven(Int128.CreateChecked(numerator), Int128.CreateChecked(positiveDenominator)));

    private static long DivideRoundingToEven(long numerator, long positiveDenominator)
    {
        var (quotient, remainder) = Math.DivRem(numerator, positiveDenominator);
        var twiceRemainder = Math.Abs(remainder) * 2;
        if (twiceRemainder > positiveDenominator ||
            twiceRemainder == positiveDenominator && (quotient & 1) != 0)
        {
            // An adjustment needs a nonzero remainder, hence a denominator of at least 2.
            quotient += remainder < 0 ? -1 : 1;
        }
        return quotient;
    }

    private static Int128 DivideRoundingToEven(Int128 numerator, Int128 positiveDenominator)
    {
        var (quotient, remainder) = Int128.DivRem(numerator, positiveDenominator);
        var twiceRemainder = Int128.Abs(remainder) << 1;
        if (twiceRemainder > positiveDenominator ||
            twiceRemainder == positiveDenominator && !Int128.IsEvenInteger(quotient))
        {
            quotient += Int128.Sign(remainder);
        }
        return quotient;
    }
}
