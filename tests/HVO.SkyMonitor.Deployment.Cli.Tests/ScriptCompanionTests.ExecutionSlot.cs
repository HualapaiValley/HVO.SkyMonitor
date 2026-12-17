using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public async Task CompanionSlotStartupRequiresEmptyScopesThenProbeThenDrain()
    {
        var host = new SlotHost { Empty = false };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(host.StartAsync);
        Assert.AreEqual("check,scopes", host.Trace);

        host.Empty = true;
        host.Probe = static () => false;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(host.StartAsync);
        Assert.AreEqual("check,scopes,probe", host.Trace);

        host.Probe = () =>
        {
            host.Empty = false;
            return true;
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(host.StartAsync);
        Assert.AreEqual(100, host.Delays);
        Assert.AreEqual(0, host.LaunchCalls);

        host.Empty = true;
        host.Probe = static () => true;
        var slot = await host.StartAsync();
        Assert.AreEqual("check,scopes,probe,scopes", host.Trace);
        Assert.AreEqual(2, slot.Count);
        Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
        Assert.AreEqual(0, host.LaunchCalls);
    }

    [TestMethod]
    public async Task CompanionSlotReadinessRechecksInstallationWithoutConsumingAnAttempt()
    {
        var host = new SlotHost();
        var slot = await host.StartAsync();
        host.Empty = false;
        Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(0, CancellationToken.None));
        host.Reject = "check";
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => slot.ExecuteAsync(0, CancellationToken.None).AsTask());
        host.Reject = null;
        host.Empty = true;
        Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
        Assert.AreEqual("check,scopes,probe,scopes,check,scopes,check,check,scopes", host.Trace);
        Assert.AreEqual(0, host.LaunchCalls);
        Assert.IsFalse(slot.Fenced);
    }

    [TestMethod]
    public async Task CompanionSlotRejectsOverlapButAnswersReadinessThroughCancellationAndDrain()
    {
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reply = new TaskCompletionSource<CustomScriptSandboxResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new SlotHost();
        host.Launch = (script, token) =>
        {
            Assert.AreSame(host.Inventory[1], script);
            Assert.AreEqual(stop.Token, token);
            host.Empty = false;
            return new(reply.Task);
        };
        host.Pause = () =>
        {
            waiting.SetResult();
            return drained.Task;
        };
        var slot = await host.StartAsync();
        var attempt = slot.ExecuteAsync(2, stop.Token).AsTask();
        var counts = new CustomScriptSandboxResult("cancelled", 137, 7, 4);
        try
        {
            Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,second", host.Trace);
            Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
            Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(1, CancellationToken.None));
            await stop.CancelAsync();
            reply.SetResult(counts);
            await waiting.Task.WaitAsync(deadline.Token);
            Assert.IsFalse(attempt.IsCompleted);
            Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
            Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(2, CancellationToken.None));
            Assert.AreEqual(1, host.LaunchCalls);
        }
        finally
        {
            host.Empty = true;
            reply.TrySetResult(counts);
            drained.TrySetResult();
        }
        Assert.AreEqual(counts, await attempt.WaitAsync(deadline.Token));
        Assert.AreEqual(1, host.Delays);
        Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,second,check,scopes,check,scopes", host.Trace);
        Assert.IsFalse(slot.Fenced);
    }

    [TestMethod]
    [DataRow("check", "check")]
    [DataRow("account", "check,account")]
    [DataRow("scope", "check,account,scopes")]
    [DataRow("content", "check,account,scopes")]
    [DataRow("limit", "check,account,scopes")]
    public async Task CompanionSlotRefusesChangedAuthorityOrRegistrationBeforeLaunch(string change, string trace)
    {
        var host = new SlotHost();
        var slot = await host.StartAsync();
        host.Reject = change;
        if (change == "scope") host.Empty = false;
        if (change == "content") host.Inventory[1].Content = "changed";
        if (change == "limit") host.Inventory[1].OutputBytes++;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => slot.ExecuteAsync(2, CancellationToken.None).AsTask());
        Assert.AreEqual("check,scopes,probe,scopes," + trace, host.Trace);
        await RequireFencedAsync(slot);
        Assert.AreEqual(0, host.LaunchCalls);
    }

    [TestMethod]
    public async Task CompanionSlotSynchronousCancellationSettlesWithoutDrainAndReleasesTheSlot()
    {
        var host = new SlotHost();
        var slot = await host.StartAsync();
        var cancelled = new CancellationToken(canceled: true);
        var effects = 0;
        host.Launch = (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            effects++;
            return ValueTask.FromResult(new CustomScriptSandboxResult("completed", 0, 1, 2));
        };
        Assert.AreEqual(new CustomScriptSandboxResult("cancelled", null, 0, 0), await slot.ExecuteAsync(1, cancelled));
        Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,first", host.Trace);
        Assert.IsFalse(slot.Fenced);
        Assert.AreEqual(0, effects);
        Assert.AreEqual(new CustomScriptSandboxResult("completed", 0, 1, 2), await slot.ExecuteAsync(2, CancellationToken.None));
        Assert.AreEqual(2, host.LaunchCalls);
        Assert.AreEqual(1, effects);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompanionSlotUnexpectedCancellationNeverSettlesOrReplays(bool afterDispatch)
    {
        using var stop = new CancellationTokenSource();
        var completion = new TaskCompletionSource<CustomScriptSandboxResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new SlotHost
        {
            Launch = (_, token) => afterDispatch ? new(completion.Task) : throw new OperationCanceledException(token)
        };
        var slot = await host.StartAsync();
        var attempt = slot.ExecuteAsync(1, stop.Token).AsTask();
        if (afterDispatch)
        {
            Assert.IsFalse(attempt.IsCompleted);
            await stop.CancelAsync();
            completion.SetCanceled(stop.Token);
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => attempt);
        await RequireFencedAsync(slot);
        Assert.AreEqual(1, host.LaunchCalls);
        Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,first", host.Trace);
    }

    [TestMethod]
    public async Task CompanionSlotPropagatesTheOriginalDispatchFailureAndRejectsFurtherRequests()
    {
        var failure = new IOException("Synthetic result loss.");
        var host = new SlotHost
        {
            Launch = (_, _) => ValueTask.FromException<CustomScriptSandboxResult>(failure)
        };
        var slot = await host.StartAsync();
        var actual = await Assert.ThrowsExactlyAsync<IOException>(() => slot.ExecuteAsync(2, CancellationToken.None).AsTask());
        Assert.AreSame(failure, actual);
        await RequireFencedAsync(slot);
        Assert.AreEqual(1, host.LaunchCalls);
    }

    [TestMethod]
    [DataRow(99)]
    [DataRow(100)]
    public async Task CompanionSlotDrainStopsAtTheHundredthObservation(int releaseAfter)
    {
        var host = new SlotHost();
        var slot = await host.StartAsync();
        host.Launch = (_, _) =>
        {
            host.Empty = false;
            return ValueTask.FromResult(new CustomScriptSandboxResult("completed", 0, 3, 0));
        };
        host.Pause = () =>
        {
            if (host.Delays == releaseAfter) host.Empty = true;
            return Task.CompletedTask;
        };
        var attempt = slot.ExecuteAsync(1, CancellationToken.None).AsTask();
        if (releaseAfter == 99)
        {
            Assert.AreEqual("completed", (await attempt).Status);
            Assert.IsFalse(slot.Fenced);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => attempt);
            await RequireFencedAsync(slot);
            var restarted = await host.StartAsync();
            Assert.AreEqual(ScriptChannel.Ready, await restarted.ExecuteAsync(0, CancellationToken.None));
            await RequireFencedAsync(slot);
        }
        Assert.AreEqual(releaseAfter, host.Delays);
        Assert.AreEqual(1, host.LaunchCalls);
    }

    [TestMethod]
    [DataRow("isolation-unavailable", null, true)]
    [DataRow("launch-failed", null, true)]
    [DataRow("kill-failed", 137, true)]
    [DataRow("process-failed", 1, false)]
    [DataRow("timeout", 137, false)]
    [DataRow("output-limit", 137, false)]
    public async Task CompanionSlotReturnsTheDrainedOutcomeAndFencesOnlyUnsafeStatuses(string status, int? exit, bool fence)
    {
        var result = new CustomScriptSandboxResult(status, exit, 0, 0);
        var host = new SlotHost { Launch = (_, _) => ValueTask.FromResult(result) };
        var slot = await host.StartAsync();
        Assert.AreEqual(result, await slot.ExecuteAsync(1, CancellationToken.None));
        Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,first,scopes", host.Trace);
        if (fence) await RequireFencedAsync(slot);
        else Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
        Assert.AreEqual(1, host.LaunchCalls);
    }

    [TestMethod]
    [DataRow("check")]
    [DataRow("scopes")]
    public async Task CompanionSlotReadinessRejectsAFenceRaisedDuringItsChecks(string observation)
    {
        var host = new SlotHost();
        var slot = await host.StartAsync();
        var failure = new IOException("Synchronous dispatch failure.");
        var unsafeResult = new CustomScriptSandboxResult("launch-failed", null, 0, 0);
        host.Launch = (script, _) =>
        {
            Assert.AreSame(host.Inventory[1], script);
            if (observation == "check") throw failure;
            return ValueTask.FromResult(unsafeResult);
        };

        // Finish a competing attempt inside a real readiness callback, after its earlier idle observation.
        Task<CustomScriptSandboxResult>? competing = null;
        host.OnObservation = operation =>
        {
            if (operation != observation) return;
            host.OnObservation = null;
            competing = slot.ExecuteAsync(2, CancellationToken.None).AsTask();
            Assert.IsTrue(competing.IsCompleted);
        };
        var readiness = await slot.ExecuteAsync(0, CancellationToken.None);
        var attempt = competing;
        Assert.IsNotNull(attempt);
        if (observation == "check")
            Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => attempt));
        else
            Assert.AreSame(unsafeResult, await attempt);

        Assert.AreEqual(ScriptChannel.Unavailable, readiness);
        await RequireFencedAsync(slot);
        Assert.AreEqual(observation == "check"
            ? "check,scopes,probe,scopes,check,check,account,scopes,second"
            : "check,scopes,probe,scopes,check,scopes,check,account,scopes,second,scopes", host.Trace);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompanionSlotBusyReadinessCannotAuthorizeTheNextAttempt(bool fence)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = new TaskCompletionSource<CustomScriptSandboxResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new SlotHost();
        var slot = await host.StartAsync();
        var first = new CustomScriptSandboxResult(fence ? "kill-failed" : "completed", fence ? 137 : 0, 7, 3);
        var second = new CustomScriptSandboxResult("completed", 0, 9, 1);
        host.Launch = (script, _) =>
        {
            if (ReferenceEquals(script, host.Inventory[0])) return new(pending.Task);
            Assert.AreSame(host.Inventory[1], script);
            Assert.IsTrue(pending.Task.IsCompleted);
            return ValueTask.FromResult(second);
        };

        var active = slot.ExecuteAsync(1, CancellationToken.None).AsTask();
        try
        {
            Assert.IsFalse(active.IsCompleted);
            Assert.AreEqual(ScriptChannel.Ready, await slot.ExecuteAsync(0, CancellationToken.None));
            Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(2, CancellationToken.None));
            Assert.AreEqual("check,scopes,probe,scopes,check,account,scopes,first,check", host.Trace);
        }
        finally { pending.TrySetResult(first); }

        Assert.AreSame(first, await active.WaitAsync(deadline.Token));
        Assert.AreEqual(fence, slot.Fenced);
        var next = await slot.ExecuteAsync(2, CancellationToken.None);
        Assert.AreSame(fence ? ScriptChannel.Unavailable : second, next);
        if (fence) await RequireFencedAsync(slot);
        const string settled = "check,scopes,probe,scopes,check,account,scopes,first,check,scopes";
        Assert.AreEqual(fence ? settled : settled + ",check,account,scopes,second,scopes", host.Trace);
    }

    private static async Task RequireFencedAsync(ScriptExecutionSlot slot)
    {
        Assert.IsTrue(slot.Fenced);
        Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(0, CancellationToken.None));
        Assert.AreEqual(ScriptChannel.Unavailable, await slot.ExecuteAsync(1, CancellationToken.None));
    }

    private sealed class SlotHost
    {
        private readonly List<string> _calls = [];
        internal CustomScriptRegistration[] Inventory { get; } =
        [
            new() { Id = "first", Content = "fixture A" },
            new() { Id = "second", Content = "fixture B" }
        ];
        internal string Trace => string.Join(',', _calls);
        internal bool Empty { get; set; } = true;
        internal string? Reject { get; set; }
        internal Action<string>? OnObservation { get; set; }
        internal int LaunchCalls { get; private set; }
        internal int Delays { get; private set; }
        internal Func<bool> Probe { get; set; } = static () => true;
        internal Func<Task> Pause { get; set; } = static () => Task.CompletedTask;
        internal Func<CustomScriptRegistration, CancellationToken, ValueTask<CustomScriptSandboxResult>> Launch { get; set; }
            = static (_, _) => throw new InvalidOperationException("Unexpected dispatch.");

        internal Task<ScriptExecutionSlot> StartAsync()
        {
            _calls.Clear();
            var binding = CompanionBinding(Inventory);
            return ScriptExecutionSlot.StartAsync(binding, Inventory, new(
                () => Observe("check"),
                actual =>
                {
                    Assert.AreSame(binding, actual);
                    Observe("account");
                },
                uid =>
                {
                    Assert.AreEqual(binding.ServiceUid, uid);
                    Observe("scopes");
                    return Empty;
                },
                () =>
                {
                    Observe("probe");
                    return Probe();
                },
                (script, token) =>
                {
                    Observe(script.Id);
                    LaunchCalls++;
                    return Launch(script, token);
                },
                (duration, token) =>
                {
                    Assert.AreEqual(TimeSpan.FromMilliseconds(20), duration);
                    Assert.AreEqual(CancellationToken.None, token);
                    Delays++;
                    return Pause();
                }));
        }

        private void Observe(string operation)
        {
            _calls.Add(operation);
            if (operation == Reject) throw new InvalidDataException();
            OnObservation?.Invoke(operation);
        }
    }
}
