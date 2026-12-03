using System.Reflection;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
public sealed class CausalSatelliteSnapshotFaultTests : OrbitalStoreTestBase
{
    // The reader's real store has no read seam for injecting foreign cancellation.
    private static readonly Func<Exception, CancellationToken, OrbitalSnapshotUnavailableReason?> MapFault =
        typeof(OrbitalSnapshotReader).GetMethod("MapFault", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Exception, CancellationToken, OrbitalSnapshotUnavailableReason?>>();

    [TestMethod]
    public async Task SnapshotStorageWarningsAreThrottledAcrossPollsAndRearmedAfterRecovery()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        var clock = new OrbitalElementsStoreTestData.Clock(OrbitalElementsStoreTestData.Start);
        using var store = OrbitalElementsStoreTestData.Open(root, clock);
        var first = OrbitalElementsStoreTestData.Build("first-healthy");
        var second = OrbitalElementsStoreTestData.Build("second-healthy", "43013");
        var active = OrbitalElementsStoreTestData.Build("test-outage", "25544", "43013");
        await OrbitalElementsStoreTestData.PublishAsync(store, clock, first).ConfigureAwait(false);
        await OrbitalElementsStoreTestData.PublishAsync(store, clock, second).ConfigureAwait(false);
        await OrbitalElementsStoreTestData.PublishAsync(store, clock, active).ConfigureAwait(false);

        var warningClock = new ExposureTestTimeProvider(clock.GetUtcNow());
        var logger = new OrbitalTestLogger<OrbitalSnapshotReader>();
        var reader = new OrbitalSnapshotReader(store, configured: true, logger, warningClock);
        var manifestPath = store.ManifestPath(active.Manifest);
        var warningTimestamp = warningClock.GetTimestamp();
        await AssertAvailableAsync(first.Manifest).ConfigureAwait(false);

        using (new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await AssertOutageAsync().ConfigureAwait(false);
            AssertWarnings(1);
            for (var tick = 0; tick < 8; tick++)
            {
                warningClock.Advance(TimeSpan.FromMilliseconds(250));
                await AssertAvailableAsync(first.Manifest).ConfigureAwait(false);
                Assert.AreEqual(OrbitalSnapshotUnavailableReason.StorageUnavailable,
                    (await reader.ReadCurrentAsync(token).ConfigureAwait(false)).UnavailableReason);
                await AssertOutageAsync().ConfigureAwait(false);
            }

            warningClock.Advance(TimeSpan.FromMinutes(1) - warningClock.GetElapsedTime(warningTimestamp) - TimeSpan.FromTicks(1));
            await AssertOutageAsync().ConfigureAwait(false);
            AssertWarnings(1);
            warningClock.Advance(TimeSpan.FromTicks(1));
            await AssertOutageAsync().ConfigureAwait(false);
            AssertWarnings(2);
        }

        var recovered = await reader.ReadCurrentAsync(token).ConfigureAwait(false);
        Assert.AreEqual(active.Manifest, recovered.Snapshot?.Manifest.ManifestSha256);
        AssertWarnings(2);
        // Fill the shared cache so the next exact read has to load the affected snapshot again.
        await AssertAvailableAsync(first.Manifest).ConfigureAwait(false);
        await AssertAvailableAsync(second.Manifest).ConfigureAwait(false);
        using (new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await AssertOutageAsync().ConfigureAwait(false);
            AssertWarnings(3);
        }

        async Task AssertAvailableAsync(string manifest)
        {
            var result = await reader.ReadExactAsync(manifest, token).ConfigureAwait(false);
            Assert.AreEqual(manifest, result.Snapshot?.Manifest.ManifestSha256);
        }

        async Task AssertOutageAsync()
        {
            var result = await reader.ReadExactAsync(active.Manifest, token).ConfigureAwait(false);
            Assert.AreEqual(OrbitalSnapshotUnavailableReason.StorageUnavailable, result.UnavailableReason);
        }

        void AssertWarnings(int count)
        {
            var entries = logger.Entries.Where(static entry => entry.EventId == 7720).ToArray();
            Assert.HasCount(count, entries);
            Assert.IsTrue(entries.All(static entry => entry.Level == LogLevel.Warning));
        }
    }

    [TestMethod]
    public void MapFaultDistinguishesForeignCancellationFromCallerCancellation()
    {
        var canceled = new CancellationToken(canceled: true);
        var foreignCancellation = new OperationCanceledException(canceled);
        var fileCancellation = new FileSystemFaultException(FileSystemFaultKind.Cancelled, "orbital-read", "fixture", foreignCancellation);

        Assert.IsNull(MapFault(foreignCancellation, CancellationToken.None));
        Assert.AreEqual(OrbitalSnapshotUnavailableReason.StorageUnavailable, MapFault(fileCancellation, CancellationToken.None));
        Assert.IsNull(MapFault(fileCancellation, canceled));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task GetAttributesIoFaultIsClassifiedAsStorageUnavailable()
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        var clock = new OrbitalElementsStoreTestData.Clock(OrbitalElementsStoreTestData.Start);
        using var store = OrbitalElementsStoreTestData.Open(root, clock);
        await store.InitializeAsync(token).ConfigureAwait(false);
        var path = Path.Combine(root, "manifests", new string('x', 4096));

        var fault = await Assert.ThrowsExactlyAsync<PathTooLongException>(() => store.ReadVerifiedFileAsync(
            path, 1, 1, OrbitalElementsStoreTestData.Sha('A'), token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(OrbitalSnapshotUnavailableReason.StorageUnavailable, MapFault(fault, token));
    }

    [TestMethod]
    public async Task ExactReadDistinguishesMissingOrNonFileSnapshotBytesFromTransientIo()
    {
        var root = CreateRoot();
        var clock = new OrbitalElementsStoreTestData.Clock(OrbitalElementsStoreTestData.Start);
        using var store = OrbitalElementsStoreTestData.Open(root, clock);
        var candidate = OrbitalElementsStoreTestData.Build("fault-classification", "25544");
        await OrbitalElementsStoreTestData.PublishAsync(store, clock, candidate).ConfigureAwait(false);
        var reader = new OrbitalSnapshotReader(store, configured: true, NullLogger<OrbitalSnapshotReader>.Instance);
        var path = store.ManifestPath(candidate.Manifest);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.AreEqual(OrbitalSnapshotUnavailableReason.StorageUnavailable, (await ReadAsync().ConfigureAwait(false)).UnavailableReason);
        }

        var backup = path + ".backup";
        File.Move(path, backup);
        Assert.AreEqual(OrbitalSnapshotUnavailableReason.IntegrityFailure, (await ReadAsync().ConfigureAwait(false)).UnavailableReason);
        Directory.CreateDirectory(path);
        Assert.AreEqual(OrbitalSnapshotUnavailableReason.IntegrityFailure, (await ReadAsync().ConfigureAwait(false)).UnavailableReason);
        Directory.Delete(path);
        File.Move(backup, path);

        Assert.IsFalse(store.IsPinned(candidate.Manifest));
        Assert.IsEmpty(reader.CachedIdentities());
        var recovered = await ReadAsync().ConfigureAwait(false);
        Assert.AreEqual(candidate.Manifest, recovered.Snapshot?.Manifest.ManifestSha256);
        Assert.IsNull(recovered.UnavailableReason);

        ValueTask<OrbitalSnapshotReadResult> ReadAsync() => reader.ReadExactAsync(candidate.Manifest, CancellationToken.None);
    }
}
