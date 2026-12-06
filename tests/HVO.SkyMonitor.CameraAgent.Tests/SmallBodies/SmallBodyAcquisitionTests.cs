using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Logging;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.Orbital)]
public sealed class SmallBodyAcquisitionTests
{
    private static readonly string[] ApprovedEndpoints =
    [
        "https://ssd.jpl.nasa.gov/api/horizons_lookup.api",
        "https://ssd-api.jpl.nasa.gov/sbdb.api",
        "https://ssd.jpl.nasa.gov/api/horizons.api"
    ];

    [TestMethod]
    public async Task OptionsBoundWatchlistAndRequireBothOptIns()
    {
        var options = new SmallBodyOptions();
        Assert.IsFalse(options.Enabled);
        Assert.IsFalse(options.NetworkEnabled);
        Assert.AreEqual(TimeSpan.FromSeconds(30), options.RequestTimeout);
        Assert.IsFalse(options.Validate(new(options)).Any());
        options.Enabled = true;
        options.Watchlist = [AsteroidTarget];
        using var handler = new Handler(uri => Source(uri, "asteroid"));
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(options), new Clock());
        Assert.AreEqual(SmallBodyAcquisitionFailure.Disabled,
            (await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false)).Failure);
        options.Enabled = false;
        options.NetworkEnabled = true;
        Assert.AreEqual(SmallBodyAcquisitionFailure.Disabled,
            (await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false)).Failure);
        options.Enabled = true;
        options.Watchlist = [];
        Assert.AreEqual(SmallBodyAcquisitionFailure.Disabled,
            (await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false)).Failure);
        Assert.IsEmpty(handler.Requests);

        options.Watchlist = Enumerable.Range(1, 32).Select(i => new SmallBodyWatchTarget { SpkId = i.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToArray();
        Assert.IsFalse(options.Validate(new(options)).Any());
        options.Watchlist = [.. options.Watchlist, new SmallBodyWatchTarget { SpkId = "33" }];
        Assert.HasCount(1, options.Validate(new(options)));
        options.Watchlist = [AsteroidTarget, AsteroidTarget];
        options.RefreshInterval = TimeSpan.FromHours(5);
        options.FailureBackoff = TimeSpan.FromHours(5);
        options.RequestTimeout = TimeSpan.Zero;
        options.MaximumFreshAge = TimeSpan.FromDays(15);
        options.TimeDataArchiveDirectory = "relative";
        Assert.HasCount(6, options.Validate(new(options)));
        options.Watchlist = [new SmallBodyWatchTarget { SpkId = "0" }];
        Assert.IsTrue(options.Validate(new(options)).Any());
    }

    [TestMethod]
    [DataRow("asteroid", 3600)]
    [DataRow("comet", 3600)]
    public async Task AcquiresAllProductsWithPinnedObserverAndExactMidpointGrid(string body, int expectedStep)
    {
        var target = body == "asteroid" ? AsteroidTarget : CometTarget;
        using var handler = new Handler(uri => Source(uri, body));
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(target)), new Clock());
        var result = await client.AcquireAsync(target, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsNull(result.Failure);
        Assert.IsNotNull(result.Series);
        Assert.AreEqual(target.SpkId, result.Series.Identity.SpkId);
        Assert.AreEqual(expectedStep, result.Series.StepSeconds);
        Assert.AreEqual(Start, result.Series.ValidFromUtc);
        Assert.IsTrue(result.Series.InterpolationBoundVerified);
        Assert.AreEqual(SmallBodyInterpolationMethod.HalfStepSample, result.Series.InterpolationVerificationMethod);
        Assert.HasCount(3, result.Sources);
        var version = typeof(SmallBodyAcquisitionClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];
        Assert.AreEqual($"HVO.SkyMonitor.CameraAgent/{version} (+https://github.com/HualapaiValley/HVO.SkyMonitor)", handler.UserAgent);
        CollectionAssert.AreEqual(ApprovedEndpoints, handler.Requests.Select(static uri => uri.GetLeftPart(UriPartial.Path)).ToArray());
        Assert.AreEqual(target.Designation ?? target.SpkId, Parameters(handler.Requests[0])["sstr"]);
        Assert.AreEqual(target.SpkId, Parameters(handler.Requests[1])["spk"]);

        var query = Parameters(handler.Requests[2]);
        Assert.AreEqual(body == "comet" ? "'DES=999990001;CAP;NOFRAG'" : "'999999;'", query["COMMAND"]);
        Assert.AreEqual("'coord@399'", query["CENTER"]);
        Assert.AreEqual("'-113.9119818,35.5599378,1'", query["SITE_COORD"]);
        Assert.AreEqual("'OBSERVER'", query["EPHEM_TYPE"]);
        Assert.AreEqual("'AIRLESS'", query["APPARENT"]);
        Assert.AreEqual("'1,2,9,20,23,24,36'", query["QUANTITIES"]);
        Assert.AreEqual("'UT'", query["TIME_TYPE"]);
        Assert.AreEqual("'GREGORIAN'", query["CAL_TYPE"]);
        Assert.AreEqual("'SECONDS'", query["TIME_DIGITS"]);
        Assert.AreEqual("'676'", query["STEP_SIZE"]);
    }

    [TestMethod]
    [DataRow(1, "http://ssd.jpl.nasa.gov/api/horizons_lookup.api")]
    [DataRow(1, "https://ssd-api.jpl.nasa.gov/api/horizons_lookup.api")]
    [DataRow(1, "https://ssd.jpl.nasa.gov/api/horizons.api")]
    [DataRow(1, "https://user@ssd.jpl.nasa.gov/api/horizons_lookup.api?sstr=20999999")]
    [DataRow(1, "https://ssd.jpl.nasa.gov/api/horizons_lookup.api?sstr=20999999#fragment")]
    [DataRow(1, "/api/horizons_lookup.api")]
    [DataRow(2, "https://ssd.jpl.nasa.gov/sbdb.api")]
    [DataRow(3, "https://ssd-api.jpl.nasa.gov/sbdb.api")]
    [DataRow(3, "https://ssd.jpl.nasa.gov:444/api/horizons.api")]
    public async Task RejectsResponseMismatchedToTheEndpoint(int requestNumber, string replacementAddress)
    {
        var sent = 0;
        using var rewritten = new HttpRequestMessage(HttpMethod.Get, new Uri(replacementAddress, UriKind.RelativeOrAbsolute));
        using var handler = new Handler(uri =>
        {
            var response = Source(uri, "asteroid");
            if (++sent == requestNumber)
                response.RequestMessage = rewritten;
            return response;
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());
        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(SmallBodyAcquisitionFailure.UntrustedResponse, result.Failure);
        Assert.IsNull(result.Series);
        Assert.HasCount(requestNumber, handler.Requests);
        Assert.HasCount(requestNumber - 1, result.Sources);
    }

    [TestMethod]
    public void StandaloneHttpRegistrationBoundsTheTransportAndSuppressesRequestLogging()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSmallBodyEphemeris(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(SmallBodyAcquisitionClient));
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            Assert.IsNotInstanceOfType<LoggingScopeHttpMessageHandler>(handler);
            Assert.IsNotInstanceOfType<LoggingHttpMessageHandler>(handler);
            handler = inner;
        }

        Assert.IsInstanceOfType<SocketsHttpHandler>(handler);
        var transport = (SocketsHttpHandler)handler;
        Assert.IsFalse(transport.AllowAutoRedirect);
        Assert.IsFalse(transport.UseCookies);
        Assert.IsTrue(transport.UseProxy);
        Assert.IsFalse(transport.PreAuthenticate);
        Assert.IsNull(transport.Credentials);
        Assert.IsNull(transport.ActivityHeadersPropagator);
        Assert.AreEqual(32, transport.MaxResponseHeadersLength);
        Assert.AreEqual(0, transport.MaxResponseDrainSize);
        Assert.AreEqual(TimeSpan.FromMinutes(5), transport.PooledConnectionLifetime);
    }

    [TestMethod]
    public async Task AcceptsCompatibleMinorVersionsAndRecordsEachProviderVersion()
    {
        using var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/api/horizons.api")
                return Reply(Grid(uri, "asteroid", version: "1.3"));

            var lookup = uri.AbsolutePath == "/api/horizons_lookup.api";
            var product = lookup ? "lookup" : "sbdb";
            var json = JsonNode.Parse(Fixture($"providers/asteroid.{product}.json"))!;
            json["signature"]!["version"] = lookup ? "1.2" : "1.4";
            return Reply(JsonSerializer.SerializeToUtf8Bytes(json));
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());

        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNull(result.Failure);
        Assert.IsNotNull(result.Series);
        Assert.AreEqual("1.3", result.Series.HorizonsApiVersion);
        Assert.AreEqual("1.4", result.Series.SbdbApiVersion);
        Assert.AreEqual("1.2", result.Series.LookupApiVersion);
    }

    [TestMethod]
    [DataRow("2147483647", false, 7)]
    [DataRow("2147483647", true, 1)]
    [DataRow("Fri, 31 Dec 9999 23:59:59 GMT", false, 7)]
    [DataRow("0", false, 0)]
    [DataRow("Wed, 01 Jan 2025 00:00:00 GMT", false, 0)]
    public async Task RetryAfterHeadersAreBoundedAndIgnoreElapsedDelays(string header, bool nearMaximum, int expectedDays)
    {
        var clock = new Clock(nearMaximum ? DateTimeOffset.MaxValue.AddDays(-1) : Start);
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = RetryConditionHeaderValue.Parse(header) }
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), clock);

        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyAcquisitionFailure.HttpFailure, result.Failure);
        Assert.AreEqual(429, result.HttpStatus);
        Assert.AreEqual(expectedDays == 0 ? null : (DateTimeOffset?)clock.Now.AddDays(expectedDays), result.RetryAfterUtc);
    }

    [TestMethod]
    public async Task ExactCometFragmentUsesCapWithoutParentFilter()
    {
        using var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath != "/sbdb.api")
                return Source(uri, "comet");
            var sbdb = JsonNode.Parse(Fixture("providers/comet.sbdb.json"))!;
            sbdb["object"]!["fragment"] = "B";
            return Reply(JsonSerializer.SerializeToUtf8Bytes(sbdb));
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(CometTarget)), new Clock());
        await client.AcquireAsync(CometTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual("'DES=999990001;CAP'", Parameters(handler.Requests[2])["COMMAND"]);
    }

    [TestMethod]
    [DataRow("ambiguous", SmallBodyAcquisitionFailure.AmbiguousDesignation)]
    [DataRow("wrong-spk", SmallBodyAcquisitionFailure.SolutionMetadataMismatch)]
    [DataRow("wrong-solution", SmallBodyAcquisitionFailure.SolutionMetadataMismatch)]
    [DataRow("wrong-observer", SmallBodyAcquisitionFailure.ObserverMismatch)]
    [DataRow("no-match", SmallBodyAcquisitionFailure.NoMatchingDesignation)]
    [DataRow("version", SmallBodyAcquisitionFailure.UnsupportedApiVersion)]
    [DataRow("version-null", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("version-empty", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("version-missing", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("version-invalid", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("malformed", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("oversize", SmallBodyAcquisitionFailure.PayloadTooLarge)]
    [DataRow("decoded-oversize", SmallBodyAcquisitionFailure.PayloadTooLarge)]
    [DataRow("invalid-gzip", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("bad-encoding", SmallBodyAcquisitionFailure.MalformedResponse)]
    [DataRow("redirect", SmallBodyAcquisitionFailure.UntrustedResponse)]
    [DataRow("unexpected-origin", SmallBodyAcquisitionFailure.UntrustedResponse)]
    [DataRow("forbidden", SmallBodyAcquisitionFailure.HttpFailure)]
    [DataRow("rate-limit", SmallBodyAcquisitionFailure.HttpFailure)]
    [DataRow("unavailable", SmallBodyAcquisitionFailure.HttpFailure)]
    [DataRow("close", SmallBodyAcquisitionFailure.CloseApproachUnsupported)]
    public async Task RejectsUnsafeOrInconsistentInputs(string scenario, SmallBodyAcquisitionFailure failure)
    {
        using var handler = new Handler(uri => scenario switch
        {
            "ambiguous" => Reply("""{"signature":{"version":"1.1"},"count":2,"result":[{"spkid":"20999999"},{"spkid":"999990001"}]}"""u8.ToArray()),
            "wrong-spk" => Source(uri, "comet"),
            "wrong-solution" => Source(uri, "asteroid", request => Grid(request, "asteroid",
                transform: text => text.Replace("JPL#1", "JPL#2", StringComparison.Ordinal))),
            "wrong-observer" => Source(uri, "asteroid", request => Grid(request, "asteroid",
                transform: text => text.Replace("35.5599378", "36", StringComparison.Ordinal))),
            "no-match" => Reply("""{"signature":{"version":"1.1"},"count":0}"""u8.ToArray()),
            "version" => Reply("""{"signature":{"version":"2.0"}}"""u8.ToArray()),
            "version-null" => Reply("""{"signature":{"version":null}}"""u8.ToArray()),
            "version-empty" => Reply("""{"signature":{"version":""}}"""u8.ToArray()),
            "version-missing" => Reply("""{"signature":{}}"""u8.ToArray()),
            "version-invalid" => Reply("""{"signature":{"version":"unknown"}}"""u8.ToArray()),
            "malformed" => Reply("{"u8.ToArray()),
            "oversize" => Reply(new byte[SmallBodySnapshotJson.MaximumWireBytes + 1]),
            "decoded-oversize" => Gzip(new byte[SmallBodySnapshotJson.MaximumDecodedWireBytes + 1]),
            "invalid-gzip" => EncodedReply([42], "gzip"),
            "bad-encoding" => EncodedReply([42], "br"),
            "redirect" => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://ssd-api.jpl.nasa.gov/sbdb.api") }
            },
            "unexpected-origin" => new HttpResponseMessage { RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/") },
            "forbidden" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            "rate-limit" => RateLimit(),
            "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => Source(uri, "asteroid", request => Grid(request, "asteroid", range: 0.001))
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());
        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNull(result.Series);
        Assert.AreEqual(failure, result.Failure);
        if (scenario == "redirect")
            Assert.HasCount(1, handler.Requests);
        if (scenario == "rate-limit")
        {
            Assert.AreEqual(429, result.HttpStatus);
            Assert.AreEqual(Start.AddHours(7), result.RetryAfterUtc);
        }
    }

    [TestMethod]
    [DataRow(false, 120)]
    [DataRow(true, 0)]
    public async Task RefinesMotionAndRejectsUnverifiedMidpoints(bool oscillatory, int acceptedStep)
    {
        using var handler = new Handler(uri => Source(uri, "asteroid", query =>
        {
            var parameters = Parameters(query);
            var intervalCount = int.Parse(parameters["STEP_SIZE"].Trim('\''), System.Globalization.CultureInfo.InvariantCulture);
            var offset = (oscillatory || intervalCount == 580) ? 2.0 / 3600 : 0;
            return Grid(query, "asteroid", range: 0.009, midpointOffset: offset);
        }));
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());
        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        if (oscillatory)
        {
            Assert.AreEqual(SmallBodyAcquisitionFailure.InterpolationBoundExceeded, result.Failure);
            Assert.HasCount(7, handler.Requests);
        }
        else
        {
            Assert.IsNull(result.Failure);
            Assert.AreEqual(acceptedStep, result.Series?.StepSeconds);
            Assert.HasCount(6, handler.Requests);
        }
    }

    [TestMethod]
    [DataRow("sbdb-http", SmallBodyAcquisitionFailure.HttpFailure, 2)]
    [DataRow("horizons-http", SmallBodyAcquisitionFailure.HttpFailure, 3)]
    [DataRow("sbdb-object", SmallBodyAcquisitionFailure.SolutionMetadataMismatch, 2)]
    [DataRow("sbdb-ambiguous", SmallBodyAcquisitionFailure.AmbiguousDesignation, 2)]
    [DataRow("sbdb-malformed", SmallBodyAcquisitionFailure.MalformedResponse, 2)]
    [DataRow("sbdb-command", SmallBodyAcquisitionFailure.MalformedResponse, 2)]
    [DataRow("oversized-stream", SmallBodyAcquisitionFailure.PayloadTooLarge, 1)]
    [DataRow("empty", SmallBodyAcquisitionFailure.MalformedResponse, 1)]
    [DataRow("declared-length", SmallBodyAcquisitionFailure.MalformedResponse, 1)]
    [DataRow("connection", SmallBodyAcquisitionFailure.HttpFailure, 1)]
    public async Task BoundsStreamsAndRejectsFailuresAtEachEndpoint(string failure, SmallBodyAcquisitionFailure expected, int requestCount)
    {
        using var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/sbdb.api")
            {
                if (failure == "sbdb-http")
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var sbdb = JsonNode.Parse(Fixture("providers/asteroid.sbdb.json"))!;
                switch (failure)
                {
                    case "sbdb-object": sbdb["object"]!["spkid"] = Comet; break;
                    case "sbdb-ambiguous": sbdb["list"] = new JsonArray(); break;
                    case "sbdb-malformed": sbdb["object"]!["kind"] = "unknown"; break;
                    case "sbdb-command": sbdb["object"]!["des"] = "999999;CAP"; break;
                }
                return Reply(JsonSerializer.SerializeToUtf8Bytes(sbdb));
            }
            if (uri.AbsolutePath == "/api/horizons.api" && failure == "horizons-http")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return failure switch
            {
                "oversized-stream" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(new byte[SmallBodySnapshotJson.MaximumWireBytes + 1])) { Headers = { ContentLength = 1 } }
                },
                "empty" => Reply([]),
                "declared-length" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("test"u8.ToArray()) { Headers = { ContentLength = 3 } }
                },
                "connection" => throw new HttpRequestException("fake connection failure"),
                _ => Source(uri, "asteroid")
            };
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());
        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(expected, result.Failure);
        Assert.IsNull(result.Series);
        Assert.HasCount(requestCount, handler.Requests);
    }

    [TestMethod]
    public async Task CompressedResponseRetainsWireBytesAndIsDecodedBeforeValidation()
    {
        using var handler = new Handler(uri => uri.AbsolutePath == "/api/horizons_lookup.api"
            ? Gzip(Fixture("providers/asteroid.lookup.json")) : Source(uri, "asteroid"));
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), new Clock());
        var result = await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNotNull(result.Series);
        Assert.AreEqual((byte)0x1f, result.Sources[0].WireBytes.Span[0]);
        Assert.AreEqual((byte)0x8b, result.Sources[0].WireBytes.Span[1]);
    }

    [TestMethod]
    public async Task ConcurrentCallersShareTheSerialProviderPacing()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0L;
        TimeSpan elapsed = default;
        using var handler = new Handler(async (_, token) =>
        {
            if (!ready.Task.IsCompleted)
            {
                ready.SetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                completed = Stopwatch.GetTimestamp();
            }
            else
            {
                elapsed = Stopwatch.GetElapsedTime(completed);
            }
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });
        using var http = new HttpClient(handler);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(EnabledOptions(AsteroidTarget)), TimeProvider.System);
        var first = client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).AsTask();
        if (await Task.WhenAny(ready.Task, first).WaitAsync(TestContext.CancellationToken).ConfigureAwait(false) == first)
        {
            await first.ConfigureAwait(false);
            Assert.Fail("The first acquisition completed before entering the provider handler.");
        }
        var second = client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).AsTask();
        Assert.HasCount(1, handler.Requests);
        release.SetResult();
        var results = await Task.WhenAll(first, second).ConfigureAwait(false);
        Assert.IsTrue(results.All(static result => result.HttpStatus == 429));
        Assert.HasCount(2, handler.Requests);
        Assert.IsTrue(elapsed >= TimeSpan.FromMilliseconds(950), $"Provider request spacing was {elapsed}.");
    }

    [TestMethod]
    public async Task TimeoutAndCallerCancellationAreDistinct()
    {
        using var handler = new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var http = new HttpClient(handler);
        var settings = EnabledOptions(AsteroidTarget);
        settings.RequestTimeout = TimeSpan.FromMilliseconds(20);
        using var client = new SmallBodyAcquisitionClient(http, Options.Create(settings), new Clock());
        Assert.AreEqual(SmallBodyAcquisitionFailure.Timeout,
            (await client.AcquireAsync(AsteroidTarget, Observer, Start, TestContext.CancellationToken).ConfigureAwait(false)).Failure);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.AcquireAsync(AsteroidTarget, Observer, Start, stop.Token).AsTask()).ConfigureAwait(false);
    }

    private static HttpResponseMessage RateLimit()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(TimeSpan.FromHours(7));
        return response;
    }

    private static HttpResponseMessage Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes);
        return EncodedReply(output.ToArray(), "gzip");
    }

    private static HttpResponseMessage EncodedReply(byte[] bytes, string coding)
    {
        var response = Reply(bytes);
        response.Content.Headers.ContentEncoding.Add(coding);
        return response;
    }

    public TestContext TestContext { get; set; } = null!;
}
