using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SiloRetentionPanel : ComponentBase, IDisposable
{
    private static readonly JsonSerializerOptions PolicyJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly CancellationTokenSource _lifetime = new();
    private SiloOperatorUiService? _silo;
    private CameraAgentSiloRetentionSettings? _settings;
    private CameraAgentSiloRetentionPolicy? _previewedPolicy;
    private IReadOnlyList<CameraAgentSiloRetentionCandidate>? _candidates;
    private DateTimeOffset _asOfUtc;
    private string _policyJson = string.Empty;
    private string _pinId = string.Empty;
    private string _pinKind = "member";
    private string _artifactId = string.Empty;
    private string _revision = string.Empty;
    private string? _message;
    private bool _busy;
    private bool _underPressure;
    private bool _paged;

    [Inject] private IServiceProvider Services { get; set; } = default!;

    protected override Task OnInitializedAsync()
    {
        _silo = Services.GetService<SiloOperatorUiService>();
        return _silo is not null ? LoadAsync() : Task.CompletedTask;
    }

    private Task LoadAsync() => RunAsync(async (silo, token) =>
    {
        var result = await silo.ReadRetentionAsync(null, token);
        _message = result.Message;
        _settings = result.Value;
        _paged = false;
        if (_settings is { } settings)
            _policyJson = JsonSerializer.Serialize(settings.Policy, PolicyJson);
    });

    private Task ReadPinsAsync(string? after) => RunAsync(async (silo, token) =>
    {
        var result = await silo.ReadRetentionAsync(after, token);
        _message = result.Message;
        if (result.Value is { } settings)
        {
            _settings = settings;
            _paged = after is not null;
        }
    });

    private void EditPolicy(ChangeEventArgs args)
    {
        _policyJson = args.Value?.ToString() ?? string.Empty;
        ClearPreview();
    }

    private void ClearPreview()
    {
        _previewedPolicy = null;
        _candidates = null;
    }

    private Task PreviewAsync() => RunAsync(async (silo, token) =>
    {
        ClearPreview();
        CameraAgentSiloRetentionPolicy? policy;
        try
        {
            policy = JsonSerializer.Deserialize<CameraAgentSiloRetentionPolicy>(_policyJson, PolicyJson);
        }
        catch (JsonException)
        {
            policy = null;
        }
        if (policy is null)
        {
            _message = "Enter a valid Silo policy document.";
            return;
        }
        _asOfUtc = (Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var result = await silo.PreviewPolicyAsync(new(_asOfUtc, _underPressure, policy), token);
        _message = result.Message;
        if (result.IsSuccess)
        {
            _previewedPolicy = policy;
            _candidates = result.Value;
        }
    });

    private Task ApplyAsync() => RunAsync(async (silo, token) =>
    {
        if (_previewedPolicy is not { } policy) return;
        var result = await silo.SetPolicyAsync(policy, token);
        _message = result.Message;
        ClearPreview();
        if (result.IsSuccess && _settings is not null)
        {
            _settings = _settings with { Policy = policy };
            _message = "Silo expiry policy applied.";
        }
    });

    private Task AddPinAsync() => UpdatePinAsync(new(_pinId, _pinKind, _artifactId, _revision, true, "operator-pin"));

    private Task ReleasePinAsync(CameraAgentSiloPinStatus pin) =>
        UpdatePinAsync(new(pin.PinId, pin.Kind, pin.ArtifactId, pin.Revision, false, "operator-release"));

    private Task UpdatePinAsync(CameraAgentSiloPin pin) => RunAsync(async (silo, token) =>
    {
        var result = await silo.SetPinAsync(pin, token);
        _message = result.Message;
        if (result.IsSuccess)
        {
            ClearPreview();
            var updated = await silo.ReadRetentionAsync(null, token);
            _settings = updated.Value;
            _paged = false;
            _message = updated.Message ?? (pin.Active ? "Revision pinned." : "Pin released.");
        }
    });

    private async Task RunAsync(Func<SiloOperatorUiService, CancellationToken, Task> action)
    {
        if (_busy || _silo is not { } silo) return;
        _busy = true;
        var token = _lifetime.Token;
        try
        {
            await action(silo, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            _busy = false;
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
