using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

public sealed partial class SqliteLocalAutomationStore
{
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
            // A disabled or edited definition is still operator-owned. Retained revision history
            // also protects a set the operator removed, including a removal before this upgrade.
            if (await ScalarLongAsync(connection, transaction, """
                SELECT EXISTS (
                    SELECT 1 FROM automation_definitions WHERE task_kind IN ($still, $video)
                    UNION ALL
                    SELECT 1 FROM automation_definition_revisions
                    WHERE json_extract(definition_json, '$.taskKind') IN ($still, $video)
                );
                """, cancellationToken,
                ("$still", nameof(LocalAutomationTaskKind.StillImageGeneration)),
                ("$video", nameof(LocalAutomationTaskKind.TimeLapseGeneration))).ConfigureAwait(false) != 0)
                return;

            var count = await ScalarLongAsync(connection, transaction,
                "SELECT COUNT(*) FROM automation_definitions;", cancellationToken).ConfigureAwait(false);
            if (count + definitions.Count > LocalAutomationContract.MaximumDefinitions)
            {
                NightlySeedCapacity(_logger);
                return;
            }

            foreach (var definition in definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var saved = await SaveCoreAsync(connection, transaction, definition, null, cancellationToken).ConfigureAwait(false);
                if (saved.Status != LocalAutomationCommandStatus.Applied)
                    throw new InvalidOperationException(
                        $"The installer could not save a default nightly automation ({saved.ReasonCode}, {saved.FieldPath}).");
            }
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            NightlyDefaultsSeeded(_logger, definitions.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    [LoggerMessage(11302, LogLevel.Information, "Created {Count} default nightly automation definitions.")]
    private static partial void NightlyDefaultsSeeded(ILogger logger, int count);

    [LoggerMessage(11303, LogLevel.Warning, "Default nightly automations were skipped because the automation store has too few free definition slots.")]
    private static partial void NightlySeedCapacity(ILogger logger);
}
