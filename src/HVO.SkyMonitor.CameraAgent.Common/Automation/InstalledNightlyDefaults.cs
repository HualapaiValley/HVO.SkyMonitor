using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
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

    internal async Task ApplyInstalledProductPresetsAsync(CameraModuleConfig profile, CancellationToken cancellationToken)
    {
        var stillSection = configuration.GetSection(StillsSection);
        var videoSection = configuration.GetSection(VideoSection);
        var fallback = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var source = await ResolveStillSourceAsync(profile, stillSection, cancellationToken).ConfigureAwait(false);
        if (source is not null)
        {
            fallback[$"{StillsSection}:Enabled"] = "true";
            fallback[$"{StillsSection}:SourceNodeId"] = source.NodeId;
            fallback[$"{StillsSection}:SourceOutputVariant"] = source.OutputVariant;
            fallback[$"{StillsSection}:SourceRecipeIdentitySha256"] = source.RecipeIdentitySha256;
            fallback[$"{StillsSection}:SourceGraphRevisionId"] = source.GraphRevisionId;
            fallback[$"{StillsSection}:RigProfileSha256"] = source.RigProfileSha256;
        }
        if (videoSection.GetValue<bool?>(nameof(TimeLapseOptions.Enabled)) != false &&
            !defaults.TryReadExplicitValue(videoSection, nameof(TimeLapseOptions.RigProfileSha256), out _))
        {
            fallback[$"{VideoSection}:Enabled"] = "true";
            fallback[$"{VideoSection}:RigProfileSha256"] = RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig);
        }

        using var resolved = new ConfigurationManager();
        resolved.AddInMemoryCollection(fallback).AddInMemoryCollection(stillSection.AsEnumerable().Concat(videoSection.AsEnumerable()));
        // Output lookup uses the exact published node ID, even when the operator chose it with different casing.
        if (source is not null)
            resolved[$"{StillsSection}:SourceNodeId"] = source.NodeId;
        var stills = resolved.GetSection(StillsSection).Get<NightlyProductOptions>() ?? new();
        var video = resolved.GetSection(VideoSection).Get<TimeLapseOptions>() ?? new();
        stills.DeferIfUnpinned();
        video.DeferIfUnpinned();
        Validator.ValidateObject(stills, new(stills), validateAllProperties: true);
        Validator.ValidateObject(video, new(video), validateAllProperties: true);
        defaults.Publish(fallback);
        options.Value.ApplyInstalledProductPresets(stills, video);
    }

    private async Task<NightlyProductSourceChoice?> ResolveStillSourceAsync(
        CameraModuleConfig profile, IConfigurationSection section, CancellationToken cancellationToken)
    {
        var enabled = section.GetValue<bool?>(nameof(NightlyProductOptions.Enabled));
        if (enabled == false)
            return null;
        var hasNode = defaults.TryReadExplicitValue(section, nameof(NightlyProductOptions.SourceNodeId), out var requestedNode);
        var hasRecipe = defaults.TryReadExplicitValue(section, nameof(NightlyProductOptions.SourceRecipeIdentitySha256), out var recipe);
        var hasRig = defaults.TryReadExplicitValue(section, nameof(NightlyProductOptions.RigProfileSha256), out var rig);
        if ((hasNode && hasRecipe && hasRig) || (enabled is null && (hasRecipe || hasRig)))
            return null;

        // The graph registry shares the raw-ingress journal and uses the exact active revision.
        _ = await ingress.InitializeForOperationsAsync(cancellationToken).ConfigureAwait(false);
        var registry = await graphs.EnsureConfiguredBasicAsync(profile, cancellationToken).ConfigureAwait(false);
        var active = await sources.ReadActiveSourcesAsync(profile, registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
        var source = hasNode
            ? active.Sources.SingleOrDefault(choice => string.Equals(choice.NodeId, requestedNode, StringComparison.OrdinalIgnoreCase))
            : NightlyProductSourceCatalogue.SelectInstallerSource(active.Sources);

        return source is not null &&
            (!hasRecipe || string.Equals(recipe, source.RecipeIdentitySha256, StringComparison.OrdinalIgnoreCase)) &&
            (!hasRig || string.Equals(rig, source.RigProfileSha256, StringComparison.OrdinalIgnoreCase)) &&
            MatchesOptionalPin(nameof(NightlyProductOptions.SourceOutputVariant), source.OutputVariant) &&
            MatchesOptionalPin(nameof(NightlyProductOptions.SourceGraphRevisionId), source.GraphRevisionId)
            ? source : null;

        bool MatchesOptionalPin(string name, string expected) =>
            !defaults.TryReadExplicitValue(section, name, out var pin) || string.Equals(pin, expected, StringComparison.Ordinal);
    }

    internal Task SeedAsync(CancellationToken cancellationToken) => options.Value.Automation.Enabled
        ? store.SeedNightlyDefaultsAsync(CreateDefinitions(options.Value.NightlyProducts, options.Value.TimeLapses), cancellationToken)
        : Task.CompletedTask;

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
public sealed class InstalledNightlyDefaultsSource : ConfigurationProvider, IConfigurationSource
{
    private readonly IConfigurationRoot _configuration;

    internal InstalledNightlyDefaultsSource(IConfigurationRoot configuration) => _configuration = configuration;

    internal static bool Requested(IConfiguration configuration) =>
        configuration.GetValue<bool?>("CameraAgent:InstallerNightlyDefaults") ??
        // Existing installer deployments already carry this generated location source.
        string.Equals(configuration["CameraAgent:DeploymentLocation:Source"], "installer", StringComparison.Ordinal);

    IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => this;

    internal bool TryReadExplicitValue(IConfigurationSection section, string name, out string? value)
    {
        var key = ConfigurationPath.Combine(section.Path, name);
        foreach (var provider in _configuration.Providers.Reverse())
            if (!ReferenceEquals(provider, this) && provider.TryGet(key, out value))
                return true;
        value = null;
        return false;
    }

    internal void Publish(Dictionary<string, string?> values) => Data = values;
}
