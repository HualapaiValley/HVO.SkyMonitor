using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Deployment")]
public sealed class StateHooksOverrideIsolationTests
{
    [TestMethod]
    public Task StepCompleted_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            () => CameraAgentStateSnapshot.StepCompleted,
            value => CameraAgentStateSnapshot.StepCompleted = value,
            static () => new List<string>().Add);

    [TestMethod]
    public Task CarryStep_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            () => CameraAgentStateCounters.CarryStep,
            value => CameraAgentStateCounters.CarryStep = value,
            static () => new List<string>().Add);

    [TestMethod]
    public Task TrialHost_IsolatedAcrossSiblingAsyncFlows()
        => AssertSiblingIsolationAsync(
            () => CameraAgentStateCounters.TrialHost,
            value => CameraAgentStateCounters.TrialHost = value,
            static () => new FakeHostEnvironment());

    [TestMethod]
    public Task StepCompleted_InheritedByChildTaskAcrossAwaits()
        => AssertChildInheritanceAsync(
            () => CameraAgentStateSnapshot.StepCompleted,
            value => CameraAgentStateSnapshot.StepCompleted = value,
            new List<string>().Add);

    [TestMethod]
    public Task CarryStep_InheritedByChildTaskAcrossAwaits()
        => AssertChildInheritanceAsync(
            () => CameraAgentStateCounters.CarryStep,
            value => CameraAgentStateCounters.CarryStep = value,
            new List<string>().Add);

    [TestMethod]
    public Task TrialHost_InheritedByChildTaskAcrossAwaits()
        => AssertChildInheritanceAsync(
            () => CameraAgentStateCounters.TrialHost,
            value => CameraAgentStateCounters.TrialHost = value,
            new FakeHostEnvironment());

    [TestMethod]
    public void StepCompleted_ResetRestoresCallableDefault()
        => AssertReset(
            () => CameraAgentStateSnapshot.StepCompleted,
            value => CameraAgentStateSnapshot.StepCompleted = value,
            CameraAgentStateSnapshot.StepCompleted,
            static () => new List<string>().Add,
            static () => CameraAgentStateSnapshot.StepCompleted("probe"));

    [TestMethod]
    public void CarryStep_ResetRestoresCallableDefault()
        => AssertReset(
            () => CameraAgentStateCounters.CarryStep,
            value => CameraAgentStateCounters.CarryStep = value,
            CameraAgentStateCounters.CarryStep,
            static () => new List<string>().Add,
            static () => CameraAgentStateCounters.CarryStep("probe"));

    [TestMethod]
    public void TrialHost_ResetRestoresLinuxHost()
        => AssertReset(
            () => CameraAgentStateCounters.TrialHost,
            value => CameraAgentStateCounters.TrialHost = value,
            LinuxHostEnvironment.Instance,
            static () => new FakeHostEnvironment());

    [TestMethod]
    public Task StepCompleted_InjectedFaultPropagatesAndPreviousCallbackIsRestored()
        => AssertFaultRestoredAsync(
            () => CameraAgentStateSnapshot.StepCompleted,
            value => CameraAgentStateSnapshot.StepCompleted = value);

    [TestMethod]
    public Task CarryStep_InjectedFaultPropagatesAndPreviousCallbackIsRestored()
        => AssertFaultRestoredAsync(
            () => CameraAgentStateCounters.CarryStep,
            value => CameraAgentStateCounters.CarryStep = value);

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

            // Both helpers install their override before the parent reads. The second keeps its override
            // active until the first has checked and restored its own value.
            var siblings = Task.WhenAll(
                ExerciseOverrideAsync(firstMayCheck.Task, firstRestored),
                ExerciseOverrideAsync(firstRestored.Task));
            T parentWhileBothActive;
            try
            {
                parentWhileBothActive = read();
            }
            finally
            {
                firstMayCheck.TrySetResult();
                await siblings;
            }

            Assert.AreSame(parent, parentWhileBothActive);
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
                    Assert.AreSame(replacement, read());
                    await ready;

                    Assert.AreSame(parent, previous);
                    Assert.AreSame(replacement, read());
                }
                finally
                {
                    write(previous);
                }

                Assert.AreSame(previous, read());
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
        var previous = read();
        try
        {
            write(replacement);
            await Task.Yield();

            await Task.Run(async () =>
            {
                Assert.AreSame(replacement, read());
                await Task.Yield();
                Assert.AreSame(replacement, read());
            });

            Assert.AreSame(replacement, read());
        }
        finally
        {
            write(previous);
        }
    }

    private static void AssertReset<T>(Func<T> read, Action<T?> write, T fallback, Func<T> createOverride, Action? probeDefault = null)
        where T : class
    {
        var original = read();
        try
        {
            var outerOverride = createOverride();
            write(outerOverride);
            var previous = read();
            Assert.AreSame(outerOverride, previous);

            var replacement = createOverride();
            write(replacement);
            Assert.AreSame(replacement, read());
            write(previous);
            Assert.AreSame(previous, read());

            write(fallback);
            Assert.AreSame(fallback, read());
            probeDefault?.Invoke();

            write(replacement);
            write(null);
            Assert.AreSame(fallback, read());
            probeDefault?.Invoke();
        }
        finally
        {
            write(original);
        }
    }

    private static async Task AssertFaultRestoredAsync(Func<Action<string>> read, Action<Action<string>?> write)
    {
        var original = read();
        string? observedStep = null;
        Action<string> previous = step => observedStep = step;
        var fault = new InvalidOperationException("Injected state hook failure.");

        try
        {
            write(previous);
            try
            {
                write(_ => throw fault);
                var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                {
                    await Task.Yield();
                    read()("fault");
                });
                Assert.AreSame(fault, thrown);
            }
            finally
            {
                write(previous);
            }

            Assert.AreSame(previous, read());
            read()("restored");
            Assert.AreEqual("restored", observedStep);
        }
        finally
        {
            write(original);
        }
    }
}
