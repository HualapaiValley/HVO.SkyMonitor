using HVO.SkyMonitor.CameraAgent.Common.Capture.Calibration;
using Microsoft.Data.Sqlite;
using static HVO.SkyMonitor.CameraAgent.Common.Silo.SiloSqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed record SiloRestoreInput(CameraAgentSiloRestoreInput Input, SiloRoleStatus? Role, string? Refusal);

internal sealed record SiloRestoreSelectionPage(CameraAgentSiloRestoreCursor Page, CameraAgentSiloRestoreCursor? Next,
    IReadOnlyList<CameraAgentSiloRestorePublication> Publications, IReadOnlyList<SiloRestoreInput> Inputs, string State, bool Unknown);

internal sealed partial class SiloCatalogIndex
{
    private const int MaximumRestoreInputs = 4096;
    private const int MaximumRestoreDepth = 511;
    private const long MaximumPlanMetadataBytes = SiloJson.MaximumMetadataObjectBytes;

    internal async ValueTask<IReadOnlyList<SiloManifestDependency>> ReadComputeBindingsAsync(string[] sources, CancellationToken cancellationToken)
    {
        if (sources.Length == 0) return [];
        using var lease = await _database.RentAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        using var command = CreateCommand(connection, null, """
            SELECT DISTINCT m.artifact_id, m.artifact_revision, m.sha256
            FROM json_each($sources) requested JOIN publication_members m ON m.artifact_id = requested.value
            JOIN publications p USING(group_id, revision_id)
            WHERE p.state = 'visible' AND m.artifact_revision NOT IN ($rawSidecar, $productSidecar, $calibrationSidecar)
            ORDER BY m.artifact_id, m.artifact_revision, m.sha256;
            """, ("$sources", System.Text.Json.JsonSerializer.Serialize(sources)), ("$rawSidecar", SiloArtifactStorage.RawEvidenceRevision),
            ("$productSidecar", SiloArtifactStorage.ProductEvidenceRevision), ("$calibrationSidecar", CalibrationArtifactPublisher.SiloEvidenceRevision));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<SiloManifestDependency>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            found.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), SiloDependencyKind.Compute, true));
        // A logical ID alone cannot choose a revision where the writer has more than one committed binding.
        return found.GroupBy(static input => input.ArtifactId, StringComparer.Ordinal).Where(static group => group.Count() == 1)
            .Select(static group => group.Single()).ToArray();
    }

    internal async ValueTask<SiloRestoreSelectionPage> ReadRestoreSelectionAsync(CameraAgentSiloRestoreRequest request,
        CameraAgentSiloRestoreCursor cursor, CancellationToken cancellationToken)
    {
        using var lease = await _database.RentAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        using var transaction = BeginReadSnapshot(connection);
        var (end, _) = await ReadCursorAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (request.Cursor is null)
        {
            if (cursor.FromUtc is not null && end is { } tail &&
                await ScalarLongAsync(connection, transaction, """
                    SELECT EXISTS(SELECT 1 FROM publications
                        WHERE generation = $generation AND sequence = $sequence AND state = 'pending');
                    """, cancellationToken, ("$generation", tail.Generation), ("$sequence", tail.Sequence)).ConfigureAwait(false) == 1)
            {
                // Freeze before an in-flight P3 at the tail. Its capture can acquire a sort key at P4, which would
                // otherwise let it enter a subsequent page of this already selected interval.
                end = await PreviousRestoreCutoffAsync(connection, transaction, tail, cancellationToken).ConfigureAwait(false);
            }
            cursor = cursor with { Generation = end?.Generation ?? 0, Sequence = end?.Sequence ?? 0 };
        }
        var cutoff = new SiloJournalPosition(cursor.Generation, cursor.Sequence);
        if (cutoff > (end ?? default))
            throw new InvalidOperationException("The restore cutoff is beyond the current authenticated catalog prefix.");

        var unknown = await UnknownIntervalAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var closure = new RestoreClosure(connection, transaction, request.Selection, cutoff, unknown, cancellationToken);
        var rows = await closure.ReadPageAsync(cursor, request.PageSize, cancellationToken).ConfigureAwait(false);
        var publications = new List<CameraAgentSiloRestorePublication>();
        var state = SiloDisposition.Available;
        foreach (var row in rows.Take(request.PageSize))
        {
            if (!await closure.AddRootAsync(row).ConfigureAwait(false)) continue;
            publications.Add(new(row.Group, row.Revision, row.Kind, row.Outcome ?? (row.State == "visible" ?
                SiloDisposition.Available : SiloDisposition.Pending)));
            if (row.State != "visible")
                state = row.Outcome ?? SiloDisposition.Pending;
        }

        if (rows.Count == 0 && cursor.AfterGroup.Length == 0 && request.Selection is { CaptureId: not null } or { ArtifactId: not null } or { BaseId: not null })
            state = unknown ? SiloDisposition.AuthorityUnproven : SiloDisposition.Missing;
        else if (cursor.FromUtc is not null && (unknown || await closure.HasUnprojectedAsync(cursor).ConfigureAwait(false)))
            state = SiloDisposition.AuthorityUnproven;
        if (closure.Bounded)
            state = "closure-limit";

        var next = rows.Count > request.PageSize
            ? cursor with
            {
                AfterTicks = rows[request.PageSize - 1].Ticks,
                AfterGroup = rows[request.PageSize - 1].Group,
                AfterRevision = rows[request.PageSize - 1].Revision
            }
            : null;
        return new(cursor, next, publications, closure.Inputs, state, unknown);
    }

    private static async ValueTask<SiloJournalPosition?> PreviousRestoreCutoffAsync(SqliteConnection connection,
        SqliteTransaction transaction, SiloJournalPosition tail, CancellationToken cancellationToken)
    {
        if (tail.Sequence > 1) return tail with { Sequence = tail.Sequence - 1 };
        using var command = CreateCommand(connection, transaction, """
            SELECT generation, sequence FROM journal_records WHERE generation < $generation
            ORDER BY generation DESC, sequence DESC, record_index DESC LIMIT 1;
            """, ("$generation", tail.Generation));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? new(reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    private sealed record RestoreGroup(string Group, string Revision, string Kind, string State, string? Outcome,
        long Ticks, string Sha, long ManifestLength, bool Projected);

    private sealed class RestoreClosure(SqliteConnection connection, SqliteTransaction transaction,
        CameraAgentSiloRestoreSelection selection, SiloJournalPosition cutoff, bool unknown, CancellationToken token)
    {
        private readonly Dictionary<(SiloRoleKey Role, string Sha), SiloRestoreInput> _inputs = new();
        private readonly HashSet<(SiloRoleKey Role, string Sha)> _expanded = [];
        private readonly HashSet<(SiloRoleKey Role, string Sha)> _path = [];
        private readonly Dictionary<(string Group, string Revision), SiloGroupManifest> _manifests = new();
        private readonly HashSet<string> _roles = (selection.Roles ?? []).ToHashSet(StringComparer.Ordinal);
        private long _metadataBytes;

        private const string CaptureKinds = "p.group_kind IN ('raw-capture', 'processing-products', 'centered-view', 'centered-archive')";
        private const string Cutoff = "(p.generation, p.sequence) <= ($generation, $sequence)";
        private const string Columns = """
            p.group_id, p.revision_id, p.group_kind, p.state, p.outcome, COALESCE(p.from_utc_ticks, 0), p.manifest_sha256,
            p.manifest_length, p.manifest_json IS NOT NULL
            """;

        public List<SiloRestoreInput> Inputs => [.. _inputs.Values];
        public bool Bounded { get; private set; }

        public async ValueTask<List<RestoreGroup>> ReadPageAsync(CameraAgentSiloRestoreCursor cursor, int size, CancellationToken cancellationToken)
        {
            var capture = selection.CaptureId?.ToString("D");
            var predicate = selection switch
            {
                { CaptureId: not null } => """
                    (p.group_id = $raw OR p.reference_capture_id = $capture OR (p.group_kind IN ('processing-products', 'centered-archive')
                     AND (COALESCE(json_extract(p.manifest_json, '$.provenance.retentionCaptureId'),
                                   replace(json_extract(p.manifest_json, '$.provenance.capture.captureId'), '-', '')) = $raw
                       OR (COALESCE(json_extract(p.manifest_json, '$.provenance.retentionCaptureId'),
                                    json_extract(p.manifest_json, '$.provenance.capture.captureId')) IS NULL AND (p.group_id, p.revision_id) IN (
                         SELECT d.group_id, d.revision_id FROM publication_members m
                         JOIN dependencies d USING (artifact_id, artifact_revision, sha256)
                         WHERE m.group_id = $raw AND m.role = 'raw')))))
                    """,
                { ArtifactId: not null } => """
                    (p.group_id, p.revision_id) IN (SELECT group_id, revision_id FROM publication_members
                       WHERE artifact_id = $artifact AND ($revision IS NULL OR artifact_revision = $revision))
                    """,
                { BaseId: not null } => "p.group_id = $base AND p.revision_id = $revision AND p.group_kind = 'centered-view'",
                _ => $"p.from_utc_ticks >= $from AND p.from_utc_ticks < $to AND {CaptureKinds}"
            };
            // All projections behind this journal cutoff are eligible; later journal records, including late captures
            // with an exposure time before the cursor, cannot enter any page.
            using var command = CreateCommand(connection, transaction, $"""
                SELECT {Columns} FROM publications p WHERE {Cutoff} AND {predicate}
                    AND (COALESCE(p.from_utc_ticks, 0), p.group_id, p.revision_id) > ($after, $group, $afterRevision)
                ORDER BY COALESCE(p.from_utc_ticks, 0), p.group_id, p.revision_id LIMIT $size;
                """, ("$generation", cutoff.Generation), ("$sequence", cutoff.Sequence), ("$capture", capture),
                ("$raw", selection.CaptureId?.ToString("N")), ("$artifact", selection.ArtifactId?.ToString("D")),
                ("$base", selection.BaseId), ("$revision", selection.RevisionId), ("$from", cursor.FromUtc?.UtcTicks),
                ("$to", cursor.ToUtc?.UtcTicks), ("$after", cursor.AfterTicks), ("$group", cursor.AfterGroup),
                ("$afterRevision", cursor.AfterRevision), ("$size", size + 1));
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var result = new List<RestoreGroup>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(ReadGroup(reader));
            return result;
        }

        public async ValueTask<bool> HasUnprojectedAsync(CameraAgentSiloRestoreCursor cursor)
        {
            // The anchor day is authenticated by the publish record's manifest key. A missing projection has no exact
            // time yet. Report a possible gap on intersecting days without claiming an unverified capture is selected.
            var firstDay = cursor.FromUtc!.Value.UtcDateTime.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
            var lastDay = cursor.ToUtc!.Value.AddTicks(-1).UtcDateTime.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
            return await ScalarLongAsync(connection, transaction, $"""
                SELECT EXISTS(SELECT 1 FROM publications p JOIN locators l ON
                  l.kind = 'manifest' AND l.id = p.group_id AND l.revision = p.revision_id AND l.source = 'named'
                WHERE p.state <> 'visible' AND p.from_utc_ticks IS NULL AND {Cutoff} AND {CaptureKinds}
                  AND substr(l.key, 3, 10) BETWEEN $first AND $last);
                """, token, ("$generation", cutoff.Generation), ("$sequence", cutoff.Sequence),
                ("$first", firstDay), ("$last", lastDay)).ConfigureAwait(false) == 1;
        }

        public async ValueTask<bool> AddRootAsync(RestoreGroup row)
        {
            var manifest = await ReadManifestAsync(row).ConfigureAwait(false);
            if (Bounded) return false;
            if (manifest is null && _roles.Count > 0) return row.State != "visible";

            var artifact = selection.ArtifactId?.ToString("D");
            var members = manifest?.Members.Where(m => artifact is null || m.ArtifactId == artifact).ToArray() ?? [];
            if (_roles.Count > 0)
            {
                var matchedArtifacts = members.Where(m => _roles.Contains(m.Role)).Select(static m => m.ArtifactId)
                    .ToHashSet(StringComparer.Ordinal);
                if (matchedArtifacts.Count == 0) return false;
                members = members.Where(m => _roles.Contains(m.Role) || IsSidecar(m) && matchedArtifacts.Contains(m.ArtifactId)).ToArray();
            }

            await AddAsync(new(SiloIdentityKind.Manifest, row.Group, row.Revision), row.Sha, "manifest", true).ConfigureAwait(false);
            if (manifest is not null && !Bounded)
            {
                foreach (var member in members)
                    await AddMemberAsync(member, member.Required || artifact is not null || _roles.Count > 0).ConfigureAwait(false);
                await AddChildrenAsync(manifest, members, 0).ConfigureAwait(false);
            }
            return true;
        }

        private bool Include(SiloManifestDependency dependency) => selection.Purpose switch
        {
            CameraAgentSiloRestorePurpose.Display => dependency.Kind == SiloDependencyKind.Reopen,
            CameraAgentSiloRestorePurpose.Reprocess => dependency.Kind == SiloDependencyKind.Compute,
            _ => true
        };

        private async ValueTask<SiloGroupManifest?> ReadManifestAsync(RestoreGroup row)
        {
            if (!row.Projected) return null;
            var key = (row.Group, row.Revision);
            if (_manifests.TryGetValue(key, out var manifest)) return manifest;
            if (row.ManifestLength > MaximumPlanMetadataBytes - _metadataBytes)
            {
                Bounded = true;
                return null;
            }
            var json = await ScalarStringAsync(connection, transaction, """
                SELECT manifest_json FROM publications WHERE group_id = $group AND revision_id = $revision;
                """, token, ("$group", row.Group), ("$revision", row.Revision)).ConfigureAwait(false);
            if (json is null) return null;
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            // The projected JSON normally has its original byte count. Count the loaded data independently as well.
            if (bytes.Length > MaximumPlanMetadataBytes - _metadataBytes)
            {
                Bounded = true;
                return null;
            }
            manifest = SiloJson.ReadManifest(bytes, $"restore {row.Group}/{row.Revision}");
            _manifests.Add(key, manifest);
            _metadataBytes += bytes.Length;
            return manifest;
        }

        private static bool IsSidecar(SiloManifestMember member) => member.ArtifactRevision is
            SiloArtifactStorage.RawEvidenceRevision or SiloArtifactStorage.ProductEvidenceRevision or CalibrationArtifactPublisher.SiloEvidenceRevision;

        private async ValueTask AddChildrenAsync(SiloGroupManifest manifest, IReadOnlyList<SiloManifestMember> selected, int depth)
        {
            HashSet<string>? sources = null;
            if (selection.Purpose != CameraAgentSiloRestorePurpose.Display && manifest.Provenance.ComputeInputs is { } mappings)
            {
                var members = selected.Select(static member => (member.ArtifactId, member.ArtifactRevision)).ToHashSet();
                sources = mappings.Where(mapping => members.Contains((mapping.ArtifactId, mapping.ArtifactRevision)))
                    .SelectMany(static mapping => mapping.SourceArtifactIds).ToHashSet(StringComparer.Ordinal);
                var bound = manifest.Dependencies.Where(static dependency => dependency.Kind == SiloDependencyKind.Compute)
                    .Select(static dependency => dependency.ArtifactId).ToHashSet(StringComparer.Ordinal);
                foreach (var missing in sources.Where(source => !bound.Contains(source)).Order(StringComparer.Ordinal))
                    await AddAsync(new(SiloIdentityKind.Member, missing, string.Empty), string.Empty, "compute-input", true,
                        SiloDisposition.Unverified).ConfigureAwait(false);
            }

            foreach (var dependency in manifest.Dependencies.Where(Include))
            {
                if (dependency.Kind == SiloDependencyKind.Compute && sources is not null && !sources.Contains(dependency.ArtifactId))
                    continue;
                await AddDependencyAsync(dependency, depth).ConfigureAwait(false);
            }
        }

        private ValueTask AddMemberAsync(SiloManifestMember member, bool required) =>
            AddAsync(new(SiloIdentityKind.Member, member.ArtifactId, member.ArtifactRevision), member.Sha256, member.Role, required);

        private async ValueTask AddDependencyAsync(SiloManifestDependency dependency, int depth)
        {
            var role = new SiloRoleKey(SiloIdentityKind.Member, dependency.ArtifactId, dependency.ArtifactRevision);
            var identity = (role, dependency.Sha256);
            if (Bounded || depth > MaximumRestoreDepth)
            {
                Bounded = true;
                return;
            }
            if (!_path.Add(identity))
            {
                await AddAsync(role, dependency.Sha256, "dependency", dependency.Required, "dependency-cycle").ConfigureAwait(false);
                return;
            }
            try
            {
                var owner = await ReadOwnerAsync(dependency).ConfigureAwait(false);
                var manifest = owner is null ? null : await ReadManifestAsync(owner).ConfigureAwait(false);
                var member = manifest?.Members.Single(m => m.ArtifactId == role.Id && m.ArtifactRevision == role.Revision);
                var refusal = owner is null ? unknown ? SiloDisposition.Unverified : SiloDisposition.Missing :
                    owner.State != "visible" ? owner.Outcome ?? SiloDisposition.Pending : null;
                await AddAsync(role, dependency.Sha256, member?.Role ?? "dependency", dependency.Required, refusal).ConfigureAwait(false);
                if (owner is null || manifest is null || refusal is not null || !dependency.Required || !_expanded.Add(identity) || Bounded)
                    return;

                await AddAsync(new(SiloIdentityKind.Manifest, owner.Group, owner.Revision), owner.Sha, "manifest", true).ConfigureAwait(false);
                // A registered stack's committed science record names its channel and support outputs from the same
                // atomic registration group. Keep their exact sidecars and recipes with the compute input.
                var registration = dependency.Kind == SiloDependencyKind.Compute &&
                    member?.Producer == Capture.Processing.CenteredWindowCoordinator.RegistrationProducer;
                var associatedMembers = manifest.Members.Where(m => registration || m.ArtifactId == role.Id).ToArray();
                foreach (var associated in associatedMembers.Where(m => IsSidecar(m) || registration))
                    await AddMemberAsync(associated, required: true).ConfigureAwait(false);
                await AddChildrenAsync(manifest, associatedMembers, depth + 1).ConfigureAwait(false);
            }
            finally
            {
                _path.Remove(identity);
            }
        }

        private async ValueTask<RestoreGroup?> ReadOwnerAsync(SiloManifestDependency dependency)
        {
            using var command = CreateCommand(connection, transaction, $"""
                SELECT {Columns} FROM publication_members m JOIN publications p USING(group_id, revision_id)
                WHERE m.artifact_id = $id AND m.artifact_revision = $revision AND m.sha256 = $sha
                  AND {Cutoff}
                ORDER BY CASE WHEN p.state = 'visible' THEN 0 ELSE 1 END, p.generation, p.sequence, p.record_index LIMIT 1;
                """, ("$generation", cutoff.Generation), ("$sequence", cutoff.Sequence),
                ("$id", dependency.ArtifactId), ("$revision", dependency.ArtifactRevision), ("$sha", dependency.Sha256));
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadGroup(reader) : null;
        }

        private async ValueTask AddAsync(SiloRoleKey key, string sha, string name, bool required, string? refusal = null)
        {
            var identity = (key, sha);
            if (_inputs.TryGetValue(identity, out var existing))
            {
                _inputs[identity] = existing with
                {
                    Input = existing.Input with { Required = existing.Input.Required || required },
                    Refusal = existing.Refusal ?? refusal
                };
                return;
            }
            if (_inputs.Count >= MaximumRestoreInputs)
            {
                Bounded = true;
                return;
            }
            var role = await ReadRoleAsync(connection, transaction, key, token).ConfigureAwait(false);
            if (role is not null && role.Sha256 != sha)
                refusal = SiloDisposition.Conflict;
            var input = new CameraAgentSiloRestoreInput(KindName(key.Kind), key.Id, key.Revision, sha, name, required);
            _inputs.Add(identity, new(input, role, refusal));
        }

        private static RestoreGroup ReadGroup(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), NullableString(reader, 4), reader.GetInt64(5), reader.GetString(6), reader.GetInt64(7), reader.GetBoolean(8));
    }
}
