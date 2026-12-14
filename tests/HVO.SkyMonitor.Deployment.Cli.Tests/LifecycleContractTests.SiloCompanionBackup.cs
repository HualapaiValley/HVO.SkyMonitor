using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloBackupRejectsChangedCompanionSelectionBeforeDrain()
    {
        using var source = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var manifest = await WriteAttachedSiloModelsAsync(source);
        var digest = manifest.ScriptCompanionSha256!;
        var active = RenderSiloBackupModel(source, digest, previous: false);
        var files = active.Files;
        ScriptReplacement.VerifyRetained(files, source.InstanceId, digest);
        var image = manifest.Image;
        source.Runner.RuntimeLimits = manifest.Resources;
        source.Runner.ConfigureRuntime(source.Paths, image.ImmutableReference, image.ImageId, image.ImmutableReference,
            image.ImageId, source.Uid, source.Gid);
        var info = await source.Runner.RunAsync("docker", ["info", "--format", "{{json .}}"], token);
        var inspect = await source.Runner.RunAsync("docker", ["container", "inspect", files.ContainerName], token);
        var observed = JsonNode.Parse(inspect.StandardOutput)!;
        var app = observed[0]!;
        app["Config"]!["Env"] = new JsonArray("ASPNETCORE_ENVIRONMENT=Production", "ASPNETCORE_URLS=http://+:8080",
            "HVO_KEY_PER_FILE_DIRECTORY=/run/hvo-secrets", $"HVO_SCRIPT_COMPANION={source.InstanceId:N}/{digest}");
        foreach (var field in new[] { "CapAdd", "Devices", "GroupAdd" })
            app["HostConfig"]![field] = null;
        var mounts = app["Mounts"]!.AsArray();
        foreach (var mount in mounts) mount!["Type"] = "bind";
        mounts.Add(new JsonObject { ["Type"] = "tmpfs", ["Destination"] = "/tmp" });
        foreach (var endpoint in new[] { "client", "ipc" })
            mounts.Add(new JsonObject
            {
                ["Type"] = "bind",
                ["Source"] = $"{ScriptPackage.DirectoryFor(source.InstanceId)}/{endpoint}",
                ["Destination"] = $"/run/hvo-script-{endpoint}",
                ["RW"] = false
            });
        ScriptDeployment.Verify(app.Deserialize<JsonElement>(), source.Paths, digest, source.Uid, source.Gid);

        // Only the retained selector drifts. The running application still has the original read-only binds.
        SafeFileSystem.WriteTextAtomic(files.ComposeFile, active.ComposeText.Replace(digest, new string('B', 64), StringComparison.Ordinal));
        var changed = await File.ReadAllTextAsync(files.ComposeFile, token);
        Assert.AreNotEqual(manifest.ComposeModelSha256, ComposeDeployment.ComputeSha256(changed));
        var docker = new ScriptedDocker((args, _) => args switch
        {
            ["info", ..] => info,
            ["compose", "version", "--short"] => ScriptedDocker.Ok("v2"),
            ["container", "inspect", var name] when name == files.ContainerName => ScriptedDocker.Ok(observed),
            ["compose", "--project-name", var project, "--env-file", var env, "--file", var path, "config"]
                when project == files.ProjectName && env == files.EnvironmentFile && path == files.ComposeFile => ScriptedDocker.Ok(changed),
            _ => null
        });
        var lifecycle = new FakeLifecycleClient();
        var before = FileSystemActivity.Snapshot(source.Root);
        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            source.Request(LifecycleOperationKind.Backup), docker, _ => lifecycle, _ => new FakeOwnerClient(source.ApplicationIdentity),
            source.Uid, source.Gid, token));

        Assert.AreEqual("The retained Compose model differs from the authenticated instance manifest.", failure.Message);
        Assert.IsFalse(failure.IsRefusal);
        Assert.IsTrue(docker.Called("container", "inspect", files.ContainerName));
        Assert.IsTrue(docker.Called("compose", "--project-name", files.ProjectName));
        Assert.IsFalse(docker.Called("container", "ls"));
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(0, lifecycle.ResumeCount);
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(source.Root), "Backup changed the source or vault");
    }

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloBackupPreservesScriptHistoryAndDetachesOnlyCopiedModels()
    {
        using var source = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var fixture = source.WithManifest(await WriteAttachedSiloModelsAsync(source));
        var token = CancellationToken.None;
        var paths = fixture.Paths;
        var store = CameraAgentStateSnapshot.StorePath(paths.StateRoot, CameraAgentStateLayout.AutomationStore);
        ExecuteSql(store, BaselineStateFixture.AutomationCountersSql);
        // The CLI snapshots opaque stores. Keep just the run fields needed to distinguish saved and queued work.
        ExecuteSql(store, """
            INSERT INTO automation_definitions(definition_id, name, enabled, task_kind, task_target, trigger_kind,
                trigger_interval, trigger_epoch_unix_ms, version, revision_sha256, updated_unix_ms, actor)
            VALUES ('sky', 'Sky', 1, 'CustomScript', 'twilight', 'Periodic', 60, 0, 3, hex(zeroblob(32)), 0, 'owner');
            CREATE TABLE automation_runs (sequence INTEGER PRIMARY KEY, definition_id TEXT, run_key TEXT UNIQUE, outcome TEXT);
            INSERT INTO automation_runs VALUES (1, 'sky', 'prior', 'Succeeded'), (2, 'sky', 'next', 'Queued');
            """);
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Manifest.Silo!.DataRoot, ".minio.sys", "format.json"), """{"format":"xl"}""");
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        // Start at the synthetic stopped cutoff. This writes the real snapshot, inventory and partial archive.
        var record = await WriteSiloFixturePartialAsync(fixture, vault, 50, token, rotated: true);
        var verify = new SiloCommandRequest(SiloCommandKind.VerifyBackup, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            Backup = record.Name,
            ReceiptSha256 = record.ReceiptSha256()
        };
        var stage = verify with { Kind = SiloCommandKind.StageRecovery, TargetDaemonId = "replacement" };
        var recovery = Path.Combine(paths.OperationsRoot, "recovery");
        var target = Path.Combine(recovery, record.OperationId.ToString("D"));
        var instance = Path.Combine(target, "instance");
        var original = FileSystemActivity.Snapshot(paths.InstanceRoot);
        var targetRunner = new FakeRunner(fixture.Manifest.DockerDaemon with { Id = stage.TargetDaemonId! });
        var info = await targetRunner.RunAsync("docker", ["info", "--format", "{{json .}}"], token);
        var originalInfo = await fixture.Runner.RunAsync("docker", ["info", "--format", "{{json .}}"], token);
        var inquiries = 0;
        var docker = new ScriptedDocker((args, _) =>
        {
            if (args is ["compose", "version", "--short"]) return ScriptedDocker.Ok("v2");
            if (args is not ["info", ..]) return null;
            if (++inquiries != 2) return info;
            var extracting = Directory.EnumerateDirectories(recovery, ".partial-*").Single();
            Assert.IsTrue(File.Exists(Path.Combine(extracting, "instance", "state", CameraAgentStateLayout.AutomationStore)));
            Assert.IsFalse(Directory.Exists(target));
            return originalInfo;
        });
        var factory = SiloCommands.DockerFactory;
        SiloCommands.DockerFactory = () => new DockerClient(docker);
        try
        {
            var partial = FileSystemActivity.Snapshot(vault.Root);
            var unsealed = await Assert.ThrowsExactlyAsync<InstallerException>(() => SiloCommands.ExecuteAsync(stage, token));
            Assert.IsTrue(unsealed.IsRefusal);
            Assert.AreEqual("The Silo backup receipt is absent or does not match its independent digest and instance.", unsealed.Message);
            Assert.IsFalse(Directory.Exists(target));
            FileSystemActivity.AssertUnchanged(partial, FileSystemActivity.Snapshot(vault.Root), "Staging changed an uncommitted archive");
            await vault.CommitAsync(record, token);
            var published = FileSystemActivity.Snapshot(vault.Root);
            var verified = await SiloCommands.ExecuteAsync(verify, token);
            Assert.AreEqual(record.ArchiveSha256, verified["archiveSha256"]!.GetValue<string>());
            Assert.AreEqual(record.ReceiptSha256(), verified["receiptSha256"]!.GetValue<string>());
            Assert.AreEqual(0, docker.Calls.Count);

            // A switch back to the source daemon after extraction must discard the partial stage.
            var drift = await Assert.ThrowsExactlyAsync<InstallerException>(() => SiloCommands.ExecuteAsync(stage, token));
            Assert.AreEqual("The local Docker daemon differs from the authorized recovery target.", drift.Message);
            Assert.AreEqual(2, inquiries);
            Assert.IsFalse(Directory.Exists(target));
            Assert.IsFalse(Directory.EnumerateFileSystemEntries(recovery).Any());

            var report = await SiloCommands.ExecuteAsync(stage, token);
            Assert.AreEqual("restoring", report["state"]!.GetValue<string>());
            Assert.AreEqual(stage.TargetDaemonId, report["targetDaemonId"]!.GetValue<string>());
            Assert.AreEqual(50L, report["highestCaptureSequence"]!.GetValue<long>());
            Assert.AreEqual(4, inquiries);
            foreach (var output in new[] { verified, report })
            {
                var json = output.ToJsonString();
                Assert.IsFalse(ScriptDeployment.HasAttachment(json));
                Assert.IsFalse(json.Contains(fixture.Manifest.ScriptCompanionSha256!, StringComparison.Ordinal));
                Assert.IsFalse(json.Contains("lifecycle-token", StringComparison.Ordinal));
                Assert.IsFalse(json.Contains("verification-token", StringComparison.Ordinal));
            }
            var staged = FileSystemActivity.Snapshot(target);
            var duplicate = await Assert.ThrowsExactlyAsync<InstallerException>(() => SiloCommands.ExecuteAsync(stage, token));
            Assert.IsTrue(duplicate.IsRefusal);
            Assert.AreEqual("This backup already has a recovery staging directory on the selected host.", duplicate.Message);
            Assert.IsTrue(docker.Calls.All(call => call.Arguments is ["info", ..] or ["compose", "version", "--short"]));
            Assert.AreEqual(target, Directory.EnumerateFileSystemEntries(recovery).Single());

            var archivePath = Path.Combine(vault.Root, record.Name);
            BackupArchiveManifest archive;
            await using (var stream = File.OpenRead(archivePath))
                archive = await BackupArchive.ReadAsync(stream, null, null, token);
            await CheckAttachedSiloInventoryAsync(fixture, archive, instance);
            await CheckSiloModelCopiesAsync(fixture, instance);
            FileSystemActivity.AssertUnchanged(staged, FileSystemActivity.Snapshot(target), "Replacement changed the stage");
            FileSystemActivity.AssertUnchanged(original, FileSystemActivity.Snapshot(paths.InstanceRoot), "Recovery changed the source");
            FileSystemActivity.AssertUnchanged(published, FileSystemActivity.Snapshot(vault.Root), "Recovery changed the vault");
            Assert.AreEqual(record.ArchiveSha256, await SafeFileSystem.ComputeSha256Async(archivePath, token));
        }
        finally
        {
            SiloCommands.DockerFactory = factory;
        }
    }

    private static async Task CheckAttachedSiloInventoryAsync(LifecycleFixture fixture, BackupArchiveManifest archive, string instance)
    {
        var token = CancellationToken.None;
        var paths = fixture.Paths;
        var saved = await CameraAgentStateSnapshot.VerifyAsync(paths, fixture.InstanceId, archive.StateSnapshot, token);
        var databases = saved.Databases.Where(static file => file.Present).ToArray();
        var stores = new HashSet<string>(StringComparer.Ordinal)
        {
            CameraAgentStateLayout.AutomationStore, "raw/journal/raw-ingress.db", "raw/.silo/publication-state.db"
        };
        CollectionAssert.AreEquivalent(stores.ToArray(), databases.Select(static file => file.RelativePath).ToArray());

        // Account for every payload by name and digest. The retained templates reference the external
        // service, but no files from that service may be included alongside the instance and its snapshot.
        var files = archive.Entries.Where(static item => item.Type == BackupArchiveEntry.FileType)
            .ToDictionary(static item => item.Path, static item => item.Sha256, StringComparer.Ordinal);
        var prefix = BackupInventory.SnapshotPrefix(archive.StateSnapshot);
        Assert.AreEqual(archive.StateSnapshot.ManifestSha256, files[prefix + "manifest.json"]);
        foreach (var database in databases)
            Assert.AreEqual(database.Sha256, files[prefix + database.SnapshotFile]);
        var ordinary = Directory.EnumerateFiles(paths.InstanceRoot, "*", SearchOption.AllDirectories)
            .Where(path => !stores.Contains(Path.GetRelativePath(paths.StateRoot, path))).ToArray();
        foreach (var path in ordinary)
        {
            var relative = Path.GetRelativePath(paths.InstanceRoot, path);
            var digest = files[BackupArchive.InstancePrefix + relative];
            Assert.AreEqual(digest, await SafeFileSystem.ComputeSha256Async(path, token));
            Assert.AreEqual(digest, await SafeFileSystem.ComputeSha256Async(Path.Combine(instance, relative), token));
        }
        Assert.AreEqual(ordinary.Length + databases.Length + 1, files.Count);

        var restored = CameraAgentStateSnapshot.StorePath(Path.Combine(instance, "state"), CameraAgentStateLayout.AutomationStore);
        Assert.AreEqual(databases.Single(static file => file.RelativePath == CameraAgentStateLayout.AutomationStore).Sha256,
            await SafeFileSystem.ComputeSha256Async(restored, token));
        Assert.AreEqual(1L, Scalar(restored, """
            SELECT COUNT(*) FROM automation_definitions WHERE definition_id = 'sky' AND enabled = 1 AND version = 3
                AND task_kind = 'CustomScript' AND task_target = 'twilight';
            """));
        Assert.AreEqual(2L, Scalar(restored, "SELECT COUNT(*) FROM automation_runs;"));
        Assert.AreEqual(2L, Scalar(restored, """
            SELECT COUNT(*) FROM automation_runs WHERE definition_id = 'sky' AND
                ((run_key = 'prior' AND outcome = 'Succeeded') OR (run_key = 'next' AND outcome = 'Queued'));
            """));
    }

    private static async Task CheckSiloModelCopiesAsync(LifecycleFixture fixture, string instance)
    {
        var token = CancellationToken.None;
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(Path.Combine(instance, "instance-manifest.json"), token,
            allowSiloLayout: true);
        Assert.AreEqual(fixture.Manifest.ScriptCompanionSha256, manifest.ScriptCompanionSha256);
        Assert.AreNotEqual(manifest.ComposeModelSha256, manifest.PreviousComposeModelSha256);
        await ScriptReplacement.VerifyModelsAsync(new DockerClient(fixture.Runner), instance, manifest, token);

        // Exercise just the attachment transformation on copies of the authenticated pairs. Only activation
        // can rebind a machine, clear the manifest selection and install the new capture pause.
        var copy = Path.Combine(fixture.Root, "model-copies");
        var archived = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string[] pairs =
        [
            ScriptReplacement.ComposeEntry, ScriptReplacement.EnvironmentEntry,
            ScriptReplacement.RollbackEntry, ScriptReplacement.RollbackEnvironmentEntry
        ];
        foreach (var key in pairs)
        {
            var relative = key[BackupArchive.InstancePrefix.Length..];
            var path = Path.Combine(instance, relative);
            archived.Add(key, await File.ReadAllBytesAsync(path, token));
            var destination = Path.Combine(copy, relative);
            SafeFileSystem.CreateOwnerDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(path, destination);
        }
        var plan = ScriptReplacement.Plan(archived, manifest.InstanceId, manifest.ScriptCompanionSha256, manifest.PreviousImage is not null);
        Assert.IsNotNull(plan);
        plan.Prepare(copy, static (environment, _) => environment).Invoke();
        await CheckAsync(ScriptReplacement.ComposeEntry, ScriptReplacement.EnvironmentEntry, previous: false);
        await CheckAsync(ScriptReplacement.RollbackEntry, ScriptReplacement.RollbackEnvironmentEntry, previous: true);

        async Task CheckAsync(string model, string environment, bool previous)
        {
            var expected = RenderSiloBackupModel(fixture, null, previous);
            var modelPath = Path.Combine(copy, model[BackupArchive.InstancePrefix.Length..]);
            var environmentPath = Path.Combine(copy, environment[BackupArchive.InstancePrefix.Length..]);
            Assert.AreEqual(expected.ComposeText, await File.ReadAllTextAsync(modelPath, token));
            Assert.AreEqual(expected.EnvironmentText, await File.ReadAllTextAsync(environmentPath, token));
        }
    }

    private static async Task<InstanceManifest> WriteAttachedSiloModelsAsync(LifecycleFixture source)
    {
        var token = CancellationToken.None;
        var digest = new string('A', 64);
        var active = RenderSiloBackupModel(source, digest, previous: false);
        var previous = RenderSiloBackupModel(source, digest, previous: true);
        var rollback = ScriptReplacement.RollbackFiles(source.Paths.InstanceRoot, active.Files);
        SafeFileSystem.WriteTextAtomic(active.Files.ComposeFile, active.ComposeText);
        SafeFileSystem.WriteTextAtomic(active.Files.EnvironmentFile, active.EnvironmentText);
        SafeFileSystem.WriteTextAtomic(rollback.ComposeFile, previous.ComposeText);
        SafeFileSystem.WriteTextAtomic(rollback.EnvironmentFile, previous.EnvironmentText);
        var manifest = source.Manifest with
        {
            ScriptCompanionSha256 = digest,
            ComposeModelSha256 = ComposeDeployment.ComputeSha256(active.ComposeText),
            Resources = CameraAgentContainerResources.Default,
            PreviousImage = source.Manifest.Image,
            PreviousComposeModelSha256 = ComposeDeployment.ComputeSha256(previous.ComposeText),
            Silo = source.Manifest.Silo! with { MarkerVersionId = "marker", FenceVersionId = "fence" }
        };
        var result = await CameraAgentLifecycleManager.ReadResultAsync(source.Paths.ResultPath, token, allowSiloLayout: true);
        await SafeFileSystem.WriteJsonAtomicAsync(source.Paths.ManifestPath, manifest, DeploymentJsonContext.Default.InstanceManifest, token);
        result = result with { ComposeModelSha256 = manifest.ComposeModelSha256, PasswordFile = active.Files.PasswordFile };
        await SafeFileSystem.WriteJsonAtomicAsync(source.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        return manifest;
    }

    private static ComposeRendering RenderSiloBackupModel(LifecycleFixture source, string? digest, bool previous)
    {
        var manifest = source.Manifest;
        var request = new InstallRequest
        {
            AllowTestProductRoot = true,
            ProductRoot = source.Root,
            InstanceId = source.InstanceId,
            FriendlyName = manifest.FriendlyName,
            OwnerEmail = manifest.OwnerEmail,
            Release = Path.Combine(source.Root, "release"),
            ScriptCompanionSha256 = digest
        };
        var silo = manifest.Silo!;
        var inputs = new SiloComposeInputs(silo.ImageId, "linux/" + manifest.DockerDaemon.Architecture, silo.DataRoot, silo.FirstBootPauseId);
        return ComposeDeployment.Render(request, source.Paths, source.InstanceId, source.ApplicationIdentity, source.Uid, source.Gid,
            manifest.Image.ImageId, manifest.Catalog.PackageVersion, Path.Combine(source.Paths.InstanceRoot, "owner-password"),
            "verification-token", "lifecycle-token", false,
            previous ? CameraAgentContainerResources.Resolve(3m, null) : CameraAgentContainerResources.Default, silo: inputs);
    }
}
