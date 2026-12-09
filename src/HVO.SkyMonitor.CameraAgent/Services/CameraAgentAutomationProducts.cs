using HVO.SkyMonitor.AgentCore;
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
    string? GraphRevisionId, IReadOnlyList<CameraAgentAutomationNodeUsage> Usages)
{
    // Draft diagnostics are builder state. The usage API describes only the active graph.
    internal IReadOnlyList<ScheduledStillSource> StillSources { get; init; } = [];
}

internal sealed class CameraAgentAutomationProducts(
    NightlyProductSourceCatalogue sourceCatalogue, IOptions<CameraAgentHostOptions> hostOptions,
    ILocalAutomationStore automations, CaptureAdmissionCoordinator capture, IConfiguration configuration) : IScheduledProductPinProvider
{
    public async ValueTask<CameraAgentAutomationProductsState> ReadAsync(CancellationToken cancellationToken)
    {
        var sourceState = await sourceCatalogue.ReadAsync(cancellationToken).ConfigureAwait(false);
        var options = hostOptions.Value.NightlyProducts;
        var problem = options.Enabled && ActiveSource(options, sourceState) is null
            ? "The running still preset differs from the active graph or rig. Select a compatible source and review the new pin."
            : null;
        var pending = ReadConfiguredStills();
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
        return ProjectUsage(sourceState, state, hostOptions.Value, ReadConfiguredStills());
    }

    public ValueTask<IReadOnlyList<NightlyProductSourceChoice>?> ReadDraftSourcesAsync(
        CapturePipelineConfig pipeline, CancellationToken cancellationToken)
        => sourceCatalogue.ReadDraftSourcesAsync(pipeline, cancellationToken);

    private NightlyProductOptions ReadConfiguredStills()
        => configuration.GetSection(CameraAgentSettingsCatalogue.NightlySection).Get<NightlyProductOptions>() ?? new();

    internal static CameraAgentAutomationGraphUsage ProjectUsage(
        NightlyProductSourceCatalogueState sourceState, LocalAutomationOperatorState state, CameraAgentHostOptions options,
        NightlyProductOptions? configuredStills = null)
    {
        var stillSource = ActiveSource(options.NightlyProducts, sourceState);
        var entries = new List<CameraAgentAutomationNodeUsage>();
        var bindings = new List<ScheduledStillSource>();
        foreach (var definition in state.Definitions)
        {
            var task = definition.Definition;
            if (definition.RegistryRejection is null &&
                task.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration && options.TimeLapses.Enabled &&
                task.TaskTarget == options.TimeLapses.Target &&
                string.Equals(options.TimeLapses.RigProfileSha256, sourceState.RigProfileSha256, StringComparison.OrdinalIgnoreCase))
                entries.Add(ToUsage("$raw", "Time-lapse"));
            else if (task.TaskKind == LocalAutomationTaskKind.StillImageGeneration &&
                NightlyProductPreset.TryParseTarget(task.TaskTarget, out var kind) && kind != NightlyProductKind.DailySummary)
            {
                var product = CameraAgentSettingsService.ProductName(kind);
                var running = options.NightlyProducts;
                if (running.Enabled && running.SourceNodeId is { Length: > 0 } node &&
                    NightlyProductPreset.Matches(task.TaskTarget, kind, running))
                {
                    var usage = ToUsage(node, product);
                    if (definition.RegistryRejection is null && stillSource is not null)
                        entries.Add(usage);
                    if (task.Enabled)
                        bindings.Add(new(usage, running, PendingRestart: false));
                }
                else if (task.Enabled && configuredStills is { Enabled: true, SourceNodeId: { Length: > 0 } pendingNode } &&
                    NightlyProductPreset.Matches(task.TaskTarget, kind, configuredStills))
                    bindings.Add(new(ToUsage(pendingNode, product), configuredStills, PendingRestart: true));
            }

            CameraAgentAutomationNodeUsage ToUsage(string nodeId, string product) =>
                new(nodeId, task.DefinitionId, task.Name, product, task.Enabled, CameraAgentSettingsService.DefinitionHref(task.DefinitionId));
        }
        return new(sourceState.GraphRevisionId, entries) { StillSources = bindings };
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
        => !preset.Enabled ? null : catalogue.Sources.SingleOrDefault(candidate => ScheduledStillSource.Matches(preset, candidate));
}
