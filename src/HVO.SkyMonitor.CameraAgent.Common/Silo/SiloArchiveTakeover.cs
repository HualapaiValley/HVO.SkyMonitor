using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Offline promotion of the stock Silo replicas authorized by an independently retained receipt.</summary>
internal sealed class SiloArchiveTakeover : IDisposable
{
    internal const string Mount = "/run/hvo-silo-takeover";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SiloArchiveStore _archive;
    private readonly SiloArchiveStore _authority;
    private readonly SiloReplicaIntake _intake;
    private readonly SiloCommittedSegment _cutoff;
    private readonly CameraAgentSiloArchiveReceipt _receipt;
    private readonly PhysicalRoot _input;

    private SiloArchiveTakeover(SiloArchiveStore archive, SiloArchiveStore authority, SiloReplicaIntake intake,
        SiloCommittedSegment cutoff, CameraAgentSiloArchiveReceipt receipt, PhysicalRoot input, string? lostSourceDaemonId)
    {
        _archive = archive;
        _authority = authority;
        _intake = intake;
        _cutoff = cutoff;
        _receipt = receipt;
        _input = input;
        LostSourceDaemonId = lostSourceDaemonId;
    }

    private sealed record IntakeRequest(long Generation, long Sequence, string HeadSha256, string HeadVersionId,
        CameraAgentSiloArchiveReceipt Receipt, string? LostSourceDaemonId = null);

    internal string? LostSourceDaemonId { get; }

    internal sealed record Promotion(JsonElement Authority, IReadOnlyList<SiloRemapRecord> Remaps);

    internal SiloArchiveGenerationLedger Ledger(Guid id, TimeProvider clock) => new(_authority.Objects, id, clock);

    internal static async ValueTask<SiloArchiveTakeover?> OpenAsync(IConfiguration configuration, SiloInstalledSettings settings,
        TimeProvider clock, string mount, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(mount)) return null;
        var root = PhysicalRoot.Open(mount);
        var input = JsonSerializer.Deserialize<IntakeRequest>(
            await SiloGenerationWitnesses.ReadFileAsync(root, "input.json", cancellationToken).ConfigureAwait(false), Json)
            ?? throw new InvalidDataException("The archive takeover request is missing.");
        if (input.LostSourceDaemonId is null &&
            new SiloJournalPosition(input.Receipt.ReceiptGeneration, input.Receipt.ReceiptSequence) >
                new SiloJournalPosition(input.Generation, input.Sequence))
        {
            // Check the sealed operation evidence before binding witnesses or changing the writer.
            using var verified = await OpenRetiredAsync(root, settings.Binding, cancellationToken).ConfigureAwait(false);
        }
        var admin = (await File.ReadAllLinesAsync(root.Resolve("archive-admin"), cancellationToken).ConfigureAwait(false));
        var current = configuration.GetSection("CameraAgent:SiloArchive");
        var marker = SiloArchiveStore.ReadMarker(current);
        var authoritySettings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Archive:AccessKey"] = admin[0],
            ["Archive:SecretKey"] = admin[1],
            ["Archive:Endpoint"] = current["Endpoint"],
            ["Archive:AuthorityPem"] = current["AuthorityPem"]
        }).Build().GetSection("Archive");
        var archive = SiloArchiveStore.Create(current, marker, clock);
        try
        {
            var authority = SiloArchiveStore.Create(authoritySettings, marker, clock);
            try
            {
                await archive.VerifyAsync(cancellationToken).ConfigureAwait(false);
                await authority.VerifyAsync(cancellationToken).ConfigureAwait(false);
                var access = await File.ReadAllTextAsync(root.Resolve("root-user"), cancellationToken).ConfigureAwait(false);
                var secret = await File.ReadAllTextAsync(root.Resolve("root-password"), cancellationToken).ConfigureAwait(false);
                return new(archive, authority, new SiloReplicaIntake(settings.Endpoint, access.Trim(), secret.Trim()),
                    new(new(input.Generation, input.Sequence), input.HeadSha256, input.HeadVersionId), input.Receipt, root, input.LostSourceDaemonId);
            }
            catch
            {
                authority.Dispose();
                throw;
            }
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    internal async ValueTask BindGenesisAsync(Guid setId, PhysicalRoot witness, TimeProvider clock, CancellationToken cancellationToken)
    {
        var bytes = await SiloGenerationWitnesses.ReadFileAsync(witness, SiloGenerationWitnesses.FileName(1), cancellationToken)
            .ConfigureAwait(false);
        var record = JsonSerializer.Deserialize<SiloGenerationWitnessRecord>(bytes, Json)
            ?? throw new InvalidDataException("The external backup genesis is missing.");
        record.Validate(_archive.Marker.SourceBindingId, setId, 1, ["backup-target", _archive.Marker.StoreId]);
        await Ledger(setId, clock).WriteAsync(record, bytes, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<Promotion> PromoteAsync(SiloStateRoot root, SiloStorageBinding binding, ISiloObjectStore local,
        SiloPublicationState state, SiloGenerationEvidence witnesses, TimeProvider clock, CancellationToken cancellationToken)
    {
        var through = new SiloJournalPosition(_receipt.ReceiptGeneration, _receipt.ReceiptSequence);
        if (through.Generation > _cutoff.Position.Generation ||
            _archive.Marker.SourceBindingId != binding.BindingId || _receipt.StoreId != _archive.Marker.StoreId ||
            _receipt.Bucket != _archive.Marker.Bucket)
            throw new InvalidDataException("The authenticated archive receipt does not bind the retired writer and archive.");
        var verification = new SiloArchiveVerification(_archive, clock);
        var exactReceipt = new SiloCommittedSegment(through, _receipt.ReceiptSha256, _receipt.ReceiptVersionId);
        var reference = new SiloPublicationRef(_receipt.GroupId, _receipt.RevisionId,
            new(_receipt.PublicationGeneration, _receipt.PublicationSequence), _receipt.PublicationIndex);
        _ = await verification.ReadReceiptAsync(exactReceipt, reference, verifyCopies: true, cancellationToken).ConfigureAwait(false);

        var head = await state.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        var writer = await state.ReadWriterEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var checkpoint = writer with { Head = _cutoff.Position, HeadSha256 = _cutoff.Sha256 };
        var certificate = checkpoint with { Head = through, HeadSha256 = exactReceipt.Sha256 };
        var previewName = $"archive-recovery-{_cutoff.Sha256}-{exactReceipt.Sha256}.json";
        var preview = root.Root.Resolve(previewName);
        var stores = new SiloStoreSet(local, _archive.Objects);
        if (through <= _cutoff.Position)
        {
            if (await state.ReadCommittedSegmentAsync(through, cancellationToken).ConfigureAwait(false) != exactReceipt)
                throw new InvalidDataException("The archive receipt conflicts with the exact commit in the sealed writer's history.");
            if (!File.Exists(preview))
            {
                var projection = await SiloCatalog.RebuildAsync(root, binding, stores, witnesses, SiloNoAuthorityEvidence.Instance, clock,
                    new(_archive.Objects, SourceMayBeIncomplete: true, Writer: certificate, RequireVerifiedPrefix: true), cancellationToken)
                    .ConfigureAwait(false);
                await SavePreviewAsync(projection.Authority).ConfigureAwait(false);
            }
            return new(await ReadPreviewAsync().ConfigureAwait(false), []);
        }
        var walker = new SiloJournalWalker(_archive.Objects, binding, witnesses);
        var suffix = new List<SiloWalkedSegment>();
        var end = await walker.WalkAsync(_cutoff.Position, _cutoff.Sha256, segment =>
        {
            suffix.Add(segment);
            return ValueTask.FromResult(true);
        }, cancellationToken, SiloJournalBound.Of(certificate)).ConfigureAwait(false);
        if (end.Reason != SiloPrefixEnd.Tail || end.Last != through || end.LastSha256 != exactReceipt.Sha256 ||
            suffix.Count == 0 || suffix[^1].VersionId != exactReceipt.VersionId)
            throw new InvalidDataException("The archive does not extend the sealed cutoff through the authenticated exact receipt.");
        using var retired = LostSourceDaemonId is not null ? null :
            await OpenRetiredAsync(_input, binding, cancellationToken).ConfigureAwait(false);
        List<SiloCommittedOperation>? operations = null;
        if (retired is not null)
        {
            operations = await ReadFormerOperationsAsync(retired, through, cancellationToken).ConfigureAwait(false);
        }
        var manifests = new Dictionary<(string GroupId, string RevisionId), SiloGroupManifest>();

        if (head.Position == _cutoff.Position && !File.Exists(preview))
        {
            var projection = await SiloArchiveRecovery.RebuildThroughReceiptAsync(root, binding, stores, _archive,
                witnesses, SiloNoAuthorityEvidence.Instance, checkpoint, _receipt, clock, cancellationToken).ConfigureAwait(false);
            await SavePreviewAsync(projection.Authority).ConfigureAwait(false);
        }
        var archiveAuthority = await ReadPreviewAsync().ConfigureAwait(false);

        var remaps = new Dictionary<(SiloObjectIdentity, SiloExactLocator), SiloRemapRecord>();
        foreach (var entry in suffix)
        {
            var segment = new SiloCommittedSegment(entry.Position, entry.Sha256, entry.VersionId);
            var locator = _archive.SegmentLocator(segment);
            var bytes = await SiloVerifier.ReadExactMetadataAsync(_archive.Objects, locator, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("An authenticated archive segment is no longer available.");
            await RestoreAsync(locator, bytes.LongLength, segment.Sha256).ConfigureAwait(false);
            foreach (var publication in entry.Segment.Records.OfType<SiloPublishRecord>())
            {
                var manifest = publication.Manifest;
                if (retired is null)
                {
                    var replica = _archive.ReplicaOf(manifest.Locator);
                    var manifestBytes = await SiloVerifier.ReadExactMetadataAsync(_archive.Objects, replica, cancellationToken)
                        .ConfigureAwait(false);
                    if (manifestBytes is null || manifestBytes.LongLength != manifest.Length ||
                        SiloHash.Sha256(manifestBytes) != manifest.Sha256)
                        throw new InvalidDataException("An archived publication has no exact manifest for recovering its staged identity.");
                    var verified = SiloArchiveVerification.ReadManifest(manifestBytes, entry.Segment, publication);
                    manifests.Add((publication.GroupId, publication.RevisionId), verified);
                }
                await RestoreNamedAsync(manifest.Locator, manifest.Length, manifest.Sha256).ConfigureAwait(false);
                foreach (var member in publication.Members)
                    await RestoreNamedAsync(member.Locator, member.Length, member.Sha256).ConfigureAwait(false);
            }
            foreach (var anchor in entry.Segment.Records.OfType<SiloAnchorRecord>())
                await RestoreNamedAsync(anchor.Checkpoint, anchor.CheckpointLength, anchor.CheckpointSha256).ConfigureAwait(false);
            foreach (var receipt in entry.Segment.Records.OfType<SiloArchiveReceiptRecord>())
            {
                var proof = await verification.ReadReceiptAsync(segment,
                    new(receipt.GroupId, receipt.RevisionId, receipt.Publication, receipt.PublicationIndex), verifyCopies: false, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var copy in proof.Copies)
                {
                    if (await _archive.WasExpiredAsync(copy.Locator, cancellationToken).ConfigureAwait(false)) continue;
                    var target = await RestoreAsync(copy.Locator, copy.Identity.Length, copy.Identity.Sha256).ConfigureAwait(false);
                    remaps.TryAdd((copy.Identity, copy.Locator),
                        new(copy.Identity, copy.Locator, target, receipt.VerifiedUtc, SiloFormats.ExactGetSha256, true));
                }
            }
        }

        await state.AdoptArchivePrefixAsync(_cutoff, suffix, retired, operations, manifests, cancellationToken).ConfigureAwait(false);
        return new(archiveAuthority, remaps.Values.ToArray());

        async ValueTask SavePreviewAsync(SiloAuthorityReport authority)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(authority, Json);
            await AtomicPublisher.PublishAsync(root.Root, previewName, PublishMode.CreateNew,
                (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken).ConfigureAwait(false);
        }

        async ValueTask<JsonElement> ReadPreviewAsync()
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(preview, cancellationToken).ConfigureAwait(false));
            return document.RootElement.Clone();
        }

        ValueTask<SiloExactLocator> RestoreAsync(SiloExactLocator locator, long length, string sha) =>
            _intake.RestoreAsync(_archive.Objects, locator, local, length, sha, binding.BindingId,
                root.Root.Resolve(SiloStateRoot.SpoolDirectoryName), clock, cancellationToken);

        async ValueTask RestoreNamedAsync(SiloExactLocator original, long length, string sha)
        {
            if (original.StoreId != binding.StoreId || original.Bucket != binding.Bucket)
                throw new InvalidDataException("An archived publication names another writer's store.");
            var replica = _archive.ReplicaOf(original);
            if (await _archive.WasExpiredAsync(replica, cancellationToken).ConfigureAwait(false)) return;
            var probe = await _archive.ProbeAsync(new(SiloIdentityKind.Manifest, "takeover", "1", sha, length),
                replica, captureBytes: false, cancellationToken).ConfigureAwait(false);
            if (probe.Status == SiloProbeStatus.Absent) return;
            if (probe.Status != SiloProbeStatus.Verified)
                throw new InvalidDataException("An archived publication's exact bytes could not be verified.");
            await RestoreAsync(replica, length, sha).ConfigureAwait(false);
        }
    }

    internal static async ValueTask<SqliteConnection> OpenRetiredAsync(PhysicalRoot input, SiloStorageBinding binding,
        CancellationToken cancellationToken)
    {
        var path = input.Resolve("retired.db");
        var files = SiloFiles.Capture(path, path + "-wal", path + "-journal", path + "-shm");
        if (!File.Exists(path) || File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm"))
            throw new InvalidDataException("Retired Silo writer evidence must be a sealed single database.");
        var connection = await SiloSqlite.OpenImmutableAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            using var read = SiloSqlite.BeginReadSnapshot(connection);
            if (!await SiloSqlite.ValidateAsync(connection, read, SiloPublicationState.Format,
                SiloPublicationState.BindingMetadata(binding), cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Retired Silo writer evidence is empty.");
            files.RequireUnchanged();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<List<SiloCommittedOperation>> ReadFormerOperationsAsync(SqliteConnection connection, SiloJournalPosition through,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id, sequence, sha256, version_id, operation_sha256 FROM journal_operations
            WHERE generation = $g AND sequence BETWEEN $first AND $last ORDER BY sequence;
            """;
        command.Parameters.AddWithValue("$g", through.Generation);
        command.Parameters.AddWithValue("$first", _cutoff.Position.Sequence + 1);
        command.Parameters.AddWithValue("$last", through.Sequence);
        using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var operations = new List<SiloCommittedOperation>();
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            operations.Add(new(rows.GetString(0), new(through.Generation, rows.GetInt64(1)), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        return operations;
    }

    public void Dispose()
    {
        _intake.Dispose();
        _authority.Dispose();
        _archive.Dispose();
    }
}
