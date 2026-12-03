using System.Buffers.Binary;
using System.Globalization;
using System.Xml.Linq;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceAccuracy1395Fixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

[TestClass]
[TestCategory("Unit")]
[TestProperty(CameraAgentTestAreas.PropertyName, CameraAgentTestAreas.CaptureProcessing)]
[TestProperty("Qualification", "SatelliteCadenceAccuracy")]
public sealed class SatelliteCadenceAccuracy1395Tests
{
    private const string FrozenCohortSha256 = "0B0F91640CEC1AB71EDF7853532AC5A529C3F2ABE309F578B7188D835B98EE86";
    private const string RawPgmSha256 = "DC3264F7C2A315789618F7DA6C8106062C91B9DC04343EE2AC34062E88263440";
    private const string Representative = "meteor-transverse";
    private const double EndpointPixels = 6;
    private static readonly Thresholds FrozenThresholds = new(12, 6, 0, 0);
    private static readonly string[] ArtifactNames = ["raw.pgm", "detection.svg", "prediction.svg", "combined.svg"];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void CohortAndAcceptanceThresholdsAreFrozen()
    {
        var scenes = Cohort();
        var hash = CohortHash(scenes);
        TestContext.WriteLine($"Cohort SHA-256 {hash}");
        Assert.AreEqual(FrozenCohortSha256, hash);
        Assert.HasCount(14, scenes);
        Assert.HasCount(scenes.Count, scenes.Select(s => s.Name).Distinct(StringComparer.Ordinal));
        Assert.HasCount(scenes.Count, scenes.Select(s => s.Start).Distinct());
        var sources = scenes.SelectMany(s => s.Truth).ToArray();
        Assert.HasCount(14, sources);
        Assert.HasCount(8, sources.Where(IsNominal));
        Assert.HasCount(1, sources.Where(t => t.Kind == Signal.Faint));
        Assert.HasCount(1, sources.Where(t => t.Kind == Signal.Clipped));
        Assert.HasCount(2, sources.Where(t => t.Kind == Signal.Meteor));
        Assert.HasCount(2, sources.Where(t => t.Kind == Signal.Aircraft));
        Assert.HasCount(2, scenes.Where(s => s.Truth.Count == 0));
        Assert.IsTrue(scenes.All(s => s.PredictionTargets.Count <= 32 && s.Truth.Count <= 32));
        var changed = scenes.Select(s => s.Name == "iss-faint"
            ? s with { Truth = [s.Truth.Single() with { Flux = 0 }] }
            : s).ToArray();
        Assert.AreNotEqual(FrozenCohortSha256, CohortHash(changed), "Removing faint charge must invalidate the frozen inputs.");
    }

    [TestMethod]
    public async Task HeldOutSensorCohortMeetsThePredeclaredAccuracyGate()
    {
        var scenes = Cohort();
        Assert.AreEqual(FrozenCohortSha256, CohortHash(scenes));
        var evaluated = new List<(Scene Scene, Observation[] Observations, Score Score)>();
        foreach (var scene in scenes)
        {
            var products = await RunAsync(scene, TestContext.CancellationToken).ConfigureAwait(false);
            Assert.HasCount(scene.ExpectedTracks, products.Prediction.Tracks, scene.Name);
            Assert.IsLessThanOrEqualTo(32, products.Extraction.Extraction.Candidates.Count, scene.Name);
            var observations = Observe(products);
            var score = Evaluate(scene.Truth, observations);
            evaluated.Add((scene, observations, score));
            TestContext.WriteLine($"{scene.Name} {score}; candidates={observations.Length}; " +
                string.Join(", ", products.Assessment.Candidates.Select(c => $"{c.Disposition}/{c.Reason}" +
                    (c.Alternatives is [{ } a, ..]
                        ? FormattableString.Invariant($" [{a.Residuals.MaximumPathPixels:F2}/{a.Residuals.EnvelopePixels:F2} px]")
                        : ""))));

            if (scene.Truth.Count == 0)
            {
                Assert.IsEmpty(observations, scene.Name);
                Assert.AreEqual(CausalSatelliteReason.NoCandidates, products.Assessment.Reason, scene.Name);
            }
            else if (scene.Truth.Any(t => t.Kind == Signal.Clipped))
            {
                Assert.IsTrue(products.Prediction.Tracks.Single().Segments.Any(s =>
                    s.StartReason == OrbitalClipReason.Horizon || s.EndReason == OrbitalClipReason.Horizon), scene.Name);
                Assert.AreEqual(CausalSatelliteReason.ClippedTrack, products.Assessment.Reason, scene.Name);
                Assert.AreEqual(CausalSatelliteDisposition.Unknown, score.Assigned.Single().Observation.Disposition, scene.Name);
            }
            else
            {
                var expected = observations.Length == 0 ? CausalSatelliteReason.NoCandidates : CausalSatelliteReason.Compared;
                Assert.AreEqual(expected, products.Assessment.Reason, scene.Name);
            }

            foreach (var confuser in score.Assigned.Where(m => m.Truth.Kind is Signal.Meteor or Signal.Aircraft))
            {
                Assert.AreEqual(CausalSatelliteDisposition.Unidentified, confuser.Observation.Disposition, scene.Name);
                if (confuser.Truth.Kind == Signal.Meteor)
                {
                    var predicted = products.Prediction.Tracks.Single().Samples.Select(s => s.Pixel!.Value).ToArray();
                    Assert.IsTrue(predicted.Zip(predicted.Skip(1)).Any(segment =>
                        Crosses(confuser.Observation.Start, confuser.Observation.End, segment.First, segment.Second)), scene.Name);
                }
            }
            if (scene.ExpectedTracks == 2)
            {
                Assert.AreEqual(2, products.Assessment.Tracks.Count(t => t.Reason == CausalSatelliteReason.Compared), scene.Name);
                Assert.IsTrue(products.Assessment.Candidates.All(c => c.Alternatives.Count == 2), scene.Name);
            }
        }

        var scores = evaluated.Select(item => item.Score).ToArray();
        TestContext.WriteLine(Summarize(scores));
        CheckGate(scores, FrozenThresholds);
        // Corrupt a real replay result after extraction and association, then use the same scorer and gate.
        var meteor = evaluated.Single(item => item.Scene.Name == Representative);
        var fabricated = meteor.Observations.Select(o => o with
        {
            Disposition = CausalSatelliteDisposition.LikelySatellite,
            CatalogNumber = "25544"
        }).ToArray();
        var corrupted = scores.Select(score => ReferenceEquals(score, meteor.Score) ? Evaluate(meteor.Scene.Truth, fabricated) : score).ToArray();
        Assert.AreEqual(1, corrupted.Sum(s => s.FalseMatches));
        Assert.AreEqual(1, corrupted.Sum(s => s.MeteorFalseMatches));
        Assert.ThrowsExactly<AssertFailedException>(() => CheckGate(corrupted, FrozenThresholds));
        Assert.ThrowsExactly<AssertFailedException>(() => CheckGate(scores, FrozenThresholds with { MinimumDetected = 14 }));
    }

    [TestMethod]
    public async Task RepresentativePgmAndSvgArtifactsReplayByteExactly()
    {
        var scene = Cohort().Single(s => s.Name == Representative);
        var meteor = scene.Truth.Single();
        var first = await RunAsync(scene, TestContext.CancellationToken).ConfigureAwait(false);
        var second = await RunAsync(scene, TestContext.CancellationToken).ConfigureAwait(false);
        var artifacts = Render(first, meteor);
        var replay = Render(second, meteor);
        Assert.HasCount(ArtifactNames.Length, artifacts);
        Assert.HasCount(ArtifactNames.Length, replay);
        Assert.AreEqual(RawPgmSha256, Sha(artifacts[0]), ArtifactNames[0]);
        for (var i = 0; i < artifacts.Length; i++)
        {
            CollectionAssert.AreEqual(artifacts[i], replay[i], ArtifactNames[i]);
            TestContext.WriteLine($"{Sha(artifacts[i])}  {ArtifactNames[i]}");
        }

        if (Environment.GetEnvironmentVariable("HVO_1395_ACCURACY_EXPORT") is { Length: > 0 } directory)
        {
            for (var i = 0; i < artifacts.Length; i++)
            {
                var path = Path.Combine(directory, ArtifactNames[i]);
                var stream = new FileStream(path, FileMode.CreateNew);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(artifacts[i], TestContext.CancellationToken).ConfigureAwait(false);
                }
                var readback = await File.ReadAllBytesAsync(path, TestContext.CancellationToken).ConfigureAwait(false);
                CollectionAssert.AreEqual(artifacts[i], readback, ArtifactNames[i]);
                if (i == 0)
                    Assert.AreEqual(RawPgmSha256, Sha(readback), ArtifactNames[i]);
            }
        }
    }

    private sealed record Observation(PixelPoint Start, PixelPoint End, CausalSatelliteDisposition Disposition, string? CatalogNumber);
    private sealed record Assignment(OpticalTrail Truth, Observation Observation, bool Correct);
    private sealed record Score(int Optical, int Detected, int Nominal, int NominalCorrect, int Satellites, int Correct,
        int FalseMatches, int MeteorFalseMatches, int FalseNegatives, int TrueNegatives, int NegativeFalseMatches,
        int Unassigned, int DetectedConfusers, IReadOnlyList<Assignment> Assigned)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"optical={Optical} detected={Detected} nominal={NominalCorrect}/{Nominal} " +
            $"TP={Correct} FP={FalseMatches} FN={FalseNegatives} TN={TrueNegatives} negative-class-FP={NegativeFalseMatches} " +
            $"unassigned={Unassigned} meteor-FP={MeteorFalseMatches}");
    }
    private sealed record Thresholds(int MinimumDetected, int MinimumNominalCorrect, int MaximumFalseMatches, int MaximumMeteorFalseMatches);

    private static Observation[] Observe(Products products)
    {
        var extraction = products.Extraction;
        var transform = extraction.Detector.SourceToDetectorTransform;
        var assessment = products.Assessment;
        return extraction.Extraction.Candidates.Select(candidate =>
        {
            var a = assessment.Candidates.Single(c => c.CandidateId == candidate.CandidateId);
            var best = a.Alternatives.FirstOrDefault(alternative => alternative.Plausible);
            var catalog = best is null ? null : assessment.Tracks.Single(t => t.TrackSha256 == best.TrackSha256).ObjectIdentity.CatalogNumber;
            Assert.IsNotNull(candidate.Geometry);
            var points = candidate.Geometry.Polyline;
            return new Observation(Raw(points[0].X, points[0].Y), Raw(points[^1].X, points[^1].Y), a.Disposition, catalog);
        }).ToArray();

        PixelPoint Raw(double x, double y) => new((x - transform.OffsetX) / transform.ScaleX, (y - transform.OffsetY) / transform.ScaleY);
    }

    private static Score Evaluate(IReadOnlyList<OpticalTrail> truth, IReadOnlyList<Observation> observations)
    {
        var pairs = from t in Enumerable.Range(0, truth.Count)
                    from o in Enumerable.Range(0, observations.Count)
                    let error = EndpointError(truth[t], observations[o].Start, observations[o].End)
                    where error <= EndpointPixels
                    orderby error, t, o
                    select (t, o);
        var usedTruth = new HashSet<int>();
        var usedObservations = new HashSet<int>();
        var assigned = new List<Assignment>();
        foreach (var (t, o) in pairs)
        {
            if (usedTruth.Contains(t) || usedObservations.Contains(o))
                continue;
            usedTruth.Add(t);
            usedObservations.Add(o);
            var trail = truth[t];
            var observation = observations[o];
            var correct = trail.CatalogNumber is not null && trail.CatalogNumber == observation.CatalogNumber && Likely(observation);
            assigned.Add(new(trail, observation, correct));
        }

        var correctIds = assigned.Count(a => a.Correct);
        var satellites = truth.Count(t => t.CatalogNumber is not null);
        var predictedSatellites = observations.Count(Likely);
        var confusers = assigned.Where(a => a.Truth.CatalogNumber is null).ToArray();
        var negativeFalseMatches = truth.Count == 0 ? Math.Sign(predictedSatellites) : confusers.Count(a => Likely(a.Observation));
        var negatives = truth.Count == 0 ? 1 : truth.Count - satellites;
        return new(truth.Count, assigned.Count, truth.Count(IsNominal), assigned.Count(a => a.Correct && IsNominal(a.Truth)),
            satellites, correctIds, predictedSatellites - correctIds,
            confusers.Count(a => a.Truth.Kind == Signal.Meteor && Likely(a.Observation)),
            satellites - correctIds, negatives - negativeFalseMatches, negativeFalseMatches,
            observations.Count - assigned.Count, confusers.Length, assigned);
    }

    private static double EndpointError(OpticalTrail truth, PixelPoint start, PixelPoint end) =>
        Math.Min(Math.Max(Distance(truth.Path[0], start), Distance(truth.Path[^1], end)),
            Math.Max(Distance(truth.Path[0], end), Distance(truth.Path[^1], start)));

    private static double Distance(PixelPoint a, PixelPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
    private static bool IsNominal(OpticalTrail truth) => truth.Kind is Signal.Steady or Signal.Variable;
    private static bool Likely(Observation observation) => observation.Disposition == CausalSatelliteDisposition.LikelySatellite;

    private static bool Crosses(PixelPoint a, PixelPoint b, PixelPoint c, PixelPoint d)
    {
        return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
        static double Side(PixelPoint u, PixelPoint v, PixelPoint w) =>
            (v.X - u.X) * (w.Y - u.Y) - (v.Y - u.Y) * (w.X - u.X);
    }

    private static void CheckGate(Score[] scores, Thresholds thresholds)
    {
        Assert.AreEqual(14, scores.Sum(s => s.Optical));
        Assert.AreEqual(8, scores.Sum(s => s.Nominal));
        Assert.IsGreaterThanOrEqualTo(thresholds.MinimumDetected, scores.Sum(s => s.Detected), "Optical recall");
        Assert.IsGreaterThanOrEqualTo(thresholds.MinimumNominalCorrect, scores.Sum(s => s.NominalCorrect), "Nominal ID recall");
        Assert.IsLessThanOrEqualTo(thresholds.MaximumFalseMatches, scores.Sum(s => s.FalseMatches), "False satellite matches");
        Assert.IsLessThanOrEqualTo(thresholds.MaximumMeteorFalseMatches, scores.Sum(s => s.MeteorFalseMatches), "Meteor false matches");
        Assert.AreEqual(4, scores.Sum(s => s.DetectedConfusers), "A missed confuser must not pass as rejection evidence.");
    }

    private static string Summarize(Score[] scores) => string.Create(CultureInfo.InvariantCulture,
        $"Detected {scores.Sum(s => s.Detected)}/{scores.Sum(s => s.Optical)}, nominal IDs {scores.Sum(s => s.NominalCorrect)}/{scores.Sum(s => s.Nominal)}, TP={scores.Sum(s => s.Correct)} FP={scores.Sum(s => s.FalseMatches)} FN={scores.Sum(s => s.FalseNegatives)} TN={scores.Sum(s => s.TrueNegatives)}, unassigned={scores.Sum(s => s.Unassigned)}");

    private static byte[][] Render(Products products, OpticalTrail meteor)
    {
        var raw = products.Raw.Pixels;
        var capture = products.Extraction.Capture;
        Assert.AreEqual(capture.RawSha256, Sha(raw));
        var header = "P5\n640 640\n65535\n"u8;
        Assert.HasCount(Size * Size * 2, raw);
        var pgm = new byte[header.Length + raw.Length];
        header.CopyTo(pgm);
        for (var i = 0; i < raw.Length; i += 2)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pgm.AsSpan(header.Length + i), BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i)));
        }
        Assert.IsTrue(pgm.AsSpan(0, header.Length).SequenceEqual(header));
        Assert.IsTrue(LosslessPgm(pgm.AsSpan(header.Length), raw), "PGM must retain every Mono16 code and swap only byte order.");

        var trails = products.Extraction.Extraction.Candidates.Select(c =>
            new TransientMeasuredTrail(c.Geometry!, products.Extraction.Detector, ConfirmedMeteor: false)).ToArray();
        var measured = TransientTrailPresentation.CreatePayload(products.Extraction.Extraction.ExtractionIdentitySha256, Size, Size, trails);
        var predicted = OrbitalTrackPresentation.CreatePayloadAndSourceFacts(Size, Size, products.Prediction.Tracks, null,
            queryIncomplete: false, hideObjectLabels: true).Payload;
        var compatibility = new PresentationCompatibilityDescriptor(Size, Size, capture.DescriptorSha256, capture.RawSha256);
        var background = new PresentationProductReference(capture.RawArtifactId, capture.RawSha256, "application/octet-stream", compatibility);
        var detectorLayer = Layer(TransientTrailPresentation.LayerKind, measured, 400);
        var predictionLayer = Layer(OrbitalTrackPresentation.LayerKind, predicted, 500);
        var detection = Svg([detectorLayer], [measured]);
        var prediction = Svg([predictionLayer], [predicted]);
        var combined = Svg([detectorLayer, predictionLayer], [measured, predicted]);
        var groups = Groups(combined, TransientTrailPresentation.LayerKind, OrbitalTrackPresentation.LayerKind);
        VerifyLayer(groups[0], Groups(detection, TransientTrailPresentation.LayerKind).Single());
        VerifyLayer(groups[1], Groups(prediction, OrbitalTrackPresentation.LayerKind).Single());
        VerifyCrossingGeometry(groups[0], groups[1], meteor);
        return [pgm, detection, prediction, combined];

        PresentationLayerV1 Layer(string kind, PresentationLayerPayloadV1 payload, int order) =>
            LayeredPresentationJson.CreateLayer(kind, new(ProcessingIdentity.CreateArtifactId(payload.ContentIdentitySha256),
                payload.ContentIdentitySha256, "application/json", compatibility), null, PresentationCoordinateSpace.ScenePixels,
                GroupedSvgPresentationRenderer.RendererVersion, "accuracy-v1", order, PresentationBlendMode.Normal, 1_000_000, true, default);

        byte[] Svg(PresentationLayerV1[] layers, PresentationLayerPayloadV1[] payloads) =>
            GroupedSvgPresentationRenderer.Render(LayeredPresentationJson.CreateManifest(background, null, layers), payloads,
                capture.RawSha256).Svg.ToArray();
    }

    private static bool LosslessPgm(ReadOnlySpan<byte> pgmPixels, ReadOnlySpan<byte> raw)
    {
        if (pgmPixels.Length != raw.Length)
            return false;
        for (var i = 0; i < raw.Length; i += 2)
        {
            if (pgmPixels[i] != raw[i + 1] || pgmPixels[i + 1] != raw[i])
                return false;
        }
        return true;
    }

    private static XElement[] Groups(byte[] svg, params string[] kinds)
    {
        using var stream = new MemoryStream(svg);
        var root = XDocument.Load(stream).Root!;
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.AreEqual(ns + "svg", root.Name);
        Assert.AreEqual("0 0 640 640", (string?)root.Attribute("viewBox"));
        var groups = root.Elements(ns + "g").ToArray();
        Assert.HasCount(kinds.Length, root.Elements());
        CollectionAssert.AreEqual(kinds, groups.Select(g => (string?)g.Attribute("data-layer-kind")).ToArray());
        foreach (var group in groups)
        {
            var identity = (string?)group.Attribute("data-layer-identity");
            Assert.IsTrue(identity is { Length: 64 } && identity.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'),
                $"Invalid layer identity for {(string?)group.Attribute("data-layer-kind")}");
        }
        return groups;
    }

    private static void VerifyLayer(XElement combined, XElement single)
    {
        Assert.AreEqual((string?)combined.Attribute("data-layer-identity"), (string?)single.Attribute("data-layer-identity"));
        Assert.HasCount(combined.Elements().Count(), single.Elements());
        Assert.IsTrue(combined.Elements().Zip(single.Elements()).All(pair => XNode.DeepEquals(pair.First, pair.Second)));
    }

    private static void VerifyCrossingGeometry(XElement detection, XElement prediction, OpticalTrail meteor)
    {
        var ns = detection.Name.Namespace;
        Assert.HasCount(2, detection.Elements());
        Assert.HasCount(1, detection.Elements(ns + "line"));
        Assert.HasCount(1, detection.Elements(ns + "path"));
        var (start, end) = ReadLine(detection.Element(ns + "line")!);
        Assert.IsLessThanOrEqualTo(.5, EndpointError(meteor, start, end), "The measured overlay must follow the injected meteor endpoints.");

        Assert.HasCount(22, prediction.Elements());
        Assert.HasCount(4, prediction.Elements(ns + "path"));
        var markers = prediction.Elements(ns + "circle").ToArray();
        Assert.HasCount(2, markers);
        var segments = prediction.Elements(ns + "line").Select(ReadLine).ToArray();
        Assert.HasCount(16, segments);
        Assert.IsTrue(segments.All(segment => Distance(segment.Start, segment.End) is > 4 and < 5),
            "Each orbital segment must cover the expected span.");
        Assert.IsTrue(segments.Zip(segments.Skip(1)).All(pair => pair.First.End == pair.Second.Start),
            "The orbital track must be continuous.");
        var first = segments[0].Start;
        var last = segments[^1].End;
        Assert.IsLessThanOrEqualTo(.01, Distance(new(356.194, 323.247), first), "First ISS prediction endpoint.");
        Assert.IsLessThanOrEqualTo(.01, Distance(new(283.427, 316.761), last), "Last ISS prediction endpoint.");
        Assert.AreEqual(first, ReadPoint(markers[0], "cx", "cy"));
        Assert.AreEqual(last, ReadPoint(markers[1], "cx", "cy"));
        Assert.IsTrue(segments.Any(segment => Crosses(start, end, segment.Start, segment.End)),
            "The rendered meteor must cross the rendered ISS prediction.");

        static (PixelPoint Start, PixelPoint End) ReadLine(XElement line) =>
            (ReadPoint(line, "x1", "y1"), ReadPoint(line, "x2", "y2"));

        static PixelPoint ReadPoint(XElement element, string x, string y) =>
            new(ReadCoordinate(element, x), ReadCoordinate(element, y));

        static double ReadCoordinate(XElement element, string name)
        {
            Assert.IsTrue(double.TryParse((string?)element.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var coordinate) && coordinate is >= 0 and <= Size, $"Invalid {name} on {element.Name.LocalName}");
            return coordinate;
        }
    }
}
