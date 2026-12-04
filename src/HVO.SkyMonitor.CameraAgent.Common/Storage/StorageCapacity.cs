using System.Collections.Concurrent;

namespace HVO.SkyMonitor.CameraAgent.Common.Storage;

public readonly record struct StorageCapacity(long TotalBytes, long AvailableBytes)
{
    public double AvailablePercent => 100d * AvailableBytes / TotalBytes;

    internal bool IsCriticallyLow => AvailablePercent < 5.0;
}

public interface IStorageCapacityProvider
{
    StorageCapacity GetCapacity(string storageRoot);
}

public sealed class FileSystemStorageCapacityProvider : IStorageCapacityProvider
{
    public StorageCapacity GetCapacity(string storageRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        var path = Path.GetFullPath(storageRoot);
        while (!Directory.Exists(path))
        {
            path = Path.GetDirectoryName(path)
                ?? throw new IOException($"No existing parent exists for storage root '{storageRoot}'.");
        }
        path = ResolvePhysicalPath(path);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var drive = DriveInfo.GetDrives()
            .Where(candidate => candidate.IsReady && IsWithinRoot(path, candidate.RootDirectory.FullName, comparison))
            .OrderByDescending(candidate => candidate.RootDirectory.FullName.Length)
            .FirstOrDefault()
            ?? throw new IOException($"No mounted filesystem exists for '{storageRoot}'.");
        if (!drive.IsReady || drive.TotalSize <= 0)
        {
            throw new IOException($"Filesystem capacity is unavailable for '{storageRoot}'.");
        }
        return new StorageCapacity(drive.TotalSize, drive.AvailableFreeSpace);
    }

    private static bool IsWithinRoot(string path, string root, StringComparison comparison)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        root = Path.TrimEndingDirectorySeparator(root);
        if (path.Equals(root, comparison))
        {
            return true;
        }
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, comparison);
    }

    private static string ResolvePhysicalPath(string path)
    {
        var root = Path.GetPathRoot(path) ?? throw new IOException($"No filesystem root exists for '{path}'.");
        var current = root;
        foreach (var segment in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            current = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        }
        return Path.GetFullPath(current);
    }
}

public sealed record StoragePressureSnapshot(
    string StorageRoot,
    StorageCapacity Capacity,
    bool IsUnderPressure,
    int EffectiveRetentionDays,
    DateTimeOffset EvaluatedUtc,
    string? ProbeFailure = null);

public sealed class StoragePressureState
{
    private readonly ConcurrentDictionary<string, StoragePressureSnapshot> _snapshots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IReadOnlyCollection<StoragePressureSnapshot> Snapshots => _snapshots.Values.ToArray();

    public StoragePressureSnapshot? Get(string storageRoot)
        => _snapshots.TryGetValue(StorageRootIdentity.Key(storageRoot), out var value) ? value : null;

    internal void Set(StoragePressureSnapshot snapshot) => _snapshots[StorageRootIdentity.Key(snapshot.StorageRoot)] = snapshot;
}

/// <summary>
/// Per-root barrier between processing publications and exclusive storage lifecycle changes.
/// Shared operations hold the barrier from publication preparation through the durable commit.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Canonical root gates live for the process and must not be disposed by individual callers.")]
internal sealed class StorageLifecycleLock
{
    private static readonly ConcurrentDictionary<string, StorageLifecycleLock> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // An exclusive waiter closes the turnstile before draining existing shared owners.
    // New publications cannot starve maintenance or enter while maintenance owns the root.
    private readonly SemaphoreSlim _turnstile = new(1, 1);
    private readonly object _sharedState = new();
    private int _sharedOwners;
    private TaskCompletionSource? _drained;

    internal static StorageLifecycleLock ForRoot(string storageRoot)
        => Gates.GetOrAdd(StorageRootIdentity.Key(storageRoot), static _ => new StorageLifecycleLock());

    internal async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        await _turnstile.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Task drained;
            lock (_sharedState)
            {
                if (_sharedOwners == 0) return;
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = _drained.Task;
            }
            await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_sharedState) _drained = null;
            _turnstile.Release();
            throw;
        }
    }

    // Retention uses a zero-timeout acquisition while it owns the raw ingress lock.
    internal async ValueTask<bool> WaitAsync(int millisecondsTimeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(millisecondsTimeout, 0);
        if (!await _turnstile.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        lock (_sharedState)
        {
            if (_sharedOwners == 0) return true;
        }
        _turnstile.Release();
        return false;
    }

    internal void Release() => _turnstile.Release();

    internal async ValueTask WaitSharedAsync(CancellationToken cancellationToken)
    {
        await _turnstile.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sharedState) _sharedOwners++;
        _turnstile.Release();
    }

    internal void ReleaseShared()
    {
        lock (_sharedState)
        {
            if (--_sharedOwners != 0) return;
            _drained?.SetResult();
            _drained = null;
        }
    }

    internal static ValueTask WaitAsync(
        StorageLifecycleLock gate, string caller, Microsoft.Extensions.Logging.ILogger? logger,
        CancellationToken cancellationToken, TimeProvider? timeProvider = null)
        => gate.WaitWithTelemetryAsync(caller, logger, shared: false, timeProvider, cancellationToken);

    internal ValueTask WaitSharedAsync(string caller, Microsoft.Extensions.Logging.ILogger? logger,
        CancellationToken cancellationToken)
        => WaitWithTelemetryAsync(caller, logger, shared: true, null, cancellationToken);

    private async ValueTask WaitWithTelemetryAsync(string caller, Microsoft.Extensions.Logging.ILogger? logger,
        bool shared, TimeProvider? timeProvider, CancellationToken cancellationToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        try
        {
            if (shared) await WaitSharedAsync(cancellationToken).ConfigureAwait(false);
            else await WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StorageLifecycleTelemetry.Record(caller, clock.GetElapsedTime(started), logger, acquired: false);
            throw;
        }
        // Only an acquired gate owns a release, including when an observer throws.
        try { StorageLifecycleTelemetry.Record(caller, clock.GetElapsedTime(started), logger); }
        catch
        {
            if (shared) ReleaseShared();
            else Release();
            throw;
        }
    }
}

/// <summary>
/// Per-root lifecycle lock serializing raw-ingress accept, recovery binding, lane/journal maintenance, calibration
/// publication, transient journal mutation, retention, and processing graph activation/rollback/staging.
/// </summary>
/// <remarks>
/// Lock order (outermost first) for every site that holds more than one lock:
/// <list type="number">
/// <item><description><c>RawCaptureIngress._acceptGate</c> (accept path only) or
/// <c>RawCaptureIngress._initializeGate</c> (initialization and audited evidence release); the two are never held together.</description></item>
/// <item><description><see cref="RawIngressLifecycleLock"/> for the storage root.</description></item>
/// <item><description><see cref="StorageLifecycleLock"/> for the same root (retention acquires it under the
/// raw-ingress lifecycle lock).</description></item>
/// <item><description><c>ProcessingGraphOperationsCoordinator._configurationGate</c> (configured-basic refresh),
/// acquired under the lifecycle lock by raw-ingress accept and recovery binding via
/// <c>PrepareLiveExecutionAsync</c>.</description></item>
/// </list>
/// Sites that hold only the lifecycle lock: <c>SqliteCaptureLaneStore</c>, <c>CalibrationArtifactPublisher</c>,
/// <c>SqliteCalibrationLibraryStore</c>, <c>SqliteTransientCandidateJournal</c>, <c>SqliteTransientRuntimeStore</c>,
/// <c>SiloRetentionWorker</c>, and <c>ProcessingGraphOperationsCoordinator</c> activation, rollback, and
/// staging. Sites that hold only the configuration gate: <c>CaptureDistributionService</c> configured-basic refresh.
/// The configuration gate must never be held while waiting for the lifecycle lock.
/// Retention initializes raw ingress before acquiring the lifecycle lock and reads its holds under that lock without
/// recursively initializing. Its production processing-hold composite likewise uses an explicit non-initializing
/// calibration-library read while the lifecycle lock is owned.
/// </remarks>
internal static class RawIngressLifecycleLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static SemaphoreSlim ForRoot(string storageRoot)
        => Gates.GetOrAdd(StorageRootIdentity.Key(storageRoot), static _ => new SemaphoreSlim(1, 1));
}
