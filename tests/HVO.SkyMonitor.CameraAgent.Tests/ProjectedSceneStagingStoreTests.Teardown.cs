using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class ProjectedSceneStagingStoreTests
{
    /// <summary>
    /// #2581: a reconciliation pass outlives the host's shutdown deadline. The container then disposes the store, and
    /// the coordinator after it, with every other gated operation waiting behind the pass.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposalDrainsEveryAdmittedOperationWithoutMaskingCancellation(bool cancelActive)
    {
        var root = CreateRoot();
        var timeout = TimeSpan.FromSeconds(10);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        try
        {
            var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            var store = CreateStore(root, lifecycle: lifecycle);
            var scene = await CreateSceneAsync(DateTimeOffset.UnixEpoch, 10).ConfigureAwait(false);
            string Key(char value) => new(value, 64);
            foreach (var value in "BCDE")
                await store.StageAsync(Key(value), Key('F'), scene, CancellationToken.None).ConfigureAwait(false);
            await store.MarkCompletedAsync(Key('D'), CancellationToken.None).ConfigureAwait(false);
            var stages = Path.Combine(root, "staging", "projected-scenes");
            await File.WriteAllTextAsync(Path.Combine(stages, ".1.tmp"), "temporary").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stages, ".2.tmp"), "temporary").ConfigureAwait(false);
            store.BeforeUnlinkForTest = _ =>
            {
                if (entered.IsSet) return;
                entered.Set();
                Assert.IsTrue(release.Wait(timeout));
            };
            var owned = new HashSet<string>("ABCDE".Select(Key), StringComparer.Ordinal);

            var active = Task.Run(async () => await store.ReconcileAsync(owned, cancellation.Token).ConfigureAwait(false));
            Task[] queued;
            Task<StagedProjectedSceneDocument?> read;
            Task canceledWaiter;
            try
            {
                Assert.IsTrue(entered.Wait(timeout));
                canceledWaiter = store.ReadAsync(Key('B'), waiter.Token).AsTask();
                read = store.ReadAsync(Key('B'), CancellationToken.None).AsTask();
                queued =
                [
                    read,
                    store.StageAsync(Key('A'), Key('F'), scene, CancellationToken.None).AsTask(),
                    store.MarkCompletedAsync(Key('C'), CancellationToken.None).AsTask(),
                    store.DeleteCompletedAsync(Key('D'), CancellationToken.None).AsTask(),
                    store.RemoveUnownedAsync(Key('E'), CancellationToken.None).AsTask(),
                    store.DeleteAsync(Key('B'), CancellationToken.None).AsTask(),
                    store.ReconcileAsync(owned, CancellationToken.None).AsTask()
                ];
                Assert.IsFalse(queued.Any(static task => task.IsCompleted));

                store.Dispose();
                store.Dispose();
                lifecycle.Dispose();
                await waiter.CancelAsync().ConfigureAwait(false);
                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
                    await store.ReadAsync(Key('B'), CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                if (cancelActive) await cancellation.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                release.Set();
            }

            if (cancelActive)
                await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(timeout)).ConfigureAwait(false);
            else
                Assert.IsGreaterThanOrEqualTo(2, (await active.WaitAsync(timeout).ConfigureAwait(false)).Deleted);
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceledWaiter.WaitAsync(timeout)).ConfigureAwait(false);
            await Task.WhenAll(queued).WaitAsync(timeout).ConfigureAwait(false);
            Assert.AreEqual(Key('B'), (await read.ConfigureAwait(false))!.StageKey);
            Assert.IsTrue(File.Exists(Path.Combine(stages, Key('A') + ".json")));
            Assert.IsFalse(File.Exists(Path.Combine(stages, Key('B') + ".json")));
            Assert.IsFalse(File.Exists(Path.Combine(stages, Key('C') + ".json")));
            Assert.IsFalse(File.Exists(Path.Combine(stages, Key('D') + ".completed.json")));
            Assert.IsFalse(File.Exists(Path.Combine(stages, Key('E') + ".json")));

            // A stopping service sees its own cancellation instead of a disposal fault.
            using var stopped = new CancellationTokenSource();
            await stopped.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await store.ReconcileAsync(owned, stopped.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
