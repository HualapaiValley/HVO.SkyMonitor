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
    public void PressureBandFundsBothSpoolsAndCaptureWritesWithoutHoldingAdmission()
    {
        const long mib = 1024 * 1024;
        const long gib = SiloDiskBudget.GiB;
        const int cadenceSeconds = 20;
        const long bytesPerCapture = 32 * mib;
        const long bytesPerHour = bytesPerCapture * (3600 / cadenceSeconds);
        var sample = new SiloPhysicalHeadroom(40 * gib, 39 * gib);
        var budget = new SiloDiskBudget(() => sample, 2 * gib, gib / 4, gib / 4, gib,
            reclaimCaptureHourBytes: bytesPerHour);
        var (normal, _, held) = budget.ReadCapacity();
        Assert.IsNotNull(normal);
        Assert.IsFalse(held);
        Assert.IsFalse(normal.PressureReclamationActive);
        Assert.AreEqual(10.5m * gib, normal.AdmissionHoldFloorBytes);
        Assert.AreEqual(11.5m * gib, normal.AdmissionReleaseFloorBytes);

        sample = sample with { AvailableBytes = (long)normal.PressureReclamationThresholdBytes };
        var (soft, _, softHeld) = budget.ReadCapacity();
        Assert.IsNotNull(soft);
        Assert.IsTrue(soft.PressureReclamationActive);
        Assert.IsFalse(softHeld);
        Assert.IsNull(budget.AdmissionRelease);

        // Both spools grow while trash remains physically allocated for the full budget.
        sample = sample with { AvailableBytes = sample.AvailableBytes - 4 * gib };
        for (var elapsed = 0; elapsed <= 615; elapsed += cadenceSeconds)
        {
            using var capture = budget.TryReserve(SiloSpacePurpose.Capture, bytesPerCapture);
            Assert.IsNotNull(capture, $"Capture at second {elapsed} was held.");
            sample = sample with { AvailableBytes = sample.AvailableBytes - bytesPerCapture };
        }
        Assert.IsNull(budget.AdmissionRelease);

        sample = sample with { AvailableBytes = (long)normal.AdmissionHoldFloorBytes };
        Assert.IsNull(budget.TryReserve(SiloSpacePurpose.Capture, bytesPerCapture));
        var release = budget.AdmissionRelease;
        Assert.IsNotNull(release);
        var (hard, _, _) = budget.ReadCapacity();
        Assert.IsNotNull(hard);
        Assert.AreEqual(normal.AdmissionHoldFloorBytes + bytesPerCapture, hard.AdmissionHoldFloorBytes);
        sample = sample with { AvailableBytes = (long)hard.AdmissionReleaseFloorBytes - 1 };
        budget.Observe();
        Assert.IsFalse(release.IsCompleted);
        sample = sample with { AvailableBytes = (long)hard.AdmissionReleaseFloorBytes };
        budget.Observe();
        Assert.IsTrue(release.IsCompletedSuccessfully);
        using var resumed = budget.TryReserve(SiloSpacePurpose.Capture, bytesPerCapture);
        Assert.IsNotNull(resumed);
    }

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
