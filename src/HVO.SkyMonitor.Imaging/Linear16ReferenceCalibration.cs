using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Imaging;

/// <summary>Exposure facts and flat normalization used by deterministic linear reference correction.</summary>
public sealed record Linear16CalibrationParameters(
    TimeSpan LightExposure,
    TimeSpan DarkExposure,
    TimeSpan FlatExposure,
    ushort FlatNormalizationAdu);

/// <summary>A tightly packed corrected linear frame.</summary>
public sealed record Linear16CalibrationResult(
    int Width,
    int Height,
    int StrideBytes,
    CameraPixelFormat PixelFormat,
    ReadOnlyMemory<byte> PixelData,
    int CorrectedDefectCount,
    string AlgorithmVersion);

public sealed class UnrepairableCalibrationDefectException : Exception
{
    public UnrepairableCalibrationDefectException()
    {
    }

    public UnrepairableCalibrationDefectException(string message) : base(message)
    {
    }

    public UnrepairableCalibrationDefectException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Corrects compatible Mono16 or RGGB16 samples from explicit bias, dark, flat, and defect references.</summary>
public static class Linear16ReferenceCalibration
{
    public const string AlgorithmVersion = "linear16-reference-calibration-v1";

    /// <summary>
    /// Subtracts bias and exposure-scaled dark signal, divides by the bias/dark-corrected flat response with
    /// midpoint-away-from-zero integer rounding, clamps to UInt16, then replaces marked defects from same-lane
    /// orthogonal neighbors. Source buffers are borrowed and never modified.
    /// </summary>
    public static Linear16CalibrationResult Correct(
        Linear16Frame light,
        Linear16Frame bias,
        Linear16Frame dark,
        Linear16Frame flat,
        Linear16Frame defectMask,
        Linear16CalibrationParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(light);
        ArgumentNullException.ThrowIfNull(bias);
        ArgumentNullException.ThrowIfNull(dark);
        ArgumentNullException.ThrowIfNull(flat);
        ArgumentNullException.ThrowIfNull(defectMask);
        ArgumentNullException.ThrowIfNull(parameters);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateParameters(parameters);
        ValidateCompatible(light, bias, nameof(bias));
        ValidateCompatible(light, dark, nameof(dark));
        ValidateCompatible(light, flat, nameof(flat));
        ValidateCompatible(light, defectMask, nameof(defectMask));
        var darkExposureTicks = (ulong)parameters.DarkExposure.Ticks;
        var lightScale = new DarkScale((ulong)parameters.LightExposure.Ticks, darkExposureTicks);
        var flatScale = new DarkScale((ulong)parameters.FlatExposure.Ticks, darkExposureTicks);
        var flatNormalization = (uint)parameters.FlatNormalizationAdu;
        var width = light.Width;
        var height = light.Height;
        var rowBytes = checked(width * sizeof(ushort));
        var lightBytes = light.PixelData.Span;
        var biasBytes = bias.PixelData.Span;
        var darkBytes = dark.PixelData.Span;
        var flatBytes = flat.PixelData.Span;
        var maskBytes = defectMask.PixelData.Span;
        var output = new byte[checked(rowBytes * height)];
        var outputBytes = output.AsSpan();
        var defectCount = 0;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lightRow = new SampleRow(lightBytes.Slice(y * light.StrideBytes, rowBytes));
            var biasRow = new SampleRow(biasBytes.Slice(y * bias.StrideBytes, rowBytes));
            var darkRow = new SampleRow(darkBytes.Slice(y * dark.StrideBytes, rowBytes));
            var flatRow = new SampleRow(flatBytes.Slice(y * flat.StrideBytes, rowBytes));
            var maskRow = new SampleRow(maskBytes.Slice(y * defectMask.StrideBytes, rowBytes));
            var outputRow = outputBytes.Slice(y * rowBytes, rowBytes);
            var outputSamples = BitConverter.IsLittleEndian ? MemoryMarshal.Cast<byte, ushort>(outputRow) : default;
            for (var x = 0; x < width; x++)
            {
                if (maskRow[x] != 0)
                {
                    defectCount++;
                    continue;
                }

                var biasValue = biasRow[x];
                var darkSignal = (uint)Math.Max(0, darkRow[x] - biasValue);
                var scaledDark = 0UL;
                var flatDark = 0UL;
                if (darkSignal != 0)
                {
                    scaledDark = lightScale.Apply(darkSignal);
                    flatDark = flatScale.Apply(darkSignal);
                }

                var flatAfterBias = (uint)Math.Max(0, flatRow[x] - biasValue);
                if (flatDark >= flatAfterBias)
                {
                    throw new InvalidDataException("The corrected flat response must be positive at every usable sample.");
                }

                var flatSignal = flatAfterBias - (uint)flatDark;
                var lightAfterBias = (uint)Math.Max(0, lightRow[x] - biasValue);
                var lightSignal = scaledDark >= lightAfterBias ? 0 : lightAfterBias - (uint)scaledDark;
                // Even the maximum rounded numerator, 65535² + 32767, fits in UInt32.
                var corrected = (lightSignal * flatNormalization + (flatSignal >> 1)) / flatSignal;
                WriteSample(outputRow, outputSamples, x, (ushort)Math.Min(corrected, ushort.MaxValue));
            }
        }

        if (defectCount > 0)
        {
            ReplaceDefects(outputBytes, maskBytes, defectMask.StrideBytes, light.PixelFormat, width, height, cancellationToken);
        }
        return new Linear16CalibrationResult(
            width,
            height,
            rowBytes,
            light.PixelFormat,
            output,
            defectCount,
            AlgorithmVersion);
    }

    private static void ReplaceDefects(
        Span<byte> output,
        ReadOnlySpan<byte> mask,
        int maskStride,
        CameraPixelFormat format,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var distance = format == CameraPixelFormat.BayerRggb16 ? 2 : 1;
        ReadOnlySpan<(int X, int Y)> directions = [(distance, 0), (-distance, 0), (0, distance), (0, -distance)];
        var rowBytes = width * sizeof(ushort);
        var outputSamples = BitConverter.IsLittleEndian ? MemoryMarshal.Cast<byte, ushort>(output) : default;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var maskRow = new SampleRow(mask.Slice(y * maskStride, rowBytes));
            var outputRowOffset = y * width;
            for (var x = 0; x < width; x++)
            {
                if (maskRow[x] == 0)
                {
                    continue;
                }
                uint total = 0;
                uint count = 0;
                foreach (var direction in directions)
                {
                    var neighborX = x + direction.X;
                    var neighborY = y + direction.Y;
                    if ((uint)neighborX >= (uint)width || (uint)neighborY >= (uint)height)
                    {
                        continue;
                    }

                    var neighborMask = direction.Y == 0
                        ? maskRow
                        : new SampleRow(mask.Slice(neighborY * maskStride, rowBytes));
                    if (neighborMask[neighborX] != 0)
                    {
                        continue;
                    }

                    total += ReadSample(output, outputSamples, neighborY * width + neighborX);
                    count++;
                }
                if (count == 0)
                {
                    throw new UnrepairableCalibrationDefectException(
                        "A marked defect has no compatible replacement neighbors.");
                }
                var replacement = (ushort)((total + count / 2) / count);
                WriteSample(output, outputSamples, outputRowOffset + x, replacement);
            }
        }
    }

    private static void ValidateParameters(Linear16CalibrationParameters parameters)
    {
        if (parameters.LightExposure <= TimeSpan.Zero || parameters.DarkExposure <= TimeSpan.Zero ||
            parameters.FlatExposure <= TimeSpan.Zero || parameters.FlatNormalizationAdu == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters));
        }
    }

    private static void ValidateCompatible(Linear16Frame expected, Linear16Frame candidate, string parameterName)
    {
        ValidateFrame(expected, nameof(expected));
        ValidateFrame(candidate, parameterName);
        if (candidate.Width != expected.Width || candidate.Height != expected.Height ||
            candidate.PixelFormat != expected.PixelFormat)
        {
            throw new ArgumentException("Calibration references must match the light dimensions and pixel format.", parameterName);
        }
    }

    private static void ValidateFrame(Linear16Frame frame, string parameterName)
    {
        if (frame.PixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16))
        {
            throw new ArgumentException("Reference calibration supports only Mono16 and BayerRggb16 frames.", parameterName);
        }
        var layout = new ImageLayout(frame.Width, frame.Height, frame.PixelFormat, frame.StrideBytes);
        try
        {
            layout.Validate();
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException("Calibration frame layout is invalid.", parameterName, exception);
        }
        if (frame.PixelData.Length < layout.RequiredByteLength)
        {
            throw new ArgumentException("Calibration frame buffer is shorter than its declared layout.", parameterName);
        }
    }

    private readonly ref struct SampleRow
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private readonly ReadOnlySpan<ushort> _samples;

        public SampleRow(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes;
            _samples = BitConverter.IsLittleEndian ? MemoryMarshal.Cast<byte, ushort>(bytes) : default;
        }

        public ushort this[int index] => ReadSample(_bytes, _samples, index);
    }

    private static ushort ReadSample(ReadOnlySpan<byte> bytes, ReadOnlySpan<ushort> samples, int index)
        => BitConverter.IsLittleEndian
            ? samples[index]
            : BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(index * sizeof(ushort)));

    private static void WriteSample(Span<byte> bytes, Span<ushort> samples, int index, ushort value)
    {
        if (BitConverter.IsLittleEndian)
        {
            samples[index] = value;
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.Slice(index * sizeof(ushort)), value);
        }
    }

    private readonly struct DarkScale
    {
        private readonly ulong _numerator;
        private readonly ulong _denominator;
        private readonly ulong _roundingOffset;
        private readonly bool _isIntegral;
        private readonly bool _fitsUInt32;
        private readonly bool _fitsUInt64;

        public DarkScale(ulong numerator, ulong denominator)
        {
            // Reduction preserves the exact ratio, including ties, and lets ordinary exposure ratios use UInt32.
            var divisor = GreatestCommonDivisor(numerator, denominator);
            _numerator = numerator / divisor;
            _denominator = denominator / divisor;
            _roundingOffset = _denominator >> 1;
            _fitsUInt32 = _denominator <= uint.MaxValue &&
                _numerator <= (uint.MaxValue - _roundingOffset) / ushort.MaxValue;
            _fitsUInt64 = _numerator <= (ulong.MaxValue - _roundingOffset) / ushort.MaxValue;
            _isIntegral = _denominator == 1 && _fitsUInt64;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong Apply(uint value)
        {
            if (_isIntegral)
            {
                // Equal exposures reduce to 1/1.
                return value * _numerator;
            }
            if (_fitsUInt32)
            {
                return (value * (uint)_numerator + (uint)_roundingOffset) / (uint)_denominator;
            }
            if (_fitsUInt64)
            {
                return (value * _numerator + _roundingOffset) / _denominator;
            }

            return ApplyWide(value);
        }

        private ulong ApplyWide(uint value)
        {
            var quotient = ((UInt128)value * _numerator + _roundingOffset) / _denominator;
            return quotient > ulong.MaxValue ? ulong.MaxValue : (ulong)quotient;
        }

        private static ulong GreatestCommonDivisor(ulong first, ulong second)
        {
            while (second != 0)
            {
                (first, second) = (second, first % second);
            }
            return first;
        }
    }
}
