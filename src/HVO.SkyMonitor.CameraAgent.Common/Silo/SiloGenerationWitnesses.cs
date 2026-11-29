using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed record SiloGenerationWitnessRecord(
    string BindingId, Guid SetId, long Generation, long HighestPriorGeneration, Guid OperationId, string Target,
    string OpeningSha256, string[] Members)
{
    public const long MaximumGeneration = 999_999;
    private const long IdentityRange = 1L << 40;

    internal static long FirstIdentity(long generation) => checked(generation * IdentityRange);

    public void Validate(string bindingId, Guid setId, long generation, IReadOnlyList<string> members)
    {
        if (BindingId != bindingId || SetId != setId || SetId == Guid.Empty ||
            Generation != generation || Generation is < 1 or > MaximumGeneration ||
            HighestPriorGeneration != Generation - 1 || OperationId == Guid.Empty ||
            !SiloText.IsText(Target, 256) || !SiloHash.IsValid(OpeningSha256) ||
            Members is null || !Members.SequenceEqual(members, StringComparer.Ordinal))
            throw new SiloConflictException("silo.generation-witness-invalid", "A writer generation witness record does not bind the configured set.");
    }
}

internal interface ISiloGenerationWitnessLedger
{
    // Absence counts only after listing the configured live witness succeeded.
    string Id { get; }

    IAsyncEnumerable<(long Generation, byte[] Bytes)> ReadAsync(CancellationToken cancellationToken);

    ValueTask WriteAsync(SiloGenerationWitnessRecord record, byte[] bytes, CancellationToken cancellationToken);
}

/// <summary>Checks every live witness. Partial reservations consume their generation but authenticate no opening.</summary>
internal sealed class SiloGenerationWitnesses
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const int RecordLimit = 4096;
    private readonly SiloStorageBinding _binding;
    private readonly Guid _setId;
    private readonly ISiloGenerationWitnessLedger[] _ledgers;
    private readonly string[] _members;

    public SiloGenerationWitnesses(SiloStorageBinding binding, Guid setId, IReadOnlyList<ISiloGenerationWitnessLedger> ledgers)
    {
        _binding = binding;
        _setId = setId;
        _ledgers = ledgers.OrderBy(static witness => witness.Id, StringComparer.Ordinal).ToArray();
        _members = _ledgers.Select(static witness => witness.Id).ToArray();
        if (setId == Guid.Empty || _members.Length is < 1 or > 2 ||
            _members.Any(static id => !SiloText.IsToken(id, 128)) ||
            _members.Distinct(StringComparer.Ordinal).Count() != _members.Length)
            throw new ArgumentException("A writer generation requires a bound backup witness and its configured archive witness.", nameof(ledgers));
    }

    internal async ValueTask<SiloGenerationEvidence> ReadAsync(CancellationToken cancellationToken)
    {
        var observations = new Dictionary<long, (SiloGenerationWitnessRecord Record, string Sha256, int Count)>();
        foreach (var ledger in _ledgers)
        {
            var generations = new HashSet<long>();
            await foreach (var (generation, bytes) in ledger.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!generations.Add(generation))
                    throw new SiloConflictException("silo.generation-witness-duplicate", "A witness returned a writer generation twice.");
                var record = Parse(bytes);
                record.Validate(_binding.BindingId, _setId, generation, _members);
                var digest = SiloHash.Sha256(bytes);
                if (observations.TryGetValue(generation, out var current) && current.Sha256 != digest)
                    throw new SiloConflictException("silo.generation-witness-fork", "Independent witnesses disagree about an issued generation.");
                observations[generation] = (record, digest, current.Count + 1);
            }
        }
        var complete = observations.Values.Where(item => item.Count == _ledgers.Length).Select(static item => item.Record).ToArray();
        var highest = observations.Keys.DefaultIfEmpty(0).Max();
        if (highest > 1 && !complete.Any(static item => item.Generation == 1))
            throw new SiloConflictException("silo.generation-witness-unbound", "The live witness set lost its first binding.");
        return new(highest, complete) { Observed = observations.Values.Select(static item => item.Record).ToArray() };
    }

    internal async ValueTask BindLossGenesisAsync(long predecessor, string source, string openingSha256,
        CancellationToken cancellationToken)
    {
        var before = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (before.Complete.Any(record => record.Generation == 1 && record.OpeningSha256 == openingSha256))
            return;
        if (predecessor != 1 || before.Highest > 1)
            throw new InvalidDataException("The lost primary's initial generation is unproved by its independent witnesses.");
        var genesis = before.Observed.SingleOrDefault() ??
            new SiloGenerationWitnessRecord(_binding.BindingId, _setId, 1, 0, _setId, source, openingSha256, _members);
        if (genesis.Target != source || genesis.OpeningSha256 != openingSha256)
            throw new InvalidDataException("A live witness names a different initial writer.");
        await ReserveAsync(0, genesis.OperationId, genesis.Target, genesis.OpeningSha256, cancellationToken).ConfigureAwait(false);
    }

    internal static void RequireActivationWitnesses(SiloGenerationEvidence evidence, long predecessor, Guid operationId, string target)
    {
        if (evidence.Complete.LongCount(record => record.Generation <= predecessor) != predecessor ||
            evidence.Highest > predecessor + 1 ||
            evidence.Observed.Any(record => record.Generation > predecessor && (record.OperationId != operationId || record.Target != target)))
            throw new InvalidDataException("The complete live witnesses do not authorize this recovery and predecessor.");
    }

    internal async ValueTask ReserveAsync(long highest, Guid operationId, string target, string openingSha256,
        CancellationToken cancellationToken)
    {
        var generation = checked(highest + 1);
        var record = new SiloGenerationWitnessRecord(_binding.BindingId, _setId, generation, highest, operationId,
            target, openingSha256, _members);
        record.Validate(_binding.BindingId, _setId, generation, _members);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        foreach (var ledger in _ledgers)
            await ledger.WriteAsync(record, bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Open only after the previous writer and its mutations have been fenced by the installer.</summary>
    internal async ValueTask<(SiloCommittedSegment Opening, SiloGenerationEvidence Evidence)> OpenAfterFenceAsync(
        SiloJournalWriter writer, SiloJournalHead predecessor, Guid operationId, string target,
        IReadOnlyDictionary<string, long> identityFloors, CancellationToken cancellationToken, DateTimeOffset? activationUtc = null)
    {
        var before = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (predecessor.Position is not { } prefixEnd || !SiloHash.IsValid(predecessor.Sha256) ||
            !before.Complete.Any(record => record.Generation == predecessor.WriterGeneration))
            throw new SiloConflictException("silo.generation-unproven", "The stopped writer's generation is not proven by its independent witnesses.");
        var highest = before.Highest;
        if (activationUtc is not null)
        {
            RequireActivationWitnesses(before, predecessor.WriterGeneration, operationId, target);
            // The journal segment is stable across an interruption between witness reservation and SQLite staging.
            highest = predecessor.WriterGeneration;
        }
        if (highest >= SiloGenerationWitnessRecord.MaximumGeneration)
            throw new SiloConflictException("silo.generation-exhausted", "The Silo writer generation range is exhausted.");
        var generation = checked(highest + 1);
        var floor = SiloGenerationWitnessRecord.FirstIdentity(generation);
        var upperBound = SiloGenerationWitnessRecord.FirstIdentity(generation + 1);
        if (!identityFloors.TryGetValue("capture-sequence", out var capture) || capture != floor ||
            !identityFloors.TryGetValue("capture-control-version", out var control) || control != floor ||
            identityFloors.Values.Any(value => value < floor || value >= upperBound))
            throw new SiloConflictException("silo.generation-floors-unproven", "The recovered writer's identity floors must be inside its reserved generation.");
        var opening = new SiloGenerationOpenRecord(generation, "recovery", highest, identityFloors, prefixEnd,
            predecessor.Sha256, Witnesses: JsonSerializer.SerializeToElement(new { setId = _setId, operationId, target, members = _members }, Json));
        SiloGenerationEvidence? published = null;
        var committed = await writer.OpenGenerationAsync(opening, async (segment, digest, token) =>
        {
            await ReserveAsync(highest, operationId, target, digest, token).ConfigureAwait(false);
            published = await ReadAsync(token).ConfigureAwait(false);
            if (published.Highest != generation || !published.IsWitnessed(opening, segment.Position, digest))
                throw new SiloConflictException("silo.generation-witness-incomplete", "The generation opening did not read back from its complete live witness set.");
        }, cancellationToken, activationUtc).ConfigureAwait(false);
        return (committed, published ?? await ReadAsync(cancellationToken).ConfigureAwait(false));
    }

    private static SiloGenerationWitnessRecord Parse(byte[] bytes)
    {
        if (bytes.Length is < 1 or > RecordLimit)
            throw new SiloConflictException("silo.generation-witness-invalid", "The generation witness record is outside its format bounds.");
        return JsonSerializer.Deserialize<SiloGenerationWitnessRecord>(bytes, Json) ??
            throw new SiloConflictException("silo.generation-witness-invalid", "The generation witness record is absent.");
    }

    internal static string FileName(long generation) => generation.ToString("D6", CultureInfo.InvariantCulture) + ".json";

    internal static long ReadGeneration(string name)
    {
        if (name.Length != 11 || !name.EndsWith(".json", StringComparison.Ordinal) ||
            !long.TryParse(name.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            generation < 1 || generation > SiloGenerationWitnessRecord.MaximumGeneration)
            throw new SiloConflictException("silo.generation-witness-invalid", "A generation witness has an invalid name.");
        return generation;
    }

    internal static async ValueTask<byte[]> ReadFileAsync(PhysicalRoot root, string relative, CancellationToken cancellationToken)
    {
        var path = root.Resolve(relative);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            RecordLimit, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var lease = stream.ConfigureAwait(false);
        if (stream.Length is < 1 or > RecordLimit)
            throw new SiloConflictException("silo.generation-witness-invalid", "A generation witness exceeds its record size limit.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.ReadByte() != -1)
            throw new SiloConflictException("silo.generation-witness-invalid", "A generation witness grew while it was read.");
        return bytes;
    }
}

internal sealed record SiloGenerationEvidence(long Highest, IReadOnlyList<SiloGenerationWitnessRecord> Complete) : ISiloGenerationWitness
{
    internal IReadOnlyList<SiloGenerationWitnessRecord> Observed { get; init; } = Complete;

    public bool IsWitnessed(SiloGenerationOpenRecord open, SiloJournalPosition position, string openingSegmentSha256) =>
        open.Generation == position.Generation && position.Sequence == 1 &&
        Complete.Any(record => record.Generation == position.Generation && record.OpeningSha256 == openingSegmentSha256 &&
            record.HighestPriorGeneration == open.HighestPriorGeneration);
}

/// <summary>The external backup target provides a bound generation directory on durable storage.</summary>
internal sealed class SiloBackupGenerationLedger(string id, PhysicalRoot root) : ISiloGenerationWitnessLedger
{
    public string Id => id;

    public async IAsyncEnumerable<(long Generation, byte[] Bytes)> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(root.Path, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var generation = SiloGenerationWitnesses.ReadGeneration(name);
            yield return (generation, await SiloGenerationWitnesses.ReadFileAsync(root, name, cancellationToken).ConfigureAwait(false));
        }
    }

    public async ValueTask WriteAsync(SiloGenerationWitnessRecord record, byte[] bytes, CancellationToken cancellationToken)
    {
        var name = SiloGenerationWitnesses.FileName(record.Generation);
        try
        {
            await AtomicPublisher.PublishAsync(root, name, PublishMode.CreateNew,
                (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemFaultException exception) when (exception.Kind == FileSystemFaultKind.AlreadyExists)
        {
            // A retry or a competing takeover is resolved by exact readback.
        }
        var observed = await SiloGenerationWitnesses.ReadFileAsync(root, name, cancellationToken).ConfigureAwait(false);
        if (!observed.AsSpan().SequenceEqual(bytes))
            throw new SiloConflictException("silo.generation-witness-conflict", "The backup witness already reserved this generation.");
    }
}

/// <summary>The independent archive writes witness records under a separately granted create-only namespace.</summary>
internal sealed class SiloArchiveGenerationLedger(ISiloObjectStore store, Guid setId, TimeProvider clock) : ISiloGenerationWitnessLedger
{
    private readonly string _prefix = $"meta/recovery-witness/{setId:N}/";

    public string Id => store.Descriptor.StoreId;

    public async IAsyncEnumerable<(long Generation, byte[] Bytes)> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var key in store.ListKeysAsync(_prefix, null, cancellationToken).ConfigureAwait(false))
        {
            var generation = SiloGenerationWitnesses.ReadGeneration(key[_prefix.Length..]);
            var current = await SiloVerifier.ReadCurrentAsync(store, key, SiloGenerationWitnesses.RecordLimit, cancellationToken)
                .ConfigureAwait(false) ?? throw new SiloConflictException("silo.generation-witness-missing", "A listed archive witness is no longer readable.");
            yield return (generation, current.Bytes);
        }
    }

    public async ValueTask WriteAsync(SiloGenerationWitnessRecord record, byte[] bytes, CancellationToken cancellationToken)
    {
        var key = _prefix + SiloGenerationWitnesses.FileName(record.Generation);
        await SiloCreateOnly.PutVerifiedAsync(store, key, bytes.LongLength, SiloHash.Sha256(bytes),
            SiloCreateOnly.FromBytes(bytes), "hvo.cameraagent.silo.generation-witness/1", record.BindingId, clock,
            afterPut: null, cancellationToken).ConfigureAwait(false);
    }
}
