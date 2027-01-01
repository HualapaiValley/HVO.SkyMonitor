using System.Text.Json;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.LocalFiles;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.Orbital)]
public sealed class SmallBodySnapshotStoreTests
{
    [TestMethod]
    public async Task VerifiesStartupAndRollsBackAnExactPriorManifest()
    {
        using var temp = new TempDirectory();
        using (var store = new SmallBodySnapshotStore(temp.Root, clock: new Clock()))
        {
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.NoActiveSnapshot, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Reason);
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.InvalidIdentity, (await store.ReadExactAsync("../current.json", Token).ConfigureAwait(false)).Reason);
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.NoActiveSnapshot, (await store.ReadExactAsync(new string('A', 64), Token).ConfigureAwait(false)).Reason);
            var first = await ImportAsync(store).ConfigureAwait(false);
            var second = await ImportAsync(store, 2).ConfigureAwait(false);
            Assert.AreEqual(second.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
            Assert.AreEqual(Start, store.LastActivationUtc);
            Assert.AreEqual(first.Manifest.ManifestSha256, (await store.ReadExactAsync(first.Manifest.ManifestSha256, Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.UnknownIdentity, (await store.ReadExactAsync(new string('A', 64), Token).ConfigureAwait(false)).Reason);
            Assert.IsFalse(await store.RollbackAsync(new string('A', 64), Observer, Token).ConfigureAwait(false));
        }

        var orphan = Path.Combine(temp.Storage, "slot-0.bin.abandoned.tmp");
        await File.WriteAllTextAsync(orphan, "uncommitted", Token).ConfigureAwait(false);
        using var restarted = new SmallBodySnapshotStore(temp.Root);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(orphan));
        Assert.AreEqual(Snapshot(2).Manifest.ManifestSha256, (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        Assert.IsFalse(await restarted.RollbackAsync(Snapshot().Manifest.ManifestSha256, Observer with { ElevationMeters = 14 }, Token).ConfigureAwait(false));
        Assert.IsTrue(await restarted.RollbackAsync(Snapshot().Manifest.ManifestSha256, Observer, Token).ConfigureAwait(false));
        Assert.AreEqual(Snapshot().Manifest.ManifestSha256, (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    [DataRow("malformed")]
    [DataRow("hash")]
    [DataRow("observer")]
    [DataRow("slot")]
    [DataRow("cancel-slot")]
    [DataRow("cancel-pointer")]
    [DataRow("sync")]
    [DataRow("readback")]
    public async Task FailedImportPreservesTheActivePointerAndSlotBytes(string fault)
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        ArgumentNullException.ThrowIfNull(fault);
        var first = await ImportAsync(store).ConfigureAwait(false);
        var pointer = Path.Combine(temp.Storage, SmallBodySnapshotStore.PointerFile);
        var slot = Path.Combine(temp.Storage, "slot-0.bin");
        var originalPointer = await File.ReadAllBytesAsync(pointer, Token).ConfigureAwait(false);
        var originalSlot = await File.ReadAllBytesAsync(slot, Token).ConfigureAwait(false);
        var bytes = SmallBodySnapshotJson.Write(Snapshot(2));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        if (fault == "malformed")
        {
            await Assert.ThrowsAsync<JsonException>(() => store.ImportAsync("{"u8.ToArray(), bytes.Payload, Observer, Token).AsTask()).ConfigureAwait(false);
        }
        else if (fault == "hash")
        {
            var bad = Fixture("snapshots/manifest-corrupt-payload-sha.json");
            await Assert.ThrowsExactlyAsync<JsonException>(() => store.ImportAsync(bad, bytes.Payload, Observer, Token).AsTask()).ConfigureAwait(false);
        }
        else if (fault == "observer")
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.ImportAsync(bytes.Manifest, bytes.Payload, Observer with { DeploymentLocationVersion = 4 }, Token).AsTask()).ConfigureAwait(false);
            Assert.AreEqual("ObserverMismatch", error.Message);
        }
        else
        {
            var inactive = Path.Combine(temp.Storage, "slot-1.bin");
            if (fault == "slot") Directory.CreateDirectory(inactive);
            store.ObservePublication = (file, phase) =>
            {
                if (fault == "cancel-slot" && file == "slot-1.bin" && phase == PublicationPhase.FileFlushed ||
                    fault == "cancel-pointer" && file == SmallBodySnapshotStore.PointerFile && phase == PublicationPhase.FileFlushed)
                    cancel.Cancel();
                if (fault == "sync" && file == SmallBodySnapshotStore.PointerFile && phase == PublicationPhase.Renamed)
                    throw new IOException("directory sync fault");
                if (fault == "readback" && file == "slot-1.bin" && phase == PublicationPhase.DirectorySynced)
                    File.WriteAllText(inactive, "tampered after sync");
            };
            Func<Task> import = () => store.ImportAsync(bytes.Manifest, bytes.Payload, Observer, cancel.Token).AsTask();
            if (fault.StartsWith("cancel", StringComparison.Ordinal))
                await Assert.ThrowsAsync<OperationCanceledException>(import).ConfigureAwait(false);
            else if (fault == "readback")
                await Assert.ThrowsExactlyAsync<InvalidDataException>(import).ConfigureAwait(false);
            else
                await Assert.ThrowsAsync<IOException>(import).ConfigureAwait(false);
        }

        CollectionAssert.AreEqual(originalPointer, await File.ReadAllBytesAsync(pointer, Token).ConfigureAwait(false));
        CollectionAssert.AreEqual(originalSlot, await File.ReadAllBytesAsync(slot, Token).ConfigureAwait(false));
        Assert.AreEqual(first.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
        using var restarted = new SmallBodySnapshotStore(temp.Root);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(first.Manifest.ManifestSha256, (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    public async Task CancellationAfterDurableCommitKeepsTheNewSnapshot()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        store.ObservePublication = (file, phase) =>
        {
            if (file == SmallBodySnapshotStore.PointerFile && phase == PublicationPhase.DirectorySynced)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
        };
        var pair = SmallBodySnapshotJson.Write(Snapshot());
        var committed = await store.ImportAsync(pair.Manifest, pair.Payload, Observer, stop.Token).ConfigureAwait(false);
        Assert.AreEqual(committed.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RestartSeparatesPointerAndSlotIntegrity(bool corruptPointer)
    {
        using var temp = new TempDirectory();
        using (var store = new SmallBodySnapshotStore(temp.Root))
            await ImportAsync(store).ConfigureAwait(false);

        var path = Path.Combine(temp.Storage, corruptPointer ? SmallBodySnapshotStore.PointerFile : "slot-0.bin");
        await File.WriteAllTextAsync(path, "corrupt", Token).ConfigureAwait(false);
        using var restarted = new SmallBodySnapshotStore(temp.Root);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.IntegrityFailure, (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Reason);
        var original = Snapshot().Manifest.ManifestSha256;
        var read = await restarted.ReadExactAsync(original, Token).ConfigureAwait(false);
        if (corruptPointer)
        {
            Assert.AreEqual(SmallBodySnapshotUnavailableReason.IntegrityFailure, read.Reason);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ImportAsync(restarted, 2).AsTask()).ConfigureAwait(false);
        }
        else
        {
            Assert.IsNotNull(read.Snapshot);
            Assert.IsTrue(await restarted.RollbackAsync(original, Observer, Token).ConfigureAwait(false));
            Assert.IsNotNull((await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot);
        }
    }

    [TestMethod]
    public async Task ConfinementAndHashFailureDoNotSubstituteCurrentSnapshot()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var first = await ImportAsync(store).ConfigureAwait(false);
        var second = await ImportAsync(store, 2).ConfigureAwait(false);
        var history = Path.Combine(temp.Storage, $"snapshot-{first.Manifest.ManifestSha256}.bin");
        var current = Path.Combine(temp.Storage, $"snapshot-{second.Manifest.ManifestSha256}.bin");
        File.Delete(history);
        File.CreateSymbolicLink(history, current);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.IntegrityFailure,
            (await store.ReadExactAsync(first.Manifest.ManifestSha256, Token).ConfigureAwait(false)).Reason);
        File.Delete(history);
        File.Copy(current, history);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.IntegrityFailure,
            (await store.ReadExactAsync(first.Manifest.ManifestSha256, Token).ConfigureAwait(false)).Reason);
        Assert.AreEqual(second.Manifest.ManifestSha256, (await store.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot?.Manifest.ManifestSha256);
    }

    [TestMethod]
    public async Task FirstPointerSyncFailureLeavesNoActivation()
    {
        using var temp = new TempDirectory();
        using (var store = new SmallBodySnapshotStore(temp.Root))
        {
            store.ObservePublication = (file, phase) =>
            {
                if (file == SmallBodySnapshotStore.PointerFile && phase == PublicationPhase.Renamed) throw new IOException("sync");
            };
            await Assert.ThrowsExactlyAsync<IOException>(() => ImportAsync(store).AsTask()).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(Path.Combine(temp.Storage, SmallBodySnapshotStore.PointerFile)));
        }
        using var restarted = new SmallBodySnapshotStore(temp.Root);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.NoActiveSnapshot, (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Reason);
        await ImportAsync(restarted).ConfigureAwait(false);
        Assert.IsNotNull((await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Snapshot);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedPointerRollbackDoesNotOverwriteOrDeleteForeignBytes(bool previouslyPublished)
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        if (previouslyPublished)
            await ImportAsync(store).ConfigureAwait(false);

        var pointer = Path.Combine(temp.Storage, SmallBodySnapshotStore.PointerFile);
        store.ObservePublication = (file, phase) =>
        {
            if (file != SmallBodySnapshotStore.PointerFile || phase != PublicationPhase.Renamed) return;
            File.WriteAllText(pointer, "{}");
            throw new IOException("Controlled interruption after the pointer lost its expected identity.");
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ImportAsync(store, 2).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("{}", await File.ReadAllTextAsync(pointer, Token).ConfigureAwait(false));

        using var restarted = new SmallBodySnapshotStore(temp.Root);
        await restarted.InitializeAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.IntegrityFailure,
            (await restarted.ReadCurrentAsync(Token).ConfigureAwait(false)).Reason);
    }

    [TestMethod]
    public async Task BoundsRetainedArchivesAndRecognizesRetiredIdentities()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var first = await ImportAsync(store).ConfigureAwait(false);
        for (var version = 1; version <= 16; version++)
        {
            var next = SmallBodySnapshotJson.Create(first.Manifest with { RetrievedUtc = first.Manifest.RetrievedUtc.AddMinutes(version) }, first.Payload);
            await store.PublishAsync(next, Token).ConfigureAwait(false);
        }
        Assert.AreEqual(SmallBodySnapshotUnavailableReason.Retired, (await store.ReadExactAsync(first.Manifest.ManifestSha256, Token).ConfigureAwait(false)).Reason);
        Assert.HasCount(16, Directory.GetFiles(temp.Storage, "snapshot-*.bin"));
        Assert.IsFalse(await store.RollbackAsync(first.Manifest.ManifestSha256, Observer, Token).ConfigureAwait(false));
    }

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationToken;
}
