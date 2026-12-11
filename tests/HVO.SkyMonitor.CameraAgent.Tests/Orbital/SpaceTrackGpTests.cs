using System.Net;
using System.Net.Http.Headers;
using System.Text;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;

namespace HVO.SkyMonitor.CameraAgent.Tests.Orbital;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Orbital")]
public sealed class SpaceTrackGpTests
{
    private CancellationToken Token => TestContext.CancellationToken;
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void WideCsvRetainsAssertionsNumericalLineageAndSixDigitIds()
    {
        var raw = SpaceTrackGpTestData.WideCsv();
        var candidate = CelesTrakGpNormalizer.CreateSpaceTrackCandidate(CelesTrakGpTestData.Retrieved(raw));
        Assert.IsNotNull(candidate.Snapshot, candidate.Detail);
        var snapshot = candidate.Snapshot;
        Assert.AreEqual(6, snapshot.Manifest.ObjectCount);
        Assert.AreEqual(OrbitalPopulationCompleteness.Partial, snapshot.Manifest.Coverage.Completeness);
        Assert.Contains("analyst-objects", snapshot.Manifest.Coverage.KnownExclusions);
        Assert.IsEmpty(snapshot.RecordsFor(new("norad", "81001")));
        AssertRecord("25544", "payload", "active");
        AssertRecord("123456", "payload", "inactive");
        AssertRecord("123457", "rocket-body", null);
        AssertRecord("123458", "debris", null);
        AssertRecord("123459", null, null);
        AssertRecord("123460", "payload", null);
        var source = snapshot.Manifest.Sources.Single();
        Assert.AreEqual(SpaceTrackGpSource.RequestUri, source.SourceUri);
        Assert.AreEqual(SpaceTrackGpSource.ProviderKey, source.Provider);
        Assert.AreEqual(CelesTrakGpTestData.Sha256(raw), source.RawSha256);
        Assert.IsNull(source.EntityTag);
        Assert.IsNull(source.LastModified);
        Assert.AreEqual("1001", snapshot.RecordsFor(new("norad", "25544")).Single().SourceRecordId);
        Assert.IsTrue(OrbitalSnapshot.Parse(snapshot.SerializeManifest(), snapshot.SerializePayload()).IsValid);

        void AssertRecord(string id, string? type, string? status)
        {
            var record = snapshot.RecordsFor(new("norad", id)).Single();
            Assert.AreEqual(type, record.SourceAssertedType);
            Assert.AreEqual(status, record.SourceAssertedStatus);
            Assert.AreEqual(SpaceTrackGpSource.DatasetKey, record.SourceDataset);
            Assert.AreEqual(OrbitalContract.SpaceTrackGpCsvProfile, record.Model.ProfileVersion);
        }
    }

    [TestMethod]
    [DataRow("duplicate", "orbital.duplicate-member")]
    [DataRow("analyst-only", "orbital.empty-payload")]
    [DataRow("decayed", "orbital.empty-payload")]
    [DataRow("too-old", "orbital.empty-payload")]
    [DataRow("conflicting-model", "orbital.conflicting-metadata")]
    public void InvalidOrUnusableWideCsvCannotPublish(string fault, string reason)
    {
        var csv = Encoding.UTF8.GetString(SpaceTrackGpTestData.WideCsv());
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var invalid = fault switch
        {
            "duplicate" => csv.Replace("CREATION_DATE", "OBJECT_TYPE", StringComparison.Ordinal),
            "analyst-only" => string.Join('\n', lines[0], lines[^1]),
            "decayed" => lines[0] + ",DECAY_DATE\n" + lines[1] + ",2026-10-19",
            "too-old" => string.Join('\n', lines[0], lines[1].Replace("2026-10-19T12:00:00", "2026-10-02T12:00:00", StringComparison.Ordinal)),
            _ => string.Join('\n', lines.Select((line, i) => line + (i == 0 ? ",REF_FRAME" : ",J2000")))
        };
        var result = CelesTrakGpNormalizer.CreateSpaceTrackCandidate(CelesTrakGpTestData.Retrieved(Encoding.UTF8.GetBytes(invalid)));
        Assert.AreEqual(reason, result.RejectionReasonCode);
        Assert.IsNull(result.Snapshot);
    }

    [TestMethod]
    [DataRow("text/csv")]
    [DataRow("application/csv")]
    [DataRow("application/csv; charset=utf-8")]
    public async Task LoginPostsOnlyToFixedOriginAndOnlyItsSessionReachesTheGpQuery(string contentType)
    {
        var raw = SpaceTrackGpTestData.WideCsv();
        using var http = new HttpClient(new SpaceTrackGpTestData.Handler(async (request, index, token) =>
        {
            Assert.AreEqual(index == 1 ? SpaceTrackGpSource.LoginUri : SpaceTrackGpSource.RequestUri, request.RequestUri);
            if (index == 1)
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.IsFalse(request.Headers.Contains("Cookie"));
                Assert.IsNotNull(request.Content);
                var form = await request.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                Assert.AreEqual("identity=" + SpaceTrackGpTestData.IdentityMarker + "&password=" + SpaceTrackGpTestData.PasswordMarker, form);
                return SpaceTrackGpTestData.Session();
            }
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNull(request.Content);
            Assert.AreEqual("session=" + SpaceTrackGpTestData.SessionMarker, request.Headers.GetValues("Cookie").Single());
            Assert.AreEqual("text/csv, application/csv, text/plain; q=0.9", request.Headers.Accept.ToString());
            return SpaceTrackGpTestData.Csv(raw, contentType);
        }));
        var client = SpaceTrackGpTestData.Client(http);

        var result = await client.FetchAsync(Token).ConfigureAwait(false);

        Assert.AreEqual(OrbitalFetchDisposition.Retrieved, result.Disposition);
        Assert.AreEqual(CelesTrakGpTestData.Sha256(raw), result.RawSha256);
        Assert.IsNull(result.EntityTag);
        Assert.IsNull(result.LastModified);
        Assert.DoesNotContain(SpaceTrackGpTestData.SessionMarker, result.ToString());
    }

    [TestMethod]
    [DataRow("text/html")]
    [DataRow("application/json")]
    [DataRow("application/xml")]
    [DataRow("application/octet-stream")]
    [DataRow(null)]
    [DataRow("")]
    public async Task UnexpectedGpMediaTypeHaltsAuthenticationWithoutReadingTheBody(string? contentType)
    {
        using var handler = new SpaceTrackGpTestData.Handler((_, index, _) =>
        {
            if (index == 1)
            {
                return Task.FromResult(SpaceTrackGpTestData.Session());
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnreadableContent() };
            if (contentType is not null)
            {
                response.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);

        var result = await SpaceTrackGpTestData.Client(http).FetchAsync(Token).ConfigureAwait(false);

        Assert.AreEqual(OrbitalFetchDisposition.AuthenticationHalt, result.Disposition);
        Assert.AreEqual("orbital.space-track-unexpected-session-response", result.ReasonCode);
        Assert.AreEqual("orbital.space-track-unexpected-session-response", result.Detail);
        Assert.IsNull(result.RawBytes);
        Assert.AreEqual(2, handler.Requests);
    }

    [TestMethod]
    [DataRow(429, true)]
    [DataRow(503, true)]
    [DataRow(302, false)]
    [DataRow(401, false)]
    public async Task RefusalAtEitherStepHaltsWithoutReadingTheBodyOrRetrying(int status, bool login)
    {
        using var handler = new SpaceTrackGpTestData.Handler((_, index, _) => Task.FromResult(
            index == 1 && !login ? SpaceTrackGpTestData.Session()
                : new HttpResponseMessage((HttpStatusCode)status) { Content = new UnreadableContent() }));
        using var http = new HttpClient(handler);

        var result = await SpaceTrackGpTestData.Client(http).FetchAsync(Token).ConfigureAwait(false);

        Assert.AreEqual(OrbitalFetchDisposition.HttpStatusHalt, result.Disposition);
        Assert.AreEqual(status, result.HttpStatusCode);
        Assert.AreEqual(login ? 1 : 2, handler.Requests);
        Assert.IsNull(result.RawBytes);
    }

    [TestMethod]
    public async Task MissingSessionAndSensitivePayloadNeverYieldSnapshotBytes()
    {
        using var noSession = new HttpClient(new SpaceTrackGpTestData.Handler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnreadableContent() })));
        var refused = await SpaceTrackGpTestData.Client(noSession).FetchAsync(Token).ConfigureAwait(false);
        Assert.AreEqual("orbital.space-track-session-missing", refused.ReasonCode);
        Assert.IsNull(refused.RawBytes);

        var echoed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(SpaceTrackGpTestData.WideCsv())
            .Replace("ISS", SpaceTrackGpTestData.PasswordMarker, StringComparison.Ordinal));
        using var echo = new HttpClient(new SpaceTrackGpTestData.Handler((_, index, _) =>
            Task.FromResult(index == 1 ? SpaceTrackGpTestData.Session() : SpaceTrackGpTestData.Csv(echoed))));
        var sensitive = await SpaceTrackGpTestData.Client(echo).FetchAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(OrbitalFetchDisposition.AuthenticationHalt, sensitive.Disposition);
        Assert.AreEqual("orbital.space-track-sensitive-response", sensitive.ReasonCode);
        Assert.IsNull(sensitive.RawBytes);
        Assert.DoesNotContain(SpaceTrackGpTestData.PasswordMarker, sensitive.ToString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyTokenLengthCookieValuesCanTriggerSensitiveResponseHalt(bool echoedSession)
    {
        var raw = SpaceTrackGpTestData.WideCsv();
        if (echoedSession)
        {
            raw = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw)
                .Replace("ISS", SpaceTrackGpTestData.SessionMarker, StringComparison.Ordinal));
        }
        using var handler = new SpaceTrackGpTestData.Handler((_, index, _) =>
        {
            if (index == 2)
            {
                return Task.FromResult(SpaceTrackGpTestData.Csv(raw));
            }
            var login = SpaceTrackGpTestData.Session();
            login.Headers.Add("Set-Cookie", "aux=1; Path=/; Secure");
            return Task.FromResult(login);
        });
        using var http = new HttpClient(handler);

        var result = await SpaceTrackGpTestData.Client(http).FetchAsync(Token).ConfigureAwait(false);

        Assert.AreEqual(2, handler.Requests);
        if (echoedSession)
        {
            Assert.AreEqual(OrbitalFetchDisposition.AuthenticationHalt, result.Disposition);
            Assert.AreEqual("orbital.space-track-sensitive-response", result.ReasonCode);
            Assert.IsNull(result.RawBytes);
        }
        else
        {
            Assert.AreEqual(OrbitalFetchDisposition.Retrieved, result.Disposition);
            Assert.AreEqual(CelesTrakGpTestData.Sha256(raw), result.RawSha256);
        }
    }

    [TestMethod]
    public async Task LoginFailureInHttp200DoesNotUseAnAnonymousCookie()
    {
        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            Task.FromResult(SpaceTrackGpTestData.Session("""{"Login":"Failed"}""")));
        using var http = new HttpClient(handler);

        var result = await SpaceTrackGpTestData.Client(http).FetchAsync(Token).ConfigureAwait(false);

        Assert.AreEqual(OrbitalFetchDisposition.AuthenticationHalt, result.Disposition);
        Assert.AreEqual("orbital.space-track-login-rejected", result.ReasonCode);
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    public void SchedulerUsesStableOffBoundarySlotsAndRespectsDurableFloor()
    {
        var now = new DateTimeOffset(2026, 10, 19, 12, 2, 0, TimeSpan.Zero);
        var phase = TimeSpan.FromSeconds(39);
        var (slot, end) = SpaceTrackOrbitalRefreshService.NextPollWindow(now, null, phase);
        Assert.AreEqual(54, slot.Minute);
        Assert.AreEqual(12, slot.Hour);
        var floor = slot.AddHours(1).AddSeconds(37);
        Assert.AreEqual(floor, SpaceTrackOrbitalRefreshService.NextPollWindow(slot.AddSeconds(2), floor, phase).Due);
        Assert.AreEqual(55, end.Minute);
        Assert.AreEqual(slot.AddHours(1), SpaceTrackOrbitalRefreshService.NextPollWindow(end, null, phase).Due);
    }

    [TestMethod]
    public void EverySeededPhaseKeepsTheWholePollWindowAwayFromProviderBoundaries()
    {
        var hour = new DateTimeOffset(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);
        var minutes = new HashSet<int>();
        for (var seconds = 0; seconds < TimeSpan.FromMinutes(30).TotalSeconds; seconds++)
        {
            var phase = TimeSpan.FromSeconds(seconds);
            var (slot, end) = SpaceTrackOrbitalRefreshService.NextPollWindow(hour, null, phase);
            Assert.IsTrue(slot.Minute is >= 5 and <= 24 or >= 35 and <= 54, $"Phase {seconds}: {slot:HH:mm}.");
            Assert.IsLessThanOrEqualTo(slot.Minute <= 24 ? hour.AddMinutes(25) : hour.AddMinutes(55), end);
            Assert.AreEqual(slot.AddHours(1), SpaceTrackOrbitalRefreshService.NextPollWindow(hour, end, phase).Due);
            minutes.Add(slot.Minute);
        }
        Assert.HasCount(40, minutes);
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Refused HTTP content must never be read.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

internal static class SpaceTrackGpTestData
{
    // Fixture markers are never used with a network transport.
    internal const string IdentityMarker = "unit-test-form-marker-identity";
    internal const string PasswordMarker = "unit-test-form-marker-password";
    internal const string SessionMarker = "unit-test-cookie-marker";

    internal static SpaceTrackGpClient Client(HttpClient http, TimeProvider? clock = null) =>
        new(http, clock ?? TimeProvider.System, CelesTrakGpTestData.DefaultSettings,
            key => key == SpaceTrackGpSource.IdentityVariable ? IdentityMarker : PasswordMarker);

    internal static byte[] WideCsv() => Encoding.UTF8.GetBytes("""
        OBJECT_NAME,OBJECT_ID,EPOCH,MEAN_MOTION,ECCENTRICITY,INCLINATION,RA_OF_ASC_NODE,ARG_OF_PERICENTER,MEAN_ANOMALY,EPHEMERIS_TYPE,CLASSIFICATION_TYPE,NORAD_CAT_ID,ELEMENT_SET_NO,REV_AT_EPOCH,BSTAR,MEAN_MOTION_DOT,MEAN_MOTION_DDOT,OBJECT_TYPE,OPS_STATUS_CODE,GP_ID,CREATION_DATE
        ISS,1998-067A,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,25544,999,47001,0.00034,0.00016,0,PAYLOAD,+,1001,2026-10-19T12:00:20
        INACTIVE,1999-001A,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,123456,999,47001,0.00034,0.00016,0,PAYLOAD,-,1002,2026-10-19T12:00:20
        TEST R/B,1999-001B,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,123457,999,47001,0.00034,0.00016,0,ROCKET BODY,,1003,2026-10-19T12:00:20
        TEST DEB,1999-001C,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,123458,999,47001,0.00034,0.00016,0,DEBRIS,+,1004,2026-10-19T12:00:20
        NOT CLASSIFIED DEB,,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,123459,999,47001,0.00034,0.00016,0,UNKNOWN,,1005,2026-10-19T12:00:20
        STARLINK TEST,1999-001D,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,123460,999,47001,0.00034,0.00016,0,PAYLOAD,?,1006,2026-10-19T12:00:20
        ANALYST,,2026-10-19T12:00:00,15.5,0.00067,51.64,247,130,325,0,U,81001,999,47001,0.00034,0.00016,0,DEBRIS,,1007,2026-10-19T12:00:20
        """.ReplaceLineEndings("\n") + "\n");

    internal static HttpResponseMessage Session(string loginResponse = "\"\"")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(loginResponse, Encoding.UTF8, "application/json")
        };
        response.Headers.Add("Set-Cookie", "session=" + SessionMarker + "; Path=/; Secure; HttpOnly");
        return response;
    }

    internal static HttpResponseMessage Csv(byte[] raw, string contentType = "text/csv")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(raw) };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        response.Headers.ETag = new EntityTagHeaderValue("\"" + SessionMarker + "\"");
        return response;
    }

    internal sealed class Handler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        private int requests;
        public int Requests => Volatile.Read(ref requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, Interlocked.Increment(ref requests), cancellationToken);
    }
}
