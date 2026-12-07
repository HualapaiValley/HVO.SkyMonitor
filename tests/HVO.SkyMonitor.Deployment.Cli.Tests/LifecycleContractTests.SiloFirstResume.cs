using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// <c>cameraagent first-resume</c> through its command (#1966 review: Sol F1 and F4, Fable 2), on an installed Silo-layout
/// instance's records on disk, a scripted Docker CLI and a scripted CameraAgent. Admission opens only on an installation
/// durably completed, under the installer's locks, whose configured bucket and binding are the recorded ones, whose runtime
/// is ready, and whose installer pause is still the latest capture command; every refusal sends no resume.
/// </summary>
public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("accepted")]
    [DataRow("refused-not-ready")]
    [DataRow("refused-superseded")]
    [DataRow("already-resumed")]
    [DataRow("wrong-bucket")]
    [DataRow("wrong-binding")]
    [DataRow("installation-interrupted-after-its-result")]
    [DataRow("journal-of-another-installation")]
    [DataRow("legacy-refused-not-ready")]
    [DataRow("legacy-refused-superseded")]
    [DataRow("legacy-installation-interrupted-after-its-result")]
    [DataRow("legacy-journal-of-another-installation")]
    [DataRow("bucket-corrected-after-start")]
    [DataRow("endpoint-corrected-after-start")]
    [DataRow("another-container-mounts-a-link-to-a-path-inside-the-data-root")]
    [DataRow("another-container-mounts-a-bind-volume-of-the-data-root")]
    [DataRow("another-container-mounts-a-tmpfs-typed-bind-volume-of-the-data-root")]
    [DataRow("another-container-holds-the-data-root-in-its-own-mount-table-now")]
    [DataRow("another-container-mounts-a-bind-volume-whose-mount-point-holds-the-data-root-now")]
    [DataRow("another-container-mounts-a-cifs-volume-with-credentials")]
    public async Task FirstResume_OpensAdmissionOnlyOnACompletedReadyInstanceWhosePauseIsStillInForce(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        harness.CameraAgentImageId = fixture.Manifest.Image.ImageId;
        SafeFileSystem.CreateOwnerDirectory(fixture.Paths.OperationsRoot);
        const string legacyPrefix = "legacy-";
        if (state.StartsWith(legacyPrefix, StringComparison.Ordinal))
        {
            await WriteBeta1ReplacementResultAsync(fixture);
            state = state[legacyPrefix.Length..];
        }
        if (state == "refused-not-ready")
        {
            // An archive whose authority file is no longer the one installed is refused, so the runtime is not ready.
            var archive = Path.Combine(fixture.Paths.ConfigRoot, "silo-archive");
            SafeFileSystem.CreateOwnerDirectory(archive);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var authority = new CertificateRequest("CN=Replaced authority", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            SafeFileSystem.WriteTextAtomic(Path.Combine(archive, "authority.pem"), authority.ExportCertificatePem());
            harness.Identity = harness.Identity with
            {
                Archive = new SiloArchiveIdentity("https://archive.example:9443", "hvo-archive", new string('0', 64),
                    "AKIAARCHIVE000000001", new string('1', 64), DateTimeOffset.UtcNow)
            };
        }
        await WriteSiloManifestAsync(fixture, harness.Identity);
        await WriteInstallationStateAsync(fixture,
            state == "installation-interrupted-after-its-result" ? InstallationStatus.Running : InstallationStatus.Completed,
            state == "journal-of-another-installation" ? Guid.NewGuid() : null);
        var secrets = Path.Combine(fixture.Paths.ConfigRoot, "secrets");
        if (state is "bucket-corrected-after-start" or "endpoint-corrected-after-start")
        {
            // CameraAgent started holding a wrong value, read once at its start; the file was corrected afterwards.
            var (setting, right) = state == "bucket-corrected-after-start"
                ? (SiloRuntimeProfile.BucketSetting, harness.Bucket)
                : (SiloRuntimeProfile.EndpointSetting, SiloRuntimeProfile.Endpoint);
            SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, setting), setting == SiloRuntimeProfile.BucketSetting
                ? "hvo-" + new string('f', 32)
                : "http://other-silo:9000");
            await Task.Delay(30);
            harness.CameraAgentStarted = DateTimeOffset.UtcNow;
            await Task.Delay(30);
            SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, setting), right);
        }
        switch (state)
        {
            case "another-container-mounts-a-link-to-a-path-inside-the-data-root":
                // Sol R5-03 (a): the path the other container names is a link; what it resolves to lies inside the data root.
                Directory.CreateDirectory(Path.Combine(harness.DataRoot, ".minio.sys"));
                var link = Path.Combine(fixture.Root, "minio-alias");
                File.CreateSymbolicLink(link, Path.Combine(harness.DataRoot, ".minio.sys"));
                harness.AddOtherContainer(SiloHarness.BindMount(link));
                break;
            case "another-container-mounts-a-bind-volume-of-the-data-root":
                // Sol R5-03 (b): a named volume whose options bind it to the data root.
                harness.AddOtherContainer(harness.LocalVolume("bound", ("type", "none"), ("o", "bind"), ("device", harness.DataRoot)));
                break;
            case "another-container-mounts-a-tmpfs-typed-bind-volume-of-the-data-root":
                // Sol R5-02: the bind option makes it a bind of its device, whatever type it declares.
                harness.AddOtherContainer(harness.LocalVolume("bound", ("type", "tmpfs"), ("o", "bind"), ("device", harness.DataRoot)));
                break;
            case "another-container-holds-the-data-root-in-its-own-mount-table-now":
                {
                    // R6-01: configured with an unrelated folder (a link retargeted since it started), holding the data root now.
                    var elsewhere = Path.Combine(fixture.Root, "elsewhere");
                    Directory.CreateDirectory(elsewhere);
                    var other = harness.AddOtherContainer(SiloHarness.BindMount(elsewhere));
                    harness.LiveMountTables[SiloHarness.ProcessIdOf(other)] =
                        SiloHarness.MountLine(harness.DataLocation.Device, harness.DataLocation.Path, "/probe") + "\n";
                    break;
                }
            case "another-container-mounts-a-bind-volume-whose-mount-point-holds-the-data-root-now":
                {
                    // R6-01: a bind volume whose device names an unrelated folder now, still mounted on the data root.
                    var elsewhere = Path.Combine(fixture.Root, "elsewhere");
                    Directory.CreateDirectory(elsewhere);
                    harness.AddOtherContainer(harness.LocalVolume("bound", ("type", "none"), ("o", "bind"), ("device", elsewhere)));
                    harness.HostMounts.Add(SiloHarness.MountLine(harness.DataLocation.Device, harness.DataLocation.Path,
                        $"{harness.DockerRootDirectory}/volumes/bound/_data"));
                    break;
                }
            case "another-container-mounts-a-cifs-volume-with-credentials":
                // R6-03: refused without showing its mount options.
                harness.AddOtherContainer(harness.LocalVolume("share", ("type", "cifs"),
                    ("o", "username=alice,password=TEST_CIFS_SECRET_VALUE,pass=TEST_SHORT_PASS_VALUE"), ("device", "//archive.example/share")));
                break;
        }
        if (state == "wrong-bucket")
            SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, SiloRuntimeProfile.BucketSetting), "hvo-" + new string('f', 32));
        if (state == "wrong-binding")
            SafeFileSystem.WriteTextAtomic(Path.Combine(secrets, SiloRuntimeProfile.StorageBindingIdSetting), new string('e', 64));
        using var camera = new FirstBootCamera(harness.Identity.FirstBootPauseId);
        switch (state)
        {
            case "refused-superseded":
                // An operator paused capture after the installer: the pause is no longer the installer's.
                camera.InForce = false;
                camera.Version = 2;
                break;
            case "already-resumed":
                camera.Resumed = true;
                camera.InForce = false;
                camera.State = "running";
                camera.Version = 2;
                break;
        }
        // An installed instance has its lock files; taking them once and releasing them leaves them as an install does.
        var instanceLock = Path.Combine(fixture.Paths.InstanceRoot, ".deployment.lock");
        var productLock = Path.Combine(fixture.Paths.OperationsRoot, "deployment.lock");
        OperationLock.Acquire(productLock).Dispose();
        OperationLock.Acquire(instanceLock).Dispose();
        Assert.IsTrue(LockFreeInChild(instanceLock) && LockFreeInChild(productLock), "Nothing holds the locks before the first resume.");
        var lockedDuringResume = false;
        // Another process can take neither of the installer's locks while CameraAgent records the resume.
        camera.OnResume = () => lockedDuringResume = !LockFreeInChild(instanceLock) && !LockFreeInChild(productLock);

        var (outcome, failure, runner, dockerCreated) = await FirstResumeAsync(fixture, harness, camera);

        var resumes = camera.Requests.Count(static request => request.Method == HttpMethod.Post);
        switch (state)
        {
            case "accepted":
                Assert.IsNull(failure, failure?.Message);
                Assert.AreEqual("resumed", outcome!["outcome"]!.GetValue<string>());
                Assert.AreEqual(1, resumes);
                Assert.AreEqual(1L, camera.ResumedFromVersion);
                Assert.IsTrue(lockedDuringResume, "CameraAgent records the resume while the installer's product and instance locks are held.");
                break;
            case "already-resumed":
                Assert.IsNull(failure, failure?.Message);
                Assert.AreEqual("already-resumed", outcome!["outcome"]!.GetValue<string>());
                Assert.AreEqual(0, resumes);
                break;
            case "refused-not-ready":
                AssertRefused(failure, "the Silo runtime is not ready");
                Assert.AreEqual(0, resumes);
                break;
            case "refused-superseded":
                AssertRefused(failure, "a later accepted capture command holds the pause");
                Assert.AreEqual(0, resumes);
                break;
            case "wrong-bucket":
            case "wrong-binding":
                AssertRefused(failure, state == "wrong-bucket"
                    ? "The Silo bucket CameraAgent is configured with is not this instance's bucket."
                    : $"CameraAgent's Silo setting {SiloRuntimeProfile.StorageBindingIdSetting} is not the one this instance records.");
                Assert.IsEmpty(camera.Requests, "Nothing is asked of CameraAgent, and no resume is sent.");
                Assert.IsFalse(runner!.Calls.Any(static call => call.Arguments is ["run", ..] or ["exec", ..]),
                    "No container probe runs before the configured bucket and binding are proved.");
                break;
            case "installation-interrupted-after-its-result":
                {
                    AssertRefused(failure, "this instance's installation has not completed");
                    Assert.IsFalse(dockerCreated, "Nothing is asked of Docker for an installation that has not completed.");
                    Assert.IsEmpty(camera.Requests);
                    // The re-run settles the installation; only then does the first resume open admission.
                    await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
                    var (settled, settledFailure, _, _) = await FirstResumeAsync(fixture, harness, camera);
                    Assert.IsNull(settledFailure, settledFailure?.Message);
                    Assert.AreEqual("resumed", settled!["outcome"]!.GetValue<string>());
                    Assert.AreEqual(1, camera.Requests.Count(static request => request.Method == HttpMethod.Post));
                    break;
                }
            case "journal-of-another-installation":
                AssertRefused(failure, "this instance's installation record is not the installation its manifest and result record");
                Assert.IsFalse(dockerCreated, "Nothing is asked of Docker for another installation's journal.");
                Assert.IsEmpty(camera.Requests, "Nothing is asked of CameraAgent, and no resume is sent.");
                break;
            case "bucket-corrected-after-start":
            case "endpoint-corrected-after-start":
                AssertRefused(failure, "CameraAgent has not restarted since its Silo bucket, binding or endpoint settings changed");
                Assert.IsEmpty(camera.Requests, "Nothing is asked of CameraAgent, and no resume is sent.");
                Assert.IsFalse(runner!.Calls.Any(static call => call.Arguments is ["run", ..]),
                    "No probe runs against settings the running process did not load.");
                break;
            case "another-container-mounts-a-link-to-a-path-inside-the-data-root":
            case "another-container-mounts-a-bind-volume-of-the-data-root":
            case "another-container-mounts-a-tmpfs-typed-bind-volume-of-the-data-root":
                AssertRefused(failure, "Another container references the Silo data root; it must belong to this instance's Silo alone");
                StringAssert.Contains(failure!.Message, state.Contains("link", StringComparison.Ordinal)
                    ? "which is the data root, lies inside it or holds it"
                    : $"a bind of {harness.DataRoot}, which is the data root", StringComparison.Ordinal);
                Assert.AreEqual(0, resumes, "No resume is sent.");
                Assert.IsFalse(camera.Requests.Any(static request => request.Method == HttpMethod.Post));
                break;
            case "another-container-holds-the-data-root-in-its-own-mount-table-now":
            case "another-container-mounts-a-bind-volume-whose-mount-point-holds-the-data-root-now":
            case "another-container-mounts-a-cifs-volume-with-credentials":
                AssertRefused(failure, "Another container references the Silo data root; it must belong to this instance's Silo alone");
                StringAssert.Contains(failure!.Message, state switch
                {
                    "another-container-holds-the-data-root-in-its-own-mount-table-now" => "which holds in its own mount table now the data root",
                    "another-container-mounts-a-cifs-volume-with-credentials" => "a local volume of type cifs that is not a bind",
                    _ => "whose mount point holds a mount of the data root"
                }, StringComparison.Ordinal);
                Assert.IsFalse(failure.Message.Contains("TEST_", StringComparison.Ordinal), "No mount option is shown: " + failure.Message);
                Assert.AreEqual(0, resumes, "No resume is sent.");
                break;
            default:
                Assert.Fail($"Unknown case {state}.");
                break;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task FirstResume_AcceptsBeta1ReplacementResultWithoutRewritingItOrResettingTheOwner()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        harness.CameraAgentImageId = fixture.Manifest.Image.ImageId;
        harness.Fence = SiloRuntimeProfile.Fence(fixture.InstanceId, SiloHarness.Access, DateTimeOffset.UtcNow, 2);
        harness.Identity = harness.Identity with
        {
            WriterGeneration = 2,
            WriterAuthoritySha256 = new string('c', 64),
            FenceSha256 = SiloHarness.Sha(harness.Fence)
        };
        foreach (var (setting, value) in SiloRuntimeProfile.BindingSettings(harness.Identity))
            SafeFileSystem.WriteTextAtomic(Path.Combine(fixture.Paths.ConfigRoot, "secrets", setting), value);
        SafeFileSystem.CreateOwnerDirectory(fixture.Paths.OperationsRoot);
        await WriteSiloManifestAsync(fixture, harness.Identity);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        await WriteBeta1ReplacementResultAsync(fixture);
        var resultBytes = await File.ReadAllBytesAsync(fixture.Paths.ResultPath);
        var identityPath = CameraAgentStateLayout.IdentityDatabasePath(fixture.Paths.StateRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(identityPath)!);
        using (var identity = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = identityPath, Pooling = false }.ToString()))
        {
            await identity.OpenAsync();
            using var command = identity.CreateCommand();
            command.CommandText = """
                CREATE TABLE AspNetUsers (PasswordHash TEXT NOT NULL);
                INSERT INTO AspNetUsers VALUES ('replaced-owner-password-hash');
                """;
            await command.ExecuteNonQueryAsync();
        }
        var identityBytes = await File.ReadAllBytesAsync(identityPath);
        using var camera = new FirstBootCamera(harness.Identity.FirstBootPauseId);

        var status = await CameraAgentLifecycleManager.ExecuteAsync(
            fixture.Request(operation: null), fixture.Runner, null, null, fixture.Uid, fixture.Gid, CancellationToken.None);
        Assert.AreEqual("status", status.Outcome);
        var (outcome, failure, _, _) = await FirstResumeAsync(fixture, harness, camera);
        Assert.IsNull(failure, failure?.Message);
        Assert.AreEqual("resumed", (string?)outcome!["outcome"]);

        var (repeat, repeatFailure, _, _) = await FirstResumeAsync(fixture, harness, camera);
        Assert.IsNull(repeatFailure, repeatFailure?.Message);
        Assert.AreEqual("already-resumed", (string?)repeat!["outcome"]);
        Assert.AreEqual(1, camera.Requests.Count(static request => request.Method == HttpMethod.Post));

        var retained = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, CancellationToken.None, allowSiloLayout: true);
        Assert.AreEqual("owner-password-change-required", retained.OwnerBootstrapState);
        CollectionAssert.AreEqual(resultBytes, await File.ReadAllBytesAsync(fixture.Paths.ResultPath));
        CollectionAssert.AreEqual(identityBytes, await File.ReadAllBytesAsync(identityPath));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("unknown-owner-state", "The retained installation result is invalid or unsupported.")]
    [DataRow("wrong-owner-state-case", "The retained installation result is invalid or unsupported.")]
    [DataRow("malformed-identity", "The retained installation result is invalid JSON.")]
    [DataRow("empty-identity", "The retained installation result is invalid or unsupported.")]
    [DataRow("mismatched-identity", "The instance's retained records do not correlate")]
    [DataRow("filesystem-template", "The retained installation result is invalid or unsupported.")]
    [DataRow("wrong-schema", CameraAgentStateContract.FreshInstallRequired)]
    public async Task FirstResume_RejectsTamperedBeta1ReplacementResultsBeforeContactingRuntime(string change, string message)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        SafeFileSystem.CreateOwnerDirectory(fixture.Paths.OperationsRoot);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        var result = await WriteBeta1ReplacementResultAsync(fixture);
        switch (change)
        {
            case "unknown-owner-state": result["ownerBootstrapState"] = "owner-unknown"; break;
            case "wrong-owner-state-case": result["ownerBootstrapState"] = "Owner-ready"; break;
            case "malformed-identity": result["applicationIdentity"] = "malformed"; break;
            case "empty-identity": result["applicationIdentity"] = Guid.Empty; break;
            case "mismatched-identity": result["applicationIdentity"] = Guid.NewGuid(); break;
            case "filesystem-template": result["composeTemplateVersion"] = ComposeDeployment.TemplateVersionFor(CameraAgentReplayProfile.InProcess); break;
            case "wrong-schema": result["schemaVersion"] = 1; break;
            default: Assert.Fail($"Unknown case {change}."); break;
        }
        SafeFileSystem.WriteTextAtomic(fixture.Paths.ResultPath, result.ToJsonString());
        using var camera = new FirstBootCamera(harness.Identity.FirstBootPauseId);

        var (outcome, failure, _, dockerCreated) = await FirstResumeAsync(fixture, harness, camera);

        Assert.IsNull(outcome);
        Assert.IsNotNull(failure);
        StringAssert.Contains(failure.Message, message, StringComparison.Ordinal);
        Assert.IsFalse(dockerCreated);
        Assert.IsEmpty(camera.Requests);
    }

    /// <summary>
    /// #1966 R6-03 through the operator-visible path: the CLI's own error output, as JSON and as text, refuses a first
    /// resume beside another container's CIFS volume without showing its mount options, which hold credentials.
    /// </summary>
    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FirstResume_NeverShowsAnotherVolumesMountOptionsToTheOperator(bool json)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        harness.CameraAgentImageId = fixture.Manifest.Image.ImageId;
        SafeFileSystem.CreateOwnerDirectory(fixture.Paths.OperationsRoot);
        await WriteSiloManifestAsync(fixture, harness.Identity);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        OperationLock.Acquire(Path.Combine(fixture.Paths.OperationsRoot, "deployment.lock")).Dispose();
        OperationLock.Acquire(Path.Combine(fixture.Paths.InstanceRoot, ".deployment.lock")).Dispose();
        harness.AddOtherContainer(harness.LocalVolume("share", ("type", "cifs"),
            ("o", "username=alice,password=TEST_CIFS_SECRET_VALUE,pass=TEST_SHORT_PASS_VALUE"), ("device", "//archive.example/share")));
        using var camera = new FirstBootCamera(harness.Identity.FirstBootPauseId);
        var docker = new DockerClient(new ScriptedDocker((arguments, input) =>
            arguments is ["info", ..] and not ["info", "--format", "{{.DockerRootDir}}"] or ["compose", "version", ..]
                ? fixture.Runner.RunAsync("docker", arguments, CancellationToken.None).GetAwaiter().GetResult()
                : harness.Answer(arguments, input)));
        var (exitCode, output, error) = await FirstResumeCliAsync(fixture, docker, camera, json);
        var shown = output + error;
        Assert.AreEqual((int)InstallerExitCode.Refused, exitCode, shown);
        StringAssert.Contains(shown, "Another container references the Silo data root", StringComparison.Ordinal);
        StringAssert.Contains(shown, "a local volume of type cifs that is not a bind", StringComparison.Ordinal);
        Assert.IsFalse(shown.Contains("TEST_", StringComparison.Ordinal), "No mount option reaches the operator: " + shown);
        Assert.IsFalse(shown.Contains("username=", StringComparison.Ordinal), shown);
        Assert.AreEqual(0, camera.Requests.Count(static request => request.Method == HttpMethod.Post), "No resume is sent.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("arm64", true)]
    [DataRow("arm64", false)]
    public async Task FirstResume_ValidatesArm64ManifestAndHonorsDataRootHeadroom(string daemonArchitecture, bool headroomReady)
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed, daemonArchitecture: daemonArchitecture);
        using var harness = new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults();
        harness.SiloImage = harness.Identity.ImageId;
        harness.CameraAgentImageId = fixture.Manifest.Image.ImageId;
        if (!headroomReady)
        {
            const long GiB = 1024L * 1024 * 1024;
            harness.HeadroomProvider = static _ => new SiloHeadroom(5 * GiB, 100 * GiB, 10 * GiB);
        }
        SafeFileSystem.CreateOwnerDirectory(fixture.Paths.OperationsRoot);
        await WriteSiloManifestAsync(fixture, harness.Identity);
        await WriteInstallationStateAsync(fixture, InstallationStatus.Completed);
        OperationLock.Acquire(Path.Combine(fixture.Paths.OperationsRoot, "deployment.lock")).Dispose();
        OperationLock.Acquire(Path.Combine(fixture.Paths.InstanceRoot, ".deployment.lock")).Dispose();
        using var camera = new FirstBootCamera(harness.Identity.FirstBootPauseId);

        var (outcome, failure, _, _) = await FirstResumeAsync(fixture, harness, camera);

        if (headroomReady)
        {
            Assert.IsNull(failure, failure?.Message);
            Assert.AreEqual("resumed", outcome!["outcome"]!.GetValue<string>());
            Assert.AreEqual(SiloHarness.Arm64.ManifestDigest, outcome["siloPlatformDigest"]!.GetValue<string>());
            Assert.AreEqual(1, camera.Requests.Count(static request => request.Method == HttpMethod.Post));
        }
        else
        {
            AssertRefused(failure, "the Silo runtime is not ready");
            Assert.AreEqual(0, camera.Requests.Count(static request => request.Method == HttpMethod.Post));
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloManifest_RejectsAPlatformDigestForADifferentArchitecture()
    {
        using var fixture = await SiloFixtureAsync(InstanceLifecycleCondition.Installed, daemonArchitecture: "arm64");
        // Keep the valid image ID and change only the platform digest that the manifest records for this daemon.
        await WriteSiloManifestAsync(fixture, fixture.Manifest.Silo! with { ImagePlatformDigest = SiloHarness.Amd64.ManifestDigest });

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
            CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true));

        StringAssert.Contains(failure.Message, "The retained instance manifest is invalid or unsupported.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether another process can take the lock at <paramref name="path"/> now (the region the installer locks): exit 0
    /// when it can, 3 when the lock is held, and anything else (a missing file, say) fails the test rather than reading as
    /// either answer.
    /// </summary>
    private static bool LockFreeInChild(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(
            "import errno, fcntl, sys\n" +
            "f = open(sys.argv[1], 'r+')\n" +
            "try:\n" +
            "    fcntl.lockf(f, fcntl.LOCK_EX | fcntl.LOCK_NB, 1)\n" +
            "except OSError as e:\n" +
            "    sys.exit(3 if e.errno in (errno.EACCES, errno.EAGAIN) else 1)\n");
        start.ArgumentList.Add(path);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode is not (0 or 3))
            Assert.Fail($"The lock probe could not read {path}: {error}");
        return process.ExitCode == 0;
    }

    private static void AssertRefused(InstallerException? failure, string message)
    {
        Assert.IsNotNull(failure, "The first resume was expected to be refused.");
        Assert.IsTrue(failure.IsRefusal, failure.Message);
        StringAssert.Contains(failure.Message, message, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output, string Error)> FirstResumeCliAsync(
        LifecycleFixture fixture, DockerClient docker, FirstBootCamera camera, bool json = true)
    {
        var originalDocker = SiloCommands.DockerFactory;
        var originalClient = SiloCommands.ClientFactory;
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        SiloCommands.DockerFactory = () => docker;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, camera);
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            string[] arguments = ["cameraagent", "first-resume", "--instance-id", fixture.InstanceId.ToString("D"), "--product-root", fixture.Paths.ProductRoot];
            var services = ProgramServices.Production with { Parse = args => CommandLine.ParseCommand(args, allowTestProductRoot: true) };
            var exitCode = await Program.RunAsync(json ? [.. arguments, "--json"] : arguments, services, CancellationToken.None);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
            SiloCommands.DockerFactory = originalDocker;
            SiloCommands.ClientFactory = originalClient;
        }
    }

    private static async Task<(JsonObject? Outcome, InstallerException? Failure, ScriptedDocker? Runner, bool DockerCreated)> FirstResumeAsync(
        LifecycleFixture fixture, SiloHarness harness, FirstBootCamera camera)
    {
        var runners = new List<ScriptedDocker>();
        var originalDocker = SiloCommands.DockerFactory;
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.DockerFactory = () =>
        {
            // The daemon preflight is the fixture's; everything the Silo checks ask is the harness's.
            var runner = new ScriptedDocker((arguments, input) => arguments is ["info", ..] and not ["info", "--format", "{{.DockerRootDir}}"] or ["compose", "version", ..]
                ? fixture.Runner.RunAsync("docker", arguments, CancellationToken.None).GetAwaiter().GetResult()
                : harness.Answer(arguments, input));
            runners.Add(runner);
            return new DockerClient(runner);
        };
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, camera);
        try
        {
            var request = new SiloCommandRequest(SiloCommandKind.FirstResume, fixture.InstanceId, fixture.Paths.ProductRoot, Json: true)
            {
                AllowTestProductRoot = true
            };
            var outcome = await SiloCommands.ExecuteAsync(request, CancellationToken.None);
            return (outcome, null, runners.SingleOrDefault(), runners.Count > 0);
        }
        catch (InstallerException exception)
        {
            return (null, exception, runners.SingleOrDefault(), runners.Count > 0);
        }
        finally
        {
            SiloCommands.DockerFactory = originalDocker;
            SiloCommands.ClientFactory = originalClient;
        }
    }

    private static async Task WriteSiloManifestAsync(LifecycleFixture fixture, SiloInstallationIdentity silo)
    {
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, manifest with { Silo = silo },
            DeploymentJsonContext.Default.InstanceManifest, CancellationToken.None);
    }

    private static async Task<JsonObject> WriteBeta1ReplacementResultAsync(LifecycleFixture fixture)
    {
        var result = JsonNode.Parse(await File.ReadAllTextAsync(fixture.Paths.ResultPath))!.AsObject();
        result["ownerBootstrapState"] = "owner-ready";
        SafeFileSystem.WriteTextAtomic(fixture.Paths.ResultPath, result.ToJsonString());
        return result;
    }

    /// <summary>
    /// The installation state as the installer records it: completed, or still running in its verification phase, where an
    /// interrupted install leaves it after writing its result and before settling its records.
    /// </summary>
    private static async Task WriteInstallationStateAsync(LifecycleFixture fixture, InstallationStatus status, Guid? installationId = null)
    {
        // The installer's journal names the installation its manifest and result record, unless a case says otherwise.
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
        await SafeFileSystem.WriteJsonAtomicAsync(
            fixture.Paths.StatePath,
            new InstallationState(DeploymentSchemaVersions.InstallationState, installationId ?? manifest.InstallationId, fixture.InstanceId, new string('0', 64),
                status == InstallationStatus.Completed ? InstallationPhase.Completed : InstallationPhase.Verification, status,
                DateTimeOffset.UtcNow),
            DeploymentJsonContext.Default.InstallationState,
            CancellationToken.None);
    }

    /// <summary>CameraAgent's first-boot routes as it answers them: the pause status, and the atomic first resume.</summary>
    private sealed class FirstBootCamera(Func<Guid> pauseId) : HttpMessageHandler
    {
        public FirstBootCamera(Guid pauseId) : this(() => pauseId) { }

        public bool InForce { get; set; } = true;
        public bool Resumed { get; set; }
        public string State { get; set; } = "paused";
        public long Version { get; set; } = 1;
        public long? ResumedFromVersion { get; private set; }
        public Action? OnResume { get; set; }
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Assert.AreEqual("lifecycle-token", request.Headers.GetValues("X-HVO-Installation-Token").Single());
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/internal/deployment/lifecycle/first-boot")
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["id"] = pauseId().ToString("D"),
                    ["seeded"] = true,
                    ["inForce"] = InForce,
                    ["resumed"] = Resumed,
                    ["state"] = State,
                    ["version"] = Version
                });
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/internal/deployment/lifecycle/first-resume")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                OnResume?.Invoke();
                if (body.RootElement.GetProperty("firstBootId").GetGuid() != pauseId() || !InForce ||
                    body.RootElement.GetProperty("expectedVersion").GetInt64() != Version)
                    return Json(HttpStatusCode.Conflict, new JsonObject { ["reason"] = "superseded" });
                ResumedFromVersion = Version;
                Resumed = true;
                InForce = false;
                State = "running";
                Version++;
                return Json(HttpStatusCode.OK, new JsonObject { ["state"] = State, ["version"] = Version });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
            => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
