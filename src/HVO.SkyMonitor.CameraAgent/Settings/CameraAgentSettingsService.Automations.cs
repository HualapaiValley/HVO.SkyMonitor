using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;

namespace HVO.SkyMonitor.CameraAgent.Settings;

internal sealed record AutomationPresetImpact(string DefinitionId, string Name, string Product, bool Enabled, string Href);

internal sealed record AutomationSettingsPreview(
    CameraAgentSettingsGroupState Group, IReadOnlyList<AutomationPresetImpact> AffectedDefinitions, string? Problem,
    NightlyProductSourceChoice? StillSource = null);

internal sealed partial class CameraAgentSettingsService
{
    private const string TransientSection = "CameraAgent:TransientDetection";
    private const string VideoRigPin = CameraAgentSettingsCatalogue.VideoSection + ":RigProfileSha256";
    private const string StillRecipePin = CameraAgentSettingsCatalogue.NightlySection + ":SourceRecipeIdentitySha256";
    private const string StillRigPin = CameraAgentSettingsCatalogue.NightlySection + ":RigProfileSha256";
    private const string StillVariantPin = CameraAgentSettingsCatalogue.NightlySection + ":SourceOutputVariant";
    private const string StillRevisionPin = CameraAgentSettingsCatalogue.NightlySection + ":SourceGraphRevisionId";
    private static readonly string[] StillProvenanceKeys = [StillRecipePin, StillRigPin, StillVariantPin, StillRevisionPin];

    internal async Task<AutomationSettingsPreview?> PreviewAutomationSettingsAsync(
        string name, CameraAgentSettingsUpdateRequest request, CancellationToken cancellationToken)
    {
        if (!CameraAgentSettingsCatalogue.IsAutomationGroup(name) ||
            CameraAgentSettingsCatalogue.FindGroup(name) is not { } group)
            return null;

        // Let the caller report store failures as unavailable instead of interpreting the fallback version as a conflict.
        var current = await ReadAutomationSettingsAsync(group, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.ExpectedVersion, current.Version, StringComparison.Ordinal))
            return new(current, [], "Settings or the active source changed. Reload and review the change.");
        if (request.Values is not { Count: > 0 })
            return new(current, [], "Choose at least one setting to change.");

        var (values, problems) = Parse(group, current, request.Values);
        if (problems.Count > 0)
            return new(current, [], string.Join(" ", problems.Values));
        var readOnly = current.Settings.FirstOrDefault(setting => values.ContainsKey(setting.Key) && !setting.CanWrite);
        if (readOnly is not null)
            return new(current, [], readOnly.ReadOnlyReason ?? "This setting is read-only.");

        var plan = await PlanAutomationSettingsAsync(group, values, current.Version, cancellationToken).ConfigureAwait(false);
        var problem = plan.Problem ?? FindShadowedAutomationWrite(plan.Values.Keys);
        if (problem is null && plan.RequiresMeteorDrain)
        {
            problem = captureAdmission is null
                ? "The meteor-lane drain could not be verified."
                : await captureAdmission.ReadMeteorDrainBlockAsync(cancellationToken).ConfigureAwait(false);
        }
        return new(current, plan.Impact, problem, plan.StillSource);
    }

    private async Task<CameraAgentSettingsGroupState> ReadAutomationSettingsAsync(
        CameraAgentSettingsGroup group, CancellationToken cancellationToken)
    {
        var snapshot = settingsFile is null ? null : await settingsFile.ReadAsync(cancellationToken).ConfigureAwait(false);
        var state = hostOptions?.Value ?? new CameraAgentHostOptions();
        var version = snapshot?.Version ?? UnavailableVersion;
        IReadOnlyList<CameraAgentSettingChoice>? choices = null;
        if (group.Name == CameraAgentSettingsCatalogue.NightlyProductsGroup)
        {
            var catalogue = await ReadStillSourcesAsync(cancellationToken).ConfigureAwait(false);
            version = SourceVersion(version, catalogue);
            choices = catalogue.Sources.Select(static source => new CameraAgentSettingChoice(source.NodeId, source.NodeId, source.OutputVariant)).ToArray();
        }
        var active = group.Name switch
        {
            CameraAgentSettingsCatalogue.TimeLapsesGroup => JsonSerializer.SerializeToNode(state.TimeLapses),
            CameraAgentSettingsCatalogue.NightlyProductsGroup => JsonSerializer.SerializeToNode(state.NightlyProducts),
            _ => JsonSerializer.SerializeToNode(new { Mode = state.TransientDetection.Mode.ToString() })
        };
        var reason = snapshot is null ? NoSettingsFileReason : snapshot.Problem;
        return new(group.Name, version, reason is null, reason, group.Settings.Select(setting =>
        {
            var configurationKey = setting.ConfigurationKey!;
            var source = sources.Find(configurationKey);
            var fieldReason = reason ?? (source.Overridden ? OverriddenReason(source.Source) : null);
            if (fieldReason is null && setting.Key == CameraAgentSettingsCatalogue.StillSourceKey)
                fieldReason = FindShadowedAutomationWrite(StillProvenanceKeys);
            var node = active;
            foreach (var part in configurationKey.Split(':').Skip(2))
                node = node?[part];
            var effective = node?.GetValueKind() switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number when setting.Type == CameraAgentSettingType.Enum => node.ToJsonString(),
                JsonValueKind.Number => (object)node.GetValue<int>(),
                JsonValueKind.String => node.GetValue<string>(),
                _ => null
            };
            var configured = sources.Configuration[configurationKey];
            var desired = configured is null ? setting.Default : setting.Type == CameraAgentSettingType.Integer &&
                int.TryParse(configured, CultureInfo.InvariantCulture, out var integer) ? (object)integer : configured;
            var accepted = setting.AllowedValues?.FirstOrDefault(choice =>
                string.Equals(choice.Value, desired as string, StringComparison.OrdinalIgnoreCase));
            if (accepted is not null)
                desired = accepted.Value;
            JsonElement? pending = Equals(effective, desired) ? null
                : CameraAgentSettingDefinition.ToJson(desired) ?? JsonSerializer.SerializeToElement<object?>(null);
            return new CameraAgentSettingState(setting.Key, CameraAgentSettingDefinition.ToJson(effective),
                source.Source != CameraAgentSettingSource.Default, source.Source, null, fieldReason is null, fieldReason,
                pending, null, setting.Key == CameraAgentSettingsCatalogue.StillSourceKey ? choices : null);
        }).ToArray());
    }

    private async Task<CameraAgentSettingsWriteResult> WriteAutomationSettingsAsync(
        CameraAgentSettingsGroup group, Dictionary<string, object?> values, CameraAgentSettingsGroupState current,
        string actor, CancellationToken cancellationToken)
    {
        var plan = await PlanAutomationSettingsAsync(group, values, current.Version, cancellationToken).ConfigureAwait(false);
        if (plan.Conflict)
            return Conflict(await ReadGroupAsync(group, cancellationToken).ConfigureAwait(false));
        if (plan.Problem is not null)
            return new(CameraAgentSettingsWriteOutcome.Invalid, current, plan.Problem);

        return plan.RequiresMeteorDrain && captureAdmission is not null
            ? await captureAdmission.DuringMeteorDrainAsync(ApplyAsync, cancellationToken).ConfigureAwait(false)
            : await ApplyAsync(plan.RequiresMeteorDrain ? "The meteor-lane drain could not be verified." : null, cancellationToken).ConfigureAwait(false);

        async Task<CameraAgentSettingsWriteResult> ApplyAsync(string? blocked, CancellationToken token)
        {
            if (blocked is not null)
                return new(CameraAgentSettingsWriteOutcome.Conflict, current, blocked);
            if (FindShadowedAutomationWrite(plan.Values.Keys) is { } readOnly)
                return new(CameraAgentSettingsWriteOutcome.ReadOnly, current, readOnly);

            var result = await settingsFile!.WriteAsync(current.Version.Split('/')[0], plan.Values, actor, token)
                .ConfigureAwait(false);
            var after = await ReadGroupAsync(group, token).ConfigureAwait(false);
            return result.Status switch
            {
                OperatorSettingsWriteStatus.Applied => new(CameraAgentSettingsWriteOutcome.PendingRestart, after, plan.Message),
                OperatorSettingsWriteStatus.Unchanged => new(CameraAgentSettingsWriteOutcome.Unchanged, after),
                OperatorSettingsWriteStatus.Conflict => Conflict(after),
                _ => new(CameraAgentSettingsWriteOutcome.ReadOnly, after, after.ReadOnlyReason ?? result.Snapshot.Problem)
            };
        }
    }

    private string? FindShadowedAutomationWrite(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            var source = sources.Find(key);
            if (source.Overridden)
                return $"{key} is read-only. {OverriddenReason(source.Source)}";
        }
        return null;
    }

    private async Task<AutomationSettingsPlan> PlanAutomationSettingsAsync(CameraAgentSettingsGroup group,
        Dictionary<string, object?> values, string version, CancellationToken cancellationToken)
    {
        var writes = group.Settings.Where(setting => values.ContainsKey(setting.Key)).ToDictionary(
            setting => setting.ConfigurationKey!, setting => ToNode(values[setting.Key]), StringComparer.OrdinalIgnoreCase);
        var running = hostOptions?.Value ?? new();
        switch (group.Name)
        {
            case CameraAgentSettingsCatalogue.TransientDetectionGroup:
                var detector = Bind<TransientDetectionOptions>(TransientSection);
                var requiresDrain = running.TransientDetection.Mode == TransientOperatingMode.Edge &&
                    detector.Mode == TransientOperatingMode.Off;
                return new(writes, [], ValidationProblem(detector), RequiresMeteorDrain: requiresDrain);

            case CameraAgentSettingsCatalogue.TimeLapsesGroup:
                const string videoSection = CameraAgentSettingsCatalogue.VideoSection;
                if (Bind<TimeLapseOptions>(videoSection).Enabled && configurationAccessor.IsConfigured)
                {
                    var profile = await configurationAccessor.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
                    writes[VideoRigPin] = JsonValue.Create(RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig));
                }
                var video = Bind<TimeLapseOptions>(videoSection);
                var videoProblem = video.Enabled && !configurationAccessor.IsConfigured
                    ? "A configured rig is required to enable time-lapse generation." : ValidationProblem(video);
                return new(writes, videoProblem is null ? await ReadImpactAsync(video, null, cancellationToken).ConfigureAwait(false) : [], videoProblem);

            default:
                const string stillSection = CameraAgentSettingsCatalogue.NightlySection;
                var catalogue = await ReadStillSourcesAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(version, SourceVersion(version.Split('/')[0], catalogue), StringComparison.Ordinal))
                    return new(writes, [], "The active graph or rig changed. Select the source again.", Conflict: true);
                var still = Bind<NightlyProductOptions>(stillSection);
                var source = catalogue.Sources.SingleOrDefault(item => item.NodeId == still.SourceNodeId);
                var selected = values.ContainsKey(CameraAgentSettingsCatalogue.StillSourceKey);
                if (source is null && (still.Enabled || (selected && still.SourceNodeId is not null)))
                    return new(writes, [], "Select a published fixed-transfer preview from the active graph.");
                if (source is not null && (selected || (still.Enabled && still.SourceRecipeIdentitySha256 is null)))
                {
                    writes[StillRecipePin] = JsonValue.Create(source.RecipeIdentitySha256);
                    writes[StillRigPin] = JsonValue.Create(source.RigProfileSha256);
                    writes[StillVariantPin] = JsonValue.Create(source.OutputVariant);
                    writes[StillRevisionPin] = JsonValue.Create(source.GraphRevisionId);
                    still = Bind<NightlyProductOptions>(stillSection);
                }
                if (selected && still.SourceNodeId is null)
                {
                    foreach (var key in StillProvenanceKeys)
                        writes[key] = null;
                    still = Bind<NightlyProductOptions>(stillSection);
                }
                if (still.Enabled && source is not null &&
                    (!string.Equals(still.SourceRecipeIdentitySha256, source.RecipeIdentitySha256, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(still.RigProfileSha256, source.RigProfileSha256, StringComparison.OrdinalIgnoreCase) ||
                     (still.SourceOutputVariant is not null && still.SourceOutputVariant != source.OutputVariant)))
                    return new(writes, [], "The saved source pin differs from the active graph or rig. Select the source again to bind the new provenance.");
                var stillProblem = ValidationProblem(still);
                return new(writes, stillProblem is null ? await ReadImpactAsync(null, still, cancellationToken).ConfigureAwait(false) : [],
                    stillProblem, StillSource: source);
        }

        T Bind<T>(string section) where T : new()
        {
            using var overlay = new ConfigurationManager();
            var baseline = sources.Configuration.GetSection(section).AsEnumerable(makePathsRelative: true);
            overlay.AddInMemoryCollection(baseline);
            var prefix = section + ":";
            foreach (var (key, value) in writes)
                overlay[key[prefix.Length..]] = value?.ToString();
            return overlay.Get<T>() ?? new();
        }

        static JsonNode? ToNode(object? value) => value switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            _ => JsonSerializer.SerializeToNode(value)
        };
    }

    private async Task<IReadOnlyList<AutomationPresetImpact>> ReadImpactAsync(
        TimeLapseOptions? video, NightlyProductOptions? still, CancellationToken cancellationToken)
    {
        if (automationStore is null)
            return [];

        var running = hostOptions?.Value ?? new();
        var state = await automationStore.GetStateAsync(cancellationToken).ConfigureAwait(false);
        var impact = new List<AutomationPresetImpact>();
        foreach (var entry in state.Definitions)
        {
            var definition = entry.Definition;
            string? product = null;
            if (video is not null && definition.TaskKind == LocalAutomationTaskKind.TimeLapseGeneration &&
                (running.TimeLapses.Enabled != video.Enabled || running.TimeLapses.Target != video.Target) &&
                definition.TaskTarget != (video.Enabled ? video.Target : null))
                product = "Time-lapse";
            if (still is not null && definition.TaskKind == LocalAutomationTaskKind.StillImageGeneration &&
                NightlyProductPreset.TryParseTarget(definition.TaskTarget, out var kind) &&
                (running.NightlyProducts.Enabled != still.Enabled ||
                    NightlyProductPreset.Target(kind, running.NightlyProducts) != NightlyProductPreset.Target(kind, still)) &&
                definition.TaskTarget != (still.Enabled ? NightlyProductPreset.Target(kind, still) : null))
                product = ProductName(kind);
            if (product is not null)
                impact.Add(new(definition.DefinitionId, definition.Name, product, definition.Enabled, DefinitionHref(definition.DefinitionId)));
        }
        return impact;
    }

    internal static string ProductName(NightlyProductKind kind) => kind switch
    {
        NightlyProductKind.Keogram => "Keogram",
        NightlyProductKind.StarTrail => "Star trail",
        _ => "Daily Summary"
    };

    internal static string DefinitionHref(string id) => "/operations/automations?definition=" + Uri.EscapeDataString(id);

    private async ValueTask<NightlyProductSourceCatalogueState> ReadStillSourcesAsync(CancellationToken cancellationToken)
        => nightlySources is null ? new(null, null, []) : await nightlySources.ReadAsync(cancellationToken).ConfigureAwait(false);

    private static string SourceVersion(string version, NightlyProductSourceCatalogueState state)
        => string.Concat(version, "/", state.GraphRevisionId, "/", state.RigProfileSha256);

    private static string? ValidationProblem(object options)
    {
        var results = new List<ValidationResult>();
        return Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true)
            ? null : string.Join(" ", results.Select(static result => result.ErrorMessage));
    }

    private sealed record AutomationSettingsPlan(Dictionary<string, JsonNode?> Values, IReadOnlyList<AutomationPresetImpact> Impact,
        string? Problem, bool Conflict = false, bool RequiresMeteorDrain = false, NightlyProductSourceChoice? StillSource = null)
    {
        public string? Message => Impact.Count == 0 ? null
            : "After restart, rebind affected definitions to the new preset. Frozen video jobs and retained occurrences keep their recorded provenance.";
    }
}
