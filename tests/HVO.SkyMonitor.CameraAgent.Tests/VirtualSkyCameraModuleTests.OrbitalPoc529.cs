using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using SkiaSharp;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class VirtualSkyCameraModuleTests
{
    private const string OrbitalPocAgent = "virtualsky-orbital-poc";
    private static readonly TimeSpan OrbitalPocExposure = TimeSpan.FromSeconds(5);
    private static readonly string[] OrbitalPocControlFiles = ["raw-1.raw", "raw-2.raw", "raw-3.raw", "raw.png", "detection.json"];
    private static readonly string[] OrbitalPocPrivateFields =
        ["namedPassPrediction", "skyTracks", "magnitudeDelta", "lightCurve", "expectedPixelTrack"];
    private static readonly string[] OrbitalPocSnapshotNames =
        ["ISS (ZARYA)", "STARLINK-30123", "STARLINK-35015", "VANGUARD 1"];
    private static readonly JsonSerializerOptions OrbitalPocJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [TestMethod]
    [DataRow("iss", 1)]
    [DataRow("constellation", 2)]
    [DataRow("inactive", 1)]
    public Task OrbitalPoc529_FrozenPassReproducesSensorMeasurementsAndFiles(string name, int candidates)
        => WithOrbitalPocDirectoryAsync(name, root => VerifyOrbitalPocAsync(root, GetOrbitalPocCase(name),
            candidates, TestContext.CancellationToken));

    [TestMethod]
    public Task OrbitalPoc529_EmptyAndOpticallyDarkPassesProduceNoCandidate()
        => WithOrbitalPocDirectoryAsync("controls", async root =>
        {
            var token = TestContext.CancellationToken;
            var iss = GetOrbitalPocCase("iss");
            var noPass = await VerifyOrbitalPocAsync(Path.Combine(root, "no-pass"),
                iss with { Name = "no-pass", Objects = [] }, 0, token)
                .ConfigureAwait(false);
            var invisible = await VerifyOrbitalPocAsync(Path.Combine(root, "invisible"),
                iss with { Name = "invisible", Transmission = 0 }, 0, token)
                .ConfigureAwait(false);
            foreach (var file in OrbitalPocControlFiles)
            {
                CollectionAssert.AreEqual(
                    await File.ReadAllBytesAsync(Path.Combine(noPass, file), token).ConfigureAwait(false),
                    await File.ReadAllBytesAsync(Path.Combine(invisible, file), token).ConfigureAwait(false), file);
            }
            CollectionAssert.AreNotEqual(
                await File.ReadAllBytesAsync(Path.Combine(noPass, "predicted.png"), token).ConfigureAwait(false),
                await File.ReadAllBytesAsync(Path.Combine(invisible, "predicted.png"), token).ConfigureAwait(false));
        });

    [TestMethod]
    public async Task OrbitalPoc529_NamedPassRejectsUnrecognizedCalibrationIdentity()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.CancellationToken;
            var prepared = PrepareOrbitalPoc(root.FullName, GetOrbitalPocCase("iss"));
            var config = prepared.Config;
            var options = config.Module.Options!.Value.Deserialize<VirtualSkyCameraModuleOptions>(OrbitalPocJson)!;
            var reference = options.NamedOrbitalPass;
            Assert.IsNotNull(reference);
            _ = VirtualSkyNamedPass.Prepare(reference, config, options, null, token);

            var track = Assert.ContainsSingle(prepared.Orbits).Track;
            var unrecognizedHash = new string('A', 64);
            Assert.AreNotEqual(track.Geometry.CalibrationIdentitySha256, unrecognizedHash);
            Assert.AreNotEqual(CaptureContractJson.ComputeCanonicalJsonSha256(config.Rig.Optics), unrecognizedHash);
            var alteredTrack = OrbitalPredictionJson.CreateTrack(track with
            {
                Geometry = track.Geometry with { CalibrationIdentitySha256 = unrecognizedHash }
            });
            var trackBytes = OrbitalPredictionJson.SerializeTrack(alteredTrack);
            var package = JsonNode.Parse(await File.ReadAllBytesAsync(reference.PackagePath, token).ConfigureAwait(false))!;
            var trackPin = package["objects"]![0]!["tracks"]![0]!["track"]!;
            var trackPath = Path.Combine(Path.GetDirectoryName(reference.PackagePath)!, trackPin["path"]!.GetValue<string>());
            await File.WriteAllBytesAsync(trackPath, trackBytes, token).ConfigureAwait(false);
            trackPin["sha256"] = ProcessingIdentity.ComputePayloadSha256(trackBytes);
            var packageBytes = JsonSerializer.SerializeToUtf8Bytes(package, OrbitalPocJson);
            await File.WriteAllBytesAsync(reference.PackagePath, packageBytes, token).ConfigureAwait(false);

            var alteredReference = reference with { PackageSha256 = ProcessingIdentity.ComputePayloadSha256(packageBytes) };
            var error = Assert.ThrowsExactly<InvalidDataException>(() =>
                VirtualSkyNamedPass.Prepare(alteredReference, config, options, null, token));
            StringAssert.Contains(error.Message, "does not match the configured observer, rig, projection or readout", StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static OrbitalPocCase GetOrbitalPocCase(string name) => name switch
    {
        "iss" => new(name, "seattle", "six-facts", new DateTimeOffset(2026, 10, 20, 13, 3, 42, TimeSpan.Zero).AddTicks(2_876_740),
            [new("ISS", "25544", "active-group", "iss", new(-3, [new(10, 0), new(12.5, -1), new(15, 0)]))]),
        "constellation" => new(name, "hvo", "two-starlinks", new(2026, 10, 20, 4, 0, 10, TimeSpan.Zero),
            [
                new("STARLINK-30123", "56838", "active-group", "starlink-56838", new(-3, [new(10, 0), new(15, -.8)])),
                new("STARLINK-35015", "65283", "active-group", "starlink-65283", new(-3, [new(10, -.8), new(15, 0)]))
            ]),
        "inactive" => new(name, "sydney", "inactive", new(2000, 6, 28, 12, 8, 31, TimeSpan.Zero),
            [new("Vanguard 1", "5", "historically inactive", "inactive", new(-3.5,
                [new(10, 0), new(10.5, -.2), new(11, -.4), new(11.5, -.6), new(12, -.8), new(12.5, -1),
                 new(13, -.8), new(13.5, -.6), new(14, -.4), new(14.5, -.2), new(15, 0)]))]),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static async Task WithOrbitalPocDirectoryAsync(string caseName, Func<string, Task> run)
    {
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var export = Environment.GetEnvironmentVariable("HVO_VIRTUALSKY_ORBITAL_POC_EVIDENCE");
        var exportPath = string.IsNullOrWhiteSpace(export) ? null : Path.Combine(Path.GetFullPath(export), caseName);
        DirectoryInfo root;
        if (exportPath is null)
        {
            root = Directory.CreateTempSubdirectory();
        }
        else
        {
            Assert.IsFalse(Directory.Exists(exportPath), "Use an empty evidence directory for each orbital POC run.");
            root = OperatingSystem.IsWindows() ? Directory.CreateDirectory(exportPath) : Directory.CreateDirectory(exportPath, privateMode);
        }
        try
        {
            if (!OperatingSystem.IsWindows())
                Assert.AreEqual(privateMode, File.GetUnixFileMode(root.FullName));
            await run(root.FullName).ConfigureAwait(false);
        }
        finally
        {
            if (exportPath is null)
                root.Delete(recursive: true);
        }
    }

    private async Task<string> VerifyOrbitalPocAsync(string root, OrbitalPocCase scenario, int candidates, CancellationToken token)
    {
        var first = await RunOrbitalPocAsync(Path.Combine(root, "a"), scenario, candidates, token).ConfigureAwait(false);
        var repeat = await RunOrbitalPocAsync(Path.Combine(root, "b"), scenario, candidates, token).ConfigureAwait(false);
        foreach (var file in Directory.GetFiles(first))
        {
            CollectionAssert.AreEqual(await File.ReadAllBytesAsync(file, token).ConfigureAwait(false),
                await File.ReadAllBytesAsync(Path.Combine(repeat, Path.GetFileName(file)), token).ConfigureAwait(false),
                $"Repeat changed {scenario.Name}/{Path.GetFileName(file)}.");
        }
        var manifest = await File.ReadAllBytesAsync(Path.Combine(first, "manifest.json"), token).ConfigureAwait(false);
        TestContext.WriteLine($"{scenario.Name}: {candidates} candidate(s), manifest SHA-256 " +
            ProcessingIdentity.ComputePayloadSha256(manifest));
        return first;
    }

    private static async Task<string> RunOrbitalPocAsync(string root, OrbitalPocCase scenario, int expectedCandidates, CancellationToken token)
    {
        var prepared = PrepareOrbitalPoc(root, scenario);
        var (config, orbits, packageSha256, historicalContext, _) = prepared;
        var catalog = new InMemoryCelestialCatalog([]);
        var frames = await CaptureOrbitalPocAsync(scenario, prepared, catalog, token).ConfigureAwait(false);
        var interval = new OrbitalUtcInterval(scenario.TargetUtc, scenario.TargetUtc + OrbitalPocExposure);
        var (receipt, measured) = await MeasureOrbitalPocAsync(frames, config.Rig, config.Observatory, catalog, token)
            .ConfigureAwait(false);
        Assert.HasCount(expectedCandidates, measured);
        var measuredJson = Encoding.UTF8.GetString(receipt);
        foreach (var orbit in orbits)
        {
            Assert.DoesNotContain(orbit.Object.Name, measuredJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($"\"{orbit.Object.CatalogNumber}\"", measuredJson, StringComparison.Ordinal);
            Assert.DoesNotContain(orbit.Track.Lineage.RecordSha256, measuredJson, StringComparison.Ordinal);
            Assert.DoesNotContain(orbit.Track.ProductSha256, measuredJson, StringComparison.Ordinal);
        }
        if (packageSha256 is not null)
            Assert.DoesNotContain(packageSha256, measuredJson, StringComparison.Ordinal);
        foreach (var name in OrbitalPocSnapshotNames)
            Assert.DoesNotContain(name, measuredJson, StringComparison.OrdinalIgnoreCase);
        foreach (var marker in OrbitalPocPrivateFields)
            Assert.DoesNotContain(marker, measuredJson, StringComparison.OrdinalIgnoreCase);

        // Match every measured path bijectively after extraction, without filtering detector output.
        var predicted = orbits.Select(static orbit => orbit.Pixels).ToArray();
        var unmatched = measured.ToList();
        if (scenario.Transmission > 0)
        {
            foreach (var path in predicted)
            {
                var match = Assert.ContainsSingle(unmatched.Where(candidate => OrbitalPocEndpointError(path, candidate) <= 4));
                if (scenario.Snapshot == "inactive")
                    AssertOrbitalPocShortTrailDirection(path, match);
                unmatched.Remove(match);
            }
        }
        Assert.IsEmpty(unmatched);

        var truth = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = "virtualsky-orbital-poc-truth-v1",
            Scenario = scenario.Name,
            SettingsSha256 = prepared.SettingsSha256,
            NamedPackageSha256 = packageSha256,
            historicalContext,
            Exposure = interval,
            Objects = orbits.Select(orbit => new
            {
                orbit.Object.Name,
                orbit.Object.CatalogNumber,
                orbit.Object.OperatingContext,
                orbit.Object.Optics,
                scenario.Transmission,
                orbit.Track.Lineage,
                orbit.Track.Model,
                TrackSha256 = ProcessingIdentity.ComputePayloadSha256(orbit.Bytes),
                ExpectedPixelTrack = orbit.Pixels
            })
        }, OrbitalPocJson);
        return WriteOrbitalPocEvidence(Path.Combine(root, "evidence"), frames, receipt, truth, predicted, measured);
    }

    private static OrbitalPocPreparation PrepareOrbitalPoc(string root, OrbitalPocCase scenario)
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "orbital-prediction-v1", "virtual-camera");
        using var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtures, "fixture-manifest.json")));
        var frozen = inventory.RootElement.GetProperty("files").EnumerateArray()
            .ToDictionary(static file => file.GetProperty("path").GetString()!, StringComparer.Ordinal);
        byte[] ReadFrozen(string path)
        {
            var bytes = File.ReadAllBytes(Path.Combine(fixtures, path));
            Assert.AreEqual(frozen[path].GetProperty("bytes").GetInt32(), bytes.Length, path);
            Assert.AreEqual(frozen[path].GetProperty("sha256").GetString(), ProcessingIdentity.ComputePayloadSha256(bytes), path);
            return bytes;
        }

        var settings = ReadFrozen($"settings-{scenario.Site}.json");
        var config = JsonSerializer.Deserialize<CameraModuleConfig>(settings, OrbitalPocJson)!;
        var options = JsonNode.Parse(config.Module.Options!.Value.GetRawText())!.AsObject();
        var firstUtc = scenario.TargetUtc - 2 * OrbitalPocExposure;
        var interval = new OrbitalUtcInterval(scenario.TargetUtc, scenario.TargetUtc + OrbitalPocExposure);
        var orbits = scenario.Objects.Select(item =>
        {
            var bytes = ReadFrozen($"tracks/{item.TrackDirectory}/track-03.json");
            var track = OrbitalPredictionJson.ParseTrack(bytes);
            Assert.AreEqual(new OrbitalObjectIdentity("norad", item.CatalogNumber), track.Lineage.ObjectIdentity);
            Assert.AreEqual(OrbitalExecutionStatus.Complete, track.Status);
            Assert.AreEqual(interval, track.RequestedInterval);
            Assert.AreEqual(VirtualSkyNamedPass.ToObserver(config.Observatory), track.Observer);
            Assert.AreEqual(RigProjectionContextFactory.CreateProfileHashSha256(config.Rig), track.Geometry.RigIdentitySha256);
            var projection = RigProjectionContextFactory.Create(config.Rig);
            Assert.AreEqual(projection, track.Geometry.Projection);
            var calibration = new AstrometricCalibration(projection, config.Rig.Optics.CalibrationVersion,
                track.Geometry.ReadoutIdentitySha256);
            Assert.AreEqual(calibration.IdentitySha256.ToUpperInvariant(), track.Geometry.CalibrationIdentitySha256);
            var segment = Assert.ContainsSingle(track.Segments);
            var pixels = track.Samples.Skip(segment.StartSampleIndex).Take(segment.SampleCount)
                .Select(static sample => sample.Pixel!.Value).ToArray();
            Assert.IsTrue(pixels.Length > 2);
            return new OrbitalPocOrbit(item, track, bytes, pixels);
        }).ToArray();

        options["illuminationMode"] = "ControlledNight";
        options["fixedSceneUtc"] = JsonValue.Create(firstUtc);
        options["renderSolarSystemDisks"] = false;
        options["backgroundElectronsPerSecond"] = 7;
        var signal = new VirtualTransientScenarioDefinition { EpochUtc = firstUtc, TemporalSampleCount = 64, Seed = 0 };
        var timeRoot = Path.Combine(fixtures, "..", "time");
        var leap = File.ReadAllBytes(Path.Combine(timeRoot, "leap-seconds.list"));
        string? packageSha256 = null;
        JsonElement? historicalContext = null;
        if (scenario.Snapshot == "inactive")
        {
            var orbit = Assert.ContainsSingle(orbits);
            var snapshot = OrbitalSnapshot.Parse(ReadFrozen("snapshots/inactive/manifest.json"),
                ReadFrozen("snapshots/inactive/records.json")).Snapshot;
            Assert.IsNotNull(snapshot);
            var lineage = orbit.Track.Lineage;
            Assert.AreEqual("vallado:sgp4:verification", lineage.SourceDataset);
            var selection = new OrbitalSelectionPolicy([new(lineage.SourceDataset, 0)]);
            Assert.AreEqual(selection.IdentitySha256, lineage.SelectionPolicySha256);
            Assert.AreEqual(snapshot.Manifest.ManifestSha256, lineage.SnapshotManifestSha256);
            Assert.AreEqual(lineage.RecordSha256,
                OrbitalRecordSelector.Select(snapshot, lineage.ObjectIdentity, interval, selection).SelectedRecord?.RecordSha256);
            var time = OrbitalTimeData.FromFinals2000A(ReadFrozen("final-2000.finals2000A"), leap);
            Assert.AreEqual(OrbitalPredictionModel.Create(time, assumeEllipsoidalHeight: true), orbit.Track.Model);
            historicalContext = JsonSerializer.Deserialize<JsonElement>(ReadFrozen("historical-status-context.json"));
            Assert.IsTrue(historicalContext.Value.GetProperty("contextOnly").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, historicalContext.Value.GetProperty("elementSourceAssertedStatus").ValueKind);

            // The named-pass loader admits active CelesTrak records. Keep the historical record in its
            // approved offline policy and use the camera's existing anonymous sky-track option.
            var segment = Assert.ContainsSingle(orbit.Track.Segments);
            var optics = orbit.Object.Optics;
            var keyframes = orbit.Track.Samples.Skip(segment.StartSampleIndex).Take(segment.SampleCount).Select(sample =>
            {
                var offset = (sample.Utc - firstUtc).TotalSeconds;
                return new VirtualTransientSkyKeyframe
                {
                    OffsetSeconds = offset,
                    AltitudeDegrees = sample.Horizontal.AltitudeDegrees,
                    AzimuthDegrees = sample.Horizontal.AzimuthDegrees,
                    Magnitude = optics.Magnitude + optics.LightCurve.Single(knot => knot.OffsetSeconds == offset).MagnitudeDelta,
                    AngularWidthDegrees = optics.AngularWidthDegrees,
                    RedWeight = optics.RedWeight,
                    GreenWeight = optics.GreenWeight,
                    BlueWeight = optics.BlueWeight
                };
            }).ToArray();
            signal = signal with { SkyTracks = [new() { PrimitiveId = "orbital-signal-1", Keyframes = keyframes }] };
        }
        else if (orbits.Length > 0)
        {
            var input = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
            OrbitalPocPin Pin(string name, byte[] bytes)
            {
                File.WriteAllBytes(Path.Combine(input, name), bytes);
                return new(name, ProcessingIdentity.ComputePayloadSha256(bytes));
            }

            var objects = orbits.Select((orbit, index) => new
            {
                orbit.Object.CatalogNumber,
                orbit.Track.Lineage.RecordSha256,
                Optics = Pin(FormattableString.Invariant($"optics-{index}.json"),
                    JsonSerializer.SerializeToUtf8Bytes(orbit.Object.Optics, OrbitalPocJson)),
                Tracks = new[] { new
                {
                    Track = Pin(FormattableString.Invariant($"track-{index}.json"), orbit.Bytes),
                    ExposureStartUtc = scenario.TargetUtc,
                    scenario.Transmission
                } }
            }).ToArray();
            var package = Pin("package.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                SchemaVersion = "virtual-sky-named-pass-v1",
                EpochUtc = firstUtc,
                SnapshotManifest = Pin("manifest.json", ReadFrozen($"snapshots/{scenario.Snapshot}/manifest.json")),
                SnapshotRecords = Pin("records.json", ReadFrozen($"snapshots/{scenario.Snapshot}/records.json")),
                EarthOrientation = Pin("eop.txt", File.ReadAllBytes(Path.Combine(timeRoot, "predicted-2026.finals2000A"))),
                LeapSeconds = Pin("leaps.txt", leap),
                Objects = objects
            }, OrbitalPocJson));
            packageSha256 = package.Sha256;
            options["namedOrbitalPass"] = JsonSerializer.SerializeToNode(
                new VirtualSkyNamedPassOptions(Path.Combine(input, package.Path), package.Sha256), OrbitalPocJson);
        }
        options["transientScenario"] = JsonSerializer.SerializeToNode(signal, OrbitalPocJson);

        return new(config with
        {
            Module = config.Module with { Options = JsonSerializer.SerializeToElement(options, OrbitalPocJson) }
        }, orbits, packageSha256, historicalContext, ProcessingIdentity.ComputePayloadSha256(settings));
    }

    private static async Task<OrbitalPocRawFrame[]> CaptureOrbitalPocAsync(OrbitalPocCase scenario,
        OrbitalPocPreparation prepared, ICelestialCatalog catalog, CancellationToken token)
    {
        var (config, orbits, packageSha256, _, _) = prepared;
        var firstUtc = scenario.TargetUtc - 2 * OrbitalPocExposure;
        var clock = new ExposureTestTimeProvider(firstUtc, autoAdvance: true);
        var camera = new VirtualSkyCameraModule(clock, catalog, new ProjectedSceneStore());
        await using var cameraLifetime = camera.ConfigureAwait(false);
        await camera.InitializeAsync(config, token).ConfigureAwait(false);
        var frames = new OrbitalPocRawFrame[3];
        for (var index = 0; index < frames.Length; index++)
        {
            var start = firstUtc + index * OrbitalPocExposure;
            var capture = await camera.CaptureAsync(new(start, OrbitalPocExposure, CaptureMode.Still,
                new(OrbitalPocExposure, config.Rig.Pipeline.NightGain, null, null)), token).ConfigureAwait(false);
            Assert.IsNotNull(capture.Frame);
            Assert.IsNotNull(capture.AcquisitionTiming);
            Assert.AreEqual(start, capture.AcquisitionTiming.ExposureStartedUtc);
            Assert.AreEqual(start + OrbitalPocExposure, capture.AcquisitionTiming.ExposureEndedUtc);
            var frame = capture.Frame;
            Assert.IsNotNull(frame.Layout);
            Assert.AreEqual(CameraPixelFormat.BayerRggb16, frame.Layout.PixelFormat);
            Assert.AreEqual(FrameByteOrder.LittleEndian, frame.Layout.ByteOrder);
            Assert.AreEqual((640, 640, 1280), (frame.Layout.Width, frame.Layout.Height, frame.Layout.StrideBytes));
            Assert.IsTrue(frame.Layout.Validate().IsValid);
            Assert.AreEqual(frame.Layout.StrideBytes * frame.Layout.Height, frame.PixelData.Length);
            Assert.AreEqual(start, frame.Metadata.Scene?.VirtualExposure?.ScenarioStartUtc);
            Assert.AreEqual(start + OrbitalPocExposure, frame.Metadata.Scene?.VirtualExposure?.ScenarioEndUtc);
            Assert.AreEqual(OrbitalPocExposure, frame.Metadata.Exposure);
            var stimulus = frame.Metadata.Scene?.TransientScenario;
            Assert.IsNotNull(stimulus);
            Assert.AreEqual(scenario.Transmission > 0 ? orbits.Length : 0, stimulus.SkyPrimitiveCount);
            Assert.AreEqual(0, stimulus.SensorPrimitiveCount);
            if (packageSha256 is not null)
                StringAssert.Contains(stimulus.Parameters.GetRawText(), packageSha256, StringComparison.Ordinal);
            if (index == frames.Length - 1 && scenario.Transmission > 0)
                AssertOrbitalPocLightCurves(stimulus, orbits);

            // Deliberately project to pixels, layout and shutter time before crossing the detector boundary.
            frames[index] = new(frame.Layout, frame.PixelData, capture.AcquisitionTiming.ExposureStartedUtc);
        }
        return frames;
    }

    private static void AssertOrbitalPocLightCurves(TransientScenarioProvenance stimulus, OrbitalPocOrbit[] orbits)
    {
        var tracks = stimulus.Parameters.GetProperty("skyTracks");
        for (var index = 0; index < orbits.Length; index++)
        {
            var optics = orbits[index].Object.Optics;
            var magnitudes = tracks[index].GetProperty("keyframes").EnumerateArray().ToDictionary(
                static key => key.GetProperty("offsetSeconds").GetDouble(), static key => key.GetProperty("magnitude").GetDouble());
            foreach (var knot in optics.LightCurve)
                Assert.AreEqual(optics.Magnitude + knot.MagnitudeDelta, magnitudes[knot.OffsetSeconds], 1e-9);
        }
    }

    private static async Task<(byte[] Receipt, PixelPoint[][] Measured)> MeasureOrbitalPocAsync(
        OrbitalPocRawFrame[] frames, CameraRigConfig rig, ObservatoryLocation site, ICelestialCatalog catalog, CancellationToken token)
    {
        var rigHash = RigProjectionContextFactory.CreateProfileHashSha256(rig);
        var recipe = CaptureContractJson.ComputeCanonicalJsonSha256("virtualsky-raw-v1");
        var compatibility = new ProcessingCompatibilityIdentity(rigHash, "configured-optics-v1", "raw-v1",
            "geometric-aperture-v1", "asi676-rggb16", "fixed-gain", "causal-v1");
        var window = new Dictionary<int, TransientMeasurementSource>();
        for (var index = 0; index < frames.Length; index++)
        {
            var (layout, pixels, start) = frames[index];
            var end = start + OrbitalPocExposure;
            var id = OrbitalPocId(index + 1);
            var artifact = new ProcessingArtifact(id, FrameArtifactRole.Raw, "raw-v1", recipe, "application/x-hvo-frame",
                layout, pixels, end, OrbitalPocExposure, compatibility, index + 1, ObservationStartedUtc: start, ObservationEndedUtc: end);
            var source = new TransientSourceEvidenceReferenceV1(TransientSourceEvidenceReferenceV1.CurrentSchemaVersion, id,
                new(TransientWholeArtifactLocatorV1.CurrentSchemaVersion, TransientSourceLocatorKind.WholeArtifact,
                    new(id, artifact.Role, artifact.Variant, recipe, ProcessingIdentity.ComputePayloadSha256(pixels))),
                start, end, TransientTimingQuality.Reported, new("virtual-sensor-shutter", "v1"));
            window.Add(index - 2, new(artifact, source, rig, site, null, start, OrbitalPocExposure));
        }

        var detector = new TransientDetectorRuntime(catalog);
        var inputs = await detector.CreateSourcesAsync(window, new TransientDetectionOptions(), token).ConfigureAwait(false);
        foreach (var (offset, input) in inputs)
        {
            Assert.AreEqual(window[offset].Source, input.Input.Descriptor.Source);
            Assert.AreEqual(compatibility, input.Input.Descriptor.Compatibility);
            Assert.AreEqual(TransientDetectorRepresentation.Rggb16CellAverage, input.Input.Descriptor.Representation);
        }
        var background = TransientTemporalBackgroundFactory.Create(new(TransientTemporalBackgroundKind.CausalProvisional,
            inputs[0], [inputs[-2], inputs[-1]], [], OrbitalPocExposure), token);
        Assert.AreEqual(TransientTemporalBackgroundStatus.Produced, background.Status, background.ReasonCode);
        Assert.IsNotNull(background.Product);
        var slots = Enumerable.Range(0, TransientCandidateExtractionProfiles.EdgeV1.MaximumCandidates)
            .Select(static index => new TransientCandidateIdentitySlot(OrbitalPocId(100 + index), OrbitalPocId(200 + index))).ToArray();
        var extraction = TransientDetectorRuntime.Extract(OrbitalPocAgent, window[0].Source.ObservationEndedUtc,
            background.Product, inputs, slots, TransientCandidateExtractionProfiles.EdgeV1, centered: false, token);
        Assert.AreEqual(extraction.Candidates.Count == 0 ? TransientCandidateExtractionStatus.NoCandidate :
            TransientCandidateExtractionStatus.Produced, extraction.Status, $"{extraction.ReasonCode} {extraction.Field}");
        Assert.IsNotNull(extraction.Descriptor);
        var transform = inputs[0].Input.Descriptor.SourceToDetectorTransform;
        var measured = extraction.Candidates.Select(candidate =>
        {
            Assert.IsNotNull(candidate.Geometry);
            return candidate.Geometry.Polyline.Select(point => new PixelPoint(
                (point.X - transform.OffsetX) / transform.ScaleX, (point.Y - transform.OffsetY) / transform.ScaleY)).ToArray();
        }).ToArray();
        return (TransientCandidateExtractionJson.Serialize(extraction.Descriptor), measured);
    }

    private static Guid OrbitalPocId(int id) => new(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static double OrbitalPocEndpointError(PixelPoint[] expected, PixelPoint[] measured)
    {
        static double Distance(PixelPoint a, PixelPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
        return Math.Min(Math.Max(Distance(expected[0], measured[0]), Distance(expected[^1], measured[^1])),
            Math.Max(Distance(expected[0], measured[^1]), Distance(expected[^1], measured[0])));
    }

    private static void AssertOrbitalPocShortTrailDirection(PixelPoint[] expected, PixelPoint[] measured)
    {
        var measuredX = measured[^1].X - measured[0].X;
        var measuredY = measured[^1].Y - measured[0].Y;
        var measuredLength = double.Hypot(measuredX, measuredY);
        Assert.IsGreaterThan(0d, measuredLength, "Vanguard's measured trail must have distinct endpoints.");

        var expectedX = expected[^1].X - expected[0].X;
        var expectedY = expected[^1].Y - expected[0].Y;
        var expectedLength = double.Hypot(expectedX, expectedY);
        var alignment = Math.Abs((measuredX * expectedX + measuredY * expectedY) / (measuredLength * expectedLength));
        Assert.IsGreaterThanOrEqualTo(.9, alignment, "Vanguard's measured trail must align with the predicted axis.");
    }

    private static string WriteOrbitalPocEvidence(string output, OrbitalPocRawFrame[] frames, byte[] receipt, byte[] truth,
        PixelPoint[][] predicted, PixelPoint[][] measured)
    {
        Directory.CreateDirectory(output);
        var entries = new List<OrbitalPocFile>();
        void Write(string name, string role, ReadOnlyMemory<byte> bytes)
        {
            File.WriteAllBytes(Path.Combine(output, name), bytes.Span);
            entries.Add(new(name, role, bytes.Length, ProcessingIdentity.ComputePayloadSha256(bytes)));
        }
        for (var index = 0; index < frames.Length; index++)
        {
            Assert.AreEqual(frames[^1].Layout, frames[index].Layout);
            Write(FormattableString.Invariant($"raw-{index + 1}.raw"), "sensor-raw", frames[index].Pixels);
        }
        var (layout, pixels, _) = frames[^1];
        var display = new SKColor[layout.Width * layout.Height];
        for (var index = 0; index < display.Length; index++)
        {
            var value = (byte)Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(pixels.Span[(2 * index)..]) -
                (int)layout.BlackLevel!.Value, 0, 255);
            display[index] = new(value, value, value);
        }

        using var image = new SKBitmap(layout.Width, layout.Height) { Pixels = display };
        using var prediction = new SKBitmap(layout.Width, layout.Height);
        prediction.Erase(SKColors.Black);
        Write("raw.png", "raw-display", EncodeOrbitalPocPng(image));
        DrawOrbitalPocTracks(prediction, predicted, SKColors.Gold, 4);
        Write("predicted.png", "predicted-image", EncodeOrbitalPocPng(prediction));
        DrawOrbitalPocTracks(image, predicted, SKColors.Gold, 4);
        DrawOrbitalPocTracks(image, measured, SKColors.Magenta, 2);
        Write("diagnostic.png", "diagnostic-image", EncodeOrbitalPocPng(image));
        Write("detection.json", "detector-receipt", receipt);
        Write("truth.json", "test-truth", truth);
        var manifestPath = Path.Combine(output, "manifest.json");
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(new OrbitalPocManifest(
            "virtualsky-orbital-poc-manifest-v1", layout, frames.Select(static frame => frame.StartUtc).ToArray(),
            OrbitalPocExposure, frames.Length, [.. entries]), OrbitalPocJson));

        var manifest = JsonSerializer.Deserialize<OrbitalPocManifest>(File.ReadAllBytes(manifestPath), OrbitalPocJson)!;
        Assert.AreEqual("virtualsky-orbital-poc-manifest-v1", manifest.SchemaVersion);
        Assert.AreEqual(layout, manifest.Layout);
        CollectionAssert.AreEqual(frames.Select(static frame => frame.StartUtc).ToArray(), manifest.ExposureStartsUtc);
        Assert.AreEqual(OrbitalPocExposure, manifest.Exposure);
        Assert.AreEqual(frames.Length, manifest.ScoredFrame);
        Assert.HasCount(8, manifest.Files);
        CollectionAssert.AreEquivalent(manifest.Files.Select(static entry => entry.Path).Append("manifest.json").ToArray(),
            Directory.GetFiles(output).Select(Path.GetFileName).ToArray());
        foreach (var entry in manifest.Files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(output, entry.Path));
            Assert.IsNotEmpty(bytes, entry.Path);
            Assert.AreEqual(entry.ByteLength, bytes.Length, entry.Path);
            Assert.AreEqual(entry.Sha256, ProcessingIdentity.ComputePayloadSha256(bytes), entry.Path);
            if (entry.Role == "sensor-raw")
                Assert.AreEqual(layout.StrideBytes * layout.Height, bytes.Length, entry.Path);
            if (!entry.Path.EndsWith(".png", StringComparison.Ordinal))
                continue;

            Assert.IsTrue(PngImageCodec.IsDecodablePng(bytes, layout.Width * layout.Height), entry.Path);
            using var decoded = SKBitmap.Decode(bytes);
            Assert.IsNotNull(decoded);
            Assert.AreEqual((layout.Width, layout.Height), (decoded.Width, decoded.Height), entry.Path);
            var colors = decoded.Pixels;
            Assert.AreEqual(entry.Role != "raw-display" && predicted.Length > 0, colors.Contains(SKColors.Gold), entry.Path);
            Assert.AreEqual(entry.Role == "diagnostic-image" && measured.Length > 0, colors.Contains(SKColors.Magenta), entry.Path);
        }
        return output;
    }

    private static void DrawOrbitalPocTracks(SKBitmap bitmap, PixelPoint[][] tracks, SKColor color, float width)
    {
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = width };
        foreach (var track in tracks)
        {
            using var builder = new SKPathBuilder();
            builder.MoveTo((float)track[0].X, (float)track[0].Y);
            foreach (var point in track.Skip(1))
                builder.LineTo((float)point.X, (float)point.Y);
            using var path = builder.Detach();
            canvas.DrawPath(path, paint);
        }
    }

    private static byte[] EncodeOrbitalPocPng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private sealed record OrbitalPocCase(string Name, string Site, string Snapshot, DateTimeOffset TargetUtc,
        OrbitalPocObject[] Objects, double Transmission = 1);
    private sealed record OrbitalPocObject(string Name, string CatalogNumber, string OperatingContext, string TrackDirectory,
        OrbitalPocOptics Optics);
    private sealed record OrbitalPocOptics(double Magnitude, OrbitalPocKnot[] LightCurve)
    {
        public string SchemaVersion { get; init; } = "satellite-synthetic-optical-v1";
        public bool IsSynthetic { get; init; } = true;
        public double AngularWidthDegrees { get; init; } = .05;
        public double RedWeight { get; init; } = 1;
        public double GreenWeight { get; init; } = 1;
        public double BlueWeight { get; init; } = 1;
        public double ExposureSeconds { get; init; } = 5;
        public int Seed { get; init; }
    }
    private sealed record OrbitalPocKnot(double OffsetSeconds, double MagnitudeDelta);
    private sealed record OrbitalPocOrbit(OrbitalPocObject Object, OrbitalExposureTrackV1 Track, byte[] Bytes, PixelPoint[] Pixels);
    private sealed record OrbitalPocPreparation(CameraModuleConfig Config, OrbitalPocOrbit[] Orbits, string? PackageSha256,
        JsonElement? HistoricalContext, string SettingsSha256);
    private sealed record OrbitalPocPin(string Path, string Sha256);
    private sealed record OrbitalPocRawFrame(FrameLayoutDescriptor Layout, ReadOnlyMemory<byte> Pixels, DateTimeOffset StartUtc);
    private sealed record OrbitalPocFile(string Path, string Role, int ByteLength, string Sha256);
    private sealed record OrbitalPocManifest(string SchemaVersion, FrameLayoutDescriptor Layout, DateTimeOffset[] ExposureStartsUtc,
        TimeSpan Exposure, int ScoredFrame, OrbitalPocFile[] Files);
}
