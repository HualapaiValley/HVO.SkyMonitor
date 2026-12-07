using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Components.Pages;

public sealed partial class SceneSettingsPage : ComponentBase, IAsyncDisposable
{
    private static readonly CameraAgentSettingsGroup Group = FindGroup(SceneContentGroup)!;
    private static readonly CameraAgentSettingDefinition[] DepthFields = Group.Settings.Skip(1).Take(7).ToArray();
    private static readonly IReadOnlyList<CameraAgentSettingChoice> ConstellationChoices = Find(ConstellationPresetKey)!.AllowedValues!;
    private readonly Dictionary<string, string> _depth = new(StringComparer.Ordinal);
    private IJSObjectReference? _module;
    private CameraAgentSettingsGroupState? _group;
    private SceneContentPreview? _preview;
    private string? _error;
    private string? _notice;
    private bool _saving;
    private bool _advancedOpen;
    private bool _customDepth;
    private bool _customConstellations;
    private bool _restrictPresentation;
    private string _constellations = string.Empty;
    private string _presentationIds = string.Empty;
    private int _previewVersion;

    [Inject] private IJSRuntime JavaScript { get; set; } = default!;

    private string DepthPreset => !_customDepth && _preview is { } preview ? preview.DepthPreset : "Custom";
    private string ConstellationPreset => _customConstellations
        ? "Custom" : SceneContentSettings.IdentifyConstellations(ActiveIds);
    private string[] ActiveIds => ParseIds(_constellations);
    private int PresentationCount => _restrictPresentation
        ? ActiveIds.Intersect(ParseIds(_presentationIds), StringComparer.OrdinalIgnoreCase).Count() : ActiveIds.Length;
    private string CatalogMatches => _preview is { VirtualSkyCatalogMatches: { } virtualCount, ProjectedSceneCatalogMatches: { } projectedCount }
        ? $"VirtualSky {virtualCount:N0} · ProjectedScene {projectedCount:N0}" : "Unavailable";

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            _module = await JavaScript.InvokeAsync<IJSObjectReference>("import", "./Components/Pages/SceneSettingsPage.razor.js");
            var state = await _module.InvokeAsync<CameraAgentSettingsGroupState>("load");
            if (state.SceneContent is null)
                _error = state.ReadOnlyReason ?? "Scene settings are unavailable.";
            else
            {
                Seed(state);
                await PreviewAsync();
            }
        }
        catch (JSException)
        {
            _error = "Scene settings could not be loaded. Reload this page to try again.";
        }
        StateHasChanged();
    }

    private void Seed(CameraAgentSettingsGroupState group)
    {
        _group = group;
        foreach (var setting in DepthFields)
        {
            var item = group.Settings.Single(state => state.Key == setting.Key);
            _depth[setting.Key] = Display(item.PendingValue ?? item.Value);
        }
        var active = group.Settings.Single(state => state.Key == ConstellationIdsKey);
        _constellations = string.Join(", ", (active.PendingValue ?? active.Value)?.Deserialize<string[]>() ?? []);
        var subset = group.SceneContent is { HasSavedProfile: true } metadata
            ? metadata.SavedPresentationConstellationIds : group.SceneContent?.PresentationConstellationIds;
        _restrictPresentation = subset is not null;
        _presentationIds = string.Join(", ", subset ?? []);
        _customDepth = false;
        _customConstellations = false;
        _advancedOpen = false;
        _preview = null;
    }

    private async Task SelectDepthAsync(ChangeEventArgs eventArgs)
    {
        var selection = eventArgs.Value?.ToString() ?? "Custom";
        _customDepth = !SceneContentSettings.DepthPresets.TryGetValue(selection, out var depth);
        if (_customDepth)
            _advancedOpen = true;
        else
        {
            _depth[SkyMapLimitKey] = Number(depth!.SkyMapMaximumObjects);
            _depth[VirtualSelectionKey] = depth.VirtualSkySelection.ToString();
            _depth[VirtualMagnitudeKey] = Number(depth.VirtualSkyMaximumMagnitude);
            _depth[VirtualCandidatesKey] = Number(depth.VirtualSkyMaximumCandidates);
            _depth[ProjectedMagnitudeKey] = Number(depth.ProjectedSceneMaximumMagnitude);
            _depth[ProjectedResultsKey] = Number(depth.ProjectedSceneMaximumResults);
            _depth[LabelMagnitudeKey] = Number(depth.MaximumLabelMagnitude);
        }
        await PreviewAsync();
    }

    private Task EditDepthAsync(string key, ChangeEventArgs eventArgs)
    {
        _depth[key] = eventArgs.Value?.ToString() ?? string.Empty;
        _customDepth = false;
        _advancedOpen = true;
        return PreviewAsync();
    }

    private Task SelectConstellationsAsync(ChangeEventArgs eventArgs)
    {
        _customConstellations = !SceneContentSettings.ConstellationPresets.TryGetValue(eventArgs.Value?.ToString() ?? "", out var ids);
        if (ids is not null) _constellations = string.Join(", ", ids);
        return PreviewAsync();
    }

    private Task EditConstellationsAsync(ChangeEventArgs eventArgs)
    {
        _constellations = eventArgs.Value?.ToString() ?? string.Empty;
        return PreviewAsync();
    }

    private Task RestrictPresentationAsync(ChangeEventArgs eventArgs)
    {
        _restrictPresentation = eventArgs.Value is true;
        return PreviewAsync();
    }

    private Task EditPresentationAsync(ChangeEventArgs eventArgs)
    {
        _presentationIds = eventArgs.Value?.ToString() ?? string.Empty;
        return PreviewAsync();
    }

    private bool TryDraft(out Dictionary<string, JsonElement> values)
    {
        values = new(StringComparer.Ordinal);
        foreach (var field in DepthFields)
        {
            var text = DraftValue(field.Key);
            JsonElement element;
            if (field.Type == CameraAgentSettingType.Enum)
                element = JsonSerializer.SerializeToElement(text);
            else if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                element = JsonSerializer.SerializeToElement(number);
            else
                return false;
            if (!field.TryParse(element, null, out _, out _)) return false;
            values[field.Key] = element;
        }
        var active = ActiveIds;
        var subset = ParseIds(_presentationIds);
        if (!SceneContentSettings.ValidIds(active) || _restrictPresentation && !SceneContentSettings.ValidIds(subset)) return false;
        values[ConstellationIdsKey] = JsonSerializer.SerializeToElement(active);
        values[PresentationIdsKey] = JsonSerializer.SerializeToElement(_restrictPresentation ? subset : null);
        return true;
    }

    private async Task PreviewAsync()
    {
        var version = ++_previewVersion;
        _preview = null;
        if (_module is null || !TryDraft(out var values)) return;
        try
        {
            var preview = await _module.InvokeAsync<SceneContentPreview>("preview", values);
            if (version == _previewVersion) _preview = preview;
        }
        catch (JSException)
        {
            // Draft values remain editable if catalog counts cannot be read.
        }
    }

    private async Task SaveAsync()
    {
        if (_module is null || _group is not { CanWrite: true } || _saving || !TryDraft(out var values)) return;
        _saving = true;
        _error = null;
        _notice = null;
        try
        {
            var result = await _module.InvokeAsync<SaveResult>("save", new CameraAgentSettingsUpdateRequest(_group.Version, values));
            if (result.Receipt is { } receipt)
            {
                Seed(receipt.Group);
                _notice = receipt.Status == CameraAgentSettingsWriteStatus.Unchanged ? "Scene settings are already saved." : "Scene settings saved.";
                await PreviewAsync();
            }
            else
            {
                _error = result.Message ?? "Scene settings could not be saved.";
                if (result.Reload)
                    _error += " Reload this page before saving again.";
            }
        }
        catch (JSException)
        {
            _error = "The save could not be confirmed. Reload this page to check the saved values.";
        }
        finally
        {
            _saving = false;
        }
    }

    private string DraftValue(string key) => _depth.GetValueOrDefault(key, string.Empty);
    private string RunningValue(string key) => Display(_group?.Settings.Single(item => item.Key == key).Value);
    private static string Display(JsonElement? item) => item?.ValueKind == JsonValueKind.String ? item.Value.GetString()! : item?.GetRawText() ?? "—";
    private static string Number(double value) => value.ToString("G", CultureInfo.InvariantCulture);
    private static string[] ParseIds(string text) => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static string FormatIds(IReadOnlyList<string> ids) => ids.Count == 0 ? "None" : string.Join(", ", ids);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_module is not null) await _module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }

    private sealed record SaveResult(CameraAgentSettingsWriteResponse? Receipt, string? Message, bool Reload);
}
