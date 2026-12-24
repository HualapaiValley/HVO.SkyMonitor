using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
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
    public Task RawEvidenceRecoveryStillRejectsInvalidJournalAtRegisteredHostStartup(string defect)
        => ObserveInvalidJournalStartupAsync(defect, cancelStartup: false);

    [TestMethod]
    public Task CancelingRegisteredHostStartupDisposesRawJournalInspection()
        => ObserveInvalidJournalStartupAsync("schema-drift", cancelStartup: true);

    private static async Task ObserveInvalidJournalStartupAsync(string defect, bool cancelStartup)
    {
        await using var fixture = await StandaloneCameraAgentKestrelFixture.CreateAsync().ConfigureAwait(false);
        var capture = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var raw = capture.Artifacts.Single(static artifact => artifact.Role == FrameArtifactRole.Raw);
        var manifest = await ReadManifestAsync(fixture.Services, raw.ArtifactId).ConfigureAwait(false);
        var locator = await SiloInfrastructureFixture.ReadLocalLocatorAsync(fixture.Services, raw.ArtifactId,
            CaptureContractJson.ComputeDescriptorSha256(manifest.Descriptor), CancellationToken.None).ConfigureAwait(false);
        var objects = fixture.Services.GetRequiredService<SiloTestStore>();
        var checksum = SHA256.HashData(objects.Read(locator.Key, locator.VersionId));
        await fixture.StopAsync().ConfigureAwait(false);
        var objectsBefore = objects.Fingerprint();
        var database = Path.Combine(fixture.Root, "journal", "raw-ingress.db");

        // Keep the synthetic writer idle and open across both observations. Closing the last writer can
        // checkpoint legitimately. Force the defect to exist in committed WAL while the main file stays fixed.
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await writer.OpenAsync().ConfigureAwait(false);
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.AreEqual("wal", await command.ExecuteScalarAsync().ConfigureAwait(false));
        command.CommandText = "PRAGMA wal_autocheckpoint=0;";
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        Assert.AreEqual(0L, await command.ExecuteScalarAsync().ConfigureAwait(false));
        var mainBeforeDefect = ReadDurableJournalHashes(database)[0];
        command.CommandText = defect == "future-schema" ? "PRAGMA user_version=2147483647;" :
            "CREATE TABLE recovery_schema_drift(id INTEGER);";
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        var durableBefore = ReadDurableJournalHashes(database);
        Assert.IsNotNull(durableBefore[0]);
        Assert.IsNotNull(durableBefore[1]);
        Assert.IsGreaterThan(0L, new FileInfo(database + "-wal").Length);
        Assert.AreEqual(mainBeforeDefect, durableBefore[0]);
        var stateBefore = await ReadJournalStateAsync(writer, capture.CaptureId, raw.ArtifactId).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(30);
        if (!cancelStartup)
        {
            var immediate = new TaskCompletionSource<RawSchemaStartupProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
            await AssertSchemaStartupRefusalAsync(Task.Run(() => fixture.StartStoppedHostAsync(
                provider => new RawSchemaStartupProbe(provider, immediate, Task.CompletedTask))), defect, timeout).ConfigureAwait(false);
            var observed = await immediate.Task.WaitAsync(timeout).ConfigureAwait(false);
            Assert.AreEqual(database, observed.Source.DataSource);
            Assert.IsFalse(observed.Lifetime.ApplicationStarted.IsCancellationRequested);
            Assert.AreEqual(ConnectionState.Closed, observed.Source.State);
            CollectionAssert.AreEqual(durableBefore, ReadDurableJournalHashes(database));
        }

        var entered = new TaskCompletionSource<RawSchemaStartupProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = Task.Run(() => fixture.StartStoppedHostAsync(
            provider => new RawSchemaStartupProbe(provider, entered, release.Task)));
        try
        {
            var first = await Task.WhenAny(startup, entered.Task).WaitAsync(timeout).ConfigureAwait(false);
            if (first == startup)
                await startup.ConfigureAwait(false);
            Assert.AreSame(entered.Task, first, "Startup must reach the awaited SQLite read before returning.");
            var probe = await entered.Task.ConfigureAwait(false);
            Assert.AreEqual(database, probe.Source.DataSource);
            Assert.AreEqual(ConnectionState.Open, probe.Source.State);
            var lifetime = probe.Lifetime;
            var admission = probe.Services.GetRequiredService<CaptureAdmissionCoordinator>();
            var rawState = probe.Services.GetRequiredService<RawIngressState>();
            var hosted = probe.Services.GetServices<IHostedService>().ToArray();
            var captureWorker = hosted.OfType<CameraCaptureService>().Single();
            var reconciliationWorker = hosted.OfType<ProjectedSceneStageReconciliationService>().Single();
            var addresses = probe.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            Assert.IsNotNull(addresses);
            Assert.AreSame(objects, probe.Services.GetRequiredService<SiloTestStore>());
            Assert.AreSame(probe.Services.GetRequiredService<IRawCaptureIngress>(), hosted.OfType<RawCaptureIngress>().Single());

            Assert.IsFalse(startup.IsCompleted);
            AssertStartupStayedClosed();

            if (cancelStartup)
            {
                lifetime.StopApplication();
                var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => startup.WaitAsync(timeout)).ConfigureAwait(false);
                Assert.IsTrue(probe.StartupToken.IsCancellationRequested);
                Assert.AreEqual(probe.StartupToken, canceled.CancellationToken);
            }
            else
            {
                release.TrySetResult();
                await AssertSchemaStartupRefusalAsync(startup, defect, timeout).ConfigureAwait(false);
            }

            AssertStartupStayedClosed();
            Assert.ThrowsExactly<InvalidOperationException>(() => { _ = fixture.Services; });
            Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = probe.Services.GetRequiredService<RawIngressState>(); });
            Assert.AreEqual(ConnectionState.Closed, probe.Source.State);

            void AssertStartupStayedClosed()
            {
                Assert.IsFalse(lifetime.ApplicationStarted.IsCancellationRequested);
                Assert.IsFalse(addresses.Addresses.Any(static address => new Uri(address).Port != 0));
                Assert.IsNull(captureWorker.ExecuteTask);
                Assert.IsNull(reconciliationWorker.ExecuteTask);
                Assert.AreEqual(0, probe.WritableInitializations);
                Assert.IsFalse(admission.Snapshot.IsInitialized);
                Assert.AreEqual(CaptureAdmissionState.Initializing, admission.Snapshot.State);
                Assert.AreEqual(RawIngressAvailability.Initializing, rawState.Snapshot.Availability);
                Assert.IsNull(rawState.LastReconciliation);
                Assert.AreEqual(0L, rawState.LastCapturePayloadBytes);
            }
        }
        finally
        {
            release.TrySetResult();
            // If an assertion failed while the read was held, release and join before inspecting or deleting the fixture.
            // The tests above check the exact propagated outcome; joining here must not replace that assertion failure.
            if (!startup.IsCompleted && entered.Task.IsCompletedSuccessfully)
                entered.Task.Result.Lifetime.StopApplication();
            _ = await Task.WhenAny(startup).WaitAsync(timeout).ConfigureAwait(false);
            await startup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Assert.AreEqual(stateBefore, await ReadJournalStateAsync(writer, capture.CaptureId, raw.ArtifactId).ConfigureAwait(false));
        CollectionAssert.AreEqual(durableBefore, ReadDurableJournalHashes(database));
        Assert.AreEqual(objectsBefore, objects.Fingerprint());
        CollectionAssert.AreEqual(checksum, SHA256.HashData(objects.Read(locator.Key, locator.VersionId)));
        using var processLock = File.Open(Path.Combine(fixture.Root, "journal", "raw-ingress.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task AssertSchemaStartupRefusalAsync(Task startup, string defect, TimeSpan timeout)
    {
        if (defect == "future-schema")
        {
            var refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => startup.WaitAsync(timeout)).ConfigureAwait(false);
            Assert.AreEqual(FormattableString.Invariant(
                $"Raw ingress SQLite schema 2147483647 is unsupported (application ID {SqliteRawCaptureJournal.ApplicationId}); fresh install required."), refusal.Message);
        }
        else
        {
            var refusal = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => startup.WaitAsync(timeout)).ConfigureAwait(false);
            Assert.AreEqual(FormattableString.Invariant(
                $"Raw ingress SQLite schema is not the canonical schema {SqliteRawCaptureJournal.CurrentSchemaVersion} definition; fresh install required."), refusal.Message);
        }
    }

    private static string?[] ReadDurableJournalHashes(string database)
        => new[] { database, database + "-wal", database + "-journal" }
            .Select(static path => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null)
            .ToArray();

    private static async Task<string> ReadJournalStateAsync(SqliteConnection reader, Guid captureId, Guid artifactId)
    {
        using var command = reader.CreateCommand();
        command.CommandText = """
            SELECT json_array((SELECT application_id FROM pragma_application_id),
                              (SELECT user_version FROM pragma_user_version),
                              (SELECT COUNT(*) FROM sqlite_schema WHERE name='recovery_schema_drift'),
                              (SELECT COUNT(*) FROM raw_captures),
                              (SELECT COUNT(*) FROM raw_capture_assignments),
                              (SELECT last_sequence FROM raw_capture_sequences WHERE agent_id=capture.agent_id),
                              capture.capture_sequence, capture.state, capture.retention_hold,
                              capture.descriptor_sha256, capture.manifest_sha256, capture.payload_sha256)
            FROM raw_captures AS capture
            WHERE capture.capture_id=$capture AND capture.raw_artifact_id=$artifact;
            """;
        command.Parameters.AddWithValue("$capture", captureId.ToString("N"));
        command.Parameters.AddWithValue("$artifact", artifactId.ToString("N"));
        var state = await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
        Assert.IsNotNull(state, "The populated journal must contain the retained capture and artifact.");
        return state;
    }

    private sealed class RawSchemaStartupProbe(
        IServiceProvider services, TaskCompletionSource<RawSchemaStartupProbe> entered, Task release) : IRawIngressFaultInjector
    {
        private int _writableInitializations;

        internal IServiceProvider Services { get; } = services;

        internal IHostApplicationLifetime Lifetime { get; } = services.GetRequiredService<IHostApplicationLifetime>();

        internal SqliteConnection Source { get; private set; } = null!;

        internal CancellationToken StartupToken { get; private set; }

        internal int WritableInitializations => Volatile.Read(ref _writableInitializations);

        public ValueTask BeforeStartupSchemaReadAsync(SqliteConnection source, CancellationToken cancellationToken)
        {
            Source = source;
            StartupToken = cancellationToken;
            entered.TrySetResult(this);
            return new ValueTask(release.WaitAsync(cancellationToken));
        }

        public void Inject(RawIngressFaultPoint point)
        {
            if (point == RawIngressFaultPoint.BeforeInitializationLifecycleLock)
                Interlocked.Increment(ref _writableInitializations);
        }
    }
}
