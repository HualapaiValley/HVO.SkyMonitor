using System.Globalization;
using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

internal static class SmallBodyTestData
{
    internal const string Asteroid = "20999999";
    internal const string Comet = "999990001";
    internal static DateTimeOffset Start { get; } = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
    internal static SmallBodyWatchTarget AsteroidTarget { get; } = new() { SpkId = Asteroid };
    internal static SmallBodyWatchTarget CometTarget { get; } = new() { SpkId = Comet, Designation = "9999P" };
    internal static SmallBodyObserverBinding Observer { get; } = Snapshot().Manifest.ObserverBinding;

    internal static byte[] Fixture(string path) => File.ReadAllBytes(Path.Combine(FindFixtureDirectory(), path));
    internal static SmallBodySnapshot Snapshot(int version = 1) =>
        SmallBodySnapshotJson.Read(Fixture($"snapshots/manifest-v{version}.json"), Fixture($"snapshots/payload-v{version}.json"));

    internal static SmallBodyOptions EnabledOptions(params SmallBodyWatchTarget[] targets) =>
        new() { Enabled = true, NetworkEnabled = true, Watchlist = targets };

    internal static DeploymentLocationSnapshot Site(int version = 3) =>
        DeploymentLocationSnapshot.Create("loc-hvo-primary", version, "synthetic", null, Start.AddDays(-1), null,
            35.5599378, -113.9119818, 1000, "America/Phoenix");

    internal static async ValueTask<SmallBodySnapshot> ImportAsync(SmallBodySnapshotStore store, int version = 1)
    {
        var bytes = SmallBodySnapshotJson.Write(Snapshot(version));
        return await store.ImportAsync(bytes.Manifest, bytes.Payload, Observer, CancellationToken.None).ConfigureAwait(false);
    }

    internal static Dictionary<string, string> Parameters(Uri uri) => uri.Query[1..].Split('&')
        .Select(static field => field.Split('=', 2)).ToDictionary(static parts => Uri.UnescapeDataString(parts[0]),
            static parts => Uri.UnescapeDataString(parts[1]), StringComparer.Ordinal);

    internal static string Wire(string body)
    {
        using var json = JsonDocument.Parse(Fixture($"providers/{body}.horizons.json"));
        return json.RootElement.GetProperty("result").GetString()!;
    }

    internal static byte[] Grid(Uri query, string body, double range = 0.25, double midpointOffset = 0, string version = "1.2",
        Func<string, string>? transform = null)
    {
        var parameters = Parameters(query);
        var start = DateTimeOffset.ParseExact(parameters["START_TIME"].Trim('\''), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal);
        var end = DateTimeOffset.ParseExact(parameters["STOP_TIME"].Trim('\''), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal);
        var count = int.Parse(parameters["STEP_SIZE"].Trim('\''), CultureInfo.InvariantCulture);
        var seconds = (int)(end - start).TotalSeconds / count;
        var lines = Wire(body).Split("$$SOE", StringSplitOptions.None);
        var photometry = body == "comet" ? "12,15" : "16,n.a.";
        var uncertainty = body == "comet" ? "n.a.,n.a." : "0.08,0.05";
        var rows = Enumerable.Range(0, count + 1).Select(index =>
        {
            var ra = 22 + (index % 2 == 0 ? 0 : midpointOffset);
            return FormattableString.Invariant($"{start.AddSeconds(index * seconds):yyyy-MMM-dd HH:mm:ss},,,{ra:R},10,{ra:R},11,{photometry},{range:R},-3,110,/T,42,{uncertainty}");
        });
        var result = lines[0] + "$$SOE\n" + string.Join('\n', rows) + "\n$$EOE\n";
        return JsonSerializer.SerializeToUtf8Bytes(new { signature = new { version }, result = transform is null ? result : transform(result) });
    }

    internal static HttpResponseMessage Reply(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    internal static HttpResponseMessage Source(Uri uri, string body, Func<Uri, byte[]>? ephemeris = null) => uri.AbsolutePath switch
    {
        "/api/horizons_lookup.api" => Reply(Fixture($"providers/{body}.lookup.json")),
        "/sbdb.api" => Reply(Fixture($"providers/{body}.sbdb.json")),
        _ => Reply(ephemeris?.Invoke(uri) ?? Grid(uri, body))
    };

    private static string FindFixtureDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "tests", "fixtures", "small-bodies", "v1");
            if (Directory.Exists(candidate))
                return candidate;
        }
        throw new DirectoryNotFoundException("Small-body test fixtures were not found.");
    }

    internal sealed class TempDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("hvsb-").FullName;
        internal string Storage => Path.Combine(Root, SmallBodySnapshotStore.DirectoryName);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    internal sealed class Locations(DeploymentLocationSnapshot? active) : IDeploymentLocationStore
    {
        public DeploymentLocationSnapshot? Active { get; set; } = active;

        public ValueTask<DeploymentLocationSnapshot> InitializeAsync(DeploymentLocationSeed seed, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public DeploymentLocationSnapshot Resolve(CaptureLocationProvenance provenance, DateTimeOffset? effectiveUtc = null) =>
            throw new NotSupportedException();
    }

    internal sealed class Clock(DateTimeOffset? now = null) : TimeProvider
    {
        private long _ticks;
        internal DateTimeOffset Now { get; set; } = now ?? Start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimestampFrequency * 2);
    }

    internal sealed class Handler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal Handler(Func<Uri, HttpResponseMessage> respond) : this((uri, _) => Task.FromResult(respond(uri))) { }

        internal List<Uri> Requests { get; } = [];
        internal string? UserAgent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            Assert.AreEqual("https", uri.Scheme);
            Assert.AreEqual(string.Empty, uri.UserInfo);
            Assert.IsNull(request.Headers.Authorization);
            Assert.IsFalse(request.Headers.Contains("Cookie"));
            Assert.IsNotNull(request.Headers.UserAgent.FirstOrDefault());
            UserAgent = request.Headers.UserAgent.ToString();
            var response = await respond(uri, cancellationToken).ConfigureAwait(false);
            response.RequestMessage ??= request;
            return response;
        }
    }

    internal sealed class ScriptClient(Func<SmallBodyWatchTarget, SmallBodyObserverBinding, CancellationToken, ValueTask<SmallBodyAcquisitionResult>> acquire)
        : ISmallBodyAcquisitionClient
    {
        internal int Calls { get; private set; }

        public ValueTask<SmallBodyAcquisitionResult> AcquireAsync(SmallBodyWatchTarget target, SmallBodyObserverBinding observer,
            DateTimeOffset startUtc, CancellationToken cancellationToken)
        {
            Calls++;
            return acquire(target, observer, cancellationToken);
        }
    }

    internal sealed class TimeData(SmallBodyTimeBundle? bundle) : ISmallBodyTimeDataResolver
    {
        internal bool ExactAvailable { get; set; } = true;
        public SmallBodyTimeBundle? GetCached(OrbitalUtcInterval interval) => bundle;
        public ValueTask<SmallBodyTimeBundle?> ResolveAsync(OrbitalUtcInterval interval, CancellationToken cancellationToken) =>
            ValueTask.FromResult(bundle);
        public ValueTask<SmallBodyTimeBundle?> ResolveExactAsync(SmallBodyPositionProvenance pin, CancellationToken cancellationToken) =>
            ValueTask.FromResult(ExactAvailable ? bundle : null);
    }
}
