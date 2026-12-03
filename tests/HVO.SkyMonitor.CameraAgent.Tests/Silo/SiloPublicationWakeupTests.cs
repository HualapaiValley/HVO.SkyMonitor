using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloPublicationWakeupTests
{
    [TestMethod]
    public async Task BurstLeavesOneWakeupAndCancellationRemovesTheTimer()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var wakeup = new SiloPublicationWakeup();
        var clock = new ExposureTestTimeProvider(DateTimeOffset.UnixEpoch);
        var delay = TimeSpan.FromSeconds(5);
        Parallel.For(0, 256, _ => wakeup.Signal());

        await wakeup.WaitAsync(delay, clock, deadline.Token).ConfigureAwait(false);
        Assert.AreEqual(0, clock.ActiveTimers);

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var wait = wakeup.WaitAsync(delay, clock, stopping.Token).AsTask();
        Assert.IsFalse(wait.IsCompleted, "Burst notifications must leave only one pending wakeup.");
        Assert.AreEqual(1, clock.ActiveTimers);
        await stopping.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => wait).ConfigureAwait(false);
        Assert.AreEqual(0, clock.ActiveTimers);
    }
}
