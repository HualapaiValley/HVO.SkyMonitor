using System.Diagnostics.Metrics;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.Processing;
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
            long revisions = 0;
            using var meter = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "HVO.CameraAgent.CausalSatellite" && instrument.Name == "causal_satellite.revisions")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meter.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref revisions, value));
            meter.Start();
            var reassessment = await coordinator.AppendAsync(job.Input, newPrediction, null, null, token).ConfigureAwait(false);
            Assert.AreNotEqual(id, reassessment);
            Assert.AreEqual(reassessment, await coordinator.AppendAsync(job.Input, newPrediction, null, null, token).ConfigureAwait(false));
            Assert.AreEqual(1L, Interlocked.Read(ref revisions));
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
            var waiting = new WaitingReader();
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

            var logger = new CausalSatelliteWarningRecorder();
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
            var logger = new CausalSatelliteWarningRecorder();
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
        builder.Services.AddSingleton(Options.Create(new CameraAgentHostOptions
        {
            TransientDetection = new() { CausalSatelliteAssociationEnabled = true, Mode = TransientOperatingMode.Edge }
        }));
        builder.Services.AddSingleton(reader);
        builder.Services.AddHostedService<CausalSatelliteCoordinator>();
        return builder;
    }

    private sealed class CausalSatelliteWarningRecorder : ILogger<CausalSatelliteCoordinator>
    {
        internal TaskCompletionSource SqliteFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Quarantined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            if (eventId.Id == 5751 && exception is SqliteException) SqliteFailure.TrySetResult();
            if (eventId.Id == 5753) Quarantined.TrySetResult();
        }
    }

    private sealed class CallbackInputReader(Func<CausalSatelliteInputs> read) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null) => ValueTask.FromResult(read());
    }

    private sealed class FaultingInputReader(Guid invalidObject, Guid conflict, Guid fallback, Guid outage, Action onOutage) : ICausalSatelliteInputReader
    {
        public ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null)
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
            CausalSatellitePredictionPinV1? waitingPin = null)
            => result is null ? throw new InvalidDataException("Injected invalid retained prediction.") : ValueTask.FromResult(result);
    }

    private sealed class WaitingReader : ICausalSatelliteInputReader
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EnteredAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
            CausalSatellitePredictionPinV1? waitingPin = null)
        {
            if (!Entered.TrySetResult()) EnteredAgain.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new(null, null, null);
        }
    }
}
