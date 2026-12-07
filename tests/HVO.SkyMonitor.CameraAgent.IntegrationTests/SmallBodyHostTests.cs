using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class SmallBodyHostTests
{
    private const string StatusPath = "/api/v1/operations/small-bodies";
    private const string WatchlistPath = StatusPath + "/watchlist";

    [TestMethod]
    public async Task OptionalHostRegistersAQuietCatalogAndRequiresTheOwnerAsync()
    {
        var fixture = AssemblyHooks.Fixture;
        using var owner = fixture.CreateCameraAgentClient();
        owner.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, fixture.OwnerId);
        var status = await owner.GetFromJsonAsync<SmallBodyRefreshStatus>(PathUri(StatusPath)).ConfigureAwait(false);
        Assert.IsNotNull(status);
        Assert.IsFalse(status.Enabled);
        Assert.IsFalse(status.NetworkEnabled);
        Assert.IsNull(status.CurrentManifestSha256);
        Assert.IsNull(status.LastAttemptUtc);
        var html = await owner.GetStringAsync(PathUri("/operations/site")).ConfigureAwait(false);
        Assert.DoesNotContain("Show small-body predictions", html, StringComparison.Ordinal);

        using var unauthorized = fixture.CreateCameraAgentClient();
        using var response = await unauthorized.GetAsync(PathUri(WatchlistPath)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using var denied = await owner.PutAsJsonAsync(PathUri(WatchlistPath), new { }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains("small-body.antiforgery-invalid", await denied.Content.ReadAsStringAsync().ConfigureAwait(false), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task OwnerKeysCanReadAndReplaceTheOfflineWatchlistAsync()
    {
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(settings: new Dictionary<string, string?>
        {
            ["CameraAgent:" + SmallBodyOptions.SectionName + ":Enabled"] = "true"
        }).ConfigureAwait(false);
        using var reader = await KeyClientAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        using var writer = await KeyClientAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false);
        var original = await reader.GetFromJsonAsync<SmallBodyWatchlist>(PathUri(WatchlistPath)).ConfigureAwait(false);
        Assert.IsNotNull(original);
        Assert.IsEmpty(original.Targets);

        var replacement = new { expectedRevisionSha256 = original.RevisionSha256, targets = new[] { new { spkId = "20999999" } } };
        using var denied = await reader.PutAsJsonAsync(PathUri(WatchlistPath), replacement).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using var replaced = await writer.PutAsJsonAsync(PathUri(WatchlistPath), replacement).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, replaced.StatusCode, await replaced.Content.ReadAsStringAsync().ConfigureAwait(false));
        using var stale = await writer.PutAsJsonAsync(PathUri(WatchlistPath),
            new { expectedRevisionSha256 = original.RevisionSha256, targets = Array.Empty<SmallBodyWatchTarget>() }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);

        using var invalid = await writer.PutAsJsonAsync(PathUri(WatchlistPath),
            new { expectedRevisionSha256 = original.RevisionSha256, targets = new[] { new { spkId = "https://example.invalid" } } }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);

        using (var scope = fixture.CreateCameraAgentScope())
        {
            var automation = scope.ServiceProvider.GetRequiredService<ILocalAutomationStore>();
            var saved = await automation.SaveAsync(new(SmallBodyRefreshService.DefinitionId, "Small-body refresh", true,
                LocalAutomationTaskKind.SmallBodyEphemerisRefresh, SmallBodyRefreshService.TaskTarget, LocalAutomationTriggerKind.Periodic,
                604_800, 0, "s3-schedule", fixture.OwnerId, null), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Status, saved.ReasonCode);
        }

        using var refresh = new HttpRequestMessage(HttpMethod.Post, PathUri(StatusPath + "/refresh"))
        {
            Content = JsonContent.Create(new { reason = "Verify offline admission" })
        };
        refresh.Headers.Add("Idempotency-Key", "s3-refresh");
        using var command = await writer.SendAsync(refresh).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, command.StatusCode);
        Assert.Contains("small-body.acquisition-unavailable", await command.Content.ReadAsStringAsync().ConfigureAwait(false), StringComparison.Ordinal);
        using var resume = await writer.PostAsJsonAsync(PathUri(StatusPath + "/resume"),
            new { expectedHaltSinceUtc = DateTimeOffset.UnixEpoch }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, resume.StatusCode);

        var status = await reader.GetFromJsonAsync<SmallBodyRefreshStatus>(PathUri(StatusPath)).ConfigureAwait(false);
        Assert.IsNotNull(status);
        Assert.AreEqual(604_800, status.ScheduleIntervalSeconds);
        Assert.AreEqual("Offline", status.Reason);
        Assert.IsNull(status.LastAttemptUtc);
        Assert.AreEqual("20999999", status.PerObjectSummary.Single().SpkId);

        using var owner = fixture.CreateCameraAgentClient();
        owner.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, fixture.OwnerId);
        Assert.Contains("Show small-body predictions", await owner.GetStringAsync(PathUri("/operations/site")).ConfigureAwait(false), StringComparison.Ordinal);
        Assert.Contains("Offline", await owner.GetStringAsync(PathUri("/operations/software")).ConfigureAwait(false), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ManualRefreshQueuesOnceAndOwnerResumesTheExactProviderHaltAsync()
    {
        var provider = new HaltingProvider();
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(configureServices: services => services.AddSingleton<ISmallBodyAcquisitionClient>(provider),
            settings: new Dictionary<string, string?>
            {
                ["CameraAgent:" + SmallBodyOptions.SectionName + ":Enabled"] = "true",
                ["CameraAgent:" + SmallBodyOptions.SectionName + ":NetworkEnabled"] = "true",
                ["CameraAgent:" + SmallBodyOptions.SectionName + ":Watchlist:0:SpkId"] = "20999999"
            }).ConfigureAwait(false);
        using var writer = await KeyClientAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false);
        using var scope = fixture.CreateCameraAgentScope();
        var automation = scope.ServiceProvider.GetRequiredService<ILocalAutomationStore>();
        var saved = await automation.SaveAsync(new(SmallBodyRefreshService.DefinitionId, "Small-body refresh", true,
            LocalAutomationTaskKind.SmallBodyEphemerisRefresh, SmallBodyRefreshService.TaskTarget, LocalAutomationTriggerKind.Periodic,
            86_400, 0, "s3-live-schedule", fixture.OwnerId, null), CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(LocalAutomationCommandStatus.Applied, saved.Status, saved.ReasonCode);

        async Task<HttpResponseMessage> RequestRefreshAsync(string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, PathUri(StatusPath + "/refresh"))
            {
                Content = JsonContent.Create(new { reason = "Verify JPL refresh and provider halt" })
            };
            request.Headers.Add("Idempotency-Key", key);
            return await writer.SendAsync(request).ConfigureAwait(false);
        }

        using var queued = await RequestRefreshAsync("s3-live-refresh").ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Accepted, queued.StatusCode, await queued.Content.ReadAsStringAsync().ConfigureAwait(false));
        var runner = scope.ServiceProvider.GetServices<IHostedService>().OfType<LocalAutomationRunnerService>().Single();
        await runner.SweepAsync(CancellationToken.None).ConfigureAwait(false);

        await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await automation.GetStateAsync(settlement.Token).ConfigureAwait(false)).Definitions.Single()
            .LastRun?.CompletedAtUtc is null)
            await Task.Delay(20, settlement.Token).ConfigureAwait(false);
        var status = await writer.GetFromJsonAsync<SmallBodyRefreshStatus>(PathUri(StatusPath), settlement.Token).ConfigureAwait(false);
        Assert.IsNotNull(status?.ProviderHalt);

        using var repeated = await RequestRefreshAsync("s3-live-refresh").ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        using var wrong = await writer.PostAsJsonAsync(PathUri(StatusPath + "/resume"),
            new { expectedHaltSinceUtc = status.ProviderHalt.SinceUtc.AddSeconds(-1) }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, wrong.StatusCode);
        using var resumed = await writer.PostAsJsonAsync(PathUri(StatusPath + "/resume"),
            new { expectedHaltSinceUtc = status.ProviderHalt.SinceUtc }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, resumed.StatusCode, await resumed.Content.ReadAsStringAsync().ConfigureAwait(false));
        using var floor = await RequestRefreshAsync("s3-live-early").ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, floor.StatusCode);
        Assert.Contains("small-body.provider-floor", await floor.Content.ReadAsStringAsync().ConfigureAwait(false), StringComparison.Ordinal);
    }

    private sealed class HaltingProvider : ISmallBodyAcquisitionClient
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<SmallBodyAcquisitionResult> AcquireAsync(SmallBodyWatchTarget target,
            HVO.SkyMonitor.Astronomy.SmallBodies.SmallBodyObserverBinding observer, DateTimeOffset startUtc,
            CancellationToken cancellationToken)
        {
            Called.TrySetResult();
            return ValueTask.FromResult(new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.HttpFailure, 403));
        }
    }

    private static async Task<HttpClient> KeyClientAsync(CameraAgentIntegrationFixture fixture, ApiKeyAccessLevel access)
    {
        using var scope = fixture.CreateCameraAgentScope();
        var keys = scope.ServiceProvider.GetRequiredService<CameraAgentApiKeyStore>();
        var key = await keys.CreateAsync(fixture.OwnerId, $"small bodies {access}", access, CancellationToken.None).ConfigureAwait(false);
        var client = fixture.CreateCameraAgentClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key.Token!);
        return client;
    }

    private static Uri PathUri(string path) => new(path, UriKind.Relative);
}
