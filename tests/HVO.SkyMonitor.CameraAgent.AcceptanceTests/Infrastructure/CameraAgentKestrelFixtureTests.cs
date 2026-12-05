using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

[TestClass]
[TestCategory("Unit")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CameraAgentKestrelFixtureTests
{
    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.OK)]
    public async Task WaitForHealthReturnsLatestResponseWithDiagnostics(HttpStatusCode eventualStatus)
    {
        using var handler = new HealthHandler(eventualStatus);
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost") };

        using var response = await CameraAgentKestrelFixture.WaitForHealthAsync(client, TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);

        Assert.AreEqual(eventualStatus, response.StatusCode);
        Assert.IsGreaterThan(1, handler.Requests);
        Assert.AreEqual(FormattableString.Invariant($"health response {handler.Requests}"),
            await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private sealed class HealthHandler(HttpStatusCode eventualStatus) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            return Task.FromResult(new HttpResponseMessage(Requests == 1 ? HttpStatusCode.ServiceUnavailable : eventualStatus)
            {
                Content = new StringContent(FormattableString.Invariant($"health response {Requests}"))
            });
        }
    }
}
