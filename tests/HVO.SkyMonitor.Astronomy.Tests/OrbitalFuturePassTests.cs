namespace HVO.SkyMonitor.Astronomy.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Orbital")]
public sealed class OrbitalFuturePassTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EmptySearchWindowIsRejectedBeforeReportingPassAvailability()
    {
        var time = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var instant = OrbitalContractExamples.Epoch;
        var query = Search(time, new(instant, instant), OrbitalContractExamples.Bounds);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => new OrbitalPredictionEngine(time)
            .FindPassesAsync(query, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SearchEnforcesWindowPopulationAndCoreCallLimits()
    {
        var time = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var start = OrbitalContractExamples.Epoch;
        var window = new OrbitalUtcInterval(start, start.AddSeconds(8));
        var bounds = OrbitalContractExamples.Bounds with { MaximumWindowSeconds = 8, MaximumObjects = 2, MaximumEvaluations = 2 };
        Assert.ThrowsExactly<ArgumentException>(() => Search(time, window with { EndUtc = window.EndUtc.AddTicks(1) }, bounds));
        Assert.ThrowsExactly<ArgumentException>(() => (bounds with { MaximumWindowSeconds = 604801 }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => (bounds with { MaximumObjects = OrbitalContract.MaximumRecords + 1 }).Validate());
        Assert.ThrowsExactly<ArgumentException>(() => Search(time, window, bounds, OverLimit()));

        var result = await new OrbitalPredictionEngine(time).FindPassesAsync(Search(time, window, bounds),
            TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(2, result.RequestedObjects);
        Assert.AreEqual(1, result.EvaluatedObjects);
        Assert.AreEqual(bounds.MaximumEvaluations, result.PropagationEvaluations);
        Assert.AreEqual(OrbitalPredictionReason.EvaluationBudget, result.Reason);
        Assert.AreEqual(OrbitalExecutionStatus.Unavailable, result.Status);
        Assert.IsEmpty(result.Products);

        static IEnumerable<OrbitalObjectIdentity> OverLimit()
        {
            yield return new("norad", "1");
            yield return new("norad", "2");
            yield return new("norad", "3");
            Assert.Fail("A bounded request must stop reading after the first excess identity.");
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(32)]
    public async Task CancellationStopsThePublicSearchAtTheNextCheckpoint(int cancelAt)
    {
        var time = OrbitalCoordinateTestData.Load("predicted-2026.finals2000A");
        var start = OrbitalContractExamples.Epoch;
        var query = Search(time, new(start, start.AddHours(1)), OrbitalContractExamples.Bounds);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var clock = new CancellingClock(cancellation, cancelAt);
        if (cancelAt == 0) await cancellation.CancelAsync().ConfigureAwait(false);

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new OrbitalPredictionEngine(time, clock).FindPassesAsync(query, cancellation.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.IsLessThanOrEqualTo(cancelAt + 1, clock.Reads);
    }

    private static OrbitalPassQuery Search(OrbitalTimeData time, OrbitalUtcInterval interval, OrbitalQueryBounds bounds,
        IEnumerable<OrbitalObjectIdentity>? objects = null)
    {
        var snapshot = OrbitalContractExamples.Snapshot(OrbitalContractExamples.Record(), OrbitalContractExamples.Record("12345"));
        return new(new(OrbitalPredictionUse.Diagnostic, snapshot, OrbitalContractExamples.Policy(), interval,
            objects ?? snapshot.ObjectIdentities, OrbitalContractExamples.Observer, OrbitalPredictionModel.Create(time), bounds), 0);
    }

    private sealed class CancellingClock(CancellationTokenSource cancellation, int cancelAt) : TimeProvider
    {
        internal int Reads { get; private set; }
        public override long GetTimestamp()
        {
            if (++Reads == cancelAt) cancellation.Cancel();
            return 0;
        }
    }
}
