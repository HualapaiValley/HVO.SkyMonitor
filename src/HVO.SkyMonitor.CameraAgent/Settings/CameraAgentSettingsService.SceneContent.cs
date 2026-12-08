using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Settings;

internal sealed partial class CameraAgentSettingsService
{
    private const string SceneEditorReason = "Change this value in Pipeline → Scene settings (sceneContent).";

    private async Task<CameraAgentSettingsGroupState> ReadLegacySceneLimitAsync(
        CameraAgentSettingsGroup group, CancellationToken cancellationToken)
    {
        var skyMap = group.Name == SkyMapGroup;
        var state = await ReadFileIntegerAsync(group, group.Settings[0], skyMap
            ? sceneContent?.Configured?.Depth.SkyMapMaximumObjects ?? _legacySceneBound.Current
            : sceneContent?.Running?.Depth.VirtualSkyMaximumCandidates ?? _legacySceneBound.ConfiguredRendererCandidateCap,
            cancellationToken).ConfigureAwait(false);
        return state with
        {
            CanWrite = false,
            ReadOnlyReason = SceneEditorReason,
            Settings = [state.Settings[0] with { CanWrite = false, ReadOnlyReason = SceneEditorReason }]
        };
    }

    private async Task<CameraAgentSettingsGroupState> ReadSceneContentAsync(
        CameraAgentSettingsGroup group, CancellationToken cancellationToken)
    {
        var snapshot = settingsFile is null ? null : await settingsFile.ReadAsync(cancellationToken).ConfigureAwait(false);
        var source = sources.Find(SceneContentSettings.ConfigurationKey);
        var reason = snapshot is null ? NoSettingsFileReason
            : snapshot.Problem ?? (source.Overridden ? OverriddenReason(source.Source) : null);
        var configured = sceneContent?.Configured;
        var running = await ReadSceneRuntimeAsync(cancellationToken).ConfigureAwait(false);
        var effective = running.Profile;
        if (configured is not null)
            effective = effective with { Depth = effective.Depth with { SkyMapMaximumObjects = configured.Depth.SkyMapMaximumObjects } };
        var effectiveValues = SceneFields(effective);
        var pending = configured is null ? null : SceneFields(configured);
        var legacy = sceneContent?.Running is null;
        var invalid = configured is null && snapshot?.HasValue(SceneContentSettings.ConfigurationKey) == true;
        var isSet = sceneContent?.Running is not null;
        var states = group.Settings.Select(setting =>
        {
            var value = CameraAgentSettingDefinition.ToJson(effectiveValues[setting.Key]);
            var pendingValue = pending is not null && !SameSceneField(effectiveValues[setting.Key], pending[setting.Key])
                ? JsonSerializer.SerializeToElement(pending[setting.Key]) : (JsonElement?)null;
            var immediate = setting.Key == SkyMapLimitKey && configured is not null;
            return new CameraAgentSettingState(setting.Key, value, isSet || immediate,
                isSet || immediate ? source.Source : CameraAgentSettingSource.Installation,
                legacy && !immediate ? "Running legacy configuration" : null, reason is null, reason, pendingValue,
                invalid ? "The saved scene profile is invalid. Running values are shown." : null, null);
        }).ToArray();

        return new(group.Name, snapshot?.Version ?? UnavailableVersion, reason is null, reason, states,
            new(legacy, configured is not null, configured is not null && NeedsSceneRestart(running, configured), running.VirtualIds is not null,
                running.PipelineIds, running.VirtualIds, running.Profile.PresentationConstellationIds, configured?.PresentationConstellationIds,
                running.PipelineMagnitude, running.PipelineResults));
    }

    private async Task<LegacySceneContent> ReadSceneRuntimeAsync(CancellationToken cancellationToken)
    {
        var config = scheduleRuntime.Snapshot?.Configuration;
        if (config is null && configurationAccessor.IsConfigured)
            config = await configurationAccessor.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var virtualCamera = string.Equals(config?.ModuleType, VirtualSkyModule, StringComparison.OrdinalIgnoreCase);
        if (sceneContent?.Running is { } active)
            return new(active, active.ConstellationIds, virtualCamera ? active.ConstellationIds : null,
                active.Depth.ProjectedSceneMaximumMagnitude, active.Depth.ProjectedSceneMaximumResults);

        if (graphs is not null && config is not null)
        {
            var registry = await graphs.GetRegistryAsync(cancellationToken).ConfigureAwait(false);
            var revision = await graphs.ReadRevisionSourceAsync(registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
            if (revision is not null) config = config with { Pipeline = revision.Pipeline };
        }
        return SceneContentSettings.ReadLegacy(config, _legacySceneBound);
    }

    internal async Task<SceneContentPreview?> PreviewSceneContentAsync(
        IReadOnlyDictionary<string, JsonElement> sent, CancellationToken cancellationToken)
    {
        var group = FindGroup(SceneContentGroup)!;
        var state = await ReadGroupAsync(group, cancellationToken).ConfigureAwait(false);
        if (state.SceneContent is null) return null;
        var (values, problems) = Parse(group, state, sent);
        if (problems.Count != 0) return null;

        var running = await ReadSceneRuntimeAsync(cancellationToken).ConfigureAwait(false);
        var profile = ResolveSceneContent(sceneContent?.Configured ?? running.Profile, values);
        var depth = profile.Depth;
        var (virtualCount, projectedCount, standardCount) = celestialCatalog is null ? ((int?, int?, int?))(null, null, null)
            : (Count(depth.VirtualSkyMaximumMagnitude), Count(depth.ProjectedSceneMaximumMagnitude),
               Count(SceneContentSettings.DepthPresets["Standard"].VirtualSkyMaximumMagnitude));
        var cost = virtualCount is { } count && standardCount is { } standard
            ? count > standard || depth.VirtualSkySelection == SceneStellarSelection.Exhaustive || depth.ProjectedSceneMaximumResults > 300
                ? "Higher" : count < standard || depth.VirtualSkyMaximumCandidates < 2000 ? "Lower" : "Standard"
            : SceneContentSettings.IdentifyDepth(depth) switch
            {
                "Fast" => "Lower",
                "Deep" or "Exhaustive" => "Higher",
                "Standard" => "Standard",
                _ => "Varies with catalog and exposure"
            };
        return new(SceneContentSettings.IdentifyDepth(depth), SceneContentSettings.IdentifyConstellations(profile.ConstellationIds),
            depth.SkyMapMaximumObjects, depth.VirtualSkySelection.ToString(), depth.VirtualSkyMaximumMagnitude,
            depth.VirtualSkyMaximumCandidates, depth.ProjectedSceneMaximumMagnitude, depth.ProjectedSceneMaximumResults,
            depth.MaximumLabelMagnitude, virtualCount, projectedCount, cost, profile.ConstellationIds,
            profile.PresentationSubset() ?? profile.ConstellationIds, NeedsSceneRestart(running, profile));

        int Count(double magnitude) => celestialCatalog!.Query(new CatalogQuery(magnitude, 100_000)).Count;
    }

    private async Task<CameraAgentSettingsWriteResult> WriteSceneContentAsync(
        CameraAgentSettingsGroup group, CameraAgentSettingsGroupState current, Dictionary<string, object?> values,
        string actor, CancellationToken cancellationToken)
    {
        var running = await ReadSceneRuntimeAsync(cancellationToken).ConfigureAwait(false);
        var profile = ResolveSceneContent(sceneContent?.Configured ?? running.Profile, values);
        if (SceneContentSettings.Parse(SceneContentSettings.Serialize(profile)) is null)
            return new(CameraAgentSettingsWriteOutcome.Invalid, current, "Correct the legacy values before saving the scene profile.");
        var result = await settingsFile!.WriteAsync(current.Version,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                [SceneContentSettings.ConfigurationKey] = JsonValue.Create(SceneContentSettings.Serialize(profile))
            }, actor, cancellationToken).ConfigureAwait(false);
        var after = await ReadGroupAsync(group, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            OperatorSettingsWriteStatus.Applied => new(
                after.SceneContent?.RestartRequired == true ? CameraAgentSettingsWriteOutcome.PendingRestart : CameraAgentSettingsWriteOutcome.Applied,
                after, Recorded: ["sceneContent.profile"]),
            OperatorSettingsWriteStatus.Unchanged => new(CameraAgentSettingsWriteOutcome.Unchanged, after),
            OperatorSettingsWriteStatus.Conflict => Conflict(after),
            _ => new(CameraAgentSettingsWriteOutcome.ReadOnly, after, after.ReadOnlyReason ?? result.Snapshot.Problem)
        };
    }

    private static SceneContentProfile ResolveSceneContent(SceneContentProfile baseline, Dictionary<string, object?> values)
    {
        var depth = values.GetValueOrDefault(DepthPresetKey) is string name && SceneContentSettings.DepthPresets.TryGetValue(name, out var preset)
            ? preset : baseline.Depth;
        depth = new(
            (int?)values.GetValueOrDefault(SkyMapLimitKey) ?? depth.SkyMapMaximumObjects,
            values.GetValueOrDefault(VirtualSelectionKey) is string selection ? Enum.Parse<SceneStellarSelection>(selection) : depth.VirtualSkySelection,
            (double?)values.GetValueOrDefault(VirtualMagnitudeKey) ?? depth.VirtualSkyMaximumMagnitude,
            (int?)values.GetValueOrDefault(VirtualCandidatesKey) ?? depth.VirtualSkyMaximumCandidates,
            (double?)values.GetValueOrDefault(ProjectedMagnitudeKey) ?? depth.ProjectedSceneMaximumMagnitude,
            (int?)values.GetValueOrDefault(ProjectedResultsKey) ?? depth.ProjectedSceneMaximumResults,
            (double?)values.GetValueOrDefault(LabelMagnitudeKey) ?? depth.MaximumLabelMagnitude);
        var ids = values.GetValueOrDefault(ConstellationIdsKey) is string[] explicitIds
            ? SceneContentSettings.NormalizeIds(explicitIds)
            : values.GetValueOrDefault(ConstellationPresetKey) is string constellation &&
                SceneContentSettings.ConstellationPresets.TryGetValue(constellation, out var set) ? set : baseline.ConstellationIds;
        var subset = values.TryGetValue(PresentationIdsKey, out var requestedSubset)
            ? requestedSubset is string[] subsetIds ? SceneContentSettings.NormalizeIds(subsetIds) : null
            : baseline.PresentationConstellationIds;
        return new(depth, ids, subset);
    }

    private static Dictionary<string, object?> SceneFields(SceneContentProfile profile) => new(StringComparer.Ordinal)
    {
        [DepthPresetKey] = SceneContentSettings.IdentifyDepth(profile.Depth),
        [SkyMapLimitKey] = profile.Depth.SkyMapMaximumObjects,
        [VirtualSelectionKey] = profile.Depth.VirtualSkySelection.ToString(),
        [VirtualMagnitudeKey] = profile.Depth.VirtualSkyMaximumMagnitude,
        [VirtualCandidatesKey] = profile.Depth.VirtualSkyMaximumCandidates,
        [ProjectedMagnitudeKey] = profile.Depth.ProjectedSceneMaximumMagnitude,
        [ProjectedResultsKey] = profile.Depth.ProjectedSceneMaximumResults,
        [LabelMagnitudeKey] = profile.Depth.MaximumLabelMagnitude,
        [ConstellationPresetKey] = SceneContentSettings.IdentifyConstellations(profile.ConstellationIds),
        [ConstellationIdsKey] = profile.ConstellationIds,
        [PresentationIdsKey] = profile.PresentationConstellationIds
    };

    private static bool SameSceneField(object? left, object? right) => left is IReadOnlyList<string> a && right is IReadOnlyList<string> b
        ? a.SequenceEqual(b, StringComparer.Ordinal) : Equals(left, right);

    private static bool NeedsSceneRestart(LegacySceneContent running, SceneContentProfile desired)
    {
        var depth = running.Profile.Depth;
        var next = desired.Depth;
        return !running.PipelineIds.SequenceEqual(desired.ConstellationIds, StringComparer.Ordinal) ||
            running.VirtualIds is { } virtualIds && !virtualIds.SequenceEqual(desired.ConstellationIds, StringComparer.Ordinal) ||
            depth.VirtualSkySelection != next.VirtualSkySelection ||
            depth.VirtualSkyMaximumCandidates != next.VirtualSkyMaximumCandidates ||
            depth.VirtualSkyMaximumMagnitude != next.VirtualSkyMaximumMagnitude ||
            depth.ProjectedSceneMaximumMagnitude != next.ProjectedSceneMaximumMagnitude ||
            depth.ProjectedSceneMaximumResults != next.ProjectedSceneMaximumResults ||
            depth.MaximumLabelMagnitude != next.MaximumLabelMagnitude ||
            !SameSceneField(running.Profile.PresentationConstellationIds, desired.PresentationConstellationIds);
    }

}
