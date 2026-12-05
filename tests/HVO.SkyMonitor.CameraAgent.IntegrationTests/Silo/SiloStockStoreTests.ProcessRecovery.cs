using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const string CrashRootVariable = "HVO_1972_STOCK_CRASH_ROOT";
    private const string CrashSettings = "worker-settings.json";
    private const string CrashMarker = "crash-reached.json";
    private const string CrashCapture = "accepted-capture";
    private const string CrashGroup = "crash-product";

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("staging")]
    [DataRow("fsync-rename")]
    [DataRow("sqlite")]
    [DataRow("publication")]
    [DataRow("acknowledgement")]
    [DataRow("late-update")]
    [DataRow("retention-delete")]
    public async Task StockSiloRecoversAfterAnActualCameraAgentProcessExit(string boundary)
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The subprocess exit check requires Linux procfs.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        File.SetUnixFileMode(directory.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        var access = RandomHex(12);
        var secret = RandomHex(24);
        var data = Directory.CreateDirectory(Path.Combine(directory.Path, "silo")).FullName;
        var owner = await ReadDirectoryOwnerAsync(data, token).ConfigureAwait(false);
        var container = BuildStockContainer(access, secret, "on", dataRoot: data, user: owner);
        await using var lifetime = container.ConfigureAwait(false);
        await container.StartAsync(token).ConfigureAwait(false);
        using var admin = SiloS3ObjectStore.CreateClient(Endpoint(container), access, secret);
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(container, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(admin, binding, writer.Access, token).ConfigureAwait(false);
        var settings = InstalledSettings(binding, Endpoint(container), writer, Guid.NewGuid(), RandomHex(24));
        await File.WriteAllBytesAsync(Path.Combine(directory.Path, CrashSettings),
            JsonSerializer.SerializeToUtf8Bytes(new StockCrashInput(boundary, settings)), token).ConfigureAwait(false);

        var samples = new StockAllocationSamples(directory.Path, token);
        await using var sampleLifetime = samples.ConfigureAwait(false);
        var crash = await RunStockCrashWorkerAsync(directory.Path, boundary, token).ConfigureAwait(false);
        var root = Path.Combine(directory.Path, "state");
        using var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
        await InitializeSiloLaneRecoveryHostAsync(host, settings, root, new InterruptRawRecovery(), token).ConfigureAwait(false);
        using var scope = host.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        ConfigureSiloLaneRecovery(services);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        await ingress.InitializeAsync(token).ConfigureAwait(false);
        if (boundary == "retention-delete")
        {
            Assert.IsNotNull(storage.Retention.ReadUnsettledTarget(), "The exact issued fence must survive the interrupted delete.");
            await storage.Retention.SweepAsync(false, NoCrashHolds, null, token).ConfigureAwait(false);
            Assert.IsNull(storage.Retention.ReadUnsettledTarget(), "Exact absence must settle the original delete.");
        }
        await storage.Publisher.ResumeAsync(16, skipRawAdmissions: true, token).ConfigureAwait(false);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);
        var captureId = Guid.ParseExact(await File.ReadAllTextAsync(Path.Combine(directory.Path, CrashCapture), token)
            .ConfigureAwait(false), "N");
        var reopened = await storage.Catalog.ReopenAsync(captureId.ToString("N"), "raw-1", token).ConfigureAwait(false);
        Assert.IsTrue(reopened.Reopenable, "The capture acknowledged before interruption must reopen.");
        Assert.IsTrue(reopened.Items.Where(static item => item.Required).All(static item => item.ServedFrom is not null));

        using var ledger = await OpenRawJournalAsync(root, token).ConfigureAwait(false);
        using var count = ledger.CreateCommand();
        count.CommandText = "SELECT COUNT(*), COUNT(DISTINCT capture_sequence) FROM raw_captures";
        using var admissions = await count.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await admissions.ReadAsync(token).ConfigureAwait(false));
        var total = admissions.GetInt64(0);
        Assert.AreEqual(total, admissions.GetInt64(1), "Recovery must preserve each issued sequence's distinct admission.");
        Assert.IsTrue(total is 1 or 2);
        if (boundary is "acknowledgement" or "publication")
            Assert.AreEqual(2L, total, "Both acknowledged admissions must survive.");
        var writerEvidence = await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        var authority = await storage.Index.ReadAuthorityAsync(token).ConfigureAwait(false);
        Assert.AreEqual(writerEvidence.Head, authority.PrefixEnd);
        Assert.IsFalse(authority.UnknownInterval);
        var publications = await ReadStockPublicationsAsync(storage, token).ConfigureAwait(false);
        Assert.HasCount(1, publications.Where(record => record.GroupId == captureId.ToString("N")));
        Assert.AreEqual(publications.Count, publications.Select(static record => (record.GroupId, record.RevisionId)).Distinct().Count());
        if (boundary == "late-update")
        {
            var late = publications.Single(record => record.GroupId == CrashGroup && record.RevisionId == "2");
            Assert.AreEqual("1", late.PreviousRevisionId);
            Assert.IsTrue((await storage.Catalog.ReopenAsync(CrashGroup, "2", token).ConfigureAwait(false)).Reopenable);
        }
        var elapsed = Stopwatch.GetElapsedTime(crash.InterruptedTimestamp).TotalMilliseconds;
        var paused = Stopwatch.GetElapsedTime(crash.ArmedTimestamp).TotalMilliseconds;
        var scratch = MeasureCrashBytes(root);
        var allocated = await samples.StopAsync().ConfigureAwait(false);
        Assert.IsGreaterThan(0L, allocated);
        using var current = Process.GetCurrentProcess();
        TestContext.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{boundary} recovery_ms={elapsed:F1} pause_ms={paused:F1} sampled_peak_allocated_bytes={allocated} observed_local_peak_bytes={Math.Max(scratch, crash.ObservedBytes)} worker_peak_rss_bytes={crash.PeakRss} recovery_peak_rss_bytes={current.PeakWorkingSet64} admissions={total}"));
    }

    [TestMethod]
    [TestCategory("Manual")]
    public async Task StockSiloInterruptedWorker()
    {
        var working = Environment.GetEnvironmentVariable(CrashRootVariable);
        if (working is null)
        {
            Assert.Inconclusive("The disposable subprocess is selected by its parent crash test.");
            return;
        }
        var token = TestContext.CancellationToken;
        var input = JsonSerializer.Deserialize<StockCrashInput>(
            await File.ReadAllBytesAsync(Path.Combine(working, CrashSettings), token).ConfigureAwait(false))!;
        var fault = new StockCrashFault(working, input.Boundary);
        var root = Path.Combine(working, "state");
        using var host = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
        await InitializeSiloLaneRecoveryHostAsync(host, input.Settings, root, fault, token).ConfigureAwait(false);
        using var scope = host.CreateCameraAgentScope();
        var services = scope.ServiceProvider;
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        var ingress = services.GetRequiredService<RawCaptureIngress>();
        var config = ConfigureSiloLaneRecovery(services);
        await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
        var prior = await ingress.AcceptAsync(config, RecoverySubmission(), token).ConfigureAwait(false);
        Assert.IsNotNull(prior);
        await File.WriteAllTextAsync(Path.Combine(working, CrashCapture), prior.Manifest.Descriptor.Capture.CaptureId.ToString("N"), token)
            .ConfigureAwait(false);
        Assert.IsNull((await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false)).Status);

        if (input.Boundary is "late-update" or "retention-delete")
        {
            var now = DateTimeOffset.UtcNow;
            await StageCrashProductAsync(storage, "1", now, token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible,
                (await storage.Publisher.PublishAsync(CrashGroup, "1", token).ConfigureAwait(false)).State);
            if (input.Boundary == "late-update")
            {
                await StageCrashProductAsync(storage, "2", now, token).ConfigureAwait(false);
                fault.Arm();
                await storage.Publisher.PublishAsync(CrashGroup, "2", token).ConfigureAwait(false);
            }
            else
            {
                await storage.Retention.SetPolicyAsync(new(false, [new("raw", TimeSpan.Zero, true, true)]), token).ConfigureAwait(false);
                var role = await storage.Index.ReadRoleAsync(new(SiloIdentityKind.Member, CrashGroup, "1"), token).ConfigureAwait(false);
                Assert.IsNotNull(role);
                var selected = role.Locators.Single(static locator => locator.Eligible).Locator;
                fault.Arm();
                await storage.Retention.SweepAsync(true, NoCrashHolds, null, token, select: locator => locator == selected).ConfigureAwait(false);
            }
        }
        else
        {
            fault.Arm();
            var receipt = await ingress.AcceptAsync(config, RecoverySubmission(), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            if (input.Boundary == "acknowledgement")
                fault.Interrupt();
            await ingress.PublishSiloAdmissionsAsync(16, token).ConfigureAwait(false);
        }
        Assert.Fail("The selected real process boundary was not reached.");
    }

    private static async Task StageCrashProductAsync(SiloInstalledStorage storage, string revision, DateTimeOffset now, CancellationToken token)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(revision));
        var digest = SiloHash.Sha256(bytes);
        var member = new SiloDraftMember(CrashGroup, revision, "raw", SiloRetentionClass.Full, "application/octet-stream",
            bytes.Length, digest, false, SiloFilePayloadSpool.TokenOf(digest));
        var draft = new SiloGroupDraft("retention-fixture", CrashGroup, revision, now, now.AddSeconds(-1), now, [member], [], new([]),
            PreviousRevisionId: revision == "1" ? null : "1");
        await storage.Publisher.StageAsync(draft, (_, ct) => SiloArtifactStorage.OpenMemoryAsync(bytes, ct), token).ConfigureAwait(false);
    }

    private static async Task<List<SiloPublishRecord>> ReadStockPublicationsAsync(SiloInstalledStorage storage, CancellationToken token)
    {
        var publications = new List<SiloPublishRecord>();
        var local = storage.Catalog.Stores.Local;
        await foreach (var key in local.ListKeysAsync(SiloObjectNamespace.JournalPrefix, null, token).ConfigureAwait(false))
        {
            var exact = await SiloVerifier.ReadCurrentAsync(local, key, token).ConfigureAwait(false);
            Assert.IsTrue(exact.HasValue);
            publications.AddRange(SiloJson.ReadSegment(exact.Value.Bytes, key).Records.OfType<SiloPublishRecord>());
        }
        return publications;
    }

    private static async Task<StockCrashObservation> RunStockCrashWorkerAsync(string root, string boundary, CancellationToken token)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" + typeof(SiloStockStoreTests).FullName + "." + nameof(StockSiloInterruptedWorker));
        start.Environment[CrashRootVariable] = root;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The Stock Silo crash worker did not start.");
        var stdout = child.StandardOutput.ReadToEndAsync(token);
        var stderr = child.StandardError.ReadToEndAsync(token);
        try
        {
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            var marker = Path.Combine(root, CrashMarker);
            Assert.IsTrue(File.Exists(marker), output);
            var crash = JsonSerializer.Deserialize<StockCrashObservation>(await File.ReadAllBytesAsync(marker, token).ConfigureAwait(false))!;
            Assert.AreEqual(boundary, crash.Boundary);
            Assert.AreNotEqual(0, child.ExitCode);
            Assert.IsFalse(Directory.Exists("/proc/" + crash.ProcessId.ToString(CultureInfo.InvariantCulture)));
            return crash;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static ValueTask<IReadOnlyList<SiloRetentionHold>> NoCrashHolds(CancellationToken _) =>
        ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]);

    private static long MeasureCrashBytes(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Sum(static file => new FileInfo(file).Length);

    private sealed class StockAllocationSamples : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task<long> _samples;

        public StockAllocationSamples(string root, CancellationToken cancellationToken)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _samples = SampleAsync(root, _stop.Token);
        }

        public async Task<long> StopAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            return await _samples.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            _stop.Dispose();
        }

        private static async Task<long> SampleAsync(string root, CancellationToken cancellationToken)
        {
            long peak = 0;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    long allocated = 0;
                    try
                    {
                        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions
                        {
                            RecurseSubdirectories = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        }))
                        {
                            if (SiloFilesystemObservation.TryReadBlocks(path, out var blocks))
                                allocated += 512 * blocks;
                        }
                        peak = Math.Max(peak, allocated);
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // A stock Silo staging directory was reclaimed during this sample.
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            return peak;
        }
    }

    private sealed class StockCrashFault(string root, string boundary) : ISiloFaults, IRawIngressFaultInjector
    {
        private long? _armed;

        public void Arm() => _armed = Stopwatch.GetTimestamp();

        public bool IsEnabled(RawIngressFaultPoint point) => _armed is not null && boundary == "staging" &&
            point == RawIngressFaultPoint.PayloadPartiallyWritten;

        public void Inject(RawIngressFaultPoint point)
        {
            if (IsEnabled(point) || _armed is not null && (boundary, point) is
                ("fsync-rename", RawIngressFaultPoint.SidecarDirectorySynced) or
                ("sqlite", RawIngressFaultPoint.BeforeJournalTransactionCommit))
                Interrupt();
        }

        public void Hit(SiloFaultPoint point)
        {
            if (_armed is not null && (boundary, point) is ("publication", SiloFaultPoint.AfterSegmentPut) or
                ("late-update", SiloFaultPoint.AfterIndexApplied) or ("retention-delete", SiloFaultPoint.AfterRetentionDelete))
                Interrupt();
        }

        public void Interrupt()
        {
            using var process = Process.GetCurrentProcess();
            var observation = new StockCrashObservation(boundary, process.Id, process.PeakWorkingSet64,
                MeasureCrashBytes(Path.Combine(root, "state")), _armed!.Value, Stopwatch.GetTimestamp());
            using (var marker = new FileStream(Path.Combine(root, CrashMarker), FileMode.CreateNew))
            {
                JsonSerializer.Serialize(marker, observation);
                marker.Flush(flushToDisk: true);
            }
            process.Kill();
        }
    }

    private sealed record StockCrashInput(string Boundary, Dictionary<string, string?> Settings);

    private sealed record StockCrashObservation(string Boundary, int ProcessId, long PeakRss, long ObservedBytes, long ArmedTimestamp,
        long InterruptedTimestamp);
}
