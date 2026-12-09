using System.Threading.Channels;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

internal sealed class ManualTimerTimeProvider(TimeSpan testWatchdog) : TimeProvider
{
    private readonly Channel<ScheduledTimer> _timers = Channel.CreateUnbounded<ScheduledTimer>();
    private long _elapsedTicks;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _elapsedTicks));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
        var timer = new ScheduledTimer(GetUtcNow() + dueTime, callback, state);
        _timers.Writer.TryWrite(timer);
        return timer;
    }

    public Task<ScheduledTimer> NextTimerAsync() => _timers.Reader.ReadAsync().AsTask().WaitAsync(testWatchdog);

    public void Advance(ScheduledTimer timer, TimeSpan elapsed)
    {
        var now = DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Add(ref _elapsedTicks, elapsed.Ticks));
        if (now >= timer.Due)
        {
            timer.Fire();
        }
    }

    public sealed class ScheduledTimer(DateTimeOffset due, TimerCallback callback, object? state) : ITimer
    {
        private int _finished;

        public DateTimeOffset Due { get; } = due;

        public void Fire()
        {
            if (Interlocked.Exchange(ref _finished, 1) == 0)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => Interlocked.Exchange(ref _finished, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
