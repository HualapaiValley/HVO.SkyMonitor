using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Fetch;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.SpaceWeather;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

internal enum CombinedExposureKind
{
    Warmup,
    Zenith,
    Train12,
    Crowded40,
    Crowded48,
    MeteorCrossing,
    Aircraft,
    Empty,
    DegradedTimeDisabled,
    DegradedStaleSnapshot,
    DegradedMissingSnapshot,
    DegradedPoorClock,
    DegradedPoorGeometry,
    DegradedCausalCancellation,
    Clipping,
    Faint,
    Sentinel
}

internal static class CombinedCadenceQualificationSupport
{
    internal const int PopulationCount = 16_754;
    internal const int PopulationSeed = 139504;
    internal const int TrainSize = 48;
    internal const int ConfiguredObjectCount = CaptureOrbitalPredictionInput.MaximumTracks; // 64
    internal const int SurveyBatchSize = 128;
    internal const int CaptureCount = 28; // 2 warmup + 25 scored + 1 sentinel
    internal const int WarmupCount = 2;
    internal const int ScoredCount = CaptureCount - WarmupCount - 1; // 25
    internal const string CameraId = "installed-combined-cadence";
    internal const string FullCsvSha256 = "443DF54307EFFEBEC65171D0FE2A256282B9E0FF8E1A66337EE4CDD19FB9B102";
    internal const string ActiveManifestSha256 = "67C415BEE9104BBB14393FCC71C65B0B946A94099F9B1800153CD3FD1F594B73";
    internal const string CsvHeader =
        "OBJECT_NAME,OBJECT_ID,EPOCH,MEAN_MOTION,ECCENTRICITY,INCLINATION,RA_OF_ASC_NODE,ARG_OF_PERICENTER," +
        "MEAN_ANOMALY,EPHEMERIS_TYPE,CLASSIFICATION_TYPE,NORAD_CAT_ID,ELEMENT_SET_NO,REV_AT_EPOCH,BSTAR,MEAN_MOTION_DOT,MEAN_MOTION_DDOT";

    internal static readonly TimeSpan Cadence = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Exposure = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan CaptureBudget = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ObservationLimit = TimeSpan.FromMinutes(4);
    internal static readonly DateTimeOffset Epoch = new DateTimeOffset(2026, 10, 20, 13, 3, 32, TimeSpan.Zero).AddTicks(2876740);
    internal static readonly ObserverLocation Site = new(47.4527207341, -126.1184162231, 50);
    internal static readonly OrbitalObjectIdentity Iss = new("norad", "25544");
    internal static readonly OrbitalObjectIdentity Rocket = new("norad", "25160");
    internal static readonly OrbitalObjectIdentity[] HorizonCrossings = [new("norad", "806824"), new("norad", "800924")];
    internal static readonly OrbitalObjectIdentity[] Train = Enumerable.Range(0, TrainSize)
        .Select(static i => new OrbitalObjectIdentity("norad", (700000 + i).ToString(CultureInfo.InvariantCulture)))
        .ToArray();
    internal static readonly OrbitalQueryBounds CaptureBounds = new(
        ConfiguredObjectCount, 120, 100_000, CaptureOrbitalPredictionInput.MaximumTracks, 32, 8192, 2000, 1, .1);
    internal static readonly OrbitalQueryBounds SurveyBounds = new(
        256, 5, 100_000, SurveyBatchSize, 1, 8192, 10_000, 1, .1);
    internal static readonly OrbitalSelectionPolicy ActivePolicy = new([new(CelesTrakGpSource.DatasetKey, 0)]);
    internal static readonly JsonSerializerOptions EvidenceJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static readonly CombinedExposureKind[] Schedule =
    [
        CombinedExposureKind.Warmup,                      // 1 (+0s)
        CombinedExposureKind.Warmup,                      // 2 (+5s)
        CombinedExposureKind.Zenith,                      // 3 (+10s)
        CombinedExposureKind.Train12,                     // 4 (+15s) - centered N-2..N+2 reference
        CombinedExposureKind.Crowded40,                   // 5 (+20s)
        CombinedExposureKind.Crowded48,                   // 6 (+25s)
        CombinedExposureKind.MeteorCrossing,              // 7 (+30s)
        CombinedExposureKind.Aircraft,                    // 8 (+35s)
        CombinedExposureKind.Empty,                       // 9 (+40s)
        CombinedExposureKind.DegradedTimeDisabled,        // 10 (+45s)
        CombinedExposureKind.DegradedStaleSnapshot,       // 11 (+50s)
        CombinedExposureKind.DegradedMissingSnapshot,     // 12 (+55s)
        CombinedExposureKind.Clipping,                    // 13 (+60s) - 806824 descending horizon crossing
        CombinedExposureKind.DegradedPoorClock,           // 14 (+65s)
        CombinedExposureKind.DegradedPoorGeometry,        // 15 (+70s)
        CombinedExposureKind.DegradedCausalCancellation,  // 16 (+75s)
        CombinedExposureKind.Crowded40,                   // 17 (+80s) - clean post-fault recovery + crowded sky
        CombinedExposureKind.Crowded48,                   // 18 (+85s)
        CombinedExposureKind.Train12,                     // 19 (+90s)
        CombinedExposureKind.MeteorCrossing,              // 20 (+95s)
        CombinedExposureKind.Aircraft,                    // 21 (+100s)
        CombinedExposureKind.Empty,                       // 22 (+105s)
        CombinedExposureKind.Faint,                       // 23 (+110s)
        CombinedExposureKind.Zenith,                      // 24 (+115s)
        CombinedExposureKind.Train12,                     // 25 (+120s)
        CombinedExposureKind.Clipping,                    // 26 (+125s) - 800924 descending horizon crossing
        CombinedExposureKind.Zenith,                      // 27 (+130s)
        CombinedExposureKind.Sentinel                     // 28 (+135s) - supplies final next-arrival cutoff
    ];

    internal static CombinedExposureKind KindForOrdinal(int ordinal) => Schedule[ordinal - 1];

    internal static bool IsDegraded(CombinedExposureKind kind) => kind is
        CombinedExposureKind.DegradedTimeDisabled or
        CombinedExposureKind.DegradedStaleSnapshot or
        CombinedExposureKind.DegradedMissingSnapshot or
        CombinedExposureKind.DegradedPoorClock or
        CombinedExposureKind.DegradedPoorGeometry or
        CombinedExposureKind.DegradedCausalCancellation;

    internal static bool IsCrowded(CombinedExposureKind kind) => kind is
        CombinedExposureKind.Crowded40 or
        CombinedExposureKind.Crowded48;

    internal static bool IsScoredOrdinal(int ordinal) => ordinal > WarmupCount && ordinal < CaptureCount;

    internal static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository checkout root not found.");
    }

    internal static async Task<CombinedPopulationCatalog> LoadCatalogAsync(CancellationToken token)
    {
        var root = FindRepositoryRoot();
        var orbital = Path.Combine(root, "tests", "fixtures", "orbital-prediction-v1");
        var virtualCamera = Path.Combine(orbital, "virtual-camera");
        var sixFacts = Path.Combine(virtualCamera, "snapshots", "six-facts");
        var sixManifest = await File.ReadAllBytesAsync(Path.Combine(sixFacts, "manifest.json"), token).ConfigureAwait(false);
        var sixRecords = await File.ReadAllBytesAsync(Path.Combine(sixFacts, "records.json"), token).ConfigureAwait(false);
        var sixSnapshot = OrbitalSnapshot.Parse(sixManifest, sixRecords).Snapshot
            ?? throw new InvalidDataException("Unable to parse retained six-facts orbital snapshot.");

        var eop = await File.ReadAllBytesAsync(Path.Combine(orbital, "time", "predicted-2026.finals2000A"), token).ConfigureAwait(false);
        var leap = await File.ReadAllBytesAsync(Path.Combine(orbital, "time", "leap-seconds.list"), token).ConfigureAwait(false);
        var time = OrbitalTimeData.FromFinals2000A(eop, leap);
        var model = OrbitalPredictionModel.Create(time, assumeEllipsoidalHeight: true);

        var csv = GenerateFullPopulationCsv(sixSnapshot, PopulationCount);
        var csvSha = Convert.ToHexString(SHA256.HashData(csv));
        Assert.AreEqual(FullCsvSha256, csvSha, "Generated 16,754-object CSV must match the pinned population digest.");
        var retrieved = CreateFetchResult(csv, csvSha, Epoch.AddHours(-1));
        var activeCandidate = CelesTrakGpNormalizer.CreateCandidate(retrieved);
        var active = activeCandidate.Snapshot
            ?? throw new InvalidDataException($"Active population normalization failed: {activeCandidate.RejectionReasonCode} {activeCandidate.Detail}");
        Assert.AreEqual(PopulationCount, active.ObjectIdentities.Count);
        Assert.AreEqual(ActiveManifestSha256, active.Manifest.ManifestSha256, "Active 16,754-object snapshot manifest must match the pinned digest.");

        var configuredIds = SelectConfiguredObjects(active);
        Assert.AreEqual(ConfiguredObjectCount, configuredIds.Length);
        var staleCsv = GenerateStaleSubsetCsv(active, configuredIds, Epoch.AddDays(-30));
        var staleSha = Convert.ToHexString(SHA256.HashData(staleCsv));
        var staleCandidate = CelesTrakGpNormalizer.CreateCandidate(CreateFetchResult(staleCsv, staleSha, Epoch.AddHours(-2)));
        var stale = staleCandidate.Snapshot
            ?? throw new InvalidDataException($"Stale snapshot normalization failed: {staleCandidate.RejectionReasonCode} {staleCandidate.Detail}");

        return new(active, stale, time, model, csv, csvSha, staleCsv, configuredIds);
    }

    private static OrbitalFetchResult CreateFetchResult(byte[] raw, string rawSha256, DateTimeOffset completedUtc) =>
        new(OrbitalFetchDisposition.Retrieved, 200, completedUtc.AddSeconds(-1), completedUtc, raw,
            rawSha256, raw.Length, null, null, null, "orbital.retrieved", "status=200");

    internal static byte[] GenerateFullPopulationCsv(OrbitalSnapshot retained, int count)
    {
        if (count < retained.Records.Count + TrainSize || count > PopulationCount)
            throw new ArgumentOutOfRangeException(nameof(count));
        var csv = new StringBuilder(count * 155).Append(CsvHeader).Append('\n');
        foreach (var row in retained.Records.OrderBy(static r => r.ObjectIdentity.CatalogNumber, StringComparer.Ordinal))
            AppendCsvRow(csv, row.ObjectIdentity.CatalogNumber, row.ObjectName!, row.InternationalDesignator, row.EpochUtc, row.Elements);

        var anchor = retained.RecordsFor(Iss).Single();
        for (var i = 0; i < TrainSize; i++)
        {
            var elements = anchor.Elements with
            {
                InclinationDegrees = 53,
                MeanAnomalyDegrees = (anchor.Elements.MeanAnomalyDegrees + (i - 23.5) * .23 + 360) % 360
            };
            AppendCsvRow(csv, Train[i].CatalogNumber, FormattableString.Invariant($"SYNTHETIC STARLINK TRAIN {i:D2}"), null, anchor.EpochUtc, elements);
        }

        uint state = PopulationSeed;
        double Angle()
        {
            state = unchecked(1664525 * state + 1013904223);
            return state % 360000 / 1000d;
        }

        for (var i = retained.Records.Count + TrainSize; i < count; i++)
        {
            var (shell, motion, inclination) = (i % 100) switch
            {
                < 65 => ("STARLINK", 15.06, 53.0),
                < 83 => ("POLAR LEO", 14.8, 97.6),
                < 92 => ("MID-INCLINATION LEO", 14.3, 45.0),
                < 96 => ("MEO", 2.0056, 55.0),
                _ => ("GEO", 1.0027, 1.5)
            };
            var elements = anchor.Elements with
            {
                MeanMotionRevolutionsPerDay = motion,
                InclinationDegrees = inclination,
                AscendingNodeDegrees = Angle(),
                ArgumentOfPericenterDegrees = Angle(),
                MeanAnomalyDegrees = Angle(),
                Eccentricity = .0004,
                BStarInverseEarthRadii = 0,
                MeanMotionDot = 0
            };
            var number = (800000 + i).ToString(CultureInfo.InvariantCulture);
            AppendCsvRow(csv, number, $"SYNTHETIC {shell} {number}", null, Epoch.AddHours(-2), elements);
        }
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static byte[] GenerateStaleSubsetCsv(OrbitalSnapshot active, string[] catalogNumbers, DateTimeOffset staleEpochUtc)
    {
        var csv = new StringBuilder(catalogNumbers.Length * 155).Append(CsvHeader).Append('\n');
        foreach (var number in catalogNumbers)
        {
            var row = active.RecordsFor(new("norad", number))[0];
            AppendCsvRow(csv, row.ObjectIdentity.CatalogNumber, row.ObjectName ?? $"EXPIRED {number}",
                row.InternationalDesignator, staleEpochUtc, row.Elements);
        }
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static void AppendCsvRow(StringBuilder csv, string number, string name, string? designator, DateTimeOffset epoch, OrbitalMeanElements e)
    {
        csv.Append(CultureInfo.InvariantCulture,
            $"{name},{designator},{epoch.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fffffff},{e.MeanMotionRevolutionsPerDay:R},{e.Eccentricity:R},{e.InclinationDegrees:R},{e.AscendingNodeDegrees:R},{e.ArgumentOfPericenterDegrees:R},{e.MeanAnomalyDegrees:R},{e.EphemerisType},{e.Classification},{number},{e.ElementSetNumber},{e.RevolutionNumber},{e.BStarInverseEarthRadii:R},{e.MeanMotionDot:R},{e.MeanMotionDdot:R}\n");
    }

    internal static string[] SelectConfiguredObjects(OrbitalSnapshot active)
    {
        var selected = new List<string>(ConfiguredObjectCount);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string catalogNumber)
        {
            if (seen.Add(catalogNumber))
                selected.Add(catalogNumber);
        }

        Add(Iss.CatalogNumber);
        Add(Rocket.CatalogNumber);
        foreach (var crossing in HorizonCrossings)
            Add(crossing.CatalogNumber);
        foreach (var train in Train)
            Add(train.CatalogNumber);
        foreach (var identity in active.ObjectIdentities)
        {
            if (selected.Count >= ConfiguredObjectCount) break;
            Add(identity.CatalogNumber);
        }
        return [.. selected];
    }

    internal static async Task<CameraRigConfig> LoadRigAsync(bool color, CancellationToken token)
    {
        var file = color ? "virtual-asi178mc.full.json" : "virtual-asi174.full.json";
        var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("rig").Deserialize<CameraRigConfig>(SiloJson.Options)!;
    }

    internal static OrbitalGeometryFacts CreateGeometry(CameraRigConfig rig, bool color)
    {
        var width = rig.Sensor.WidthPixels;
        var height = rig.Sensor.HeightPixels;
        int? cfaOrigin = color ? 0 : null;
        var readout = new FrameReadoutDescriptor(width, height, 0, 0, width, height, 1, 1,
            FrameBinningAlgorithm.IdentityV1, cfaOrigin, cfaOrigin);
        var projection = RigProjectionContextFactory.CreateReadoutView(RigProjectionContextFactory.CreateNative(rig), readout);
        return new(OrbitalGeometryBasis.ConfiguredRig, CameraRigProfileIdentity.ComputeSha256(rig),
            CaptureContractJson.ComputeCanonicalJsonSha256(readout), readout,
            CaptureContractJson.ComputeCanonicalJsonSha256(rig.Optics), null, null,
            OrbitalProjectionCoordinates.ReadoutView, projection,
            ProjectedSceneImageTransformV1.Identity(width, height), HorizonPolicy.GeometricHorizon);
    }

    internal static async Task<(VirtualTransientScenarioDefinition Scenario, int TotalKeyframes, int InjectedSources)> BuildOpticalScenarioAsync(
        CombinedPopulationCatalog catalog, CameraRigConfig rig, bool color, CancellationToken token)
    {
        var geometry = CreateGeometry(rig, color);
        var engine = new OrbitalPredictionEngine(catalog.Time);
        var keys = new List<List<VirtualTransientSensorKeyframe>>();
        var injectedSources = 0;

        for (var index = 0; index < CaptureCount; index++)
        {
            var ordinal = index + 1;
            var kind = KindForOrdinal(ordinal);
            if (kind is CombinedExposureKind.Warmup or CombinedExposureKind.Empty or CombinedExposureKind.Sentinel)
                continue;

            var offsetSeconds = index * Cadence.TotalSeconds;
            var interval = new OrbitalUtcInterval(Epoch.AddSeconds(offsetSeconds), Epoch.AddSeconds(offsetSeconds) + Exposure);
            var timing = new OrbitalTimingFacts(interval, OrbitalTimingBasis.Reported, null, OrbitalTimingBasis.Unknown,
                "combined-fixture", new("combined-fixture", AstrometricClockSynchronization.Synchronized, .001, null));
            var ids = kind switch
            {
                CombinedExposureKind.Crowded48 => Train,
                CombinedExposureKind.Crowded40 => Train[..40],
                CombinedExposureKind.Train12 => Train[16..28],
                CombinedExposureKind.Clipping => ordinal == 13 ? [Iss, HorizonCrossings[0]] : [Iss, HorizonCrossings[1]],
                _ => [Iss]
            };
            var prediction = await engine.PredictExposureAsync(new(
                new(OrbitalPredictionUse.Diagnostic, catalog.Active, ActivePolicy, interval, ids, Site, catalog.Model,
                    CaptureBounds with { MaximumTracks = Math.Max(ids.Length, 1) }),
                geometry, timing), token).ConfigureAwait(false);

            var frameSources = new List<(PixelPoint Start, PixelPoint End, double Flux, double StartOffset, double EndOffset)>();
            foreach (var track in prediction.Products)
            {
                if (track.Segments.Count == 0) continue;
                var segment = track.Segments[0];
                var first = track.Samples[segment.StartSampleIndex];
                var last = track.Samples[segment.StartSampleIndex + segment.SampleCount - 1];
                if (first.Pixel is not { } a || last.Pixel is not { } b) continue;
                var middle = new PixelPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                var length = double.Hypot(b.X - a.X, b.Y - a.Y);
                switch (kind)
                {
                    case CombinedExposureKind.MeteorCrossing:
                        var dx = length > 1e-3 ? 28 * (b.Y - a.Y) / length : 28;
                        var dy = length > 1e-3 ? -28 * (b.X - a.X) / length : 0;
                        frameSources.Add((Clamp(new(middle.X - dx, middle.Y - dy), rig), Clamp(new(middle.X + dx, middle.Y + dy), rig),
                            1_500_000, 0, Exposure.TotalSeconds));
                        break;
                    case CombinedExposureKind.Aircraft:
                        var ax = rig.Sensor.WidthPixels * 0.40;
                        var ay = rig.Sensor.HeightPixels * 0.40;
                        frameSources.Add((new(ax, ay), new(ax + 47, ay + 15), 1_200_000, 0, Exposure.TotalSeconds));
                        break;
                    default:
                        frameSources.Add((a, b, kind == CombinedExposureKind.Faint ? 15 : 180_000,
                            (first.Utc - interval.StartUtc).TotalSeconds,
                            (last.Utc - interval.StartUtc).TotalSeconds));
                        break;
                }
            }

            injectedSources += frameSources.Count;
            for (var j = 0; j < frameSources.Count; j++)
            {
                if (j == keys.Count) keys.Add([]);
                var (startPoint, endPoint, flux, startOff, endOff) = frameSources[j];
                var start = offsetSeconds + startOff;
                var end = Math.Max(start + 0.002, offsetSeconds + endOff);
                keys[j].Add(Key(start - .001, startPoint, 0));
                keys[j].Add(Key(start, startPoint, flux));
                keys[j].Add(Key(end, endPoint, flux));
                keys[j].Add(Key(end + .001, endPoint, 0));
            }
        }

        var scenario = new VirtualTransientScenarioDefinition
        {
            ScenarioId = color ? "combined-installed-w2" : "combined-installed-w1",
            ScenarioVersion = "1",
            Seed = PopulationSeed,
            EpochUtc = Epoch,
            TemporalSampleCount = 64,
            SensorTracks = keys.Select((points, i) => new VirtualTransientSensorTrack
            {
                PrimitiveId = FormattableString.Invariant($"combined-signal-{i:D2}"),
                Keyframes = points
            }).ToArray()
        };
        scenario.ValidateSensorBounds(rig.Sensor.WidthPixels, rig.Sensor.HeightPixels);
        return (scenario, keys.Sum(static list => list.Count), injectedSources);

        static VirtualTransientSensorKeyframe Key(double seconds, PixelPoint p, double flux) =>
            new() { OffsetSeconds = seconds, PixelX = p.X, PixelY = p.Y, ElectronsPerSecond = flux, SigmaPixels = 1.05 };

        static PixelPoint Clamp(PixelPoint p, CameraRigConfig r) =>
            new(Math.Clamp(p.X, 4, r.Sensor.WidthPixels - 5), Math.Clamp(p.Y, 4, r.Sensor.HeightPixels - 5));
    }

    internal static async Task<string> BuildConfigurationAsync(bool color, bool satellites,
        VirtualTransientScenarioDefinition scenario, IReadOnlyList<string> configuredObjects, CancellationToken token)
    {
        var file = color ? "virtual-asi178mc.full.json" : "virtual-asi174.full.json";
        var config = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token).ConfigureAwait(false))!;
        const string cadence = "00:00:05";
        const string exposure = "00:00:01";
        config["centeredExposure"] = new JsonObject
        {
            ["cameraId"] = CameraId,
            ["executionVersion"] = CenteredExposureProfile.CurrentExecutionVersion
        };
        var module = config["module"]!["options"]!;
        module["illuminationMode"] = "ControlledNight";
        module["fixedSequenceStartUtc"] = JsonSerializer.SerializeToNode(Epoch);
        module["fixedSceneUtc"] = JsonSerializer.SerializeToNode(Epoch);
        module["maximumResults"] = 16;
        module["transientScenario"] = JsonSerializer.SerializeToNode(scenario, SiloJson.Options);
        var rig = config["rig"]!["pipeline"]!;
        rig["captureInterval"] = cadence;
        rig["dayExposure"] = exposure;
        rig["nightExposure"] = exposure;
        rig["dayGain"] = 1;
        rig["nightGain"] = 1;
        var setpoint = config["schedule"]!["setpointProfiles"]![0]!;
        setpoint["captureInterval"] = cadence;
        setpoint["exposure"] = exposure;
        setpoint["gain"] = 1;

        var steps = JsonNode.Parse("""
            [
              {
                "id": "Calibration", "type": "Calibration", "order": 10, "dependsOn": ["$raw"],
                "options": { "strategy": "None" }, "publication": { "persistence": "durable-local" }
              },
              {
                "id": "ProjectedScene", "type": "ProjectedScene", "order": 15, "dependsOn": ["$raw"],
                "publication": { "persistence": "durable-local" }
              },
              {
                "id": "LocalStorage", "type": "Storage", "order": 100, "dependsOn": ["Calibration"],
                "options": { "updateLatestFrame": false }
              }
            ]
            """)!.AsArray();
        if (satellites)
        {
            steps.Add(JsonNode.Parse("""
                {
                  "id": "CadenceSatellite", "type": "CaptureSatelliteTracks", "order": 60, "dependsOn": ["$raw"],
                  "required": false, "publication": { "persistence": "durable-local" }
                }
                """));
            steps[^1]!["options"] = JsonSerializer.SerializeToNode(new CaptureSatelliteTracksOptions
            {
                CatalogNumbers = configuredObjects,
                OverrideTimeDataAvailableUtc = Epoch.AddDays(-1),
                Bounds = CaptureBounds
            }, SiloJson.Options);
            steps.Add(JsonNode.Parse("""
                {
                  "id": "CadenceSatelliteLayer", "type": "CaptureSatelliteLayer", "order": 61,
                  "dependsOn": ["CadenceSatellite"], "required": false,
                  "publication": { "persistence": "durable-local" }
                }
                """));
        }
        config["pipeline"]!["steps"] = steps;
        return config.ToJsonString();
    }

    internal static async Task<FullPopulationSurveySummary> RunFullPopulationSurveyAsync(
        OrbitalSnapshot activeSnapshot, OrbitalTimeData time, OrbitalPredictionModelFacts model,
        OrbitalGeometryFacts geometry, OrbitalTimingFacts timing, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var engine = new OrbitalPredictionEngine(time);
        var visited = 0;
        var probes = 0;
        var visibleTracks = 0;
        var clippedTracks = 0;
        var incompleteBatches = 0;
        Dictionary<string, int>? incompleteReasons = null;

        foreach (var batch in activeSnapshot.ObjectIdentities.Chunk(SurveyBatchSize))
        {
            var result = await engine.PredictExposureAsync(new(
                new(OrbitalPredictionUse.Diagnostic, activeSnapshot, ActivePolicy, timing.Exposure, batch, Site, model, SurveyBounds),
                geometry, timing), token).ConfigureAwait(false);
            visited += result.EvaluatedObjects;
            probes += result.PropagationEvaluations;
            visibleTracks += result.Products.Count;
            clippedTracks += result.Products.Count(static track => track.Segments.Any(static s =>
                s.StartReason is not OrbitalClipReason.WindowBoundary || s.EndReason is not OrbitalClipReason.WindowBoundary));
            if (result.Status != OrbitalExecutionStatus.Complete)
            {
                incompleteBatches++;
                incompleteReasons ??= new(StringComparer.Ordinal);
                var reasonKey = result.Reason.ToString();
                incompleteReasons[reasonKey] = incompleteReasons.GetValueOrDefault(reasonKey) + 1;
            }
        }

        var completed = Stopwatch.GetTimestamp();
        return new(activeSnapshot.ObjectIdentities.Count, visited, probes, visibleTracks, clippedTracks, incompleteBatches,
            started, completed, Stopwatch.GetElapsedTime(started, completed).TotalMilliseconds, incompleteReasons);
    }

    internal static string ReadHardwareDescription()
    {
        if (Environment.GetEnvironmentVariable("HVO_1395_HARDWARE") is { Length: > 0 } configured)
            return configured;
        string? cpu = null;
        const string cpuInfoPath = "/proc/cpuinfo";
        if (File.Exists(cpuInfoPath))
        {
            foreach (var line in File.ReadLines(cpuInfoPath))
            {
                if (!line.StartsWith("model name", StringComparison.Ordinal)) continue;
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon >= 0)
                {
                    cpu = line[(colon + 1)..].Trim();
                    break;
                }
            }
        }
        return FormattableString.Invariant(
            $"{cpu ?? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()} ({Environment.ProcessorCount} logical CPUs), {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
    }

    internal static long? ReadLinuxVmHwmBytes()
    {
        const string statusPath = "/proc/self/status";
        if (!File.Exists(statusPath)) return null;
        foreach (var line in File.ReadLines(statusPath))
        {
            if (!line.StartsWith("VmHWM:", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kib))
                return kib * 1024L;
        }
        return null;
    }

    internal static LatencySummary SummarizeLatencies(IEnumerable<double?> samples)
    {
        var sorted = samples.OfType<double>().Order().ToArray();
        if (sorted.Length == 0) return new(0, null, null, null);
        double At(double fraction) => sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
        return new(sorted.Length, At(.50), sorted.Length >= 20 ? At(.95) : null, sorted[^1]);
    }

    internal static bool IsCausalMiss(bool scored, bool complete, double? elapsedMs, double? nextArrivalMs) =>
        scored && (!complete || !elapsedMs.HasValue || !nextArrivalMs.HasValue ||
            elapsedMs.Value >= nextArrivalMs.Value || elapsedMs.Value >= Cadence.TotalMilliseconds);

    internal static bool IsInstalledFrameComplete(
        bool terminalObserved,
        bool rawPublished,
        bool sceneCompleted,
        bool detectionSucceeded,
        bool satellites,
        string? satelliteStatus,
        bool layerNodeCompleted,
        bool overlayVerified,
        bool requiresAssessment,
        CausalSatelliteReason? assessmentReason) =>
        terminalObserved &&
        rawPublished &&
        sceneCompleted &&
        detectionSucceeded &&
        (!satellites || (string.Equals(satelliteStatus, "Complete", StringComparison.Ordinal) &&
            layerNodeCompleted &&
            overlayVerified &&
            (!requiresAssessment || assessmentReason == CausalSatelliteReason.Compared)));

    internal static CombinedSurveyScore EvaluateCombinedWithSurvey(
        bool satellites,
        bool scored,
        bool installedComplete,
        double? installedTerminalMs,
        FullPopulationSurveySummary? survey,
        double? surveyCompleteMs,
        double? nextArrivalMs,
        int expectedPopulationCount = PopulationCount)
    {
        if (!satellites)
        {
            return new(false, false, null, false);
        }

        var surveyComplete = survey is not null &&
            expectedPopulationCount > 0 &&
            survey.Requested == expectedPopulationCount &&
            survey.Visited == expectedPopulationCount &&
            survey.IncompleteBatches == 0 &&
            surveyCompleteMs.HasValue;
        var combinedMs = surveyComplete && installedTerminalMs.HasValue
            ? Math.Max(installedTerminalMs.Value, surveyCompleteMs!.Value)
            : (double?)null;
        var completeWithSurvey = installedComplete && surveyComplete;
        var missed = IsCausalMiss(scored, completeWithSurvey, combinedMs, nextArrivalMs);
        return new(surveyComplete, completeWithSurvey, combinedMs, missed);
    }

    internal readonly record struct CombinedSurveyScore(
        bool SurveyComplete,
        bool CompleteWithSurvey,
        double? CombinedWithSurveyMs,
        bool MissedCombinedWithSurvey);

    internal static async Task<string> WriteJsonAsync<T>(string path, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, EvidenceJson);
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
        return ProcessingIdentity.ComputePayloadSha256(bytes);
    }

    internal static Task WriteChecksumsAsync(string root, CancellationToken token)
    {
        var destination = Path.Combine(root, "SHA256SUMS");
        var lines = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, destination, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(path => $"{HashFile(path)}  {Path.GetRelativePath(root, path)}")
            .ToArray();
        return File.WriteAllLinesAsync(destination, lines, token);
    }

    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal sealed record CombinedPopulationCatalog(
        OrbitalSnapshot Active,
        OrbitalSnapshot Stale,
        OrbitalTimeData Time,
        OrbitalPredictionModelFacts Model,
        byte[] ActiveCsv,
        string ActiveCsvSha256,
        byte[] StaleCsv,
        string[] ConfiguredObjects);

    internal sealed record FullPopulationSurveySummary(
        int Requested,
        int Visited,
        int PropagationEvaluations,
        int VisibleTracks,
        int ClippedTracks,
        int IncompleteBatches,
        long StartedTimestamp,
        long CompletedTimestamp,
        double DurationMs,
        IReadOnlyDictionary<string, int>? IncompleteBatchReasons = null);

    internal sealed record LatencySummary(int Count, double? P50Ms, double? P95Ms, double? MaxMs);

    internal sealed record ContentionJobRecord(string Kind, double StartOffsetMs, double EndOffsetMs, double DurationMs, string Outcome);

    internal sealed class CombinedClock : TimeProvider
    {
        private long startedTimestamp;
        private int running;
        private readonly AsyncLocal<DateTimeOffset?> fixtureOverride = new();

        public void Start()
        {
            Volatile.Write(ref startedTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref running, 1);
        }

        public async Task<T> AtFixtureTimeAsync<T>(DateTimeOffset utc, Func<Task<T>> action)
        {
            var prior = fixtureOverride.Value;
            fixtureOverride.Value = utc;
            try { return await action().ConfigureAwait(false); }
            finally { fixtureOverride.Value = prior; }
        }

        public override DateTimeOffset GetUtcNow()
        {
            if (fixtureOverride.Value is { } pinned) return pinned;
            if (Volatile.Read(ref running) == 0) return Epoch;
            return Epoch + Stopwatch.GetElapsedTime(Volatile.Read(ref startedTimestamp));
        }
    }

    internal sealed class CombinedCameraFactory(CameraModuleFactory factory, SiloStockStoreTests.SustainedArrivals arrivals)
        : ICameraModuleFactory
    {
        public ICameraModule Create(string moduleType) =>
            new CombinedCameraModule((VirtualSkyCameraModule)factory.Create(moduleType), arrivals);
    }

    internal sealed class CombinedCameraModule(VirtualSkyCameraModule camera, SiloStockStoreTests.SustainedArrivals arrivals)
        : ICameraModule, ICameraBoundExposureCapture, ICameraSetpointController, ICameraSimulatedSkyRegime
    {
        public string Id => camera.Id;
        public string DisplayName => camera.DisplayName;
        public string ModuleType => camera.ModuleType;
        public CameraModuleCapabilities Capabilities => camera.Capabilities;
        public bool EnforcesBoundStartLimit => camera.EnforcesBoundStartLimit;
        public CaptureSolarRegime? SimulatedSolarRegime => ((ICameraSimulatedSkyRegime)camera).SimulatedSolarRegime;
        public Task InitializeAsync(CameraModuleConfig config, CancellationToken cancellationToken) =>
            camera.InitializeAsync(config, cancellationToken);
        public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken) =>
            camera.CaptureAsync(request, cancellationToken);
        public ValueTask<DateTimeOffset> ApplySetpointAsync(CaptureSetpoint setpoint, CancellationToken cancellationToken) =>
            camera.ApplySetpointAsync(setpoint, cancellationToken);
        public ValueTask DisposeAsync() => camera.DisposeAsync();

        public async Task<CaptureResult> CaptureBoundAsync(ExposureAttemptKey attempt, CaptureRequest request, CancellationToken cancellationToken)
        {
            if (attempt.Ordinal > CaptureCount)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            var result = await camera.CaptureBoundAsync(attempt, request, cancellationToken).ConfigureAwait(false);
            var available = Stopwatch.GetTimestamp();
            Assert.IsNotNull(result.Frame);
            Assert.IsNotNull(result.AcquisitionTiming);
            arrivals.Record(new(checked((int)attempt.Ordinal), available, result.AcquisitionTiming));
            return result;
        }
    }

    internal sealed class CombinedOrbitalTimeSource(OrbitalTimeData time, Func<DateTimeOffset, int?> ordinalForExposure)
        : ICameraAgentOrbitalTimeSource
    {
        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CameraAgentOrbitalTimeResolution(
                CameraAgentOrbitalTimeDataSource.Override, CameraAgentOrbitalTimeDataProblem.None, time));

        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(OrbitalUtcInterval window, CancellationToken cancellationToken)
        {
            var ordinal = ordinalForExposure(window.StartUtc);
            if (ordinal is { } ord && KindForOrdinal(ord) == CombinedExposureKind.DegradedTimeDisabled)
            {
                return ValueTask.FromResult(new CameraAgentOrbitalTimeResolution(
                    CameraAgentOrbitalTimeDataSource.Override, CameraAgentOrbitalTimeDataProblem.Disabled, null));
            }
            return ValueTask.FromResult(new CameraAgentOrbitalTimeResolution(
                CameraAgentOrbitalTimeDataSource.Override, CameraAgentOrbitalTimeDataProblem.None, time));
        }
    }

    internal sealed class CombinedSnapshotReader(
        OrbitalSnapshotReader inner,
        string staleManifestSha256,
        string journalPath,
        AsyncLocal<bool> inExternalCaller)
        : IOrbitalSnapshotReader
    {
        private readonly string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = journalPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 2
        }.ToString();

        public async ValueTask<OrbitalSnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
        {
            if (!inExternalCaller.Value)
            {
                var ordinal = await ReadActiveStandardOrdinalAsync(cancellationToken).ConfigureAwait(false);
                if (ordinal is >= 1 and <= CaptureCount)
                {
                    var kind = KindForOrdinal(ordinal.Value);
                    if (kind == CombinedExposureKind.DegradedStaleSnapshot)
                        return await inner.ReadExactAsync(staleManifestSha256, cancellationToken).ConfigureAwait(false);
                    if (kind == CombinedExposureKind.DegradedMissingSnapshot)
                        return OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.NoActiveSnapshot);
                }
            }
            return await inner.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<OrbitalSnapshotReadResult> ReadExactAsync(string snapshotSha256, CancellationToken cancellationToken) =>
            inner.ReadExactAsync(snapshotSha256, cancellationToken);

        private async ValueTask<int?> ReadActiveStandardOrdinalAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(journalPath)) return null;
            try
            {
                using var connection = new SqliteConnection(connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT raw.capture_sequence
                    FROM capture_lane_work lane
                    JOIN raw_captures raw USING (raw_capture_row_id)
                    WHERE lane.lane_name = 'standard' AND lane.state = 'leased'
                    ORDER BY raw.capture_sequence DESC
                    LIMIT 1;
                    """;
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                return null;
            }
        }
    }

    internal sealed class CombinedCausalReader(RetainedCausalSatelliteInputReader inner, Func<DateTimeOffset, int?> ordinalForExposure)
        : ICausalSatelliteInputReader
    {
        private long cancelledReadTicks;

        public TimeSpan CancelledReadDuration => TimeSpan.FromTicks(Interlocked.Read(ref cancelledReadTicks));

        public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            var ordinal = ordinalForExposure(capture.Exposure.StartUtc);
            if (ordinal is { } ord && KindForOrdinal(ord) == CombinedExposureKind.DegradedCausalCancellation)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref cancelledReadTicks, Stopwatch.GetElapsedTime(started).Ticks);
                    throw;
                }
            }
            return await inner.ReadAsync(capture, cancellationToken, waitingPin, cache).ConfigureAwait(false);
        }
    }

    internal sealed class CombinedAstrometryService(SqliteRawCaptureJournal journal, Func<ProjectionContext> projection)
        : ICameraAgentRetainedAstrometryService
    {
        public async ValueTask<CameraAgentRetainedAstrometry> GetAsync(Guid captureId, CancellationToken cancellationToken)
        {
            var entry = (await journal.ReadAllAsync(cancellationToken).ConfigureAwait(false)).Single(row => row.CaptureId == captureId);
            var descriptor = SiloStockStoreTests.CadenceDescriptor(entry);
            var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
            var ordinal = checked((int)entry.CaptureSequence);
            var kind = ordinal is >= 1 and <= CaptureCount ? KindForOrdinal(ordinal) : CombinedExposureKind.Zenith;
            var geometry = projection();
            var calibration = new AstrometricCalibration(geometry, "installed-combined-fit-fixture", capture.MeasuredLayoutSha256);
            var frame = new AstrometricFrameContext(captureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
                CaptureContractJson.ComputeCanonicalJsonSha256(Site), Site, capture.Exposure.StartUtc,
                capture.Exposure.EndUtc, "combined-centroids-v1", calibration.IdentitySha256);
            var projector = ProjectorFactory.Create(geometry);
            var stars = new List<CelestialCatalogObject>();
            var detections = new List<AstrometricDetection>();
            for (var i = 0; i < 32; i++)
            {
                var direction = new AltAzPoint(10 + (i * 37 % 72), i * 137.507764 % 360);
                var point = projector.Project(direction);
                Assert.IsNotNull(point);
                var equatorial = CoordinateTransforms.HorizontalToEquatorial(direction, frame.MidpointUtc,
                    Site.LatitudeDegrees, Site.LongitudeDegrees);
                var star = EquatorialPrecession.PrecessToJ2000(equatorial, frame.MidpointUtc);
                var name = FormattableString.Invariant($"combined-star-{i:D2}");
                stars.Add(new(name, name, star.RightAscensionHours, star.DeclinationDegrees, 2 + .1 * i));
                detections.Add(new(i, point.Value, 1000 - i * 15));
            }
            var package = new AstrometricCatalogProvenance("installed-combined-fit", "1", "fixture", "unspecified");
            var catalog = new AstrometricCatalogData(new(package.CatalogId, "1", new Uri("https://example.test/catalog"),
                CaptureContractJson.ComputeCanonicalJsonSha256(stars), "synthetic", "1"), stars, true, 7, provenance: package);
            var options = new AstrometricSolverOptions(MaximumCatalogMagnitude: 7);
            var fit = AstrometricSolver.Solve(frame, calibration, catalog, detections, options, cancellationToken);
            Assert.IsTrue(fit.Assessment.HasMeasuredMapping, $"{fit.Assessment.Reason}");

            var clockFacts = kind == CombinedExposureKind.DegradedPoorClock
                ? new AstrometricClockFacts("combined-fixture", AstrometricClockSynchronization.Synchronized, .5, null)
                : new AstrometricClockFacts("combined-fixture", AstrometricClockSynchronization.Synchronized, .001, null);
            AstrometricPixelCovariance[] covariances = kind == CombinedExposureKind.DegradedPoorGeometry
                ? []
                : detections.Select(static d => new AstrometricPixelCovariance(d.Index, .04, 0, .04)).ToArray();

            var uncertainty = AstrometricUncertaintyEstimator.Estimate(calibration, catalog, options, fit, detections,
                covariances, clockFacts, descriptor.Layout.Readout, options: new(SystematicPixelSigma: .08), cancellationToken: cancellationToken);
            var quality = fit.Assessment.Quality!;
            var residuals = new MeasuredAstrometryResidualSummaryV1(fit.Associations.Count,
                fit.Associations.Where(static item => !item.Verification).Select(static item => item.DetectionIndex).Order().ToArray(),
                fit.Associations.Where(static item => item.Verification).Select(static item => item.DetectionIndex).Order().ToArray(),
                [], quality.FittingRmsPixels, quality.VerificationRmsPixels, fit.Associations.Max(static item => item.ResidualPixels),
                null, "available", fit.Associations);
            var pin = calibration.IdentitySha256;
            var solution = new MeasuredAstrometrySolutionV1(MeasuredAstrometrySolutionV1.CurrentSchemaVersion,
                pin, capture.DescriptorSha256, capture.RawArtifactId, pin, pin, pin, capture.MeasuredLayoutSha256, package,
                fit.Assessment, residuals, uncertainty, uncertainty.ReasonCode);
            return new(captureId, "Available", "measured-fit-fixture", Solution: solution)
            {
                Mapping = new AstrometricMapping(calibration, fit.Assessment)
            };
        }
    }

    internal sealed class GatedOrbitalRefreshHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("rate-limited-fixture")
            };
        }
    }

    internal sealed class OfflineSpaceWeatherHandler : HttpMessageHandler
    {
        private static readonly DateTimeOffset ExpiresUtc = new(2026, 10, 21, 0, 0, 0, TimeSpan.Zero);
        private const string WatchGroup = "WATA20/1131";
        private const string OperatorName = "combined-cadence-operator";
        private readonly byte[] firstWatch;
        private readonly Dictionary<Uri, (SwpcProduct Product, byte[] Body)> products;
        private int alertsCalls;
        private int totalCalls;

        public OfflineSpaceWeatherHandler()
        {
            var pack = Path.Combine(FindRepositoryRoot(), "tests", "fixtures", "space-weather", "swpc-v1");
            using var scenario = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(pack, "scenarios", "s08-watch-replacement-and-escalation.json")));
            firstWatch = Encoding.UTF8.GetBytes(scenario.RootElement.GetProperty("steps")[0].GetProperty("response").GetProperty("body").GetString()!);
            products = Enum.GetValues<SwpcProduct>().ToDictionary(SwpcSource.RequestUri, product =>
                (product, File.ReadAllBytes(Path.Combine(pack, "capture-20261019T1857Z", Path.GetFileName(SwpcSource.RequestUri(product).AbsolutePath)))));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (product, recorded) = products[request.RequestUri!];
            var body = product == SwpcProduct.Alerts && Interlocked.Increment(ref alertsCalls) == 1 ? firstWatch : recorded;
            Interlocked.Increment(ref totalCalls);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(SwpcSource.MediaType(product));
            return Task.FromResult(response);
        }

        public Task RunStepAsync(int ordinal, SpaceWeatherRefreshJob refreshJob, SpaceWeatherOperations operations,
            CombinedClock clock, Func<string, Func<Task<string>>, Task> recordJob, CancellationToken token)
        {
            return ordinal switch
            {
                3 => recordJob("space-weather-refresh", () => clock.AtFixtureTimeAsync(ExpiresUtc.AddMinutes(-4), () => RefreshAsync(false))),
                7 => recordJob("space-weather-notice-update", () => clock.AtFixtureTimeAsync(ExpiresUtc.AddMinutes(-1), () => RefreshAsync(true))),
                10 => recordJob("space-weather-notice-ack", () => clock.AtFixtureTimeAsync(ExpiresUtc.AddSeconds(-30), async () =>
                {
                    var result = await operations.AcknowledgeAsync(WatchGroup, OperatorName, "combined-watch-ack", token).ConfigureAwait(false);
                    Assert.AreEqual(SpaceWeatherOperations.Disposition.Applied, result.Disposition, result.ReasonCode);
                    var active = await ReadNoticeAsync("active", WatchGroup).ConfigureAwait(false);
                    Assert.AreEqual(OperatorName, active.Acknowledgement?.Operator);
                    return $"{WatchGroup}/active/acknowledged";
                })),
                14 => recordJob("space-weather-notice-expiry", () => clock.AtFixtureTimeAsync(ExpiresUtc, async () =>
                {
                    var expired = await ReadNoticeAsync("recent", WatchGroup).ConfigureAwait(false);
                    Assert.AreEqual("expired", expired.EndReason);
                    Assert.AreEqual(ExpiresUtc, expired.UntilUtc);
                    return $"{WatchGroup}/recent/expired";
                })),
                _ => Task.CompletedTask
            };

            async Task<string> RefreshAsync(bool update)
            {
                var result = await refreshJob.ExecuteAsync(update ? "combined-swpc-update" : "combined-swpc-cold",
                    SwpcAttemptTrigger.Scheduled, clock.GetUtcNow(), token).ConfigureAwait(false);
                Assert.AreEqual(LocalAutomationRunOutcome.Succeeded, result.Outcome, result.Detail);
                Assert.AreEqual(update ? 5 : 4, Volatile.Read(ref totalCalls), result.Detail);
                var notice = await ReadNoticeAsync("active", update ? WatchGroup : "WATA20/1130").ConfigureAwait(false);
                return $"{result.Detail}; {notice.Group}/active; HTTP={(update ? 1 : 4)}";
            }

            async Task<SpaceWeatherOperations.Notice> ReadNoticeAsync(string state, string group)
            {
                string? cursor = null;
                do
                {
                    var page = await operations.GetNoticesAsync(state, cursor, 50, token).ConfigureAwait(false);
                    if (page.Notices.SingleOrDefault(item => item.Group == group) is { } notice) return notice;
                    cursor = page.NextCursor;
                } while (cursor is not null);
                throw new AssertFailedException($"Missing {state} space-weather notice {group}.");
            }
        }
    }
}
