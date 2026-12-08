using System.Text.Json;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, "accepted")]
    [DataRow(false, "location-id")]
    [DataRow(false, "location-version")]
    [DataRow(false, "location-hash")]
    [DataRow(false, "recovery-required")]
    [DataRow(true, "accepted")]
    [DataRow(true, "location-id")]
    [DataRow(true, "location-version")]
    [DataRow(true, "location-hash")]
    [DataRow(true, "recovery-required")]
    public async Task ProtectedReRunLocationIsCommittedOrRefused(bool silo, string scenario)
    {
        using var fixture = silo
            ? await SiloFixtureAsync(InstanceLifecycleCondition.Installed)
            : await BaselineUpgradeFixtureAsync();
        using var harness = silo
            ? new SiloHarness(fixture.Paths, fixture.InstanceId, architecture: fixture.Manifest.DockerDaemon.Architecture).Defaults()
            : null;
        var token = CancellationToken.None;
        var retained = fixture.Manifest;
        var bundle = Path.Combine(fixture.Root, "catalog-bundle");
        SafeFileSystem.WriteTextAtomic(Path.Combine(bundle, "manifest.json"),
            JsonSerializer.Serialize(new
            {
                manifestVersion = 2,
                catalog = new { id = retained.Catalog.CatalogId },
                package = new { version = retained.Catalog.PackageVersion }
            }));
        var request = new InstallRequest
        {
            StorageLayout = silo ? CameraAgentStorageLayout.Silo : CameraAgentStorageLayout.Filesystem,
            AllowTestProductRoot = true,
            ProductRoot = fixture.Root,
            InstanceId = fixture.InstanceId,
            FriendlyName = retained.FriendlyName,
            OwnerEmail = retained.OwnerEmail,
            LatitudeDegrees = retained.LatitudeDegrees,
            LongitudeDegrees = retained.LongitudeDegrees,
            ElevationMeters = retained.ElevationMeters,
            TimeZoneId = retained.TimeZoneId,
            BindAddress = retained.BindAddress,
            Port = retained.Port,
            CatalogBundle = bundle,
            ImageReference = retained.Image.ImmutableReference,
            NoDownload = true
        };
        if (harness is not null)
        {
            harness.SiloImage = harness.Identity.ImageId;
            SeedSiloLifecycleMounts(fixture);
        }
        fixture.Runner.ConfigureRuntime(fixture.Paths, retained.Image.ImmutableReference, retained.Image.ImageId,
            CandidateReference, CandidateImageId, fixture.Uid, fixture.Gid);
        fixture.Runner.DockerRootDirectory = "/var/lib/docker";
        IProcessRunner runner = harness is null ? fixture.Runner : SiloLifecycleRunner(fixture, harness);
        var result = await CameraAgentLifecycleManager.ReadResultAsync(fixture.Paths.ResultPath, token, allowSiloLayout: silo);
        if (harness is null)
        {
            fixture.Runner.RuntimeLimits = CameraAgentContainerResources.Legacy;
            var (daemon, image) = await new DockerClient(runner).PrepareImageAsync(request, allowMutation: false, release: null, token);
            var compose = ComposeDeployment.Write(request, fixture.Paths, fixture.InstanceId, fixture.ApplicationIdentity,
                fixture.Uid, fixture.Gid, image.ImageId, retained.Catalog.PackageVersion, result.PasswordFile,
                "verification-token", "lifecycle-token", passwordAuthorityEnabled: false, resources: null);
            var model = ComposeDeployment.ComputeSha256(await File.ReadAllTextAsync(compose.ComposeFile, token));
            retained = CameraAgentInstaller.CreateManifest(request, fixture.Paths, fixture.InstanceId, retained.InstallationId,
                fixture.ApplicationIdentity, fixture.Uid, fixture.Gid, "verification-token", "lifecycle-token",
                compose, model, retained.Catalog, image, daemon, previous: null, resources: null);
            result = CameraAgentInstaller.CreateInstalledResult(request, fixture.Paths, fixture.InstanceId, retained.InstallationId,
                fixture.ApplicationIdentity, fixture.Uid, fixture.Gid, result.PasswordFile, compose, model, retained.Catalog,
                image, daemon, "owner-password-change-required", ownerPasswordIsDefault: false, result.CompletedUtc);
        }
        else
        {
            retained = retained with { Silo = harness.Identity };
        }
        retained = retained with { DeploymentLocationVersion = 2, DeploymentLocationSha256 = new string('b', 64) };
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ManifestPath, retained, DeploymentJsonContext.Default.InstanceManifest, token);
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.ResultPath, result, DeploymentJsonContext.Default.InstallationResult, token);
        await SafeFileSystem.WriteJsonAtomicAsync(fixture.Paths.StatePath,
            new InstallationState(DeploymentSchemaVersions.InstallationState, retained.InstallationId, fixture.InstanceId,
                CameraAgentInstaller.ComputeRequestSha256(request, fixture.InstanceId, release: null), InstallationPhase.Completed,
                InstallationStatus.Completed, DateTimeOffset.UtcNow), DeploymentJsonContext.Default.InstallationState, token);
        using var installed = fixture.WithManifest(retained);
        using var endpoint = LocationEndpoint(installed, scenario);
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), endpoint);
        var starts = fixture.Runner.ComposeUpCount;
        var reRun = !silo && scenario != "accepted" ? request with { Memory = "6g" } : request;

        await AssertLocationTransitionAsync(installed, scenario, endpoint, async () =>
        {
            var rerun = await CameraAgentInstaller.InstallAsync(reRun, runner, _ => owner, fixture.Uid, fixture.Gid, token,
                portAvailabilityProbe: static (_, _) => { }, hostEnvironment: new FakeHostEnvironment(),
                validateInstalledCatalog: (path, root) =>
                {
                    // Standard Unit CI has no production bundle. The retained pinned identity is the output of the
                    // catalog validation step, while the real re-run assesses and verifies everything after it.
                    Assert.AreEqual(bundle, path);
                    Assert.AreEqual(fixture.Paths.CatalogRoot, root);
                    return retained.Catalog;
                });
            Assert.AreEqual(InstallationOutcome.Installed, rerun.Outcome);
        });

        Assert.AreEqual(starts, fixture.Runner.ComposeUpCount);
    }
}
