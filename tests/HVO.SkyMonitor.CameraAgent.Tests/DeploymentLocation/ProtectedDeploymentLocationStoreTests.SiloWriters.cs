using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Tests.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution.DurableCaptureDistributionTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.DeploymentLocation;

public sealed partial class ProtectedDeploymentLocationStoreTests
{
    [TestMethod]
    public async Task OptionalSnapshotWritersPreserveStrictSiloProofAcrossReopen()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var fixture = CreateFixture(new());
        var (settings, installed) = await SiloRawEvidenceRecoveryTests.CreateRecoverySiloAsync().ConfigureAwait(false);
        var backend = (SiloTestStore)installed.Store;
        var seed = VerificationSiloSeed(fixture);
        DeploymentLocationSnapshot active;
        var firstSmallBody = SmallBodyTestData.Snapshot().Manifest.ManifestSha256;
        var secondSmallBody = SmallBodyTestData.Snapshot(2).Manifest.ManifestSha256;
        using (var silo = CreateVerificationSilo(fixture, settings, installed))
        using (var locations = CreateVerificationLocations(fixture, silo))
        using (var smallBodies = new SmallBodySnapshotStore(fixture.Root, clock: fixture.Time))
        {
            await silo.VerifyReadinessAsync(token).ConfigureAwait(false);
            active = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
            var loader = CreateSiloVerificationLoader(locations, seed, stopping: token, rawRoot: fixture.Root, clock: fixture.Time);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

            var first = CreateMeteorStore(fixture, "identity-only");
            await first.StartAsync(token).ConfigureAwait(false);
            Assert.IsNull(first.Status.ImportFailure);
            Assert.AreEqual(firstSmallBody, (await SmallBodyTestData.ImportAsync(smallBodies).ConfigureAwait(false)).Manifest.ManifestSha256);

            var replacement = CreateMeteorStore(fixture, "annual-2027");
            await replacement.StartAsync(token).ConfigureAwait(false);
            Assert.IsNull(replacement.Status.ImportFailure);
            Assert.AreNotEqual(first.Status.Active.RawSha256, replacement.Status.Active.RawSha256);
            Assert.AreEqual(secondSmallBody, (await SmallBodyTestData.ImportAsync(smallBodies, 2).ConfigureAwait(false)).Manifest.ManifestSha256);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

            var pointer = Path.Combine(fixture.Root, ".meteor-showers", "current.json");
            var priorPointer = await File.ReadAllBytesAsync(pointer, token).ConfigureAwait(false);
            var next = CreateMeteorStore(fixture, "annual-dual", phase =>
            {
                Assert.AreEqual(PublicationPhase.FileFlushed, phase);
                throw new IOException("Controlled meteor pointer interruption before rename.");
            });
            await next.StartAsync(token).ConfigureAwait(false);
            Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.WriteFailed, next.Status.ImportFailure);
            Assert.AreEqual(replacement.Status.Active.RawSha256, next.Status.Active.RawSha256);
            CollectionAssert.AreEqual(priorPointer, await File.ReadAllBytesAsync(pointer, token).ConfigureAwait(false));
            CollectionAssert.AreEqual(
                await File.ReadAllBytesAsync(MeteorShowerSnapshotStoreTests.Fixture("annual-dual"), token).ConfigureAwait(false),
                await File.ReadAllBytesAsync(Path.Combine(fixture.Root, ".meteor-showers", "snapshot-0.json"), token).ConfigureAwait(false));

            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
            Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        }

        using var reopenedSilo = CreateVerificationSilo(fixture, settings,
            new SiloInstalledStore(settings, backend, static _ => ValueTask.FromResult(true)));
        await reopenedSilo.VerifyReadinessAsync(token).ConfigureAwait(false);
        using var reopened = CreateVerificationLocations(fixture, reopenedSilo);
        var reopenedLoader = CreateSiloVerificationLoader(reopened, seed, stopping: token, rawRoot: fixture.Root, clock: fixture.Time);
        await RequireQueuedSiloProofAsync(reopenedLoader).ConfigureAwait(false);
        await reopenedLoader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(reopenedLoader, active).ConfigureAwait(false);

        var reopenedMeteor = CreateMeteorStore(fixture);
        await reopenedMeteor.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(MeteorShowerSnapshotStoreTests.Digest(MeteorShowerSnapshotStoreTests.Fixture("annual-2027")),
            reopenedMeteor.Status.Active.RawSha256);
        using var reopenedSmallBodies = new SmallBodySnapshotStore(fixture.Root, clock: fixture.Time);
        await reopenedSmallBodies.InitializeAsync(token).ConfigureAwait(false);
        Assert.AreEqual(secondSmallBody, (await reopenedSmallBodies.ReadCurrentAsync(token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);

        // The cold proof just completed on this loader. Let its retry floor elapse before staging an edit.
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        await RecordPendingManualEditAsync(reopened, active, active.LatitudeDegrees + 1, "optional-writers").ConfigureAwait(false);
        Assert.AreEqual(active, reopened.Active);
        await RequireQueuedSiloProofAsync(reopenedLoader).ConfigureAwait(false);
        await reopenedLoader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
        Assert.IsFalse(reopenedLoader.RetainedIntegrityRecoveryRequired);
        Assert.IsTrue(reopened.Manual.Override!.PendingRestart);
        await AssertVerifiedLocationAsync(reopenedLoader, active).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task SiloSmallBodyPointerRollbackPreservesProofOnlyForAnExplainedOutcome(bool previouslyPublished, bool foreignAfterRename)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var fixture = CreateFixture(new());
        var (settings, installed) = await SiloRawEvidenceRecoveryTests.CreateRecoverySiloAsync().ConfigureAwait(false);
        using var silo = CreateVerificationSilo(fixture, settings, installed);
        await silo.VerifyReadinessAsync(token).ConfigureAwait(false);
        var seed = VerificationSiloSeed(fixture);
        using var locations = CreateVerificationLocations(fixture, silo);
        var active = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(locations, seed, stopping: token, rawRoot: fixture.Root, clock: fixture.Time);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

        using var smallBodies = new SmallBodySnapshotStore(fixture.Root, clock: fixture.Time);
        var pointer = Path.Combine(fixture.Root, SmallBodySnapshotStore.DirectoryName, SmallBodySnapshotStore.PointerFile);
        byte[]? priorPointer = null;
        if (previouslyPublished)
        {
            await SmallBodyTestData.ImportAsync(smallBodies).ConfigureAwait(false);
            priorPointer = await File.ReadAllBytesAsync(pointer, token).ConfigureAwait(false);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        }

        smallBodies.ObservePublication = (file, phase) =>
        {
            if (file != SmallBodySnapshotStore.PointerFile || phase != PublicationPhase.Renamed) return;
            if (foreignAfterRename) File.WriteAllText(pointer, "{}");
            throw new IOException("Controlled small-body interruption before directory sync.");
        };
        if (foreignAfterRename)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SmallBodyTestData.ImportAsync(smallBodies, 2).AsTask()).ConfigureAwait(false);
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
            Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            Assert.AreEqual("{}", await File.ReadAllTextAsync(pointer, token).ConfigureAwait(false));
            return;
        }

        await Assert.ThrowsExactlyAsync<IOException>(() => SmallBodyTestData.ImportAsync(smallBodies, 2).AsTask()).ConfigureAwait(false);
        if (priorPointer is null)
            Assert.IsFalse(File.Exists(pointer));
        else
            CollectionAssert.AreEqual(priorPointer, await File.ReadAllBytesAsync(pointer, token).ConfigureAwait(false));

        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
        Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        using var restarted = new SmallBodySnapshotStore(fixture.Root, clock: fixture.Time);
        await restarted.InitializeAsync(token).ConfigureAwait(false);
        var current = await restarted.ReadCurrentAsync(token).ConfigureAwait(false);
        if (previouslyPublished)
            Assert.AreEqual(SmallBodyTestData.Snapshot().Manifest.ManifestSha256, current.Snapshot?.Manifest.ManifestSha256);
        else
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.NoActiveSnapshot, current.Reason);
    }

    [TestMethod]
    public async Task SiloMeteorImportCannotRestoreAnExpectedDigestOverUnexplainedSlotBytes()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var fixture = CreateFixture(new());
        var (settings, installed) = await SiloRawEvidenceRecoveryTests.CreateRecoverySiloAsync().ConfigureAwait(false);
        using var silo = CreateVerificationSilo(fixture, settings, installed);
        await silo.VerifyReadinessAsync(token).ConfigureAwait(false);
        var seed = VerificationSiloSeed(fixture);
        using var locations = CreateVerificationLocations(fixture, silo);
        var active = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(locations, seed, stopping: token, rawRoot: fixture.Root, clock: fixture.Time);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

        await CreateMeteorStore(fixture, "identity-only").StartAsync(token).ConfigureAwait(false);
        var replacement = CreateMeteorStore(fixture, "annual-2027");
        await replacement.StartAsync(token).ConfigureAwait(false);
        Assert.IsNull(replacement.Status.ImportFailure);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

        var slot = Path.Combine(fixture.Root, ".meteor-showers", "snapshot-0.json");
        var foreign = "{}"u8.ToArray();
        await File.WriteAllBytesAsync(slot, foreign, token).ConfigureAwait(false);
        var refused = CreateMeteorStore(fixture, "identity-only");
        await refused.StartAsync(token).ConfigureAwait(false);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.WriteFailed, refused.Status.ImportFailure);
        Assert.AreEqual(replacement.Status.Active.RawSha256, refused.Status.Active.RawSha256);
        CollectionAssert.AreEqual(foreign, await File.ReadAllBytesAsync(slot, token).ConfigureAwait(false));
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        CollectionAssert.AreEqual(foreign, await File.ReadAllBytesAsync(slot, token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task SettledSiloRetentionAndRestoreCacheLeasePreserveStrictProofAcrossReopen()
    {
        var token = CancellationToken.None;
        using var fixture = CreateFixture(new());
        var (settings, installed) = await SiloRawEvidenceRecoveryTests.CreateRecoverySiloAsync().ConfigureAwait(false);
        var backend = (SiloTestStore)installed.Store;
        using var silo = CreateVerificationSilo(fixture, settings, installed);
        await silo.VerifyReadinessAsync(token).ConfigureAwait(false);
        var seed = VerificationSiloSeed(fixture);
        DeploymentLocationSnapshot active;
        var statePath = silo.PhysicalState.Resolve("retention-v1.json");
        using (var locations = CreateVerificationLocations(fixture, silo))
        using (var ingress = CreateVerificationIngress(fixture, silo, settings, new NullRawIngressFaultInjector()))
        {
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            active = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
            var loader = CreateSiloVerificationLoader(locations, seed, rawRoot: fixture.Root, clock: fixture.Time);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
            var running = fixture.Configuration with { DeploymentLocation = active };
            var raw = await ingress.AcceptAndSettleAsync(running, fixture.CreateSubmission(0), token).ConfigureAwait(false);
            Assert.IsNotNull(raw);
            Assert.IsNotNull(await ingress.AcceptAndSettleAsync(running, fixture.CreateSubmission(1), token).ConfigureAwait(false));
            var descriptor = raw.Manifest.Descriptor;
            var role = await silo.Index.ReadRoleAsync(new(SiloIdentityKind.Member, descriptor.Artifact.ArtifactId.ToString("D"),
                CaptureContractJson.ComputeDescriptorSha256(descriptor)), token).ConfigureAwait(false);
            Assert.IsNotNull(role);
            var locator = role.Locators.Single(static copy => copy.Eligible && copy.CopyState == "active").Locator;
            Assert.IsFalse(File.Exists(statePath));

            var retention = SiloRetentionTests.OpenForFixture(silo, backend, fixture.Time);
            using var cache = new SiloRestoreCache(silo.PhysicalState, 64 * 1024, TimeSpan.FromHours(1),
                silo.DiskBudget, retention, fixture.Time);
            var leaseObserved = false;
            var fetched = await cache.FetchAsync(backend, locator, descriptor.Layout.ByteLength,
                SiloCenteredViews.LowerHex(descriptor.Artifact.ChecksumSha256), async _ =>
                {
                    Assert.HasCount(1, SiloRetentionState.Read(silo.PhysicalState).Leases);
                    leaseObserved = true;
                    await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
                    return true;
                }, token).ConfigureAwait(false);
            using (fetched.Content)
            {
                Assert.AreEqual(SiloDisposition.Verified, fetched.State);
                Assert.IsTrue(leaseObserved);
            }
            Assert.IsEmpty(SiloRetentionState.Read(silo.PhysicalState).Leases);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);

            fixture.Time.Advance(TimeSpan.FromMinutes(5));
            await retention.SetPolicyAsync(new(false, [new("raw", TimeSpan.Zero, false, true)]), token).ConfigureAwait(false);
            Assert.AreEqual("deleted", await retention.SweepAsync(true, static _ =>
                ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]), null, token,
                select: candidate => candidate == locator).ConfigureAwait(false));
            var settled = SiloRetentionState.Read(silo.PhysicalState);
            Assert.IsNull(settled.Attempt);
            Assert.IsNotNull(settled.LastSettledAttemptId);
            using var deleted = await backend.OpenVersionAsync(locator.Key, locator.VersionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloOpenStatus.NoSuchKey, deleted.Status);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        }

        var settledBytes = await File.ReadAllBytesAsync(statePath, token).ConfigureAwait(false);
        silo.Dispose();
        using var reopenedSilo = CreateVerificationSilo(fixture, settings,
            new SiloInstalledStore(settings, backend, static _ => ValueTask.FromResult(true)));
        await reopenedSilo.VerifyReadinessAsync(token).ConfigureAwait(false);
        using var reopened = CreateVerificationLocations(fixture, reopenedSilo);
        var reopenedLoader = CreateSiloVerificationLoader(reopened, seed, rawRoot: fixture.Root, clock: fixture.Time);
        await RequireQueuedSiloProofAsync(reopenedLoader).ConfigureAwait(false);
        await reopenedLoader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
        await AssertVerifiedLocationAsync(reopenedLoader, active).ConfigureAwait(false);
        CollectionAssert.AreEqual(settledBytes, await File.ReadAllBytesAsync(statePath, token).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("settled")]
    [DataRow("interrupted-admission")]
    [DataRow("interrupted-reclaim")]
    public async Task SiloAdmissionAndReclaimCrossOrdinaryLocationQualification(string boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var fixture = CreateFixture(new());
        var (settings, installed) = await SiloRawEvidenceRecoveryTests.CreateRecoverySiloAsync().ConfigureAwait(false);
        using var silo = CreateVerificationSilo(fixture, settings, installed);
        await silo.VerifyReadinessAsync(token).ConfigureAwait(false);
        var seed = VerificationSiloSeed(fixture);
        using var locations = CreateVerificationLocations(fixture, silo);
        using var writer = new VerificationSiloWriter(boundary, token);
        using var ingress = CreateVerificationIngress(fixture, silo, settings, writer);
        await ingress.InitializeAsync(token).ConfigureAwait(false);
        var active = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(locations, seed, stopping: token, rawRoot: fixture.Root, clock: fixture.Time);
        _ = await RecordPendingManualEditAsync(locations, active, active.LatitudeDegrees + 1, "pending").ConfigureAwait(false);
        var key = locations.RetainedIntegrityRetryKey;
        var config = fixture.Configuration with { DeploymentLocation = active };
        var submission = fixture.CreateSubmission(0);
        var identity = RawCaptureDescriptorFactory.CreateStableIds(config, submission);
        var intent = silo.PhysicalState.Resolve(Path.Combine("raw-admission-intents", identity.ArtifactId.ToString("N") + ".json"));

        if (boundary != "settled")
        {
            if (boundary == "interrupted-admission")
            {
                await Assert.ThrowsExactlyAsync<IOException>(async () =>
                    _ = await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                Assert.IsNotNull(await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false));
                Assert.AreEqual("silo-raw-admission-failed", (await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
            }

            var interruptedBytes = await File.ReadAllBytesAsync(intent, token).ConfigureAwait(false);
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
            Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
            fixture.Time.Advance(TimeSpan.FromSeconds(30));
            var observed = 0;
            locations.BeforeRetainedIntegrityFinishForTest = () =>
            {
                Interlocked.Increment(ref observed);
                return Task.CompletedTask;
            };
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
            Assert.AreEqual(0, observed, "An interrupted writer must keep the same-key failure suppressed.");
            CollectionAssert.AreEqual(interruptedBytes, await File.ReadAllBytesAsync(intent, token).ConfigureAwait(false));
            Assert.AreEqual(key, locations.RetainedIntegrityRetryKey);
            Assert.AreEqual(active, locations.Active);

            // Controlled replay is a separate recovery path, after refusal has been observed.
            ingress.Dispose();
            using var replay = CreateVerificationIngress(fixture, silo, settings, new NullRawIngressFaultInjector());
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(replay, token).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(intent));
            await loader.RequestRetainedIntegrityScrubAsync(force: true, token).ConfigureAwait(false);
            Assert.AreEqual(1, observed);
        }
        else
        {
            var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            locations.BeforeRetainedIntegrityFinishForTest = () =>
            {
                scanned.TrySetResult();
                return finish.Task.WaitAsync(token);
            };
            var admission = Task.Run(async () => await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false), token);
            try
            {
                await writer.AdmissionReached.Task.WaitAsync(token).ConfigureAwait(false);
                Assert.IsTrue(File.Exists(intent));
                await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
                await scanned.Task.WaitAsync(token).ConfigureAwait(false);
                writer.ReleaseAdmission.Set();
                var receipt = await admission.WaitAsync(token).ConfigureAwait(false);
                Assert.IsNotNull(receipt);
                Assert.IsFalse(File.Exists(intent));
                var reclaim = Task.Run(async () => await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false), token);
                try
                {
                    await writer.ReclaimReached.Task.WaitAsync(token).ConfigureAwait(false);
                    Assert.IsTrue(File.Exists(intent));
                    finish.TrySetResult();
                }
                finally
                {
                    writer.ReleaseReclaim.Set();
                    Assert.IsNull((await reclaim.WaitAsync(token).ConfigureAwait(false)).Status);
                }

                Assert.AreEqual(active, locations.Resolve(receipt.Manifest.Descriptor.Location!, receipt.Manifest.Descriptor.Timing.ExposureStartedUtc));
                await loader.DrainRetainedIntegrityScrubAsync(token).ConfigureAwait(false);
            }
            finally
            {
                writer.ReleaseAdmission.Set();
                finish.TrySetResult();
                await ((Task)admission).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        Assert.IsFalse(File.Exists(intent));
        Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
        Assert.AreEqual(key, locations.RetainedIntegrityRetryKey);
        Assert.IsTrue(locations.Manual.Override!.PendingRestart);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SiloRetentionBookkeepingWithoutCurrentDigestPreservesRefusal(bool previouslyTracked)
    {
        var seed = CreateConfiguredSiloSeed();
        using var store = CreateBoundSiloStore();
        var root = _options.Value.RawIngressRoot;
        Directory.CreateDirectory(Path.Combine(root, ".silo"));
        var siloRoot = PhysicalRoot.Open(Path.Combine(root, ".silo"));
        var state = new SiloRetentionState([]);
        var path = siloRoot.Resolve("retention-v1.json");
        if (previouslyTracked) await state.WriteAsync(siloRoot, CancellationToken.None).ConfigureAwait(false);
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var loader = CreateSiloVerificationLoader(store, seed);
        await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
        var changed = SiloJson.Serialize(state with { LastSettledAttemptId = "legacy-undeclared" });
        await File.WriteAllBytesAsync(path, changed).ConfigureAwait(false);
        _ = await RecordPendingManualEditAsync(store, active, 36, "first").ConfigureAwait(false);
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await (state with { LastSettledAttemptId = "new-attempt" }).WriteAsync(siloRoot, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        CollectionAssert.AreEqual(changed, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
        await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
    }

    private static MeteorShowerSnapshotStore CreateMeteorStore(Fixture fixture, string? snapshot = null,
        Action<PublicationPhase>? observePointer = null)
    {
        var path = snapshot is null ? null : MeteorShowerSnapshotStoreTests.Fixture(snapshot);
        return new(Options.Create(new MeteorShowerOptions
        {
            SnapshotPath = path,
            SnapshotSha256 = path is null ? null : MeteorShowerSnapshotStoreTests.Digest(path)
        }), fixture.Options, NullLogger<MeteorShowerSnapshotStore>.Instance)
        {
            PointerPublicationObserver = observePointer
        };
    }

    private static SiloInstalledStorage CreateVerificationSilo(Fixture fixture, SiloInstalledSettings settings,
        SiloInstalledStore installed) =>
        new(settings, fixture.Options, fixture.Time, new SiloTestFaults(), decorateReadStore: null,
            installedStore: installed, payloadSpool: new SiloTestPayloads(), capacity: SiloInfrastructureFixture.InMemoryCapacity);

    private static DeploymentLocationSeed VerificationSiloSeed(Fixture fixture) => CreateConfiguredSiloSeed() with
    {
        Coordinates = fixture.Configuration.Observatory,
        EffectiveFromUtc = fixture.Time.GetUtcNow().AddMinutes(-2)
    };

    private ProtectedDeploymentLocationStore CreateVerificationLocations(Fixture fixture, SiloInstalledStorage silo) =>
        new(fixture.Options, _protector, fixture.Time, NullLogger<ProtectedDeploymentLocationStore>.Instance, silo: silo);

    private static RawCaptureIngress CreateVerificationIngress(Fixture fixture, SiloInstalledStorage silo,
        SiloInstalledSettings settings, IRawIngressFaultInjector faults) =>
        new(fixture.Options, new FixedCapacityProvider(), new RawIngressState(fixture.Time), fixture.Time, fixture.Telemetry,
            NullLogger<RawCaptureIngress>.Instance, faults, fixture.Policy, laneState: fixture.LaneState,
            silo: silo, siloSettings: settings, siloArtifacts: new SiloArtifactStorage(silo, fixture.Time));

    private sealed class VerificationSiloWriter(string boundary, CancellationToken token) : IRawIngressFaultInjector, IDisposable
    {
        internal TaskCompletionSource AdmissionReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReclaimReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim ReleaseAdmission { get; } = new();
        internal ManualResetEventSlim ReleaseReclaim { get; } = new();

        public void Inject(RawIngressFaultPoint point)
        {
            if (point != RawIngressFaultPoint.AfterJournalCommit) return;
            if (boundary == "interrupted-admission") throw new IOException("Controlled interruption after admission commit.");
            if (boundary != "settled") return;
            AdmissionReached.TrySetResult();
            ReleaseAdmission.Wait(token);
        }

        public void AfterSiloStagingReclaimed()
        {
            if (boundary == "interrupted-reclaim") throw new IOException("Controlled interruption before reclaim settlement.");
            if (boundary != "settled") return;
            ReclaimReached.TrySetResult();
            ReleaseReclaim.Wait(token);
        }

        public void Dispose()
        {
            ReleaseAdmission.Dispose();
            ReleaseReclaim.Dispose();
        }
    }
}
