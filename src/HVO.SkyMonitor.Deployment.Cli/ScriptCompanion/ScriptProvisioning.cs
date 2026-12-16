using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.Deployment;

/// <summary>
/// A separate, administrator-invoked offline staging transaction. No elevation, user provisioning,
/// manager operations, package installation, operator-supplied paths, or edits to existing instances.
/// </summary>
internal static class ScriptProvisioning
{
    private sealed record Approval(Guid Instance, string Build, string ImageDigest, string MachineSha256,
        string PackageSha256, string RegistrationSha256, uint ClientUid, uint ClientGid, uint ServiceUid, uint ServiceGid);

    private const long MaximumPackage = 512 * 1024 * 1024;
    internal const string UnitName = "hvo-script.service";

    internal static string Prepare(Guid instance)
    {
        if (instance == Guid.Empty || NativeLinux.getuid() != 0 || NativeLinux.getgid() != 0)
            throw new InvalidDataException();
        ScriptPackage.RequireProfile();
        ScriptPackage.RequireRoot();
        var root = ScriptPackage.DirectoryFor(instance);
        var source = ScriptPackage.Root + "/admission";
        ScriptPackage.RequireDirectory(source, 0, 0, ScriptPackage.Private);
        source += $"/{instance:N}";
        ScriptPackage.RequireDirectory(source, 0, 0, ScriptPackage.Private);
        if (NativeLinux.TryGetNodeIdentity(root) is not null || Environment.ProcessPath != source + "/hvo-sky-install")
            throw new InvalidDataException();
        var approval = JsonSerializer.Deserialize<Approval>(ScriptPackage.Read(source + "/approval.json", 0, 4096),
            ScriptBinding.Strict);
        var inventory = ScriptPackage.Read(source + "/registrations.json", 0, ScriptInventory.MaximumBytes);
        if (approval is null || approval.Instance != instance || approval.Build != InstallerBuildIdentity.Current ||
            approval.MachineSha256 != ScriptPackage.Machine() || approval.RegistrationSha256 != ScriptBinding.Hash(inventory))
            throw new InvalidDataException();
        var registrations = ScriptInventory.Parse(inventory, instance);
        using var installer = ScriptPackage.Open(source + "/hvo-sky-install", 0, ScriptPackage.Executable, MaximumPackage);
        if (Convert.ToHexString(SHA256.HashData(installer)) != approval.PackageSha256) throw new InvalidDataException();
        ScriptPackage.VerifyTools(source + "/tools", 0);

        var key = RandomNumberGenerator.GetBytes(ScriptBinding.KeyBytes);
        try
        {
            var binding = new ScriptBinding(instance, Guid.NewGuid(), approval.Build, approval.ImageDigest,
                CustomScriptSyscallPolicy.Native.Identity, approval.PackageSha256, approval.MachineSha256, approval.ClientUid,
                approval.ClientGid, approval.ServiceUid, approval.ServiceGid, ScriptBinding.Hash(key),
                [.. registrations.Select(ScriptSlot.From)]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(binding, ScriptBinding.Strict);
            var digest = ScriptBinding.Hash(bytes);
            _ = ScriptBinding.Parse(bytes, instance, digest);
            ScriptIdentity.RequireAccount(binding);
            Publish(source, installer, binding, bytes, digest, key, inventory);
            return digest;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Publish(string source, FileStream installer, ScriptBinding binding, byte[] bytes,
        string digest, byte[] key, byte[] inventory)
    {
        var stage = ScriptPackage.Root + $"/.stage-{binding.Generation:N}";
        using var parent = NativeLinux.OpenDirectoryNoFollow(ScriptPackage.Root);
        PublishStage(new LinuxStage(stage, parent, binding.Instance, WriteAndFlushContents));

        void WriteAndFlushContents()
        {
            var service = stage + "/service";
            var client = stage + "/client";
            var group = binding.ServiceGid;
            Subdirectory(service, 0, group, ScriptPackage.Executable);
            Subdirectory(client, 0, binding.ClientGid, ScriptPackage.Executable);
            Subdirectory(service + "/tools", 0, group, ScriptPackage.Executable);
            foreach (var (name, _) in ScriptPackage.Tools(RuntimeInformation.ProcessArchitecture))
                CopyTool(source, service, name, group);
            ScriptPackage.VerifyTools(service + "/tools", group);
            installer.Position = 0;
            Write(service + "/hvo-script", group, ScriptPackage.Executable, installer);
            VerifyExecutable(service, binding);
            WriteBytes(service + "/registrations.json", group, inventory);
            WriteBytes(service + "/binding.json", group, bytes);
            WriteBytes(service + "/key", group, key);
            WriteBytes(client + "/binding.json", binding.ClientGid, bytes);
            WriteBytes(client + "/key", binding.ClientGid, key);
            Subdirectory(stage + "/ipc", binding.ServiceUid, binding.ClientGid, ScriptPackage.IpcMode);

            var units = stage;
            foreach (var name in new[] { "home", ".config", "systemd", "user", "default.target.wants" })
            {
                units += "/" + name;
                Subdirectory(units, 0, group, ScriptPackage.Executable);
            }
            var configuration = Path.GetDirectoryName(units)!;
            WriteBytes(configuration + "/" + UnitName, group, Encoding.UTF8.GetBytes(Unit(binding.Instance, digest)));
            File.CreateSymbolicLink(units + "/" + UnitName, "../" + UnitName);
            foreach (var directory in Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories).OrderDescending(StringComparer.Ordinal))
                NativeLinux.FlushDirectory(directory);
        }
    }

    // All operations refer to this one unpublished generation and its already opened parent.
    internal interface IStage
    {
        bool Occupied { get; }
        void CreatePrivate();
        void WriteAndFlushContents();
        void AllowTraversal();
        void FlushStage();
        void RenameNoReplace();
        bool StageDirectoryExists { get; }
        void RestrictAccess();
        bool IpcDirectoryExists { get; }
        void RemoveEmptyIpc();
        void RemovePrivateTree();
        void FlushParent();
    }

    internal sealed class LinuxStage(string stage, SafeFileHandle parent, Guid instance, Action writeAndFlush) : IStage
    {
        public bool Occupied => NativeLinux.TryGetNodeIdentity(stage) is not null;
        public void CreatePrivate() => Directory.CreateDirectory(stage, ScriptPackage.Private);
        public void WriteAndFlushContents() => writeAndFlush();
        public void AllowTraversal() => File.SetUnixFileMode(stage, ScriptPackage.Traverse);
        public void FlushStage() => NativeLinux.FlushDirectory(stage);
        public void RenameNoReplace() => NativeLinux.RenameNodeAt(parent, Path.GetFileName(stage), instance.ToString("N"));
        public bool StageDirectoryExists => Directory.Exists(stage);
        public void RestrictAccess() => File.SetUnixFileMode(stage, ScriptPackage.Private);
        public bool IpcDirectoryExists => Directory.Exists(stage + "/ipc");
        public void RemoveEmptyIpc() => Directory.Delete(stage + "/ipc");
        public void RemovePrivateTree() => Directory.Delete(stage, recursive: true);
        public void FlushParent() => NativeLinux.FlushOpenDirectory(parent);
    }

    internal static void PublishStage(IStage stage)
    {
        if (stage.Occupied) throw new InvalidDataException();
        stage.CreatePrivate();
        try
        {
            stage.WriteAndFlushContents();
            stage.AllowTraversal();
            stage.FlushStage();
            stage.RenameNoReplace();
        }
        catch
        {
            // The only writable child (ipc) must still be empty. Never recursively delete another identity's tree.
            if (stage.StageDirectoryExists)
            {
                stage.RestrictAccess();
                if (stage.IpcDirectoryExists) stage.RemoveEmptyIpc();
                stage.RemovePrivateTree();
            }
            throw;
        }
        // A late flush failure leaves the published generation intact for inspection.
        stage.FlushParent();
    }

    private static void CopyTool(string source, string service, string name, uint group)
    {
        using var tool = ScriptPackage.Open(source + "/tools/" + name, 0, ScriptPackage.Executable, 4 * 1024 * 1024);
        Write(service + "/tools/" + name, group, ScriptPackage.Executable, tool);
    }

    internal static void VerifyExecutable(string service, ScriptBinding binding)
    {
        using var installed = ScriptPackage.Open(service + "/hvo-script", binding.ServiceGid,
            ScriptPackage.Executable, MaximumPackage);
        if (Convert.ToHexString(SHA256.HashData(installed)) != binding.PackageSha256) throw new InvalidDataException();
    }

    private static void Subdirectory(string path, uint uid, uint gid, UnixFileMode mode)
    {
        Directory.CreateDirectory(path, ScriptPackage.Private);
        NativeLinux.ChangeOwner(path, uid, gid);
        File.SetUnixFileMode(path, mode);
        ScriptPackage.RequireDirectory(path, uid, gid, mode);
    }

    private static void WriteBytes(string path, uint gid, byte[] bytes)
    {
        using var source = new MemoryStream(bytes, writable: false);
        Write(path, gid, ScriptPackage.Readable, source);
    }

    private static void Write(string path, uint gid, UnixFileMode mode, Stream source)
    {
        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(destination);
        NativeLinux.ChangeOwner(path, 0, gid);
        File.SetUnixFileMode(path, mode);
        destination.Flush(flushToDisk: true);
    }

    internal static string Unit(Guid instance, string digest) => $"""
        [Unit]
        Description=HVO registered script executor {instance:N}

        [Service]
        Type=exec
        Slice=app.slice
        ExecStart={ScriptPackage.DirectoryFor(instance)}/service/hvo-script internal-script-companion {instance:N} {digest}
        Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=%t/hvo-script-bundle
        Environment=DOTNET_EnableDiagnostics=0
        Environment=DOTNET_PROCESSOR_COUNT=1
        NoNewPrivileges=yes
        UMask=0007
        LimitCORE=0
        TasksMax=64
        MemoryMax=192M
        MemorySwapMax=0
        CPUQuota=50%
        KillMode=control-group
        TimeoutStopSec=340
        Restart=on-failure
        RestartSec=10

        [Install]
        WantedBy=default.target

        """;
}
