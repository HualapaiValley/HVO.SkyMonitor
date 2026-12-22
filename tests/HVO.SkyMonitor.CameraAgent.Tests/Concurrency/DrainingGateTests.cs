using HVO.SkyMonitor.CameraAgent.Common.Concurrency;

namespace HVO.SkyMonitor.CameraAgent.Tests.Concurrency;

/// <summary>#2581: closing a gate never strands a waiter or makes an admitted holder's release throw.</summary>
[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Distribution")]
public sealed class DrainingGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task CloseDrainsTheHolderAndWaitersBeforeItRunsTheCallbackOnce()
    {
        var gate = new DrainingGate("owner");
        var drained = 0;
        using var cancellation = new CancellationTokenSource();
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var queued = gate.WaitAsync(CancellationToken.None).AsTask();
        var canceled = gate.WaitAsync(cancellation.Token).AsTask();
        Assert.AreEqual(3, gate.Admitted);

        gate.Close(() => drained++);
        gate.Close(() => drained += 100);
        gate.Dispose();
        await cancellation.CancelAsync().ConfigureAwait(false);
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Timeout)).ConfigureAwait(false);
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.IsFalse(queued.IsCompleted);
        gate.Release();
        await queued.WaitAsync(Timeout).ConfigureAwait(false);
        Assert.AreEqual(0, drained);
        gate.Release();

        Assert.AreEqual(1, drained);
        Assert.AreEqual(0, gate.Admitted);
    }

    [TestMethod]
    public async Task IdleCloseRetiresAtOnceAndACanceledWaitLeavesNoAdmission()
    {
        var gate = new DrainingGate("owner");
        var drained = 0;
        gate.Close(() => drained++);
        Assert.AreEqual(1, drained, "An idle gate retires at once.");

        var busy = new DrainingGate("owner");
        await busy.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        busy.Release();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await busy.WaitAsync(canceled.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(0, busy.Admitted, "A canceled wait must not hold the gate open.");
        busy.Close(() => drained++);
        Assert.AreEqual(2, drained);
    }

    [TestMethod]
    public async Task LateCallersAreRefusedAndTheirCancellationComesFirst()
    {
        var gate = new DrainingGate("owner");
        gate.Dispose();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(false);

        Assert.IsFalse(await gate.TryWaitAsync(CancellationToken.None).ConfigureAwait(false));
        var refused = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual("owner", refused.ObjectName);
        var stopped = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await gate.WaitAsync(canceled.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(canceled.Token, stopped.CancellationToken);
    }

    /// <summary>Whatever the interleaving, every caller completes or is refused, and the gate retires once.</summary>
    [TestMethod]
    public async Task CloseRacingEntryCancellationAndReleaseRetiresExactlyOnce()
    {
        for (var round = 0; round < 500; round++)
        {
            var gate = new DrainingGate("owner");
            var drained = 0;
            var holders = 0;
            using var start = new ManualResetEventSlim();
            using var cancellation = new CancellationTokenSource();
            var callers = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                start.Wait();
                try
                {
                    if (!await gate.TryWaitAsync(index % 2 == 0 ? cancellation.Token : CancellationToken.None).ConfigureAwait(false))
                        return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                Assert.AreEqual(1, Interlocked.Increment(ref holders));
                Assert.AreEqual(0, Volatile.Read(ref drained), "The gate retired while a caller held it.");
                if (index % 3 == 0) await Task.Yield();
                Interlocked.Decrement(ref holders);
                gate.Release();
            })).Append(Task.Run(() =>
            {
                start.Wait();
                gate.Close(() => Interlocked.Increment(ref drained));
            })).Append(Task.Run(() =>
            {
                start.Wait();
                cancellation.Cancel();
            })).ToArray();
            start.Set();

            await Task.WhenAll(callers).WaitAsync(Timeout).ConfigureAwait(false);
            Assert.AreEqual(1, drained, $"Round {round}");
            Assert.AreEqual(0, gate.Admitted, $"Round {round}");
        }
    }
}
