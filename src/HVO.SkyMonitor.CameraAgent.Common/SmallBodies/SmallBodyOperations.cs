using System.Collections.Immutable;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public enum SmallBodyCommandDisposition { Applied, Queued, Replayed, Invalid, Conflict, Unavailable }

public sealed record SmallBodyCommandResult(SmallBodyCommandDisposition Disposition, string Reason,
    DateTimeOffset? NextPermittedAttemptUtc = null, SmallBodyWatchlist? Watchlist = null);

/// <summary>Shares small-body operator commands and their policy between CameraAgent's UI and API.</summary>
public sealed partial class SmallBodyOperations(SmallBodyRefreshService refresh, ILocalAutomationStore automation,
    IOptions<CameraAgentHostOptions> host, TimeProvider clock, ILogger<SmallBodyOperations> logger)
{
    public async ValueTask<SmallBodyRefreshStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var status = await refresh.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var definition = await FindDefinitionAsync(cancellationToken).ConfigureAwait(false);
        var enabled = host.Value.Automation.Enabled && definition is { Definition.Enabled: true, RegistryRejection: null };
        var scheduled = enabled && status.Enabled && status.NetworkEnabled && status.WatchlistCount > 0 &&
            status.ProviderHalt is null && status.Reason != nameof(SmallBodyRefreshOutcome.Unconfigured)
            ? definition?.NextRunUtc : null;
        return status with
        {
            ScheduleEnabled = enabled,
            ScheduleIntervalSeconds = definition?.Definition.TriggerInterval,
            NextDueUtc = scheduled is { } next
                ? NextPermittedOccurrence(next, definition!.Definition.TriggerInterval, status.NextPermittedAttemptUtc)
                : null,
            Automation = status.Automation with
            {
                RevisionHash = definition?.RevisionSha256 ?? status.Automation.RevisionHash,
                LastRunKey = definition?.LastRun?.RunKey ?? status.Automation.LastRunKey
            }
        };
    }

    public SmallBodyWatchlist GetWatchlist() => refresh.GetWatchlist();

    public async ValueTask<SmallBodyCommandResult> ReplaceWatchlistAsync(string? expectedRevision,
        IReadOnlyList<SmallBodyWatchTarget>? targets, string actor, CancellationToken cancellationToken)
    {
        if (!ValidActor(actor) || !SmallBodySnapshotStore.IsHash(expectedRevision) || !SmallBodyOptions.IsValidWatchlist(targets))
            return new(SmallBodyCommandDisposition.Invalid, "small-body.invalid-watchlist");

        var frozen = ImmutableArray.CreateRange(targets!);
        var result = await refresh.ReplaceWatchlistAsync(expectedRevision!, frozen, cancellationToken).ConfigureAwait(false);
        if (result.Reason == "small-body.watchlist-saved")
            WatchlistSaved(logger, actor, frozen.Length);
        return result;
    }

    public async ValueTask<SmallBodyCommandResult> QueueRefreshAsync(string? key, string actor, string? reason,
        CancellationToken cancellationToken)
    {
        if (!ValidActor(actor) || !LocalAutomationDefinitionValidator.IsText(key, LocalAutomationContract.MaximumIdempotencyKeyLength) ||
            !LocalAutomationDefinitionValidator.IsText(reason, LocalAutomationContract.MaximumReasonLength))
            return new(SmallBodyCommandDisposition.Invalid, "small-body.invalid-refresh-request");
        if (automation is not ILocalAutomationOccurrenceStore occurrences)
            return new(SmallBodyCommandDisposition.Unavailable, "small-body.automation-unavailable");

        var definition = await FindDefinitionAsync(cancellationToken).ConfigureAwait(false);
        if (definition is null)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.schedule-required");
        var request = new LocalAutomationRunNowRequest(SmallBodyRefreshService.DefinitionId, definition.Version, key!, actor, reason!);
        var replay = await occurrences.FindRunNowReplayAsync(request, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
            return Map(replay);

        var status = await refresh.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status.Reason == nameof(SmallBodyRefreshOutcome.StorageUnavailable))
            return new(SmallBodyCommandDisposition.Unavailable, "small-body.storage-unavailable");
        if (!status.Enabled || !status.NetworkEnabled || status.WatchlistCount == 0 ||
            status.Reason == nameof(SmallBodyRefreshOutcome.Unconfigured))
            return new(SmallBodyCommandDisposition.Conflict, "small-body.acquisition-unavailable");
        if (!host.Value.Automation.Enabled || !definition.Definition.Enabled || definition.RegistryRejection is not null)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.schedule-disabled");
        if (status.ProviderHalt is not null)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.provider-halted", status.NextPermittedAttemptUtc);
        if (status.NextPermittedAttemptUtc is { } next && clock.GetUtcNow() < next)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.provider-floor", next);

        return Map(await occurrences.RunNowAsync(request, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<SmallBodyCommandResult> ResumeAsync(DateTimeOffset? expectedHaltSinceUtc, string actor,
        CancellationToken cancellationToken)
    {
        if (!ValidActor(actor) || expectedHaltSinceUtc is not { Offset.Ticks: 0 } expected || expected == DateTimeOffset.MinValue)
            return new(SmallBodyCommandDisposition.Invalid, "small-body.invalid-halt-time");

        var result = await refresh.ResumeAsync(expected, cancellationToken).ConfigureAwait(false);
        if (result.Disposition == SmallBodyCommandDisposition.Applied)
            ProviderResumed(logger, actor, expected);
        return result;
    }

    private async ValueTask<LocalAutomationDefinitionState?> FindDefinitionAsync(CancellationToken cancellationToken)
    {
        var state = await automation.GetStateAsync(cancellationToken).ConfigureAwait(false);
        return state.Definitions.SingleOrDefault(static entry => entry.Definition.DefinitionId == SmallBodyRefreshService.DefinitionId &&
            entry.Definition.TaskKind == LocalAutomationTaskKind.SmallBodyEphemerisRefresh);
    }

    private static DateTimeOffset NextPermittedOccurrence(DateTimeOffset next, int intervalSeconds, DateTimeOffset? permitted)
    {
        if (permitted is null || permitted <= next)
            return next;
        var shortfall = permitted.Value - next;
        if (shortfall.TotalSeconds <= SmallBodyRefreshService.MaximumPrecisionWaitSeconds)
            return permitted.Value;

        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var extraCycles = (shortfall.Ticks - TimeSpan.FromSeconds(SmallBodyRefreshService.MaximumPrecisionWaitSeconds).Ticks +
            interval.Ticks - 1) / interval.Ticks;
        var slot = SmallBodyOptions.AddDelay(next, TimeSpan.FromTicks(extraCycles * interval.Ticks));
        return slot < permitted.Value ? permitted.Value : slot;
    }

    private static SmallBodyCommandResult Map(LocalAutomationCommandResult result) => result.Status switch
    {
        LocalAutomationCommandStatus.Applied => new(SmallBodyCommandDisposition.Queued, "small-body.refresh-queued"),
        LocalAutomationCommandStatus.Replayed or LocalAutomationCommandStatus.Unchanged =>
            new(SmallBodyCommandDisposition.Replayed, "small-body.refresh-replayed"),
        LocalAutomationCommandStatus.Invalid => new(SmallBodyCommandDisposition.Invalid, result.ReasonCode ?? "small-body.invalid-refresh-request"),
        _ => new(SmallBodyCommandDisposition.Conflict, result.ReasonCode ?? "small-body.refresh-conflict")
    };

    private static bool ValidActor(string actor) =>
        LocalAutomationDefinitionValidator.IsText(actor, LocalAutomationContract.MaximumActorLength);

    [LoggerMessage(EventId = 7791, Level = LogLevel.Information,
        Message = "Owner {Actor} updated the small-body watchlist to {Count} targets.")]
    private static partial void WatchlistSaved(ILogger logger, string actor, int count);

    [LoggerMessage(EventId = 7792, Level = LogLevel.Information,
        Message = "Owner {Actor} cleared the small-body provider halt from {HaltSinceUtc}.")]
    private static partial void ProviderResumed(ILogger logger, string actor, DateTimeOffset haltSinceUtc);
}
