using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed record CaptureSatelliteWork(string Key, string Holder, string NodeId, string Variant,
    string RawPayloadPath, string RawSidecarPath, CaptureSatelliteInputV1 Input);

/// <summary>
/// Intent precedes reference acquisition; reference precedes product publication. A restart reuses exact inputs and
/// the first completed result. Existing retention sweeps reclaim the intent and release its idempotent reference.
/// </summary>
internal sealed class CaptureSatelliteWorkStore(IOptions<CameraAgentHostOptions> options,
    SqliteCaptureProcessingStore processing, IOrbitalElementsStore orbital, TimeProvider? timeProvider = null, SiloArtifactStorage? silo = null)
{
    private readonly string root = StorageRootIdentity.CanonicalPath(options.Value.RawIngressRoot);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // More than 30 days at the supported 15-second cadence (172,800 captures), including cleanup lag.
    internal const int MaximumWorkEntries = 262144;
    private const int MaximumHeaderBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal Action? BeforeHeaderPublicationForTest { get; set; }
    internal int WorkEntryLimit { get; set; } = MaximumWorkEntries;
    private sealed record Header(string Key, string NodeId, string Variant, string RawPayloadPath, string RawSidecarPath,
        Guid CaptureId, Guid RawArtifactId, string InputSha256, string? ManifestSha256);

    internal ValueTask<CaptureSatelliteWork> PrepareAsync(CaptureProcessingContext context, string nodeId, string variant,
        Func<ValueTask<CaptureSatelliteInputV1>> resolve, CancellationToken cancellationToken)
        => PrepareAsync(context.RawCapture?.Manifest ?? throw new InvalidDataException("Satellite inputs require committed raw evidence."),
            nodeId, variant, resolve, cancellationToken);

    internal async ValueTask<CaptureSatelliteWork> PrepareAsync(ArtifactManifestV2 raw, string nodeId, string variant,
        Func<ValueTask<CaptureSatelliteInputV1>> resolve, CancellationToken cancellationToken)
    {
        var lifecycle = StorageLifecycleLock.ForRoot(root);
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await PrepareCoreAsync(raw, nodeId, variant, resolve, cancellationToken).ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async ValueTask<CaptureSatelliteWork> PrepareCoreAsync(ArtifactManifestV2 raw, string nodeId, string variant,
        Func<ValueTask<CaptureSatelliteInputV1>> resolve, CancellationToken cancellationToken)
    {
        var key = WorkKey(raw.Descriptor.Capture.CaptureId, nodeId);
        var directory = DirectoryFor(key);
        var headerPath = Path.Combine(directory, "header.json");
        if (File.Exists(headerPath)) return await ReadAsync(headerPath, cancellationToken).ConfigureAwait(false);
        // Retries adopt their existing directory even at capacity. Count before resolving inputs or creating
        // anything, under the same lifecycle barrier as retention and every other producer instance.
        var workRoot = Path.GetDirectoryName(directory)!;
        RawIngressFileStore.EnsureNoSymbolicLinks(root, directory);
        if (!Directory.Exists(directory) && Directory.Exists(workRoot))
        {
            var count = 0;
            foreach (var entry in Directory.EnumerateDirectories(workRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count >= WorkEntryLimit)
                    throw new IOException("Satellite work capacity is full; retention must reclaim intents before new work can start.");
            }
        }
        var inputPath = Path.Combine(directory, "input.json");
        var input = File.Exists(inputPath)
            ? CaptureSatelliteProducts.ParseInput(await ReadBoundedAsync(inputPath,
                CaptureSatelliteProducts.MaximumInputBytes, cancellationToken).ConfigureAwait(false))
            : await resolve().ConfigureAwait(false);
        var bytes = CaptureSatelliteProducts.SerializeInput(input);
        var manifest = input.Plan is null ? null : CaptureSatelliteProducts.ReadSnapshotManifest(input)?.ManifestSha256;
        var header = new Header(key, nodeId, variant, raw.RelativeArtifactPath,
            Path.ChangeExtension(raw.RelativeArtifactPath, ".json"), input.Descriptor.Capture.CaptureId,
            input.Descriptor.Artifact.ArtifactId, ProcessingIdentity.ComputePayloadSha256(bytes), manifest);
        CameraAgentFileSystem.EnsureStorageRootDurable(root);
        Directory.CreateDirectory(directory);
        RawIngressFileStore.EnsureNoSymbolicLinks(root, directory);
        RawIngressFileStore.SyncDirectoryHierarchy(root, directory);
        await CaptureProcessingPersistence.WriteAtomicallyAsync(root, Path.Combine(directory, "input.json"), bytes, null,
            cancellationToken).ConfigureAwait(false);
        BeforeHeaderPublicationForTest?.Invoke();
        await CaptureProcessingPersistence.WriteAtomicallyAsync(root, headerPath, JsonSerializer.SerializeToUtf8Bytes(header),
            null, cancellationToken).ConfigureAwait(false);
        return Work(header, input);
    }

    internal async ValueTask<ReadOnlyMemory<byte>?> ReadOrPredictAsync(CaptureSatelliteWork work, ProcessingArtifact raw,
        HVO.SkyMonitor.Astronomy.OrbitalSnapshotReadResult? exactSnapshot, CancellationToken cancellationToken, bool requireComplete = false)
    {
        if (work.Input.Plan is null) return null;
        var path = Path.Combine(DirectoryFor(work.Key), "result.json");
        if (File.Exists(path))
        {
            var bytes = await ReadBoundedAsync(path, CaptureOrbitalPredictionJson.MaximumOutputBytes, cancellationToken).ConfigureAwait(false);
            Validate(bytes);
            return bytes;
        }
        var result = await CaptureSatelliteProducts.PredictAsync(work.Input, raw, work.Variant, cancellationToken, exactSnapshot: exactSnapshot).ConfigureAwait(false)
            ?? throw new InvalidDataException("Prepared satellite plan produced no result.");
        if (requireComplete) Validate(result.Payload);
        await CaptureProcessingPersistence.WriteAtomicallyAsync(root, path, result.Payload, null, cancellationToken).ConfigureAwait(false);
        return result.Payload;

        void Validate(ReadOnlyMemory<byte> bytes)
        {
            var prediction = CaptureOrbitalPredictionJson.Parse(bytes.Span, CaptureSatelliteProducts.Restore(work.Input, exactSnapshot));
            if (requireComplete && prediction.Status != HVO.SkyMonitor.Astronomy.OrbitalExecutionStatus.Complete)
                throw new InvalidDataException("The retrospective prediction did not complete for the requested population.");
        }
    }

    internal async ValueTask<CaptureSatelliteWork> PinAsync(CaptureSatelliteWork work, CancellationToken cancellationToken)
    {
        var path = Path.Combine(DirectoryFor(work.Key), "publication-input.json");
        var frozen = File.Exists(path);
        var input = frozen ? CaptureSatelliteProducts.ParseInput(await ReadBoundedAsync(path,
            CaptureSatelliteProducts.MaximumInputBytes, cancellationToken).ConfigureAwait(false)) : work.Input;
        if (input.Plan is not null && CaptureSatelliteProducts.ReadSnapshotManifest(input) is { } manifest &&
            !await orbital.AddReferenceAsync(manifest.ManifestSha256, work.Holder, cancellationToken).ConfigureAwait(false))
        {
            if (frozen) throw new InvalidDataException("A previously pinned satellite snapshot is no longer retained.");
            input = input with { Plan = null, UnavailableReason = nameof(CaptureSatelliteReason.SnapshotRetiredBeforePin) };
        }
        await CaptureProcessingPersistence.WriteAtomicallyAsync(root, path, CaptureSatelliteProducts.SerializeInput(input),
            null, cancellationToken).ConfigureAwait(false);
        return work with { Input = input };
    }

    // Stream the complete inventory, including inventories created before admission was bounded. Never truncate
    // holds at the admission limit: that either loses raw evidence or prevents retention from ever recovering.
    // Evidence reads and archive discovery remain bounded; cumulative budgets renew between captures only.
    // Raw is held while prediction products exist. Support products are held while another node/archive needs them.
    // A subsequent sweep removes raw, then releases the source reference; interruptions only postpone reclamation.
    internal async ValueTask<IReadOnlyList<ProcessingRetentionHold>> GetRetentionHoldsAsync(string storageRoot,
        CancellationToken cancellationToken)
    {
        if (!StorageRootIdentity.AreEqual(storageRoot, root)) return [];
        var directory = Path.Combine(root, "journal", "capture-satellites");
        RawIngressFileStore.EnsureNoSymbolicLinks(root, directory);
        if (!Directory.Exists(directory)) return [];
        var holds = new List<ProcessingRetentionHold>();
        var discovery = new ArchiveDiscovery(silo);
        foreach (var entry in Directory.EnumerateDirectories(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(entry, "header.json");
            RawIngressFileStore.EnsureNoSymbolicLinks(root, path);
            if (!File.Exists(path)) continue; // Interrupted pre-intent preparation acquired no reference.
            var header = await ReadHeaderAsync(path, cancellationToken).ConfigureAwait(false);
            var inventory = await processing.ReadSatelliteConsumersAsync(header.CaptureId, header.NodeId, cancellationToken).ConfigureAwait(false);
            var archiveHeld = await discovery.HasArchivedCaptureAsync(header.RawArtifactId, cancellationToken).ConfigureAwait(false);
            var support = new List<SqliteCaptureProcessingStore.SatelliteConsumer>();
            var hasSupport = false;
            var external = false;
            foreach (var product in inventory)
            {
                var retained = silo is null || await silo.IsArtifactRetainedAsync(product.ArtifactId, cancellationToken).ConfigureAwait(false);
                if (product.Satellite)
                {
                    hasSupport |= product.Unavailable || retained;
                    if (retained) support.Add(product);
                }
                // The canonical scene already waits for raw. Holding satellites for the scene would form a cycle.
                else if (!product.ProjectedScene)
                {
                    external |= product.Unavailable || retained;
                }
            }
            if (hasSupport || archiveHeld)
                holds.Add(new(header.RawArtifactId));
            if (external || archiveHeld)
                holds.AddRange(support.Select(static p =>
                    new ProcessingRetentionHold(p.ArtifactId)));
        }
        return holds;
    }

    // The local work header survives an interrupted prediction even when no support product was published.
    internal async ValueTask<IReadOnlyList<SiloRetentionHold>> ReadSiloArchiveHoldsAsync(CancellationToken cancellationToken)
    {
        if (silo is null) return [];
        var directory = Path.Combine(root, "journal", "capture-satellites");
        RawIngressFileStore.EnsureNoSymbolicLinks(root, directory);
        if (!Directory.Exists(directory)) return [];
        var holds = new List<SiloRetentionHold>();
        foreach (var entry in Directory.EnumerateDirectories(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(entry, "header.json");
            RawIngressFileStore.EnsureNoSymbolicLinks(root, path);
            if (!File.Exists(path)) continue;
            var header = await ReadHeaderAsync(path, cancellationToken).ConfigureAwait(false);
            holds.Add(new(SiloHoldKind.SatelliteArchiveReference, header.RawArtifactId.ToString("D")));
        }
        return holds;
    }

    internal async ValueTask ReconcileAsync(string storageRoot, CancellationToken cancellationToken)
    {
        if (!StorageRootIdentity.AreEqual(storageRoot, root) || silo is not { BindingVerified: true }) return;
        var directory = Path.Combine(root, "journal", "capture-satellites");
        RawIngressFileStore.EnsureNoSymbolicLinks(root, directory);
        if (!Directory.Exists(directory)) return;
        var discovery = new ArchiveDiscovery(silo);
        var cursorPath = Path.Combine(root, "journal", "capture-satellite-orphan-cursor.json");
        var cursor = File.Exists(cursorPath)
            ? JsonSerializer.Deserialize<string>(await ReadBoundedAsync(cursorPath, MaximumHeaderBytes, cancellationToken).ConfigureAwait(false))
            : null;
        if (cursor is not null && !HVO.SkyMonitor.Astronomy.OrbitalContract.IsSha256(cursor))
            throw new InvalidDataException("Satellite orphan discovery cursor is invalid.");
        var orphans = new SortedSet<string>(StringComparer.Ordinal);
        var removedEmpty = false;
        long orphanBytes = 0;
        foreach (var entry in Directory.EnumerateDirectories(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(entry, "header.json");
            RawIngressFileStore.EnsureNoSymbolicLinks(root, path);
            if (!File.Exists(path))
            {
                if (!Directory.EnumerateFileSystemEntries(entry).Any())
                {
                    RetainedFileMutations.DeleteDirectory(entry);
                    removedEmpty = true;
                    continue;
                }
                if (clock.GetUtcNow().UtcDateTime - Directory.GetLastWriteTimeUtc(entry) >= TimeSpan.FromDays(1) &&
                    (cursor is null || string.CompareOrdinal(Path.GetFileName(entry), cursor) > 0))
                {
                    orphans.Add(entry);
                    if (orphans.Count > 16) orphans.Remove(orphans.Max!);
                }
                continue;
            }
            var header = await ReadHeaderAsync(path, cancellationToken).ConfigureAwait(false);
            if (await silo.IsArtifactRetainedAsync(header.RawArtifactId, cancellationToken).ConfigureAwait(false)) continue;
            var headerConsumers = await processing.ReadSatelliteConsumersAsync(header.CaptureId, header.NodeId, cancellationToken)
                .ConfigureAwait(false);
            if (headerConsumers.Any(static product => product.Unavailable) ||
                await AnyRetainedAsync(silo, headerConsumers.Select(static item => item.ArtifactId), cancellationToken).ConfigureAwait(false) ||
                await discovery.HasArchivedCaptureAsync(header.RawArtifactId, cancellationToken).ConfigureAwait(false)) continue;
            if (header.ManifestSha256 is { } manifest)
                await orbital.RemoveReferenceAsync(manifest, Holder(header.Key), cancellationToken).ConfigureAwait(false);
            // Removal is idempotent. A crash before directory removal repeats it; no referenced product remains.
            foreach (var file in Directory.EnumerateFiles(entry).Where(file => !string.Equals(file, path, StringComparison.Ordinal)))
            {
                RawIngressFileStore.EnsureNoSymbolicLinks(root, file);
                RetainedFileMutations.Delete(file);
            }
            // Keep the small reference intent until every large file is gone, so interrupted cleanup resumes.
            RetainedFileMutations.Delete(path);
            RetainedFileMutations.DeleteDirectory(entry);
            RawIngressFileStore.SyncDirectory(directory);
        }
        // Empty pre-intents have no reference. A crash before this flush can only make them reappear.
        if (removedEmpty) RawIngressFileStore.SyncDirectory(directory);

        // Select the next bounded batch independently of filesystem enumeration order. The cursor postpones
        // candidates only; it never substitutes for a fresh proof that their consumers are absent.
        if (orphans.Count == 0)
        {
            RawIngressFileStore.EnsureNoSymbolicLinks(root, cursorPath);
            RetainedFileMutations.Delete(cursorPath);
        }
        foreach (var entry in orphans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reclaim = true;
            var inputPath = Path.Combine(entry, "input.json");
            RawIngressFileStore.EnsureNoSymbolicLinks(root, inputPath);
            if (File.Exists(inputPath))
            {
                var length = new FileInfo(inputPath).Length;
                if (length <= CaptureSatelliteProducts.MaximumInputBytes && length > 64L * 1024 * 1024 - orphanBytes) break;
                AccountOrphanBytes(length);
                var orphan = CaptureSatelliteProducts.ParseInput(await ReadBoundedAsync(inputPath,
                    CaptureSatelliteProducts.MaximumInputBytes, cancellationToken).ConfigureAwait(false));
                var inventory = await processing.ReadSceneConsumersAsync(orphan.Descriptor.Capture.CaptureId, Guid.Empty,
                    AccountOrphanBytes, cancellationToken).ConfigureAwait(false);
                if (inventory is null || await AnyRetainedAsync(silo, inventory, cancellationToken).ConfigureAwait(false) ||
                    await discovery.HasArchivedCaptureAsync(orphan.Descriptor.Artifact.ArtifactId,
                        cancellationToken).ConfigureAwait(false)) reclaim = false;
                var consumers = await processing.ReadSatelliteConsumersAsync(orphan.Descriptor.Capture.CaptureId,
                    string.Empty, cancellationToken).ConfigureAwait(false);
                if (consumers.Any(static p => p.Unavailable)) reclaim = false;
            }
            // No header means reference acquisition never began, or cleanup already released it.
            if (reclaim)
            {
                foreach (var file in Directory.EnumerateFiles(entry))
                {
                    RawIngressFileStore.EnsureNoSymbolicLinks(root, file);
                    RetainedFileMutations.Delete(file);
                }
                RetainedFileMutations.DeleteDirectory(entry);
                RawIngressFileStore.SyncDirectory(directory);
            }
            await SaveOrphanCursorAsync(cursorPath, Path.GetFileName(entry), cancellationToken).ConfigureAwait(false);
        }

        void AccountOrphanBytes(long bytes)
        {
            if (bytes < 0 || bytes > 64L * 1024 * 1024 - orphanBytes)
                throw new InvalidDataException("Satellite orphan discovery exceeds its byte bound.");
            orphanBytes += bytes;
        }
    }

    private async ValueTask SaveOrphanCursorAsync(string path, string key, CancellationToken cancellationToken)
    {
        if (!HVO.SkyMonitor.Astronomy.OrbitalContract.IsSha256(key))
            throw new InvalidDataException("Satellite orphan directory identity is invalid.");
        var temporary = path + ".tmp";
        RawIngressFileStore.EnsureNoSymbolicLinks(root, temporary);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(key), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                CameraAgentFileSystem.FlushFile(stream);
            }
            CameraAgentFileSystem.PublishPrepared(root, temporary, path, overwrite: true);
            RawIngressFileStore.SyncDirectory(Path.GetDirectoryName(path)!);
        }
        finally { if (File.Exists(temporary)) RetainedFileMutations.Delete(temporary); }
    }

    private sealed class ArchiveDiscovery(SiloArtifactStorage? storage)
    {
        private bool readSilo;
        private IReadOnlySet<string>? siloReferences;

        internal async ValueTask<bool> HasArchivedCaptureAsync(Guid rawArtifactId, CancellationToken cancellationToken)
        {
            if (storage is null) return true;
            if (!readSilo)
            {
                siloReferences = await storage.ReadArchivedCaptureReferencesAsync(cancellationToken).ConfigureAwait(false);
                readSilo = true;
            }
            return siloReferences is null || siloReferences.Contains(rawArtifactId.ToString("D"));
        }
    }

    private async ValueTask<CaptureSatelliteWork> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var header = await ReadHeaderAsync(path, cancellationToken).ConfigureAwait(false);
        var bytes = await ReadBoundedAsync(Path.Combine(DirectoryFor(header.Key), "input.json"),
            CaptureSatelliteProducts.MaximumInputBytes, cancellationToken).ConfigureAwait(false);
        if (ProcessingIdentity.ComputePayloadSha256(bytes) != header.InputSha256)
            throw new InvalidDataException("Retained satellite input checksum differs from its intent.");
        var input = CaptureSatelliteProducts.ParseInput(bytes);
        if (input.Descriptor.Capture.CaptureId != header.CaptureId || input.Descriptor.Artifact.ArtifactId != header.RawArtifactId ||
            (input.Plan is null ? null : CaptureSatelliteProducts.ReadSnapshotManifest(input)?.ManifestSha256) != header.ManifestSha256)
            throw new InvalidDataException("Retained satellite intent differs from its evidence.");
        return Work(header, input);
    }

    private async ValueTask<Header> ReadHeaderAsync(string path, CancellationToken cancellationToken)
    {
        var header = JsonSerializer.Deserialize<Header>(await ReadBoundedAsync(path, MaximumHeaderBytes, cancellationToken).ConfigureAwait(false), Json)
            ?? throw new InvalidDataException("Satellite retention intent is invalid.");
        if (!HVO.SkyMonitor.Astronomy.OrbitalContract.IsSha256(header.Key) ||
            !string.Equals(Path.GetDirectoryName(path), DirectoryFor(header.Key), StringComparison.Ordinal) ||
            header.CaptureId == Guid.Empty || header.RawArtifactId == Guid.Empty || header.NodeId.Length is < 1 or > 128 ||
            header.Variant.Length is < 1 or > 96)
            throw new InvalidDataException("Satellite retention intent identity is invalid.");
        if (header.Key != WorkKey(header.CaptureId, header.NodeId) ||
            !await processing.VerifySatelliteRawAsync(header.CaptureId, header.RawArtifactId, header.RawPayloadPath,
                header.RawSidecarPath, cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Satellite retention intent differs from its durable raw identity.");
        return header;
    }

    private static CaptureSatelliteWork Work(Header h, CaptureSatelliteInputV1 input)
        => new(h.Key, Holder(h.Key), h.NodeId, h.Variant, h.RawPayloadPath, h.RawSidecarPath, input);
    private static string Holder(string key) => "capture-satellite:" + key;
    private static string WorkKey(Guid captureId, string nodeId) => ProcessingIdentity.ComputePayloadSha256(
        Encoding.UTF8.GetBytes($"capture-satellite-work-v1\0{captureId:N}\0{nodeId}"));
    private string DirectoryFor(string key) => Path.Combine(root, "journal", "capture-satellites", key);
    private static async ValueTask<bool> AnyRetainedAsync(SiloArtifactStorage storage,
        IEnumerable<Guid> artifactIds, CancellationToken cancellationToken)
    {
        foreach (var artifactId in artifactIds)
        {
            if (await storage.IsArtifactRetainedAsync(artifactId, cancellationToken).ConfigureAwait(false)) return true;
        }
        return false;
    }

    private async ValueTask<byte[]> ReadBoundedAsync(string path, int maximum, CancellationToken cancellationToken)
    {
        RawIngressFileStore.EnsureNoSymbolicLinks(root, path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length is <= 0 || stream.Length > maximum) throw new InvalidDataException("Satellite evidence exceeds its byte bound.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Satellite evidence changed while reading.");
        return bytes;
    }
}
