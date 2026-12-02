using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatellitePopulationFixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal enum PopulationCase { Warmup, Zenith, Population, Train, MeteorCrossing, Aircraft, Empty, Stale, Missing, PoorClock, PoorGeometry, Clipping, Faint }
internal enum OpticalSource { Satellite, Meteor, Aircraft }
internal sealed record OpticalTruth(OpticalSource Source, string? CatalogNumber, PixelPoint Start, PixelPoint End, double ElectronsPerSecond,
    double StartOffsetSeconds = 0, double EndOffsetSeconds = 1);
internal sealed record PopulationObservation(Guid Id, PixelPoint? Start, PixelPoint? End, CausalSatelliteDisposition? Disposition, string? CatalogNumber);
internal sealed record PopulationScore(int OpticalSources, int Detected, int MissedDetections, int Satellites, int CorrectSatelliteMatches,
    int MissedSatelliteMatches, int FalseSatelliteMatches, int UnassignedDetections);

/// <summary>Private optical labels are consumed only by the post-run scorer. The camera sees anonymous charge primitives.</summary>
internal static class SatellitePopulationScene
{
    internal const int Warmup = 2;
    internal const int Cycles = 2;
    internal const double EndpointTolerance = 6; // Source pixels, either orientation.
    internal static readonly PopulationCase[] Cycle = [PopulationCase.Zenith, PopulationCase.Population, PopulationCase.Population,
        PopulationCase.Train, PopulationCase.MeteorCrossing, PopulationCase.Aircraft, PopulationCase.Empty, PopulationCase.Stale,
        PopulationCase.Missing, PopulationCase.PoorClock, PopulationCase.Clipping, PopulationCase.PoorGeometry, PopulationCase.Faint];
    internal static int Frames => Warmup + Cycles * Cycle.Length;
    internal static PopulationCase Case(int index) => index < Warmup ? PopulationCase.Warmup : Cycle[(index - Warmup) % Cycle.Length];

    internal static CameraModuleConfig Configuration(VirtualTransientScenarioDefinition? optical = null)
    {
        using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "virtual-asi174.full.json")));
        var rig = file.RootElement.GetProperty("rig").Deserialize<CameraRigConfig>(SatelliteCadenceHarness.EvidenceJson)!;
        var options = JsonNode.Parse(file.RootElement.GetProperty("module").GetProperty("options").GetRawText())!.AsObject();
        options["fixedSequenceStartUtc"] = Epoch;
        options["fixedSceneUtc"] = Epoch;
        options["illuminationMode"] = "ControlledNight";
        if (optical is not null) options["transientScenario"] = JsonSerializer.SerializeToNode(optical, SatelliteCadenceHarness.EvidenceJson);
        return new(new(Site.LatitudeDegrees, Site.LongitudeDegrees, Site.ElevationMeters, "UTC"),
            new("VirtualSky", JsonSerializer.SerializeToElement(options)),
            rig with { Pipeline = new(Cadence, Exposure, Exposure, 1, 1) }, CapturePipelineConfig.Empty, "population-cadence");
    }

    internal static async Task<(VirtualTransientScenarioDefinition Camera, OpticalTruth[][] Sidecar)> CreateAsync(
        SatellitePopulationFixture fixture, CancellationToken token)
    {
        var rig = Configuration().Rig;
        var width = rig.Sensor.WidthPixels;
        var height = rig.Sensor.HeightPixels;
        var geometry = Geometry(rig, new(width, height, 0, 0, width, height, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null));
        var keys = new List<List<VirtualTransientSensorKeyframe>>();
        var truth = new OpticalTruth[Frames][];
        for (var i = 0; i < Frames; i++)
        {
            var kind = Case(i);
            var seconds = i * Cadence.TotalSeconds;
            var sources = new List<OpticalTruth>();
            if (kind is not (PopulationCase.Warmup or PopulationCase.Empty))
            {
                var ids = kind switch
                {
                    PopulationCase.Population => Train[..40],
                    PopulationCase.Train => Train[16..28],
                    PopulationCase.Clipping => [Iss, HorizonCrossings[(i - Warmup) / Cycle.Length]],
                    _ => [Iss]
                };
                var prediction = await fixture.PredictAsync(geometry, Timing(Epoch.AddSeconds(seconds)), ids,
                    Bounds with { MaximumTracks = ids.Length }, token).ConfigureAwait(false);
                Assert.AreEqual(ids.Length, prediction.Products.Count, "Each optical source needs a projected track.");
                foreach (var track in prediction.Products)
                {
                    var segment = track.Segments.Single();
                    var first = track.Samples[segment.StartSampleIndex];
                    var last = track.Samples[segment.StartSampleIndex + segment.SampleCount - 1];
                    var a = first.Pixel!.Value;
                    var b = last.Pixel!.Value;
                    var middle = new PixelPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                    var length = double.Hypot(b.X - a.X, b.Y - a.Y);
                    switch (kind)
                    {
                        case PopulationCase.MeteorCrossing:
                            // The actual meteor crosses the catalogued track transversely; the satellite is optically dark here.
                            var dx = 28 * (b.Y - a.Y) / length;
                            var dy = -28 * (b.X - a.X) / length;
                            sources.Add(new(OpticalSource.Meteor, null, new(middle.X - dx, middle.Y - dy),
                                new(middle.X + dx, middle.Y + dy), 1_500_000));
                            break;
                        case PopulationCase.Aircraft:
                            sources.Add(new(OpticalSource.Aircraft, null, new(780, 480), new(827, 495), 1_200_000));
                            break;
                        default:
                            sources.Add(new(OpticalSource.Satellite, track.Lineage.ObjectIdentity.CatalogNumber, a, b,
                                kind == PopulationCase.Faint ? 15 : 180_000, (first.Utc - track.RequestedInterval.StartUtc).TotalSeconds,
                                (last.Utc - track.RequestedInterval.StartUtc).TotalSeconds));
                            break;
                    }
                }
            }
            truth[i] = [.. sources];
            for (var j = 0; j < sources.Count; j++)
            {
                if (j == keys.Count) keys.Add([]);
                var source = sources[j];
                var start = seconds + source.StartOffsetSeconds;
                var end = seconds + source.EndOffsetSeconds;
                keys[j].Add(Key(start - .001, source.Start, 0));
                keys[j].Add(Key(start, source.Start, source.ElectronsPerSecond));
                keys[j].Add(Key(end, source.End, source.ElectronsPerSecond));
                keys[j].Add(Key(end + .001, source.End, 0));
            }
        }
        var camera = new VirtualTransientScenarioDefinition
        {
            ScenarioId = "population-optics",
            ScenarioVersion = "1",
            Seed = Seed,
            EpochUtc = Epoch,
            TemporalSampleCount = 64,
            SensorTracks = keys.Select((points, i) => new VirtualTransientSensorTrack
            {
                PrimitiveId = FormattableString.Invariant($"signal-{i:D2}"),
                Keyframes = points
            }).ToArray()
        };
        camera.Validate();
        return (camera, truth);

        static VirtualTransientSensorKeyframe Key(double seconds, PixelPoint p, double flux) =>
            new() { OffsetSeconds = seconds, PixelX = p.X, PixelY = p.Y, ElectronsPerSecond = flux, SigmaPixels = 1.05 };
    }

    internal static PopulationScore Score(IReadOnlyList<OpticalTruth> truth, IReadOnlyList<PopulationObservation> observed)
    {
        // Streaks are unoriented. A shared midpoint alone gives no credit for a crossing.
        var edges = from t in Enumerable.Range(0, truth.Count)
                    from o in Enumerable.Range(0, observed.Count)
                    where observed[o] is { Start: not null, End: not null }
                    let a = observed[o].Start!.Value
                    let b = observed[o].End!.Value
                    let error = Math.Min(Math.Max(Distance(truth[t].Start, a), Distance(truth[t].End, b)),
                        Math.Max(Distance(truth[t].Start, b), Distance(truth[t].End, a)))
                    where error <= EndpointTolerance
                    orderby error, t, o
                    select (t, o);
        var usedTruth = new HashSet<int>();
        var usedObserved = new HashSet<int>();
        var correct = 0;
        foreach (var (t, o) in edges)
        {
            if (usedTruth.Contains(t) || usedObserved.Contains(o)) continue;
            usedTruth.Add(t);
            usedObserved.Add(o);
            if (truth[t].Source == OpticalSource.Satellite && observed[o].Disposition == CausalSatelliteDisposition.LikelySatellite &&
                truth[t].CatalogNumber == observed[o].CatalogNumber) correct++;
        }
        var satellites = truth.Count(t => t.Source == OpticalSource.Satellite);
        return new(truth.Count, usedTruth.Count, truth.Count - usedTruth.Count, satellites, correct, satellites - correct,
            observed.Count(o => o.Disposition == CausalSatelliteDisposition.LikelySatellite) - correct, observed.Count - usedObserved.Count);

        static double Distance(PixelPoint a, PixelPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
    }
}
