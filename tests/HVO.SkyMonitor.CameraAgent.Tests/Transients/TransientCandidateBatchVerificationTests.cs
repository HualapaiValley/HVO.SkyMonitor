using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.AgentCore;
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

    private static string PayloadKey(TransientSourceEvidenceReferenceV1 source) => SiloObjectNamespace.PayloadKey(
        SiloRetentionClass.Full,
        Convert.ToHexStringLower(Convert.FromHexString(source.Locator.Artifact.ChecksumSha256)));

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
}
