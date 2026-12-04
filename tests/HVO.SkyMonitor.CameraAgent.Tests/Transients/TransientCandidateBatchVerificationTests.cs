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
    public async Task ReserveWithBatchVerificationAsync_VerifiesSharedRawPayloadsOnceAcrossMultiCandidateBatch()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        var payloadLengths = new[] { 4096, 4097, 4098 };
        var s1 = await AddPublishedRawSourceAsync(fixture, 1, payloadLengths[0], token).ConfigureAwait(false);
        var s2 = await AddPublishedRawSourceAsync(fixture, 2, payloadLengths[1], token).ConfigureAwait(false);
        var s3 = await AddPublishedRawSourceAsync(fixture, 3, payloadLengths[2], token).ConfigureAwait(false);
        var sources = new[] { s1, s2, s3 };
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var keys = sources.Select(static source => SiloObjectNamespace.PayloadKey(
            SiloRetentionClass.Full,
            Convert.ToHexStringLower(Convert.FromHexString(source.Locator.Artifact.ChecksumSha256)))).ToArray();
        var bytesBefore = keys.Select(store.BytesServed).ToArray();

        var verified = new HashSet<SqliteTransientCandidateJournal.VerifiedTransientSource>();
        const int batchSize = 16;
        for (var i = 0; i < batchSize; i++)
        {
            var reservation = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", sources);
            var result = await fixture.Journal.ReserveWithBatchVerificationAsync(reservation, verified, token).ConfigureAwait(false);
            Assert.AreEqual(TransientCandidateReservationDisposition.Created, result.Disposition);
            Assert.HasCount(3, verified);
        }

        Assert.AreEqual(batchSize, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));
        Assert.AreEqual(3L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM raw_captures WHERE retention_hold != 0;").ConfigureAwait(false));
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.AreEqual(payloadLengths[i], store.BytesServed(keys[i]) - bytesBefore[i],
                $"Shared raw payload {i} must be verified from Silo exactly once across the {batchSize}-candidate batch.");
        }

        // An independent ReserveAsync without batch state still performs full raw verification.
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
    public async Task ReserveWithBatchVerificationAsync_DoesNotCacheVerifiedSourcesWhenCommitFails()
    {
        var token = TestContext.CancellationToken;
        using var fixture = await SqliteTransientCandidateJournalTests.Fixture.CreateAsync().ConfigureAwait(false);
        const int payloadLength = 2048;
        var s1 = await AddPublishedRawSourceAsync(fixture, 1, payloadLength, token).ConfigureAwait(false);
        var store = SiloInfrastructureFixture.GetOrCreateBucket(fixture.Root).Store;
        var key = SiloObjectNamespace.PayloadKey(
            SiloRetentionClass.Full,
            Convert.ToHexStringLower(Convert.FromHexString(s1.Locator.Artifact.ChecksumSha256)));
        var bytesBefore = store.BytesServed(key);

        var fault = new ThrowOnceBeforeCommit();
        using var scope = fixture.ReconstructJournal(fault);
        var sqliteJournal = (SqliteTransientCandidateJournal)scope.Journal;
        var verified = new HashSet<SqliteTransientCandidateJournal.VerifiedTransientSource>();

        var first = new TransientCandidateReservation(Guid.NewGuid(), Guid.NewGuid(), "agent", [s1]);
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            sqliteJournal.ReserveWithBatchVerificationAsync(first, verified, token).AsTask()).ConfigureAwait(false);
        Assert.IsEmpty(verified, "Failed commit must not mark raw sources as verified.");
        Assert.AreEqual(payloadLength, store.BytesServed(key) - bytesBefore);

        var retry = await sqliteJournal.ReserveWithBatchVerificationAsync(first, verified, token).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, retry.Disposition);
        Assert.HasCount(1, verified);
        Assert.AreEqual(2L * payloadLength, store.BytesServed(key) - bytesBefore,
            "Retry after uncommitted failure must re-verify the raw payload in full.");
    }

    private static async Task<TransientSourceEvidenceReferenceV1> AddPublishedRawSourceAsync(
        SqliteTransientCandidateJournalTests.Fixture fixture,
        int sequence,
        long payloadLength,
        CancellationToken token)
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
            reader.GetString(8),
            manifestBytes,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)));
        var pixels = await File.ReadAllBytesAsync(Path.Combine(fixture.Root, payloadRelativePath), token).ConfigureAwait(false);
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
