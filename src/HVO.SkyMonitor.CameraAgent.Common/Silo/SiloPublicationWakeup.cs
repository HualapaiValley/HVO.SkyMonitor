using System.Threading.Channels;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Coalesces notifications. The admission ledger and view change log remain the work queues.</summary>
internal sealed class SiloPublicationWakeup
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });

    internal void Signal() => _signal.Writer.TryWrite(true);

    internal async ValueTask WaitAsync(TimeSpan delay, TimeProvider clock, CancellationToken stoppingToken)
    {
        using var timeout = new CancellationTokenSource(delay, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
        try
        {
            await _signal.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
        }
    }
}
