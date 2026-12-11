using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloRetentionTests
{
    private static readonly string[] Issue2451Roles = ["AnnotatedPreview", "Combined", "Preview", "Calibrated", "raw"];
    private static readonly TimeSpan Issue2451LiveAge = new(days: 1, hours: 14, minutes: 22, seconds: 0);
    private static readonly string[] ExpectedSkipReasons =
        ["pin", "metadata-hold", "younger-than-maximum-age", "last-copy", "role-without-rule", "fence:pin"];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetentionReferenceQueriesSeekExactSourceVersionsAndAgreeOnSharedReferences(bool includeCapturePolicy)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (first, second, _) = await PublishSharedAsync(silo, token).ConfigureAwait(false);
        var all = await silo.Index.ReadRetentionReferencesAsync(token, includeCapturePolicy: includeCapturePolicy).ConfigureAwait(false);
        Assert.HasCount(5, all);
        var shared = all[first.Locator];
        CollectionAssert.AreEqual(new[] { first.Identity, second.Identity }, shared.Select(static reference => reference.Identity).ToArray());

        var exact = await silo.Index.ReadRetentionReferencesAsync(token, first.Locator, includeCapturePolicy).ConfigureAwait(false);
        Assert.HasCount(1, exact);
        CollectionAssert.AreEqual(SiloJson.Serialize(shared), SiloJson.Serialize(exact[first.Locator]));

        using var connection = await SiloSqlite.OpenAsync(silo.StateRoot.IndexDatabasePath, token).ConfigureAwait(false);
        foreach (var only in new[] { null, first.Locator })
        {
            using var command = SiloSqlite.CreateCommand(connection, null, "EXPLAIN QUERY PLAN " + SiloCatalogIndex.ReadRetentionReferencesSql,
                ("$store", first.Locator.StoreId), ("$bucket", first.Locator.Bucket), ("$key", only?.Key), ("$version", only?.VersionId),
                ("$capturePolicy", includeCapturePolicy));
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var plan = new List<(long Id, long Parent, string Detail)>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                plan.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(3)));
            var sources = Assert.ContainsSingle(plan.Where(static step => step.Detail is "CO-ROUTINE sources" or "MATERIALIZE sources"));
            var seek = Assert.ContainsSingle(plan.Where(step => step.Parent == sources.Id &&
                step.Detail.StartsWith("SEARCH source ", StringComparison.Ordinal)));
            TestContext.WriteLine($"{(only is null ? "Full store" : "Exact locator")}: {seek.Detail}");
            Assert.Contains("USING INDEX locators_version (store_id=? AND bucket=? AND key=? AND version_id=?)", seek.Detail,
                StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IncreasingMaximumAgeCanExplainEveryPreviewCandidateBeingSkipped(bool underPressure)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var store = new TestRemoval(silo.Local);
        var retention = Open(silo, store, Budget(() => Headroom(underPressure)));
        await PublishIssueProductsAsync(silo, "between-cutoffs", SiloHarness.Start, token).ConfigureAwait(false);
        silo.Clock.Advance(TimeSpan.FromHours(30));
        var now = silo.Clock.GetUtcNow();

        await retention.SetPolicyAsync(IssuePolicy(TimeSpan.FromDays(1)), token).ConfigureAwait(false);
        var dryRun = await retention.DryRunAsync(now, underPressure, [], token).ConfigureAwait(false);
        Assert.HasCount(5, dryRun.Where(static item => item.Decision == "expire-role"));

        await retention.SetPolicyAsync(IssuePolicy(Issue2451LiveAge), token).ConfigureAwait(false);
        SiloRetentionSweepDiagnostics? evaluation = null;
        Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true, NoHolds, null, token,
            reportEvaluation: item => evaluation = item).ConfigureAwait(false));
        Assert.AreEqual(0, store.Deletes);
        Assert.IsNotNull(evaluation);
        Assert.AreEqual(underPressure, evaluation.UnderPressure);
        Assert.AreEqual(0, evaluation.Eligible);
        Assert.AreEqual(5, evaluation.Skipped["younger-than-maximum-age"]);
        Assert.AreEqual(1, evaluation.Skipped["role-without-rule"]); // The group manifest.
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task PersistedPolicyDryRunAndLiveSweepAgreeOnExactVersions(bool underPressure, bool expireUnderPressure)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var store = new TestRemoval(silo.Local);
        var retention = Open(silo, store, Budget(() => Headroom(underPressure)));
        var boundary = await PublishIssueProductsAsync(silo, "at-cutoff", SiloHarness.Start, token).ConfigureAwait(false);
        var recent = await PublishIssueProductsAsync(silo, "inside-cutoff", SiloHarness.Start.AddHours(8), token).ConfigureAwait(false);
        silo.Clock.Advance(Issue2451LiveAge);
        var now = silo.Clock.GetUtcNow();
        var policy = IssuePolicy(Issue2451LiveAge, expireUnderPressure);
        await retention.SetPolicyAsync(policy, token).ConfigureAwait(false);
        var saved = await silo.Index.ReadRetentionPolicyAsync(token).ConfigureAwait(false);
        Assert.IsFalse(saved.ExpiryHeld);
        CollectionAssert.AreEqual(policy.Roles.ToArray(), saved.Roles.ToArray());

        var proposed = await retention.DryRunAsync(now, underPressure, [], token, proposed: policy).ConfigureAwait(false);
        var dryRun = await retention.DryRunAsync(now, underPressure, [], token).ConfigureAwait(false);
        CollectionAssert.AreEqual(proposed.Select(static item => (item.Locator, item.Decision)).ToArray(),
            dryRun.Select(static item => (item.Locator, item.Decision)).ToArray());
        var expected = underPressure && expireUnderPressure ? boundary.Concat(recent) : boundary;
        var candidates = dryRun.Where(static item => item.Decision == "expire-role").Select(static item => item.Locator).ToArray();
        CollectionAssert.AreEquivalent(expected.ToArray(), candidates);

        foreach (var locator in candidates)
        {
            SiloRetentionSweepDiagnostics? evaluation = null;
            Assert.AreEqual("deleted", await retention.SweepAsync(true, NoHolds, null, token,
                reportEvaluation: item => evaluation = item).ConfigureAwait(false));
            Assert.IsNotNull(evaluation);
            Assert.AreEqual(now, evaluation.AsOfUtc);
            Assert.AreEqual(underPressure, evaluation.UnderPressure);
            using var removed = await store.OpenVersionAsync(locator.Key, locator.VersionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloOpenStatus.NoSuchVersion, removed.Status);
        }

        Assert.AreEqual("no-eligible-versions", await SweepAsync(retention, token).ConfigureAwait(false));
        Assert.AreEqual(candidates.Length, store.Deletes);
        CollectionAssert.AreEqual(candidates, silo.JournalRecords().OfType<SiloExpiryIntentRecord>()
            .Select(static intent => intent.Targets.Single().Locator).ToArray());
        foreach (var locator in recent.Except(candidates))
        {
            using var retained = await store.OpenVersionAsync(locator.Key, locator.VersionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloOpenStatus.Found, retained.Status);
        }
    }

    [TestMethod]
    public async Task SoftPressureExpiresOnlyAuthorizedUnpinnedRolesWhileCaptureContinues()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var store = new TestRemoval(silo.Local);
        var physical = Healthy;
        var budget = new SiloDiskBudget(() => physical, SiloDiskBudget.GiB, 1, 1, SiloDiskBudget.GiB);
        var retention = Open(silo, store, budget);
        var pinned = await PublishIssueProductsAsync(silo, "pinned", SiloHarness.Start, token).ConfigureAwait(false);
        var other = await PublishIssueProductsAsync(silo, "other", SiloHarness.Start, token).ConfigureAwait(false);
        var pending = await silo.Index.ReadRoleAsync(new(SiloIdentityKind.Member, "other-raw", "1"), token).ConfigureAwait(false);
        Assert.IsNotNull(pending);
        // The bytes have reached the archive but no verified receipt or copy is in the catalog yet.
        var pendingReplica = silo.ReplicateToArchive(new(pending.Role.Kind, pending.Role.Id, pending.Role.Revision,
            pending.Sha256, pending.Length), other[^1]);
        var pin = new SiloRoleKey(SiloIdentityKind.Member, "pinned-raw", "1");
        await retention.SetPinAsync("pressure-pin", pin, true, "operator", token).ConfigureAwait(false);
        await retention.SetPolicyAsync(new(false, [new("raw", ExpireUnderPressure: true)]), token).ConfigureAwait(false);
        Assert.AreEqual("no-eligible-versions", await SweepAsync(retention, token).ConfigureAwait(false));

        var (thresholds, _, _) = budget.ReadCapacity();
        Assert.IsNotNull(thresholds);
        physical = physical with { AvailableBytes = (long)thresholds.PressureReclamationThresholdBytes - 4096 };
        SiloRetentionSweepDiagnostics? evaluation = null;
        Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true, NoHolds, null, token,
            reportEvaluation: item => evaluation = item).ConfigureAwait(false));
        Assert.IsNotNull(evaluation);
        Assert.IsTrue(evaluation.UnderPressure);
        Assert.AreEqual(1, evaluation.Skipped["last-copy"], "A pending archive copy confers no survivor authority.");
        Assert.AreEqual(1, evaluation.Skipped["pin"]);
        Assert.IsTrue(evaluation.Skipped["role-without-rule"] > 0);

        await retention.SetPolicyAsync(new(false, [new("raw", ExpireUnderPressure: true, AllowLastCopyExpiry: true)]), token)
            .ConfigureAwait(false);
        store.BeforeDelete = _ =>
        {
            Assert.IsNull(budget.AdmissionRelease);
            using var capture = budget.TryReserve(SiloSpacePurpose.Capture, 4096);
            Assert.IsNotNull(capture);
            return Task.CompletedTask;
        };
        Assert.AreEqual("deleted", await SweepAsync(retention, token).ConfigureAwait(false));
        Assert.AreEqual("no-eligible-versions", await SweepAsync(retention, token).ConfigureAwait(false));
        Assert.AreEqual(1, store.Deletes);
        foreach (var locator in pinned.Concat(other))
        {
            using var version = await store.OpenVersionAsync(locator.Key, locator.VersionId, token).ConfigureAwait(false);
            Assert.AreEqual(locator == other[^1] ? SiloOpenStatus.NoSuchVersion : SiloOpenStatus.Found, version.Status);
        }
        using var archived = await silo.Archive.OpenVersionAsync(pendingReplica.Locator.Key, pendingReplica.Locator.VersionId, token)
            .ConfigureAwait(false);
        Assert.AreEqual(SiloOpenStatus.Found, archived.Status);
    }

    [TestMethod]
    public async Task SweepCountsPlannerSkipsAndNewHoldsAtTheDeleteFence()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var store = new TestRemoval(silo.Local);
        var retention = Open(silo, store);
        await PublishIssueProductsAsync(silo, "held-products", SiloHarness.Start, token).ConfigureAwait(false);
        silo.Clock.Advance(Issue2451LiveAge);
        await retention.SetPolicyAsync(new(false,
        [
            new("Calibrated", TimeSpan.Zero, AllowLastCopyExpiry: true),
            new("Preview", TimeSpan.Zero, AllowLastCopyExpiry: true),
            new("Combined", TimeSpan.FromDays(2), AllowLastCopyExpiry: true),
            new("raw", TimeSpan.Zero),
            new("AnnotatedPreview", TimeSpan.Zero, AllowLastCopyExpiry: true)
        ]), token).ConfigureAwait(false);
        await retention.SetPinAsync("calibration-pin", new(SiloIdentityKind.Member, "held-products-Calibrated", "1"),
            true, "operator pin", token).ConfigureAwait(false);

        SiloRetentionHold metadata = new(SiloHoldKind.Recovery, "held-products-Preview", "1");
        SiloRetentionHold newPin = new(SiloHoldKind.ManualPin, "held-products-AnnotatedPreview", "1");
        var reads = 0;
        SiloRetentionSweepDiagnostics? evaluation = null;
        Assert.AreEqual("no-eligible-versions", await retention.SweepAsync(true,
            _ => ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>(reads++ == 0 ? [metadata] : [metadata, newPin]),
            null, token, reportEvaluation: item => evaluation = item).ConfigureAwait(false));

        Assert.AreEqual(0, store.Deletes);
        Assert.IsNull(SiloRetentionState.Read(silo.StateRoot.Root).Attempt);
        Assert.IsNotNull(evaluation);
        Assert.AreEqual(1, evaluation.Eligible);
        CollectionAssert.AreEquivalent(ExpectedSkipReasons, evaluation.Skipped.Keys.ToArray());
        Assert.IsTrue(evaluation.Skipped.Values.All(static count => count == 1));
    }

    [TestMethod]
    public async Task LiveWorkerLogsEvaluationChangesAndResumptionWithCurrentSkipCounts()
    {
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("silo-retention-log-");
        try
        {
            var clock = new SiloTestClock(SiloHarness.Start);
            var logger = new RetentionEvaluationLogger();
            var configuration = new ConfigurationManager { ["CameraAgent:RawIngressRoot"] = root.FullName };
            var bucket = SiloInfrastructureFixture.GetOrCreateBucket(root.FullName);
            var removal = new TestRemoval(bucket.Store);
            var capacity = new RetentionTestCapacity();
            var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(clock)
                .AddSingleton<IDeploymentLocationProtector, DataProtectionDeploymentLocationProtector>()
                .AddSingleton<ILogger<SiloRetentionWorker>>(logger).AddSiloTestInfrastructure(configuration)
                .AddSingleton(provider =>
                {
                    var settings = provider.GetRequiredService<SiloInstalledSettings>();
                    return new SiloInstalledStorage(settings, provider.GetRequiredService<IOptions<CameraAgentHostOptions>>(),
                        clock, null, null, new SiloInstalledStore(settings, removal, _ => ValueTask.FromResult(true)),
                        payloadSpool: null, capacity: capacity);
                });
            using var provider = services.BuildServiceProvider();
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
            await provider.GetRequiredService<RawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);

            var artifacts = provider.GetRequiredService<SiloArtifactStorage>();
            var worker = provider.GetRequiredService<SiloRetentionWorker>();
            var policy = new CameraAgentSiloRetentionPolicy(false, [new("raw", Issue2451LiveAge, false, true)]);
            await PublishProductAsync("first").ConfigureAwait(false);
            await worker.SetPolicyAsync(policy, token).ConfigureAwait(false);

            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            var record = Assert.ContainsSingle(logger.Evaluations);
            Assert.AreEqual(0, record["EligibleVersions"]);
            Assert.AreEqual(false, record["UnderPressure"]);
            Assert.AreEqual("role-without-rule=1, younger-than-maximum-age=1", record["SkippedVersionsByReason"]);

            await worker.SetPolicyAsync(policy with { ExpiryHeld = true }, token).ConfigureAwait(false);
            Assert.AreEqual("expiry-held", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(1, logger.Evaluations);
            await worker.SetPolicyAsync(policy, token).ConfigureAwait(false);
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(2, logger.Evaluations);
            Assert.AreEqual(record["SkippedVersionsByReason"], logger.Evaluations[^1]["SkippedVersionsByReason"]);

            await PublishProductAsync("second").ConfigureAwait(false);
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(2, logger.Evaluations, "Count-only drift should stay quiet.");

            capacity.AvailableBytes = 5 * SiloDiskBudget.GiB;
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(3, logger.Evaluations, "Pressure changed while eligibility and skip keys stayed the same.");
            Assert.AreEqual(true, logger.Evaluations[^1]["UnderPressure"]);
            Assert.AreEqual("role-without-rule=2, younger-than-maximum-age=2", logger.Evaluations[^1]["SkippedVersionsByReason"]);

            await worker.SetPolicyAsync(policy with { Roles = [new("raw", null, false, true)] }, token).ConfigureAwait(false);
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(4, logger.Evaluations, "The reason changed while pressure and eligibility stayed the same.");
            Assert.AreEqual("no-expiry-trigger=2, role-without-rule=2", logger.Evaluations[^1]["SkippedVersionsByReason"]);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => worker.RunAsync(cancelled.Token, reclaimSatelliteWork: false).AsTask())
                .ConfigureAwait(false);
            Assert.HasCount(4, logger.Evaluations);
            Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            Assert.HasCount(5, logger.Evaluations, "A cancelled sweep should reset evaluation logging.");

            await worker.SetPolicyAsync(policy with { Roles = [new("raw", TimeSpan.Zero, false, true)] }, token).ConfigureAwait(false);
            var storageLifecycle = StorageLifecycleLock.ForRoot(root.FullName);
            await storageLifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Assert.AreEqual("no-eligible-versions", await SweepWorkerAsync().ConfigureAwait(false));
            }
            finally
            {
                storageLifecycle.Release();
            }
            Assert.HasCount(6, logger.Evaluations);
            Assert.AreEqual(2, logger.Evaluations[^1]["EligibleVersions"]);
            Assert.AreEqual("fence:storage-lifecycle-busy=2, role-without-rule=2", logger.Evaluations[^1]["SkippedVersionsByReason"]);
            Assert.AreEqual(0, removal.Deletes);

            ValueTask<string> SweepWorkerAsync() => worker.RunAsync(token, reclaimSatelliteWork: false);

            async Task PublishProductAsync(string id)
            {
                var bytes = SiloDrafts.Bytes(id, 64);
                var draft = new SiloGroupDraft("product", $"log-product-{id}", "1", SiloHarness.Start, SiloHarness.Start.AddMinutes(-1),
                    SiloHarness.Start,
                    [SiloArtifactStorage.Member(Guid.NewGuid(), "1", "raw", SiloRetentionClass.Full, "application/octet-stream",
                        bytes.Length, SiloHash.Sha256(bytes))],
                    [], new([]));
                await artifacts.PublishAsync(draft, (_, readToken) => SiloArtifactStorage.OpenMemoryAsync(bytes, readToken), token)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class RetentionTestCapacity : IStorageCapacityProvider
    {
        public long AvailableBytes { get; set; } = 80 * SiloDiskBudget.GiB;

        public StorageCapacity GetCapacity(string path) => new(100 * SiloDiskBudget.GiB, AvailableBytes);
    }

    private sealed class RetentionEvaluationLogger : ILogger<SiloRetentionWorker>
    {
        public List<IReadOnlyDictionary<string, object?>> Evaluations { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information && eventId.Id == 7401 && state is IReadOnlyList<KeyValuePair<string, object?>> fields)
                Evaluations.Add(fields.ToDictionary(StringComparer.Ordinal));
        }
    }

    private static SiloRetentionPolicy IssuePolicy(TimeSpan maximumAge, bool expireUnderPressure = false) =>
        new(false, Issue2451Roles.Select(role => new SiloRoleRetention(role, maximumAge, expireUnderPressure, true)).ToArray());

    private static SiloPhysicalHeadroom Headroom(bool underPressure) =>
        underPressure ? Healthy with { AvailableBytes = 5 * SiloDiskBudget.GiB } : Healthy;

    private static async Task<IReadOnlyList<SiloExactLocator>> PublishIssueProductsAsync(
        SiloHarness silo, string group, DateTimeOffset published, CancellationToken token)
    {
        var members = Issue2451Roles.Select(role =>
        {
            var id = $"{group}-{role}";
            var display = role is "Preview" or "AnnotatedPreview";
            return SiloDrafts.Member(silo.Payloads, id, role, display ? SiloRetentionClass.Display : SiloRetentionClass.Full,
                display ? "image/jpeg" : "application/octet-stream", SiloDrafts.Bytes(id, 64));
        }).ToArray();
        var exposed = published.AddDays(-10);
        var outcome = await silo.PublishAsync(new("product", group, "1", published, exposed, exposed.AddSeconds(1),
            members, [], new([]))).ConfigureAwait(false);
        Assert.AreEqual("visible", outcome.CatalogState);
        var locators = new List<SiloExactLocator>(members.Length);
        foreach (var member in members)
        {
            var role = await silo.Index.ReadRoleAsync(new(SiloIdentityKind.Member, member.ArtifactId, member.ArtifactRevision), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(role);
            locators.Add(Assert.ContainsSingle(role.Locators).Locator);
        }
        return locators;
    }
}
