using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal sealed record CameraAgentAutomationProductsState(
    NightlyProductSourceCatalogueState StillSources,
    string? StillSourceProblem,
    bool StillSourcePendingRestart,
    string? MeteorDrainBlock);

/// <summary>A product definition projected onto the active graph for the canvas's read-only used-by chips.</summary>
internal sealed record CameraAgentAutomationNodeUsage(
    string NodeId, string DefinitionId, string Name, string Product, bool Enabled, string Href);

internal sealed record CameraAgentAutomationGraphUsage(
    string? GraphRevisionId, IReadOnlyList<CameraAgentAutomationNodeUsage> Usages);

internal sealed class CameraAgentAutomationProducts(
    NightlyProductSourceCatalogue sourceCatalogue, IOptions<CameraAgentHostOptions> hostOptions,
    ILocalAutomationStore automations, CaptureAdmissionCoordinator capture, IConfiguration configuration)
{
    public async ValueTask<CameraAgentAutomationProductsState> ReadAsync(CancellationToken cancellationToken)
    {
        var sourceState = await sourceCatalogue.ReadAsync(cancellationToken).ConfigureAwait(false);
        var options = hostOptions.Value.NightlyProducts;
        var problem = options.Enabled && ActiveSource(options, sourceState) is null
            ? "The running still preset differs from the active graph or rig. Select a compatible source and review the new pin."
            : null;
        var pending = configuration.GetSection(CameraAgentSettingsCatalogue.NightlySection).Get<NightlyProductOptions>() ?? new();
        var required = bool.TryParse(configuration["CameraAgent:TransientDetection:Required"], out var value) && value;
        var drainBlock = required ? CameraAgentSettingsService.MeteorRequiredGuidance
            : await capture.ReadMeteorDrainBlockAsync(cancellationToken).ConfigureAwait(false);
        return new(sourceState, problem, StillSourcePinsChanged(options, pending), drainBlock);
    }

    internal static bool StillSourcePinsChanged(NightlyProductOptions running, NightlyProductOptions configured)
        => running.SourceRecipeIdentitySha256 != configured.SourceRecipeIdentitySha256 ||
            running.SourceOutputVariant != configured.SourceOutputVariant ||
            running.RigProfileSha256 != configured.RigProfileSha256 ||
            running.SourceGraphRevisionId != configured.SourceGraphRevisionId;

    public async ValueTask<CameraAgentAutomationGraphUsage> ReadGraphUsageAsync(CancellationToken cancellationToken)
    {
        var sourceState = await sourceCatalogue.ReadAsync(cancellationToken).ConfigureAwait(false);
        var state = await automations.GetStateAsync(cancellationToken).ConfigureAwait(false);
        return ProjectUsage(sourceState, state, hostOptions.Value);
    }

    internal static CameraAgentAutomationGraphUsage ProjectUsage(
        NightlyProductSourceCatalogueState sourceState, LocalAutomationOperatorState state, CameraAgentHostOptions options)
    {
        var stillSource = ActiveSource(options.NightlyProducts, sourceState);
        var entries = new List<CameraAgentAutomationNodeUsage>();
        foreach (var definition in state.Definitions.Where(static definition => definition.RegistryRejection is null))
        {
            var task = definition.Definition;
            if (task.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration && options.TimeLapses.Enabled &&
                task.TaskTarget == options.TimeLapses.Target &&
                string.Equals(options.TimeLapses.RigProfileSha256, sourceState.RigProfileSha256, StringComparison.OrdinalIgnoreCase))
                entries.Add(ToUsage("$raw", "Time-lapse"));
            else if (task.TaskKind == LocalAutomationTaskKind.StillImageGeneration && stillSource is not null &&
                NightlyProductPreset.TryParseTarget(task.TaskTarget, out var kind) && kind != NightlyProductKind.DailySummary &&
                NightlyProductPreset.Matches(task.TaskTarget, kind, options.NightlyProducts))
                entries.Add(ToUsage(stillSource.NodeId, CameraAgentSettingsService.ProductName(kind)));

            CameraAgentAutomationNodeUsage ToUsage(string nodeId, string product) =>
                new(nodeId, task.DefinitionId, task.Name, product, task.Enabled, CameraAgentSettingsService.DefinitionHref(task.DefinitionId));
        }
        return new(sourceState.GraphRevisionId, entries);
    }

    internal static LocalAutomationProducerPreset? RebindChoice(
        LocalAutomationDefinition definition, LocalAutomationTaskDescriptor? descriptor)
    {
        if (descriptor is not { Available: true })
            return null;
        if (definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration)
            return descriptor.ProducerPresets.SingleOrDefault(preset => preset.Target != definition.TaskTarget);
        if (definition.TaskKind != LocalAutomationTaskKind.StillImageGeneration ||
            !NightlyProductPreset.TryParseTarget(definition.TaskTarget, out var kind))
            return null;

        return descriptor.ProducerPresets.SingleOrDefault(preset => preset.Target != definition.TaskTarget &&
            NightlyProductPreset.TryParseTarget(preset.Target, out var candidate) && candidate == kind);
    }

    private static NightlyProductSourceChoice? ActiveSource(NightlyProductOptions preset, NightlyProductSourceCatalogueState catalogue)
        => !preset.Enabled ? null : catalogue.Sources.SingleOrDefault(candidate =>
            candidate.NodeId == preset.SourceNodeId &&
            (preset.SourceOutputVariant is null || candidate.OutputVariant == preset.SourceOutputVariant) &&
            string.Equals(candidate.RecipeIdentitySha256, preset.SourceRecipeIdentitySha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.RigProfileSha256, preset.RigProfileSha256, StringComparison.OrdinalIgnoreCase));
}
