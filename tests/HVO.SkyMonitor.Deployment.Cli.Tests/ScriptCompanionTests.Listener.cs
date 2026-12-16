using System.Net.Sockets;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public async Task CompanionListenerKeepsOneAdmissionAcrossBothAcceptLoopsAndStopsWhenFenced()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "service.sock");
        var endpoint = new UnixDomainSocketEndPoint(path);
        var uid = NativeLinux.getuid();
        var gid = NativeLinux.getgid();
        var host = new SlotHost();
        var binding = CompanionBinding(host.Inventory) with
        {
            ClientUid = uid,
            ClientGid = gid,
            ServiceUid = uid,
            ServiceGid = gid
        };
        var channel = new ScriptChannel(new byte[ScriptBinding.KeyBytes], Digest);
        var service = new ScriptExecutor(binding, Digest, channel);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<CustomScriptSandboxResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchFailure = new CustomScriptSandboxResult("launch-failed", null, 0, 0);
        host.Launch = (_, _) =>
        {
            started.SetResult();
            return new(reply.Task);
        };
        var slot = await host.StartAsync();
        Task? listening = null;
        try
        {
            await File.WriteAllTextAsync(path, "unrelated", deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.ListenAsync(path, slot, deadline.Token));
            Assert.AreEqual("unrelated", await File.ReadAllTextAsync(path, deadline.Token));
            File.Delete(path);

            // Move the socket before closing it to leave a stale endpoint behind.
            using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                var oldPath = Path.Combine(root.FullName, "stale.sock");
                stale.Bind(new UnixDomainSocketEndPoint(oldPath));
                File.Move(oldPath, path);
            }
            listening = service.ListenAsync(path, slot, deadline.Token);
            using (var partial = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await partial.ConnectAsync(endpoint, deadline.Token);
                await partial.SendAsync(new byte[] { 0 }, SocketFlags.None, deadline.Token);
            }

            var running = RequestAsync(1);
            await started.Task.WaitAsync(deadline.Token);
            Assert.AreEqual(ScriptChannel.Ready, await RequestAsync(0));
            Assert.AreEqual(ScriptChannel.Unavailable, await RequestAsync(2));
            reply.SetResult(launchFailure);
            Assert.AreEqual(launchFailure, await running);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => listening.WaitAsync(deadline.Token));
            Assert.AreEqual(1, host.LaunchCalls);
            Assert.IsTrue(slot.Fenced);
        }
        finally
        {
            reply.TrySetResult(launchFailure);
            await deadline.CancelAsync();
            if (listening is not null)
            {
                try { await listening; }
                catch (Exception exception) when (exception is OperationCanceledException or InvalidDataException) { }
            }
            root.Delete(recursive: true);
        }

        async Task<CustomScriptSandboxResult> RequestAsync(byte selection)
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(endpoint, deadline.Token);
            return await channel.RequestAsync(socket, selection, 1, deadline.Token);
        }
    }

    [TestMethod]
    public async Task CompanionNativeEntryPointsRefuseAnInvalidInstanceAndTheCurrentTestProcess()
    {
        var binding = CompanionBinding(new SlotHost().Inventory) with
        {
            Instance = Guid.NewGuid(),
            ServiceUid = NativeLinux.getuid(),
            ServiceGid = NativeLinux.getgid()
        };

        Assert.ThrowsExactly<InvalidDataException>(() => ScriptProvisioning.Prepare(Guid.Empty));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            ScriptExecutor.RunAsync(Guid.Empty, Digest, CancellationToken.None));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptIdentity.RequireAccount(binding));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptIdentity.RequireService(binding));
    }
}
