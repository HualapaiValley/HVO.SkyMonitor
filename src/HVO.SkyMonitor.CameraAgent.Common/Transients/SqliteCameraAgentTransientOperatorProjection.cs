using System.Security.Cryptography;
using System.Text;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

internal sealed partial class SqliteCameraAgentTransientOperatorProjection : ICameraAgentTransientOperatorProjection
{
    internal const int DefaultPageSize = 25;
    internal const int MaximumPageSize = 100;
    private const int MaximumExtractionBytes = 1024 * 1024;
    private const int MaximumAssessmentBytes = 256 * 1024;
    private readonly string _root;
    private readonly string _databasePath;
    private readonly int _busyTimeoutSeconds;
    private readonly IRawCaptureIngress _rawIngress;

    public SqliteCameraAgentTransientOperatorProjection(
        IOptions<CameraAgentHostOptions> options,
        IRawCaptureIngress rawIngress)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(rawIngress);
        _root = Path.GetFullPath(options.Value.RawIngressRoot);
        _databasePath = Path.Combine(_root, "journal", "raw-ingress.db");
        _busyTimeoutSeconds = options.Value.RawIngressSqliteBusyTimeoutSeconds;
        _rawIngress = rawIngress;
    }

    public async ValueTask<CameraAgentTransientOperatorPage> GetPageAsync(
        CameraAgentTransientOperatorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var pageSize = query.PageSize ?? DefaultPageSize;
        if (pageSize is < 1 or > MaximumPageSize)
        {
            throw new CameraAgentTransientOperatorQueryException(
                $"Page size must be between 1 and {MaximumPageSize}.");
        }
        var from = query.UseObservationTime ? query.FromUtc?.UtcTicks : query.FromUtc?.ToUnixTimeMilliseconds();
        var to = query.UseObservationTime ? query.ToUtc?.UtcTicks : query.ToUtc?.ToUnixTimeMilliseconds();
        if (from > to)
        {
            throw new CameraAgentTransientOperatorQueryException("The time range is invalid.");
        }
        var cursor = DecodeCursor(query.Cursor, from, to, query.UseObservationTime);
        await _rawIngress.InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var hasRuntime = await RuntimeTableExistsAsync(connection, cancellationToken).ConfigureAwait(false);
        var hasSources = query.UseObservationTime &&
            await TableExistsAsync(connection, "transient_candidate_sources", cancellationToken).ConfigureAwait(false);
        using var command = CreateSummaryCommand(connection, cursor, from, to, pageSize, hasRuntime, query.UseObservationTime, hasSources);
        long? total = query.UseObservationTime ? 0 : null;
        var rows = new List<SummaryRow>(pageSize + 1);
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = await ReadSummaryRowAsync(reader, cancellationToken).ConfigureAwait(false);
                if (query.UseObservationTime)
                {
                    var candidate = row.Candidate with
                    {
                        ObservationStartedUtc = await reader.IsDBNullAsync(12, cancellationToken).ConfigureAwait(false) ? null : new DateTimeOffset(reader.GetInt64(12), TimeSpan.Zero),
                        ObservationEndedUtc = await reader.IsDBNullAsync(13, cancellationToken).ConfigureAwait(false) ? null : new DateTimeOffset(reader.GetInt64(13), TimeSpan.Zero)
                    };
                    row = row with { Candidate = candidate };
                    total = reader.GetInt64(14);
                }
                rows.Add(row);
            }
        }
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }
        return new CameraAgentTransientOperatorPage(
            rows.Select(static row => row.Candidate).ToArray(),
            hasMore && rows.Count > 0 ? EncodeCursor(rows[^1], from, to, query.UseObservationTime) : null, total);
    }

    public async ValueTask<CameraAgentTransientOperatorDetail?> GetCandidateAsync(
        Guid candidateId,
        CancellationToken cancellationToken)
    {
        if (candidateId == Guid.Empty)
        {
            return null;
        }
        await _rawIngress.InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        ProjectedRow row;
        var hasRuntime = await RuntimeTableExistsAsync(connection, cancellationToken).ConfigureAwait(false);
        using (var command = CreateDetailCommand(connection, candidateId, hasRuntime))
        {
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            row = await ReadAndValidateRowAsync(reader, cancellationToken).ConfigureAwait(false);
        }

        var sources = await ReadSourcesAsync(connection, candidateId, cancellationToken).ConfigureAwait(false);
        var centeredSources = await ReadCenteredSourcesAsync(connection, row.Centered, cancellationToken).ConfigureAwait(false);
        return new CameraAgentTransientOperatorDetail(
            ProjectSummary(row),
            ProjectCandidateEvidence(row.Candidate, row.Phase),
            ProjectExtraction(row.Causal, row.Phase),
            ProjectExtraction(row.Centered, row.Phase),
            ProjectAssessment(row.Assessment, row.Phase),
            ProjectFinal(row.Finalization, row.Phase),
            sources,
            centeredSources);
    }

    // Resolve only the immutable centered receipt's own raw artifact and checksum.
    // Sequence neighbours cannot establish membership in this extraction.
    private static async ValueTask<IReadOnlyList<CameraAgentTransientOperatorSource>> ReadCenteredSourcesAsync(
        SqliteConnection connection,
        TransientCandidateExtractionDescriptorV1? extraction,
        CancellationToken cancellationToken)
    {
        if (extraction is not { CenteredContextConverged: true } ||
            !await TableExistsAsync(connection, "raw_captures", cancellationToken).ConfigureAwait(false))
        {
            return [];
        }
        var sources = new List<CameraAgentTransientOperatorSource>();
        foreach (var (source, ordinal) in extraction.OrderedSources.Select(static (source, ordinal) => (source, ordinal)))
        {
            var evidence = source.Source;
            var artifact = evidence.Locator.Artifact;
            if (artifact.Role != HVO.SkyMonitor.AgentCore.FrameArtifactRole.Raw)
            {
                continue;
            }
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT capture_id, capture_sequence, exposure_started_unix_ms
                FROM raw_captures
                WHERE raw_artifact_id = $artifact AND payload_sha256 = $checksum COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$artifact", artifact.ArtifactId.ToString("N"));
            command.Parameters.AddWithValue("$checksum", artifact.ChecksumSha256);
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sources.Add(new CameraAgentTransientOperatorSource(
                    ordinal, evidence.EvidenceId, artifact.ArtifactId, artifact.Role,
                    Guid.ParseExact(reader.GetString(0), "N"), reader.GetInt64(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                    evidence.ObservationStartedUtc, evidence.ObservationEndedUtc, (int)source.Position));
            }
        }
        return sources;
    }

    internal const int MaximumSources = 64;

    // Sources join the candidate journal to the raw-ingress captures in the
    // same database; a journal without the source schema yields no links.
    private bool _sourceSchemaPresent;

    private async ValueTask<IReadOnlyList<CameraAgentTransientOperatorSource>> ReadSourcesAsync(
        SqliteConnection connection,
        Guid candidateId,
        CancellationToken cancellationToken)
    {
        // The source schema cannot disappear once seen, so only its absence is re-probed.
        if (!Volatile.Read(ref _sourceSchemaPresent))
        {
            if (!await TableExistsAsync(connection, "transient_candidate_sources", cancellationToken).ConfigureAwait(false) ||
                !await TableExistsAsync(connection, "raw_captures", cancellationToken).ConfigureAwait(false))
            {
                return [];
            }
            Volatile.Write(ref _sourceSchemaPresent, true);
        }
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.source_ordinal, s.evidence_id, s.artifact_id, s.artifact_role,
                   raw.capture_id, raw.capture_sequence, raw.exposure_started_unix_ms,
                   s.observation_started_utc_ticks, s.observation_ended_utc_ticks
            FROM transient_candidate_sources s
            JOIN raw_captures raw ON raw.raw_capture_row_id = s.raw_capture_row_id
            WHERE s.candidate_id = $candidate
            ORDER BY s.source_ordinal
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$candidate", candidateId.ToString("N"));
        command.Parameters.AddWithValue("$limit", MaximumSources);
        var sources = new List<CameraAgentTransientOperatorSource>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var role = reader.GetInt32(3);
            sources.Add(new CameraAgentTransientOperatorSource(
                reader.GetInt32(0),
                Guid.ParseExact(reader.GetString(1), "N"),
                Guid.ParseExact(reader.GetString(2), "N"),
                Enum.IsDefined(typeof(HVO.SkyMonitor.AgentCore.FrameArtifactRole), role) ? (HVO.SkyMonitor.AgentCore.FrameArtifactRole)role : null,
                Guid.ParseExact(reader.GetString(4), "N"),
                reader.GetInt64(5),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
                new DateTimeOffset(reader.GetInt64(7), TimeSpan.Zero),
                new DateTimeOffset(reader.GetInt64(8), TimeSpan.Zero)));
        }
        return sources;
    }

    private static async ValueTask<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
        command.Parameters.AddWithValue("$name", tableName);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L) == 1;
    }

    private static async ValueTask<ProjectedRow> ReadAndValidateRowAsync(
        SqliteDataReader reader,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(reader.GetString(0), "N", out var candidateId) || candidateId == Guid.Empty ||
            !Guid.TryParseExact(reader.GetString(1), "N", out var eventId) || eventId == Guid.Empty || candidateId == eventId)
        {
            throw Corrupt();
        }
        var eventState = ReadEventState(reader.GetString(2));
        var phase = ReadPhase(reader.GetString(3));
        var created = ReadTime(reader.GetInt64(4));
        var updated = ReadTime(reader.GetInt64(5));
        if (updated < created)
        {
            throw Corrupt();
        }

        var candidatePayload = await ReadPayloadAsync(
            reader, 6, 7, 8, TransientContractJson.MaximumCandidateBytes, cancellationToken).ConfigureAwait(false);
        var finalizationPayload = await ReadPayloadAsync(
            reader, 9, 10, 11, TransientCandidateDeliveryJson.MaximumFinalizationBytes, cancellationToken).ConfigureAwait(false);
        var causalPayload = await ReadPayloadAsync(
            reader, 12, 13, 14, MaximumExtractionBytes, cancellationToken).ConfigureAwait(false);
        var centeredPayload = await ReadPayloadAsync(
            reader, 15, 16, 17, MaximumExtractionBytes, cancellationToken).ConfigureAwait(false);
        var assessmentPayload = await ReadPayloadAsync(
            reader, 18, 19, 20, MaximumAssessmentBytes, cancellationToken).ConfigureAwait(false);

        var candidate = ParseCandidate(candidatePayload, candidateId, eventId);
        var finalization = ParseFinalization(finalizationPayload, candidateId, eventId);
        var candidateStateNull = await reader.IsDBNullAsync(21, cancellationToken).ConfigureAwait(false);
        if (candidate is null && phase is not ("reserved" or "quarantined") ||
            (candidate is null) != candidateStateNull ||
            candidate is not null && !string.Equals(
                candidate.State.ToString(), reader.GetString(21), StringComparison.Ordinal) ||
            phase is "finalized" && finalization is null ||
            finalization is not null && !string.Equals(finalization.Event.State.ToString(), eventState, StringComparison.Ordinal))
        {
            throw Corrupt();
        }
        var row = new ProjectedRow(
            candidateId,
            eventId,
            eventState,
            phase,
            created,
            updated,
            candidate?.State.ToString() ?? (phase == "quarantined" ? "Unavailable" : "PendingContext"),
            candidate,
            finalization,
            null,
            null,
            null);
        var causal = ParseExtraction(causalPayload, row, TransientTemporalBackgroundKind.CausalProvisional);
        return row with
        {
            Causal = causal,
            Centered = ParseObservationExtraction(centeredPayload, causalPayload, row),
            Assessment = ParseAssessment(assessmentPayload, row)
        };
    }

    private static async ValueTask<SummaryRow> ReadSummaryRowAsync(
        SqliteDataReader reader,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(reader.GetString(0), "N", out var candidateId) || candidateId == Guid.Empty ||
            !Guid.TryParseExact(reader.GetString(1), "N", out var eventId) || eventId == Guid.Empty || candidateId == eventId)
        {
            throw Corrupt();
        }
        var eventState = ReadEventState(reader.GetString(2));
        var phase = ReadPhase(reader.GetString(3));
        var created = ReadTime(reader.GetInt64(4));
        var updated = ReadTime(reader.GetInt64(5));
        if (updated < created)
        {
            throw Corrupt();
        }
        var hasCandidate = reader.GetBoolean(7);
        var hasFinalization = reader.GetBoolean(8);
        if (!hasCandidate && phase is not ("reserved" or "quarantined") ||
            hasCandidate && await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ||
            !hasCandidate && !await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ||
            phase == "finalized" && !hasFinalization)
        {
            throw Corrupt();
        }
        var candidateState = !hasCandidate
            ? phase == "quarantined" ? "Unavailable" : "PendingContext"
            : Enum.TryParse<TransientCandidateState>(reader.GetString(6), ignoreCase: false, out var parsedState)
                ? parsedState.ToString()
                : throw Corrupt();
        var candidate = new CameraAgentTransientOperatorCandidate(
            candidateId,
            eventId,
            candidateState,
            eventState,
            phase,
            created,
            updated,
            StageState(reader.GetBoolean(9), phase),
            StageState(reader.GetBoolean(10), phase),
            StageState(reader.GetBoolean(11), phase),
            StageState(hasFinalization, phase));
        return new SummaryRow(candidate, created, candidateId);
    }

    private static async ValueTask<Payload?> ReadPayloadAsync(
        SqliteDataReader reader,
        int identityOrdinal,
        int lengthOrdinal,
        int payloadOrdinal,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var identityNull = await reader.IsDBNullAsync(identityOrdinal, cancellationToken).ConfigureAwait(false);
        var lengthNull = await reader.IsDBNullAsync(lengthOrdinal, cancellationToken).ConfigureAwait(false);
        var payloadNull = await reader.IsDBNullAsync(payloadOrdinal, cancellationToken).ConfigureAwait(false);
        if (identityNull && lengthNull && payloadNull)
        {
            return null;
        }
        if (identityNull || lengthNull || payloadNull || reader.GetInt64(lengthOrdinal) is < 1 ||
            reader.GetInt64(lengthOrdinal) > maximumBytes)
        {
            throw Corrupt();
        }
        var identity = reader.GetString(identityOrdinal);
        var bytes = await reader.GetFieldValueAsync<byte[]>(payloadOrdinal, cancellationToken).ConfigureAwait(false);
        if (bytes.Length != reader.GetInt64(lengthOrdinal) || !CanonicalSha256(identity))
        {
            throw Corrupt();
        }
        return new(identity, bytes);
    }

    private static TransientCandidateV1? ParseCandidate(Payload? payload, Guid candidateId, Guid eventId)
    {
        if (payload is null)
        {
            return null;
        }
        if (!string.Equals(ComputeSha256(payload.Bytes), payload.Identity, StringComparison.Ordinal))
        {
            throw Corrupt();
        }
        var parsed = TransientContractJson.ParseCandidate(payload.Bytes);
        return parsed.Validation.IsValid && parsed.Value is { } candidate &&
            candidate.CandidateId == candidateId && candidate.EventId == eventId
                ? candidate
                : throw Corrupt();
    }

    private static TransientFinalizationReceiptV1? ParseFinalization(Payload? payload, Guid candidateId, Guid eventId)
    {
        if (payload is null)
        {
            return null;
        }
        var parsed = TransientCandidateDeliveryJson.ParseFinalization(payload.Bytes);
        return parsed.Validation.IsValid && parsed.Value is { } receipt &&
            receipt.CandidateId == candidateId && receipt.EventId == eventId &&
            string.Equals(receipt.ReceiptIdentitySha256, payload.Identity, StringComparison.Ordinal)
                ? receipt
                : throw Corrupt();
    }

    private static TransientCandidateExtractionDescriptorV1? ParseExtraction(
        Payload? payload,
        ProjectedRow row,
        TransientTemporalBackgroundKind expectedKind)
    {
        if (payload is null)
        {
            return null;
        }
        if (!string.Equals(ComputeSha256(payload.Bytes), payload.Identity, StringComparison.Ordinal))
        {
            throw Corrupt();
        }
        try
        {
            var extraction = TransientCandidateExtractionJson.Parse(payload.Bytes);
            return extraction.Background.Kind == expectedKind && extraction.Candidates.Any(candidate =>
                candidate.CandidateId == row.CandidateId && candidate.EventId == row.EventId)
                    ? extraction
                    : throw Corrupt();
        }
        catch (ArgumentException)
        {
            throw Corrupt();
        }
    }

    private static TransientCandidateExtractionDescriptorV1? ParseObservationExtraction(
        Payload? payload,
        Payload? causalPayload,
        ProjectedRow row)
    {
        if (payload is null)
        {
            return null;
        }
        var causalFallback = string.Equals(payload.Identity, causalPayload?.Identity, StringComparison.Ordinal) &&
            (row.EventState is "NeedsReview" or "Rejected" || row.Phase != "finalized");
        var expectedKind = causalFallback
                ? TransientTemporalBackgroundKind.CausalProvisional
                : TransientTemporalBackgroundKind.CenteredFinal;
        return ParseExtraction(payload, row, expectedKind);
    }

    private static TransientAssessmentExecutionDescriptorV1? ParseAssessment(Payload? payload, ProjectedRow row)
    {
        if (payload is null)
        {
            return null;
        }
        if (!string.Equals(ComputeSha256(payload.Bytes), payload.Identity, StringComparison.Ordinal))
        {
            throw Corrupt();
        }
        try
        {
            var assessment = TransientAssessmentJson.Parse(payload.Bytes);
            return assessment.EventId == row.EventId ? assessment : throw Corrupt();
        }
        catch (ArgumentException)
        {
            throw Corrupt();
        }
    }

    private static CameraAgentTransientOperatorCandidate ProjectSummary(ProjectedRow row) => new(
        row.CandidateId,
        row.EventId,
        row.CandidateState,
        row.EventState,
        row.Phase,
        row.CreatedUtc,
        row.UpdatedUtc,
        StageState(row.Causal is not null, row.Phase),
        StageState(row.Centered is not null, row.Phase),
        StageState(row.Assessment is not null, row.Phase),
        StageState(row.Finalization is not null, row.Phase));

    private static CameraAgentTransientCandidateEvidence ProjectCandidateEvidence(
        TransientCandidateV1? candidate,
        string phase) => new(
        candidate is null ? phase == "quarantined" ? "Absent" : "Pending" : "Available",
        candidate?.CreatedUtc,
        candidate?.CenterEvidenceId,
        candidate?.ContextSources.Count ?? 0,
        candidate?.Geometry is { } geometry
            ? new(
                geometry.CoordinateWidth,
                geometry.CoordinateHeight,
                geometry.Bounds.X,
                geometry.Bounds.Y,
                geometry.Bounds.Width,
                geometry.Bounds.Height,
                geometry.Polyline.Count)
            : null,
        candidate?.Features is { } features
            ? new(
                features.LengthPixels,
                features.MeanWidthPixels,
                features.MaximumWidthPixels,
                features.IntegratedSignalAdu,
                features.PeakSignalAdu,
                features.SaturatedSampleCount,
                features.FragmentCount)
            : null,
        candidate?.Reasons.Select(static reason => reason.Code).ToArray() ?? []);

    private static CameraAgentTransientExtractionEvidence ProjectExtraction(
        TransientCandidateExtractionDescriptorV1? extraction,
        string phase) => extraction is null
            ? new(StageState(false, phase))
            : new(
                "Available",
                extraction.CenteredContextConverged,
                extraction.OrderedSources.Count,
                extraction.Candidates.Count,
                extraction.ExtractionIdentitySha256,
                extraction.Algorithms.Select(static algorithm => $"{algorithm.Name} / {algorithm.Version}").ToArray());

    private static CameraAgentTransientAssessmentEvidence ProjectAssessment(
        TransientAssessmentExecutionDescriptorV1? execution,
        string phase) => execution is null
            ? new(StageState(false, phase), ReasonCodes: [])
            : new(
                "Available",
                execution.Assessment.AssessmentId,
                execution.Assessment.Authority.ToString(),
                execution.Assessment.Classification.ToString(),
                execution.Assessment.MeteorSeverity?.ToString(),
                execution.Assessment.ConfidenceMillionths,
                execution.Assessment.EvidenceObservationIds.Count,
                execution.Assessment.Reasons.Select(static reason => reason.Code).ToArray(),
                execution.ExecutionIdentitySha256,
                [$"{execution.Assessment.Producer.Name} / {execution.Assessment.Producer.Version}"]);

    private static CameraAgentTransientFinalEvidence ProjectFinal(
        TransientFinalizationReceiptV1? receipt,
        string phase) => receipt is null
            ? new(StageState(false, phase))
            : new(
                "Available",
                receipt.Event.State.ToString(),
                receipt.Event.Version,
                receipt.Event.FirstObservedUtc,
                receipt.Event.LastObservedUtc,
                receipt.Event.Observations.Count,
                receipt.Event.Assessments.Count,
                receipt.ReceiptIdentitySha256,
                receipt.Event.Reviews.Count,
                receipt.Event.Reviews.OrderBy(review => review.CreatedUtc).ThenBy(review => review.ReviewId).LastOrDefault()?.Disposition.ToString(),
                receipt.Event.Assessments.OrderBy(assessment => assessment.CreatedUtc).ThenBy(assessment => assessment.AssessmentId)
                    .LastOrDefault() is { } assessment ? new CameraAgentTransientAssessmentEvidence("Available",
                        assessment.AssessmentId, assessment.Authority.ToString(), assessment.Classification.ToString(),
                        assessment.MeteorSeverity?.ToString(), assessment.ConfidenceMillionths, assessment.EvidenceObservationIds.Count) : null);

    private static string StageState(bool available, string phase) => available
        ? "Available"
        : phase is "finalized" or "quarantined" ? "Absent" : "Pending";

    private static string ReadEventState(string value) => value switch
    {
        "pending" => "Pending",
        "provisional" => "Provisional",
        "validated" => "Validated",
        "rejected" => "Rejected",
        "needs_review" => "NeedsReview",
        _ => throw Corrupt()
    };

    private static string ReadPhase(string value) => value switch
    {
        "reserved" => "reserved",
        "candidate_persisted" => "candidate_persisted",
        "finalized" => "finalized",
        "quarantined" => "quarantined",
        _ => throw Corrupt()
    };

    private static DateTimeOffset ReadTime(long unixMilliseconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw Corrupt();
        }
    }

    // Bind the keyset to both range and time basis. Legacy creation cursors use Unix milliseconds;
    // observation cursors use UTC ticks so sub-millisecond boundaries survive paging.
    private static string EncodeCursor(SummaryRow row, long? from, long? to, bool observed)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{(observed ? "o:" : string.Empty)}{(observed ? row.Candidate.TimelineUtc.UtcTicks : row.CreatedUtc.ToUnixTimeMilliseconds())}:{row.CandidateId:N}:{RangeToken(from)}:{RangeToken(to)}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RangeToken(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-";

    private static Cursor? DecodeCursor(string? value, long? from, long? to, bool observed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (value.Length > 160)
        {
            throw new CameraAgentTransientOperatorQueryException("The cursor is invalid.");
        }
        try
        {
            var normalized = value.Replace('-', '+').Replace('_', '/');
            normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            var observationCursor = decoded.StartsWith("o:", StringComparison.Ordinal);
            if (observationCursor != observed)
                throw new CameraAgentTransientOperatorQueryException("The cursor does not match the requested time basis.");
            var parts = (observed ? decoded[2..] : decoded).Split(':');
            // A cursor issued before ranges existed carries two parts and is valid only without a range.
            if (parts.Length == 2 && from is null && to is null)
            {
                parts = [parts[0], parts[1], "-", "-"];
            }
            if (parts.Length != 4 || !long.TryParse(
                    parts[0],
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var position) ||
                !Guid.TryParseExact(parts[1], "N", out var candidateId) ||
                candidateId == Guid.Empty)
            {
                throw new CameraAgentTransientOperatorQueryException("The cursor is invalid.");
            }
            if (!string.Equals(parts[2], RangeToken(from), StringComparison.Ordinal) ||
                !string.Equals(parts[3], RangeToken(to), StringComparison.Ordinal))
            {
                throw new CameraAgentTransientOperatorQueryException("The cursor does not match the requested range.");
            }
            _ = observed ? new DateTimeOffset(position, TimeSpan.Zero) : DateTimeOffset.FromUnixTimeMilliseconds(position);
            return new(position, candidateId.ToString("N"));
        }
        catch (CameraAgentTransientOperatorQueryException)
        {
            throw;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
        {
            throw new CameraAgentTransientOperatorQueryException("The cursor is invalid.");
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The interpolated value is a validated integer host option used only for SQLite PRAGMA configuration.")]
    private async ValueTask<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        RawIngressFileStore.EnsureNoSymbolicLinks(_root, _databasePath);
        RawIngressFileStore.EnsureNoSymbolicLinks(_root, string.Concat(_databasePath, "-wal"));
        RawIngressFileStore.EnsureNoSymbolicLinks(_root, string.Concat(_databasePath, "-shm"));
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await Sqlite.SqliteConnectionConfigurationGate.OpenAndConfigureAsync(
            connection,
            async (configuredConnection, token) =>
        {
            using var command = configuredConnection.CreateCommand();
            command.CommandText = "PRAGMA query_only=ON;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = $"PRAGMA busy_timeout={checked(_busyTimeoutSeconds * 1000)};";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async ValueTask<bool> RuntimeTableExistsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'transient_worker_candidates');";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "SQL is assembled only from fixed query fragments; cursor and limit values remain parameterized.")]
    private static SqliteCommand CreateSummaryCommand(
        SqliteConnection connection,
        Cursor? cursor,
        long? from,
        long? to,
        int pageSize,
        bool hasRuntime, bool observed, bool hasSources)
    {
        var command = connection.CreateCommand();
        var runtimeColumns = hasRuntime
            ? "w.causal_extraction_json IS NOT NULL, w.observation_extraction_json IS NOT NULL, w.assessment_execution_json IS NOT NULL"
            : "0, 0, 0";
        var runtimeJoin = hasRuntime
            ? "LEFT JOIN transient_worker_candidates w ON w.candidate_id = j.candidate_id"
            : string.Empty;
        // Final event receipts own observation bounds. Before finalization only the detector's
        // center source locates the candidate; surrounding context frames are not event duration.
        // Preserve tick precision at sunrise and for two observations within the same millisecond.
        var cte = string.Empty;
        var journal = "transient_candidates";
        var position = "j.created_unix_ms";
        var bounds = string.Empty;
        if (observed)
        {
            connection.CreateFunction("utc_ticks", (string? stamp) => DateTimeOffset.TryParse(stamp,
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
                out var time) ? time.UtcTicks : (long?)null, isDeterministic: true);
            var centerJoin = hasSources ? """
                LEFT JOIN transient_candidate_sources s ON s.candidate_id = c.candidate_id
                    AND s.evidence_id = replace(json_extract(c.candidate_json, '$.centerEvidenceId'), '-', '')
                """ : string.Empty;
            var centerStart = hasSources ? "s.observation_started_utc_ticks" : "NULL";
            var centerEnd = hasSources ? "s.observation_ended_utc_ticks" : "NULL";
            var payloadCenter = """
                FROM json_each(c.candidate_json, '$.contextSources') src
                WHERE CASE WHEN src.type = 'object' THEN json_extract(src.value, '$.evidenceId') END
                    = json_extract(c.candidate_json, '$.centerEvidenceId')
                LIMIT 1
                """;
            cte = $"""
                WITH documents AS (
                    SELECT candidate_id, created_unix_ms,
                        CASE WHEN json_valid(CAST(candidate_payload AS TEXT)) THEN CAST(candidate_payload AS TEXT) END AS candidate_json,
                        CASE WHEN json_valid(CAST(finalization_payload AS TEXT)) THEN CAST(finalization_payload AS TEXT) END AS final_json
                    FROM transient_candidates
                ), bounds AS MATERIALIZED (
                    SELECT c.candidate_id,
                        coalesce(utc_ticks(json_extract(c.final_json, '$.event.firstObservedUtc')), {centerStart},
                            (SELECT utc_ticks(json_extract(src.value, '$.observationStartedUtc')) {payloadCenter})) AS first_tick,
                        coalesce(utc_ticks(json_extract(c.final_json, '$.event.lastObservedUtc')), {centerEnd},
                            (SELECT utc_ticks(json_extract(src.value, '$.observationEndedUtc')) {payloadCenter})) AS last_tick,
                        c.created_unix_ms * {TimeSpan.TicksPerMillisecond} + {DateTimeOffset.UnixEpoch.UtcTicks} AS created_tick
                    FROM documents c {centerJoin}
                ), matches AS (
                    SELECT *, coalesce(first_tick, created_tick) AS position, count(*) OVER () AS total
                    FROM bounds
                    WHERE (coalesce(first_tick, created_tick) >= $from OR (first_tick IS NOT NULL AND last_tick > $from))
                      AND coalesce(first_tick, created_tick) <= $to
                )
                """;
            journal = "matches b JOIN transient_candidates";
            position = "b.position";
            bounds = ", b.first_tick, b.last_tick, b.total";
        }
        var predicates = new List<string>(3);
        if (observed) predicates.Add("b.candidate_id = j.candidate_id");
        if (cursor is not null)
        {
            predicates.Add($"({position} < $cursor_created OR ({position} = $cursor_created AND j.candidate_id < $cursor_candidate))");
        }
        if (!observed && from is not null)
        {
            predicates.Add("j.created_unix_ms >= $from");
        }
        if (!observed && to is not null)
        {
            predicates.Add("j.created_unix_ms <= $to");
        }
        var cursorPredicate = predicates.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", predicates);
        command.CommandText = $"""
            {cte}
            SELECT j.candidate_id, j.event_id, j.state, j.phase,
                   j.created_unix_ms, j.updated_unix_ms,
                   j.candidate_state,
                   j.candidate_payload IS NOT NULL,
                   j.finalization_payload IS NOT NULL,
                   {runtimeColumns}{bounds}
            FROM {journal} j
            {runtimeJoin}
            {cursorPredicate}
            ORDER BY {position} DESC, j.candidate_id DESC
            LIMIT $limit;
            """;
        if (cursor is not null)
        {
            command.Parameters.AddWithValue("$cursor_created", cursor.Position);
            command.Parameters.AddWithValue("$cursor_candidate", cursor.CandidateId);
        }
        if (observed)
        {
            command.Parameters.AddWithValue("$from", from.GetValueOrDefault(DateTimeOffset.MinValue.UtcTicks));
            command.Parameters.AddWithValue("$to", to.GetValueOrDefault(DateTimeOffset.MaxValue.UtcTicks));
        }
        else
        {
            if (from is { } lower) command.Parameters.AddWithValue("$from", lower);
            if (to is { } upper) command.Parameters.AddWithValue("$to", upper);
        }
        command.Parameters.AddWithValue("$limit", pageSize + 1);
        return command;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "SQL is assembled only from fixed query fragments; the candidate identifier remains parameterized.")]
    private static SqliteCommand CreateDetailCommand(
        SqliteConnection connection,
        Guid candidateId,
        bool hasRuntime)
    {
        var command = connection.CreateCommand();
        var runtimeColumns = hasRuntime
            ? "w.causal_extraction_sha256, length(w.causal_extraction_json), w.causal_extraction_json, w.observation_extraction_sha256, length(w.observation_extraction_json), w.observation_extraction_json, w.assessment_execution_sha256, length(w.assessment_execution_json), w.assessment_execution_json"
            : "NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL";
        var runtimeJoin = hasRuntime
            ? "LEFT JOIN transient_worker_candidates w ON w.candidate_id = j.candidate_id"
            : string.Empty;
        command.CommandText = $"""
            SELECT j.candidate_id, j.event_id, j.state, j.phase,
                   j.created_unix_ms, j.updated_unix_ms,
                   j.candidate_payload_sha256, length(j.candidate_payload), j.candidate_payload,
                   j.finalization_receipt_identity_sha256, length(j.finalization_payload), j.finalization_payload,
                   {runtimeColumns}, j.candidate_state
            FROM transient_candidates j
            {runtimeJoin}
            WHERE j.candidate_id = $candidate
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$candidate", candidateId.ToString("N"));
        return command;
    }

    private static bool CanonicalSha256(string value)
        => value.Length == 64 && value.All(static character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static string ComputeSha256(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload));

    private static InvalidDataException Corrupt()
        => new("Durable transient operator evidence is corrupt.");

    private sealed record Payload(string Identity, byte[] Bytes);
    private sealed record Cursor(long Position, string CandidateId);
    private sealed record SummaryRow(
        CameraAgentTransientOperatorCandidate Candidate,
        DateTimeOffset CreatedUtc,
        Guid CandidateId);
    private sealed record ProjectedRow(
        Guid CandidateId,
        Guid EventId,
        string EventState,
        string Phase,
        DateTimeOffset CreatedUtc,
        DateTimeOffset UpdatedUtc,
        string CandidateState,
        TransientCandidateV1? Candidate,
        TransientFinalizationReceiptV1? Finalization,
        TransientCandidateExtractionDescriptorV1? Causal,
        TransientCandidateExtractionDescriptorV1? Centered,
        TransientAssessmentExecutionDescriptorV1? Assessment);
}
