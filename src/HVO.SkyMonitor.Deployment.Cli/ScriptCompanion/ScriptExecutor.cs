using System.Net.Sockets;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment;

/// <summary>One service per instance. Only its own dedicated user manager can launch a transient script scope.</summary>
internal sealed class ScriptExecutor(ScriptBinding binding, string digest, ScriptChannel channel)
{
    private static readonly string[] ProtectedFiles = ["hvo-script", "registrations.json", "key", "binding.json"];
    private readonly string _root = ScriptPackage.DirectoryFor(binding.Instance);
    private readonly Dictionary<string, (UnixNodeIdentity Identity, DateTimeOffset Changed)> _verified = new(StringComparer.Ordinal);

    internal static async Task RunAsync(Guid instance, string digest, CancellationToken stopping)
    {
        if (instance == Guid.Empty || NativeLinux.getuid() == 0) throw new InvalidDataException();
        ScriptPackage.RequireRoot();
        ScriptPackage.RequireProfile();
        var root = ScriptPackage.DirectoryFor(instance);
        var group = NativeLinux.getgid();
        ScriptPackage.RequireDirectory(root, 0, 0, ScriptPackage.Traverse);
        ScriptPackage.RequireDirectory(root + "/service", 0, group, ScriptPackage.Executable);
        var binding = ScriptBinding.Parse(ScriptPackage.Read(root + "/service/binding.json", group,
            ScriptBinding.MaximumBytes), instance, digest);
        ScriptIdentity.RequireAccount(binding);
        ScriptIdentity.RequireService(binding);
        if (ScriptPackage.Machine() != binding.MachineSha256) throw new InvalidDataException();
        var files = ProtectedFiles
            .Select(name => root + "/service/" + name).ToArray();
        var beforeVerification = files.Select(Stamp).ToArray();
        ScriptProvisioning.VerifyExecutable(root + "/service", binding);
        var inventory = ScriptInventory.Verify(ScriptPackage.Read(root + "/service/registrations.json", group,
            ScriptInventory.MaximumBytes), binding);
        var key = ScriptPackage.Read(root + "/service/key", group, ScriptBinding.KeyBytes);
        ScriptChannel channel;
        try
        {
            if (ScriptBinding.Hash(key) != binding.KeySha256) throw new InvalidDataException();
            channel = new ScriptChannel(key, digest);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        var service = new ScriptExecutor(binding, digest, channel);
        for (var i = 0; i < files.Length; i++)
            service._verified.Add(files[i], beforeVerification[i]);
        var operations = new ScriptExecutionSlot.Operations(service.CheckInstallation, ScriptIdentity.RequireAccount,
            ScriptIdentity.NoRemainingScopes, LinuxCustomScriptSandbox.Probe, LinuxCustomScriptSandbox.ExecuteAsync, Task.Delay);
        var execution = await ScriptExecutionSlot.StartAsync(binding, inventory, operations).ConfigureAwait(false);
        await service.ListenAsync(root + "/ipc/service.sock", execution, stopping).ConfigureAwait(false);
    }

    private static (UnixNodeIdentity Identity, DateTimeOffset Changed) Stamp(string path) =>
        (NativeLinux.GetNodeIdentity(path), NativeLinux.GetChangeTimeUtc(path));

    private void CheckInstallation()
    {
        ScriptIdentity.RequireService(binding);
        ScriptPackage.RequireDirectory(_root, 0, 0, ScriptPackage.Traverse);
        foreach (var (path, verified) in _verified)
            if (Stamp(path) != verified) throw new InvalidDataException();
        ScriptPackage.RequireDirectory(_root + "/ipc", binding.ServiceUid, binding.ClientGid, ScriptPackage.IpcMode);
        var service = _root + "/service";
        ScriptPackage.RequireDirectory(service, 0, binding.ServiceGid, ScriptPackage.Executable);
        if (ScriptBinding.Hash(ScriptPackage.Read(service + "/binding.json", binding.ServiceGid, ScriptBinding.MaximumBytes)) != digest)
            throw new InvalidDataException();
        ScriptPackage.VerifyTools(service + "/tools", binding.ServiceGid);
    }

    internal async Task ListenAsync(string path, ScriptExecutionSlot execution, CancellationToken stopping)
    {
        // Replace only a stale socket that belongs to this installation.
        if (NativeLinux.TryGetNodeIdentity(path) is { } stale)
        {
            if (stale.Type != NativeLinux.SocketNodeType || stale.Uid != binding.ServiceUid ||
                stale.Gid != binding.ClientGid || stale.LinkCount != 1) throw new InvalidDataException();
            File.Delete(path);
        }
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        File.SetUnixFileMode(path, ScriptPackage.Readable | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
        listener.Listen(4);
        // Permit a readiness exchange while the single execution slot is occupied. No unbounded task fan-out.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        await Task.WhenAll(AcceptAsync(listener, execution, lifetime), AcceptAsync(listener, execution, lifetime))
            .ConfigureAwait(false);
    }

    private async Task AcceptAsync(Socket listener, ScriptExecutionSlot execution, CancellationTokenSource lifetime)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                using var socket = await listener.AcceptAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    ScriptChannel.RequirePeer(socket, binding.ClientUid, binding.ClientGid);
                    await channel.ServeAsync(socket, execution.Count, execution.ExecuteAsync, lifetime.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (ScriptChannel.IsTransportFailure(exception) && !execution.Fenced)
                {
                    // Authentication failure, a partial frame or a departing peer carries no retry authority.
                }
                if (execution.Fenced) throw new InvalidDataException();
            }
        }
        finally { await lifetime.CancelAsync().ConfigureAwait(false); }
    }
}

/// <summary>Both accept loops share one slot. Only a new, fully checked service can start unfenced.</summary>
internal sealed class ScriptExecutionSlot
{
    internal sealed record Operations(Action CheckInstallation, Action<ScriptBinding> RequireAccount,
        Func<uint, bool> NoRemainingScopes, Func<bool> Probe,
        Func<CustomScriptRegistration, CancellationToken, ValueTask<CustomScriptSandboxResult>> LaunchAsync,
        Func<TimeSpan, CancellationToken, Task> DelayAsync);

    private const int Idle = 0;
    private const int Running = 1;
    private const int FencedState = 2;

    private readonly ScriptBinding _binding;
    private readonly CustomScriptRegistration[] _inventory;
    private readonly Operations _operations;
    private int _state;

    private ScriptExecutionSlot(ScriptBinding binding, CustomScriptRegistration[] inventory, Operations operations)
    {
        _binding = binding;
        _inventory = inventory;
        _operations = operations;
    }

    internal int Count => _inventory.Length;
    internal bool Fenced => Volatile.Read(ref _state) == FencedState;

    internal static async Task<ScriptExecutionSlot> StartAsync(ScriptBinding binding, CustomScriptRegistration[] inventory,
        Operations operations)
    {
        operations.CheckInstallation();
        // A scope can outlive its launcher. A restart must not silently admit a second execution.
        if (!operations.NoRemainingScopes(binding.ServiceUid) || !operations.Probe())
            throw new InvalidDataException();
        var execution = new ScriptExecutionSlot(binding, inventory, operations);
        await execution.RequireDrainAsync().ConfigureAwait(false);
        return execution;
    }

    internal async ValueTask<CustomScriptSandboxResult> ExecuteAsync(byte slot, CancellationToken cancellationToken)
    {
        if (slot == 0)
        {
            if (Fenced) return ScriptChannel.Unavailable;
            _operations.CheckInstallation();
            var state = Volatile.Read(ref _state);
            if (state == Running) return ScriptChannel.Ready;
            if (state != Idle || !_operations.NoRemainingScopes(_binding.ServiceUid)) return ScriptChannel.Unavailable;
            // The other accept loop may have fenced the slot during the scope check.
            return Fenced ? ScriptChannel.Unavailable : ScriptChannel.Ready;
        }

        // Admission depends only on this transition, never on a prior readiness observation.
        if (Interlocked.CompareExchange(ref _state, Running, Idle) != Idle) return ScriptChannel.Unavailable;
        var next = FencedState;
        try
        {
            _operations.CheckInstallation();
            _operations.RequireAccount(_binding);
            if (!_operations.NoRemainingScopes(_binding.ServiceUid)) throw new InvalidDataException();
            var script = _inventory[slot - 1];
            if (ScriptSlot.From(script) != _binding.Slots[slot - 1]) throw new InvalidDataException();
            ValueTask<CustomScriptSandboxResult> execution;
            try { execution = _operations.LaunchAsync(script, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Only the synchronous pre-launch check can settle with no process. Never infer this after dispatch.
                var cancelled = new CustomScriptSandboxResult("cancelled", null, 0, 0);
                next = Idle;
                return cancelled;
            }
            var result = await execution.ConfigureAwait(false);
            await RequireDrainAsync().ConfigureAwait(false);
            if (result.Status is not ("isolation-unavailable" or "launch-failed" or CustomScriptTermination.KillFailed))
                next = Idle;
            return result;
        }
        finally
        {
            // Only the owner releases Running. Faults go directly to the terminal state until service restart.
            Volatile.Write(ref _state, next);
        }
    }

    private async Task RequireDrainAsync()
    {
        // Scope collection may follow pipe EOF. Never report a drain if the manager still has that scope.
        for (var i = 0; i < 100; i++)
        {
            if (_operations.NoRemainingScopes(_binding.ServiceUid)) return;
            await _operations.DelayAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None).ConfigureAwait(false);
        }
        throw new InvalidDataException();
    }
}
