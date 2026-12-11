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
        var publicSnapshot = await PublishPublicAsync(publicStore, clock.GetUtcNow()).ConfigureAwait(false);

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
                return Task.FromResult(SpaceTrackGpTestData.Csv(raw, "application/csv"));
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
        var offline = (await reader.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot;
        Assert.AreEqual(manifest, offline?.Manifest.ManifestSha256);

        clock.Advance(TimeSpan.FromHours(11));
        var refreshed = await PublishPublicAsync(publicStore, clock.GetUtcNow().AddHours(-1)).ConfigureAwait(false);
        Assert.IsLessThanOrEqualTo(TimeSpan.FromHours(48), clock.GetUtcNow() - offline!.Manifest.MaximumEpochUtc!.Value);
        Assert.AreEqual(refreshed.Manifest.ManifestSha256,
            (await reader.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        publicStore.Dispose();
        Assert.AreEqual(manifest,
            (await reader.ReadExactAsync(manifest, Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    [DataRow(4, 5, "12:00:00", true)]
    [DataRow(5, 6, "12:00:00", false)]
    [DataRow(2, 1, "12:00:00", false)]
    [DataRow(2, 3, "13:00:00", false)]
    [DataRow(2, 3, "12:00:00", true)]
    public async Task PlanningComparesRetrievalAgeAndElementEpochSeparately(int privateAgeHours, int publicAgeHours,
        string publicEpoch, bool usePrivate)
    {
        var now = CelesTrakGpTestData.RetrievedUtc;
        var clock = new OrbitalElementsStoreTestData.Clock(now);
        var publicRoot = CreateRoot();
        using var publicStore = OrbitalElementsStoreTestData.Open(publicRoot, clock);
        var publicSnapshot = await PublishPublicAsync(publicStore, now.AddHours(-publicAgeHours), publicEpoch).ConfigureAwait(false);
        var publicReader = new OrbitalSnapshotReader(publicStore, true, NullLogger<OrbitalSnapshotReader>.Instance, clock);
        using var catalog = new SpaceTrackOrbitalCatalog(OptionsFor(publicRoot, CreatePrivateRoot(), staleAfterHours: 4),
            clock, NullLoggerFactory.Instance);
        var raw = SpaceTrackGpTestData.WideCsv();
        var privateRetrieved = CelesTrakGpTestData.Retrieved(raw, now.AddHours(-privateAgeHours), entityTag: null, lastModified: null);
        var privateSnapshot = CelesTrakGpNormalizer.CreateSpaceTrackCandidate(privateRetrieved).Snapshot!;
        var attempt = await OrbitalElementsStoreTestData.AdmitAsync(catalog.Store!).ConfigureAwait(false);
        await catalog.Store!.PublishAndActivateAsync(attempt, privateSnapshot, raw, Token).ConfigureAwait(false);

        var planning = new SpaceTrackPlanningSnapshotReader(catalog, publicReader, clock);
        var selected = await planning.ReadCurrentAsync(Token).ConfigureAwait(false);

        Assert.AreEqual((usePrivate ? privateSnapshot : publicSnapshot).Manifest.ManifestSha256,
            selected.Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    [DataRow("missing-config")]
    [DataRow("missing-raw-ingress")]
    [DataRow("relative")]
    [DataRow("missing-directory")]
    [DataRow("equal")]
    [DataRow("inside")]
    [DataRow("enclosing")]
    [DataRow("private-link")]
    [DataRow("private-ancestor-link")]
    [DataRow("capture-link")]
    [DataRow("capture-ancestor-link")]
    [DataRow("capture-link-cycle")]
    [DataRow("permissive-mode")]
    public async Task RefusedPrivateDirectoryStopsTheHostedWorkerWithoutWritingOrHidingPublicData(string refusal)
    {
        var sandbox = CreatePrivateRoot();
        var privateRoot = Path.Combine(sandbox, "private");
        var captureRoot = Path.Combine(sandbox, "capture");
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The production Space-Track store requires Linux file permissions.");
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(privateRoot, ownerOnly);
        Directory.CreateDirectory(captureRoot, ownerOnly);
        var alias = Path.Combine(sandbox, "alias");
        string? configuredPrivate = privateRoot;
        switch (refusal)
        {
            case "missing-config":
                configuredPrivate = null;
                break;
            case "missing-raw-ingress":
                captureRoot = string.Empty;
                break;
            case "relative":
                configuredPrivate = Path.GetRelativePath(Directory.GetCurrentDirectory(), privateRoot);
                break;
            case "missing-directory":
                configuredPrivate = Path.Combine(sandbox, "missing");
                break;
            case "equal":
                captureRoot = privateRoot;
                break;
            case "inside":
                captureRoot = sandbox;
                break;
            case "enclosing":
                captureRoot = Path.Combine(privateRoot, "capture");
                break;
            case "private-link":
                Directory.CreateSymbolicLink(alias, privateRoot);
                configuredPrivate = alias;
                break;
            case "private-ancestor-link":
                Directory.CreateDirectory(Path.Combine(privateRoot, "nested"), ownerOnly);
                Directory.CreateSymbolicLink(alias, privateRoot);
                configuredPrivate = Path.Combine(alias, "nested");
                break;
            case "capture-link":
                Directory.CreateSymbolicLink(alias, "private");
                captureRoot = alias;
                break;
            case "capture-ancestor-link":
                Directory.CreateSymbolicLink(alias, "private");
                Directory.CreateSymbolicLink(Path.Combine(sandbox, "chain"), "alias");
                captureRoot = Path.Combine(sandbox, "chain", "later-created-capture");
                break;
            case "capture-link-cycle":
                Directory.CreateSymbolicLink(alias, "alias");
                captureRoot = alias;
                break;
            case "permissive-mode":
                File.SetUnixFileMode(privateRoot, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                break;
            default:
                Assert.Fail($"Unknown refusal scenario: {refusal}");
                break;
        }
        var before = ReadLayout();
        var clock = new OrbitalElementsStoreTestData.Clock(CelesTrakGpTestData.RetrievedUtc);
        using var publicStore = OrbitalElementsStoreTestData.Open(CreateRoot(), clock);
        var publicSnapshot = await PublishPublicAsync(publicStore, clock.GetUtcNow()).ConfigureAwait(false);
        var publicReader = new OrbitalSnapshotReader(publicStore, true, NullLogger<OrbitalSnapshotReader>.Instance, clock);
        var options = OptionsFor(captureRoot, configuredPrivate);
        using var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance);
        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            throw new InvalidOperationException("A refused configuration must never reach the provider."));
        using var http = new HttpClient(handler);
        using var worker = new SpaceTrackOrbitalRefreshService(catalog, SpaceTrackGpTestData.Client(http, clock),
            Options.Create(options), clock, NullLoggerFactory.Instance, NullLogger<SpaceTrackOrbitalRefreshService>.Instance);

        await worker.StartAsync(Token).ConfigureAwait(false);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
        var planning = new SpaceTrackPlanningSnapshotReader(catalog, publicReader, clock);
        var selected = await planning.ReadCurrentAsync(Token).ConfigureAwait(false);

        Assert.IsNull(catalog.Store);
        Assert.IsNull(catalog.Reader);
        Assert.AreEqual(0, handler.Requests);
        CollectionAssert.AreEqual(before, ReadLayout());
        Assert.AreEqual(publicSnapshot.Manifest.ManifestSha256, selected.Snapshot?.Manifest.ManifestSha256);

        string[] ReadLayout() => Directory.EnumerateFileSystemEntries(sandbox, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }).Order(StringComparer.Ordinal).ToArray();
    }

    [TestMethod]
    public async Task PrivateStoreRefusesCopiedPublicDatabaseBeforeCreatingItsLayout()
    {
        var root = CreatePrivateRoot();
        var publicRoot = CreateRoot();
        var clock = new SignalingTimeProvider(CelesTrakGpTestData.RetrievedUtc);
        using var publicStore = OrbitalElementsStoreTestData.Open(publicRoot, clock);
        var snapshot = await PublishPublicAsync(publicStore, clock.GetUtcNow()).ConfigureAwait(false);
        Assert.AreEqual(0x48564F45L, OrbitalElementsStoreTestData.Scalar(publicRoot, "PRAGMA application_id;"));
        var database = Path.Combine(root, SqliteOrbitalElementsStore.DatabaseFileName);
        File.Copy(Path.Combine(publicRoot, SqliteOrbitalElementsStore.DatabaseFileName), database);
        var original = await File.ReadAllBytesAsync(database, Token).ConfigureAwait(false);
        var options = OptionsFor(publicRoot, root);
        using var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance);
        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            throw new InvalidOperationException("A foreign ledger must never reach the provider."));
        using var http = new HttpClient(handler);
        using var worker = new SpaceTrackOrbitalRefreshService(catalog, SpaceTrackGpTestData.Client(http, clock),
            Options.Create(options), clock, NullLoggerFactory.Instance, NullLogger<SpaceTrackOrbitalRefreshService>.Instance);

        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.Store!.InitializeAsync(Token).AsTask()).ConfigureAwait(false);
        await worker.StartAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(TimeSpan.FromMinutes(5), await clock.WaitForTimerAsync().ConfigureAwait(false));
        await worker.StopAsync(Token).ConfigureAwait(false);

        var publicReader = new OrbitalSnapshotReader(publicStore, true, NullLogger<OrbitalSnapshotReader>.Instance, clock);
        var planning = new SpaceTrackPlanningSnapshotReader(catalog, publicReader, clock);
        Assert.AreEqual(snapshot.Manifest.ManifestSha256,
            (await planning.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        Assert.AreEqual(0, handler.Requests);
        CollectionAssert.AreEqual(new[] { database }, Directory.GetFileSystemEntries(root));
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(database, Token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task PublicStoreRejectsPrivateManifestBeforeCreatingAnyFiles()
    {
        var root = CreateRoot();
        using var store = OrbitalElementsStoreTestData.Open(root, TimeProvider.System);
        var raw = SpaceTrackGpTestData.WideCsv();
        var fetched = CelesTrakGpTestData.Retrieved(raw, entityTag: null, lastModified: null);
        var snapshot = CelesTrakGpNormalizer.CreateSpaceTrackCandidate(fetched).Snapshot!;

        Assert.IsFalse(store.AcceptsSource(snapshot.Manifest));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.PublishAndActivateAsync(Guid.NewGuid().ToString("N"), snapshot, raw, Token).AsTask()).ConfigureAwait(false);
        Assert.IsFalse(Directory.Exists(root));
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

    [TestMethod]
    public async Task HostedAdmissionFailureConsumesTheSlotAndRecoversAtTheNextOne()
    {
        var hour = OrbitalElementsStoreTestData.Start;
        var clock = new SignalingTimeProvider(hour);
        var root = CreatePrivateRoot();
        var options = OptionsFor(CreateRoot(), root);
        using var catalog = new SpaceTrackOrbitalCatalog(options, clock, NullLoggerFactory.Instance);
        using var handler = new SpaceTrackGpTestData.Handler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        using var http = new HttpClient(handler);
        var logger = new OrbitalTestLogger<SpaceTrackOrbitalRefreshService>();
        using var worker = new SpaceTrackOrbitalRefreshService(catalog, SpaceTrackGpTestData.Client(http, clock),
            Options.Create(options), clock, NullLoggerFactory.Instance, logger);
        await catalog.Store!.InitializeAsync(Token).ConfigureAwait(false);
        OrbitalElementsStoreTestData.Execute(root, """
            CREATE TRIGGER fixture_admission_failure BEFORE INSERT ON orbital_attempts
            BEGIN SELECT RAISE(ABORT, 'fixture admission failure'); END;
            """);

        await worker.StartAsync(Token).ConfigureAwait(false);
        try
        {
            var firstWait = await clock.WaitForTimerAsync().ConfigureAwait(false);
            clock.Advance(firstWait);
            var nextWait = await clock.WaitForTimerAsync().ConfigureAwait(false);
            Assert.AreEqual(TimeSpan.FromHours(1), nextWait);
            Assert.Contains("Failed", logger.Rendered());
            var state = await catalog.Store.GetStateAsync(Token).ConfigureAwait(false);
            Assert.IsNull(state.LastAttemptUtc);
            Assert.IsNull(state.NextPermittedAttemptUtc);

            OrbitalElementsStoreTestData.Execute(root, "DROP TRIGGER fixture_admission_failure;");
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.AreEqual(0, handler.Requests);
            clock.Advance(nextWait - TimeSpan.FromSeconds(30));
            await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
            Assert.AreEqual(1, handler.Requests);
            Assert.AreEqual(429, (await catalog.Store.GetStateAsync(Token).ConfigureAwait(false)).Halt?.HttpStatusCode);
        }
        finally
        {
            await worker.StopAsync(Token).ConfigureAwait(false);
        }
    }

    private static OrbitalElementsRefreshJob Job(SpaceTrackOrbitalCatalog catalog, CameraAgentHostOptions options,
        TimeProvider clock, HttpClient http) =>
        new(catalog.Store!, SpaceTrackGpTestData.Client(http, clock), Options.Create(options), clock, telemetry: null,
            NullLogger<OrbitalElementsRefreshJob>.Instance, catalog.Reader, spaceTrack: true);

    private async Task<OrbitalSnapshot> PublishPublicAsync(SqliteOrbitalElementsStore store, DateTimeOffset retrieved,
        string epoch = "12:00:00")
    {
        var raw = CelesTrakGpTestData.Payload(CelesTrakGpTestData.RecordFor(25544, ("EPOCH", "2026-10-19T" + epoch)));
        var snapshot = CelesTrakGpNormalizer.CreateCandidate(CelesTrakGpTestData.Retrieved(raw, retrieved)).Snapshot!;
        var attempt = await OrbitalElementsStoreTestData.AdmitAsync(store).ConfigureAwait(false);
        await store.PublishAndActivateAsync(attempt, snapshot, raw, Token).ConfigureAwait(false);
        return snapshot;
    }

    private static CameraAgentHostOptions OptionsFor(string publicRoot, string? privateRoot, bool enabled = true,
        DateTimeOffset? resume = null, int staleAfterHours = 12) => new()
        {
            RawIngressRoot = publicRoot,
            OrbitalElements = new OrbitalElementsOptions
            {
                StaleAfterHours = staleAfterHours,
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
