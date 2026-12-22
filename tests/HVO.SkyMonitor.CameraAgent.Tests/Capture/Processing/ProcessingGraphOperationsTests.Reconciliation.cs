using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task ReplayAdmissionWaitsForSiloRetentionBeforeCommittingPins()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-replay-retention");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var live = await CompleteProjectedSceneLiveAsync(root, new string('7', 64), new string('6', 64))
                .ConfigureAwait(false);
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            var submission = new ProcessingReplaySubmission(live.CaptureId, live.RevisionId, live.ArtifactId);
            var lifecycle = RawIngressLifecycleLock.ForRoot(root);
            var commandCount = CountRows(root, "processing_graph_commands");
            var rawPins = ReadRawPinEvidence(root);
            Task<ProcessingReplaySubmissionResult> pending;
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                pending = operations.SubmitReplayAsync(submission, "retention-race", "retention-test", token).AsTask();
                // Simulate expiry committing its delete fence while replay is preparing its inputs.
                var locator = await SiloInfrastructureFixture.ReadLocalLocatorAsync(provider,
                    ProcessingIdentity.CreateArtifactId(live.OutputIdentity), live.OutputIdentity, token).ConfigureAwait(false);
                var state = SiloRetentionState.Read(storage.PhysicalState);
                await (state with { Attempt = new("expiry-test", locator, [], [], default) })
                    .WriteAsync(storage.PhysicalState, token).ConfigureAwait(false);
                AssertReplayAdmissionRolledBack(root, commandCount, rawPins);
            }
            finally
            {
                lifecycle.Release();
            }

            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                Assert.Fail("Replay accepted an input fenced for deletion.");
            }
            catch (Exception exception) when (exception is SiloStoreUnavailableException or ProcessingGraphStoreConflictException)
            {
                AssertReplayAdmissionRolledBack(root, commandCount, rawPins);
            }

            // Retention released the fence without deleting the version. The same command can now pin it.
            var current = SiloRetentionState.Read(storage.PhysicalState);
            await (current with { Attempt = null }).WriteAsync(storage.PhysicalState, token).ConfigureAwait(false);
            var accepted = await operations.SubmitReplayAsync(submission, "retention-race", "retention-test", token)
                .ConfigureAwait(false);
            Assert.HasCount(1, ReadOutputPins(root, accepted.Execution.ExecutionId, "projected-scene"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplaySiloInspectionLeavesRawJournalWriterAvailable(bool cancelSubmission)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-replay-catalog-contention");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var submissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var token = deadline.Token;
            using var provider = CreateProvider(root);
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var configuration = CreateConfiguration();
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await operations.EnsureConfiguredBasicAsync(configuration, token).ConfigureAwait(false);
            var raw = await ingress.AcceptAndSettleAsync(configuration, CreateSubmission(), token).ConfigureAwait(false);
            Assert.IsNotNull(raw);
            var descriptor = raw.Manifest.Descriptor;
            var fingerprint = CaptureContractJson.ComputeDescriptorSha256(descriptor);
            var rawVersion = await SiloInfrastructureFixture.ReadLocalLocatorAsync(
                provider, descriptor.Artifact.ArtifactId, fingerprint, token).ConfigureAwait(false);
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            var objects = provider.GetRequiredService<SiloTestStore>();
            var request = new ProcessingReplaySubmission(
                descriptor.Capture.CaptureId, registry.ActiveRevisionId, descriptor.Artifact.ArtifactId);
            using var journal = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
            await journal.OpenAsync(token).ConfigureAwait(false);

            var commandCount = CountRows(root, "processing_graph_commands");
            var rawPins = ReadRawPinEvidence(root);
            var payloadReads = 0;
            SiloFileLease? inspection = null;
            objects.ReadContentOverride = locator =>
            {
                // The first raw payload read resolves the replay source. The second verifies
                // the already selected input; hold the next catalog open at the final recheck.
                if (locator == rawVersion && ++payloadReads == 2)
                    inspection = SiloFileLease.TryInspect(storage.Index.Path);
                return null;
            };
            ProcessingReplaySubmissionResult? submission = null;
            var pending = operations.SubmitReplayAsync(request, "catalog-contention", "operator",
                submissionCancellation.Token).AsTask();
            try
            {
                Assert.IsNotNull(inspection, "The exact input was read during replay preparation.");
                Assert.AreEqual(0, RawIngressLifecycleLock.ForRoot(root).CurrentCount, "Replay reached its final retention-protected check.");
                Assert.IsFalse(pending.IsCompleted, "The final catalog check must be waiting for the inspection.");
                Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_busy_timeout(journal.Handle, 0));
                Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_exec(journal.Handle, "BEGIN IMMEDIATE;"),
                    "Replay must leave the raw-journal writer free while the Silo catalog is held.");
                Assert.AreEqual(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_exec(journal.Handle, "ROLLBACK;"));
                if (cancelSubmission)
                {
                    await submissionCancellation.CancelAsync().ConfigureAwait(false);
                    await Assert.ThrowsAsync<OperationCanceledException>(() => pending)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                inspection?.Dispose();
                objects.ReadContentOverride = null;
                if (!cancelSubmission || !pending.IsCanceled)
                    submission = await pending.ConfigureAwait(false);
            }

            if (cancelSubmission)
            {
                AssertReplayAdmissionRolledBack(root, commandCount, rawPins);
                submission = await operations.SubmitReplayAsync(request, "catalog-contention", "operator", token)
                    .ConfigureAwait(false);
            }
            Assert.IsNotNull(submission);
            Assert.IsFalse(submission.Replayed);
            var execution = submission.Execution;
            Assert.AreEqual(("Pending", 1L), ReadReplayWorkStateAndHeldPins(root, execution.ExecutionId));
            using var pins = journal.CreateCommand();
            pins.CommandText = """
                SELECT raw.capture_id, pin.artifact_id, raw.descriptor_sha256, raw.payload_sha256, raw.retention_hold
                FROM processing_execution_input_pins pin
                JOIN raw_captures raw ON raw.raw_capture_row_id = pin.raw_capture_row_id
                WHERE pin.execution_id = $execution AND pin.released_flag = 0 AND raw.state = 'committed';
                """;
            pins.Parameters.AddWithValue("$execution", execution.ExecutionId.ToString("N"));
            using (var reader = await pins.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
                Assert.AreEqual(descriptor.Capture.CaptureId.ToString("N"), reader.GetString(0));
                Assert.AreEqual(descriptor.Artifact.ArtifactId.ToString("N"), reader.GetString(1));
                Assert.AreEqual(fingerprint, reader.GetString(2));
                Assert.AreEqual(descriptor.Artifact.ChecksumSha256, reader.GetString(3), ignoreCase: true);
                Assert.AreEqual(1L, reader.GetInt64(4));
            }
            var repeated = await operations.SubmitReplayAsync(request, "catalog-contention", "operator", token)
                .ConfigureAwait(false);
            Assert.IsTrue(repeated.Replayed);
            Assert.AreEqual(execution.ExecutionId, repeated.Execution.ExecutionId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record RawPinEvidence(
        string ExecutionId, long CaptureRowId, string ArtifactId, bool Released, long? ReleasedUnixMs);

    private static RawPinEvidence[] ReadRawPinEvidence(string root)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT execution_id, raw_capture_row_id, artifact_id, released_flag, released_unix_ms
            FROM processing_execution_input_pins ORDER BY execution_id, artifact_id;
            """;
        using var reader = command.ExecuteReader();
        var pins = new List<RawPinEvidence>();
        while (reader.Read())
            pins.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetInt64(3) == 1, reader.IsDBNull(4) ? null : reader.GetInt64(4)));
        return pins.ToArray();
    }

    private static void AssertReplayAdmissionRolledBack(string root, long commandCount, RawPinEvidence[] rawPins)
    {
        Assert.AreEqual(0L, CountRows(root, "replay_executions"));
        Assert.AreEqual(0L, CountRows(root, "processing_replay_work"));
        Assert.AreEqual(0L, CountRows(root, "processing_execution_output_input_pins"));
        CollectionAssert.AreEqual(rawPins, ReadRawPinEvidence(root),
            "Rejected admission must preserve raw-pin identities, ownership and released history.");
        Assert.AreEqual(commandCount, CountRows(root, "processing_graph_commands"));
    }
}
