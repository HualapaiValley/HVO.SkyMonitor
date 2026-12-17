using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

/// <summary>Only these fields cross the installation boundary. The ordered slots are part of the authentication context.</summary>
internal sealed record ScriptSlot(string Id, string Target, int TimeoutSeconds, int ScratchBytes, int OutputBytes, int ArgumentCount)
{
    internal static ScriptSlot From(CustomScriptRegistration script) => new(script.Id, script.Target,
        script.TimeoutSeconds, script.ScratchBytes, script.OutputBytes, script.Arguments.Count);

    internal bool Valid() => AutomationIdentifier.IsValid(Id, 48) && Target.StartsWith(Id + ".", StringComparison.Ordinal)
        && ScriptBinding.IsHash(Target[(Id.Length + 1)..]) && TimeoutSeconds is >= 1 and <= 300
        && ScratchBytes is >= 4096 and <= 8_388_608 && ScratchBytes >= Environment.SystemPageSize
        && OutputBytes is >= 256 and <= 1_048_576 && ArgumentCount is >= 0 and <= 16;
}

internal sealed record ScriptBinding(Guid Instance, Guid Generation, string Build, string ImageDigest,
    string Policy, string PackageSha256, string MachineSha256, uint ClientUid, uint ClientGid, uint ServiceUid,
    uint ServiceGid, string KeySha256, ScriptSlot[] Slots)
{
    internal const int MaximumBytes = 8192;
    internal const int KeyBytes = 32;
    internal static string? CurrentBuild => typeof(ScriptBinding).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    internal static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Strict)
    {
        MaxDepth = 8,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value));

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    internal static ScriptBinding Parse(ReadOnlySpan<byte> bytes, Guid instance, string digest, bool requireCurrentBuild = true)
    {
        if (bytes.Length is 0 or > MaximumBytes || digest != Hash(bytes) ||
            !OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != RuntimeInformation.OSArchitecture ||
            !BitConverter.IsLittleEndian ||
            JsonSerializer.Deserialize<ScriptBinding>(bytes, Strict) is not { } binding || !binding.Valid(instance, requireCurrentBuild))
            throw new InvalidDataException();
        return binding;
    }

    private bool Valid(Guid instance, bool requireCurrentBuild)
    {
        var plus = Build.IndexOf('+', StringComparison.Ordinal);
        return Instance == instance && Instance != Guid.Empty && Generation != Guid.Empty &&
            (!requireCurrentBuild || Build == CurrentBuild) && plus > 0 && Build.Length == plus + 41 &&
            Build[(plus + 1)..].All(char.IsAsciiHexDigitLower) &&
            ImageDigest.Length == 71 && ImageDigest.StartsWith("sha256:", StringComparison.Ordinal) &&
            ImageDigest[7..].All(char.IsAsciiHexDigitLower) && Policy == CustomScriptSyscallPolicy.Native.Identity &&
            IsHash(PackageSha256) && IsHash(MachineSha256) && IsHash(KeySha256) &&
            ClientUid is > 0 and < uint.MaxValue && ClientGid is > 0 and < uint.MaxValue &&
            ServiceUid is > 0 and < uint.MaxValue && ServiceGid is > 0 and < uint.MaxValue &&
            ClientUid != ServiceUid && ClientGid != ServiceGid && Slots is { Length: > 0 and <= 16 } &&
            Slots.All(static slot => slot is not null && slot.Valid()) &&
            Slots.Select(static slot => slot.Id).Distinct(StringComparer.Ordinal).Count() == Slots.Length;
    }
}
