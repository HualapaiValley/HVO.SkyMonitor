using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal static class ScriptDeployment
{
    private const string Selector = "HVO_SCRIPT_COMPANION";
    private const string Client = "/run/hvo-script-client";
    private const string Ipc = "/run/hvo-script-ipc";

    internal static void Admit(Guid instance, string digest, AcquiredImage? image, uint uid, uint gid)
    {
        try
        {
            ScriptPackage.RequireRoot();
            ScriptPackage.RequireProfile();
            var root = ScriptPackage.DirectoryFor(instance);
            ScriptPackage.RequireDirectory(root, 0, 0, ScriptPackage.Traverse);
            ScriptPackage.RequireDirectory(root + "/client", 0, gid, ScriptPackage.Executable);
            var bytes = ScriptPackage.Read(root + "/client/binding.json", gid, ScriptBinding.MaximumBytes);
            var binding = ScriptBinding.Parse(bytes, instance, digest);
            VerifyRelease(binding, image, uid, gid, ScriptPackage.Machine());
            ScriptIdentity.RequireAccount(binding);
            ScriptPackage.RequireDirectory(root + "/ipc", binding.ServiceUid, gid, ScriptPackage.IpcMode);
            var key = ScriptPackage.Read(root + "/client/key", gid, ScriptBinding.KeyBytes);
            try
            {
                if (key.Length != ScriptBinding.KeyBytes || ScriptBinding.Hash(key) != binding.KeySha256)
                    throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception exception) when (exception is InstallerException or IOException or InvalidDataException or
            JsonException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw InstallerException.Refused("The selected script companion does not match this release, machine or instance.");
        }
    }

    internal static void VerifyRelease(ScriptBinding binding, AcquiredImage? image, uint uid, uint gid, string machineSha256)
    {
        var platform = "linux/" + ReleaseAcquirer.HostImageArchitecture();
        if (image is null || image.Image.Platform != platform ||
            image.Image.Version + "+" + image.Image.Commit != binding.Build ||
            image.Image.Commit != image.Release.Commit || image.Image.Version != image.Release.Version ||
            image.Release.CameraAgent is not { } camera || image.Image.DigestReference != camera.DigestReference ||
            !string.Equals(PathPrograms.InstallerAsset(image.VerifiedRelease).Sha256, binding.PackageSha256, StringComparison.OrdinalIgnoreCase) ||
            camera.ArchiveFor(platform)?.ManifestDigest != binding.ImageDigest ||
            uid != binding.ClientUid || gid != binding.ClientGid || machineSha256 != binding.MachineSha256)
            throw new InvalidDataException();
    }

    internal static byte[] ReadInstalledBinding(Guid instance, uint gid)
    {
        ScriptPackage.RequireRoot();
        var root = ScriptPackage.DirectoryFor(instance);
        ScriptPackage.RequireDirectory(root, 0, 0, ScriptPackage.Traverse);
        ScriptPackage.RequireDirectory(root + "/client", 0, gid, ScriptPackage.Executable);
        return ScriptPackage.Read(root + "/client/binding.json", gid, ScriptBinding.MaximumBytes);
    }

    internal static void VerifyImageChange(LifecycleRequest request, InstanceManifest manifest,
        LifecycleOperationState? operation, AcquiredImage? release, Func<Guid, uint, byte[]> readBinding)
    {
        // Both the candidate and the predecessor that recovery can restart must keep the same Docker image.
        var imageId = manifest.Image.ImageId;
        if ((operation is { MutationStarted: true } &&
             (operation.OriginalImage?.ImageId != imageId || operation.CandidateImage?.ImageId != imageId)) ||
            (request.Operation == LifecycleOperationKind.Rollback &&
             manifest.PreviousImage is { } previous && previous.ImageId != imageId))
            throw ImageChangeRefused();

        ScriptBinding binding;
        try
        {
            // The retained binding belongs to the installed image, which can predate this lifecycle executable.
            binding = ScriptBinding.Parse(readBinding(manifest.InstanceId, manifest.RuntimeGid), manifest.InstanceId,
                manifest.ScriptCompanionSha256!, requireCurrentBuild: false);
            if (binding.ClientUid != manifest.RuntimeUid || binding.ClientGid != manifest.RuntimeGid)
                throw new InvalidDataException();
        }
        catch (Exception exception) when (exception is InstallerException or IOException or InvalidDataException or
            JsonException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw InstallerException.Refused("The admitted script companion binding could not be verified.");
        }

        // Rollback retains the admitted native manifest through the authenticated binding and the same Docker image ID.
        if (request.Operation == LifecycleOperationKind.Rollback) return;

        if (release is null
            ? request.ImageArchive is not null || request.ImageReference != binding.ImageDigest || imageId != binding.ImageDigest
            : release.Image.NativeManifestDigest != binding.ImageDigest ||
              release.Image.ImageIds?.Contains(imageId, StringComparer.Ordinal) != true)
            throw ImageChangeRefused();
    }

    private static InstallerException ImageChangeRefused() => InstallerException.Refused(
        "Script companion authority is bound to the originally admitted image digest and cannot transfer to a different image. " +
        "Use the original release to reapply the admitted image.");

    private const string EnvironmentAnchor = "      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n";
    private const string VolumesAnchor = "    volumes:\n";
    private const string CameraService = "services:\n  cameraagent:\n";

    internal static string Attach(string template, Guid instance, string digest)
    {
        if (!ScriptBinding.IsHash(digest) || instance == Guid.Empty || HasAttachment(template) ||
            !template.StartsWith(CameraService, StringComparison.Ordinal)) throw new InvalidDataException();
        var environment = template.IndexOf(EnvironmentAnchor, StringComparison.Ordinal);
        var volumes = template.IndexOf(VolumesAnchor, StringComparison.Ordinal);
        if (environment < 0 || volumes <= environment || !InCameraService(template, volumes)) throw new InvalidDataException();
        return template.Insert(volumes + VolumesAnchor.Length, Binds(instance))
            .Insert(environment + EnvironmentAnchor.Length, Selection(instance, digest));
    }

    private static bool InCameraService(string template, int index)
    {
        foreach (var line in template.AsSpan(CameraService.Length, index - CameraService.Length).EnumerateLines())
            if (!line.IsWhiteSpace() && !line.StartsWith("    ", StringComparison.Ordinal)) return false;
        return true;
    }

    private static string Selection(Guid instance, string digest) => $"      {Selector}: \"{instance:N}/{digest}\"\n";

    private static string Binds(Guid instance)
    {
        var root = ScriptPackage.DirectoryFor(instance);
        return Bind(root + "/client", Client) + Bind(root + "/ipc", Ipc);

        static string Bind(string source, string destination) => $"""
                  - type: bind
                    source: {source}
                    target: {destination}
                    read_only: true
                    bind:
                      create_host_path: false

            """;
    }

    internal static bool HasAttachment(string text) =>
        Mentions(text, Selector, variable: true) || Mentions(text, Client) ||
        Mentions(text, Ipc) || Mentions(text, ScriptPackage.Root);

    // A distinct selector or sibling directory is unrelated. A nested mount is still a conflict.
    private static bool Mentions(ReadOnlySpan<char> text, string marker, bool variable = false)
    {
        var comparison = variable ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (true)
        {
            var index = text.IndexOf(marker, comparison);
            if (index < 0) return false;
            var start = !variable || index == 0 || !IsName(text[index - 1]);
            text = text[(index + marker.Length)..];
            if (start && (text.IsEmpty || !IsName(text[0]))) return true;
        }

        bool IsName(char value) => char.IsAsciiLetterOrDigit(value) || value == '_' || !variable && value is '-' or '.';
    }

    /// <summary>Accept only the exact reversible installer transformation of the authenticated original.</summary>
    internal static string WithoutAttachment(string text, Guid instance, string? digest)
    {
        if (digest is null)
        {
            if (HasAttachment(text)) throw InvalidAttachment();
            return text;
        }
        if (!ScriptBinding.IsHash(digest) || instance == Guid.Empty) throw InvalidAttachment();
        var detached = text.Replace(EnvironmentAnchor + Selection(instance, digest), EnvironmentAnchor, StringComparison.Ordinal)
            .Replace(VolumesAnchor + Binds(instance), VolumesAnchor, StringComparison.Ordinal);
        if (HasAttachment(detached) || detached.Contains(digest, StringComparison.Ordinal)) throw InvalidAttachment();
        try
        {
            if (Attach(detached, instance, digest) != text) throw InvalidAttachment();
        }
        catch (InvalidDataException) { throw InvalidAttachment(); }
        return detached;
    }

    internal static InstallerException InvalidAttachment() =>
        InstallerException.Refused("The script attachment differs from the authenticated installation.");

    internal static void Verify(JsonElement container, InstallationPaths paths, string? digest, uint uid, uint gid,
        string? deepSkyRoot = null)
    {
        var config = container.GetProperty("Config");
        var selectors = config.TryGetProperty("Env", out var env) && env.ValueKind == JsonValueKind.Array
            ? env.EnumerateArray().Select(static value => value.GetString()).OfType<string>()
                .Where(static value => value.StartsWith(Selector + "=", StringComparison.Ordinal)).ToArray()
            : [];
        var mounts = container.TryGetProperty("Mounts", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().ToArray() : [];
        if (digest is null)
        {
            if (selectors.Length != 0 || mounts.Any(static mount =>
                mount.TryGetProperty("Destination", out var target) && target.ValueKind == JsonValueKind.String &&
                    (Mentions(target.GetString(), Client) || Mentions(target.GetString(), Ipc)) ||
                mount.TryGetProperty("Source", out var source) && source.ValueKind == JsonValueKind.String &&
                    Mentions(source.GetString(), ScriptPackage.Root)))
                throw InstallerException.Refused("An unregistered script companion is attached to CameraAgent.");
            return;
        }
        if (!Guid.TryParseExact(Path.GetFileName(paths.InstanceRoot), "D", out var instance) || instance == Guid.Empty)
            throw InvalidAttachment();
        var host = container.GetProperty("HostConfig");
        if (!ScriptBinding.IsHash(digest) || selectors is not [var selector] || selector != $"{Selector}={instance:N}/{digest}" ||
            config.GetProperty("User").GetString() != FormattableString.Invariant($"{uid}:{gid}") || uid == 0 || gid == 0 ||
            !host.GetProperty("ReadonlyRootfs").GetBoolean() || host.GetProperty("Privileged").GetBoolean() ||
            !host.GetProperty("CapDrop").EnumerateArray().Any(static value => value.GetString() == "ALL") ||
            !host.GetProperty("SecurityOpt").EnumerateArray().Select(static value => value.GetString())
                .SequenceEqual(["no-new-privileges:true"], StringComparer.Ordinal) ||
            !Empty(host, "CapAdd") || !Empty(host, "Devices") || !Empty(host, "GroupAdd") ||
            SharesHost(host, "PidMode") || SharesHost(host, "IpcMode") || SharesHost(host, "NetworkMode") ||
            container.TryGetProperty("AppArmorProfile", out var profile) && profile.GetString() == "unconfined" ||
            !ExactMounts(mounts, paths, instance, deepSkyRoot))
            throw InstallerException.Refused("CameraAgent does not match the isolated script companion installation.");

        static bool SharesHost(JsonElement host, string property) =>
            host.TryGetProperty(property, out var mode) && mode.GetString() == "host";

        static bool Empty(JsonElement host, string property) => host.TryGetProperty(property, out var value) &&
            (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0);
    }

    // Check every source and destination. Otherwise an extra control socket could hide under a normal data mount.
    // Both verification paths run after owner bootstrap has removed the temporary password bind.
    private static bool ExactMounts(JsonElement[] mounts, InstallationPaths paths, Guid instance, string? deepSkyRoot)
    {
        var root = ScriptPackage.DirectoryFor(instance);
        var expected = new Dictionary<string, (string Source, bool Writable)>(StringComparer.Ordinal)
        {
            [Client] = (root + "/client", false),
            [Ipc] = (root + "/ipc", false),
            ["/run/hvo-secrets"] = (Path.Combine(paths.ConfigRoot, "secrets"), false),
            ["/app/cameraagent.deploy.json"] = (Path.Combine(paths.ConfigRoot, "camera-module.json"), false),
            ["/app/catalog"] = (paths.CatalogRoot, false),
            ["/app/App_Data"] = (Path.Combine(paths.StateRoot, "identity"), true),
            ["/app/DataProtection-Keys"] = (Path.Combine(paths.StateRoot, "data-protection"), true),
            ["/app/data/provisioning"] = (Path.Combine(paths.StateRoot, "provisioning"), true),
            ["/app/data/raw"] = (Path.Combine(paths.StateRoot, "raw"), true),
            ["/app/data/archive"] = (Path.Combine(paths.StateRoot, "archive"), true)
        };
        if (deepSkyRoot is not null) expected.Add("/app/deep-sky-catalog", (deepSkyRoot, false));
        var sawTemporary = false;
        foreach (var mount in mounts)
        {
            if (!mount.TryGetProperty("Destination", out var target) || target.GetString() is not { } destination ||
                !mount.TryGetProperty("Type", out var type)) return false;
            if (destination == "/tmp" && !sawTemporary && type.GetString() == "tmpfs")
            {
                sawTemporary = true;
                continue;
            }
            if (type.GetString() != "bind" || !expected.Remove(destination, out var bind) ||
                !mount.TryGetProperty("Source", out var source) || source.GetString() != bind.Source ||
                !mount.TryGetProperty("RW", out var mode) || mode.ValueKind != (bind.Writable ? JsonValueKind.True : JsonValueKind.False))
                return false;
        }
        return expected.Count == 0;
    }
}
