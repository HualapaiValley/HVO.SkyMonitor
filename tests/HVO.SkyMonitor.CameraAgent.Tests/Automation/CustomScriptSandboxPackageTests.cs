using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.CameraAgent.Tests.Automation;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
[OSCondition(OperatingSystems.Linux, IgnoreMessage = "Uses Linux image paths and executable modes.")]
[SupportedOSPlatform("linux")]
public sealed class CustomScriptSandboxPackageTests
{
    [TestMethod]
    public void MatchingX64ToolsCanBeVerifiedWithoutAServiceManager()
    {
        using var package = new PackageFixture();
        Assert.IsTrue(package.Verify());
    }

    [TestMethod]
    [DoNotParallelize]
    public void SandboxProbeRefusesAnInvalidPackageBeforeHostPrerequisiteChecks()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        if (architecture != RuntimeInformation.OSArchitecture || !BitConverter.IsLittleEndian ||
            CustomScriptSyscallPolicy.ForArchitecture(architecture) is null)
        {
            Assert.Inconclusive("Requires a native Linux x64 or ARM64 process.");
        }

        const string variable = CameraAgentCustomScriptPackage.EnvironmentVariable;
        var original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "invalid-package-test-policy");
            Assert.AreEqual(CustomScriptSandboxPackage.InvalidReason, LinuxCustomScriptSandbox.ProbeUnavailableReason());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [TestMethod]
    [DataRow("bwrap")]
    [DataRow("busybox")]
    [DataRow("prlimit")]
    [DataRow("systemd-run")]
    public void EachToolMustBePresentAndMatchItsRecordedBytes(string tool)
    {
        using var package = new PackageFixture();
        var path = package.Tool(tool);
        var original = File.ReadAllBytes(path);
        File.Delete(path);
        Assert.IsFalse(package.Verify());

        package.WriteTool(tool, original);
        Assert.IsTrue(package.Verify());

        original[^1] ^= 1;
        package.WriteTool(tool, original);
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("wrong-policy")]
    [DataRow("missing-entry")]
    [DataRow("duplicate-entry")]
    [DataRow("wrong-path")]
    [DataRow("bad-digest")]
    [DataRow("uppercase-digest")]
    [DataRow("trailing-entry")]
    [DataRow("trailing-blank-line")]
    [DataRow("over-size-limit")]
    public void InvalidManifestsRefuseThePackage(string fault)
    {
        using var package = new PackageFixture();
        var manifest = File.ReadAllLines(package.Manifest);
        switch (fault)
        {
            case "missing": File.Delete(package.Manifest); break;
            case "wrong-policy": manifest[0] = "hvo-custom-script-linux-arm64-v1"; break;
            case "missing-entry": manifest = manifest[..^1]; break;
            case "duplicate-entry": manifest[2] = manifest[1]; break;
            case "wrong-path": manifest[1] = manifest[1].Replace("/usr/bin/bwrap", "/tmp/bwrap", StringComparison.Ordinal); break;
            case "bad-digest": manifest[1] = "z" + manifest[1][1..]; break;
            case "uppercase-digest": manifest[1] = manifest[1][..64].ToUpperInvariant() + manifest[1][64..]; break;
            case "trailing-entry": manifest = [.. manifest, manifest[1]]; break;
            case "trailing-blank-line": manifest = [.. manifest, string.Empty]; break;
            case "over-size-limit": manifest = [new string('x', 1025)]; break;
        }
        if (fault != "missing")
        {
            File.WriteAllText(package.Manifest, string.Join('\n', manifest) + "\n");
        }
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow(PackageFixture.ReadableManifest | UnixFileMode.GroupWrite)]
    [DataRow(PackageFixture.ReadableManifest | UnixFileMode.OtherWrite)]
    [DataRow(PackageFixture.ReadableManifest & ~UnixFileMode.OtherRead)]
    public void ManifestMustBeReadableAndProtectedFromUnprivilegedWrites(UnixFileMode mode)
    {
        using var package = new PackageFixture();
        File.SetUnixFileMode(package.Manifest, mode);
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow(null, Architecture.X64, Architecture.X64)]
    [DataRow("", Architecture.X64, Architecture.X64)]
    [DataRow("hvo-custom-script-linux-arm64-v1", Architecture.X64, Architecture.X64)]
    [DataRow(CameraAgentCustomScriptPackage.X64Policy, Architecture.Arm64, Architecture.X64)]
    [DataRow(CameraAgentCustomScriptPackage.X64Policy, Architecture.X64, Architecture.Arm64)]
    public void PackageRequiresTheX64PolicyAndNativeX64Architecture(string? declaration, Architecture process, Architecture os)
    {
        using var package = new PackageFixture();
        Assert.IsFalse(package.Verify(declaration, process, os));
    }

    [TestMethod]
    [DataRow((ushort)183, 0U)]
    [DataRow((ushort)62, 2U)]
    [DataRow((ushort)62, 3U)]
    public void DigestCannotMakeAForeignOrDynamicInterpreterAcceptable(ushort machine, uint segment)
    {
        using var package = new PackageFixture();
        package.WriteTool("busybox", CustomScriptInterpreterTests.Elf(machine, segment));
        package.WriteManifest();
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow("prlimit")]
    [DataRow(CustomScriptSandboxPackage.ManifestName)]
    public void SymlinksCannotSatisfyAnExactPackageEntry(string name)
    {
        using var package = new PackageFixture();
        var path = package.Tool(name);
        File.Move(path, path + ".real");
        File.CreateSymbolicLink(path, path + ".real");
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [DataRow(PackageFixture.Executable & ~UnixFileMode.OtherRead)]
    [DataRow(PackageFixture.Executable & ~UnixFileMode.OtherExecute)]
    [DataRow(PackageFixture.Executable | UnixFileMode.GroupWrite)]
    [DataRow(PackageFixture.Executable | UnixFileMode.OtherWrite)]
    [DataRow(PackageFixture.Executable | UnixFileMode.SetUser)]
    [DataRow(PackageFixture.Executable | UnixFileMode.SetGroup)]
    public void ToolsRequireSafeExecutableModes(UnixFileMode mode)
    {
        using var package = new PackageFixture();
        File.SetUnixFileMode(package.Tool("bwrap"), mode);
        Assert.IsFalse(package.Verify());
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(CustomScriptSandboxPackage.MaximumToolBytes + 1L)]
    public void ToolMustBeNonEmptyAndBoundedEvenWhenItsDigestMatches(long size)
    {
        using var package = new PackageFixture();
        using (var file = File.OpenWrite(package.Tool("systemd-run")))
            file.SetLength(size);
        package.WriteManifest();
        Assert.IsFalse(package.Verify());
    }

    private sealed class PackageFixture : IDisposable
    {
        internal const UnixFileMode ReadableManifest = UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        internal const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("script-package-");
        private static readonly string[] ToolNames = ["bwrap", "busybox", "prlimit", "systemd-run"];

        internal PackageFixture()
        {
            foreach (var tool in ToolNames)
                WriteTool(tool, tool == "busybox" ? CustomScriptInterpreterTests.Elf(62) : [1, 2, 3]);
            WriteManifest();
        }

        internal string Manifest => Tool(CustomScriptSandboxPackage.ManifestName);
        internal string Tool(string tool) => Path.Combine(_root.FullName, tool);

        internal void WriteTool(string tool, byte[] bytes)
        {
            File.WriteAllBytes(Tool(tool), bytes);
            File.SetUnixFileMode(Tool(tool), Executable);
        }

        internal void WriteManifest()
        {
            var entries = ToolNames.Select(name =>
            {
                using var stream = File.OpenRead(Tool(name));
                return $"{Convert.ToHexStringLower(SHA256.HashData(stream))}  /usr/bin/{name}";
            });
            File.WriteAllText(Manifest, CameraAgentCustomScriptPackage.X64Policy + "\n" + string.Join('\n', entries) + "\n");
            File.SetUnixFileMode(Manifest, ReadableManifest);
        }

        internal bool Verify(string? declaration = CameraAgentCustomScriptPackage.X64Policy,
            Architecture process = Architecture.X64, Architecture os = Architecture.X64)
            => CustomScriptSandboxPackage.Verify(declaration, process, os, _root.FullName, _root.FullName);

        public void Dispose() => _root.Delete(recursive: true);
    }
}
