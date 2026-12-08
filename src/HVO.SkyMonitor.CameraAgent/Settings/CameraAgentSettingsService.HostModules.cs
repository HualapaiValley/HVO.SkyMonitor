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
            var (desired, problem) = ReadDesiredHostSetting(field);
            return new CameraAgentSettingState(field.Key, value, source.Source != CameraAgentSettingSource.Default,
                source.Source, null, fieldReason is null, fieldReason,
                desired is { } configured && !JsonElement.DeepEquals(value, configured) ? configured : null, problem, null);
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

    private (JsonElement? Value, string? Problem) ReadDesiredHostSetting(CameraAgentSettingDefinition field)
    {
        var key = field.ConfigurationKey!;
        if (field.Type == CameraAgentSettingType.StringList)
        {
            try
            {
                var products = SpaceWeatherOptions.ReadConfiguredProducts(sources.Configuration, sources.IsSettingsFileProvider);
                return (JsonSerializer.SerializeToElement(products, HostSettingJson), null);
            }
            catch (InvalidOperationException)
            {
                return (null, "The configured value must be a list of approved SWPC products.");
            }
        }

        if (sources.Configuration[key] is not { } text)
            return (CameraAgentSettingDefinition.ToJson(field.Default), null);

        JsonElement? desired = field.Type switch
        {
            CameraAgentSettingType.Integer when int.TryParse(text, CultureInfo.InvariantCulture, out var integer)
                => JsonSerializer.SerializeToElement(integer),
            CameraAgentSettingType.Number when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                => JsonSerializer.SerializeToElement(number),
            CameraAgentSettingType.Enum when field.Default is "true" or "false"
                => bool.TryParse(text, out var enabled) ? JsonSerializer.SerializeToElement(Text(enabled)) : null,
            CameraAgentSettingType.Enum when Enum.TryParse<TransientOperatingMode>(text, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
                => JsonSerializer.SerializeToElement(mode, HostSettingJson),
            _ => null
        };
        return (desired, desired is null ? $"The configured value for {field.Title} is invalid." : null);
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
