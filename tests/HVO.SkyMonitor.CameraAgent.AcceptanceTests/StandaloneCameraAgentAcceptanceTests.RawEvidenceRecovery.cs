using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using HVO.SkyMonitor.AgentCore;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class StandaloneCameraAgentAcceptanceTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task RawEvidenceRecoveryThroughRegisteredHostStartupPreservesPausedAdmission(bool writeOff, bool calibration)
    {
        await using var fixture = await StandaloneCameraAgentKestrelFixture.CreateAsync(useSyntheticCalibration: calibration).ConfigureAwait(false);
        var capture = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var raw = capture.Artifacts.Single(static artifact => artifact.Role == FrameArtifactRole.Raw);
        var retainedPayload = await ReadArtifactBytesAsync(fixture.Services, raw.ArtifactId).ConfigureAwait(false);
        var retainedEvidence = await ReadSiloEvidenceAsync(fixture.Services, raw.ArtifactId, SiloArtifactStorage.RawEvidenceRevision)
            .ConfigureAwait(false);
        Assert.IsNotNull(retainedEvidence);
        var stage = RawIngressFileStore.GetPaths(fixture.Root, raw.ArtifactId);
        var owner = await ReadOwnerAsync(fixture.Services).ConfigureAwait(false);
        var control = fixture.Services.GetRequiredService<CaptureAdmissionCoordinator>();
        _ = await control.PauseAsync("recovery-pause", null, owner.Id, "recovery restart test", CancellationToken.None).ConfigureAwait(false);
        await fixture.StopAsync().ConfigureAwait(false);
        var database = Path.Combine(fixture.Root, "journal", "raw-ingress.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("$sequence", capture.CaptureSequence);
            command.CommandText = """
                UPDATE raw_captures SET state='missing_evidence', retention_hold=1, failure_reason='required-file-missing'
                WHERE capture_sequence=$sequence;
                """;
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
        }
        var checksum = Convert.ToHexString(SHA256.HashData(retainedPayload));
        var backup = Path.Combine(fixture.Root, "operator-recovered-original.bin");
        await File.WriteAllBytesAsync(backup, retainedPayload).ConfigureAwait(false);

        // This fixture starts Program and keeps every AddCameraAgentInfrastructure hosted service registered.
        await fixture.StartStoppedHostAsync().ConfigureAwait(false);
        var services = fixture.Services.GetServices<IHostedService>().ToArray();
        var configurationIndex = Array.FindIndex(services, service => service is CameraAgentConfigurationInitializer);
        var admissionIndex = Array.FindIndex(services, service => service is AfterApplicationStartedService<CaptureAdmissionInitializationService>);
        Assert.IsGreaterThanOrEqualTo(0, configurationIndex);
        Assert.IsGreaterThan(configurationIndex, admissionIndex);
        control = fixture.Services.GetRequiredService<CaptureAdmissionCoordinator>();
        await WaitForConditionAsync(() => control.Snapshot.State == CaptureAdmissionState.Unavailable,
            "deferred admission to observe unavailable evidence").ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Unavailable, control.Snapshot.State);
        Assert.IsFalse(control.Snapshot.IsInitialized);
        var before = await ReadMaximumSequenceAsync(fixture.Services).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        Assert.AreEqual(before, await ReadMaximumSequenceAsync(fixture.Services).ConfigureAwait(false));

        using var client = await fixture.CreateOwnerClientAsync().ConfigureAwait(false);
        using var response = await client.GetAsync(new Uri("/api/v1/operations/raw-evidence", UriKind.Relative)).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var item = page.RootElement.GetProperty("items").EnumerateArray()
            .Single(value => value.GetProperty("captureId").GetGuid() == capture.CaptureId);
        var token = item.GetProperty(writeOff ? "writeOffToken" : "revalidateToken").GetString()!;
        if (!writeOff)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stage.PayloadAbsolutePath)!);
            await File.WriteAllBytesAsync(stage.PayloadAbsolutePath, retainedPayload).ConfigureAwait(false);
            await File.WriteAllBytesAsync(stage.SidecarAbsolutePath, retainedEvidence).ConfigureAwait(false);
        }
        using var account = await client.GetAsync(new Uri("/Account/Manage/ChangePassword", UriKind.Relative)).ConfigureAwait(false);
        account.EnsureSuccessStatusCode();
        var antiforgery = OwnerBootstrapSession.ExtractAntiforgeryToken(
            await account.Content.ReadAsStringAsync().ConfigureAwait(false), "registered-host recovery");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri($"/api/v1/operations/raw-evidence/{(writeOff ? "write-off" : "revalidate")}", UriKind.Relative));
        request.Headers.Add("Idempotency-Key", "registered-host-recovery");
        request.Headers.Add("RequestVerificationToken", antiforgery);
        request.Content = JsonContent.Create(new { actionToken = token, reasonCode = writeOff ? "operator-approved-loss" : "evidence-restored" });
        using var released = await client.SendAsync(request).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, released.StatusCode, await released.Content.ReadAsStringAsync().ConfigureAwait(false));
        using var audit = JsonDocument.Parse(await released.Content.ReadAsStringAsync().ConfigureAwait(false));
        Assert.AreEqual(owner.Id, audit.RootElement.GetProperty("audit").GetProperty("actor").GetString());
        await control.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, control.Snapshot.State, "Evidence recovery must preserve the persisted pause.");
        var recoveredPayload = writeOff ? await File.ReadAllBytesAsync(backup).ConfigureAwait(false) :
            await ReadArtifactBytesAsync(fixture.Services, raw.ArtifactId).ConfigureAwait(false);
        Assert.AreEqual(checksum, Convert.ToHexString(SHA256.HashData(recoveredPayload)));
        _ = await control.ResumeAsync("recovery-resume", null, owner.Id, "recovered evidence", CancellationToken.None).ConfigureAwait(false);
        _ = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root, before).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("future-schema")]
    [DataRow("schema-drift")]
    [DataRow("raw-column-spelling")]
    [DataRow("future-processing-schema")]
    [DataRow("processing-schema-drift")]
    [DataRow("transient-schema-drift")]
    public Task RawEvidenceRecoveryStillRejectsInvalidJournalAtRegisteredHostStartup(string defect)
        => ObserveInvalidJournalStartupAsync(defect, cancelStartup: false);

    [TestMethod]
    public Task CancelingRegisteredHostStartupDisposesRawJournalInspection()
        => ObserveInvalidJournalStartupAsync("schema-drift", cancelStartup: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RawStartupObservationRetainsOwnershipOnUnexpectedSuccessOrDeadline(bool expire)
    {
        await using var custody = new RawSchemaFixtureCustody();
        await custody.InitializeAsync().ConfigureAwait(false);
        var fixture = custody.Fixture;
        _ = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var objects = fixture.Services.GetRequiredService<SiloTestStore>();
        await fixture.StopAsync().ConfigureAwait(false);
        var database = Path.Combine(fixture.Root, "journal", "raw-ingress.db");
        var custodyChecked = false;

        Task AttemptAsync() => ObserveRawStartupAttemptAsync(custody, "future-schema", database, objects,
            holdRead: expire, cancelStartup: false, CheckCustodyAsync, expire ? TimeSpan.Zero : RawStartupDeadline);

        if (expire)
        {
            var failure = await Assert.ThrowsExactlyAsync<AggregateException>(AttemptAsync).ConfigureAwait(false);
            Assert.HasCount(2, failure.InnerExceptions);
            Assert.IsInstanceOfType<TimeoutException>(failure.InnerExceptions[0]);
            Assert.IsInstanceOfType<OperationCanceledException>(failure.InnerExceptions[1].InnerException);
        }
        else
        {
            var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(AttemptAsync).ConfigureAwait(false);
            Assert.Contains("The invalid journal unexpectedly allowed successful startup.", failure.Message);
        }
        Assert.IsTrue(custodyChecked, "A failed observation still has to join startup and check custody.");

        Task CheckCustodyAsync()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => { _ = fixture.Services; });
            using var processLock = File.Open(Path.Combine(fixture.Root, "journal", "raw-ingress.lock"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            custodyChecked = true;
            return Task.CompletedTask;
        }
    }

    private static readonly TimeSpan RawStartupDeadline = TimeSpan.FromSeconds(30);

    private static async Task ObserveInvalidJournalStartupAsync(string defect, bool cancelStartup)
    {
        var custody = new RawSchemaFixtureCustody();
        try
        {
            await custody.InitializeAsync().ConfigureAwait(false);
            await VerifyInvalidJournalStartupAsync(custody, defect, cancelStartup).ConfigureAwait(false);
        }
        catch (Exception primaryFailure)
        {
            try
            {
                await custody.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Raw startup verification and fixture teardown both failed.", primaryFailure, cleanupFailure);
            }
            throw;
        }
        await custody.DisposeAsync().ConfigureAwait(false);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Fixture custody owns the writer and keeps it open until startup and host teardown have settled.")]
    private static async Task VerifyInvalidJournalStartupAsync(RawSchemaFixtureCustody custody, string defect, bool cancelStartup)
    {
        var fixture = custody.Fixture;
        var capture = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var raw = capture.Artifacts.Single(static artifact => artifact.Role == FrameArtifactRole.Raw);
        var manifest = await ReadManifestAsync(fixture.Services, raw.ArtifactId).ConfigureAwait(false);
        var locator = await SiloInfrastructureFixture.ReadLocalLocatorAsync(fixture.Services, raw.ArtifactId,
            CaptureContractJson.ComputeDescriptorSha256(manifest.Descriptor), CancellationToken.None).ConfigureAwait(false);
        var objects = fixture.Services.GetRequiredService<SiloTestStore>();
        var checksum = SHA256.HashData(objects.Read(locator.Key, locator.VersionId));
        if (defect == "transient-schema-drift")
        {
            await fixture.Services.GetRequiredService<SqliteTransientRuntimeStore>()
                .InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        await fixture.StopAsync().ConfigureAwait(false);
        var objectsBefore = objects.Fingerprint();
        var database = Path.Combine(fixture.Root, "journal", "raw-ingress.db");

        // Keep the synthetic writer idle and open across both observations. Closing the last writer can
        // checkpoint legitimately. Force the defect to exist in committed WAL while the main file stays fixed.
        var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        custody.Writer = writer;
        await writer.OpenAsync().ConfigureAwait(false);
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.AreEqual("wal", await command.ExecuteScalarAsync().ConfigureAwait(false));
        command.CommandText = "PRAGMA wal_autocheckpoint=0;";
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        Assert.AreEqual(0L, await command.ExecuteScalarAsync().ConfigureAwait(false));
        var mainBeforeDefect = ReadDurableJournalHashes(database)[0];
        var stateBeforeDefect = await ReadJournalStateAsync(writer, capture.CaptureId, raw.ArtifactId).ConfigureAwait(false);
        switch (defect)
        {
            case "future-schema":
                command.CommandText = "PRAGMA user_version=2147483647;";
                break;
            case "schema-drift":
                command.CommandText = "CREATE TABLE recovery_schema_drift(id INTEGER);";
                break;
            case "raw-column-spelling":
                command.CommandText = "ALTER TABLE raw_captures RENAME COLUMN failure_reason TO FAILURE_REASON;";
                break;
            case "future-processing-schema":
                // Change only the value of the independent marker in the synthetic fixture.
                command.CommandText = """
                    PRAGMA ignore_check_constraints=ON;
                    UPDATE capture_processing_schema SET version=2 WHERE schema_key=1;
                    PRAGMA ignore_check_constraints=OFF;
                    """;
                break;
            case "processing-schema-drift":
                command.CommandText = "ALTER TABLE processing_nodes ADD COLUMN recovery_schema_drift TEXT;";
                break;
            case "transient-schema-drift":
                command.CommandText = "ALTER TABLE transient_worker_frames ADD COLUMN recovery_schema_drift TEXT;";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        var durableBefore = ReadDurableJournalHashes(database);
        Assert.IsNotNull(durableBefore[0]);
        Assert.IsNotNull(durableBefore[1]);
        Assert.IsGreaterThan(0L, new FileInfo(database + "-wal").Length);
        Assert.AreEqual(mainBeforeDefect, durableBefore[0]);
        var stateBefore = await ReadJournalStateAsync(writer, capture.CaptureId, raw.ArtifactId).ConfigureAwait(false);
        using (var originalState = JsonDocument.Parse(stateBeforeDefect))
        using (var invalidState = JsonDocument.Parse(stateBefore))
        {
            var changed = invalidState.RootElement.EnumerateObject()
                .Where(property => property.Value.GetRawText() != originalState.RootElement.GetProperty(property.Name).GetRawText())
                .Select(static property => property.Name).ToArray();
            CollectionAssert.AreEqual(new[] { defect }, changed, "The committed fixture must contain only the selected defect.");
            if (defect == "raw-column-spelling")
            {
                var originalDefinition = originalState.RootElement.GetProperty(defect).GetString();
                Assert.IsNotNull(originalDefinition);
                Assert.AreEqual(originalDefinition.Replace("failure_reason TEXT", "FAILURE_REASON TEXT", StringComparison.Ordinal),
                    invalidState.RootElement.GetProperty(defect).GetString());
            }
        }
        if (!cancelStartup)
            await ObserveRawStartupAttemptAsync(custody, defect, database, objects, holdRead: false, cancelStartup: false, AssertCustodyAsync, RawStartupDeadline).ConfigureAwait(false);
        await ObserveRawStartupAttemptAsync(custody, defect, database, objects, holdRead: true, cancelStartup, AssertCustodyAsync, RawStartupDeadline).ConfigureAwait(false);

        async Task AssertCustodyAsync()
        {
            Assert.AreEqual(stateBefore, await ReadJournalStateAsync(writer, capture.CaptureId, raw.ArtifactId).ConfigureAwait(false));
            CollectionAssert.AreEqual(durableBefore, ReadDurableJournalHashes(database));
            Assert.AreEqual(objectsBefore, objects.Fingerprint());
            CollectionAssert.AreEqual(checksum, SHA256.HashData(objects.Read(locator.Key, locator.VersionId)));
            using var processLock = File.Open(Path.Combine(fixture.Root, "journal", "raw-ingress.lock"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every failure is reported after the owned startup and teardown are joined or handed to the retained custodian.")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "SettleStartupAsync owns the cancellation source until the actual startup task stops using it.")]
    private static async Task ObserveRawStartupAttemptAsync(
        RawSchemaFixtureCustody custody, string defect, string database, SiloTestStore objects,
        bool holdRead, bool cancelStartup, Func<Task> assertCustodyAsync, TimeSpan observationDeadline)
    {
        var fixture = custody.Fixture;
        var entered = new TaskCompletionSource<RawSchemaStartupProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!holdRead)
            release.SetResult();
        var stop = new CancellationTokenSource();
        var started = Stopwatch.GetTimestamp();
        var startup = Task.Run(() => ReadStartupOutcomeAsync(fixture, entered, release.Task, stop.Token));
        Exception? primaryFailure = null;
        var cancellation = Task.CompletedTask;
        var readOutcome = false;
        try
        {
            if (holdRead)
            {
                var first = await Task.WhenAny(startup, entered.Task).WaitAsync(TimeRemaining()).ConfigureAwait(false);
                if (first == startup)
                {
                    var premature = await startup.ConfigureAwait(false);
                    readOutcome = true;
                    throw new InvalidOperationException("Startup finished before reaching the awaited journal read.", premature);
                }

                var held = await entered.Task.ConfigureAwait(false);
                Assert.AreEqual(database, held.Source.DataSource);
                Assert.AreEqual(ConnectionState.Open, held.Source.State);
                Assert.IsFalse(startup.IsCompleted);
                held.AssertStartupStayedClosed(objects);
                if (cancelStartup)
                {
                    cancellation = stop.CancelAsync();
                    await cancellation.WaitAsync(TimeRemaining()).ConfigureAwait(false);
                }
                else
                {
                    release.TrySetResult();
                }
            }

            var outcome = await startup.WaitAsync(TimeRemaining()).ConfigureAwait(false);
            readOutcome = true;
            _ = TimeRemaining();
            Assert.IsTrue(entered.Task.IsCompletedSuccessfully, "Startup must reach the configured SQLite reader.");
            var probe = await entered.Task.ConfigureAwait(false);
            if (cancelStartup)
            {
                Assert.IsInstanceOfType<OperationCanceledException>(outcome);
                var canceled = (OperationCanceledException)outcome!;
                Assert.IsTrue(probe.StartupToken.IsCancellationRequested);
                Assert.AreEqual(probe.StartupToken, canceled.CancellationToken);
            }
            else
            {
                AssertSchemaStartupRefusal(outcome, defect);
            }

            Assert.AreEqual(database, probe.Source.DataSource);
            probe.AssertStartupStayedClosed(objects);
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
        }

        var cleanup = SettleStartupAsync(fixture, startup, stop, cancellation, release);
        Exception? cleanupFailure = null;
        try
        {
            var terminal = await cleanup.WaitAsync(RawStartupDeadline).ConfigureAwait(false);
            if (primaryFailure is not null && !readOutcome)
                cleanupFailure = new InvalidOperationException("Startup completed during cleanup, after the observation failed.", terminal);
            if (entered.Task.IsCompletedSuccessfully)
            {
                var observed = await entered.Task.ConfigureAwait(false);
                observed.AssertDisposed(hostReturned: terminal is null);
            }
            await assertCustodyAsync().ConfigureAwait(false);
        }
        catch (TimeoutException failure) when (!cleanup.IsCompleted)
        {
            // No teardown may race a still-running Program. The custodian keeps the writer and
            // synthetic root until the actual task settles, while the test fails at its join bound.
            release.TrySetResult();
            custody.PendingTeardown = cleanup;
            cleanupFailure = new TimeoutException("The startup task or Program teardown did not join within the cleanup deadline.", failure);
        }
        catch (Exception failure)
        {
            cleanupFailure = cleanupFailure is null ? failure : new AggregateException(cleanupFailure, failure);
        }

        if (primaryFailure is not null && cleanupFailure is not null)
            throw new AggregateException("Raw journal startup observation failed, with separate cleanup evidence.", primaryFailure, cleanupFailure);
        if (primaryFailure is not null)
            ExceptionDispatchInfo.Throw(primaryFailure);
        if (cleanupFailure is not null)
            ExceptionDispatchInfo.Throw(cleanupFailure);

        TimeSpan TimeRemaining()
        {
            var remaining = observationDeadline - Stopwatch.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException("Raw journal startup observation exceeded its deadline.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Return the original task outcome for exact refusal, cancellation, and late failure attribution.")]
    private static async Task<Exception?> ReadStartupOutcomeAsync(
        StandaloneCameraAgentKestrelFixture fixture, TaskCompletionSource<RawSchemaStartupProbe> entered,
        Task release, CancellationToken startupCancellation)
    {
        try
        {
            await fixture.StartStoppedHostAsync(provider => new RawSchemaStartupProbe(provider, entered, release),
                startupCancellation).ConfigureAwait(false);
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Preserve cancellation delivery failures while still releasing the barrier and joining the host.")]
    private static async Task<Exception?> SettleStartupAsync(
        StandaloneCameraAgentKestrelFixture fixture, Task<Exception?> startup,
        CancellationTokenSource stop, Task cancellation, TaskCompletionSource release)
    {
        using (stop)
        {
            // Deliver cancellation before releasing the seam. Program links ApplicationStopping
            // to Host.StartAsync, including when the reader has not entered yet.
            if (!startup.IsCompleted && !stop.IsCancellationRequested)
                cancellation = stop.CancelAsync();
            Exception? cancellationFailure = null;
            try
            {
                await cancellation.ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                cancellationFailure = failure;
            }
            finally
            {
                release.TrySetResult();
            }

            var outcome = await startup.ConfigureAwait(false);
            // A returned host is still ours even if the original observation timed out or rejected success.
            try
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
            catch (Exception shutdownFailure) when (cancellationFailure is not null)
            {
                throw new AggregateException("Startup cancellation delivery and host teardown both failed.",
                    cancellationFailure, shutdownFailure);
            }
            if (cancellationFailure is not null)
                ExceptionDispatchInfo.Throw(cancellationFailure);
            return outcome;
        }
    }

    private static void AssertSchemaStartupRefusal(Exception? failure, string defect)
    {
        Assert.IsNotNull(failure, "The invalid journal unexpectedly allowed successful startup.");
        var (type, message) = defect switch
        {
            "future-schema" => (typeof(InvalidOperationException), FormattableString.Invariant(
                $"Raw ingress SQLite schema 2147483647 is unsupported (application ID {SqliteRawCaptureJournal.ApplicationId}); fresh install required.")),
            "schema-drift" => (typeof(InvalidDataException), FormattableString.Invariant(
                $"Raw ingress SQLite schema is not the canonical schema {SqliteRawCaptureJournal.CurrentSchemaVersion} definition; fresh install required.")),
            "raw-column-spelling" => (typeof(InvalidDataException),
                "Raw ingress SQLite table 'raw_captures' has unexpected columns."),
            "future-processing-schema" => (typeof(InvalidOperationException),
                "Capture processing SQLite schema 2 is unsupported; fresh install required."),
            "processing-schema-drift" => (typeof(InvalidDataException),
                "Capture processing SQLite schema is not the canonical schema 1 definition; fresh install required."),
            "transient-schema-drift" => (typeof(InvalidDataException),
                "Transient runtime schema is unsupported; fresh install required."),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.AreEqual(type, failure.GetType(), failure.ToString());
        Assert.AreEqual(message, failure.Message);
    }

    private static string?[] ReadDurableJournalHashes(string database)
        => new[] { database, database + "-wal", database + "-journal" }
            .Select(static path => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null)
            .ToArray();

    private static async Task<string> ReadJournalStateAsync(SqliteConnection reader, Guid captureId, Guid artifactId)
    {
        using var command = reader.CreateCommand();
        command.CommandText = """
            SELECT json_object(
                'application_id', (SELECT application_id FROM pragma_application_id),
                'future-schema', (SELECT user_version FROM pragma_user_version),
                'schema-drift', (SELECT COUNT(*) FROM sqlite_schema WHERE name='recovery_schema_drift'),
                'raw-column-spelling', (SELECT sql FROM sqlite_schema WHERE type='table' AND name='raw_captures'),
                'future-processing-schema', (SELECT version FROM capture_processing_schema WHERE schema_key=1),
                'processing-marker-definition', (SELECT sql FROM sqlite_schema WHERE name='capture_processing_schema'),
                'processing-schema-drift', (SELECT sql FROM sqlite_schema WHERE name='processing_nodes'),
                'transient-schema-drift', (SELECT sql FROM sqlite_schema WHERE name='transient_worker_frames'),
                'captures', (SELECT COUNT(*) FROM raw_captures),
                'assignments', (SELECT COUNT(*) FROM raw_capture_assignments),
                'last_sequence', (SELECT last_sequence FROM raw_capture_sequences WHERE agent_id=capture.agent_id),
                'capture_sequence', capture.capture_sequence, 'state', capture.state, 'retention_hold', capture.retention_hold,
                'descriptor', capture.descriptor_sha256, 'manifest', capture.manifest_sha256, 'payload', capture.payload_sha256)
            FROM raw_captures AS capture
            WHERE capture.capture_id=$capture AND capture.raw_artifact_id=$artifact;
            """;
        command.Parameters.AddWithValue("$capture", captureId.ToString("N"));
        command.Parameters.AddWithValue("$artifact", artifactId.ToString("N"));
        var state = await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
        Assert.IsNotNull(state, "The populated journal must contain the retained capture and artifact.");
        return state;
    }

    private sealed class RawSchemaFixtureCustody : IAsyncDisposable
    {
        private StandaloneCameraAgentKestrelFixture? _fixture;

        internal StandaloneCameraAgentKestrelFixture Fixture => _fixture
            ?? throw new InvalidOperationException("The raw schema fixture has not been initialized.");

        internal async Task InitializeAsync()
        {
            _fixture = await StandaloneCameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        }

        internal SqliteConnection? Writer { get; set; }

        internal Task<Exception?>? PendingTeardown { get; set; }

        public ValueTask DisposeAsync()
        {
            if (PendingTeardown is not { } pending)
                return DisposeOwnedResourcesAsync();

            _ = DisposeAfterStartupSettlesAsync(pending);
            return ValueTask.CompletedTask;
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "The bounded caller already failed; observe and report late cleanup failures without abandoning custody.")]
        private async Task DisposeAfterStartupSettlesAsync(Task<Exception?> pending)
        {
            try
            {
                var lateFailure = await pending.ConfigureAwait(false);
                if (lateFailure is not null)
                    await Console.Error.WriteLineAsync($"Late raw journal startup failure: {lateFailure.GetType().Name}").ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                await Console.Error.WriteLineAsync($"Late raw journal host teardown failure: {failure.GetType().Name}").ConfigureAwait(false);
            }

            try
            {
                await DisposeOwnedResourcesAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                await Console.Error.WriteLineAsync($"Late raw journal fixture teardown failure: {failure.GetType().Name}").ConfigureAwait(false);
            }
        }

        private async ValueTask DisposeOwnedResourcesAsync()
        {
            try
            {
                if (Writer is not null)
                    await Writer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception writerFailure)
            {
                try
                {
                    if (_fixture is not null)
                        await _fixture.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception fixtureFailure)
                {
                    throw new AggregateException("Raw journal writer and fixture teardown both failed.", writerFailure, fixtureFailure);
                }
                throw;
            }
            if (_fixture is not null)
                await _fixture.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RawSchemaStartupProbe(
        IServiceProvider services, TaskCompletionSource<RawSchemaStartupProbe> entered, Task release) : IRawIngressFaultInjector
    {
        private int _writableInitializations;
        private IHostApplicationLifetime _lifetime = null!;
        private CaptureAdmissionCoordinator _admission = null!;
        private RawIngressState _rawState = null!;
        private CameraCaptureService _captureWorker = null!;
        private ProjectedSceneStageReconciliationService _reconciliationWorker = null!;
        private IServerAddressesFeature _addresses = null!;
        private SiloTestStore _objects = null!;

        internal IServiceProvider Services { get; } = services;

        internal SqliteConnection Source { get; private set; } = null!;

        internal CancellationToken StartupToken { get; private set; }

        public ValueTask BeforeStartupSchemaReadAsync(SqliteConnection source, CancellationToken cancellationToken)
        {
            Source = source;
            StartupToken = cancellationToken;
            _lifetime = Services.GetRequiredService<IHostApplicationLifetime>();
            _admission = Services.GetRequiredService<CaptureAdmissionCoordinator>();
            _rawState = Services.GetRequiredService<RawIngressState>();
            _objects = Services.GetRequiredService<SiloTestStore>();
            var hosted = Services.GetServices<IHostedService>().ToArray();
            _captureWorker = hosted.OfType<CameraCaptureService>().Single();
            _reconciliationWorker = hosted.OfType<ProjectedSceneStageReconciliationService>().Single();
            var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            Assert.IsNotNull(addresses);
            _addresses = addresses;
            Assert.AreSame(Services.GetRequiredService<IRawCaptureIngress>(), hosted.OfType<RawCaptureIngress>().Single());
            entered.TrySetResult(this);
            return new ValueTask(release.WaitAsync(cancellationToken));
        }

        internal void AssertStartupStayedClosed(SiloTestStore objects)
        {
            Assert.AreSame(objects, _objects);
            Assert.IsFalse(_lifetime.ApplicationStarted.IsCancellationRequested);
            Assert.IsFalse(_addresses.Addresses.Any(static address => new Uri(address).Port != 0));
            Assert.IsNull(_captureWorker.ExecuteTask);
            Assert.IsNull(_reconciliationWorker.ExecuteTask);
            Assert.AreEqual(0, Volatile.Read(ref _writableInitializations));
            Assert.IsFalse(_admission.Snapshot.IsInitialized);
            Assert.AreEqual(CaptureAdmissionState.Initializing, _admission.Snapshot.State);
            Assert.AreEqual(RawIngressAvailability.Initializing, _rawState.Snapshot.Availability);
            Assert.IsNull(_rawState.LastReconciliation);
            Assert.AreEqual(0L, _rawState.LastCapturePayloadBytes);
        }

        internal void AssertDisposed(bool hostReturned)
        {
            if (hostReturned)
                Assert.IsTrue(_lifetime.ApplicationStopped.IsCancellationRequested);
            Assert.IsTrue(_captureWorker.ExecuteTask is null or { IsCompleted: true });
            Assert.IsTrue(_reconciliationWorker.ExecuteTask is null or { IsCompleted: true });
            Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = Services.GetRequiredService<IRawCaptureIngress>(); });
            Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = Services.GetServices<IHostedService>(); });
            Assert.AreEqual(ConnectionState.Closed, Source.State);
        }

        public void Inject(RawIngressFaultPoint point)
        {
            if (point == RawIngressFaultPoint.BeforeInitializationLifecycleLock)
                Interlocked.Increment(ref _writableInitializations);
        }
    }
}
