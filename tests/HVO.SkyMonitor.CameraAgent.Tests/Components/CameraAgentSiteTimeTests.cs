using Bunit;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components;
using HVO.SkyMonitor.CameraAgent.Components.Layout;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class CameraAgentSiteTimeTests
{
    [TestMethod]
    public void SiteDateAndNonWholeHourOffset_ConvertBothInputAndDisplay()
    {
        var clock = new CameraAgentSiteTime(ObservingDayCalendar.Create("Asia/Kolkata"));
        var instant = new DateTimeOffset(2026, 7, 23, 20, 0, 0, TimeSpan.Zero);
        Assert.AreEqual("2026-07-24T01:30", clock.Input(instant));
        Assert.AreEqual("24 Jul 2026 01:30:00 +05:30 (Asia/Kolkata)", clock.Format(instant));
        Assert.IsTrue(clock.TryInput("2026-07-24T01:30:00", out var utc, out var error));
        Assert.AreEqual(instant, utc);
        Assert.IsNull(error);
        Assert.AreEqual(TimeSpan.Zero, utc!.Value.Offset);
    }

    [TestMethod]
    [DataRow(1L, "2026-07-24T01:30")]
    [DataRow(1234567L, "2026-07-24T01:30:00.123")]
    public void Input_UsesBrowserRepresentablePrecision(long ticks, string expected)
    {
        var clock = new CameraAgentSiteTime(ObservingDayCalendar.Create("Asia/Kolkata"));
        Assert.AreEqual(expected, clock.Input(new DateTimeOffset(2026, 7, 23, 20, 0, 0, TimeSpan.Zero).AddTicks(ticks)));
    }

    [TestMethod]
    public void Fold_DisplaysBothOffsetsAndRejectsUnqualifiedLocalInput()
    {
        var clock = new CameraAgentSiteTime(ObservingDayCalendar.Create("America/New_York"));
        var early = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);
        var late = early.AddHours(1);
        Assert.AreEqual("1 Nov 2026 01:30:00 -04:00 (America/New_York)", clock.Format(early));
        Assert.AreEqual("1 Nov 2026 01:30:00 -05:00 (America/New_York)", clock.Format(late));
        Assert.IsFalse(clock.TryInput("2026-11-01T01:30:00", out var utc, out var error));
        Assert.IsNull(utc);
        StringAssert.Contains(error!, "occurs twice", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Gap_RejectsMissingTimeAndConvertsBothSides()
    {
        var clock = new CameraAgentSiteTime(ObservingDayCalendar.Create("America/New_York"));
        Assert.IsFalse(clock.TryInput("2026-03-08T02:30", out _, out var error));
        StringAssert.Contains(error!, "does not exist", StringComparison.Ordinal);
        Assert.IsTrue(clock.TryInput("2026-03-08T01:30", out var before, out _));
        Assert.IsTrue(clock.TryInput("2026-03-08T03:30", out var after, out _));
        Assert.AreEqual(TimeSpan.FromHours(1), after - before);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Mars/Olympus_Mons")]
    public void UnavailableZone_UsesExplicitUtcFallbackForInputAndDisplay(string? zone)
    {
        var clock = new CameraAgentSiteTime(ObservingDayCalendar.Create(zone));
        Assert.AreEqual("UTC (site time zone unavailable)", clock.Label);
        Assert.IsTrue(clock.TryInput("2026-07-23T20:00", out var utc, out _));
        Assert.AreEqual(new DateTimeOffset(2026, 7, 23, 20, 0, 0, TimeSpan.Zero), utc);
        StringAssert.Contains(clock.Format(utc), "+00:00 (UTC (site time zone unavailable))", StringComparison.Ordinal);
        Assert.IsFalse(clock.TryInput("2026-07-23T20:00Z", out _, out _));
    }

    [TestMethod]
    public void Footer_UsesDeploymentClockAndFollowsChangedDeploymentZone()
    {
        using var context = new BunitContext();
        var provider = new MutableCalendarProvider { Current = ObservingDayCalendar.Create("America/Phoenix") };
        context.Services.AddSingleton<IObservingDayCalendarProvider>(provider);
        var time = new FakeTimeProvider(new(2026, 7, 24, 6, 0, 0, TimeSpan.Zero));
        context.Services.AddSingleton<TimeProvider>(time);
        context.Services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        context.Services.AddLogging();
        var cut = context.Render<MainLayoutFooter>();
        Assert.AreEqual("2026-07-24T06:00:00.0000000+00:00", cut.Find("time").GetAttribute("datetime"));
        StringAssert.Contains(cut.Markup, "America/Phoenix", StringComparison.Ordinal);
        StringAssert.Contains(cut.Markup, "23:00:00 -07:00", StringComparison.Ordinal);
        provider.Current = ObservingDayCalendar.Create("Asia/Kolkata");
        time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Markup, "11:30:01 +05:30", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SiteTime_CanReadCurrentZoneAfterCircuitServicesAreDisposed()
    {
        var calendar = new MutableCalendarProvider { Current = ObservingDayCalendar.Create("America/Phoenix") };
        using var services = new ServiceCollection().AddSingleton<IObservingDayCalendarProvider>(calendar).BuildServiceProvider();
        var component = new SiteTimeProbe(services);
        Assert.AreEqual("America/Phoenix", component.Label);

        services.Dispose();
        calendar.Current = ObservingDayCalendar.Create("Asia/Kolkata");
        Assert.AreEqual("Asia/Kolkata", component.Label);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Footer_StopsOnHostShutdownOrComponentDisposalIndependently(bool stopHost)
    {
        using var context = new BunitContext();
        using var stop = new CancellationTokenSource();
        var time = new FakeTimeProvider();
        var logger = new FooterLogger();
        var reads = 0;
        var footer = RenderFooter(context, time, logger, new MutableCalendarProvider
        {
            Read = () =>
            {
                Interlocked.Increment(ref reads);
                return ObservingDayCalendar.Utc;
            }
        }, stop.Token);

        if (stopHost)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await footer.ClockCompletion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        else
        {
            await context.DisposeComponentsAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.IsFalse(stop.IsCancellationRequested);
            Assert.IsTrue(footer.ClockCompletion.IsCompletedSuccessfully);
        }

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, Volatile.Read(ref reads));
        Assert.IsFalse(logger.Error.Task.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Footer_LogsDisposedDependencyEvenWhenShutdownRacesTheTick(bool stopDuringRead)
    {
        using var context = new BunitContext();
        using var stop = new CancellationTokenSource();
        var time = new FakeTimeProvider();
        var logger = new FooterLogger();
        using var provider = new ServiceCollection().BuildServiceProvider();
        await provider.DisposeAsync().ConfigureAwait(false);
        var reads = 0;
        var footer = RenderFooter(context, time, logger, new MutableCalendarProvider
        {
            Read = () =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                    return ObservingDayCalendar.Utc;

                if (stopDuringRead)
                    stop.Cancel();

                return provider.GetRequiredService<IObservingDayCalendarProvider>().Current;
            }
        }, stop.Token);

        time.Advance(TimeSpan.FromSeconds(1));

        if (stopDuringRead)
        {
            await footer.ClockCompletion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.IsTrue(logger.Error.Task.IsCompletedSuccessfully, "The in-flight dependency failure was lost.");
        }
        Assert.IsInstanceOfType<ObjectDisposedException>(
            await logger.Error.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
        Assert.AreEqual(2, Volatile.Read(ref reads));
    }

    private static MainLayoutFooter RenderFooter(BunitContext context, TimeProvider time, FooterLogger logger,
        IObservingDayCalendarProvider calendar, CancellationToken stopping)
    {
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(host => host.ApplicationStopping).Returns(stopping);
        context.Services.AddSingleton(lifetime.Object);
        context.Services.AddSingleton(time);
        context.Services.AddSingleton<ILogger<MainLayoutFooter>>(logger);
        context.Services.AddSingleton(calendar);
        return context.Render<MainLayoutFooter>().Instance;
    }

    private sealed class MutableCalendarProvider : IObservingDayCalendarProvider
    {
        private ObservingDayCalendar _current = ObservingDayCalendar.Utc;
        public Func<ObservingDayCalendar>? Read { get; set; }
        public ObservingDayCalendar Current
        {
            get => Read?.Invoke() ?? _current;
            set => _current = value;
        }
    }

    private sealed class SiteTimeProbe : SiteTimeComponent
    {
        public SiteTimeProbe(IServiceProvider services) => SiteServices = services;

        public string Label => SiteTime.Label;
    }

    private sealed class FooterLogger : ILogger<MainLayoutFooter>
    {
        public TaskCompletionSource<Exception?> Error { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Error.TrySetResult(exception);
    }
}
