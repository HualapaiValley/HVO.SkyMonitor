using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloRecoveryInitializerTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("catalog")]
    [DataRow("publication")]
    [DataRow("replacement")]
    public async Task RefusedInputStopsRecoveryBeforeAnyGenerationOrWitnessWrite(string source)
    {
        var token = TestContext.CancellationToken;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("silo-preserve");
        try
        {
            var bucket = new SiloInfrastructureFixture.Bucket();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration).Build();
            var settings = SiloInstalledSettings.ReadHostConfiguration(configuration);
            var statePath = Path.Combine(root, ".silo");
            var witnessMount = Directory.CreateDirectory(Path.Combine(root, "witness")).FullName;
            using (var silo = SiloStateRoot.Acquire(statePath))
            {
                var state = new SiloPublicationState(silo.PublicationDatabasePath, settings.Binding, TimeProvider.System);
                await state.InitializeAsync(token).ConfigureAwait(false);
                var path = source switch
                {
                    "publication" => state.Path,
                    "replacement" => SiloCatalogFiles.Replacement(silo.IndexDatabasePath),
                    _ => silo.IndexDatabasePath
                };
                await SiloDatabaseOwnershipTests.ExecuteAsync(path, SiloDatabaseOwnershipTests.Foreign, token).ConfigureAwait(false);
            }
            var files = SiloDatabaseOwnershipTests.Capture(statePath);
            var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => SiloRecoveryInitializer.OpenAsync(
                new CameraAgentHostOptions { RawIngressRoot = root }, configuration, Guid.NewGuid(), "replacement-daemon",
                1, TimeProvider.System.GetUtcNow(), witnessMount, Path.Combine(root, "no-archive-takeover"), token,
                new SiloInstalledStore(settings, bucket.Store, static _ => ValueTask.FromResult(true)))).ConfigureAwait(false);
            Assert.AreEqual(source == "publication" ? "a drifted schema" : "unversioned schema objects", error.Found);
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(witnessMount));
            SiloDatabaseOwnershipTests.AssertUnchanged(statePath, files);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OpenAsync_HoldsExpiryAndPreservesTheJournaledLegacyManifestRule()
    {
        var token = TestContext.CancellationToken;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("silo-recovery");
        try
        {
            var bucket = new SiloInfrastructureFixture.Bucket();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration).Build();
            var settings = SiloInstalledSettings.ReadHostConfiguration(configuration);
            var binding = settings.Binding;
            var options = new CameraAgentHostOptions { RawIngressRoot = root };
            var statePath = Path.Combine(root, ".silo");
            var witnessMount = Directory.CreateDirectory(Path.Combine(root, "witness")).FullName;
            var witness = new SiloBackupGenerationLedger("backup-target", PhysicalRoot.Open(witnessMount));
            var witnesses = new SiloGenerationWitnesses(binding, bucket.Instance, [witness]);
            var clock = TimeProvider.System;
            var legacy = new SiloRetentionPolicy(false, [new("raw", TimeSpan.FromDays(3), AllowLastCopyExpiry: true)],
                [new("day", [new("Manifest", TimeSpan.FromHours(2)), new("preview", TimeSpan.FromHours(6), "image/jpeg", "display")],
                    WindowIds: ["morning"], SkyConditions: ["day"])]);
            SiloPublicationState state;
            using (var silo = SiloStateRoot.Acquire(statePath))
            {
                state = new SiloPublicationState(silo.PublicationDatabasePath, binding, clock);
                await state.InitializeAsync(token).ConfigureAwait(false);
                using var writer = new SiloJournalWriter(state, silo.Spool, bucket.Store, binding, clock);
                var genesis = await writer.OpenFirstGenerationAsync(new Dictionary<string, long> { ["capture-sequence"] = 0 }, token)
                    .ConfigureAwait(false);
                await witnesses.ReserveAsync(0, Guid.NewGuid(), "source-daemon", genesis.Sha256, token).ConfigureAwait(false);
                var oldRecord = new SiloPolicyRecord(SiloRetentionPolicy.PolicyId, JsonSerializer.SerializeToElement(legacy, SiloJson.Options));
                await writer.AppendAsync([oldRecord], "legacy-retention-policy", token).ConfigureAwait(false);
            }

            var operation = Guid.NewGuid();
            var activationUtc = clock.GetUtcNow();
            var opened = JsonSerializer.SerializeToElement(await OpenAsync().ConfigureAwait(false));
            Assert.AreEqual("opened", opened.GetProperty("outcome").GetString());
            Assert.AreEqual(2L, opened.GetProperty("generation").GetInt64());
            var head = await state.ReadHeadAsync(token).ConfigureAwait(false);
            var position = new SiloJournalPosition(2, 2);
            Assert.AreEqual(position, head.Position);
            var expected = JsonSerializer.SerializeToElement(legacy with { ExpiryHeld = true }, SiloJson.Options);
            var segment = SiloJson.ReadSegment(bucket.Store.Read(SiloObjectNamespace.SegmentKey(position), head.VersionId!), "held policy");
            var record = (SiloPolicyRecord)Assert.ContainsSingle(segment.Records);
            Assert.IsTrue(JsonElement.DeepEquals(expected, record.Policy), record.Policy.GetRawText());

            var retried = JsonSerializer.SerializeToElement(await OpenAsync().ConfigureAwait(false));
            Assert.AreEqual("opened", retried.GetProperty("outcome").GetString());
            Assert.AreEqual(head, await state.ReadHeadAsync(token).ConfigureAwait(false));
            using var reopened = SiloStateRoot.Acquire(statePath);
            using var index = new SiloCatalogIndex(reopened.IndexDatabasePath, binding, clock);
            var recovered = await index.ReadRetentionPolicyAsync(token).ConfigureAwait(false);
            Assert.IsTrue(JsonElement.DeepEquals(expected, JsonSerializer.SerializeToElement(recovered, SiloJson.Options)));
            _ = SiloLocalGenerationAuthority.Read(reopened.Root, binding, 2, opened.GetProperty("authoritySha256").GetString());
            return;

            Task<object> OpenAsync() => SiloRecoveryInitializer.OpenAsync(options, configuration, operation, "replacement-daemon", 1,
                activationUtc, witnessMount, Path.Combine(root, "no-archive-takeover"), token,
                new SiloInstalledStore(settings, bucket.Store, static _ => ValueTask.FromResult(true)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
