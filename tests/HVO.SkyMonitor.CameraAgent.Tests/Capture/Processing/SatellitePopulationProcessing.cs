using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.LocalFiles;
using HVO.SkyMonitor.Processing;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatelliteCadenceHarness;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.SatellitePopulationFixture;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

/// <summary>Fixture-local file publication and exact readback. The Linux implementation also syncs the directory.</summary>
internal sealed class PopulationFiles(PhysicalRoot root)
{
    private long _reads, _writes, _readBytes, _writtenBytes;
    internal IoCounters Io => new(Interlocked.Read(ref _reads), Interlocked.Read(ref _writes),
        Interlocked.Read(ref _readBytes), Interlocked.Read(ref _writtenBytes));

    internal async Task<string> PutAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var sha = ProcessingIdentity.ComputePayloadSha256(bytes);
        await AtomicPublisher.PublishAsync(root, name, PublishMode.CreateNew,
            (stream, ct) => stream.WriteAsync(bytes, ct).AsTask(), token).ConfigureAwait(false);
        Interlocked.Increment(ref _writes);
        Interlocked.Add(ref _writtenBytes, bytes.Length);
        return sha;
    }

    internal async Task<byte[]> ReadAsync(string name, string sha, CancellationToken token)
    {
        var bytes = await File.ReadAllBytesAsync(root.Resolve(name), token).ConfigureAwait(false);
        if (ProcessingIdentity.ComputePayloadSha256(bytes) != sha) throw new InvalidDataException($"Changed local product {name}.");
        Interlocked.Increment(ref _reads);
        Interlocked.Add(ref _readBytes, bytes.Length);
        return bytes;
    }

    internal async Task<byte[]> PublishAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var sha = await PutAsync(name, bytes, token).ConfigureAwait(false);
        return await ReadAsync(name, sha, token).ConfigureAwait(false);
    }
}

internal sealed record PopulationFrameEvidence(PopulationCase Case, string DetectorReason, List<PopulationObservation> Observations,
    Survey? Survey, OrbitalExecutionStatus? PredictionStatus, OrbitalPredictionReason? PredictionReason, int RequestedObjects,
    int EvaluatedObjects, int Tracks, int ClippedTracks, double? PeakAltitudeDegrees, double? PeakAngularSpeedDegreesPerSecond,
    CausalSatelliteReason? AssessmentReason, int AssessmentBytes, int ComparedAlternatives, IReadOnlyList<CausalSatelliteReason> TrackReasons,
    IReadOnlyList<CausalSatelliteReason> CandidateReasons, string? FitReason, string? OverlaySha256, string? ConfiguredOverlaySha256,
    string Disposition, Stamp StatusRead);

internal sealed class SatellitePopulationProcessing(SatellitePopulationFixture population, CameraModuleConfig configuration,
    SatelliteCadenceHarness harness, PopulationFiles files, bool enabled, TransientDetectorRuntime detector)
{
    internal async Task<PopulationFrameEvidence> RunAsync(int index, SatelliteCadenceStorage.Raw[] window, CancellationToken token)
    {
        var raw = window[^1];
        var descriptor = raw.Descriptor;
        var capture = CausalSatelliteCaptureV1.FromDescriptor(descriptor);
        var mode = SatellitePopulationScene.Case(index);
        var prefix = FormattableString.Invariant($"frame-{index:D2}");
        var extraction = await SatelliteCadenceDetector.RunAsync(detector, configuration, window, descriptor.Timing.DurableIngressUtc,
            token, ExtractionOptions)
            .ConfigureAwait(false);
        var outcome = extraction.Outcome;
        var input = extraction.Input;
        if (input is not null)
        {
            var reopened = await files.PublishAsync(prefix + "-extraction.json",
                TransientCandidateExtractionJson.Serialize(input.Extraction), token).ConfigureAwait(false);
            input = input with { Extraction = TransientCandidateExtractionJson.Parse(reopened) };
        }
        var detectorBytes = await files.PublishAsync(prefix + "-detector.json", JsonSerializer.SerializeToUtf8Bytes(outcome, EvidenceJson), token)
            .ConfigureAwait(false);
        outcome = JsonSerializer.Deserialize<SatelliteCadenceStorage.DetectorOutcome>(detectorBytes, EvidenceJson)!;
        var detectorReceipt = new Receipt(outcome.State, outcome.Reason, outcome.Identity, harness.Now(), CalibrationSha256: outcome.CalibrationSha256);
        if (!enabled || input is not null)
            harness.DetectorRead(capture.CaptureId, capture.RawSha256, detectorReceipt, outcome.Candidates);

        Survey? survey = null;
        CaptureOrbitalPredictionV1? prediction = null;
        CausalSatelliteAssessmentV1? assessment = null;
        string? fitReason = null;
        string? assessmentSha = null;
        var assessmentBytes = 0;
        string? overlay = null;
        string? configuredOverlay = null;
        var state = outcome.State;
        var reason = outcome.Reason;
        var published = detectorReceipt.Retrieved;
        if (enabled)
        {
            var interval = capture.Exposure;
            var geometry = Geometry(configuration.Rig, descriptor.Layout.Readout!) with
            {
                RigIdentitySha256 = descriptor.Profiles.Rig.Sha256,
                CalibrationIdentitySha256 = descriptor.Profiles.Calibration.Sha256
            };
            var timing = Timing(interval.StartUtc) with
            {
                Exposure = interval,
                ReadoutCompletedUtc = descriptor.Timing.ReadoutCompletedUtc,
                ReadoutBasis = OrbitalTimingBasis.Reported
            };
            if (mode is not (PopulationCase.Missing or PopulationCase.Stale))
                survey = await population.SurveyAsync(geometry, timing, token).ConfigureAwait(false);
            var targets = mode switch
            {
                PopulationCase.Population => Train,
                PopulationCase.Train => Train[16..28],
                PopulationCase.Stale => [Vanguard],
                PopulationCase.Clipping => [Iss, HorizonCrossings[(index - SatellitePopulationScene.Warmup) / SatellitePopulationScene.Cycle.Length]],
                PopulationCase.Zenith => [Iss, Rocket],
                _ => [Iss]
            };
            var snapshot = mode switch
            {
                PopulationCase.Missing => OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.NoActiveSnapshot),
                PopulationCase.Stale => OrbitalSnapshotReadResult.Available(population.Historical),
                _ => OrbitalSnapshotReadResult.Available(population.Active)
            };
            var cutoff = descriptor.Timing.DurableIngressUtc;
            var policy = mode == PopulationCase.Stale
                ? new OrbitalSelectionPolicy([new(population.Historical.Manifest.Sources.Single().DatasetKey, 0)]) : population.Nominal.Policy;
            var plan = new CaptureOrbitalPredictionInput(descriptor, Site, geometry, timing, population.Nominal.Track.Model, Bounds,
                new(CaptureOrbitalAssessmentMode.OriginalAvailability, cutoff, cutoff, Epoch.AddDays(-1)), snapshot, policy, targets);
            var recipe = new CaptureOrbitalPredictionRecipe(plan, population.Nominal.Time);
            var result = await new ProcessingRecipeExecutor([recipe]).ExecuteAsync(new(CaptureOrbitalPredictionRecipe.Name,
                JsonSerializer.SerializeToElement(new { }), ProcessingInputSelector.Raw(descriptor.Artifact.Variant), [raw.Artifact()],
                "population-exposure"), token).ConfigureAwait(false);
            var product = result.Products.Single();
            prediction = CaptureOrbitalPredictionJson.Parse(await files.PublishAsync(prefix + "-prediction.json", product.Payload, token)
                .ConfigureAwait(false), plan);

            if (input is not null)
            {
                var (pose, mapping) = Solve(capture, geometry, mode, token);
                fitReason = pose.UncertaintyReasonCode;
                var pin = new CausalSatellitePredictionPinV1(plan.IdentitySha256, product.ChecksumSha256, snapshot.Snapshot?.Manifest.ManifestSha256,
                    plan.Plan.Availability, plan.Plan.Model);
                var evidence = snapshot.Snapshot is null ? new CausalSatellitePredictionEvidence(pin, null, CausalSatelliteReason.MissingSnapshot)
                    : new CausalSatellitePredictionEvidence(pin, prediction, CausalSatelliteReason.Compared);
                var assessed = CausalSatelliteAssociation.Assess(input, evidence, pose, mapping, token);
                var reopened = await files.PublishAsync(prefix + "-assessment.json", CausalSatelliteAssociationJson.Serialize(assessed), token)
                    .ConfigureAwait(false);
                assessment = CausalSatelliteAssociationJson.ParseAssessment(reopened);
                assessmentBytes = reopened.Length;
                assessmentSha = ProcessingIdentity.ComputePayloadSha256(reopened);
                Assert.AreEqual(capture, assessment.Capture);
                Assert.AreEqual(outcome.Identity, assessment.ExtractionIdentitySha256);
            }

            if (state == CausalState.Published)
            {
                var lacksFullCoverage = mode == PopulationCase.Population && (survey is null || survey.Visited != survey.Requested ||
                    survey.IncompleteBatches.Count != 0 || survey.Tracks != prediction.Tracks.Count);
                if (lacksFullCoverage && prediction.Status == OrbitalExecutionStatus.Complete &&
                    prediction.Tracks.Count == targets.Length && input is not null)
                {
                    // The two independent layers are useful diagnostics even if the causal assessment is withheld.
                    configuredOverlay = await RenderAsync(prefix + "-configured", capture, input, prediction, token).ConfigureAwait(false);
                }
                reason = lacksFullCoverage ? "population-incomplete" : IncompleteReason(prediction, assessment) ?? "complete";
                state = reason == "complete" ? CausalState.Published : CausalState.Incomplete;
                if (state == CausalState.Published)
                    overlay = await RenderAsync(prefix, capture, input, prediction, token).ConfigureAwait(false);
            }
            var status = await files.PublishAsync(prefix + "-status.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                capture.CaptureId,
                capture.RawSha256,
                extraction = outcome.Identity,
                assessment = assessmentSha,
                prediction = product.ChecksumSha256,
                coverage = mode == PopulationCase.Population ? "full-catalog" : "explicit-configured-objects",
                targets,
                state,
                reason,
                overlay,
                configuredOverlay
            }, EvidenceJson), token).ConfigureAwait(false);
            published = harness.Now();
            var receipt = new Receipt(state, reason, ProcessingIdentity.ComputePayloadSha256(status), published, overlay,
                outcome.CalibrationSha256, prediction.Tracks.Count);
            if (input is not null) harness.AssociationRead(capture.CaptureId, capture.RawSha256, outcome.Identity, receipt);
            else harness.DetectorRead(capture.CaptureId, capture.RawSha256, receipt, outcome.Candidates);
        }
        var samples = prediction?.Tracks.SelectMany(t => t.Samples).ToArray() ?? [];
        return new(mode, outcome.Reason, Observations(input, assessment), survey, prediction?.Status, prediction?.Reason,
            prediction?.Input.Objects.Count ?? 0, prediction?.EvaluatedObjects ?? 0, prediction?.Tracks.Count ?? 0,
            prediction?.Tracks.Count(IsClipped) ?? 0, samples.Max(s => (double?)s.Horizontal.AltitudeDegrees),
            samples.Max(s => s.AngularSpeedDegreesPerSecond), assessment?.Reason, assessmentBytes,
            assessment?.Candidates.Sum(c => c.Alternatives.Count) ?? 0, assessment?.Tracks.Select(t => t.Reason).ToArray() ?? [],
            assessment?.Candidates.Select(c => c.Reason).ToArray() ?? [], fitReason, overlay, configuredOverlay, reason, published);
    }

    private static string? IncompleteReason(CaptureOrbitalPredictionV1 prediction, CausalSatelliteAssessmentV1? assessment)
    {
        if (prediction.Input.SnapshotUnavailableReason is { } missing) return missing.ToString();
        if (prediction.Input.Selections.Any(s => s.Candidates.Any(c => c.Eligibility is OrbitalSelectionEligibility.OutsidePolicyWindow
            or OrbitalSelectionEligibility.StaleWithheld))) return CausalSatelliteReason.StaleSnapshot.ToString();
        if (prediction.Status != OrbitalExecutionStatus.Complete) return prediction.Reason.ToString();
        if (assessment is null) return null;
        if (assessment.Reason != CausalSatelliteReason.Compared) return assessment.Reason.ToString();
        if (assessment.Tracks.FirstOrDefault(t => t.Reason != CausalSatelliteReason.Compared) is { } track) return track.Reason.ToString();
        return assessment.Candidates.FirstOrDefault(c => c.Disposition is CausalSatelliteDisposition.Unknown or CausalSatelliteDisposition.Unavailable)?.Reason.ToString();
    }

    private static List<PopulationObservation> Observations(CausalSatelliteExtractionV1? input, CausalSatelliteAssessmentV1? result)
    {
        var observed = new List<PopulationObservation>();
        if (input is null) return observed;
        var transform = input.Detector.SourceToDetectorTransform;
        foreach (var candidate in input.Extraction.Candidates)
        {
            var scored = result?.Candidates.SingleOrDefault(c => c.CandidateId == candidate.CandidateId);
            var alternative = scored?.Alternatives.FirstOrDefault(a => a.Plausible);
            var id = result?.Tracks.SingleOrDefault(t => t.TrackSha256 == alternative?.TrackSha256)?.ObjectIdentity.CatalogNumber;
            var points = candidate.Geometry?.Polyline;
            observed.Add(new(candidate.CandidateId, points is { Count: > 0 } ? RawPoint(points[0].X, points[0].Y) : null,
                points is { Count: > 0 } ? RawPoint(points[^1].X, points[^1].Y) : null, scored?.Disposition, id));
        }
        return observed;

        PixelPoint RawPoint(double x, double y) => new((x - transform.OffsetX) / transform.ScaleX, (y - transform.OffsetY) / transform.ScaleY);
    }

    private async Task<string> RenderAsync(string prefix, CausalSatelliteCaptureV1 capture, CausalSatelliteExtractionV1? input,
        CaptureOrbitalPredictionV1 prediction, CancellationToken token)
    {
        var compatibility = new PresentationCompatibilityDescriptor(capture.Width, capture.Height, capture.DescriptorSha256, capture.RawSha256);
        var background = new PresentationProductReference(capture.RawArtifactId, capture.RawSha256, "application/octet-stream", compatibility);
        var layers = new List<PresentationLayerV1>();
        var payloads = new List<PresentationLayerPayloadV1>();
        if (input is not null)
        {
            var trails = input.Extraction.Candidates.Where(c => c.Geometry is not null)
                .Select(c => new TransientMeasuredTrail(c.Geometry!, input.Detector, false)).ToArray();
            Add(TransientTrailPresentation.LayerKind, TransientTrailPresentation.CreatePayload(input.Extraction.ExtractionIdentitySha256,
                capture.Width, capture.Height, trails), 400);
        }
        if (prediction.Tracks.Count > 0)
        {
            var (payload, _) = OrbitalTrackPresentation.CreatePayloadAndSourceFacts(capture.Width, capture.Height, prediction.Tracks,
                displayNames: null, queryIncomplete: false, hideObjectLabels: true);
            Add("predicted-satellites", payload, 500);
        }
        var manifest = LayeredPresentationJson.CreateManifest(background, null, layers);
        var svg = GroupedSvgPresentationRenderer.Render(manifest, payloads, capture.RawSha256);
        var bytes = await files.PublishAsync(prefix + "-combined.svg", svg.Svg, token).ConfigureAwait(false);
        return ProcessingIdentity.ComputePayloadSha256(bytes);

        void Add(string kind, PresentationLayerPayloadV1 payload, int order)
        {
            payloads.Add(payload);
            layers.Add(LayeredPresentationJson.CreateLayer(kind, new(ProcessingIdentity.CreateArtifactId(payload.ContentIdentitySha256),
                payload.ContentIdentitySha256, "application/json", compatibility), null, PresentationCoordinateSpace.ScenePixels,
                GroupedSvgPresentationRenderer.RendererVersion, "population-v1", order, PresentationBlendMode.Normal, 1_000_000, true, default));
        }
    }

    // The pose uses an independent synthetic stellar grid and the exact raw capture. Nothing in this fit reads an optical label.
    internal static (MeasuredAstrometrySolutionV1, AstrometricMapping) Solve(CausalSatelliteCaptureV1 capture, OrbitalGeometryFacts geometry,
        PopulationCase mode, CancellationToken token)
    {
        var calibration = new AstrometricCalibration(geometry.Projection, "population-centroid-fit-v1", capture.MeasuredLayoutSha256);
        var pin = calibration.IdentitySha256;
        var frame = new AstrometricFrameContext(capture.CaptureId, capture.RawArtifactId, capture.DescriptorSha256, capture.RawSha256,
            CaptureContractJson.ComputeCanonicalJsonSha256(Site), Site, capture.Exposure.StartUtc, capture.Exposure.EndUtc, "population-centroids-v1", pin);
        var projector = ProjectorFactory.Create(geometry.Projection);
        var stars = new List<CelestialCatalogObject>();
        var centroids = new List<AstrometricDetection>();
        for (var i = 0; i < SatelliteCadencePose.CentroidCount; i++)
        {
            var sky = new AltAzPoint(10 + i * 37 % 72, i * 137.507764 % 360);
            var eq = EquatorialPrecession.PrecessToJ2000(CoordinateTransforms.HorizontalToEquatorial(sky, frame.MidpointUtc,
                Site.LatitudeDegrees, Site.LongitudeDegrees), frame.MidpointUtc);
            var id = FormattableString.Invariant($"star-{i:D2}");
            stars.Add(new(id, id, eq.RightAscensionHours, eq.DeclinationDegrees, 2 + .1 * i));
            centroids.Add(new(i, projector.Project(sky)!.Value, 1000 - i * 15));
        }
        var package = new AstrometricCatalogProvenance("population-grid", "1", "fixture", "unspecified");
        var catalog = new AstrometricCatalogData(new(package.CatalogId, "1", new Uri("https://example.invalid/population"),
            CaptureContractJson.ComputeCanonicalJsonSha256(stars), "synthetic", "1"), stars, true, 7, provenance: package);
        var settings = new AstrometricSolverOptions(MaximumCatalogMagnitude: 7);
        var fit = AstrometricSolver.Solve(frame, calibration, catalog, centroids, settings, token);
        var clock = mode == PopulationCase.PoorClock ? Clock with { MaximumErrorSeconds = .5 } : Clock;
        // Remove the centroid covariance measurements for the geometry fault while retaining the fitted coordinates.
        AstrometricPixelCovariance[] covariances = mode == PopulationCase.PoorGeometry ? [] :
            centroids.Select(c => new AstrometricPixelCovariance(c.Index, .04, 0, .04)).ToArray();
        var uncertainty = AstrometricUncertaintyEstimator.Estimate(calibration, catalog, settings, fit, centroids, covariances,
            clock, geometry.Readout, options: new(SystematicPixelSigma: .08), cancellationToken: token);
        var quality = fit.Assessment.Quality!;
        var residuals = new MeasuredAstrometryResidualSummaryV1(fit.Associations.Count,
            fit.Associations.Where(a => !a.Verification).Select(a => a.DetectionIndex).Order().ToArray(),
            fit.Associations.Where(a => a.Verification).Select(a => a.DetectionIndex).Order().ToArray(), [],
            quality.FittingRmsPixels, quality.VerificationRmsPixels, fit.Associations.Max(a => a.ResidualPixels), null, "available", fit.Associations);
        return (new(MeasuredAstrometrySolutionV1.CurrentSchemaVersion, pin, capture.DescriptorSha256, capture.RawArtifactId, pin, pin, pin,
            capture.MeasuredLayoutSha256, package, fit.Assessment, residuals, uncertainty, uncertainty.ReasonCode), new(calibration, fit.Assessment));
    }
}
