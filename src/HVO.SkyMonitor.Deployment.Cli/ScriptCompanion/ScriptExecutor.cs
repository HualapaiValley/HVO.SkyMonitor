using System.Net.Sockets;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment;

/// <summary>One service per instance. Only its own dedicated user manager can launch a transient script scope.</summary>
internal sealed class ScriptExecutor(ScriptBinding binding, string digest, ScriptChannel channel, CustomScriptRegistration[] inventory)
{
    private static readonly string[] ProtectedFiles = ["hvo-script", "registrations.json", "key", "binding.json"];
    private int _running;
    private volatile bool _fenced;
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
        var service = new ScriptExecutor(binding, digest, channel, inventory);
        for (var i = 0; i < files.Length; i++)
            service._verified.Add(files[i], beforeVerification[i]);
        service.CheckInstallation();
        // A scope can outlive its launcher. A restart must not silently admit a second execution.
        if (!ScriptIdentity.NoRemainingScopes(binding.ServiceUid) || !LinuxCustomScriptSandbox.Probe())
            throw new InvalidDataException();
        await service.RequireDrainAsync().ConfigureAwait(false);
        await service.ListenAsync(stopping).ConfigureAwait(false);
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

    private async Task ListenAsync(CancellationToken stopping)
    {
        var path = _root + "/ipc/service.sock";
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
        await Task.WhenAll(AcceptAsync(listener, lifetime), AcceptAsync(listener, lifetime)).ConfigureAwait(false);
    }

    private async Task AcceptAsync(Socket listener, CancellationTokenSource lifetime)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                using var socket = await listener.AcceptAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    ScriptChannel.RequirePeer(socket, binding.ClientUid, binding.ClientGid);
                    await channel.ServeAsync(socket, inventory.Length, ExecuteAsync, lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (ScriptChannel.IsTransportFailure(exception) && !_fenced)
                {
                    // Authentication failure, a partial frame or a departing peer carries no retry authority.
                }
                if (_fenced) throw new InvalidDataException();
            }
        }
        finally { await lifetime.CancelAsync().ConfigureAwait(false); }
    }

    private async ValueTask<CustomScriptSandboxResult> ExecuteAsync(byte slot, CancellationToken cancellationToken)
    {
        if (_fenced) return ScriptChannel.Unavailable;
        if (slot == 0)
        {
            CheckInstallation();
            return Volatile.Read(ref _running) != 0 || ScriptIdentity.NoRemainingScopes(binding.ServiceUid)
                ? ScriptChannel.Ready : ScriptChannel.Unavailable;
        }
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return ScriptChannel.Unavailable;
        try
        {
            CheckInstallation();
            ScriptIdentity.RequireAccount(binding);
            if (!ScriptIdentity.NoRemainingScopes(binding.ServiceUid)) throw new InvalidDataException();
            var script = inventory[slot - 1];
            if (ScriptSlot.From(script) != binding.Slots[slot - 1]) throw new InvalidDataException();
            ValueTask<CustomScriptSandboxResult> execution;
            try { execution = LinuxCustomScriptSandbox.ExecuteAsync(script, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Only the synchronous pre-launch check can settle with no process. Never infer this after dispatch.
                return new("cancelled", null, 0, 0);
            }
            var result = await execution.ConfigureAwait(false);
            await RequireDrainAsync().ConfigureAwait(false);
            if (result.Status is "isolation-unavailable" or "launch-failed" or CustomScriptTermination.KillFailed)
                _fenced = true;
            return result;
        }
        catch
        {
            // The service restarts through the empty-scope barrier and a fresh full sandbox probe.
            _fenced = true;
            throw;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task RequireDrainAsync()
    {
        // Scope collection may follow pipe EOF. Never report a drain if the manager still has that scope.
        for (var i = 0; i < 100; i++)
        {
            if (ScriptIdentity.NoRemainingScopes(binding.ServiceUid)) return;
            await Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken.None).ConfigureAwait(false);
        }
        throw new InvalidDataException();
    }
}
