using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Channels;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.LocalFiles;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

public sealed partial class TransientWorkerRuntimeTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CausalSatellite_OrdinaryWorkerQueuesAndRecoversWithDeterministicAssessmentAndCorrections()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddMinutes(10));
        var token = CancellationToken.None;
        try
        {
            CausalSatelliteJob? job;
            using (var first = CreateProvider(root, timeProvider: clock, causalSatellites: true))
            {
                var config = CreateConfiguration(CreateOneFrameScenario(epoch));
                first.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                await StageVirtualFramesAsync(first, config, epoch, 7).ConfigureAwait(false);
                for (var i = 0; i < 7; i++)
                    Assert.IsTrue(await first.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
                job = await first.GetRequiredService<CausalSatelliteJournal>().ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
                Assert.IsNotNull(job);
                Assert.HasCount(1, job.Input.Extraction.Candidates);
            }

            using var recovered = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            var journal = recovered.GetRequiredService<CausalSatelliteJournal>();
            var coordinator = recovered.GetRequiredService<CausalSatelliteCoordinator>();
            var capture = job.Input.Capture.CaptureId;
            var extraction = job.Input.Extraction.ExtractionIdentitySha256;
            Assert.AreEqual(CausalSatelliteWorkState.Pending, await journal.ReadWorkStateAsync(capture, extraction, token).ConfigureAwait(false));
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            clock.Advance(CausalSatelliteCoordinator.WorkLifetime);
            Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.AreEqual(CausalSatelliteWorkState.Completed, await journal.ReadWorkStateAsync(capture, extraction, token).ConfigureAwait(false));
            var id = (await journal.ReadAssessmentIdsAsync(capture, null, token).ConfigureAwait(false)).Single();
            var original = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.IsNotNull(original);
            Assert.AreEqual(CausalSatelliteReason.MissingSnapshot, original.Reason);
            var candidate = original.Candidates.Single();
            Assert.AreEqual(job.Input.Extraction.Candidates[0].CandidateId, candidate.CandidateId);
            Assert.AreEqual(CausalSatelliteDisposition.Unknown, candidate.Disposition);
            var before = CausalSatelliteAssociationJson.Serialize(original);
            var same = await journal.AppendAssessmentAsync(original, token).ConfigureAwait(false);
            Assert.AreEqual((id, false), same);
            Assert.IsNull(await journal.CompleteAsync(original, token).ConfigureAwait(false));

            var correction = new CausalSatelliteCorrectionV1(CausalSatelliteAssociationJson.CorrectionSchema,
                Guid.NewGuid(), id, candidate.CandidateId, null, clock.GetUtcNow(),
                "operator-a", CausalSatelliteCorrectionKind.NeedsReview, null, "Inspect measured and predicted layers.");
            await journal.AppendCorrectionAsync(correction, token).ConfigureAwait(false);
            await journal.AppendCorrectionAsync(correction, token).ConfigureAwait(false);
            var successor = correction with
            {
                CorrectionId = Guid.NewGuid(),
                SupersedesCorrectionId = correction.CorrectionId,
                RecordedUtc = correction.RecordedUtc.AddSeconds(1),
                Kind = CausalSatelliteCorrectionKind.DisputeAssociation
            };
            await journal.AppendCorrectionAsync(successor, token).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.AppendCorrectionAsync(successor with { CorrectionId = Guid.NewGuid() }, token).ConfigureAwait(false)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.AppendCorrectionAsync(correction with { Reason = "different" }, token).ConfigureAwait(false)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.AppendCorrectionAsync(successor with { CorrectionId = Guid.NewGuid(), RecordedUtc = correction.RecordedUtc }, token)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.AppendCorrectionAsync(correction with { CorrectionId = Guid.NewGuid(), CandidateId = Guid.NewGuid() }, token)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(correction, await journal.ReadCorrectionAsync(correction.CorrectionId, token).ConfigureAwait(false));
            Assert.AreEqual(successor, await journal.ReadCorrectionAsync(successor.CorrectionId, token).ConfigureAwait(false));
            Assert.HasCount(2, await journal.ReadCorrectionIdsAsync(id, null, token).ConfigureAwait(false));
            Assert.IsNull(await journal.ReadCorrectionAsync(Guid.NewGuid(), token).ConfigureAwait(false));
            Assert.IsNull(await journal.ReadAssessmentAsync(new string('A', 64), token).ConfigureAwait(false));
            Assert.IsNull(await journal.ReadWorkStateAsync(Guid.NewGuid(), extraction, token).ConfigureAwait(false));
            Assert.HasCount(1, await journal.ReadCorrectionIdsAsync(id,
                (await journal.ReadCorrectionIdsAsync(id, null, token).ConfigureAwait(false))[0], token).ConfigureAwait(false));

            var newPrediction = new CausalSatellitePredictionEvidence(
                new(new string('E', 64), null, new string('F', 64), null, null), null, CausalSatelliteReason.PredictionUnavailable);
            var reassessment = await coordinator.AppendAsync(job.Input, newPrediction, null, null, token).ConfigureAwait(false);
            Assert.AreNotEqual(id, reassessment);
            Assert.AreEqual(reassessment, await coordinator.AppendAsync(job.Input, newPrediction, null, null, token).ConfigureAwait(false));
            Assert.HasCount(2, await journal.ReadAssessmentIdsAsync(capture, null, token).ConfigureAwait(false));
            CollectionAssert.AreEqual(before, CausalSatelliteAssociationJson.Serialize(
                (await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false))!));
            Assert.HasCount(1, await journal.ReadAssessmentIdsAsync(capture,
                (await journal.ReadAssessmentIdsAsync(capture, null, token).ConfigureAwait(false))[0], token).ConfigureAwait(false));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "journal", "causal-satellite-v1.db"), Pooling = false }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            using var tamper = connection.CreateCommand();
            tamper.CommandText = "UPDATE correction SET checksum = 'corrupt'; UPDATE assessment SET payload = X'00';";
            await tamper.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.ReadCorrectionAsync(correction.CorrectionId, token).ConfigureAwait(false)).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_ReassessmentEmitsOneRevisionOnTheCameraAgentMeter()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var token = CancellationToken.None;
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            using var coordinator = new CausalSatelliteCoordinator(journal, new PresetInputReader(null), CausalSatelliteEdgeOptions(),
                TimeProvider.System, NullLogger<CausalSatelliteCoordinator>.Instance);
            var input = CreateCausalSatelliteTestInput();
            long revisions = 0;
            using var meter = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "HVO.SkyMonitor.CameraAgent.CausalSatellite" && instrument.Name == "causal_satellite.revisions")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meter.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref revisions, value));
            meter.Start();

            var id = await coordinator.AppendAsync(input, null, null, null, token).ConfigureAwait(false);
            Assert.AreEqual(id, await coordinator.AppendAsync(input, null, null, null, token).ConfigureAwait(false));
            Assert.AreEqual(1L, Interlocked.Read(ref revisions));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_JournalBaselineRefusalBacksOffEscalatesAndResetsAfterRecovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var clock = new CausalSatellitePollClock(new(2025, 1, 15, 8, 0, 0, TimeSpan.Zero));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = guard.Token;
        try
        {
            var path = Path.Combine(root, "journal", "causal-satellite-v1.db");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                await database.OpenAsync(token).ConfigureAwait(false);
                using var version = database.CreateCommand();
                version.CommandText = "PRAGMA user_version = 99;";
                await version.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var degraded = -1;
            long failedPolls = 0;
            using var meter = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "HVO.SkyMonitor.CameraAgent.CausalSatellite" &&
                        instrument.Name is "causal_satellite.journal.degraded" or "causal_satellite.work")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meter.SetMeasurementEventCallback<int>((_, value, _, _) => degraded = value);
            meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                    if (tag is { Key: "outcome", Value: "journal-failed" }) Interlocked.Add(ref failedPolls, value);
            });
            meter.Start();

            using var journal = new CausalSatelliteJournal(root);
            var logger = new CausalSatelliteLogRecorder();
            using var coordinator = new CausalSatelliteCoordinator(journal, new PresetInputReader(null),
                CausalSatelliteEdgeOptions(), clock, logger);
            await coordinator.StartAsync(token).ConfigureAwait(false);

            int[] delays = [500, 1000, 2000, 4000, 4000];
            for (var attempt = 0; attempt < delays.Length; attempt++)
            {
                var delay = await clock.Delays.ReadAsync(token).ConfigureAwait(false);
                Assert.AreEqual(TimeSpan.FromMilliseconds(delays[attempt]), delay);
                Assert.AreEqual(attempt + 1L, Interlocked.Read(ref failedPolls));
                meter.RecordObservableInstruments();
                Assert.AreEqual(attempt >= 2 ? 1 : 0, degraded);
                if (attempt == delays.Length - 1)
                {
                    CollectionAssert.AreEqual(new[] { (LogLevel.Warning, 5751), (LogLevel.Error, 5754) }, logger.JournalEvents.ToArray());
                    File.Move(path, path + ".refused");
                }
                clock.Advance(delay);
            }
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), await clock.Delays.ReadAsync(token).ConfigureAwait(false));
            meter.RecordObservableInstruments();
            Assert.AreEqual(0, degraded);

            Directory.Move(Path.GetDirectoryName(path)!, Path.Combine(root, "journal-offline"));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.AreEqual(TimeSpan.FromMilliseconds(500), await clock.Delays.ReadAsync(token).ConfigureAwait(false));
            await coordinator.StopAsync(token).ConfigureAwait(false);
            await coordinator.ExecuteTask!.WaitAsync(token).ConfigureAwait(false);
            Assert.AreEqual(0, clock.ActiveTimers);
            Assert.AreEqual(6L, Interlocked.Read(ref failedPolls));
            CollectionAssert.AreEqual(new[]
            {
                (LogLevel.Warning, 5751), (LogLevel.Error, 5754), (LogLevel.Information, 5755), (LogLevel.Warning, 5751)
            }, logger.JournalEvents.ToArray());
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_IdleJournalReadDoesNotConsumeReassessmentCapacity()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddMinutes(10));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = guard.Token;
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            var input = await AdmitCausalSatelliteTestInputAsync(journal, clock, token).ConfigureAwait(false);
            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "journal", "causal-satellite-v1.db"), Pooling = false }.ToString()))
            {
                await database.OpenAsync(token).ConfigureAwait(false);
                using var poison = database.CreateCommand();
                poison.CommandText = "UPDATE work SET payload = X'7B';";
                Assert.AreEqual(1, await poison.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var logger = new CausalSatelliteLogRecorder
            {
                HoldQuarantined = () => releaseRead.Task.WaitAsync(token).GetAwaiter().GetResult()
            };
            using var coordinator = new CausalSatelliteCoordinator(journal, new CallbackInputReader(
                () => throw new AssertFailedException("An idle poll must not execute an input read.")), CausalSatelliteEdgeOptions(), clock, logger);
            var idlePoll = Task.Run(async () => await coordinator.ProcessNextAsync(token).ConfigureAwait(false), token);
            try
            {
                await logger.Quarantined.Task.WaitAsync(token).ConfigureAwait(false);
                Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
                var id = await coordinator.AppendAsync(input, null, null, null, token).ConfigureAwait(false);
                Assert.IsNotNull(await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false));
            }
            finally
            {
                releaseRead.TrySetResult();
                Assert.IsFalse(await idlePoll.WaitAsync(token).ConfigureAwait(false));
            }
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow("file-not-found")]
    [DataRow("directory-not-found")]
    [DataRow("end-of-stream")]
    [DataRow("fault-not-found")]
    [DataRow("fault-containment")]
    [DataRow("fault-io")]
    public async Task CausalSatellite_InputIoRetriesOnlyTransientFailures(string caseKey)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddMinutes(10));
        var token = CancellationToken.None;
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            var input = await AdmitCausalSatelliteTestInputAsync(journal, clock, token).ConfigureAwait(false);
            var capture = input.Capture.CaptureId;
            var extraction = input.Extraction.ExtractionIdentitySha256;
            (IOException Failure, bool Retries) testCase = caseKey switch
            {
                "file-not-found" => (new FileNotFoundException(), false),
                "directory-not-found" => (new DirectoryNotFoundException(), false),
                "end-of-stream" => (new EndOfStreamException(), false),
                "fault-not-found" => (new FileSystemFaultException(FileSystemFaultKind.NotFound, "read", "retained-input"), false),
                "fault-containment" => (new FileSystemFaultException(FileSystemFaultKind.Containment, "read", "retained-input"), false),
                "fault-io" => (new FileSystemFaultException(FileSystemFaultKind.Io, "read", "retained-input"), true),
                _ => throw new ArgumentOutOfRangeException(nameof(caseKey), caseKey, "Unknown input I/O test case.")
            };
            var (failure, retries) = testCase;
            var reads = 0;
            var reader = new CallbackInputReader(() => ++reads == 1 ? throw failure : new(null, null, null));
            using var coordinator = new CausalSatelliteCoordinator(journal, reader, CausalSatelliteEdgeOptions(), clock,
                NullLogger<CausalSatelliteCoordinator>.Instance);
            Assert.AreEqual(!retries, await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            if (retries)
            {
                Assert.AreEqual(CausalSatelliteWorkState.Pending, await journal.ReadWorkStateAsync(capture, extraction, token).ConfigureAwait(false));
                Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(capture, null, token).ConfigureAwait(false));
                Assert.IsNull(await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false));
                clock.Advance(TimeSpan.FromMilliseconds(250));
                var deferred = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteReason.Deadline, deferred?.Waiting);
                Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            }
            Assert.AreEqual(CausalSatelliteWorkState.Completed, await journal.ReadWorkStateAsync(capture, extraction, token).ConfigureAwait(false));
            var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(capture, null, token).ConfigureAwait(false));
            var assessment = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.AreEqual(retries ? CausalSatelliteReason.MissingMeasuredGeometry : CausalSatelliteReason.PredictionUnavailable, assessment?.Reason);
            clock.Advance(CausalSatelliteCoordinator.WorkLifetime);
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.AreEqual(retries ? 2 : 1, reads);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_ForeignCancellationPropagatesWithoutDeferring()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var now = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new CausalSatellitePollClock(now);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = guard.Token;
        var cancellation = new OperationCanceledException(new CancellationToken(canceled: true));
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            var input = await AdmitCausalSatelliteTestInputAsync(journal, clock, token).ConfigureAwait(false);
            var capture = input.Capture.CaptureId;
            var extraction = input.Extraction.ExtractionIdentitySha256;
            var ready = false;
            var reader = new CallbackInputReader(() => Volatile.Read(ref ready) ? new(null, null, null) : throw cancellation);
            using (var coordinator = new CausalSatelliteCoordinator(journal, reader, CausalSatelliteEdgeOptions(), new MutableTimeProvider(now),
                NullLogger<CausalSatelliteCoordinator>.Instance))
            {
                var observed = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                    () => coordinator.ProcessNextAsync(token).AsTask()).ConfigureAwait(false);
                Assert.AreSame(cancellation, observed);
                await AssertPendingAsync(token).ConfigureAwait(false);
            }

            var degraded = -1;
            using var meter = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "HVO.SkyMonitor.CameraAgent.CausalSatellite" &&
                        instrument.Name == "causal_satellite.journal.degraded") listener.EnableMeasurementEvents(instrument);
                }
            };
            meter.SetMeasurementEventCallback<int>((_, value, _, _) => degraded = value);
            meter.Start();

            var logger = new CausalSatelliteLogRecorder();
            var builder = CreateCausalSatelliteHostBuilder(journal, clock, reader);
            builder.Services.AddSingleton<ILogger<CausalSatelliteCoordinator>>(logger);
            using var host = builder.Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, token);
            var poll = TimeSpan.FromMilliseconds(250);
            try
            {
                await host.StartAsync(run.Token).ConfigureAwait(false);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0) clock.Advance(poll);
                    await WaitForPollAsync().ConfigureAwait(false);
                    await AssertPendingAsync(run.Token).ConfigureAwait(false);
                    Assert.HasCount(attempt + 1, logger.ForeignCancellationRetries);
                }
                meter.RecordObservableInstruments();
                Assert.AreEqual(0, degraded);
                Assert.IsEmpty(logger.JournalEvents);

                Volatile.Write(ref ready, true);
                clock.Advance(poll);
                await WaitForPollAsync().ConfigureAwait(false);
                Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested);
                Assert.AreEqual(CausalSatelliteWorkState.Completed, await journal.ReadWorkStateAsync(capture, extraction, run.Token).ConfigureAwait(false));
                var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(capture, null, run.Token).ConfigureAwait(false));
                var assessment = await journal.ReadAssessmentAsync(id, run.Token).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, assessment?.Reason);
            }
            finally { await host.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            CollectionAssert.AreEqual(new[] { LogLevel.Debug, LogLevel.Debug, LogLevel.Debug }, logger.ForeignCancellationRetries.ToArray());

            async Task WaitForPollAsync()
            {
                Assert.AreEqual(CausalSatelliteCoordinator.ExecutionLimit, await clock.Delays.ReadAsync(run.Token).ConfigureAwait(false));
                Assert.AreEqual(poll, await clock.Delays.ReadAsync(run.Token).ConfigureAwait(false));
            }

            async Task AssertPendingAsync(CancellationToken cancellationToken)
            {
                Assert.AreEqual(CausalSatelliteWorkState.Pending, await journal.ReadWorkStateAsync(capture, extraction, cancellationToken).ConfigureAwait(false));
                var unchanged = await journal.ReadNextAsync(now, cancellationToken).ConfigureAwait(false);
                Assert.IsNotNull(unchanged);
                Assert.IsNull(unchanged.Waiting);
                Assert.IsNull(unchanged.WaitingPin);
                Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(capture, null, cancellationToken).ConfigureAwait(false));
            }
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_PrunesExpiredWaitingInputsEvenWhenTheirJobIsNoLongerPending()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var started = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(started);
        var expires = started + CausalSatelliteCoordinator.WorkLifetime;
        var poll = TimeSpan.FromMilliseconds(250);
        var token = CancellationToken.None;
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            var fixture = new CaptureSatelliteFixture();
            var input = CreateCausalSatelliteTestInput(fixture);
            var hash = ProcessingIdentity.ComputePayloadSha256(CaptureSatelliteProducts.SerializeInput(fixture.Evidence));
            var product = new DurableCaptureProduct(hash, fixture.Descriptor.Artifact.ArtifactId, input.Capture.CaptureId,
                "satellite", FrameArtifactRole.Metadata, "satellite-inputs", ProcessingProductKind.Metadata,
                CaptureSatelliteProducts.InputSchema, hash);
            var reader = new CachingWaitingInputReader(new(product, fixture.Evidence, fixture.Input.Plan, hash));
            using var coordinator = new CausalSatelliteCoordinator(journal, reader, CausalSatelliteEdgeOptions(), clock,
                NullLogger<CausalSatelliteCoordinator>.Instance);
            var cacheField = typeof(CausalSatelliteCoordinator).GetField("waitingInputs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var waitingInputs = (System.Collections.IDictionary)cacheField.GetValue(coordinator)!;

            await coordinator.AdmitAsync(input, token).ConfigureAwait(false);
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.HasCount(1, waitingInputs);
            clock.Advance(poll);
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.AreEqual(1, reader.EvidenceReads);

            clock.Advance(poll);
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            Assert.AreEqual(expires, job.ExpiresUtc);
            await journal.FailAsync(job, token).ConfigureAwait(false);

            clock.Advance(expires - clock.GetUtcNow() - TimeSpan.FromTicks(1));
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.HasCount(1, waitingInputs);
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.IsEmpty(waitingInputs);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalSatellite_HostCompletesLinkedTokenDeadline()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var clock = new CausalSatellitePollClock(new(2025, 1, 15, 8, 0, 0, TimeSpan.Zero));
        try
        {
            using var journal = new CausalSatelliteJournal(root);
            var token = CancellationToken.None;
            var input = await AdmitCausalSatelliteTestInputAsync(journal, clock, token).ConfigureAwait(false);
            var reader = new LinkedTokenWaitingReader();
            using var host = CreateCausalSatelliteHostBuilder(journal, clock, reader).Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            run.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await host.StartAsync(run.Token).ConfigureAwait(false);
                await reader.Entered.Task.WaitAsync(run.Token).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteCoordinator.ExecutionLimit, await clock.Delays.ReadAsync(run.Token).ConfigureAwait(false));
                clock.Advance(CausalSatelliteCoordinator.ExecutionLimit);
                Assert.AreEqual(TimeSpan.FromMilliseconds(250), await clock.Delays.ReadAsync(run.Token).ConfigureAwait(false));
                Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested);
                var capture = input.Capture.CaptureId;
                Assert.AreEqual(CausalSatelliteWorkState.Completed,
                    await journal.ReadWorkStateAsync(capture, input.Extraction.ExtractionIdentitySha256, run.Token).ConfigureAwait(false));
                var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(capture, null, run.Token).ConfigureAwait(false));
                var assessment = await journal.ReadAssessmentAsync(id, run.Token).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteReason.Deadline, assessment?.Reason);
            }
            finally { await host.StopAsync(token).ConfigureAwait(false); }
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CausalSatellite_QueueOverloadRollbackCancellationAndDeadlineAreBounded()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddMinutes(10));
        var token = CancellationToken.None;
        try
        {
            using var fixture = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            var config = CreateConfiguration(CreateOneFrameScenario(epoch));
            fixture.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(fixture, config, epoch, 7).ConfigureAwait(false);
            for (var i = 0; i < 7; i++)
                Assert.IsTrue(await fixture.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            var journal = fixture.GetRequiredService<CausalSatelliteJournal>();
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            var queued = (await journal.AdmitAsync(job.Input, clock.GetUtcNow(), job.ExpiresUtc, token).ConfigureAwait(false));
            Assert.AreEqual((CausalSatelliteWorkState.Pending, false), queued);
            for (var i = 1; i < CausalSatelliteJournal.QueueCapacity; i++)
                Assert.AreEqual((CausalSatelliteWorkState.Pending, true), await journal.AdmitAsync(
                    job.Input with { Capture = job.Input.Capture with { CaptureId = Guid.NewGuid() } },
                    clock.GetUtcNow(), job.ExpiresUtc, token).ConfigureAwait(false));
            var dropped = job.Input with { Capture = job.Input.Capture with { CaptureId = Guid.NewGuid() } };
            await fixture.GetRequiredService<CausalSatelliteCoordinator>().AdmitAsync(dropped, token).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteWorkState.Dropped,
                await journal.ReadWorkStateAsync(dropped.Capture.CaptureId, dropped.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
            Assert.AreEqual((CausalSatelliteWorkState.Dropped, false),
                await journal.AdmitAsync(dropped, clock.GetUtcNow(), job.ExpiresUtc, token).ConfigureAwait(false));

            var result = CausalSatelliteAssociation.Assess(job.Input, null, null, null);
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await journal.CompleteAsync(result, token, static () => throw new IOException("before commit"))
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(CausalSatelliteWorkState.Pending, await journal.ReadWorkStateAsync(job.Input.Capture.CaptureId,
                job.Input.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
            Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(job.Input.Capture.CaptureId, null, token).ConfigureAwait(false));

            var timer = new ExposureTestTimeProvider(clock.GetUtcNow());
            var waiting = new LinkedTokenWaitingReader();
            var pin = new CausalSatellitePredictionPinV1(new string('A', 64), new string('B', 64), new string('C', 64), null, null);
            await journal.DeferAsync(job, clock.GetUtcNow(), CausalSatelliteReason.MissingMeasuredGeometry, pin, token).ConfigureAwait(false);
            using var coordinator = new CausalSatelliteCoordinator(journal, waiting,
                fixture.GetRequiredService<IOptions<CameraAgentHostOptions>>(), timer, NullLogger<CausalSatelliteCoordinator>.Instance);
            using (var cancelled = new CancellationTokenSource())
            {
                var processing = coordinator.ProcessNextAsync(cancelled.Token).AsTask();
                await waiting.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                    await coordinator.AppendAsync(job.Input, null, null, null, token).ConfigureAwait(false)).ConfigureAwait(false);
                await cancelled.CancelAsync().ConfigureAwait(false);
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await processing.ConfigureAwait(false)).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteWorkState.Pending, await journal.ReadWorkStateAsync(job.Input.Capture.CaptureId,
                    job.Input.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
            }

            var deadlineRun = coordinator.ProcessNextAsync(token).AsTask();
            await waiting.EnteredAgain.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            timer.Advance(CausalSatelliteCoordinator.ExecutionLimit);
            Assert.IsTrue(await deadlineRun.ConfigureAwait(false));
            var id = (await journal.ReadAssessmentIdsAsync(job.Input.Capture.CaptureId, null, token).ConfigureAwait(false)).Single();
            var timedOut = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.IsNotNull(timedOut);
            Assert.AreEqual(CausalSatelliteReason.Deadline, timedOut.Reason);
            Assert.AreEqual(pin, timedOut.Prediction);
            using var recovered = new CausalSatelliteJournal(root);
            Assert.AreEqual(CausalSatelliteWorkState.Dropped, await recovered.ReadWorkStateAsync(dropped.Capture.CaptureId,
                dropped.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
            Assert.AreEqual((CausalSatelliteWorkState.Pending, true), await recovered.AdmitAsync(
                    job.Input with { Capture = job.Input.Capture with { CaptureId = Guid.NewGuid() } },
                    clock.GetUtcNow(), clock.GetUtcNow() + CausalSatelliteCoordinator.WorkLifetime, token).ConfigureAwait(false));
            var next = await recovered.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(next);
            using var lettingExpire = new CausalSatelliteCoordinator(recovered, new PresetInputReader(new(
                new(pin, null, CausalSatelliteReason.Compared), null, null, CausalSatelliteReason.MissingMeasuredGeometry)),
                fixture.GetRequiredService<IOptions<CameraAgentHostOptions>>(), clock, NullLogger<CausalSatelliteCoordinator>.Instance);
            Assert.IsFalse(await lettingExpire.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.IsFalse(await lettingExpire.ProcessNextAsync(token).ConfigureAwait(false));

            using var faulting = new CausalSatelliteCoordinator(recovered, new PresetInputReader(null),
                fixture.GetRequiredService<IOptions<CameraAgentHostOptions>>(), clock, NullLogger<CausalSatelliteCoordinator>.Instance);
            Assert.IsTrue(await faulting.ProcessNextAsync(token).ConfigureAwait(false));
            clock.Advance(CausalSatelliteCoordinator.WorkLifetime);
            var deferred = new List<CausalSatelliteAssessmentV1>();
            while (await lettingExpire.ProcessNextAsync(token).ConfigureAwait(false))
            {
                var ids = await recovered.ReadAssessmentIdsAsync(next.Input.Capture.CaptureId, null, token).ConfigureAwait(false);
                if (ids.Count == 0) continue;
                deferred.Add((await recovered.ReadAssessmentAsync(ids[0], token).ConfigureAwait(false))!);
                break;
            }
            var expired = Assert.ContainsSingle(deferred);
            Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, expired.Reason);
            Assert.AreEqual(pin, expired.Prediction);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false)]
    [DataRow(true)]
    public Task CausalSatellite_HostRetriesStartupStorageOutageAndCompares(bool rejectFirstDeferral)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return CaptureSatelliteIntegrationTests.VerifyComparedCaptureAsync(root, CompareAfterRecoveryAsync);

        async Task<CausalSatelliteAssessmentV1> CompareAfterRecoveryAsync(CausalSatelliteJournal journal,
            CausalSatelliteExtractionV1 input, CausalSatelliteInputs retained)
        {
            var token = CancellationToken.None;
            var now = input.Capture.Exposure.EndUtc;
            var clock = new MutableTimeProvider(now);
            var capture = input.Capture.CaptureId;
            var extraction = input.Extraction.ExtractionIdentitySha256;
            var storageReady = 0;
            var attempts = 0;
            var reader = new CallbackInputReader(() =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref storageReady) != 0)
                    return retained;
                if (rejectFirstDeferral)
                    return new(null, null, null, CausalSatelliteReason.PredictionUnavailable);
                throw new SiloStoreUnavailableException("fixture", "binding verification", false);
            });
            Assert.AreEqual((CausalSatelliteWorkState.Pending, true), await journal.AdmitAsync(input, now,
                now + CausalSatelliteCoordinator.WorkLifetime, token).ConfigureAwait(false));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "journal", "causal-satellite-v1.db"), Pooling = false }.ToString());
            using var reject = connection.CreateCommand();
            if (rejectFirstDeferral)
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                reject.CommandText = """
                    CREATE TRIGGER reject_defer BEFORE UPDATE OF waiting_reason ON work
                    BEGIN SELECT RAISE(ABORT, 'Injected defer write failure'); END;
                    """;
                await reject.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var logger = new CausalSatelliteLogRecorder();
            var builder = CreateCausalSatelliteHostBuilder(journal, clock, reader);
            builder.Services.AddSingleton<ILogger<CausalSatelliteCoordinator>>(logger);
            using var host = builder.Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await host.StartAsync(deadline.Token).ConfigureAwait(false);
                if (rejectFirstDeferral)
                {
                    await logger.SqliteFailure.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                    Assert.IsNotNull(await journal.ReadNextAsync(now, deadline.Token).ConfigureAwait(false));
                    reject.CommandText = "DROP TRIGGER reject_defer";
                    await reject.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
                }

                while (await journal.ReadNextAsync(now, deadline.Token).ConfigureAwait(false) is not null)
                    await Task.Delay(10, deadline.Token).ConfigureAwait(false);
                Assert.AreEqual(CausalSatelliteWorkState.Pending,
                    await journal.ReadWorkStateAsync(capture, extraction, deadline.Token).ConfigureAwait(false));
                Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(capture, null, deadline.Token).ConfigureAwait(false));
                var nextPoll = now.AddSeconds(1);
                var deferred = await journal.ReadNextAsync(nextPoll, deadline.Token).ConfigureAwait(false);
                Assert.IsNotNull(deferred);
                Assert.AreEqual(rejectFirstDeferral ? CausalSatelliteReason.PredictionUnavailable : CausalSatelliteReason.Deadline, deferred.Waiting);
                Assert.AreEqual(now + CausalSatelliteCoordinator.WorkLifetime, deferred.ExpiresUtc);

                Volatile.Write(ref storageReady, 1);
                clock.Advance(nextPoll - now);
                while (await journal.ReadWorkStateAsync(capture, extraction, deadline.Token).ConfigureAwait(false) != CausalSatelliteWorkState.Completed)
                    await Task.Delay(10, deadline.Token).ConfigureAwait(false);
                Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested);
                if (!rejectFirstDeferral)
                    Assert.AreEqual(2, Volatile.Read(ref attempts));
                var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(capture, null, deadline.Token).ConfigureAwait(false));
                var assessment = await journal.ReadAssessmentAsync(id, deadline.Token).ConfigureAwait(false);
                Assert.IsNotNull(assessment);
                return assessment;
            }
            finally { await host.StopAsync(token).ConfigureAwait(false); }
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CausalSatellite_HostedWorkerRunsAndObservesJournalFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddMinutes(10));
        var token = CancellationToken.None;
        var guard = TimeSpan.FromSeconds(5);
        try
        {
            using var fixture = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            var configuration = CreateConfiguration(CreateOneFrameScenario(epoch));
            fixture.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(fixture, configuration, epoch, 7).ConfigureAwait(false);
            for (var i = 0; i < 7; i++)
                Assert.IsTrue(await fixture.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            var journal = fixture.GetRequiredService<CausalSatelliteJournal>();
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            var options = fixture.GetRequiredService<IOptions<CameraAgentHostOptions>>();
            var reader = new PresetInputReader(new(null, null, null));
            using (var hosted = new CausalSatelliteCoordinator(journal, reader, options, clock, NullLogger<CausalSatelliteCoordinator>.Instance))
            {
                await hosted.StartAsync(token).ConfigureAwait(false);
                using var deadline = new CancellationTokenSource(guard);
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token).ConfigureAwait(false);
                }
                while (await journal.ReadWorkStateAsync(job.Input.Capture.CaptureId,
                    job.Input.Extraction.ExtractionIdentitySha256, deadline.Token).ConfigureAwait(false) != CausalSatelliteWorkState.Completed);
                await hosted.StopAsync(deadline.Token).ConfigureAwait(false);
            }

            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(blocked);
            await File.WriteAllTextAsync(Path.Combine(blocked, "journal"), "directory unavailable", token).ConfigureAwait(false);
            using var unavailable = new CausalSatelliteJournal(blocked);
            var recoveryTime = new ExposureTestTimeProvider(clock.GetUtcNow());
            using var faulting = new CausalSatelliteCoordinator(unavailable, reader, options, recoveryTime,
                NullLogger<CausalSatelliteCoordinator>.Instance);
            await faulting.AdmitAsync(job.Input, token).ConfigureAwait(false);
            await faulting.StartAsync(token).ConfigureAwait(false);
            await recoveryTime.TimerCreated.Task.WaitAsync(guard).ConfigureAwait(false);
            await faulting.StopAsync(token).ConfigureAwait(false);

            using var disabled = new CausalSatelliteCoordinator(journal, reader, Options.Create(new CameraAgentHostOptions
            {
                TransientDetection = new() { CausalSatelliteAssociationEnabled = true, Mode = TransientOperatingMode.Off }
            }), clock, NullLogger<CausalSatelliteCoordinator>.Instance);
            await disabled.StartAsync(token).ConfigureAwait(false);
            await disabled.ExecuteTask!.WaitAsync(guard).ConfigureAwait(false);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CausalSatellite_HostSurvivesPoisonRowsAndRetainedReaderFailures()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(epoch.AddMinutes(10));
        var token = CancellationToken.None;
        try
        {
            using var fixture = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            var configuration = CreateConfiguration(CreateOneFrameScenario(epoch));
            fixture.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(fixture, configuration, epoch, 7).ConfigureAwait(false);
            for (var i = 0; i < 7; i++)
                Assert.IsTrue(await fixture.GetRequiredService<TransientWorkerService>().ProcessFrameAsync(token).ConfigureAwait(false));
            var journal = fixture.GetRequiredService<CausalSatelliteJournal>();
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            var outage = CopyJob();
            var invalidObject = CopyJob();
            var conflict = CopyJob();
            var expired = CopyJob() with { ObservationIds = [] };
            var fallback = CopyJob() with { ObservationIds = [] };
            var following = CopyJob();

            foreach (var input in new[] { outage, invalidObject, conflict, expired, fallback, following })
                Assert.AreEqual((CausalSatelliteWorkState.Pending, true), await journal.AdmitAsync(input, clock.GetUtcNow(),
                    input == expired ? clock.GetUtcNow() : job.ExpiresUtc, token).ConfigureAwait(false));
            var pin = new CausalSatellitePredictionPinV1(new string('A', 64), new string('B', 64), new string('C', 64), null, null);
            await journal.DeferAsync(job with { Input = outage }, clock.GetUtcNow(), CausalSatelliteReason.MissingMeasuredGeometry,
                pin, token).ConfigureAwait(false);
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "journal", "causal-satellite-v1.db"), Pooling = false }.ToString()))
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE work SET payload = X'7B' WHERE capture = $capture;";
                command.Parameters.AddWithValue("$capture", job.Input.Capture.CaptureId.ToString("N"));
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }

            var attempts = 0;
            var reader = new FaultingInputReader(invalidObject.Capture.CaptureId, conflict.Capture.CaptureId,
                fallback.Capture.CaptureId, outage.Capture.CaptureId, () =>
                {
                    if (Interlocked.Increment(ref attempts) == 2)
                        clock.Advance(TimeSpan.FromMilliseconds(1));
                });
            var logger = new CausalSatelliteLogRecorder();
            var builder = CreateCausalSatelliteHostBuilder(journal, clock, reader);
            builder.Services.AddSingleton<ILogger<CausalSatelliteCoordinator>>(logger);
            using var host = builder.Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await host.StartAsync(deadline.Token).ConfigureAwait(false);
                while (await State(following, deadline.Token).ConfigureAwait(false) != CausalSatelliteWorkState.Completed)
                    await Task.Delay(10, deadline.Token).ConfigureAwait(false);
                Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested);
                Assert.AreEqual(CausalSatelliteWorkState.Failed, await State(job.Input, token).ConfigureAwait(false));
                Assert.AreEqual(CausalSatelliteWorkState.Failed, await State(expired, token).ConfigureAwait(false));
                Assert.AreEqual(CausalSatelliteWorkState.Failed, await State(fallback, token).ConfigureAwait(false));
                Assert.IsTrue(logger.Quarantined.Task.IsCompletedSuccessfully);
                Assert.AreEqual(CausalSatelliteWorkState.Pending, await State(outage, token).ConfigureAwait(false));
                Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(outage.Capture.CaptureId, null, token).ConfigureAwait(false));
                foreach (var input in new[] { invalidObject, conflict, following })
                {
                    var ids = await journal.ReadAssessmentIdsAsync(input.Capture.CaptureId, null, token).ConfigureAwait(false);
                    var assessment = await journal.ReadAssessmentAsync(Assert.ContainsSingle(ids), token).ConfigureAwait(false);
                    Assert.IsNotNull(assessment);
                    Assert.AreEqual(input == following ? CausalSatelliteReason.MissingMeasuredGeometry : CausalSatelliteReason.PredictionUnavailable,
                        assessment.Reason);
                }

                // The last read begins before expiration and discovers the outage at the deadline.
                clock.Advance(CausalSatelliteCoordinator.WorkLifetime - TimeSpan.FromMilliseconds(1));
                while (await State(outage, deadline.Token).ConfigureAwait(false) != CausalSatelliteWorkState.Completed)
                    await Task.Delay(10, deadline.Token).ConfigureAwait(false);
                Assert.AreEqual(2, Volatile.Read(ref attempts));
                Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested);
                var outageIds = await journal.ReadAssessmentIdsAsync(outage.Capture.CaptureId, null, token).ConfigureAwait(false);
                var outageAssessment = await journal.ReadAssessmentAsync(Assert.ContainsSingle(outageIds), token).ConfigureAwait(false);
                Assert.IsNotNull(outageAssessment);
                Assert.AreEqual(CausalSatelliteReason.MissingMeasuredGeometry, outageAssessment.Reason);
                Assert.AreEqual(pin, outageAssessment.Prediction);
                using var reopened = new CausalSatelliteJournal(root);
                Assert.AreEqual(CausalSatelliteWorkState.Failed, await reopened.ReadWorkStateAsync(job.Input.Capture.CaptureId,
                    job.Input.Extraction.ExtractionIdentitySha256, token).ConfigureAwait(false));
                Assert.IsNull(await reopened.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false));
            }
            finally { await host.StopAsync(token).ConfigureAwait(false); }

            CausalSatelliteExtractionV1 CopyJob() => job.Input with { Capture = job.Input.Capture with { CaptureId = Guid.NewGuid() } };
            ValueTask<CausalSatelliteWorkState?> State(CausalSatelliteExtractionV1 input, CancellationToken cancellationToken) =>
                journal.ReadWorkStateAsync(input.Capture.CaptureId, input.Extraction.ExtractionIdentitySha256, cancellationToken);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalDetector_StartupAndDroppedSequenceRequireTwoActualPredecessors()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddMinutes(1));
        var scene = CreateOneFrameScenario(epoch, offsetSeconds: 25);
        var trail = scene.SensorTracks.Single();
        var config = CreateConfiguration(scene with
        {
            SkyTracks = [],
            TemporalSampleCount = 32,
            SensorTracks = [trail with { Keyframes = trail.Keyframes.Select(k => k with { ElectronsPerSecond = 32_000 }).ToArray() }]
        });
        var token = CancellationToken.None;
        try
        {
            using var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(provider, config, epoch, 2).ConfigureAwait(false);
            var ingress = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1);
            var lost = await ingress.ReserveIdentityAsync(config.AgentId!, Guid.NewGuid(), Guid.NewGuid(), token).ConfigureAwait(false);
            Assert.AreEqual(3L, lost.CaptureSequence);
            await StageVirtualFramesAsync(provider, config, epoch.AddSeconds(15), 3).ConfigureAwait(false);
            int[] sequences = [1, 2, 4, 5, 6];
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var raw = await ReadCausalRawEvidenceAsync(store, config.AgentId!, sequences).ConfigureAwait(false);
            var journal = provider.GetRequiredService<CausalSatelliteJournal>();
            var worker = provider.GetRequiredService<TransientWorkerService>();
            string[] available = ["N", "N-1,N", "N-2,N", "N-1,N"];
            for (var i = 0; i < available.Length; i++)
            {
                Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
                var outcome = (await store.ReadRecentCaptureOutcomesAsync(5, token).ConfigureAwait(false))
                    .Single(o => o.CaptureId == raw[i].CaptureId);
                Assert.AreEqual(i < 2 ? "causal-context-pending" : TransientTemporalBackgroundReasonCodes.SequenceGap, outcome.Reason);
                Assert.IsFalse(outcome.CausalSucceeded);
                Assert.AreEqual(0, outcome.CandidateCount);
                var stages = await store.ReadCaptureStageEventsAsync(outcome.CaptureId, token).ConfigureAwait(false);
                Assert.AreEqual(available[i], stages.Single(stage => stage.StageKey == "causal-context").State);
                Assert.IsNull(await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false));
            }
            Assert.IsTrue(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            Assert.AreEqual(raw[4], job.Input.Capture);
            var context = job.Input.Extraction.Background.Sources;
            CollectionAssert.AreEqual(new long[] { 4, 5, 6 }, context.Select(s => s.CaptureSequence).ToArray());
            CollectionAssert.AreEqual(raw.Skip(2).Select(c => c.RawArtifactId).ToArray(), context.Select(s => s.EvidenceId).ToArray());
            var candidate = Assert.ContainsSingle(job.Input.Extraction.Candidates);
            Assert.AreEqual(raw[4].RawArtifactId, candidate.Geometry?.SourceEvidenceId);
            var measured = candidate.Geometry!.Polyline;
            // The injected sensor trail spans x=16..48 at y=24 on the 64x48 Mono16 grid.
            Assert.IsTrue(measured.Min(p => p.X) <= 20 && measured.Max(p => p.X) >= 44);
            Assert.IsTrue(measured.All(p => Math.Abs(p.Y - 24) <= 2));
            Assert.IsTrue(candidate.Features is { IntegratedSignalAdu: > 0 });
            Assert.IsFalse(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            CollectionAssert.AreEqual(raw, await ReadCausalRawEvidenceAsync(store, config.AgentId!, sequences).ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CausalDetector_LiveReceiptPrecedesCenteredRefinementAndSurvivesRestart(bool centeredDeadlineExpired)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddSeconds(22));
        var config = CreateConfiguration(CreateOneFrameScenario(epoch));
        var token = CancellationToken.None;
        try
        {
            CausalSatelliteJob job;
            string liveId;
            CausalSatelliteCaptureV1[] raw;
            using (var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true))
            {
                provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                await StageVirtualFramesAsync(provider, config, epoch, 5).ConfigureAwait(false);
                var worker = provider.GetRequiredService<TransientWorkerService>();
                var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
                raw = await ReadCausalRawEvidenceAsync(store, config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false);
                await ProcessCausalFramesAsync(worker, 5).ConfigureAwait(false);
                var outcomes = await store.ReadRecentCaptureOutcomesAsync(5, token).ConfigureAwait(false);
                foreach (var control in outcomes.Where(outcome => outcome.CaptureSequence is 3 or 4))
                {
                    Assert.AreEqual(TransientCandidateExtractionReasonCodes.NoCandidate, control.Reason);
                    Assert.AreEqual(0, control.CandidateCount);
                }
                var journal = provider.GetRequiredService<CausalSatelliteJournal>();
                job = (await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false))!;
                Assert.IsNotNull(job);
                Assert.AreEqual(raw[4], job.Input.Capture);
                Assert.IsFalse(job.Input.Extraction.CenteredContextConverged);
                Assert.AreEqual(TransientTemporalBackgroundKind.CausalProvisional, job.Input.Extraction.Background.Kind);
                // Publish with no orbital data before either future capture exists.
                using var coordinator = new CausalSatelliteCoordinator(journal, new PresetInputReader(new(null, null, null)),
                    CausalSatelliteEdgeOptions(), clock, NullLogger<CausalSatelliteCoordinator>.Instance);
                Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
                liveId = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(raw[4].CaptureId, null, token).ConfigureAwait(false));
                var review = await provider.GetRequiredService<ICausalSatelliteReviewService>()
                    .DetailAsync(Assert.ContainsSingle(job.Input.Extraction.Candidates).CandidateId, liveId, token).ConfigureAwait(false);
                Assert.AreEqual(job.Input.Extraction.ExtractionIdentitySha256, review.ExtractionSha256);
                CollectionAssert.AreEqual(new[] { TransientTemporalPosition.NMinus2, TransientTemporalPosition.NMinus1, TransientTemporalPosition.N },
                    review.CausalContext.Select(s => s.Position).ToArray());
                for (var i = 0; i < review.CausalContext.Count; i++)
                {
                    var source = review.CausalContext[i];
                    Assert.AreEqual(i + 3L, source.CaptureSequence);
                    Assert.AreEqual(raw[i + 2].RawArtifactId, source.EvidenceId);
                    Assert.AreEqual(raw[i + 2].Exposure.StartUtc, source.ObservationStartedUtc);
                    Assert.AreEqual(raw[i + 2].Exposure.EndUtc, source.ObservationEndedUtc);
                    Assert.AreEqual(job.Input.Extraction.OrderedSources[i].DetectorInputIdentitySha256, source.DetectorInputIdentitySha256);
                    Assert.AreEqual(raw[i + 2].RawSha256, job.Input.Extraction.OrderedSources[i].Source.Locator.Artifact.ChecksumSha256);
                    Assert.AreEqual(i == 2 ? TransientTemporalSourceDisposition.Target : TransientTemporalSourceDisposition.Included,
                        source.Disposition);
                }
                Assert.IsFalse(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
            }

            string centeredId;
            var stop = new ThrowingRuntimeFaultInjector(TransientRuntimeFaultPoint.AfterObservationExtractionCommit);
            long targetRow;
            using (var restarted = CreateProvider(root, timeProvider: clock, causalSatellites: true, faultInjector: stop))
            {
                restarted.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                var resumed = restarted.GetRequiredService<TransientWorkerService>();
                clock.Advance(TimeSpan.FromSeconds(5));
                await StageVirtualFramesAsync(restarted, config, epoch.AddSeconds(25), 1).ConfigureAwait(false);
                await ProcessCausalFramesAsync(resumed, 1).ConfigureAwait(false);
                Assert.IsFalse(await resumed.ProcessCandidateAsync(token).ConfigureAwait(false));
                clock.Advance(TimeSpan.FromSeconds(5));
                await StageVirtualFramesAsync(restarted, config, epoch.AddSeconds(30), 1).ConfigureAwait(false);
                await ProcessCausalFramesAsync(resumed, 1).ConfigureAwait(false);
                if (centeredDeadlineExpired)
                    clock.Advance(TimeSpan.FromMinutes(11));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await resumed.ProcessCandidateAsync(token)
                    .ConfigureAwait(false)).ConfigureAwait(false);
                Assert.IsTrue(stop.WasInjected);
                var store = restarted.GetRequiredService<SqliteTransientRuntimeStore>();
                targetRow = (await store.LoadWindowAsync(config.AgentId!, 5, [0], token).ConfigureAwait(false))[0].Runtime.RawCaptureRowId;
                centeredId = Assert.ContainsSingle(await store.ReadAllocationsAsync(targetRow, token).ConfigureAwait(false))
                    .ObservationExtraction!.ExtractionIdentitySha256;
            }

            // Even an on-time decision may resume after the timeout has elapsed.
            clock.Advance(TimeSpan.FromMinutes(11));
            using var final = CreateProvider(root, timeProvider: clock, causalSatellites: true, exposureIntegratedStarMask: true);
            final.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            Assert.IsTrue(await final.GetRequiredService<TransientWorkerService>().ProcessCandidateAsync(token).ConfigureAwait(false));
            var runtime = final.GetRequiredService<SqliteTransientRuntimeStore>();
            var slot = Assert.ContainsSingle(await runtime.ReadAllocationsAsync(targetRow, token).ConfigureAwait(false));
            Assert.AreEqual(centeredDeadlineExpired ? TransientEventState.NeedsReview : TransientEventState.Pending,
                await runtime.ReadObservationDecisionAsync(slot, token).ConfigureAwait(false));
            if (centeredDeadlineExpired)
            {
                var finalization = Assert.ContainsSingle(await runtime.ReadEventHistoryAsync(slot.EventId, Guid.Empty, token).ConfigureAwait(false));
                Assert.AreEqual(TransientEventState.NeedsReview, finalization.State);
            }
            Assert.AreEqual(centeredId, slot.ObservationExtraction?.ExtractionIdentitySha256);
            Assert.IsNotNull(slot.CausalExtraction);
            Assert.AreEqual(job.Input.Extraction.ExtractionIdentitySha256, slot.CausalExtraction.ExtractionIdentitySha256);
            var refined = slot.ObservationExtraction;
            Assert.IsNotNull(refined);
            Assert.IsTrue(refined.CenteredContextConverged);
            Assert.AreEqual(TransientTemporalBackgroundKind.CenteredFinal, refined.Background.Kind);
            CollectionAssert.AreEqual(new long[] { 3, 4, 5, 6, 7 }, refined.Background.Sources.Select(s => s.CaptureSequence).ToArray());
            Assert.AreNotEqual(slot.CausalExtraction.ExtractionIdentitySha256, refined.ExtractionIdentitySha256);
            Assert.IsTrue(slot.AssessmentExecution!.Assessment.CreatedUtc >= refined.Background.Sources[^1].ObservationEndedUtc);
            var recovered = final.GetRequiredService<CausalSatelliteJournal>();
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
                await recovered.AdmitAsync(job.Input with { Extraction = refined }, clock.GetUtcNow(), job.ExpiresUtc, token)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.IsNull(await recovered.ReadWorkStateAsync(raw[4].CaptureId, refined.ExtractionIdentitySha256, token).ConfigureAwait(false));
            Assert.AreEqual(liveId, Assert.ContainsSingle(await recovered.ReadAssessmentIdsAsync(raw[4].CaptureId, null, token).ConfigureAwait(false)));
            var assessment = await recovered.ReadAssessmentAsync(liveId, token).ConfigureAwait(false);
            Assert.IsNotNull(assessment);
            Assert.AreEqual(liveId, ProcessingIdentity.ComputePayloadSha256(CausalSatelliteAssociationJson.Serialize(assessment)));
            Assert.AreEqual(slot.CausalExtraction.ExtractionIdentitySha256, assessment.ExtractionIdentitySha256);
            Assert.AreEqual(slot.ObservationId, Assert.ContainsSingle(assessment.Candidates).ObservationId);
            CollectionAssert.AreEqual(raw, await ReadCausalRawEvidenceAsync(runtime, config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Dropped N+3 and centered timeout")]
    [DataRow(true, DisplayName = "Restart with a different star mask")]
    public async Task CausalDetector_AdjacentRefinedAndCausalObservationsFinalizeWithoutShedding(bool restartWithChangedMask)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddSeconds(17));
        var config = CreateConfiguration(CreateAdjacentFrameScenario(epoch));
        var token = CancellationToken.None;
        try
        {
            using var initial = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            initial.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(initial, config, epoch, 4).ConfigureAwait(false);
            var worker = initial.GetRequiredService<TransientWorkerService>();
            await ProcessCausalFramesAsync(worker, 4).ConfigureAwait(false);
            for (var index = 4; index < 7; index++)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                await StageVirtualFramesAsync(initial, config, epoch.AddSeconds(index * 5), 1).ConfigureAwait(false);
                await ProcessCausalFramesAsync(worker, 1).ConfigureAwait(false);
                if (index < 6)
                    Assert.IsFalse(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
            }
            Assert.IsTrue(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
            var store = initial.GetRequiredService<SqliteTransientRuntimeStore>();
            var firstFrame = (await store.LoadWindowAsync(config.AgentId!, 5, [0], token).ConfigureAwait(false))[0];
            var first = Assert.ContainsSingle(await store.ReadAllocationsAsync(firstFrame.Runtime.RawCaptureRowId, token).ConfigureAwait(false));
            Assert.IsNotNull(first.ObservationExtraction);
            Assert.IsTrue(first.ObservationExtraction.CenteredContextConverged);

            if (restartWithChangedMask)
                await initial.DisposeAsync().ConfigureAwait(false);
            using var restarted = restartWithChangedMask
                ? CreateProvider(root, timeProvider: clock, causalSatellites: true, exposureIntegratedStarMask: true)
                : null;
            restarted?.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            var active = restarted ?? initial;
            worker = active.GetRequiredService<TransientWorkerService>();
            store = active.GetRequiredService<SqliteTransientRuntimeStore>();
            if (restartWithChangedMask)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                await StageVirtualFramesAsync(active, config, epoch.AddSeconds(35), 1).ConfigureAwait(false);
                await ProcessCausalFramesAsync(worker, 1).ConfigureAwait(false);
            }
            else
            {
                var ingress = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 1);
                var dropped = await ingress.ReserveIdentityAsync(config.AgentId!, Guid.NewGuid(), Guid.NewGuid(), token).ConfigureAwait(false);
                Assert.AreEqual(8L, dropped.CaptureSequence);
                clock.Advance(TimeSpan.FromSeconds(10));
                await StageVirtualFramesAsync(active, config, epoch.AddSeconds(40), 1).ConfigureAwait(false);
                await ProcessCausalFramesAsync(worker, 1).ConfigureAwait(false);
                Assert.IsFalse(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
                clock.Advance(TimeSpan.FromMinutes(11));
            }
            Assert.IsTrue(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));

            var slots = await store.ReadEventCandidatesAsync(first.EventId, token).ConfigureAwait(false);
            Assert.HasCount(2, slots);
            var second = slots[1];
            Assert.IsNotNull(second.ObservationExtraction);
            Assert.AreEqual(TransientTemporalBackgroundKind.CausalProvisional, second.ObservationExtraction.Background.Kind);
            Assert.AreEqual(second.CausalExtraction!.ExtractionIdentitySha256, second.ObservationExtraction.ExtractionIdentitySha256);
            var firstAssessment = first.AssessmentExecution!.Assessment;
            var secondAssessment = second.AssessmentExecution!.Assessment;
            Assert.IsTrue(second.AllocatedUtc < firstAssessment.CreatedUtc, "The causal allocation must predate the previous centered assessment.");
            Assert.IsTrue(firstAssessment.CreatedUtc < secondAssessment.CreatedUtc);
            var versions = await store.ReadEventHistoryAsync(first.EventId, Guid.Empty, token).ConfigureAwait(false);
            Assert.HasCount(2, versions);
            var latest = versions.Single(static version => version.Version == 2);
            Assert.HasCount(2, latest.Observations);
            CollectionAssert.AreEqual(new[] { firstAssessment.AssessmentId, secondAssessment.AssessmentId },
                latest.Assessments.Select(static assessment => assessment.AssessmentId).ToArray());
            Assert.AreEqual(TransientEventState.NeedsReview, latest.State);
            Assert.IsTrue(secondAssessment.CreatedUtc <= latest.VersionCreatedUtc);

            // Start another ordinary optical event and verify it reaches satellite admission.
            var nextEpoch = clock.GetUtcNow().AddSeconds(5);
            var nextConfig = CreateConfiguration(CreateOneFrameScenario(nextEpoch));
            clock.Advance(TimeSpan.FromSeconds(27));
            await StageVirtualFramesAsync(active, nextConfig, nextEpoch, 5).ConfigureAwait(false);
            await ProcessCausalFramesAsync(worker, 5).ConfigureAwait(false);
            var next = Assert.ContainsSingle(await store.ReadRecentCaptureOutcomesAsync(1, token).ConfigureAwait(false));
            Assert.IsTrue(next.CausalSucceeded);
            Assert.AreEqual(1, next.CandidateCount);
            var nextFrame = (await store.LoadWindowAsync(config.AgentId!, next.CaptureSequence, [0], token).ConfigureAwait(false))[0];
            var nextSlot = Assert.ContainsSingle(await store.ReadAllocationsAsync(nextFrame.Runtime.RawCaptureRowId, token).ConfigureAwait(false));
            var satelliteJournal = active.GetRequiredService<CausalSatelliteJournal>();
            Assert.AreEqual(CausalSatelliteWorkState.Pending, await satelliteJournal.ReadWorkStateAsync(
                next.CaptureId, nextSlot.CausalExtraction!.ExtractionIdentitySha256, token).ConfigureAwait(false));
            Assert.AreEqual(0L, (await store.ReadTotalsAsync(token).ConfigureAwait(false)).Quarantined);
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM capture_lane_work WHERE lane_name = 'transient' AND failure_reason = 'optional-pressure';").ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow((int)TransientRuntimeFaultPoint.AfterCausalExtractionCommit)]
    [DataRow((int)TransientRuntimeFaultPoint.AfterCandidateJournalCommit)]
    [DataRow((int)TransientRuntimeFaultPoint.BeforeFrameHistoryCommit)]
    public async Task CausalDetector_InterruptedHandoffRecoversOriginalMeasurementAndDeadline(int faultPoint)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddSeconds(22));
        var config = CreateConfiguration(CreateOneFrameScenario(epoch));
        var token = CancellationToken.None;
        try
        {
            CausalSatelliteCaptureV1[] raw;
            using (var setup = CreateProvider(root, timeProvider: clock, causalSatellites: true))
            {
                setup.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                await StageVirtualFramesAsync(setup, config, epoch, 5).ConfigureAwait(false);
                await ProcessCausalFramesAsync(setup.GetRequiredService<TransientWorkerService>(), 4).ConfigureAwait(false);
                raw = await ReadCausalRawEvidenceAsync(setup.GetRequiredService<SqliteTransientRuntimeStore>(),
                    config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false);
            }
            TransientRuntimeCandidate slot;
            var injector = new ThrowingRuntimeFaultInjector((TransientRuntimeFaultPoint)faultPoint);
            using (var first = CreateProvider(root, timeProvider: clock, causalSatellites: true, faultInjector: injector))
            {
                first.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
                var worker = first.GetRequiredService<TransientWorkerService>();
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await worker.ProcessFrameAsync(token).ConfigureAwait(false))
                    .ConfigureAwait(false);
                Assert.IsTrue(injector.WasInjected);
                var store = first.GetRequiredService<SqliteTransientRuntimeStore>();
                var target = (await store.LoadWindowAsync(config.AgentId!, 5, [0], token).ConfigureAwait(false))[0];
                slot = Assert.ContainsSingle(await store.ReadAllocationsAsync(target.Runtime.RawCaptureRowId, token).ConfigureAwait(false));
                Assert.IsNotNull(slot.CausalExtraction);
                var work = await first.GetRequiredService<CausalSatelliteJournal>().ReadWorkStateAsync(raw[4].CaptureId,
                    slot.CausalExtraction.ExtractionIdentitySha256, token).ConfigureAwait(false);
                Assert.AreEqual(faultPoint == (int)TransientRuntimeFaultPoint.BeforeFrameHistoryCommit ? CausalSatelliteWorkState.Pending : null, work);
            }
            clock.Advance(CausalSatelliteCoordinator.WorkLifetime + TimeSpan.FromMinutes(1));
            using var recovered = CreateProvider(root, timeProvider: clock, causalSatellites: true, exposureIntegratedStarMask: true);
            recovered.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            var resumed = recovered.GetRequiredService<TransientWorkerService>();
            Assert.IsFalse(await resumed.ProcessCandidateAsync(token).ConfigureAwait(false));
            await ProcessCausalFramesAsync(resumed, 1).ConfigureAwait(false);
            Assert.IsFalse(await resumed.ProcessFrameAsync(token).ConfigureAwait(false));
            var journal = recovered.GetRequiredService<CausalSatelliteJournal>();
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            Assert.AreEqual(slot.AllocatedUtc + CausalSatelliteCoordinator.WorkLifetime, job.ExpiresUtc);
            Assert.AreEqual(slot.CausalExtraction.ExtractionIdentitySha256, job.Input.Extraction.ExtractionIdentitySha256);
            Assert.AreEqual(slot.ObservationId, Assert.ContainsSingle(job.Input.ObservationIds));
            Assert.AreEqual(raw[4], job.Input.Capture);
            var coordinator = recovered.GetRequiredService<CausalSatelliteCoordinator>();
            Assert.IsTrue(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            Assert.IsFalse(await coordinator.ProcessNextAsync(token).ConfigureAwait(false));
            var id = Assert.ContainsSingle(await journal.ReadAssessmentIdsAsync(raw[4].CaptureId, null, token).ConfigureAwait(false));
            var assessment = await journal.ReadAssessmentAsync(id, token).ConfigureAwait(false);
            Assert.IsNotNull(assessment);
            Assert.AreEqual(CausalSatelliteReason.Deadline, assessment.Reason);
            var unknown = Assert.ContainsSingle(assessment.Candidates);
            Assert.AreEqual(CausalSatelliteDisposition.Unknown, unknown.Disposition);
            Assert.AreEqual(slot.CandidateId, unknown.CandidateId);
            Assert.AreEqual(slot.EventId, unknown.EventId);
            var entry = await recovered.GetRequiredService<ITransientCandidateJournal>().ReadAsync(slot.CandidateId, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(TransientContractJson.Serialize(job.Input.Extraction.Candidates[0])),
                entry?.CandidatePayloadSha256);
            CollectionAssert.AreEqual(raw, await ReadCausalRawEvidenceAsync(recovered.GetRequiredService<SqliteTransientRuntimeStore>(),
                config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow("queue-full")]
    [DataRow("admission-restored")]
    [DataRow("admission-expired")]
    public async Task CausalDetector_AdmissionPressurePreservesRawAndMeasuredCandidate(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddMinutes(1));
        var config = CreateConfiguration(CreateOneFrameScenario(epoch));
        var token = CancellationToken.None;
        try
        {
            using var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(provider, config, epoch, 5).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var raw = await ReadCausalRawEvidenceAsync(store, config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false);
            var journal = provider.GetRequiredService<CausalSatelliteJournal>();
            var path = Path.Combine(root, "journal", "causal-satellite-v1.db");
            if (scenario == "queue-full")
            {
                var seed = CreateCausalSatelliteTestInput();
                for (var i = 0; i < CausalSatelliteJournal.QueueCapacity; i++)
                    Assert.AreEqual((CausalSatelliteWorkState.Pending, true), await journal.AdmitAsync(
                        seed with { Capture = seed.Capture with { CaptureId = Guid.NewGuid() } }, clock.GetUtcNow(),
                        clock.GetUtcNow() + CausalSatelliteCoordinator.WorkLifetime, token).ConfigureAwait(false));
            }
            else Directory.CreateDirectory(path);
            await ProcessCausalFramesAsync(worker, 5).ConfigureAwait(false);
            var target = (await store.LoadWindowAsync(config.AgentId!, 5, [0], token).ConfigureAwait(false))[0];
            var slot = Assert.ContainsSingle(await store.ReadAllocationsAsync(target.Runtime.RawCaptureRowId, token).ConfigureAwait(false));
            Assert.IsNotNull(slot.CausalExtraction);
            if (scenario != "queue-full")
            {
                var pending = (await store.ReadRecentCaptureOutcomesAsync(1, token).ConfigureAwait(false)).Single();
                Assert.AreEqual("retry_wait", pending.FrameState);
                Assert.AreEqual(SqliteTransientRuntimeStore.SatelliteAdmissionPending, pending.Reason);
                Assert.IsFalse(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
                if (scenario == "admission-restored")
                {
                    Directory.Move(path, path + ".offline");
                    clock.Advance(TimeSpan.FromSeconds(1));
                }
                else clock.Advance(CausalSatelliteCoordinator.WorkLifetime);
                await ProcessCausalFramesAsync(worker, 1).ConfigureAwait(false);
                if (scenario == "admission-expired") Directory.Move(path, path + ".offline");
            }
            var outcome = (await store.ReadRecentCaptureOutcomesAsync(1, token).ConfigureAwait(false)).Single();
            Assert.IsTrue(outcome.CausalSucceeded);
            Assert.AreEqual(scenario == "admission-expired" ? "causal-satellite-admission-unavailable" : "causal-candidate-persisted", outcome.Reason);
            Assert.AreEqual(1, outcome.CandidateCount);
            Assert.AreEqual(0, outcome.QuarantinedCandidates);
            CausalSatelliteWorkState? expected = scenario switch
            {
                "queue-full" => CausalSatelliteWorkState.Dropped,
                "admission-restored" => CausalSatelliteWorkState.Pending,
                _ => null
            };
            using var reopened = new CausalSatelliteJournal(root);
            Assert.AreEqual(expected, await reopened.ReadWorkStateAsync(raw[4].CaptureId, slot.CausalExtraction.ExtractionIdentitySha256, token)
                .ConfigureAwait(false));
            Assert.IsEmpty(await reopened.ReadAssessmentIdsAsync(raw[4].CaptureId, null, token).ConfigureAwait(false));
            var history = await provider.GetRequiredService<ICausalSatelliteReviewService>().HistoryAsync(slot.CandidateId, null, null, token)
                .ConfigureAwait(false);
            Assert.AreEqual(expected?.ToString() ?? "Unavailable", history.State);
            var candidate = Assert.ContainsSingle(slot.CausalExtraction.Candidates);
            var entry = await provider.GetRequiredService<ITransientCandidateJournal>().ReadAsync(slot.CandidateId, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(TransientContractJson.Serialize(candidate)), entry?.CandidatePayloadSha256);
            Assert.AreEqual(TransientCandidateState.Provisional, entry!.Candidate?.State);
            CollectionAssert.AreEqual(raw, await ReadCausalRawEvidenceAsync(store, config.AgentId!, [1, 2, 3, 4, 5]).ConfigureAwait(false));
            if (scenario == "admission-expired")
            {
                var detectorInput = TransientDetectorRuntime.RestoreInput(target.Manifest.Descriptor, target.Source, slot.CausalExtraction);
                Assert.IsNotNull(detectorInput);
                var assessmentId = await provider.GetRequiredService<CausalSatelliteCoordinator>().AppendAsync(
                    new(raw[4], slot.CausalExtraction, detectorInput, [slot.ObservationId]), null, null, null, token).ConfigureAwait(false);
                history = await provider.GetRequiredService<ICausalSatelliteReviewService>().HistoryAsync(slot.CandidateId, null, null, token)
                    .ConfigureAwait(false);
                Assert.AreEqual("Available", history.State);
                Assert.IsNull(history.Reason);
                Assert.AreEqual(assessmentId, Assert.ContainsSingle(history.Items).AssessmentSha256);
            }
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public async Task CausalDetector_LateSatelliteAdmissionRetiresBehindNewerHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddMinutes(1));
        var config = CreateConfiguration(CreateOneFrameScenario(epoch));
        var token = CancellationToken.None;
        try
        {
            var satellitePath = Path.Combine(root, "journal", "causal-satellite-v1.db");
            Directory.CreateDirectory(satellitePath);
            using var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(provider, config, epoch, 7).ConfigureAwait(false);
            var worker = provider.GetRequiredService<TransientWorkerService>();
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            await ProcessCausalFramesAsync(worker, 5).ConfigureAwait(false);
            var capture = Assert.ContainsSingle(await ReadCausalRawEvidenceAsync(store, config.AgentId!, [5]).ConfigureAwait(false));
            var before = (await store.ReadRecentCaptureOutcomesAsync(3, token).ConfigureAwait(false)).Single(o => o.CaptureSequence == 5);
            Assert.AreEqual("retry_wait", before.FrameState);
            Assert.AreEqual(SqliteTransientRuntimeStore.SatelliteAdmissionPending, before.Reason);

            // The retry isn't due yet, so N+1 and N+2 can finish first.
            await ProcessCausalFramesAsync(worker, 2).ConfigureAwait(false);
            var waiting = await store.ReadRecentCaptureOutcomesAsync(3, token).ConfigureAwait(false);
            string[] expectedStates = ["history", "history", "retry_wait"];
            CollectionAssert.AreEqual(expectedStates, waiting.Select(static outcome => outcome.FrameState).ToArray());
            Assert.IsFalse(await worker.ProcessFrameAsync(token).ConfigureAwait(false));

            Directory.Move(satellitePath, satellitePath + ".offline");
            clock.Advance(TimeSpan.FromSeconds(1));
            await ProcessCausalFramesAsync(worker, 1).ConfigureAwait(false);
            var retired = await store.ReadCaptureRunAsync(capture.CaptureId, token).ConfigureAwait(false);
            Assert.IsNotNull(retired);
            Assert.AreEqual("completed", retired.FrameState);
            Assert.AreEqual("completed", retired.WorkState);
            Assert.IsTrue(retired.CausalSucceeded);
            Assert.AreEqual(0, retired.CompletedCandidates);
            using var connection = await OpenAsync(root).ConfigureAwait(false);
            const string targetHold = "SELECT retention_hold FROM raw_captures WHERE capture_sequence = 5;";
            Assert.AreEqual(1L, await ScalarAsync(connection, targetHold).ConfigureAwait(false), "Pending candidate evidence is still pinned.");
            Assert.IsTrue(await worker.ProcessCandidateAsync(token).ConfigureAwait(false));
            Assert.IsFalse(await worker.ProcessFrameAsync(token).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection, targetHold).ConfigureAwait(false));
            using var pressure = connection.CreateCommand();
            TransientLanePressure.WithHistory.Configure(pressure, required: false);
            Assert.AreEqual(0L, await pressure.ExecuteScalarAsync(token).ConfigureAwait(false));
            Assert.AreEqual(0L, await ScalarAsync(connection,
                "SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = 'transient';").ConfigureAwait(false));
            Assert.AreEqual(0L, (await store.ReadTotalsAsync(token).ConfigureAwait(false)).Quarantined);
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CausalDetector_WithheldPixelScanRetainsEveryRawExposure(bool candidateLimit)
    {
        var root = Path.Combine(Path.GetTempPath(), "hvo530", Guid.NewGuid().ToString("N"));
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var clock = new ExposureTestTimeProvider(epoch.AddMinutes(1));
        var config = CreateConfiguration(width: 192, height: 192);
        var token = CancellationToken.None;
        try
        {
            using var provider = CreateProvider(root, timeProvider: clock, causalSatellites: true,
                maximumAdjacentStartIntervalSeconds: candidateLimit ? 6 : 4);
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(config);
            await StageVirtualFramesAsync(provider, config, epoch, 7, crowdedFrameCandidates: 49).ConfigureAwait(false);
            var store = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            int[] sequences = [1, 2, 3, 4, 5, 6, 7];
            var raw = await ReadCausalRawEvidenceAsync(store, config.AgentId!, sequences).ConfigureAwait(false);
            await ProcessCausalFramesAsync(provider.GetRequiredService<TransientWorkerService>(), sequences.Length).ConfigureAwait(false);
            var outcomes = await store.ReadRecentCaptureOutcomesAsync(sequences.Length, token).ConfigureAwait(false);
            var withheld = outcomes.Single(o => o.CaptureId == raw[4].CaptureId);
            Assert.IsFalse(withheld.CausalSucceeded);
            Assert.AreEqual(candidateLimit ? TransientCandidateExtractionReasonCodes.CandidateLimit : TransientTemporalBackgroundReasonCodes.TemporalGap,
                withheld.Reason);
            Assert.IsTrue(outcomes.All(o => o.CandidateCount == 0 && o.QuarantinedCandidates == 0));
            Assert.AreEqual("completed", withheld.FrameState);
            if (!candidateLimit)
            {
                var stages = await store.ReadCaptureStageEventsAsync(withheld.CaptureId, token).ConfigureAwait(false);
                Assert.AreEqual("N-2,N-1,N", stages.Single(s => s.StageKey == "causal-context").State);
            }
            var journal = provider.GetRequiredService<CausalSatelliteJournal>();
            Assert.IsNull(await journal.ReadNextAsync(clock.GetUtcNow(), token).ConfigureAwait(false));
            Assert.IsEmpty(await journal.ReadAssessmentIdsAsync(withheld.CaptureId, null, token).ConfigureAwait(false));
            CollectionAssert.AreEqual(raw, await ReadCausalRawEvidenceAsync(store, config.AgentId!, sequences).ConfigureAwait(false));
        }
        finally { Cleanup(root); }
    }

    [TestMethod]
    public void CausalDetector_OverfullAdjacentCandidateSetWithholdsEveryEventLink()
    {
        var epoch = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);
        var limit = TransientCandidateExtractionProfiles.MaximumCrowdedCandidates;
        var previous = Enumerable.Range(0, limit + 1)
            .Select(index => CreateAssociationCandidate(Guid.NewGuid(), epoch, index * 100)).ToArray();
        var probe = CreateAssociationCandidate(Guid.NewGuid(), epoch.AddSeconds(1), 0);
        var options = new TransientCandidateAssociationOptions();
        var atLimit = Assert.ContainsSingle(TransientWorkerService.ResolveAssociations(previous[..limit], [probe], options));
        Assert.AreEqual(previous[0].EventId, atLimit.ExistingEventId);
        Assert.IsFalse(atLimit.Ambiguous);
        var overflow = Assert.ContainsSingle(TransientWorkerService.ResolveAssociations(previous, [probe], options));
        Assert.IsNull(overflow.ExistingEventId);
        Assert.IsTrue(overflow.Ambiguous);
        var overflowProbes = TransientWorkerService.ResolveAssociations([probe], previous, options);
        Assert.HasCount(previous.Length, overflowProbes);
        Assert.IsTrue(overflowProbes.All(decision => decision.Ambiguous && decision.ExistingEventId is null));
    }

    private static async Task ProcessCausalFramesAsync(TransientWorkerService worker, int count)
    {
        for (var i = 0; i < count; i++)
            Assert.IsTrue(await worker.ProcessFrameAsync(CancellationToken.None).ConfigureAwait(false));
    }

    private static async Task<CausalSatelliteCaptureV1[]> ReadCausalRawEvidenceAsync(SqliteTransientRuntimeStore store,
        string agentId, int[] sequences)
    {
        await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var frames = await store.LoadWindowAsync(agentId, sequences[0], sequences.Select(s => s - sequences[0]).ToArray(),
            CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(sequences.Length, frames);
        return sequences.Select(sequence =>
        {
            var frame = frames[sequence - sequences[0]];
            var capture = CausalSatelliteCaptureV1.FromDescriptor(frame.Manifest.Descriptor);
            Assert.AreEqual((long)sequence, frame.Manifest.Descriptor.Capture.CaptureSequence);
            Assert.AreEqual(capture.RawSha256, ProcessingIdentity.ComputePayloadSha256(frame.Artifact.Payload));
            return capture;
        }).ToArray();
    }

    private static HostApplicationBuilder CreateCausalSatelliteHostBuilder(CausalSatelliteJournal journal, TimeProvider clock,
        ICausalSatelliteInputReader reader)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(journal);
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton(CausalSatelliteEdgeOptions());
        builder.Services.AddSingleton(reader);
        builder.Services.AddHostedService<CausalSatelliteCoordinator>();
        return builder;
    }

    private static IOptions<CameraAgentHostOptions> CausalSatelliteEdgeOptions() => Options.Create(new CameraAgentHostOptions
    {
        TransientDetection = new() { CausalSatelliteAssociationEnabled = true, Mode = TransientOperatingMode.Edge }
    });

    private static CausalSatelliteExtractionV1 CreateCausalSatelliteTestInput(CaptureSatelliteFixture? fixture = null)
    {
        fixture ??= new CaptureSatelliteFixture();
        var (raw, clean) = CaptureSatelliteIntegrationTests.CreateCausalSatelliteTrail(fixture);
        var descriptor = fixture.Descriptor with
        {
            Artifact = fixture.Descriptor.Artifact with { ChecksumSha256 = ProcessingIdentity.ComputePayloadSha256(raw) }
        };
        return CaptureSatelliteIntegrationTests.ExtractTrail(descriptor, fixture.Raw, raw, clean);
    }

    private static async Task<CausalSatelliteExtractionV1> AdmitCausalSatelliteTestInputAsync(
        CausalSatelliteJournal journal, TimeProvider clock, CancellationToken cancellationToken)
    {
        var input = CreateCausalSatelliteTestInput();
        var now = clock.GetUtcNow();
        Assert.AreEqual((CausalSatelliteWorkState.Pending, true),
            await journal.AdmitAsync(input, now, now + CausalSatelliteCoordinator.WorkLifetime, cancellationToken).ConfigureAwait(false));
        return input;
    }

    private sealed class CausalSatellitePollClock(DateTimeOffset utc) : TimeProvider
    {
        private readonly ExposureTestTimeProvider clock = new(utc);
        private readonly Channel<TimeSpan> delays = Channel.CreateUnbounded<TimeSpan>();

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        internal ChannelReader<TimeSpan> Delays => delays.Reader;
        internal int ActiveTimers => clock.ActiveTimers;
        internal void Advance(TimeSpan elapsed) => clock.Advance(elapsed);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = clock.CreateTimer(callback, state, dueTime, period);
            delays.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    private sealed class CausalSatelliteLogRecorder : ILogger<CausalSatelliteCoordinator>
    {
        internal TaskCompletionSource SqliteFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Quarantined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<(LogLevel Level, int Id)> JournalEvents { get; } = new();
        internal ConcurrentQueue<LogLevel> ForeignCancellationRetries { get; } = new();
        internal Action? HoldQuarantined { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Debug and <= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is 5751 or 5754 or 5755) JournalEvents.Enqueue((logLevel, eventId.Id));
            if (eventId.Id == 5756) ForeignCancellationRetries.Enqueue(logLevel);
            if (eventId.Id == 5751 && exception is SqliteException) SqliteFailure.TrySetResult();
            if (eventId.Id == 5753)
            {
                Quarantined.TrySetResult();
                HoldQuarantined?.Invoke();
            }
        }
    }

    private sealed class CachingWaitingInputReader(CausalSatelliteRetainedEvidence evidence) : ICausalSatelliteInputReader
    {
        internal int EvidenceReads { get; private set; }

        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            ArgumentNullException.ThrowIfNull(cache);
            if (cache.Evidence is null)
            {
                cache.Evidence = evidence;
                EvidenceReads++;
            }
            return ValueTask.FromResult(new CausalSatelliteInputs(null, null, null, CausalSatelliteReason.MissingSnapshot));
        }
    }

    private sealed class CallbackInputReader(Func<CausalSatelliteInputs> read) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null) => ValueTask.FromResult(read());
    }

    private sealed class FaultingInputReader(Guid invalidObject, Guid conflict, Guid fallback, Guid outage, Action onOutage) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            if (capture.CaptureId == outage)
            {
                onOutage();
                throw new SiloStoreUnavailableException("fixture", "read retained prediction", false);
            }
            return capture.CaptureId switch
            {
                var id when id == invalidObject || id == fallback => throw new SiloInvalidObjectException("fixture", "malformed retained product"),
                var id when id == conflict => throw new SiloConflictException("silo.fixture-conflict", "Conflicting retained inputs."),
                _ => ValueTask.FromResult(new CausalSatelliteInputs(null, null, null))
            };
        }
    }

    private sealed class PresetInputReader(CausalSatelliteInputs? result) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
            => result is null ? throw new InvalidDataException("Injected invalid retained prediction.") : ValueTask.FromResult(result);
    }

    private sealed class LinkedTokenWaitingReader : ICausalSatelliteInputReader
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EnteredAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!Entered.TrySetResult()) EnteredAgain.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
            return new(null, null, null);
        }
    }
}
