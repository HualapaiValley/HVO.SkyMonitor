using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HVO.SkyMonitor.Imaging.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class BayerRggb16RendererTests
{
    [TestMethod]
    public async Task Render_ProducesPackedIndependentRaw16FramesWithoutDemosaicing()
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(9, 9).ConfigureAwait(false);
        var layout = new ImageLayout(9, 9, CameraPixelFormat.BayerRggb16, 18);
        var options = new BayerRggb16RenderOptions
        {
            ExposureSeconds = 1,
            Gain = 150,
            MagnitudeZeroElectronsPerSecond = 100,
            BackgroundElectronsPerSecond = 10,
            ShotNoiseEnabled = true,
            Seed = 42,
            SensorResponse = Asi178McSensorModel.Resolve(150),
            StoredCodeTransform = FrameStoredCodeTransform.FullRangeScaledV1
        };

        var first = BayerRggb16Renderer.Render(scene, layout, options);
        var repeated = BayerRggb16Renderer.Render(scene, layout, options);
        var changed = BayerRggb16Renderer.Render(scene, layout, options with { Seed = 43 });

        Assert.AreEqual(9 * 9 * 2, first.Pixels.Length);
        Assert.AreEqual($"{BayerRggb16Renderer.AlgorithmVersion}+full-range-scaled-v1", first.AlgorithmVersion);
        StringAssert.Contains(first.CompatibilityLabel, "RGGB", StringComparison.Ordinal);
        CollectionAssert.AreEqual(first.Pixels.ToArray(), repeated.Pixels.ToArray());
        CollectionAssert.AreNotEqual(first.Pixels.ToArray(), changed.Pixels.ToArray());
    }

    [TestMethod]
    public void Asi178McSensorModel_ResolvesNativeFourteenBitResponse()
    {
        var gainZero = Asi178McSensorModel.Resolve(0);
        var gainOneFifty = Asi178McSensorModel.Resolve(150);

        Assert.AreEqual(0.916, gainZero.ElectronsPerAdu, 1e-12);
        Assert.AreEqual(0.916 * Math.Pow(10, -150d / 200), gainOneFifty.ElectronsPerAdu, 1e-12);
        Assert.AreEqual(2.25, gainZero.ReadNoiseElectrons, 1e-12);
        Assert.AreEqual(1.57, gainOneFifty.ReadNoiseElectrons, 1e-12);
        Assert.AreEqual(14, gainZero.AdcBitDepth);
        Assert.AreEqual(16, gainZero.BlackLevelAdu);
    }

    [TestMethod]
    public void Validate_RejectsRightAlignedSampleWiderThanContainer()
    {
        var options = new BayerRggb16RenderOptions
        {
            SensorResponse = Asi178McSensorModel.Resolve(0),
            ContainerDepthBits = 8
        };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(options.Validate);
    }

    [TestMethod]
    public async Task Render_NativeRightAlignedOutputHasDistinctAlgorithmVersion()
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(9, 9).ConfigureAwait(false);

        var result = BayerRggb16Renderer.Render(
            scene,
            new ImageLayout(9, 9, CameraPixelFormat.BayerRggb16, 18));

        Assert.AreEqual($"{BayerRggb16Renderer.AlgorithmVersion}+right-aligned-v1", result.AlgorithmVersion);
    }

    [TestMethod]
    public async Task Render_HonorsCancellationBeforeAllocatingChannelPlanes()
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(9, 9).ConfigureAwait(false);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);

        Assert.ThrowsExactly<OperationCanceledException>(() => BayerRggb16Renderer.Render(
            scene,
            new ImageLayout(9, 9, CameraPixelFormat.BayerRggb16, 18),
            cancellationToken: cancellation.Token));
    }

    // Whole-buffer SHA-256 and stored-code sums from the three-plane renderer at 8de38a6a.
    [TestMethod]
    [DataRow(FrameStoredCodeTransform.IdentityV1, false, false, "", 4095, 5513,
        "D0EAC56F9A78CCD0B43138E63BFD6DAF4A93E2CB7D2103EA15E97269020D0A8E")]
    [DataRow(FrameStoredCodeTransform.RightAlignedV1, true, false, "+right-aligned-v1", 4095, 5393,
        "ED4D1103DFAA3ADA3D42E9F6F5820C4C5047DC8A830322E7C599D2BBDB67D30C")]
    [DataRow(FrameStoredCodeTransform.LeftShiftedV1, false, true, "+left-shifted-v1", 65520, 106192,
        "0C7B69AA22FB12D1FACE232C743772C63B6141032E661B7E5DA837E13D26811D")]
    [DataRow(FrameStoredCodeTransform.FullRangeScaledV1, true, true, "+full-range-scaled-v1", 65535, 101190,
        "5641A2F7C684C8B335638B65FF4261FEC16DFC6D94DC126A1F8EF7FA3B89DDE1")]
    public async Task Render_MatchesThreePlaneSeededRaw16AndStatistics(FrameStoredCodeTransform transform,
        bool withCloud, bool withTransient, string transformSuffix, int maximum, int sum, string sha256)
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(7, 5, colorIndex: 0, radius: 2).ConfigureAwait(false);
        var layout = new ImageLayout(7, 5, CameraPixelFormat.BayerRggb16, 17);
        var utc = scene.Request.Utc;
        var options = new BayerRggb16RenderOptions
        {
            MagnitudeZeroElectronsPerSecond = 2000,
            BackgroundElectronsPerSecond = 12,
            DarkCurrentElectronsPerSecond = 1.5,
            DarkNoiseEnabled = true,
            ShotNoiseEnabled = true,
            Seed = int.MaxValue - 1,
            ChannelResponse = new(1, .75, .4),
            VignettingStrength = .35,
            SensorResponse = Asi676SensorModel.Resolve(82),
            StoredCodeTransform = transform,
            ContainerDepthBits = transform == FrameStoredCodeTransform.IdentityV1 ? 12 : 16,
            Defects = [new(2, 2, FixedValue: -.25), new(3, 3, FixedValue: 4095.25), new(4, 2, FixedValue: 12.5)],
            Cloud = withCloud ? new VirtualCloudRenderContext(new VirtualCloudField(new VirtualCloudScenarioDefinition
            {
                ScenarioId = "bayer-cloud",
                EpochUtc = utc,
                Seed = 10,
                TemporalSampleCount = 2,
                Keyframes = [new() { Coverage = 1, MaximumOpacity = .65 }]
            }), utc, TimeSpan.FromSeconds(1)) : null,
            Transient = withTransient ? CreateTransient(utc) : null
        };

        var result = BayerRggb16Renderer.Render(scene, layout, options);

        Assert.AreEqual(sha256, Convert.ToHexString(SHA256.HashData(result.Pixels.Span)));
        // The sensor transient adds two sites outside the circular aperture, independently of sky transmission.
        var active = withTransient ? 15 : 13;
        Assert.AreEqual(new RenderStatistics(active, 0, maximum, (double)sum / active, 1, 1), result.Statistics);
        Assert.AreEqual("electron-domain-rggb-visible-scene-v1" +
            (withCloud ? "+virtual-cloud-value-field-v1" : "") +
            (withTransient ? "+virtual-transient-raster-v1" : "") + transformSuffix, result.AlgorithmVersion);
        Assert.AreEqual("Virtual RGGB RAW16 sensor (non-demosaiced)", result.CompatibilityLabel);

        // Color index zero and unit red response give the red footprint exactly the monochrome flux.
        var mono = Mono16SceneRenderer.Render(scene, layout with { PixelFormat = CameraPixelFormat.Mono16 },
            new Mono16SceneRenderOptions { MagnitudeZeroElectronsPerSecond = options.MagnitudeZeroElectronsPerSecond });
        CollectionAssert.AreEqual(mono.Objects.ToArray(), result.Objects.ToArray());
    }

    private static VirtualTransientRenderContext CreateTransient(DateTimeOffset utc)
    {
        var sky = new VirtualTransientSkyKeyframe { AltitudeDegrees = 60, Magnitude = 1, RedWeight = 2, BlueWeight = .4 };
        var sensor = new VirtualTransientSensorKeyframe { PixelX = .5, PixelY = .5, ElectronsPerSecond = 700 };
        return new VirtualTransientRenderContext(new VirtualTransientScenario(new VirtualTransientScenarioDefinition
        {
            ScenarioId = "bayer-transient",
            EpochUtc = utc,
            SkyTracks = [new() { Keyframes = [sky, sky with { AzimuthDegrees = 1, OffsetSeconds = 1 }] }],
            SensorTracks = [new() { Keyframes = [sensor, sensor with { PixelX = 1.5, OffsetSeconds = 1 }] }]
        }), utc, TimeSpan.FromSeconds(1));
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(1, 5)]
    [DataRow(5, 1)]
    [DataRow(5, 4)]
    [DataRow(4, 5)]
    public async Task Render_PacksEverySiteThroughTheLastRowAndColumn(int width, int height)
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(width, height, colorIndex: 0, radius: 10).ConfigureAwait(false);
        var layout = new ImageLayout(width, height, CameraPixelFormat.BayerRggb16, width * 2 + 3);
        var options = new BayerRggb16RenderOptions { Seed = 37, ShotNoiseEnabled = true, ChannelResponse = new(1, .5, .25) };
        var responses = new[] { options.ChannelResponse.Red, options.ChannelResponse.Green, options.ChannelResponse.Blue };
        var planes = responses.Select((response, channel) => Mono16SceneRenderer.Render(
            scene, layout with { PixelFormat = CameraPixelFormat.Mono16 }, new Mono16SceneRenderOptions
            {
                MagnitudeZeroElectronsPerSecond = options.MagnitudeZeroElectronsPerSecond * response,
                SensorResponse = options.SensorResponse,
                Seed = options.Seed + channel * 104729,
                ShotNoiseEnabled = true
            }).Pixels).ToArray();
        var expected = new byte[layout.RequiredByteLength];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var channel = y % 2 == 0 ? x % 2 : 1 + x % 2;
                var offset = y * layout.StrideBytes + 2 * x;
                planes[channel].Span.Slice(offset, 2).CopyTo(expected.AsSpan(offset));
            }
        }

        CollectionAssert.AreEqual(expected, BayerRggb16Renderer.Render(scene, layout, options).Pixels.ToArray());
    }

    [TestMethod]
    public async Task Render_PreservesSourceLineageAndCountsAllThreeStellarPasses()
    {
        var request = (await SceneTestFactory.CreateNarrowEmptyAsync(11, 9, 100).ConfigureAwait(false)).Request;
        var zenith = CoordinateTransforms.HorizontalToEquatorial(new(90, 0), request.Utc, 0, 0);
        var position = EquatorialPrecession.PrecessToJ2000(zenith, request.Utc);
        var catalog = new InMemoryCelestialCatalog([new("star", "Star",
            position.RightAscensionHours, position.DeclinationDegrees, 0, .65)]);
        var scene = await new VisibleSceneBuilder(catalog).BuildAsync(request).ConfigureAwait(false);
        var options = new BayerRggb16RenderOptions();
        var geometry = await new StellarExposureGeometryBuilder(catalog).BuildAsync(scene.Request,
            scene.Request.Utc.AddSeconds(-.5), TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        var stellar = StellarExposureRenderPlan.Prepare(geometry, options);
        var nebula = new DeepSkyObject("PN-test", "PN-test", "Test nebula", "PN",
            position.RightAscensionHours, position.DeclinationDegrees, "UMi", .02, .02, 0, 2, 2,
            null, null, null, null, null, null);
        var deepSky = DeepSkyRenderPlan.Prepare(scene.Request, null, [nebula], null, options);

        var result = BayerRggb16Renderer.Render(scene, new(11, 9, CameraPixelFormat.BayerRggb16, 22),
            options with { StellarExposure = stellar, DeepSkySources = deepSky });

        Assert.HasCount(1, stellar.Sources);
        Assert.AreEqual(stellar.Predictions.Single().Footprint, result.Objects.Single());
        Assert.AreSame(stellar.Predictions, result.StellarPredictions);
        Assert.IsNotNull(result.StellarStatistics);
        Assert.AreEqual(3, result.StellarStatistics.RenderPlanes);
        Assert.AreEqual(3 * stellar.PredictionKernelCellVisits, result.StellarStatistics.RenderKernelCellVisits);
        Assert.HasCount(1, deepSky.Diagnostics);
        Assert.AreSame(deepSky.Diagnostics, result.DeepSkyDiagnostics);
        Assert.AreEqual(deepSky.Statistics, result.DeepSkyStatistics);
    }

    [TestMethod]
    public async Task RenderCore_OverwritesAndReturnsTheSameRatePlaneForEachChannel()
    {
        var scene = await SceneTestFactory.CreateCenteredAsync(7, 5, radius: 2).ConfigureAwait(false);
        var layout = new ImageLayout(7, 5, CameraPixelFormat.BayerRggb16, 17);
        var options = new BayerRggb16RenderOptions { Seed = 37, ShotNoiseEnabled = true };
        var scratch = new double[layout.Width * layout.Height];
        Array.Fill(scratch, double.NaN);

        for (var channel = 0; channel < 3; channel++)
        {
            var channelOptions = options with { Seed = options.Seed + channel };
            var clean = RenderRates(scene, layout, channelOptions, channel);
            var reused = RenderRates(scene, layout, channelOptions, channel, scratch);

            Assert.AreSame(scratch, reused, $"Channel {channel} replaced the scratch rate plane.");
            Assert.IsTrue(MemoryMarshal.AsBytes(clean.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(reused.AsSpan())),
                $"Channel {channel} produced different bytes in the reused rate plane.");
        }
    }

    [TestMethod]
    public async Task RenderCore_RejectsShortRatePlaneWithoutWritingToIt()
    {
        var scene = await SceneTestFactory.CreateEmptyAsync(3, 1, 2).ConfigureAwait(false);
        var layout = new ImageLayout(3, 1, CameraPixelFormat.BayerRggb16, 7);
        var options = new BayerRggb16RenderOptions();
        double[] rates = [17, 23];

        var error = Assert.ThrowsExactly<ArgumentException>(() => RenderRates(scene, layout, options, 0, rates));

        Assert.AreEqual(nameof(rates), error.ParamName);
        CollectionAssert.AreEqual(new double[] { 17, 23 }, rates);
    }

    [TestMethod]
    [DataRow(true, "Stellar admission")]
    [DataRow(false, "Deep-sky render plan")]
    public async Task Render_RejectsMismatchedPlanBeforeOutputAllocation(bool stellar, string errorMessage)
    {
        var scene = await SceneTestFactory.CreateNarrowEmptyAsync(3, 1, 100).ConfigureAwait(false);
        var layout = new ImageLayout(3, 1, CameraPixelFormat.BayerRggb16, 7);
        var options = new BayerRggb16RenderOptions { BackgroundElectronsPerSecond = 12, Seed = 37 };
        if (stellar)
        {
            var geometry = await new StellarExposureGeometryBuilder(new InMemoryCelestialCatalog([])).BuildAsync(
                scene.Request, scene.Request.Utc.AddSeconds(-.5), TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            options = options with { StellarExposure = StellarExposureRenderPlan.Prepare(geometry, options) };
        }
        else
        {
            options = options with { DeepSkySources = DeepSkyRenderPlan.Prepare(scene.Request, null, [], null, options) };
        }

        var expected = BayerRggb16Renderer.Render(scene, layout, options);
        // This stride is valid for a one-row layout, but the runtime cannot allocate an array of this length.
        var oversizedLayout = layout with { StrideBytes = Array.MaxLength + 1 };
        var error = Assert.ThrowsExactly<ArgumentException>(() =>
            BayerRggb16Renderer.Render(scene, oversizedLayout, options with { ExposureSeconds = 2 }));

        Assert.AreEqual(nameof(options), error.ParamName);
        StringAssert.Contains(error.Message, errorMessage, StringComparison.Ordinal);
        var repeated = BayerRggb16Renderer.Render(scene, layout, options);
        CollectionAssert.AreEqual(expected.Pixels.ToArray(), repeated.Pixels.ToArray());
        Assert.AreEqual(expected.Statistics, repeated.Statistics);
    }

    private static double[] RenderRates(VisibleScene scene, ImageLayout layout, BayerRggb16RenderOptions options,
        int channel, double[]? scratch = null)
    {
        return Mono16SceneRenderer.RenderCore(scene, layout, options, static _ => 1d,
            out _, out _, transientChannel: channel, rates: scratch);
    }

    [TestMethod]
    [DataRow(6.25, 4.75, 3.1)]
    [DataRow(6.5, 4.5, 3)]
    [DataRow(6, 4, .1)]
    [DataRow(-.3, 5.5, 2)]
    [DataRow(14, 5.5, 2.9)]
    public void ActiveColumnsMatchSampleCenterAperture(double centerX, double centerY, double radius)
    {
        const int width = 13, height = 11;
        var projection = new ProjectionContext(ProjectionModel.EquidistantFisheye, centerX, centerY, 10, 10,
            width, height, ProjectionAperture.Circular, radius);
        for (var y = 0; y < height; y++)
        {
            var (first, end) = Mono16SceneRenderer.ActiveColumns(y, width, projection);
            for (var x = 0; x < width; x++)
                Assert.AreEqual(projection.ContainsSample(x + .5, y + .5), x >= first && x < end, $"({x}, {y})");
        }
    }

    [TestMethod]
    [DataRow(0d)]
    [DataRow(0.32)]
    [DataRow(29.99)]
    [DataRow(30d)]
    [DataRow(890d)]
    public void DiscardedNoiseDrawsLeaveTheSeededSequenceUnchanged(double mean)
    {
        var reference = new StableRandom(2025);
        var optimized = new StableRandom(2025);
        for (var pixel = 0; pixel < 63; pixel++)
        {
            var expectedShot = reference.Poisson(mean);
            var expectedDark = reference.Poisson(.2);
            var expectedRead = reference.Gaussian();
            if (pixel % 4 == 1)
            {
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(expectedShot), BitConverter.DoubleToInt64Bits(optimized.Poisson(mean)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(expectedDark), BitConverter.DoubleToInt64Bits(optimized.Poisson(.2)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(expectedRead), BitConverter.DoubleToInt64Bits(optimized.Gaussian()));
            }
            else
            {
                optimized.SkipPoisson(mean);
                optimized.SkipPoisson(.2);
                optimized.SkipGaussian();
            }
        }
    }

    [TestMethod]
    public async Task Render_HonorsCancellationAfterTheLastSensorPassEvenOnASingleRow()
    {
        var scene = await SceneTestFactory.CreateEmptyAsync(3, 1, 2).ConfigureAwait(false);
        using var cancellation = new CancellationTokenSource();
        var options = new BayerRggb16RenderOptions { Defects = new CancelAfterBlueDefects(cancellation) };
        var layout = new ImageLayout(3, 1, CameraPixelFormat.BayerRggb16, 7);
        var error = Assert.ThrowsExactly<OperationCanceledException>(() =>
            BayerRggb16Renderer.Render(scene, layout, options, cancellation.Token));
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
    }

    private sealed class CancelAfterBlueDefects(CancellationTokenSource cancellation) : List<SensorDefect>, IReadOnlyList<SensorDefect>
    {
        private int _enumerations;

        IEnumerator<SensorDefect> IEnumerable<SensorDefect>.GetEnumerator()
        {
            // Validation enumerates once. Each sensor pass then applies defects before packing.
            if (++_enumerations == 4) cancellation.Cancel();
            return GetEnumerator();
        }
    }
}

[TestClass]
[TestCategory("Performance")]
[TestProperty("Area", "Rendering")]
[DoNotParallelize]
public sealed class BayerRggb16RendererPerformanceTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(3096, 2080, 103_034_880L)]
    [DataRow(3552, 3552, 201_867_264L)]
    public async Task Render_EliminatesTwoFullRatePlanePayloads(int width, int height, long expectedSavings)
    {
        // A small aperture keeps this allocation check cheap at the actual W2/W6 buffer sizes.
        var smallScene = await SceneTestFactory.CreateEmptyAsync(8, 8, 1).ConfigureAwait(false);
        var scene = await SceneTestFactory.CreateEmptyAsync(width, height, 1).ConfigureAwait(false);
        var smallLayout = new ImageLayout(8, 8, CameraPixelFormat.BayerRggb16, 16);
        var layout = new ImageLayout(width, height, CameraPixelFormat.BayerRggb16, 2 * width);
        var options = new BayerRggb16RenderOptions();

        _ = RenderAllocatedBytes(smallScene, smallLayout, options);
        var fixedBytes = RenderAllocatedBytes(smallScene, smallLayout, options) -
            smallLayout.RequiredByteLength - (long)smallLayout.Width * smallLayout.Height * sizeof(double);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        var allocated = RenderAllocatedBytes(scene, layout, options);
        var threePlanePayload = layout.RequiredByteLength + 3L * width * height * sizeof(double);
        var savings = threePlanePayload - (allocated - fixedBytes);

        TestContext.WriteLine($"{width}x{height} allocated {allocated} bytes and saved {savings} bytes against three rate planes.");
        const long allocationTolerance = 256 * 1024;
        Assert.IsLessThanOrEqualTo(allocationTolerance, Math.Abs(expectedSavings - savings),
            $"Expected about {expectedSavings} bytes of savings but measured {savings}.");
    }

    private static long RenderAllocatedBytes(VisibleScene scene, ImageLayout layout, BayerRggb16RenderOptions options)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = BayerRggb16Renderer.Render(scene, layout, options);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(result);
        return allocated;
    }
}
