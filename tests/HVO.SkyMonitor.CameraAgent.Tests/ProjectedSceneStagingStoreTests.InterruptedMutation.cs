using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class ProjectedSceneStagingStoreTests
{
    // The first operation leaves its intent pending. The next one on the same name stops before it changes the disk.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("delete-marker", "failed")]
    [DataRow("delete-marker", "stopped")]
    [DataRow("republish", "failed")]
    [DataRow("republish", "stopped")]
    public async Task InterruptedSuccessorKeepsTheProofOfItsPendingPredecessor(string successor, string interruption)
    {
        var root = CreateRoot();
        var stopped = root + "-stopped";
        var token = CancellationToken.None;
        try
        {
            var key = new string('C', 64);
            using var stages = CreateStore(root);
            var active = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var marker = Path.ChangeExtension(active, ".completed.json");
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                stages.BeforeDirectorySyncForTest = _ => throw new IOException("Injected staging directory fsync EIO.", 5);
                if (successor == "republish")
                {
                    await Assert.ThrowsExactlyAsync<IOException>(async () =>
                        await stages.DeleteAsync(key, token).ConfigureAwait(false)).ConfigureAwait(false);
                    stages.BeforeDirectorySyncForTest = null;
                    stages.UseLinkFallbackForTest = () => { Interrupt(); return false; };
                    await Assert.ThrowsExactlyAsync<IOException>(() => StageUnownedAsync(stages, root, key)).ConfigureAwait(false);
                    stages.UseLinkFallbackForTest = null;
                }
                else
                {
                    await Assert.ThrowsExactlyAsync<IOException>(async () =>
                        await stages.MarkCompletedAsync(key, token).ConfigureAwait(false)).ConfigureAwait(false);
                    stages.BeforeDirectorySyncForTest = null;
                    // The retry finds the marker and makes it durable without a new integrity mutation.
                    await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
                    Assert.AreEqual(2L, await CountPendingAsync(root).ConfigureAwait(false));
                    stages.BeforeUnlinkForTest = _ => Interrupt();
                    await Assert.ThrowsExactlyAsync<IOException>(async () =>
                        await stages.DeleteCompletedAsync(key, token).ConfigureAwait(false)).ConfigureAwait(false);
                    stages.BeforeUnlinkForTest = null;
                }
            }
            if (interruption == "stopped")
            {
                Directory.Delete(root, recursive: true);
                Directory.Move(stopped, root);
            }

            using var recovered = OpenLocations(root);
            Assert.AreEqual(identity, await recovered.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            await RequireVerifiedAsync(recovered, identity, root).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(active));
            Assert.AreEqual(successor == "delete-marker", File.Exists(marker));
            if (successor == "republish")
            {
                await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
                Assert.IsTrue(File.Exists(active));
            }
            else
            {
                await stages.DeleteCompletedAsync(key, token).ConfigureAwait(false);
                Assert.IsFalse(File.Exists(marker));
            }
            await RequireVerifiedAsync(recovered, identity, root).ConfigureAwait(false);

            void Interrupt()
            {
                // The copy is what a process stop leaves behind. The exception is what a failed system call leaves.
                if (interruption == "stopped" && !Directory.Exists(stopped)) CopyStoppedRoot(root, stopped);
                throw new IOException("Injected interruption before the namespace change.", 5);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (Directory.Exists(stopped)) Directory.Delete(stopped, recursive: true);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("stage", "kept")]
    [DataRow("stage", "lost")]
    [DataRow("complete", "kept")]
    [DataRow("complete", "lost")]
    [DataRow("complete", "retried")]
    public async Task FailedUnlinkAfterLinkFallbackKeepsItsIntegrityIntentUntilRecovery(string publication, string outcome)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var key = new string('C', 64);
            using var stages = CreateStore(root);
            var active = Path.Combine(root, "staging", "projected-scenes", key + ".json");
            var marker = Path.ChangeExtension(active, ".completed.json");
            var published = publication == "stage" ? active : marker;
            if (publication == "complete") await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                stages.UseLinkFallbackForTest = () => true;
                stages.BeforeUnlinkForTest = _ => throw new IOException("Injected unlinkat EIO.", 5);
                await Assert.ThrowsExactlyAsync<IOException>(PublishAsync).ConfigureAwait(false);

                Assert.IsTrue(File.Exists(published), "The fixture requires a successful link.");
                Assert.AreEqual(publication == "stage" ? 1L : 2L, await CountPendingAsync(root).ConfigureAwait(false),
                    "A name that no directory sync confirmed must stay pending.");
                if (outcome == "retried")
                {
                    // Another failure must not commit the marker before its directory entry is durable.
                    var synced = new List<string>();
                    RetainedIntegrityLedger.BeforePendingDirectorySyncForTest = synced.Add;
                    try { await Assert.ThrowsExactlyAsync<IOException>(PublishAsync).ConfigureAwait(false); }
                    finally { RetainedIntegrityLedger.BeforePendingDirectorySyncForTest = null; }
                    CollectionAssert.Contains(synced, Path.GetDirectoryName(marker));
                    stages.BeforeUnlinkForTest = null;
                    await PublishAsync().ConfigureAwait(false);
                    Assert.IsFalse(File.Exists(active));
                    await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
                }
            }
            stages.UseLinkFallbackForTest = null;
            stages.BeforeUnlinkForTest = null;
            if (outcome == "lost") File.Delete(published);

            using var recovered = OpenLocations(root);
            Assert.AreEqual(identity, await recovered.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            await RequireVerifiedAsync(recovered, identity, root).ConfigureAwait(false);
            Assert.AreEqual(outcome != "lost", File.Exists(published));
            await PublishAsync().ConfigureAwait(false);
            await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
            await stages.DeleteCompletedAsync(key, token).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(active) || File.Exists(marker));
            await RequireVerifiedAsync(recovered, identity, root).ConfigureAwait(false);

            async Task PublishAsync()
            {
                if (publication == "stage") await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
                else await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task PendingRecoveryRefusesAFifoSubstitutedAfterItsChecks()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            using var lifecycle = new ProjectedSceneStageLifecycleCoordinator();
            using var stages = CreateStore(root, lifecycle: lifecycle);
            var key = new string('1', 64);
            var active = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var marker = Path.ChangeExtension(active, ".completed.json");
            var evidence = await File.ReadAllBytesAsync(active, token).ConfigureAwait(false);
            using var locations = OpenLocations(root);
            var identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
            Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
            stages.BeforeDirectorySyncForTest = _ => throw new IOException("Injected staging directory fsync EIO.", 5);
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await stages.MarkCompletedAsync(key, token).ConfigureAwait(false)).ConfigureAwait(false);
            stages.BeforeDirectorySyncForTest = null;

            var substituted = false;
            RetainedIntegrityLedger.BeforePendingFileSyncForTest = path =>
            {
                if (substituted || path != marker) return;
                substituted = true;
                File.Delete(marker);
                Assert.AreEqual(0, MakeFifo(marker, 0x180), "The fixture requires mkfifo.");
            };
            try
            {
                var scrub = Task.Run(async () => await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                await RequireNonblockingAsync(scrub, marker, timeout).ConfigureAwait(false);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => scrub).ConfigureAwait(false);
            }
            finally { RetainedIntegrityLedger.BeforePendingFileSyncForTest = null; }

            Assert.IsTrue(substituted && File.Exists(marker), "An entry that cannot be classified must be preserved.");
            Assert.AreEqual(2L, await CountPendingAsync(root).ConfigureAwait(false));
            // The refusal releases the root barrier, so cleanup under the deletion lease and registration continue.
            var next = new string('2', 64);
            var nextPath = await StageUnownedAsync(stages, root, next).WaitAsync(timeout).ConfigureAwait(false);
            await CompleteSceneAsync(stages, new FixedOwners(), next, TimeProvider.System).WaitAsync(timeout).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(nextPath));
            await lifecycle.RegisterPendingAsync(next, token).AsTask().WaitAsync(timeout).ConfigureAwait(false);

            File.Delete(marker);
            await File.WriteAllBytesAsync(marker, evidence, token).ConfigureAwait(false);
            await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The scrub has read every name, but it has not taken the barrier that it holds until publication.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("complete-link")]
    [DataRow("stage-link")]
    [DataRow("delete-sync")]
    [DataRow("tree")]
    [DataRow("denied")]
    public async Task ScrubReconcilesAMutationThatFailsAfterItsScan(string mutation)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var key = new string('C', 64);
            using var stages = CreateStore(root);
            var active = Path.Combine(root, "staging", "projected-scenes", key + ".json");
            var marker = Path.ChangeExtension(active, ".completed.json");
            var evidence = Array.Empty<byte>();
            if (mutation != "stage-link")
            {
                await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
                evidence = await File.ReadAllBytesAsync(active, token).ConfigureAwait(false);
            }
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
                var pending = 0L;
                locations.BeforeRetainedIntegrityFinishForTest = async () =>
                {
                    locations.BeforeRetainedIntegrityFinishForTest = null;
                    await FailMutationAsync().ConfigureAwait(false);
                    pending = await CountPendingAsync(root, denied: mutation == "denied").ConfigureAwait(false);
                };

                if (mutation == "denied")
                {
                    await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                        await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false)).ConfigureAwait(false);
                    Assert.AreEqual(1L, await CountPendingAsync(root, denied: true).ConfigureAwait(false));
                    await File.WriteAllBytesAsync(active, evidence, token).ConfigureAwait(false);
                }
                else
                {
                    Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                }
                Assert.AreEqual(mutation == "complete-link" ? 2L : 1L, pending, "The fixture requires an unfinished mutation.");
                await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
            }

            using var reopened = OpenLocations(root);
            Assert.AreEqual(identity, await reopened.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            await RequireVerifiedAsync(reopened, identity, root).ConfigureAwait(false);
            Assert.AreEqual(mutation is not ("delete-sync" or "tree"), File.Exists(active));
            Assert.AreEqual(mutation == "complete-link", File.Exists(marker));
            await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
            await stages.DeleteCompletedAsync(key, token).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(active) || File.Exists(marker));
            await RequireVerifiedAsync(reopened, identity, root).ConfigureAwait(false);

            async Task FailMutationAsync()
            {
                if (mutation == "tree")
                {
                    AbandonTreeMutation(active);
                }
                else if (mutation == "denied")
                {
                    await File.AppendAllTextAsync(active, " ", token).ConfigureAwait(false);
                    await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                        await stages.DeleteAsync(key, token).ConfigureAwait(false)).ConfigureAwait(false);
                }
                else
                {
                    stages.UseLinkFallbackForTest = () => true;
                    if (mutation == "delete-sync")
                        stages.BeforeDirectorySyncForTest = _ => throw new IOException("Injected staging directory fsync EIO.", 5);
                    else stages.BeforeUnlinkForTest = _ => throw new IOException("Injected unlinkat EIO.", 5);
                    await Assert.ThrowsExactlyAsync<IOException>(async () =>
                    {
                        if (mutation == "stage-link") await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
                        else if (mutation == "delete-sync") await stages.DeleteAsync(key, token).ConfigureAwait(false);
                        else await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    stages.UseLinkFallbackForTest = null;
                    stages.BeforeDirectorySyncForTest = null;
                    stages.BeforeUnlinkForTest = null;
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The link appears after the scan, which skips links. Only the discovery of the pending tree can reach it.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PendingTreeDiscoveryRefusesALinkedDirectory(bool child)
    {
        var root = CreateRoot();
        var outside = root + "-outside";
        var aside = root + "-aside";
        var token = CancellationToken.None;
        var timeout = TimeSpan.FromSeconds(30);
        var visited = new List<string>();
        try
        {
            using var stages = CreateStore(root);
            var active = await StageUnownedAsync(stages, root, new string('C', 64)).ConfigureAwait(false);
            await StageUnownedAsync(stages, root, new string('D', 64)).ConfigureAwait(false);
            var tree = Path.GetDirectoryName(active)!;
            var link = child ? Path.Combine(tree, "linked") : tree;
            Directory.CreateDirectory(Path.Combine(outside, "nested"));
            await File.WriteAllTextAsync(Path.Combine(outside, "nested", "foreign.json"), "{}", token).ConfigureAwait(false);
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
                locations.BeforeRetainedIntegrityFinishForTest = () =>
                {
                    locations.BeforeRetainedIntegrityFinishForTest = null;
                    AbandonTreeMutation(active);
                    if (!child) Directory.Move(tree, aside);
                    Directory.CreateSymbolicLink(link, outside);
                    RetainedIntegrityLedger.PendingPathDiscoveredForTest = visited.Add;
                    return Task.CompletedTask;
                };

                await Assert.ThrowsExactlyAsync<FileSystemFaultException>(async () =>
                    await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false)).ConfigureAwait(false);
                RequireLinkNotFollowed();
                Assert.AreEqual(1L, await CountPendingAsync(root).ConfigureAwait(false));
                if (!child)
                {
                    RemoveLink();
                    await RequireVerifiedAsync(locations, identity, root).WaitAsync(timeout).ConfigureAwait(false);
                }
            }

            using var reopened = OpenLocations(root);
            Assert.AreEqual(identity, await reopened.InitializeAsync(LocationSeed, token).AsTask().WaitAsync(timeout).ConfigureAwait(false));
            if (child)
            {
                // Startup stays available, but it does not qualify the root or clear the intent.
                RequireLinkNotFollowed();
                Assert.AreEqual(1L, await CountPendingAsync(root).ConfigureAwait(false));
                await Assert.ThrowsExactlyAsync<InstallationVerificationPendingException>(async () =>
                    await reopened.VerifyInstallationAsync(LocationSeed, token).ConfigureAwait(false)).ConfigureAwait(false);
                RemoveLink();
            }
            await RequireVerifiedAsync(reopened, identity, root).WaitAsync(timeout).ConfigureAwait(false);
            await stages.DeleteAsync(new string('D', 64), token).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            await RequireVerifiedAsync(reopened, identity, root).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(Path.Combine(outside, "nested", "foreign.json")));

            void RequireLinkNotFollowed() => Assert.IsFalse(
                visited.Exists(path => path == link || path.StartsWith(link + Path.DirectorySeparatorChar, StringComparison.Ordinal)),
                string.Join(Environment.NewLine, visited));

            void RemoveLink()
            {
                File.Delete(link);
                if (!child) Directory.Move(aside, tree);
            }
        }
        finally
        {
            RetainedIntegrityLedger.PendingPathDiscoveredForTest = null;
            foreach (var directory in new[] { root, outside, aside })
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // The first discovered path is the tree itself. The second is its first entry.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task PendingTreeDiscoveryStopsWhenCanceled(int discovered)
    {
        var root = CreateRoot();
        var timeout = TimeSpan.FromSeconds(30);
        try
        {
            using var stages = CreateStore(root);
            using var locations = OpenLocations(root);
            using var cancellation = new CancellationTokenSource();
            var active = await StageUnownedAsync(stages, root, new string('C', 64)).ConfigureAwait(false);
            foreach (var name in "DEF") await StageUnownedAsync(stages, root, new string(name, 64)).ConfigureAwait(false);
            var identity = await locations.InitializeAsync(LocationSeed, CancellationToken.None).ConfigureAwait(false);
            await RequireVerifiedAsync(locations, identity, root).ConfigureAwait(false);
            var visited = 0;
            locations.BeforeRetainedIntegrityFinishForTest = () =>
            {
                locations.BeforeRetainedIntegrityFinishForTest = null;
                AbandonTreeMutation(active);
                RetainedIntegrityLedger.PendingPathDiscoveredForTest = _ =>
                {
                    if (++visited == discovered) cancellation.Cancel();
                };
                return Task.CompletedTask;
            };

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await locations.FullVerifyAsync(LocationSeed, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(discovered, visited, "Discovery must stop at the next path.");
            Assert.AreEqual(1L, await CountPendingAsync(root).ConfigureAwait(false));
            RetainedIntegrityLedger.PendingPathDiscoveredForTest = null;

            await stages.DeleteAsync(new string('D', 64), CancellationToken.None).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            await RequireVerifiedAsync(locations, identity, root).WaitAsync(timeout).ConfigureAwait(false);
        }
        finally
        {
            RetainedIntegrityLedger.PendingPathDiscoveredForTest = null;
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AbandonTreeMutation(string active)
    {
        using var integrity = RetainedIntegrityLedger.BeginTrees(Path.GetDirectoryName(active)!);
        File.Delete(active);
        RetainedIntegrityLedger.AbandonCurrentMutation();
    }

    private static async Task RequireVerifiedAsync(
        ProtectedDeploymentLocationStore locations, DeploymentLocationSnapshot identity, string root)
    {
        Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(identity, await locations.VerifyInstallationAsync(LocationSeed, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(0L, await CountPendingAsync(root).ConfigureAwait(false));
    }

    private static void CopyStoppedRoot(string root, string copy)
    {
        foreach (var directory in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Prepend(root))
            Directory.CreateDirectory(Path.Combine(copy, Path.GetRelativePath(root, directory)));
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            // The live owner holds this lock file. It has no content.
            if (Path.GetFileName(file) == RetainedIntegrityLedger.LockFileName) continue;
            File.Copy(file, Path.Combine(copy, Path.GetRelativePath(root, file)));
        }
    }
}
