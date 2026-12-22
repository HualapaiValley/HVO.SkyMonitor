using HVO.SkyMonitor.CameraAgent.Common.RawIngress;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "RawIngress")]
public sealed class StageAdmissionRowRangesTests
{
    [TestMethod]
    public void AddJoinsAdjacentRowsAndRemoveThroughKeepsLaterOnes()
    {
        var ranges = new StageAdmissionRowRanges();
        foreach (var row in new long[] { 5, 6, 9, 3, 7, 6, 8, 12 }) ranges.Add(row);
        CollectionAssert.AreEqual(new StageRowRange[] { new(3, 3), new(5, 9), new(12, 12) }, ranges.ToArray());

        ranges.RemoveThrough(7);
        CollectionAssert.AreEqual(new StageRowRange[] { new(8, 9), new(12, 12) }, ranges.ToArray());
        ranges.RemoveThrough(12);
        Assert.AreEqual(0, ranges.Count);
    }

    [TestMethod]
    public void BoundJoinsClosestRowsWithoutLosingAny()
    {
        var ranges = new StageAdmissionRowRanges();
        var rows = Enumerable.Range(0, 3 * StageAdmissionRowRanges.MaximumRanges)
            .Select(static i => i < 100 ? i * 1_000_000L : 100_000_000L + i * 2L).ToArray();
        foreach (var row in rows)
        {
            ranges.Add(row);
            Assert.IsLessThanOrEqualTo(StageAdmissionRowRanges.MaximumRanges, ranges.Count);
        }

        var kept = ranges.ToArray();
        Assert.IsTrue(rows.All(row => kept.Any(range => range.First <= row && row <= range.Last)));
        Assert.IsTrue(kept.Zip(kept.Skip(1)).All(static pair => pair.First.Last < pair.Second.First));
        Assert.IsLessThan(1_000_000, kept[0].Last, "Rows that are far apart must stay in separate ranges.");
    }
}
