using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Storage")]
public sealed class SiloDiskBudgetTests
{
    private static readonly string[] ReclamationObservationOrder = ["root", "trash", "capacity", "root"];

    [TestMethod]
    [DataRow(5, 4, true)]
    [DataRow(8, 5, false)]
    [DataRow(4, 8, false)]
    [DataRow(4, 3, false)]
    public void ReadCapacity_PrefersCriticalPressureWhenBothMountsHoldAdmission(int siloPercent, int statePercent, bool reportsState)
    {
        const long gib = SiloDiskBudget.GiB;
        var state = new StorageCapacity(200 * gib, statePercent * 2 * gib);
        var budget = new SiloDiskBudget(() => new(100 * gib, siloPercent * gib, StateCapacity: state), 1, 1, 1, 1);

        var (capacity, statePressure, admissionHeld) = budget.ReadCapacity();

        Assert.IsTrue(admissionHeld);
        Assert.AreEqual(siloPercent * gib, capacity?.AvailableBytes);
        Assert.AreEqual(reportsState ? state : (StorageCapacity?)null, statePressure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ObserveReclamation_RequiresTheSameRootBeforeTrashAndAfterCapacity(bool remounted)
    {
        var originalRoot = new SiloReclaimRoot(8, 1, 20, TracksTrash: true);
        var root = originalRoot;
        var calls = new List<string>();
        var budget = new SiloDiskBudget(() =>
        {
            calls.Add("capacity");
            if (remounted) root = originalRoot with { DeviceMinor = 2 };
            return new(100 * SiloDiskBudget.GiB, 80 * SiloDiskBudget.GiB);
        }, 1, 1, 1, 1, measureTrash: () =>
        {
            calls.Add("trash");
            return 4096;
        }, measureReclaimRoot: () =>
        {
            calls.Add("root");
            return root;
        });

        var sample = budget.ObserveReclamation();

        CollectionAssert.AreEqual(ReclamationObservationOrder, calls);
        var expected = new SiloPhysicalHeadroom(100 * SiloDiskBudget.GiB, 80 * SiloDiskBudget.GiB, 4096, ReclaimRoot: originalRoot);
        Assert.AreEqual(remounted ? (SiloPhysicalHeadroom?)null : expected, sample);
    }
}
