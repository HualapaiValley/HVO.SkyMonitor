using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

/// <summary>Resolves the installer's fallback presets against the graph and rig selected for capture.</summary>
internal sealed class InstalledNightlyDefaults(
    InstalledNightlyDefaultsSource defaults,
    IConfiguration configuration,
    IOptions<CameraAgentHostOptions> options,
    IRawCaptureIngress ingress,
    ProcessingGraphOperationsCoordinator graphs,
    NightlyProductSourceCatalogue sources,
    SqliteLocalAutomationStore store)
{
    private const string StillsSection = "CameraAgent:NightlyProducts";
    private const string VideoSection = "CameraAgent:TimeLapses";
    private static readonly TimeSpan SettleAllowance = TimeSpan.FromMinutes(15);

    internal async Task ApplyAsync(CameraModuleConfig profile, CancellationToken cancellationToken)
    {
        // The active graph registry shares the raw-ingress journal. Join its existing initialization
        // before resolving the graph, even if this startup reaches capture configuration first.
        _ = await ingress.InitializeForOperationsAsync(cancellationToken).ConfigureAwait(false);
        var registry = await graphs.EnsureConfiguredBasicAsync(profile, cancellationToken).ConfigureAwait(false);
        var active = await sources.ReadActiveSourcesAsync(profile, registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
        var stillSection = configuration.GetSection(StillsSection);
        var videoSection = configuration.GetSection(VideoSection);
        var fallback = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var hasRequestedNode = defaults.TryReadExplicitValue(stillSection, nameof(NightlyProductOptions.SourceNodeId), out var requestedNode);
        var source = active.Sources.SingleOrDefault(choice => choice.NodeId == (hasRequestedNode ? requestedNode : "NightlyPreview"));
        if (source is null && !hasRequestedNode && active.Sources is [var soleSource])
            source = soleSource;

        // A fully pinned operator preset keeps its identity. An unpinned source can use the active
        // fixed transfer, including when the operator chose a different eligible node by name.
        if (source is not null &&
            (!defaults.TryReadExplicitValue(stillSection, nameof(NightlyProductOptions.SourceOutputVariant), out var variant) ||
                variant == source.OutputVariant) &&
            !defaults.TryReadExplicitValue(stillSection, nameof(NightlyProductOptions.SourceRecipeIdentitySha256), out _) &&
            !defaults.TryReadExplicitValue(stillSection, nameof(NightlyProductOptions.RigProfileSha256), out _))
        {
            fallback[$"{StillsSection}:Enabled"] = "true";
            fallback[$"{StillsSection}:SourceNodeId"] = source.NodeId;
            fallback[$"{StillsSection}:SourceOutputVariant"] = source.OutputVariant;
            fallback[$"{StillsSection}:SourceRecipeIdentitySha256"] = source.RecipeIdentitySha256;
            fallback[$"{StillsSection}:SourceGraphRevisionId"] = source.GraphRevisionId;
            fallback[$"{StillsSection}:RigProfileSha256"] = source.RigProfileSha256;
        }
        if (!defaults.TryReadExplicitValue(videoSection, nameof(TimeLapseOptions.RigProfileSha256), out _))
        {
            fallback[$"{VideoSection}:Enabled"] = "true";
            fallback[$"{VideoSection}:RigProfileSha256"] = active.RigProfileSha256;
        }

        defaults.Publish(fallback);
        var stills = stillSection.Get<NightlyProductOptions>() ?? new();
        var video = videoSection.Get<TimeLapseOptions>() ?? new();
        Validator.ValidateObject(stills, new(stills), validateAllProperties: true);
        Validator.ValidateObject(video, new(video), validateAllProperties: true);
        options.Value.ApplyInstalledProductPresets(stills, video);

        if (options.Value.Automation.Enabled)
            await store.SeedNightlyDefaultsAsync(CreateDefinitions(stills, video), cancellationToken).ConfigureAwait(false);
    }

    private static List<LocalAutomationSaveRequest> CreateDefinitions(NightlyProductOptions stills, TimeLapseOptions video)
    {
        var definitions = new List<LocalAutomationSaveRequest>(4);
        if (stills.Enabled)
        {
            definitions.Add(Create("Keogram", LocalAutomationTaskKind.StillImageGeneration,
                NightlyProductPreset.Target(NightlyProductKind.Keogram, stills), LocalAutomationSourceSelection.AllActualSources));
            definitions.Add(Create("Star trail", LocalAutomationTaskKind.StillImageGeneration,
                NightlyProductPreset.Target(NightlyProductKind.StarTrail, stills), LocalAutomationSourceSelection.DarkNightActualSources));
            definitions.Add(Create("Daily summary", LocalAutomationTaskKind.StillImageGeneration,
                NightlyProductPreset.Target(NightlyProductKind.DailySummary, stills), LocalAutomationSourceSelection.AllActualSources));
        }
        if (video.Enabled)
            definitions.Add(Create("Time-lapse", LocalAutomationTaskKind.TimeLapseGeneration,
                video.Target, LocalAutomationSourceSelection.AllActualSources));
        return definitions;
    }

    private static LocalAutomationSaveRequest Create(string name, LocalAutomationTaskKind kind, string target,
        LocalAutomationSourceSelection selection) =>
        new($"default-{Guid.NewGuid():N}", name, true, kind, target,
            LocalAutomationTriggerKind.SourceWindowClosed, 1, 0, Guid.NewGuid().ToString("D"),
            "installer", "Default nightly automation", new(LocalAutomationSourceWindowPolicy.CurrentVersion,
                LocalAutomationSourceWindowKind.SunriseDay, selection, SettleAllowance));
}

/// <summary>Supplies runtime-derived fallback values below appsettings and all operator providers.</summary>
internal sealed class InstalledNightlyDefaultsSource(IConfigurationRoot configuration) : ConfigurationProvider, IConfigurationSource
{
    internal static bool Requested(IConfiguration configuration) =>
        configuration.GetValue<bool?>("CameraAgent:InstallerNightlyDefaults") ??
        // Existing installer deployments already carry this generated location source.
        string.Equals(configuration["CameraAgent:DeploymentLocation:Source"], "installer", StringComparison.Ordinal);

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;

    internal bool TryReadExplicitValue(IConfigurationSection section, string name, out string? value)
    {
        var key = ConfigurationPath.Combine(section.Path, name);
        foreach (var provider in configuration.Providers.Reverse())
            if (!ReferenceEquals(provider, this) && provider.TryGet(key, out value))
                return true;
        value = null;
        return false;
    }

    internal void Publish(Dictionary<string, string?> values) => Data = values;
}
