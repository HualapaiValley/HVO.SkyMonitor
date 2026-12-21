using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

/// <summary>
/// The daemon identity and the host capabilities <c>docker info</c> reports that decide whether the CameraAgent
/// Compose resource limits are enforced, whether the Docker host has the CPUs and memory they name, and where Docker
/// stores images. A capability the daemon does not report is <see langword="null"/> and is treated as unsupported.
/// </summary>
internal sealed record DockerHostCapabilities(
    DockerDaemonIdentity Daemon,
    bool? MemoryLimit,
    bool? CpuCfsQuota,
    bool? PidsLimit,
    string? CgroupVersion,
    string? DockerRootDir,
    IReadOnlyList<string> Warnings,
    int? CpuCount = null,
    long? MemoryBytes = null);

internal sealed partial class DockerClient(IProcessRunner processRunner)
{
    private string? endpoint;

    internal sealed record ContainerRuntimeIdentity(bool Exists, bool Running, bool Healthy, string? ImageId)
    {
        public int? ProcessId { get; init; }

        internal string? ContainerId { get; init; }

        // Ephemeral Docker observation: only an explicit failed /alive check proves a running host unavailable.
        internal string? LivenessStatus { get; init; }

        /// <summary>
        /// The CPU, memory and PID limits Docker enforces on the container, as its <c>HostConfig</c> reports them, or
        /// <see langword="null"/> when it reports none of them. Docker reports an unset limit as zero.
        /// </summary>
        public ContainerResourceLimits? Limits { get; init; }
    }
    public async Task<DockerDaemonIdentity> PreflightAsync(CancellationToken cancellationToken)
    {
        var identity = await ReadDaemonIdentityAsync(cancellationToken).ConfigureAwait(false);
        await RunDockerAsync(["compose", "version", "--short"], cancellationToken).ConfigureAwait(false);
        return identity;
    }

    /// <summary>
    /// The installation preflight: the daemon identity, the Compose plugin, and the capabilities the host
    /// prerequisites evaluate, all from one <c>docker info</c> read. Lifecycle operations keep using
    /// <see cref="PreflightAsync"/>, so uninstall and purge never depend on these capabilities.
    /// </summary>
    public async Task<DockerHostCapabilities> ReadHostCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var daemonResult = await RunDockerAsync(["info", "--format", "{{json .}}"], cancellationToken).ConfigureAwait(false);
        DockerHostCapabilities capabilities;
        using (var daemonJson = JsonDocument.Parse(daemonResult.StandardOutput))
        {
            var daemon = daemonJson.RootElement;
            capabilities = new DockerHostCapabilities(
                ParseDaemonIdentity(daemon),
                OptionalBoolean(daemon, "MemoryLimit"),
                OptionalBoolean(daemon, "CpuCfsQuota"),
                OptionalBoolean(daemon, "PidsLimit"),
                OptionalString(daemon, "CgroupVersion"),
                OptionalString(daemon, "DockerRootDir"),
                daemon.TryGetProperty("Warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
                    ? warnings.EnumerateArray()
                        .Where(static warning => warning.ValueKind == JsonValueKind.String)
                        .Select(static warning => warning.GetString()!)
                        .ToArray()
                    : [],
                daemon.TryGetProperty("NCPU", out var cpus) && cpus.ValueKind == JsonValueKind.Number &&
                cpus.TryGetInt32(out var cpuCount) && cpuCount > 0
                    ? cpuCount
                    : null,
                daemon.TryGetProperty("MemTotal", out var memory) && memory.ValueKind == JsonValueKind.Number &&
                memory.TryGetInt64(out var memoryBytes) && memoryBytes > 0
                    ? memoryBytes
                    : null);
        }
        await RunDockerAsync(["compose", "version", "--short"], cancellationToken).ConfigureAwait(false);
        return capabilities;
    }

    private static bool? OptionalBoolean(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static string? OptionalString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Loads, pulls or finds the CameraAgent image a request names and reads its identity and contract labels. A
    /// <paramref name="release"/> selection additionally requires the image Docker resolved to be the release's: one of
    /// the identities its offline archive names, and labelled with the release's version and commit. A release image
    /// this call imports is removed again when it is refused, when Docker fails, or when the operation is cancelled, so
    /// a refused or abandoned release leaves Docker holding what it held.
    /// </summary>
    public async Task<(DockerDaemonIdentity Daemon, ImageInstallationIdentity Image)> PrepareImageAsync(
        InstallRequest request,
        bool allowMutation,
        ReleaseImageSelection? release,
        CancellationToken cancellationToken)
    {
        var added = allowMutation && release is not null
            ? await AbsentAsync(ReleaseIdentities(release), cancellationToken).ConfigureAwait(false)
            : [];
        try
        {
            return await PrepareImageCoreAsync(request, allowMutation, release, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (added.Count > 0)
        {
            // A cancellation is removed too: a load or pull it interrupted may already have imported the image.
            await UndoImportAsync(added, exception).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Checks an uncached, operator-supplied stack image before claiming the instance. A failed inspect alone
    /// cannot prove absence. Snapshot Docker's names and IDs before import and only undo names attributable
    /// to this pull or load. A refusal requires a successful removal and the original listing back.
    /// </summary>
    public async Task PrepareDirectStackImageAsync(InstallRequest request, CancellationToken cancellationToken)
    {
        var before = await ListImagesAsync(cancellationToken).ConfigureAwait(false);
        if (before.Any(image => image.Shows(request.ImageReference)))
            throw new InstallerException("Docker lists the requested CameraAgent image but could not inspect it. Check the local image before retrying.");

        var imports = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await PrepareImageCoreAsync(request, allowMutation: true, release: null, cancellationToken, imports)
                .ConfigureAwait(false);
            if (request.StorageLayout == CameraAgentStorageLayout.Silo)
                await SiloInstallation.EnsureFirstBootCapableAsync(this, request.ImageReference, required: true, cancellationToken)
                    .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception cause) when (imports.Count != 0)
        {
            await UndoDirectImportAsync(before, imports, cause).ConfigureAwait(false);
            throw;
        }
    }

    private async Task UndoDirectImportAsync(
        IReadOnlyList<ListedImage> before, HashSet<string> imports, Exception cause)
    {
        var protectedReference = false;
        try
        {
            // An interrupted import may have completed without returning its output. Never infer ownership of
            // unrelated images from the difference between listings, or remove a preexisting name or ID.
            var held = await ListImagesAsync(CancellationToken.None).ConfigureAwait(false);
            var preexistingIds = before.Select(image => image.Id).ToHashSet(StringComparer.Ordinal);
            var failed = false;
            foreach (var name in imports)
            {
                if (before.Any(image => image.Shows(name)) || !held.Any(image => image.Shows(name))) continue;
                // Removing a newly loaded tag can also delete the original repository digest and image.
                // Protect every pre-import ID regardless of how Docker originally listed it.
                if (held.Any(image => image.Shows(name) && preexistingIds.Contains(image.Id)))
                {
                    protectedReference = true;
                    continue;
                }
                // Even a new child can have an untagged parent that predates this import.
                var result = await RunDockerRawAsync(["image", "rm", "--no-prune", name], CancellationToken.None).ConfigureAwait(false);
                failed |= result.ExitCode != 0;
            }
            var after = await ListImagesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!failed && before.ToHashSet().SetEquals(after)) return;
        }
        catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
        {
            throw new InstallerException(
                $"Could not verify removal of the direct CameraAgent image after import ({Redaction.SafeDiagnostic(cleanup.Message)}). Check 'docker image ls --all --digests' before retrying.",
                cause);
        }
        throw new InstallerException(
            (protectedReference
                ? "Skipped removal of a new reference to protect a preexisting Docker image. The original image listing was not restored. "
                : "Docker could not cleanly remove the direct CameraAgent image and restore the original image listing. ") +
            "Check 'docker image ls --all --digests' before retrying.",
            cause);
    }

    /// <summary>
    /// Imports a release's image, loading its offline archive or pulling it by the digest release.json names, and checks
    /// what Docker then holds with <paramref name="validate"/> as well as against the release, before anything else is
    /// changed for it. Whatever this import added is removed again when the image is refused, when Docker fails, or when
    /// the operation is cancelled, so it leaves Docker holding what it held. A registry image's metadata must have been
    /// read and checked first (<see cref="ReadRegistryReleaseImageAsync"/>); these checks after the import are the second.
    /// Returns the image and the names this import added, which <see cref="UndoImportAsync"/> removes again when a later
    /// refusal undoes the import.
    /// </summary>
    public async Task<(ImageInstallationIdentity Image, IReadOnlyList<string> Added)> ImportReleaseImageAsync(
        InstallRequest request,
        ReleaseImageSelection release,
        Action<ImageInstallationIdentity> validate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(validate);
        var added = await AbsentAsync(ReleaseIdentities(release), cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, image) = await PrepareImageCoreAsync(request, allowMutation: true, release, cancellationToken)
                .ConfigureAwait(false);
            validate(image);
            return (image, added);
        }
        catch (Exception exception) when (added.Count > 0)
        {
            await UndoImportAsync(added, exception).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Removes the names an import added once <paramref name="cause"/> has stopped the operation: without force, never
    /// cancelled, and never a name Docker held before the import. A refusal says that nothing changed, so after one the
    /// names are read back from one listing of every image Docker holds (<see cref="HeldAsync"/>). When any is still
    /// listed, or the listing fails or cannot be read completely, the refusal becomes a failure that names the images and
    /// how to remove them (#1315 PR-1355-R4 R4-1, R5-1). Absence is proven only by a listing that succeeds: a failed
    /// command never proves that a name is gone. Any other cause stands as it is: a failure or an interruption never says
    /// that nothing changed.
    /// </summary>
    public async Task UndoImportAsync(IReadOnlyList<string> added, Exception cause)
    {
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(cause);
        if (added.Count == 0) return;
        await RemoveImagesAsync(added).ConfigureAwait(false);
        if (cause is not InstallerException { IsRefusal: true }) return;
        IReadOnlyList<string> left;
        try
        {
            left = await HeldAsync(added).ConfigureAwait(false);
        }
        catch (Exception reread) when (reread is not OutOfMemoryException)
        {
            throw new InstallerException(
                $"{cause.Message} The image this run imported may still be held: Docker's images could not be listed after removing it ({Redaction.SafeDiagnostic(reread.Message)}). Check with 'docker image ls --all --digests', and remove what is left with 'docker image rm {string.Join(' ', added)}'.",
                cause);
        }
        if (left.Count > 0)
        {
            throw new InstallerException(
                $"{cause.Message} Docker did not remove the image this run imported, so it is still held: {string.Join(", ", left)}. Remove it with 'docker image rm {string.Join(' ', left)}'.",
                cause);
        }
    }

    /// <summary>
    /// The names of <paramref name="names"/> Docker holds, from one structured listing of every image
    /// (<c>docker image ls --all --digests --no-trunc --format '{{json .}}'</c>). A name is gone only when a listing that
    /// succeeded, and whose every line was read, does not show it. A listing that exits non-zero, or any line of it that
    /// is not an image this installer reads, proves nothing and throws. Docker's error text is not read.
    /// </summary>
    private async Task<IReadOnlyList<string>> HeldAsync(IReadOnlyList<string> names)
    {
        var images = await ListImagesAsync(CancellationToken.None).ConfigureAwait(false);
        return [.. names.Where(name => images.Any(image => image.Shows(name)))];
    }

    private async Task<IReadOnlyList<ListedImage>> ListImagesAsync(CancellationToken cancellationToken)
    {
        var listing = await RunDockerRawAsync(
                ["image", "ls", "--all", "--digests", "--no-trunc", "--format", "{{json .}}"], cancellationToken)
            .ConfigureAwait(false);
        if (listing.ExitCode != 0)
        {
            throw new InstallerException("Docker could not list its images.");
        }
        return ParseImageListing(listing.StandardOutput);
    }

    private static readonly System.Buffers.SearchValues<char> LowerHexDigits = System.Buffers.SearchValues.Create("0123456789abcdef");

    /// <summary>
    /// Reads every line of an image listing as one image: a JSON object with a string <c>ID</c> that is a full
    /// <c>sha256</c> digest, and string <c>Repository</c>, <c>Tag</c> and <c>Digest</c>. Any other line refuses the whole
    /// listing, so nothing is concluded from a listing that was only partly read.
    /// </summary>
    internal static IReadOnlyList<ListedImage> ParseImageListing(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var images = new List<ListedImage>();
        foreach (var line in output.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var image = document.RootElement;
                var id = image.ValueKind == JsonValueKind.Object ? Text(image, "ID") : null;
                if (id is null || !id.StartsWith("sha256:", StringComparison.Ordinal) || id.Length != 71 ||
                    id.AsSpan(7).IndexOfAnyExcept(LowerHexDigits) >= 0 ||
                    Text(image, "Repository") is not { } repository || Text(image, "Tag") is not { } tag ||
                    Text(image, "Digest") is not { } digest)
                {
                    throw new InstallerException("Docker listed an image in a form this installer does not read.");
                }
                images.Add(new ListedImage(id, repository, tag, digest));
            }
            catch (JsonException exception)
            {
                throw new InstallerException("Docker listed an image in a form this installer does not read.", exception);
            }
        }
        return images;

        static string? Text(JsonElement image, string name)
            => image.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                ? text
                : null;
    }

    /// <summary>
    /// Reads a release's image from its registry, by the digest release.json names, and checks it without importing
    /// anything (<see cref="ReleaseRegistryImage"/>). Returns the image's configuration identity, which the caller holds to
    /// its own requirements before anything is pulled, and the selection extended by every identity the registry gave.
    /// </summary>
    public Task<(ImageInstallationIdentity Image, ReleaseImageSelection Release, ReleaseImageCapabilities Capabilities)> ReadRegistryReleaseImageAsync(
        ReleaseImageSelection release,
        CancellationToken cancellationToken)
        => ReleaseRegistryImage.ReadAsync(release, RunDockerRawAsync, cancellationToken);

    /// <summary>
    /// A release's image Docker does not hold yet, as a plan names it (#1384): as it was read and checked before any
    /// import, under the ID Docker will give it once it is imported, which the install, <c>status</c> and the install record
    /// then report. A daemon backed by the containerd image store names it by the release's image digest; the classic
    /// store by its configuration digest, which the checked image already carries.
    /// </summary>
    public async Task<ImageInstallationIdentity> PlannedReleaseImageAsync(
        ReleaseImageSelection release,
        ImageInstallationIdentity checkedImage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(checkedImage);
        var daemon = await RunDockerAsync(["info", "--format", "{{json .}}"], cancellationToken).ConfigureAwait(false);
        using var info = JsonDocument.Parse(daemon.StandardOutput);
        return UsesContainerdImageStore(info.RootElement)
            ? checkedImage with { ImageId = release.DigestReference[(release.DigestReference.LastIndexOf('@') + 1)..] }
            : checkedImage;
    }

    /// <summary>
    /// Whether <c>docker info</c> reports the containerd image store, whose storage driver is a containerd snapshotter
    /// (<c>DriverStatus</c> <c>driver-type</c> <c>io.containerd.snapshotter.v1</c>).
    /// </summary>
    internal static bool UsesContainerdImageStore(JsonElement info)
        => info.ValueKind == JsonValueKind.Object &&
           info.TryGetProperty("DriverStatus", out var status) && status.ValueKind == JsonValueKind.Array &&
           status.EnumerateArray().Any(static pair =>
               pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2 &&
               pair[0].ValueKind == JsonValueKind.String && pair[0].GetString() == "driver-type" &&
               pair[1].ValueKind == JsonValueKind.String &&
               pair[1].GetString()!.StartsWith("io.containerd.snapshotter.", StringComparison.Ordinal));

    /// <summary>Whether Docker already holds the release's image under any name it can have.</summary>
    public async Task<bool> HoldsReleaseImageAsync(ReleaseImageSelection release, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        var identities = ReleaseIdentities(release);
        return (await AbsentAsync(identities, cancellationToken).ConfigureAwait(false)).Count < identities.Length;
    }

    /// <summary>The names Docker can give a release's image: its digest reference, then its archive's identities.</summary>
    private static string[] ReleaseIdentities(ReleaseImageSelection release)
        => [.. new[] { release.DigestReference }.Concat(release.ImageIds ?? []).Distinct(StringComparer.Ordinal)];

    private async Task<List<string>> AbsentAsync(IEnumerable<string> references, CancellationToken cancellationToken)
    {
        var absent = new List<string>();
        foreach (var reference in references)
        {
            if (await TryInspectImageAsync(reference, cancellationToken).ConfigureAwait(false) is null)
            {
                absent.Add(reference);
            }
        }
        return absent;
    }

    /// <summary>
    /// Removes what an import added, best effort and without force: a name another image or a container now uses is
    /// left alone. It is never cancelled, so it also runs after a cancellation and a refused image is not left half
    /// removed.
    /// </summary>
    private async Task RemoveImagesAsync(IEnumerable<string> references)
    {
        foreach (var reference in references)
        {
            _ = await RunDockerRawAsync(["image", "rm", reference], CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<(DockerDaemonIdentity Daemon, ImageInstallationIdentity Image)> PrepareImageCoreAsync(
        InstallRequest request,
        bool allowMutation,
        ReleaseImageSelection? release,
        CancellationToken cancellationToken,
        HashSet<string>? directImports = null)
    {
        var identity = await ReadDaemonIdentityAsync(cancellationToken).ConfigureAwait(false);
        var architecture = identity.Architecture;
        await RunDockerAsync(["compose", "version", "--short"], cancellationToken).ConfigureAwait(false);
        HashSet<string>? loadedImageIds = null;

        if (request.ImageArchive is not null)
        {
            await using var archive = SafeFileSystem.OpenRegularFileRead(request.ImageArchive);
            var actual = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(
                archive,
                cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actual, request.ImageArchiveSha256, StringComparison.Ordinal))
            {
                throw new InstallerException("The image archive SHA-256 does not match the trusted input.");
            }
            if (allowMutation)
            {
                if (directImports is not null && request.ImageReference.StartsWith("sha256:", StringComparison.Ordinal))
                    await CheckDirectArchiveConfigAsync(archive, request.ImageReference[7..], cancellationToken).ConfigureAwait(false);
                var descriptorPath = $"/proc/{Environment.ProcessId}/fd/{archive.SafeFileHandle.DangerousGetHandle().ToInt64()}";
                directImports?.Add(request.ImageReference);
                var load = await RunDockerAsync(["image", "load", "--input", descriptorPath], cancellationToken)
                    .ConfigureAwait(false);
                loadedImageIds = await ReadLoadedImageIdsAsync(load.StandardOutput, directImports, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (allowMutation && !request.NoDownload && request.ImageReference.Contains('@', StringComparison.Ordinal))
        {
            directImports?.Add(request.ImageReference);
            await RunDockerAsync(["image", "pull", request.ImageReference], cancellationToken).ConfigureAwait(false);
        }

        // A daemon backed by the containerd image store addresses a loaded image by its index or manifest digest, while
        // the classic store addresses it by its configuration digest. A release's offline archive names all three, so
        // resolve the candidate the daemon actually knows instead of assuming one store's identity scheme.
        var reference = request.ImageReference;
        var inspectResult = reference.Length == 0
            ? null
            : await TryInspectImageAsync(reference, cancellationToken).ConfigureAwait(false);
        if (inspectResult is null && release?.ImageIds is { } releaseImageIds)
        {
            foreach (var candidate in releaseImageIds.Where(candidate => !string.Equals(candidate, reference, StringComparison.Ordinal)))
            {
                inspectResult = await TryInspectImageAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (inspectResult is not null)
                {
                    reference = candidate;
                    break;
                }
            }
        }
        if (inspectResult is null)
        {
            throw new InstallerException(
                $"Docker could not inspect the CameraAgent image '{(reference.Length == 0 ? "(unnamed)" : reference)}'.");
        }
        using var inspectJson = JsonDocument.Parse(inspectResult.StandardOutput);
        var image = inspectJson.RootElement[0];
        var imageId = image.GetProperty("Id").GetString() ?? throw new InstallerException("Docker image ID is missing.");
        if (loadedImageIds is not null && !loadedImageIds.Contains(imageId))
        {
            throw new InstallerException("The loaded archive did not contain the requested immutable image.");
        }
        var imageArchitecture = NormalizeArchitecture(image.GetProperty("Architecture").GetString());
        if (image.GetProperty("Os").GetString() != "linux" || imageArchitecture != architecture)
        {
            throw new InstallerException("The CameraAgent image platform does not match the Docker daemon.");
        }

        if (reference.StartsWith("sha256:", StringComparison.Ordinal) &&
            !string.Equals(reference, imageId, StringComparison.Ordinal))
        {
            throw release is null
                ? new InstallerException("The loaded image ID does not match --image-ref.")
                : InstallerException.Refused(
                    $"The CameraAgent image Docker resolved is not the {release.Platform} image release {release.ReleaseTag} names.");
        }

        if (reference.Contains('@', StringComparison.Ordinal))
        {
            var digests = image.GetProperty("RepoDigests").EnumerateArray().Select(static item => item.GetString()).ToArray();
            if (!digests.Contains(reference, StringComparer.Ordinal))
            {
                throw new InstallerException("The pulled image does not expose the requested repository digest.");
            }
        }

        var labels = image.TryGetProperty("Config", out var imageConfig) &&
                     imageConfig.TryGetProperty("Labels", out var imageLabels)
            ? imageLabels
            : default;
        if (request.StackPreset is not null)
            CameraConfiguration.RequireStackSupport(CameraAgentImageLabels.Label(labels, CameraConfiguration.StackLabel));
        var installationIdentity = CameraAgentImageLabels.Identity(
            request.ImageArchive is null ? "registry" : "archive",
            reference,
            imageId,
            imageArchitecture,
            request.ImageArchiveSha256,
            labels);
        if (release is not null)
        {
            EnsureReleaseImageAgreement(
                release, imageId, installationIdentity.Component, CameraAgentImageLabels.Label(labels, "org.opencontainers.image.version"),
                installationIdentity.SourceRevision, CameraAgentImageLabels.Label(labels, "org.opencontainers.image.created"));
        }
        return (identity, installationIdentity);
    }

    /// <summary>
    /// Requires the image Docker resolved to be the release's. Its digest pins its bytes, labels included, so the image
    /// must be one the release's offline archive names for this platform, when the release has one, and must name the
    /// release's version, commit and created time, which a release build stamps into it. A mismatch stops the deployment
    /// before any state is touched, and what the step imported is removed, so it is a refusal (exit 3, #1315); an upgrade
    /// loads an offline archive after its journal entry, where the refusal is settled in the journal and exits 1. The
    /// message names only the release's own validated values, never the image's labels.
    /// </summary>
    private static void EnsureReleaseImageAgreement(
        ReleaseImageSelection release,
        string imageId,
        string? component,
        string? version,
        string? revision,
        string? created)
    {
        if (release.ImageIds is { } identities && !identities.Contains(imageId, StringComparer.Ordinal))
        {
            throw InstallerException.Refused(
                $"The CameraAgent image Docker resolved is not the {release.Platform} image release {release.ReleaseTag} names.");
        }
        if (component != "CameraAgent" || version != release.Version || revision != release.Commit || created != release.Created)
        {
            throw InstallerException.Refused(
                $"The CameraAgent image Docker resolved is not labelled as CameraAgent {release.Version} from commit " +
                $"{release.Commit}, created {release.Created}, as release {release.ReleaseTag} requires.");
        }
    }

    /// <summary>The limits a container's <c>HostConfig</c> imposes, or null when it reports none of them.</summary>
    private static ContainerResourceLimits? ReadLimits(JsonElement host)
    {
        static long Read(JsonElement host, string name)
            => host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
                ? number
                : 0;
        if (!host.TryGetProperty("NanoCpus", out _) && !host.TryGetProperty("Memory", out _) && !host.TryGetProperty("PidsLimit", out _))
        {
            return null;
        }
        var pids = Read(host, "PidsLimit");
        return new ContainerResourceLimits(
            Read(host, "NanoCpus") / 1_000_000_000m,
            Read(host, "Memory"),
            pids is > 0 and <= int.MaxValue ? (int)pids : 0,
            false,
            false);
    }

    internal async Task<ImageInstallationIdentity> ResolveRecoveryImageAsync(ImageInstallationIdentity retained,
        CancellationToken cancellationToken)
    {
        var reference = retained.ImmutableReference;
        var inspected = await TryInspectImageAsync(reference, cancellationToken).ConfigureAwait(false);
        if (inspected is null && reference != retained.ImageId)
        {
            reference = retained.ImageId;
            inspected = await TryInspectImageAsync(reference, cancellationToken).ConfigureAwait(false);
        }
        if (inspected is null)
            throw InstallerException.Refused("The sealed CameraAgent image could not be resolved on the replacement Docker daemon.");

        using var document = JsonDocument.Parse(inspected.StandardOutput);
        var image = document.RootElement[0];
        var id = image.GetProperty("Id").GetString();
        if (id is null || image.GetProperty("Os").GetString() != "linux" ||
            NormalizeArchitecture(image.GetProperty("Architecture").GetString()) != retained.Architecture)
            throw InstallerException.Refused("The replacement daemon's CameraAgent image differs from the sealed image platform.");
        if (id == retained.ImageId) return retained;

        var sameRepositoryDigest = reference == retained.ImmutableReference && reference.Contains('@', StringComparison.Ordinal) &&
            image.TryGetProperty("RepoDigests", out var digests) && digests.ValueKind == JsonValueKind.Array &&
            digests.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == reference);
        var labels = image.GetProperty("Config").TryGetProperty("Labels", out var source) ? source : default;
        if (!sameRepositoryDigest || CameraAgentImageLabels.Identity(retained.Source, retained.ImmutableReference, id,
            retained.Architecture, retained.ArchiveSha256, labels) != (retained with { ImageId = id }))
            throw InstallerException.Refused("The replacement daemon's CameraAgent image differs from the sealed image identity.");
        return retained with { ImageId = id };
    }

    /// <summary>
    /// Reads the value of <paramref name="name"/> on the image identified by <paramref name="reference"/>.
    /// Returns <see langword="null"/> if the label is absent. An image Docker cannot inspect is a failure.
    /// </summary>
    public async Task<string?> ReadImageLabelAsync(string reference, string name, CancellationToken cancellationToken)
    {
        var inspected = await TryInspectImageAsync(reference, cancellationToken).ConfigureAwait(false)
            ?? throw new InstallerException($"Docker could not inspect the CameraAgent image '{reference}'.");
        using var document = JsonDocument.Parse(inspected.StandardOutput);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() == 1 &&
               document.RootElement[0].TryGetProperty("Config", out var config) &&
               config.ValueKind == JsonValueKind.Object && config.TryGetProperty("Labels", out var labels)
            ? CameraAgentImageLabels.Label(labels, name)
            : null;
    }

    private async Task<ProcessResult?> TryInspectImageAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await RunDockerRawAsync(["image", "inspect", reference], cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? result : null;
    }

    // A forward-only view. Limit each request before decompression, even when a read spans the boundary.
    internal sealed class BoundedReadStream(Stream source, long limit) : Stream
    {
        public long Remaining { get; private set; } = limit;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        private int Allowed(int count)
        {
            if (Remaining <= 0) throw new EndOfStreamException();
            return (int)Math.Min(count, Remaining);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            var read = source.Read(buffer[..Allowed(buffer.Length)]);
            Remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            var read = await source.ReadAsync(buffer[..Allowed(buffer.Length)], cancellationToken).ConfigureAwait(false);
            Remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal long DirectArchiveProbeLimit { get; init; } = 2L * 1024 * 1024 * 1024;

    // A docker save archive can name the exact requested config by its SHA-256. Only that
    // content can justify an early refusal. Other formats and manifest IDs still require Docker inspection.
    internal async Task CheckDirectArchiveConfigAsync(Stream archive, string hex, CancellationToken cancellationToken)
    {
        archive.Position = 0;
        try
        {
            var magic = new byte[2];
            await archive.ReadExactlyAsync(magic, cancellationToken).ConfigureAwait(false);
            archive.Position = 0;
            await using var gzip = magic is [0x1f, 0x8b]
                ? new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true)
                : null;
            // TarReader consumes padding and extended headers before returning an entry. Bound the actual
            // gzip output, including skipped data, and leave plain tar seekable.
            await using var bounded = gzip is null ? null : new BoundedReadStream(gzip, DirectArchiveProbeLimit);
            await using var reader = new TarReader((Stream?)bounded ?? archive, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
            {
                // Avoid expanding a large layer when even its payload cannot fit in the remaining allowance.
                if (bounded is not null && entry.Length > bounded.Remaining) return;
                if ((entry.Name != $"blobs/sha256/{hex}" && entry.Name != $"{hex}.json") ||
                    entry.Length > 4 * 1024 * 1024 || entry.DataStream is not { } data) continue;
                var bytes = new byte[entry.Length];
                await data.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != hex) return;
                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("architecture", out _) &&
                    root.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object)
                {
                    config.TryGetProperty("Labels", out var labels);
                    CameraConfiguration.RequireStackSupport(CameraAgentImageLabels.Label(labels, CameraConfiguration.StackLabel));
                }
                return;
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or EndOfStreamException or JsonException)
        {
            // Other formats and probes that reach the limit still get the ID and label checks after Docker loads them.
        }
    }

    private async Task<HashSet<string>> ReadLoadedImageIdsAsync(string output, HashSet<string>? directImports, CancellationToken cancellationToken)
    {
        var references = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.StartsWith("Loaded image: ", StringComparison.Ordinal)
                ? line["Loaded image: ".Length..]
                : line.StartsWith("Loaded image ID: ", StringComparison.Ordinal)
                    ? line["Loaded image ID: ".Length..]
                    : null)
            .Where(static reference => !string.IsNullOrWhiteSpace(reference))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (references.Length == 0)
        {
            throw new InstallerException("Docker did not report an image loaded from the archive.");
        }

        // Once Docker reports the names it loaded, remove by those names, not by an ID that may have aliases.
        if (directImports is not null)
        {
            directImports.Clear();
            foreach (var reference in references) directImports.Add(reference!);
        }
        var imageIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            var inspect = await RunDockerAsync(["image", "inspect", reference!], cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(inspect.StandardOutput);
            imageIds.Add(document.RootElement[0].GetProperty("Id").GetString()
                ?? throw new InstallerException("A loaded archive image omitted its immutable ID."));
        }
        return imageIds;
    }

    private async Task<DockerDaemonIdentity> ReadDaemonIdentityAsync(CancellationToken cancellationToken)
    {
        var daemonResult = await RunDockerAsync(["info", "--format", "{{json .}}"], cancellationToken).ConfigureAwait(false);
        using var daemonJson = JsonDocument.Parse(daemonResult.StandardOutput);
        return ParseDaemonIdentity(daemonJson.RootElement);
    }

    private static DockerDaemonIdentity ParseDaemonIdentity(JsonElement daemon)
    {
        if (daemon.GetProperty("OSType").GetString() != "linux")
        {
            throw new InstallerException("The Docker daemon must run Linux containers.");
        }

        return new DockerDaemonIdentity(
            daemon.GetProperty("ID").GetString() ?? throw new InstallerException("Docker daemon ID is missing."),
            daemon.GetProperty("Name").GetString() ?? string.Empty,
            NormalizeArchitecture(daemon.GetProperty("Architecture").GetString()),
            daemon.GetProperty("ServerVersion").GetString() ?? string.Empty);
    }

    public Task<ProcessResult> ComposeAsync(
        string composeFile,
        string environmentFile,
        string projectName,
        IReadOnlyList<string> command,
        CancellationToken cancellationToken,
        string? overrideFile = null,
        string? projectDirectory = null)
    {
        var arguments = new List<string>
        {
            "compose", "--project-name", projectName, "--env-file", environmentFile, "--file", composeFile
        };
        if (overrideFile is not null) arguments.AddRange(["--file", overrideFile]);
        if (projectDirectory is not null) arguments.AddRange(["--project-directory", projectDirectory]);
        arguments.AddRange(command);
        return RunDockerAsync(arguments, cancellationToken);
    }

    public async Task VerifyContainerOwnershipAsync(
        ComposeFiles compose,
        InstallationPaths paths,
        ImageInstallationIdentity imageIdentity,
        uint uid,
        uint gid,
        string? expectedDeepSkyRoot,
        CancellationToken cancellationToken)
    {
        var result = await RunDockerAsync(["container", "inspect", compose.ContainerName], cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var container = document.RootElement[0];
        ScriptDeployment.Verify(container, paths, compose.ScriptCompanionSha256, uid, gid, expectedDeepSkyRoot);
        var config = container.GetProperty("Config");
        var host = container.GetProperty("HostConfig");
        var mounts = container.GetProperty("Mounts").EnumerateArray().ToArray();
        var labels = config.GetProperty("Labels");
        var expectedInstance = paths.InstanceRoot.Split(Path.DirectorySeparatorChar).Last();
        var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["image"] = container.GetProperty("Image").GetString() == imageIdentity.ImageId,
            ["user"] = config.GetProperty("User").GetString() == $"{uid}:{gid}",
            ["project"] = labels.GetProperty("com.docker.compose.project").GetString() == compose.ProjectName,
            ["ownership"] = labels.TryGetProperty("io.hvo.skymonitor.instance-id", out var instanceLabel) &&
                            instanceLabel.GetString() == expectedInstance,
            ["read-only-root"] = host.GetProperty("ReadonlyRootfs").GetBoolean(),
            ["unprivileged"] = !host.GetProperty("Privileged").GetBoolean(),
            ["configuration-mount"] = mounts.Any(mount => MountMatches(
                mount, Path.Combine(paths.ConfigRoot, "camera-module.json"), "/app/cameraagent.deploy.json", writable: false)),
            ["catalog-mount"] = mounts.Any(mount => MountMatches(mount, paths.CatalogRoot, "/app/catalog", writable: false)),
            ["identity-mount"] = mounts.Any(mount => MountMatches(
                mount, Path.Combine(paths.StateRoot, "identity"), "/app/App_Data", writable: true))
        };
        if (compose.ReplayRunnerContainerName is not null)
        {
            checks["replay-socket-mount"] = mounts.Any(mount => MountMatches(
                mount, Path.Combine(paths.StateRoot, "replay-runner"), "/run/hvo-replay", writable: true));
        }
        var failed = checks.Where(static check => !check.Value).Select(static check => check.Key).ToArray();
        if (failed.Length > 0)
            throw new InstallerException(
                $"The selected CameraAgent container does not match the installation manifest: {string.Join(", ", failed)}.");
    }

    public async Task VerifyContainerAsync(
        ComposeFiles compose,
        InstallationPaths paths,
        ImageInstallationIdentity imageIdentity,
        uint uid,
        uint gid,
        string? expectedDeepSkyRoot,
        CancellationToken cancellationToken)
    {
        var expectedCatalog = paths.CatalogRoot;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
        while (true)
        {
            var result = await RunDockerAsync(
                ["container", "inspect", compose.ContainerName], cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(result.StandardOutput);
            var container = document.RootElement[0];
            ScriptDeployment.Verify(container, paths, compose.ScriptCompanionSha256, uid, gid, expectedDeepSkyRoot);
            var state = container.GetProperty("State");
            var config = container.GetProperty("Config");
            var host = container.GetProperty("HostConfig");
            var mounts = container.GetProperty("Mounts").EnumerateArray().ToArray();
            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["running"] = state.GetProperty("Running").GetBoolean(),
                ["healthy"] = state.GetProperty("Health").GetProperty("Status").GetString() == "healthy",
                ["image"] = container.GetProperty("Image").GetString() == imageIdentity.ImageId,
                ["user"] = config.GetProperty("User").GetString() == $"{uid}:{gid}",
                ["project"] = config.GetProperty("Labels").GetProperty("com.docker.compose.project").GetString() == compose.ProjectName,
                ["ownership"] = config.GetProperty("Labels").TryGetProperty("io.hvo.skymonitor.instance-id", out var instanceLabel) &&
                                instanceLabel.GetString() == paths.InstanceRoot.Split(Path.DirectorySeparatorChar).Last(),
                ["read-only-root"] = host.GetProperty("ReadonlyRootfs").GetBoolean(),
                ["unprivileged"] = !host.GetProperty("Privileged").GetBoolean(),
                ["configuration-mount"] = mounts.Any(mount => MountMatches(
                    mount, Path.Combine(paths.ConfigRoot, "camera-module.json"), "/app/cameraagent.deploy.json", writable: false)),
                ["catalog-mount"] = mounts.Any(mount => MountMatches(mount, expectedCatalog, "/app/catalog", writable: false)),
                ["identity-mount"] = mounts.Any(mount => MountMatches(
                    mount, Path.Combine(paths.StateRoot, "identity"), "/app/App_Data", writable: true))
            };
            if (expectedDeepSkyRoot is not null)
                checks["deep-sky-catalog-mount"] = mounts.Any(mount => MountMatches(mount, expectedDeepSkyRoot, "/app/deep-sky-catalog", writable: false));
            if (compose.ReplayRunnerContainerName is not null)
            {
                checks["replay-socket-mount"] = mounts.Any(mount => MountMatches(
                    mount, Path.Combine(paths.StateRoot, "replay-runner"), "/run/hvo-replay", writable: true));
            }
            var failed = checks.Where(static check => !check.Value).Select(static check => check.Key).ToArray();
            if (failed.Length == 0)
            {
                if (compose.ReplayRunnerContainerName is not null)
                {
                    await VerifyReplayRunnerAsync(
                        compose,
                        paths,
                        imageIdentity,
                        uid,
                        gid,
                        requireReadiness: true,
                        cancellationToken).ConfigureAwait(false);
                }
                return;
            }
            if (failed is ["healthy"] && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                continue;
            }
            throw new InstallerException(
                $"The running CameraAgent container does not match the installation manifest: {string.Join(", ", failed)}.");
        }
    }

    internal async Task VerifyReplayRunnerAsync(
        ComposeFiles compose,
        InstallationPaths paths,
        ImageInstallationIdentity imageIdentity,
        uint uid,
        uint gid,
        bool requireReadiness,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
        while (true)
        {
            var result = await RunDockerAsync(
                ["container", "inspect", compose.ReplayRunnerContainerName!],
                cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(result.StandardOutput);
            var container = document.RootElement[0];
            var state = container.GetProperty("State");
            var config = container.GetProperty("Config");
            var host = container.GetProperty("HostConfig");
            var mounts = container.GetProperty("Mounts").EnumerateArray().ToArray();
            var restrictedMounts = mounts.Where(static mount => !IsReplayRunnerTmpfs(mount)).ToArray();
            var expectedInstance = paths.InstanceRoot.Split(Path.DirectorySeparatorChar).Last();
            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["runner-running"] = !requireReadiness || state.GetProperty("Running").GetBoolean(),
                ["runner-healthy"] = !requireReadiness || state.TryGetProperty("Health", out var health) &&
                                     health.GetProperty("Status").GetString() == "healthy",
                ["runner-image"] = container.GetProperty("Image").GetString() == imageIdentity.ImageId,
                ["runner-user"] = config.GetProperty("User").GetString() == $"{uid}:{gid}",
                ["runner-entrypoint"] = config.GetProperty("Entrypoint").EnumerateArray().Select(static item => item.GetString())
                    .SequenceEqual(["/app/replay-runner/HVO.SkyMonitor.CameraAgent.ReplayRunner"], StringComparer.Ordinal),
                ["runner-project"] = config.GetProperty("Labels").GetProperty("com.docker.compose.project").GetString() == compose.ProjectName,
                ["runner-ownership"] = config.GetProperty("Labels").TryGetProperty(
                    "io.hvo.skymonitor.instance-id",
                    out var instanceLabel) && instanceLabel.GetString() == expectedInstance,
                ["runner-read-only-root"] = host.GetProperty("ReadonlyRootfs").GetBoolean(),
                ["runner-unprivileged"] = !host.GetProperty("Privileged").GetBoolean(),
                ["runner-capabilities-dropped"] = host.GetProperty("CapDrop").EnumerateArray()
                    .Any(static item => item.GetString() == "ALL"),
                ["runner-no-new-privileges"] = host.GetProperty("SecurityOpt").EnumerateArray()
                    .Any(static item => item.GetString() == "no-new-privileges:true"),
                ["runner-network-disabled"] = host.GetProperty("NetworkMode").GetString() == "none",
                ["runner-tmpfs"] = ReplayRunnerTmpfsMatches(host),
                ["runner-auth-key-only"] = restrictedMounts.Length == 2 && restrictedMounts.Any(mount => MountMatches(
                    mount,
                    Path.Combine(paths.ConfigRoot, "secrets", "replay-runner-auth-key"),
                    "/run/hvo-secrets/replay-runner-auth-key",
                    writable: false)),
                ["runner-socket-mount"] = restrictedMounts.Any(mount => MountMatches(
                    mount,
                    Path.Combine(paths.StateRoot, "replay-runner"),
                    "/run/hvo-replay",
                    writable: true))
            };
            var failed = checks.Where(static check => !check.Value).Select(static check => check.Key).ToArray();
            if (failed.Length == 0)
            {
                return;
            }
            if (failed.All(static check => check is "runner-running" or "runner-healthy") &&
                DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                continue;
            }
            throw new InstallerException(
                $"The local replay runner does not match the installation manifest: {string.Join(", ", failed)}.");
        }
    }

    public async Task<ContainerRuntimeIdentity> InspectContainerAsync(
        string containerName,
        CancellationToken cancellationToken)
    {
        var result = await RunDockerRawAsync(["container", "inspect", containerName], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var diagnostic = result.StandardError.Trim();
            if (diagnostic.Equals($"Error response from daemon: No such container: {containerName}", StringComparison.OrdinalIgnoreCase) ||
                diagnostic.Equals($"Error response from daemon: No such object: {containerName}", StringComparison.OrdinalIgnoreCase))
            {
                return new ContainerRuntimeIdentity(false, false, false, null);
            }
            throw new InstallerException($"Docker could not authenticate container '{containerName}': {Redaction.SafeDiagnostic(result.StandardError)}");
        }
        using var document = JsonDocument.Parse(result.StandardOutput);
        var container = document.RootElement[0];
        var state = container.GetProperty("State");
        var healthy = state.TryGetProperty("Health", out var health) &&
                      health.GetProperty("Status").GetString() == "healthy";
        return new ContainerRuntimeIdentity(
            true,
            state.GetProperty("Running").GetBoolean(),
            healthy,
            container.GetProperty("Image").GetString())
        {
            ContainerId = container.TryGetProperty("Id", out var id) ? id.GetString() : null,
            ProcessId = state.TryGetProperty("Pid", out var pid) && pid.TryGetInt32(out var processId) ? processId : null,
            Limits = container.TryGetProperty("HostConfig", out var host) ? ReadLimits(host) : null,
            LivenessStatus = state.TryGetProperty("Health", out var observedHealth)
                ? observedHealth.GetProperty("Status").GetString() : null
        };
    }

    internal async Task RetireContainerAsync(string id, int processId, CancellationToken cancellationToken)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) || processId <= 0)
            throw new InstallerException("The verified container has no usable process identity.");
        var observed = await InspectContainerAsync(id, cancellationToken).ConfigureAwait(false);
        if (observed.Running)
        {
            if (observed.ProcessId != processId || !Directory.Exists($"/proc/{processId}"))
                throw InstallerException.Refused("The verified container process changed or is not visible on this host.");
            await RunDockerAsync(["container", "stop", "--timeout", "30", id], cancellationToken).ConfigureAwait(false);
            observed = await InspectContainerAsync(id, cancellationToken).ConfigureAwait(false);
        }
        if (Directory.Exists($"/proc/{processId}") || observed.Exists && (observed.Running || observed.ProcessId != 0))
            throw InstallerException.Refused("The verified container process has not exited.");
        if (observed.Exists)
            await RunDockerAsync(["container", "rm", id], cancellationToken).ConfigureAwait(false);
        if ((await InspectContainerAsync(id, cancellationToken).ConfigureAwait(false)).Exists)
            throw InstallerException.Refused("Docker did not prove removal of the verified container.");
    }

    /// <summary>Probe the fixed container-local liveness endpoint; cached Docker health never proves current unreachability.</summary>
    internal async Task<bool> IsContainerAliveNowAsync(string containerName, CancellationToken cancellationToken)
    {
        var probe = await ProbeContainerHttpAsync(containerName, "/alive", cancellationToken).ConfigureAwait(false);
        var status = probe.StandardOutput.Trim();
        // Any HTTP reply proves reachability, including authentication/readiness refusals. Only curl's explicit
        // connection failure or bounded no-response timeout can authorize the offline recovery exception.
        if (int.TryParse(status, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var response) && response is >= 100 and <= 599) return true;
        if (status == "000" && probe.ExitCode is 7 or 28) return false;
        throw new InstallerException("The current CameraAgent liveness probe could not establish reachability; retain pending control evidence.");
    }

    internal async Task<int?> ReadApplicationHealthAsync(string? containerId, CancellationToken cancellationToken)
    {
        // Pin the observation to the inspected container, even if Compose reuses its name during a concurrent restart.
        if (containerId is not { Length: 64 } || !containerId.All(char.IsAsciiHexDigit)) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var probe = await ProbeContainerHttpAsync(containerId, "/health", deadline.Token).ConfigureAwait(false);
            return probe.ExitCode == 0 &&
                   int.TryParse(probe.StandardOutput.Trim(), System.Globalization.NumberStyles.None,
                       System.Globalization.CultureInfo.InvariantCulture, out var status) && status is >= 100 and <= 599
                ? status : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is InstallerException or IOException)
        {
            return null;
        }
    }

    internal async Task<bool> HasApplicationDiskPressureAsync(ContainerRuntimeIdentity container, CancellationToken cancellationToken)
    {
        if (!container.Running || container.ContainerId is not { Length: 64 } id || !id.All(char.IsAsciiHexDigit)) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            // Read the report from the same container that was inspected, even if another process reuses its name.
            var probe = await ProbeContainerHttpAsync(id, "/health", deadline.Token, includeBody: true).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            const string unavailable = "\n503";
            if (probe.ExitCode != 0 || !probe.StandardOutput.EndsWith(unavailable, StringComparison.Ordinal)) return false;
            using var report = JsonDocument.Parse(probe.StandardOutput[..^unavailable.Length]);
            return CameraAgentHealthReport.UnhealthyChecks(report.RootElement)
                .Contains(CameraAgentHealthReport.DiskPressureCheck, StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is InstallerException or IOException or JsonException)
        {
            return false;
        }
    }

    private static readonly string[] ReadHealthBody = ["--max-filesize", "1048576"];
    private static readonly string[] DiscardHealthBody = ["--output", "/dev/null"];

    private Task<ProcessResult> ProbeContainerHttpAsync(
        string container, string path, CancellationToken cancellationToken, bool includeBody = false)
        => RunDockerRawAsync(["exec", container, "curl", "--noproxy", "*", "--silent", "--show-error",
            "--max-time", "5", .. includeBody ? ReadHealthBody : DiscardHealthBody,
            "--write-out", includeBody ? "\\n%{http_code}" : "%{http_code}", $"http://127.0.0.1:8080{path}"],
            cancellationToken);

    public async Task EnsureNoInstanceReferencesAsync(
        Guid instanceId,
        string instanceRoot,
        CancellationToken cancellationToken,
        IReadOnlyList<DestructiveTreeNode>? tree = null)
    {
        var listed = await RunDockerAsync(["container", "ls", "--all", "--quiet"], cancellationToken).ConfigureAwait(false);
        foreach (var id in listed.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var inspected = await RunDockerAsync(["container", "inspect", id], cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(inspected.StandardOutput);
            var container = document.RootElement[0];
            var labels = container.GetProperty("Config").GetProperty("Labels");
            var ownsInstance = labels.ValueKind == JsonValueKind.Object &&
                               labels.TryGetProperty("io.hvo.skymonitor.instance-id", out var label) &&
                               label.GetString() == instanceId.ToString("D");
            var usesRoot = container.GetProperty("Mounts").EnumerateArray().Any(mount =>
            {
                var source = mount.GetProperty("Source").GetString();
                return source == instanceRoot ||
                       source?.StartsWith(instanceRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true ||
                       source is not null && (instanceRoot.StartsWith(source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                                              ReferencesTreeNode(source, tree));
            });
            if (ownsInstance || usesRoot)
            {
                throw new InstallerException("Purge refused because a local container still references the instance.");
            }
        }
    }

    public async Task EnsureNoPathReferencesAsync(
        string path,
        CancellationToken cancellationToken,
        IReadOnlyList<DestructiveTreeNode>? tree = null)
    {
        var pathIdentities = ExistingAncestorIdentities(path);
        var listed = await RunDockerAsync(["container", "ls", "--all", "--quiet"], cancellationToken).ConfigureAwait(false);
        foreach (var id in listed.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var inspected = await RunDockerAsync(["container", "inspect", id], cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(inspected.StandardOutput);
            if (document.RootElement[0].GetProperty("Mounts").EnumerateArray().Any(mount =>
                {
                    var source = mount.GetProperty("Source").GetString();
                    return source == path || source?.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true ||
                           source is not null && (path.StartsWith(source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                                                  ReferencesSameNode(source, pathIdentities) || ReferencesTreeNode(source, tree));
                }))
            {
                throw new InstallerException("Catalog garbage collection refused a path referenced by a local container.");
            }
        }
    }

    private static List<UnixNodeIdentity> ExistingAncestorIdentities(string path)
    {
        var identities = new List<UnixNodeIdentity>();
        for (var current = path; current is not null && current != Path.GetPathRoot(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) || File.Exists(current)) identities.Add(NativeLinux.GetNodeIdentity(current));
        }
        return identities;
    }

    private static bool ReferencesSameNode(string source, IReadOnlyList<UnixNodeIdentity> pathIdentities)
    {
        if (!Directory.Exists(source) && !File.Exists(source)) return false;
        var sourceIdentity = NativeLinux.GetTargetNodeIdentity(source);
        return pathIdentities.Any(identity => identity.DeviceMajor == sourceIdentity.DeviceMajor &&
                                              identity.DeviceMinor == sourceIdentity.DeviceMinor &&
                                              identity.Inode == sourceIdentity.Inode);
    }

    private static bool ReferencesTreeNode(string source, IReadOnlyList<DestructiveTreeNode>? tree)
    {
        if (tree is null || (!Directory.Exists(source) && !File.Exists(source))) return false;
        var sourceIdentity = NativeLinux.GetTargetNodeIdentity(source);
        return tree.Any(node => node.DeviceMajor == sourceIdentity.DeviceMajor && node.DeviceMinor == sourceIdentity.DeviceMinor &&
                                node.Inode == sourceIdentity.Inode);
    }

    public async Task<string> ReadContainerLogsAsync(string containerName, CancellationToken cancellationToken)
    {
        var result = await RunDockerRawAsync(
            ["container", "logs", "--tail", "200", containerName], cancellationToken).ConfigureAwait(false);
        return Redaction.SafeDiagnostics(string.Concat(result.StandardOutput, "\n", result.StandardError));
    }

    private static bool MountMatches(JsonElement mount, string source, string destination, bool writable)
        => mount.GetProperty("Source").GetString() == source &&
           mount.GetProperty("Destination").GetString() == destination &&
           mount.GetProperty("RW").GetBoolean() == writable;

    private static bool IsReplayRunnerTmpfs(JsonElement mount) =>
        mount.TryGetProperty("Type", out var type) && type.GetString() == "tmpfs" &&
        mount.TryGetProperty("Destination", out var destination) && destination.GetString() == "/tmp";

    private static bool ReplayRunnerTmpfsMatches(JsonElement host)
    {
        if (!host.TryGetProperty("Tmpfs", out var tmpfs) || tmpfs.ValueKind != JsonValueKind.Object ||
            tmpfs.EnumerateObject().Count() != 1 || !tmpfs.TryGetProperty("/tmp", out var value))
        {
            return false;
        }

        var options = (value.GetString() ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return options.Length == 6 &&
               options.Count(static option => option.Equals("rw", StringComparison.OrdinalIgnoreCase)) == 1 &&
               options.Count(static option => option.Equals("nosuid", StringComparison.OrdinalIgnoreCase)) == 1 &&
               options.Count(static option => option.Equals("nodev", StringComparison.OrdinalIgnoreCase)) == 1 &&
               options.Count(static option => option.Equals("noexec", StringComparison.OrdinalIgnoreCase)) == 1 &&
               options.Count(static option => option.Equals("mode=1777", StringComparison.OrdinalIgnoreCase)) == 1 &&
               options.Count(static option => option.Equals("size=64m", StringComparison.OrdinalIgnoreCase) ||
                                              option.Equals("size=65536k", StringComparison.OrdinalIgnoreCase) ||
                                              option.Equals("size=67108864", StringComparison.OrdinalIgnoreCase)) == 1;
    }


    private async Task<ProcessResult> RunDockerAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await RunDockerRawAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InstallerException($"Docker command failed ({string.Join(' ', arguments.Take(2))}): {Redaction.SafeDiagnostic(result.StandardError)}");
        }
        return result;
    }

    private async Task<ProcessResult> RunDockerRawAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        if (endpoint is null)
        {
            var context = await processRunner.RunAsync(
                "docker", ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], cancellationToken).ConfigureAwait(false);
            if (context.ExitCode != 0)
                throw new InstallerException($"Docker endpoint discovery failed: {Redaction.SafeDiagnostic(context.StandardError)}");
            endpoint = context.StandardOutput.Trim();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) || endpointUri.Scheme != "unix")
                throw new InstallerException("Local lifecycle operations require an authenticated Unix-socket Docker endpoint.");
        }
        var pinnedArguments = new List<string>(arguments.Count + 2) { "--host", endpoint };
        pinnedArguments.AddRange(arguments);
        return await processRunner.RunAsync("docker", pinnedArguments, cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeArchitecture(string? value) => value switch
    {
        "amd64" or "x86_64" => "amd64",
        "arm64" or "aarch64" => "arm64",
        _ => throw new InstallerException($"Unsupported Docker architecture '{value}'.")
    };
}

/// <summary>One image of Docker's image listing, as <see cref="DockerClient.ParseImageListing"/> reads it.</summary>
internal sealed record ListedImage(string Id, string Repository, string Tag, string Digest)
{
    /// <summary>
    /// Whether Docker holds this image under <paramref name="name"/>, as an import records names: a bare <c>sha256</c>
    /// digest is its ID or its repository digest, <c>repository@digest</c> its repository and digest, and
    /// <c>repository:tag</c> (or a bare repository, which is <c>:latest</c>) its repository and tag. Docker Hub's familiar
    /// and fully qualified repository names are equivalent; when both tag and digest are given, the digest selects it.
    /// </summary>
    public bool Shows(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.StartsWith("sha256:", StringComparison.Ordinal))
            return string.Equals(Id, name, StringComparison.Ordinal) || string.Equals(Digest, name, StringComparison.Ordinal);
        var at = name.LastIndexOf('@');
        var named = at > 0 ? name[..at] : name;
        var colon = named.LastIndexOf(':');
        var hasTag = colon > named.LastIndexOf('/');
        var repository = hasTag ? named[..colon] : named;
        if (!string.Equals(NormalizeRepository(Repository), NormalizeRepository(repository), StringComparison.Ordinal))
            return false;
        return at > 0
            ? string.Equals(Digest, name[(at + 1)..], StringComparison.Ordinal)
            : string.Equals(Tag, hasTag ? named[(colon + 1)..] : "latest", StringComparison.Ordinal);
    }

    // Docker reference splitDockerDomain rules: default only unqualified names to Hub, and only single-component
    // Hub paths to library/. Other registries, ports and nested namespaces must retain their identity.
    private static string NormalizeRepository(string repository)
    {
        var slash = repository.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0) return "docker.io/library/" + repository;
        var domain = repository[..slash];
        var path = repository[(slash + 1)..];
        if (domain == "index.docker.io")
            domain = "docker.io";
        else if (domain != "localhost" && !domain.Contains('.', StringComparison.Ordinal) && !domain.Contains(':', StringComparison.Ordinal) &&
                 !domain.Any(char.IsUpper))
        {
            domain = "docker.io";
            path = repository;
        }
        if (domain == "docker.io" && !path.Contains('/', StringComparison.Ordinal)) path = "library/" + path;
        return domain + "/" + path;
    }
}
