using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

/// <summary>Verifies the launcher tools in the immutable CameraAgent image independently of the host execution probe.</summary>
public static class CustomScriptSandboxPackage
{
    public const string VerificationArgument = "--verify-custom-script-package";
    internal const string InvalidReason = "script.sandbox-package-invalid";
    internal const string ManifestName = "prerequisites.sha256";
    internal const int MaximumToolBytes = 8 * 1024 * 1024;
    private const string ManifestDirectory = "/usr/share/hvo/custom-script-sandbox";
    private const string ToolDirectory = "/usr/bin";
    private const int MaximumManifestBytes = 1024;
    private const int DigestCharacters = 64;
    private const UnixFileMode UnsafeWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
    private const UnixFileMode ToolAccess = UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static readonly string[] ToolPaths =
    [
        LinuxCustomScriptSandbox.Bubblewrap, LinuxCustomScriptSandbox.BusyBox,
        LinuxCustomScriptSandbox.Prlimit, LinuxCustomScriptSandbox.SystemdRun
    ];

    /// <summary>Returns a content-free reason code if the image's required package is missing or invalid.</summary>
    public static string? VerifyInstalledPackage()
        => Verify(Environment.GetEnvironmentVariable(CameraAgentCustomScriptPackage.EnvironmentVariable),
            RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture, ManifestDirectory, ToolDirectory)
            ? null : InvalidReason;

    internal static bool Verify(string? declaredPolicy, Architecture processArchitecture, Architecture osArchitecture,
        string manifestDirectory, string toolDirectory)
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian || processArchitecture != Architecture.X64 ||
            osArchitecture != Architecture.X64 || declaredPolicy != CameraAgentCustomScriptPackage.X64Policy) return false;

        try
        {
            using var manifest = SecureFileSystem.OpenRegularFileReadOnlyNoFollow(manifestDirectory, ManifestName, MaximumManifestBytes);
            if (manifest.Status != RegularFileOpenStatus.Opened) return false;
            using var receipt = new FileStream(manifest.DetachHandle(), FileAccess.Read);
            var manifestMode = File.GetUnixFileMode(receipt.SafeFileHandle);
            if ((manifestMode & UnixFileMode.OtherRead) == 0 || (manifestMode & UnsafeWrite) != 0) return false;

            Span<byte> bytes = stackalloc byte[MaximumManifestBytes + 1];
            var length = receipt.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > MaximumManifestBytes) return false;
            var lines = Encoding.ASCII.GetString(bytes[..length]).Split('\n');
            var policy = CustomScriptSyscallPolicy.ForArchitecture(Architecture.X64)!;
            if (lines.Length != ToolPaths.Length + 2 || lines[0] != policy.Identity || lines[^1].Length != 0) return false;

            for (var index = 0; index < ToolPaths.Length; index++)
            {
                var path = ToolPaths[index];
                var suffix = "  " + path;
                var line = lines[index + 1];
                if (line.Length != DigestCharacters + suffix.Length || !line.EndsWith(suffix, StringComparison.Ordinal) ||
                    !VerifyTool(toolDirectory, path, line[..DigestCharacters], policy)) return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("linux")]
    private static bool VerifyTool(string directory, string path, string checksum, CustomScriptSyscallPolicy policy)
    {
        using var tool = SecureFileSystem.OpenRegularFileReadOnlyNoFollow(directory, Path.GetFileName(path), MaximumToolBytes);
        if (tool.Status != RegularFileOpenStatus.Opened || tool.SizeBytes == 0) return false;
        using var handle = tool.DetachHandle();
        var mode = File.GetUnixFileMode(handle);
        if ((mode & ToolAccess) != ToolAccess || (mode & (UnsafeWrite | UnixFileMode.SetUser | UnixFileMode.SetGroup)) != 0)
            return false;

        using var binary = new FileStream(handle, FileAccess.Read);
        if (!MatchesChecksum(binary, checksum)) return false;
        if (path != LinuxCustomScriptSandbox.BusyBox) return true;
        binary.Position = 0;
        return LinuxCustomScriptSandbox.IsStaticElf(binary, policy);
    }

    private static bool MatchesChecksum(Stream binary, string expected)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[4096];
        var remaining = MaximumToolBytes;
        while (remaining >= 0)
        {
            var read = binary.Read(buffer[..Math.Min(buffer.Length, remaining + 1)]);
            if (read == 0) return Convert.ToHexStringLower(sha256.GetHashAndReset()) == expected;
            sha256.AppendData(buffer[..read]);
            remaining -= read;
        }
        return false;
    }
}
