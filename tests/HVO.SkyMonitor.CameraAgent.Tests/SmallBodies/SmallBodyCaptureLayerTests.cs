using System.Diagnostics;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Processing")]
public sealed class SmallBodyCaptureLayerTests
{
    public TestContext TestContext { get; set; } = default!;

    [TestMethod]
    public async Task CapturePinsEvaluationAndReusesRetainedDirectionsWithoutCurrentInputs()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var snapshot = await ImportAsync(store).ConfigureAwait(false);
        var site = Site();
        var clock = new Clock();
        var options = Options.Create(EnabledOptions(AsteroidTarget, CometTarget));
        var bundle = SmallBodyObservingTests.FixtureTime();
        var client = new ScriptClient((_, _, _) => throw new AssertFailedException("Capture presentation used provider I/O."));
        using var refresh = new SmallBodyRefreshService(store, new SmallBodyRefreshJournal(temp.Root), client, new Locations(site), options, clock);
        var step = CreateStep(options, refresh, store, new TimeData(bundle));

        var fixture = new CaptureSatelliteFixture();
        var config = fixture.Configuration with { DeploymentLocation = site };
        var start = Start.AddMinutes(12);
        var end = start.AddSeconds(5);
        var exposure = new OrbitalUtcInterval(start, end);
        var descriptor = fixture.Descriptor with
        {
            Location = site.ToProvenance(),
            Timing = new(start, start, end, end, end)
        };
        var hash = CaptureContractJson.ComputeDescriptorSha256(descriptor);
        var raw = fixture.Raw with { DescriptorIdentitySha256 = hash };

        var source = await step.EvaluateAsync(config, descriptor, hash, exposure, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyLayerState.Evaluated, source.State);
        Assert.AreEqual(snapshot.Manifest.ManifestSha256, source.ManifestSha256);
        Assert.HasCount(2, source.Tracks);
        var asteroid = source.Tracks[0];
        Assert.HasCount(3, asteroid.Points);
        Assert.AreEqual(start.AddSeconds(2.5), asteroid.Points[1].Utc);
        var sample = asteroid.Points[1].Position!;
        Assert.IsNotNull(sample);
        Assert.AreEqual(bundle.Data.EarthOrientationSha256, sample.Provenance.EarthOrientationSha256);
        Assert.AreEqual(bundle.Data.LeapSecondsSha256, sample.Provenance.LeapSecondsSha256);
        Assert.AreEqual(snapshot.Payload.Series.First(body => body.Identity.SpkId == Asteroid).RecordSha256, sample.Provenance.RecordSha256);
        var evidence = PredictedSmallBodyLayer.CreateEvidence(source, "fixture-evidence", raw);
        var rendered = PredictedSmallBodyLayer.CreatePayload(source, evidence.ContentIdentitySha256!, 640, 640);
        Assert.IsNotEmpty(rendered.Markers);
        Assert.IsNotEmpty(rendered.Segments);
        Assert.IsNotEmpty(rendered.TextBlocks);
        var retained = PredictedSmallBodyLayer.ReadEvidence(evidence.Payload.Span);
        var replayed = PredictedSmallBodyLayer.CreatePayload(retained, evidence.ContentIdentitySha256!, 640, 640);
        Assert.AreEqual(sample.GeometricDirection, retained.Tracks[0].Points[1].Position?.GeometricDirection);
        Assert.AreEqual(rendered.ContentIdentitySha256, replayed.ContentIdentitySha256);
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.ReadEvidence([]));
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.CreateEvidence(source,
            "wrong-capture", raw with { DescriptorIdentitySha256 = new string('B', 64) }));
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.CreateEvidence(
            source with { Tracks = [asteroid, asteroid] }, "duplicate-body", raw));
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.CreateEvidence(
            source with { Tracks = [asteroid with { Points = [asteroid.Points[0] with { JoinPrevious = true }] }] },
            "invalid-join", raw));
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.CreateEvidence(
            source with { Tracks = [asteroid with { Points = [asteroid.Points[0] with { Position = null }] }] },
            "missing-unavailability", raw));
        Assert.ThrowsExactly<InvalidDataException>(() => PredictedSmallBodyLayer.CreateEvidence(
            source with { Tracks = [asteroid with { Points = [asteroid.Points[0] with { Utc = end.AddSeconds(1) }] }] },
            "out-of-exposure", raw));
        Assert.AreEqual(0, client.Calls);

        var wrongSite = await step.EvaluateAsync(config with { DeploymentLocation = Site(4) }, descriptor, hash, exposure, CancellationToken.None)
            .ConfigureAwait(false);
        Assert.AreEqual(SmallBodyLayerState.ObserverMismatch, wrongSite.State);
        var early = descriptor with { Timing = new(start, start, end, end, snapshot.Manifest.RetrievedUtc.AddTicks(-1)) };
        Assert.AreEqual(SmallBodyLayerState.SnapshotUnavailable,
            (await step.EvaluateAsync(config, early, hash, exposure, CancellationToken.None).ConfigureAwait(false)).State);
        var longEnd = start.AddMinutes(11);
        var longCapture = descriptor with { Timing = new(start, start, longEnd, longEnd, longEnd) };
        var longEvidence = await step.EvaluateAsync(config, longCapture, hash, new(start, longEnd), CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(start.AddMinutes(5.5), longEvidence.Tracks[0].Points.Single().Utc);
        Assert.IsNotNull(longEvidence.Tracks[0].Points.Single().Position);

        var unpinned = CreateStep(options, refresh, store, new TimeData(null));
        Assert.AreEqual(SmallBodyLayerState.TimeDataUnavailable,
            (await unpinned.EvaluateAsync(config, descriptor, hash, exposure, CancellationToken.None).ConfigureAwait(false)).State);
    }

    [TestMethod]
    public async Task GraphEntryPointProducesTheSameLayerInLiveAndFrozenReplay()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        await ImportAsync(store).ConfigureAwait(false);
        var site = Site();
        var options = Options.Create(EnabledOptions(AsteroidTarget));
        var fixture = new CaptureSatelliteFixture();
        var config = fixture.Configuration with { DeploymentLocation = site };
        var clock = new Clock();
        using var refresh = new SmallBodyRefreshService(store, new SmallBodyRefreshJournal(temp.Root),
            new ScriptClient((_, _, _) => throw new AssertFailedException("Capture presentation used provider I/O.")),
            new Locations(site), options, clock);

        var start = Start.AddMinutes(12);
        var end = start.AddSeconds(5);
        var descriptor = fixture.Descriptor with
        {
            Location = site.ToProvenance(),
            Timing = new(start, start, end, end, end)
        };
        var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, descriptor, "raw.bin");
        var receipt = new RawCaptureReceipt(RawIngressOutcome.Committed, manifest, CaptureContractJson.ComputeManifestSha256(manifest));
        var submission = CaptureSatelliteIntegrationTests.Submission(fixture);
        var live = new CaptureProcessingContext(config, submission, receipt);
        live.BeginNode("small-body-layer", [], ["$raw"]);
        var step = CreateStep(options, refresh, store, new TimeData(SmallBodyObservingTests.FixtureTime()));
        await step.ProcessAsync(live, CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(2, live.ProcessingProducts);
        var evidence = live.ProcessingProducts.Single(product => product.SchemaVersion == PredictedSmallBodyLayer.EvidenceSchema);
        var payload = live.ProcessingProducts.Single(product => product.SchemaVersion != PredictedSmallBodyLayer.EvidenceSchema);
        var evidenceArtifact = CameraAgentRecipeExecutionAdapter.CreateArtifact(live, evidence);
        CollectionAssert.Contains(payload.SourceArtifactIds.ToArray(), evidenceArtifact.ArtifactId);

        using var absentStore = new SmallBodySnapshotStore(temp.Root, configured: false);
        var replayStep = CreateStep(options, refresh, absentStore, new TimeData(null));
        var execution = new ProcessingExecutionContext(Guid.NewGuid(), ProcessingGraphExecutionClass.Replay,
            "fixture-revision", new string('A', 64), false, 1, "fixture-lease");
        var replay = new CaptureProcessingContext(config, submission, receipt, null, execution);
        replay.BeginNode("small-body-layer", [], ["$raw"]);
        replay.SetFrozenAuxiliaryInputs([evidenceArtifact]);

        await replayStep.ProcessAsync(replay, CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.AreEqual(live.ProcessingProducts.Select(static item => item.ChecksumSha256).ToArray(),
            replay.ProcessingProducts.Select(static item => item.ChecksumSha256).ToArray());

        var missing = new CaptureProcessingContext(config, submission, receipt, null, execution);
        missing.BeginNode("small-body-layer", [], ["$raw"]);
        await replayStep.ProcessAsync(missing, CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(missing.ProcessingProducts);
        Assert.AreEqual(ProcessingOutcomeStatus.TerminalFailure, missing.ProcessingOutcomes.Single().Status);
        Assert.AreEqual("small-body.retained-evidence-unavailable", missing.ProcessingOutcomes.Single().ReasonCode);

        foreach (var invalidPayload in new byte[][] { [], "{"u8.ToArray(), "null"u8.ToArray() })
        {
            var invalid = new CaptureProcessingContext(config, submission, receipt, null, execution);
            invalid.BeginNode("small-body-layer", [], ["$raw"]);
            invalid.SetFrozenAuxiliaryInputs([evidenceArtifact with { Payload = invalidPayload }]);
            await replayStep.ProcessAsync(invalid, CancellationToken.None).ConfigureAwait(false);
            Assert.IsEmpty(invalid.ProcessingProducts);
            Assert.AreEqual(ProcessingOutcomeStatus.TerminalFailure, invalid.ProcessingOutcomes.Single().Status);
            Assert.AreEqual("small-body.retained-evidence-invalid", invalid.ProcessingOutcomes.Single().ReasonCode);
        }
    }

    [TestMethod]
    public async Task MaximumWatchlistEvaluationReportsCadenceCostAndRemainsBounded()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var fixture = Snapshot();
        var bodies = Enumerable.Range(1, 32).Select(i => SmallBodySnapshotJson.SealSeries(fixture.Payload.Series[0] with
        {
            Identity = fixture.Payload.Series[0].Identity with { SpkId = (21_000_000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) }
        })).ToArray();
        var snapshot = SmallBodySnapshotJson.Create(fixture.Manifest with { WatchlistCount = 32, RefreshedCount = 32, RawSources = [] },
            fixture.Payload with { Series = [.. bodies] });
        await store.PublishAsync(snapshot, CancellationToken.None).ConfigureAwait(false);

        var f = new CaptureSatelliteFixture();
        var site = Site();
        var config = f.Configuration with { DeploymentLocation = site };
        var start = Start.AddMinutes(12);
        var end = start.AddSeconds(5);
        var exposure = new OrbitalUtcInterval(start, end);
        var descriptor = f.Descriptor with { Location = site.ToProvenance(), Timing = new(start, start, end, end, end) };
        var hash = CaptureContractJson.ComputeDescriptorSha256(descriptor);
        var options = Options.Create(EnabledOptions(bodies.Select(static body => new SmallBodyWatchTarget
        {
            SpkId = body.Identity.SpkId
        }).ToArray()));
        using var refresh = new SmallBodyRefreshService(store, new SmallBodyRefreshJournal(temp.Root),
            new ScriptClient((_, _, _) => throw new AssertFailedException("Cadence evaluation used provider I/O.")),
            new Locations(site), options, new Clock());
        var step = CreateStep(options, refresh, store, new TimeData(SmallBodyObservingTests.FixtureTime()));
        var warm = await step.EvaluateAsync(config, descriptor, hash, exposure, CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(32, warm.Tracks);
        Assert.IsTrue(warm.Tracks.All(static track => track.Points.Length == 3 && track.Points.All(static point => point.Position is not null)));
        var evidence = PredictedSmallBodyLayer.CreateEvidence(warm, "maximum-watchlist-evidence",
            f.Raw with { DescriptorIdentitySha256 = hash });
        Assert.IsLessThanOrEqualTo(256 * 1024, evidence.Payload.Length,
            $"The maximum watchlist produced {evidence.Payload.Length} bytes of evidence for one exposure.");

        const int count = 120;
        static (double Milliseconds, long AllocatedBytes) Measure(Func<SmallBodyLayerEvidence> evaluate)
        {
            var startBytes = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            for (var i = 0; i < count; i++)
                _ = evaluate();
            return (timer.Elapsed.TotalMilliseconds / count, (GC.GetAllocatedBytesForCurrentThread() - startBytes) / count);
        }

        SmallBodyLayerEvidence Evaluate()
        {
            var result = step.EvaluateAsync(config, descriptor, hash, exposure, CancellationToken.None);
            if (!result.IsCompletedSuccessfully)
                throw new AssertFailedException("Capture lookup accessed an asynchronous source.");
            return result.Result;
        }
        options.Value.Enabled = false;
        var disabled = Measure(Evaluate);
        options.Value.Enabled = true;
        var enabled = Measure(Evaluate);
        TestContext.WriteLine(FormattableString.Invariant(
            $"Small-body frame lookup and projection ({count} exposures, 32 targets × 3 samples each): disabled {disabled.Milliseconds:F4} ms / {disabled.AllocatedBytes} B; enabled {enabled.Milliseconds:F4} ms / {enabled.AllocatedBytes} B per exposure."));
    }

    private static CaptureSmallBodyLayerProcessingStep CreateStep(IOptions<SmallBodyOptions> options,
        SmallBodyRefreshService refresh, ISmallBodySnapshotReader store, ISmallBodyTimeDataResolver resolver) =>
        new(new("small-body-layer", PredictedSmallBodyLayer.LayerKind, 0), new(), options, refresh, store, resolver, new Locations(null));
}
