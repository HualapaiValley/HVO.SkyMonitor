using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed record SiloArtifactInput(Guid ArtifactId, string Role, string MediaType, string Sha256,
    ReadOnlyMemory<byte> Payload, byte[] Evidence, string? ContentIdentitySha256, string OutputIdentitySha256,
    string? Producer = null, string? RecipeIdentitySha256 = null, string? Variant = null,
    IReadOnlyList<Guid>? SourceArtifactIds = null);

/// <summary>The logical member boundary used by CameraAgent writers and readers.</summary>
internal sealed class SiloArtifactStorage(SiloInstalledStorage storage, TimeProvider clock)
{
    public const string RawEvidenceRevision = "raw-evidence-1";
    public const string ProductEvidenceRevision = "product-evidence-1";

    internal bool BindingVerified => storage.BindingVerified;

    internal static string RawReference(Guid id, string extension) => $"silo/raw/{id:N}{extension}";

    public ValueTask PublishProcessingAsync(string groupId, ReconstructionDescriptor raw, IReadOnlyList<SiloArtifactInput> outputs,
        CancellationToken cancellationToken, SiloManifestDependency[]? sourceBindings = null, bool verifySettledReuse = false)
        => outputs.Count == 0 ? ValueTask.CompletedTask : WithPublicationConnectionsAsync(
            () => PublishProcessingCoreAsync(groupId, raw, outputs, sourceBindings, verifySettledReuse, cancellationToken), cancellationToken);

    private async ValueTask PublishProcessingCoreAsync(string groupId, ReconstructionDescriptor raw,
        IReadOnlyList<SiloArtifactInput> outputs, SiloManifestDependency[]? sourceBindings, bool verifySettledReuse,
        CancellationToken cancellationToken)
    {
        var members = new List<SiloDraftMember>(outputs.Count * 2);
        var content = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var output in outputs)
        {
            var id = output.ArtifactId.ToString("D");
            var sha = SiloCenteredViews.LowerHex(output.Sha256);
            var evidenceSha = SiloHash.Sha256(output.Evidence);
            var payloadToken = SiloFilePayloadSpool.TokenOf(sha);
            var evidenceToken = SiloFilePayloadSpool.TokenOf(evidenceSha);
            members.Add(new(id, output.OutputIdentitySha256, output.Role, RetentionClass(output.MediaType), output.MediaType,
                output.Payload.Length, sha, true, payloadToken, LowerHex(output.ContentIdentitySha256), LowerHex(output.OutputIdentitySha256),
                output.Producer, LowerHex(output.RecipeIdentitySha256), output.Variant));
            members.Add(new(id, ProductEvidenceRevision, "product-evidence", SiloRetentionClass.Metadata, "application/json",
                output.Evidence.LongLength, evidenceSha, true, evidenceToken));
            content.TryAdd(payloadToken, output.Payload);
            content.TryAdd(evidenceToken, output.Evidence);
        }

        var rawId = raw.Artifact.ArtifactId.ToString("D");
        var outputIds = outputs.Select(static output => output.ArtifactId.ToString("D")).ToHashSet(StringComparer.Ordinal);
        var mappings = outputs.Select(output => new SiloMemberComputeInputs(output.ArtifactId.ToString("D"), output.OutputIdentitySha256,
            (output.SourceArtifactIds ?? []).Select(static id => id.ToString("D"))
                .Concat(raw.Artifact.Role == FrameArtifactRole.Raw ? [rawId] : []).Distinct(StringComparer.Ordinal).ToArray())).ToArray();
        var sources = mappings.SelectMany(static mapping => mapping.SourceArtifactIds)
            .Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var existing = await storage.State.ReadGroupAsync(groupId, "1", cancellationToken).ConfigureAwait(false);
        var dependencies = existing?.Draft.Dependencies ?? await BindComputeSourcesAsync().ConfigureAwait(false);
        var draft = new SiloGroupDraft("processing-products", groupId, "1", raw.Timing.DurableIngressUtc.ToUniversalTime(),
            raw.Timing.ExposureStartedUtc.ToUniversalTime(), raw.Timing.ExposureEndedUtc.ToUniversalTime(), members, dependencies,
            new([], RetentionCaptureId: raw.Capture.CaptureId.ToString("N"), ComputeInputs: mappings), CameraId: raw.Capture.RigId);
        await PublishCoreAsync(draft, (member, token) => OpenMemoryAsync(content[member.SourceToken], token), cancellationToken,
            verifySettledReuse).ConfigureAwait(false);

        async ValueTask<IReadOnlyList<SiloManifestDependency>> BindComputeSourcesAsync()
        {
            var external = sources.Where(id => !outputIds.Contains(id) && (raw.Artifact.Role != FrameArtifactRole.Raw || id != rawId))
                .ToHashSet(StringComparer.Ordinal);
            var bound = new List<SiloManifestDependency>();
            foreach (var binding in sourceBindings ?? [])
            {
                if (external.Remove(binding.ArtifactId)) bound.Add(binding);
            }
            bound.AddRange(await storage.Index.ReadComputeBindingsAsync([.. external], cancellationToken).ConfigureAwait(false));
            if (raw.Artifact.Role == FrameArtifactRole.Raw)
                bound.Add(new(rawId, CaptureContractJson.ComputeDescriptorSha256(raw),
                    SiloCenteredViews.LowerHex(raw.Artifact.ChecksumSha256), SiloDependencyKind.Compute, true));
            foreach (var member in members.Where(member => member.ArtifactRevision != ProductEvidenceRevision && sources.Contains(member.ArtifactId)))
                bound.Add(new(member.ArtifactId, member.ArtifactRevision, member.Sha256, SiloDependencyKind.Compute, true));
            return bound;
        }
    }

    internal async ValueTask ResumeProcessingAsync(string groupId, CancellationToken cancellationToken)
    {
        if (await storage.State.ReadGroupAsync(groupId, "1", cancellationToken).ConfigureAwait(false) is { } group)
        {
            await PublishAsync(group.Draft, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask PublishAsync(SiloGroupDraft draft, Func<SiloDraftMember, CancellationToken, ValueTask<Stream>>? open,
        CancellationToken cancellationToken) =>
        WithPublicationConnectionsAsync(() => PublishCoreAsync(draft, open, cancellationToken), cancellationToken);

    private ValueTask WithPublicationConnectionsAsync(Func<ValueTask> publish, CancellationToken cancellationToken)
    {
        if (!storage.BindingVerified)
            throw new SiloStoreUnavailableException(storage.Binding.StoreId, "verify writer binding", writeMayHaveLanded: false);
        return storage.State.WithPublicationConnectionAsync(
            () => storage.Index.WithPublicationConnectionAsync(publish, cancellationToken), cancellationToken);
    }

    private async ValueTask PublishCoreAsync(SiloGroupDraft draft, Func<SiloDraftMember, CancellationToken, ValueTask<Stream>>? open,
        CancellationToken cancellationToken, bool verifySettledReuse = false)
    {
        await storage.Publisher.StageAsync(draft, open, cancellationToken).ConfigureAwait(false);
        var outcome = await storage.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, cancellationToken).ConfigureAwait(false);
        if (outcome.BlockedCode is { } conflict && conflict is not ("silo.store-unavailable" or "silo-retention-delete-unsettled"))
            throw new SiloConflictException(conflict, "The staged Silo artifact publication was refused.");
        if (outcome.State != SiloStagedState.Visible || outcome.CatalogState != "visible")
            throw new SiloStoreUnavailableException(storage.Binding.StoreId, "settle artifact publication", writeMayHaveLanded: true);

        // The first P4 already verifies the exact stored bytes. Reusing a visible group skips that work.
        if (verifySettledReuse && outcome.ReusedVisiblePublication)
        {
            foreach (var member in draft.Members)
                await RequireFreshMemberAsync(member, cancellationToken).ConfigureAwait(false);
        }
    }

    public static ValueTask<Stream> OpenMemoryAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult<Stream>(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false));
    }

    public static SiloDraftMember Member(Guid id, string revision, string role, SiloRetentionClass retentionClass, string media,
        long length, string sha256)
    {
        var sha = SiloCenteredViews.LowerHex(sha256);
        return new(id.ToString("D"), revision, role, retentionClass, media, length, sha, true, SiloFilePayloadSpool.TokenOf(sha));
    }

    internal ValueTask<bool> IsArtifactRetainedAsync(Guid artifactId, CancellationToken cancellationToken) =>
        storage.BindingVerified
            ? storage.Index.IsArtifactRetainedAsync(artifactId.ToString("D"), cancellationToken)
            : ValueTask.FromResult(true);

    internal ValueTask<SiloAvailabilityState?> ReadRetainedEvidenceFailureAsync(
        IReadOnlyList<Guid> artifacts, CancellationToken cancellationToken)
        => storage.BindingVerified
            ? storage.Index.ReadRetainedEvidenceFailureAsync(System.Text.Json.JsonSerializer.Serialize(artifacts), cancellationToken)
            : ValueTask.FromResult<SiloAvailabilityState?>(null);

    internal ValueTask<IReadOnlySet<Guid>> ReadPolicyExpiredArtifactsAsync(
        IReadOnlyList<Guid> artifacts, CancellationToken cancellationToken)
        => storage.BindingVerified
            ? storage.Index.ReadPolicyExpiredArtifactsAsync(artifacts, cancellationToken)
            : ValueTask.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    // Publication visibility is independent of local copies. The byte reader can restore cold members.
    internal async ValueTask<(IReadOnlySet<Guid> VisibleRaw, IReadOnlySet<Guid> Expired)?> ReadGalleryAvailabilityAsync(
        IReadOnlyList<Guid> rawIds, IReadOnlyList<Guid> expiryCandidates, CancellationToken cancellationToken)
        => storage.BindingVerified
            ? await storage.Index.ReadGalleryAvailabilityAsync(rawIds, expiryCandidates, cancellationToken).ConfigureAwait(false)
            : null;

    internal async ValueTask<bool> VerifyRetainedLocalPayloadAsync(Guid artifactId, string sha256, CancellationToken cancellationToken)
    {
        if (!storage.BindingVerified) return false;
        var expected = SiloCenteredViews.LowerHex(sha256);
        var physical = await storage.Index.FindRetainedLocalPayloadAsync(artifactId.ToString("D"), expected, cancellationToken)
            .ConfigureAwait(false);
        return physical is { } found && storage.Retention.ReadUnsettledTarget() != found.Locator &&
            (await SiloVerifier.ProbeAsync(storage.Catalog.Stores, found.Locator, found.Length, expected, clock, false, cancellationToken)
                .ConfigureAwait(false)).Status == SiloProbeStatus.Verified;
    }

    internal async ValueTask<IReadOnlySet<string>?> ReadArchivedCaptureReferencesAsync(CancellationToken cancellationToken)
    {
        if (!storage.BindingVerified) return null;
        var authority = await storage.Index.ReadAuthorityAsync(cancellationToken).ConfigureAwait(false);
        var head = await storage.State.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        return authority.UnknownInterval || authority.PrefixEnd != head.Position || authority.PrefixEnd is null
            ? null : await storage.Index.ReadArchivedCaptureReferencesAsync(cancellationToken).ConfigureAwait(false);
    }

    // Raw payload and sidecar readability must come from one local index snapshot.
    internal ValueTask<bool> HasRawEvidenceAsync(ReconstructionDescriptor descriptor, CancellationToken cancellationToken) =>
        HasReadableLocalMembersAsync(descriptor.Artifact.ArtifactId, CaptureContractJson.ComputeDescriptorSha256(descriptor),
            RawEvidenceRevision, cancellationToken);

    internal async ValueTask<bool> HasLiveRawEvidenceAsync(ReconstructionDescriptor descriptor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var artifactId = descriptor.Artifact.ArtifactId;
        return File.Exists(StagedAdmissionPath(artifactId, ".json")) && File.Exists(StagedAdmissionPath(artifactId, ".bin")) ||
            await HasRawEvidenceAsync(descriptor, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> HasMemberAsync(Guid artifactId, string revision, CancellationToken cancellationToken) =>
        HasReadableLocalMembersAsync(artifactId, revision, null, cancellationToken);

    private ValueTask<bool> HasReadableLocalMembersAsync(Guid artifactId, string revision, string? evidenceRevision,
        CancellationToken cancellationToken) =>
        storage.BindingVerified
            ? storage.Index.HasReadableLocalMembersAsync(artifactId.ToString("D"), revision, evidenceRevision,
                storage.Retention.ReadUnsettledTarget(), cancellationToken)
            : ValueTask.FromResult(false);

    public async ValueTask<byte[]?> ReadRawAsync(ReconstructionDescriptor descriptor, CancellationToken cancellationToken) =>
        await ReadMemberAsync(descriptor.Artifact.ArtifactId, CaptureContractJson.ComputeDescriptorSha256(descriptor),
            descriptor.Layout.ByteLength, descriptor.Artifact.ChecksumSha256, cancellationToken).ConfigureAwait(false);

    internal ValueTask<CameraAgentSiloRestoreContent> OpenRawForReprocessingAsync(ReconstructionDescriptor descriptor,
        CancellationToken cancellationToken) => storage.Restore.OpenAsync(
        new(new("member", descriptor.Artifact.ArtifactId.ToString("D"), CaptureContractJson.ComputeDescriptorSha256(descriptor),
            SiloCenteredViews.LowerHex(descriptor.Artifact.ChecksumSha256), "raw", true), descriptor.Layout.ByteLength), cancellationToken);

    internal ValueTask<byte[]?> ReadLiveRawAsync(ReconstructionDescriptor descriptor,
        CancellationToken cancellationToken) =>
        ReadWithStagingAsync(token => ReadRawAsync(descriptor, token),
            descriptor.Artifact.ArtifactId, ".bin", descriptor.Layout.ByteLength, cancellationToken);

    internal ValueTask<byte[]?> ReadRawEvidenceAsync(Guid artifactId, string sha256, bool allowStaged,
        CancellationToken cancellationToken) =>
        ReadWithStagingAsync(token => ReadMetadataAsync(artifactId, RawEvidenceRevision, SiloJson.MaximumMetadataObjectBytes,
            sha256, token), artifactId, allowStaged ? ".json" : null, SiloJson.MaximumMetadataObjectBytes, cancellationToken);

    private string StagedAdmissionPath(Guid artifactId, string extension)
        => storage.PhysicalState.Resolve(RawIngress.RawIngressFileStore.AdmissionStagePath(artifactId, extension));

    private async ValueTask<byte[]?> ReadWithStagingAsync(Func<CancellationToken, ValueTask<byte[]?>> read,
        Guid artifactId, string? stageExtension, long maximumBytes, CancellationToken cancellationToken)
    {
        var published = await read(cancellationToken).ConfigureAwait(false);
        if (published is not null || stageExtension is null) return published;

        var stagingPath = StagedAdmissionPath(artifactId, stageExtension);
        try
        {
            using var directory = new ConfinedReadDirectory(Path.GetDirectoryName(stagingPath)!);
            using var stream = directory.OpenRead(Path.GetFileName(stagingPath));
            if (stream.Length < 1 || stream.Length > maximumBytes || stream.Length > Array.MaxLength)
                throw new InvalidDataException("Staged Silo admission has an invalid length.");
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }
        catch (IOException) when (!File.Exists(stagingPath))
        {
            // P4 may have committed and reclaimed the pair since the first catalog lookup.
            return await read(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<byte[]?> ReadMemberAsync(Guid artifactId, string revision, long length, string sha256,
        CancellationToken cancellationToken)
    {
        var role = await ResolveMemberAsync(artifactId, revision, length, sha256, cancellationToken).ConfigureAwait(false);
        if (role is null) return null;
        return await ReadMemberCoreAsync(role, null, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<Stream?> OpenMemberAsync(Guid artifactId, string revision, long length, string sha256,
        CancellationToken cancellationToken)
    {
        var role = await ResolveMemberAsync(artifactId, revision, length, sha256, cancellationToken).ConfigureAwait(false);
        if (role is null) return null;
        var scratch = storage.OpenReadScratch();
        try
        {
            await ReadLocalMemberAsync(role, scratch, cancellationToken).ConfigureAwait(false);
            scratch.Position = 0;
            return scratch;
        }
        catch (Exception exception) when (CanReadArchive(role, exception))
        {
            await scratch.DisposeAsync().ConfigureAwait(false);
            var content = await ReadArchiveMemberAsync(role, cancellationToken).ConfigureAwait(false);
            if (content is not null) return content;
            throw;
        }
        catch
        {
            await scratch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async ValueTask<bool> VerifyMemberAsync(Guid artifactId, string revision, long length, string sha256,
        CancellationToken cancellationToken)
    {
        var role = await ResolveMemberAsync(artifactId, revision, length, sha256, cancellationToken).ConfigureAwait(false);
        if (role is null) return false;
        await ReadMemberCoreAsync(role, Stream.Null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal async ValueTask<bool> VerifyRawPairIfPublishedAsync(ReconstructionDescriptor descriptor, byte[] evidence,
        CancellationToken cancellationToken)
    {
        var id = descriptor.Artifact.ArtifactId;
        if (!await VerifyMemberAsync(id, CaptureContractJson.ComputeDescriptorSha256(descriptor), descriptor.Layout.ByteLength,
            descriptor.Artifact.ChecksumSha256, cancellationToken).ConfigureAwait(false)) return false;
        if (!await VerifyMemberAsync(id, RawEvidenceRevision, evidence.LongLength, SiloHash.Sha256(evidence),
            cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("The committed Silo raw frame has no settled source evidence.");
        return true;
    }

    internal async ValueTask VerifyLiveRawPairAsync(ReconstructionDescriptor descriptor, byte[] evidence,
        CancellationToken cancellationToken)
    {
        if (await VerifyRawPairIfPublishedAsync(descriptor, evidence, cancellationToken).ConfigureAwait(false)) return;
        var staged = await OpenRawAdmissionStageAsync(descriptor, evidence.LongLength, cancellationToken).ConfigureAwait(false);
        if (staged is not { } streams)
        {
            if (await VerifyRawPairIfPublishedAsync(descriptor, evidence, cancellationToken).ConfigureAwait(false)) return;
            throw new FileNotFoundException("The Silo raw admission has no retained source evidence.");
        }

        await using var payload = streams.Payload.ConfigureAwait(false);
        await using var sidecar = streams.Evidence.ConfigureAwait(false);
        var checksum = await SHA256.HashDataAsync(streams.Payload, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(checksum), descriptor.Artifact.ChecksumSha256, StringComparison.OrdinalIgnoreCase) ||
            streams.Evidence.Length != evidence.LongLength)
            throw new InvalidDataException("The Silo raw admission stage differs from committed evidence.");
        var stagedEvidence = new byte[evidence.Length];
        await streams.Evidence.ReadExactlyAsync(stagedEvidence, cancellationToken).ConfigureAwait(false);
        if (!evidence.AsSpan().SequenceEqual(stagedEvidence) || streams.Evidence.ReadByte() != -1)
            throw new InvalidDataException("The Silo raw admission stage differs from committed evidence.");
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The caller owns both returned streams.")]
    internal async ValueTask<(Stream Payload, Stream Evidence)> OpenLiveRawPairAsync(ReconstructionDescriptor descriptor, byte[] evidence,
        CancellationToken cancellationToken)
    {
        var published = await OpenPublishedAsync().ConfigureAwait(false);
        if (published is { } retained) return retained;
        var staged = await OpenRawAdmissionStageAsync(descriptor, evidence.LongLength, cancellationToken).ConfigureAwait(false);
        if (staged is { } pending) return pending;
        // P4 may have settled and reclaimed staging between the first lookup and the file open.
        return await OpenPublishedAsync().ConfigureAwait(false)
            ?? throw new FileNotFoundException("The Silo raw admission has no retained source evidence.");

        async ValueTask<(Stream Payload, Stream Evidence)?> OpenPublishedAsync()
        {
            var id = descriptor.Artifact.ArtifactId;
            var payload = await OpenMemberAsync(id, CaptureContractJson.ComputeDescriptorSha256(descriptor),
                descriptor.Layout.ByteLength, descriptor.Artifact.ChecksumSha256, cancellationToken).ConfigureAwait(false);
            if (payload is null) return null;
            try
            {
                var sidecar = await ReadMemberAsync(id, RawEvidenceRevision, evidence.LongLength,
                    SiloHash.Sha256(evidence), cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The committed Silo raw frame has no settled source evidence.");
                return (payload, new MemoryStream(sidecar, writable: false));
            }
            catch
            {
                await payload.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The caller owns both returned streams.")]
    private async ValueTask<(Stream Payload, Stream Evidence)?> OpenRawAdmissionStageAsync(
        ReconstructionDescriptor descriptor, long evidenceLength, CancellationToken cancellationToken)
    {
        var artifactId = descriptor.Artifact.ArtifactId;
        if (!await IsArtifactRetainedAsync(artifactId, cancellationToken).ConfigureAwait(false)) return null;
        var payloadPath = StagedAdmissionPath(artifactId, ".bin");
        var evidencePath = StagedAdmissionPath(artifactId, ".json");
        try
        {
            using var directory = new ConfinedReadDirectory(Path.GetDirectoryName(payloadPath)!);
            var payload = directory.OpenRead(Path.GetFileName(payloadPath));
            try
            {
                if (payload.Length != descriptor.Layout.ByteLength)
                    throw new InvalidDataException("The Silo raw admission stage has an invalid payload length.");
                var evidence = directory.OpenRead(Path.GetFileName(evidencePath));
                if (evidence.Length == evidenceLength) return (payload, evidence);
                await evidence.DisposeAsync().ConfigureAwait(false);
                throw new InvalidDataException("The Silo raw admission stage has an invalid evidence length.");
            }
            catch
            {
                await payload.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (IOException) when (!File.Exists(payloadPath) || !File.Exists(evidencePath))
        {
            return null;
        }
    }

    internal async ValueTask<byte[]?> ReadMetadataAsync(Guid artifactId, string revision, int maximumBytes, string? sha256,
        CancellationToken cancellationToken)
    {
        var role = await FindMemberAsync(artifactId, revision, cancellationToken).ConfigureAwait(false);
        if (role is null) return null;
        if (role.Length > maximumBytes || sha256 is not null && role.Sha256 != SiloCenteredViews.LowerHex(sha256))
            throw new InvalidDataException("The committed Silo metadata differs from the expected size or identity.");
        return await ReadMemberCoreAsync(role, null, cancellationToken).ConfigureAwait(false);
    }

    // Under the caller's exclusive storage lifecycle lease, check that the exact member
    // is visible and has an active, unfenced copy without reopening its payload.
    internal async ValueTask<bool> IsReadableMemberBindingAsync(Guid artifactId, string revision, long length, string sha256,
        CancellationToken cancellationToken)
    {
        var fenced = storage.Retention.ReadUnsettledTarget();
        var role = await ResolveMemberAsync(artifactId, revision, length, sha256, cancellationToken).ConfigureAwait(false);
        return role is not null && role.Journaled != SiloDisposition.PolicyExpired &&
            role.Locators.Any(copy => copy.Eligible && copy.CopyState == "active" && copy.Locator != fenced);
    }

    // The on-demand writer holds the exclusive storage lifecycle lease through SQLite commit.
    private async ValueTask RequireFreshMemberAsync(SiloDraftMember member, CancellationToken cancellationToken)
    {
        var fenced = storage.Retention.ReadUnsettledTarget();
        var role = await ResolveMemberAsync(Guid.Parse(member.ArtifactId), member.ArtifactRevision, member.Length,
            member.Sha256, cancellationToken).ConfigureAwait(false);
        if (role is null || role.Journaled == SiloDisposition.PolicyExpired)
            throw new FileNotFoundException("The settled Silo member is no longer visible.");

        SiloExactLocator? unavailable = null;
        var damaged = false;
        foreach (var copy in role.Locators.Where(static copy => copy.Eligible && copy.CopyState == "active"))
        {
            if (copy.Locator == fenced)
            {
                unavailable ??= copy.Locator;
                continue;
            }

            var probe = await SiloVerifier.ProbeAsync(storage.Catalog.Stores, copy.Locator, role.Length, role.Sha256,
                clock, captureBytes: false, cancellationToken).ConfigureAwait(false);
            if (probe.Status == SiloProbeStatus.Verified) return;
            if (probe.Status == SiloProbeStatus.Unavailable) unavailable ??= copy.Locator;
            damaged |= probe.Status == SiloProbeStatus.Damaged;
        }

        if (unavailable is not null)
            throw new SiloStoreUnavailableException(unavailable.StoreId, "verify settled member", writeMayHaveLanded: false);
        if (damaged)
            throw new InvalidDataException("The settled Silo member failed length or SHA-256 verification.");
        throw new FileNotFoundException("The settled Silo member version is missing.");
    }

    private async ValueTask<SiloRoleStatus?> ResolveMemberAsync(Guid artifactId, string revision, long length, string sha256,
        CancellationToken cancellationToken)
    {
        var role = await FindMemberAsync(artifactId, revision, cancellationToken).ConfigureAwait(false);
        if (role is not null && (role.Length != length || role.Sha256 != SiloCenteredViews.LowerHex(sha256)))
            throw new InvalidDataException("The committed Silo member differs from the requested identity.");
        return role;
    }

    private async ValueTask<SiloRoleStatus?> FindMemberAsync(Guid artifactId, string revision,
        CancellationToken cancellationToken)
    {
        if (!storage.BindingVerified)
            throw new SiloStoreUnavailableException(storage.Binding.StoreId, "verify writer binding", writeMayHaveLanded: false);

        var id = artifactId.ToString("D");
        if (!await storage.Index.HasVisibleMemberAsync(id, revision, cancellationToken).ConfigureAwait(false)) return null;
        return await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Member, id, revision), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The visible Silo member is missing its exact role record.");
    }

    private async ValueTask<byte[]?> ReadMemberCoreAsync(SiloRoleStatus role, Stream? destination, CancellationToken cancellationToken)
    {
        try
        {
            return (await ReadLocalMemberAsync(role, destination, cancellationToken).ConfigureAwait(false)).Bytes;
        }
        catch (Exception exception) when (CanReadArchive(role, exception))
        {
            using var cached = await ReadArchiveMemberAsync(role, cancellationToken).ConfigureAwait(false);
            if (cached is null) throw;
            byte[]? bytes = null;
            if (destination is null)
            {
                if (role.Length > Array.MaxLength) throw new InvalidDataException("The Silo member exceeds the in-memory read bound.");
                bytes = new byte[(int)role.Length];
                await cached.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (destination.CanSeek) destination.SetLength(0);
                await cached.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }
            return bytes;
        }
    }

    private bool CanReadArchive(SiloRoleStatus role, Exception exception) =>
        (exception is FileNotFoundException or SiloStoreUnavailableException or InvalidDataException) &&
        role.Locators.Any(copy => copy.Eligible && copy.CopyState == "active" && copy.Locator.StoreId != storage.Binding.StoreId);

    private async ValueTask<Stream?> ReadArchiveMemberAsync(SiloRoleStatus role, CancellationToken cancellationToken)
    {
        var restored = await storage.Restore.OpenAsync(
            new(new("member", role.Role.Id, role.Role.Revision, role.Sha256, "member", true), role.Length),
            archiveOnly: true, cancellationToken).ConfigureAwait(false);
        return restored.State switch
        {
            SiloDisposition.Missing or SiloDisposition.PolicyExpired => null,
            SiloDisposition.Verified => restored.Content,
            "integrity-failed" or SiloDisposition.Conflict => throw new InvalidDataException("The exact Silo archive member failed verification."),
            _ => throw new SiloStoreUnavailableException(storage.Binding.StoreId, "read archive member", writeMayHaveLanded: false)
        };
    }

    private async ValueTask<SiloProbe> ReadLocalMemberAsync(SiloRoleStatus role, Stream? destination, CancellationToken cancellationToken)
    {
        var store = storage.Catalog.Stores.Local;
        var (versions, fencedCopy) = await storage.Publisher.WithReadFenceLockAsync(async () =>
        {
            // Read the fence first. If settlement has cleared it, the fresh catalog read sees its outcome.
            var fenced = storage.Retention.ReadUnsettledTarget();
            var current = await storage.Index.ReadRoleAsync(role.Role, cancellationToken).ConfigureAwait(false);
            if (current?.Journaled == SiloDisposition.PolicyExpired)
                throw new FileNotFoundException("The exact Silo member was expired by policy.");
            var eligible = (current?.Locators ?? []).Where(candidate => candidate.Eligible && candidate.CopyState == "active" &&
                candidate.Locator.StoreId == store.Descriptor.StoreId && candidate.Locator.Bucket == store.Descriptor.Bucket)
                .Select(static candidate => candidate.Locator).ToArray();
            var readable = eligible.Where(locator => locator != fenced).ToArray();
            storage.Retention.PinLocalRead(readable);
            return (readable, eligible.Contains(fenced) ? fenced : null);
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var locator in versions)
            {
                var proof = destination is null
                    ? await SiloVerifier.ProbeAsync(store, locator, role.Length, role.Sha256, clock,
                        captureBytes: true, cancellationToken).ConfigureAwait(false)
                    : await SiloVerifier.CopyVerifiedAsync(store, locator, role.Length, role.Sha256, clock, destination,
                        cancellationToken).ConfigureAwait(false);
                switch (proof.Status)
                {
                    case SiloProbeStatus.Verified: return proof;
                    case SiloProbeStatus.Unavailable:
                        throw new SiloStoreUnavailableException(locator.StoreId, "read committed member", writeMayHaveLanded: false);
                    case SiloProbeStatus.Damaged:
                        throw new InvalidDataException("The exact Silo member failed length or SHA-256 verification.");
                }
            }
            if (fencedCopy is not null)
                throw new SiloStoreUnavailableException(fencedCopy.StoreId, "read while a version delete is unsettled",
                    writeMayHaveLanded: false);
            throw new FileNotFoundException("The exact Silo member version is missing.");
        }
        finally
        {
            storage.Retention.UnpinLocalRead(versions);
        }
    }

    private static string? LowerHex(string? sha256) => sha256 is null ? null : SiloCenteredViews.LowerHex(sha256);

    internal static SiloRetentionClass RetentionClass(string mediaType, StringComparison comparison = StringComparison.Ordinal) =>
        mediaType.StartsWith("image/", comparison) ? SiloRetentionClass.Display :
        mediaType.Equals("application/json", comparison) || mediaType.EndsWith("+json", comparison)
            ? SiloRetentionClass.Metadata : SiloRetentionClass.Full;
}
