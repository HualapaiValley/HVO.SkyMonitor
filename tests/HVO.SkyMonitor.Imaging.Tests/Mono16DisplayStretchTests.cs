using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Tracing;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Imaging")]
public sealed class Mono16DisplayStretchTests
{
    [TestMethod]
    public void Apply_UsesNonlinearStretchAndPreservesZeroAperturePixels()
    {
        var samples = Enumerable.Repeat((ushort)1000, 1000)
            .Append((ushort)1100)
            .Append((ushort)10_000)
            .ToArray();
        samples[0] = 0;

        var result = Mono16DisplayStretch.Apply(samples.Length, 1, Pack(samples));

        Assert.AreEqual(0, result[0]);
        Assert.IsGreaterThan(0, result[1000]);
        Assert.AreEqual(byte.MaxValue, result[1001]);
    }

    [TestMethod]
    public void Apply_UsesConfiguredStrideAndRejectsInvalidOptions()
    {
        var pixels = new byte[] { 0, 1, 0, 2, 99, 99, 0, 3, 0, 4, 99, 99 };

        var result = Mono16DisplayStretch.Apply(2, 2, pixels, 6);

        Assert.AreEqual(0, result[0]);
        Assert.AreEqual(0, result[1]);
        Assert.IsGreaterThan(result[1], result[2]);
        Assert.AreEqual(byte.MaxValue, result[3]);
        Assert.Throws<ArgumentOutOfRangeException>(() => Mono16DisplayStretch.Apply(
            1, 1, new byte[2], options: new Mono16DisplayStretchOptions(0.9, 0.1, 1)));
    }

    [TestMethod]
    public void Apply_PreCanceledTokenThrows()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => Mono16DisplayStretch.Apply(
            1, 1, new byte[2], cancellation.Token));
    }

    [TestMethod]
    [DataRow(0.125, 0.96875, 8192, 63488, 4.0)]
    [DataRow(0.125, 0.96875, 8192, 63488, double.Epsilon)]
    [DataRow(0.125, 0.96875, 8192, 63488, double.MaxValue)]
    [DataRow(0.0, 1.0, 1, 65535, 4.0)]
    public void Apply_LookupMatchesDirectTransferForEverySample(
        double blackPercentile, double whitePercentile, int black, int white, double strength)
    {
        const int width = 257;
        const int height = 256;
        const int stride = width * sizeof(ushort) + 3;
        var samples = new ushort[width * height];
        for (var i = 0; i <= ushort.MaxValue; i++)
        {
            samples[i] = (ushort)i;
        }

        var pixels = Pack(samples, width, stride);
        var original = pixels.ToArray();
        var options = new Mono16DisplayStretchOptions(blackPercentile, whitePercentile, strength);

        // Seed the calling thread's 64 KiB pool slot so both clamped regions start with stale bytes.
        var staleTransfer = ArrayPool<byte>.Shared.Rent(ushort.MaxValue + 1);
        staleTransfer.AsSpan().Fill(0xAA);
        ArrayPool<byte>.Shared.Return(staleTransfer);

        var actual = Mono16DisplayStretch.Apply(width, height, pixels, stride, options);

        CollectionAssert.AreEqual(DirectStretch(samples, black, white, strength), actual);
        CollectionAssert.AreEqual(original, pixels);
    }

    [TestMethod]
    [DataRow(309, 2)]
    [DataRow(310, 1)]
    [DataRow(311, 1)]
    public void Apply_SelectsLookupOnlyWhenRangeIsSmallerThanFrame(int white, int expectedRentals)
    {
        ushort[] samples = [0, 300, 304, 300, (ushort)white, 308, 301, ushort.MaxValue, 305, 0];
        var options = new Mono16DisplayStretchOptions(0.25, 0.875, 4);
        var pixels = Pack(samples, 5, 13);
        using var observer = new StretchPoolObserver();

        var actual = Mono16DisplayStretch.Apply(5, 2, pixels, 13, options);

        Assert.AreEqual(expectedRentals, observer.Rentals);
        Assert.AreEqual(expectedRentals, observer.Returns);
        CollectionAssert.AreEqual(DirectStretch(samples, 300, white, options.AsinhStrength), actual);
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(100)]
    public void Apply_EqualPercentileEndpointsResetBlackToZero(int midpoint)
    {
        var middle = (ushort)midpoint;
        ushort[] samples = [0, 1, middle, middle, middle, middle, (ushort)(middle + 1), 0];
        var options = new Mono16DisplayStretchOptions(0.5, 0.625, 4);

        var actual = Mono16DisplayStretch.Apply(4, 2, Pack(samples), options: options);

        CollectionAssert.AreEqual(DirectStretch(samples, 0, middle, options.AsinhStrength), actual);
    }

    [TestMethod]
    public void Apply_AllZeroSamplesIgnoreNonZeroPaddingAndSkipLookup()
    {
        const int width = 7;
        const int height = 3;
        const int stride = width * sizeof(ushort) + 1;
        var pixels = Pack(new ushort[width * height], width, stride);
        using var observer = new StretchPoolObserver();

        var actual = Mono16DisplayStretch.Apply(width, height, pixels, stride);

        Assert.AreEqual(1, observer.Rentals);
        Assert.AreEqual(1, observer.Returns);
        CollectionAssert.AreEqual(new byte[width * height], actual);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void Apply_CancellationAtHistogramOrMappingRowBoundaryReturnsRentedBuffers(int cancelOnRent)
    {
        var pixels = Pack([0, 1, 2, 3, 4, 5], 3, 7);
        using var cancellation = new CancellationTokenSource();
        // The histogram rent precedes its first row. The table rent happens after counting, before mapping.
        using var observer = new StretchPoolObserver(cancellation, cancelOnRent);

        var error = Assert.ThrowsExactly<OperationCanceledException>(() =>
            Mono16DisplayStretch.Apply(3, 2, pixels, cancellation.Token, 7));

        Assert.AreEqual(cancellation.Token, error.CancellationToken);
        Assert.AreEqual(cancelOnRent, observer.Rentals);
        Assert.AreEqual(cancelOnRent, observer.Returns);
    }

    [TestMethod]
    public void SkyBrightnessModel_ScalesAroundBortleThreeReference()
    {
        Assert.AreEqual(2, SkyBrightnessModel.BackgroundElectronsPerSecond(3, 2), 1e-12);
        Assert.IsLessThan(2, SkyBrightnessModel.BackgroundElectronsPerSecond(2, 2));
        Assert.IsGreaterThan(2, SkyBrightnessModel.BackgroundElectronsPerSecond(7, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => SkyBrightnessModel.BackgroundElectronsPerSecond(0, 2));
    }

    [TestMethod]
    public void SkyBrightnessModel_DerivesPixelBackgroundFromPhotometricZeroPoint()
    {
        var background = SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(3, 300, 379.3, 379.3);

        Assert.AreEqual(0.1709, background, 0.001);
        Assert.IsLessThan(background,
            SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(2, 300, 379.3, 379.3));
    }

    [TestMethod]
    public void SkyBrightnessModel_ReportsTheInvalidPhotometricParameter()
    {
        var rate = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(3, -1, 1, 1));
        var focalX = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(3, 1, 0, 1));
        var focalY = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(3, 1, 1, double.NaN));

        Assert.AreEqual("magnitudeZeroElectronsPerSecond", rate.ParamName);
        Assert.AreEqual("focalLengthXPixels", focalX.ParamName);
        Assert.AreEqual("focalLengthYPixels", focalY.ParamName);
    }

    private static byte[] DirectStretch(ushort[] samples, int black, int white, double strength)
    {
        var denominator = Math.Asinh(strength);
        return Array.ConvertAll(samples, sample =>
        {
            if (sample <= black)
            {
                return (byte)0;
            }

            var normalized = (Math.Min(sample, white) - black) / (double)(white - black);
            return (byte)Math.Round(Math.Asinh(strength * normalized) / denominator * byte.MaxValue);
        });
    }

    private static byte[] Pack(ushort[] samples) => Pack(samples, samples.Length, samples.Length * sizeof(ushort));

    private static byte[] Pack(ushort[] samples, int width, int stride)
    {
        var height = samples.Length / width;
        var pixels = new byte[height * stride];
        pixels.AsSpan().Fill(byte.MaxValue);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(y * stride + x * sizeof(ushort)), samples[y * width + x]);
            }
        }
        return pixels;
    }

    private sealed class StretchPoolObserver(CancellationTokenSource? cancellation = null, int cancelOnRent = 0) : EventListener
    {
        private readonly int callingThread = Environment.CurrentManagedThreadId;

        public int Rentals { get; private set; }
        public int Returns { get; private set; }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (Environment.CurrentManagedThreadId != callingThread || eventData.Payload is not [_, 65_536, ..])
            {
                return;
            }

            if (eventData.EventName == "BufferRented")
            {
                Rentals++;
                if (Rentals == cancelOnRent)
                {
                    cancellation?.Cancel();
                }
            }
            else if (eventData.EventName == "BufferReturned")
            {
                Returns++;
            }
        }
    }
}
