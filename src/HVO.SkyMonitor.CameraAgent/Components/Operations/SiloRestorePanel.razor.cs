using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SiloRestorePanel : ComponentBase, IAsyncDisposable
{
    private SiloOperatorUiService? _silo;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The owning operation disposes its source after completion. Component disposal requests cancellation.")]
    private CancellationTokenSource? _operation;
    private CameraAgentSiloRestoreRequest? _request;
    private CameraAgentSiloRestorePlan? _plan;
    private CameraAgentSiloRestoreResult? _result;
    private CameraAgentSiloRestoreProgress? _progress;
    private string? _message;
    private bool _restoring;
    private volatile bool _disposed;

    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Parameter] public Guid CaptureId { get; set; }
    [Parameter] public string? BaseId { get; set; }
    [Parameter] public string? RevisionId { get; set; }

    protected override void OnInitialized() => _silo = Services.GetService<SiloOperatorUiService>();

    private Task InspectCaptureAsync() => InspectAsync(new(new(CaptureId: CaptureId)));
    private Task InspectViewAsync() => InspectAsync(new(new(BaseId: BaseId, RevisionId: RevisionId)));
    private Task NextAsync(CameraAgentSiloRestoreCursor cursor) => _request is { } request
        ? InspectAsync(request with { Cursor = cursor }) : Task.CompletedTask;

    private Task InspectAsync(CameraAgentSiloRestoreRequest request) => RunAsync(async (silo, token) =>
    {
        _message = "Checking exact Silo versions.";
        _plan = null;
        _result = null;
        _progress = null;
        _request = request;
        var result = await silo.PlanRestoreAsync(request, token);
        _plan = result.Value;
        _message = result.Message ?? (_plan?.Publications.Count == 0 ? "No matching Silo publications." : null);
    });

    private Task RestoreAsync() => RunAsync(async (silo, token) =>
    {
        if (_plan is not { } plan || _request is not { } request) return;
        _message = "Verifying and restoring this page.";
        _progress = null;
        _result = null;
        var result = await silo.RestoreAsync(new(request with { Cursor = plan.Page }, plan.SelectionSha256, plan.AvailabilitySha256),
            ReportProgressAsync, token);
        _result = result.Value;
        _message = result.Message ?? result.Value?.State switch
        {
            "complete" when result.Value.Objects.Any(static item => item.State != "verified") =>
                "Required objects verified. Some optional objects are still unavailable.",
            "complete" => "Restore complete for this page.",
            "selection-changed" => "The selection changed. Inspect this selection again before restoring.",
            _ => "Restore is partial. Review each object and retry this page after availability changes."
        };
    }, restoring: true);

    private ValueTask ReportProgressAsync(CameraAgentSiloRestoreProgress progress)
    {
        if (_disposed) return ValueTask.CompletedTask;
        return new(InvokeAsync(() =>
        {
            if (_disposed || _operation?.IsCancellationRequested != false) return;
            _progress = progress;
            StateHasChanged();
        }));
    }

    private async Task RunAsync(Func<SiloOperatorUiService, CancellationToken, Task> action, bool restoring = false)
    {
        if (_operation is not null || _silo is not { } silo || _disposed) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _restoring = restoring;
        try
        {
            await action(silo, operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            _message = restoring ? "Restore cancelled. Verified cache entries can be reused when retrying this page." : "Inspection cancelled.";
        }
        finally
        {
            _operation = null;
            _restoring = false;
        }
    }

    private Task CancelAsync() => _operation?.CancelAsync() ?? Task.CompletedTask;

    internal static string Availability(CameraAgentSiloRestoreObject item) => item.State switch
    {
        "transfer-ready" or "verified" when item.Version?.Tier == "local" => "Local",
        "transfer-ready" or "verified" when item.Version is not null => "Archived",
        "retrieval-required" => "Archived · retrieval required",
        "temporarily-unavailable" => "Temporarily unavailable",
        "policy-expired" => "Expired by policy",
        "missing" => "Missing",
        _ => SiloStorageStatus.StateLabel(item.State)
    };

    private string ExactUrl(string baseId, string revisionId) =>
        QueryHelpers.AddQueryString($"/gallery/{CaptureId:D}", new Dictionary<string, string?>
        {
            ["base"] = baseId,
            ["revision"] = revisionId
        });

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await CancelAsync();
    }
}
