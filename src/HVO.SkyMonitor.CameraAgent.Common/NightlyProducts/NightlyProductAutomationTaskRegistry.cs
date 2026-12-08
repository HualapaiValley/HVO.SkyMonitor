using System.ComponentModel.DataAnnotations;
using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;

/// <summary>Offers real still-image presets through the delivered durable source-window runner.</summary>
internal sealed class NightlyProductAutomationTaskRegistry(
    NightlyProductGenerator generator, IOptions<CameraAgentHostOptions> options) : ILocalAutomationWindowTaskAdapter
{
    public LocalAutomationTaskDescriptor Describe()
    {
        var preset = options.Value.NightlyProducts;
        var enabled = preset.Enabled && Validator.TryValidateObject(preset, new ValidationContext(preset), [], true);
        LocalAutomationProducerPreset[] presets = enabled ?
        [
            new(NightlyProductPreset.Target(NightlyProductKind.Keogram, preset), "Keogram",
                [.. SourceParameters(preset),
                 new("Column width", preset.KeogramColumnSeconds.ToString(CultureInfo.InvariantCulture) + " seconds"),
                 new("Maximum gap between frames", preset.KeogramMaximumGapSeconds.ToString(CultureInfo.InvariantCulture) + " seconds")]),
            new(NightlyProductPreset.Target(NightlyProductKind.StarTrail, preset), "Star trail",
                [.. SourceParameters(preset), new("Dark-night threshold", "−18° geometric solar altitude")]),
            new(NightlyProductPreset.Target(NightlyProductKind.DailySummary, preset), "Daily summary",
                SourceParameters(preset))
        ] : [];
        return new(LocalAutomationTaskKind.StillImageGeneration,
            "Generates a planned-window keogram, a dark-night star trail, or a sunrise-day summary from fixed-transfer sources.",
            [LocalAutomationTriggerKind.SourceWindowClosed],
            [.. presets.Select(static item => item.Target)],
            Available: enabled, UnavailableReason: enabled ? null : "Still generation requires an enabled, pinned source recipe and rig.")
        {
            SupportedSourceWindows = [LocalAutomationSourceWindowKind.CompletedCivilHour, LocalAutomationSourceWindowKind.SunriseDay],
            ProducerPresets = presets
        };
    }

    private static LocalAutomationPresetParameter[] SourceParameters(NightlyProductOptions preset) =>
    [
        new("Source node", preset.SourceNodeId!),
        new("Output variant", preset.SourceOutputVariant ?? "Recorded preview"),
        new("Graph revision at binding", preset.SourceGraphRevisionId ?? "Legacy preset"),
        new("Source recipe SHA-256", preset.SourceRecipeIdentitySha256!),
        new("Rig profile SHA-256", preset.RigProfileSha256!)
    ];

    public LocalAutomationRegistryRejection? Validate(LocalAutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var descriptor = Describe();
        if (!descriptor.Available || definition.TaskKind != descriptor.TaskKind ||
            !descriptor.CompatibleTriggers.Contains(definition.TriggerKind) || definition.SourceWindow is null ||
            !descriptor.Targets.Contains(definition.TaskTarget, StringComparer.Ordinal) ||
            !NightlyProductPreset.TryParseTarget(definition.TaskTarget, out var kind))
            return new(LocalAutomationContract.UnregisteredTargetReasonCode, "definition.taskTarget");
        if (kind == NightlyProductKind.DailySummary && definition.SourceWindow.Kind != LocalAutomationSourceWindowKind.SunriseDay)
            return new(LocalAutomationContract.UnregisteredCombinationReasonCode, "definition.sourceWindow.kind");
        var expected = kind != NightlyProductKind.StarTrail
            ? LocalAutomationSourceSelection.AllActualSources : LocalAutomationSourceSelection.DarkNightActualSources;
        return definition.SourceWindow.Selection == expected ? null
            : new(LocalAutomationContract.UnregisteredCombinationReasonCode, "definition.sourceWindow.selection");
    }

    public async ValueTask<LocalAutomationExecution> ExecuteAsync(LocalAutomationOccurrence occurrence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        if (!occurrence.IsValid() || Validate(occurrence.Definition) is not null)
            return new(LocalAutomationRunOutcome.Failed, "The retained still-product preset is unavailable or invalid.");
        var report = await generator.RunAsync(occurrence, cancellationToken).ConfigureAwait(false);
        return new(Outcome(report), report.Describe());
    }

    internal static LocalAutomationRunOutcome Outcome(NightlyProductRunReport report) =>
        !report.Ready || report.FailedWindows > 0 || report.PendingWindows > 0
            ? LocalAutomationRunOutcome.Failed : LocalAutomationRunOutcome.Succeeded;
}
