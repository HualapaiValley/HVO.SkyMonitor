using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Object keys of the instance bucket (#1965 4.3). Zero-padded so lexical order is journal order.</summary>
internal static class SiloObjectNamespace
{
    public const string JournalPrefix = "j/";
    public const string CheckpointPrefix = "c/";
    private const long LastSequence = 999_999_999_999;

    public static string PayloadKey(SiloRetentionClass retentionClass, string sha256)
    {
        SiloHash.Require(sha256, nameof(sha256));
        var prefix = retentionClass switch
        {
            SiloRetentionClass.Full => "p/full/",
            SiloRetentionClass.Display => "p/display/",
            SiloRetentionClass.Metadata => "p/meta/",
            _ => throw new ArgumentOutOfRangeException(nameof(retentionClass))
        };
        return string.Concat(prefix, sha256.AsSpan(0, 2), "/", sha256);
    }

    /// <summary>
    /// The namespace of one logical group revision's manifests, partitioned by the group's UTC anchor (#1965 4.3). Each
    /// physical manifest lies directly beneath it under its own exact digest.
    /// </summary>
    public static string ManifestRevisionPrefix(DateTimeOffset anchorUtc, string groupId, string revisionId)
    {
        SiloText.RequireToken(groupId, nameof(groupId), 128);
        SiloText.RequireToken(revisionId, nameof(revisionId), 128);
        var utc = anchorUtc.UtcDateTime;
        return string.Create(CultureInfo.InvariantCulture, $"m/{utc:yyyy}/{utc:MM}/{utc:dd}/{groupId}/{revisionId}/");
    }

    /// <summary>
    /// The immutable physical key of one exact manifest of a logical group revision. The key is fixed by the manifest's
    /// own SHA-256, so a manifest rebuilt before P3 with different bytes never contends for the key of one it supersedes,
    /// and a retry of the same bytes always targets the same key.
    /// </summary>
    public static string ManifestKey(DateTimeOffset anchorUtc, string groupId, string revisionId, string manifestSha256)
    {
        SiloHash.Require(manifestSha256, nameof(manifestSha256));
        return string.Concat(ManifestRevisionPrefix(anchorUtc, groupId, revisionId), manifestSha256, ".json");
    }

    public static string SegmentKey(SiloJournalPosition position) =>
        PositionKey(JournalPrefix, position);

    public static string LastSegmentKey(long generation) => SegmentKey(new(generation, LastSequence));

    public static string CheckpointKey(SiloJournalPosition covers) =>
        PositionKey(CheckpointPrefix, covers);

    public static bool TryParseSegmentKey(string key, out SiloJournalPosition position) =>
        TryParsePositionKey(JournalPrefix, key, out position);

    public static bool TryParseCheckpointKey(string key, out SiloJournalPosition position) =>
        TryParsePositionKey(CheckpointPrefix, key, out position);

    private static string PositionKey(string prefix, SiloJournalPosition position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position.Generation, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position.Generation, 999_999);
        ArgumentOutOfRangeException.ThrowIfLessThan(position.Sequence, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position.Sequence, LastSequence);
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}g{position.Generation:D6}/{position.Sequence:D12}.json");
    }

    private static bool TryParsePositionKey(string prefix, string key, out SiloJournalPosition position)
    {
        position = default;
        // <prefix>gNNNNNN/NNNNNNNNNNNN.json
        if (key.Length != prefix.Length + 1 + 6 + 1 + 12 + 5 || !key.StartsWith(prefix, StringComparison.Ordinal) ||
            key[prefix.Length] != 'g' || key[prefix.Length + 7] != '/' || !key.EndsWith(".json", StringComparison.Ordinal))
        {
            return false;
        }
        if (!long.TryParse(key.AsSpan(prefix.Length + 1, 6), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            !long.TryParse(key.AsSpan(prefix.Length + 8, 12), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
            generation < 1 || sequence < 1)
        {
            return false;
        }
        position = new(generation, sequence);
        return true;
    }
}

/// <summary>
/// Stable object headers written once at creation. They identify and help diagnose an object, but they are stored
/// metadata: they never prove bytes (#1965 F13). Frequently updated processing metadata is never published as headers.
/// </summary>
internal static class SiloObjectHeaders
{
    /// <summary>Hex SHA-256 of the exact bytes, beside the supplied S3 checksum (<c>x-amz-checksum-sha256</c>).</summary>
    public const string Sha256 = "hvo-sha256";
    public const string Format = "hvo-format";
    public const string Binding = "hvo-binding";
}

/// <summary>A qualified store's identity. Persistence qualification is a property of the store's profile (#1965 5.2).</summary>
internal sealed record SiloStoreDescriptor(string StoreId, string Bucket, SiloStoreClass StoreClass, SiloRetrieval Retrieval, bool PersistenceQualified);

internal sealed record SiloPutRequest(
    string Key,
    long Length,
    string Sha256,
    Func<CancellationToken, ValueTask<Stream>> OpenContent,
    IReadOnlyDictionary<string, string> Metadata,
    string? PayloadMediaType = null);

/// <summary>The store refused a write whose bytes did not match the supplied checksum; nothing was created.</summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Internal Silo exception; every instance carries the evidence its handlers need.")]
internal sealed class SiloChecksumRejectedException(string key)
    : IOException($"The store refused {key}: its bytes do not match the supplied SHA-256 checksum.")
{
    public string Key { get; } = key;
}

/// <summary><c>Created</c> with the new version ID, or not created because the key already has a current version.</summary>
internal sealed record SiloPutResult(bool Created, string? VersionId);

internal enum SiloOpenStatus { Found, NoSuchVersion, NoSuchKey }

internal sealed class SiloOpenResult(SiloOpenStatus status, Stream? content) : IDisposable, IAsyncDisposable
{
    public SiloOpenStatus Status { get; } = status;
    public Stream? Content { get; } = content;

    public void Dispose() => Content?.Dispose();

    public ValueTask DisposeAsync() => Content?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// The narrow seam to one versioned bucket. #1966 binds the stock Silo; tests bind a generated local fixture.
/// Every failure to reach the store, including a timeout, is a <see cref="SiloStoreUnavailableException"/>.
/// </summary>
internal interface ISiloObjectStore
{
    SiloStoreDescriptor Descriptor { get; }

    /// <summary>
    /// Create the key once (<c>If-None-Match: *</c>) with the supplied SHA-256 checksum. An existing current version is
    /// reported, never replaced.
    /// </summary>
    ValueTask<SiloPutResult> PutCreateOnlyAsync(SiloPutRequest request, CancellationToken cancellationToken);

    /// <summary>GET one exact version. Its bytes prove nothing until the caller hashes them.</summary>
    ValueTask<SiloOpenResult> OpenVersionAsync(string key, string versionId, CancellationToken cancellationToken);

    /// <summary>Locate the key's current version ID (a HEAD); null when the key has none. Never proof of bytes.</summary>
    ValueTask<string?> LocateCurrentVersionAsync(string key, CancellationToken cancellationToken);

    /// <summary>Keys under a prefix in ascending ordinal order, strictly after <paramref name="startAfter"/> when given.</summary>
    IAsyncEnumerable<string> ListKeysAsync(string prefix, string? startAfter, CancellationToken cancellationToken);
}

/// <summary>Exact-version size or authenticated absence, without consuming a payload.</summary>
internal interface ISiloVersionMetadata
{
    ValueTask<long?> ReadVersionLengthAsync(string key, string versionId, CancellationToken cancellationToken);
}

/// <summary>The stores a catalog may read: its own local store first, then any archive or colder stores.</summary>
internal sealed class SiloStoreSet
{
    private readonly Dictionary<(string, string), ISiloObjectStore> _stores = new();

    public SiloStoreSet(ISiloObjectStore local, params IEnumerable<ISiloObjectStore> others)
    {
        ArgumentNullException.ThrowIfNull(local);
        Local = local;
        Add(local);
        foreach (var store in others)
        {
            Add(store);
        }
    }

    public ISiloObjectStore Local { get; }

    public IEnumerable<ISiloObjectStore> All => _stores.Values;

    public bool TryResolve(string storeId, string bucket, out ISiloObjectStore store) =>
        _stores.TryGetValue((storeId, bucket), out store!);

    private void Add(ISiloObjectStore store)
    {
        var descriptor = store.Descriptor;
        if (!_stores.TryAdd((descriptor.StoreId, descriptor.Bucket), store))
        {
            throw new ArgumentException("Each store and bucket is configured once.", nameof(store));
        }
    }
}

internal enum SiloProbeStatus { Verified, Absent, Damaged, Unavailable }

/// <summary>The physical outcome of reading one exact version and hashing it independently.</summary>
internal sealed record SiloProbe(SiloProbeStatus Status, SiloExactLocator Locator, DateTimeOffset ObservedUtc, string Detail)
{
    public byte[]? Bytes { get; init; }
}

internal static class SiloVerifier
{
    private const int ReadBufferSize = 128 * 1024;
    internal const int ScratchWriteSize = 256 * 1024;
    private const int MaximumPreallocatedCaptureBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Physical proof (#1965 6.2): GET the exact version and compute its length and SHA-256 over the returned bytes.
    /// HEAD and stored checksums are never accepted. An unknown store or an unreachable one cannot be checked.
    /// </summary>
    public static async ValueTask<SiloProbe> ProbeAsync(
        SiloStoreSet stores, SiloExactLocator locator, long expectedLength, string expectedSha256,
        TimeProvider clock, bool captureBytes, CancellationToken cancellationToken)
    {
        if (!stores.TryResolve(locator.StoreId, locator.Bucket, out var store))
        {
            return new(SiloProbeStatus.Unavailable, locator, clock.GetUtcNow(), "store-not-configured");
        }
        return await ProbeAsync(store, locator, expectedLength, expectedSha256, clock, captureBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public static ValueTask<SiloProbe> ProbeAsync(
        ISiloObjectStore store, SiloExactLocator locator, long expectedLength, string expectedSha256,
        TimeProvider clock, bool captureBytes, CancellationToken cancellationToken) =>
        ProbeBoundedAsync(store, locator, expectedLength, expectedSha256, clock, Math.Max(0, expectedLength),
            captureBytes, captureMismatch: false, cancellationToken);

    internal static ValueTask<SiloProbe> CopyVerifiedAsync(ISiloObjectStore store, SiloExactLocator locator,
        long expectedLength, string expectedSha256, TimeProvider clock, Stream destination, CancellationToken cancellationToken) =>
        ProbeBoundedAsync(store, locator, expectedLength, expectedSha256, clock, expectedLength,
            captureBytes: false, captureMismatch: false, cancellationToken, destination);

    /// <summary>Read a checkpoint occupant once, keeping its complete bytes for retry comparison if its identity differs.</summary>
    public static ValueTask<SiloProbe> ProbeMetadataOccupantAsync(
        ISiloObjectStore store, SiloExactLocator locator, long expectedLength, string expectedSha256,
        TimeProvider clock, long maximumBytes, CancellationToken cancellationToken)
    {
        ValidateMetadataReadLimit(maximumBytes, nameof(maximumBytes));
        return ProbeBoundedAsync(store, locator, expectedLength, expectedSha256, clock, maximumBytes,
            captureBytes: false, captureMismatch: true, cancellationToken);
    }

    private static async ValueTask<SiloProbe> ProbeBoundedAsync(
        ISiloObjectStore store, SiloExactLocator locator, long expectedLength, string expectedSha256,
        TimeProvider clock, long maximumBytes, bool captureBytes, bool captureMismatch, CancellationToken cancellationToken,
        Stream? destination = null)
    {
        try
        {
            using var opened = await store.OpenVersionAsync(locator.Key, locator.VersionId, cancellationToken)
                .ConfigureAwait(false);
            if (opened.Status != SiloOpenStatus.Found || opened.Content is null)
            {
                return new(SiloProbeStatus.Absent, locator, clock.GetUtcNow(),
                    opened.Status == SiloOpenStatus.NoSuchKey ? "no-such-key" : "no-such-version");
            }
            // Allocate known frame sizes once. Larger reads still grow with bytes
            // received, so a bad length cannot demand a huge allocation up front.
            var bytes = captureBytes && expectedLength is >= 0 and <= MaximumPreallocatedCaptureBytes
                ? GC.AllocateUninitializedArray<byte>((int)expectedLength) : null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var captured = captureMismatch || (captureBytes && bytes is null) ? new MemoryStream() : null;
            var capacity = bytes is null ? ReadSize(maximumBytes, destination is null ? ReadBufferSize : ScratchWriteSize) : 1;
            var buffer = ArrayPool<byte>.Shared.Rent(capacity);
            byte[]? spare = null;
            ValueTask pendingWrite = default;
            var readFailed = false;
            try
            {
                long length = 0;
                var staged = 0;
                while (true)
                {
                    var target = bytes is not null && length < bytes.Length
                        ? bytes.AsMemory((int)length, (int)Math.Min(bytes.Length - length, ReadBufferSize))
                        : buffer.AsMemory(staged, ReadSize(maximumBytes - length, capacity - staged));
                    int read;
                    try
                    {
                        read = await opened.Content.ReadAsync(target, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        readFailed = true;
                        if (exception is IOException and not SiloStoreUnavailableException)
                            return new(SiloProbeStatus.Damaged, locator, clock.GetUtcNow(), "read-error");
                        throw;
                    }
                    if (read > maximumBytes - length)
                        return new(SiloProbeStatus.Damaged, locator, clock.GetUtcNow(), "length-exceeds-identity");

                    length += read;
                    if (bytes is not null)
                        hash.AppendData(target.Span[..read]);
                    else
                        staged += read;
                    // S3 can return short reads at TLS record boundaries. Hash and write full staging chunks.
                    if (staged == capacity || (read == 0 && staged > 0))
                    {
                        var chunk = buffer.AsMemory(0, staged);
                        hash.AppendData(chunk.Span);
                        if (destination is not null)
                        {
                            var previous = pendingWrite;
                            pendingWrite = default;
                            await previous.ConfigureAwait(false);
                            if (read > 0)
                            {
                                // Keep at most one scratch write in flight while filling the other chunk from S3.
                                spare ??= ArrayPool<byte>.Shared.Rent(capacity);
                                pendingWrite = destination.WriteAsync(chunk, cancellationToken);
                                (buffer, spare) = (spare, buffer);
                            }
                            else
                            {
                                await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else if (captured is not null)
                            await captured.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                        staged = 0;
                    }
                    if (read == 0) break;
                }
                var finalWrite = pendingWrite;
                pendingWrite = default;
                await finalWrite.ConfigureAwait(false);
                var mismatch = length != expectedLength ? "length-mismatch" :
                    string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedSha256, StringComparison.Ordinal)
                        ? null : "sha256-mismatch";
                return new(mismatch is null ? SiloProbeStatus.Verified : SiloProbeStatus.Damaged,
                    locator, clock.GetUtcNow(), mismatch ?? SiloFormats.ExactGetSha256)
                {
                    Bytes = (mismatch is null ? captureBytes : captureMismatch) ? bytes ?? captured?.ToArray() : null
                };
            }
            finally
            {
                try
                {
                    // Drain the write before returning its buffer, preserving the read failure.
                    if (readFailed)
                        await pendingWrite.AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    else
                        await pendingWrite.ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    if (spare is not null) ArrayPool<byte>.Shared.Return(spare);
                }
            }
        }
        catch (SiloStoreUnavailableException exception)
        {
            return new(SiloProbeStatus.Unavailable, locator, clock.GetUtcNow(), exception.Reason ?? "store-unavailable");
        }
    }

    /// <summary>Read the current version of a small metadata object, for create-only conflict resolution and journal reads.</summary>
    public static ValueTask<(string VersionId, byte[] Bytes)?> ReadCurrentAsync(
        ISiloObjectStore store, string key, CancellationToken cancellationToken) =>
        ReadCurrentAsync(store, key, SiloJson.MaximumMetadataObjectBytes, cancellationToken);

    /// <summary>
    /// Read the current version of a metadata object no larger than <paramref name="maximumBytes"/>. The read stops at the
    /// first byte past the bound, so an oversized object costs at most one byte more than the bound to refuse.
    /// </summary>
    public static async ValueTask<(string VersionId, byte[] Bytes)?> ReadCurrentAsync(
        ISiloObjectStore store, string key, long maximumBytes, CancellationToken cancellationToken)
    {
        ValidateMetadataReadLimit(maximumBytes, nameof(maximumBytes));
        var versionId = await store.LocateCurrentVersionAsync(key, cancellationToken).ConfigureAwait(false);
        if (versionId is null)
        {
            return null;
        }
        var bytes = await ReadExactMetadataAsync(store, new(store.Descriptor.StoreId, store.Descriptor.Bucket, key, versionId),
            cancellationToken, maximumBytes).ConfigureAwait(false);
        return bytes is null ? null : (versionId, bytes);
    }

    public static async ValueTask<byte[]?> ReadExactMetadataAsync(ISiloObjectStore store, SiloExactLocator locator,
        CancellationToken cancellationToken, long maximumBytes = SiloJson.MaximumMetadataObjectBytes)
    {
        ValidateMetadataReadLimit(maximumBytes, nameof(maximumBytes));
        using var opened = await store.OpenVersionAsync(locator.Key, locator.VersionId, cancellationToken).ConfigureAwait(false);
        if (opened.Status != SiloOpenStatus.Found || opened.Content is null)
        {
            return null;
        }
        using var buffer = new MemoryStream();
        var capacity = ReadSize(maximumBytes, ReadBufferSize);
        var chunk = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            int read;
            while ((read = await opened.Content.ReadAsync(chunk.AsMemory(0, ReadSize(maximumBytes - buffer.Length, capacity)),
                cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (read > maximumBytes - buffer.Length)
                    throw new SiloInvalidObjectException(locator.Key, "the metadata object exceeds its bound");
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    internal static void ValidateMetadataReadLimit(long maximumBytes, string parameterName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1, parameterName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, SiloJson.MaximumMetadataObjectBytes, parameterName);
    }

    // Reserve one extra byte to detect oversize. Cap before adding so even long.MaxValue is safe for payload probes.
    private static int ReadSize(long remaining, int bufferSize) => (int)Math.Min(remaining, bufferSize - 1) + 1;
}
