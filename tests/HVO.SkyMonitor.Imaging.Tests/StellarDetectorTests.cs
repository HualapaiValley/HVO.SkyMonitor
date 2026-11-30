using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class StellarDetectorTests
{
    [TestMethod]
    public void RectangularGaussian_ReturnsPixelEdgeCentroidAndMeasuredMoments()
    {
        const int width = 77, height = 43;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 54.23, 19.71, 1.1, 0.9, 1000);
        var original = pixels.ToArray();
        var result = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height);

        Assert.HasCount(1, result.Detections);
        var star = result.Detections[0];
        Assert.AreEqual(0, star.Index);
        Assert.AreEqual(54.23, star.Pixel.X, 0.001);
        Assert.AreEqual(19.71, star.Pixel.Y, 0.001);
        Assert.AreEqual(1.1, star.PsfMajorSigma, 0.002);
        Assert.AreEqual(0.9, star.PsfMinorSigma, 0.002);
        Assert.AreEqual(1000 * 2 * Math.PI * 1.1 * 0.9, star.Flux, 1);
        Assert.AreEqual(pixels[19 * width + 54], star.Peak);
        Assert.AreEqual(100, star.Background, 1e-12);
        Assert.AreEqual(0, star.NoiseSigma, 1e-12);
        Assert.IsNull(star.CentroidCovariance);
        Assert.AreEqual(StellarDetector.AlgorithmVersion, result.AlgorithmVersion);
        CollectionAssert.AreEqual(original, pixels);
    }

    [TestMethod]
    public void IndependentDiscreteKernel_HasExactCentroidFluxAndMomentWidths()
    {
        const int width = 35, height = 29;
        var pixels = Field(width, height);
        pixels[14 * width + 17] += 400;
        pixels[14 * width + 16] += 100;
        pixels[14 * width + 18] += 100;
        pixels[13 * width + 17] += 100;
        pixels[15 * width + 17] += 100;
        var star = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections.Single();

        Assert.AreEqual(17.5, star.Pixel.X, 1e-12);
        Assert.AreEqual(14.5, star.Pixel.Y, 1e-12);
        Assert.AreEqual(800, star.Flux, 1e-12);
        Assert.AreEqual(0.5, star.PsfMajorSigma, 1e-12);
        Assert.AreEqual(0.5, star.PsfMinorSigma, 1e-12);
    }

    [TestMethod]
    public void ConstantEmptyMaskAndAffineFields_ProduceNoDetections()
    {
        const int width = 47, height = 29;
        var pixels = Field(width, height);
        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections);
        Assert.IsEmpty(StellarDetector.Detect(pixels, new bool[pixels.Length], width, height).Detections);
        for (var index = 0; index < pixels.Length; index++)
        {
            pixels[index] += index % width * 20 + index / width * 3;
        }
        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections);
    }

    [TestMethod]
    public void HotPixelAndPlateau_AreRejected()
    {
        const int width = 55, height = 31;
        var pixels = Field(width, height);
        pixels[15 * width + 12] = 10_000;
        pixels[15 * width + 37] = 2000;
        pixels[15 * width + 38] = 2000;
        var result = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height);

        Assert.IsEmpty(result.Detections);
        Assert.AreEqual(1, result.CandidateCount, "The strict-peak hot pixel is measured and rejected; the plateau is not a peak.");
    }

    [TestMethod]
    public void NearbyBlend_RejectsBothRatherThanChoosingBrighterSource()
    {
        const int width = 55, height = 35;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 22.5, 17.5, 0.7, 0.7, 1000);
        AddGaussian(pixels, width, 30.5, 17.5, 0.7, 0.7, 700);

        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections);
        Assert.HasCount(2, StellarDetector.Detect(pixels, Valid(pixels.Length), width, height,
            new(IsolationRadiusPixels: 5)).Detections);
    }

    [TestMethod]
    public void CompleteApertureMaskAndBorderExclusion_AreEnforced()
    {
        const int width = 53, height = 33;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 25.5, 16.5, 1, 1, 1000);
        AddGaussian(pixels, width, 3.5, 16.5, 1, 1, 1000);
        var mask = Valid(pixels.Length);
        mask[20 * width + 29] = false;

        Assert.IsEmpty(StellarDetector.Detect(pixels, mask, width, height).Detections);
    }

    [TestMethod]
    public void ExplicitColorWidthOption_AcceptsWiderPsfAndRejectsLongTrail()
    {
        const int width = 81, height = 43;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 22.5, 21.5, 1.8, 1.4, 1000);
        AddGaussian(pixels, width, 57.5, 21.5, 3.0, 0.7, 1000);

        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections);
        var color = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height, new(MaximumMajorSigma: 2.1));
        Assert.HasCount(1, color.Detections);
        Assert.AreEqual(22.5, color.Detections[0].Pixel.X, 1e-8);
    }

    [TestMethod]
    public void PeakThresholdAndNoiseMultiplier_AreConfigurable()
    {
        const int width = 39, height = 31;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 19.5, 15.5, 1, 1, 30);
        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height).Detections);
        Assert.HasCount(1, StellarDetector.Detect(pixels, Valid(pixels.Length), width, height,
            new(MinimumPeakAboveBackground: 20)).Detections);

        for (var index = 0; index < pixels.Length; index++)
        {
            pixels[index] = index % 2 == 0 ? 90 : 110;
        }
        AddGaussian(pixels, width, 19.5, 15.5, 1, 1, 200);
        var ordinary = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height);
        Assert.IsTrue(ordinary.NoiseSigma is > 10 and < 30);
        Assert.HasCount(1, ordinary.Detections);
        Assert.IsEmpty(StellarDetector.Detect(pixels, Valid(pixels.Length), width, height,
            new(NoiseThresholdMultiplier: 20)).Detections);
    }

    [TestMethod]
    public void MedianAndMad_MatchIndependentThreeLevelDistribution()
    {
        var pixels = Enumerable.Range(0, 169).Select(index => 90.0 + index % 3 * 10).ToArray();
        var result = StellarDetector.Detect(pixels, Valid(pixels.Length), 13, 13);

        Assert.AreEqual(100, result.Background, 1e-12);
        Assert.AreEqual(14.826, result.NoiseSigma, 1e-12);
        Assert.IsEmpty(result.Detections);
    }

    [TestMethod]
    [DataRow("constant")]
    [DataRow("single outlier")]
    [DataRow("ascending")]
    [DataRow("descending")]
    [DataRow("organ pipe")]
    [DataRow("sawtooth")]
    [DataRow("bimodal")]
    [DataRow("quantized sensor")]
    [DataRow("mixed exponents")]
    [DataRow("negative zeros")]
    [DataRow("mixed signed zeros")]
    [DataRow("zero ties below the median")]
    [DataRow("zero ties above the median")]
    public void BackgroundAndMad_MatchSortedUpperMediansBitForBit(string distribution)
    {
        // Cover small partitions, odd/even ranks, and large duplicate runs on a sparse mask.
        foreach (var count in new[] { 1, 2, 15, 16, 17, 32, 32767, 32768 })
        {
            const int width = 63;
            var height = Math.Max(13, (count * 2 + width - 1) / width);
            var pixels = Field(width, height);
            var mask = new bool[pixels.Length];
            var reference = new double[count];
            for (var i = 0; i < count; i++)
            {
                reference[i] = distribution switch
                {
                    "constant" => -17.5,
                    "single outlier" => i == count / 2 ? 65535 : 17,
                    "ascending" => i - count / 2,
                    "descending" => count / 2 - i,
                    "organ pipe" => Math.Min(i, count - 1 - i),
                    "sawtooth" => i % 193 - 96,
                    "bimodal" => i < count / 2 ? -32768 : 32767,
                    "quantized sensor" => (i * 7919 % 31) switch { 0 => 0, 1 => 65535, var bin => 512 + bin / 4 },
                    "mixed exponents" => Math.ScaleB((i % 2 == 0 ? 1d : -1d) * (i + 1), i % 200 - 100),
                    "negative zeros" => -0.0,
                    "mixed signed zeros" => (i % 7) switch { 0 => -3, 1 => 7, 2 or 3 => -0.0, _ => +0.0 },
                    "zero ties below the median" => i >= count / 2 ? 7 : (i % 2 == 0 ? -0.0 : +0.0),
                    "zero ties above the median" => i <= count / 2 ? -7 : (i % 2 == 0 ? -0.0 : +0.0),
                    _ => throw new ArgumentOutOfRangeException(nameof(distribution))
                };
                mask[2 * i] = true;
                pixels[2 * i] = reference[i];
            }
            var original = pixels.ToArray();
            var originalMask = mask.ToArray();
            var (background, noise) = SortedStatistics(reference);

            var result = StellarDetector.Detect(pixels, mask, width, height,
                new(MinimumPeakAboveBackground: double.MaxValue, NoiseThresholdMultiplier: 0));

            Assert.AreEqual(BitConverter.DoubleToInt64Bits(background), BitConverter.DoubleToInt64Bits(result.Background), $"Background, {count} valid");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(noise), BitConverter.DoubleToInt64Bits(result.NoiseSigma), $"MAD, {count} valid");
            Assert.IsEmpty(result.Detections);
            Assert.IsTrue(MemoryMarshal.AsBytes(original.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(pixels.AsSpan())));
            CollectionAssert.AreEqual(originalMask, mask);
        }
    }

    [TestMethod]
    public void MixedZeroTies_RetainTheSignSelectedByTheRuntimeSort()
    {
        const int width = 13, height = 13, count = 32;
        var pixels = new double[width * height];
        var mask = new bool[pixels.Length];
        Array.Fill(mask, true, 0, count);
        using var source = new CancellationTokenSource();
        for (var negative = 0; negative < count; negative++)
        {
            Array.Clear(pixels);
            pixels[negative] = -0.0;
            var reference = pixels[..count];
            Array.Sort(reference);
            var expected = BitConverter.DoubleToInt64Bits(reference[count / 2]);
            foreach (var token in new[] { CancellationToken.None, source.Token })
            {
                var result = StellarDetector.Detect(pixels, mask, width, height, cancellationToken: token);
                Assert.AreEqual(expected, BitConverter.DoubleToInt64Bits(result.Background));
                Assert.AreEqual(0L, BitConverter.DoubleToInt64Bits(result.NoiseSigma));
            }
        }
    }

    [TestMethod]
    [DataRow(0, 2, 0)]
    [DataRow(0, 4, 3)]
    [DataRow(4, 4, 0)]
    [DataRow(4, 5, 0)]
    [DataRow(2, 3, 3)]
    [DataRow(4, 2, 3)]
    [DataRow(32765, 5, 32767)]
    [DataRow(32768, 4, 32764)]
    public void MixedZeroMad_MatchesSortedDeviationsWithAsymmetricTails(int negatives, int zeros, int positives)
    {
        var count = negatives + zeros + positives;
        var samples = new double[count];
        for (var i = 0; i < negatives; i++)
        {
            samples[i] = i == 0 ? -double.MaxValue : -3.0 * i;
        }
        for (var i = 0; i < zeros; i++)
        {
            samples[negatives + i] = i % 2 == 0 ? -0.0 : +0.0;
        }
        for (var i = 0; i < positives; i++)
        {
            samples[negatives + zeros + i] = i == 0 ? double.MaxValue : i * 0.5;
        }
        const int width = 64;
        var height = Math.Max(13, (2 * count + width - 1) / width);
        var pixels = new double[width * height];
        var mask = new bool[pixels.Length];
        for (var i = 0; i < count; i++)
        {
            pixels[2 * i] = samples[i];
            mask[2 * i] = true;
        }
        var (background, noise) = SortedStatistics(samples);
        Assert.AreEqual(0d, background);
        using var source = new CancellationTokenSource();
        foreach (var token in new[] { CancellationToken.None, source.Token })
        {
            var result = StellarDetector.Detect(pixels, mask, width, height, cancellationToken: token);
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(background), BitConverter.DoubleToInt64Bits(result.Background));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(noise), BitConverter.DoubleToInt64Bits(result.NoiseSigma));
        }
    }

    [TestMethod]
    [DataRow(1.0, 0.0)] // Scaling the MAD overflows.
    [DataRow(0.5, 2.0)] // Sigma is finite but the threshold overflows.
    public void MixedZeroMad_RejectsOverflowingNoiseOrThreshold(double magnitude, double multiplier)
    {
        var tail = magnitude * double.MaxValue;
        var pixels = new double[169];
        double[] samples = [-tail, -0.0, tail, +0.0, tail];
        samples.CopyTo(pixels, 0);
        var mask = new bool[pixels.Length];
        Array.Fill(mask, true, 0, samples.Length);
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(pixels, mask, 13, 13,
            new(NoiseThresholdMultiplier: multiplier)));
    }

    [TestMethod]
    public void WarmDetection_ReusesFrameScratch()
    {
        const int width = 256;
        var pixels = Field(width, width);
        var mask = Valid(pixels.Length);
        var options = new StellarDetectionOptions();
        _ = StellarDetector.Detect(pixels, mask, width, width, options);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 4; i++)
        {
            _ = StellarDetector.Detect(pixels, mask, width, width, options);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Allow small result objects. One fresh double frame would already cost 512 KiB.
        Assert.IsLessThan(4 * 4096L, allocated);
    }

    [TestMethod]
    public void QuantizedStarField_MatchesSortingDetectorMeasurementsAndThreshold()
    {
        const int width = 257, height = 131;
        var pixels = Enumerable.Range(0, width * height).Select(i => (double)(292 + (i * 37 + i / width * 13) % 17)).ToArray();
        var mask = Valid(pixels.Length);
        int[] horizontal = [1, 4, 6, 4, 1], vertical = [1, 3, 5, 3, 1];
        foreach (var (x, y, scale) in new[] { (37, 28, 19), (144, 79, 27), (210, 50, 17) })
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    pixels[(y + dy) * width + x + dx] += scale * horizontal[dx + 2] * vertical[dy + 2];
                }
            }
        }
        mask[52 * width + 212] = false;
        // These isolated hot pixels bracket the noise threshold of 59.304 above background.
        pixels[90 * width + 42] = 359;
        pixels[90 * width + 83] = 360;
        var result = StellarDetector.Detect(pixels, mask, width, height,
            new(MinimumPeakAboveBackground: 3, NoiseThresholdMultiplier: 10));

        // Frozen with the v1 Array.Sort detector. The integer fixture is independent of libm.
        Assert.AreEqual("linear-stellar-moments-v1", result.AlgorithmVersion);
        Assert.AreEqual(300d, result.Background);
        Assert.AreEqual(0x4017B8BAC710CB29L, BitConverter.DoubleToInt64Bits(result.NoiseSigma));
        Assert.AreEqual(3, result.CandidateCount);
        Assert.HasCount(2, result.Detections);
        AssertStar(0, 0x4062100B6955461E, 0x4053DF5A88AB874A, 5743, 1114, 0x3FF202F36047A050, 0x3FF1420DCB2FB981);
        AssertStar(1, 0x4042BE75C9516501, 0x403C7FAF8C59C105, 4073, 876, 0x3FF29109ECC2FC3D, 0x3FF19D8444708DB2);

        void AssertStar(int index, long x, long y, double flux, double peak, long major, long minor)
        {
            var expected = new StellarDetection(index, new(BitConverter.Int64BitsToDouble(x), BitConverter.Int64BitsToDouble(y)),
                flux, peak, BitConverter.Int64BitsToDouble(major), BitConverter.Int64BitsToDouble(minor), result.Background, result.NoiseSigma);
            Assert.AreEqual(expected, result.Detections[index]);
        }
    }

    [TestMethod]
    public void FluxOrderingAndIndices_AreStableAndCollectionIsReadOnly()
    {
        const int width = 85, height = 31;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 15.5, 15.5, 1, 1, 500);
        AddGaussian(pixels, width, 42.5, 15.5, 1, 1, 1000);
        AddGaussian(pixels, width, 69.5, 15.5, 1, 1, 750);
        var result = StellarDetector.Detect(pixels, Valid(pixels.Length), width, height);

        int[] expectedIndices = [0, 1, 2];
        double[] expectedPositions = [42.5, 69.5, 15.5];
        CollectionAssert.AreEqual(expectedIndices, result.Detections.Select(star => star.Index).ToArray());
        CollectionAssert.AreEqual(expectedPositions, result.Detections.Select(star => star.Pixel.X).ToArray());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<StellarDetection>)result.Detections).Clear());
    }

    [TestMethod]
    public void CandidateBudget_FailsExplicitlyWithoutPartialDetections()
    {
        const int width = 55, height = 31;
        var pixels = Field(width, height);
        AddGaussian(pixels, width, 15.5, 15.5, 1, 1, 1000);
        AddGaussian(pixels, width, 39.5, 15.5, 1, 1, 1000);

        Assert.ThrowsExactly<InvalidOperationException>(() => StellarDetector.Detect(pixels, Valid(pixels.Length),
            width, height, new(MaximumCandidateCount: 1)));
    }

    [TestMethod]
    public void RejectsNonfiniteSamplesIncludingMaskedPixelsAndOverflowingDynamicRange()
    {
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var pixels = Field(19, 17);
            pixels[0] = value;
            Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(pixels, new bool[pixels.Length], 19, 17));
        }
        var extremes = Enumerable.Repeat(double.MaxValue, 19 * 17).ToArray();
        extremes[0] = -double.MaxValue;
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(extremes, Valid(extremes.Length), 19, 17));
    }

    [TestMethod]
    public void RejectsInvalidLayoutsAndResourceLimits()
    {
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect([], [], int.MaxValue, int.MaxValue));
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(new double[156], new bool[156], 12, 13));
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(new double[169], new bool[168], 13, 13));
        Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(new double[195], new bool[195], 13, 15, new(MaximumPixelCount: 169)));
        StellarDetectionOptions[] invalid = [
            new(MinimumPeakAboveBackground: 0), new(MinimumPeakAboveBackground: double.NaN),
            new(NoiseThresholdMultiplier: -1), new(NoiseThresholdMultiplier: double.PositiveInfinity),
            new(MinimumMinorSigma: 0), new(MaximumMajorSigma: 0.1), new(MaximumMajorSigma: double.NaN),
            new(MaximumVarianceRatio: 0.9), new(IsolationRadiusPixels: -1), new(IsolationRadiusPixels: double.PositiveInfinity),
            new(MaximumPixelCount: StellarDetector.MaximumSupportedPixels + 1),
            new(MaximumCandidateCount: 0), new(MaximumCandidateCount: StellarDetector.MaximumSupportedCandidates + 1)
        ];
        foreach (var options in invalid)
        {
            Assert.ThrowsExactly<ArgumentException>(() => StellarDetector.Detect(new double[169], new bool[169], 13, 13, options));
        }
    }

    [TestMethod]
    public void Cancellation_IsHonoredBeforeDetection()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => StellarDetector.Detect(new double[169], new bool[169], 13, 13,
            cancellationToken: cancellation.Token));
    }

    [TestMethod]
    public void Cancellation_AfterValidationPropagatesTheTokenAndReturnsScratch()
    {
        const int width = 256;
        var pixels = Field(width, width);
        var mask = Valid(pixels.Length);
        using var cancellation = new CancellationTokenSource();
        using var listener = new CancelOnScratchRent(pixels.Length, cancellation);
        var error = Assert.ThrowsExactly<OperationCanceledException>(() =>
            StellarDetector.Detect(pixels, mask, width, width, cancellationToken: cancellation.Token));
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
        Assert.IsTrue(listener.ScratchReturned);
    }

    // Pool events are synchronous. Cancel on the detector thread after validation and before
    // it fills the rented scratch, then observe the same buffer being returned during unwinding.
    private sealed class CancelOnScratchRent(int length, CancellationTokenSource source) : EventListener
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private int? _rentedId;
        public bool ScratchReturned { get; private set; }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (Environment.CurrentManagedThreadId != _threadId ||
                eventData.Payload is not [int id, int size, ..] || size != length)
            {
                return;
            }
            if (eventData.EventName == "BufferRented" && _rentedId is null)
            {
                _rentedId = id;
                source.Cancel();
            }
            else if (eventData.EventName == "BufferReturned" && id == _rentedId)
            {
                ScratchReturned = true;
            }
        }
    }

    private static (double Background, double NoiseSigma) SortedStatistics(double[] samples)
    {
        Array.Sort(samples);
        var background = samples[samples.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Abs(samples[i] - background);
        }
        Array.Sort(samples);
        return (background, 1.4826 * samples[samples.Length / 2]);
    }

    private static double[] Field(int width, int height) => Enumerable.Repeat(100.0, width * height).ToArray();
    private static bool[] Valid(int count) => Enumerable.Repeat(true, count).ToArray();

    private static void AddGaussian(double[] pixels, int width, double centerX, double centerY, double sigmaX, double sigmaY, double peak)
    {
        for (var index = 0; index < pixels.Length; index++)
        {
            var dx = (index % width + 0.5 - centerX) / sigmaX;
            var dy = (index / width + 0.5 - centerY) / sigmaY;
            pixels[index] += peak * Math.Exp(-0.5 * (dx * dx + dy * dy));
        }
    }
}
