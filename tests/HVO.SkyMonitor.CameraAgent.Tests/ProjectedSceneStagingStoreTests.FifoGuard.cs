using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class ProjectedSceneStagingStoreTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("reconcile", ".json")]
    [DataRow("reconcile", ".completed.json")]
    [DataRow("read", ".json")]
    [DataRow("complete", ".json")]
    [DataRow("complete", ".completed.json")]
    [DataRow("delete-completed", ".completed.json")]
    public async Task FifoStageIsRefusedWithoutBlockingTheDeletionLease(string operation, string suffix)
    {
        var root = CreateRoot();
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            using var store = CreateStore(root, lifecycle: lifecycle);
            var key = new string('A', 64);
            var fifo = Path.Combine(root, "staging", "projected-scenes", key + suffix);
            Directory.CreateDirectory(Path.GetDirectoryName(fifo)!);
            Assert.AreEqual(0, MakeFifo(fifo, 0x180), "The fixture requires mkfifo.");

            Task work;
            using (var lease = await lifecycle.AcquireReconciliationLeaseAsync(CancellationToken.None).ConfigureAwait(false))
            {
                // No writer ever opens the FIFO, so a blocking open would keep this lease.
                work = Task.Run(async () =>
                {
                    if (operation == "reconcile")
                        await store.ReconcileAsync(lease.ProtectedStageKeys, CancellationToken.None).ConfigureAwait(false);
                    else if (operation == "read") await store.ReadAsync(key, CancellationToken.None).ConfigureAwait(false);
                    else if (operation == "complete") await store.MarkCompletedAsync(key, CancellationToken.None).ConfigureAwait(false);
                    else await store.DeleteCompletedAsync(key, CancellationToken.None).ConfigureAwait(false);
                });
                await RequireNonblockingAsync(work, fifo, timeout).ConfigureAwait(false);
            }

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => work).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(fifo), "An entry that cannot be classified must be preserved.");
            await lifecycle.RegisterPendingAsync(key, CancellationToken.None).AsTask().WaitAsync(timeout).ConfigureAwait(false);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task FifoMarkerIsRefusedWithoutBlockingTheIntegrityLedger()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            var clock = new ExposureTestTimeProvider(FixtureUtc);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var stages = CreateStore(root, lifecycle: lifecycle);
            var key = new string('1', 64);
            var active = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var fifo = Path.ChangeExtension(active, ".completed.json");
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                Assert.AreEqual(0, MakeFifo(fifo, 0x180), "The fixture requires mkfifo.");

                await RefusePromptlyAsync(() => CompleteSceneAsync(stages, new FixedOwners(), key, clock)).ConfigureAwait(false);

                Assert.IsTrue(File.Exists(active));
                Assert.IsTrue(File.Exists(fifo));
                await StageUnownedAsync(stages, root, new string('2', 64)).WaitAsync(timeout).ConfigureAwait(false);
                Assert.AreEqual(identity, await locations.VerifyInstallationAsync(LocationSeed, token).AsTask()
                    .WaitAsync(timeout).ConfigureAwait(false), "Refusing the marker must not disturb the qualified ledger.");
                // The ledger's own reads refuse the entry too, for a managed write and for a complete scrub.
                await RefusePromptlyAsync(() =>
                {
                    RetainedIntegrityLedger.BeginDelete(fifo).Dispose();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                await RefusePromptlyAsync(async () => await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }

            using var reopened = OpenLocations(root);
            // Startup stays available without qualification, and removing the entry restores it.
            var startup = Task.Run(async () => await reopened.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            await RequireNonblockingAsync(startup, fifo, timeout).ConfigureAwait(false);
            Assert.AreEqual(identity, await startup.ConfigureAwait(false));
            Assert.IsTrue(File.Exists(fifo));
            File.Delete(fifo);
            Assert.AreEqual(identity, await reopened.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
            clock.Advance(TimeSpan.FromSeconds(5));
            await CompleteSceneAsync(stages, new FixedOwners(), key, clock).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(active));
            Assert.AreEqual(identity, await reopened.VerifyInstallationAsync(LocationSeed, token).ConfigureAwait(false));

            async Task RefusePromptlyAsync(Func<Task> action)
            {
                var work = Task.Run(action);
                await RequireNonblockingAsync(work, fifo, timeout).ConfigureAwait(false);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => work).ConfigureAwait(false);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task FifoReconciliationCursorIsReplacedWithoutBlocking()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var orphan = Path.Combine(root, "staging", "projected-scenes", new string('B', 64) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            await File.WriteAllTextAsync(orphan, "{}").ConfigureAwait(false);
            var cursor = Path.Combine(root, "journal", "projected-scene-stage.cursor");
            Directory.CreateDirectory(Path.GetDirectoryName(cursor)!);
            Assert.AreEqual(0, MakeFifo(cursor, 0x180), "The fixture requires mkfifo.");

            var pass = Task.Run(async () => await store.ReconcileAsync(
                new HashSet<string>(StringComparer.Ordinal), CancellationToken.None).ConfigureAwait(false));
            await RequireNonblockingAsync(pass, cursor, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            Assert.AreEqual(new ProjectedSceneStageReconciliationResult(1, 1, 0), await pass.ConfigureAwait(false));
            Assert.IsFalse(File.Exists(orphan));
            StringAssert.Contains(await File.ReadAllTextAsync(cursor).ConfigureAwait(false), "remainingInspections", StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task BackslashDebrisIsRefusedWithoutEndingReconciliationOrStartup()
    {
        var root = CreateRoot();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var clock = new ExposureTestTimeProvider(FixtureUtc);
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
            using var stages = CreateStore(root, lifecycle: lifecycle);
            var directory = Path.GetDirectoryName(await StageUnownedAsync(stages, root, new string('1', 64)).ConfigureAwait(false))!;
            var debris = Path.Combine(directory, "old\\scene.json");
            var orphan = Path.Combine(directory, "z.json");
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                await RetainedFileMutations.WriteAllTextAsync(orphan, "{}", token).ConfigureAwait(false);
                await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
                await File.WriteAllTextAsync(debris, "{}", token).ConfigureAwait(false);

                await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                    await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false)).ConfigureAwait(false);
                var state = new RawIngressState(clock);
                state.Set(RawIngressAvailability.Accepting, "accepting");
                using var telemetry = new RawIngressTelemetry(state);
                using var service = new ProjectedSceneStageReconciliationService(new InitializedIngress(), new FixedOwners(new string('1', 64)),
                    stages, state, telemetry, clock, lifecycle, NullLogger<ProjectedSceneStageReconciliationService>.Instance);
                await service.StartAsync(token).ConfigureAwait(false);
                try
                {
                    while (state.Snapshot.Reason != "projected-scene-backlog" && !service.ExecuteTask!.IsCompleted)
                        await Task.Delay(10, token).ConfigureAwait(false);
                    Assert.IsFalse(service.ExecuteTask!.IsCompleted, "A refused name must not end the service.");
                    Assert.IsTrue(File.Exists(debris) && File.Exists(orphan));

                    File.Delete(debris);
                    while (File.Exists(orphan) || state.Snapshot.Availability != RawIngressAvailability.Accepting)
                    {
                        clock.Advance(TimeSpan.FromSeconds(5));
                        await Task.Delay(10, token).ConfigureAwait(false);
                    }
                }
                finally { await service.StopAsync(token).ConfigureAwait(false); }
                await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
                await File.WriteAllTextAsync(debris, "{}", token).ConfigureAwait(false);
            }

            // Startup stays available without qualification, and removing the entry restores it.
            using var reopened = OpenLocations(root);
            Assert.AreEqual(identity, await reopened.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            Assert.IsTrue(reopened.RequiresRetainedIntegrityScrub && File.Exists(debris));
            File.Delete(debris);
            await RequireVerifiedAsync(reopened, identity, root).ConfigureAwait(false);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task RequireNonblockingAsync(Task work, string fifo, TimeSpan timeout)
    {
        if (await Task.WhenAny(work, Task.Delay(timeout)).ConfigureAwait(false) == work) return;
        // Give the blocked open a writer, so a failure here cannot leave its thread behind.
        using (new FileStream(fifo, FileMode.Open, FileAccess.ReadWrite))
            await Task.WhenAny(work, Task.Delay(timeout)).ConfigureAwait(false);
        Assert.Fail("Opening a FIFO without a writer blocked.");
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Match the existing libc fixture boundary.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "mkfifo", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MakeFifo(string path, uint mode);
}
