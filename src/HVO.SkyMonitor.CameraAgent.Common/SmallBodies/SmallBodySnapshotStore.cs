using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>Publishes a verified inactive slot, then commits its identity in one durable pointer replacement.</summary>
public sealed class SmallBodySnapshotStore : ISmallBodySnapshotStore, IDisposable
{
    public const string DirectoryName = ".small-bodies";
    internal const string PointerFile = "current.json";
    private const int MaximumPointerBytes = 4096;
    private const int MaximumManifestBytes = 128 * 1024;
    private const int MaximumArchiveBytes = sizeof(int) + MaximumManifestBytes + SmallBodySnapshotJson.MaximumPayloadBytes;
    private const int MaximumHistory = 16;
    private const int MaximumRetirements = 32;
    private const int MaximumCleanup = 64;

    private static readonly JsonSerializerOptions PointerJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly string _rootDirectory;
    private readonly bool _configured;
    private readonly TimeProvider _clock;
    private StoreView _view;

    public SmallBodySnapshotStore(string rawIngressRoot, bool configured = true, TimeProvider? clock = null)
    {
        _rootDirectory = Path.Combine(Path.GetFullPath(rawIngressRoot), DirectoryName);
        _configured = configured;
        _clock = clock ?? TimeProvider.System;
        _view = configured ? new(null, null, null, Initialized: false) :
            new(null, null, SmallBodySnapshotUnavailableReason.NotConfigured, Initialized: true);
    }

    internal Action<string, PublicationPhase>? ObservePublication { get; set; }

    internal DateTimeOffset? LastActivationUtc => Volatile.Read(ref _view).Pointer?.ActivatedUtc;

    internal ImmutableArray<string> RetainedHashes => Volatile.Read(ref _view).Pointer?.History ?? [];

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _view).Initialized)
            return;

        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_view.Initialized)
                await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }

    public ValueTask<SmallBodySnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var view = Volatile.Read(ref _view);
        return ValueTask.FromResult(new SmallBodySnapshotReadResult(view.Snapshot, view.Snapshot is null
            ? view.Failure ?? SmallBodySnapshotUnavailableReason.NoActiveSnapshot : null));
    }

    public async ValueTask<SmallBodySnapshotReadResult> ReadExactAsync(string manifestSha256, CancellationToken cancellationToken)
    {
        if (!IsHash(manifestSha256))
            return new(null, SmallBodySnapshotUnavailableReason.InvalidIdentity);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var view = Volatile.Read(ref _view);
        if (view.Pointer is null)
            return new(null, view.Failure ?? SmallBodySnapshotUnavailableReason.NoActiveSnapshot);
        if (!view.Pointer.History.Contains(manifestSha256, StringComparer.Ordinal))
            return new(null, view.Pointer.Retired.Contains(manifestSha256, StringComparer.Ordinal)
                ? SmallBodySnapshotUnavailableReason.Retired : SmallBodySnapshotUnavailableReason.UnknownIdentity);

        try
        {
            return new(await ReadSnapshotAsync(ArchiveFile(manifestSha256), manifestSha256, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception exception) when (IsInvalidStorage(exception))
        {
            return new(null, SmallBodySnapshotUnavailableReason.IntegrityFailure);
        }
    }

    public ValueTask<SmallBodySnapshot> ImportAsync(ReadOnlyMemory<byte> manifest, ReadOnlyMemory<byte> payload,
        SmallBodyObserverBinding observer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (manifest.Length is 0 or > MaximumManifestBytes)
            throw new InvalidDataException("Invalid small-body manifest length.");
        var snapshot = SmallBodySnapshotJson.Read(manifest, payload);
        if (snapshot.Manifest.ObserverBinding != observer)
            throw new InvalidDataException(nameof(SmallBodyEvaluationUnavailableReason.ObserverMismatch));
        return PublishAsync(snapshot, cancellationToken);
    }

    public async ValueTask<bool> RollbackAsync(string manifestSha256, SmallBodyObserverBinding observer,
        CancellationToken cancellationToken)
    {
        var retained = await ReadExactAsync(manifestSha256, cancellationToken).ConfigureAwait(false);
        if (retained.Snapshot is not { } snapshot || snapshot.Manifest.ObserverBinding != observer)
            return false;

        await PublishAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal async ValueTask<SmallBodySnapshot> PublishAsync(SmallBodySnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!_configured || !AtomicPublisher.SupportsAtomicReplace)
            throw new InvalidOperationException("Small-body durable publication is unavailable.");

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = Volatile.Read(ref _view);
            if (previous.Pointer is null && previous.Failure != SmallBodySnapshotUnavailableReason.NoActiveSnapshot)
                throw new InvalidDataException("The small-body activation pointer cannot be verified.");

            var hash = snapshot.Manifest.ManifestSha256;
            var formerHistory = previous.Pointer?.History ?? [];
            var history = ImmutableArray.Create(hash).AddRange(formerHistory
                .Where(entry => entry != hash).Take(MaximumHistory - 1));
            var retired = formerHistory.Except(history, StringComparer.Ordinal)
                .Concat(previous.Pointer?.Retired ?? []).Where(entry => entry != hash).Take(MaximumRetirements).ToImmutableArray();
            var next = new Pointer(1, previous.Pointer?.Slot == 0 ? 1 : 0, history, retired, _clock.GetUtcNow());
            var root = OpenRoot();
            CleanupArchives(root, formerHistory);
            var bytes = SmallBodySnapshotJson.Write(snapshot);
            var archive = ArchiveFile(hash);
            if (!EntryExists(archive))
                await PublishPackageAsync(root, archive, PublishMode.CreateNew, bytes, cancellationToken).ConfigureAwait(false);
            await ReadSnapshotAsync(archive, hash, cancellationToken).ConfigureAwait(false);

            var slot = SlotFile(next.Slot);
            await PublishPackageAsync(root, slot, PublishMode.Replace, bytes, cancellationToken).ConfigureAwait(false);
            var verified = await ReadSnapshotAsync(slot, hash, cancellationToken).ConfigureAwait(false);

            await CommitPointerAsync(root, next, previous.PointerBytes, verified, cancellationToken).ConfigureAwait(false);
            CleanupArchives(root, next.History);
            return verified;
        }
        finally
        {
            _writer.Release();
        }
    }

    private async ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        Pointer? pointer = null;
        byte[]? pointerBytes = null;
        try
        {
            if (!Directory.Exists(_rootDirectory))
            {
                Volatile.Write(ref _view, new(null, null, SmallBodySnapshotUnavailableReason.NoActiveSnapshot, true));
                return;
            }

            var root = PhysicalRoot.Open(_rootDirectory);
            AtomicPublisher.CleanupTemporaries(root, _rootDirectory, MaximumCleanup);
            if (!EntryExists(PointerFile))
            {
                Volatile.Write(ref _view, new(null, null, SmallBodySnapshotUnavailableReason.NoActiveSnapshot, true));
                return;
            }

            pointerBytes = await ReadAsync(PointerFile, MaximumPointerBytes, cancellationToken).ConfigureAwait(false);
            pointer = ParsePointer(pointerBytes);
            var active = await ReadSnapshotAsync(SlotFile(pointer.Slot), pointer.History[0], cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _view, new(pointer, active, null, true, pointerBytes));
        }
        catch (Exception exception) when (IsInvalidStorage(exception))
        {
            Volatile.Write(ref _view, new(pointer, null, SmallBodySnapshotUnavailableReason.IntegrityFailure, true, pointerBytes));
        }
        catch (UnauthorizedAccessException)
        {
            Volatile.Write(ref _view, new(pointer, null, SmallBodySnapshotUnavailableReason.StorageUnavailable, true, pointerBytes));
        }
    }

    private async Task CommitPointerAsync(PhysicalRoot root, Pointer pointer, byte[]? previous,
        SmallBodySnapshot snapshot, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pointer, PointerJson);
        var renamed = false;
        var committed = false;
        try
        {
            await RetainedFileMutations.PublishVerifiedAsync(root, PointerFile, PublishMode.Replace, bytes,
                cancellationToken, phase =>
                {
                    if (phase == PublicationPhase.FileFlushed)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (phase == PublicationPhase.Renamed)
                        renamed = true;
                    if (phase == PublicationPhase.DirectorySynced)
                        committed = true;
                    ObservePublication?.Invoke(PointerFile, phase);
                    if (phase == PublicationPhase.FileFlushed)
                        cancellationToken.ThrowIfCancellationRequested();
                }, requireKnownPredecessor: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsInvalidStorage(exception) ||
            exception is UnauthorizedAccessException or OperationCanceledException)
        {
            if (!committed)
            {
                if (renamed)
                    await RestorePointerAsync(root, bytes, previous).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
        }

        Volatile.Write(ref _view, new(pointer, snapshot, null, true, bytes));
    }

    private async Task RestorePointerAsync(PhysicalRoot root, byte[] published, byte[]? previous)
    {
        try
        {
            var path = root.Resolve(PointerFile);
            using var mutation = (previous is null
                ? RetainedIntegrityLedger.TryBeginDelete(path)
                : RetainedIntegrityLedger.TryBeginWrite(path, previous, requireKnownPredecessor: true))
                ?? throw new InvalidDataException("Small-body pointer rollback authority is unavailable or has changed.");
            try
            {
                var current = await ReadAsync(PointerFile, MaximumPointerBytes, CancellationToken.None).ConfigureAwait(false);
                if (!current.AsSpan().SequenceEqual(published))
                    throw new InvalidDataException("Small-body pointer changed before rollback.");

                if (previous is null)
                {
                    File.Delete(path);
                    DurableSync.Directory(_rootDirectory);
                }
                else
                {
                    await AtomicPublisher.PublishAsync(root, PointerFile, PublishMode.Replace,
                        (stream, token) => stream.WriteAsync(previous, token).AsTask(), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                RetainedIntegrityLedger.AbandonCurrentMutation();
                throw;
            }
        }
        catch (Exception exception) when (IsInvalidStorage(exception) || exception is UnauthorizedAccessException)
        {
            var old = Volatile.Read(ref _view);
            Volatile.Write(ref _view, old with { Failure = SmallBodySnapshotUnavailableReason.StorageUnavailable, Initialized = false });
            throw;
        }
    }

    private async Task PublishPackageAsync(PhysicalRoot root, string file, PublishMode mode, (byte[] Manifest, byte[] Payload) bytes,
        CancellationToken cancellationToken)
    {
        try
        {
            await AtomicPublisher.PublishAsync(root, file, mode, async (stream, token) =>
            {
                var length = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Manifest.Length);
                await stream.WriteAsync(length, token).ConfigureAwait(false);
                await stream.WriteAsync(bytes.Manifest, token).ConfigureAwait(false);
                await stream.WriteAsync(bytes.Payload, token).ConfigureAwait(false);
            }, phase =>
            {
                ObservePublication?.Invoke(file, phase);
                if (phase == PublicationPhase.FileFlushed)
                    cancellationToken.ThrowIfCancellationRequested();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemFaultException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async ValueTask<SmallBodySnapshot> ReadSnapshotAsync(string file, string expectedHash, CancellationToken cancellationToken)
    {
        var bytes = await ReadAsync(file, MaximumArchiveBytes, cancellationToken).ConfigureAwait(false);
        var length = bytes.Length >= sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : 0;
        if (length is <= 0 or > MaximumManifestBytes || bytes.Length <= sizeof(int) + length)
            throw new InvalidDataException("Invalid small-body archive length.");

        var snapshot = SmallBodySnapshotJson.Read(bytes.AsMemory(sizeof(int), length), bytes.AsMemory(sizeof(int) + length));
        if (snapshot.Manifest.ManifestSha256 != expectedHash)
            throw new InvalidDataException("The small-body archive does not match its activation identity.");
        return snapshot;
    }

    private async ValueTask<byte[]> ReadAsync(string file, int maximum, CancellationToken cancellationToken)
    {
        using var directory = new ConfinedReadDirectory(_rootDirectory);
        using var stream = directory.OpenRead(file);
        var length = stream.Length;
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        if (length <= 0 || length > maximum)
            throw new InvalidDataException("Invalid small-body file length.");

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.Length != length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != modified)
            throw new InvalidDataException("Small-body file changed during verification.");
        return bytes;
    }

    private void CleanupArchives(PhysicalRoot root, ImmutableArray<string> history)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_rootDirectory, "snapshot-*.bin").Take(MaximumCleanup))
            {
                var hash = Path.GetFileNameWithoutExtension(path)["snapshot-".Length..];
                if (IsHash(hash) && !history.Contains(hash, StringComparer.Ordinal))
                    File.Delete(root.Resolve(ArchiveFile(hash)));
            }
        }
        catch (Exception exception) when (IsInvalidStorage(exception) || exception is UnauthorizedAccessException)
        {
            // Retirement is opportunistic after activation. Cleanup can retry without affecting the committed snapshot.
        }
    }

    private static Pointer ParsePointer(byte[] bytes)
    {
        var pointer = JsonSerializer.Deserialize<Pointer>(bytes, PointerJson);
        if (pointer is not { Schema: 1, Slot: 0 or 1 } || pointer.History.IsDefaultOrEmpty ||
            pointer.ActivatedUtc.Offset != TimeSpan.Zero || pointer.ActivatedUtc == default || pointer.History.Length > MaximumHistory || !pointer.History.All(IsHash) ||
            pointer.History.Distinct(StringComparer.Ordinal).Count() != pointer.History.Length ||
            pointer.Retired.IsDefault || pointer.Retired.Length > MaximumRetirements || !pointer.Retired.All(IsHash) ||
            pointer.Retired.Distinct(StringComparer.Ordinal).Count() != pointer.Retired.Length ||
            pointer.Retired.Intersect(pointer.History, StringComparer.Ordinal).Any())
            throw new InvalidDataException("Invalid small-body activation pointer.");
        return pointer;
    }

    private PhysicalRoot OpenRoot()
    {
        var root = PhysicalRoot.Open(Path.GetDirectoryName(_rootDirectory)!);
        AtomicPublisher.EnsureDirectory(root, _rootDirectory);
        return PhysicalRoot.Open(_rootDirectory);
    }

    private bool EntryExists(string file)
    {
        var info = new FileInfo(Path.Combine(_rootDirectory, file));
        return info.LinkTarget is not null || info.Exists || Directory.Exists(info.FullName);
    }

    private static bool IsInvalidStorage(Exception exception) => exception is IOException or JsonException or InvalidDataException;
    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static string SlotFile(int slot) => FormattableString.Invariant($"slot-{slot}.bin");
    private static string ArchiveFile(string hash) => $"snapshot-{hash}.bin";

    public void Dispose() => _writer.Dispose();

    private sealed record Pointer([property: JsonRequired] int Schema, [property: JsonRequired] int Slot,
        [property: JsonRequired] ImmutableArray<string> History, [property: JsonRequired] ImmutableArray<string> Retired,
        [property: JsonRequired] DateTimeOffset ActivatedUtc);
    private sealed record StoreView(Pointer? Pointer, SmallBodySnapshot? Snapshot, SmallBodySnapshotUnavailableReason? Failure,
        bool Initialized, byte[]? PointerBytes = null);
}
