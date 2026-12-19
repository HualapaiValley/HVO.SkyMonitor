using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Pages;

public sealed partial class RunningPipelinePage : ComponentBase, IAsyncDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private CancellationToken _stopping;
    private bool _disposed;
    private CancellationTokenSource _lifetime = default!;
    private CenteredPipelineRunningSnapshot? _snapshot;
    private Task? _refreshLoop;
    private bool _loading;

    [Inject] internal CenteredPipelineUiService PipelineService { get; set; } = default!;
    [Inject] internal NavigationManager Navigation { get; set; } = default!;
    [Inject] internal TimeProvider TimeProvider { get; set; } = default!;
    [Inject] internal IHostApplicationLifetime HostLifetime { get; set; } = default!;

    protected override Task OnInitializedAsync()
    {
        // A disconnected circuit can outlive the host. A shutdown denial must not start
        // another access-denied navigation on every tick of the refresh loop.
        _stopping = HostLifetime.ApplicationStopping;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        return RefreshAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
            _refreshLoop = RefreshPeriodicallyAsync(_lifetime.Token);
    }

    private async Task RefreshPeriodicallyAsync(CancellationToken token)
    {
        // Re-read the durable pointer even when a product wake-up was missed.
        using var timer = new PeriodicTimer(RefreshInterval, TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await InvokeAsync(async () =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    await RefreshAsync();
                    // A denial still removes protected content from a mounted page during shutdown.
                    if (!_disposed)
                        StateHasChanged();
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshAsync()
    {
        if (_loading || _disposed || _stopping.IsCancellationRequested)
            return;

        _loading = true;
        var token = _lifetime.Token;
        try
        {
            var result = await PipelineService.ReadRunningAsync(token);
            if (_disposed)
                return;

            if (result.Kind == OperatorUiResultKind.Unauthorized)
            {
                _snapshot = null;
                // The host may have signaled before the linked token's callback has run.
                if (!_stopping.IsCancellationRequested)
                    Navigation.NavigateTo("/Account/AccessDenied");
            }
            else if (!_stopping.IsCancellationRequested)
            {
                _snapshot = result.Value;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            _loading = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_refreshLoop is not null)
            await _refreshLoop.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
