using System.Globalization;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

[TestProperty("Area", "Silo")]
public sealed partial class SiloStockStoreTests
{
    private const string Wave4WorkerRoot = "HVO_2126_WAVE4_WORKER_ROOT";
    private const string ArchiveReceiptPut = "archive-receipt-put";
    private const string RestoreFirstObject = "restore-first-object";
    private const string RestoreBatchFile = "restore-batch.json";
    private static readonly DateTimeOffset Wave4Day = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Wave4Roles = ["raw", "preview"];

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(nameof(SiloFaultPoint.AfterPayloadPut))]
    [DataRow(nameof(SiloFaultPoint.AfterPayloadVerified))]
    [DataRow(nameof(SiloFaultPoint.AfterPayloadReplaced))]
    [DataRow(nameof(SiloFaultPoint.AfterManifestSpooled))]
    [DataRow(nameof(SiloFaultPoint.AfterManifestQualified))]
    [DataRow(nameof(SiloFaultPoint.AfterManifestPut))]
    [DataRow(nameof(SiloFaultPoint.AfterSegmentSpooled))]
    [DataRow(nameof(SiloFaultPoint.AfterSegmentPending))]
    [DataRow(nameof(SiloFaultPoint.AfterSegmentCommitted))]
    [DataRow(nameof(SiloFaultPoint.AfterAuthorityRecorded))]
    [DataRow(nameof(SiloFaultPoint.AfterVisibleCommitted))]
    [DataRow(nameof(SiloFaultPoint.AfterReplacementReady))]
    [DataRow(nameof(SiloFaultPoint.AfterTargetRetired))]
    public async Task Wave4CrashBoundariesRecoverExactCaptureGroups(string boundary)
    {
        using var deadline = Wave4Deadline();
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var root = directory.Path;
        var keys = ArchiveKeys();
        var container = BuildStockContainer(keys.Access, keys.Secret, "on");
        await using var containerLease = container.ConfigureAwait(false);
        var settings = await StartWave4WriterAsync(container, keys, NewWave4Binding(), token).ConfigureAwait(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        SiloPublishRecord witness;
        using (var writer = OpenWave4Storage(root, config))
        {
            await writer.VerifyReadinessAsync(token).ConfigureAwait(false);
            await PublishWave4CaptureAsync(writer, 1, token).ConfigureAwait(false);
            witness = (await ReadStockPublicationsAsync(writer, token).ConfigureAwait(false)).Single();
            await AssertWave4CaptureAsync(writer, witness, 1, token).ConfigureAwait(false);
            await StageWave4CaptureAsync(writer, 2, token).ConfigureAwait(false);
        }

        var rebuild = boundary is nameof(SiloFaultPoint.AfterReplacementReady) or nameof(SiloFaultPoint.AfterTargetRetired);
        if (rebuild)
        {
            // A stale old index lacks capture 2. Only the completed replacement can expose it on first open.
            await RunWave4WorkerAsync(root, settings, nameof(SiloFaultPoint.AfterSegmentCommitted), token).ConfigureAwait(false);
        }
        if (boundary == nameof(SiloFaultPoint.AfterPayloadReplaced))
        {
            await RunWave4WorkerAsync(root, settings, nameof(SiloFaultPoint.AfterManifestQualified), token).ConfigureAwait(false);
            using var writer = OpenWave4Storage(root, config);
            await writer.VerifyReadinessAsync(token).ConfigureAwait(false);
            var group = await writer.State.ReadGroupAsync(Wave4CaptureId(2), "1", token).ConfigureAwait(false);
            Assert.IsNotNull(group?.ManifestVersionId);
            var member = group.Members[0];
            Assert.IsNotNull(member.VersionId);
            var key = SiloObjectNamespace.PayloadKey(member.Draft.RetentionClass, member.Draft.Sha256);
            var lost = new SiloExactLocator(writer.Binding.StoreId, writer.Binding.Bucket, key, member.VersionId);
            Assert.IsTrue(await ((ISiloVersionRemoval)writer.Catalog.Stores.Local).DeleteVersionAsync(lost, token).ConfigureAwait(false));
        }

        await RunWave4WorkerAsync(root, settings, boundary, token).ConfigureAwait(false);
        var indexPath = Path.Combine(root, "state", ".silo", SiloStateRoot.IndexDatabaseFileName);
        if (rebuild)
        {
            Assert.IsTrue(File.Exists(SiloCatalogFiles.Replacement(indexPath)));
            Assert.AreEqual(boundary == nameof(SiloFaultPoint.AfterTargetRetired), File.Exists(SiloCatalogFiles.Retired(indexPath)));
        }

        using var recovered = OpenWave4Storage(root, config);
        await recovered.VerifyReadinessAsync(token).ConfigureAwait(false);
        await AssertWave4CaptureAsync(recovered, witness, 1, token).ConfigureAwait(false);
        var visibleAtOpen = rebuild || boundary == nameof(SiloFaultPoint.AfterVisibleCommitted);
        await AssertWave4BrowseAsync(recovered, visibleAtOpen ? 2 : 1, token).ConfigureAwait(false);
        if (visibleAtOpen)
        {
            var second = (await ReadStockPublicationsAsync(recovered, token).ConfigureAwait(false)).Single(p => p.GroupId == Wave4CaptureId(2));
            await AssertWave4CaptureAsync(recovered, second, 2, token).ConfigureAwait(false);
        }
        else
        {
            var hidden = await recovered.Catalog.ReopenAsync(Wave4CaptureId(2), "1", token).ConfigureAwait(false);
            Assert.IsFalse(hidden.Reopenable);
            Assert.IsEmpty(hidden.Items, "An interrupted group must never serve even one member before it is visible.");
        }

        await recovered.Publisher.ResumeAsync(8, token).ConfigureAwait(false);
        Assert.IsEmpty(await recovered.Publisher.ResumeAsync(8, token).ConfigureAwait(false));
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Replacement(indexPath)));
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Retired(indexPath)));
        await PublishWave4CaptureAsync(recovered, 3, token).ConfigureAwait(false);
        var records = await AssertWave4InventoryAsync(recovered, 3, token).ConfigureAwait(false);
        Assert.AreEqual(witness.Manifest, records[0].Manifest);
        CollectionAssert.AreEqual(witness.Members.ToArray(), records[0].Members.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Wave4CrashBoundariesResumeArchiveReceiptAndRestoreBatch()
    {
        using var deadline = Wave4Deadline();
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var root = directory.Path;
        var binding = NewWave4Binding();
        var archiveId = $"silo-archive-{Guid.NewGuid():N}";
        var bucket = $"archive-{Guid.NewGuid():N}";
        var sourceKeys = ArchiveKeys();
        var archiveKeys = ArchiveKeys();
        var replica = ArchiveKeys();
        var reader = ArchiveKeys();
        var network = new NetworkBuilder().Build();
        await using var networkLease = network.ConfigureAwait(false);
        await network.CreateAsync(token).ConfigureAwait(false);
        var certs = Directory.CreateDirectory(Path.Combine(root, "archive-tls")).FullName;
        var sourceCa = Directory.CreateDirectory(Path.Combine(root, "source-tls", "CAs"));
        var caFile = Path.Combine(sourceCa.FullName, "archive.pem");
        var target = BuildStockContainer(archiveKeys.Access, archiveKeys.Secret, "on", network, certs);
        await using var targetLease = target.ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        var endpoint = new UriBuilder("https", target.IpAddress, Port).Uri;
        var ca = await CreateArchiveCertificatesAsync(endpoint, certs, caFile, token).ConfigureAwait(false);
        await target.StopAsync(token).ConfigureAwait(false);
        await target.StartAsync(token).ConfigureAwait(false);
        using var transport = new SiloArchiveTransport(ca);
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, archiveKeys.Access, archiveKeys.Secret, transport);
        await CreateArchiveBucketAsync(admin, bucket, token).ConfigureAwait(false);
        var primary = BuildStockContainer(sourceKeys.Access, sourceKeys.Secret, "on", network, sourceCa.Parent!.FullName);
        await using var primaryLease = primary.ConfigureAwait(false);
        var settings = await StartWave4WriterAsync(primary, sourceKeys, binding, token).ConfigureAwait(false);
        var lab = await ArchiveMaintenance.CreateAsync(primary, root, binding, bucket, archiveId, caFile,
            Origin(Endpoint(primary), sourceKeys), Origin(endpoint, archiveKeys), Origin(endpoint, replica), Origin(endpoint, reader), token)
            .ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", replica.Access, replica.Secret).ConfigureAwait(false);
        await lab.McAsync(token, "admin", "user", "add", "archive", reader.Access, reader.Secret).ConfigureAwait(false);
        await lab.SetupAsync("enable", token).ConfigureAwait(false);
        settings["CameraAgent:SiloArchive:Endpoint"] = endpoint.AbsoluteUri;
        settings["CameraAgent:SiloArchive:AuthorityPem"] = ca;
        settings["CameraAgent:SiloArchive:ReadScratchRoot"] = root;
        settings["CameraAgent:SiloArchive:StoreId"] = archiveId;
        settings["CameraAgent:SiloArchive:Bucket"] = bucket;
        settings["CameraAgent:SiloArchive:SourceBindingId"] = binding.BindingId;
        settings["CameraAgent:SiloArchive:AccessKey"] = reader.Access;
        settings["CameraAgent:SiloArchive:SecretKey"] = reader.Secret;
        settings["CameraAgent:SiloArchive:ReplicationEnabled"] = "true";
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        SiloPublishRecord[] witnesses;
        SiloJournalHead before;
        using (var writer = OpenWave4Storage(root, config))
        {
            await writer.VerifyReadinessAsync(token).ConfigureAwait(false);
            await PublishWave4CaptureAsync(writer, 1, token).ConfigureAwait(false);
            await PublishWave4CaptureAsync(writer, 2, token).ConfigureAwait(false);
            witnesses = await AssertWave4InventoryAsync(writer, 2, token).ConfigureAwait(false);
            before = await writer.State.ReadHeadAsync(token).ConfigureAwait(false);
        }
        await RunWave4WorkerAsync(root, settings, ArchiveReceiptPut, token).ConfigureAwait(false);

        CameraAgentSiloRestoreBatch batch;
        using (var recovered = OpenWave4Storage(root, config))
        {
            await recovered.VerifyReadinessAsync(token).ConfigureAwait(false);
            var pending = await recovered.State.ReadPendingAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(pending);
            Assert.StartsWith($"archive-copy/{archiveId}/", pending.OperationId);
            Assert.IsTrue(pending.AttemptInFlight);
            var clock = new ArchiveTestClock();
            using var services = new ServiceCollection().AddSingleton(recovered).BuildServiceProvider();
            using var worker = new SiloArchiveWorker(config, services, clock, NullLogger<SiloArchiveWorker>.Instance);
            await CatchUpWave4ArchiveAsync(worker, clock, token).ConfigureAwait(false);
            foreach (var witness in witnesses)
            {
                var publication = await worker.FindAsync(witness.GroupId, "1", token).ConfigureAwait(false);
                Assert.IsNotNull(publication);
                Assert.AreEqual("reachable", publication.State);
                Assert.AreEqual(witness.GroupId, publication.Receipt?.GroupId);
            }
            var head = await recovered.State.ReadHeadAsync(token).ConfigureAwait(false);
            Assert.AreEqual(before.Sequence + witnesses.Length, head.Sequence, "Each capture must have exactly one receipt.");
            await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual(head, await recovered.State.ReadHeadAsync(token).ConfigureAwait(false));
            Assert.IsNull(await recovered.State.ReadPendingAsync(token).ConfigureAwait(false));
            await recovered.Catalog.CatchUpAsync(await recovered.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false), null, token)
                .ConfigureAwait(false);

            // Keep the writer and its journal online. Only the exact archived versions can satisfy this restore.
            foreach (var witness in witnesses)
            {
                foreach (var locator in witness.Members.Select(m => m.Locator).Append(witness.Manifest.Locator))
                    Assert.IsTrue(await ((ISiloVersionRemoval)recovered.Catalog.Stores.Local).DeleteVersionAsync(locator, token).ConfigureAwait(false));
            }
            var request = new CameraAgentSiloRestoreRequest(new(FromUtc: Wave4Day, ToUtc: Wave4Day.AddDays(1)));
            var plan = await recovered.Restore.PlanAsync(request, token).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(witnesses.Select(w => w.GroupId).ToArray(), plan.Publications.Select(p => p.GroupId).ToArray());
            Assert.HasCount(6, plan.Objects);
            Assert.IsTrue(plan.Objects.All(o => o.State == "transfer-ready" && o.Version?.StoreId == archiveId));
            batch = new(request with { Cursor = plan.Page }, plan.SelectionSha256, plan.AvailabilitySha256);
            await File.WriteAllBytesAsync(Path.Combine(root, RestoreBatchFile), JsonSerializer.SerializeToUtf8Bytes(batch), token)
                .ConfigureAwait(false);
        }

        await RunWave4WorkerAsync(root, settings, RestoreFirstObject, token).ConfigureAwait(false);
        using var restarted = OpenWave4Storage(root, config);
        await restarted.VerifyReadinessAsync(token).ConfigureAwait(false);
        var restored = await restarted.Restore.ExecuteAsync(batch, token).ConfigureAwait(false);
        Assert.AreEqual("complete", restored.State);
        Assert.HasCount(6, restored.Objects);
        Assert.HasCount(1, restored.Objects.Where(o => o.Reused), "Only the object verified before SIGKILL should be cached.");
        var replay = await restarted.Restore.ExecuteAsync(batch, token).ConfigureAwait(false);
        Assert.AreEqual("complete", replay.State);
        var expectedFiles = witnesses.SelectMany(w => w.Members.Select(m => (Id: m.ArtifactId, m.Locator, m.Sha256, m.Length))
            .Append((Id: w.GroupId, w.Manifest.Locator, w.Manifest.Sha256, w.Manifest.Length))).ToDictionary(f => f.Id);
        CollectionAssert.AreEquivalent(expectedFiles.Keys.ToArray(), replay.Objects.Select(o => o.Inputs.Single().Id).ToArray());
        foreach (var item in replay.Objects)
        {
            var input = item.Inputs.Single();
            var expected = expectedFiles[input.Id];
            Assert.IsTrue(item.Reused);
            Assert.AreEqual(SiloDisposition.Verified, item.State);
            Assert.IsNotNull(item.Version);
            Assert.AreEqual((archiveId, bucket, expected.Locator.Key, expected.Locator.VersionId),
                (item.Version.StoreId, item.Version.Bucket, item.Version.Key, item.Version.VersionId));
            Assert.AreEqual(expected.Length, item.Bytes);
            Assert.AreEqual(expected.Sha256, input.Sha256);
            var file = new CameraAgentSiloRestoreFile(input, item.Bytes!.Value);
            var opened = await restarted.Restore.OpenAsync(file, archiveOnly: true, token).ConfigureAwait(false);
            using var content = opened.Content;
            Assert.IsNotNull(content, opened.State);
            using var output = new MemoryStream();
            await content.CopyToAsync(output, token).ConfigureAwait(false);
            var bytes = output.ToArray();
            Assert.AreEqual(expected.Sha256, SiloHash.Sha256(bytes));
            if (input.Kind == "member")
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(input.Id), bytes);
        }
        await PublishWave4CaptureAsync(restarted, 3, token).ConfigureAwait(false);
        await AssertWave4BrowseAsync(restarted, 3, token).ConfigureAwait(false);
        var publications = await ReadStockPublicationsAsync(restarted, token).ConfigureAwait(false);
        CollectionAssert.AreEquivalent(new[] { Wave4CaptureId(1), Wave4CaptureId(2), Wave4CaptureId(3) }, publications.Select(p => p.GroupId).ToArray());
        await AssertWave4CaptureAsync(restarted, publications.Single(p => p.GroupId == Wave4CaptureId(3)), 3, token).ConfigureAwait(false);
    }

    private static Task CatchUpWave4ArchiveAsync(SiloArchiveWorker worker, ArchiveTestClock clock, CancellationToken token) =>
        WaitUntilAsync(async () =>
        {
            clock.AdvanceRetry();
            var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreNotEqual("failed", status.State, status.Reason);
            return status.State == "reachable" && status.BacklogCount == 0 && status.VerifiedCutoff?.GroupId == Wave4CaptureId(2);
        }, token);

    private CancellationTokenSource Wave4Deadline()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("The SIGKILL fixture requires Linux.");
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        return deadline;
    }

    private static SiloStorageBinding NewWave4Binding()
    {
        var instance = Guid.NewGuid();
        return new(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance), CameraAgentSiloBinding.BucketFor(instance));
    }

    private static async Task<Dictionary<string, string?>> StartWave4WriterAsync(IContainer container, (string Access, string Secret) keys,
        SiloStorageBinding binding, CancellationToken token)
    {
        await container.StartAsync(token).ConfigureAwait(false);
        using var admin = SiloS3ObjectStore.CreateClient(Endpoint(container), keys.Access, keys.Secret);
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(container, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(admin, binding, writer.Access, token).ConfigureAwait(false);
        return InstalledSettings(binding, Endpoint(container), writer, Guid.NewGuid(), RandomHex(24));
    }

    private static SiloInstalledStorage OpenWave4Storage(string root, IConfiguration config, ISiloFaults? faults = null) =>
        new(SiloInstalledSettings.Read(config.GetSection("CameraAgent:Silo")),
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(root, "state") }), TimeProvider.System, faults,
            configuration: config);

    private static string Wave4CaptureId(int sequence) => new Guid(sequence, 0, 0, new byte[8]).ToString("N");

    private static async Task StageWave4CaptureAsync(SiloInstalledStorage storage, int sequence, CancellationToken token)
    {
        var id = Wave4CaptureId(sequence);
        var members = Wave4Roles.Select(role =>
        {
            var artifact = id + "-" + role;
            var bytes = Encoding.UTF8.GetBytes(artifact);
            var digest = SiloHash.Sha256(bytes);
            return new SiloDraftMember(artifact, "1", role, SiloRetentionClass.Full, "application/octet-stream", bytes.Length,
                digest, true, SiloFilePayloadSpool.TokenOf(digest));
        }).ToArray();
        var start = Wave4Day.AddSeconds(sequence);
        var draft = new SiloGroupDraft("raw-capture", id, "1", start, start, start.AddTicks(1), members, [], new([]),
            Capture: new("wave4", sequence));
        await storage.Publisher.StageAsync(draft, (m, ct) => SiloArtifactStorage.OpenMemoryAsync(Encoding.UTF8.GetBytes(m.ArtifactId), ct),
            token).ConfigureAwait(false);
    }

    private static async Task PublishWave4CaptureAsync(SiloInstalledStorage storage, int sequence, CancellationToken token)
    {
        await StageWave4CaptureAsync(storage, sequence, token).ConfigureAwait(false);
        var published = await storage.Publisher.PublishAsync(Wave4CaptureId(sequence), "1", token).ConfigureAwait(false);
        Assert.AreEqual(SiloStagedState.Visible, published.State, published.BlockedCode);
    }

    private static async Task AssertWave4BrowseAsync(SiloInstalledStorage storage, int count, CancellationToken token)
    {
        var browse = await storage.Index.QueryVisibleAsync(Wave4Day, Wave4Day.AddDays(1), null, 10, token).ConfigureAwait(false);
        CollectionAssert.AreEqual(Enumerable.Range(1, count).Select(Wave4CaptureId).ToArray(), browse.Select(p => p.GroupId).ToArray());
        CollectionAssert.AreEqual(Enumerable.Range(1, count).Select(i => new SiloCaptureSequence("wave4", i)).ToArray(),
            browse.Select(p => p.Capture).ToArray());
    }

    private static async Task<SiloPublishRecord[]> AssertWave4InventoryAsync(SiloInstalledStorage storage, int count, CancellationToken token)
    {
        await AssertWave4BrowseAsync(storage, count, token).ConfigureAwait(false);
        var records = (await ReadStockPublicationsAsync(storage, token).ConfigureAwait(false)).ToArray();
        Assert.HasCount(count, records);
        for (var i = 0; i < count; i++)
            await AssertWave4CaptureAsync(storage, records[i], i + 1, token).ConfigureAwait(false);
        var writer = await storage.State.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
        var authority = await storage.Index.ReadAuthorityAsync(token).ConfigureAwait(false);
        Assert.AreEqual(writer.Head, authority.PrefixEnd);
        Assert.AreEqual((writer.Head, writer.HeadSha256), await storage.Index.ReadCursorAsync(token).ConfigureAwait(false));
        Assert.IsFalse(authority.UnknownInterval);
        Assert.IsTrue(authority.CompleteThroughPrefixEnd);
        Assert.IsNull(await storage.State.ReadPendingAsync(token).ConfigureAwait(false));
        return records;
    }

    private static async Task AssertWave4CaptureAsync(SiloInstalledStorage storage, SiloPublishRecord record, int sequence, CancellationToken token)
    {
        var id = Wave4CaptureId(sequence);
        Assert.AreEqual(id, record.GroupId);
        Assert.AreEqual("1", record.RevisionId);
        Assert.AreEqual(new SiloCaptureSequence("wave4", sequence), record.Capture);
        var reopened = await storage.Catalog.ReopenAsync(id, "1", token).ConfigureAwait(false);
        Assert.IsTrue(reopened.Reopenable, reopened.ClosedOutcome);
        CollectionAssert.AreEquivalent(new[] { id + "-raw", id + "-preview" }, record.Members.Select(m => m.ArtifactId).ToArray());
        CollectionAssert.AreEquivalent(record.Members.Select(m => m.Locator).Append(record.Manifest.Locator).ToArray(),
            reopened.Items.Where(i => i.Required).Select(i => i.ServedFrom).ToArray());

        var local = storage.Catalog.Stores.Local;
        var manifest = await SiloVerifier.ReadExactMetadataAsync(local, record.Manifest.Locator, token).ConfigureAwait(false);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(record.Manifest.Length, manifest.LongLength);
        Assert.AreEqual(record.Manifest.Sha256, SiloHash.Sha256(manifest));
        var parsed = SiloJson.ReadManifest(manifest, record.Manifest.Locator.Key);
        Assert.AreEqual(id, parsed.GroupId);
        Assert.AreEqual(record.RevisionId, parsed.RevisionId);
        CollectionAssert.AreEqual(record.Members.Select(m => m.Locator).ToArray(), parsed.Members.Select(m => m.Locator).ToArray());
        foreach (var member in record.Members)
        {
            var bytes = await SiloVerifier.ReadExactMetadataAsync(local, member.Locator, token).ConfigureAwait(false);
            Assert.IsNotNull(bytes);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(member.ArtifactId), bytes);
            Assert.AreEqual(member.Length, bytes.LongLength);
            Assert.AreEqual(member.Sha256, SiloHash.Sha256(bytes));
        }
    }

    private static async Task RunWave4WorkerAsync(string root, Dictionary<string, string?> settings, string boundary, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        File.Delete(Path.Combine(root, CrashMarker));
        await File.WriteAllBytesAsync(Path.Combine(root, CrashSettings), JsonSerializer.SerializeToUtf8Bytes(new StockCrashInput(boundary, settings)),
            token).ConfigureAwait(false);
        // SIGKILL skips MSTest's assembly cleanup. The parent owns the child's fixture roots and Unix sockets.
        var runner = new ProcessRunner();
        var created = await runner.RunAsync("mktemp", ["-d", "/tmp/w4XXXXX"], CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(0, created.ExitCode, created.StandardError);
        var scratch = created.StandardOutput.TrimEnd();
        try
        {
            var result = await runner.RunAsync("env", ["--chdir", root, $"TMPDIR={scratch}", $"{Wave4WorkerRoot}={root}",
                Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", "vstest", typeof(SiloStockStoreTests).Assembly.Location,
                "--TestCaseFilter:FullyQualifiedName=" + typeof(SiloStockStoreTests).FullName + "." + nameof(StockSiloWave4InterruptedWorker)],
                token).ConfigureAwait(false);
            var marker = Path.Combine(root, CrashMarker);
            Assert.IsTrue(File.Exists(marker), $"Worker missed {boundary}. {result.StandardOutput}{result.StandardError}");
            var killed = JsonSerializer.Deserialize<StockCrashObservation>(await File.ReadAllBytesAsync(marker, token).ConfigureAwait(false))!;
            Assert.AreEqual(boundary, killed.Boundary);
            Assert.AreNotEqual(0, result.ExitCode);
            Assert.IsFalse(Directory.Exists("/proc/" + killed.ProcessId.ToString(CultureInfo.InvariantCulture)));
        }
        finally
        {
            var cleanup = await runner.RunAsync("python3", ["-c", "import shutil, sys; shutil.rmtree(sys.argv[1])", scratch],
                CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(0, cleanup.ExitCode, cleanup.StandardError);
        }
    }

    [TestMethod]
    [TestCategory("Manual")]
    public async Task StockSiloWave4InterruptedWorker()
    {
        var root = Environment.GetEnvironmentVariable(Wave4WorkerRoot);
        if (root is null) Assert.Inconclusive("Only the parent SIGKILL test selects this worker.");
        var token = TestContext.CancellationToken;
        var input = JsonSerializer.Deserialize<StockCrashInput>(
            await File.ReadAllBytesAsync(Path.Combine(root, CrashSettings), token).ConfigureAwait(false))!;
        var config = new ConfigurationBuilder().AddInMemoryCollection(input.Settings).Build();
        var kill = new StockCrashFault(root, input.Boundary);
        kill.Arm();
        if (input.Boundary == RestoreFirstObject)
        {
            using var storage = OpenWave4Storage(root, config);
            await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
            var batch = JsonSerializer.Deserialize<CameraAgentSiloRestoreBatch>(
                await File.ReadAllBytesAsync(Path.Combine(root, RestoreBatchFile), token).ConfigureAwait(false))!;
            await storage.Restore.ExecuteAsync(batch, progress =>
            {
                Assert.AreEqual(1, progress.CompletedObjects);
                Assert.IsGreaterThan(1, progress.TotalObjects);
                Assert.IsGreaterThan(0L, progress.VerifiedBytes);
                kill.Interrupt();
                return ValueTask.CompletedTask;
            }, token).ConfigureAwait(false);
        }
        else
        {
            var point = input.Boundary == ArchiveReceiptPut ? SiloFaultPoint.AfterSegmentPut : Enum.Parse<SiloFaultPoint>(input.Boundary);
            var faults = new Wave4KillAt(point, kill);
            if (point is SiloFaultPoint.AfterReplacementReady or SiloFaultPoint.AfterTargetRetired)
            {
                var settings = SiloInstalledSettings.Read(config.GetSection("CameraAgent:Silo"));
                using var state = SiloStateRoot.Acquire(Path.Combine(root, "state", ".silo"));
                using var installed = new SiloInstalledStore(settings);
                var publication = new SiloPublicationState(state.PublicationDatabasePath, settings.Binding, TimeProvider.System);
                var evidence = await publication.ReadWriterEvidenceAsync(token).ConfigureAwait(false);
                await SiloCatalog.RebuildAsync(state, settings.Binding, new(installed.Store), SiloNoAuthorityEvidence.Instance,
                    SiloNoAuthorityEvidence.Instance, TimeProvider.System, new(installed.Store, Writer: evidence), token, faults)
                    .ConfigureAwait(false);
            }
            else
            {
                using var storage = OpenWave4Storage(root, config, faults);
                await storage.VerifyReadinessAsync(token).ConfigureAwait(false);
                if (input.Boundary == ArchiveReceiptPut)
                {
                    var clock = new ArchiveTestClock();
                    using var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider();
                    using var worker = new SiloArchiveWorker(config, services, clock, NullLogger<SiloArchiveWorker>.Instance);
                    await CatchUpWave4ArchiveAsync(worker, clock, token).ConfigureAwait(false);
                }
                else
                    await storage.Publisher.PublishAsync(Wave4CaptureId(2), "1", token).ConfigureAwait(false);
            }
        }
        Assert.Fail($"The worker completed without hitting {input.Boundary}.");
    }

    private sealed class Wave4KillAt(SiloFaultPoint selected, StockCrashFault kill) : ISiloFaults
    {
        public void Hit(SiloFaultPoint point)
        {
            if (point == selected) kill.Interrupt();
        }
    }
}
