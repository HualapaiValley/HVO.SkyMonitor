using System.Globalization;
using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal sealed class SatellitePopulationFixture
{
    internal const int Seed = 139504;
    internal const string FullCsvSha256 = "443DF54307EFFEBEC65171D0FE2A256282B9E0FF8E1A66337EE4CDD19FB9B102";
    internal const int Population = OrbitalPerformanceWorkload.RecordCount;
    internal const int TrainSize = 48;
    internal const int SurveyBatch = 128;
    internal static readonly TimeSpan Cadence = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Exposure = TimeSpan.FromSeconds(1);
    internal static readonly DateTimeOffset Epoch = new DateTimeOffset(2026, 10, 20, 13, 3, 32, TimeSpan.Zero).AddTicks(2876740);
    // Subsatellite point of the retained ISS track at 13:03:42.287674 UTC.
    internal static readonly ObserverLocation Site = new(47.4527207341, -126.1184162231, 50);
    internal static readonly OrbitalObjectIdentity Iss = new("norad", "25544");
    internal static readonly OrbitalObjectIdentity Vanguard = new("norad", "5");
    // Frozen descending horizon crossings in the two clipping shutters of the generated catalog.
    internal static readonly OrbitalObjectIdentity[] HorizonCrossings = [new("norad", "806824"), new("norad", "800924")];
    internal static readonly OrbitalObjectIdentity Rocket = new("norad", "25160");
    internal static readonly OrbitalObjectIdentity[] Train = Enumerable.Range(0, TrainSize)
        .Select(i => new OrbitalObjectIdentity("norad", (700000 + i).ToString(CultureInfo.InvariantCulture))).ToArray();
    internal static readonly OrbitalQueryBounds Bounds = new(256, 5, 100_000, CaptureOrbitalPredictionInput.MaximumTracks, 1, 8192, 10000, 1, .1);
    internal static readonly TransientCandidateExtractionOptionsV1 ExtractionOptions =
        TransientCandidateExtractionProfiles.EdgeV1 with { MaximumCandidates = TransientCandidateExtractionProfiles.MaximumCrowdedCandidates };
    internal static readonly AstrometricClockFacts Clock = new("population-fixture", AstrometricClockSynchronization.Synchronized, .001, null);
    internal CaptureOrbitalPredictionFixture Nominal { get; } = new();
    internal OrbitalSnapshot Active { get; }
    internal OrbitalSnapshot Historical { get; }
    internal byte[] Csv { get; }

    internal SatellitePopulationFixture(int count)
    {
        Csv = GenerateCsv(Nominal.Snapshot, count);
        var candidate = CelesTrakGpNormalizer.CreateCandidate(CelesTrakGpTestData.Retrieved(Csv, Epoch.AddHours(-1),
            entityTag: null, lastModified: null));
        Active = candidate.Snapshot ?? throw new InvalidDataException(candidate.RejectionReasonCode + " " + candidate.Detail);
        // This separately retained historical verification object has its own source and epoch.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HVO.SkyMonitor.v9.slnx"))) root = root.Parent;
        var path = Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Source checkout required."),
            "tests/fixtures/orbital-prediction-v1/virtual-camera/snapshots/inactive");
        Historical = OrbitalSnapshot.Parse(File.ReadAllBytes(Path.Combine(path, "manifest.json")),
            File.ReadAllBytes(Path.Combine(path, "records.json"))).Snapshot!;
    }

    internal static byte[] GenerateCsv(OrbitalSnapshot retained, int count)
    {
        if (count < retained.Records.Count + TrainSize || count > Population) throw new ArgumentOutOfRangeException(nameof(count));
        var csv = new StringBuilder(count * 155).Append(CelesTrakGpTestData.CsvHeader).Append('\n');
        foreach (var row in retained.Records.OrderBy(r => r.ObjectIdentity.CatalogNumber, StringComparer.Ordinal))
            Append(row.ObjectIdentity.CatalogNumber, row.ObjectName!, row.InternationalDesignator, row.EpochUtc, row.Elements);

        var anchor = retained.RecordsFor(Iss).Single();
        for (var i = 0; i < TrainSize; i++)
        {
            var elements = anchor.Elements with
            {
                InclinationDegrees = 53,
                MeanAnomalyDegrees = (anchor.Elements.MeanAnomalyDegrees + (i - 23.5) * .23 + 360) % 360
            };
            Append(Train[i].CatalogNumber, FormattableString.Invariant($"SYNTHETIC STARLINK TRAIN {i:D2}"), null, anchor.EpochUtc, elements);
        }

        // Integer LCG, integer angular grids and invariant formatting pin the bytes across platforms.
        uint state = Seed;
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
            Append(number, $"SYNTHETIC {shell} {number}", null, Epoch.AddHours(-2), elements);
        }
        return Encoding.UTF8.GetBytes(csv.ToString());

        void Append(string number, string name, string? designator, DateTimeOffset epoch, OrbitalMeanElements e)
        {
            csv.Append(CultureInfo.InvariantCulture,
                $"{name},{designator},{epoch.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fffffff},{e.MeanMotionRevolutionsPerDay:R},{e.Eccentricity:R},{e.InclinationDegrees:R},{e.AscendingNodeDegrees:R},{e.ArgumentOfPericenterDegrees:R},{e.MeanAnomalyDegrees:R},{e.EphemerisType},{e.Classification},{number},{e.ElementSetNumber},{e.RevolutionNumber},{e.BStarInverseEarthRadii:R},{e.MeanMotionDot:R},{e.MeanMotionDdot:R}\n");
        }
    }

    internal static OrbitalGeometryFacts Geometry(CameraRigConfig rig, FrameReadoutDescriptor readout) =>
        new(OrbitalGeometryBasis.ConfiguredRig, CameraRigProfileIdentity.ComputeSha256(rig),
            CaptureContractJson.ComputeCanonicalJsonSha256(readout), readout, CaptureContractJson.ComputeCanonicalJsonSha256(rig.Optics),
            null, null, OrbitalProjectionCoordinates.ReadoutView, RigProjectionContextFactory.Create(rig),
            ProjectedSceneImageTransformV1.Identity(rig.Sensor.WidthPixels, rig.Sensor.HeightPixels), HorizonPolicy.GeometricHorizon);

    internal static OrbitalTimingFacts Timing(DateTimeOffset start) =>
        new(new(start, start + Exposure), OrbitalTimingBasis.Reported, null, OrbitalTimingBasis.Unknown, "fixture-shutter", Clock);

    internal ValueTask<OrbitalPredictionResult<OrbitalExposureTrackV1>> PredictAsync(OrbitalGeometryFacts geometry, OrbitalTimingFacts timing,
        IEnumerable<OrbitalObjectIdentity> ids, OrbitalQueryBounds bounds, CancellationToken token) =>
        new OrbitalPredictionEngine(Nominal.Time).PredictExposureAsync(new(new(OrbitalPredictionUse.Diagnostic, Active,
            Nominal.Policy, timing.Exposure, ids, Site, Nominal.Track.Model, bounds), geometry, timing), token);

    // Every identity enters the shutter solver, even after the capture-layer cap has been reached.
    // Each batch can return one track per requested object. Retain counts rather than thousands of overlays.
    internal async Task<Survey> SurveyAsync(OrbitalGeometryFacts geometry, OrbitalTimingFacts timing, CancellationToken token)
    {
        var visited = 0;
        var tracks = 0;
        var probes = 0;
        var clipped = new List<OrbitalObjectIdentity>();
        var failures = new Dictionary<OrbitalPredictionReason, int>();
        foreach (var batch in Active.ObjectIdentities.Chunk(SurveyBatch))
        {
            var result = await PredictAsync(geometry, timing, batch, Bounds with { MaximumTracks = SurveyBatch }, token).ConfigureAwait(false);
            visited += result.EvaluatedObjects;
            probes += result.PropagationEvaluations;
            tracks += result.Products.Count;
            clipped.AddRange(result.Products.Where(IsClipped).Select(t => t.Lineage.ObjectIdentity));
            if (result.Status != OrbitalExecutionStatus.Complete)
                failures[result.Reason] = failures.GetValueOrDefault(result.Reason) + 1;
        }
        return new(Active.ObjectIdentities.Count, visited, probes, tracks, clipped, failures);
    }

    internal static bool IsClipped(OrbitalExposureTrackV1 track) => track.Segments.Any(s =>
        s.StartReason is not OrbitalClipReason.WindowBoundary || s.EndReason is not OrbitalClipReason.WindowBoundary);

    internal sealed record Survey(int Requested, int Visited, int PropagationEvaluations, int Tracks,
        IReadOnlyList<OrbitalObjectIdentity> Clipped, IReadOnlyDictionary<OrbitalPredictionReason, int> IncompleteBatches);
}
