using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Why the authenticated journal prefix ends (#1965 4.5). Only <see cref="Tail"/> leaves no authority-unknown interval.</summary>
internal static class SiloPrefixEnd
{
    public const string Tail = "tail";
    public const string Gap = "gap";
    public const string Invalid = "invalid";
    public const string ChainMismatch = "chain-mismatch";
    public const string UnprovenGeneration = "unproven-generation";
    public const string SourceUnavailable = "source-unavailable";
    public const string PossiblyIncompleteTail = "possibly-incomplete-tail";

    /// <summary>Segments follow the prefix, chained correctly, but nothing independent certifies their exact bytes.</summary>
    public const string Uncertified = "uncertified";
}

internal sealed record SiloWalkedSegment(
    SiloJournalPosition Position, string Sha256, string VersionId, SiloJournalSegment Segment, IReadOnlyList<SiloPositionedRecord> Records,
    bool Witnessed);

internal sealed record SiloWalkEnd(SiloJournalPosition? Last, string? LastSha256, string Reason, bool CursorUnavailable = false);

/// <summary>What a scan past the authenticated prefix found, and whether it read everything it listed.</summary>
internal sealed record SiloUnprovenScan(
    IReadOnlyList<(SiloJournalPosition Position, int Index, string GroupId, string RevisionId)> Found, bool Complete)
{
    /// <summary>Nothing was read: whatever is already known about the gap is kept.</summary>
    public static SiloUnprovenScan NotRead { get; } = new([], false);

    /// <summary>The committed head was read again: nothing past it is unproven authority.</summary>
    public static SiloUnprovenScan Healed { get; } = new([], true);
}

/// <summary>
/// What bounds and certifies a walk of the journal (#1965 4.5). With the writer's evidence, the committed head bounds
/// every walk, and the head and the writer's own commit records certify exact segment bytes; a writer that committed
/// nothing proves the journal empty, so nothing at all is authority, even a segment that landed. Without it, as after
/// total loss, nothing here certifies a segment: only a trusted anchor or a witnessed opening does.
/// </summary>
internal readonly record struct SiloJournalBound(bool Known, SiloJournalPosition? Head, string? HeadSha256, ISiloWriterRecords? Records = null)
{
    public static SiloJournalBound Unavailable => default;

    public static SiloJournalBound Of(SiloWriterEvidence? writer) =>
        writer is null ? Unavailable : new(true, writer.Head, writer.HeadSha256, writer.Records);

    /// <summary>
    /// The exact SHA-256 the writer's surviving State records for this position: its committed head, or its own record of
    /// that commit. Null when nothing the writer kept speaks for the position.
    /// </summary>
    public async ValueTask<string?> RecordedSha256Async(SiloJournalPosition position, CancellationToken cancellationToken) =>
        !Known ? null
        : Head == position ? HeadSha256
        : Records is { } records ? await records.CommittedSha256Async(position, cancellationToken).ConfigureAwait(false)
        : null;

    /// <summary>Whether a segment at this position may be read as authority.</summary>
    public bool Admits(SiloJournalPosition position) => !Known || Head is { } head && position <= head;

    /// <summary>Whether a walk that ended here read the whole committed journal, exactly.</summary>
    public bool IsReachedBy(SiloJournalPosition? last, string? lastSha256) =>
        !Known || last == Head && string.Equals(lastSha256, HeadSha256, StringComparison.Ordinal);
}

/// <summary>
/// Reads the journal forward from a known point: every segment in (g, seq) order, gapless within a generation, naming
/// its predecessor's SHA-256, and every generation boundary an opening witnessed by its exact bytes.
/// <see cref="WalkAsync"/> applies only the positively proven prefix: a segment is authority only once something
/// established certifies its exact bytes, namely the writer's committed head or its own record of that commit, or the
/// witness of a generation opening. Certifying a segment certifies the backward-linked run before it, back to the last
/// certified point. Bytes that merely parse and link backward certify nothing, so segments no certifier reaches stay
/// outside the prefix, reported as authority-unproven. <see cref="DiscoverAsync"/> reads the chain only to find records
/// whose trust comes from elsewhere, such as anchors trusted through their seal evidence; it never establishes authority.
/// </summary>
internal sealed class SiloJournalWalker(ISiloObjectStore source, SiloStorageBinding binding, ISiloGenerationWitness witness)
{
    public ISiloObjectStore Source => source;

    /// <summary>
    /// Apply the positively proven prefix after a certified point (#1965 4.5, 5.4). A segment the writer's records
    /// contradict ends the prefix before it. Chained segments awaiting a certifier are held as exact versions, not
    /// parsed records, and applied by exact re-read once one certifies them.
    /// </summary>
    public async ValueTask<SiloWalkEnd> WalkAsync(
        SiloJournalPosition? after, string? afterSha256, Func<SiloWalkedSegment, ValueTask<bool>> onSegment, CancellationToken cancellationToken,
        SiloJournalBound bound = default)
    {
        var (deliveredPosition, deliveredSha) = (after, afterSha256);
        var (readPosition, readSha) = (after, afterSha256);
        var openings = new SuccessorOpenings(this, bound);
        var held = new List<(SiloJournalPosition Position, string Sha256, string VersionId, long Length, bool Witnessed)>();
        SiloWalkEnd End(string reason) =>
            new(deliveredPosition, deliveredSha, held.Count > 0 && reason == SiloPrefixEnd.Tail ? SiloPrefixEnd.Uncertified : reason);
        while (true)
        {
            if (bound.Known && (bound.Head is not { } head || readPosition is { } last && last >= head))
            {
                return End(SiloPrefixEnd.Tail);
            }
            SiloJournalPosition position;
            (string VersionId, byte[] Bytes) current;
            try
            {
                var direct = openings.DirectSuccessor(readPosition);
                if (direct is { } successor &&
                    await SiloVerifier.ReadCurrentAsync(source, SiloObjectNamespace.SegmentKey(successor), cancellationToken)
                        .ConfigureAwait(false) is { } directRead)
                {
                    (position, current) = (successor, directRead);
                }
                else
                {
                    var nextKey = await openings.NextKeyAsync(readPosition, cancellationToken).ConfigureAwait(false);
                    if (nextKey is null || !SiloObjectNamespace.TryParseSegmentKey(nextKey, out position))
                    {
                        return End(SiloPrefixEnd.Tail);
                    }
                    var continues = readPosition is not { } previous
                        ? position == new SiloJournalPosition(1, 1)
                        : position == new SiloJournalPosition(previous.Generation, previous.Sequence + 1) ||
                          position.Generation > previous.Generation && position.Sequence == 1;
                    if (!continues || !bound.Admits(position))
                        return End(SiloPrefixEnd.Gap);
                    if (await SiloVerifier.ReadCurrentAsync(source, nextKey, cancellationToken).ConfigureAwait(false) is not { } listed)
                        return End(SiloPrefixEnd.Gap);
                    current = listed;
                }
            }
            catch (SiloStoreUnavailableException)
            {
                return End(SiloPrefixEnd.SourceUnavailable);
            }
            catch (SiloInvalidObjectException)
            {
                return End(SiloPrefixEnd.Invalid);
            }
            SiloJournalSegment segment;
            IReadOnlyList<SiloPositionedRecord> records;
            try
            {
                (segment, records) = Parse(current.Bytes, position);
            }
            catch (SiloInvalidObjectException)
            {
                return End(SiloPrefixEnd.Invalid);
            }
            RequireBinding(segment, position);
            if (segment.Position != position)
            {
                return End(SiloPrefixEnd.Invalid);
            }
            if (segment.Previous != readPosition || !string.Equals(segment.PreviousSha256, readSha, StringComparison.Ordinal))
            {
                return End(SiloPrefixEnd.ChainMismatch);
            }
            var sha = SiloHash.Sha256(current.Bytes);
            var witnessed = false;
            if (position.Sequence == 1 && position.Generation > 1)
            {
                var open = (SiloGenerationOpenRecord)segment.Records[0];
                if (open.PrefixEnd != readPosition || !string.Equals(open.PrefixEndSha256, readSha, StringComparison.Ordinal))
                {
                    return End(SiloPrefixEnd.Invalid);
                }
                witnessed = witness.IsWitnessed(open, position, sha);
                if (!witnessed)
                {
                    return End(SiloPrefixEnd.UnprovenGeneration);
                }
            }
            var recorded = await bound.RecordedSha256Async(position, cancellationToken).ConfigureAwait(false);
            if (recorded is not null && !string.Equals(recorded, sha, StringComparison.Ordinal))
            {
                // The writer committed other bytes here: these are not authority, and nothing after them is either.
                return End(SiloPrefixEnd.ChainMismatch);
            }
            (readPosition, readSha) = (position, sha);
            if (recorded is null && !witnessed)
            {
                held.Add((position, sha, current.VersionId, current.Bytes.Length, false));
                continue;
            }
            // This segment's exact bytes are certified, and through the backward links so is every segment held before it.
            foreach (var pending in held)
            {
                var replayed = await ReadHeldAsync(pending.Position, pending.Sha256, pending.VersionId, pending.Length, cancellationToken)
                    .ConfigureAwait(false);
                if (replayed is null)
                {
                    held.Clear();
                    return End(SiloPrefixEnd.SourceUnavailable);
                }
                if (!await onSegment(replayed).ConfigureAwait(false))
                {
                    return new(pending.Position, pending.Sha256, SiloPrefixEnd.Tail);
                }
                (deliveredPosition, deliveredSha) = (pending.Position, pending.Sha256);
            }
            held.Clear();
            // An unwitnessed later-generation opening ended the walk above, so every delivered segment's boundary is proven.
            if (!await onSegment(new(position, sha, current.VersionId, segment, records, Witnessed: true)).ConfigureAwait(false))
            {
                return new(position, sha, SiloPrefixEnd.Tail);
            }
            (deliveredPosition, deliveredSha) = (position, sha);
        }
    }

    /// <summary>A held segment again, by its exact version, only if it still has the bytes it was held with.</summary>
    private async ValueTask<SiloWalkedSegment?> ReadHeldAsync(
        SiloJournalPosition position, string sha256, string versionId, long length, CancellationToken cancellationToken)
    {
        var locator = new SiloExactLocator(source.Descriptor.StoreId, source.Descriptor.Bucket, SiloObjectNamespace.SegmentKey(position), versionId);
        try
        {
            var probe = await SiloVerifier.ProbeAsync(source, locator, length, sha256, TimeProvider.System, captureBytes: true, cancellationToken)
                .ConfigureAwait(false);
            if (probe is not { Status: SiloProbeStatus.Verified, Bytes: { } bytes })
            {
                return null;
            }
            var (segment, records) = Parse(bytes, position);
            return new(position, sha256, versionId, segment, records, Witnessed: true);
        }
        catch (SiloStoreUnavailableException)
        {
            return null;
        }
        catch (SiloInvalidObjectException)
        {
            return null;
        }
    }

    private void RequireBinding(SiloJournalSegment segment, SiloJournalPosition position)
    {
        if (!string.Equals(segment.InstanceId, binding.InstanceId, StringComparison.Ordinal) ||
            !string.Equals(segment.StorageBindingId, binding.BindingId, StringComparison.Ordinal))
        {
            throw new SiloConflictException("silo.binding-mismatch",
                $"Journal segment {position} belongs to another instance or storage binding; nothing was read from this bucket.");
        }
    }

    /// <summary>
    /// Read the chain only to find records whose trust is established elsewhere (an anchor's seal evidence). A segment is
    /// handed over once the next names its SHA-256, or as the last that chains back. Nothing found here is authority.
    /// </summary>
    public async ValueTask<SiloWalkEnd> DiscoverAsync(
        SiloJournalPosition? after, string? afterSha256, Func<SiloWalkedSegment, ValueTask<bool>> onSegment, CancellationToken cancellationToken,
        SiloJournalBound bound = default)
    {
        var walk = new WalkState(after, afterSha256);
        var openings = new SuccessorOpenings(this, bound);
        while (true)
        {
            if (bound.Known && (bound.Head is not { } head || walk.ReadPosition is { } read && read >= head))
            {
                return await FinishAsync(walk, SiloPrefixEnd.Tail, onSegment, bound).ConfigureAwait(false);
            }
            string? nextKey;
            try
            {
                nextKey = await openings.NextKeyAsync(walk.ReadPosition, cancellationToken).ConfigureAwait(false);
            }
            catch (SiloStoreUnavailableException)
            {
                return await FinishAsync(walk, SiloPrefixEnd.SourceUnavailable, onSegment, bound).ConfigureAwait(false);
            }
            if (nextKey is null || !SiloObjectNamespace.TryParseSegmentKey(nextKey, out var position))
            {
                return await FinishAsync(walk, SiloPrefixEnd.Tail, onSegment, bound).ConfigureAwait(false);
            }
            var continues = walk.ReadPosition is not { } last
                ? position == new SiloJournalPosition(1, 1)
                : position == new SiloJournalPosition(last.Generation, last.Sequence + 1) ||
                  position.Generation > last.Generation && position.Sequence == 1;
            if (!continues || !bound.Admits(position))
            {
                return await FinishAsync(walk, SiloPrefixEnd.Gap, onSegment, bound).ConfigureAwait(false);
            }
            (string VersionId, byte[] Bytes)? found;
            try
            {
                found = await SiloVerifier.ReadCurrentAsync(source, nextKey, cancellationToken).ConfigureAwait(false);
            }
            catch (SiloStoreUnavailableException)
            {
                return await FinishAsync(walk, SiloPrefixEnd.SourceUnavailable, onSegment, bound).ConfigureAwait(false);
            }
            catch (SiloInvalidObjectException)
            {
                return await FinishAsync(walk, SiloPrefixEnd.Invalid, onSegment, bound).ConfigureAwait(false);
            }
            if (found is not { } current)
            {
                return await FinishAsync(walk, SiloPrefixEnd.Gap, onSegment, bound).ConfigureAwait(false);
            }
            SiloJournalSegment segment;
            IReadOnlyList<SiloPositionedRecord> records;
            try
            {
                (segment, records) = Parse(current.Bytes, position);
            }
            catch (SiloInvalidObjectException)
            {
                return await FinishAsync(walk, SiloPrefixEnd.Invalid, onSegment, bound).ConfigureAwait(false);
            }
            RequireBinding(segment, position);
            if (segment.Position != position)
            {
                return await FinishAsync(walk, SiloPrefixEnd.Invalid, onSegment, bound).ConfigureAwait(false);
            }
            if (segment.Previous != walk.ReadPosition || !string.Equals(segment.PreviousSha256, walk.ReadSha256, StringComparison.Ordinal))
            {
                // The successor does not name the pending segment's bytes: the pending segment is unauthenticated.
                return new(walk.DeliveredPosition, walk.DeliveredSha256, SiloPrefixEnd.ChainMismatch);
            }
            var witnessed = true;
            if (position.Sequence == 1 && position.Generation > 1)
            {
                var open = (SiloGenerationOpenRecord)segment.Records[0];
                if (open.PrefixEnd != walk.ReadPosition || !string.Equals(open.PrefixEndSha256, walk.ReadSha256, StringComparison.Ordinal))
                {
                    return await FinishAsync(walk, SiloPrefixEnd.Invalid, onSegment, bound).ConfigureAwait(false);
                }
                witnessed = witness.IsWitnessed(open, position, SiloHash.Sha256(current.Bytes));
                if (!witnessed)
                {
                    return await FinishAsync(walk, SiloPrefixEnd.UnprovenGeneration, onSegment, bound).ConfigureAwait(false);
                }
            }
            // This segment names the pending one's exact bytes, so the pending one is authenticated.
            if (walk.Pending is { } confirmed)
            {
                if (!await onSegment(confirmed).ConfigureAwait(false))
                {
                    return new(confirmed.Position, confirmed.Sha256, SiloPrefixEnd.Tail);
                }
                walk.Delivered(confirmed);
            }
            walk.Read(new(position, SiloHash.Sha256(current.Bytes), current.VersionId, segment, records, witnessed));
        }
    }

    private sealed class WalkState(SiloJournalPosition? after, string? afterSha256)
    {
        public SiloJournalPosition? DeliveredPosition { get; private set; } = after;
        public string? DeliveredSha256 { get; private set; } = afterSha256;
        public SiloWalkedSegment? Pending { get; private set; }
        public SiloJournalPosition? ReadPosition => Pending?.Position ?? DeliveredPosition;
        public string? ReadSha256 => Pending?.Sha256 ?? DeliveredSha256;

        public void Delivered(SiloWalkedSegment segment)
        {
            DeliveredPosition = segment.Position;
            DeliveredSha256 = segment.Sha256;
            Pending = null;
        }

        public void Read(SiloWalkedSegment segment) => Pending = segment;
    }

    /// <summary>
    /// Nothing after the last read segment confirms its bytes. At the writer's known head it is delivered only if its
    /// SHA-256 is the head's; otherwise it chains back to authenticated history and is the tail of the evidence.
    /// </summary>
    private static async ValueTask<SiloWalkEnd> FinishAsync(
        WalkState walk, string reason, Func<SiloWalkedSegment, ValueTask<bool>> onSegment, SiloJournalBound bound)
    {
        if (walk.Pending is not { } tail)
        {
            return new(walk.DeliveredPosition, walk.DeliveredSha256, reason);
        }
        if (bound.Known && bound.Head == tail.Position && !string.Equals(bound.HeadSha256, tail.Sha256, StringComparison.Ordinal))
        {
            return new(walk.DeliveredPosition, walk.DeliveredSha256, SiloPrefixEnd.ChainMismatch);
        }
        await onSegment(tail).ConfigureAwait(false);
        return new(tail.Position, tail.Sha256, reason);
    }

    internal static (SiloJournalSegment Segment, IReadOnlyList<SiloPositionedRecord> Records) Parse(byte[] bytes, SiloJournalPosition position)
    {
        var subject = "journal segment " + position;
        var segment = SiloJson.ReadSegment(bytes, subject);
        using var document = JsonDocument.Parse(bytes);
        var raw = document.RootElement.GetProperty("records").EnumerateArray().Select(static element => element.GetRawText()).ToArray();
        var records = segment.Records.Select((record, index) => new SiloPositionedRecord(segment.Position, index, record, raw[index])).ToArray();
        return (segment, records);
    }

    private async ValueTask<string?> NextSegmentKeyAsync(SiloJournalPosition? after, CancellationToken cancellationToken)
        => await FirstSegmentKeyAfterAsync(after is { } position ? SiloObjectNamespace.SegmentKey(position) : null, cancellationToken)
            .ConfigureAwait(false);

    private async ValueTask<string?> FirstSegmentKeyAfterAsync(string? startAfter, CancellationToken cancellationToken)
    {
        await foreach (var key in source.ListKeysAsync(SiloObjectNamespace.JournalPrefix, startAfter, cancellationToken).ConfigureAwait(false))
        {
            if (SiloObjectNamespace.TryParseSegmentKey(key, out _))
            {
                return key;
            }
        }
        return null;
    }

    /// <summary>A witnessed opening takes precedence over a leftover suffix of the generation it closes.</summary>
    private sealed class SuccessorOpenings(SiloJournalWalker walker, SiloJournalBound bound)
    {
        private bool _loaded;
        private readonly Dictionary<SiloJournalPosition, string> _openings = [];

        public SiloJournalPosition? DirectSuccessor(SiloJournalPosition? after) =>
            bound.Known && after is { } cursor && bound.Head is { } head &&
            head.Generation == cursor.Generation && head.Sequence - 1 == cursor.Sequence ? head : null;

        public async ValueTask<string?> NextKeyAsync(SiloJournalPosition? after, CancellationToken cancellationToken)
        {
            if (after is { } position && walker.HasWitness &&
                (!bound.Known || bound.Head is { } head && head.Generation > position.Generation))
            {
                if (!_loaded)
                {
                    await LoadAsync(position.Generation, cancellationToken).ConfigureAwait(false);
                    _loaded = true;
                }
                if (_openings.TryGetValue(position, out var opening))
                    return opening;
            }
            return await walker.NextSegmentKeyAsync(after, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask LoadAsync(long generation, CancellationToken cancellationToken)
        {
            // Seek straight past each generation's key range, so discovery does not inspect its historical suffix.
            var candidateGeneration = generation;
            while (await walker.FirstSegmentKeyAfterAsync(SiloObjectNamespace.LastSegmentKey(candidateGeneration), cancellationToken)
                .ConfigureAwait(false) is { } key && SiloObjectNamespace.TryParseSegmentKey(key, out var candidate) && bound.Admits(candidate))
            {
                candidateGeneration = candidate.Generation;
                if (candidate.Sequence != 1)
                    continue;
                var predecessor = await walker.ReadWitnessedPredecessorAsync(key, candidate, bound, cancellationToken).ConfigureAwait(false);
                if (predecessor is not { } previous || previous.Generation < generation)
                    continue;
                if (!_openings.TryAdd(previous, key))
                    throw new SiloConflictException("silo.generation-fork", $"Multiple witnessed openings name journal position {previous}.");
            }
        }
    }

    private bool HasWitness => witness != SiloNoAuthorityEvidence.Instance;

    private async ValueTask<SiloJournalPosition?> ReadWitnessedPredecessorAsync(
        string key, SiloJournalPosition position, SiloJournalBound bound, CancellationToken cancellationToken)
    {
        try
        {
            if (await SiloVerifier.ReadCurrentAsync(source, key, cancellationToken).ConfigureAwait(false) is not { } found)
                return null;
            var (segment, _) = Parse(found.Bytes, position);
            if (segment.Position != position || segment.InstanceId != binding.InstanceId || segment.StorageBindingId != binding.BindingId)
                return null;
            var sha = SiloHash.Sha256(found.Bytes);
            var open = (SiloGenerationOpenRecord)segment.Records[0];
            if (!witness.IsWitnessed(open, position, sha))
                return null;
            var recorded = await bound.RecordedSha256Async(position, cancellationToken).ConfigureAwait(false);
            return recorded is null || recorded == sha ? segment.Previous : null;
        }
        catch (SiloDataException)
        {
            // If this is the ordinary successor, the walk will report its integrity failure.
            return null;
        }
    }

    /// <summary>The predecessor hash named by the first segment after a position: the authenticated SHA-256 of that position.</summary>
    public async ValueTask<string?> SuccessorNamedShaAsync(
        SiloJournalPosition position, SiloJournalBound bound, CancellationToken cancellationToken)
    {
        var key = await new SuccessorOpenings(this, bound).NextKeyAsync(position, cancellationToken).ConfigureAwait(false);
        if (key is null || !SiloObjectNamespace.TryParseSegmentKey(key, out var next) ||
            await SiloVerifier.ReadCurrentAsync(source, key, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return null;
        }
        var (segment, _) = Parse(found.Bytes, next);
        return segment.Previous == position ? segment.PreviousSha256 : null;
    }

    /// <summary>
    /// Publications named past the prefix. Nothing about them is claimed; they are reported as authority-unproven. The
    /// scan is complete only if the listing and every listed read finished.
    /// </summary>
    public async ValueTask<SiloUnprovenScan> ReadUnprovenPublicationsAsync(SiloJournalPosition? after, CancellationToken cancellationToken)
    {
        var result = new List<(SiloJournalPosition, int, string, string)>();
        var complete = true;
        try
        {
            var startAfter = after is { } position ? SiloObjectNamespace.SegmentKey(position) : null;
            await foreach (var key in source.ListKeysAsync(SiloObjectNamespace.JournalPrefix, startAfter, cancellationToken).ConfigureAwait(false))
            {
                if (!SiloObjectNamespace.TryParseSegmentKey(key, out var segmentPosition))
                {
                    continue;
                }
                try
                {
                    if (await SiloVerifier.ReadCurrentAsync(source, key, cancellationToken).ConfigureAwait(false) is not { } found)
                    {
                        continue;
                    }
                    var (segment, _) = Parse(found.Bytes, segmentPosition);
                    for (var index = 0; index < segment.Records.Count; index++)
                    {
                        if (segment.Records[index] is SiloPublishRecord publish)
                        {
                            result.Add((segmentPosition, index, publish.GroupId, publish.RevisionId));
                        }
                    }
                }
                catch (SiloDataException)
                {
                    // An unreadable or unsupported object past the prefix authenticates nothing and names nothing.
                }
                catch (SiloStoreUnavailableException)
                {
                    // What could not be read is still unknown; the names already known stay.
                    complete = false;
                }
            }
        }
        catch (SiloStoreUnavailableException)
        {
            // What could not be listed is still unknown; the interval is already reported as authority-unknown.
            complete = false;
        }
        return new(result, complete);
    }
}

/// <summary>
/// Where to read the journal; whether that source may lag the writer (an archive replica); the writer's surviving
/// evidence, which authenticates the tail, exposes a lost tail and names P3s awaiting their first P4; and the largest
/// checkpoint the reader accepts.
/// </summary>
internal sealed record SiloRebuildOptions(
    ISiloObjectStore JournalSource,
    bool SourceMayBeIncomplete = false,
    SiloWriterEvidence? Writer = null,
    long MaximumCheckpointBytes = SiloJson.MaximumMetadataObjectBytes,
    bool RequireVerifiedPrefix = false);

internal sealed record SiloRebuildResult(string StartKind, SiloJournalPosition? Anchor, SiloAuthorityReport Authority);

/// <summary>
/// The catalog's authority operations: startup catch-up bounded by the writer's committed head, with P3 recovery, and
/// rebuild of an empty index from durable records. Startup work is bounded by the journal after the cursor, never by
/// history size (#1965 F5).
/// </summary>
internal sealed class SiloCatalog(SiloCatalogIndex index, SiloStoreSet stores, ISiloGenerationWitness witness, ISiloFaults? faults = null)
{
    public SiloCatalogIndex Index => index;

    public SiloStoreSet Stores => stores;

    /// <summary>
    /// Apply every authenticated segment after the cursor up to the writer's committed head, then run P3 recovery on
    /// publications awaiting P4. A segment past the committed head is not authority; the head itself must carry the
    /// head's SHA-256; and the authority-unknown interval clears only when the committed head is read again. A cursor the
    /// journal no longer holds, or one ahead of the committed head, is divergence: the catalog must be rebuilt.
    /// </summary>
    public async ValueTask<SiloWalkEnd> CatchUpAsync(SiloWriterEvidence writer, SiloFreshEvidence? fresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = new SiloCatalogIndex.Operation(index);
        await operation.CatchUpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CatchUpLockedAsync(operation, writer, fresh, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            operation.CatchUpGate.Release();
        }
    }

    private async ValueTask<SiloWalkEnd> CatchUpLockedAsync(SiloCatalogIndex.Operation operation, SiloWriterEvidence writer, SiloFreshEvidence? fresh,
        CancellationToken cancellationToken)
    {
        var (cursor, cursorSha) = await index.ReadCursorAsync(cancellationToken).ConfigureAwait(false);
        if (cursor is { } position)
        {
            var superseded = writer.Head is { } snapshot && position > snapshot && writer.HeadSha256 is not null &&
                writer.Records is { } records &&
                await records.CommittedSha256Async(snapshot, cancellationToken).ConfigureAwait(false) == writer.HeadSha256 &&
                await records.CommittedSha256Async(position, cancellationToken).ConfigureAwait(false) == cursorSha;
            if (writer.Head is not { } head || position > head && !superseded)
            {
                throw new SiloCatalogDivergedException($"The catalog cursor {position} is ahead of the writer's committed head; rebuild the catalog.");
            }
            if (writer.Head == position && writer.HeadSha256 != cursorSha)
                throw new SiloCatalogDivergedException($"The writer and catalog disagree on the exact segment at {position}.");

            var key = SiloObjectNamespace.SegmentKey(position);
            try
            {
                var found = await SiloVerifier.ReadCurrentAsync(stores.Local, key, cancellationToken).ConfigureAwait(false);
                if (found is not { } segment || !string.Equals(SiloHash.Sha256(segment.Bytes), cursorSha, StringComparison.Ordinal))
                    throw new SiloCatalogDivergedException(
                        $"The journal no longer holds the catalog cursor's segment {position} with its SHA-256; rebuild the catalog.");
            }
            catch (SiloInvalidObjectException exception)
            {
                throw new SiloCatalogDivergedException(
                    $"The journal's catalog cursor segment {position} could not be verified; rebuild the catalog. {exception.Message}");
            }
            catch (SiloStoreUnavailableException)
            {
                var unavailable = new SiloWalkEnd(cursor, cursorSha, SiloPrefixEnd.SourceUnavailable, CursorUnavailable: true);
                await RecordEndAsync(operation, unavailable, unknown: true, SiloUnprovenScan.NotRead, cancellationToken).ConfigureAwait(false);
                return unavailable;
            }
            if (superseded)
                return new(cursor, cursorSha, SiloPrefixEnd.Tail);
        }
        var walker = new SiloJournalWalker(stores.Local, index.Binding, witness);
        var end = await walker.WalkAsync(cursor, cursorSha, async segment =>
        {
            await index.ApplySegmentAsync(segment.Position, segment.Sha256, segment.Segment.PreviousSha256, segment.Records,
                segment.Witnessed, cancellationToken, operation).ConfigureAwait(false);
            return true;
        }, cancellationToken, SiloJournalBound.Of(writer)).ConfigureAwait(false);
        var healed = end.Reason == SiloPrefixEnd.Tail && SiloJournalBound.Of(writer).IsReachedBy(end.Last, end.LastSha256);
        var unproven = healed
            ? SiloUnprovenScan.Healed
            : await walker.ReadUnprovenPublicationsAsync(end.Last, cancellationToken).ConfigureAwait(false);
        await RecordEndAsync(operation, healed ? end : end with { Reason = end.Reason == SiloPrefixEnd.Tail ? SiloPrefixEnd.PossiblyIncompleteTail : end.Reason },
            !healed, unproven, cancellationToken).ConfigureAwait(false);
        await index.EvaluatePublicationsAsync(stores, fresh, retryClosed: false, cancellationToken, operation).ConfigureAwait(false);
        return end;
    }

    private async ValueTask RecordEndAsync(SiloCatalogIndex.Operation operation, SiloWalkEnd end, bool unknown, SiloUnprovenScan unproven, CancellationToken cancellationToken)
    {
        await index.RecordAuthorityEndAsync(null, null, end.Reason, unknown, unproven, cancellationToken, operation).ConfigureAwait(false);
        faults?.Hit(SiloFaultPoint.AfterAuthorityRecorded);
    }

    /// <summary>Retry closed revisions whose outcome may change, such as a timed-out GET (#1965 5.3).</summary>
    public ValueTask<int> RetryClosedAsync(CancellationToken cancellationToken) =>
        index.EvaluatePublicationsAsync(stores, null, retryClosed: true, cancellationToken);

    public ValueTask<string?> ConfirmP4Async(string groupId, string revisionId, SiloFreshEvidence fresh, CancellationToken cancellationToken) =>
        index.ConfirmP4Async(stores, groupId, revisionId, fresh, cancellationToken);

    public ValueTask<int> VerifyRolesAsync(int limit, CancellationToken cancellationToken, bool includeAvailable = false) =>
        index.VerifyRolesAsync(stores, limit, cancellationToken, includeAvailable);

    public ValueTask<SiloReopenResult> ReopenAsync(
        string groupId, string revisionId, CancellationToken cancellationToken, SiloCatalogIndex.Operation? parent = null) =>
        index.ReopenAsync(stores, groupId, revisionId, cancellationToken, parent);

    public ValueTask<SiloReopenResult> ReopenViewAsync(
        string streamId, string referenceCaptureId, string baseId, string revisionId, CancellationToken cancellationToken,
        SiloCatalogIndex.Operation? parent = null) =>
        index.ReopenViewAsync(stores, streamId, referenceCaptureId, baseId, revisionId, cancellationToken, parent);

    /// <summary>
    /// Rebuild an index from durable records (#1965 5.3, 7.5). Validate all existing catalog images,
    /// including committed WAL pages, before replay and again before replacement. A valid journal
    /// prefix cannot establish ownership of unrelated objects, including <c>sqliteXforeign</c> in a
    /// previously accepted v1 database. Refuse those inputs with their original durable files intact.
    /// The new index is built separately and published as a sealed <c>.replacement</c>.
    /// Recovery checks every surviving image before continuing. Replay starts at the newest trusted
    /// anchor whose exact version verifies, falls back to older ones, and otherwise starts at generation 1. With the
    /// writer's evidence, nothing past its committed head is adopted and a P3 awaiting its first P4 is recovered under
    /// P3 recovery rather than as settled history.
    /// </summary>
    public static async ValueTask<SiloRebuildResult> RebuildAsync(
        SiloStateRoot root, SiloStorageBinding binding, SiloStoreSet stores, ISiloGenerationWitness witness, ISiloAnchorTrust trust,
        TimeProvider clock, SiloRebuildOptions options, CancellationToken cancellationToken, ISiloFaults? faults = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(options);
        if (options.RequireVerifiedPrefix && (options.Writer?.Head is null || !SiloHash.IsValid(options.Writer.HeadSha256)))
            throw new ArgumentException("A required prefix must have a trusted position and digest.", nameof(options));
        SiloVerifier.ValidateMetadataReadLimit(options.MaximumCheckpointBytes, nameof(options.MaximumCheckpointBytes));
        var target = root.IndexDatabasePath;
        var metadata = SiloPublicationState.BindingMetadata(binding);
        cancellationToken.ThrowIfCancellationRequested();
        SiloFileLease.RequireIdle(target);
        await SiloCatalogFiles.RecoverAsync(target, SiloCatalogIndex.Format, metadata, cancellationToken).ConfigureAwait(false);
        var original = SiloCatalogFiles.Capture(target, includeBuilder: false);
        using (SiloFileLease.Replace(target))
            original.RequireUnchanged();
        var building = SiloCatalogFiles.Building(target);
        var writer = options.Writer;
        var bound = SiloJournalBound.Of(writer);
        string startKind;
        SiloJournalPosition? anchor;
        // Failed or interrupted builds retain their scratch. Only a subsequent, fully proven recovery
        // can remove it. Never unlink an unverified file that raced into the builder's place.
        {
            using (var index = new SiloCatalogIndex(building, binding, clock))
            {
                await index.InitializeAsync(building: true, cancellationToken).ConfigureAwait(false);
                var walker = new SiloJournalWalker(options.JournalSource, binding, witness);
                var start = await ChooseStartAsync(walker, binding, trust, bound, options.MaximumCheckpointBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (start is { } checkpoint)
                {
                    await index.ApplyCheckpointAsync(checkpoint, cancellationToken).ConfigureAwait(false);
                }
                var end = await walker.WalkAsync(start?.Covers, start?.CoversSha256, async segment =>
                {
                    await index.ApplySegmentAsync(segment.Position, segment.Sha256, segment.Segment.PreviousSha256, segment.Records,
                        segment.Witnessed, cancellationToken).ConfigureAwait(false);
                    return true;
                }, cancellationToken, bound).ConfigureAwait(false);
                var reachedHead = bound.IsReachedBy(end.Last, end.LastSha256);
                if (options.RequireVerifiedPrefix && (end.Reason != SiloPrefixEnd.Tail || !reachedHead))
                    throw new SiloConflictException("silo.archive-recovery-diverged",
                        "The archive journal could not be rebuilt through the authenticated receipt.");
                var unknown = end.Reason != SiloPrefixEnd.Tail || options.SourceMayBeIncomplete || !bound.Known || !reachedHead;
                var reason = end.Reason == SiloPrefixEnd.Tail && unknown ? SiloPrefixEnd.PossiblyIncompleteTail : end.Reason;
                startKind = start is null ? "genesis" : "anchor";
                anchor = start?.Covers;
                var unproven = unknown
                    ? await walker.ReadUnprovenPublicationsAsync(end.Last, cancellationToken).ConfigureAwait(false)
                    : SiloUnprovenScan.Healed;
                await index.RecordAuthorityEndAsync(startKind, anchor, reason, unknown, unproven, cancellationToken).ConfigureAwait(false);
                await index.MarkHistoryAsync(writer, start?.ReachedP4, cancellationToken).ConfigureAwait(false);
                await index.EvaluatePublicationsAsync(stores, null, retryClosed: false, cancellationToken).ConfigureAwait(false);
                await index.SealForReplacementAsync(cancellationToken).ConfigureAwait(false);
            }
            var sealedFiles = SiloCatalogFiles.Capture(target);
            if (File.Exists(building + "-wal") || File.Exists(building + "-journal") || File.Exists(building + "-shm") ||
                !await SiloSqlite.InspectAsync(building, SiloCatalogIndex.Format, metadata, root.Root.Path, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The rebuilt Silo catalog did not seal as a single supported database.");
            using var live = SiloFileLease.Replace(target);
            using var exclusive = SiloFileLease.Replace(building);
            using var replacement = SiloFileLease.Replace(SiloCatalogFiles.Replacement(target));
            sealedFiles.RequireUnchanged();
            original.RequireUnchanged();
            DurableSync.File(building);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(building, SiloCatalogFiles.Replacement(target));
            DurableSync.Directory(root.Root.Path);
        }
        // Replay may take a long time. Re-prove every input, including the sealed replacement,
        // before the first destructive operation, just as for recovery after a process interruption.
        var ready = SiloCatalogFiles.Capture(target);
        faults?.Hit(SiloFaultPoint.AfterReplacementReady);
        ready.RequireUnchanged();
        await SiloCatalogFiles.RecoverAsync(target, SiloCatalogIndex.Format, metadata, faults, cancellationToken).ConfigureAwait(false);
        using var rebuilt = new SiloCatalogIndex(target, binding, clock);
        await rebuilt.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return new(startKind, anchor, await rebuilt.ReadAuthorityAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Choose the newest trusted anchor (#1965 4.5). A checkpoint's covered SHA-256 is the predecessor hash named by the
    /// first segment after it; the authenticated chain from there may hold several trusted <c>anchor</c> records for that
    /// checkpoint, each naming an exact version (and, for a replica, a receipt) of its own. Every one is tried in chain
    /// order until one's exact version reads back with its length and SHA-256 within the reader's bound; only then does
    /// selection fall back to an older checkpoint, and finally to generation 1. A receipt that names other bytes, another
    /// key or another store never qualifies its anchor.
    /// </summary>
    private static async ValueTask<SiloJournalCheckpoint?> ChooseStartAsync(
        SiloJournalWalker walker, SiloStorageBinding binding, ISiloAnchorTrust trust, SiloJournalBound bound, long maximumBytes,
        CancellationToken cancellationToken)
    {
        var source = walker.Source;
        var candidates = new List<(string Key, SiloJournalPosition Covers)>();
        try
        {
            await foreach (var key in source.ListKeysAsync(SiloObjectNamespace.CheckpointPrefix, null, cancellationToken).ConfigureAwait(false))
            {
                if (SiloObjectNamespace.TryParseCheckpointKey(key, out var covers) && bound.Admits(covers))
                {
                    candidates.Add((key, covers));
                }
            }
        }
        catch (SiloStoreUnavailableException)
        {
            return null;
        }
        foreach (var (key, covers) in candidates.OrderByDescending(static candidate => candidate.Covers))
        {
            string? coversSha;
            try
            {
                coversSha = await walker.SuccessorNamedShaAsync(covers, bound, cancellationToken).ConfigureAwait(false);
            }
            catch (SiloInvalidObjectException)
            {
                continue;
            }
            catch (SiloStoreUnavailableException)
            {
                continue;
            }
            if (coversSha is null)
            {
                continue;
            }
            SiloJournalCheckpoint? qualified = null;
            await walker.DiscoverAsync(covers, coversSha, async segment =>
            {
                foreach (var anchor in segment.Records.Select(static record => record.Record).OfType<SiloAnchorRecord>())
                {
                    if (string.Equals(anchor.Checkpoint.Key, key, StringComparison.Ordinal) && anchor.Covers == covers &&
                        string.Equals(anchor.CoversSha256, coversSha, StringComparison.Ordinal) && trust.IsTrusted(anchor, segment.Position) &&
                        await QualifyAsync(source, binding, trust, anchor, maximumBytes, cancellationToken).ConfigureAwait(false) is { } checkpoint)
                    {
                        qualified = checkpoint;
                        return false;
                    }
                }
                return true;
            }, cancellationToken, bound).ConfigureAwait(false);
            if (qualified is not null)
            {
                return qualified;
            }
        }
        return null;
    }

    /// <summary>
    /// One anchor's checkpoint, if its exact version reads back: the anchor's own version in the primary, or the exact
    /// version a verified receipt names in a replica. Anything else leaves this anchor unqualified.
    /// </summary>
    private static async ValueTask<SiloJournalCheckpoint?> QualifyAsync(
        ISiloObjectStore source, SiloStorageBinding binding, ISiloAnchorTrust trust, SiloAnchorRecord anchor, long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (anchor.CheckpointLength > maximumBytes)
        {
            return null;
        }
        var sameStore = string.Equals(source.Descriptor.StoreId, binding.StoreId, StringComparison.Ordinal) &&
            string.Equals(source.Descriptor.Bucket, binding.Bucket, StringComparison.Ordinal);
        var locator = sameStore
            ? anchor.Checkpoint with { StoreId = source.Descriptor.StoreId, Bucket = source.Descriptor.Bucket }
            : trust.ReceiptedCopy(anchor, source.Descriptor) is { } receipted &&
              string.Equals(receipted.StoreId, source.Descriptor.StoreId, StringComparison.Ordinal) &&
              string.Equals(receipted.Bucket, source.Descriptor.Bucket, StringComparison.Ordinal) &&
              string.Equals(receipted.Key, anchor.Checkpoint.Key, StringComparison.Ordinal)
                ? receipted
                : null;
        if (locator is null)
        {
            return null;
        }
        SiloJournalCheckpoint checkpoint;
        try
        {
            var probe = await SiloVerifier.ProbeAsync(source, locator, anchor.CheckpointLength, anchor.CheckpointSha256, TimeProvider.System,
                captureBytes: true, cancellationToken).ConfigureAwait(false);
            if (probe is not { Status: SiloProbeStatus.Verified, Bytes: { } bytes })
            {
                return null;
            }
            checkpoint = SiloJson.ReadCheckpoint(bytes, "journal checkpoint " + anchor.Covers);
        }
        catch (SiloInvalidObjectException)
        {
            return null;
        }
        catch (SiloStoreUnavailableException)
        {
            return null;
        }
        if (!string.Equals(checkpoint.InstanceId, binding.InstanceId, StringComparison.Ordinal) ||
            !string.Equals(checkpoint.StorageBindingId, binding.BindingId, StringComparison.Ordinal))
        {
            throw new SiloConflictException("silo.binding-mismatch",
                $"Journal checkpoint {anchor.Covers} belongs to another instance or storage binding; nothing was read from this bucket.");
        }
        return checkpoint.Covers == anchor.Covers && string.Equals(checkpoint.CoversSha256, anchor.CoversSha256, StringComparison.Ordinal)
            ? checkpoint
            : null;
    }
}

/// <summary>The checkpoint would exceed what any reader accepts; it is refused before anything is written.</summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Internal Silo exception; every instance carries the evidence its handlers need.")]
internal sealed class SiloCheckpointTooLargeException(long length, long maximum)
    : InvalidOperationException($"A checkpoint of {length} bytes exceeds the {maximum}-byte bound every reader enforces; it was not written.")
{
    public long Length { get; } = length;
    public long Maximum { get; } = maximum;
}

/// <summary>
/// Write a checkpoint of the catalog's applied records at its cursor (#1965 4.5). It becomes a trusted anchor only
/// after #1972 seals it in a backup and appends an <c>anchor</c> record with that evidence. A checkpoint larger than the
/// readers' bound is refused rather than written, so the writer never produces one that would disable a rebuild.
/// </summary>
internal sealed class SiloCheckpointWriter(
    SiloCatalogIndex index, SiloObjectSpool spool, ISiloObjectStore local, SiloStorageBinding binding, TimeProvider clock,
    long maximumBytes = SiloJson.MaximumMetadataObjectBytes)
{
    /// <summary>
    /// Returns the anchor record that names the verified checkpoint's exact version, ready for seal evidence. A retry at
    /// an unchanged cursor, after an earlier checkpoint landed but before its anchor was recorded, anchors the one that
    /// landed: the key is create-only, and only the P4 list may have grown since (#1965 4.5). Every path, writing or
    /// anchoring one that landed, requires a persistence-qualified store (5.2).
    /// </summary>
    public async ValueTask<SiloAnchorRecord> WriteAsync(CancellationToken cancellationToken)
    {
        SiloVerifier.ValidateMetadataReadLimit(maximumBytes, nameof(maximumBytes));
        if (!local.Descriptor.PersistenceQualified)
        {
            throw new SiloStoreNotQualifiedException(local.Descriptor.StoreId);
        }
        var (covers, coversSha, entries, reachedP4) = await index.ExportRecordsAsync(cancellationToken).ConfigureAwait(false);
        var checkpoint = new SiloJournalCheckpoint(SiloFormats.JournalCheckpoint, binding.InstanceId, binding.BindingId, covers, coversSha, entries,
            reachedP4);
        var bytes = SiloJson.Serialize(checkpoint);
        var key = SiloObjectNamespace.CheckpointKey(covers);
        SiloAnchorRecord Anchor(string versionId, long length, string sha256) =>
            new(new(local.Descriptor.StoreId, local.Descriptor.Bucket, key, versionId), length, sha256, covers, coversSha);
        if (bytes.Length > maximumBytes)
        {
            // An earlier attempt may have landed within the bound before proof of P4 grew the list at this cursor. Only
            // a new write is held to the bound here. A landed checkpoint within it that this retry may not anchor is a
            // conflict, as it would be at any size; with nothing usable at the key the snapshot is too large to write.
            var occupant = await InspectLandedAsync(key, checkpoint, cancellationToken).ConfigureAwait(false);
            return occupant.Kind switch
            {
                LandedKind.Reusable => Anchor(occupant.VersionId!, occupant.Length, occupant.Sha256!),
                LandedKind.Different => throw Conflict(key, occupant.VersionId!),
                _ => throw new SiloCheckpointTooLargeException(bytes.Length, maximumBytes),
            };
        }
        var sha = SiloHash.Sha256(bytes);
        var name = await spool.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        SiloProbe? occupied = null;
        async ValueTask<SiloProbe> ProbeOccupantAsync(SiloExactLocator locator, CancellationToken token) =>
            occupied = await SiloVerifier.ProbeMetadataOccupantAsync(local, locator, bytes.Length, sha, clock, maximumBytes, token)
                .ConfigureAwait(false);
        try
        {
            var created = await SiloCreateOnly.PutVerifiedAsync(local, key, bytes.Length, sha, SiloCreateOnly.FromBytes(bytes),
                SiloFormats.JournalCheckpoint, binding.BindingId, clock, null, cancellationToken, ProbeOccupantAsync).ConfigureAwait(false);
            return Anchor(created.VersionId, bytes.Length, sha);
        }
        catch (SiloConflictException conflict) when (conflict.Code == "silo.create-only-conflict")
        {
            // An earlier attempt landed, its response perhaps lost, and proof of P4 grew since at the same cursor.
            // Use the same version and bytes already read to resolve the conflict within the configured bound.
            if (occupied is not { Bytes: { } landedBytes })
            {
                throw;
            }
            var occupant = InspectLanded(checkpoint, occupied.Locator.VersionId, landedBytes);
            if (occupant.Kind != LandedKind.Reusable)
            {
                throw;
            }
            return Anchor(occupant.VersionId!, occupant.Length, occupant.Sha256!);
        }
        finally
        {
            // A checkpoint is regenerated from the catalog on retry, and one that landed is found at its key.
            spool.Delete(name);
        }
    }

    private enum LandedKind
    {
        /// <summary>Nothing readable is at the key.</summary>
        Absent,

        /// <summary>The object at the key is larger than the bound, so no reader would accept it.</summary>
        OverBound,

        /// <summary>A checkpoint within the bound that this retry may not anchor, or any other object.</summary>
        Different,

        /// <summary>This cursor's checkpoint of exactly these records, every P4 claim proven now.</summary>
        Reusable,
    }

    private static SiloConflictException Conflict(string key, string versionId) =>
        new("silo.create-only-conflict", $"Key {key} already holds different bytes at {versionId}; it is never replaced.");

    /// <summary>
    /// What is already at this cursor's key, read up to one byte past the bound.
    /// </summary>
    private async ValueTask<(LandedKind Kind, string? VersionId, long Length, string? Sha256)> InspectLandedAsync(
        string key, SiloJournalCheckpoint wanted, CancellationToken cancellationToken)
    {
        (string VersionId, byte[] Bytes) found;
        try
        {
            if (await SiloVerifier.ReadCurrentAsync(local, key, maximumBytes, cancellationToken).ConfigureAwait(false) is not { } current)
            {
                return (LandedKind.Absent, null, 0, null);
            }
            found = current;
        }
        catch (SiloInvalidObjectException)
        {
            return (LandedKind.OverBound, null, 0, null);
        }
        return InspectLanded(wanted, found.VersionId, found.Bytes);
    }

    /// <summary>
    /// An occupant is reusable when it is this binding's checkpoint of exactly these records and every P4 claim it
    /// makes is one the catalog proves now. Its list may be shorter, from before proof grew at the same cursor.
    /// </summary>
    private static (LandedKind Kind, string? VersionId, long Length, string? Sha256) InspectLanded(
        SiloJournalCheckpoint wanted, string versionId, byte[] bytes)
    {
        SiloJournalCheckpoint landed;
        try
        {
            landed = SiloJson.ReadCheckpoint(bytes, "journal checkpoint " + wanted.Covers);
        }
        catch (SiloDataException)
        {
            return (LandedKind.Different, versionId, bytes.Length, null);
        }
        var same = SiloJson.Serialize(landed with { ReachedP4 = [] }).AsSpan().SequenceEqual(SiloJson.Serialize(wanted with { ReachedP4 = [] }));
        var provable = wanted.ReachedP4.ToHashSet();
        var proven = landed.ReachedP4.All(provable.Contains);
        return same && proven
            ? (LandedKind.Reusable, versionId, bytes.Length, SiloHash.Sha256(bytes))
            : (LandedKind.Different, versionId, bytes.Length, null);
    }
}

/// <summary>Journal retention (#1965 4.5): segments behind the newest trusted anchor, except those since the previous one.</summary>
internal static class SiloJournalRetention
{
    /// <summary>
    /// The last position whose segments may be removed, given the positions covered by trusted anchors. With fewer than
    /// two trusted anchors nothing may be removed, because a damaged newest checkpoint must still fall back.
    /// </summary>
    public static SiloJournalPosition? RemovableThrough(IEnumerable<SiloJournalPosition> trustedAnchorCovers)
    {
        var ordered = trustedAnchorCovers.Distinct().Order().ToArray();
        return ordered.Length < 2 ? null : ordered[^2];
    }
}
