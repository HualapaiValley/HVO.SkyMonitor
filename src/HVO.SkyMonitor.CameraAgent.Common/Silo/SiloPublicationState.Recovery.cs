using Microsoft.Data.Sqlite;
using static HVO.SkyMonitor.CameraAgent.Common.Silo.SiloSqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed partial class SiloPublicationState
{
    /// <summary>Adopt only the verified successor history. A matching pending publication settles with its original commit.</summary>
    internal async ValueTask AdoptArchivePrefixAsync(SiloCommittedSegment cutoff, IReadOnlyList<SiloWalkedSegment> suffix,
        SqliteConnection retired, IReadOnlyList<SiloCommittedOperation> formerOperations, CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var head = await ReadHeadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (head.Position is { } current && current >= suffix[^1].Position)
        {
            var imported = await ScalarStringAsync(connection, transaction, """
                SELECT sha256 FROM journal_operations WHERE generation = $g AND sequence = $s AND version_id = $version;
                """, cancellationToken, ("$g", suffix[^1].Position.Generation), ("$s", suffix[^1].Position.Sequence),
                ("$version", suffix[^1].VersionId)).ConfigureAwait(false);
            if (imported == suffix[^1].Sha256) return;
        }
        if (head.Position != cutoff.Position || head.Sha256 != cutoff.Sha256 || head.VersionId != cutoff.VersionId ||
            head.WriterGeneration != cutoff.Position.Generation || suffix.Count != formerOperations.Count)
            throw new InvalidDataException("The publication state is not at the authenticated archive recovery cutoff.");
        var pending = await ReadPendingAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var previous = cutoff.Position;
        var previousSha = cutoff.Sha256;
        for (var index = 0; index < suffix.Count; index++)
        {
            var found = suffix[index];
            var operation = formerOperations[index];
            if (found.Position != new SiloJournalPosition(previous.Generation, previous.Sequence + 1) ||
                found.Segment.Previous != previous || found.Segment.PreviousSha256 != previousSha ||
                operation.Position != found.Position || operation.Sha256 != found.Sha256 || operation.VersionId != found.VersionId ||
                operation.OperationSha256 != SiloJournalWriter.Fingerprint(found.Segment.Records))
                throw new InvalidDataException("The archive segment conflicts with the retired writer's exact commit evidence.");
            if (pending is not null)
            {
                if (pending.Position != found.Position || pending.Sha256 != found.Sha256 || pending.OperationId != operation.OperationId)
                    throw new InvalidDataException("A staged journal write conflicts with the authenticated archive prefix.");
                await ExecuteAsync(connection, transaction, "DELETE FROM journal_pending WHERE pending_key = 1;", cancellationToken)
                    .ConfigureAwait(false);
                pending = null;
            }
            foreach (var publication in found.Segment.Records.OfType<SiloPublishRecord>())
                await AdoptStagedPublicationAsync(connection, transaction, retired, publication, found.Position, cancellationToken)
                    .ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, """
                INSERT INTO journal_operations(operation_id, generation, sequence, sha256, version_id, operation_sha256)
                VALUES($operation, $g, $s, $sha, $version, $fingerprint);
                UPDATE journal_head SET generation = $g, sequence = $s, sha256 = $sha, version_id = $version WHERE head_key = 1;
                """, cancellationToken, ("$g", found.Position.Generation), ("$s", found.Position.Sequence),
                ("$sha", found.Sha256), ("$version", found.VersionId), ("$operation", operation.OperationId),
                ("$fingerprint", operation.OperationSha256)).ConfigureAwait(false);
            (previous, previousSha) = (found.Position, found.Sha256);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask AdoptStagedPublicationAsync(SqliteConnection connection, SqliteTransaction transaction, SqliteConnection retired,
        SiloPublishRecord publication, SiloJournalPosition position, CancellationToken cancellationToken)
    {
        var args = new (string, object?)[]
        {
            ("$group", publication.GroupId), ("$revision", publication.RevisionId)
        };
        var existing = await ScalarStringAsync(connection, transaction, """
            SELECT draft_sha256 FROM staged_groups WHERE group_id = $group AND revision_id = $revision;
            """, cancellationToken, args).ConfigureAwait(false);
        using var lookup = CreateCommand(retired, null, """
            SELECT draft_json, draft_sha256, state FROM staged_groups
            WHERE group_id = $group AND revision_id = $revision AND journal_generation = $g AND journal_sequence = $s
                AND manifest_sha256 = $sha AND manifest_length = $length AND manifest_version_id = $version
                AND state IN ('visible', 'recorded');
            """, [.. args, ("$g", position.Generation), ("$s", position.Sequence), ("$sha", publication.Manifest.Sha256),
                ("$length", publication.Manifest.Length), ("$version", publication.Manifest.Locator.VersionId)]);
        using var row = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await row.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("The retired writer's draft does not match the exact archived publication.");
        var json = row.GetString(0);
        var draftSha = row.GetString(1);
        var settlement = row.GetString(2);
        var draft = System.Text.Json.JsonSerializer.Deserialize<SiloGroupDraft>(json, SiloJson.Options);
        if (draft is null || draft.GroupId != publication.GroupId || draft.RevisionId != publication.RevisionId ||
            draftSha != SiloHash.Sha256(System.Text.Encoding.UTF8.GetBytes(json)) || existing is not null && existing != draftSha ||
            draft.GroupKind != publication.GroupKind || draft.Capture != publication.Capture ||
            draft.PreviousRevisionId != publication.PreviousRevisionId || draft.Members.Count != publication.Members.Count ||
            !draft.Members.Select(static member => (member.ArtifactId, member.ArtifactRevision, member.Length,
                    member.Sha256, member.Facts().Sha256(), member.Required)).ToHashSet()
                .SetEquals(publication.Members.Select(static member => (member.ArtifactId, member.ArtifactRevision,
                    member.Length, member.Sha256, member.FactsSha256, member.Required))))
            throw new InvalidDataException("A retained staged publication conflicts with the authenticated archive revision.");

        if (existing is null)
            await InsertStagedDraftAsync(connection, transaction, draft, json, draftSha, cancellationToken).ConfigureAwait(false);
        foreach (var member in publication.Members)
            await ExecuteAsync(connection, transaction, """
                UPDATE staged_members SET version_id = $version, verified_unix_ms = $verified, put_unresolved_unix_ms = NULL
                WHERE group_id = $group AND revision_id = $revision AND artifact_id = $artifact AND artifact_revision = $member;
                """, cancellationToken, [.. args, ("$version", member.Locator.VersionId),
                    ("$verified", member.Qualification.VerifiedUtc.ToUnixTimeMilliseconds()), ("$artifact", member.ArtifactId),
                    ("$member", member.ArtifactRevision)]).ConfigureAwait(false);
        var updated = await ExecuteAsync(connection, transaction, """
            UPDATE staged_groups SET state = $state, journal_generation = $g, journal_sequence = $s, updated_unix_ms = $now,
                manifest_sha256 = $sha, manifest_length = $length, manifest_version_id = $version, manifest_verified_unix_ms = $verified,
                manifest_put_unresolved_unix_ms = NULL
            WHERE group_id = $group AND revision_id = $revision AND state IN ('staged', 'payloads-qualified', 'manifest-qualified');
            """, cancellationToken, [.. args, ("$state", settlement), ("$g", position.Generation), ("$s", position.Sequence), ("$now", Now()),
                ("$sha", publication.Manifest.Sha256), ("$length", publication.Manifest.Length),
                ("$version", publication.Manifest.Locator.VersionId),
                ("$verified", publication.Manifest.Qualification.VerifiedUtc.ToUnixTimeMilliseconds())]).ConfigureAwait(false);
        if (updated != 1)
            throw new InvalidDataException("The recovered publication conflicts with a settled staged group.");
    }
}
