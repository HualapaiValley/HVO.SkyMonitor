using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>Routes the reserved JPL watchlist schedule through the durable Local Automation runner.</summary>
public sealed class SmallBodyAutomationAdapter(SmallBodyRefreshService refresh,
    ISmallBodyTimeDataResolver timeData, TimeProvider clock) : ILocalAutomationPeriodicTaskAdapter
{
    public const int MinimumIntervalSeconds = 21_600;
    public const int MaximumIntervalSeconds = 604_800;
    public const int DefaultIntervalSeconds = 86_400;
    internal const string ReservedDefinitionId = "small-body.reserved-definition-id";

    private static readonly LocalAutomationTaskDescriptor Descriptor = new(
        LocalAutomationTaskKind.SmallBodyEphemerisRefresh,
        "Refreshes the site-local comet and asteroid watchlist from JPL SSD.",
        [LocalAutomationTriggerKind.Periodic], [SmallBodyRefreshService.TaskTarget], Available: true, UnavailableReason: null);

    public LocalAutomationTaskKind TaskKind => LocalAutomationTaskKind.SmallBodyEphemerisRefresh;
    public bool SupportsRunNow => true;
    public bool RunsOffSweep => true;

    public LocalAutomationTaskDescriptor Describe() => Descriptor;

    public LocalAutomationRegistryRejection? Validate(LocalAutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.DefinitionId != SmallBodyRefreshService.DefinitionId)
            return new(ReservedDefinitionId, "definition.definitionId");
        if (definition.TaskTarget != SmallBodyRefreshService.TaskTarget)
            return new(LocalAutomationContract.UnregisteredTargetReasonCode, "definition.taskTarget");
        if (definition.TriggerKind != LocalAutomationTriggerKind.Periodic || definition.SourceWindow is not null)
            return new(LocalAutomationContract.UnregisteredCombinationReasonCode, "definition.triggerKind");
        return definition.TriggerInterval is < MinimumIntervalSeconds or > MaximumIntervalSeconds
            ? new("small-body.invalid-interval", "definition.triggerInterval")
            : null;
    }

    public async ValueTask<LocalAutomationExecution> ExecuteAsync(LocalAutomationOccurrence occurrence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        var outcome = await refresh.ExecuteOccurrenceAsync(occurrence, cancellationToken).ConfigureAwait(false);
        if (outcome == SmallBodyRefreshOutcome.Activated)
        {
            var now = clock.GetUtcNow();
            await timeData.ResolveAsync(new OrbitalUtcInterval(now, now), cancellationToken).ConfigureAwait(false);
        }
        return new(outcome switch
        {
            SmallBodyRefreshOutcome.Activated => LocalAutomationRunOutcome.Succeeded,
            SmallBodyRefreshOutcome.AllFailed or SmallBodyRefreshOutcome.ObserverMismatch or SmallBodyRefreshOutcome.StorageUnavailable
                => LocalAutomationRunOutcome.Failed,
            _ => LocalAutomationRunOutcome.Skipped
        }, $"Small-body ephemeris refresh: {outcome}.");
    }
}
