using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class BackupHostOverrideIsolationTests
{
    [TestMethod]
    public Task BackupHost_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            () => CameraAgentLifecycleManager.BackupHost,
            value => CameraAgentLifecycleManager.BackupHost = value,
            static () => new FakeHostEnvironment());

    [TestMethod]
    public Task BackupStepCompleted_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            () => CameraAgentLifecycleManager.BackupStepCompleted,
            value => CameraAgentLifecycleManager.BackupStepCompleted = value,
            static () => new List<string>().Add);

    [TestMethod]
    public Task BackupHost_InheritedByChildTask()
        => AssertChildInheritanceAsync(
            () => CameraAgentLifecycleManager.BackupHost,
            value => CameraAgentLifecycleManager.BackupHost = value,
            new FakeHostEnvironment());

    [TestMethod]
    public Task BackupStepCompleted_InheritedByChildTask()
        => AssertChildInheritanceAsync(
            () => CameraAgentLifecycleManager.BackupStepCompleted,
            value => CameraAgentLifecycleManager.BackupStepCompleted = value,
            new List<string>().Add);

    [TestMethod]
    public void BackupHost_ResetRestoresLinuxHost()
        => AssertDefaultRestored(
            () => CameraAgentLifecycleManager.BackupHost,
            value => CameraAgentLifecycleManager.BackupHost = value,
            LinuxHostEnvironment.Instance,
            new FakeHostEnvironment());

    [TestMethod]
    public void BackupStepCompleted_ResetRestoresDefaultCallback()
        => AssertDefaultRestored(
            () => CameraAgentLifecycleManager.BackupStepCompleted,
            value => CameraAgentLifecycleManager.BackupStepCompleted = value,
            CameraAgentLifecycleManager.BackupStepCompleted,
            new List<string>().Add);

    private static async Task AssertSiblingIsolationAsync<T>(Func<T> read, Action<T?> write, Func<T> createOverride)
        where T : class
    {
        var original = read();
        var parentOverride = createOverride();
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRestored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        write(parentOverride);
        try
        {
            Task siblings;
            T parentWhileBothActive;
            try
            {
                // Each flow sets its override before the first can restore and the second checks its own.
                siblings = Task.WhenAll(
                    ExerciseOverrideAsync(firstMayFinish.Task, firstRestored),
                    ExerciseOverrideAsync(firstRestored.Task));
                parentWhileBothActive = read();
            }
            finally
            {
                firstMayFinish.SetResult();
            }

            await siblings;
            Assert.AreSame(parentOverride, parentWhileBothActive);
            Assert.AreSame(parentOverride, read());
        }
        finally
        {
            write(original);
        }

        async Task ExerciseOverrideAsync(Task ready, TaskCompletionSource? restored = null)
        {
            var inherited = read();
            try
            {
                var replacement = createOverride();
                write(replacement);
                await ready;

                Assert.AreSame(parentOverride, inherited);
                Assert.AreSame(replacement, read());
            }
            finally
            {
                write(inherited);
                restored?.SetResult();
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
            Assert.AreSame(replacement, await Task.Run(read));
        }
        finally
        {
            write(original);
        }
    }

    private static void AssertDefaultRestored<T>(Func<T> read, Action<T?> write, T fallback, T replacement)
        where T : class
    {
        try
        {
            Assert.AreSame(fallback, read());

            write(replacement);
            Assert.AreSame(replacement, read());
            write(fallback);
            Assert.AreSame(fallback, read());

            write(replacement);
            write(null);
            Assert.AreSame(fallback, read());
        }
        finally
        {
            write(fallback);
        }
    }
}
