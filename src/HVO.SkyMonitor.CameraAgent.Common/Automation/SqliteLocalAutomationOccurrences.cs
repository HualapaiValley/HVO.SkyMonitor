using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

public sealed partial class SqliteLocalAutomationStore
{
    public const int MaximumQueuedOccurrencesPerDefinition = 32;
    public const int MaximumOccurrenceAttempts = 3;

    public async ValueTask<IReadOnlySet<string>> GetRecordedOccurrenceIdentitiesAsync(
        LocalAutomationRunnerEntry entry, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(entry);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Retention bounds this definition's rows, independently of the recent operator page.
            // Retry rows retain the original occurrence identity rather than their attempt run key.
            command.CommandText = """
                SELECT DISTINCT occurrence_id FROM automation_runs
                WHERE definition_id = $id AND revision_sha256 = $revision AND occurrence_id IS NOT NULL;
                """;
            command.Parameters.AddWithValue("$id", entry.Definition.DefinitionId);
            command.Parameters.AddWithValue("$revision", entry.RevisionSha256);
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    identities.Add(reader.GetString(0));
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return identities;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask<LocalAutomationRun?> TryClaimQueuedAsync(
        LocalAutomationRunnerEntry currentEntry, CancellationToken cancellationToken)
        => TryClaimQueuedCoreAsync(currentEntry, null, cancellationToken);

    public ValueTask<LocalAutomationRun?> TryClaimQueuedWithAdmissionAsync(
        LocalAutomationRunnerEntry currentEntry, bool offSweepAdmission, CancellationToken cancellationToken)
        => TryClaimQueuedCoreAsync(currentEntry, offSweepAdmission, cancellationToken);

    public async ValueTask<LocalAutomationDefinition?> GetQueuedDefinitionAsync(
        string definitionId, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginRead(connection);
            var run = await ReadPreparedRunAsync(connection, transaction, definitionId, null, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return run?.Occurrence?.Definition;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<LocalAutomationCommandResult?> StopQueuedScriptAsync(
        LocalAutomationScriptStopRequest request, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var status = LocalAutomationCommandStatus.Invalid;
            string? reason = LocalAutomationContract.InvalidCommandReasonCode;
            if (LocalAutomationDefinitionValidator.IsIdentifier(request.DefinitionId, LocalAutomationContract.MaximumDefinitionIdLength) &&
                LocalAutomationDefinitionValidator.IsText(request.RunKey, 128) && request.ExpectedDefinitionVersion > 0 &&
                LocalAutomationDefinitionValidator.IsText(request.Actor, LocalAutomationContract.MaximumActorLength))
            {
                var run = await ReadPreparedRunAsync(connection, transaction, request.DefinitionId, request.RunKey, cancellationToken).ConfigureAwait(false);
                if (run?.Occurrence is not { } occurrence || !occurrence.IsValid())
                {
                    status = LocalAutomationCommandStatus.NotFound;
                    reason = LocalAutomationScriptCommands.RunNotFoundReason;
                }
                else if (occurrence.Definition.TaskKind != LocalAutomationTaskKind.CustomScript)
                    reason = LocalAutomationScriptCommands.ScriptOnlyReason;
                else if (occurrence.DefinitionVersion != request.ExpectedDefinitionVersion)
                {
                    status = LocalAutomationCommandStatus.Conflict;
                    reason = LocalAutomationContract.ExpectedVersionConflictReasonCode;
                }
                else if (run.Outcome is LocalAutomationRunOutcome.Running or LocalAutomationRunOutcome.Queued)
                {
                    // Persist request attribution before cancellation/withdrawal. One row per exact
                    // attempt makes concurrent stops and terminal replays preserve the first actor.
                    await ExecuteAsync(connection, transaction, """
                        INSERT INTO automation_script_stops(run_key, revision_sha256, definition_version,
                            actor, cause, requested_unix_ms)
                        VALUES ($key, $revision, $version, $actor, 'operator-stop-requested', $now)
                        ON CONFLICT(run_key) DO NOTHING;
                        """, cancellationToken, ("$key", run.RunKey), ("$revision", run.RevisionSha256),
                        ("$version", occurrence.DefinitionVersion), ("$actor", request.Actor),
                        ("$now", ToUnixMilliseconds(Now()))).ConfigureAwait(false);
                    if (run.Outcome == LocalAutomationRunOutcome.Running)
                    {
                        status = LocalAutomationCommandStatus.Conflict;
                        reason = LocalAutomationScriptCommands.StopUnavailableReason;
                    }
                    else
                    {
                        await ExecuteAsync(connection, transaction, """
                            UPDATE automation_runs SET outcome = 'Skipped', completed_unix_ms = $now,
                                detail = 'The owner stopped this prepared script occurrence before it started.'
                            WHERE definition_id = $id AND run_key = $key AND outcome = 'Queued';
                            """, cancellationToken, ("$now", ToUnixMilliseconds(Now())),
                            ("$id", request.DefinitionId), ("$key", request.RunKey)).ConfigureAwait(false);
                        status = LocalAutomationCommandStatus.Applied;
                        reason = null;
                    }
                }
                else
                {
                    status = LocalAutomationCommandStatus.Unchanged;
                    reason = null;
                }
            }
            var result = await OccurrenceResultAsync(connection, transaction, status, reason, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _gate.Release(); }
    }

    private static async ValueTask<LocalAutomationRun?> ReadPreparedRunAsync(SqliteConnection connection,
        SqliteTransaction transaction, string definitionId, string? runKey, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT sequence, definition_id, run_key, revision_sha256, trigger_kind, scheduled_for_unix_ms,
                   started_unix_ms, completed_unix_ms, outcome, detail, observed_capture_sequence,
                   occurrence_json, attempt, occurrence_id, preparation_json
            FROM automation_runs WHERE definition_id = $id AND
                (($key IS NULL AND outcome = 'Queued') OR run_key = $key) ORDER BY sequence LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", definitionId);
        command.Parameters.AddWithValue("$key", (object?)runKey ?? DBNull.Value);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? await ReadRunAsync(reader, cancellationToken).ConfigureAwait(false) : null;
    }

    private async ValueTask<LocalAutomationRun?> TryClaimQueuedCoreAsync(
        LocalAutomationRunnerEntry currentEntry, bool? offSweepAdmission, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(currentEntry);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var current = await ReadDefinitionAsync(connection, transaction,
                currentEntry.Definition.DefinitionId, cancellationToken).ConfigureAwait(false);
            if (current is null || !current.Definition.Enabled || current.Version != currentEntry.Version ||
                current.RevisionSha256 != currentEntry.RevisionSha256 ||
                await ScalarLongAsync(connection, transaction,
                    "SELECT COUNT(*) FROM automation_runs WHERE definition_id = $id AND outcome = 'Running';",
                    cancellationToken, ("$id", currentEntry.Definition.DefinitionId)).ConfigureAwait(false) != 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT sequence, definition_id, run_key, revision_sha256, trigger_kind, scheduled_for_unix_ms,
                       started_unix_ms, completed_unix_ms, outcome, detail, observed_capture_sequence,
                       occurrence_json, attempt, occurrence_id, preparation_json
                FROM automation_runs
                WHERE definition_id = $id AND outcome = 'Queued' ORDER BY sequence LIMIT 1;
                """;
            command.Parameters.AddWithValue("$id", currentEntry.Definition.DefinitionId);
            LocalAutomationRun? run;
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                run = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                    ? await ReadRunAsync(reader, cancellationToken).ConfigureAwait(false) : null;
            }
            if (run?.Occurrence is not { } occurrence || occurrence.ScheduledForUtc > Now())
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            // The queue head can change after admission was planned. Never claim a retained script
            // without its worker slot, even when the current definition is an inline built-in.
            if (offSweepAdmission is { } admitted &&
                (admitted != _registry.RunsOffSweep(occurrence.Definition) ||
                 (_captureConfiguration is { IsConfigured: false } && occurrence.Definition.TaskKind is
                     LocalAutomationTaskKind.StillImageGeneration or LocalAutomationTaskKind.TimeLapseGeneration)))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            var now = Now();
            var rejection = _registry.Validate(occurrence.Definition);
            if (rejection is not null)
            {
                await ExecuteAsync(connection, transaction, """
                    UPDATE automation_runs SET outcome = 'Skipped', completed_unix_ms = $now,
                        detail = 'The retained task adapter or target is unavailable.'
                    WHERE run_key = $key AND outcome = 'Queued';
                    """, cancellationToken, ("$now", ToUnixMilliseconds(now)), ("$key", run.RunKey)).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            var claimed = await ExecuteAsync(connection, transaction, """
                UPDATE automation_runs SET outcome = 'Running', started_unix_ms = $now,
                    detail = '', claimant = $claimant
                WHERE run_key = $key AND outcome = 'Queued';
                """, cancellationToken, ("$now", ToUnixMilliseconds(now)), ("$claimant", _claimant),
                ("$key", run.RunKey)).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return claimed == 1 ? run with { Outcome = LocalAutomationRunOutcome.Running, StartedAtUtc = now, Detail = string.Empty } : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<LocalAutomationCommandResult> BackfillAsync(
        LocalAutomationBackfillRequest request, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LocalAutomationTelemetry.ActivitySource.StartActivity("automation.backfill");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var result = await BackfillCoreAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Record(activity, "backfill", result.Status);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<LocalAutomationCommandResult> BackfillCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalAutomationBackfillRequest request, CancellationToken token)
    {
        if (!ValidOccurrenceCommand(request.DefinitionId, request.ExpectedVersion, request.IdempotencyKey,
                request.Actor, request.Reason) || request.HourStartUtc is { Offset: var offset } && offset != TimeSpan.Zero ||
            request.ExpectedWindowIdentitySha256 is { } identity && (identity.Length != 64 || !identity.All(char.IsAsciiHexDigit)))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                LocalAutomationContract.InvalidCommandReasonCode, token).ConfigureAwait(false);
        }
        var payload = CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            Schema = LocalAutomationContract.SchemaLabel,
            Operation = "backfill",
            Request = request with { IdempotencyKey = string.Empty }
        });
        if (await ReplayAsync(connection, transaction, request.IdempotencyKey, payload, null, token)
                .ConfigureAwait(false) is { } replay)
        {
            return replay;
        }
        var definition = await ReadDefinitionAsync(connection, transaction, request.DefinitionId, token).ConfigureAwait(false);
        if (definition is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.NotFound,
                LocalAutomationContract.UnknownDefinitionReasonCode, token).ConfigureAwait(false);
        }
        if (definition.Version != request.ExpectedVersion)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.ExpectedVersionConflictReasonCode, token).ConfigureAwait(false);
        }
        if (!definition.Definition.Enabled || definition.Definition.SourceWindow is not { } policy ||
            _registry.Validate(definition.Definition) is not null || _windowPlanner is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                "automation.window-task-unavailable", token).ConfigureAwait(false);
        }
        IReadOnlyList<LocalAutomationSourceWindow> windows;
        try
        {
            windows = _windowPlanner.ResolveWindows(request.ReportDate, policy);
        }
        catch (ReportingPeriodUnavailableException exception)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                exception.ReasonCode, token).ConfigureAwait(false);
        }
        var window = policy.Kind == LocalAutomationSourceWindowKind.SunriseDay
            ? request.HourStartUtc is null ? windows.Single() : null
            : windows.SingleOrDefault(item => item.StartUtc == request.HourStartUtc);
        if (window is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                "automation.source-window-not-found", token).ConfigureAwait(false);
        }
        if (request.ExpectedWindowIdentitySha256 is { } expected &&
            !string.Equals(window.IdentitySha256, expected, StringComparison.OrdinalIgnoreCase))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                "automation.source-window-changed", token).ConfigureAwait(false);
        }
        var now = Now();
        if (!window.IsEligibleForFinal(now))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                "automation.finality-not-reached", token).ConfigureAwait(false);
        }
        if (!LocalAutomationWindowPlanner.IsWithinBackfillLookback(window.EndUtc, now))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                "automation.backfill-outside-lookback", token).ConfigureAwait(false);
        }
        var entry = new LocalAutomationRunnerEntry(definition.Definition, definition.Version,
            definition.RevisionSha256, null, null);
        var occurrence = LocalAutomationWindowPlanner.CreateOccurrence(entry, window);
        return await QueueOccurrenceAsync(connection, transaction, occurrence, 1, request.IdempotencyKey,
            payload, "backfill", request.Actor, request.Reason, token).ConfigureAwait(false);
    }

    public async ValueTask<LocalAutomationCommandResult> RetryAsync(
        LocalAutomationRetryRequest request, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LocalAutomationTelemetry.ActivitySource.StartActivity("automation.retry");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var result = await RetryCoreAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Record(activity, "retry", result.Status);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<LocalAutomationCommandResult> RetryCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalAutomationRetryRequest request, CancellationToken token)
    {
        if (!ValidOccurrenceCommand(request.DefinitionId, request.ExpectedVersion, request.IdempotencyKey,
                request.Actor, request.Reason) || !LocalAutomationDefinitionValidator.IsText(request.PreviousRunKey, 128))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                LocalAutomationContract.InvalidCommandReasonCode, token).ConfigureAwait(false);
        }
        var payload = CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            Schema = LocalAutomationContract.SchemaLabel,
            Operation = "retry",
            Request = request with { IdempotencyKey = string.Empty }
        });
        if (await ReplayAsync(connection, transaction, request.IdempotencyKey, payload, null, token)
                .ConfigureAwait(false) is { } replay)
        {
            return replay;
        }
        var definition = await ReadDefinitionAsync(connection, transaction, request.DefinitionId, token).ConfigureAwait(false);
        if (definition is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.NotFound,
                LocalAutomationContract.UnknownDefinitionReasonCode, token).ConfigureAwait(false);
        }
        if (definition.Version != request.ExpectedVersion)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.ExpectedVersionConflictReasonCode, token).ConfigureAwait(false);
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT sequence, definition_id, run_key, revision_sha256, trigger_kind, scheduled_for_unix_ms,
                   started_unix_ms, completed_unix_ms, outcome, detail, observed_capture_sequence,
                   occurrence_json, attempt, occurrence_id, preparation_json
            FROM automation_runs WHERE definition_id = $id AND run_key = $key;
            """;
        command.Parameters.AddWithValue("$id", request.DefinitionId);
        command.Parameters.AddWithValue("$key", request.PreviousRunKey);
        LocalAutomationRun? previous;
        using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            previous = await reader.ReadAsync(token).ConfigureAwait(false)
                ? await ReadRunAsync(reader, token).ConfigureAwait(false) : null;
        }
        if (previous is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.NotFound,
                "automation.run-not-found", token).ConfigureAwait(false);
        }
        if (!definition.Definition.Enabled || previous.Occurrence is not { } occurrence ||
            !CanRetryRun(previous, occurrence, Now()))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                "automation.run-not-retryable", token).ConfigureAwait(false);
        }
        var latest = await ReadLatestAttemptAsync(connection, transaction, occurrence, token).ConfigureAwait(false);
        if (latest != previous.Attempt || latest >= MaximumOccurrenceAttempts)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                "automation.retry-limit-or-stale-attempt", token).ConfigureAwait(false);
        }
        // A retried run-now is still a run-now, so it keeps the one-pending-run-now bound.
        if (LocalAutomationRunKeys.IsRunNow(occurrence.RunKey) &&
            await HasPendingRunNowAsync(connection, transaction, request.DefinitionId, token).ConfigureAwait(false))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.RunNowPendingReasonCode, token).ConfigureAwait(false);
        }
        return await QueueOccurrenceAsync(connection, transaction, occurrence, checked((int)latest + 1),
            request.IdempotencyKey, payload, "retry", request.Actor, request.Reason, token).ConfigureAwait(false);
    }

    private bool CanRetryRun(LocalAutomationRun run, LocalAutomationOccurrence occurrence, DateTimeOffset now)
        => run.Outcome is LocalAutomationRunOutcome.Failed or LocalAutomationRunOutcome.Interrupted &&
            occurrence.ScheduledForUtc <= now && _registry.Validate(occurrence.Definition) is null;

    private static ValueTask<long> ReadLatestAttemptAsync(SqliteConnection connection, SqliteTransaction transaction,
        LocalAutomationOccurrence occurrence, CancellationToken token)
        => ScalarLongAsync(connection, transaction,
            "SELECT MAX(attempt) FROM automation_runs WHERE definition_id = $id AND occurrence_id = $identity;", token,
            ("$id", occurrence.Definition.DefinitionId), ("$identity", occurrence.IdentitySha256));

    private async ValueTask<List<string>> ProjectRetryableSourceWindowRunsAsync(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<DefinitionRecord> definitions, IReadOnlyList<LocalAutomationRun> runs,
        IReadOnlyList<LocalAutomationRun> activeRuns, DateTimeOffset now, CancellationToken token)
    {
        var enabled = definitions.Where(static item => item.Definition.Enabled)
            .Select(static item => item.Definition.DefinitionId).ToHashSet(StringComparer.Ordinal);
        var queued = activeRuns.Where(static run => run.Outcome == LocalAutomationRunOutcome.Queued)
            .ToLookup(static run => run.DefinitionId, StringComparer.Ordinal);
        var retryable = new List<string>();
        foreach (var run in runs)
        {
            if (run.Occurrence is { SourceWindow: not null } occurrence &&
                run.Attempt < MaximumOccurrenceAttempts && enabled.Contains(run.DefinitionId) &&
                queued[run.DefinitionId].Count() < MaximumQueuedOccurrencesPerDefinition &&
                CanRetryRun(run, occurrence, now) &&
                run.Attempt == await ReadLatestAttemptAsync(connection, transaction, occurrence, token).ConfigureAwait(false))
            {
                retryable.Add(run.RunKey);
            }
        }
        return retryable;
    }

    public async ValueTask<LocalAutomationCommandResult> RunNowAsync(
        LocalAutomationRunNowRequest request, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LocalAutomationTelemetry.ActivitySource.StartActivity("automation.run-now");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var result = await RunNowCoreAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Record(activity, "run-now", result.Status);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<LocalAutomationCommandResult?> FindRunNowReplayAsync(
        LocalAutomationRunNowRequest request, CancellationToken cancellationToken)
    {
        using var operation = RetainOperationAuthority();
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidOccurrenceCommand(request.DefinitionId, request.ExpectedVersion, request.IdempotencyKey,
                request.Actor, request.Reason))
        {
            return null;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginRead(connection);
            return await ReplayAsync(connection, transaction, request.IdempotencyKey, RunNowPayloadSha256(request), null,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The recorded identity of a run-now command: every field except the idempotency key itself.</summary>
    private static string RunNowPayloadSha256(LocalAutomationRunNowRequest request)
        => CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            Schema = LocalAutomationContract.SchemaLabel,
            Operation = "run-now",
            Request = request with { IdempotencyKey = string.Empty }
        });

    /// <summary>
    /// Queues one explicit run-now occurrence through the same journal, claim, retry, and restart path as
    /// every other prepared occurrence. It writes no progress row, so the periodic cadence, the next
    /// scheduled boundary, and missed-occurrence accounting are exactly what they would have been.
    /// </summary>
    private async ValueTask<LocalAutomationCommandResult> RunNowCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalAutomationRunNowRequest request, CancellationToken token)
    {
        if (!ValidOccurrenceCommand(request.DefinitionId, request.ExpectedVersion, request.IdempotencyKey,
                request.Actor, request.Reason))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Invalid,
                LocalAutomationContract.InvalidCommandReasonCode, token).ConfigureAwait(false);
        }
        var payload = RunNowPayloadSha256(request);
        if (await ReplayAsync(connection, transaction, request.IdempotencyKey, payload, null, token)
                .ConfigureAwait(false) is { } replay)
        {
            return replay;
        }
        var definition = await ReadDefinitionAsync(connection, transaction, request.DefinitionId, token).ConfigureAwait(false);
        if (definition is null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.NotFound,
                LocalAutomationContract.UnknownDefinitionReasonCode, token).ConfigureAwait(false);
        }
        if (definition.Version != request.ExpectedVersion)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.ExpectedVersionConflictReasonCode, token).ConfigureAwait(false);
        }
        if (!definition.Definition.Enabled || definition.Definition.TriggerKind != LocalAutomationTriggerKind.Periodic ||
            definition.Definition.SourceWindow is not null || !_registry.SupportsRunNow(definition.Definition) ||
            _registry.Validate(definition.Definition) is not null)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.RunNowUnavailableReasonCode, token).ConfigureAwait(false);
        }
        if (await HasPendingRunNowAsync(connection, transaction, request.DefinitionId, token).ConfigureAwait(false))
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                LocalAutomationContract.RunNowPendingReasonCode, token).ConfigureAwait(false);
        }
        // The journal sequence is monotonic and never reused, even after retention, so the next value
        // makes the run key unique within the revision line without depending on clock resolution.
        var sequence = await ScalarLongAsync(connection, transaction,
            "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'automation_runs'), 0) + 1;",
            token).ConfigureAwait(false);
        var entry = new LocalAutomationRunnerEntry(definition.Definition, definition.Version,
            definition.RevisionSha256, null, null);
        var occurrence = LocalAutomationOccurrence.Create(entry, LocalAutomationRunKeys.CreateRunNow(entry, sequence),
            Truncate(Now()));
        return await QueueOccurrenceAsync(connection, transaction, occurrence, 1, request.IdempotencyKey,
            payload, "run-now", request.Actor, request.Reason, token).ConfigureAwait(false);
    }

    /// <summary>Whether a run-now occurrence of this definition, or a retry of one, is queued or running.</summary>
    private static async ValueTask<bool> HasPendingRunNowAsync(SqliteConnection connection,
        SqliteTransaction transaction, string definitionId, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Queue capacity and single-flight bound these rows, so the scan stays small.
        command.CommandText = """
            SELECT run_key FROM automation_runs
            WHERE definition_id = $id AND outcome IN ('Queued', 'Running');
            """;
        command.Parameters.AddWithValue("$id", definitionId);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (LocalAutomationRunKeys.IsRunNow(LocalAutomationRunKeys.OccurrenceRunKey(reader.GetString(0))))
            {
                return true;
            }
        }
        return false;
    }

    private async ValueTask<LocalAutomationCommandResult> QueueOccurrenceAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalAutomationOccurrence occurrence, int attempt, string idempotencyKey,
        string payloadSha256, string operation, string actor, string reason, CancellationToken token)
    {
        var queued = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM automation_runs WHERE definition_id = $id AND outcome = 'Queued';", token,
            ("$id", occurrence.Definition.DefinitionId)).ConfigureAwait(false);
        var existing = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM automation_runs WHERE run_key = $key;", token,
            ("$key", AttemptRunKey(occurrence.RunKey, attempt))).ConfigureAwait(false);
        if (existing == 0 && queued >= MaximumQueuedOccurrencesPerDefinition)
        {
            return await OccurrenceResultAsync(connection, transaction, LocalAutomationCommandStatus.Conflict,
                "automation.queue-capacity", token).ConfigureAwait(false);
        }
        var inserted = await ExecuteAsync(connection, transaction, """
            INSERT INTO automation_runs(definition_id, run_key, revision_sha256, trigger_kind, scheduled_for_unix_ms,
                started_unix_ms, completed_unix_ms, outcome, detail, observed_capture_sequence, claimant,
                occurrence_json, occurrence_id, attempt, preparation_json)
            VALUES ($id, $key, $revision, $trigger, $scheduled, NULL, NULL, 'Queued',
                'Explicitly prepared occurrence; awaiting the local runner.', NULL, $claimant, $json, $identity, $attempt, $preparation)
            ON CONFLICT(run_key) DO NOTHING;
            """, token, ("$id", occurrence.Definition.DefinitionId),
            ("$key", AttemptRunKey(occurrence.RunKey, attempt)), ("$revision", occurrence.RevisionSha256),
            ("$trigger", occurrence.Definition.TriggerKind.ToString()), ("$scheduled", ToUnixMilliseconds(occurrence.ScheduledForUtc)),
            ("$claimant", _claimant),
            ("$json", JsonSerializer.Serialize(occurrence, SerializerOptions)), ("$identity", occurrence.IdentitySha256),
            ("$attempt", attempt),
            ("$preparation", JsonSerializer.Serialize(LocalAutomationRunPreparation.Create(
                operation, actor, idempotencyKey, reason, payloadSha256, Now()), SerializerOptions))).ConfigureAwait(false);
        await RecordCommandAsync(connection, transaction, idempotencyKey, operation, payloadSha256,
            occurrence.Definition.DefinitionId, token).ConfigureAwait(false);
        await RetainRunsAsync(connection, transaction, occurrence.Definition.DefinitionId, token).ConfigureAwait(false);
        return await OccurrenceResultAsync(connection, transaction,
            inserted == 1 ? LocalAutomationCommandStatus.Applied : LocalAutomationCommandStatus.Unchanged,
            null, token).ConfigureAwait(false);
    }

    private ValueTask<LocalAutomationCommandResult> OccurrenceResultAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalAutomationCommandStatus status, string? reason, CancellationToken token)
        => ResultAsync(connection, transaction, status, reason, reason is null ? null : "command", null, token);

    private static bool ValidOccurrenceCommand(string id, long expectedVersion, string key, string actor, string reason)
        => LocalAutomationDefinitionValidator.IsIdentifier(id, LocalAutomationContract.MaximumDefinitionIdLength) &&
            expectedVersion > 0 && LocalAutomationDefinitionValidator.IsText(key, 128) &&
            LocalAutomationDefinitionValidator.IsText(actor, 256) && LocalAutomationDefinitionValidator.IsText(reason, 512);

    private static string AttemptRunKey(string runKey, int attempt)
        => attempt == 1 ? runKey : runKey + ":retry" + attempt.ToString(CultureInfo.InvariantCulture);
}
