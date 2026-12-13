using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

/// <summary>
/// A fresh Unix stream is the capability to stop exactly one attempt. Slot zero probes readiness.
/// All messages have fixed sizes. Nonces and directional tags bind both ends to the same installation,
/// executable, ABI, generation and ordered target inventory before the server selects a registration.
/// </summary>
internal sealed class ScriptChannel
{
    private const int NonceBytes = 32;
    private const int TagBytes = 32;
    private const int ResultBytes = 19;
    private static readonly string[] Status =
    [
        "ready", "isolation-unavailable", "launch-failed", "process-failed", "completed",
        "cancelled", "timeout", "output-limit", CustomScriptTermination.KillFailed
    ];

    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(3);
    internal static readonly CustomScriptSandboxResult Unavailable = new("isolation-unavailable", null, 0, 0);
    internal static readonly CustomScriptSandboxResult Ready = new("ready", null, 0, 0);
    private readonly byte[] _contextKey;

    internal ScriptChannel(ReadOnlySpan<byte> key, string bindingDigest)
    {
        if (key.Length != ScriptBinding.KeyBytes || !ScriptBinding.IsHash(bindingDigest))
            throw new InvalidDataException();
        _contextKey = HMACSHA256.HashData(key, [.. "hvo-script-v1"u8, .. Convert.FromHexString(bindingDigest)]);
    }

    internal static void RequirePeer(Socket socket, uint uid, uint gid)
    {
        Span<byte> credentials = stackalloc byte[12]; // Linux struct ucred. PID may be zero across PID namespaces.
        if (!OperatingSystem.IsLinux() || socket.AddressFamily != AddressFamily.Unix || uid == 0 || gid == 0 ||
            socket.GetRawSocketOption(1, 17, credentials) != credentials.Length || // SOL_SOCKET, SO_PEERCRED
            BinaryPrimitives.ReadUInt32LittleEndian(credentials[4..]) != uid ||
            BinaryPrimitives.ReadUInt32LittleEndian(credentials[8..]) != gid)
            throw new InvalidDataException();
    }

    internal async Task<CustomScriptSandboxResult> RequestAsync(Socket socket, byte slot, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var stream = new NetworkStream(socket, ownsSocket: false);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(HandshakeTimeout);
        var client = RandomNumberGenerator.GetBytes(NonceBytes);
        await stream.WriteAsync(client, handshake.Token).ConfigureAwait(false);
        var challenge = new byte[NonceBytes + TagBytes];
        await stream.ReadExactlyAsync(challenge, handshake.Token).ConfigureAwait(false);
        var server = challenge[..NonceBytes];
        Authenticate([1, .. client, .. server], challenge.AsSpan(NonceBytes));

        var request = Tag([2, .. client, .. server, slot]);
        handshake.Token.ThrowIfCancellationRequested();
        try
        {
            // From the first write onward a lost reply is ambiguous. Never replay this request.
            byte[] frame = [slot, .. request];
            await stream.WriteAsync(frame, handshake.Token).ConfigureAwait(false);
            using var stop = cancellationToken.Register(static state => CloseWriteSide((Socket)state!), socket);
            // Keep reading through Stop, tree/pipe drain and the independent scope watchdog.
            using var drain = new CancellationTokenSource(slot == 0 ? HandshakeTimeout : TimeSpan.FromSeconds(timeoutSeconds + 20));
            var response = new byte[ResultBytes + TagBytes];
            await stream.ReadExactlyAsync(response, drain.Token).ConfigureAwait(false);
            Authenticate([3, .. request, .. response.AsSpan(0, ResultBytes)], response.AsSpan(ResultBytes));
            return Decode(response.AsSpan(0, ResultBytes), slot);
        }
        catch (Exception exception) when (slot != 0 && IsTransportFailure(exception))
        {
            throw new ScriptAttemptUnconfirmedException();
        }
    }

    internal async Task ServeAsync(Socket socket, int slots,
        Func<byte, CancellationToken, ValueTask<CustomScriptSandboxResult>> execute, CancellationToken stopping)
    {
        using var stream = new NetworkStream(socket, ownsSocket: false);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        handshake.CancelAfter(HandshakeTimeout);
        var client = new byte[NonceBytes];
        await stream.ReadExactlyAsync(client, handshake.Token).ConfigureAwait(false);
        var server = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] challenge = [.. server, .. Tag([1, .. client, .. server])];
        await stream.WriteAsync(challenge, handshake.Token).ConfigureAwait(false);
        var request = new byte[1 + TagBytes];
        await stream.ReadExactlyAsync(request, handshake.Token).ConfigureAwait(false);
        var slot = request[0];
        Authenticate([2, .. client, .. server, slot], request.AsSpan(1));
        if (slot > slots) throw new InvalidDataException();

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var result = await ExecuteMonitoredAsync(stream, attempt, slot, execute).ConfigureAwait(false);
        var body = Encode(result, slot);
        byte[] response = [.. body, .. Tag([3, .. request.AsSpan(1), .. body])];
        using var send = new CancellationTokenSource(HandshakeTimeout);
        await stream.WriteAsync(response, send.Token).ConfigureAwait(false);
    }

    private static async Task<CustomScriptSandboxResult> ExecuteMonitoredAsync(NetworkStream stream,
        CancellationTokenSource attempt, byte slot, Func<byte, CancellationToken, ValueTask<CustomScriptSandboxResult>> execute)
    {
        using var finished = new CancellationTokenSource();
        var monitor = MonitorAsync(stream, attempt, finished.Token);
        try
        {
            return await execute(slot, attempt.Token).ConfigureAwait(false);
        }
        finally
        {
            await finished.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
    }

    private static async Task MonitorAsync(NetworkStream stream, CancellationTokenSource attempt, CancellationToken finished)
    {
        // EOF (half-close), any extra byte, or losing the client all revoke this attempt.
        try { _ = await stream.ReadAsync(new byte[1], finished).ConfigureAwait(false); }
        catch (OperationCanceledException) when (finished.IsCancellationRequested) { return; }
        catch (IOException) { }
        await attempt.CancelAsync().ConfigureAwait(false);
    }

    private static void CloseWriteSide(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (SocketException) { socket.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private byte[] Tag(ReadOnlySpan<byte> transcript) => HMACSHA256.HashData(_contextKey, transcript);

    private void Authenticate(ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> tag)
    {
        if (!CryptographicOperations.FixedTimeEquals(Tag(transcript), tag)) throw new InvalidDataException();
    }

    internal static bool IsTransportFailure(Exception exception) =>
        exception is IOException or InvalidDataException or SocketException or OperationCanceledException or ObjectDisposedException;

    private static byte[] Encode(CustomScriptSandboxResult result, byte slot)
    {
        var bytes = new byte[ResultBytes];
        bytes[0] = unchecked((byte)Array.IndexOf(Status, result.Status));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(1), checked((short)(result.ExitCode ?? -1)));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(3), result.StdoutBytes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(11), result.StderrBytes);
        _ = Decode(bytes, slot);
        return bytes;
    }

    private static CustomScriptSandboxResult Decode(ReadOnlySpan<byte> bytes, byte slot)
    {
        var status = bytes[0];
        var exit = BinaryPrimitives.ReadInt16LittleEndian(bytes[1..]);
        var stdout = BinaryPrimitives.ReadInt64LittleEndian(bytes[3..]);
        var stderr = BinaryPrimitives.ReadInt64LittleEndian(bytes[11..]);
        if (status >= Status.Length || (slot == 0 ? status > 1 : status == 0) ||
            exit is < -1 or > 255 || stdout < 0 || stderr < 0 || stdout > long.MaxValue - stderr ||
            status <= 1 && exit != -1 || exit == -1 && (status > 2 && Status[status] != "cancelled" || stdout != 0 || stderr != 0) ||
            Status[status] == "completed" && exit != 0 || Status[status] == "process-failed" && exit == 0)
            throw new InvalidDataException();
        return new(Status[status], exit < 0 ? null : exit, stdout, stderr);
    }
}

/// <summary>Leave the durable claim for restart reconciliation. No execution or drain disposition is known.</summary>
internal sealed class ScriptAttemptUnconfirmedException : IOException
{
    public ScriptAttemptUnconfirmedException() { }
    public ScriptAttemptUnconfirmedException(string message) : base(message) { }
    public ScriptAttemptUnconfirmedException(string message, Exception innerException) : base(message, innerException) { }
}
