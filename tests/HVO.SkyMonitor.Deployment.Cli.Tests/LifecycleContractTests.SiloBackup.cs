using System.Security.Cryptography;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    private static readonly string[] SealedSiloVersionIds = ["a", "b", "c"];
    private static readonly string[] RecoveredPollFloors = ["cleared:900:checkpoint", "hvo:200:checkpoint", "new:700:-", "nws:4600:checkpoint"];

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("valid")]
    [DataRow("wrong-receipt")]
    [DataRow("wrong-daemon")]
    [DataRow("wrong-cutoff")]
    [DataRow("truncated")]
    [DataRow("interrupted")]
    public async Task SiloRecoveryStagesOnlyWholeAuthenticatedBackupsForTheAuthorizedDaemon(string fault)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var silo = fixture.Manifest.Silo!;
        var volume = Path.Combine(silo.DataRoot, ".minio.sys");
        Directory.CreateDirectory(volume);
        await File.WriteAllTextAsync(Path.Combine(volume, "format.json"), """{"format":"xl"}""", token);
        var providerLedger = CameraAgentStateSnapshot.StorePath(fixture.Paths.StateRoot, CameraAgentStateLayout.OrbitalElementsStore);
        Directory.CreateDirectory(Path.GetDirectoryName(providerLedger)!);
        using var liveLedger = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = providerLedger, Pooling = false }.ToString());
        await liveLedger.OpenAsync(token);
        using (var write = liveLedger.CreateCommand())
        {
            write.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                CREATE TABLE provider_state (request_floor INTEGER, halt INTEGER);
                INSERT INTO provider_state VALUES (42, 503);
                """;
            await write.ExecuteNonQueryAsync(token);
        }
        Assert.IsTrue(File.Exists(providerLedger + "-wal"));
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var record = await SealSiloFixtureAsync(fixture, vault, fault == "wrong-cutoff" ? 49 : 50, token);
        var request = new SiloCommandRequest(SiloCommandKind.StageRecovery, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            Backup = record.Name,
            ReceiptSha256 = fault == "wrong-receipt" ? new string('0', 64) : record.ReceiptSha256(),
            TargetDaemonId = fault == "wrong-daemon" ? "other-daemon" : fixture.Manifest.DockerDaemon.Id
        };
        if (fault == "truncated")
        {
            using var archive = File.OpenWrite(Path.Combine(vault.Root, record.Name));
            archive.SetLength(archive.Length / 2);
        }
        using var interruption = new CancellationTokenSource();
        if (fault == "interrupted")
        {
            BackupVault.Override = _ => new FaultingVault(vault)
            {
                FailReadNumber = 2,
                FailReadAfter = 0,
                ReadFault = () =>
                {
                    interruption.Cancel();
                    interruption.Token.ThrowIfCancellationRequested();
                }
            };
        }
        var target = Path.Combine(fixture.Paths.OperationsRoot, "recovery", record.OperationId.ToString("D"));
        var before = FileSystemActivity.Snapshot(fixture.Paths.InstanceRoot);
        try
        {
            var docker = new DockerClient(fixture.Runner);
            if (fault == "interrupted")
            {
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                    CameraAgentLifecycleManager.StageSiloRecoveryAsync(request, docker, interruption.Token));
                Assert.IsFalse(Directory.Exists(target));
                BackupVault.Override = null;
            }
            if (fault is "valid" or "interrupted")
            {
                var staged = await CameraAgentLifecycleManager.StageSiloRecoveryAsync(request, docker, token);
                Assert.AreEqual("restoring", staged["state"]!.GetValue<string>());
                Assert.AreEqual("unknown", staged["admissionsAfterCutoff"]!.GetValue<string>());
                Assert.AreEqual(50L, staged["highestCaptureSequence"]!.GetValue<long>());
                Assert.IsTrue(File.Exists(Path.Combine(target, "instance", "silo", ".minio.sys", "format.json")));
                Assert.IsTrue(File.Exists(Path.Combine(target, "instance", "state", "raw", ".silo", "publication-state.db")));
                Assert.IsTrue(File.Exists(Path.Combine(target, "recovery-report.json")));
                var restoredLedger = CameraAgentStateSnapshot.StorePath(Path.Combine(target, "instance", "state"),
                    CameraAgentStateLayout.OrbitalElementsStore);
                Assert.IsFalse(File.Exists(restoredLedger + "-wal"));
                using var restored = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = restoredLedger,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                await restored.OpenAsync(token);
                using var read = restored.CreateCommand();
                read.CommandText = "SELECT request_floor = 42 AND halt = 503 FROM provider_state;";
                Assert.AreEqual(1L, await read.ExecuteScalarAsync(token));
            }
            else
            {
                await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                    CameraAgentLifecycleManager.StageSiloRecoveryAsync(request, docker, token));
                Assert.IsFalse(Directory.Exists(target));
            }
        }
        finally
        {
            BackupVault.Override = null;
        }
        var stagingRoot = Path.GetDirectoryName(target)!;
        Assert.IsFalse(Directory.Exists(stagingRoot) && Directory.EnumerateDirectories(stagingRoot, ".partial-*").Any());
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Paths.InstanceRoot),
            "Staging must leave the existing instance tree untouched");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloActivationRefusesAnUnauthenticatedRetirementBeforeCheckingDocker()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var record = await SealSiloFixtureAsync(fixture, vault, 50, token);
        var retirement = Path.Combine(fixture.Paths.OperationsRoot, "retirement");
        SafeFileSystem.CreateOwnerDirectory(retirement);
        SafeFileSystem.WriteTextAtomic(Path.Combine(retirement, "retirement.json"), "{}");
        var request = new SiloCommandRequest(SiloCommandKind.ActivateRecovery, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            Backup = record.Name,
            ReceiptSha256 = record.ReceiptSha256(),
            TargetDaemonId = fixture.Manifest.DockerDaemon.Id,
            RetirementDirectory = retirement,
            RetirementSha256 = new string('0', 64),
            WitnessDirectory = Path.Combine(fixture.Paths.OperationsRoot, "witness")
        };
        var exception = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
            CameraAgentLifecycleManager.ActivateSiloRecoveryAsync(request, new DockerClient(fixture.Runner), token));
        Assert.IsTrue(exception.IsRefusal);
        StringAssert.Contains(exception.Message, "independent digest", StringComparison.Ordinal);
        Assert.IsFalse(Directory.Exists(Path.Combine(fixture.Paths.OperationsRoot, "recovery")));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloActivationKeepsALocalOnlyBackupFencedAfterTotalPrimaryLoss()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var record = await SealSiloFixtureAsync(fixture, vault, 50, token);
        var request = new SiloCommandRequest(SiloCommandKind.ActivateRecovery, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            Backup = record.Name,
            ReceiptSha256 = record.ReceiptSha256(),
            ConfirmPrimaryLoss = fixture.InstanceId
        };
        var docker = new ScriptedDocker((_, _) => throw new InvalidOperationException("No Docker mutation is authorized."));
        var error = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
            CameraAgentLifecycleManager.ActivateSiloRecoveryAsync(request, new DockerClient(docker), token));
        StringAssert.Contains(error.Message, "requires the exact instance and an independent archive", StringComparison.Ordinal);
        Assert.IsEmpty(docker.Calls);
    }

    [TestMethod]
    public void SiloInventoryPreservesExactVersionsAndDeleteMarkersAndRejectsUnsafeKeys()
    {
        const string inventory = """
            {"status":"success","type":"file","key":"j/g000001/000000000001.json","versionId":"b","size":128}
            {"status":"success","type":"file","key":"p/full/aa/abcd","versionId":"c","isDeleteMarker":true}
            {"status":"success","type":"file","key":"j/g000001/000000000001.json","versionId":"a","size":128}
            """;
        var versions = SiloBackupInventory.ParseVersions(inventory);
        CollectionAssert.AreEqual(SealedSiloVersionIds, versions.Select(static version => version.VersionId).ToArray());
        Assert.IsTrue(versions[2].DeleteMarker);
        Assert.AreEqual(0L, versions[2].Length);
        Assert.ThrowsExactly<InstallerException>(() =>
            SiloBackupInventory.ParseVersions(inventory.Replace("\"b\"", "\"b\\n\"", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SiloFencePredecessorUsesTheCurrentExactVersionRatherThanVersionIdOrder()
    {
        var old = new SiloBackupVersion(CameraAgentSiloBinding.FenceKey, "111-old", 100, false, new string('a', 64));
        var latest = old with { VersionId = "fff-new", Sha256 = new string('b', 64) };
        ProcessResult Current(string version, string digest) =>
            new(0, $$"""{"outcome":"current-fence","versionId":"{{version}}","sha256":"{{digest}}"}""", "");
        Assert.AreEqual(latest, CameraAgentLifecycleManager.SelectSealedFence(Current(latest.VersionId, latest.Sha256!), [old, latest]));
        Assert.ThrowsExactly<InstallerException>(() =>
            CameraAgentLifecycleManager.SelectSealedFence(Current(latest.VersionId, old.Sha256!), [old, latest]));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The database fixtures use literal SQL and no external input.")]
    public async Task EnvironmentalRecoveryCarriesLaterNwsRetryAfterAndPreservesCheckpointState()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        const string schema = """
            CREATE TABLE environmental_source_runtime(source_id TEXT PRIMARY KEY, observation_kind TEXT NOT NULL,
                required INTEGER NOT NULL, consecutive_failures INTEGER NOT NULL, next_poll_unix_ms INTEGER, last_reason TEXT);
            CREATE TABLE observation_history(id TEXT PRIMARY KEY);
            """;
        var live = Path.Combine(fixture.Root, "live.db");
        var cutoff = Path.Combine(fixture.Root, "cutoff.db");
        await WriteAsync(live, """
            INSERT INTO environmental_source_runtime VALUES
                ('nws', 'weather', 1, 2, 4600, 'retry-after'), ('hvo', 'volcano', 1, 0, 100, 'surviving'),
                ('new', 'weather', 0, 1, 700, 'surviving'), ('cleared', 'weather', 1, 1, NULL, 'surviving');
            INSERT INTO observation_history VALUES ('post-cutoff');
            """);
        await WriteAsync(cutoff, """
            INSERT INTO environmental_source_runtime VALUES
                ('nws', 'weather', 1, 0, 4000, 'checkpoint'), ('hvo', 'volcano', 1, 0, 200, 'checkpoint'),
                ('cleared', 'weather', 1, 0, 900, 'checkpoint');
            INSERT INTO observation_history VALUES ('sealed-observation');
            """);
        await CameraAgentLifecycleManager.CarryEnvironmentalPollFloorsAsync(live, cutoff, CancellationToken.None);
        await CameraAgentLifecycleManager.CarryEnvironmentalPollFloorsAsync(live, cutoff, CancellationToken.None);
        using var database = new SqliteConnection($"Data Source={cutoff};Pooling=False");
        await database.OpenAsync();
        using var read = database.CreateCommand();
        read.CommandText = """
            SELECT source_id || ':' || next_poll_unix_ms || ':' || COALESCE(last_reason, '-') FROM environmental_source_runtime ORDER BY source_id;
            """;
        using (var rows = await read.ExecuteReaderAsync())
        {
            var actual = new List<string>();
            while (await rows.ReadAsync()) actual.Add(rows.GetString(0));
            CollectionAssert.AreEqual(RecoveredPollFloors, actual);
        }
        read.CommandText = "SELECT group_concat(id) FROM observation_history;";
        Assert.AreEqual("sealed-observation", await read.ExecuteScalarAsync());

        static async Task WriteAsync(string path, string data)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            await db.OpenAsync();
            using var write = db.CreateCommand();
            write.CommandText = schema + data;
            await write.ExecuteNonQueryAsync();
        }
    }

    private static void AdmitBaselineCapture(string raw, DateTimeOffset admitted, long sequence)
        => ExecuteSql(raw, FormattableString.Invariant($"""
            INSERT INTO raw_capture_assignments VALUES ('capture-{sequence}', 'artifact-{sequence}', 'agent', {sequence});
            INSERT INTO raw_captures (capture_id, raw_artifact_id, agent_id, capture_sequence, descriptor_sha256,
                manifest_sha256, payload_sha256, payload_length, payload_relative_path, sidecar_relative_path,
                manifest_json, exposure_started_unix_ms, durable_ingress_unix_ms, committed_unix_ms, state)
            VALUES ('capture-{sequence}', 'artifact-{sequence}', 'agent', {sequence}, '{sequence:x64}', hex(zeroblob(32)),
                hex(zeroblob(32)), 0, 'payload-{sequence}', 'sidecar-{sequence}', x'7b7d', 1, {admitted.ToUnixTimeMilliseconds()},
                {admitted.ToUnixTimeMilliseconds()}, 'committed');
            """));

    private static async Task<BackupRecord> SealSiloFixtureAsync(
        LifecycleFixture fixture, OwnerBackupVault vault, long admittedSequence, CancellationToken token,
        bool rotated = false, bool baselineIngress = false)
    {
        var record = await WriteSiloFixturePartialAsync(fixture, vault, admittedSequence, token, rotated, baselineIngress: baselineIngress);
        await vault.CommitAsync(record, token);
        return record;
    }

    private static async Task<BackupRecord> WriteSiloFixturePartialAsync(
        LifecycleFixture fixture, OwnerBackupVault vault, long admittedSequence, CancellationToken token,
        bool rotated = false, LifecycleOperationState? pending = null, long highestCaptureSequence = 50, bool baselineIngress = false)
    {
        var now = pending?.StartedUtc ?? DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var operation = pending?.OperationId ?? Guid.NewGuid();
        var name = BackupVaultFiles.NameFor(fixture.InstanceId, now, operation);
        var silo = fixture.Manifest.Silo!;
        var headHash = new string('a', 64);
        SiloBackupVersion[] versions =
        [
            new("j/g000001/000000000004.json", "head", 100, false, headHash),
            new(CameraAgentSiloBinding.FenceKey, "fence", 150, false, silo.FenceSha256),
            new(CameraAgentSiloBinding.MarkerKey, "marker", 160, false, silo.MarkerSha256)
        ];
        if (rotated)
            versions = [versions[0], new(CameraAgentSiloBinding.FenceKey, "aaa-old-fence", 150, false, new string('d', 64)), .. versions.Skip(1)];
        var point = new SiloBackupPoint(silo.StorageBindingId, false, now, now.AddSeconds(-1), highestCaptureSequence, 1, 4, headHash, "head",
            versions.Length, SiloBackupInventory.HashVersions(versions))
        {
            FenceVersionId = rotated ? "fence" : null,
            FenceSha256 = rotated ? silo.FenceSha256 : null
        };
        var databaseDirectory = Directory.CreateDirectory(Path.Combine(fixture.Paths.StateRoot, "raw", ".silo")).FullName;
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(databaseDirectory, "publication-state.db"),
            Pooling = false
        }.ToString()))
        {
            await sqlite.OpenAsync(token);
            using var command = sqlite.CreateCommand();
            command.CommandText = """
                CREATE TABLE journal_head (head_key INTEGER PRIMARY KEY, writer_generation INTEGER NOT NULL,
                    generation INTEGER NOT NULL, sequence INTEGER NOT NULL, sha256 TEXT NOT NULL, version_id TEXT NOT NULL);
                INSERT INTO journal_head VALUES (1, 1, 1, 4, $digest, 'head');
                CREATE TABLE journal_operations(generation INTEGER, sequence INTEGER, sha256 TEXT);
                INSERT INTO journal_operations VALUES (1, 1, $digest);
                """;
            command.Parameters.AddWithValue("$digest", headHash);
            await command.ExecuteNonQueryAsync(token);
        }
        var raw = CameraAgentStateLayout.RawIngressDatabasePath(fixture.Paths.StateRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        if (baselineIngress)
            AdmitBaselineCapture(raw, now.AddSeconds(-1), admittedSequence);
        else if (!File.Exists(raw))
        {
            using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = raw, Pooling = false }.ToString());
            await sqlite.OpenAsync(token);
            using var command = sqlite.CreateCommand();
            command.CommandText = """
                CREATE TABLE raw_captures (durable_ingress_unix_ms INTEGER NOT NULL, capture_sequence INTEGER NOT NULL);
                INSERT INTO raw_captures VALUES ($admitted, $sequence);
                """;
            command.Parameters.AddWithValue("$admitted", now.AddSeconds(-1).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$sequence", admittedSequence);
            await command.ExecuteNonQueryAsync(token);
        }
        var stores = CameraAgentLifecycleManager.BackupStores(fixture.Paths, fixture.Manifest);
        var snapshot = await CameraAgentStateSnapshot.CreateAsync(fixture.Paths, fixture.InstanceId, operation, fixture.Manifest.Image,
            stores, token);
        var (items, omitted) = await BackupInventory.CollectAsync(fixture.Paths, fixture.Manifest, stores, snapshot, token);
        BackupArchiveManifest archive;
        await using (var transfer = await vault.WriteAsync(name, token))
        {
            archive = await BackupArchive.WriteAsync(transfer.Stream, items, (entries, total) => new BackupArchiveManifest(
                BackupArchive.SchemaVersion, BackupArchive.Product, BackupArchive.Component, fixture.InstanceId, "Silo test", operation,
                now, "test", fixture.Root, fixture.Uid, fixture.Gid, fixture.Manifest.Image.ImageId, null,
                fixture.Manifest.Catalog.CatalogId, fixture.Manifest.Catalog.PackageVersion,
                snapshot, entries, omitted, total)
            { Silo = new(point, versions) }, null, token);
            await transfer.CompleteAsync(token);
        }
        var partial = Path.Combine(vault.Root, name + BackupVaultFiles.PartialSuffix);
        string sha256;
        long length;
        await using (var stream = File.OpenRead(partial))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
            length = stream.Length;
        }
        return new BackupRecord(BackupRecord.CurrentSchemaVersion, name, fixture.InstanceId, operation, now,
            length, sha256, archive.TotalBytes, archive.Entries.Count, fixture.Uid, fixture.Gid)
        { Silo = point };
    }
}
