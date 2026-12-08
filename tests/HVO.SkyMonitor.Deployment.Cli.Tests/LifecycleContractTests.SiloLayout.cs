using System.Text.Json;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// Admission and lifecycle operations on a Silo instance through the real lifecycle manager.
/// </summary>
public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task SiloReinstall_ResumesOnlyTheLatestOwnedPause(bool superseded, bool resumeRetry)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var uninstallId = await UninstallSiloWithOwnedPauseAsync(fixture, lifecycle);
        if (superseded)
            ExecuteSql(RawIngressPath(fixture.Paths), $"""
                INSERT INTO capture_control_commands
                  (idempotency_key, target_state, actor, payload_sha256, status, result_state, result_version, changed,
                   requested_unix_ms, completed_unix_ms)
                VALUES ('operator-pause', 'paused', 'operator', '{new string('0', 64)}', 'completed', 'paused', 42, 0, 3, 3);
                """);

        var reinstall = fixture.Request(LifecycleOperationKind.Reinstall);
        if (resumeRetry)
        {
            lifecycle.RejectNextResume = true;
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => RunSiloLifecycleAsync(fixture, lifecycle, reinstall));
            reinstall = reinstall with { Resume = true };
        }
        var installed = await RunSiloLifecycleAsync(fixture, lifecycle, reinstall);
        Assert.AreEqual("completed", installed.Outcome);
        Assert.AreEqual(InstanceLifecycleCondition.Installed, installed.LifecycleCondition);
        Assert.AreEqual(1, lifecycle.PauseCount, "Reinstall should preserve the current pause command.");
        Assert.AreEqual(superseded ? 0 : resumeRetry ? 2 : 1, lifecycle.ResumeCount);
        Assert.AreEqual(superseded ? null : uninstallId, lifecycle.LastResumeOwner);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloReinstall_InitializationPreservesAndResumesUninstallOwnedPause()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var uninstallId = await UninstallSiloWithOwnedPauseAsync(fixture, lifecycle);
        var pausesBeforeReinstall = lifecycle.PauseCount;
        lifecycle.ContinuityReads.Enqueue(lifecycle.RecoveryContinuity with { CaptureState = "Initializing", CaptureInitialized = false });

        var installed = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Reinstall));

        Assert.AreEqual("completed", installed.Outcome);
        Assert.AreEqual(pausesBeforeReinstall, lifecycle.PauseCount, "Reinstall must issue zero pause commands.");
        Assert.AreEqual(1, lifecycle.ConfirmCount);
        Assert.AreEqual(1, lifecycle.ResumeCount);
        Assert.AreEqual(uninstallId, lifecycle.LastResumeOwner);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SiloUninstall_ConfirmsOperatorPauseAndReinstallLeavesItPaused(bool initializing)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var lifecycle = ConfigureSiloLifecycle(fixture);
        SeedSiloPause(fixture, "operator-pause", "operator", 42);
        if (initializing)
            lifecycle.ContinuityReads.Enqueue(lifecycle.RecoveryContinuity with { CaptureState = "Unavailable", CaptureInitialized = false });

        var uninstalled = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Uninstall));

        Assert.AreEqual(InstanceLifecycleCondition.Uninstalled, uninstalled.LifecycleCondition);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(1, lifecycle.ConfirmCount);

        var installed = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Reinstall));

        Assert.AreEqual("completed", installed.Outcome);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(2, lifecycle.ConfirmCount);
        Assert.AreEqual(0, lifecycle.ResumeCount);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloReinstall_PreservesFirstBootPauseAndFirstResumeRemainsAvailable()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        harness.CameraAgentImageId = fixture.Manifest.Image.ImageId;
        await WriteSiloManifestAsync(fixture, harness.Identity);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        var pauseId = harness.Identity.FirstBootPauseId;
        var lifecycle = ConfigureSiloLifecycle(fixture);
        lifecycle.ConfirmedCaptureVersion = 1;
        lifecycle.RecoveryContinuity = lifecycle.RecoveryContinuity with { CaptureVersion = 1 };
        SeedSiloPause(fixture, $"installer:first-boot:{pauseId:D}:pause", $"installer-first-boot:{pauseId:D}", 1);

        var uninstalled = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Uninstall));

        Assert.AreEqual(InstanceLifecycleCondition.Uninstalled, uninstalled.LifecycleCondition);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(1, lifecycle.ConfirmCount);
        await SiloInstallation.VerifyPersistedFirstBootPauseAsync(fixture.Paths.StateRoot, pauseId, requireInForce: true, CancellationToken.None);

        var installed = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Reinstall));

        Assert.AreEqual("completed", installed.Outcome);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(2, lifecycle.ConfirmCount);
        Assert.AreEqual(0, lifecycle.ResumeCount);
        await SiloInstallation.VerifyPersistedFirstBootPauseAsync(fixture.Paths.StateRoot, pauseId, requireInForce: true, CancellationToken.None);

        using var camera = new FirstBootCamera(pauseId);
        var (outcome, failure, _, _) = await FirstResumeAsync(fixture, harness, camera);

        Assert.IsNull(failure, failure?.Message);
        Assert.AreEqual("resumed", outcome!["outcome"]!.GetValue<string>());
        Assert.AreEqual(1L, camera.ResumedFromVersion);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloReinstall_RetryAfterAppliedResumeWithLostAcknowledgementDoesNotResumeAgain()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var lifecycle = ConfigureSiloLifecycle(fixture);
        var uninstallId = await UninstallSiloWithOwnedPauseAsync(fixture, lifecycle);
        var reinstall = fixture.Request(LifecycleOperationKind.Reinstall);
        lifecycle.LoseNextAppliedResumeAcknowledgement = true;

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => RunSiloLifecycleAsync(fixture, lifecycle, reinstall));

        Assert.AreEqual("Running", lifecycle.RecoveryContinuity.CaptureState);
        Assert.AreEqual(1, lifecycle.ResumeCount);
        Assert.AreEqual(uninstallId, lifecycle.LastResumeOwner);

        var installed = await RunSiloLifecycleAsync(fixture, lifecycle, reinstall with { Resume = true });

        Assert.AreEqual("completed", installed.Outcome);
        Assert.AreEqual(InstanceLifecycleCondition.Installed, installed.LifecycleCondition);
        Assert.AreEqual(1, lifecycle.ResumeCount);
    }

    [TestMethod]
    public async Task SiloCaptureInitialization_FailsAtDrainDeadlineWhileStillInitializing()
    {
        var lifecycle = new FakeLifecycleClient();
        lifecycle.RecoveryContinuity = lifecycle.RecoveryContinuity with { CaptureState = "Initializing", CaptureInitialized = false };
        var budgets = LifecycleBudgets.Default with { DrainDeadline = TimeSpan.FromMilliseconds(100) };

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ReadInitializedSiloCaptureAsync(
            lifecycle, "lifecycle-token", budgets, CancellationToken.None));

        StringAssert.Contains(failure.Message, "did not initialize before the lifecycle drain deadline", StringComparison.Ordinal);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(0, lifecycle.ConfirmCount);
    }

    private static FakeLifecycleClient ConfigureSiloLifecycle(LifecycleFixture fixture)
    {
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId, fixture.Uid, fixture.Gid);
        var lifecycle = new FakeLifecycleClient();
        lifecycle.RecoveryContinuity = lifecycle.RecoveryContinuity with { CaptureVersion = 42 };
        return lifecycle;
    }

    private static async Task<Guid> UninstallSiloWithOwnedPauseAsync(LifecycleFixture fixture, FakeLifecycleClient lifecycle)
    {
        lifecycle.RecoveryContinuity = lifecycle.RecoveryContinuity with { CaptureState = "Running" };
        var uninstalled = await RunSiloLifecycleAsync(fixture, lifecycle, fixture.Request(LifecycleOperationKind.Uninstall));
        lifecycle.RecoveryContinuity = lifecycle.RecoveryContinuity with { CaptureState = "Paused" };
        var uninstallId = uninstalled.OperationId!.Value;
        SeedSiloPause(fixture, "uninstall-pause", $"installer-lifecycle:{uninstallId:D}", 42);
        return uninstallId;
    }

    private static void SeedSiloPause(LifecycleFixture fixture, string key, string actor, long version)
        => RecordChangedPause(fixture.Paths, key, actor, version);

    private static void RecordChangedPause(
        InstallationPaths paths, string key, string actor, long version, string? reason = null, long? expectedVersion = null)
        => ExecuteSql(RawIngressPath(paths), FormattableString.Invariant($"""
            UPDATE capture_control_state SET state = 'paused', version = {version} WHERE state_key = 1;
            INSERT INTO capture_control_commands
              (idempotency_key, target_state, expected_version, actor, reason, payload_sha256, status, result_state, result_version,
               changed, requested_unix_ms, completed_unix_ms)
            VALUES ('{key}', 'paused', {expectedVersion ?? version - 1}, '{actor}', '{reason}', '{new string('0', 64)}', 'completed', 'paused', {version}, 1, 1, 2);
            """));

    private static Task<LifecycleResult> RunSiloLifecycleAsync(
        LifecycleFixture fixture, FakeLifecycleClient lifecycle, LifecycleRequest request)
        => CameraAgentLifecycleManager.ExecuteAsync(request, fixture.Runner, _ => lifecycle,
            _ => new FakeOwnerClient(fixture.ApplicationIdentity), fixture.Uid, fixture.Gid, CancellationToken.None);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloLayout_TwoBaselineBuildsUpgradeReinstallAndRollBackWithoutRewindingStore()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var composePath = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var originalCompose = await File.ReadAllTextAsync(composePath);
        var model = originalCompose + SiloRuntimeProfile.ComposeService + "\n";
        await File.WriteAllTextAsync(composePath, model);
        var manifest = fixture.Manifest with { ComposeModelSha256 = ComposeDeployment.ComputeSha256(model) };
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, manifest,
            DeploymentJsonContext.Default.InstanceManifest, CancellationToken.None);
        var install = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, CancellationToken.None, allowSiloLayout: true);
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, install with { ComposeModelSha256 = manifest.ComposeModelSha256 },
            DeploymentJsonContext.Default.InstallationResult, CancellationToken.None);
        Directory.CreateDirectory(manifest.Silo!.DataRoot);
        var payload = Path.Combine(manifest.Silo.DataRoot, "sample");
        await File.WriteAllTextAsync(payload, "initial");
        var lifecycle = new FakeLifecycleClient();

        var upgraded = await RunAsync(UpgradeRequest(fixture));
        Assert.AreEqual(CandidateImageId, upgraded.Image!.ImageId);
        await File.AppendAllTextAsync(payload, "-after-upgrade");
        Assert.AreEqual(InstanceLifecycleCondition.Uninstalled, (await RunAsync(fixture.Request(LifecycleOperationKind.Uninstall))).LifecycleCondition);
        Assert.AreEqual(CandidateImageId, (await RunAsync(fixture.Request(LifecycleOperationKind.Reinstall))).Image!.ImageId);
        var rollback = await RunAsync(fixture.Request(LifecycleOperationKind.Rollback));

        Assert.AreEqual("completed", rollback.Outcome);
        Assert.AreEqual(manifest.Image, rollback.Image);
        Assert.AreEqual("initial-after-upgrade", await File.ReadAllTextAsync(payload));
        var settled = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
        Assert.AreEqual(manifest.Silo, settled.Silo);
        StringAssert.Contains(await File.ReadAllTextAsync(composePath), SiloRuntimeProfile.ComposeService, StringComparison.Ordinal);

        Task<LifecycleResult> RunAsync(LifecycleRequest request) => CameraAgentLifecycleManager.ExecuteAsync(
            request, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, CancellationToken.None);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("cameraagent-state-v2", false)]
    [DataRow("foreign-state-v9", false)]
    [DataRow(null, false)]
    [DataRow(SiloRuntimeProfile.StateContract, true)]
    public async Task PreflightAndLifecycleRefuseOtherContractsAndPreBaselineSiloBeforeMutation(string? contract, bool preBaselineSilo)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Uninstalled);
        var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(fixture.Paths.ManifestPath))!;
        document["stateContract"] = contract;
        if (preBaselineSilo)
        {
            // The old Silo manifest already names the store binding. Only the baseline
            // manifest and image identity identify a new-contract lifecycle installation.
            document["schemaVersion"] = 1;
            document["image"]!.AsObject().Remove("stateContract");
        }
        await File.WriteAllTextAsync(fixture.Paths.ManifestPath, document.ToJsonString());
        var before = FileSystemActivity.Snapshot(fixture.Root);
        var preflight = new CameraAgentStatePreflightRequest(fixture.InstanceId, fixture.Root, null, Json: true)
        {
            AllowTestProductRoot = true
        };

        await RefusedAsync(() => CameraAgentStatePreflightManager.ExecuteAsync(preflight, fixture.Runner, CancellationToken.None));
        await RefusedAsync(() => CameraAgentLifecycleManager.ExecuteAsync(
            fixture.Request(LifecycleOperationKind.Reinstall), fixture.Runner, null, null,
            fixture.Uid, fixture.Gid, CancellationToken.None));
        Assert.AreEqual(0, fixture.Runner.InvocationCount);
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "refused lifecycle changed the product root");

        static async Task RefusedAsync(Func<Task> execute)
        {
            var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(execute);
            Assert.IsTrue(refusal.IsRefusal);
            StringAssert.Contains(refusal.Message, "fresh install required", StringComparison.Ordinal);
            StringAssert.Contains(refusal.Message, "0.10.0-beta.1 or later", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloLayout_BackupRefusesAStoppedSourceBeforeMutation()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        fixture.Runner.Reboot(fixture.Manifest.Image.ImageId, wasRunning: false);
        var request = fixture.Request(LifecycleOperationKind.Backup);
        var before = FileSystemActivity.Snapshot(fixture.Root);
        var lifecycle = new FakeLifecycleClient();

        var refused = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            request, fixture.Runner, _ => lifecycle, _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, CancellationToken.None));

        Assert.IsTrue(refused.IsRefusal, refused.Message);
        StringAssert.Contains(refused.Message, "requires the installed CameraAgent to be running", StringComparison.Ordinal);
        FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(fixture.Root), "Backup changed a stopped Silo-layout instance");
        Assert.AreEqual(0, lifecycle.PauseCount);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloLayout_ManifestIsRefusedByDefaultAndValidatedWhenAdmitted()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        var refused = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
            CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None));
        Assert.IsTrue(refused.IsRefusal);
        var admitted = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
        Assert.AreEqual(SiloRuntimeProfile.ComponentSchemaVersion, admitted.ComponentSchemaVersion);

        // A Silo block that names another bucket, or one on a filesystem-layout manifest, is invalid either way.
        Assert.ThrowsExactly<InstallerException>(() => CameraAgentLifecycleManager.ValidateCanonicalManifest(
            admitted with { Silo = admitted.Silo! with { Bucket = SiloRuntimeProfile.BucketFor(Guid.NewGuid()) } }, allowSiloLayout: true));
        Assert.ThrowsExactly<InstallerException>(() => CameraAgentLifecycleManager.ValidateCanonicalManifest(
            fixture.Manifest with { Silo = admitted.Silo }));
        Assert.ThrowsExactly<InstallerException>(() => CameraAgentLifecycleManager.ValidateCanonicalManifest(
            admitted with { Silo = admitted.Silo! with { DiskSyncOnWrite = false } }, allowSiloLayout: true));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloLayout_UninstallThenPurge_RemoveContainersThenEveryInstanceRootIncludingTheSiloDataRoot()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId, fixture.Uid, fixture.Gid);
        var dataRoot = SiloRuntimeProfile.DataRoot(fixture.Paths);
        // Silo writes under the container's 0022 umask; the installer creates the data root owner-only.
        const UnixFileMode Directory0755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                           UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        Directory.CreateDirectory(dataRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(Path.Combine(dataRoot, ".minio.sys"), Directory0755);
        await File.WriteAllTextAsync(Path.Combine(dataRoot, ".minio.sys", "format.json"), "{}");
        var lifecycle = new FakeLifecycleClient();

        var uninstalled = await CameraAgentLifecycleManager.ExecuteAsync(
            fixture.Request(LifecycleOperationKind.Uninstall), fixture.Runner, _ => lifecycle, null,
            fixture.Uid, fixture.Gid, CancellationToken.None);
        Assert.AreEqual("completed", uninstalled.Outcome);
        Assert.AreEqual(InstanceLifecycleCondition.Uninstalled, uninstalled.LifecycleCondition);
        Assert.AreEqual(1, fixture.Runner.ComposeDownCount);
        Assert.IsTrue(File.Exists(Path.Combine(dataRoot, ".minio.sys", "format.json")), "Uninstall keeps the Silo data root.");

        var purged = await CameraAgentLifecycleManager.ExecuteAsync(
            PurgeRequest(fixture), fixture.Runner, _ => lifecycle, null, fixture.Uid, fixture.Gid, CancellationToken.None);
        Assert.AreEqual("completed", purged.Outcome);
        Assert.IsFalse(Directory.Exists(fixture.Paths.InstanceRoot));
        Assert.IsFalse(Directory.Exists(dataRoot));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloLayout_ComposeModel_JoinsOnlyTheInternalNetworkAndKeepsEveryLineWellFormed()
    {
        using var fixture = await LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Installed);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, CancellationToken.None);
        var request = new InstallRequest
        {
            AllowTestProductRoot = true,
            ProductRoot = fixture.Root,
            InstanceId = fixture.InstanceId,
            FriendlyName = fixture.Manifest.FriendlyName,
            StorageLayout = CameraAgentStorageLayout.Silo
        };
        var firstBoot = Guid.NewGuid();
        // The verified local image ID the image phase resolved: here the one a staged amd64 archive loads as.
        var imageId = SiloImagePin.Platforms[0].ManifestDigest;
        var silo = new SiloComposeInputs(imageId, "linux/amd64", SiloRuntimeProfile.DataRoot(fixture.Paths), firstBoot);
        var rendered = ComposeDeployment.Render(request, fixture.Paths, fixture.InstanceId, fixture.ApplicationIdentity,
            fixture.Uid, fixture.Gid, fixture.Manifest.Image.ImageId, fixture.Manifest.Catalog.PackageVersion, result.PasswordFile,
            "verification-token", "lifecycle-token", false, fixture.Manifest.Resources, silo: silo);
        var lines = rendered.ComposeText.Split('\n');
        // Each service and top-level key starts its own line; nothing is joined onto a preceding value.
        CollectionAssert.Contains(lines, "    networks:");
        CollectionAssert.Contains(lines, "      silo: {}");
        CollectionAssert.Contains(lines, "    read_only: true");
        CollectionAssert.Contains(lines, "  silo:");
        CollectionAssert.Contains(lines, "networks:");
        CollectionAssert.Contains(lines, "    internal: true");
        Assert.IsFalse(lines.Any(static line => line.Contains("{}    ", StringComparison.Ordinal) || line.Contains("\"3\"networks", StringComparison.Ordinal)));
        Assert.AreEqual(1, lines.Count(static line => line == "    ports:"), "Only CameraAgent publishes a port.");
        StringAssert.Contains(rendered.EnvironmentText, $"HVO_SILO_IMAGE={imageId}\n", StringComparison.Ordinal);
        StringAssert.Contains(rendered.EnvironmentText, "HVO_SILO_PLATFORM=linux/amd64\n", StringComparison.Ordinal);
        CollectionAssert.Contains(lines, "    platform: ${HVO_SILO_PLATFORM:?silo platform required}");
        CollectionAssert.Contains(lines, "      io.hvo.skymonitor.network: silo");
        StringAssert.Contains(rendered.EnvironmentText, $"HVO_SILO_DATA_ROOT={SiloRuntimeProfile.DataRoot(fixture.Paths)}\n", StringComparison.Ordinal);
        Assert.AreEqual(firstBoot.ToString("D"), rendered.Settings["CameraAgent__FirstBootPause__Id"]);
        Assert.IsFalse(rendered.Settings.ContainsKey("CameraAgent__TransientDetection__Mode"),
            "Installed CameraAgents let the operator settings file select the meteor mode.");
        Assert.IsFalse(rendered.Settings.ContainsKey(SiloRuntimeProfile.WriterSecretKeySetting), "The writer secret is written only after bootstrap.");

        var filesystem = ComposeDeployment.Render(request with { StorageLayout = CameraAgentStorageLayout.Filesystem }, fixture.Paths,
            fixture.InstanceId, fixture.ApplicationIdentity, fixture.Uid, fixture.Gid, fixture.Manifest.Image.ImageId,
            fixture.Manifest.Catalog.PackageVersion, result.PasswordFile, "verification-token", "lifecycle-token", false, fixture.Manifest.Resources);
        Assert.IsFalse(filesystem.ComposeText.Contains("silo", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(filesystem.Settings.Keys.Any(static key => key.Contains("Silo", StringComparison.Ordinal) || key.Contains("FirstBoot", StringComparison.Ordinal)));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned fixture shares the created fixture's root and runner and is disposed by the caller.")]
    private static async Task<LifecycleFixture> SiloFixtureAsync(
        InstanceLifecycleCondition condition, string catalogId = HygV44.CatalogId, bool seedCatalogSelection = true,
        string? daemonArchitecture = null)
    {
        var fixture = await LifecycleFixture.CreateAsync(
            condition, seedCatalogSelection: seedCatalogSelection, catalogId: catalogId, daemonArchitecture: daemonArchitecture);
        var manifest = fixture.Manifest;
        var instanceId = manifest.InstanceId;
        var storeId = SiloRuntimeProfile.StoreIdFor(instanceId);
        var bucket = SiloRuntimeProfile.BucketFor(instanceId);
        var silo = new SiloInstallationIdentity(
            SiloRuntimeProfile.StateContract,
            SiloRuntimeProfile.ImageReference,
            SiloRuntimeProfile.Release,
            SiloRuntimeProfile.IndexDigest,
            SiloRuntimeProfile.PlatformDigestFor(manifest.DockerDaemon.Architecture)!,
            SiloRuntimeProfile.IndexDigest,
            SiloRuntimeProfile.SourceRevision,
            SiloRuntimeProfile.DataRoot(fixture.Paths),
            "ext4",
            "8:1",
            storeId,
            bucket,
            SiloRuntimeProfile.StorageBindingIdFor(instanceId, storeId, bucket),
            SiloRuntimeProfile.WriterGeneration,
            "AKIAEXAMPLEWRITER001",
            "3a70979c-3128-47c3-8653-7cdc283f4f05",
            new string('a', 64),
            "4b81a8ad-4239-48d4-9764-8ded394f5f16",
            new string('b', 64),
            Guid.NewGuid(),
            DiskSyncOnWrite: true);
        var converted = manifest with
        {
            ComponentSchemaVersion = SiloRuntimeProfile.ComponentSchemaVersion,
            Image = manifest.Image with { FirstBootContract = SiloInstallation.FirstBootContract },
            ComposeTemplateVersion = SiloRuntimeProfile.ComposeTemplateVersion,
            PreviousImage = null,
            PreviousComposeModelSha256 = null,
            Silo = silo
        };
        await File.WriteAllTextAsync(fixture.Paths.ManifestPath,
            JsonSerializer.Serialize(converted, DeploymentJsonContext.Default.InstanceManifest));
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, CancellationToken.None);
        await File.WriteAllTextAsync(fixture.Paths.ResultPath, JsonSerializer.Serialize(
            result with { ComposeTemplateVersion = SiloRuntimeProfile.ComposeTemplateVersion, Image = converted.Image },
            DeploymentJsonContext.Default.InstallationResult));
        return fixture.WithManifest(converted);
    }
}
