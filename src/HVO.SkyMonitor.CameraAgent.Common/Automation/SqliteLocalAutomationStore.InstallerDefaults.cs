using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

public sealed partial class SqliteLocalAutomationStore
{
    // Preserve one revision per kind within the existing history limits, even if all definitions
    // of that kind were removed or edited into another kind before a later restart.
    private const string NightlyKindHistoryWitnesses = $"""
        SELECT MAX(sequence) FROM automation_definition_revisions
        WHERE json_extract(definition_json, '$.taskKind') IN
            ('{nameof(LocalAutomationTaskKind.StillImageGeneration)}', '{nameof(LocalAutomationTaskKind.TimeLapseGeneration)}')
        GROUP BY json_extract(definition_json, '$.taskKind')
        """;

    internal async Task SeedNightlyDefaultsAsync(
        IReadOnlyList<LocalAutomationSaveRequest> definitions, CancellationToken cancellationToken)
    {
        if (definitions.Count == 0)
            return;

        using var operation = RetainOperationAuthority();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, settleInterruptedRuns: false, cancellationToken).ConfigureAwait(false);
            using var transaction = BeginImmediate(connection);
            var count = await ScalarLongAsync(connection, transaction,
                "SELECT COUNT(*) FROM automation_definitions;", cancellationToken).ConfigureAwait(false);
            var seeded = 0;
            foreach (var group in definitions.GroupBy(static definition => definition.TaskKind))
            {
                // Current and removed definitions both reserve their own task kind for the operator.
                if (await ScalarLongAsync(connection, transaction, """
                    SELECT EXISTS (
                        SELECT 1 FROM automation_definitions WHERE task_kind = $kind
                        UNION ALL
                        SELECT 1 FROM automation_definition_revisions
                        WHERE json_extract(definition_json, '$.taskKind') = $kind
                    );
                    """, cancellationToken, ("$kind", group.Key.ToString())).ConfigureAwait(false) != 0)
                    continue;
                if (count + seeded + group.Count() > LocalAutomationContract.MaximumDefinitions)
                {
                    NightlySeedCapacity(_logger, group.Key);
                    continue;
                }

                foreach (var definition in group)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var saved = await SaveCoreAsync(connection, transaction, definition, null, cancellationToken).ConfigureAwait(false);
                    if (saved.Status != LocalAutomationCommandStatus.Applied)
                        throw new InvalidOperationException(
                            $"The installer could not save a default nightly automation ({saved.ReasonCode}, {saved.FieldPath}).");
                    seeded++;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (seeded > 0)
                NightlyDefaultsSeeded(_logger, seeded);
        }
        finally
        {
            _gate.Release();
        }
    }

    [LoggerMessage(11302, LogLevel.Information, "Created {Count} default nightly automation definitions.")]
    private static partial void NightlyDefaultsSeeded(ILogger logger, int count);

    [LoggerMessage(11303, LogLevel.Warning, "Default {TaskKind} automations were skipped because the automation store has too few free definition slots.")]
    private static partial void NightlySeedCapacity(ILogger logger, LocalAutomationTaskKind taskKind);
}
