using System.Diagnostics;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.Processing.Tests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Orbital;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Orbital")]
[DoNotParallelize]
public sealed class OrbitalActivePopulationQualificationTests
{
    private static readonly string[] RetainedCatalogNumbers = ["100000", "25160", "25544", "2866", "44714", "44718", "56838", "65283"];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RetainedActiveCsvSampleCompletesBoundedProjection()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "orbital", "csv-omm-v1", "active-sample.csv");
        var csv = await File.ReadAllBytesAsync(path, TestContext.CancellationToken).ConfigureAwait(false);
        const string csvSha256 = "A785D7D4372B7F38F6B8B14B372CBB6A43C2AA6626F914090D22481F86E90F75";
        Assert.AreEqual(csvSha256, CelesTrakGpTestData.Sha256(csv));
        var retrievedUtc = CelesTrakGpTestData.RetrievedUtc.AddTicks(8_642_600);
        var normalized = Normalize(csv, retrievedUtc);
        Assert.AreEqual(csvSha256, Assert.ContainsSingle(normalized.Manifest.Sources).RawSha256);
        CollectionAssert.AreEquivalent(RetainedCatalogNumbers, normalized.ObjectIdentities.Select(static id => id.CatalogNumber).ToArray());
        var coverage = new OrbitalPopulationCoverage("retained-celestrak-active-sample", OrbitalPopulationCompleteness.Partial,
            ["Rows outside the retained eight-object sample are excluded."]);
        var snapshot = OrbitalSnapshot.Create(normalized.Records, normalized.Manifest.Sources, coverage, normalized.Manifest.ProfileVersion);
        var (query, time) = Prepare(snapshot);
        var result = await MeasureAsync("retained-sample", csv.Length, query, time).ConfigureAwait(false);

        Assert.AreEqual(OrbitalExecutionStatus.Complete, result.Status);
        Assert.AreEqual(OrbitalPredictionReason.None, result.Reason);
        Assert.AreEqual(8, result.EvaluatedObjects);
        Assert.AreEqual(8, result.WorkDiagnostics!.SelectedObjectSlots);
        var iss = result.Products.Single(track => track.Lineage.ObjectIdentity.CatalogNumber == "25544");
        Assert.AreEqual(OrbitalPopulationCompleteness.Partial, iss.Lineage.PopulationCoverage.Completeness);
        Assert.IsTrue(iss.Samples.Any(static sample => sample.Pixel is not null));
    }

    [TestMethod]
    public async Task ActiveScaleCsvStopsAtEvaluationLimitAndMonotonicDeadline()
    {
        var csv = OrbitalPerformanceWorkload.Instance.Raw;
        var snapshot = Normalize(csv, OrbitalElementsStoreTestData.Start);
        Assert.AreEqual(OrbitalPerformanceWorkload.RecordCount, snapshot.Manifest.RecordCount);
        Assert.AreEqual(OrbitalPerformanceWorkload.ObjectCount, snapshot.Manifest.ObjectCount);
        var (query, time) = Prepare(snapshot);
        var result = await MeasureAsync("active-scale", csv.Length, query, time).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Partial, result.Status);
        Assert.AreEqual(OrbitalPredictionReason.EvaluationBudget, result.Reason);
        Assert.AreEqual(query.Request.Bounds.MaximumEvaluations, result.PropagationEvaluations);
        Assert.IsLessThan(result.RequestedObjects, result.EvaluatedObjects);
        Assert.IsLessThan(result.EvaluatedObjects, result.WorkDiagnostics!.SelectedObjectSlots);

        var expired = await new OrbitalPredictionEngine(time, new DeadlineClock(1)).PredictExposureAsync(query,
            TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Unavailable, expired.Status);
        Assert.AreEqual(OrbitalPredictionReason.Deadline, expired.Reason);
        Assert.AreEqual(0, expired.EvaluatedObjects);
        Assert.AreEqual(0, expired.PropagationEvaluations);
        Assert.AreEqual(0L, expired.WorkDiagnostics!.ProjectionAttempts);
        Assert.IsEmpty(expired.Products);

        var stopped = await new OrbitalPredictionEngine(time, new DeadlineClock(1_024)).PredictExposureAsync(query,
            TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(OrbitalExecutionStatus.Partial, stopped.Status);
        Assert.AreEqual(OrbitalPredictionReason.Deadline, stopped.Reason);
        Assert.IsLessThan(result.EvaluatedObjects, stopped.EvaluatedObjects);
        Assert.IsLessThan(result.PropagationEvaluations, stopped.PropagationEvaluations);
        Assert.IsLessThan(result.WorkDiagnostics.ProjectionAttempts, stopped.WorkDiagnostics!.ProjectionAttempts);
        Assert.IsNotEmpty(stopped.Products);
        WriteWork("deadline-before-work", expired);
        WriteWork("deadline-during-work", stopped);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        await cancelled.CancelAsync().ConfigureAwait(false);
        var cancellation = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            new OrbitalPredictionEngine(time).PredictExposureAsync(query, cancelled.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(cancelled.Token, cancellation.CancellationToken);
    }

    private async Task<OrbitalPredictionResult<OrbitalExposureTrackV1>> MeasureAsync(string label, int sourceBytes,
        OrbitalExposureQuery query, OrbitalTimeData time)
    {
        var engine = new OrbitalPredictionEngine(time);
        using var process = Process.GetCurrentProcess();
        var bounds = query.Request.Bounds;
        TestContext.WriteLine($"{label}: csvBytes={sourceBytes} manifest={query.Request.Snapshot.Manifest.ManifestSha256} " +
            $"records={query.Request.Snapshot.Manifest.RecordCount} objects={query.Request.Objects.Count}");

        OrbitalPredictionResult<OrbitalExposureTrackV1>? first = null;
        for (var trial = 1; trial <= 3; trial++)
        {
            process.Refresh();
            var workingSetBefore = process.WorkingSet64;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var cpuBefore = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            var result = await engine.PredictExposureAsync(query, TestContext.CancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var cpu = process.TotalProcessorTime - cpuBefore;
            var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            process.Refresh();
            var work = result.WorkDiagnostics;
            Assert.IsNotNull(work);
            Assert.IsGreaterThan(0, work.PointPropagationAttemptedObjects);
            Assert.IsGreaterThan(0, work.ProjectionAttemptedObjects);
            Assert.IsGreaterThan(0L, work.ProjectionSuccesses);
            Assert.AreEqual(work.InitializationCoreCalls + work.ReusedInitializationEvaluations + work.PointPropagationCoreCalls, result.PropagationEvaluations);
            Assert.IsLessThanOrEqualTo(bounds.MaximumEvaluations, result.PropagationEvaluations);
            Assert.IsLessThanOrEqualTo(bounds.MaximumTracks, result.Products.Count);
            Assert.IsLessThanOrEqualTo(bounds.MaximumSamples, result.Products.Sum(static t => t.Samples.Count));
            Assert.IsLessThanOrEqualTo(bounds.MaximumObjects, result.EvaluatedObjects);
            if (first is not null)
            {
                Assert.AreEqual(first.Reason, result.Reason);
                Assert.AreEqual(first.EvaluatedObjects, result.EvaluatedObjects);
                Assert.AreEqual(first.PropagationEvaluations, result.PropagationEvaluations);
                CollectionAssert.AreEqual(first.Products.Select(static t => t.ProductSha256).ToArray(),
                    result.Products.Select(static t => t.ProductSha256).ToArray());
            }
            first ??= result;
            TestContext.WriteLine(FormattableString.Invariant(
                $"{label} trial={trial} wallMs={elapsed.TotalMilliseconds:F3} cpuMs={cpu.TotalMilliseconds:F3} allocatedBytes={allocatedBytes} rssBefore={workingSetBefore} rssAfter={process.WorkingSet64}"));
            WriteWork(label, result);
        }
        return first!;
    }

    private void WriteWork(string label, OrbitalPredictionResult<OrbitalExposureTrackV1> result)
    {
        var work = result.WorkDiagnostics!;
        TestContext.WriteLine($"{label}: {result.Status}/{result.Reason} requested={work.RequestedObjectSlots} " +
            $"visited={work.VisitedObjectSlots} selected={work.SelectedObjectSlots} propagated={work.PointPropagationAttemptedObjects} " +
            $"projected={work.ProjectionAttemptedObjects} excluded={work.GeometricallyExcludedObjects} " +
            $"initCalls={work.InitializationCoreCalls} reusedInitEvaluations={work.ReusedInitializationEvaluations} pointCalls={work.PointPropagationCoreCalls} " +
            $"projectionAttempts={work.ProjectionAttempts} projectionSuccesses={work.ProjectionSuccesses} tracks={result.Products.Count} " +
            $"samples={result.Products.Sum(static t => t.Samples.Count)}");
    }

    private static OrbitalSnapshot Normalize(byte[] csv, DateTimeOffset retrievedUtc)
    {
        var result = CelesTrakGpNormalizer.CreateCandidate(CelesTrakGpTestData.Retrieved(csv, retrievedUtc));
        Assert.IsNotNull(result.Snapshot, result.Detail);
        Assert.AreEqual(OrbitalContract.CelesTrakGpCsvProfile, result.Snapshot.Manifest.ProfileVersion);
        return result.Snapshot;
    }

    private static (OrbitalExposureQuery Query, OrbitalTimeData Time) Prepare(OrbitalSnapshot snapshot)
    {
        var reference = new CaptureOrbitalPredictionFixture();
        var track = reference.Track;
        var bounds = new OrbitalQueryBounds(snapshot.ObjectIdentities.Count, 5, 2_048, 256, 32, 4_096, 3_000, 1, .25);
        var request = new OrbitalPredictionRequest(OrbitalPredictionUse.Diagnostic, snapshot, reference.Policy, track.RequestedInterval,
            snapshot.ObjectIdentities, track.Observer, track.Model, bounds);
        return (new(request, track.Geometry, track.Timing), reference.Time);
    }

    private sealed class DeadlineClock(int readsBeforeExpiry) : TimeProvider
    {
        private int reads;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ++reads <= readsBeforeExpiry ? 0 : TimeSpan.FromSeconds(4).Ticks;
    }
}
