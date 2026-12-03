using System.Buffers;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.Imaging;

/// <summary>Bounded, host-neutral detection of isolated stellar centroids from linear monochrome or reconstructed luminance.</summary>
/// <remarks>
/// Raw CFA mosaics must first pass through <see cref="LinearBayerReconstruction"/>. Display-stretched or gamma-encoded
/// samples are not supported. A true mask entry denotes a valid sample. The entire 9-by-9 measurement aperture must
/// be valid; a six-pixel image border is excluded. Sources within the isolation radius are all rejected, not deblended.
/// Width and shape thresholds must be selected for the declared optical PSF, exposure, and reconstruction.
/// No caller buffers are retained or modified. Callers must not modify input buffers during a call.
/// </remarks>
public static class StellarDetector
{
    public const string AlgorithmVersion = "linear-stellar-moments-v1";
    public const int MaximumSupportedPixels = 16_000_000;
    public const int MaximumSupportedCandidates = 4096;
    private const int ScanBlockSize = 1024;

    /// <exception cref="ArgumentException">The layout, thresholds, samples, or representable dynamic range are invalid.</exception>
    /// <exception cref="InvalidOperationException">The candidate budget is exceeded; no partial successful result is returned.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static StellarDetectionResult Detect(
        ReadOnlySpan<double> pixels,
        ReadOnlySpan<bool> validMask,
        int width,
        int height,
        StellarDetectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        ValidateOptions(options);
        LinearStellarInput.Validate(pixels, validMask, width, height, 13, options.MaximumPixelCount, cancellationToken);

        var validCount = 0;
        for (var start = 0; start < validMask.Length; start += ScanBlockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = validMask.Slice(start, Math.Min(ScanBlockSize, validMask.Length - start));
            validCount += block.Length - block.Count(false);
        }
        if (validCount == 0)
        {
            return new([], 0, 0, 0);
        }

        double background, medianAbsoluteDeviation;
        var rented = ArrayPool<double>.Shared.Rent(validCount);
        try
        {
            var samples = rented.AsSpan(0, validCount);
            var hasNegativeZero = CopyValidSamples(pixels, validMask, samples, cancellationToken);
            if (hasNegativeZero && HasMixedZeroMedian(samples, cancellationToken))
            {
                // Array.Sort compares the zero signs as equal but can permute them. Only this
                // observable tie needs its O(N log N) ordering on the original valid samples.
                cancellationToken.ThrowIfCancellationRequested();
                samples.Sort();
                cancellationToken.ThrowIfCancellationRequested();
                background = samples[samples.Length / 2];
                medianAbsoluteDeviation = SortedMedianAbsoluteDeviation(samples, background, cancellationToken);
            }
            else
            {
                background = Median(samples, cancellationToken);
                for (var index = 0; index < samples.Length; index++)
                {
                    if ((index & (ScanBlockSize - 1)) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    samples[index] = Math.Abs(samples[index] - background);
                    EnsureFinite(samples[index]);
                }
                medianAbsoluteDeviation = Median(samples, cancellationToken);
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented, clearArray: false);
        }
        var noiseSigma = 1.4826 * medianAbsoluteDeviation;
        var threshold = Math.Max(options.MinimumPeakAboveBackground, options.NoiseThresholdMultiplier * noiseSigma);
        EnsureFinite(noiseSigma);
        EnsureFinite(threshold);

        var candidates = new List<StellarDetection>();
        var candidateCount = 0;
        for (var y = 6; y < height - 6; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 6; x < width - 6; x++)
            {
                if ((x & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                var index = y * width + x;
                if (!validMask[index] || pixels[index] - background < threshold ||
                    !IsPeak(pixels, width, x, y) || !HasValidAperture(validMask, width, x, y))
                {
                    continue;
                }
                if (++candidateCount > options.MaximumCandidateCount)
                {
                    throw new InvalidOperationException("The stellar detection candidate budget was exceeded.");
                }
                var detection = Measure(pixels, width, x, y, background, noiseSigma);
                if (detection.PsfMinorSigma < options.MinimumMinorSigma ||
                    detection.PsfMajorSigma > options.MaximumMajorSigma ||
                    detection.PsfMajorSigma / detection.PsfMinorSigma > Math.Sqrt(options.MaximumVarianceRatio))
                {
                    continue;
                }
                candidates.Add(detection);
            }
        }

        var accepted = new List<StellarDetection>();
        var radiusSquared = options.IsolationRadiusPixels * options.IsolationRadiusPixels;
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Flux))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isolated = true;
            foreach (var other in candidates)
            {
                if (ReferenceEquals(candidate, other))
                {
                    continue;
                }
                var dx = candidate.Pixel.X - other.Pixel.X;
                var dy = candidate.Pixel.Y - other.Pixel.Y;
                if (dx * dx + dy * dy <= radiusSquared)
                {
                    isolated = false;
                    break;
                }
            }
            if (isolated)
            {
                accepted.Add(candidate with { Index = accepted.Count });
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(accepted, background, noiseSigma, candidateCount);
    }

    private static bool IsPeak(ReadOnlySpan<double> pixels, int width, int x, int y)
    {
        var peak = pixels[y * width + x];
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                if ((dx != 0 || dy != 0) && pixels[(y + dy) * width + x + dx] >= peak)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool HasValidAperture(ReadOnlySpan<bool> validMask, int width, int x, int y)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                if (!validMask[(y + dy) * width + x + dx])
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static StellarDetection Measure(ReadOnlySpan<double> pixels, int width, int x, int y, double background, double noiseSigma)
    {
        // Local coordinates avoid precision loss from multiplying moments by the absolute detector position.
        double sum = 0, sx = 0, sy = 0;
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var weight = Math.Max(0, pixels[(y + dy) * width + x + dx] - background);
                sum += weight;
                sx += weight * dx;
                sy += weight * dy;
            }
        }
        EnsureFinite(sum);
        EnsureFinite(sx);
        EnsureFinite(sy);
        var cx = sx / sum;
        var cy = sy / sum;
        double mxx = 0, myy = 0, mxy = 0;
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var weight = Math.Max(0, pixels[(y + dy) * width + x + dx] - background) / sum;
                var rx = dx - cx;
                var ry = dy - cy;
                mxx += weight * rx * rx;
                myy += weight * ry * ry;
                mxy += weight * rx * ry;
            }
        }
        var trace = mxx + myy;
        var discriminant = Math.Sqrt((mxx - myy) * (mxx - myy) + 4 * mxy * mxy);
        var majorSigma = Math.Sqrt(Math.Max(0, (trace + discriminant) / 2));
        var minorSigma = Math.Sqrt(Math.Max(0, (trace - discriminant) / 2));
        EnsureFinite(cx);
        EnsureFinite(cy);
        EnsureFinite(majorSigma);
        EnsureFinite(minorSigma);
        return new(0, new PixelPoint(x + 0.5 + cx, y + 0.5 + cy), sum, pixels[y * width + x],
            majorSigma, minorSigma, background, noiseSigma);
    }

    private static bool CopyValidSamples(ReadOnlySpan<double> pixels, ReadOnlySpan<bool> validMask,
        Span<double> samples, CancellationToken cancellationToken)
    {
        var written = 0;
        var hasNegativeZero = false;
        for (var start = 0; start < pixels.Length; start += ScanBlockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = written;
            var block = pixels.Slice(start, Math.Min(ScanBlockSize, pixels.Length - start));
            if (samples.Length == pixels.Length)
            {
                block.CopyTo(samples[start..]);
                written += block.Length;
            }
            else
            {
                for (var i = 0; i < block.Length; i++)
                {
                    if (validMask[start + i])
                    {
                        samples[written++] = block[i];
                    }
                }
            }
            // Test the bits while this block is hot. Ordinary luminance frames can skip the zero-rank count.
            hasNegativeZero = hasNegativeZero || MemoryMarshal.Cast<double, long>(samples[first..written]).Contains(long.MinValue);
        }
        return hasNegativeZero;
    }

    private static double Median(Span<double> samples, CancellationToken cancellationToken) =>
        SelectNth(samples, samples.Length / 2, 4 * samples.Length, cancellationToken);

    private static bool HasMixedZeroMedian(ReadOnlySpan<double> samples, CancellationToken cancellationToken)
    {
        // The copy found a negative zero. Resolve its rank before selection can disturb v1's input order.
        var rank = samples.Length / 2;
        int below = 0, above = 0;
        var hasPositiveZero = false;
        for (var start = 0; start < samples.Length; start += ScanBlockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var value in samples.Slice(start, Math.Min(ScanBlockSize, samples.Length - start)))
            {
                below += value < 0 ? 1 : 0;
                above += value > 0 ? 1 : 0;
                hasPositiveZero |= BitConverter.DoubleToInt64Bits(value) == 0;
            }
            if (below > rank || above >= samples.Length - rank)
            {
                return false;
            }
        }
        return hasPositiveZero;
    }

    private static double SortedMedianAbsoluteDeviation(ReadOnlySpan<double> samples, double background,
        CancellationToken cancellationToken)
    {
        int left = 0, right = samples.Length - 1;
        var leftDeviation = Math.Abs(samples[left] - background);
        var rightDeviation = Math.Abs(samples[right] - background);
        EnsureFinite(leftDeviation);
        EnsureFinite(rightDeviation);

        // The largest deviation in a sorted interval is at one of its ends. Discard
        // the (N - 1) / 2 largest deviations to leave the upper median at an end.
        for (var discarded = 0; discarded < (samples.Length - 1) / 2; discarded++)
        {
            if ((discarded & (ScanBlockSize - 1)) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (leftDeviation > rightDeviation)
            {
                leftDeviation = Math.Abs(samples[++left] - background);
            }
            else
            {
                rightDeviation = Math.Abs(samples[--right] - background);
            }
        }
        return Math.Max(leftDeviation, rightDeviation);
    }

    private static double SelectNth(Span<double> samples, int rank, int workBudget, CancellationToken cancellationToken)
    {
        // Charge the full partition length. A depth limit alone can spend O(N log N)
        // on skewed partitions before switching to a guaranteed-linear pivot.
        while (samples.Length > 16)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pivot = samples.Length <= workBudget
                ? SamplePivot(samples)
                : MedianOfMedians(samples, cancellationToken);
            workBudget = Math.Max(0, workBudget - samples.Length);

            // [0, less) < pivot; [less, scan) == pivot; [greater, end) > pivot.
            int less = 0, scan = 0, greater = samples.Length;
            while (scan < greater)
            {
                if (((greater - scan) & (ScanBlockSize - 1)) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                var value = samples[scan];
                if (value < pivot)
                {
                    samples[scan++] = samples[less];
                    samples[less++] = value;
                }
                else if (value > pivot)
                {
                    samples[scan] = samples[--greater];
                    samples[greater] = value;
                }
                else
                {
                    scan++;
                }
            }
            if (rank < less)
            {
                samples = samples[..less];
            }
            else if (rank >= greater)
            {
                samples = samples[greater..];
                rank -= greater;
            }
            else
            {
                return pivot;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        samples.Sort();
        return samples[rank];
    }

    private static double SamplePivot(ReadOnlySpan<double> samples)
    {
        var middle = samples.Length / 2;
        if (samples.Length < 64)
        {
            return MedianOfThree(samples[0], samples[middle], samples[^1]);
        }

        // Tukey's ninther samples three points in each third, spanning both ends of a gradient.
        var last = samples.Length - 1;
        var step = samples.Length / 9;
        return MedianOfThree(
            MedianOfThree(samples[0], samples[step], samples[2 * step]),
            MedianOfThree(samples[middle - step], samples[middle], samples[middle + step]),
            MedianOfThree(samples[last - 2 * step], samples[last - step], samples[last]));
    }

    private static double MedianOfThree(double a, double b, double c)
    {
        if (a > b)
        {
            (a, b) = (b, a);
        }
        return c < a ? a : Math.Min(b, c);
    }

    private static double MedianOfMedians(Span<double> samples, CancellationToken cancellationToken)
    {
        // Each complete group contributes at least three elements on its median's side.
        // Selecting the pivot from the compacted medians discards at least 3N/10 - O(1).
        var groups = samples.Length / 5;
        for (var i = 0; i < groups; i++)
        {
            if ((i & (ScanBlockSize - 1)) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            var group = samples.Slice(5 * i, 5);
            group.Sort();
            (samples[i], group[2]) = (group[2], samples[i]);
        }
        return SelectNth(samples[..groups], groups / 2, 0, cancellationToken);
    }

    private static void EnsureFinite(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException("The input dynamic range cannot be represented by finite stellar measurements.");
        }
    }

    private static void ValidateOptions(StellarDetectionOptions options)
    {
        if (!double.IsFinite(options.MinimumPeakAboveBackground) || options.MinimumPeakAboveBackground <= 0 ||
            !double.IsFinite(options.NoiseThresholdMultiplier) || options.NoiseThresholdMultiplier < 0 ||
            !double.IsFinite(options.MinimumMinorSigma) || options.MinimumMinorSigma <= 0 ||
            !double.IsFinite(options.MaximumMajorSigma) || options.MaximumMajorSigma < options.MinimumMinorSigma ||
            !double.IsFinite(options.MaximumVarianceRatio) || options.MaximumVarianceRatio < 1 ||
            !double.IsFinite(options.IsolationRadiusPixels) || options.IsolationRadiusPixels < 0 ||
            options.IsolationRadiusPixels > MaximumSupportedPixels ||
            options.MaximumPixelCount is < 169 or > MaximumSupportedPixels ||
            options.MaximumCandidateCount is < 1 or > MaximumSupportedCandidates)
        {
            throw new ArgumentException("Stellar detection thresholds or resource limits are invalid.", nameof(options));
        }
    }
}
