using System.Net;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Orbital;

[TestClass]
[TestCategory("Integration")]
[TestProperty("Area", "Orbital")]
public sealed class SpaceTrackRefreshIntegrationTests : OrbitalStoreTestBase
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task PrivatePublicationAndHaltSurviveRestartWithoutChangingPublicReads()
    {
        var raw = SpaceTrackGpTestData.WideCsv();
        var clock = new OrbitalElementsStoreTestData.Clock(CelesTrakGpTestData.RetrievedUtc);
        var publicRoot = CreateRoot();
        var privateRoot = CreatePrivateRoot();
        var options = OptionsFor(publicRoot, privateRoot);
        using var publicStore = OrbitalElementsStoreTestData.Open(publicRoot, clock);
        var publicReader = new OrbitalSnapshotReader(publicStore, true, NullLogger<OrbitalSnapshotReader>.Instance, clock);
        var publicRaw = CelesTrakGpTestData.ValidCsv();
        var publicSnapshot = CelesTrakGpNormalizer.CreateCandidate(CelesTrakGpTestData.Retrieved(publicRaw)).Snapshot!;
        var publicAttempt = await OrbitalElementsStoreTestData.AdmitAsync(publicStore).ConfigureAwait(false);
        await publicStore.PublishAndActivateAsync(publicAttempt, publicSnapshot, publicRaw, Token).ConfigureAwait(false);

        string manifest;
        using (var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance))
        {
            var planning = new SpaceTrackPlanningSnapshotReader(catalog, publicReader, clock);
            Assert.AreEqual(publicSnapshot.Manifest.ManifestSha256,
                (await planning.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
            using var handler = new SpaceTrackGpTestData.Handler((_, index, _) =>
            {
                if (index == 1)
                {
                    return Task.FromResult(SpaceTrackGpTestData.Session());
                }
                clock.Advance(TimeSpan.FromSeconds(20));
                return Task.FromResult(SpaceTrackGpTestData.Csv(raw));
            });
            using var http = new HttpClient(handler);
            var job = Job(catalog, options, clock, http);
            var execution = await job.ExecuteAsync("wide", OrbitalAttemptTrigger.Scheduled, clock.GetUtcNow(), Token)
                .ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationRunOutcome.Succeeded, execution.Outcome, execution.Detail);
            Assert.AreEqual(2, handler.Requests);
            var state = await catalog.Store!.GetStateAsync(Token).ConfigureAwait(false);
            manifest = state.CurrentManifestSha256!;
            Assert.IsNotNull(manifest);
            Assert.AreEqual(6, state.CurrentObjectCount);
            Assert.AreEqual(clock.GetUtcNow().AddHours(1), state.NextPermittedAttemptUtc);
            Assert.AreEqual(SpaceTrackGpSource.ProviderKey,
                OrbitalElementsStoreTestData.Scalar(privateRoot, "SELECT provider FROM orbital_provider_state;"));
            Assert.AreEqual(CelesTrakGpSource.ProviderKey,
                OrbitalElementsStoreTestData.Scalar(publicRoot, "SELECT provider FROM orbital_provider_state;"));
            Assert.HasCount(1, OrbitalElementsStoreTestData.Files(privateRoot, "raw"));
            Assert.IsTrue(File.Exists(Path.Combine(privateRoot, "raw", CelesTrakGpTestData.Sha256(raw) + ".csv")));
            Assert.AreEqual(manifest, (await planning.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
            Assert.AreEqual(OrbitalSnapshotUnavailableReason.UnknownIdentity,
                (await publicReader.ReadExactAsync(manifest, Token).ConfigureAwait(false)).UnavailableReason);

            var tooEarly = await job.ExecuteAsync("early", OrbitalAttemptTrigger.Scheduled, clock.GetUtcNow(), Token)
                .ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationRunOutcome.Skipped, tooEarly.Outcome, tooEarly.Detail);
            Assert.AreEqual(2, handler.Requests);
        }

        clock.Advance(TimeSpan.FromHours(2));
        using (var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance))
        {
            using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
            using var http = new HttpClient(handler);
            var job = Job(catalog, options, clock, http);
            var execution = await job.ExecuteAsync("refused", OrbitalAttemptTrigger.Scheduled, clock.GetUtcNow(), Token)
                .ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationRunOutcome.Failed, execution.Outcome, execution.Detail);
            Assert.AreEqual(1, handler.Requests);
        }

        using var restarted = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance);
        var denied = await restarted.Store!.TryBeginAttemptAsync("restart", OrbitalAttemptTrigger.Scheduled, Token).ConfigureAwait(false);
        Assert.AreEqual(OrbitalAdmissionStatus.Halted, denied.Status);
        Assert.AreEqual(429, denied.Halt?.HttpStatusCode);
        Assert.IsNull((await publicStore.GetStateAsync(Token).ConfigureAwait(false)).Halt);
        var reader = new SpaceTrackPlanningSnapshotReader(restarted, publicReader, clock);
        Assert.AreEqual(manifest, (await reader.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);

        clock.Advance(TimeSpan.FromHours(49));
        Assert.AreEqual(publicSnapshot.Manifest.ManifestSha256,
            (await reader.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        publicStore.Dispose();
        Assert.AreEqual(manifest,
            (await reader.ReadExactAsync(manifest, Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    public async Task CancelledAuthenticatedPollHoldsProviderAndDoesNotPublishOrQuarantineBytes()
    {
        var root = CreatePrivateRoot();
        var options = OptionsFor(CreateRoot(), root);
        var clock = new OrbitalElementsStoreTestData.Clock(CelesTrakGpTestData.RetrievedUtc);
        using var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new SpaceTrackGpTestData.Handler(async (_, index, token) =>
        {
            if (index == 1)
            {
                return SpaceTrackGpTestData.Session();
            }
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            throw new InvalidOperationException("Expected cancellation.");
        }));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var execution = Job(catalog, options, clock, http)
            .ExecuteAsync("cancelled", OrbitalAttemptTrigger.Scheduled, clock.GetUtcNow(), stop.Token).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => execution).ConfigureAwait(false);

        var state = await catalog.Store!.GetStateAsync(Token).ConfigureAwait(false);
        Assert.IsNotNull(state.Halt);
        Assert.Contains(SqliteOrbitalElementsStore.ProviderOutcomeUnknownReasonCode, state.Halt.Reason);
        Assert.IsNull(state.CurrentManifestSha256);
        Assert.IsEmpty(OrbitalElementsStoreTestData.Files(root, "raw"));
        Assert.IsEmpty(OrbitalElementsStoreTestData.Files(root, "quarantine"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostCompositionMakesNoRequestWhenDisabledOrCredentialsAreAbsent(bool enabled)
    {
        var root = CreatePrivateRoot();
        var options = OptionsFor(CreateRoot(), root, enabled);
        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            throw new InvalidOperationException("Provider I/O is forbidden in this configuration."));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptions<CameraAgentHostOptions>>(Options.Create(options));
        services.AddCameraAgentOrbitalElements();
        services.AddHttpClient(SpaceTrackGpSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddSingleton(provider => new SpaceTrackGpClient(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(SpaceTrackGpSource.HttpClientName),
            TimeProvider.System, CelesTrakGpTestData.DefaultSettings, _ => null));
        var provider = services.BuildServiceProvider();
        await using var lifetime = provider.ConfigureAwait(false);
        var hosted = provider.GetServices<IHostedService>().OfType<SpaceTrackOrbitalRefreshService>().Single();
        await hosted.StartAsync(Token).ConfigureAwait(false);
        await hosted.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);

        Assert.AreEqual(0, handler.Requests);
        Assert.IsFalse(File.Exists(Path.Combine(root, SqliteOrbitalElementsStore.DatabaseFileName)));
        Assert.IsInstanceOfType<OrbitalSnapshotReader>(provider.GetRequiredService<IOrbitalSnapshotReader>());
    }

    [TestMethod]
    public async Task HostedResumeRequiresTheExactHaltAndKeepsTheSettlementFloor()
    {
        var privateRoot = CreatePrivateRoot();
        var captureRoot = CreateRoot();
        var clock = new SignalingTimeProvider(CelesTrakGpTestData.RetrievedUtc);
        var options = OptionsFor(captureRoot, privateRoot);
        DateTimeOffset haltSince;
        using (var setup = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance))
        {
            var attempt = await OrbitalElementsStoreTestData.AdmitAsync(setup.Store!).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(20));
            await setup.Store!.RecordHaltAsync(attempt, 429, "fixture refusal", Token).ConfigureAwait(false);
            haltSince = (await setup.Store.GetStateAsync(Token).ConfigureAwait(false)).Halt!.SinceUtc;
        }

        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        using var http = new HttpClient(handler);
        var client = SpaceTrackGpTestData.Client(http, clock);

        var incorrect = OptionsFor(captureRoot, privateRoot, resume: haltSince.AddSeconds(-1));
        using (var catalog = new SpaceTrackOrbitalCatalog(incorrect, clock, NullLoggerFactory.Instance))
        using (var worker = Worker(catalog, incorrect))
        {
            await worker.StartAsync(Token).ConfigureAwait(false);
            await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
            Assert.AreEqual(0, handler.Requests);
            Assert.AreEqual(haltSince, (await catalog.Store!.GetStateAsync(Token).ConfigureAwait(false)).Halt?.SinceUtc);
        }

        var matched = OptionsFor(captureRoot, privateRoot, resume: haltSince);
        using var restarted = new SpaceTrackOrbitalCatalog(matched, clock, NullLoggerFactory.Instance);
        using var resumed = Worker(restarted, matched);
        await resumed.StartAsync(Token).ConfigureAwait(false);
        var wait = await clock.WaitForTimerAsync().ConfigureAwait(false);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromHours(1), wait);
        Assert.AreEqual(0, handler.Requests);
        Assert.IsNull((await restarted.Store!.GetStateAsync(Token).ConfigureAwait(false)).Halt);
        clock.Advance(wait);
        await resumed.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
        Assert.AreEqual(1, handler.Requests);
        Assert.AreEqual(403, (await restarted.Store.GetStateAsync(Token).ConfigureAwait(false)).Halt?.HttpStatusCode);

        SpaceTrackOrbitalRefreshService Worker(SpaceTrackOrbitalCatalog catalog, CameraAgentHostOptions hostOptions) =>
            new(catalog, client, Options.Create(hostOptions), clock, NullLoggerFactory.Instance,
                NullLogger<SpaceTrackOrbitalRefreshService>.Instance);
    }

    private static OrbitalElementsRefreshJob Job(SpaceTrackOrbitalCatalog catalog, CameraAgentHostOptions options,
        TimeProvider clock, HttpClient http) =>
        new(catalog.Store!, SpaceTrackGpTestData.Client(http, clock), Options.Create(options), clock, telemetry: null,
            NullLogger<OrbitalElementsRefreshJob>.Instance, catalog.Reader, spaceTrack: true);

    private static CameraAgentHostOptions OptionsFor(string publicRoot, string privateRoot, bool enabled = true,
        DateTimeOffset? resume = null) => new()
        {
            RawIngressRoot = publicRoot,
            OrbitalElements = new OrbitalElementsOptions
            {
                SpaceTrack = new SpaceTrackOrbitalElementsOptions
                {
                    Enabled = enabled,
                    PrivateStoreDirectory = privateRoot,
                    ResumeHaltSinceUtc = resume
                }
            }
        };

    private string CreatePrivateRoot()
    {
        var path = CreateRoot();
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        Assert.Inconclusive("The production Space-Track store requires Linux file permissions.");
        return path;
    }
}
