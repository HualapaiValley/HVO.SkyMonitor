using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.Processing.SpaceWeather;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Settings;

internal sealed partial class CameraAgentSettingsService
{
    private static readonly JsonSerializerOptions HostSettingJson = new()
    {
        Converters = { new JsonStringEnumConverter<TransientOperatingMode>(), new JsonStringEnumConverter<SwpcProduct>() }
    };

    private async Task<CameraAgentSettingsGroupState> ReadHostSettingsAsync(CameraAgentSettingsGroup group, CancellationToken cancellationToken)
    {
        var snapshot = settingsFile is null ? null : await settingsFile.ReadAsync(cancellationToken).ConfigureAwait(false);
        var reason = snapshot is null ? NoSettingsFileReason : snapshot.Problem;
        var active = hostOptions?.Value ?? new();
        var section = JsonSerializer.SerializeToElement(RunningHostSettings(group.Name, active), HostSettingJson);

        var fields = group.Settings.Select(field =>
        {
            var key = field.ConfigurationKey!;
            var source = sources.Find(key, includeChildren: field.Type == CameraAgentSettingType.StringList);
            var fieldReason = reason ?? (source.Overridden ? OverriddenReason(source.Source) : null);
            var value = section.GetProperty(key[(key.LastIndexOf(':') + 1)..]);
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                value = JsonSerializer.SerializeToElement(Text(value.GetBoolean()));
            var desired = ReadDesiredHostSetting(field);
            return new CameraAgentSettingState(field.Key, value, source.Source != CameraAgentSettingSource.Default,
                source.Source, null, fieldReason is null, fieldReason, JsonElement.DeepEquals(value, desired) ? null : desired, null, null);
        }).ToArray();
        var canWrite = fields.Any(static field => field.CanWrite);
        return new(group.Name, snapshot?.Version ?? UnavailableVersion, canWrite,
            canWrite ? null : reason ?? fields[0].ReadOnlyReason, fields);
    }

    // Project only catalogue fields. The host options also carry provider options, paths and secrets.
    private static object RunningHostSettings(string group, CameraAgentHostOptions options) => group switch
    {
        EnvironmentalAcquisitionGroup => new
        {
            options.EnvironmentalAcquisition.Enabled,
            options.EnvironmentalAcquisition.MaximumConcurrency,
            options.EnvironmentalAcquisition.QueueCapacity,
            options.EnvironmentalAcquisition.SourceTimeoutMilliseconds
        },
        ArtifactReadGroup => new { options.ArtifactRead.MeasuredTransientTrailsEnabled },
        ProcessingGraphsGroup => new
        {
            options.ProcessingGraphs.ReplayMaximumConcurrency,
            options.ProcessingGraphs.ReplayDeadlineSeconds,
            options.ProcessingGraphs.LiveDeadlineSeconds
        },
        TransientDetectionGroup => new
        {
            options.TransientDetection.Mode,
            options.TransientDetection.Required,
            options.TransientDetection.CandidateTimeoutMinutes,
            options.TransientDetection.MaximumAttempts,
            options.TransientDetection.StarMaximumMagnitude,
            options.TransientDetection.StarMaximumResults,
            options.TransientDetection.StarSupportRadiusSourcePixels,
            options.TransientDetection.CausalSatelliteAssociationEnabled
        },
        OrbitalElementsGroup => new
        {
            options.OrbitalElements.Enabled,
            options.OrbitalElements.RequestTimeoutSeconds,
            options.OrbitalElements.MaximumRetainedSnapshots,
            options.OrbitalElements.MinimumRetentionHours,
            options.OrbitalElements.StaleAfterHours
        },
        SpaceWeatherGroup => new { options.SpaceWeather.Enabled, options.SpaceWeather.Products },
        _ => throw new InvalidOperationException("The settings group has no host options.")
    };

    private JsonElement ReadDesiredHostSetting(CameraAgentSettingDefinition field)
    {
        var key = field.ConfigurationKey!;
        if (field.Type == CameraAgentSettingType.StringList)
            return JsonSerializer.SerializeToElement(SpaceWeatherOptions.ReadConfiguredProducts(sources.Configuration, sources.IsSettingsFileProvider), HostSettingJson);

        if (sources.Configuration[key] is not { } text)
            return CameraAgentSettingDefinition.ToJson(field.Default)!.Value;

        return field.Type switch
        {
            CameraAgentSettingType.Integer => JsonSerializer.SerializeToElement(int.Parse(text, CultureInfo.InvariantCulture)),
            CameraAgentSettingType.Number => JsonSerializer.SerializeToElement(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
            CameraAgentSettingType.Enum when field.Default is "true" or "false" => JsonSerializer.SerializeToElement(Text(bool.Parse(text))),
            CameraAgentSettingType.Enum => JsonSerializer.SerializeToElement(Enum.Parse<TransientOperatingMode>(text, ignoreCase: true), HostSettingJson),
            _ => throw new InvalidOperationException("The host setting has no configuration conversion.")
        };
    }

    private async Task<CameraAgentSettingsWriteResult> WriteHostSettingsAsync(CameraAgentSettingsGroup group,
        Dictionary<string, object?> values, CameraAgentSettingsGroupState current, string actor, CancellationToken cancellationToken)
    {
        var writes = group.Settings.Where(field => values.ContainsKey(field.Key)).ToDictionary(
            field => field.ConfigurationKey!, field => SettingsFileValue(values[field.Key]), StringComparer.OrdinalIgnoreCase);
        var key = writes.Keys.First();
        var section = key[..key.LastIndexOf(':')];
        var problem = group.Name switch
        {
            EnvironmentalAcquisitionGroup => ValidationProblem(BindSettingsSection<EnvironmentalAcquisitionOptions>(section, writes)),
            ProcessingGraphsGroup => ValidationProblem(BindSettingsSection<ProcessingGraphExecutionOptions>(section, writes)),
            OrbitalElementsGroup => ValidationProblem(BindSettingsSection<OrbitalElementsOptions>(section, writes)),
            // ArtifactRead and SpaceWeather have no cross-field rules beyond the allowlisted field validation.
            _ => null
        };
        if (problem is not null)
            return new(CameraAgentSettingsWriteOutcome.Invalid, current, problem);

        var result = await settingsFile!.WriteAsync(current.Version, writes, actor, cancellationToken).ConfigureAwait(false);
        var after = await ReadGroupAsync(group, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            OperatorSettingsWriteStatus.Applied => new(after.Settings.Any(static field => field.PendingValue is not null)
                ? CameraAgentSettingsWriteOutcome.PendingRestart : CameraAgentSettingsWriteOutcome.Applied, after),
            OperatorSettingsWriteStatus.Unchanged => new(CameraAgentSettingsWriteOutcome.Unchanged, after),
            OperatorSettingsWriteStatus.Conflict => Conflict(after),
            _ => new(CameraAgentSettingsWriteOutcome.ReadOnly, after, after.ReadOnlyReason ?? result.Snapshot.Problem)
        };
    }

    private T BindSettingsSection<T>(string section, IReadOnlyDictionary<string, JsonNode?> writes) where T : new()
    {
        using var overlay = new ConfigurationManager();
        overlay.AddInMemoryCollection(sources.Configuration.GetSection(section).AsEnumerable(makePathsRelative: true));
        var prefixLength = section.Length + 1;
        foreach (var (key, value) in writes)
            overlay[key[prefixLength..]] = value?.ToString();
        return overlay.Get<T>() ?? new();
    }

    private static JsonNode? SettingsFileValue(object? value) => value switch
    {
        "true" => JsonValue.Create(true),
        "false" => JsonValue.Create(false),
        _ => JsonSerializer.SerializeToNode(value)
    };
}
