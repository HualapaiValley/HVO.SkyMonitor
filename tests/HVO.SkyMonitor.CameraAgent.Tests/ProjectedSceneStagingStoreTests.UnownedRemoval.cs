using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class ProjectedSceneStagingStoreTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task ImmediateCleanup_UsesOneIntegrityMutationAndRefusesChangedEvidence()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var seed = LocationSeed;
            using var locations = OpenLocations(root);
            var identity = await locations.InitializeAsync(seed, token).ConfigureAwait(false);
            var clock = new ExposureTestTimeProvider(FixtureUtc);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var stages = CreateStore(root, lifecycle: lifecycle);
            var key = new string('1', 64);
            var path = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            Assert.AreEqual(identity, await locations.FullVerifyAsync(seed, token).ConfigureAwait(false));
            // Qualification advances the ledger without an entry, so measure from a managed write.
            await StageUnownedAsync(stages, root, new string('3', 64)).ConfigureAwait(false);
            var syncs = 0;
            stages.BeforeDirectorySyncForTest = _ => syncs++;
            var before = await ReadIntegrityGenerationAsync(root).ConfigureAwait(false);

            await CompleteSceneAsync(stages, new FixedOwners(), key, clock).ConfigureAwait(false);

            Assert.IsFalse(File.Exists(path));
            Assert.AreEqual(1L, await ReadIntegrityGenerationAsync(root).ConfigureAwait(false) - before,
                "One removal must record one integrity intent.");
            Assert.AreEqual(1, syncs);
            Assert.AreEqual(identity, await locations.VerifyInstallationAsync(seed, token).ConfigureAwait(false));
            Assert.AreEqual(identity, await locations.FullVerifyAsync(seed, token).ConfigureAwait(false));

            // The integrity barrier still refuses to delete evidence that changed outside a managed write.
            var changedKey = new string('2', 64);
            var changed = await StageUnownedAsync(stages, root, changedKey).ConfigureAwait(false);
            Assert.AreEqual(identity, await locations.FullVerifyAsync(seed, token).ConfigureAwait(false));
            clock.Advance(TimeSpan.FromSeconds(5));
            await File.AppendAllTextAsync(changed, " ", token).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await CompleteSceneAsync(stages, new FixedOwners(), changedKey, clock).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.IsTrue(File.Exists(changed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task ImmediateCleanup_BurstSharesOneOwnershipReadWithOneReconciliationPass()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var clock = new ExposureTestTimeProvider(FixtureUtc);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var stages = CreateStore(root, lifecycle: lifecycle);
            var ownedKey = new string('F', 64);
            var ownedPath = await StageUnownedAsync(stages, root, ownedKey).ConfigureAwait(false);
            var keys = Enumerable.Range(1, 12).Select(static i => i.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            foreach (var key in keys) await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var owners = new FixedOwners(ownedKey);

            foreach (var key in keys) await CompleteSceneAsync(stages, owners, key, clock).ConfigureAwait(false);

            Assert.AreEqual(1, owners.Reads, "A burst must not repeat the ownership read for each completion.");
            Assert.HasCount(keys.Length, Directory.GetFiles(Path.GetDirectoryName(ownedPath)!, "*.json"));
            var state = new RawIngressState(clock);
            using var telemetry = new RawIngressTelemetry(state);
            using var service = new ProjectedSceneStageReconciliationService(new InitializedIngress(), owners, stages, state,
                telemetry, clock, lifecycle, NullLogger<ProjectedSceneStageReconciliationService>.Instance);
            using var wakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await lifecycle.WaitForReconciliationRequestAsync(TimeSpan.FromMinutes(5), TimeProvider.System, wakeTimeout.Token)
                .ConfigureAwait(false);
            Assert.AreEqual(keys.Length - 1, (await service.ReconcileOnceAsync(token).ConfigureAwait(false)).Deleted);
            Assert.AreEqual(2, owners.Reads);
            CollectionAssert.AreEqual(new[] { ownedPath }, Directory.GetFiles(Path.GetDirectoryName(ownedPath)!, "*.json"));

            // At an ordinary cadence every completion still removes its own stage at once.
            clock.Advance(TimeSpan.FromSeconds(5));
            var next = await StageUnownedAsync(stages, root, new string('E', 64)).ConfigureAwait(false);
            await CompleteSceneAsync(stages, owners, new string('E', 64), clock).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(next));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("future")]
    [DataRow("marker")]
    [DataRow("conflict")]
    public async Task ImmediateCleanup_PreservesFutureAndConflictingEvidence(string shape)
    {
        var root = CreateRoot();
        try
        {
            using var stages = CreateStore(root);
            var key = new string('3', 64);
            var active = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var completed = Path.ChangeExtension(active, ".completed.json");
            if (shape == "future")
                await File.WriteAllTextAsync(active, """{"schemaVersion":"projected-scene-stage-v2"}""").ConfigureAwait(false);
            else if (shape == "marker") File.Copy(active, completed);
            else await File.WriteAllTextAsync(completed, "{}").ConfigureAwait(false);

            var cleanup = async () => await CompleteSceneAsync(stages, new FixedOwners(), key, TimeProvider.System).ConfigureAwait(false);
            if (shape == "conflict") await Assert.ThrowsExactlyAsync<InvalidDataException>(cleanup).ConfigureAwait(false);
            else await cleanup().ConfigureAwait(false);

            Assert.AreEqual(shape != "marker", File.Exists(active));
            Assert.AreEqual(shape == "conflict", File.Exists(completed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static readonly DeploymentLocationSeed LocationSeed = new("stage-removal", "synthetic", null, null, null,
        new ObservatoryLocation(35, -115, 1000, "America/Phoenix"));

    private static ProtectedDeploymentLocationStore OpenLocations(string root)
        => new(Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }),
            new DataProtectionDeploymentLocationProtector(
                DataProtectionProvider.Create(Directory.CreateDirectory(Path.Combine(root, "keys")))),
            TimeProvider.System, NullLogger<ProtectedDeploymentLocationStore>.Instance);

    private static async Task<string> StageUnownedAsync(ProjectedSceneStagingStore stages, string root, string key)
    {
        var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
        await stages.StageAsync(key, new string('A', 64), scene, CancellationToken.None).ConfigureAwait(false);
        await stages.Lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
        return Path.Combine(root, "staging", "projected-scenes", key + ".json");
    }

    private static async Task CompleteSceneAsync(
        ProjectedSceneStagingStore stages, IProjectedSceneStageOwnerProvider owners, string key, TimeProvider clock)
    {
        using var services = new ServiceCollection().AddSingleton(owners).AddSingleton(clock).BuildServiceProvider();
        await ProjectedSceneCaptureProcessingStepTests.CompleteStageAsync(stages, services, key).ConfigureAwait(false);
    }

    private static async Task<long> ReadIntegrityGenerationAsync(string root)
    {
        using var ledger = new SqliteConnection(
            $"Data Source={Path.Combine(root, ".location", "retained-integrity.v1.db")};Pooling=False;Mode=ReadOnly");
        await ledger.OpenAsync().ConfigureAwait(false);
        using var command = ledger.CreateCommand();
        command.CommandText = "SELECT MAX(generation) FROM entries;";
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private sealed class FixedOwners(params string[] keys) : IProjectedSceneStageOwnerProvider
    {
        internal int Reads { get; private set; }

        public ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>(keys, StringComparer.Ordinal));
        }
    }

    private sealed class InitializedIngress : IRawCaptureIngress
    {
        public ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<RawCaptureReceipt?> AcceptAsync(CameraModuleConfig configuration, CaptureLoopSubmission submission,
            CancellationToken cancellationToken) => ValueTask.FromResult<RawCaptureReceipt?>(null);
    }
}
