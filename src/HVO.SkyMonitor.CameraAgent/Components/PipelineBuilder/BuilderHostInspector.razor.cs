using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

public sealed partial class BuilderHostInspector : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, JsonElement> _changes = new(StringComparer.Ordinal);
    private IJSObjectReference? _module;
    private CameraAgentSettingsGroupState? _state;
    private string? _error;
    private string? _notice;
    private bool _busy;
    private bool _disposed;
    private bool _reloadRequired;

    [Parameter, EditorRequired] public string Alias { get; set; } = "";
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;

    private CameraAgentSettingsGroup? Settings => BuilderModuleCatalog.Find(Alias) is { Scheduled: false } module
        ? CameraAgentSettingsCatalogue.FindGroup(module.SettingsGroup) : null;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || Settings is null)
            return;
        await ReloadAsync();
        if (!_disposed) StateHasChanged();
    }

    private async Task ReloadAsync()
    {
        if (_disposed || _busy || Settings is not { } settings)
            return;

        _busy = true;
        _error = null;
        _notice = null;
        try
        {
            if (_module is null)
            {
                var module = await JavaScript.InvokeAsync<IJSObjectReference>("import", _lifetime.Token,
                    "./Components/Operations/SceneSettingsEditor.razor.js");
                if (_disposed)
                {
                    await DisposeModuleAsync(module);
                    return;
                }
                _module = module;
            }

            var loaded = await _module.InvokeAsync<CameraAgentSettingsGroupState>("loadGroup", _lifetime.Token, settings.Name);
            if (_disposed)
                return;

            if (loaded is null)
            {
                _error = "CameraAgent did not return the instance settings.";
                _reloadRequired = true;
                return;
            }
            _state = loaded;
            _changes.Clear();
            _reloadRequired = false;
        }
        catch (Exception exception) when (IsInteropTermination(exception))
        {
        }
        catch (JSException)
        {
            if (_disposed) return;
            _error = "Instance settings could not be loaded.";
            _reloadRequired = true;
        }
        finally
        {
            _busy = false;
        }
    }

    private JsonElement? Saved(string key)
        => _state?.Settings.Single(field => field.Key == key) is { } state ? state.PendingValue ?? state.Value : null;

    private JsonElement? Draft(string key)
        => _changes.TryGetValue(key, out var draft) ? draft : Saved(key);

    private static string Display(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.Array => string.Join(", ", value.Value.EnumerateArray().Select(static choice => choice.GetString())),
        JsonValueKind.String => value.Value.GetString()!,
        JsonValueKind.Number => value.Value.GetRawText(),
        _ => "—"
    };

    private void Edit(CameraAgentSettingDefinition field, object? input)
    {
        var text = input?.ToString() ?? "";
        var value = field.Type is CameraAgentSettingType.Integer or CameraAgentSettingType.Number &&
                    decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? JsonSerializer.SerializeToElement(number)
            : JsonSerializer.SerializeToElement(text);
        Change(field.Key, value);
    }

    private bool ListContains(string key, string choice)
        => Draft(key) is { ValueKind: JsonValueKind.Array } list &&
           list.EnumerateArray().Any(item => item.GetString() == choice);

    private void ToggleList(string key, string choice, bool enabled)
    {
        var choices = Settings!.Settings.Single(field => field.Key == key).AllowedValues!;
        Change(key, JsonSerializer.SerializeToElement(choices.Select(static option => option.Value)
            .Where(option => option == choice ? enabled : ListContains(key, option)).ToArray()));
    }

    private void Change(string key, JsonElement value)
    {
        var field = _state?.Settings.Single(setting => setting.Key == key);
        if (field is { Problem: null } && (field.PendingValue ?? field.Value) is { } saved && JsonElement.DeepEquals(saved, value))
            _changes.Remove(key);
        else
            _changes[key] = value;
        _notice = null;
    }

    private async Task SaveAsync()
    {
        if (_disposed || _busy || _reloadRequired || _module is null || _state is not { CanWrite: true } state || _changes.Count == 0)
            return;

        _busy = true;
        _error = null;
        _notice = null;
        try
        {
            var request = new CameraAgentSettingsUpdateRequest(state.Version, new Dictionary<string, JsonElement>(_changes, StringComparer.Ordinal));
            var result = await _module.InvokeAsync<SettingsEditorSaveResult>("saveGroup", _lifetime.Token, state.Group, request);
            if (_disposed)
                return;
            if (result.Receipt is { } receipt)
            {
                _state = receipt.Group;
                _changes.Clear();
                _notice = receipt.Status == CameraAgentSettingsWriteStatus.Unchanged ? "Instance settings are already saved." : "Instance settings saved.";
            }
            else
            {
                _error = result.Message ?? "Instance settings could not be saved.";
                _reloadRequired = result.Reload;
            }
        }
        catch (Exception exception) when (IsInteropTermination(exception))
        {
        }
        catch (JSException)
        {
            if (_disposed) return;
            _error = "The save could not be confirmed. Reload settings to check the saved values.";
            _reloadRequired = true;
        }
        finally
        {
            _busy = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        using var lifetime = _lifetime;
        await lifetime.CancelAsync();
        if (_module is not null) await DisposeModuleAsync(_module);
    }

    private static async ValueTask DisposeModuleAsync(IJSObjectReference module)
    {
        try
        {
            await module.DisposeAsync();
        }
        catch (Exception exception) when (IsInteropTermination(exception))
        {
        }
    }

    private static bool IsInteropTermination(Exception exception)
        => exception is JSDisconnectedException or OperationCanceledException or ObjectDisposedException;
}
