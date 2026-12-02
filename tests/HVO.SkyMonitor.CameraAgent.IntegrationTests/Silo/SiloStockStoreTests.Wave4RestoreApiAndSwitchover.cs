using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Security;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const long Wave4RestoreSwitchoverCacheBytes = 1536 * 1024;
    private const string Wave4RestoreSwitchoverRoute = SiloOperationsRoute + "/restore/";

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Wave4RestoreSwitchoverResumesMixedRolePagesAndRecoversAnExpiredLease()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        await WithWave4ArchiveAsync("off", async (lab, token) =>
        {
            var settings = lab.Configuration.AsEnumerable().Where(pair => pair.Value is not null).ToDictionary();
            settings["CameraAgent:Silo:RestoreCacheMaximumBytes"] = Wave4RestoreSwitchoverCacheBytes.ToString(CultureInfo.InvariantCulture);
            settings["CameraAgent:Silo:RestoreCacheMaximumAgeMinutes"] = "60";
            var clock = new ArchiveTestClock();
            var start = Wave4CaptureEpoch.AddHours(1);
            clock.Advance(start.AddHours(1) - clock.GetUtcNow());
            var request = new CameraAgentSiloRestoreRequest(new(FromUtc: start, ToUtc: start.AddMinutes(1)), PageSize: 1);
            Wave4RestoreSwitchoverGroup shared, firstRaw, secondRaw, first, second;
            CameraAgentSiloRestorePlan firstPlan, nextPlan;
            CameraAgentSiloRestoreCursor next;
            string ownerKey;
            long remoteBytes, reusedBytes;
            using (var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
            {
                await Wave4RestoreSwitchoverStartAsync(host, settings, lab.PrimaryState, clock).ConfigureAwait(false);
                using var scope = host.CreateCameraAgentScope();
                var services = scope.ServiceProvider;
                var storage = services.GetRequiredService<SiloInstalledStorage>();
                await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
                shared = await Wave4RestoreSwitchoverCaptureAsync(services, 0, token).ConfigureAwait(false);
                firstRaw = await Wave4RestoreSwitchoverCaptureAsync(services, 1, token).ConfigureAwait(false);
                secondRaw = await Wave4RestoreSwitchoverCaptureAsync(services, 2, token).ConfigureAwait(false);
                using var archive = lab.CreateWorker(services);
                await Wave4RestoreSwitchoverCatchUpAsync(lab, archive, storage, secondRaw.Id, token).ConfigureAwait(false);
                var remote = shared.Member("raw");
                var archiveLocator = Wave4RestoreSwitchoverArchiveLocator(lab, remote);
                await AssertWave4VersionAsync(lab.ArchiveReader, lab.ArchiveBucket, lab.Binding.BindingId,
                    new(archiveLocator, remote.Input.Sha256, remote.Bytes), token).ConfigureAwait(false);

                // Lose the exact local version only after proving its independent, receipted copy.
                var local = storage.Catalog.Stores.Local;
                Assert.IsTrue(await ((ISiloVersionRemoval)local).DeleteVersionAsync(remote.Local, token).ConfigureAwait(false));
                using (var missing = await local.OpenVersionAsync(remote.Local.Key, remote.Local.VersionId, token).ConfigureAwait(false))
                    Assert.AreEqual(SiloOpenStatus.NoSuchVersion, missing.Status);
                await Wave4RestoreSwitchoverRecordAsync(storage, new SiloAvailabilityRecord(SiloAvailabilityScope.Copy,
                    remote.Identity, SiloAvailabilityState.Missing, clock.GetUtcNow(), "exact-version-absent", remote.Local), token)
                    .ConfigureAwait(false);

                first = await Wave4RestoreSwitchoverProductsAsync(storage, firstRaw, shared, start, token).ConfigureAwait(false);
                second = await Wave4RestoreSwitchoverProductsAsync(storage, secondRaw, shared, start.AddSeconds(20), token).ConfigureAwait(false);
                ownerKey = (await services.GetRequiredService<CameraAgentApiKeyStore>()
                    .CreateAsync(host.OwnerId, "restore qualification", ApiKeyAccessLevel.ReadWrite, token).ConfigureAwait(false)).Token!;
                using var client = host.CreateCameraAgentClient();
                using (var anonymous = await client.PostAsJsonAsync(Wave4RestoreSwitchoverRoute + "plan", request, token).ConfigureAwait(false))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
                firstPlan = await Wave4RestoreSwitchoverPlanAsync(client, request, token).ConfigureAwait(false);
                var expected = first.Objects.Concat(firstRaw.Objects).Concat(shared.Objects).ToArray();

                var gets = 0;
                using var reads = Wave4RestoreSwitchoverObserveGets(lab.ArchiveEndpoint, archiveLocator,
                    () => Interlocked.Increment(ref gets));
                var page = await Wave4RestoreSwitchoverPageAsync(client, request, firstPlan, first, expected, archiveLocator, token)
                    .ConfigureAwait(false);
                Assert.IsFalse(page.Objects.Any(item => item.Reused));
                remoteBytes = page.Objects.Where(item => !item.Reused && item.Version?.StoreId == archiveLocator.StoreId)
                    .Sum(item => item.Bytes!.Value);
                Assert.AreEqual(remote.Bytes.LongLength, remoteBytes);
                Assert.AreEqual(1, Volatile.Read(ref gets), "The shared raw must be fetched once from the archive across batch and file reads.");
                var replay = await Wave4RestoreSwitchoverBatchAsync(client, request, firstPlan, token).ConfigureAwait(false);
                Assert.AreEqual("complete", replay.State);
                Assert.IsTrue(replay.Objects.All(item => item.Reused));
                reusedBytes = replay.Objects.Where(item => item.Reused).Sum(item => item.Bytes!.Value);
                Assert.AreEqual(firstPlan.OnlineBytes, reusedBytes);
                Assert.AreEqual(1, Volatile.Read(ref gets), "Replaying a cached page must not download its remote payload again.");
                Assert.IsNotNull(page.Next);
                next = page.Next;
                nextPlan = await Wave4RestoreSwitchoverPlanAsync(client, request with { Cursor = next }, token).ConfigureAwait(false);
            }

            using var successor = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
            await Wave4RestoreSwitchoverStartAsync(successor, settings, lab.PrimaryState, clock).ConfigureAwait(false);
            using var nextScope = successor.CreateCameraAgentScope();
            var resumed = nextScope.ServiceProvider.GetRequiredService<SiloInstalledStorage>();
            await resumed.VerifyReadinessAsync(token).ConfigureAwait(false);
            using var http = successor.CreateCameraAgentClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            var oldPage = await Wave4RestoreSwitchoverPlanAsync(http, request with { Cursor = firstPlan.Page }, token).ConfigureAwait(false);
            Assert.AreEqual(firstPlan.SelectionSha256, oldPage.SelectionSha256);
            Assert.AreEqual(next, oldPage.Next);
            var restarted = await Wave4RestoreSwitchoverBatchAsync(http, request, firstPlan, token).ConfigureAwait(false);
            Assert.AreEqual("complete", restarted.State);
            Assert.IsTrue(restarted.Objects.All(item => item.Reused), "The verified first page must survive the writer restart.");
            var plan = await Wave4RestoreSwitchoverPlanAsync(http, request with { Cursor = next }, token).ConfigureAwait(false);
            Assert.AreEqual(next, plan.Page);
            Assert.AreEqual(nextPlan.SelectionSha256, plan.SelectionSha256);
            var sharedArchive = Wave4RestoreSwitchoverArchiveLocator(lab, shared.Member("raw"));
            var last = await Wave4RestoreSwitchoverPageAsync(http, request, plan, second,
                [.. second.Objects, .. secondRaw.Objects, .. shared.Objects], sharedArchive, token).ConfigureAwait(false);
            Assert.IsNull(last.Next);
            CollectionAssert.AreEqual(new[] { first.Id, second.Id },
                oldPage.Publications.Concat(plan.Publications).Select(item => item.GroupId).ToArray());
            var uniqueBytes = new[] { shared, firstRaw, first, secondRaw, second }.SelectMany(group => group.Objects)
                .DistinctBy(item => item.Local).Sum(item => item.Bytes.LongLength);
            Assert.IsGreaterThan(Wave4RestoreSwitchoverCacheBytes, uniqueBytes);
            Assert.IsLessThanOrEqualTo(Wave4RestoreSwitchoverCacheBytes, resumed.RestoreCacheBytes);

            using var worker = lab.CreateWorker(nextScope.ServiceProvider);
            await Wave4RestoreSwitchoverDelayedAsync(lab, worker, resumed, clock, http, request, plan,
                second.Member("science"), token).ConfigureAwait(false);
            var sharedRaw = shared.Member("raw");
            await Wave4RestoreSwitchoverFileAsync(http, sharedRaw.File, sharedRaw.Bytes, token).ConfigureAwait(false);
            var refreshes = 0;
            using var readsAfterRestart = Wave4RestoreSwitchoverObserveGets(lab.ArchiveEndpoint, sharedArchive,
                () => Interlocked.Increment(ref refreshes));
            await Wave4RestoreSwitchoverFileAsync(http, sharedRaw.File, sharedRaw.Bytes, token).ConfigureAwait(false);
            Assert.AreEqual(0, Volatile.Read(ref refreshes));
            clock.Advance(TimeSpan.FromMinutes(61));
            await Wave4RestoreSwitchoverFileAsync(http, sharedRaw.File, sharedRaw.Bytes, token).ConfigureAwait(false);
            Assert.AreEqual(1, Volatile.Read(ref refreshes), "An expired archive payload must be fetched and verified again.");
            TestContext.WriteLine(FormattableString.Invariant(
                $"unique_selected_bytes={uniqueBytes} cache_cap_bytes={Wave4RestoreSwitchoverCacheBytes} first_batch_archive_bytes={remoteBytes} first_page_reused_bytes={reusedBytes}"));
            return true;
        }, deadline.Token).ConfigureAwait(false);
    }

    private static async Task Wave4RestoreSwitchoverDelayedAsync(Wave4ArchiveLab lab, SiloArchiveWorker worker, SiloInstalledStorage storage,
        ArchiveTestClock clock, HttpClient client, CameraAgentSiloRestoreRequest request, CameraAgentSiloRestorePlan plan,
        Wave4RestoreSwitchoverObject target, CancellationToken token)
    {
        // Stock replication preserves the original version. Register a separately verified, delayed version before
        // allowing the archive worker to receipt the online replica. Both versions contain the published bytes.
        var replica = Wave4RestoreSwitchoverArchiveLocator(lab, target);
        await WaitUntilAsync(async () => (await ReadArchiveVersionIdsAsync(lab.ArchiveAdmin, replica.Bucket, replica.Key, token)
            .ConfigureAwait(false)).Contains(replica.VersionId), token).ConfigureAwait(false);
        using var payload = new MemoryStream(target.Bytes);
        var put = new PutObjectRequest { BucketName = replica.Bucket, Key = replica.Key, InputStream = payload };
        put.Metadata.Add(SiloObjectHeaders.Sha256, target.Input.Sha256);
        put.Metadata.Add(SiloObjectHeaders.Binding, lab.Binding.BindingId);
        var delayed = replica with { VersionId = (await lab.ArchiveAdmin.PutObjectAsync(put, token).ConfigureAwait(false)).VersionId };
        Assert.AreNotEqual(replica.VersionId, delayed.VersionId);
        await AssertWave4VersionAsync(lab.ArchiveReader, lab.ArchiveBucket, lab.Binding.BindingId,
            new(delayed, target.Input.Sha256, target.Bytes), token).ConfigureAwait(false);
        await SetArchiveHoldAsync(lab.ArchiveAdmin, delayed.Bucket, delayed, ObjectLockLegalHoldStatus.On, token).ConfigureAwait(false);
        await Wave4RestoreSwitchoverRecordAsync(storage, new SiloCopyRecord(target.Identity, delayed, SiloStoreClass.Cold,
            SiloRetrieval.RestoreRequired, SiloArchiveStore.Custody, clock.GetUtcNow(), SiloFormats.ExactGetSha256), token).ConfigureAwait(false);
        await storage.Retention.SetPolicyAsync(new(false, [new("science", TimeSpan.Zero, true, false)]), token).ConfigureAwait(false);
        var lease = await storage.Retention.TryAcquireAsync([target.Local], TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.IsTrue(await storage.Retention.RevalidateAsync(lease, token).ConfigureAwait(false));
        Assert.AreEqual("no-eligible-versions", await storage.Retention.SweepAsync(true, NoCrashHolds, worker, token,
            select: locator => locator == target.Local).ConfigureAwait(false));
        await Wave4RestoreSwitchoverFileAsync(client, target.File, target.Bytes, token).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.IsFalse(await storage.Retention.RevalidateAsync(lease, token).ConfigureAwait(false));
        Assert.AreEqual("deleted", await storage.Retention.SweepAsync(true, NoCrashHolds, worker, token,
            select: locator => locator == target.Local).ConfigureAwait(false));
        using (var missing = await storage.Catalog.Stores.Local.OpenVersionAsync(target.Local.Key, target.Local.VersionId, token)
            .ConfigureAwait(false))
            Assert.AreEqual(SiloOpenStatus.NoSuchVersion, missing.Status);

        using var refused = await client.PostAsJsonAsync(Wave4RestoreSwitchoverRoute + "file",
            target.File, token).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        var reason = await refused.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        Assert.AreEqual("retrieval-required", reason.GetProperty("state").GetString());
        var incomplete = await Wave4RestoreSwitchoverBatchAsync(client, request, plan, token).ConfigureAwait(false);
        Assert.AreEqual("incomplete", incomplete.State);
        Assert.IsTrue(incomplete.AvailabilityChanged);
        Assert.IsNull(incomplete.Next);
        var waiting = incomplete.Objects.Single(item => item.Inputs.Contains(target.Input));
        Assert.AreEqual("retrieval-required", waiting.State);
        Assert.AreEqual(delayed.VersionId, waiting.Version?.VersionId);

        await Wave4RestoreSwitchoverCatchUpAsync(lab, worker, storage, plan.Publications.Single().GroupId, token).ConfigureAwait(false);
        var recovered = await Wave4RestoreSwitchoverBatchAsync(client, request, plan, token).ConfigureAwait(false);
        Assert.AreEqual("complete", recovered.State);
        Assert.IsTrue(recovered.AvailabilityChanged);
        var fetched = recovered.Objects.Single(item => item.Inputs.Contains(target.Input));
        Assert.AreEqual("verified", fetched.State);
        Assert.IsFalse(fetched.Reused);
        Assert.AreEqual((replica.StoreId, replica.Bucket, replica.Key, replica.VersionId),
            (fetched.Version?.StoreId, fetched.Version?.Bucket, fetched.Version?.Key, fetched.Version?.VersionId));
        await Wave4RestoreSwitchoverFileAsync(client, target.File, target.Bytes, token).ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Wave4RestoreSwitchoverDrainsOneWriterAndFencesItsStaleCredential()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The stock Silo writer fence requires Linux.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var root = Path.Combine(directory.Path, "writer");
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var keys = ArchiveKeys();
        var stock = BuildStockContainer(keys.Access, keys.Secret, "on");
        await using var lifetime = stock.ConfigureAwait(false);
        await stock.StartAsync(token).ConfigureAwait(false);
        var endpoint = Endpoint(stock);
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, keys.Access, keys.Secret);
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writerA = await CreateWriterAsync(stock, binding, token).ConfigureAwait(false);
        var writerB = await CreateWriterAsync(stock, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(admin, binding, writerA.Access, token).ConfigureAwait(false);
        var settingsA = InstalledSettings(binding, endpoint, writerA, Guid.NewGuid(), RandomHex(24));
        var settingsB = new Dictionary<string, string?>(settingsA)
        {
            ["CameraAgent:Silo:AccessKey"] = writerB.Access,
            ["CameraAgent:Silo:SecretKey"] = writerB.Secret
        };
        Wave4RestoreSwitchoverGroup first, draining;
        SiloWriterEvidence cutoff;
        using (var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
        {
            await Wave4RestoreSwitchoverStartAsync(host, settingsA, root, TimeProvider.System, runStorageWorker: true).ConfigureAwait(false);
            using var scope = host.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var storage = await Wave4RestoreSwitchoverReadyAsync(services, token).ConfigureAwait(false);
            await Wave4RestoreSwitchoverRefusedAsync(storage, settingsB, root, directory.Path, token).ConfigureAwait(false);
            var admissions = services.GetRequiredService<CaptureAdmissionCoordinator>();
            await admissions.InitializeAsync(token).ConfigureAwait(false);
            using var lifecycle = host.CreateCameraAgentClient();
            lifecycle.DefaultRequestHeaders.Add("X-HVO-Installation-Token", settingsA["LifecycleControl:Token"]);
            using var started = await lifecycle.PostAsJsonAsync(LifecyclePrefix + "/first-resume",
                new { FirstBootId = admissions.FirstBootPause!.Id, ExpectedVersion = admissions.Snapshot.Version }, token).ConfigureAwait(false);
            started.EnsureSuccessStatusCode();
            using (var admitted = await admissions.EnterAsync(token).ConfigureAwait(false))
            {
                first = await Wave4RestoreSwitchoverCaptureAsync(services, 1, token).ConfigureAwait(false);
                admitted.MarkPublished();
            }
            Task<CaptureControlCommandResult> pause;
            using (var inFlight = await admissions.EnterAsync(token).ConfigureAwait(false))
            {
                pause = admissions.PauseAsync("drain-a", admissions.Snapshot.Version, "handoff", null, token);
                await WaitUntilAsync(() => Task.FromResult(admissions.Snapshot.State == CaptureAdmissionState.PauseRequested), token)
                    .ConfigureAwait(false);
                Assert.IsFalse(pause.IsCompleted);
                draining = await Wave4RestoreSwitchoverCaptureAsync(services, 2, token).ConfigureAwait(false);
                inFlight.MarkPublished();
            }
            Assert.AreEqual(CaptureAdmissionState.Paused, (await pause.WaitAsync(token).ConfigureAwait(false)).State);
            cutoff = await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        }

        var fence = await admin.GetObjectMetadataAsync(binding.Bucket, CameraAgentSiloBinding.FenceKey, token).ConfigureAwait(false);
        using var replacement = new MemoryStream(SiloRuntimeProfile.Fence(instance, writerB.Access, DateTimeOffset.UtcNow, 1));
        await admin.PutObjectAsync(new PutObjectRequest
        {
            BucketName = binding.Bucket,
            Key = CameraAgentSiloBinding.FenceKey,
            InputStream = replacement,
            IfMatch = fence.ETag
        }, token).ConfigureAwait(false);
        using var successor = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
        await Wave4RestoreSwitchoverStartAsync(successor, settingsB, root, TimeProvider.System, runStorageWorker: true).ConfigureAwait(false);
        using var nextScope = successor.CreateCameraAgentScope();
        var next = nextScope.ServiceProvider;
        var promoted = await Wave4RestoreSwitchoverReadyAsync(next, token).ConfigureAwait(false);
        var inherited = await promoted.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        Assert.AreEqual(cutoff.Head, inherited.Head);
        Assert.AreEqual(cutoff.HeadSha256, inherited.HeadSha256);
        var priorHistory = await promoted.VerifyAsync(token).ConfigureAwait(false);
        Assert.AreEqual(inherited.Head, new SiloJournalPosition(priorHistory.Generation, priorHistory.Sequence));
        Assert.AreEqual((long)(first.Objects.Length + draining.Objects.Length), priorHistory.VerifiedRoles);
        var gate = next.GetRequiredService<CaptureAdmissionCoordinator>();
        await gate.InitializeAsync(token).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, gate.Snapshot.State);
        await Wave4RestoreSwitchoverRefusedAsync(promoted, settingsA, root, directory.Path, token).ConfigureAwait(false);
        var revoked = await stock.ExecAsync(["/bin/sh", "-ec",
            "export MC_HOST_fixture=\"http://${MINIO_ROOT_USER}:${MINIO_ROOT_PASSWORD}@127.0.0.1:9000\"; mcli admin accesskey rm fixture/ \"$1\"",
            "revoke", writerA.Access], token).ConfigureAwait(false);
        Assert.AreEqual(0L, revoked.ExitCode);
        await gate.ResumeAsync("start-b", gate.Snapshot.Version, "handoff", null, token).ConfigureAwait(false);
        Wave4RestoreSwitchoverGroup last;
        using (var admitted = await gate.EnterAsync(token).ConfigureAwait(false))
        {
            last = await Wave4RestoreSwitchoverCaptureAsync(next, 3, token).ConfigureAwait(false);
            admitted.MarkPublished();
        }
        var head = await promoted.State.ReadHeadAsync(token).ConfigureAwait(false);
        Assert.AreEqual(inherited.Head!.Value.Generation, head.Position!.Value.Generation);
        Assert.IsGreaterThan(inherited.Head.Value.Sequence, head.Position.Value.Sequence);
        using var stale = SiloS3ObjectStore.CreateClient(endpoint, writerA.Access, writerA.Secret);
        var headKey = SiloObjectNamespace.SegmentKey(head.Position.Value);
        using var attempted = new MemoryStream("stale writer"u8.ToArray());
        var denial = await Assert.ThrowsAsync<AmazonS3Exception>(() => stale.PutObjectAsync(new PutObjectRequest
        {
            BucketName = binding.Bucket,
            Key = headKey,
            InputStream = attempted
        }, token)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, denial.StatusCode);
        CollectionAssert.AreEqual(new[] { head.VersionId }, (await ReadArchiveVersionIdsAsync(admin, binding.Bucket, headKey, token)
            .ConfigureAwait(false)).ToArray());
        var history = await promoted.VerifyAsync(token).ConfigureAwait(false);
        Assert.AreEqual(head.Position.Value, new SiloJournalPosition(history.Generation, history.Sequence));
        Assert.AreEqual((long)(first.Objects.Length + draining.Objects.Length + last.Objects.Length), history.VerifiedRoles);
        Assert.AreEqual(0L, history.UnavailableRoles + history.ExpiredRoles + history.FailedRoles);
        var records = await ReadStockPublicationsAsync(promoted, token).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { first.Id, draining.Id, last.Id }, records.Select(record => record.GroupId).ToArray());
        CollectionAssert.AreEqual(new long?[] { 1, 2, 3 }, records.Select(record => record.Capture?.CaptureSequence).ToArray());
        foreach (var group in new[] { first, draining, last })
        {
            var reopened = await promoted.Catalog.ReopenAsync(group.Id, group.Revision, token).ConfigureAwait(false);
            Assert.IsTrue(reopened.Reopenable);
            CollectionAssert.AreEquivalent(group.Objects.Select(item => (item.Local, item.Input.Sha256)).ToArray(),
                reopened.Items.Select(item => (item.ServedFrom, item.Sha256)).ToArray());
            foreach (var item in group.Objects)
                await AssertWave4VersionAsync(admin, binding.Bucket, binding.BindingId, new(item.Local, item.Input.Sha256, item.Bytes), token)
                    .ConfigureAwait(false);
        }
    }

    private static async Task Wave4RestoreSwitchoverStartAsync(CameraAgentIntegrationFixture host, Dictionary<string, string?> settings,
        string root, TimeProvider clock, bool runStorageWorker = false)
    {
        await host.InitializeAsync(services =>
        {
            services.RemoveAll<IHostedService>();
            services.AddSingleton(clock);
            if (runStorageWorker) services.AddHostedService(provider => provider.GetRequiredService<SiloStorageWorker>());
        }, settings, root).ConfigureAwait(false);
        using var scope = host.CreateCameraAgentScope();
        ConfigureSiloLaneRecovery(scope.ServiceProvider);
    }

    private static async Task<SiloInstalledStorage> Wave4RestoreSwitchoverReadyAsync(IServiceProvider services, CancellationToken token)
    {
        await services.GetRequiredService<RawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
        var worker = services.GetRequiredService<SiloStorageWorker>();
        await WaitUntilAsync(() => Task.FromResult(worker.Status == "silo-ready"), token).ConfigureAwait(false);
        var health = await worker.CheckHealthAsync(new HealthCheckContext(), token).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Healthy, health.Status);
        Assert.AreEqual("silo-ready", health.Description);
        // Drive publications explicitly from here, after the production worker has authenticated the writer and recovered its head.
        await StopSiloStorageWorkerAsync(services, token).ConfigureAwait(false);
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        Assert.IsTrue(storage.BindingVerified);
        return storage;
    }

    private static async Task Wave4RestoreSwitchoverRefusedAsync(SiloInstalledStorage owner, Dictionary<string, string?> settings,
        string stateRoot, string scratch, CancellationToken token)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var installed = SiloInstalledSettings.Read(configuration.GetSection("CameraAgent:Silo"));
        var refusal = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var contender = new SiloInstalledStorage(installed,
                Options.Create(new CameraAgentHostOptions { RawIngressRoot = stateRoot }), TimeProvider.System);
        });
        Assert.Contains("already owns this Silo catalog State root", refusal.Message, StringComparison.Ordinal);
        // Even a process with its own directory and a valid stock access key must pass the store's writer fence.
        using var standby = new SiloInstalledStorage(installed, Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = Path.Combine(scratch, Guid.NewGuid().ToString("N"))
        }), TimeProvider.System);
        var denied = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => standby.VerifyReadinessAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("silo.installed-binding-refused", denied.Code);
        Assert.AreEqual(1, new[] { owner, standby }.Count(writer => writer.BindingVerified));
    }

    private static async Task<Wave4RestoreSwitchoverGroup> Wave4RestoreSwitchoverCaptureAsync(IServiceProvider services,
        int slot, CancellationToken token)
    {
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        var submission = Wave4Submission(slot, out var pixels);
        var config = await services.GetRequiredService<ICameraAgentConfigurationAccessor>().WaitForConfigurationAsync(token).ConfigureAwait(false);
        var accepted = await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false);
        Assert.IsNotNull(accepted);
        Assert.AreEqual(RawIngressOutcome.Committed, accepted.Outcome);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        var group = accepted.Manifest.Descriptor.Capture.CaptureId.ToString("N");
        return await Wave4RestoreSwitchoverReadGroupAsync(services.GetRequiredService<SiloInstalledStorage>(), group, Wave4RawRevision,
            new() { ["raw"] = pixels, ["raw-evidence"] = CaptureContractJson.Serialize(accepted.Manifest) }, token).ConfigureAwait(false);
    }

    private static async Task<Wave4RestoreSwitchoverGroup> Wave4RestoreSwitchoverProductsAsync(SiloInstalledStorage storage,
        Wave4RestoreSwitchoverGroup capture, Wave4RestoreSwitchoverGroup shared, DateTimeOffset utc, CancellationToken token)
    {
        var raw = capture.Member("raw");
        var bytes = new Dictionary<string, byte[]> { ["preview"] = raw.Bytes[..1024], ["science"] = raw.Bytes[..8192] };
        var members = bytes.Select(pair => SiloArtifactStorage.Member(Guid.NewGuid(), "1", pair.Key,
            pair.Key == "preview" ? SiloRetentionClass.Display : SiloRetentionClass.Full, "application/octet-stream",
            pair.Value.Length, SiloHash.Sha256(pair.Value))).ToArray();
        var dependencies = new[] { raw, shared.Member("raw") }.Select(item =>
            new SiloManifestDependency(item.Input.Id, item.Input.Revision, item.Input.Sha256, SiloDependencyKind.Compute, true)).ToArray();
        var group = "products-" + capture.Id;
        var draft = new SiloGroupDraft("processing-products", group, "1", utc, utc, utc.AddSeconds(1), members,
            dependencies, new([], RetentionCaptureId: capture.Id));
        await new SiloArtifactStorage(storage, TimeProvider.System).PublishAsync(draft,
            (member, ct) => SiloArtifactStorage.OpenMemoryAsync(bytes[member.Role], ct), token).ConfigureAwait(false);
        return await Wave4RestoreSwitchoverReadGroupAsync(storage, group, "1", bytes, token).ConfigureAwait(false);
    }

    private static async Task<Wave4RestoreSwitchoverGroup> Wave4RestoreSwitchoverReadGroupAsync(SiloInstalledStorage storage,
        string group, string revision, Dictionary<string, byte[]> original, CancellationToken token)
    {
        var role = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Manifest, group, revision), token).ConfigureAwait(false);
        Assert.IsNotNull(role?.AvailableAt);
        var bytes = await SiloVerifier.ReadExactMetadataAsync(storage.Catalog.Stores.Local, role.AvailableAt, token).ConfigureAwait(false);
        Assert.IsNotNull(bytes);
        Assert.AreEqual(role.Sha256, SiloHash.Sha256(bytes));
        var manifest = SiloJson.ReadManifest(bytes, group);
        Assert.AreEqual((group, revision), (manifest.GroupId, manifest.RevisionId));
        CollectionAssert.AreEquivalent(original.Keys.ToArray(), manifest.Members.Select(member => member.Role).ToArray());
        var objects = new List<Wave4RestoreSwitchoverObject> { new(new("manifest", group, revision, role.Sha256, "manifest", true), role.AvailableAt, bytes) };
        foreach (var member in manifest.Members)
        {
            var payload = original[member.Role];
            Assert.AreEqual(payload.LongLength, member.Length);
            Assert.AreEqual(SiloHash.Sha256(payload), member.Sha256);
            objects.Add(new(new("member", member.ArtifactId, member.ArtifactRevision, member.Sha256, member.Role, true), member.Locator, payload));
        }
        return new(group, revision, [.. objects]);
    }

    private static SiloExactLocator Wave4RestoreSwitchoverArchiveLocator(Wave4ArchiveLab lab, Wave4RestoreSwitchoverObject item) =>
        item.Local with { StoreId = lab.Configuration["CameraAgent:SiloArchive:StoreId"]!, Bucket = lab.ArchiveBucket };

    private static async Task Wave4RestoreSwitchoverRecordAsync(SiloInstalledStorage storage, SiloJournalRecord record, CancellationToken token)
    {
        await storage.ArchiveJournal.AppendAsync([record], Guid.NewGuid().ToString("N"), token).ConfigureAwait(false);
        await storage.Catalog.CatchUpAsync(await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false), null, token).ConfigureAwait(false);
    }

    private static async Task Wave4RestoreSwitchoverCatchUpAsync(Wave4ArchiveLab lab, SiloArchiveWorker worker,
        SiloInstalledStorage storage, string group, CancellationToken token)
    {
        await WaitUntilAsync(async () =>
        {
            lab.Clock.AdvanceRetry();
            var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreNotEqual("failed", status.State, status.Reason);
            return status is { State: "reachable", BacklogCount: 0 } && status.VerifiedCutoff?.GroupId == group;
        }, token).ConfigureAwait(false);
        await storage.Catalog.CatchUpAsync(await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false), null, token).ConfigureAwait(false);
    }

    private static ActivityListener Wave4RestoreSwitchoverObserveGets(Uri endpoint, SiloExactLocator locator, Action onGet)
    {
        var path = "/" + locator.Bucket + "/" + locator.Key;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("http.request.method") as string == "GET" &&
                    Uri.TryCreate(activity.GetTagItem("url.full") as string, UriKind.Absolute, out var uri) &&
                    uri.Authority == endpoint.Authority && uri.AbsolutePath == path)
                    onGet();
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static Task<CameraAgentSiloRestorePlan> Wave4RestoreSwitchoverPlanAsync(HttpClient client,
        CameraAgentSiloRestoreRequest request, CancellationToken token) =>
        Wave4RestoreSwitchoverPostAsync<CameraAgentSiloRestorePlan>(client, "plan", request, token);

    private static Task<CameraAgentSiloRestoreResult> Wave4RestoreSwitchoverBatchAsync(HttpClient client, CameraAgentSiloRestoreRequest request,
        CameraAgentSiloRestorePlan plan, CancellationToken token) =>
        Wave4RestoreSwitchoverPostAsync<CameraAgentSiloRestoreResult>(client, "batch",
            new CameraAgentSiloRestoreBatch(request with { Cursor = plan.Page }, plan.SelectionSha256, plan.AvailabilitySha256), token);

    private static async Task<T> Wave4RestoreSwitchoverPostAsync<T>(HttpClient client, string action, object request, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(Wave4RestoreSwitchoverRoute + action, request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<T>(token).ConfigureAwait(false);
        Assert.IsNotNull(result);
        return result;
    }

    private static async Task<CameraAgentSiloRestoreResult> Wave4RestoreSwitchoverPageAsync(HttpClient client, CameraAgentSiloRestoreRequest request,
        CameraAgentSiloRestorePlan plan, Wave4RestoreSwitchoverGroup root, Wave4RestoreSwitchoverObject[] expected, SiloExactLocator remote,
        CancellationToken token)
    {
        Assert.AreEqual("available", plan.SelectionState);
        Assert.AreEqual(root.Id, plan.Publications.Single().GroupId);
        Assert.AreEqual(root.Revision, plan.Publications.Single().RevisionId);
        Assert.AreEqual(expected.Sum(item => item.Bytes.LongLength), plan.OnlineBytes);
        var inputs = expected.Select(item => item.Input).ToArray();
        CollectionAssert.AreEquivalent(inputs, plan.Objects.SelectMany(item => item.Inputs).ToArray());
        var result = await Wave4RestoreSwitchoverBatchAsync(client, request, plan, token).ConfigureAwait(false);
        Assert.AreEqual("complete", result.State);
        Assert.AreEqual(plan.Next, result.Next);
        CollectionAssert.AreEquivalent(inputs, result.Objects.SelectMany(item => item.Inputs).ToArray());
        foreach (var item in expected)
        {
            var planned = plan.Objects.Single(output => output.Inputs.Contains(item.Input));
            var verified = result.Objects.Single(output => output.Inputs.Contains(item.Input));
            Assert.AreEqual("transfer-ready", planned.State);
            Assert.AreEqual(planned.Version, verified.Version);
            var locator = item.Local.Key == remote.Key ? remote : item.Local;
            Assert.AreEqual("verified", verified.State);
            Assert.AreEqual(item.Bytes.LongLength, verified.Bytes);
            Assert.AreEqual((locator.StoreId, locator.Bucket, locator.Key, locator.VersionId),
                (verified.Version?.StoreId, verified.Version?.Bucket, verified.Version?.Key, verified.Version?.VersionId));
            var file = new CameraAgentSiloRestoreFile(verified.Inputs.Single(input => input == item.Input), verified.Bytes!.Value);
            await Wave4RestoreSwitchoverFileAsync(client, file, item.Bytes, token).ConfigureAwait(false);
        }
        return result;
    }

    private static async Task Wave4RestoreSwitchoverFileAsync(HttpClient client, CameraAgentSiloRestoreFile file, byte[] expected, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(Wave4RestoreSwitchoverRoute + "file", file, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(file.Input.Sha256, response.Headers.GetValues("X-HVO-Content-Sha256").Single());
        var downloaded = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        Assert.AreEqual(file.Bytes, downloaded.LongLength);
        Assert.AreEqual(file.Input.Sha256, SiloHash.Sha256(downloaded));
        CollectionAssert.AreEqual(expected, downloaded);
    }

    private sealed record Wave4RestoreSwitchoverObject(CameraAgentSiloRestoreInput Input, SiloExactLocator Local, byte[] Bytes)
    {
        internal CameraAgentSiloRestoreFile File => new(Input, Bytes.LongLength);

        internal SiloObjectIdentity Identity => new(Input.Kind == "member" ? SiloIdentityKind.Member : SiloIdentityKind.Manifest,
            Input.Id, Input.Revision, Input.Sha256, Bytes.LongLength);
    }

    private sealed record Wave4RestoreSwitchoverGroup(string Id, string Revision, Wave4RestoreSwitchoverObject[] Objects)
    {
        internal Wave4RestoreSwitchoverObject Member(string role) => Objects.Single(item => item.Input.Role == role);
    }
}
