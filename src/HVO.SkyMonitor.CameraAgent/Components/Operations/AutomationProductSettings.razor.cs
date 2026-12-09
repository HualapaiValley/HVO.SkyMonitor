using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class AutomationProductSettings : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private List<PresetEditor> _groups = [];
    private CameraAgentAutomationProductsState? _products;
    private PresetReview? _review;
    private string? _message;
    private bool _error;
    private bool _busy;

    [Inject] internal IServiceProvider Services { get; set; } = default!;
    private bool CanMutate { get; set; }
    [Parameter] public int RefreshVersion { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        if (_groups.Count == 0 || _seenRefreshVersion != RefreshVersion)
        {
            _seenRefreshVersion = RefreshVersion;
            await LoadAsync();
        }
    }

    private int _seenRefreshVersion = -1;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Store and runtime failures must not escape the component lifecycle.")]
    private async Task LoadAsync()
    {
        if (_lifetime.IsCancellationRequested)
            return;

        var token = _lifetime.Token;
        var groups = new List<PresetEditor>();
        try
        {
            if (Services.GetService<CameraAgentSettingsService>() is not { } settings ||
                Services.GetService<CameraAgentAutomationProducts>() is not { } products)
                return;

            var principal = (await Services.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync()).User;
            CanMutate = (await Services.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(principal, resource: null, CameraAgentAuthorizationPolicyNames.OperationsMutateV1)).Succeeded &&
                !string.IsNullOrWhiteSpace(CameraAgentCredentialAccess.GetOwnerId(principal));
            foreach (var definition in CameraAgentSettingsCatalogue.Groups.Where(group =>
                CameraAgentSettingsCatalogue.IsAutomationGroup(group.Name)))
            {
                if (await settings.GetGroupAsync(definition.Name, token) is { } state)
                    groups.Add(new(definition, state));
            }
            _products = await products.ReadAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _products = null;
            ShowUnavailable("The active product source or meteor drain status could not be read.", exception);
        }
        _groups = groups;
    }

    private bool HasPending(PresetEditor editor) => editor.State.Settings.Any(field => field.PendingValue is not null &&
        (editor.Definition.Name != CameraAgentSettingsCatalogue.TransientDetectionGroup || field.Key == CameraAgentSettingsCatalogue.MeteorModeKey)) ||
        (editor.Definition.Name == CameraAgentSettingsCatalogue.NightlyProductsGroup && _products?.StillSourcePendingRestart == true);

    private string EditorStatus(PresetEditor editor) => HasPending(editor) ? "Pending restart"
        : editor.State.Settings[0].Value?.GetString() switch { "true" => "Enabled", "false" => "Disabled", { } mode => mode, _ => "Unavailable" };

    private string EditorStatusCss(PresetEditor editor) => HasPending(editor) ? "pending" : "success";

    private NightlyProductSourceChoice? SelectedSource(PresetEditor editor)
        => _products?.StillSources.Sources.SingleOrDefault(source =>
            source.NodeId == editor.Values.GetValueOrDefault(CameraAgentSettingsCatalogue.StillSourceKey));

    private static string Display(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.Null or null => "—",
        JsonValueKind.String when value.Value.GetString() == "true" => "Enabled",
        JsonValueKind.String when value.Value.GetString() == "false" => "Disabled",
        _ => value.Value.ToString()
    };

    private void Change(PresetEditor editor, string key, object? value)
    {
        editor.Values[key] = value as string;
        editor.Changed.Add(key);
        _review = null;
        _message = null;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Store and runtime failures must not escape the circuit event handler.")]
    private async Task ReviewAsync(PresetEditor editor)
    {
        if (_busy || !CanMutate || _lifetime.IsCancellationRequested)
            return;

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in editor.Fields.Where(field => editor.Changed.Contains(field.Key)))
        {
            var text = editor.Values.GetValueOrDefault(field.Key);
            if (field.Type == CameraAgentSettingType.Integer)
            {
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                {
                    _message = $"{field.Title} needs a whole number.";
                    _error = true;
                    return;
                }
                values[field.Key] = JsonSerializer.SerializeToElement(integer);
            }
            else
            {
                values[field.Key] = JsonSerializer.SerializeToElement(string.IsNullOrEmpty(text) ? null : text);
            }
        }
        var request = new CameraAgentSettingsUpdateRequest(editor.State.Version, values);
        var token = _lifetime.Token;
        _busy = true;
        _review = null;
        try
        {
            if (Services.GetService<CameraAgentSettingsService>() is not { } settings)
                return;

            var preview = await settings.PreviewAutomationSettingsAsync(editor.Definition.Name, request, token);
            _message = preview?.Problem;
            _error = _message is not null;
            _review = preview is { Problem: null } valid ? new(editor, request, valid) : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowUnavailable("The preset change could not be reviewed.", exception);
        }
        finally
        {
            _busy = false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Store and runtime failures must not escape the circuit event handler.")]
    private async Task SaveAsync()
    {
        if (_busy || !CanMutate || _review is not { } review || _lifetime.IsCancellationRequested)
            return;

        var token = _lifetime.Token;
        _busy = true;
        try
        {
            if (Services.GetService<CameraAgentSettingsService>() is not { } settings)
                return;

            var principal = (await Services.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync()).User;
            var authorization = await Services.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(principal, resource: null, CameraAgentAuthorizationPolicyNames.OperationsMutateV1);
            if (!authorization.Succeeded || string.IsNullOrWhiteSpace(CameraAgentCredentialAccess.GetOwnerId(principal)))
            {
                _message = "Operations change rights are required.";
                _error = true;
                return;
            }

            var outcome = await settings.WriteAsync(review.Editor.Definition.Name, review.Request,
                CameraAgentCredentialAccess.GetOwnerId(principal)!, null, token);
            _error = outcome.Outcome is not (CameraAgentSettingsWriteOutcome.PendingRestart or
                CameraAgentSettingsWriteOutcome.Applied or CameraAgentSettingsWriteOutcome.Unchanged);
            _message = outcome.Message ?? (outcome.Outcome switch
            {
                CameraAgentSettingsWriteOutcome.Applied => "Preset matches the running settings. No restart is required.",
                CameraAgentSettingsWriteOutcome.Unchanged => "The preset already has these values.",
                _ => "Preset saved for the next CameraAgent start."
            });
            _review = null;
            await LoadAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _review = null;
            ShowUnavailable("The preset change could not be saved.", exception);
        }
        finally
        {
            _busy = false;
        }
    }

    private void ShowUnavailable(string message, Exception exception)
    {
        Services.GetService<ILogger<AutomationProductSettings>>()?
            .LogWarning("Automation product settings failed ({FailureType}).", exception.GetType().Name);
        _message = message;
        _error = true;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class PresetEditor(CameraAgentSettingsGroup definition, CameraAgentSettingsGroupState state)
    {
        public CameraAgentSettingsGroup Definition { get; } = definition;
        public IReadOnlyList<CameraAgentSettingDefinition> Fields { get; } =
            definition.Name == CameraAgentSettingsCatalogue.TransientDetectionGroup
                ? [definition.Settings.Single(static setting => setting.Key == CameraAgentSettingsCatalogue.MeteorModeKey)]
                : definition.Settings;
        public CameraAgentSettingsGroupState State { get; } = state;
        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string?> Values { get; } = state.Settings.ToDictionary(static field => field.Key,
            static field => (field.PendingValue ?? field.Value)?.ToString(), StringComparer.Ordinal);
    }

    private sealed record PresetReview(PresetEditor Editor, CameraAgentSettingsUpdateRequest Request, AutomationSettingsPreview Preview);
}
