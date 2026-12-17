using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
public sealed partial class ScriptCompanionTests
{
    private static readonly Guid Instance = Guid.Parse("fa3bfffe-3c4a-4d20-acfe-6b2148b78cd4");
    private const string Entry = """
        {"id":"example","interpreter":"PosixShell","arguments":[{"kind":"Text","value":"literal $1"}],
         "content":"echo sample","timeoutSeconds":2,"scratchBytes":65536,"outputBytes":256}
        """;
    private static string Document => $$$"""
        {"instance":"{{{Instance:D}}}","enabled":true,"ownerAuthorized":true,"scripts":[{{{Entry}}}]}
        """;

    [TestMethod]
    public void InventoryUsesNativeTargetWithoutPublishingContentOrArguments()
    {
        var bytes = Encoding.UTF8.GetBytes(Document);
        var script = ScriptInventory.Parse(bytes, Instance).Single();
        var expected = new CustomScriptRegistration
        {
            Id = "example",
            Content = "echo sample",
            Arguments = [new(CustomScriptArgumentKind.Text, "literal $1")],
            TimeoutSeconds = 2,
            ScratchBytes = 65536,
            OutputBytes = 256
        };
        Assert.AreEqual(expected.Target, script.Target);
        var digest = new string('A', 64);
        var binding = new ScriptBinding(Instance, Guid.NewGuid(), ScriptBinding.CurrentBuild!, "sha256:" + new string('a', 64),
            CustomScriptSyscallPolicy.Native.Identity, digest, digest, 1001, 1002, 1101, 1102, digest, [ScriptSlot.From(script)]);
        var receipt = JsonSerializer.SerializeToUtf8Bytes(binding, ScriptBinding.Strict);
        Assert.DoesNotContain(expected.Content, Encoding.UTF8.GetString(receipt));
        Assert.DoesNotContain(expected.Arguments[0].Value, Encoding.UTF8.GetString(receipt));
        Assert.AreEqual(expected.Target, ScriptInventory.Verify(bytes, binding).Single().Target);
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Verify(
            Encoding.UTF8.GetBytes(Document.Replace("sample", "other", StringComparison.Ordinal)), binding));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Verify(
            Encoding.UTF8.GetBytes(Document.Replace("256", "257", StringComparison.Ordinal)), binding));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptBinding.Parse(receipt, Instance, digest));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Parse(bytes, Guid.NewGuid()));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Parse(new byte[ScriptInventory.MaximumBytes + 1], Instance));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Parse(
            Encoding.UTF8.GetBytes(Document.Replace(Entry, Entry + "," + Entry, StringComparison.Ordinal)), Instance));
    }

    [TestMethod]
    [DataRow("\"enabled\":true", "\"enabled\":false")]
    [DataRow("\"ownerAuthorized\":true", "\"ownerAuthorized\":false")]
    [DataRow("PosixShell", "/bin/sh")]
    [DataRow("Text", "text")]
    [DataRow("Text", "WholeNumber")]
    [DataRow("65536", "0")]
    [DataRow("256", "1048577")]
    [DataRow("\"timeoutSeconds\":2", "\"timeoutSeconds\":301")]
    [DataRow("example", "../example")]
    public void InventoryRejectsInvalidConsentRegistrationOrBudget(string original, string replacement) =>
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Parse(
            Encoding.UTF8.GetBytes(Document.Replace(original, replacement, StringComparison.Ordinal)), Instance));

    [TestMethod]
    [DataRow("\"enabled\":true", "\"enabled\":true,\"enabled\":true")]
    [DataRow("\"ownerAuthorized\":true,", "")]
    [DataRow("\"timeoutSeconds\":2", "\"target\":\"injected\",\"timeoutSeconds\":2")]
    [DataRow("\"kind\":\"Text\"", "\"kind\":0")]
    [DataRow("\"content\":\"echo sample\"", "\"content\":null")]
    public void InventoryRequiresExactSchema(string original, string replacement) =>
        Assert.ThrowsExactly<JsonException>(() => ScriptInventory.Parse(
            Encoding.UTF8.GetBytes(Document.Replace(original, replacement, StringComparison.Ordinal)), Instance));

    [TestMethod]
    public async Task HalfCloseCancelsOnlyThisAttemptAndStillReturnsDrainedCounts()
    {
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[32], new string('A', 64));
        await ExchangeAsync(async (client, service) =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serving = channel.ServeAsync(service, 1, async (slot, token) =>
            {
                Assert.AreEqual((byte)1, slot);
                started.SetResult();
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(cancelled.SetResult);
                await cancelled.Task.WaitAsync(deadline.Token);
                return new("cancelled", 137, 36, 7);
            }, deadline.Token);
            var result = channel.RequestAsync(client, 1, 1, stop.Token);
            await started.Task.WaitAsync(deadline.Token);
            await stop.CancelAsync();
            Assert.AreEqual(new CustomScriptSandboxResult("cancelled", 137, 36, 7), await result.WaitAsync(deadline.Token));
            await serving;
        });
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (slot, token) =>
            {
                Assert.IsFalse(token.IsCancellationRequested);
                return ValueTask.FromResult(slot == 0 ? ScriptChannel.Ready : ScriptChannel.Unavailable);
            }, deadline.Token);
            Assert.AreEqual(ScriptChannel.Ready, await channel.RequestAsync(client, 0, 0, deadline.Token));
            await serving;
        });
    }

    [TestMethod]
    public async Task DifferentGenerationOrUidCannotAuthorizeALaunch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var caller = new ScriptChannel(new byte[32], new string('A', 64));
        var server = new ScriptChannel(new byte[32], new string('B', 64));
        await ExchangeAsync(async (client, service) =>
        {
            Assert.ThrowsExactly<InvalidDataException>(() => ScriptChannel.RequirePeer(client, NativeLinux.getuid() + 1, 1));
            var serving = server.ServeAsync(service, 1, (_, _) => throw new AssertFailedException(), deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => caller.RequestAsync(client, 1, 1, deadline.Token));
            client.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => serving);
        });
    }

    [TestMethod]
    public async Task LostReplyDoesNotSynthesizeCancellationOrReplayTheRequest()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[32], new string('A', 64));
        var calls = 0;
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (_, _) =>
            {
                calls++;
                throw new InvalidDataException();
            }, deadline.Token);
            var result = channel.RequestAsync(client, 1, 1, deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serving);
            service.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<ScriptAttemptUnconfirmedException>(() => result);
        });
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task OutOfRangeSlotCannotLaunchAndTruncatedFramesCannotAuthenticate()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[32], new string('A', 64));
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (_, _) => throw new AssertFailedException(), deadline.Token);
            var result = channel.RequestAsync(client, 2, 2, deadline.Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serving);
            service.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<ScriptAttemptUnconfirmedException>(() => result);
        });
        await ExchangeAsync(async (client, service) =>
        {
            var serving = channel.ServeAsync(service, 1, (_, _) => throw new AssertFailedException(), deadline.Token);
            await client.SendAsync(new byte[31], SocketFlags.None, deadline.Token);
            client.Shutdown(SocketShutdown.Send);
            await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => serving);
        });
    }

    [TestMethod]
    public async Task ClientDeathCancelsTheConnectedAttemptAndDrainsWithoutAResultConsumer()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var channel = new ScriptChannel(new byte[32], new string('A', 64));
        await ExchangeAsync(async (client, service) =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serving = channel.ServeAsync(service, 1, async (_, token) =>
            {
                started.SetResult();
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(cancelled.SetResult);
                await cancelled.Task.WaitAsync(deadline.Token);
                drained.SetResult();
                return new("cancelled", 137, 3, 1);
            }, deadline.Token);
            var result = channel.RequestAsync(client, 1, 1, deadline.Token);
            await started.Task.WaitAsync(deadline.Token);
            client.Dispose();
            await drained.Task.WaitAsync(deadline.Token);
            await Assert.ThrowsExactlyAsync<ScriptAttemptUnconfirmedException>(() => result);
            try { await serving; }
            catch (IOException) { } // The client is already gone.
        });
    }

    private static async Task ExchangeAsync(Func<Socket, Socket, Task> exchange)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var endpoint = new UnixDomainSocketEndPoint(Path.Combine(directory.FullName, "test.sock"));
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(endpoint);
            listener.Listen(1);
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(endpoint);
            using var service = await listener.AcceptAsync();
            await exchange(client, service);
        }
        finally { directory.Delete(recursive: true); }
    }
}
