using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

/// <summary>Only the installer-supplied process environment selects this transport. Never bind it via appsettings.</summary>
internal sealed class InstalledScriptClient(string selector, TimeProvider clock, ILogger<InstalledScriptClient> logger,
    Func<InstalledScriptClient.Lease>? load = null,
    Func<InstalledScriptClient.Lease, byte, CancellationToken, Task<CustomScriptSandboxResult>>? exchange = null)
    : BackgroundService
{
    internal sealed record Lease(ScriptBinding Binding, ScriptChannel Channel, long Timestamp);
    private static readonly Action<ILogger, bool, Exception?> Availability = LoggerMessage.Define<bool>(
        LogLevel.Information, new EventId(7432, "ScriptCompanionAvailability"), "Script companion available: {Available}");

    private Lease? _lease;
    private volatile bool _unconfirmed;

    private Lease? Current => !_unconfirmed && Volatile.Read(ref _lease) is { } lease &&
        clock.GetElapsedTime(lease.Timestamp) < TimeSpan.FromSeconds(15) ? lease : null;

    internal IReadOnlyList<ScriptSlot> Slots => Current?.Binding.Slots ?? [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool? available = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested && !_unconfirmed)
            {
                Lease? next = null;
                try
                {
                    var candidate = load?.Invoke() ?? Load();
                    var result = await (exchange ?? ExchangeAsync)(candidate, 0, stoppingToken).ConfigureAwait(false);
                    if (result == ScriptChannel.Ready) next = candidate;
                }
                catch (Exception exception) when (ScriptChannel.IsTransportFailure(exception) ||
                    exception is JsonException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // A missing or invalid opt-in must never stop capture or publish exception text.
                }
                Volatile.Write(ref _lease, next);
                var nextAvailable = Current is not null;
                if (available != nextAvailable)
                {
                    available = nextAvailable;
                    Availability(logger, nextAvailable, null);
                }
                if (!_unconfirmed)
                    await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_unconfirmed && available != false) Availability(logger, false, null);
        }
    }

    private Lease Load()
    {
        if (selector.Length != 97 || selector[32] != '/' ||
            !Guid.TryParseExact(selector.AsSpan(0, 32), "N", out var instance))
            throw new InvalidDataException();
        var digest = selector[33..];
        var binding = ScriptBinding.Parse(ReadFile("/run/hvo-script-client/binding.json", ScriptBinding.MaximumBytes),
            instance, digest);
        var key = ReadFile("/run/hvo-script-client/key", ScriptBinding.KeyBytes);
        try
        {
            if (ScriptBinding.Hash(key) != binding.KeySha256) throw new InvalidDataException();
            return new(binding, new ScriptChannel(key, digest), clock.GetTimestamp());
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] ReadFile(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length <= 0 || file.Length > limit) throw new InvalidDataException();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    internal async Task<CustomScriptSandboxResult> RunAsync(string target, CancellationToken cancellationToken)
    {
        if (Current is null) return ScriptChannel.Unavailable;
        try
        {
            // Read the protected bytes again on the off-sweep worker. Never dispatch using a removed key.
            var lease = load?.Invoke() ?? Load();
            var index = Array.FindIndex(lease.Binding.Slots, slot => slot.Target == target);
            if (index < 0) return ScriptChannel.Unavailable;
            var result = await (exchange ?? ExchangeAsync)(lease, checked((byte)(index + 1)), cancellationToken).ConfigureAwait(false);
            if (result == ScriptChannel.Unavailable) Volatile.Write(ref _lease, null);
            return result;
        }
        catch (ScriptAttemptUnconfirmedException)
        {
            // Reconciliation is owned by the durable runner at restart. Never admit a second effect on an unknown attempt.
            _unconfirmed = true;
            throw;
        }
        catch (Exception exception) when (ScriptChannel.IsTransportFailure(exception) ||
            exception is JsonException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Volatile.Write(ref _lease, null);
            cancellationToken.ThrowIfCancellationRequested();
            return ScriptChannel.Unavailable;
        }
    }

    private static async Task<CustomScriptSandboxResult> ExchangeAsync(Lease lease, byte slot, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(ScriptChannel.HandshakeTimeout);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint("/run/hvo-script-ipc/service.sock"), connect.Token)
            .ConfigureAwait(false);
        ScriptChannel.RequirePeer(socket, lease.Binding.ServiceUid, lease.Binding.ServiceGid);
        return await lease.Channel.RequestAsync(socket, slot, slot == 0 ? 0 : lease.Binding.Slots[slot - 1].TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);
    }
}
