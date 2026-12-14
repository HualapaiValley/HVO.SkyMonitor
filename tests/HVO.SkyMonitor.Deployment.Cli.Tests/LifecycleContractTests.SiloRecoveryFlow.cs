using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("owner-password-change-required", false)]
    [DataRow("owner-ready", false)]
    [DataRow("owner-ready", true)]
    [DataRow("owner-password-change-required", true)]
    public Task SiloReplacementRetriesTheFenceAndResumesAfterTheRestoredCutoff(string liveOwnerState, bool beta1Result)
        => VerifySiloReplacementAsync(liveOwnerState, beta1Result);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloActivationRejectsUnsupportedArchivedOwnerStateBeforeMutation()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, unsupportedArchivedOwnerState: true);

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public Task SiloReplacementDetachesOnlyAuthenticatedScriptsBeforeStartingCapture(bool corruptAttachment, bool staleRollback)
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true,
            corruptAttachment: corruptAttachment, staleRollback: staleRollback);

    private static async Task VerifySiloReplacementAsync(string liveOwnerState, bool beta1Result, bool unsupportedArchivedOwnerState = false,
        bool withScripts = false, bool corruptAttachment = false, bool staleRollback = false,
        ScriptHistory? history = null)
    {
        using var original = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(original.Paths, original.InstanceId, architecture: original.Manifest.DockerDaemon.Architecture).Defaults();
        history?.PrepareCutoff(original.Paths);
        using var witness = new RecoveryWitnessDirectory();
        using var appProcess = Process.Start("sleep", "60")!;
        using var siloProcess = Process.Start("sleep", "60")!;
        var token = CancellationToken.None;
        var manifest = original.Manifest with { Silo = harness.Identity with { ImageId = harness.Platform.ConfigDigest } };
        using var fixture = original.WithManifest(manifest);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
        result = result with { PasswordFile = Path.Combine(fixture.Paths.InstanceRoot, "owner-password") };
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        await WriteSiloManifestAsync(fixture, manifest.Silo!);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json"), "{}");
        foreach (var source in CameraAgentStateLayout.WritableBindSources(fixture.Paths.StateRoot,
                     HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess))
            SafeFileSystem.CreateRuntimeDirectory(source.HostPath, fixture.Uid, fixture.Gid);
        var env = Path.Combine(fixture.Paths.ConfigRoot, "compose", "instance.env");
        await File.AppendAllTextAsync(env, $"""
            HVO_CONFIG_ROOT={fixture.Paths.ConfigRoot}
            HVO_STATE_ROOT={fixture.Paths.StateRoot}
            HVO_PASSWORD_FILE={result.PasswordFile}
            HVO_SILO_DATA_ROOT={harness.DataRoot}
            HVO_SILO_IMAGE={manifest.Silo!.ImageId}

            """, token);
        var volume = Directory.CreateDirectory(Path.Combine(harness.DataRoot, ".minio.sys"));
        await File.WriteAllTextAsync(Path.Combine(volume.FullName, "format.json"), """{"format":"xl"}""", token);
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var ownerVerifications = 0;
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity)
        {
            CurrentOwnerBootstrapState = liveOwnerState,
            InspectVerification = expectation =>
            {
                ownerVerifications++;
                Assert.AreEqual(result.OwnerEmail, expectation.OwnerEmail);
                Assert.AreEqual(result.OwnerBootstrapState, expectation.OwnerBootstrapState);
                Assert.IsTrue(expectation.AllowCompletedPasswordReplacement);
            }
        };
        if (beta1Result)
            await WriteBeta1ReplacementResultAsync(fixture);
        if (unsupportedArchivedOwnerState)
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result with { OwnerBootstrapState = "owner-unsupported" },
                DeploymentJsonContext.Default.InstallationResult, token);
        // Model a protected attachment at the backup cutoff. The live scripted daemon has no such mounts,
        // so return its independent configuration before exercising the ordinary retirement checks.
        var composePath = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var prior = withScripts ? await File.ReadAllTextAsync(composePath, token) : null;
        const string standardTemplate = "services:\n  cameraagent:\n    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n" +
            "    volumes:\n      - /fixture/catalog:/app/catalog:ro\n  silo:\n    image: fixture\n";
        var rollbackRoot = Path.Combine(fixture.Paths.DeploymentStateRoot, "rollback");
        var rollbackPath = Path.Combine(rollbackRoot, "previous-compose.yml");
        var rollbackEnv = Path.Combine(rollbackRoot, "previous.env");
        var previousCatalog = Path.Combine(fixture.Root, "catalogs", "previous-selection");
        const string rollbackTemplate = standardTemplate + "# earlier version\n";
        if (withScripts)
        {
            var digest = new string('C', 64);
            var attached = ScriptDeployment.Attach(standardTemplate, fixture.InstanceId, digest);
            SafeFileSystem.WriteTextAtomic(env, await File.ReadAllTextAsync(env, token));
            SafeFileSystem.WriteTextAtomic(composePath, corruptAttachment
                ? attached.Replace("/run/hvo-script-ipc", "/run/foreign", StringComparison.Ordinal) : attached);
            var previous = ScriptDeployment.Attach(rollbackTemplate, fixture.InstanceId, digest);
            SafeFileSystem.WriteTextAtomic(rollbackPath, previous);
            SafeFileSystem.WriteTextAtomic(rollbackEnv, CameraAgentLifecycleManager.ReplaceEnvironmentValue(
                await File.ReadAllTextAsync(env, token), "HVO_CATALOG_ROOT", previousCatalog));
            var archived = manifest with
            {
                ScriptCompanionSha256 = digest,
                ComposeModelSha256 = ComposeDeployment.ComputeSha256(attached),
                PreviousImage = manifest.Image,
                PreviousComposeModelSha256 = staleRollback ? new string('0', 64) : ComposeDeployment.ComputeSha256(previous)
            };
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, archived,
                DeploymentJsonContext.Default.InstanceManifest, token);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result with { ComposeModelSha256 = archived.ComposeModelSha256 },
                DeploymentJsonContext.Default.InstallationResult, token);
        }
        var backup = await SealSiloFixtureAsync(fixture, vault, 50, token, rotated: true);
        if (withScripts)
        {
            SafeFileSystem.WriteTextAtomic(composePath, prior!);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, manifest,
                DeploymentJsonContext.Default.InstanceManifest, token);
        }
        // Keep the unsupported state confined to the archive so retirement can verify the live installation.
        if (unsupportedArchivedOwnerState)
            await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = CameraAgentStateLayout.RawIngressDatabasePath(fixture.Paths.StateRoot),
            Pooling = false
        }.ToString()))
        {
            await raw.OpenAsync(token);
            using var admit = raw.CreateCommand();
            admit.CommandText = "INSERT INTO raw_captures VALUES (1, 51)";
            await admit.ExecuteNonQueryAsync(token);
        }
        var request = new SiloCommandRequest(SiloCommandKind.RetirePrimary, fixture.InstanceId, fixture.Root, Json: true)
        {
            AllowTestProductRoot = true,
            Backup = backup.Name,
            ReceiptSha256 = backup.ReceiptSha256(),
            TargetDaemonId = manifest.DockerDaemon.Id,
            WitnessDirectory = witness.Path
        };
        var sourceExists = true;
        var storageExists = true;
        var activating = false;
        var interrupted = false;
        var fencesWritten = 0;
        var openings = 0;
        var stage = Path.Combine(fixture.Paths.OperationsRoot, "recovery", backup.OperationId.ToString("D"));
        var lifecycle = new FakeLifecycleClient();
        Guid pauseId = default;
        using var camera = new FirstBootCamera(() => pauseId);
        const string newWriter = "NEWWRITERKEY00000001";
        const string newSecret = "replacementWriterSecret0000000000000";
        harness.CameraAgentImageId = manifest.Image.ImageId;
        fixture.Runner.ConfigureRuntime(fixture.Paths, manifest.Image.ImmutableReference, manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var runner = new ScriptedDocker(Answer);
        var docker = new DockerClient(runner);
        try
        {
            if (history is not null)
            {
                await history.IssueAfterCutoffAsync(fixture, vault, backup);
                if (history.InvalidRevision)
                {
                    var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                        CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle));
                    Assert.IsTrue(refusal.IsRefusal);
                    Assert.AreEqual("A surviving identity counter store could not be read. The source writer stays fenced.", refusal.Message);
                    Assert.AreEqual(1, lifecycle.PauseCount);
                    Assert.AreEqual(0, lifecycle.ResumeCount);
                    Assert.IsFalse(sourceExists);
                    Assert.IsTrue(storageExists);
                    await history.CheckStoppedRetirementAsync(fixture.Paths, backup);
                    return;
                }
            }
            var retired = await CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle);
            Assert.AreEqual("retired", (string?)retired["state"]);
            Assert.AreEqual(1L, (long?)retired["admissionsAfterCutoff"]);
            Assert.IsFalse(sourceExists);
            Assert.IsFalse(storageExists);
            Assert.AreEqual(1, lifecycle.PauseCount);
            var retirement = (string)retired["retirementDirectory"]!;
            var repeat = await CameraAgentLifecycleManager.RetireSiloPrimaryAsync(request, docker, token, _ => lifecycle);
            Assert.AreEqual((string?)retired["retirementSha256"], (string?)repeat["retirementSha256"]);
            Directory.Move(fixture.Paths.InstanceRoot, Path.Combine(fixture.Root, "former-instance"));
            await CameraAgentLifecycleManager.StageSiloRecoveryAsync(request with { Kind = SiloCommandKind.StageRecovery }, docker, token);
            activating = true;
            var activation = request with
            {
                Kind = SiloCommandKind.ActivateRecovery,
                RetirementDirectory = retirement,
                RetirementSha256 = (string?)retired["retirementSha256"]
            };
            if (history is not null)
            {
                activation = activation with { RetirementDirectory = await history.TransferAsync(retirement, stage) };
                if (history.DamagedTransfer)
                {
                    var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                    Assert.IsTrue(refusal.IsRefusal);
                    Assert.AreEqual("The surviving file failed its retirement digest.", refusal.Message);
                    Assert.IsFalse(sourceExists);
                    Assert.AreEqual(0, openings);
                    Assert.AreEqual(0, fencesWritten);
                    Assert.AreEqual(0, ownerVerifications);
                    await CheckDetachedModelsAsync();
                    await history.CheckStoppedActivationAsync(fixture, stage);
                    return;
                }
            }
            if (corruptAttachment || staleRollback)
            {
                var before = FileSystemActivity.Snapshot(fixture.Root);
                var refused = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                Assert.IsTrue(refused.IsRefusal);
                Assert.Contains("script attachment", refused.Message, StringComparison.Ordinal);
                Assert.AreEqual(0, openings);
                Assert.AreEqual(0, fencesWritten);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root),
                    "A foreign attachment must leave the entire staged recovery untouched.");
                return;
            }
            if (unsupportedArchivedOwnerState)
            {
                var before = FileSystemActivity.Snapshot(fixture.Root);
                var dockerCalls = runner.Calls.Count;
                var invalidOwnerState = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
                Assert.IsTrue(invalidOwnerState.IsRefusal);
                Assert.AreEqual("The retained installation result has an unsupported owner bootstrap state.", invalidOwnerState.Message);
                Assert.AreEqual(dockerCalls, runner.Calls.Count);
                Assert.AreEqual(0, openings);
                Assert.AreEqual(0, fencesWritten);
                FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root),
                    "An unsupported archived owner state must leave the staged replacement untouched");
                return;
            }
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(ActivateAsync);
            Assert.AreEqual(1, openings);
            Assert.AreEqual(1, fencesWritten);
            Assert.IsFalse(sourceExists);
            if (history is not null)
            {
                await CheckDetachedModelsAsync();
                await history.CheckInterruptedCarryAsync(fixture.Paths, stage);
            }
            owner.RejectNextVerification = true;
            var failure = await Assert.ThrowsExactlyAsync<InstallerException>(ActivateAsync);
            StringAssert.Contains(failure.Message, "simulated candidate verification failure", StringComparison.Ordinal);
            Assert.IsFalse(File.Exists(Path.Combine(stage, "activation-result.json")));
            Assert.AreEqual(InstallationStatus.Running, (await CameraAgentInstaller.ReadStateAsync(fixture.Paths.StatePath, token))!.Status);
            if (history is not null)
            {
                await CheckDetachedModelsAsync();
                await history.CheckRetryAsync(fixture);
            }
            var report = await ActivateAsync();
            Assert.AreEqual("resume-ready", (string?)report["state"]);
            Assert.IsTrue((bool)report["admissionPaused"]!);
            Assert.AreEqual(2, (int?)report["writerGeneration"]);
            Assert.AreEqual(1, openings);
            Assert.AreEqual(1, fencesWritten);
            var completed = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
            if (withScripts)
            {
                Assert.IsNull(completed.ScriptCompanionSha256);
                Assert.AreEqual(standardTemplate, await File.ReadAllTextAsync(composePath, token));
                Assert.AreEqual(rollbackTemplate, await File.ReadAllTextAsync(rollbackPath, token));
                Assert.Contains("HVO_CATALOG_ROOT=" + previousCatalog, await File.ReadAllTextAsync(rollbackEnv, token),
                    StringComparison.Ordinal);
                Assert.AreEqual(ComposeDeployment.ComputeSha256(rollbackTemplate), completed.PreviousComposeModelSha256);
                Assert.AreEqual(manifest.Image, completed.PreviousImage);
                Assert.DoesNotContain(new string('C', 64), await File.ReadAllTextAsync(fixture.Paths.ManifestPath, token),
                    StringComparison.Ordinal);
            }
            Assert.AreEqual(harness.Platform.ManifestDigest, completed.Silo!.ImageId);
            Assert.AreEqual("new-fence", completed.Silo.FenceVersionId);
            StringAssert.Contains(await File.ReadAllTextAsync(env, token), "HVO_SILO_IMAGE=" + harness.Platform.ManifestDigest, StringComparison.Ordinal);
            Assert.AreEqual((string?)report["state"], (string?)(await ActivateAsync())["state"]);
            Assert.AreEqual(2, ownerVerifications, "Activation must verify the restored owner again before recording completion.");

            var restoredResult = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: true);
            CameraAgentLifecycleManager.EnsureCorrelated(fixture.Paths, fixture.InstanceId, completed, restoredResult, allowTransactionalDrift: false);
            Assert.AreEqual(result.OwnerBootstrapState, restoredResult.OwnerBootstrapState);
            using var retainedJson = JsonDocument.Parse(await File.ReadAllBytesAsync(fixture.Paths.ResultPath, token));
            Assert.AreEqual(result.OwnerBootstrapState, retainedJson.RootElement.GetProperty("ownerBootstrapState").GetString());
            var journal = await CameraAgentInstaller.ReadStateAsync(fixture.Paths.StatePath, token);
            Assert.IsNotNull(journal);
            Assert.AreEqual(restoredResult.InstallationId, journal.InstallationId);
            Assert.AreEqual(restoredResult.InstanceId, journal.InstanceId);
            Assert.AreEqual(InstallationStatus.Completed, journal.Status);
            Assert.AreEqual(InstallationPhase.Completed, journal.Phase);

            var cutoff = backup.Silo!;
            using var raw = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = CameraAgentStateLayout.RawIngressDatabasePath(fixture.Paths.StateRoot),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await raw.OpenAsync(token);
            using var read = raw.CreateCommand();
            read.CommandText = "SELECT MAX(capture_sequence) FROM raw_captures";
            Assert.AreEqual(cutoff.HighestCaptureSequence, (long?)await read.ExecuteScalarAsync(token));
            const long replacementCaptureSequence = 2L << 40;
            Assert.IsFalse(await TryAdmitFromScriptedCameraAsync(), "Replacement activation must leave capture held.");

            if (history is not null)
            {
                await history.CheckRetryAsync(fixture);
                Assert.AreEqual(1, openings);
                Assert.AreEqual(1, fencesWritten);
                Assert.AreEqual(1, lifecycle.PauseCount);
                Assert.AreEqual(0, lifecycle.ResumeCount);
                await CheckDetachedModelsAsync();
                var replayed = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, token, allowSiloLayout: true);
                Assert.IsNull(replayed.ScriptCompanionSha256);
            }
            var (exitCode, output, error) = await FirstResumeCliAsync(fixture, docker, camera);
            Assert.AreEqual((int)InstallerExitCode.Done, exitCode, error);
            Assert.AreEqual("resumed", (string?)JsonNode.Parse(output)!["outcome"]);
            Assert.IsTrue(await TryAdmitFromScriptedCameraAsync());
            Assert.IsTrue((long?)await read.ExecuteScalarAsync(token) > cutoff.HighestCaptureSequence);
            read.CommandText = "SELECT durable_ingress_unix_ms FROM raw_captures ORDER BY capture_sequence DESC LIMIT 1";
            Assert.IsTrue((long?)await read.ExecuteScalarAsync(token) > cutoff.CutoffUtc.ToUnixTimeMilliseconds());

            Task<JsonObject> ActivateAsync() => CameraAgentLifecycleManager.ActivateSiloRecoveryAsync(activation, docker, token,
                _ => owner, url => new SiloFirstBootClient(url, camera), (paths, catalog) =>
                {
                    Assert.AreEqual(fixture.Paths.CatalogRoot, paths.CatalogRoot);
                    Assert.AreEqual(manifest.Catalog, catalog);
                });

            async Task CheckDetachedModelsAsync()
            {
                Assert.AreEqual(standardTemplate, await File.ReadAllTextAsync(composePath, token));
                Assert.AreEqual(rollbackTemplate, await File.ReadAllTextAsync(rollbackPath, token));
            }

            async Task<bool> TryAdmitFromScriptedCameraAsync()
            {
                if (camera.State != "running") return false;
                using var admit = raw.CreateCommand();
                admit.CommandText = "INSERT INTO raw_captures VALUES ($admitted, $sequence)";
                admit.Parameters.AddWithValue("$admitted", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                admit.Parameters.AddWithValue("$sequence", replacementCaptureSequence);
                return await admit.ExecuteNonQueryAsync(token) == 1;
            }
        }
        finally
        {
            Stop(appProcess);
            Stop(siloProcess);
        }

        ProcessResult? Answer(IReadOnlyList<string> args, string? input)
        {
            if (args is ["image", "inspect", var id] && id == harness.Platform.ConfigDigest)
                return ScriptedDocker.NoSuch("image", id);
            if (args is ["image", "inspect", var child] && child == harness.Platform.ManifestDigest)
                return ScriptedDocker.Ok(JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        Id = child, Os = "linux", Architecture = harness.Platform.Architecture, Descriptor = new { digest = child },
                        Config = new { Labels = new Dictionary<string, string>
                        {
                            ["org.opencontainers.image.version"] = SiloImagePin.Release,
                            ["org.opencontainers.image.revision"] = SiloImagePin.SourceRevision,
                            ["org.opencontainers.image.licenses"] = SiloImagePin.License
                        } }
                    }
                }));
            if (args is ["container", "ls", "--all", "--quiet", ..])
                return ScriptedDocker.Ok((storageExists ? harness.SiloId + "\n" : "") + (sourceExists ? harness.CameraAgentId + "\n" : ""));
            if (args is ["container", "stop", "--timeout", "30", var stop])
            {
                Stop(stop == harness.CameraAgentId ? appProcess : siloProcess);
                return ScriptedDocker.Ok(stop);
            }
            if (args is ["container", "rm", var remove])
            {
                if (remove == harness.CameraAgentId)
                {
                    sourceExists = false;
                    harness.CameraAgentExists = false;
                    harness.NetworkMembers.Remove(harness.CameraAgentId);
                }
                else
                {
                    storageExists = false;
                }
                return ScriptedDocker.Ok(remove);
            }
            if (args is ["container", "inspect", var name] && (name == harness.SiloId || name == harness.SiloName))
            {
                if (!storageExists) return ScriptedDocker.NoSuch("container", name);
                var row = harness.SiloContainer();
                SetProcess(row, activating ? null : siloProcess);
                return ScriptedDocker.Ok(new JsonArray(row));
            }
            if (args is ["container", "inspect", var appName] && (appName == harness.CameraAgentId || appName == harness.Project))
            {
                if (!sourceExists) return ScriptedDocker.NoSuch("container", appName);
                var row = harness.CameraAgentContainer();
                SetProcess(row, activating ? null : appProcess);
                if (activating)
                {
                    var observed = fixture.Runner.RunAsync("docker", args, token).GetAwaiter().GetResult();
                    var app = JsonNode.Parse(observed.StandardOutput)![0]!;
                    foreach (var mount in app["Mounts"]!.AsArray())
                    {
                        if ((string?)mount!["Destination"] == SiloRuntimeProfile.CameraAgentSettingsMount) continue;
                        var bind = mount.DeepClone();
                        bind["Type"] = "bind";
                        row["Mounts"]!.AsArray().Add(bind);
                    }
                    row["Config"]!["User"] = app["Config"]!["User"]!.DeepClone();
                    row["HostConfig"] = app["HostConfig"]!.DeepClone();
                }
                return ScriptedDocker.Ok(new JsonArray(row));
            }
            if (args is ["compose", ..] && args.Contains("up", StringComparer.Ordinal))
            {
                if (args[^1] == "silo")
                {
                    storageExists = true;
                    harness.SiloImage = harness.Platform.ManifestDigest;
                }
                else
                {
                    sourceExists = true;
                    harness.CameraAgentExists = true;
                    harness.NetworkMembers.Add(harness.CameraAgentId);
                    fixture.Runner.Reboot(manifest.Image.ImageId, wasRunning: true);
                }
                return ScriptedDocker.Ok("");
            }
            if (args is ["compose", ..] && args.Contains("--hvo-open-recovery-generation", StringComparer.Ordinal))
            {
                openings++;
                return ScriptedDocker.Ok($$"""{"outcome":"opened","generation":2,"authoritySha256":"{{new string('c', 64)}}"}""");
            }
            if (args is ["compose", ..] && args.Contains("--hvo-initialize-first-boot-state", StringComparer.Ordinal))
            {
                if (!interrupted)
                {
                    interrupted = true;
                    throw new OperationCanceledException("Lost activation immediately after advancing the fence.");
                }
                pauseId = Guid.Parse(File.ReadAllText(Path.Combine(fixture.Paths.ConfigRoot, "secrets", "CameraAgent__FirstBootPause__Id")));
                return ScriptedDocker.Ok($$"""{"outcome":"seeded","id":"{{pauseId:D}}","inForce":true}""");
            }
            if (args is ["exec", "--interactive", _, "bash", "-s"] && input is not null)
                return Store(input);
            if (args is ["compose", ..] or ["image", "inspect", ..] or ["info", ..] and not ["info", "--format", "{{.DockerRootDir}}"])
                return fixture.Runner.RunAsync("docker", args, token).GetAwaiter().GetResult();
            return harness.Answer(args, input);
        }

        ProcessResult Store(string script)
        {
            if (script.Contains("replication-rules", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"replication-rules","rules":"{{B64("""{"config":{"Rules":null}}""")}}"}""");
            if (script.Contains("hvo-bootstrap: apply", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"created","accessKey":"{{newWriter}}","secretKey":"{{newSecret}}"}""");
            if (script.Contains("hvo-bootstrap: inventory", StringComparison.Ordinal))
            {
                var buckets = B64($$"""{"status":"success","type":"folder","key":"{{harness.Bucket}}/"}""");
                var versioning = B64("""{"status":"success","versioning":{"status":"Enabled"}}""");
                var keys = B64(activating || !sourceExists
                    ? """{"status":"success","svcaccs":[]}"""
                    : $$"""{"status":"success","svcaccs":[{"accessKey":"{{SiloHarness.Access}}","impliedPolicy":false}]}""");
                return ScriptedDocker.Ok($$"""{"outcome":"inventory","buckets":"{{buckets}}","objects":"","versioning":"{{versioning}}","keys":"{{keys}}"}""");
            }
            if (script.Contains("writer-revocation-failed", StringComparison.Ordinal))
                return ScriptedDocker.Ok("""{"outcome":"revoked"}""");
            if (script.Contains("HVO_EXACT_VERSIONS", StringComparison.Ordinal))
                return ScriptedDocker.Ok(string.Join('\n', backup.Silo!.HeadSha256, new string('d', 64), backup.Silo.FenceSha256, manifest.Silo.MarkerSha256));
            if (script.Contains("head -c 16777217", StringComparison.Ordinal))
                return ScriptedDocker.Ok("""
                    {"status":"success","type":"file","key":"j/g000001/000000000004.json","versionId":"head","size":100}
                    {"status":"success","type":"file","key":"meta/fence.json","versionId":"aaa-old-fence","size":150}
                    {"status":"success","type":"file","key":"meta/fence.json","versionId":"fence","size":150}
                    {"status":"success","type":"file","key":"meta/namespace.json","versionId":"marker","size":160}
                    """.Replace("meta/namespace.json", CameraAgentSiloBinding.MarkerKey, StringComparison.Ordinal));
            if (script.Contains("current-fence", StringComparison.Ordinal))
                return ScriptedDocker.Ok($$"""{"outcome":"current-fence","versionId":"fence","sha256":"{{backup.Silo!.FenceSha256}}"}""");
            StringAssert.Contains(script, $"[ \"$version\" = 'fence' ] && [ \"${{hash%% *}}\" = '{backup.Silo!.FenceSha256}' ]", StringComparison.Ordinal);
            if (fencesWritten == 0)
            {
                fencesWritten++;
                harness.LiveAccess = newWriter;
                harness.LiveSecret = newSecret;
                using var intent = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage, "activation.json")));
                harness.Fence = SiloRuntimeProfile.Fence(fixture.InstanceId, newWriter,
                    intent.RootElement.GetProperty("startedUtc").GetDateTimeOffset(), 2);
                harness.Identity = harness.Identity with { FenceVersionId = "new-fence" };
            }
            return ScriptedDocker.Ok($$"""{"outcome":"fenced","versionId":"new-fence","sha256":"{{SiloHarness.Sha(harness.Fence)}}"}""");
        }

        static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        static void SetProcess(JsonObject row, Process? process)
        {
            if (process is null) return;
            row["State"]!["Running"] = !process.HasExited;
            row["State"]!["Pid"] = process.HasExited ? 0 : process.Id;
        }
        static void Stop(Process process)
        {
            if (process.HasExited) return;
            process.Kill();
            process.WaitForExit();
        }
    }

    private sealed class RecoveryWitnessDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("hvo-witness-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
