using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Components.Layout;

public sealed partial class MainLayoutFooter : SiteTimeComponent, IAsyncDisposable
{
    private static readonly TimeSpan ClockInterval = TimeSpan.FromSeconds(1);

    private CancellationTokenSource? _clockCancellation;
    private Task? _clockTask;
    private int _disposed;
    private DateTimeOffset _clockInstantUtc;
    private string _localTimeDisplay = "Synchronizing…";
    private string _localTimeTooltip = "Resolving site time zone…";

    [Inject]
    public TimeProvider? InjectableTimeProvider { get; set; }

    [Inject]
    public ILogger<MainLayoutFooter>? Logger { get; set; }

    [Inject]
    internal IHostApplicationLifetime HostLifetime { get; set; } = default!;

    private TimeProvider TimeProvider => InjectableTimeProvider ?? TimeProvider.System;

    private string LocalTimeDisplay => _localTimeDisplay;

    private string LocalTimeTooltip => _localTimeTooltip;

    internal Task ClockCompletion => _clockTask ?? Task.CompletedTask;

    protected override void OnInitialized()
    {
        base.OnInitialized();

        UpdateLocalTime();
        _clockCancellation = CancellationTokenSource.CreateLinkedTokenSource(HostLifetime.ApplicationStopping);
        _clockTask = RunClockAsync(_clockCancellation.Token);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Unexpected clock failures are logged and retried at the next tick.")]
    private async Task RunClockAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ClockInterval, TimeProvider, cancellationToken).ConfigureAwait(false);
                await DispatchClockTickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Failed to update footer clock display.");
            }
        }
    }

    private async Task DispatchClockTickAsync(CancellationToken cancellationToken)
    {
        var dependencyDisposed = false;
        try
        {
            await InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    UpdateLocalTime();
                }
                catch (ObjectDisposedException)
                {
                    dependencyDisposed = true;
                    throw;
                }
                StateHasChanged();
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested && !dependencyDisposed)
        {
            // The renderer or dispatcher can close while a tick is being dispatched.
        }
    }

    private void UpdateLocalTime()
    {
        _clockInstantUtc = TimeProvider.GetUtcNow().ToUniversalTime();
        var siteTime = SiteTime;
        _localTimeDisplay = siteTime.Format(_clockInstantUtc, "HH:mm:ss");
        _localTimeTooltip = $"Observing site time zone: {siteTime.Label}";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _clockCancellation is null)
        {
            return;
        }

        try
        {
            await _clockCancellation.CancelAsync().ConfigureAwait(false);
            if (_clockTask is not null)
            {
                await _clockTask.ConfigureAwait(false);
            }
        }
        finally
        {
            _clockCancellation.Dispose();
        }
    }
}
