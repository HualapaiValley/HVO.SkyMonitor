using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed record SiloCachedObject(string State, Stream? Content = null, bool Reused = false);

/// <summary>Scratch belongs to the locked instance State root. Transfers and cleanup share a gate, separate from publication.</summary>
internal sealed class SiloRestoreCache(PhysicalRoot root, long maximumBytes, TimeSpan maximumAge, ISiloDiskBudget budget,
    ISiloObjectLeases leases, TimeProvider clock, TimeProvider? transferClock = null) : IDisposable
{
    private const string DirectoryName = "restore-cache";
    private const int MaximumEntries = 4096;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(4);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly SortedSet<(DateTimeOffset CreatedUtc, string Name)> _byAge = new(
        Comparer<(DateTimeOffset CreatedUtc, string Name)>.Create(static (left, right) =>
        {
            var comparison = left.CreatedUtc.CompareTo(right.CreatedUtc);
            return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Name, right.Name);
        }));
    private readonly Dictionary<string, int> _readers = new(StringComparer.Ordinal);
    private bool _initialized;
    private long _bytes;

    internal long UsedBytes => Interlocked.Read(ref _bytes);

    private sealed record CacheEntry(long Bytes, DateTimeOffset CreatedUtc);

    internal async ValueTask<SiloCachedObject> FetchAsync(ISiloObjectStore store, SiloExactLocator locator, long length, string sha,
        Func<CancellationToken, ValueTask<bool>> remainsEligible, CancellationToken cancellationToken)
    {
        if (length > maximumBytes) return new("cache-limit");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = new CancellationTokenSource(TransferTimeout, transferClock ?? TimeProvider.System);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                return await FetchLockedAsync(store, locator, length, sha, remainsEligible, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new(SiloDisposition.TemporarilyUnavailable);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new(exception is FileSystemFaultException { Kind: FileSystemFaultKind.NoSpace } ? "space-unavailable" : "cache-unavailable");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Leasing one unique version per transfer bounds disk and retention interference when the request spans a week.
    private async ValueTask<SiloCachedObject> FetchLockedAsync(ISiloObjectStore store, SiloExactLocator locator, long length, string sha,
        Func<CancellationToken, ValueTask<bool>> remainsEligible, CancellationToken token)
    {
        var directory = root.Resolve(DirectoryName);
        Initialize(directory, token);
        var name = SiloHash.Sha256(SiloJson.Serialize(new { locator, length, sha })) + ".blob";
        Trim(directory, 0, 0, token);
        var lease = await leases.TryAcquireAsync([locator], LeaseDuration, token).ConfigureAwait(false);
        if (lease is null) return new("availability-changed");
        SiloCachedObject? result = null;
        try
        {
            try
            {
                result = await FetchUnderLeaseAsync(store, locator, length, sha, remainsEligible, directory, name, lease, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                await leases.ReleaseAsync(lease, CancellationToken.None).ConfigureAwait(false);
            }
            return result;
        }
        catch
        {
            if (result?.Content is { } stream)
                await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "The cache read lease owns the file stream returned to the caller.")]
    private async ValueTask<SiloCachedObject> FetchUnderLeaseAsync(ISiloObjectStore store, SiloExactLocator locator,
        long length, string sha, Func<CancellationToken, ValueTask<bool>> remainsEligible, string directory, string name,
        SiloObjectLease lease, CancellationToken token)
    {
        if (!await RevalidateAsync(lease, remainsEligible, token).ConfigureAwait(false))
            return new("availability-changed");

        if (_entries.TryGetValue(name, out var entry))
        {
            var stream = await OpenVerifiedAsync(directory, name, length, sha, token).ConfigureAwait(false);
            if (stream is not null)
            {
                using var owner = new PendingRead(stream);
                if (!await RevalidateAsync(lease, remainsEligible, token).ConfigureAwait(false))
                    return new("availability-changed");
                if (clock.GetUtcNow() - entry.CreatedUtc < maximumAge || IsPinned(name))
                {
                    using var reuseSpace = budget.TryReserve(SiloSpacePurpose.Restore, 0);
                    if (reuseSpace is null) return new("space-unavailable");
                    return new(SiloDisposition.Verified, Pin(name, owner.Take()), Reused: true);
                }
            }
            if (!Remove(directory, name)) return new("cache-in-use");
        }

        if (!Trim(directory, length, 1, token)) return new("cache-limit");
        const long blockSize = 4096;
        var physical = length >= long.MaxValue - blockSize ? long.MaxValue : (length / blockSize + 1) * blockSize;
        var temporary = root.Resolve(Path.Combine(DirectoryName, name + "." + Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            using (var space = budget.TryReserve(SiloSpacePurpose.Restore, physical))
            {
                if (space is null) return new("space-unavailable");
                if (!await RevalidateAsync(lease, remainsEligible, token).ConfigureAwait(false))
                    return new("availability-changed");

                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 64 * 1024,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var output = new FileStream(temporary, options);
                await using (output.ConfigureAwait(false))
                {
                    var proof = await SiloVerifier.CopyVerifiedAsync(store, locator, length, sha, clock, output, token).ConfigureAwait(false);
                    if (proof.Status != SiloProbeStatus.Verified)
                        return new(proof.Status switch
                        {
                            SiloProbeStatus.Absent => SiloDisposition.Missing,
                            SiloProbeStatus.Damaged => "integrity-failed",
                            _ => SiloDisposition.TemporarilyUnavailable
                        });
                    await output.FlushAsync(token).ConfigureAwait(false);
                    DurableSync.File(output.SafeFileHandle, temporary);
                }
            }
            // The synced file is now reflected in physical headroom.
            using var recheck = budget.TryReserve(SiloSpacePurpose.Restore, 0);
            if (recheck is null) return new("space-unavailable");
            if (!await RevalidateAsync(lease, remainsEligible, token).ConfigureAwait(false))
                return new("availability-changed");
            token.ThrowIfCancellationRequested();
            var created = clock.GetUtcNow();
            File.SetLastWriteTimeUtc(temporary, created.UtcDateTime);
            AtomicPublisher.PublishPrepared(root, temporary, root.Resolve(Path.Combine(DirectoryName, name)), PublishMode.CreateNew);
            Add(name, length, created);
            DurableSync.Directory(directory);
            using var owner = new PendingRead(Open(directory, name));
            return new(SiloDisposition.Verified, Pin(name, owner.Take()));
        }
        finally
        {
            if (File.Exists(temporary))
            {
                root.Verify(temporary, "restore-cleanup");
                File.Delete(temporary);
            }
        }
    }

    private async ValueTask<bool> RevalidateAsync(SiloObjectLease lease, Func<CancellationToken, ValueTask<bool>> remainsEligible,
        CancellationToken token) =>
        await leases.RevalidateAsync(lease, token).ConfigureAwait(false) && await remainsEligible(token).ConfigureAwait(false);

    private static FileStream Open(string directory, string name)
    {
        using var confined = new ConfinedReadDirectory(directory);
        return confined.OpenRead(name);
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "A successful read transfers ownership to the caller.")]
    private static async ValueTask<FileStream?> OpenVerifiedAsync(string directory, string name, long length, string sha,
        CancellationToken token)
    {
        try
        {
            using var owner = new PendingRead(Open(directory, name));
            var stream = owner.Stream;
            if (stream.Length != length ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != sha || stream.Length != length)
                return null;
            stream.Position = 0;
            return owner.Take();
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal bool Clean(CancellationToken token)
    {
        if (!_gate.Wait(0, token)) return false;
        try
        {
            var directory = root.Resolve(DirectoryName);
            if (!Directory.Exists(directory)) return false;
            Initialize(directory, token);
            var before = _entries.Count;
            Trim(directory, 0, 0, token);
            return CleanupPartials(directory, token) || before != _entries.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Initialize(string directory, CancellationToken token)
    {
        if (_initialized) return;
        AtomicPublisher.EnsureDirectory(root, directory);
        _entries.Clear();
        _byAge.Clear();
        _bytes = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            var name = file.Name;
            if (name.Length != 69 || name.AsSpan(64, 5) is not ".blob" || !SiloHash.IsValid(name[..64]) ||
                file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            root.Verify(path, "restore-inventory");
            using var opened = Open(directory, name);
            Add(name, opened.Length, file.LastWriteTimeUtc);
        }
        CleanupPartials(directory, token);
        DurableSync.Directory(directory);
        _initialized = true;
    }

    private bool CleanupPartials(string directory, CancellationToken token)
    {
        var removed = false;
        foreach (var path in Directory.EnumerateFiles(directory, "*.blob.*.tmp"))
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            var name = file.Name;
            if (name.Length != 106 || !SiloHash.IsValid(name[..64]) || name[69] != '.' ||
                !Guid.TryParseExact(name.AsSpan(70, 32), "N", out _) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            // The instance lock excludes a prior process and the cache gate excludes a live transfer.
            root.Verify(path, "restore-partial-cleanup");
            using var opened = Open(directory, name);
            File.Delete(path);
            removed = true;
        }
        if (removed) DurableSync.Directory(directory);
        return removed;
    }

    private bool Trim(string directory, long bytes, int entries, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var changed = false;
        while (_byAge.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var needsRoom = _bytes > maximumBytes - bytes || _entries.Count > MaximumEntries - entries;
            string? victim = null;
            lock (_readers)
            {
                foreach (var (created, name) in _byAge)
                {
                    if (!needsRoom && now - created < maximumAge) break;
                    if (_readers.ContainsKey(name)) continue;
                    victim = name;
                    break;
                }
            }
            if (victim is null) break;
            changed |= Remove(directory, victim);
        }
        if (changed) DurableSync.Directory(directory);
        return _bytes <= maximumBytes - bytes && _entries.Count <= MaximumEntries - entries;
    }

    private bool Remove(string directory, string name)
    {
        lock (_readers)
        {
            if (_readers.ContainsKey(name)) return false;
            var path = Path.Combine(directory, name);
            root.Verify(path, "restore-evict");
            File.Delete(path);
            var entry = _entries[name];
            _bytes -= entry.Bytes;
            _byAge.Remove((entry.CreatedUtc, name));
            _entries.Remove(name);
            return true;
        }
    }

    private bool IsPinned(string name)
    {
        lock (_readers) return _readers.ContainsKey(name);
    }

    private void Add(string name, long length, DateTimeOffset created)
    {
        _bytes = checked(_bytes + length);
        _entries.Add(name, new(length, created));
        _byAge.Add((created, name));
    }

    private CachedRead Pin(string name, FileStream stream)
    {
        lock (_readers) _readers[name] = _readers.GetValueOrDefault(name) + 1;
        return new CachedRead(stream, () =>
        {
            lock (_readers)
            {
                if (_readers[name] == 1) _readers.Remove(name);
                else _readers[name]--;
            }
        });
    }

    public void Dispose() => _gate.Dispose();

    private sealed class PendingRead(FileStream stream) : IDisposable
    {
        private FileStream? _stream = stream;
        public FileStream Stream => _stream!;
        public FileStream Take() => Interlocked.Exchange(ref _stream, null)!;
        public void Dispose() => _stream?.Dispose();
    }

    private sealed class CachedRead(FileStream stream, Action release) : Stream
    {
        private Action? _release = release;

        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => stream.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => stream.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            stream.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _release, null) is { } complete)
            {
                try { stream.Dispose(); }
                finally { complete(); }
            }
            base.Dispose(disposing);
        }
    }
}
