using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.TimeSync;

/// <summary>Single owner of the configured serial descriptor. Configuration changes and disconnects start a new evidence epoch.</summary>
internal sealed partial class GpsReceiverMonitor(
    Func<GpsReceiverSettings?> settings,
    Func<GpsReceiverSettings, IGpsSerialDevice> open,
    TimeProvider time,
    ILogger<GpsReceiverMonitor> logger) : BackgroundService
{
    // This release supports receiver dates in a window narrower than a single 1024-week GPS rollover.
    // Outside that deployment era a subsequent release must supply a new window. Never infer it from host UTC.
    internal static GpsUtcWindow ReceiverEra { get; } = new(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2036, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(-1));
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);
    private volatile Session? _session;
    private long? _lastOpenLog, _lastFaultLog;
    private (GpsSignalState State, long At)? _lastFixLog;
    private ((GpsSignalState Signal, bool Qualified) State, long At)? _lastPpsLog;

    internal GpsTimeStatus? Status(GpsReceiverSettings configured)
    {
        if (!configured.Enabled) return null;
        var current = _session;
        return current?.Settings == configured ? current.Reader.GetStatus() : GpsTimeStatus.Empty(GpsSignalState.Unavailable);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var configured = settings();
            if (configured is { Enabled: true } && configured.Validate() is null)
            {
                var opened = false;
                try
                {
                    using var device = open(configured);
                    opened = true;
                    if (LogDue(ref _lastOpenLog))
                        LogOpened(logger, configured.Device, configured.BaudRate, configured.UsePps);
                    using var reader = new GpsTimeReader(time, ReceiverEra);
                    _session = new(configured, reader);
                    await PollAsync(device, reader, configured, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    if (LogDue(ref _lastFaultLog))
                        LogFault(logger, configured.Device, opened ? "poll" : "open", ex.GetType().Name);
                }
                finally
                {
                    _session = null;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task PollAsync(IGpsSerialDevice device, GpsTimeReader reader, GpsReceiverSettings configured, CancellationToken token)
    {
        var buffer = new byte[512];
        long? lastLow = null;
        var pollInterval = TimeSpan.FromMilliseconds(configured.UsePps ? 10 : 40);
        // Re-read configuration once per second, independent of serial traffic.
        var checkedAt = time.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            if (time.GetElapsedTime(checkedAt) >= TimeSpan.FromSeconds(1))
            {
                if (configured != settings()) return;
                checkedAt = time.GetTimestamp();
                ReportSignals(reader.GetStatus(), configured, checkedAt);
            }
            var before = time.GetTimestamp();
            var carrier = configured.UsePps ? device.CarrierDetect() : null;
            var after = time.GetTimestamp();
            var count = device.Read(buffer);
            if (carrier == false)
            {
                lastLow = before;
            }
            else if (carrier == true && lastLow.HasValue)
            {
                // If bytes are already queued when high is first seen, their order relative to the pulse is unknown.
                if (count == 0) reader.ObserveRisingEdge(lastLow.Value, after);
                else reader.LosePps();
                lastLow = null;
            }
            else if (configured.UsePps && !carrier.HasValue)
            {
                lastLow = null;
                reader.LosePps();
            }
            reader.ConsumeSerialBytes(buffer.AsSpan(0, count));
            await Task.Delay(pollInterval, time, token).ConfigureAwait(false);
        }
    }

    private void ReportSignals(GpsTimeStatus status, GpsReceiverSettings configured, long now)
    {
        if (StateChanged(status.State, now, ref _lastFixLog))
            LogFix(logger, configured.Device, status.State);
        if (configured.UsePps && StateChanged((status.PpsState, status.CanVerifyClock), now, ref _lastPpsLog))
            LogPps(logger, configured.Device, status.PpsState, status.CanVerifyClock);
    }

    private bool StateChanged<T>(T state, long now, ref (T State, long At)? previous)
    {
        if (previous is { } last &&
            (EqualityComparer<T>.Default.Equals(last.State, state) || time.GetElapsedTime(last.At, now) < LogInterval))
            return false;
        previous = (state, now);
        return true;
    }

    private bool LogDue(ref long? previous)
    {
        var now = time.GetTimestamp();
        if (previous is { } last && time.GetElapsedTime(last, now) < LogInterval) return false;
        previous = now;
        return true;
    }

    [LoggerMessage(7650, LogLevel.Information, "GPS receiver opened {Device} at {BaudRate} baud (PPS enabled: {UsePps}).")]
    private static partial void LogOpened(ILogger logger, string device, int baudRate, bool usePps);

    [LoggerMessage(7651, LogLevel.Information, "GPS fix state for {Device} is {FixState}.")]
    private static partial void LogFix(ILogger logger, string device, GpsSignalState fixState);

    [LoggerMessage(7652, LogLevel.Information, "GPS PPS signal for {Device} is {PpsState} (qualified edge: {Qualified}).")]
    private static partial void LogPps(ILogger logger, string device, GpsSignalState ppsState, bool qualified);

    [LoggerMessage(7653, LogLevel.Warning, "GPS receiver {Device} failed during {Operation} ({ExceptionType}). Retrying.")]
    private static partial void LogFault(ILogger logger, string device, string operation, string exceptionType);

    private sealed record Session(GpsReceiverSettings Settings, GpsTimeReader Reader);
}
