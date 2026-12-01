using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Deployment")]
public sealed class PreflightAndInstallRecordOverrideIsolationTests
{
    [TestMethod]
    public void SnapshotCopyBarrier_ResetRestoresCallableDefault()
    {
        AssertReset(
            static () => CameraAgentStatePreflight.SnapshotCopyBarrier,
            static value => CameraAgentStatePreflight.SnapshotCopyBarrier = value,
            new List<int>().Clear);

        CameraAgentStatePreflight.SnapshotCopyBarrier();
    }

    [TestMethod]
    public void PrivilegedRunner_ResetRestoresCachedProcessRunner()
    {
        Assert.IsInstanceOfType<ProcessRunner>(InstallRecordStore.PrivilegedRunner);
        AssertReset(
            static () => InstallRecordStore.PrivilegedRunner,
            static value => InstallRecordStore.PrivilegedRunner = value,
            new ProcessRunner());
    }

    [TestMethod]
    public Task SnapshotCopyBarrier_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            static () => CameraAgentStatePreflight.SnapshotCopyBarrier,
            static value => CameraAgentStatePreflight.SnapshotCopyBarrier = value,
            static () => new List<int>().Clear);

    [TestMethod]
    public Task PrivilegedRunner_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            static () => InstallRecordStore.PrivilegedRunner,
            static value => InstallRecordStore.PrivilegedRunner = value,
            static () => new ProcessRunner());

    [TestMethod]
    public Task SnapshotCopyBarrier_InheritedByChildOnDistinctThreadAcrossAwaits()
        => AssertChildInheritanceAsync(
            static () => CameraAgentStatePreflight.SnapshotCopyBarrier,
            static value => CameraAgentStatePreflight.SnapshotCopyBarrier = value,
            new List<int>().Clear);

    [TestMethod]
    public Task PrivilegedRunner_InheritedByChildOnDistinctThreadAcrossAwaits()
        => AssertChildInheritanceAsync(
            static () => InstallRecordStore.PrivilegedRunner,
            static value => InstallRecordStore.PrivilegedRunner = value,
            new ProcessRunner());

    [TestMethod]
    public Task SnapshotCopyBarrier_RestoresPreviousCallbackAfterFaultAndCancellation()
        => AssertFailureRestorationAsync(
            static () => CameraAgentStatePreflight.SnapshotCopyBarrier,
            static value => CameraAgentStatePreflight.SnapshotCopyBarrier = value,
            static callback => callback,
            static callback =>
            {
                callback();
                return Task.CompletedTask;
            });

    [TestMethod]
    public Task PrivilegedRunner_RestoresPreviousRunnerAfterFaultAndCancellation()
        => AssertFailureRestorationAsync(
            static () => InstallRecordStore.PrivilegedRunner,
            static value => InstallRecordStore.PrivilegedRunner = value,
            static callback => new CallbackRunner(callback),
            static runner => runner.RunAsync("probe", [], CancellationToken.None));

    private static void AssertReset<T>(Func<T> read, Action<T?> write, T replacement)
        where T : class
    {
        var fallback = read();
        Assert.IsNotNull(fallback);
        try
        {
            write(replacement);
            Assert.AreSame(replacement, read());
            write(null);
            Assert.AreSame(fallback, read());

            write(replacement);
            Assert.AreSame(replacement, read());
            write(fallback);
            Assert.AreSame(fallback, read());
        }
        finally
        {
            write(fallback);
        }
    }

    private static async Task AssertSiblingIsolationAsync<T>(Func<T> read, Action<T?> write, Func<T> createOverride)
        where T : class
    {
        var original = read();
        var parent = createOverride();
        var firstMayCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRestored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            write(parent);
            // Both siblings set their override before the first can check it. The second waits for the first to restore.
            var siblings = Task.WhenAll(
                ExerciseOverrideAsync(firstMayCheck.Task, firstRestored),
                ExerciseOverrideAsync(firstRestored.Task));
            try
            {
                Assert.AreSame(parent, read());
            }
            finally
            {
                firstMayCheck.TrySetResult();
                await siblings;
            }

            Assert.AreSame(parent, read());
        }
        finally
        {
            write(original);
        }

        async Task ExerciseOverrideAsync(Task ready, TaskCompletionSource? restored = null)
        {
            try
            {
                var previous = read();
                var replacement = createOverride();
                try
                {
                    write(replacement);
                    Assert.AreSame(parent, previous);
                    await ready;
                    Assert.AreSame(replacement, read());
                    write(null);
                    Assert.AreSame(original, read());
                }
                finally
                {
                    write(previous);
                }

                Assert.AreSame(parent, read());
            }
            finally
            {
                restored?.TrySetResult();
            }
        }
    }

    private static async Task AssertChildInheritanceAsync<T>(Func<T> read, Action<T?> write, T replacement)
        where T : class
    {
        var original = read();
        try
        {
            write(replacement);
            var writerThreadId = Environment.CurrentManagedThreadId;

            // The child must inherit the override through ExecutionContext, even on a dedicated thread.
            await Task.Factory.StartNew(async () =>
            {
                Assert.AreNotEqual(writerThreadId, Environment.CurrentManagedThreadId);
                Assert.AreSame(replacement, read());
                await Task.Yield();
                Assert.AreSame(replacement, read());
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

            await Task.Run(() =>
            {
                Assert.AreSame(replacement, read());
                write(null);
                Assert.AreSame(original, read());
            });

            Assert.AreSame(replacement, read());
        }
        finally
        {
            write(original);
        }
    }

    private static async Task AssertFailureRestorationAsync<T>(
        Func<T> read, Action<T?> write, Func<Action, T> createOverride, Func<T, Task> invoke)
        where T : class
    {
        var original = read();
        var restoredCalls = 0;
        var parent = createOverride(() => restoredCalls++);
        var fault = new InvalidOperationException("Injected hook failure.");
        using var cancellation = new CancellationTokenSource();
        try
        {
            write(parent);
            var thrown = await ExerciseFailureAsync<InvalidOperationException>(createOverride(() => throw fault));
            Assert.AreSame(fault, thrown);

            await cancellation.CancelAsync();
            var canceled = await ExerciseFailureAsync<OperationCanceledException>(
                createOverride(cancellation.Token.ThrowIfCancellationRequested));
            Assert.AreEqual(cancellation.Token, canceled.CancellationToken);
            Assert.AreEqual(2, restoredCalls);
        }
        finally
        {
            write(original);
        }

        async Task<TException> ExerciseFailureAsync<TException>(T replacement)
            where TException : Exception
        {
            var previous = read();
            TException thrown;
            try
            {
                write(replacement);
                await Task.Yield();
                Assert.AreSame(replacement, read());
                thrown = await Assert.ThrowsExactlyAsync<TException>(() => invoke(read()));
            }
            finally
            {
                write(previous);
            }

            Assert.AreSame(parent, read());
            await invoke(read());
            return thrown;
        }
    }

    private sealed class CallbackRunner(Action callback) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            callback();
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }
}
