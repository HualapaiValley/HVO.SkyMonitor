using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NonSiloAcceptedPauseWithDrainTimeout(bool stableOwner)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        Assert.IsNull(fixture.Manifest.Silo);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        using var endpoint = new DrainTimeoutEndpoint(fixture, stableOwner);
        var lifecycle = new CameraAgentLifecycleClient(new Uri("http://lifecycle.invalid"), endpoint,
            new LifecycleBudgets(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(10)));

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => RunCaptureRecoveryAsync(fixture, UpgradeRequest(fixture), lifecycle));

        StringAssert.Contains(failure.Message, "retained journal and diagnostics", StringComparison.Ordinal);
        StringAssert.Contains(failure.InnerException!.Message, "did not reach a durable drained boundary", StringComparison.Ordinal);
        StringAssert.Contains(failure.InnerException.Message, "leased raw/lane/processing 1/0/0", StringComparison.Ordinal);
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        var failed = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
        Assert.AreEqual(InstallationStatus.Failed, failed!.Status);
        Assert.IsTrue(failed.CaptureWasRunning is true);
        Assert.IsFalse(failed.MutationStarted);
        Assert.AreEqual(failed.OperationId, endpoint.LastResumeOwner);
        Assert.AreEqual(1, endpoint.ResumeAttempts);
        Assert.AreEqual("Running", (await lifecycle.ReadContinuityAsync("lifecycle-token", CancellationToken.None)).CaptureState);

        var retry = await RunCaptureRecoveryAsync(fixture, UpgradeRequest(fixture), lifecycle);

        Assert.AreEqual("completed", retry.Outcome);
        Assert.AreEqual(CandidateImageId, retry.Image!.ImageId);
        Assert.AreEqual(retry.OperationId, endpoint.LastResumeOwner);
        Assert.AreEqual(2, endpoint.PauseAttempts);
        Assert.AreEqual(2, endpoint.ResumeAttempts);
        Assert.AreEqual("Running", (await lifecycle.ReadContinuityAsync("lifecycle-token", CancellationToken.None)).CaptureState);
        Assert.AreEqual(1L, Scalar(RawIngressPath(fixture.Paths), "SELECT COUNT(*) FROM capture_control_state WHERE state = 'running';"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UpgradeDoesNotResumeAnOperatorPauseThatWonTheDrainRace(bool silo)
    {
        using var fixture = silo
            ? await SiloFixtureAsync(InstanceLifecycleCondition.Installed)
            : await BaselineUpgradeFixtureAsync();
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        var lifecycle = new PauseOwnershipClient { Running = true };
        lifecycle.OnPause = () =>
        {
            RecordChangedPause(fixture.Paths, "operator-pause", "operator", 42);
            lifecycle.Running = false;
        };

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => RunCaptureRecoveryAsync(fixture, UpgradeRequest(fixture), lifecycle));

        StringAssert.Contains(failure.Message, "retained journal and diagnostics", StringComparison.Ordinal);
        Assert.IsInstanceOfType<HttpRequestException>(failure.InnerException);
        Assert.AreEqual(HttpStatusCode.Conflict, ((HttpRequestException)failure.InnerException).StatusCode);
        Assert.AreEqual(1, lifecycle.PauseAttempts);
        Assert.AreEqual(0, lifecycle.ResumeAttempts);
        Assert.IsFalse(lifecycle.Running);
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        var operation = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
        Assert.AreEqual(InstallationStatus.Failed, operation!.Status);
        Assert.IsFalse(operation.MutationStarted);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("missing")]
    [DataRow("intact")]
    [DataRow("abort")]
    [DataRow("operator-resumed")]
    public async Task BackupSettlesAStuckJournalWithoutResumingSomeoneElsesPause(string recovery)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        await WriteSiloManifestAsync(fixture, harness.Identity);
        SeedSiloLifecycleMounts(fixture);
        using var installed = fixture.WithManifest(fixture.Manifest with { Silo = harness.Identity });
        var token = CancellationToken.None;
        var request = fixture.Request(LifecycleOperationKind.Backup);
        var vault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(fixture.Root, BackupVault.FolderName)));
        var lifecycle = new PauseOwnershipClient { Running = recovery == "operator-resumed", PausedVersion = 1 };
        var original = await CameraAgentLifecycleManager.BeginAsync(request, fixture.Paths, LifecycleOperationKind.Backup, installed.Manifest, token);
        BaselineStateFixture.CreateRawIngress(RawIngressPath(fixture.Paths));
        var pauseId = harness.Identity.FirstBootPauseId;
        SeedSiloPause(fixture, $"installer:first-boot:{pauseId:D}:pause", $"installer-first-boot:{pauseId:D}", 1);
        ExecuteSql(RawIngressPath(fixture.Paths), FormattableString.Invariant($"""
            INSERT INTO capture_control_commands
              (idempotency_key, target_state, actor, payload_sha256, status, result_state, result_version, changed,
               requested_unix_ms, completed_unix_ms)
            VALUES ('backup-pause', 'paused', 'installer-lifecycle:{original.OperationId:D}', '{new string('0', 64)}',
                    'completed', 'paused', 1, 0, 3, 3);
            """));
        if (lifecycle.Running)
        {
            ExecuteSql(RawIngressPath(fixture.Paths), "UPDATE capture_control_state SET state = 'running', version = 2 WHERE state_key = 1;");
        }

        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        var name = BackupVaultFiles.NameFor(fixture.InstanceId, original.StartedUtc, original.OperationId);
        var archive = recovery is "intact" or "abort"
            ? await WriteSiloFixturePartialAsync(installed, vault, 0, token, pending: original, highestCaptureSequence: 0)
            : null;
        var state = original with
        {
            Phase = LifecycleOperationPhase.BackupRecorded,
            Status = InstallationStatus.Running,
            MutationStarted = true,
            PreMutationContinuity = CameraAgentLifecycleManager.ToBoundary(lifecycle.PausedState),
            BackupManifestSha256 = archive?.ArchiveSha256 ?? new string('a', 64),
            CaptureWasRunning = lifecycle.Running ? false : null
        };
        var journal = JsonSerializer.SerializeToNode(state, DeploymentJsonContext.Default.LifecycleOperationState)!.AsObject();
        if (recovery != "operator-resumed") journal.Remove("captureWasRunning");
        SafeFileSystem.WriteTextAtomic(fixture.Paths.LifecycleStatePath, journal.ToJsonString());
        var retained = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, token);
        Assert.AreEqual(lifecycle.Running ? false : (bool?)null, retained!.CaptureWasRunning);

        var runner = SiloLifecycleRunner(fixture, harness);
        var settled = await RunCaptureRecoveryAsync(fixture, request with { Resume = recovery != "abort", Abort = recovery == "abort" }, lifecycle, runner);

        Assert.AreEqual(original.OperationId, settled.OperationId);
        Assert.AreEqual(0, lifecycle.ResumeAttempts);
        Assert.AreEqual(0, lifecycle.PauseAttempts);
        Assert.AreEqual(recovery == "operator-resumed" ? 0 : 1, lifecycle.ConfirmCalls);
        Assert.AreEqual(recovery == "operator-resumed", lifecycle.Running);
        Assert.AreEqual(1L, Scalar(RawIngressPath(fixture.Paths), lifecycle.Running
            ? "SELECT COUNT(*) FROM capture_control_state WHERE state = 'running' AND version = 2;"
            : "SELECT COUNT(*) FROM capture_control_state WHERE state = 'paused' AND version = 1;"));
        Assert.IsFalse((await vault.ListPartialsAsync(fixture.InstanceId, token)).Any(partial => partial.Name == name));
        var final = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, token);
        Assert.IsFalse(final!.MutationStarted);
        if (recovery == "intact")
        {
            Assert.AreEqual("completed", settled.Outcome);
            Assert.AreEqual(InstallationStatus.Completed, final.Status);
            Assert.AreEqual(name, settled.Backup!.Archive);
            Assert.AreEqual(archive, await vault.ReadRecordAsync(name, token));
        }
        else
        {
            var code = recovery == "abort" ? "backup-aborted" : "backup-partial-missing";
            Assert.AreEqual("aborted", settled.Outcome);
            Assert.AreEqual(code, settled.Warnings!.Single().Code);
            Assert.AreEqual(code, final.FailureCode);
            Assert.IsNull(await vault.ReadRecordAsync(name, token));
        }
        if (recovery is "missing" or "abort")
        {
            var upgrade = await RunCaptureRecoveryAsync(fixture, UpgradeRequest(fixture), lifecycle);
            Assert.AreEqual("completed", upgrade.Outcome);
            Assert.AreEqual(CandidateImageId, upgrade.Image!.ImageId);
            Assert.AreEqual(0, lifecycle.ResumeAttempts);
            Assert.IsFalse(lifecycle.Running);
        }
    }

    private static ScriptedDocker SiloLifecycleRunner(LifecycleFixture fixture, SiloHarness harness)
        => new((args, input) =>
        {
            ProcessResult Runtime() => fixture.Runner.RunAsync("docker", args, CancellationToken.None).GetAwaiter().GetResult();
            if (args is ["container", "inspect", var nameToInspect] && (nameToInspect == harness.Project || nameToInspect == harness.CameraAgentId))
            {
                var rows = JsonNode.Parse(Runtime().StandardOutput)!.AsArray();
                var app = rows[0]!.AsObject();
                var siloView = harness.CameraAgentContainer();
                app["Id"] = harness.CameraAgentId;
                app["Name"] = siloView["Name"]!.DeepClone();
                app["NetworkSettings"] = siloView["NetworkSettings"]!.DeepClone();
                app["Config"]!["Env"] = siloView["Config"]!["Env"]!.DeepClone();
                app["State"]!["Pid"] = siloView["State"]!["Pid"]!.DeepClone();
                app["State"]!["StartedAt"] = siloView["State"]!["StartedAt"]!.DeepClone();
                foreach (var mount in app["Mounts"]!.AsArray()) mount!["Type"] = "bind";
                return ScriptedDocker.Ok(rows);
            }
            if (args is ["compose", ..] or ["info", ..] and not ["info", "--format", "{{.DockerRootDir}}"])
                return Runtime();
            return harness.Answer(args, input) ?? Runtime();
        });

    private static void SeedSiloLifecycleMounts(LifecycleFixture fixture)
    {
        SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "camera-module.json"), "{}");
        foreach (var source in CameraAgentStateLayout.WritableBindSources(fixture.Paths.StateRoot,
                     HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess))
            SafeFileSystem.CreateRuntimeDirectory(source.HostPath, fixture.Uid, fixture.Gid);
    }

    private static Task<LifecycleResult> RunCaptureRecoveryAsync(
        LifecycleFixture fixture, LifecycleRequest request, ICameraAgentLifecycleClient lifecycle, IProcessRunner? runner = null)
        => CameraAgentLifecycleManager.ExecuteAsync(request, runner ?? fixture.Runner, _ => lifecycle,
            _ => new FakeOwnerClient(fixture.ApplicationIdentity), fixture.Uid, fixture.Gid, CancellationToken.None, error: TextWriter.Null);

    private sealed class DrainTimeoutEndpoint(LifecycleFixture fixture, bool stableOwner) : HttpMessageHandler
    {
        private bool _running = true;
        private long _version;
        public int PauseAttempts { get; private set; }
        public int ResumeAttempts { get; private set; }
        public Guid? LastResumeOwner { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/internal/deployment/lifecycle/state":
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            captureControl = new { value = new { state = _running ? "Running" : "Paused", version = _version } },
                            rawIngress = new { value = new { pendingCount = 0, leasedCount = !_running && PauseAttempts == 1 ? 1 : 0 } },
                            captureLanes = new { value = new { pendingCount = 0, leasedCount = 0 } },
                            captureProcessing = new { value = new { pendingCount = 0, leasedCount = 0 } },
                            captureSequence = 100
                        })
                    };
                case "/api/internal/deployment/lifecycle/pause":
                    using (var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken)))
                    {
                        var command = payload.RootElement.GetProperty("operationId").GetGuid();
                        var owner = payload.RootElement.GetProperty("ownerOperationId").GetGuid();
                        var reason = payload.RootElement.GetProperty("reason").GetString();
                        Assert.AreEqual(_version, payload.RootElement.GetProperty("expectedVersion").GetInt64());
                        Assert.AreEqual($"transactional lifecycle operation {owner:D} pause", reason);
                        _version += 2;
                        RecordChangedPause(fixture.Paths, $"lifecycle:{command:D}:pause",
                            $"installer-lifecycle:{(stableOwner ? owner : command):D}", _version, reason,
                            expectedVersion: _version - 2);
                        PauseAttempts++;
                        _running = false;
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK);
                case "/api/internal/deployment/lifecycle/resume":
                    using (var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken)))
                        LastResumeOwner = payload.RootElement.GetProperty("ownerOperationId").GetGuid();
                    ResumeAttempts++;
                    _running = true;
                    ExecuteSql(RawIngressPath(fixture.Paths), FormattableString.Invariant($"""
                        UPDATE capture_control_state SET state = 'running', version = {++_version} WHERE state_key = 1;
                        """));
                    return new HttpResponseMessage(HttpStatusCode.OK);
                default:
                    throw new AssertFailedException($"Unexpected lifecycle route {request.RequestUri.AbsolutePath}.");
            }
        }
    }

    private sealed class PauseOwnershipClient : ICameraAgentLifecycleClient
    {
        public long PausedVersion { get; init; } = 42;
        public LifecycleContinuity PausedState => new("Paused", PausedVersion, 100, 0, 0, 0, 0, 0, 0, ReplayCatalogIndependent: true);
        public bool Running { get; set; }
        public Action? OnPause { get; set; }
        public int PauseAttempts { get; private set; }
        public int ResumeAttempts { get; private set; }
        public int ConfirmCalls { get; private set; }

        public Task<LifecycleContinuity> ReadContinuityAsync(string verificationToken, CancellationToken cancellationToken)
            => Task.FromResult(Running ? PausedState with { CaptureState = "Running", CaptureVersion = PausedVersion == 1 ? 2 : 41 } : PausedState);

        public Task<LifecycleContinuity> PauseAndDrainAsync(
            Guid operationId, string verificationToken, CancellationToken cancellationToken, long? expectedVersion = null)
        {
            PauseAttempts++;
            Assert.AreEqual(41L, expectedVersion);
            OnPause?.Invoke();
            throw new HttpRequestException("The operator changed capture before the pause command.", null, HttpStatusCode.Conflict);
        }

        public Task<LifecycleContinuity> ConfirmDrainedAsync(string verificationToken, CancellationToken cancellationToken)
        {
            ConfirmCalls++;
            if (Running) throw new InstallerException("CameraAgent reported capture control 'Running' instead of the durable lifecycle pause.");
            return Task.FromResult(PausedState);
        }

        public Task ResumeAsync(Guid operationId, string verificationToken, CancellationToken cancellationToken)
        {
            ResumeAttempts++;
            throw new HttpRequestException("The operation does not own the pause.", null, HttpStatusCode.Conflict);
        }

        public Task<LifecycleResumeReceipt> ResumeRecoveryAsync(
            Guid operationId, Guid commandId, long expectedVersion, string verificationToken, CancellationToken cancellationToken)
            => throw new AssertFailedException("Backup and upgrade must use ordinary lifecycle resume.");
    }
}
