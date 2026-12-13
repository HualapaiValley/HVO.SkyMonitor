using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

/// <summary>
/// Evaluates registered local automation definitions on its own timer and runs each due occurrence
/// through the task's existing coordinator.
/// <para>
/// The runner never admits an exposure, never changes acquisition cadence, and never occupies the
/// live processing slot: it only issues the same on-demand command an operator can issue by hand,
/// and that command already owns its durable claim, coalescing, and receipt.
/// </para>
/// </summary>
public sealed partial class LocalAutomationRunnerService(
    ILocalAutomationStore store,
    ILocalAutomationTaskRegistry registry,
    ILocalAutomationCaptureSequenceSource captureSequenceSource,
    IOptions<CameraAgentHostOptions> options,
    TimeProvider timeProvider,
    ILogger<LocalAutomationRunnerService> logger,
    LocalAutomationTelemetry? telemetry = null,
    LocalAutomationWindowPlanner? windowPlanner = null,
    LocalAutomationOffSweepWorker? offSweepWorker = null,
    IOptions<SmallBodyOptions>? smallBodies = null,
    ICameraAgentConfigurationAccessor? installedConfiguration = null,
    IConfiguration? configuration = null) : BackgroundService
{
    private readonly LocalAutomationOptions _options = options.Value.Automation;
    private bool _storeInitializationPending;
    private string? _lastOffSweepDefinitionId;

    /// <summary>
    /// Verifies durable automation state before running any task. On installer deployments, capture can
    /// start independently of automation and the runner retries verification on its own poll.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Installer capture startup is independent of the optional automation store.")]
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException &&
            configuration is not null && InstalledNightlyDefaultsSource.Requested(configuration))
        {
            _storeInitializationPending = true;
            InstalledStoreUnavailable(logger, exception);
        }
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        var runnerStop = base.StopAsync(cancellationToken);
        // A callback on the runner's token can fault its stop while an off-sweep claim still holds authority.
        return offSweepWorker is null ? runnerStop : Task.WhenAll(runnerStop, offSweepWorker.StopAsync(cancellationToken));
    }

    public override void Dispose()
    {
        try
        {
            base.Dispose();
        }
        catch (AggregateException exception)
        {
            // BackgroundService cancels synchronously here. The provider still needs to reach the
            // separately registered worker, whose disposal drains active execution and releases authority.
            DisposalCancellationFailed(logger, exception);
        }
    }

    // A periodic occurrence can land one poll early relative to the previous attempt's provider floor.
    internal TimeSpan PollInterval => smallBodies?.Value is { Enabled: true, NetworkEnabled: true }
        ? TimeSpan.FromSeconds(Math.Min(_options.PollIntervalSeconds, SmallBodyRefreshService.MaximumPrecisionWaitSeconds))
        : TimeSpan.FromSeconds(_options.PollIntervalSeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            RunnerDisabled(logger);
            return;
        }
        using var timer = new PeriodicTimer(PollInterval, timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await SweepAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Evaluates every enabled definition once. Public for deterministic focused tests.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failing definition is recorded and must never stop the runner loop.")]
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<LocalAutomationRunnerEntry> entries;
        try
        {
            if (_storeInitializationPending)
            {
                await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
                _storeInitializationPending = false;
            }
            entries = await store.GetRunnerViewAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            SweepFailed(logger, exception);
            return;
        }
        if (entries.Count == 0)
        {
            return;
        }
        long? captureSequence = null;
        if (entries.Any(static entry => entry.Definition.TriggerKind == LocalAutomationTriggerKind.CaptureRelative))
        {
            try
            {
                captureSequence = await captureSequenceSource.GetCaptureSequenceAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                CaptureSequenceUnavailable(logger, exception);
            }
        }
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        // Rotate after the last admitted off-sweep task, including queued runs. A perpetually due
        // lexical-first script cannot win every released slot and starve reserved refresh tasks.
        foreach (var entry in entries.OrderBy(entry => _lastOffSweepDefinitionId is not null &&
            string.CompareOrdinal(entry.Definition.DefinitionId, _lastOffSweepDefinitionId) <= 0 ? 1 : 0)
            .ThenBy(static entry => entry.Definition.DefinitionId, StringComparer.Ordinal))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await EvaluateAsync(entry, now, captureSequence, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                DefinitionFailed(logger, entry.Definition.DefinitionId, exception);
            }
        }
    }

    private async Task EvaluateAsync(
        LocalAutomationRunnerEntry entry,
        DateTimeOffset now,
        long? captureSequence,
        CancellationToken cancellationToken)
    {
        if (installedConfiguration is { IsConfigured: false } && entry.Definition.TaskKind is
            LocalAutomationTaskKind.StillImageGeneration or LocalAutomationTaskKind.TimeLapseGeneration)
            return;

        var occurrenceStore = store as ILocalAutomationOccurrenceStore;
        var queuedDefinition = occurrenceStore is null ? null
            : await occurrenceStore.GetQueuedDefinitionAsync(entry.Definition.DefinitionId, cancellationToken).ConfigureAwait(false);
        var offSweep = registry.RunsOffSweep(queuedDefinition ?? entry.Definition);
        using var reservation = offSweep ? offSweepWorker?.TryReserve() : null;
        if (offSweep && reservation is null)
        {
            // No durable claim, cursor advancement or run-now dequeue without capacity.
            return;
        }
        using var authority = (store as ILocalAutomationExecutionAuthority)?.RetainExecutionAuthority();
        if (occurrenceStore is not null &&
            await occurrenceStore.TryClaimQueuedWithAdmissionAsync(entry, offSweep, cancellationToken).ConfigureAwait(false) is { Occurrence: { } prepared } queued)
        {
            await ExecuteOrDispatchAsync(prepared, queued.RunKey, reservation, cancellationToken).ConfigureAwait(false);
            return;
        }
        // Preserve automatic scheduling when a pending head cannot be claimed (for example after
        // a backward clock adjustment). Only defer it when admission was for a different kind.
        if (queuedDefinition is not null && registry.RunsOffSweep(entry.Definition) != offSweep) return;
        if (entry.Definition.TriggerKind == LocalAutomationTriggerKind.SourceWindowClosed)
        {
            if (windowPlanner is null || store is not ILocalAutomationOccurrenceStore windowStore)
            {
                WindowUnavailable(logger, entry.Definition.DefinitionId, "automation.window-planner-unavailable");
                return;
            }
            var plan = windowPlanner.Resolve(entry, now);
            if (plan.UnavailableReasonCode is { } unavailable)
            {
                WindowUnavailable(logger, entry.Definition.DefinitionId, unavailable);
            }
            if (plan.DueOccurrence is not { } due)
            {
                return;
            }
            var recorded = await windowStore.GetRecordedOccurrenceIdentitiesAsync(entry, cancellationToken)
                .ConfigureAwait(false);
            var missed = plan.EarlierDueWindows.Count(window =>
                !recorded.Contains(LocalAutomationWindowPlanner.CreateOccurrenceIdentity(entry, window)));
            if (missed > 0 || plan.EarlierOccurrencesOutsideLookback)
            {
                await store.RecordTerminalRunAsync(entry, due.RunKey + ":missed", due.ScheduledForUtc,
                    LocalAutomationRunOutcome.Missed,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{missed} closed window(s) were missed within the seven-day lookback; older coverage unresolved: {plan.EarlierOccurrencesOutsideLookback}. No automatic replay."),
                    null, cancellationToken).ConfigureAwait(false);
            }
            if (await windowStore.TryBeginOccurrenceAsync(due, cancellationToken).ConfigureAwait(false))
            {
                await ExecuteOrDispatchAsync(due, due.RunKey, reservation, cancellationToken).ConfigureAwait(false);
            }
            return;
        }
        if (entry.Definition.TriggerKind == LocalAutomationTriggerKind.Periodic)
        {
            var resolved = LocalAutomationSchedule.ResolvePeriodic(
                entry.Definition.TriggerEpochUtc,
                entry.Definition.TriggerInterval,
                entry.LastOccurrenceUtc,
                now);
            if (resolved is not { } occurrence)
            {
                return;
            }
            var index = LocalAutomationSchedule.OccurrenceIndex(
                entry.Definition.TriggerEpochUtc, entry.Definition.TriggerInterval, occurrence.OccurrenceUtc);
            if (occurrence.MissedOccurrences > 0)
            {
                // Skipped occurrences are recorded once, explicitly, instead of being replayed as a
                // burst of catch-up commands the observatory never asked for.
                await store.RecordTerminalRunAsync(
                    entry,
                    RunKey(entry, 'm', index),
                    occurrence.OccurrenceUtc,
                    LocalAutomationRunOutcome.Missed,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"No run was recorded for {occurrence.MissedOccurrences} elapsed occurrence(s); they are not replayed."),
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            await RunAsync(entry, RunKey(entry, 'p', index), occurrence.OccurrenceUtc, null, reservation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (captureSequence is not { } current)
        {
            return;
        }
        if (entry.LastCaptureSequence is not { } last)
        {
            // A newly enabled capture-relative definition is baselined, never fired for captures that
            // predate it.
            await store.SetCaptureBaselineAsync(entry.Definition.DefinitionId, current, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (current - last < entry.Definition.TriggerInterval)
        {
            return;
        }
        await RunAsync(entry, RunKey(entry, 'c', current), now, current, reservation, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(
        LocalAutomationRunnerEntry entry,
        string runKey,
        DateTimeOffset scheduledForUtc,
        long? observedCaptureSequence,
        LocalAutomationOffSweepWorker.Reservation? reservation,
        CancellationToken cancellationToken)
    {
        var claimed = await store
            .TryBeginRunAsync(entry, runKey, scheduledForUtc, observedCaptureSequence, cancellationToken)
            .ConfigureAwait(false);
        if (!claimed)
        {
            return;
        }
        await ExecuteOrDispatchAsync(LocalAutomationOccurrence.Create(entry, runKey, scheduledForUtc), runKey,
            reservation, cancellationToken).ConfigureAwait(false);
    }

    private Task ExecuteOrDispatchAsync(LocalAutomationOccurrence occurrence, string journalRunKey,
        LocalAutomationOffSweepWorker.Reservation? reservation, CancellationToken cancellationToken)
    {
        if (reservation is null)
        {
            return ExecuteClaimedAsync(occurrence, journalRunKey, cancellationToken);
        }
        _lastOffSweepDefinitionId = occurrence.Definition.DefinitionId;
        var authority = (store as ILocalAutomationExecutionAuthority)?.RetainExecutionAuthority();
        reservation.Dispatch(async token =>
        {
            using (authority)
            {
                await ExecuteTrackedAsync(occurrence, journalRunKey, token).ConfigureAwait(false);
            }
        }, occurrence, journalRunKey, cancellationToken);
        return Task.CompletedTask;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Tracked work observes every fault; a journal failure leaves the durable claim for restart reconciliation.")]
    private async Task ExecuteTrackedAsync(LocalAutomationOccurrence occurrence, string journalRunKey,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteClaimedAsync(occurrence, journalRunKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Restart reconciliation settles the durable claim; no automatic provider replay.
        }
        catch (Exception exception)
        {
            DefinitionFailed(logger, occurrence.Definition.DefinitionId, exception);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A throwing task is recorded as a failed run rather than leaving the claim open.")]
    private async Task ExecuteClaimedAsync(LocalAutomationOccurrence occurrence, string journalRunKey,
        CancellationToken cancellationToken)
    {
        using var activity = LocalAutomationTelemetry.ActivitySource.StartActivity("automation.run");
        activity?.SetTag("trigger", occurrence.Definition.TriggerKind.ToString());
        activity?.SetTag("window", occurrence.SourceWindow?.Policy.Kind.ToString());
        var started = Stopwatch.GetTimestamp();
        LocalAutomationExecution execution;
        try
        {
            execution = await registry.ExecuteAsync(occurrence, cancellationToken)
                .ConfigureAwait(false);
            if (occurrence.Definition.TaskKind == LocalAutomationTaskKind.ScheduledCameraAgentRestart &&
                execution is { Outcome: LocalAutomationRunOutcome.Running, Detail: not null } &&
                await store.HasInstallerLifecycleIntentAsync(journalRunKey, cancellationToken).ConfigureAwait(false))
                return; // The matched durable installer request owns the terminal outcome.
            if (execution is null || !Enum.IsDefined(execution.Outcome) ||
                execution.Outcome is LocalAutomationRunOutcome.Queued or LocalAutomationRunOutcome.Running ||
                execution.Detail is null)
            {
                execution = new(LocalAutomationRunOutcome.Failed, "The task returned no valid terminal outcome.");
            }
        }
        catch (Scripts.ScriptAttemptUnconfirmedException) when (occurrence.Definition.TaskKind == LocalAutomationTaskKind.CustomScript)
        {
            // The connection was lost after dispatch. Keep the claim for restart interruption reconciliation.
            // Stop must observe a conflict until the journal has a proven terminal disposition.
            throw;
        }
        catch (LocalAutomationDrainedCancellationException drained) when (cancellationToken.IsCancellationRequested)
        {
            // Execution authority remains held during this bounded, cancellation-independent write.
            await CompleteDrainedScriptAsync(journalRunKey, drained.Execution, drained.CompletedAtUtc).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (occurrence.Definition.TaskKind == LocalAutomationTaskKind.CustomScript)
            {
                // A script cancellation after launch carries drained evidence above. An ordinary
                // cancellation here happened before launch (including registry/startup checks).
                // Settle the already claimed occurrence now, rather than stamping a later restart.
                var notStarted = new LocalAutomationDrainedCancellationException(
                    new(LocalAutomationRunOutcome.Interrupted,
                        "script.cancelled-before-start; exit=; stdoutBytes=0; stderrBytes=0"),
                    timeProvider.GetUtcNow(), cancellationToken);
                await CompleteDrainedScriptAsync(journalRunKey, notStarted.Execution, notStarted.CompletedAtUtc).ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception exception)
        {
            // A registry that throws instead of returning a disposition must not leave the claim open
            // until the next restart: the occurrence is terminal and is recorded as failed.
            DefinitionFailed(logger, occurrence.Definition.DefinitionId, exception);
            execution = new LocalAutomationExecution(
                LocalAutomationRunOutcome.Failed,
                string.Concat("The registered task threw ", exception.GetType().Name, "."));
        }
        var elapsed = Stopwatch.GetElapsedTime(started);
        activity?.SetTag("outcome", execution.Outcome.ToString());
        if (occurrence.Definition.TaskKind == LocalAutomationTaskKind.CustomScript)
        {
            // A cancellation arriving after a drained normal result must not discard that result.
            await CompleteDrainedScriptAsync(journalRunKey, execution, timeProvider.GetUtcNow()).ConfigureAwait(false);
        }
        else
        {
            await store.CompleteRunAsync(journalRunKey, execution.Outcome, execution.Detail, cancellationToken)
                .ConfigureAwait(false);
        }
        telemetry?.RecordRun(occurrence.Definition.TriggerKind, execution.Outcome, elapsed);
        RunSettled(
            logger,
            occurrence.Definition.DefinitionId,
            occurrence.Definition.TriggerKind.ToString(),
            execution.Outcome.ToString());
    }

    private async Task CompleteDrainedScriptAsync(string journalRunKey, LocalAutomationExecution execution, DateTimeOffset completedAtUtc)
    {
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.CompleteDrainedRunAsync(journalRunKey, execution.Outcome, execution.Detail,
            completedAtUtc, completion.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// The run key is the occurrence identity and the command identity at once, so a retry of the
    /// same occurrence replays instead of acquiring twice. The revision prefix keeps a redefined
    /// automation from colliding with the occurrences of its previous revision.
    /// </summary>
    private static string RunKey(LocalAutomationRunnerEntry entry, char discriminator, long occurrence)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{entry.Definition.DefinitionId}|{entry.RevisionSha256[..16]}|{discriminator}{occurrence}");

    [LoggerMessage(7422, LogLevel.Information, "Local automation runs are disabled by configuration.")]
    private static partial void RunnerDisabled(ILogger logger);

    [LoggerMessage(7404, LogLevel.Warning, "The local automation sweep could not read durable state.")]
    private static partial void SweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(11306, LogLevel.Warning, "The installer automation store could not be verified. Capture can start while automation retries.")]
    private static partial void InstalledStoreUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(7405, LogLevel.Warning,
        "The durable capture sequence is unavailable; capture-relative automations stay pending.")]
    private static partial void CaptureSequenceUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(7424, LogLevel.Warning,
        "Local automation {DefinitionId} has no upcoming source window: {ReasonCode}.")]
    private static partial void WindowUnavailable(ILogger logger, string definitionId, string reasonCode);

    [LoggerMessage(7423, LogLevel.Warning, "Local automation {DefinitionId} failed to evaluate.")]
    private static partial void DefinitionFailed(ILogger logger, string definitionId, Exception exception);

    [LoggerMessage(7425, LogLevel.Warning, "A local automation cancellation callback failed during runner disposal.")]
    private static partial void DisposalCancellationFailed(ILogger logger, Exception exception);

    [LoggerMessage(7407, LogLevel.Information,
        "Local automation {DefinitionId} on trigger {Trigger} settled with outcome {Outcome}.")]
    private static partial void RunSettled(ILogger logger, string definitionId, string trigger, string outcome);
}
