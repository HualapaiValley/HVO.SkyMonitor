using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.DeploymentLocation;

public sealed partial class ProtectedDeploymentLocationStoreTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearedLedgerCannotMasqueradeAsLegacyState(bool changeEvidence)
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        var (path, bytes) = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        store.Dispose();
        var historyPath = HistoryPath();
        var history = await File.ReadAllBytesAsync(historyPath).ConfigureAwait(false);
        DeleteFixtureLedger();
        if (changeEvidence) await File.WriteAllBytesAsync(path, [.. bytes, (byte)' ']).ConfigureAwait(false);
        using var restarted = CreateStore();
        Assert.AreEqual(active, await restarted.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false),
            "Recovery remains available without adopting cleared required state.");
        await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(async () =>
            await restarted.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        CollectionAssert.AreEqual(history, await File.ReadAllBytesAsync(historyPath).ConfigureAwait(false));
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public async Task GenuineLegacyHistoryIsSealedWithoutChangingInstallationIdentity()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        _ = await WriteSummaryCaptureAsync(active).ConfigureAwait(false);
        store.Dispose();
        var legacy = await ReadHistoryObjectAsync().ConfigureAwait(false);
        Assert.IsTrue(legacy.Remove("retainedIntegrityNonce"));
        await WriteHistoryObjectAsync(legacy).ConfigureAwait(false);
        DeleteFixtureLedger();
        using var upgraded = CreateStore();
        Assert.AreEqual(active, await upgraded.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
        var sealedHistory = await ReadHistoryObjectAsync().ConfigureAwait(false);
        Assert.AreEqual(32, sealedHistory["retainedIntegrityNonce"]!.GetValue<string>().Length);
        Assert.IsTrue(sealedHistory.Remove("retainedIntegrityNonce"));
        Assert.IsTrue(JsonNode.DeepEquals(legacy, sealedHistory));
        Assert.AreEqual(active, await upgraded.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false));
        upgraded.Dispose();
        using var restarted = CreateStore();
        await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(async () =>
            await restarted.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(active, await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task InterruptedAdoptionRecoversThroughFullScrubWithTheOriginalNonce()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        await InterruptInitialAdoptionAsync(store, seed).ConfigureAwait(false);
        store.Dispose();
        var interrupted = await ReadHistoryObjectAsync().ConfigureAwait(false);
        var nonce = interrupted["retainedIntegrityNonce"]!.GetValue<string>();
        var historyBytes = await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false);
        var ledgerBytes = await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false);
        using var restarted = CreateStore();
        var pending = await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(async () =>
            await restarted.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.IsTrue(pending.RequiresScrub);
        Assert.IsFalse(File.Exists(MarkerPath()));
        Assert.IsNull(restarted.Active);
        CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));
        CollectionAssert.AreEqual(ledgerBytes, await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false));
        var recovered = await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(1L, recovered.Version);
        Assert.AreEqual(nonce, (await ReadHistoryObjectAsync().ConfigureAwait(false))["retainedIntegrityNonce"]!.GetValue<string>());
        CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));
        Assert.AreEqual(recovered, await restarted.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow(false, false, false, false)]
    [DataRow(true, false, false, false)]
    [DataRow(false, true, false, false)]
    [DataRow(false, false, true, false)]
    [DataRow(false, false, false, true)]
    [DataRow(false, true, false, true)]
    [DataRow(true, false, false, true)]
    public async Task InterruptedSiloAdoptionQueuesProofBeforeVerifyingIdentity(
        bool reuseStore, bool loseLedger, bool loadContinuity, bool markerPublished)
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix") with { SourceKind = DeploymentLocationSourceKind.Manual };
        _options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = _options.Value.RawIngressRoot,
            ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "cameraagent.sample.json"),
            AgentId = "synthetic",
            Observatory = seed.Coordinates,
            DeploymentLocation = new DeploymentLocationOptions
            {
                LocationId = seed.LocationId,
                Source = seed.Source,
                SourceKind = seed.SourceKind
            }
        });
        var silo = new Mock<ICameraAgentSiloVerification>(MockBehavior.Strict);
        silo.SetupGet(verifier => verifier.BindingVerified).Returns(true);
        ProtectedDeploymentLocationStore CreateSiloStore() =>
            new(_options, _protector, _timeProvider, NullLogger<ProtectedDeploymentLocationStore>.Instance, silo: silo.Object);
        using var initial = CreateSiloStore();
        await InterruptInitialAdoptionAsync(initial, seed, markerPublished).ConfigureAwait(false);
        if (!reuseStore) initial.Dispose();
        using var store = reuseStore ? initial : CreateSiloStore();
        var historyBytes = await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false);

        using var started = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>(MockBehavior.Strict);
        lifetime.SetupGet(host => host.ApplicationStarted).Returns(started.Token);
        lifetime.SetupGet(host => host.ApplicationStopping).Returns(stopping.Token);
        var loader = new FileCameraAgentConfigurationLoader(_options, NullLogger<FileCameraAgentConfigurationLoader>.Instance,
            store, hostLifetime: lifetime.Object, timeProvider: _timeProvider);
        try
        {
            if (loadContinuity)
            {
                var continuity = await loader.LoadAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(1L, continuity.DeploymentLocation!.Version);
                Assert.AreEqual(continuity.DeploymentLocation, store.Active);
                Assert.IsTrue(store.RequiresRetainedIntegrityScrub);
            }
            var ledgerBytes = await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false);
            var markerBytes = loadContinuity || markerPublished
                ? await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false)
                : null;
            var pending = await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(() =>
                loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.IsTrue(pending.RequiresScrub);
            if (!loadContinuity) Assert.IsNull(store.Active);
            if (markerBytes is null)
            {
                Assert.IsFalse(File.Exists(MarkerPath()));
            }
            else
            {
                CollectionAssert.AreEqual(markerBytes, await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false));
            }
            Assert.IsFalse(File.Exists(LedgerPath() + "-wal"));
            Assert.IsFalse(File.Exists(LedgerPath() + "-journal"));
            CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));
            CollectionAssert.AreEqual(ledgerBytes, await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false));

            if (loseLedger) File.Delete(LedgerPath());
            await started.CancelAsync().ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));

            if (loseLedger)
            {
                Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
                if (markerBytes is null)
                    Assert.IsFalse(File.Exists(MarkerPath()));
                else
                    CollectionAssert.AreEqual(markerBytes, await File.ReadAllBytesAsync(MarkerPath()).ConfigureAwait(false));
                Assert.IsFalse(File.Exists(LedgerPath()));
                Assert.IsNull(store.Active);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                    loader.LoadInstallationSnapshotAsync(CancellationToken.None)).ConfigureAwait(false);
            }
            else
            {
                Assert.IsTrue(File.Exists(MarkerPath()));
                Assert.IsFalse(loader.RetainedIntegrityRecoveryRequired);
                var verified = await loader.LoadInstallationSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(1L, verified.Configuration.DeploymentLocation!.Version);
                Assert.AreEqual(store.Active, verified.Configuration.DeploymentLocation);
            }
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task InterruptedConfiguredManualLabelQualifiesTheOriginalFirstVersionThroughTheQueue()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix") with
        {
            SourceKind = DeploymentLocationSourceKind.Manual,
            Source = ManualDeploymentLocationContract.SourceLabel
        };
        using (var first = CreateBoundSiloStore())
            await InterruptInitialAdoptionAsync(first, seed, markerPublished: true).ConfigureAwait(false);
        var original = await ReadLocationAuthorityAsync().ConfigureAwait(false);
        Assert.IsTrue(original.Marker.Length > 0);
        Assert.AreEqual(0, original.Manual.Length);
        using var restarted = CreateBoundSiloStore();
        using var started = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var loader = CreateSiloVerificationLoader(restarted, seed, started.Token, stopping.Token);
        try
        {
            await RequireQueuedSiloProofAsync(loader).ConfigureAwait(false);
            Assert.IsNull(restarted.Active);
            await AssertLocationAuthorityAsync(original).ConfigureAwait(false);
            await started.CancelAsync().ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            var active = restarted.Active ?? throw new AssertFailedException("The original configured version must be qualified.");
            Assert.AreEqual(1L, active.Version);
            Assert.AreEqual(seed.Source, active.Source);
            Assert.IsNull(restarted.Manual.Override);
            await AssertVerifiedLocationAsync(loader, active).ConfigureAwait(false);
            await AssertLocationAuthorityAsync(original).ConfigureAwait(false);
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow("established without checkpoint")]
    [DataRow("changed seed")]
    [DataRow("wrong nonce")]
    public async Task UnmarkedAdoptionRefusesUnverifiedAuthority(string authority)
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using (var initial = CreateStore())
        {
            if (authority == "established without checkpoint")
                _ = await initial.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
            else
                await InterruptInitialAdoptionAsync(initial, seed).ConfigureAwait(false);
        }
        switch (authority)
        {
            case "established without checkpoint":
                File.Delete(MarkerPath());
                File.Delete(Path.Combine(Path.GetDirectoryName(LedgerPath())!, RetainedIntegrityLedger.CheckpointName));
                break;
            case "changed seed":
                seed = CreateSeed(36, -113, 0, "America/Phoenix");
                break;
            case "wrong nonce":
                var history = await ReadHistoryObjectAsync().ConfigureAwait(false);
                history["retainedIntegrityNonce"] = Guid.NewGuid().ToString("N");
                await WriteHistoryObjectAsync(history).ConfigureAwait(false);
                break;
        }
        await AssertAdoptionRefusedAsync(seed).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedAdoptionRefusesWhenFinalMetadataRowCannotBeRead(bool removeRow)
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using (var initial = CreateStore())
            await InterruptInitialAdoptionAsync(initial, seed).ConfigureAwait(false);
        var historyBytes = await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false);

        using var restarting = CreateStore();
        var affectedRows = 0;
        restarting.BeforeRetainedIntegrityFinishForTest = async () =>
        {
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = LedgerPath(),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await database.OpenAsync().ConfigureAwait(false);
            using var command = database.CreateCommand();
            if (removeRow)
            {
                command.CommandText = "DELETE FROM metadata WHERE id=1;";
            }
            else
            {
                command.CommandText = "UPDATE metadata SET payload=zeroblob(16385) WHERE id=1;";
            }
            affectedRows = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarting.ScrubCurrentAsync(seed, static () => true, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(1, affectedRows);
        Assert.IsNull(restarting.Active);
        Assert.IsFalse(File.Exists(MarkerPath()));
        CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));
    }

    private async Task AssertAdoptionRefusedAsync(DeploymentLocationSeed seed)
    {
        var historyBytes = await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false);
        var ledgerBytes = await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false);
        using var restarted = CreateStore();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarted.VerifyInstallationAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarted.ScrubCurrentAsync(seed, static () => true, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.IsNull(restarted.Active);
        Assert.IsFalse(File.Exists(MarkerPath()));
        CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false));
        CollectionAssert.AreEqual(ledgerBytes, await File.ReadAllBytesAsync(LedgerPath()).ConfigureAwait(false));
    }

    private async Task InterruptInitialAdoptionAsync(
        ProtectedDeploymentLocationStore store, DeploymentLocationSeed seed, bool markerPublished = false)
    {
        store.BeforeStateDirectorySyncForTest = directory =>
        {
            if (!File.Exists(markerPublished ? MarkerPath() : HistoryPath())) return;
            if (markerPublished) RawIngressFileStore.SyncDirectory(directory);
            throw new IOException("Injected adoption interruption.");
        };
        try
        {
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            store.BeforeStateDirectorySyncForTest = null;
        }
        Assert.AreEqual(markerPublished, File.Exists(MarkerPath()));
        Assert.IsNull(store.Active);
    }

    [TestMethod]
    public async Task ProtectedHistoryCannotQualifyWithAnotherLedgersNonce()
    {
        var seed = CreateSeed(35, -113, 0, "America/Phoenix");
        using var store = CreateStore();
        var active = await store.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);
        store.Dispose();
        var wrongPair = await ReadHistoryObjectAsync().ConfigureAwait(false);
        wrongPair["retainedIntegrityNonce"] = Guid.NewGuid().ToString("N");
        await WriteHistoryObjectAsync(wrongPair).ConfigureAwait(false);
        using var restarted = CreateStore();
        Assert.AreEqual(active, await restarted.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await restarted.FullVerifyAsync(seed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private string MarkerPath() => Path.Combine(_options.Value.RawIngressRoot, RetainedIntegrityLedger.IdentityMarkerName);
    private string LedgerPath() => Path.Combine(_options.Value.RawIngressRoot, RetainedIntegrityLedger.LocationDirectoryName,
        RetainedIntegrityLedger.DatabaseName);
    private string HistoryPath() => Path.Combine(_options.Value.RawIngressRoot, ".location", "deployment-location.v1.protected");
    private async Task<JsonObject> ReadHistoryObjectAsync()
        => JsonNode.Parse(_protector.Unprotect(await File.ReadAllBytesAsync(HistoryPath()).ConfigureAwait(false)))!.AsObject();
    private async Task WriteHistoryObjectAsync(JsonObject history)
        => await File.WriteAllBytesAsync(HistoryPath(), _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(history))).ConfigureAwait(false);
    private void DeleteFixtureLedger()
    {
        foreach (var name in new[] { RetainedIntegrityLedger.DatabaseName, RetainedIntegrityLedger.CheckpointName })
            File.Delete(Path.Combine(_options.Value.RawIngressRoot, ".location", name));
    }
}
