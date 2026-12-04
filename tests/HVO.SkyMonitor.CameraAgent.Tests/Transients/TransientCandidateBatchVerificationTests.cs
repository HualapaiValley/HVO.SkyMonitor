using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.Transients)]
[DoNotParallelize]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class TransientCandidateBatchVerificationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ReserveBatchAsync_VerifiesSharedRawPayloadsOnceAcrossMultiCandidateBatchAndReplaysWithoutReread()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var payloadLengths = new[] { 4096, 4097, 4098 };
        var s1 = await AddPublishedRawSourceAsync(fixture, 1, payloadLengths[0], token, deleteStaged: true).ConfigureAwait(false);
        var s2 = await AddPublishedRawSourceAsync(fixture, 2, payloadLengths[1], token, deleteStaged: true).ConfigureAwait(false);
        var s3 = await AddPublishedRawSourceAsync(fixture, 3, payloadLengths[2], token, deleteStaged: true).ConfigureAwait(false);
        var sources = new[] { s1, s2, s3 };
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var keys = sources.Select(PayloadKey).ToArray();
        var bytesBefore = keys.Select(store.BytesServed).ToArray();

        const int batchSize = 16;
        var batch = Enumerable.Range(0, batchSize)
            .Select(_ => new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", sources))
            .ToArray();

        var created = await fixture.Journal.ReserveBatchAsync(batch, token).ConfigureAwait(false);
        Assert.HasCount(batchSize, created);
        Assert.IsTrue(created.All(static r => r.Disposition == TransientCandidateReservationDisposition.Created));
        Assert.AreEqual(batchSize, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(3L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.AreEqual(payloadLengths[i], store.BytesServed(keys[i]) - bytesBefore[i],
                $"Shared raw payload {i} must be verified from Silo exactly once across the {batchSize}-candidate atomic batch.");
        }

        // Replaying the exact same batch returns Existing without re-reading Silo payloads.
        var replayed = await fixture.Journal.ReserveBatchAsync(batch, token).ConfigureAwait(false);
        Assert.HasCount(batchSize, replayed);
        Assert.IsTrue(replayed.All(static r => r.Disposition == TransientCandidateReservationDisposition.Existing));
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.AreEqual(payloadLengths[i], store.BytesServed(keys[i]) - bytesBefore[i],
                $"Replaying already-reserved batch must not re-read raw payload {i}.");
        }

        // An independent ReserveAsync still performs full raw verification.
        var standalone = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", sources);
        var standaloneResult = await fixture.Journal.ReserveAsync(standalone, token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, standaloneResult.Disposition);
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.AreEqual(2L * payloadLengths[i], store.BytesServed(keys[i]) - bytesBefore[i],
                $"Standalone ReserveAsync must still verify raw payload {i} in full.");
        }
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RollsBackEntireBatchAndReverifiesWhenCommitFails()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        const int payloadLength = 2048;
        var s1 = await AddPublishedRawSourceAsync(fixture, 1, payloadLength, token, deleteStaged: true).ConfigureAwait(false);
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var key = PayloadKey(s1);
        var bytesBefore = store.BytesServed(key);

        var fault = new ThrowOnceBeforeCommit();
        using var scope = fixture.ReconstructJournal(fault);
        var sqliteJournal = (SqliteTransientCandidateJournal)scope.Journal;

        var batch = Enumerable.Range(0, 4)
            .Select(_ => new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [s1]))
            .ToArray();
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            sqliteJournal.ReserveBatchAsync(batch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false),
            "Failed atomic batch commit must leave zero committed reservations.");
        Assert.AreEqual(payloadLength, store.BytesServed(key) - bytesBefore);

        var retry = await sqliteJournal.ReserveBatchAsync(batch, token).ConfigureAwait(false);
        Assert.HasCount(4, retry);
        Assert.IsTrue(retry.All(static r => r.Disposition == TransientCandidateReservationDisposition.Created));
        Assert.AreEqual(4L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(2L * payloadLength, store.BytesServed(key) - bytesBefore,
            "Retry after uncommitted failure must re-verify the raw payload in full.");
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsNewReservationsWhenPublishedPayloadDeletedAfterFirstReservation()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await AddPublishedRawSourceAsync(fixture, 1, 4096, token, deleteStaged: true).ConfigureAwait(false);
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var key = PayloadKey(source);
        var version = store.Current(key);
        Assert.IsNotNull(version);

        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var created = await fixture.Journal.ReserveBatchAsync([first], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(created).Disposition);

        store.Delete(key, version);

        var secondBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            fixture.Journal.ReserveBatchAsync(secondBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));

        // A mixed batch containing an existing reservation plus a new reservation must still reject the new one.
        var mixedBatch = new[]
        {
            first,
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            fixture.Journal.ReserveBatchAsync(mixedBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsNewReservationsWhenPublishedPayloadCorruptedAfterFirstReservation()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await AddPublishedRawSourceAsync(fixture, 1, 4096, token, deleteStaged: true).ConfigureAwait(false);
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var key = PayloadKey(source);
        var version = store.Current(key);
        Assert.IsNotNull(version);

        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var created = await fixture.Journal.ReserveBatchAsync([first], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(created).Disposition);

        store.Damage(key, version);

        var secondBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            fixture.Journal.ReserveBatchAsync(secondBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));

        var mixedBatch = new[]
        {
            first,
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            fixture.Journal.ReserveBatchAsync(mixedBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsNewReservationsWhenStagedSidecarDeletedAfterFirstReservation()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await fixture.AddRawSourceAsync(1, 4096).ConfigureAwait(false);
        var paths = RawIngressFileStore.GetPaths(fixture.Root, source.Locator.Artifact.ArtifactId);
        Assert.IsTrue(File.Exists(paths.SidecarAbsolutePath));

        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var created = await fixture.Journal.ReserveBatchAsync([first], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(created).Disposition);

        File.Delete(paths.SidecarAbsolutePath);

        var secondBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            fixture.Journal.ReserveBatchAsync(secondBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));

        var mixedBatch = new[]
        {
            first,
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            fixture.Journal.ReserveBatchAsync(mixedBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsNewReservationsWhenStagedSidecarCorruptedAfterFirstReservation()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await fixture.AddRawSourceAsync(1, 4096).ConfigureAwait(false);
        var paths = RawIngressFileStore.GetPaths(fixture.Root, source.Locator.Artifact.ArtifactId);
        Assert.IsTrue(File.Exists(paths.SidecarAbsolutePath));

        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var created = await fixture.Journal.ReserveBatchAsync([first], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(created).Disposition);

        var bytes = await File.ReadAllBytesAsync(paths.SidecarAbsolutePath, token).ConfigureAwait(false);
        bytes[bytes.Length / 2] ^= 0x5A;
        await File.WriteAllBytesAsync(paths.SidecarAbsolutePath, bytes, token).ConfigureAwait(false);

        var secondBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            fixture.Journal.ReserveBatchAsync(secondBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));

        var mixedBatch = new[]
        {
            first,
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            fixture.Journal.ReserveBatchAsync(mixedBatch, token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsPreCancelledTokenWithoutReadingEvidence()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await AddPublishedRawSourceAsync(fixture, 1, 2048, token, deleteStaged: true).ConfigureAwait(false);
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var key = PayloadKey(source);
        var bytesBefore = store.BytesServed(key);

        var batch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source])
        };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Journal.ReserveBatchAsync(batch, cts.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(0L, store.BytesServed(key) - bytesBefore);
        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_UnreadableDurableSourceRowReturnsExistingImmediatelyAndRejectsNewWithoutLooping()
    {
        var token = TestContext.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var source = await fixture.AddRawSourceAsync(1, 512).ConfigureAwait(false);
        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var second = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        var created = await fixture.Journal.ReserveBatchAsync([first, second], timeout.Token).ConfigureAwait(false);
        Assert.HasCount(2, created);
        Assert.IsTrue(created.All(static r => r.Disposition == TransientCandidateReservationDisposition.Created));

        // Rebuild raw_captures without STRICT and store a non-blob manifest_json value so ReadSourceArtifactSnapshotAsync fails decode
        // while existing candidate source bindings (raw_capture_row_id, raw_artifact_id, payload_sha256, agent_id, state) remain valid.
        MakeRawCaptureRowUnreadable(Path.Combine(fixture.Root, "journal", "raw-ingress.db"));

        // Single-candidate and multi-candidate existing replays must return Existing immediately without spinning.
        var replayedSingle = await fixture.Journal.ReserveBatchAsync([first], timeout.Token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Existing, Assert.ContainsSingle(replayedSingle).Disposition);
        Assert.AreEqual(first.CandidateId, replayedSingle[0].Entry.CandidateId);

        var replayedPair = await fixture.Journal.ReserveBatchAsync([first, second], timeout.Token).ConfigureAwait(false);
        Assert.HasCount(2, replayedPair);
        Assert.IsTrue(replayedPair.All(static r => r.Disposition == TransientCandidateReservationDisposition.Existing));
        Assert.AreEqual(first.CandidateId, replayedPair[0].Entry.CandidateId);
        Assert.AreEqual(second.CandidateId, replayedPair[1].Entry.CandidateId);

        // A mixed batch containing an existing candidate plus a new candidate against the unreadable source must fail immediately without looping.
        var newAgainstUnreadable = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [source]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            fixture.Journal.ReserveBatchAsync([first, newAgainstUnreadable], timeout.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(2L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(1L, await fixture.ScalarLongAsync(
            $"SELECT COUNT(*) FROM transient_candidate_conflicts WHERE candidate_id = '{newAgainstUnreadable.CandidateId:N}' AND reason = 'source-evidence-invalid';")
            .ConfigureAwait(false));

        // Immediate-transaction unreadable snapshot path (ReserveBatchValidatedAsync):
        // corrupt the durable source row after the deferred snapshot succeeds.
        using var fixtureImmediate = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var sourceImmediate = await fixtureImmediate.AddRawSourceAsync(1, 512).ConfigureAwait(false);
        var existingImmediate = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [sourceImmediate]);
        _ = await fixtureImmediate.Journal.ReserveBatchAsync([existingImmediate], timeout.Token).ConfigureAwait(false);
        var corruptOnImmediate = new CorruptManifestAfterValidation(Path.Combine(fixtureImmediate.Root, "journal", "raw-ingress.db"));
        using var immediateScope = fixtureImmediate.ReconstructJournal(corruptOnImmediate);
        var immediateJournal = (SqliteTransientCandidateJournal)immediateScope.Journal;

        var immediateReplay = await immediateJournal.ReserveBatchAsync([existingImmediate], timeout.Token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Existing, Assert.ContainsSingle(immediateReplay).Disposition);
        Assert.AreEqual(existingImmediate.CandidateId, immediateReplay[0].Entry.CandidateId);

        var immediateNew = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [sourceImmediate]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            immediateJournal.ReserveBatchAsync([immediateNew], timeout.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(1L, await fixtureImmediate.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsBatchExceedingCountOrByteCapacityWithZeroWrites()
    {
        var token = TestContext.CancellationToken;

        // Count capacity exceeded by a later candidate in the batch -> zero write statements even attempted
        // (SQLite BEFORE INSERT/UPDATE/DELETE triggers raise PREWRITE_SENTINEL_VIOLATION before any rollback could hide writes).
        using var countFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 2,
            OptionalMaximumPendingBytes = 10_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        var countDbPath = Path.Combine(countFixture.Root, "journal", "raw-ingress.db");
        var countSource = await countFixture.AddRawSourceAsync(1, 100).ConfigureAwait(false);
        var countBatch = Enumerable.Range(0, 3)
            .Select(_ => new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource]))
            .ToArray();

        InstallPreWriteSentinelTriggers(countDbPath, includeConflictsAndPressure: true);
        var countException = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
            countFixture.Journal.ReserveBatchAsync(countBatch, token).AsTask()).ConfigureAwait(false);
        Assert.IsTrue(countException.ExceedsConfiguredLimit,
            "A 3-candidate batch under OptionalMaximumPendingCount=2 can never fit even on an empty queue.");
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_event_identities;").ConfigureAwait(false));
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_sources;").ConfigureAwait(false));
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        Assert.AreEqual(0L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_conflicts;").ConfigureAwait(false));

        // Positive control: a within-capacity batch MUST trip the installed pre-write sentinel before commit/rollback.
        var singleValid = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource]);
        var countSentinel = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            countFixture.Journal.ReserveBatchAsync([singleValid], token).AsTask()).ConfigureAwait(false);
        StringAssert.Contains(countSentinel.Message, "PREWRITE_SENTINEL_VIOLATION", StringComparison.Ordinal);

        DropPreWriteSentinelTriggers(countDbPath);
        var reservedSingle = await countFixture.Journal.ReserveBatchAsync([singleValid], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(reservedSingle).Disposition);

        // Temporary backpressure (1 active + 2 new > cap 2, while batch size 2 <= cap 2): zero writes attempted and ExceedsConfiguredLimit == false.
        InstallPreWriteSentinelTriggers(countDbPath, includeConflictsAndPressure: true);
        var tempBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource])
        };
        var tempException = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
            countFixture.Journal.ReserveBatchAsync(tempBatch, token).AsTask()).ConfigureAwait(false);
        Assert.IsFalse(tempException.ExceedsConfiguredLimit,
            "A 2-candidate batch under OptionalMaximumPendingCount=2 is temporary backpressure once active items drain.");
        Assert.AreEqual(1L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        DropPreWriteSentinelTriggers(countDbPath);

        // Held-byte capacity exceeded by a later candidate's distinct raw source -> zero write statements attempted across all tables.
        using var byteFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 10,
            OptionalMaximumPendingBytes = 150,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        var byteDbPath = Path.Combine(byteFixture.Root, "journal", "raw-ingress.db");
        var firstSource = await byteFixture.AddRawSourceAsync(1, 100).ConfigureAwait(false);
        var secondSource = await byteFixture.AddRawSourceAsync(2, 100).ConfigureAwait(false);
        var byteBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [firstSource]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [secondSource])
        };

        InstallPreWriteSentinelTriggers(byteDbPath, includeConflictsAndPressure: true);
        var byteException = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
            byteFixture.Journal.ReserveBatchAsync(byteBatch, token).AsTask()).ConfigureAwait(false);
        Assert.IsTrue(byteException.ExceedsConfiguredLimit,
            "A batch requiring 200 distinct held bytes under OptionalMaximumPendingBytes=150 can never fit even on an empty queue.");
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_event_identities;").ConfigureAwait(false));
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_sources;").ConfigureAwait(false));
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        Assert.AreEqual(0L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_conflicts;").ConfigureAwait(false));

        // Positive control for byte fixture: within-capacity batch trips the sentinel, then succeeds once dropped.
        var validByte = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [firstSource]);
        var byteSentinel = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            byteFixture.Journal.ReserveBatchAsync([validByte], token).AsTask()).ConfigureAwait(false);
        StringAssert.Contains(byteSentinel.Message, "PREWRITE_SENTINEL_VIOLATION", StringComparison.Ordinal);

        DropPreWriteSentinelTriggers(byteDbPath);
        var reservedByte = await byteFixture.Journal.ReserveBatchAsync([validByte], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(reservedByte).Disposition);
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsSingleCandidateExceedingByteCeilingEvenWhenSourcesAreAlreadyHeld()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 8,
            OptionalMaximumPendingBytes = 500_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        using var runtime = fixture.CreateRuntimeStore();
        await runtime.InitializeAsync(token).ConfigureAwait(false);

        // Stage 3 context sources of 204,800 bytes each (614,400 bytes > 500,000-byte ceiling).
        // Mark Seq 1 and Seq 2 as history, keep Seq 3 as pending charged stage so all 3 are already held
        // and a single candidate replaces Seq 3's charged stage (projectedCount == count, additionalBytes == 0).
        for (var sequence = 1; sequence <= 3; sequence++)
        {
            var context = await fixture.CreateLaneContextAsync(sequence, 204_800).ConfigureAwait(false);
            await fixture.Journal.StageCaptureAsync(context, token).ConfigureAwait(false);
            await fixture.ExecuteAsync(
                "UPDATE capture_lane_work SET state = 'completed', lease_token = NULL, lease_owner = NULL, lease_expires_unix_ms = NULL WHERE state = 'leased';")
                .ConfigureAwait(false);
            if (sequence <= 2)
            {
                var frame = await runtime.ReadNextAsync(token).ConfigureAwait(false);
                Assert.IsNotNull(frame);
                await runtime.MarkCausalCompletionAsync(frame.RawCaptureRowId, "processed", true, token).ConfigureAwait(false);
            }
        }
        var window = await runtime.LoadWindowAsync("agent", 3, [-2, -1, 0], token).ConfigureAwait(false);
        Assert.HasCount(3, window);
        var sources = new[] { window[-2].Source, window[-1].Source, window[0].Source };

        var dbPath = Path.Combine(fixture.Root, "journal", "raw-ingress.db");
        InstallPreWriteSentinelTriggers(dbPath, includeConflictsAndPressure: true);
        try
        {
            var singleBatch = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", sources);
            var batchException = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
                fixture.Journal.ReserveBatchAsync([singleBatch], token).AsTask()).ConfigureAwait(false);
            Assert.IsTrue(batchException.ExceedsConfiguredLimit,
                "A single candidate requiring 614,400 distinct held bytes must exceed OptionalMaximumPendingBytes=500,000 even when all 3 sources are already held.");
            Assert.IsTrue(batchException.CannotClearWhileWaiting);
        }
        finally
        {
            DropPreWriteSentinelTriggers(dbPath);
        }

        // Standalone ReserveAsync must also enforce the byte ceiling even when all sources are already held.
        var singleDirect = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", sources);
        var directException = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
            fixture.Journal.ReserveAsync(singleDirect, token).AsTask()).ConfigureAwait(false);
        Assert.IsTrue(directException.ExceedsConfiguredLimit);
        Assert.IsTrue(directException.CannotClearWhileWaiting);

        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_event_identities;").ConfigureAwait(false));
        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_sources;").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsFullyReservedBatchOnRestartWhenByteOrCountCeilingTightenedWithZeroWrites()
    {
        var token = TestContext.CancellationToken;

        // Part 1: 1 already-reserved candidate referencing 3 x 204,800-byte sources (614,400 bytes total),
        // reopened under a tightened 500,000-byte ceiling -> rejects with ExceedsConfiguredLimit + HasExistingBatchReservations and zero SQLite writes.
        using var byteFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 8,
            OptionalMaximumPendingBytes = 10_000_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        var s1 = await byteFixture.AddRawSourceAsync(1, 204_800).ConfigureAwait(false);
        var s2 = await byteFixture.AddRawSourceAsync(2, 204_800).ConfigureAwait(false);
        var s3 = await byteFixture.AddRawSourceAsync(3, 204_800).ConfigureAwait(false);
        var byteCandidate = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [s1, s2, s3]);
        var createdByte = await byteFixture.Journal.ReserveBatchAsync([byteCandidate], token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, Assert.ContainsSingle(createdByte).Disposition);

        var byteDbPath = Path.Combine(byteFixture.Root, "journal", "raw-ingress.db");
        using (var tightenedScope = byteFixture.ReconstructJournal(limits: new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 8,
            OptionalMaximumPendingBytes = 500_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }))
        {
            var tightenedJournal = (SqliteTransientCandidateJournal)tightenedScope.Journal;
            InstallPreWriteSentinelTriggers(byteDbPath, includeConflictsAndPressure: true);
            try
            {
                var exception = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
                    tightenedJournal.ReserveBatchAsync([byteCandidate], token).AsTask()).ConfigureAwait(false);
                Assert.IsTrue(exception.ExceedsConfiguredLimit);
                Assert.IsTrue(exception.CannotClearWhileWaiting);
                Assert.IsTrue(exception.HasExistingBatchReservations);
            }
            finally
            {
                DropPreWriteSentinelTriggers(byteDbPath);
            }
        }
        Assert.AreEqual(1L, await byteFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));

        // Positive control: exact 614,400-byte ceiling still allows existing replay cleanly.
        using (var exactScope = byteFixture.ReconstructJournal(limits: new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 8,
            OptionalMaximumPendingBytes = 614_400,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }))
        {
            var exactJournal = (SqliteTransientCandidateJournal)exactScope.Journal;
            var replayed = await exactJournal.ReserveBatchAsync([byteCandidate], token).ConfigureAwait(false);
            Assert.AreEqual(TransientCandidateReservationDisposition.Existing, Assert.ContainsSingle(replayed).Disposition);
        }

        // Part 2: 2 already-reserved candidates reopened under tightened count ceiling 1 -> rejects with zero SQLite writes.
        using var countFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 4,
            OptionalMaximumPendingBytes = 10_000_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        var countSource = await countFixture.AddRawSourceAsync(1, 1024).ConfigureAwait(false);
        var countBatch = new[]
        {
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource]),
            new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [countSource])
        };
        var createdCount = await countFixture.Journal.ReserveBatchAsync(countBatch, token).ConfigureAwait(false);
        Assert.HasCount(2, createdCount);
        Assert.IsTrue(createdCount.All(static item => item.Disposition == TransientCandidateReservationDisposition.Created));

        var countDbPath = Path.Combine(countFixture.Root, "journal", "raw-ingress.db");
        using (var tightenedCountScope = countFixture.ReconstructJournal(limits: new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 1,
            OptionalMaximumPendingBytes = 10_000_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        }))
        {
            var tightenedCountJournal = (SqliteTransientCandidateJournal)tightenedCountScope.Journal;
            InstallPreWriteSentinelTriggers(countDbPath, includeConflictsAndPressure: true);
            try
            {
                var exception = await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() =>
                    tightenedCountJournal.ReserveBatchAsync(countBatch, token).AsTask()).ConfigureAwait(false);
                Assert.IsTrue(exception.ExceedsConfiguredLimit);
                Assert.IsTrue(exception.CannotClearWhileWaiting);
                Assert.IsTrue(exception.HasExistingBatchReservations);
            }
            finally
            {
                DropPreWriteSentinelTriggers(countDbPath);
            }
        }
        Assert.AreEqual(2L, await countFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates WHERE source_hold_released = 0;").ConfigureAwait(false));

        // Positive control: count ceiling 2 still allows existing replay cleanly.
        using var exactCountScope = countFixture.ReconstructJournal(limits: new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 2,
            OptionalMaximumPendingBytes = 10_000_000,
            OptionalMaximumOldestAgeMinutes = 60,
            PressureRecoveryPercent = 80
        });
        var exactCountJournal = (SqliteTransientCandidateJournal)exactCountScope.Journal;
        var replayedCount = await exactCountJournal.ReserveBatchAsync(countBatch, token).ConfigureAwait(false);
        Assert.HasCount(2, replayedCount);
        Assert.IsTrue(replayedCount.All(static item => item.Disposition == TransientCandidateReservationDisposition.Existing));
    }

    [TestMethod]
    public async Task ReserveBatchAsync_RejectsEventAgentConflictsWithinBatchAndAgainstStoredEventWithZeroWrites()
    {
        var token = TestContext.CancellationToken;

        // Intra-batch event-agent conflict -> zero event identities, candidate rows, candidate sources, or retention holds written.
        using var intraFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var intraDbPath = Path.Combine(intraFixture.Root, "journal", "raw-ingress.db");
        var intraSourceA = await AddRawSourceForAgentAsync(intraFixture, "agent-a", 1, 256, token).ConfigureAwait(false);
        var intraSourceB = await AddRawSourceForAgentAsync(intraFixture, "agent-b", 2, 256, token).ConfigureAwait(false);
        var sharedEventId = Guid.NewGuid();
        var intraFirst = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent-a", [intraSourceA]);
        var intraSecond = new TransientCandidateReservation(Guid.NewGuid(), sharedEventId, "agent-a", [intraSourceA]);
        var intraConflict = new TransientCandidateReservation(Guid.NewGuid(), sharedEventId, "agent-b", [intraSourceB]);

        InstallPreWriteSentinelTriggers(intraDbPath, includeConflictsAndPressure: false);
        await Assert.ThrowsExactlyAsync<TransientCandidateIdentityConflictException>(() =>
            intraFixture.Journal.ReserveBatchAsync([intraFirst, intraSecond, intraConflict], token).AsTask()).ConfigureAwait(false);
        DropPreWriteSentinelTriggers(intraDbPath);
        Assert.AreEqual(0L, await intraFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_event_identities;").ConfigureAwait(false));
        Assert.AreEqual(0L, await intraFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(0L, await intraFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_sources;").ConfigureAwait(false));
        Assert.AreEqual(0L, await intraFixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        Assert.AreEqual(1L, await intraFixture.ScalarLongAsync(
            $"SELECT COUNT(*) FROM transient_candidate_conflicts WHERE candidate_id = '{intraConflict.CandidateId:N}' AND reason = 'event-agent-conflict';")
            .ConfigureAwait(false));

        // Conflict against an already-stored event -> zero new event identities, candidate rows, sources, or holds written for earlier candidates in the batch.
        using var storedFixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var storedDbPath = Path.Combine(storedFixture.Root, "journal", "raw-ingress.db");
        var storedSourceA = await AddRawSourceForAgentAsync(storedFixture, "agent-a", 1, 256, token).ConfigureAwait(false);
        var storedSourceB = await AddRawSourceForAgentAsync(storedFixture, "agent-b", 2, 256, token).ConfigureAwait(false);
        var storedEventId = Guid.NewGuid();
        var storedReservation = new TransientCandidateReservation(Guid.NewGuid(), storedEventId, "agent-a", [storedSourceA]);
        var storedResult = await storedFixture.Journal.ReserveAsync(storedReservation, token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, storedResult.Disposition);

        var batchFirst = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent-a", [storedSourceA]);
        var batchConflict = new TransientCandidateReservation(Guid.NewGuid(), storedEventId, "agent-b", [storedSourceB]);
        InstallPreWriteSentinelTriggers(storedDbPath, includeConflictsAndPressure: false);
        await Assert.ThrowsExactlyAsync<TransientCandidateIdentityConflictException>(() =>
            storedFixture.Journal.ReserveBatchAsync([batchFirst, batchConflict], token).AsTask()).ConfigureAwait(false);
        DropPreWriteSentinelTriggers(storedDbPath);
        Assert.AreEqual(1L, await storedFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_event_identities;").ConfigureAwait(false));
        Assert.AreEqual(1L, await storedFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(1L, await storedFixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidate_sources;").ConfigureAwait(false));
        Assert.AreEqual(1L, await storedFixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        Assert.AreEqual(1L, await storedFixture.ScalarLongAsync(
            $"SELECT COUNT(*) FROM transient_candidate_conflicts WHERE candidate_id = '{batchConflict.CandidateId:N}' AND reason = 'event-agent-conflict';")
            .ConfigureAwait(false));
    }

    private static string PayloadKey(TransientSourceEvidenceReferenceV1 source) => SiloObjectNamespace.PayloadKey(
        SiloRetentionClass.Full,
        Convert.ToHexStringLower(Convert.FromHexString(source.Locator.Artifact.ChecksumSha256)));

    private static async Task<TransientSourceEvidenceReferenceV1> AddRawSourceForAgentAsync(
        SqliteTransientCandidateJournalTests.Fixture fixture,
        string agentId,
        int sequence,
        long payloadLength,
        CancellationToken token)
    {
        var captureId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        var payload = Enumerable.Range(0, checked((int)payloadLength)).Select(static value => (byte)value).ToArray();
        var payloadSha256 = Convert.ToHexString(SHA256.HashData(payload));
        var now = new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
        var observed = now.AddSeconds(-sequence - 1);
        var configuration = new CameraModuleConfig(
            new ObservatoryLocation(35, -113, 500, "UTC"),
            new CameraModuleDescriptor("Test"),
            new CameraRigConfig(
                new SensorProfile(
                    "test-sensor", checked((int)payloadLength), 1, 1, SensorColorMode.Mono, CameraPixelFormat.Mono8,
                    SensorRecipeVersion: "sensor-v1"),
                new OpticsProfile("EquidistantFisheye", 0, 180, 0),
                new RigOrientation(90, 0, 0),
                new PipelineExposureProfile(
                    TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1, 1),
                ProfileVersion: "rig-v1"),
            CapturePipelineConfig.Empty,
            AgentId: agentId);
        var frame = new CameraFrame(
            observed,
            payload.Length,
            1,
            CameraPixelFormat.Mono8,
            payload,
            new FrameMetadata(TimeSpan.FromSeconds(1), 1, double.NaN, "Test"),
            payload.Length);
        var submission = new CaptureLoopSubmission(
            new CaptureRequest(
                observed,
                TimeSpan.FromSeconds(1),
                CaptureMode.Still,
                new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null)),
            new CaptureResult(
                frame,
                new CaptureSetpoint(TimeSpan.FromSeconds(1), 1, null, null),
                TimeSpan.Zero,
                CaptureMode.Still,
                false),
            observed,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);
        var identity = new RawCaptureIdentity(agentId, sequence, captureId, artifactId);
        var descriptor = RawCaptureDescriptorFactory.Create(configuration, submission, identity, payloadSha256, now);
        var paths = RawIngressFileStore.GetPaths(fixture.Root, observed, artifactId);
        var manifest = new ArtifactManifestV2(
            ArtifactManifestV2.CurrentSchemaVersion,
            descriptor,
            paths.PayloadRelativePath,
            null);
        var manifestJson = CaptureContractJson.Serialize(manifest);
        var manifestSha256 = CaptureContractJson.ComputeManifestSha256(manifestJson);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.PayloadAbsolutePath)!);
        await File.WriteAllBytesAsync(paths.PayloadAbsolutePath, payload, token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(paths.SidecarAbsolutePath, manifestJson, token).ConfigureAwait(false);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fixture.Root, "journal", "raw-ingress.db"),
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        using (var assignment = connection.CreateCommand())
        {
            assignment.Transaction = transaction;
            assignment.CommandText = """
                INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
                VALUES ($capture, $artifact, $agent, $sequence);
                """;
            assignment.Parameters.AddWithValue("$capture", captureId.ToString("N"));
            assignment.Parameters.AddWithValue("$artifact", artifactId.ToString("N"));
            assignment.Parameters.AddWithValue("$agent", agentId);
            assignment.Parameters.AddWithValue("$sequence", sequence);
            await assignment.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        using (var raw = connection.CreateCommand())
        {
            raw.Transaction = transaction;
            raw.CommandText = """
                INSERT INTO raw_captures(
                    capture_id, raw_artifact_id, agent_id, capture_sequence,
                    descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
                    payload_relative_path, sidecar_relative_path, manifest_json,
                    exposure_started_unix_ms, durable_ingress_unix_ms, committed_unix_ms,
                    state, retention_hold)
                VALUES ($capture, $artifact, $agent, $sequence, $descriptor, $manifest,
                    $payload, $length, $payload_path, $sidecar_path, $manifest_json, $now, $now,
                    $now, 'committed', 0);
                """;
            raw.Parameters.AddWithValue("$capture", captureId.ToString("N"));
            raw.Parameters.AddWithValue("$artifact", artifactId.ToString("N"));
            raw.Parameters.AddWithValue("$agent", agentId);
            raw.Parameters.AddWithValue("$sequence", sequence);
            raw.Parameters.AddWithValue("$descriptor", CaptureContractJson.ComputeDescriptorSha256(descriptor));
            raw.Parameters.AddWithValue("$manifest", manifestSha256);
            raw.Parameters.AddWithValue("$payload", payloadSha256);
            raw.Parameters.AddWithValue("$length", payloadLength);
            raw.Parameters.AddWithValue("$payload_path", paths.PayloadRelativePath);
            raw.Parameters.AddWithValue("$sidecar_path", paths.SidecarRelativePath);
            raw.Parameters.AddWithValue("$manifest_json", manifestJson);
            raw.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            await raw.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return new TransientSourceEvidenceReferenceV1(
            TransientSourceEvidenceReferenceV1.CurrentSchemaVersion,
            Guid.NewGuid(),
            new TransientWholeArtifactLocatorV1(
                TransientWholeArtifactLocatorV1.CurrentSchemaVersion,
                TransientSourceLocatorKind.WholeArtifact,
                new TransientArtifactReferenceV1(
                    artifactId,
                    FrameArtifactRole.Raw,
                    descriptor.Artifact.Variant,
                    ProcessingIdentity.CreateRecipeIdentity(descriptor.Artifact.Recipe).IdentitySha256,
                    payloadSha256)),
            descriptor.Timing.ExposureStartedUtc,
            descriptor.Timing.ExposureEndedUtc,
            TransientTimingQuality.Reported,
            new TransientTimingProvenanceV1("camera", "v1"));
    }

    private static async Task<TransientSourceEvidenceReferenceV1> AddPublishedRawSourceAsync(
        SqliteTransientCandidateJournalTests.Fixture fixture,
        int sequence,
        long payloadLength,
        CancellationToken token,
        bool deleteStaged = false)
    {
        var source = await fixture.AddRawSourceAsync(sequence, payloadLength).ConfigureAwait(false);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fixture.Root, "journal", "raw-ingress.db"),
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT capture_id, agent_id, capture_sequence, descriptor_sha256, manifest_sha256,
                   payload_sha256, payload_length, payload_relative_path, sidecar_relative_path,
                   manifest_json, exposure_started_unix_ms, durable_ingress_unix_ms
            FROM raw_captures
            WHERE raw_artifact_id = $artifact;
            """;
        command.Parameters.AddWithValue("$artifact", source.Locator.Artifact.ArtifactId.ToString("N"));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        var manifestBytes = (byte[])reader.GetValue(9);
        var manifest = CaptureContractJson.ParseManifest(manifestBytes).Document!.Manifest;
        var payloadRelativePath = reader.GetString(7);
        var sidecarRelativePath = reader.GetString(8);
        var entry = new RawIngressJournalEntry(
            reader.GetString(1),
            reader.GetInt64(2),
            Guid.ParseExact(reader.GetString(0), "N"),
            source.Locator.Artifact.ArtifactId,
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6),
            payloadRelativePath,
            sidecarRelativePath,
            manifestBytes,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)));
        var payloadPath = Path.Combine(fixture.Root, payloadRelativePath);
        var sidecarPath = Path.Combine(fixture.Root, sidecarRelativePath);
        var pixels = await File.ReadAllBytesAsync(payloadPath, token).ConfigureAwait(false);
        var draft = RawCaptureIngress.CreateSiloDraft(entry, manifest, "raw-1");
        if (draft.ToUtc <= draft.FromUtc)
        {
            draft = draft with { ToUtc = draft.FromUtc.AddSeconds(1) };
        }
        await SiloInfrastructureFixture.ProductStorage(fixture.Root).PublishAsync(
            draft,
            (member, readToken) => SiloArtifactStorage.OpenMemoryAsync(
                member.Role == "raw" ? pixels : entry.ManifestJson, readToken),
            token).ConfigureAwait(false);
        if (deleteStaged)
        {
            File.Delete(payloadPath);
            File.Delete(sidecarPath);
        }
        return source;
    }

    private sealed class ThrowOnceBeforeCommit : ITransientCandidateFaultInjector
    {
        private int tripped;

        public void Inject(TransientCandidateFaultPoint point)
        {
            if (point == TransientCandidateFaultPoint.BeforeReservationCommit && Interlocked.Exchange(ref tripped, 1) == 0)
                throw new IOException("Simulated failure before durable reservation commit.");
        }
    }

    private static void MakeRawCaptureRowUnreadable(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = OFF;
            CREATE TABLE raw_captures_corrupt AS SELECT * FROM raw_captures;
            DROP TABLE raw_captures;
            ALTER TABLE raw_captures_corrupt RENAME TO raw_captures;
            UPDATE raw_captures SET manifest_json = 'not-a-blob';
            """;
        command.ExecuteNonQuery();
    }

    private static readonly string[] SentinelTables =
    [
        "transient_event_identities",
        "transient_candidates",
        "transient_candidate_sources",
        "raw_captures",
        "transient_capture_work",
        "capture_lane_definitions",
        "transient_candidate_conflicts"
    ];

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test helper interpolates only private constant table and trigger names.")]
    private static void InstallPreWriteSentinelTriggers(string databasePath, bool includeConflictsAndPressure)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        foreach (var table in SentinelTables)
        {
            if (!includeConflictsAndPressure &&
                table is "transient_candidate_conflicts" or "capture_lane_definitions")
            {
                continue;
            }
            foreach (var (suffix, sqlOp) in SentinelOperations)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"""
                    CREATE TRIGGER IF NOT EXISTS trg_prewrite_sentinel_{table}_{suffix}
                    BEFORE {sqlOp} ON {table}
                    BEGIN
                        SELECT RAISE(ABORT, 'PREWRITE_SENTINEL_VIOLATION:{table}:{sqlOp}');
                    END;
                    """;
                command.ExecuteNonQuery();
            }
        }
    }

    private static readonly (string Suffix, string SqlOp)[] SentinelOperations =
    [
        ("insert", "INSERT"),
        ("update", "UPDATE"),
        ("delete", "DELETE")
    ];

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test helper interpolates only private constant table and trigger names.")]
    private static void DropPreWriteSentinelTriggers(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        foreach (var table in SentinelTables)
        {
            foreach (var op in new[] { "insert", "update", "delete" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"DROP TRIGGER IF EXISTS trg_prewrite_sentinel_{table}_{op};";
                command.ExecuteNonQuery();
            }
        }
    }

    private sealed class CorruptManifestAfterValidation(string databasePath) : ITransientCandidateFaultInjector
    {
        private int tripped;

        public void Inject(TransientCandidateFaultPoint point)
        {
            if (point == TransientCandidateFaultPoint.AfterReservationValidation && Interlocked.Exchange(ref tripped, 1) == 0)
            {
                MakeRawCaptureRowUnreadable(databasePath);
            }
        }
    }
}
