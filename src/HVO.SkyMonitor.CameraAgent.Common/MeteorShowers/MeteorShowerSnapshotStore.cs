using System.Text.Json;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;

/// <summary>Read-only status of the verified snapshot and any rejected startup import.</summary>
public sealed record MeteorShowerSnapshotStatus(
    MeteorShowerSnapshotReadResult Active,
    MeteorShowerSnapshotUnavailableReason? ImportFailure = null);

/// <summary>
/// Verifies explicit operator imports at startup. The inactive slot is made durable before replacing
/// current.json, so an interrupted or rejected import leaves the prior slot and its digest intact.
/// Readers only observe the immutable result in memory.
/// </summary>
public sealed partial class MeteorShowerSnapshotStore(
    IOptions<MeteorShowerOptions> options,
    IOptions<CameraAgentHostOptions> hostOptions,
    ILogger<MeteorShowerSnapshotStore> logger) : IHostedService, IMeteorShowerSnapshotReader
{
    private const string DirectoryName = ".meteor-showers";
    private const string PointerFile = "current.json";
    private const string PointerSchema = "hvo-meteor-shower-pointer-v1";
    private const int MaximumTemporariesToInspect = 16;
    private static readonly JsonSerializerOptions PointerJson = new(JsonSerializerDefaults.Web);
    private static readonly MeteorShowerSnapshotReadResult Absent = new(null, MeteorShowerSnapshotUnavailableReason.Absent);
    private static readonly MeteorShowerSnapshotReadResult ReadFailed = new(null, MeteorShowerSnapshotUnavailableReason.ReadFailed);
    private MeteorShowerSnapshotStatus _status = new(Absent);

    public MeteorShowerSnapshotStatus Status => Volatile.Read(ref _status);

    internal Action<PublicationPhase>? PointerPublicationObserver { get; init; }

    public ValueTask<MeteorShowerSnapshotReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Status.Active);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rawRoot = Path.GetFullPath(hostOptions.Value.RawIngressRoot);
        var directory = Path.Combine(rawRoot, DirectoryName);
        var (retained, pointer) = await ReadRetainedAsync(directory, cancellationToken).ConfigureAwait(false);
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.SnapshotPath) && string.IsNullOrWhiteSpace(settings.SnapshotSha256))
        {
            Volatile.Write(ref _status, new(retained));
            return;
        }

        var imported = await ImportAsync(settings, rawRoot, pointer, retained, cancellationToken).ConfigureAwait(false);
        if (imported.Snapshot is null)
        {
            LogImportRejected(imported.UnavailableReason);
            Volatile.Write(ref _status, new(retained, imported.UnavailableReason));
        }
        else
        {
            Volatile.Write(ref _status, new(imported));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<(MeteorShowerSnapshotReadResult Result, SnapshotPointer? Pointer)> ReadRetainedAsync(
        string directory, CancellationToken cancellationToken)
    {
        SnapshotPointer? pointer = null;
        try
        {
            var pointerPath = Path.Combine(directory, PointerFile);
            if (SecureFileSystem.InspectPathNoFollow(pointerPath) == PathEntryKind.NotFound)
            {
                return (Absent, null);
            }

            using var parent = new ConfinedReadDirectory(directory);
            var bytes = await ReadBoundedAsync(parent, PointerFile, 512, cancellationToken).ConfigureAwait(false);
            var candidate = JsonSerializer.Deserialize<SnapshotPointer>(bytes.Span, PointerJson);
            if (candidate is not { Schema: PointerSchema, Slot: 0 or 1 } || !IsSha256(candidate.RawSha256))
            {
                return (ReadFailed, null);
            }
            pointer = candidate;
            var snapshot = await ReadBoundedAsync(parent, SlotName(pointer.Slot), MeteorShowerSnapshot.MaximumBytes, cancellationToken)
                .ConfigureAwait(false);
            return (MeteorShowerSnapshotParser.Parse(snapshot, pointer.RawSha256), pointer);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return (ReadFailed, pointer);
        }
    }

    private async Task<MeteorShowerSnapshotReadResult> ImportAsync(
        MeteorShowerOptions settings, string rawRoot, SnapshotPointer? current,
        MeteorShowerSnapshotReadResult retained, CancellationToken cancellationToken)
    {
        if (settings.SnapshotPath is not { } path || !Path.IsPathFullyQualified(path) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal) ||
            settings.SnapshotSha256 is not { } sha256 || !IsSha256(sha256))
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.InvalidSchema);
        }

        ReadOnlyMemory<byte> bytes;
        try
        {
            var fullPath = Path.GetFullPath(path);
            using var parent = new ConfinedReadDirectory(Path.GetDirectoryName(fullPath)!);
            bytes = await ReadBoundedAsync(parent, Path.GetFileName(fullPath), MeteorShowerSnapshot.MaximumBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.SizeLimitExceeded);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReadFailed;
        }

        var imported = MeteorShowerSnapshotParser.Parse(bytes, sha256.ToUpperInvariant());
        if (imported.Snapshot is null || (retained.Snapshot is not null && retained.RawSha256 == imported.RawSha256))
        {
            return imported;
        }

        var committed = false;
        try
        {
            var root = PhysicalRoot.Open(rawRoot);
            var directory = root.Resolve(DirectoryName);
            if (Directory.Exists(directory))
            {
                AtomicPublisher.CleanupTemporaries(root, directory, MaximumTemporariesToInspect);
            }

            var next = new SnapshotPointer(PointerSchema, current?.Slot == 0 ? 1 : 0, imported.RawSha256!);
            await PublishAsync(root, SlotName(next.Slot), bytes, null, cancellationToken).ConfigureAwait(false);
            var pointerBytes = JsonSerializer.SerializeToUtf8Bytes(next, PointerJson);
            await PublishAsync(root, PointerFile, pointerBytes, phase =>
            {
                if (phase == PublicationPhase.Renamed)
                {
                    committed = true;
                }
                PointerPublicationObserver?.Invoke(phase);
                if (phase == PublicationPhase.FileFlushed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }, cancellationToken).ConfigureAwait(false);
            return imported;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            var kind = FileSystemFaultException.From("meteor-shower-publish", DirectoryName, exception).Kind;
            if (committed)
            {
                LogSyncFailed(kind);
                return imported;
            }
            cancellationToken.ThrowIfCancellationRequested();
            LogWriteFailed(kind);
            return new(null, MeteorShowerSnapshotUnavailableReason.WriteFailed);
        }
    }

    private static ValueTask PublishAsync(
        PhysicalRoot root, string name, ReadOnlyMemory<byte> bytes, Action<PublicationPhase>? observe, CancellationToken cancellationToken)
        => RetainedFileMutations.PublishVerifiedAsync(root, Path.Combine(DirectoryName, name), PublishMode.Replace,
            bytes, cancellationToken, observe, requireKnownPredecessor: true);

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(
        ConfinedReadDirectory directory, string name, int maximumBytes, CancellationToken cancellationToken)
    {
        using var stream = directory.OpenRead(name);
        var length = stream.Length;
        if (length > maximumBytes)
        {
            throw new InvalidDataException("Meteor-shower file exceeds its size limit.");
        }

        var buffer = new byte[(int)length + 1];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken)
            .ConfigureAwait(false);
        if (read != length)
        {
            throw new IOException("Meteor-shower file changed during the read.");
        }
        return buffer.AsMemory(0, read);
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string SlotName(int slot) => slot == 0 ? "snapshot-0.json" : "snapshot-1.json";

    private sealed record SnapshotPointer(string Schema, int Slot, string RawSha256);

    [LoggerMessage(EventId = 16300, Level = LogLevel.Warning, Message = "Meteor-shower snapshot import rejected ({Reason}).")]
    private partial void LogImportRejected(MeteorShowerSnapshotUnavailableReason reason);

    [LoggerMessage(EventId = 16301, Level = LogLevel.Warning, Message = "Meteor-shower snapshot was activated, but its pointer could not be synchronized to disk ({Kind}).")]
    private partial void LogSyncFailed(FileSystemFaultKind kind);

    [LoggerMessage(EventId = 16302, Level = LogLevel.Warning, Message = "Meteor-shower snapshot could not be written to local storage ({Kind}).")]
    private partial void LogWriteFailed(FileSystemFaultKind kind);
}
