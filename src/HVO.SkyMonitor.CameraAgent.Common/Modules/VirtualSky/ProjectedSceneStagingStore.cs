using HVO.SkyMonitor.CameraAgent.Common.Concurrency;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

internal sealed record StagedProjectedSceneDocument(
    [property: JsonRequired] string SchemaVersion,
    [property: JsonRequired] string StageIdentitySha256,
    [property: JsonRequired] string StageKey,
    [property: JsonRequired] string SceneId,
    [property: JsonRequired] DateTimeOffset EffectiveUtc,
    [property: JsonRequired] ObserverLocation Observer,
    [property: JsonRequired] ProjectedSceneCatalog Catalog,
    [property: JsonRequired] ProjectedSceneSelection Selection,
    [property: JsonRequired] ProjectedSceneProjection Projection,
    [property: JsonRequired] ProjectedSceneImageTransformV1 ImageTransform,
    [property: JsonRequired] HorizonPolicy HorizonPolicy,
    [property: JsonRequired] RefractionOptions Refraction,
    [property: JsonRequired] string AstronomyAlgorithmVersion,
    [property: JsonRequired] ProjectedSceneTopologyProvenance? ConstellationTopology,
    [property: JsonRequired] string? EphemerisModelVersion,
    [property: JsonRequired] IReadOnlyList<ProjectedCelestialObject> Objects,
    [property: JsonRequired] IReadOnlyList<ProjectedConstellationSegment> Segments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RigProfileSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrameLayoutDescriptor? Layout = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectedSceneKind? IntendedKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StageSceneIdentitySha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ProjectedResolvedFootprint>? ResolvedFootprints = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ProjectedDeepSky? DeepSky = null)
{
    internal const string CurrentSchemaVersion = "projected-scene-stage-v1";

    internal ProjectedSceneV1 Bind(ProjectedSceneSource source, ProjectedSceneKind kind)
    {
        // The bound scene's schema follows its content: a stage that carries a deep-sky collection is v3, one that
        // carries only resolved footprints is v2, and validation rejects a stage that records an empty list.
        var scene = new ProjectedSceneV1(
            DeepSky is not null
                ? ProjectedSceneV1.DeepSkySchemaVersion
                : ResolvedFootprints is null
                    ? ProjectedSceneV1.CurrentSchemaVersion
                    : ProjectedSceneV1.ResolvedFootprintSchemaVersion,
            string.Empty, kind, EffectiveUtc, Observer, Catalog, Selection,
            Projection, ImageTransform, ProjectedSceneCoordinateConvention.ContinuousTopLeftPixelEdge,
            HorizonPolicy, Refraction, AstronomyAlgorithmVersion, ConstellationTopology, EphemerisModelVersion,
            source, Objects, Segments, ResolvedFootprints, DeepSky);
        scene = scene with { SceneIdentitySha256 = ProjectedSceneJson.ComputeIdentity(scene) };
        ProjectedSceneJson.Validate(scene);
        return scene;
    }
}

public interface IProjectedSceneStagingStore
{
    ValueTask StageAsync(string stageKey, string sceneId, VisibleScene scene, CancellationToken cancellationToken);

    /// <summary>Stages VirtualSky geometry and returns the scene within the publication budget.</summary>
    async ValueTask<VisibleScene> StageVirtualSceneAsync(
        string stageKey, string sceneId, VisibleScene scene, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var bounded = scene.WithObjectLimit(ProjectedSceneJson.MaximumObjectCount);
        await StageAsync(stageKey, sceneId, bounded, cancellationToken).ConfigureAwait(false);
        return bounded;
    }
    ValueTask StageAsync(
        string stageKey,
        string sceneId,
        VisibleScene scene,
        CaptureProjectedSceneStageFacts facts,
        CancellationToken cancellationToken) => StageAsync(stageKey, sceneId, scene, cancellationToken);
    ValueTask DeleteAsync(string stageKey, CancellationToken cancellationToken);
    ValueTask MarkCompletedAsync(string stageKey, CancellationToken cancellationToken);
    ValueTask DeleteCompletedAsync(string stageKey, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a stage that the caller has proved unowned and holds excluded from registration.
    /// </summary>
    /// <returns>Whether the store verified that no file remains for the stage.</returns>
    async ValueTask<bool> RemoveUnownedAsync(string stageKey, CancellationToken cancellationToken)
    {
        await MarkCompletedAsync(stageKey, cancellationToken).ConfigureAwait(false);
        await DeleteCompletedAsync(stageKey, cancellationToken).ConfigureAwait(false);
        return false;
    }
}

public sealed record CaptureProjectedSceneStageFacts(
    string RigProfileSha256,
    FrameLayoutDescriptor Layout,
    ProjectedSceneKind IntendedKind,
    string StageSceneIdentitySha256);

internal interface IProjectedSceneStagingReader
{
    ValueTask<StagedProjectedSceneDocument?> ReadAsync(string stageKey, CancellationToken cancellationToken);
}

internal interface IProjectedSceneStagingReconciler
{
    ValueTask<ProjectedSceneStageReconciliationResult> ReconcileAsync(
        IReadOnlySet<string> ownedStageKeys,
        CancellationToken cancellationToken,
        CancellationToken interruptionToken = default);
}

internal sealed record ProjectedSceneStageReconciliationResult(int Inspected, int Deleted, int BacklogCount);

internal sealed class ProjectedSceneStagingStore :
    IProjectedSceneStagingStore,
    IProjectedSceneStagingReader,
    IProjectedSceneStagingReconciler,
    IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly ProjectedSceneSource ValidationSource = new(
        new Guid("11111111-1111-1111-1111-111111111111"),
        new Guid("22222222-2222-2222-2222-222222222222"),
        new string('A', 64));
    internal Action<string>? BeforeDirectorySyncForTest { get; set; }
    internal Action<string>? BeforeUnlinkForTest { get; set; }

    /// <summary>Runs before a no-replace rename. True takes the path for a filesystem without that operation.</summary>
    internal Func<bool>? UseLinkFallbackForTest { get; set; }
    private readonly string _root;
    private readonly string _durableRoot;
    private readonly string _cursorPath;
    private readonly ProjectedSceneStagingOptions _options;
    private readonly ProjectedSceneStageLifecycleCoordinator _lifecycle;
    internal ProjectedSceneStageLifecycleCoordinator Lifecycle => _lifecycle;
    private readonly Func<CancellationToken, ValueTask>? _beforeNonLinuxPublish;
    private readonly DrainingGate _gate = new(nameof(ProjectedSceneStagingStore));

    public ProjectedSceneStagingStore(
        IOptions<CameraAgentHostOptions> options,
        ProjectedSceneStageLifecycleCoordinator? lifecycle = null)
        : this(options, lifecycle, beforeNonLinuxPublish: null)
    {
    }

    internal ProjectedSceneStagingStore(
        IOptions<CameraAgentHostOptions> options,
        ProjectedSceneStageLifecycleCoordinator? lifecycle,
        Func<CancellationToken, ValueTask>? beforeNonLinuxPublish)
    {
        ArgumentNullException.ThrowIfNull(options);
        _durableRoot = Path.GetFullPath(options.Value.RawIngressRoot);
        _root = Path.GetFullPath(Path.Combine(_durableRoot, "staging", "projected-scenes"));
        _cursorPath = Path.Combine(_durableRoot, "journal", "projected-scene-stage.cursor");
        _options = options.Value.ProjectedSceneStaging;
        _lifecycle = lifecycle ?? new ProjectedSceneStageLifecycleCoordinator();
        _beforeNonLinuxPublish = beforeNonLinuxPublish;
    }

    public async ValueTask StageAsync(
        string stageKey,
        string sceneId,
        VisibleScene scene,
        CancellationToken cancellationToken)
    {
        await StageCoreDocumentAsync(stageKey, sceneId, scene, facts: null, limitObjects: false, cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask<VisibleScene> StageVirtualSceneAsync(
        string stageKey, string sceneId, VisibleScene scene, CancellationToken cancellationToken)
        => StageCoreDocumentAsync(stageKey, sceneId, scene, facts: null, limitObjects: true, cancellationToken);

    public async ValueTask StageAsync(
        string stageKey,
        string sceneId,
        VisibleScene scene,
        CaptureProjectedSceneStageFacts facts,
        CancellationToken cancellationToken)
        => await StageCoreDocumentAsync(stageKey, sceneId, scene, facts ?? throw new ArgumentNullException(nameof(facts)),
            limitObjects: false, cancellationToken).ConfigureAwait(false);

    private async ValueTask<VisibleScene> StageCoreDocumentAsync(
        string stageKey,
        string sceneId,
        VisibleScene scene,
        CaptureProjectedSceneStageFacts? facts,
        bool limitObjects,
        CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        ValidateKey(sceneId);
        ArgumentNullException.ThrowIfNull(scene);
        if (facts is not null)
        {
            ValidateKey(facts.RigProfileSha256, nameof(facts));
            ValidateKey(facts.StageSceneIdentitySha256, nameof(facts));
            ArgumentNullException.ThrowIfNull(facts.Layout);
            if (!Enum.IsDefined(facts.IntendedKind)) throw new ArgumentOutOfRangeException(nameof(facts));
        }
        if (limitObjects) scene = scene.WithObjectLimit(ProjectedSceneJson.MaximumObjectCount);
        byte[] bytes;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (projected, projectedBytes) = ProjectedSceneJson.CreateWithPayloadSize(
                facts?.IntendedKind ?? ProjectedSceneKind.VirtualRenderAuthoritative,
                scene,
                ProjectedSceneImageTransformV1.Identity(scene.Request.Projection.WidthPixels, scene.Request.Projection.HeightPixels),
                ValidationSource,
                scene.Request.ProjectionVersion,
                scene.Request.ProjectionVersion);
            var document = new StagedProjectedSceneDocument(
                StagedProjectedSceneDocument.CurrentSchemaVersion, string.Empty, stageKey, sceneId, projected.EffectiveUtc,
                projected.Observer, projected.Catalog, projected.Selection, projected.Projection, projected.ImageTransform,
                projected.HorizonPolicy, projected.Refraction, projected.AstronomyAlgorithmVersion,
                projected.ConstellationTopology, projected.EphemerisModelVersion, projected.Objects, projected.Segments,
                facts?.RigProfileSha256, facts?.Layout, facts?.IntendedKind, facts?.StageSceneIdentitySha256,
                projected.ResolvedFootprints, projected.DeepSky);
            document = document with { StageIdentitySha256 = ComputeIdentity(document) };
            bytes = Serialize(document);
            var size = limitObjects ? Math.Max(bytes.Length, projectedBytes) : bytes.Length;
            if (size <= ProjectedSceneJson.MaximumPayloadBytes) break;
            if (!limitObjects || scene.Objects.Count == 0)
                throw new ArgumentException("Projected-scene stage exceeds 4 MiB.", nameof(scene));

            // Both scene envelopes use fixed-width source IDs. Keep the same query, geometry, and provenance
            // while reducing the annotation list. Leave room for the envelope and non-stellar data.
            var nextLimit = (int)((long)scene.Objects.Count * ProjectedSceneJson.MaximumPayloadBytes * 9 / (size * 10L));
            scene = scene.WithObjectLimit(nextLimit);
        }

        await _lifecycle.RegisterPendingAsync(stageKey, cancellationToken).ConfigureAwait(false);

        try
        {
            await StageCoreAsync(stageKey, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await _lifecycle.ResolvePendingAsync(stageKey).ConfigureAwait(false);
            _lifecycle.RequestReconciliation();
            throw;
        }
        return scene;
    }

    private async ValueTask StageCoreAsync(string stageKey, byte[] bytes, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePhysicalDirectory();
            var path = GetPath(stageKey);
            var existing = await ReadBoundedFileAsync(path, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.AsSpan().SequenceEqual(bytes)) return;
                throw new InvalidDataException("Projected-scene stage conflicts with existing capture geometry.");
            }
            var files = new DirectoryInfo(_root).EnumerateFiles("*.json", SearchOption.TopDirectoryOnly).ToArray();
            var totalBytes = files.Sum(static file => file.Length);
            // Request as capacity approaches the hard limit, including unsuccessful writes.
            if (files.Length + 1 >= _options.MaximumFileCount - _options.MaximumFileCount / 8 ||
                totalBytes + bytes.Length >= _options.MaximumTotalBytes - _options.MaximumTotalBytes / 8)
                _lifecycle.RequestReconciliation();
            if (files.Length >= _options.MaximumFileCount || totalBytes + bytes.Length > _options.MaximumTotalBytes)
                throw new IOException("Projected-scene staging capacity is exhausted.");
            var temporary = Path.Combine(_root, $".{stageKey}.{Guid.NewGuid():N}.tmp");
            // Native rename/link publication bypasses the managed filesystem adapter.
            using var integrity = RetainedIntegrityLedger.BeginWrite(path, bytes);
            if (OperatingSystem.IsLinux())
            {
                await PublishLinuxAsync(Path.GetFileName(temporary), $"{stageKey}.json", bytes, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            var published = false;
            try
            {
                var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    CameraAgentFileSystem.FlushFile(stream.SafeFileHandle, temporary);
                }
                finally
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                if (_beforeNonLinuxPublish is not null)
                {
                    await _beforeNonLinuxPublish(cancellationToken).ConfigureAwait(false);
                }
                try
                {
                    RetainedFileMutations.Move(temporary, path);
                    published = true;
                }
                catch (IOException) when (File.Exists(path))
                {
                    var concurrentlyPublished = await ReadBoundedFileAsync(path, cancellationToken).ConfigureAwait(false)
                        ?? throw new IOException("Projected-scene stage disappeared during conflict authentication.");
                    if (!concurrentlyPublished.AsSpan().SequenceEqual(bytes))
                    {
                        throw new InvalidDataException(
                            "Projected-scene stage conflicts with existing capture geometry.");
                    }
                    RetainedFileMutations.Delete(temporary);
                }
                RawIngressFileStore.SyncDirectoryHierarchy(_durableRoot, _root);
            }
            catch
            {
                TryDeleteTemporaryPath(temporary);
                if (published)
                {
                    TryDeleteTemporaryPath(path);
                    try
                    {
                        RawIngressFileStore.SyncDirectoryHierarchy(_durableRoot, _root);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // Reconciliation removes a published stage when rollback durability cannot be confirmed.
                    }
                }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<StagedProjectedSceneDocument?> ReadAsync(string stageKey, CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetPath(stageKey);
            var bytes = await ReadBoundedFileAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes is null) return null;
            StagedProjectedSceneDocument document;
            try
            {
                document = JsonSerializer.Deserialize<StagedProjectedSceneDocument>(bytes, SerializerOptions)
                    ?? throw new InvalidDataException("Projected-scene stage is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Projected-scene stage is invalid.", exception);
            }
            if (!bytes.AsSpan().SequenceEqual(Serialize(document)) ||
                document.SchemaVersion != StagedProjectedSceneDocument.CurrentSchemaVersion ||
                document.StageKey != stageKey ||
                !string.Equals(document.StageIdentitySha256, ComputeIdentity(document), StringComparison.Ordinal))
                throw new InvalidDataException("Projected-scene stage identity is invalid.");
            ValidateSemanticIdentity(document);
            return document;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DeleteAsync(string stageKey, CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    using var directory = OpenLinuxStageDirectory(create: false);
                    if (directory is not null)
                    {
                        using var integrity = RetainedIntegrityLedger.BeginDelete(GetPath(stageKey));
                        _ = LinuxUnlink(directory, $"{stageKey}.json");
                        SyncLinuxDirectory(directory);
                    }
                }
                else
                {
                    var path = GetPath(stageKey);
                    if (File.Exists(path))
                    {
                        // Non-Linux platforms retain strict reparse-point checks, but cannot make check/open atomic.
                        EnsureAncestorChainHasNoLinks(Path.GetDirectoryName(path)!);
                        EnsurePhysicalFile(path);
                        RetainedFileMutations.Delete(path);
                        RawIngressFileStore.SyncDirectory(_root);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await _lifecycle.ResolvePendingAsync(stageKey).ConfigureAwait(false);
        }
    }

    public async ValueTask MarkCompletedAsync(string stageKey, CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var activeName = $"{stageKey}.json";
            var completedName = $"{stageKey}.completed.json";
            if (OperatingSystem.IsLinux())
            {
                using var directory = OpenLinuxStageDirectory(create: false);
                if (directory is null) return;
                using var active = LinuxOpenAtFile(directory, activeName);
                if (active is null)
                {
                    using var completed = LinuxOpenAtFile(directory, completedName);
                    if (completed is not null) EnsureLinuxRegularFile(completed);
                    // A visible completion or absence can follow a failed rename/unlink barrier.
                    SyncLinuxDirectory(directory);
                    return;
                }
                EnsureLinuxRegularFile(active);
                if (RandomAccess.GetLength(active) > ProjectedSceneJson.MaximumPayloadBytes) return;
                var activeBytes = await ReadBoundedHandleAsync(active, cancellationToken).ConfigureAwait(false);
                if (!ProjectedSceneStageSchemaReader.CanReclaim(activeBytes)) return;
                // The integrity ledger reads both names, so refuse a marker without content before it opens one.
                using (var marker = LinuxOpenAtFile(directory, completedName))
                    if (marker is not null) EnsureLinuxRegularFile(marker);
                using var integrity = RetainedIntegrityLedger.BeginPublication(
                    Path.Combine(_root, activeName), Path.Combine(_root, completedName), activeBytes);
                if (!TryRenameNoReplace(directory, activeName, completedName, out var exists))
                {
                    if (!exists) throw new IOException("Projected-scene completion marker could not be published.");
                    using var completed = LinuxOpenAtFile(directory, completedName)
                        ?? throw new IOException("Projected-scene completion marker disappeared.");
                    var completedBytes = await ReadBoundedHandleAsync(completed, cancellationToken).ConfigureAwait(false);
                    if (!activeBytes.AsSpan().SequenceEqual(completedBytes))
                        throw new InvalidDataException("Projected-scene completion marker conflicts with active evidence.");
                    _ = LinuxUnlink(directory, activeName);
                }
                SyncLinuxDirectory(directory);
                return;
            }

            var activePath = Path.Combine(_root, activeName);
            var completedPath = Path.Combine(_root, completedName);
            EnsureAncestorChainHasNoLinks(_root);
            if (!File.Exists(activePath))
            {
                if (File.Exists(completedPath)) EnsurePhysicalFile(completedPath);
                return;
            }
            var activeContent = await ReadBoundedFileAsync(activePath, cancellationToken, skipOversized: true).ConfigureAwait(false);
            if (activeContent is null || !ProjectedSceneStageSchemaReader.CanReclaim(activeContent)) return;
            try
            {
                RetainedFileMutations.Move(activePath, completedPath);
            }
            catch (IOException) when (File.Exists(completedPath))
            {
                EnsurePhysicalFile(completedPath);
                var completedBytes = await ReadBoundedFileAsync(completedPath, cancellationToken).ConfigureAwait(false);
                if (completedBytes is null || !activeContent.AsSpan().SequenceEqual(completedBytes))
                    throw new InvalidDataException("Projected-scene completion marker conflicts with active evidence.");
                RetainedFileMutations.Delete(activePath);
            }
            RawIngressFileStore.SyncDirectory(_root);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DeleteCompletedAsync(string stageKey, CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var name = $"{stageKey}.completed.json";
            if (OperatingSystem.IsLinux())
            {
                using var directory = OpenLinuxStageDirectory(create: false);
                if (directory is not null)
                {
                    using var completed = LinuxOpenAtFile(directory, name);
                    if (completed is not null)
                    {
                        EnsureLinuxRegularFile(completed);
                        if (!await ProjectedSceneStageSchemaReader.CanReclaimAsync(completed, cancellationToken).ConfigureAwait(false)) return;
                        using var integrity = RetainedIntegrityLedger.BeginDelete(Path.Combine(_root, name));
                        _ = LinuxUnlink(directory, name);
                        SyncLinuxDirectory(directory);
                        return;
                    }
                    SyncLinuxDirectory(directory);
                }
                return;
            }
            var path = Path.Combine(_root, name);
            EnsureAncestorChainHasNoLinks(_root);
            if (!File.Exists(path)) return;
            if (!await CanReclaimFileAsync(path, cancellationToken).ConfigureAwait(false)) return;
            RetainedFileMutations.Delete(path);
            RawIngressFileStore.SyncDirectory(_root);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The deletion lease and the durable node completion already make this stage reclaimable, as they do for a
    /// reconciliation pass. One integrity mutation replaces the marker publication and the marker deletion.
    /// </summary>
    public async ValueTask<bool> RemoveUnownedAsync(string stageKey, CancellationToken cancellationToken)
    {
        ValidateKey(stageKey, nameof(stageKey));
        if (OperatingSystem.IsLinux())
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var directory = OpenLinuxStageDirectory(create: false);
                if (directory is null) return true;
                using var completed = LinuxOpenAtFile(directory, $"{stageKey}.completed.json");
                if (completed is null)
                {
                    var name = $"{stageKey}.json";
                    using var active = LinuxOpenAtFile(directory, name);
                    if (active is not null)
                    {
                        EnsureLinuxRegularFile(active);
                        if (!await ProjectedSceneStageSchemaReader.CanReclaimAsync(active, cancellationToken).ConfigureAwait(false))
                            return false;
                        using var integrity = RetainedIntegrityLedger.BeginDelete(Path.Combine(_root, name));
                        _ = LinuxUnlink(directory, name);
                        SyncLinuxDirectory(directory);
                        return true;
                    }
                    // Absence can follow an unlink whose directory barrier failed.
                    SyncLinuxDirectory(directory);
                    return true;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        // An interrupted cleanup left a marker. Compare it with any active evidence before deleting either.
        await MarkCompletedAsync(stageKey, cancellationToken).ConfigureAwait(false);
        await DeleteCompletedAsync(stageKey, cancellationToken).ConfigureAwait(false);
        return false;
    }

    public async ValueTask<ProjectedSceneStageReconciliationResult> ReconcileAsync(
        IReadOnlySet<string> ownedStageKeys,
        CancellationToken cancellationToken,
        CancellationToken interruptionToken = default)
    {
        ArgumentNullException.ThrowIfNull(ownedStageKeys);
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, interruptionToken);
        var passToken = interruption.Token;
        await _gate.WaitAsync(passToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_root)) return new(0, 0, 0);
            EnsurePhysicalDirectory();
            const int hardGlobalMaximum = 65_536;
            var entries = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.Ordinal)
                .Take(hardGlobalMaximum + 1)
                .ToArray();
            var overflow = entries.Length > hardGlobalMaximum;
            if (overflow) entries = entries[..hardGlobalMaximum];
            if (entries.Length == 0)
            {
                WriteCursor(new ReconciliationCursor(null, 0));
                return new(0, 0, 0);
            }
            var cursor = ReadCursor();
            var remaining = cursor is { RemainingInspections: > 0 }
                ? cursor.RemainingInspections
                : entries.Length;
            var start = cursor?.LastName is null ? 0 : Array.FindIndex(entries, path =>
                string.CompareOrdinal(Path.GetFileName(path), cursor.LastName) > 0);
            if (start < 0) start = 0;
            var inspected = 0;
            var deleted = 0;
            var lastName = cursor?.LastName;
            var passLimit = Math.Min(_options.MaximumReconciliationEntries, remaining);
            for (var offset = 0; offset < entries.Length && inspected < passLimit; offset++)
            {
                var index = (start + offset) % entries.Length;
                cancellationToken.ThrowIfCancellationRequested();
                if (interruptionToken.IsCancellationRequested) break;
                var name = Path.GetFileName(entries[index]);
                lastName = name;
                inspected++;
                if (name.EndsWith(".tmp", StringComparison.Ordinal) && name.StartsWith('.'))
                {
                    DeleteEntry(name);
                    deleted++;
                    continue;
                }
                if (!name.EndsWith(".json", StringComparison.Ordinal)) continue;
                var completed = IsCompletedMarker(name);
                var stageKey = completed ? name[..^".completed.json".Length] : name[..^5];
                if (!completed && ownedStageKeys.Contains(stageKey))
                    continue;
                // Both unowned v1 evidence and debris are reclaimable. A future schema need not
                // deserialize or validate as a v1 stage, even under a completion marker name.
                if (!await CanReclaimFileAsync(entries[index], cancellationToken).ConfigureAwait(false)) continue;
                if (interruptionToken.IsCancellationRequested)
                {
                    // Retry this entry on resume. No physical mutation started.
                    inspected--;
                    lastName = offset == 0 ? cursor?.LastName : Path.GetFileName(entries[(start + offset - 1) % entries.Length]);
                    break;
                }
                DeleteEntry(name);
                deleted++;
            }
            remaining = Math.Max(0, remaining - inspected);
            WriteCursor(new ReconciliationCursor(lastName, remaining));
            var backlog = overflow && remaining == 0 ? 1 : remaining;
            return new(inspected, deleted, backlog);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<bool> CanReclaimFileAsync(string path, CancellationToken cancellationToken)
    {
        using var file = OpenStageFile(path);
        if (file is null) return false;
        if (OperatingSystem.IsLinux()) EnsureLinuxRegularFile(file);
        return await ProjectedSceneStageSchemaReader.CanReclaimAsync(file, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsCompletedMarker(string name)
    {
        const string suffix = ".completed.json";
        if (!name.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var key = name[..^suffix.Length];
        return key.Length == 64 && key.All(Uri.IsHexDigit);
    }

    private const int MaximumCursorBytes = 512;

    private ReconciliationCursor? ReadCursor()
    {
        try
        {
            if (!File.Exists(_cursorPath)) return null;
            EnsureAncestorChainHasNoLinks(Path.GetDirectoryName(_cursorPath)!);
            using var file = OperatingSystem.IsLinux()
                ? LinuxOpen(_cursorPath, LinuxFileFlags(), directory: false)
                : File.OpenHandle(_cursorPath);
            if (OperatingSystem.IsLinux() && !IsLinuxRegularFile(file)) return null;
            Span<byte> buffer = stackalloc byte[MaximumCursorBytes + 1];
            var length = RandomAccess.Read(file, buffer, 0);
            if (length is < 2 or > MaximumCursorBytes) return null;
            var cursor = JsonSerializer.Deserialize<ReconciliationCursor>(buffer[..length], SerializerOptions);
            return cursor is { RemainingInspections: >= 0 } &&
                (cursor.LastName is null || cursor.LastName.Length is > 0 and <= 128 && !cursor.LastName.Any(char.IsControl))
                ? cursor
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteCursor(ReconciliationCursor value)
    {
        var directory = Path.GetDirectoryName(_cursorPath)!;
        Directory.CreateDirectory(directory);
        EnsureAncestorChainHasNoLinks(directory);
        var temporary = $"{_cursorPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, SerializerOptions));
            RawIngressFileStore.SyncFile(_durableRoot, temporary);
            RetainedFileMutations.Move(temporary, _cursorPath, overwrite: true);
            RawIngressFileStore.SyncDirectory(directory);
        }
        finally
        {
            TryDeleteTemporaryPath(temporary);
        }
    }

    private sealed record ReconciliationCursor(string? LastName, int RemainingInspections);

    private static void TryDeleteTemporaryPath(string path)
    {
        try
        {
            RetainedFileMutations.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static byte[] Serialize(StagedProjectedSceneDocument document)
    {
        var started = CameraAgentWorkloadTelemetry.Start();
        var outcome = CameraAgentWorkloadTelemetry.Outcome.Failure;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                CaptureContractJson.Canonicalize(JsonSerializer.SerializeToElement(document, SerializerOptions)));
            CameraAgentWorkloadTelemetry.RecordSceneBytes(bytes.Length);
            outcome = CameraAgentWorkloadTelemetry.Outcome.Success;
            return bytes;
        }
        finally
        {
            CameraAgentWorkloadTelemetry.Record(started, CameraAgentWorkloadTelemetry.Operation.ProjectedSceneSerialization, outcome);
        }
    }

    private static string ComputeIdentity(StagedProjectedSceneDocument document) =>
        CaptureContractJson.ComputeCanonicalJsonSha256(JsonSerializer.SerializeToElement(
            document with { StageIdentitySha256 = string.Empty }, SerializerOptions));

    private static void ValidateSemanticIdentity(StagedProjectedSceneDocument document)
    {
        var semantic = document.Bind(
            ValidationSource,
            document.IntendedKind ?? ProjectedSceneKind.VirtualRenderAuthoritative);
        if (document.StageSceneIdentitySha256 is { } identity &&
            !string.Equals(identity, semantic.SceneIdentitySha256, StringComparison.Ordinal))
            throw new InvalidDataException("Projected-scene stage semantic identity is invalid.");
    }

    private string GetPath(string stageKey) => Path.Combine(_root, $"{stageKey}.json");

    private void EnsurePhysicalDirectory()
    {
        EnsureAncestorChainHasNoLinks(_root);
        Directory.CreateDirectory(_root);
        EnsureAncestorChainHasNoLinks(_root);
        RawIngressFileStore.SyncDirectoryHierarchy(_durableRoot, _root);
    }

    private static void EnsurePhysicalFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Projected-scene stage cannot be a link.");
    }

    private static void ValidateKey(string value, string parameterName = "sceneId")
    {
        if (value.Length != 64 || value.Any(static character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Stage and scene identities must be SHA-256 values.", parameterName);
    }

    internal static void EnsureAncestorChainHasNoLinks(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Projected-scene staging path cannot contain links.");
    }

    private SafeFileHandle? OpenStageFile(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                using var directory = OpenLinuxStageDirectory(create: false);
                return directory is null ? null : LinuxOpenAtFile(directory, Path.GetFileName(path));
            }
            EnsureAncestorChainHasNoLinks(Path.GetDirectoryName(path)!);
            EnsurePhysicalFile(path);
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async ValueTask<byte[]?> ReadBoundedFileAsync(
        string path, CancellationToken cancellationToken, bool skipOversized = false)
    {
        using var file = OpenStageFile(path);
        if (file is null) return null;
        if (skipOversized && RandomAccess.GetLength(file) > ProjectedSceneJson.MaximumPayloadBytes) return null;
        return await ReadBoundedHandleAsync(file, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<byte[]> ReadBoundedHandleAsync(SafeFileHandle handle, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux()) EnsureLinuxRegularFile(handle);
        var lengthValue = RandomAccess.GetLength(handle);
        if (lengthValue is < 1 or > ProjectedSceneJson.MaximumPayloadBytes)
            throw new InvalidDataException("Projected-scene stage exceeds its payload bound.");
        var length = checked((int)lengthValue);
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var offset = 0;
        while (offset < length)
        {
            var read = await RandomAccess.ReadAsync(handle, bytes.AsMemory(offset), offset, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Projected-scene stage ended during bounded read.");
            offset += read;
        }
        if (RandomAccess.GetLength(handle) != lengthValue)
            throw new InvalidDataException("Projected-scene stage changed while it was read.");
        return bytes;
    }

    private void DeleteEntry(string name)
    {
        if (OperatingSystem.IsLinux())
        {
            using var directory = OpenLinuxStageDirectory(create: false);
            if (directory is not null)
            {
                using var integrity = RetainedIntegrityLedger.BeginDelete(Path.Combine(_root, name));
                _ = LinuxUnlink(directory, name);
                SyncLinuxDirectory(directory);
            }
            return;
        }
        var path = Path.Combine(_root, name);
        EnsureAncestorChainHasNoLinks(Path.GetDirectoryName(path)!);
        EnsurePhysicalFile(path);
        RetainedFileMutations.Delete(path);
        RawIngressFileStore.SyncDirectory(_root);
    }

    private SafeFileHandle? OpenLinuxStageDirectory(bool create)
    {
        if (create) EnsurePhysicalDirectory();
        try
        {
            var root = LinuxOpenAbsoluteDirectoryComponents(_durableRoot);
            try
            {
                var staging = LinuxOpenAtDirectory(root, "staging");
                try
                {
                    return LinuxOpenAtDirectory(staging, "projected-scenes");
                }
                finally
                {
                    staging.Dispose();
                }
            }
            finally
            {
                root.Dispose();
            }
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static SafeFileHandle LinuxOpenDirectory(string path)
        => LinuxOpen(path, StagingOpenFlags.ReadOnly | LinuxDirectoryFlag() |
            LinuxNoFollowFlag() | StagingOpenFlags.CloseOnExec, directory: true);

    private static SafeFileHandle LinuxOpenAbsoluteDirectoryComponents(string path)
    {
        path = Path.GetFullPath(path);
        var current = LinuxOpenDirectory(Path.GetPathRoot(path)!);
        try
        {
            foreach (var component in path[Path.GetPathRoot(path)!.Length..]
                         .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                var next = LinuxOpenAtDirectory(current, component);
                current.Dispose();
                current = next;
            }
            var result = current;
            current = null!;
            return result;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private void SyncLinuxDirectory(SafeFileHandle directory)
    {
        var synced = false;
        try
        {
            BeforeDirectorySyncForTest?.Invoke(_root);
            CameraAgentFileSystem.SyncDirectory(directory, _root);
            synced = true;
        }
        finally
        {
            // Power loss can still revert the change. Leave its integrity intent pending, so that recovery
            // accepts either outcome instead of expecting the one seen here.
            if (!synced) RetainedIntegrityLedger.AbandonCurrentMutation();
        }
    }

    private static SafeFileHandle LinuxOpenAtDirectory(SafeFileHandle parent, string name)
        => LinuxOpenAt(parent, name, StagingOpenFlags.ReadOnly | LinuxDirectoryFlag() |
            LinuxNoFollowFlag() | StagingOpenFlags.CloseOnExec, directory: true)!;

    private static StagingOpenFlags LinuxDirectoryFlag()
        => (StagingOpenFlags)HVO.SkyMonitor.LocalFiles.LinuxOpenFlags.Directory;

    private static StagingOpenFlags LinuxNoFollowFlag()
        => (StagingOpenFlags)HVO.SkyMonitor.LocalFiles.LinuxOpenFlags.NoFollow;

    // Opening a FIFO that has no writer blocks without O_NONBLOCK. The regular-file check runs only after the open
    // returns, and the caller can hold the lifecycle lease. The flag does not change reads of a regular file.
    private static StagingOpenFlags LinuxFileFlags()
        => StagingOpenFlags.ReadOnly | LinuxNoFollowFlag() | StagingOpenFlags.CloseOnExec |
            (StagingOpenFlags)HVO.SkyMonitor.LocalFiles.LinuxOpenFlags.NonBlock;

    private static SafeFileHandle? LinuxOpenAtFile(SafeFileHandle parent, string name)
        => LinuxOpenAt(parent, name, LinuxFileFlags(), directory: false);

    private async ValueTask PublishLinuxAsync(
        string temporaryName,
        string finalName,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var directory = OpenLinuxStageDirectory(create: true)!;
        var published = false;
        SafeFileHandle temporary = LinuxOpenAt(
            directory,
            temporaryName,
            StagingOpenFlags.WriteOnly | StagingOpenFlags.Create | StagingOpenFlags.Exclusive |
                LinuxNoFollowFlag() | StagingOpenFlags.CloseOnExec,
            directory: false,
            mode: 0x180)
            ?? throw new IOException("Projected-scene temporary stage could not be created.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RandomAccess.Write(temporary, bytes, 0);
            CameraAgentFileSystem.FlushFile(temporary, temporaryName);
            temporary.Dispose();
            if (!TryRenameNoReplace(directory, temporaryName, finalName, out var exists))
            {
                if (!exists)
                    throw new IOException("Projected-scene stage could not be published safely.");
                using var existing = LinuxOpenAtFile(directory, finalName)
                    ?? throw new IOException("Projected-scene stage disappeared during conflict authentication.");
                var existingBytes = await ReadBoundedHandleAsync(existing, cancellationToken).ConfigureAwait(false);
                if (!existingBytes.AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("Projected-scene stage conflicts with existing capture geometry.");
            }
            else
            {
                published = true;
            }
            SyncLinuxDirectory(directory);
        }
        catch
        {
            if (published)
            {
                try
                {
                    _ = LinuxUnlink(directory, finalName);
                    SyncLinuxDirectory(directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Reconciliation removes a published stage when rollback durability cannot be confirmed.
                }
            }
            throw;
        }
        finally
        {
            temporary.Dispose();
            try
            {
                _ = LinuxUnlink(directory, temporaryName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The primary publication failure or cancellation remains authoritative; reconciliation removes the temp.
            }
        }
    }

    private static SafeFileHandle LinuxOpen(string path, StagingOpenFlags flags, bool directory)
    {
        var descriptor = Open(path, (int)flags);
        if (descriptor >= 0) return new SafeFileHandle((nint)descriptor, ownsHandle: true);
        throw LinuxOpenException(directory);
    }

    private static SafeFileHandle? LinuxOpenAt(
        SafeFileHandle parent,
        string name,
        StagingOpenFlags flags,
        bool directory,
        int mode = 0)
    {
        var descriptor = OpenAt(parent, name, (int)flags, mode);
        if (descriptor >= 0) return new SafeFileHandle((nint)descriptor, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        if (!directory && error == 2) return null;
        throw LinuxOpenException(directory, error);
    }

    private static Exception LinuxOpenException(bool directory, int? error = null)
    {
        var nativeError = error ?? Marshal.GetLastPInvokeError();
        return nativeError == 2
            ? new DirectoryNotFoundException("Projected-scene staging directory is unavailable.")
            : nativeError is 40 or 20
                ? new UnauthorizedAccessException("Projected-scene staging path contains a link or non-directory component.")
                : new IOException("Projected-scene staging evidence could not be opened safely.", new Win32Exception(nativeError));
    }

    private static void EnsureLinuxRegularFile(SafeFileHandle handle)
    {
        if (!IsLinuxRegularFile(handle))
            throw new InvalidDataException("Projected-scene stage is not a regular file.");
    }

    private static bool IsLinuxRegularFile(SafeFileHandle handle)
        => StatX(handle, string.Empty, 0x1000, 0x1, out var stat) == 0 && (stat.Mode & 0xF000) == 0x8000;

    private bool LinuxUnlink(SafeFileHandle directory, string name)
    {
        BeforeUnlinkForTest?.Invoke(name);
        if (UnlinkAt(directory, name, 0) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == 2) return false;
        throw new IOException("Projected-scene stage could not be removed safely.", new Win32Exception(error));
    }

    private bool TryRenameNoReplace(
        SafeFileHandle directory,
        string temporaryName,
        string finalName,
        out bool exists)
    {
        const uint renameNoReplace = 1;
        int result;
        try
        {
            if (UseLinkFallbackForTest?.Invoke() == true) throw new EntryPointNotFoundException();
            result = RenameAt2(directory, temporaryName, directory, finalName, renameNoReplace);
        }
        catch (EntryPointNotFoundException)
        {
            result = -1;
            Marshal.SetLastPInvokeError(38);
        }
        if (result == 0)
        {
            exists = false;
            return true;
        }
        var error = Marshal.GetLastPInvokeError();
        if (error == 17)
        {
            exists = true;
            return false;
        }
        if (error is not (38 or 22 or 95))
            throw new IOException("Projected-scene no-replace publication failed.", new Win32Exception(error));
        if (LinkAt(directory, temporaryName, directory, finalName, 0) == 0)
        {
            var unlinked = false;
            try
            {
                _ = LinuxUnlink(directory, temporaryName);
                unlinked = true;
            }
            finally
            {
                // The new name is visible but not durable, and the caller never reaches its directory sync.
                if (!unlinked) RetainedIntegrityLedger.AbandonCurrentMutation();
            }
            exists = false;
            return true;
        }
        error = Marshal.GetLastPInvokeError();
        if (error == 17)
        {
            exists = true;
            return false;
        }
        throw new IOException("Projected-scene no-replace fallback failed.", new Win32Exception(error));
    }

    [Flags]
    private enum StagingOpenFlags
    {
        ReadOnly = 0,
        WriteOnly = 1,
        Create = 0x40,
        Exclusive = 0x80,
        CloseOnExec = 0x80000
    }

    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct LinuxStatX
    {
        public uint Mask;
        public uint BlockSize;
        public ulong Attributes;
        public uint LinkCount;
        public uint UserId;
        public uint GroupId;
        public ushort Mode;
    }

#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "openat", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, string path, int flags, int mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "unlinkat", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "renameat2", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int RenameAt2(
        SafeFileHandle oldDirectory,
        string oldPath,
        SafeFileHandle newDirectory,
        string newPath,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "linkat", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int LinkAt(
        SafeFileHandle oldDirectory,
        string oldPath,
        SafeFileHandle newDirectory,
        string newPath,
        int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "statx", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int StatX(SafeFileHandle directory, string path, int flags, uint mask, out LinuxStatX stat);
#pragma warning restore SYSLIB1054

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // A reconciliation pass or capture can still be running when the container disposes this store.
    public void Dispose() => _gate.Dispose();
}
