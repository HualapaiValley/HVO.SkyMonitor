using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(LifecycleOperationKind.Upgrade, "mismatch")]
    [DataRow(LifecycleOperationKind.Upgrade, "timeout")]
    [DataRow(LifecycleOperationKind.Upgrade, "cancel")]
    [DataRow(LifecycleOperationKind.Upgrade, "failure")]
    [DataRow(LifecycleOperationKind.Upgrade, "location-id")]
    [DataRow(LifecycleOperationKind.Upgrade, "location-version")]
    [DataRow(LifecycleOperationKind.Upgrade, "location-hash")]
    [DataRow(LifecycleOperationKind.Upgrade, "plan")]
    [DataRow(LifecycleOperationKind.Backup, "mismatch")]
    [DataRow(LifecycleOperationKind.Backup, "timeout")]
    [DataRow(LifecycleOperationKind.Backup, "cancel")]
    [DataRow(LifecycleOperationKind.Backup, "failure")]
    [DataRow(LifecycleOperationKind.Backup, "location-id")]
    [DataRow(LifecycleOperationKind.Backup, "location-version")]
    [DataRow(LifecycleOperationKind.Backup, "location-hash")]
    [DataRow(LifecycleOperationKind.Backup, "recovery-required")]
    [DataRow(LifecycleOperationKind.Backup, "plan")]
    public async Task ProtectedVerificationRefusesBeforeLifecycleMutation(LifecycleOperationKind kind, string fault)
    {
        using var fixture = await BackupFixtureAsync();
        var reference = $"ghcr.io/example/cameraagent@sha256:{new string('4', 64)}";
        var imageId = $"sha256:{new string('5', 64)}";
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            reference, imageId, fixture.Uid, fixture.Gid);
        var upgrade = fixture.Request(LifecycleOperationKind.Upgrade) with
        {
            ImageReference = reference,
            NoDownload = true,
        };
        var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(fixture.Paths.ManifestPath, CancellationToken.None);
        var request = (kind == LifecycleOperationKind.Upgrade ? upgrade : fixture.Request(kind)) with { DryRun = fault == "plan" };
        var lifecycle = new FakeLifecycleClient().WithRunningCapture(fixture.Paths);
        var stopBefore = fixture.Runner.ComposeStopCount;
        var upBefore = fixture.Runner.ComposeUpCount;
        var restartBefore = fixture.Runner.ComposeRestartCount;
        var downBefore = fixture.Runner.ComposeDownCount;
        var manifestBefore = await File.ReadAllBytesAsync(fixture.Paths.ManifestPath);
        var resultBefore = await File.ReadAllBytesAsync(fixture.Paths.ResultPath);
        var composePath = Path.Combine(fixture.Paths.ConfigRoot, "compose", "compose.yml");
        var composeBefore = await File.ReadAllBytesAsync(composePath);
        using var caller = new CancellationTokenSource();
        using var handler = new ScriptedHandler(async (_, _, cancellationToken) =>
        {
            if (fault == "cancel") await caller.CancelAsync();
            if (fault is "timeout" or "cancel") await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (fault == "failure") return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            { Content = new StringContent("verification-token") };
            if (fault == "recovery-required") return LocationRecoveryRequired();
            Assert.AreNotEqual("plan", fault, "A plan must never request protected installation state.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    agentId = fault == "mismatch" ? "changed-current-agent" : manifest!.ApplicationIdentity.ToString("D"),
                    ownerEmail = manifest!.OwnerEmail,
                    ownerBootstrapState = "owner-password-change-required",
                    configurationSha256 = manifest.ConfigurationSha256,
                    rigProfileSha256 = manifest.RigProfileSha256,
                    scheduleSha256 = manifest.ScheduleSha256,
                    deploymentLocationId = fault == "location-id" ? "different-location" : manifest.DeploymentLocationId,
                    deploymentLocationVersion = fault == "location-version" ? manifest.DeploymentLocationVersion - 1 : manifest.DeploymentLocationVersion,
                    deploymentLocationSha256 = fault == "location-hash" ? new string('f', 64) : manifest.DeploymentLocationSha256,
                    rawIngressRoot = "/app/data/raw",
                    replayProfile = manifest.ReplayProfile.ToString(),
                    catalogId = manifest.Catalog.CatalogId,
                    packageVersion = manifest.Catalog.PackageVersion,
                    schemaVersion = manifest.Catalog.SchemaVersion,
                    preprocessingVersion = manifest.Catalog.PreprocessingVersion,
                    databaseSha256 = manifest.Catalog.DatabaseSha256,
                    databaseLength = manifest.Catalog.DatabaseLength,
                    rowCount = manifest.Catalog.RowCount
                }))
            };
        });
        var owner = new OwnerBootstrapClient(new Uri("http://verification.invalid"), handler, TimeSpan.FromMilliseconds(100));
        Task<LifecycleResult> RunAsync() => CameraAgentLifecycleManager.ExecuteAsync(request, fixture.Runner,
            _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, caller.Token, error: TextWriter.Null);
        if (fault == "plan") Assert.AreEqual("planned", (await RunAsync()).Outcome);
        else if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(RunAsync);
        else if (fault is "failure" or "recovery-required")
        {
            var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(RunAsync);
            Assert.AreEqual(fault == "failure" ? HttpStatusCode.InternalServerError : HttpStatusCode.ServiceUnavailable, exception.StatusCode);
            Assert.IsFalse(exception.ToString().Contains("verification-token", StringComparison.Ordinal));
        }
        else
        {
            var exception = await Assert.ThrowsExactlyAsync<InstallerException>(RunAsync);
            Assert.IsFalse(exception.ToString().Contains("verification-token", StringComparison.Ordinal));
            if (fault == "timeout") Assert.AreEqual("CameraAgent installation verification request timed out.", exception.Message);
            else StringAssert.Contains(exception.Message, "identities that differ", StringComparison.Ordinal);
        }
        Assert.AreEqual(fault == "plan" ? 0 : 1, handler.RequestCount);
        Assert.AreEqual(0, lifecycle.PauseCount);
        Assert.AreEqual(0, lifecycle.ConfirmCount);
        Assert.AreEqual(0, lifecycle.ResumeCount);
        Assert.AreEqual(stopBefore, fixture.Runner.ComposeStopCount);
        Assert.AreEqual(upBefore, fixture.Runner.ComposeUpCount);
        Assert.AreEqual(restartBefore, fixture.Runner.ComposeRestartCount);
        Assert.AreEqual(downBefore, fixture.Runner.ComposeDownCount);
        CollectionAssert.AreEqual(manifestBefore, await File.ReadAllBytesAsync(fixture.Paths.ManifestPath));
        CollectionAssert.AreEqual(resultBefore, await File.ReadAllBytesAsync(fixture.Paths.ResultPath));
        CollectionAssert.AreEqual(composeBefore, await File.ReadAllBytesAsync(composePath));
        if (fault != "plan")
        {
            var operation = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
            Assert.IsFalse(operation!.MutationStarted);
            Assert.IsNull(operation.BackupManifestSha256);
        }
    }
}
