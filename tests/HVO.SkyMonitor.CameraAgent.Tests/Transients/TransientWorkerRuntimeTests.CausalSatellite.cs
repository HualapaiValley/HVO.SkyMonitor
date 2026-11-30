using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Channels;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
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
