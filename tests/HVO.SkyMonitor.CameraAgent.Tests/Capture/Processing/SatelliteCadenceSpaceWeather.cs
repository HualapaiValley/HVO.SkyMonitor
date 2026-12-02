using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Fetch;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Storage;
using HVO.SkyMonitor.Processing.SpaceWeather;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal sealed class SatelliteCadenceSpaceWeather : HttpMessageHandler
{
    private static readonly DateTimeOffset Expires = new(2026, 10, 21, 0, 0, 0, TimeSpan.Zero);
    private const string Watch = "WATA20/1131";
    private const string Actor = "cadence-operator";
    private readonly byte[] _firstWatch;
    private readonly Dictionary<Uri, (SwpcProduct Product, byte[] Body)> _products;
    private int _alerts;
    private int _calls;

    internal SatelliteCadenceSpaceWeather()
    {
        var pack = Path.Combine(AppContext.BaseDirectory, "Fixtures", "space-weather", "swpc-v1");
        using var scenario = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(pack, "scenarios", "s08-watch-replacement-and-escalation.json")));
        _firstWatch = Encoding.UTF8.GetBytes(scenario.RootElement.GetProperty("steps")[0].GetProperty("response").GetProperty("body").GetString()!);
        _products = Enum.GetValues<SwpcProduct>().ToDictionary(SwpcSource.RequestUri, product =>
            (product, File.ReadAllBytes(Path.Combine(pack, "capture-20261019T1857Z", Path.GetFileName(SwpcSource.RequestUri(product).AbsolutePath)))));
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.AreEqual(HttpMethod.Get, request.Method);
        var (product, recorded) = _products[request.RequestUri!];
        var body = product == SwpcProduct.Alerts && Interlocked.Increment(ref _alerts) == 1 ? _firstWatch : recorded;
        Interlocked.Increment(ref _calls);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(SwpcSource.MediaType(product));
        return Task.FromResult(response);
    }

    internal Task RunAsync(int frameIndex, SatelliteCadenceContentionFixture host, SatelliteCadenceContentionFixture.CadenceClock clock,
        Func<string, Func<Task<string>>, Task> measure, CancellationToken token)
    {
        var operations = host.Get<SpaceWeatherOperations>();
        return frameIndex switch
        {
            0 => measure("space-weather-refresh", () => clock.AtFixtureTimeAsync(Expires.AddMinutes(-4), () => RefreshAsync(false))),
            2 => measure("space-weather-notice-update", () => clock.AtFixtureTimeAsync(Expires.AddMinutes(-1), () => RefreshAsync(true))),
            3 => measure("space-weather-notice-ack", () => clock.AtFixtureTimeAsync(Expires.AddSeconds(-30), async () =>
            {
                var result = await operations.AcknowledgeAsync(Watch, Actor, "cadence-watch-ack", token).ConfigureAwait(false);
                Assert.AreEqual(SpaceWeatherOperations.Disposition.Applied, result.Disposition, result.ReasonCode);
                var active = await ReadAsync("active", Watch).ConfigureAwait(false);
                Assert.AreEqual(Actor, active.Acknowledgement?.Operator);
                return $"{Watch}/active/acknowledged";
            })),
            5 => measure("space-weather-notice-expiry", () => clock.AtFixtureTimeAsync(Expires, async () =>
            {
                var expired = await ReadAsync("recent", Watch).ConfigureAwait(false);
                Assert.AreEqual("expired", expired.EndReason);
                Assert.AreEqual(Expires, expired.UntilUtc);
                Assert.AreEqual(Actor, expired.Acknowledgement?.Operator);
                return $"{Watch}/recent/expired/acknowledged";
            })),
            _ => Task.CompletedTask
        };

        async Task<string> RefreshAsync(bool update)
        {
            var result = await host.Get<SpaceWeatherRefreshJob>().ExecuteAsync(update ? "cadence-swpc-update" : "cadence-swpc-cold",
                SwpcAttemptTrigger.Scheduled, clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationRunOutcome.Succeeded, result.Outcome, result.Detail);
            StringAssert.Contains(result.Detail, "alerts=updated", StringComparison.Ordinal);
            Assert.AreEqual(update ? 5 : 4, Volatile.Read(ref _calls), result.Detail);
            var notice = await ReadAsync("active", update ? Watch : "WATA20/1130").ConfigureAwait(false);
            Assert.AreEqual(Expires, notice.UntilUtc);
            if (update)
                Assert.AreEqual("superseded", (await ReadAsync("history", "WATA20/1130").ConfigureAwait(false)).EndReason);
            return $"{result.Detail}; {notice.Group}/active; HTTP={(update ? 1 : 4)}";
        }

        async Task<SpaceWeatherOperations.Notice> ReadAsync(string state, string group)
        {
            string? cursor = null;
            do
            {
                var page = await operations.GetNoticesAsync(state, cursor, 50, token).ConfigureAwait(false);
                if (page.Notices.SingleOrDefault(item => item.Group == group) is { } notice) return notice;
                cursor = page.NextCursor;
            } while (cursor is not null);
            throw new AssertFailedException($"Missing {state} notice {group}.");
        }
    }
}
