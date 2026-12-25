extern alias InstallerRuntime;

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Tests.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Deployment;
using Microsoft.Data.Sqlite;
using Installer = InstallerRuntime::HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.CameraAgent.Tests.RawIngress;

public sealed partial class RawCaptureIngressTests
{
    [TestMethod]
    public async Task SchemaOneUpgradeHoldsCaptureAdmissionUntilIndexTransactionsFinish()
    {
        var root = CreateRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var resumeIndex = new ManualResetEventSlim();
        try
        {
            var configuration = CreateConfiguration();
            using (var baseline = CreateIngress(root, new RawIngressState(TimeProvider.System)))
                Assert.IsNotNull(await baseline.AcceptAsync(configuration, CreateSubmission(Timestamp(1), [1, 2, 3, 4]), token)
                    .ConfigureAwait(false));

            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root, RawIngressReserveBytes = 0 });
            Assert.AreEqual(5, options.Value.RawIngressSqliteBusyTimeoutSeconds);
            using (var processing = new SqliteCaptureProcessingStore(options))
                await processing.InitializeAsync(token).ConfigureAwait(false);
            using (var connection = await OpenJournalAsync(root).ConfigureAwait(false))
                await RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(connection, token).ConfigureAwait(false);

            var database = Path.Combine(root, "journal", "raw-ingress.db");
            var beforePreflight = ReadDatabaseFiles(database);
            await new SqliteRawCaptureJournal(database, 1).ValidateSchemaForStartupAsync(token).ConfigureAwait(false);
            AssertDatabaseFilesUnchanged(beforePreflight, ReadDatabaseFiles(database));

            var injector = new PausedReadIndexCreation(resumeIndex, token);
            var state = new RawIngressState(TimeProvider.System);
            using var upgraded = new SqliteCaptureProcessingStore(options, faultInjector: injector);
            using var ingress = new RawCaptureIngress(options, new FixedCapacityProvider(long.MaxValue), state,
                TimeProvider.System, new RawIngressTelemetry(state), NullLogger<RawCaptureIngress>.Instance,
                new NullRawIngressFaultInjector(), processingStore: upgraded);
            var initialize = Task.Run(() => ingress.InitializeAsync(token).AsTask(), token);
            try
            {
                await injector.Entered.Task.WaitAsync(token).ConfigureAwait(false);
                var second = ingress.AcceptAsync(configuration, CreateSubmission(Timestamp(2), [2, 3, 4, 5]), token).AsTask();
                var third = ingress.AcceptAsync(configuration, CreateSubmission(Timestamp(3), [3, 4, 5, 6]), token).AsTask();
                // An underlying SQLite writer would exhaust its default busy timeout while the first DDL holds the lock.
                await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
                Assert.IsFalse(second.IsCompleted);
                Assert.IsFalse(third.IsCompleted);

                resumeIndex.Set();
                await initialize.ConfigureAwait(false);
                var receipts = await Task.WhenAll(second, third).ConfigureAwait(false);
                CollectionAssert.AreEquivalent(new long[] { 2, 3 }, receipts.Select(receipt => receipt!.Manifest.Descriptor.Capture.CaptureSequence).ToArray());
                Assert.AreEqual(RawIngressAvailability.Accepting, state.Snapshot.Availability);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual(3L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM raw_captures WHERE state = 'committed';")
                    .ConfigureAwait(false));
                Assert.AreEqual(7, injector.Transactions);
                Assert.AreEqual("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check;").ConfigureAwait(false));
            }
            finally
            {
                resumeIndex.Set();
                await initialize.ConfigureAwait(false);
            }
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow("page")]
    [DataRow("artifact")]
    [DataRow("presentation")]
    [DataRow("astrometry")]
    [DataRow("materializer")]
    [DataRow("completion")]
    [DataRow("centered-revision")]
    [DataRow("centered-base")]
    [DataRow("centered-archive")]
    [DataRow("centered-archive-batch")]
    public async Task EarlyGalleryAndArtifactReadsJoinRawStartupBeforeBuildingIndexes(string firstReader)
    {
        var root = CreateRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var resumeIndex = new ManualResetEventSlim();
        try
        {
            RawCaptureReceipt receipt;
            using (var baseline = CreateIngress(root, new RawIngressState(TimeProvider.System)))
                receipt = (await baseline.AcceptAsync(CreateConfiguration(), CreateSubmission(Timestamp(1), [1, 2, 3, 4]), token)
                    .ConfigureAwait(false))!;
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root, RawIngressReserveBytes = 0 });
            using (var baseline = new SqliteCaptureProcessingStore(options))
                await baseline.InitializeAsync(token).ConfigureAwait(false);
            using (var connection = await OpenJournalAsync(root).ConfigureAwait(false))
                await RawIngressBaselineSchema.ReverseReadPerformanceIndexesAsync(connection, token).ConfigureAwait(false);

            var injector = new PausedReadIndexCreation(resumeIndex, token) { RequireStartupOwner = true };
            var state = new RawIngressState(TimeProvider.System);
            using var processing = new SqliteCaptureProcessingStore(options, faultInjector: injector);
            var rawLifecycle = RawIngressLifecycleLock.ForRoot(root);
            using var ingress = new RawCaptureIngress(options, new FixedCapacityProvider(long.MaxValue), state,
                TimeProvider.System, new RawIngressTelemetry(state), NullLogger<RawCaptureIngress>.Instance,
                new NullRawIngressFaultInjector(), processingStore: processing);
            var gallery = new SqliteCameraAgentGallery(options, processing, rawIngress: ingress);
            using var artifacts = new CameraAgentArtifactService(options, processing, new CameraAgentPreviewEncoder(), rawIngress: ingress);
            var missingArtifact = Guid.NewGuid();
            var captureId = receipt.Manifest.Descriptor.Capture.CaptureId;

            using var astrometry = new CameraAgentRetainedAstrometryService(processing, artifacts,
                artifacts.BeginRetainedHistoryRead, rawIngress: ingress);
            var presentations = new CameraAgentLayeredPresentationService(processing, artifacts, rawIngress: ingress);
            using var telemetry = new CaptureProcessingTelemetry();
            var persistence = new CaptureProcessingPersistence(options, processing, telemetry,
                NullLogger<CaptureProcessingPersistence>.Instance, SiloInfrastructureFixture.ProductStorage(root));
            var materializer = new CameraAgentPresentationMaterializer(processing, persistence, presentations, ingress);
            var completion = new CameraAgentProcessingCompletionReader(processing, ingress);
            var centered = new SqliteCenteredViews(processing, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance, ingress);
            var baseId = new string('A', 64);
            var revisionId = new string('B', 64);

            Task first;
            Task<CameraAgentArtifactContentResult> artifact;
            Task<CameraAgentGalleryPage> page;
            await rawLifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                first = ReadFirstAsync();
                Assert.IsFalse(first.IsCompleted, $"{firstReader} must queue at the raw startup barrier.");
                Assert.AreEqual(0, injector.Transactions);
                page = gallery.GetPageAsync(new(), token).AsTask();
                artifact = artifacts.OpenContentAsync(missingArtifact, token).AsTask();
                Assert.IsFalse(page.IsCompleted, "Gallery must queue at the raw startup barrier.");
                Assert.IsFalse(artifact.IsCompleted, "Artifact reads must queue at the raw startup barrier.");
                var storage = StorageLifecycleLock.ForRoot(root);
                var ownsStorage = await storage.WaitAsync(0, token).ConfigureAwait(false);
                if (ownsStorage) storage.Release();
                Assert.IsTrue(ownsStorage, "An artifact waiter must not hold a storage lease while waiting for raw startup.");
                injector.AllowStartupIndexCreation = true;
            }
            finally
            {
                // Release the DDL seam on an early assertion failure so in-flight startup can unwind.
                if (!injector.AllowStartupIndexCreation) resumeIndex.Set();
                rawLifecycle.Release();
            }

            try
            {
                await injector.Entered.Task.WaitAsync(token).ConfigureAwait(false);
                Assert.AreEqual(0, rawLifecycle.CurrentCount);
                Assert.IsFalse(page.IsCompleted);
                Assert.IsFalse(artifact.IsCompleted);
                var source = gallery.GetSourceCaptureAsync(captureId, token).AsTask();
                var detail = gallery.GetCaptureAsync(captureId, token).AsTask();
                Assert.IsFalse(source.IsCompleted);
                Assert.IsFalse(detail.IsCompleted);

                using var canceled = new CancellationTokenSource();
                using var disposedReader = new CameraAgentArtifactService(options, processing, new CameraAgentPreviewEncoder(), rawIngress: ingress);
                var canceledRead = disposedReader.GetPreviewAsync(missingArtifact, canceled.Token).AsTask();
                Assert.IsFalse(canceledRead.IsCompleted);
                disposedReader.Dispose();
                await canceled.CancelAsync().ConfigureAwait(false);
                await Assert.ThrowsAsync<OperationCanceledException>(() => canceledRead).ConfigureAwait(false);

                resumeIndex.Set();
                Assert.AreEqual(captureId, (await page.ConfigureAwait(false)).Items.Single().CaptureId);
                Assert.AreEqual(captureId, (await source.ConfigureAwait(false))!.CaptureId);
                Assert.AreEqual(captureId, (await detail.ConfigureAwait(false))!.CaptureId);
                Assert.AreEqual(CameraAgentArtifactReadStatus.NotFound, (await artifact.ConfigureAwait(false)).Status);
                Assert.AreEqual(0L, disposedReader.JournalConnectionOpens);
                Assert.AreEqual(RawIngressAvailability.Accepting, state.Snapshot.Availability);
                Assert.AreEqual(7, injector.Transactions);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check;").ConfigureAwait(false));
            }
            finally
            {
                resumeIndex.Set();
                await Task.WhenAll(first, page, artifact).WaitAsync(token).ConfigureAwait(false);
            }

            async Task ReadFirstAsync()
            {
                switch (firstReader)
                {
                    case "page":
                        Assert.AreEqual(captureId, (await gallery.GetPageAsync(new(), token).ConfigureAwait(false)).Items.Single().CaptureId);
                        break;
                    case "artifact":
                        Assert.AreEqual(CameraAgentArtifactReadStatus.NotFound,
                            (await artifacts.OpenContentAsync(missingArtifact, token).ConfigureAwait(false)).Status);
                        break;
                    case "presentation":
                        Assert.AreEqual(CameraAgentLayeredPresentationStatus.NotRetained,
                            (await presentations.GetAsync(captureId, token).ConfigureAwait(false)).Status);
                        break;
                    case "astrometry":
                        Assert.AreEqual("NotRetained", (await astrometry.GetAsync(captureId, token).ConfigureAwait(false)).Availability);
                        break;
                    case "materializer":
                        var save = await materializer.SaveAsync(captureId, [], "operator-test", token).ConfigureAwait(false);
                        Assert.AreEqual("Structured layers were not retained for this capture.", save.Reason);
                        break;
                    case "completion":
                        Assert.IsEmpty((await completion.ReadAsync(captureId, 1, token).ConfigureAwait(false)).NewestFinishedCaptureIds);
                        break;
                    case "centered-revision":
                        Assert.IsNull(await centered.ReadRevisionAsync(baseId, revisionId, token).ConfigureAwait(false));
                        break;
                    case "centered-base":
                        Assert.IsNull(await centered.ReadBaseAsync(baseId, token).ConfigureAwait(false));
                        break;
                    case "centered-archive":
                        Assert.IsEmpty(await centered.ReadArchiveAsync(captureId, token).ConfigureAwait(false));
                        break;
                    case "centered-archive-batch":
                        Assert.IsEmpty(await centered.ReadArchiveBatchAsync([captureId], token).ConfigureAwait(false));
                        break;
                    default:
                        Assert.Fail($"Unknown startup reader {firstReader}.");
                        break;
                }
            }
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GalleryAndArtifactReadsStayAvailableAfterRawStartup(bool diskFull)
    {
        var root = CreateRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        try
        {
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root, RawIngressReserveBytes = 0 });
            var capacity = new MutableCapacityProvider(long.MaxValue);
            var state = new RawIngressState(TimeProvider.System);
            using var processing = new SqliteCaptureProcessingStore(options);
            using var ingress = new RawCaptureIngress(options, capacity, state,
                TimeProvider.System, new RawIngressTelemetry(state), NullLogger<RawCaptureIngress>.Instance,
                new NullRawIngressFaultInjector(), processingStore: processing);
            byte[] payload = [1, 2, 3, 4];
            var config = CreateConfiguration();
            var submission = CreateSubmission(Timestamp(1), payload);
            var receipt = await ingress.AcceptAsync(config, submission, token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 5);
            var entry = (await journal.ReadAllAsync(token).ConfigureAwait(false)).Single();
            var silo = SiloInfrastructureFixture.ProductStorage(root);
            await SiloInfrastructureFixture.PublishRawFixtureAsync(silo, entry, receipt.Manifest, payload, token)
                .ConfigureAwait(false);
            using var telemetry = new CaptureProcessingTelemetry();
            var persistence = new CaptureProcessingPersistence(options, processing, telemetry,
                NullLogger<CaptureProcessingPersistence>.Instance, silo);
            await DurableCaptureProcessingTests.PublishLayeredGalleryFixtureAsync(options, receipt, config, submission,
                processing, persistence, telemetry, token).ConfigureAwait(false);
            var centered = new SqliteCenteredViews(processing, TimeProvider.System, NullLogger<SqliteCenteredViews>.Instance, ingress);
            // These are the first requests from these instances. Read startup was completed by capture admission.
            var gallery = new SqliteCameraAgentGallery(options, processing, silo: silo, rawIngress: ingress);
            using var artifacts = new CameraAgentArtifactService(options, processing, new CameraAgentPreviewEncoder(), silo: silo, rawIngress: ingress);
            var presentations = new CameraAgentLayeredPresentationService(processing, artifacts,
                new SqliteCameraAgentTransientOperatorProjection(options, ingress), persistence, options, rawIngress: ingress);
            if (diskFull)
            {
                capacity.AvailableBytes = 0;
                await Assert.ThrowsExactlyAsync<IOException>(() =>
                    ingress.AcceptAsync(config, CreateSubmission(Timestamp(2), payload), token).AsTask()).ConfigureAwait(false);
                await ReadRetainedAsync(token).ConfigureAwait(false);
                Assert.AreEqual("capacity-exhausted", state.Snapshot.Reason);
            }
            else
            {
                ingress.InvalidateEvidence();
                var lifecycle = RawIngressLifecycleLock.ForRoot(root);
                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                    await ReadRetainedAsync(readDeadline.Token).ConfigureAwait(false);
                    Assert.AreEqual("committed-evidence-unavailable", state.Snapshot.Reason);
                }
                finally { lifecycle.Release(); }
            }

            async Task ReadRetainedAsync(CancellationToken readToken)
            {
                Assert.AreEqual(entry.CaptureId, (await gallery.GetPageAsync(new(), readToken).ConfigureAwait(false)).Items.Single().CaptureId);
                Assert.AreEqual(entry.CaptureId, (await gallery.GetCaptureAsync(entry.CaptureId, readToken).ConfigureAwait(false))!.CaptureId);
                var result = await artifacts.OpenContentAsync(entry.ArtifactId, readToken).ConfigureAwait(false);
                Assert.AreEqual(CameraAgentArtifactReadStatus.Found, result.Status);
                var content = result.Content!;
                await using var contentLease = content.ConfigureAwait(false);
                using var bytes = new MemoryStream();
                await content.CopyToAsync(bytes, readToken).ConfigureAwait(false);
                CollectionAssert.AreEqual(payload, bytes.ToArray());

                var presentation = await presentations.GetCurrentAsync(entry.CaptureId, readToken).ConfigureAwait(false);
                Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, presentation.Status, presentation.Reason);
                Assert.AreEqual("NoRecordedCandidate", presentation.Presentation!.TrailEvidence!.State);
                Assert.IsGreaterThan(0, presentation.Presentation.Svg.Length);
                var baseId = new string('A', 64);
                Assert.IsNull(await centered.ReadBaseAsync(baseId, readToken).ConfigureAwait(false));
                Assert.IsNull(await centered.ReadRevisionAsync(baseId, new string('B', 64), readToken).ConfigureAwait(false));
                Assert.IsEmpty(await centered.ReadArchiveAsync(entry.CaptureId, readToken).ConfigureAwait(false));
            }
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ObservingDayReadsRetainedMeasurementAfterRawStartup(bool diskFull)
    {
        var root = CreateRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        try
        {
            var capacity = new GalleryRawCapacity(root);
            var (provider, capture, admitNext) = await CenteredPipelineQualificationTests.CreateMeasuredGalleryFixtureAsync(root, token, capacity)
                .ConfigureAwait(false);
            using var lifetime = provider;
            var ingress = provider.GetRequiredService<RawCaptureIngress>();
            var state = provider.GetRequiredService<RawIngressState>();
            var archive = provider.GetRequiredService<ICameraAgentArchive>();
            var exposure = capture.Manifest.Descriptor.Timing.ExposureStartedUtc;
            var day = archive.ObservingDays.SelectVersion(ObservingDayCalendar.LegacyNoonVersion).Resolve(exposure);

            if (diskFull)
            {
                capacity.Exhausted = true;
                await Assert.ThrowsExactlyAsync<IOException>(() => admitNext(token)).ConfigureAwait(false);
                Assert.AreEqual("capacity-exhausted", state.Snapshot.Reason);
                await ReadAsync(token).ConfigureAwait(false);
                Assert.AreEqual("capacity-exhausted", state.Snapshot.Reason);
            }
            else
            {
                ingress.InvalidateEvidence();
                var lifecycle = RawIngressLifecycleLock.ForRoot(root);
                await lifecycle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                    await ReadAsync(readDeadline.Token).ConfigureAwait(false);
                    Assert.AreEqual("committed-evidence-unavailable", state.Snapshot.Reason);
                }
                finally { lifecycle.Release(); }
            }

            async Task ReadAsync(CancellationToken readToken)
            {
                var facts = await archive.GetObservingDayAsync(day.Date, day.CalendarVersion, readToken).ConfigureAwait(false);
                Assert.IsNotNull(facts);
                var sample = facts.QualitySamples.Single(value => value.Usable.HasValue);
                Assert.AreEqual(exposure.ToUnixTimeMilliseconds(), sample.ExposureUtc.ToUnixTimeMilliseconds());
                Assert.IsTrue(sample.Usable);
            }
        }
        finally { DeleteRoot(root); }
    }

    private sealed class GalleryRawCapacity(string rawRoot) : IStorageCapacityProvider
    {
        internal bool Exhausted { get; set; }

        public StorageCapacity GetCapacity(string storageRoot) => Exhausted && StorageRootIdentity.AreEqual(rawRoot, storageRoot)
            ? new(SiloInfrastructureFixture.InMemoryCapacity.GetCapacity(storageRoot).TotalBytes, 0)
            : SiloInfrastructureFixture.InMemoryCapacity.GetCapacity(storageRoot);
    }

    private sealed class PausedReadIndexCreation(ManualResetEventSlim resumeIndex, CancellationToken token)
        : ICaptureProcessingFaultInjector
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Transactions { get; private set; }
        internal bool RequireStartupOwner { get; init; }
        internal bool AllowStartupIndexCreation { get; set; }

        public void Inject(CaptureProcessingFaultPoint point, string nodeId)
        {
            if (point != CaptureProcessingFaultPoint.BeforeReadIndexCreation) return;
            if (RequireStartupOwner && !AllowStartupIndexCreation)
                throw new InvalidOperationException("An early read attempted to create an index outside raw startup.");
            if (++Transactions != 1) return;
            Entered.SetResult();
            resumeIndex.Wait(token);
        }
    }

    [TestMethod]
    public async Task SchemaInspection_EmptyFileCreatesBaselineOnceAndRestartKeepsItsFingerprint()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            var inspection = new SqliteRawCaptureJournal(path, 1);
            await inspection.ValidateSchemaForStartupAsync(TestContext.CancellationToken).ConfigureAwait(false);
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(path)));

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, []).ConfigureAwait(false);
            await inspection.ValidateSchemaForStartupAsync(TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreEqual(0L, new FileInfo(path).Length);
            var creations = new List<bool>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var journal = new SqliteRawCaptureJournal(path, 1, transactionRecorder: (operation, committed) =>
                {
                    if (operation == "schema-initialization") creations.Add(committed);
                });
                await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual(1L, await ScalarLongAsync(connection, "PRAGMA user_version;").ConfigureAwait(false));
                Assert.AreEqual("wal", await ScalarStringAsync(connection, "PRAGMA journal_mode;").ConfigureAwait(false));
                Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
            }
            Assert.HasCount(1, creations);
            Assert.IsTrue(creations[0]);
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [SupportedOSPlatform("linux")]
    [DataRow(0, null, "closed")]
    [DataRow(0, "application_data", "closed")]
    [DataRow(0, "sqliteXforeign", "closed")]
    [DataRow(1, null, "closed")]
    [DataRow(1, null, "indexed")]
    [DataRow(1, "application_data", "closed")]
    [DataRow(1, "sqliteXforeign", "closed")]
    [DataRow(1, "sqliteXforeign", "private-wal")]
    [DataRow(1, "sqliteXforeign", "live-wal")]
    [DataRow(1, "sqliteXforeign", "checkpointed")]
    [DataRow(1, "sqliteXforeign", "stray-shm")]
    [DataRow(1, "SQLiteXforeign", "closed")]
    [DataRow(1, "SQLiteXforeign", "private-wal")]
    [DataRow(1, "SQLiteXforeign", "live-wal")]
    [DataRow(1, "SQLiteXforeign", "checkpointed")]
    [DataRow(1, "SQLiteXforeign", "stray-shm")]
    public async Task SchemaInspection_PreflightThenJournalStartupOnTheSamePath(int version, string? foreignTable, string shape)
    {
        var root = CreateRoot();
        var path = Path.Combine(root, "journal", "raw-ingress.db");
        var source = shape == "private-wal" ? Path.Combine(root, "journal", "writer.db") : path;
        var token = TestContext.CancellationToken;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (version == 1)
                await new SqliteRawCaptureJournal(source, 1).InitializeAsync(token).ConfigureAwait(false);
            if (shape == "indexed")
            {
                using var processing = new SqliteCaptureProcessingStore(Options.Create(new CameraAgentHostOptions { RawIngressRoot = root }));
                await processing.InitializeAsync(token).ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();
            using var writer = new SqliteConnection($"Data Source={source};Pooling=False");
            await writer.OpenAsync(token).ConfigureAwait(false);
            if (version == 1)
                await ExecuteTestSqlAsync(writer, "INSERT INTO raw_capture_sequences VALUES ('keep-agent', 37);").ConfigureAwait(false);
            if (shape != "closed" && shape != "indexed")
            {
                await ExecuteTestSqlAsync(writer, "PRAGMA wal_autocheckpoint=0; PRAGMA wal_checkpoint(TRUNCATE);")
                    .ConfigureAwait(false);
            }
            if (foreignTable is not null)
                await ExecuteTestSqlAsync(writer, $"BEGIN; CREATE TABLE {foreignTable}(value TEXT); INSERT INTO {foreignTable} VALUES ('keep-foreign'); COMMIT;")
                    .ConfigureAwait(false);
            if (shape == "checkpointed")
                await ExecuteTestSqlAsync(writer, "PRAGMA wal_checkpoint(TRUNCATE);").ConfigureAwait(false);
            if (shape == "private-wal")
            {
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }
            if (shape != "live-wal")
                await writer.CloseAsync().ConfigureAwait(false);
            if (shape == "stray-shm")
                await File.WriteAllTextAsync(path + "-shm", "stray", token).ConfigureAwait(false);

            var hasWal = shape is "private-wal" or "live-wal";
            Assert.AreEqual(hasWal, File.Exists(path + "-wal"));
            Assert.AreEqual(shape is "live-wal" or "stray-shm", File.Exists(path + "-shm"));
            var probePath = Path.Combine(root, "probe.db");
            var before = InspectSchemaCopy(path, probePath);
            WriteSchemaEvidence("before", path, before);
            Assert.AreEqual(version, before.Version);
            Assert.AreEqual(version == 1 ? SqliteRawCaptureJournal.ApplicationId : 0, before.ApplicationId);
            Assert.AreEqual(version == 1 ? "keep-agent:37" : null, before.Sequence);
            Assert.AreEqual(foreignTable is null ? null : $"CREATE TABLE {foreignTable}(value TEXT)", before.ForeignSql);
            Assert.AreEqual(foreignTable is null ? null : "keep-foreign", before.ForeignRow);
            Assert.AreEqual(shape == "indexed" ? 7 : 0, before.ReadIndexes);
            if (hasWal)
                Assert.IsNull(InspectSchemaCopy(path, probePath, includeWal: false).ForeignSql, "The foreign table must be visible only through WAL replay.");

            var instance = Guid.NewGuid();
            var contract = Installer.CameraAgentStateContract.Current;
            var durableFiles = ReadDatabaseFiles(path);
            var shm = File.Exists(path + "-shm");
            var report = Installer.CameraAgentStatePreflight.Evaluate(
                Installer.InstallationPaths.Create(root, instance, "hyg-v44-production"), instance, null, null,
                new(contract, null, 1, null), contract, 1000, 1000,
                HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess,
                new(Path.Combine(root, "identity.db"), path));
            var finding = report.Findings.SingleOrDefault(item => item.Boundary == "raw-ingress");
            TestContext.WriteLine($"preflight: {finding?.Code ?? "compatible"} | {finding?.Observed} | {finding?.Remediation}");
            var afterPreflight = ReadDatabaseFiles(path);
            Assert.HasCount(durableFiles.Count, afterPreflight);
            AssertDatabaseFilesUnchanged(durableFiles, afterPreflight);
            Assert.AreEqual(shm, File.Exists(path + "-shm"));
            if (shape == "stray-shm")
                Assert.AreEqual("stray", await File.ReadAllTextAsync(path + "-shm", token).ConfigureAwait(false));
            WriteSchemaEvidence("after preflight", path, before);

            var inspection = new SqliteRawCaptureJournal(path, 1);
            if (foreignTable is null)
                await inspection.ValidateSchemaForStartupAsync(token).ConfigureAwait(false);
            else if (version == 0)
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => inspection.ValidateSchemaForStartupAsync(token)).ConfigureAwait(false);
            else
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => inspection.ValidateSchemaForStartupAsync(token)).ConfigureAwait(false);
            AssertDatabaseFilesUnchanged(durableFiles, ReadDatabaseFiles(path));
            Assert.AreEqual(before, InspectSchemaCopy(path, probePath));

            var transactions = new List<(string Name, bool Committed)>();
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var journal = new SqliteRawCaptureJournal(path, 1,
                    transactionRecorder: (operation, committed) => transactions.Add((operation, committed)));
                var initialize = () => journal.InitializeAsync(token);
                if (foreignTable is null)
                {
                    await initialize().ConfigureAwait(false);
                    TestContext.WriteLine($"startup {attempt}: initialized");
                }
                else if (version == 0)
                {
                    var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(initialize).ConfigureAwait(false);
                    TestContext.WriteLine($"startup {attempt}: {error.Message}");
                    Assert.AreEqual("Raw ingress SQLite schema 0 is unsupported (application ID 0); fresh install required.", error.Message);
                }
                else
                {
                    var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(initialize).ConfigureAwait(false);
                    TestContext.WriteLine($"startup {attempt}: {error.Message}");
                    Assert.AreEqual("Raw ingress SQLite schema is not the canonical schema 1 definition; fresh install required.", error.Message);
                }

                var after = InspectSchemaCopy(path, probePath);
                WriteSchemaEvidence($"after startup {attempt}", path, after);
                if (version == 1 || foreignTable is not null)
                    Assert.AreEqual(before, after);
                else
                {
                    Assert.AreEqual(1, after.Version);
                    Assert.AreEqual(SqliteRawCaptureJournal.ApplicationId, after.ApplicationId);
                    Assert.IsNull(after.ForeignSql);
                }
                if (foreignTable is not null)
                    AssertDatabaseFilesUnchanged(durableFiles, ReadDatabaseFiles(path));
            }

            SqliteConnection.ClearAllPools();
            if (shape == "live-wal")
            {
                AssertDatabaseFilesUnchanged(durableFiles, ReadDatabaseFiles(path));
                await writer.CloseAsync().ConfigureAwait(false);
            }
            var reopened = InspectSchemaCopy(path, probePath);
            WriteSchemaEvidence("reopened after last close", path, reopened);
            if (version == 1 || foreignTable is not null)
                Assert.AreEqual(before, reopened);
            else
                Assert.AreEqual(1, reopened.Version);

            var creations = transactions.Where(transaction => transaction.Name == "schema-initialization").ToArray();
            Assert.HasCount(version == 0 && foreignTable is null ? 1 : 0, creations);
            if (creations.Length == 1)
                Assert.IsTrue(creations[0].Committed);
            if (foreignTable is null)
                Assert.IsNull(finding);
            else
            {
                Assert.IsEmpty(transactions);
                Assert.IsNotNull(finding);
                Assert.IsTrue(finding.Blocking);
                Assert.AreEqual("raw-ingress-schema", finding.Code);
                Assert.AreEqual(path, finding.Path);
                Assert.AreEqual(version == 1 ? "1" : "0", finding.Observed);
                Assert.AreEqual("1", finding.Expected);
                Assert.AreEqual(version == 1
                    ? "Restore a verified CameraAgent checkpoint or backup to repair the raw journal."
                    : Installer.CameraAgentStateContract.FreshInstallRequired, finding.Remediation);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteRoot(root);
        }
    }

    private sealed record SchemaEvidence(int Version, int ApplicationId, string SchemaSha256,
        int ReadIndexes, string? Sequence, string? ForeignSql, string? ForeignRow);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Fixed fixture queries only.")]
    private static SchemaEvidence InspectSchemaCopy(string path, string probePath, bool includeWal = true)
    {
        File.Copy(path, probePath, overwrite: true);
        if (includeWal && File.Exists(path + "-wal"))
            File.Copy(path + "-wal", probePath + "-wal");
        try
        {
            using var connection = new SqliteConnection($"Data Source={probePath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32((long)command.ExecuteScalar()!);
            command.CommandText = "PRAGMA application_id;";
            var applicationId = Convert.ToInt32((long)command.ExecuteScalar()!);
            command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY type, name;";
            var schema = new List<string?[]>();
            var indexes = 0;
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    var name = rows.GetString(1);
                    schema.Add([rows.GetString(0), name, rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)]);
                    if (ProcessingReadIndexSchema.Indexes.Any(index => index.Name == name))
                        indexes++;
                }
            }
            var schemaHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(schema))));
            string? sequence = null;
            if (version == 1)
            {
                command.CommandText = "SELECT agent_id || ':' || last_sequence FROM raw_capture_sequences;";
                sequence = command.ExecuteScalar() as string;
            }
            var foreign = schema.SingleOrDefault(row => row[1] is "application_data" or "sqliteXforeign" or "SQLiteXforeign");
            string? foreignRow = null;
            if (foreign is not null)
            {
                command.CommandText = foreign[1] == "application_data"
                    ? "SELECT value FROM application_data;"
                    : "SELECT value FROM sqliteXforeign;";
                foreignRow = command.ExecuteScalar() as string;
            }
            return new(version, applicationId, schemaHash, indexes, sequence, foreign?[3], foreignRow);
        }
        finally
        {
            File.Delete(probePath);
        }
    }

    private void WriteSchemaEvidence(string phase, string path, SchemaEvidence evidence)
    {
        var files = new[] { path, path + "-wal", path + "-shm", path + "-journal" }.Select(DescribeFile);
        TestContext.WriteLine($"{phase}: {evidence} | {string.Join(" ", files)}");

        static string DescribeFile(string file)
        {
            var name = Path.GetFileName(file);
            if (!File.Exists(file))
                return $"{name}=absent";
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            if (!OperatingSystem.IsLinux())
                return $"{name}={hash}";
            var identity = Installer.NativeLinux.GetNodeIdentity(file);
            return $"{name}={hash}({identity.Uid}:{identity.Gid}/{Convert.ToString((int)identity.Mode & 0xFFF, 8)})";
        }
    }

    [TestMethod]
    public async Task SchemaInspection_MalformedFilePropagatesSqliteFailure()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "not a database").ConfigureAwait(false);
            var before = ReadDatabaseFiles(path);
            var error = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
                new SqliteRawCaptureJournal(path, 1).InitializeAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual(SQLitePCL.raw.SQLITE_NOTADB, error.SqliteErrorCode);
            StringAssert.Contains(error.Message, "file is not a database", StringComparison.Ordinal);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    public async Task SchemaInspection_RejectsCaseOnlyPartialIndexPredicateDrift()
    {
        var token = TestContext.CancellationToken;
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            var journal = new SqliteRawCaptureJournal(path, 1);
            await journal.InitializeAsync(token).ConfigureAwait(false);
            using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await writer.OpenAsync(token).ConfigureAwait(false);
            using var command = writer.CreateCommand();
            command.CommandText = """
                BEGIN IMMEDIATE;
                DROP INDEX ux_calibration_acquisition_jobs_camera_nonterminal;
                CREATE UNIQUE INDEX ux_calibration_acquisition_jobs_camera_nonterminal
                    ON calibration_acquisition_jobs(camera_key)
                    where state NOT IN ('published', 'failed', 'cancelled');
                COMMIT;
                """;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            await SqliteRawCaptureJournal.ValidateCanonicalSchemaDefinitionsAsync(writer, null, token).ConfigureAwait(false);
            var before = ReadDatabaseFiles(path);
            var refusal = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => journal.ValidateSchemaForStartupAsync(token)).ConfigureAwait(false);
            Assert.AreEqual(
                "Raw ingress SQLite index 'ux_calibration_acquisition_jobs_camera_nonterminal' is not the expected partial unique index.",
                refusal.Message);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    public async Task SchemaInspection_UsesCommittedWalVersionBeforeOpeningForWrites(int mainVersion, int walVersion)
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "journal", "raw-ingress.db");
            var source = Path.Combine(root, "journal", "writer.db");
            await new SqliteRawCaptureJournal(source, 1).InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            using (var writer = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await writer.OpenAsync().ConfigureAwait(false);
                if (mainVersion == 2)
                    await ExecuteTestSqlAsync(writer, "PRAGMA user_version=2; PRAGMA wal_checkpoint(TRUNCATE);").ConfigureAwait(false);
                await ExecuteTestSqlAsync(writer, $"PRAGMA user_version={walVersion};").ConfigureAwait(false);
                File.Copy(source, path);
                File.Copy(source + "-wal", path + "-wal");
            }

            var before = ReadDatabaseFiles(path);
            Assert.AreEqual(mainVersion, BinaryPrimitives.ReadInt32BigEndian(before["raw-ingress.db"].AsSpan(60, 4)));
            var journal = new SqliteRawCaptureJournal(path, 1);
            if (walVersion == 1)
            {
                await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                using var connection = await OpenJournalAsync(root).ConfigureAwait(false);
                Assert.AreEqual(1L, await ScalarLongAsync(connection, "PRAGMA user_version;").ConfigureAwait(false));
                Assert.IsTrue(RawIngressBaselineSchema.IsCanonical(connection));
                return;
            }
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                journal.InitializeAsync(CancellationToken.None)).ConfigureAwait(false);
            Assert.AreEqual($"Raw ingress SQLite schema 2 is unsupported (application ID {SqliteRawCaptureJournal.ApplicationId}); fresh install required.",
                error.Message);
            AssertDatabaseFilesUnchanged(before, ReadDatabaseFiles(path));
        }
        finally { DeleteRoot(root); }
    }
}
