using System.Net.Sockets;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public void CompanionChannelNeedsBothTheFullKeyAndACanonicalGenerationDigest()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => new ScriptChannel(new byte[ScriptBinding.KeyBytes - 1], Digest));
        Assert.ThrowsExactly<InvalidDataException>(() => new ScriptChannel(new byte[ScriptBinding.KeyBytes + 1], Digest));
        Assert.ThrowsExactly<InvalidDataException>(() => new ScriptChannel(new byte[ScriptBinding.KeyBytes], new string('a', 64)));
    }

    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("isolation-unavailable")]
    public async Task CompanionConfirmedPrelaunchRefusalReturnsNoExitOrCounts(string status)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        await ExchangeAsync(async (client, service) =>
        {
            var result = new CustomScriptSandboxResult(status, null, 0, 0);
            var serving = channel.ServeAsync(service, 1, (_, _) => ValueTask.FromResult(result), deadline.Token);
            Assert.AreEqual(result, await channel.RequestAsync(client, 1, 1, deadline.Token).WaitAsync(deadline.Token));
            await serving;
        });
    }

    [TestMethod]
    [DataRow("shutdown")]
    [DataRow("unexpected-byte")]
    public async Task CompanionStopWaitsForSettlementBeforeReportingDrainedCounts(string reason)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stopping = new CancellationTokenSource();
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        await ExchangeAsync(async (client, service) =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var kills = 0;
            var serving = channel.ServeAsync(service, 1, async (slot, token) =>
            {
                Assert.AreEqual((byte)1, slot);
                attempts++;
                var termination = new CustomScriptTermination(() => stopped.Task.IsCompleted, () =>
                {
                    kills++;
                    stopped.SetResult();
                });
                termination.Verified();
                using var registration = token.Register(() => termination.Stop("cancelled"));
                started.SetResult();
                await drain.Task.WaitAsync(deadline.Token);
                termination.Exited();
                await termination.SettleAsync();
                return new(termination.Status(137, outputLimitExceeded: true), 137, 256, 17);
            }, stopping.Token);
            var reply = channel.RequestAsync(client, 1, 1, deadline.Token);
            try
            {
                await started.Task.WaitAsync(deadline.Token);
                if (reason == "shutdown") await stopping.CancelAsync();
                else Assert.AreEqual(1, await client.SendAsync(new byte[1], SocketFlags.None, deadline.Token));
                await stopped.Task.WaitAsync(deadline.Token);
                Assert.IsFalse(reply.IsCompleted);
            }
            finally { drain.TrySetResult(); }

            await serving.WaitAsync(deadline.Token);
            Assert.AreEqual(new CustomScriptSandboxResult("cancelled", 137, 256, 17), await reply.WaitAsync(deadline.Token));
            Assert.AreEqual(1, attempts);
            Assert.AreEqual(1, kills);
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompanionFailedStopRetriesOnceAndPreservesTheFailureInTheReply(bool retryExits)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        var kills = 0;
        var exited = false;
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, async (_, _) =>
            {
                var termination = new CustomScriptTermination(() => exited, () =>
                {
                    kills++;
                    if (kills == 1 || !retryExits) throw new IOException("fixture stop failed");
                    exited = true;
                });
                termination.Verified();
                termination.Stop("timeout");
                termination.Stop("cancelled");
                await termination.SettleAsync();
                // Even when the tree survives the retry, the external ceiling may subsequently reap it.
                Assert.AreEqual(retryExits, exited);
                exited = true;
                termination.Exited();
                return new(termination.Status(137, outputLimitExceeded: true), 137, 320, 1);
            }, deadline.Token);
            var reply = await channel.RequestAsync(client, 1, 1, deadline.Token).WaitAsync(deadline.Token);
            await serving;
            Assert.AreEqual(new CustomScriptSandboxResult("kill-failed", 137, 320, 1), reply);
        });
        Assert.AreEqual(2, kills);
    }

    [TestMethod]
    public async Task CompanionExitDuringStopKeepsTheTimeoutWithoutRetryingAnExitedTree()
    {
        var exited = false;
        var kills = 0;
        var termination = new CustomScriptTermination(() => exited, () =>
        {
            kills++;
            exited = true;
            throw new InvalidOperationException("The fixture exited during signal delivery.");
        });
        termination.Verified();
        termination.Stop("timeout");
        termination.Exited();
        await termination.SettleAsync();
        Assert.AreEqual(1, kills);
        Assert.AreEqual("timeout", termination.Status(137, outputLimitExceeded: true));
    }

    [TestMethod]
    [DataRow(false, false, 0, "launch-failed")]
    [DataRow(true, false, 0, "completed")]
    [DataRow(true, false, 17, "process-failed")]
    [DataRow(true, true, 0, "output-limit")]
    public async Task CompanionLateStopCannotRelabelAnExitedLauncherOrScript(
        bool verified, bool overLimit, int exitCode, string expected)
    {
        var termination = new CustomScriptTermination(static () => true, static () => Assert.Fail("Already exited."));
        if (verified) termination.Verified();
        termination.Stop("cancelled");
        termination.Exited();
        await termination.SettleAsync();
        Assert.AreEqual(expected, termination.Status(exitCode, overLimit));
    }

    [TestMethod]
    [DataRow(false, "launch-failed")]
    [DataRow(true, "process-failed")]
    public async Task CompanionUnsettledLiveTreeUsesItsLaunchPhaseWhenStopped(bool verified, string expected)
    {
        var stopped = false;
        var termination = new CustomScriptTermination(() => stopped, () => stopped = true);
        if (verified) termination.Verified();
        await termination.SettleAsync();
        Assert.IsTrue(stopped);
        Assert.AreEqual(expected, termination.Status(137));
    }

    [TestMethod]
    [DataRow("ready", null, 0L, 0L)]
    [DataRow("not-a-status", 0, 0L, 0L)]
    [DataRow("process-failed", 0, 0L, 0L)]
    [DataRow("completed", 1, 0L, 0L)]
    [DataRow("timeout", null, 0L, 0L)]
    [DataRow("completed", 0, -1L, 0L)]
    [DataRow("completed", 0, 0L, -1L)]
    [DataRow("completed", 0, long.MaxValue, 1L)]
    [DataRow("cancelled", null, 0L, 1L)]
    [DataRow("launch-failed", null, 1L, 0L)]
    [DataRow("process-failed", -2, 0L, 0L)]
    [DataRow("process-failed", 256, 0L, 0L)]
    [DataRow("isolation-unavailable", 0, 0L, 0L)]
    public async Task CompanionInvalidExecutionResultLeavesOneAttemptUnconfirmed(
        string status, int? exitCode, long stdout, long stderr)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        var calls = 0;
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(new CustomScriptSandboxResult(status, exitCode, stdout, stderr));
            }, deadline.Token);
            var reply = channel.RequestAsync(client, 1, 1, deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serving.WaitAsync(deadline.Token));
            service.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<ScriptAttemptUnconfirmedException>(() => reply.WaitAsync(deadline.Token));
        });
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task CompanionProbeCannotReportAnExecutionOrCreateAnAmbiguousAttempt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (slot, _) =>
            {
                Assert.AreEqual((byte)0, slot);
                return ValueTask.FromResult(new CustomScriptSandboxResult("completed", 0, 0, 0));
            }, deadline.Token);
            var probe = channel.RequestAsync(client, 0, 0, deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serving);
            service.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => probe);
        });
    }
}
