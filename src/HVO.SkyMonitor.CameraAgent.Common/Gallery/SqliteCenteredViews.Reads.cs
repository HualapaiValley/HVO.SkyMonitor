using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Gallery;

internal sealed partial class SqliteCenteredViews
{
    // A standalone capture can be projected into a centered view after acquisition.
    // Its committed manifest carries the shutter even when acquisition had no centered run.
    internal async ValueTask<ArtifactManifestV2?> ReadCommittedRawManifestAsync(Guid captureId, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT manifest_json, manifest_sha256 FROM raw_captures
            WHERE capture_id = $capture AND state = 'committed';
            """, ("$capture", captureId.ToString("N")));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var bytes = await reader.GetFieldValueAsync<byte[]>(0, cancellationToken).ConfigureAwait(false);
        if (CaptureContractJson.ComputeManifestSha256(bytes) != reader.GetString(1))
            throw new InvalidDataException("The contributing raw manifest differs from its committed checksum.");
        var result = CaptureContractJson.ParseManifest(bytes);
        if (!result.IsValid || result.Document?.Manifest is not { } manifest || manifest.Descriptor.Capture.CaptureId != captureId)
            throw new InvalidDataException("The committed raw manifest does not describe the contributing capture.");
        return manifest;
    }

    public async ValueTask<CenteredViewCurrent?> ReadCurrentAsync(CenteredViewStream stream, CancellationToken cancellationToken = default)
    {
        var streamId = StreamId(stream);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (silo is not null)
            return await ReadSiloCurrentAsync(connection, Identity(stream.Camera), streamId, cancellationToken).ConfigureAwait(false);
        return await ReadCurrentAsync(connection, null, streamId, cameraId: null, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CenteredViewCurrent?> ReadLastLiveAsync(CameraKey camera, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(camera);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (silo is not null)
            return await ReadSiloCurrentAsync(connection, Identity(camera), streamId: null, cancellationToken).ConfigureAwait(false);
        return await ReadCurrentAsync(connection, null, streamId: null, Identity(camera), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CenteredView?> ReadLatestSingleAsync(CenteredViewStream stream, CancellationToken cancellationToken = default)
    {
        var streamId = StreamId(stream);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT b.base_id, b.definition, b.registered_utc,
                   r.revision_id, r.change_order, r.published_utc, r.manifest, r.layers
            FROM processing_centered_view_bases b
            JOIN processing_centered_view_revisions r ON r.base_id = b.base_id
            WHERE b.stream_id = $stream AND b.kind = $kind AND b.recomputed_from IS NULL
            ORDER BY b.reference_order DESC, r.change_order DESC;
            """, ("$stream", streamId), ("$kind", (int)CenteredViewKind.Single));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var view = ReadView(reader);
            if (await IsSiloViewVisibleAsync(view.Base.BaseId, view.Revision.RevisionId, cancellationToken).ConfigureAwait(false))
                return view;
        }
        return null;
    }

    public ValueTask<IReadOnlyList<CenteredViewArchiveBase>> ReadArchiveAsync(
        CenteredViewStream stream, Guid referenceCaptureId, CancellationToken cancellationToken = default) =>
        ReadReferenceBasesAsync(StreamId(stream), referenceCaptureId, cancellationToken);

    internal async ValueTask<CenteredView?> ReadRegisteredBaseAsync(CenteredViewStream stream, Guid referenceCaptureId,
        CenteredViewKind kind, CancellationToken cancellationToken, bool includePending = false)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT b.base_id, b.definition, b.registered_utc,
                   r.revision_id, r.change_order, r.published_utc, r.manifest, r.layers
            FROM processing_centered_view_bases b
            JOIN processing_centered_view_revisions r ON r.base_id = b.base_id
            WHERE b.stream_id = $stream AND b.reference_id = $reference AND b.kind = $kind AND b.recomputed_from IS NULL
            ORDER BY r.change_order LIMIT 1;
            """, ("$stream", StreamId(stream)), ("$reference", referenceCaptureId), ("$kind", (int)kind));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var view = ReadView(reader);
        return includePending ||
            await IsSiloViewVisibleAsync(view.Base.BaseId, view.Revision.RevisionId, cancellationToken).ConfigureAwait(false) ? view : null;
    }

    internal ValueTask<IReadOnlyList<CenteredViewArchiveBase>> ReadArchiveAsync(
        Guid referenceCaptureId, CancellationToken cancellationToken) =>
        ReadReferenceBasesAsync(null, referenceCaptureId, cancellationToken);

    internal const string ArchiveBasesByReferenceSql = """
        SELECT b.base_id, b.definition, b.registered_utc,
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order DESC LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_changes c
             WHERE c.base_id = b.base_id AND c.selected_live = 1 ORDER BY change_order DESC LIMIT 1)
        FROM processing_centered_view_bases b
        WHERE b.reference_id = $reference
        ORDER BY b.kind, b.recomputed_from IS NOT NULL, b.registered_utc, b.base_id;
        """;

    internal const string ArchiveBasesByStreamAndReferenceSql = """
        SELECT b.base_id, b.definition, b.registered_utc,
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order DESC LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_changes c
             WHERE c.base_id = b.base_id AND c.selected_live = 1 ORDER BY change_order DESC LIMIT 1)
        FROM processing_centered_view_bases b
        WHERE b.stream_id = $stream AND b.reference_id = $reference
        ORDER BY b.kind, b.recomputed_from IS NOT NULL, b.registered_utc, b.base_id;
        """;

    private async ValueTask<IReadOnlyList<CenteredViewArchiveBase>> ReadReferenceBasesAsync(
        string? streamId, Guid referenceCaptureId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(referenceCaptureId, Guid.Empty);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var siloRead = silo is null ? null : TryEnterSiloRead(cancellationToken);
        if (silo is not null && siloRead is null) return [];
        using var command = streamId is null
            ? CreateCommand(connection, null, ArchiveBasesByReferenceSql, ("$reference", referenceCaptureId))
            : CreateCommand(connection, null, ArchiveBasesByStreamAndReferenceSql, ("$stream", streamId), ("$reference", referenceCaptureId));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<CenteredViewArchiveBase>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var viewBase = ReadArchiveBase(reader, referenceCaptureId);
            if (ReadNullableText(reader, 3) is not { } initial) continue;
            string? latest = reader.GetString(4);
            var live = ReadNullableText(reader, 5);
            var initialVisible = true;
            if (silo is not null)
            {
                if (!silo.AuthorityVerified) continue;
                var visible = await silo.Index.ReadVisibleViewRevisionsAsync(viewBase.BaseId, cancellationToken).ConfigureAwait(false);
                if (visible.Count == 0) continue;
                initialVisible = visible.Contains(initial);
                latest = null;
                using var revisions = CreateCommand(connection, null, """
                    SELECT revision_id FROM processing_centered_view_revisions WHERE base_id = $base ORDER BY change_order DESC;
                    """, ("$base", viewBase.BaseId));
                using var candidates = await revisions.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await candidates.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var candidate = candidates.GetString(0);
                    if (!visible.Contains(candidate)) continue;
                    latest = candidate;
                    break;
                }
                if (latest is null) continue;
                live = await silo.Index.ReadLastVisibleLiveRevisionAsync(viewBase.BaseId, cancellationToken).ConfigureAwait(false);
                if (!silo.AuthorityVerified) continue;
            }
            values.Add(new(viewBase, initial, latest, live) { InitialRevisionVisible = initialVisible });
        }
        return values.AsReadOnly();
    }

    // Microsoft.Data.Sqlite binds GUID columns as uppercase text. Transform the
    // requested values so the comparison still seeks the reference index.
    internal const string ArchiveBatchSql = """
        SELECT b.base_id, b.definition, b.registered_utc,
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_revisions r
             WHERE r.base_id = b.base_id ORDER BY change_order DESC LIMIT 1),
            (SELECT revision_id FROM processing_centered_view_changes c
             WHERE c.base_id = b.base_id AND c.selected_live = 1 ORDER BY change_order DESC LIMIT 1),
            CASE WHEN $silo THEN (SELECT json_group_array(revision_id ORDER BY change_order DESC)
                FROM processing_centered_view_revisions r WHERE r.base_id = b.base_id) END,
            b.reference_id
        FROM processing_centered_view_bases b
        WHERE b.reference_id IN (SELECT upper(value) FROM json_each($references))
        ORDER BY b.reference_id, b.kind, b.recomputed_from IS NOT NULL, b.registered_utc, b.base_id;
        """;

    internal async ValueTask<ILookup<Guid, CenteredViewArchiveBase>> ReadArchiveBatchAsync(
        IReadOnlyList<Guid> referenceCaptureIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenceCaptureIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(referenceCaptureIds.Count, SqliteCameraAgentGallery.MaximumPageSize);
        if (referenceCaptureIds.Contains(Guid.Empty))
            throw new ArgumentOutOfRangeException(nameof(referenceCaptureIds), "Archive reference capture IDs must be nonempty.");
        cancellationToken.ThrowIfCancellationRequested();
        var values = new List<(Guid Reference, CenteredViewArchiveBase Archive)>();
        if (referenceCaptureIds.Count == 0) return values.ToLookup(static item => item.Reference, static item => item.Archive);

        // Join raw-ingress startup before taking the Silo read operation, as on the single-reference path.
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var operation = silo is null ? null : TryEnterSiloRead(cancellationToken);
        var rows = new List<(Guid Reference, CenteredViewBase Base, string Initial, string Latest, string? Live, string[]? Revisions)>();
        if (silo is null || operation is not null)
        {
            using var command = CreateCommand(connection, null, ArchiveBatchSql,
                ("$references", JsonSerializer.Serialize(referenceCaptureIds)), ("$silo", silo is not null));
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (ReadNullableText(reader, 3) is not { } initial) continue;
                var reference = reader.GetGuid(7);
                rows.Add((reference, ReadArchiveBase(reader, reference), initial, reader.GetString(4), ReadNullableText(reader, 5),
                    silo is null ? null : Parse<string[]>(reader.GetString(6))));
            }
        }

        if (silo is null)
        {
            foreach (var row in rows)
                values.Add((row.Reference, new(row.Base, row.Initial, row.Latest, row.Live)));
        }
        else if (rows.Count > 0 && silo.AuthorityVerified)
        {
            var visible = await silo.Index.ReadVisibleArchiveRevisionsAsync(
                rows.Select(static row => row.Base.BaseId), cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visible.TryGetValue(row.Base.BaseId, out var revisions) ||
                    row.Revisions!.FirstOrDefault(revisions.Visible.Contains) is not { } latest)
                    continue;
                values.Add((row.Reference, new(row.Base, row.Initial, latest, revisions.LastLive)
                {
                    InitialRevisionVisible = revisions.Visible.Contains(row.Initial)
                }));
            }
            if (!silo.AuthorityVerified) values.Clear();
        }
        return values.ToLookup(static item => item.Reference, static item => item.Archive);
    }

    public async ValueTask<CenteredView?> ReadRevisionAsync(string baseId, string revisionId, CancellationToken cancellationToken = default)
    {
        ValidateHash(baseId);
        ValidateHash(revisionId);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var view = await ReadExactAsync(connection, null, baseId, revisionId, cancellationToken).ConfigureAwait(false);
        if (silo is null || view is null) return view;
        using var operation = TryEnterSiloRead(cancellationToken);
        if (operation is null ||
            await silo.Index.ReadPublicationAsync(baseId, revisionId, cancellationToken).ConfigureAwait(false) is not { ReachedP4: true } ||
            !silo.AuthorityVerified)
            return null;

        var reopened = await silo.Catalog.ReopenAsync(baseId, revisionId, cancellationToken, operation).ConfigureAwait(false);
        if (!reopened.Reopenable)
        {
            var blocking = reopened.Blocking.ToArray();
            var status = blocking.Any(static item => item.Damaged || item.Disposition == SiloDisposition.Conflict) ||
                reopened.ClosedOutcome == SiloDisposition.Conflict ? CameraAgentArtifactReadStatus.Conflict
                : blocking.Any(static item => item.Disposition == SiloDisposition.TemporarilyUnavailable) ||
                    reopened.ClosedOutcome == SiloDisposition.TemporarilyUnavailable ? CameraAgentArtifactReadStatus.Unavailable
                : blocking.Any(static item => item.Disposition is SiloDisposition.Missing or SiloDisposition.PolicyExpired) ||
                    reopened.ClosedOutcome is SiloDisposition.Missing or SiloDisposition.PolicyExpired ? CameraAgentArtifactReadStatus.Gone
                : CameraAgentArtifactReadStatus.Unavailable;
            throw new CenteredViewReopenException(view.Base.Definition.Reference.Capture.CaptureId, status,
                status == CameraAgentArtifactReadStatus.Gone &&
                (reopened.ClosedOutcome == SiloDisposition.PolicyExpired || reopened.ClosedOutcome is null && blocking.Length > 0) &&
                blocking.All(static item => item.Disposition == SiloDisposition.PolicyExpired));
        }
        return silo.AuthorityVerified ? view : null;
    }

    public async ValueTask<CenteredViewStream?> ReadReferenceStreamAsync(CameraKey camera, Guid referenceCaptureId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentOutOfRangeException.ThrowIfEqual(referenceCaptureId, Guid.Empty);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT base_id, definition FROM processing_centered_view_bases
            WHERE camera_id = $camera AND reference_id = $reference ORDER BY stream_id, base_id;
            """, ("$camera", Identity(camera)), ("$reference", referenceCaptureId));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        CenteredViewStream? stream = null;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await HasVisibleBaseAsync(reader.GetString(0), cancellationToken).ConfigureAwait(false)) continue;
            var candidate = Parse<CenteredViewBaseDefinition>(reader.GetString(1)).Stream;
            if (candidate.Camera != camera || stream is not null && stream != candidate)
                throw new InvalidDataException("The exact reference capture has conflicting centered publication scopes.");
            stream = candidate;
        }
        return stream;
    }

    internal async ValueTask<List<(CenteredViewBase Base, long Order)>> ReadContributorBasesAsync(
        ExposureKey exposure, long afterOrder, int limit, CancellationToken cancellationToken, bool includePending = false)
    {
        ValidatePage(afterOrder, limit);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT b.base_id, b.definition, b.registered_utc, m.registered_order
            FROM processing_centered_view_members m
            JOIN processing_centered_view_bases b ON b.base_id = m.base_id
            WHERE m.exposure_id = $exposure AND m.registered_order > $after
            ORDER BY m.registered_order;
            """, ("$exposure", ExposureIdentity(exposure)), ("$after", afterOrder));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<(CenteredViewBase, long)>(limit);
        while (values.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (includePending || await HasVisibleBaseAsync(reader.GetString(0), cancellationToken).ConfigureAwait(false))
                values.Add((ReadBase(reader), reader.GetInt64(3)));
        }
        return values;
    }

    public ValueTask<CenteredViewBase?> ReadBaseAsync(string baseId, CancellationToken cancellationToken = default) =>
        ReadBaseAsync(baseId, includePending: false, cancellationToken);

    internal async ValueTask<CenteredViewBase?> ReadBaseAsync(string baseId, bool includePending, CancellationToken cancellationToken)
    {
        ValidateHash(baseId);
        if (!includePending && !await HasVisibleBaseAsync(baseId, cancellationToken).ConfigureAwait(false)) return null;
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT base_id, definition, registered_utc
            FROM processing_centered_view_bases WHERE base_id = $base;
            """, ("$base", baseId));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadBase(reader) : null;
    }

    public async ValueTask<IReadOnlyList<CenteredViewRevision>> ReadRevisionsAsync(
        string baseId, long afterOrder, int limit, CancellationToken cancellationToken = default)
    {
        ValidateHash(baseId);
        ValidatePage(afterOrder, limit);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT revision_id, change_order, published_utc, manifest, layers
            FROM processing_centered_view_revisions
            WHERE base_id = $base AND change_order > $after
            ORDER BY change_order;
            """, ("$base", baseId), ("$after", afterOrder));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<CenteredViewRevision>();
        while (values.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await IsSiloViewVisibleAsync(baseId, reader.GetString(0), cancellationToken).ConfigureAwait(false))
                values.Add(ProjectRevision(reader, baseId, 0));
        }
        return values.AsReadOnly();
    }

    public async ValueTask<IReadOnlyList<CenteredViewLiveInterval>> ReadLiveHistoryAsync(
        string baseId, long afterOrder, int limit, CancellationToken cancellationToken = default)
    {
        ValidateHash(baseId);
        ValidatePage(afterOrder, limit);
        if (silo is not null)
        {
            using var operation = TryEnterSiloRead(cancellationToken);
            if (operation is null) return [];
            var live = await silo.Index.ReadVisibleLiveIntervalsAsync(baseId, afterOrder, limit, cancellationToken).ConfigureAwait(false);
            return live.Select(static item => new CenteredViewLiveInterval(item.GroupId, item.RevisionId, item.StartedOrder,
                item.StartedUtc, item.EndedOrder, item.EndedUtc)).ToArray();
        }
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, """
            SELECT revision_id, started_order, started_utc, ended_order, ended_utc
            FROM processing_centered_view_intervals
            WHERE base_id = $base AND started_order > $after
            ORDER BY started_order LIMIT $limit;
            """, ("$base", baseId), ("$after", afterOrder), ("$limit", limit));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<CenteredViewLiveInterval>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            values.Add(ReadInterval(reader, baseId, 0));
        return values.AsReadOnly();
    }

    public async ValueTask<IReadOnlyList<CenteredViewChange>> ReadChangesAsync(
        CenteredViewStream stream, long afterOrder, int limit, CancellationToken cancellationToken = default)
    {
        var streamId = StreamId(stream);
        ValidatePage(afterOrder, limit);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var siloRead = silo is null ? null : TryEnterSiloRead(cancellationToken);
        if (silo is not null && siloRead is null) return [];
        using var command = CreateCommand(connection, null, """
            SELECT change_order, committed_utc, base_id, revision_id, selected_live
            FROM processing_centered_view_changes
            WHERE stream_id = $stream AND change_order > $after
            ORDER BY change_order;
            """, ("$stream", streamId), ("$after", afterOrder));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<CenteredViewChange>();
        while (values.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var change = new CenteredViewChange(reader.GetInt64(0), ReadTime(reader, 1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4));
            if ((silo is null ||
                    silo.AuthorityVerified &&
                    await silo.Index.HasVisibleViewManifestAsync(change.BaseId, change.RevisionId, cancellationToken).ConfigureAwait(false)) &&
                (silo is null || !change.SelectedLive ||
                    silo.AuthorityVerified &&
                    await silo.Index.HasLiveIssueAsync(change.BaseId, change.Order, cancellationToken).ConfigureAwait(false)) &&
                (silo is null || silo.AuthorityVerified))
                values.Add(change);
        }
        return values.AsReadOnly();
    }

    public async ValueTask<CenteredViewSavedSelection?> ReadSavedAsync(
        string owner, Guid selectionId, CancellationToken cancellationToken = default)
    {
        ValidateText(owner);
        ArgumentOutOfRangeException.ThrowIfEqual(selectionId, Guid.Empty);
        if (silo is { BindingVerified: false }) return null;
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadSavedAsync(connection, null, owner, selectionId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> HasVisibleBaseAsync(string baseId, CancellationToken cancellationToken)
    {
        if (silo is null) return true;
        using var operation = TryEnterSiloRead(cancellationToken);
        return operation is not null && await silo.Index.HasVisibleViewAsync(baseId, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CenteredViewCurrent?> ReadCurrentAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string? streamId, string? cameraId, CancellationToken token)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT b.base_id, b.definition, b.registered_utc,
                   r.revision_id, r.change_order, r.published_utc, r.manifest, r.layers,
                   i.revision_id, i.started_order, i.started_utc, i.ended_order, i.ended_utc
            FROM processing_centered_view_intervals i
            JOIN processing_centered_view_bases b ON b.base_id = i.base_id
            JOIN processing_centered_view_revisions r ON r.base_id = i.base_id AND r.revision_id = i.revision_id
            WHERE i.ended_order IS NULL AND (i.stream_id = $stream OR i.camera_id = $camera);
            """, ("$stream", streamId), ("$camera", cameraId));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            return null;
        var view = ReadView(reader);
        return new(view, ReadInterval(reader, view.Base.BaseId, 8));
    }

    private static async ValueTask<CenteredView?> ReadExactAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string baseId, string revisionId, CancellationToken token)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT b.base_id, b.definition, b.registered_utc,
                   r.revision_id, r.change_order, r.published_utc, r.manifest, r.layers
            FROM processing_centered_view_bases b
            JOIN processing_centered_view_revisions r ON r.base_id = b.base_id
            WHERE b.base_id = $base AND r.revision_id = $revision;
            """, ("$base", baseId), ("$revision", revisionId));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadView(reader) : null;
    }

    private static async ValueTask<CenteredView?> ReadViewAsync(SqliteConnection connection, SqliteTransaction transaction,
        string baseId, bool first, CancellationToken token)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT b.base_id, b.definition, b.registered_utc,
                   r.revision_id, r.change_order, r.published_utc, r.manifest, r.layers
            FROM processing_centered_view_bases b
            JOIN processing_centered_view_revisions r ON r.base_id = b.base_id
            WHERE b.base_id = $base AND r.change_order = (
                SELECT CASE WHEN $first THEN min(change_order) ELSE max(change_order) END
                FROM processing_centered_view_revisions WHERE base_id = $base
            );
            """, ("$base", baseId), ("$first", first));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadView(reader) : null;
    }

    private static async ValueTask<CenteredViewSavedSelection?> ReadSavedAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string owner, Guid selectionId, CancellationToken token)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT base_id, revision_id, saved_utc, enabled_layers FROM processing_centered_view_selections
            WHERE owner = $owner AND selection_id = $id;
            """, ("$owner", owner), ("$id", selectionId));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? new(selectionId, reader.GetString(0), reader.GetString(1), Array.AsReadOnly(Parse<string[]>(reader.GetString(3))),
                ReadTime(reader, 2))
            : null;
    }

    private static CenteredViewBase ReadArchiveBase(SqliteDataReader reader, Guid reference)
    {
        var view = ReadBase(reader);
        if (view.Definition.Reference?.Input?.Raw?.Capture?.CaptureId != reference)
            throw new InvalidDataException("A centered archive base has an invalid reference capture identity.");
        return view;
    }

    private static CenteredViewBase ReadBase(SqliteDataReader reader)
    {
        var definition = Parse<CenteredViewBaseDefinition>(reader.GetString(1));
        return new(reader.GetString(0), definition with
        {
            Contributors = Array.AsReadOnly(definition.Contributors.ToArray()),
            Window = definition.Window is { } window ? window with { Slots = Array.AsReadOnly(window.Slots.ToArray()) } : null
        },
            ReadTime(reader, 2));
    }

    private static CenteredView ReadView(SqliteDataReader reader)
    {
        var viewBase = ReadBase(reader);
        return new(viewBase, ProjectRevision(reader, viewBase.BaseId, 3));
    }

    private static CenteredViewRevision ProjectRevision(SqliteDataReader reader, string baseId, int start)
    {
        var manifest = Parse<OverlayManifestV1>(reader.GetString(start + 3));
        return new(reader.GetString(start), baseId, reader.GetInt64(start + 1), ReadTime(reader, start + 2),
            manifest with { Layers = Array.AsReadOnly(manifest.Layers.ToArray()) },
            Array.AsReadOnly(Parse<CenteredViewLayer[]>(reader.GetString(start + 4))));
    }

    private static CenteredViewLiveInterval ReadInterval(SqliteDataReader reader, string baseId, int start) =>
        new(baseId, reader.GetString(start), reader.GetInt64(start + 1), ReadTime(reader, start + 2),
            ReadNullableOrder(reader, start + 3), ReadNullableTime(reader, start + 4));
}
