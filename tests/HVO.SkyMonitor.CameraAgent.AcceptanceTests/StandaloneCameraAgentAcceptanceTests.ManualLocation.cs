using System.Diagnostics;
using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

public sealed partial class StandaloneCameraAgentAcceptanceTests
{
    [TestMethod]
    public async Task ManualLocationRemainsStagedThroughInstallationVerificationAndActivatesOnRestart()
    {
        await using var fixture = await StandaloneCameraAgentKestrelFixture.CreateAsync(
            captureInterval: "00:00:04", verifyInstallation: true).ConfigureAwait(false);
        var earlier = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var earlierRaw = earlier.Artifacts.Single(artifact => artifact.Role == FrameArtifactRole.Raw);
        var locations = fixture.Services.GetRequiredService<IDeploymentLocationStore>();
        var original = ReadActiveLocation(fixture.Services);
        using var client = new HttpClient { BaseAddress = fixture.BaseAddress, Timeout = TimeSpan.FromSeconds(120) };
        var before = await ReadVerifiedLocationAsync(client).ConfigureAwait(false);
        Assert.AreEqual((original.Version, original.CanonicalSha256), before);
        await AssertRetainedLocationAsync(fixture.Services, earlierRaw.ArtifactId, original).ConfigureAwait(false);

        var edit = await locations.ApplyManualAsync(new ManualDeploymentLocationRequest(
            -31.2733, 149.07, 1165, "Australia/Sydney", original.Version, locations.Manual.ManualSequence,
            "staged-location", "standalone-owner", "Synthetic observer change"), CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(ManualDeploymentLocationStatus.Applied, edit.Status);
        Assert.IsTrue(edit.State.Override!.PendingRestart);

        var loader = fixture.Services.GetRequiredService<ICameraAgentConfigurationLoader>();
        using (var stages = new InstallationReadStageCollector())
        using (var trace = new Activity("manual-location-ordinary-verification"))
        {
            trace.Start();
            Assert.IsNull(await ReadVerifiedLocationAsync(client).ConfigureAwait(false));
            await WaitForConditionAsync(async () =>
            {
                var verified = await ReadVerifiedLocationAsync(client).ConfigureAwait(false);
                if (verified is null) return false;
                Assert.AreEqual(before, verified);
                return true;
            }, "ordinary installation verification of the active location", TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(stages.ForTrace(trace.TraceId).Any(stage => stage.Name == "deployment-location.validate-retained"),
                "The ordinary installation request must have queued a real retained scan.");
        }
        var qualifiedAt = fixture.UtcNow;
        Assert.AreEqual(original, locations.Active);
        Assert.IsTrue(locations.Manual.Override!.PendingRestart);
        var subsequent = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root,
            earlier.CaptureSequence, qualifiedAt).ConfigureAwait(false);
        var subsequentRaw = subsequent.Artifacts.Single(artifact => artifact.Role == FrameArtifactRole.Raw);
        await AssertRetainedLocationAsync(fixture.Services, subsequentRaw.ArtifactId, original).ConfigureAwait(false);
        Assert.AreEqual("committed", subsequent.RawState);
        Assert.IsTrue(subsequent.ExposureStartedUtc >= qualifiedAt);

        var forced = await loader.LoadForRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(original, forced.DeploymentLocation);
        Assert.IsTrue(locations.Manual.Override!.PendingRestart);
        var protectedHistory = Path.Combine(fixture.Root, ".location", "deployment-location.v1.protected");
        var stoppedHistory = await File.ReadAllBytesAsync(protectedHistory).ConfigureAwait(false);
        await fixture.StopHostAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(stoppedHistory, await File.ReadAllBytesAsync(protectedHistory).ConfigureAwait(false));
        await fixture.RestartHostAsync().ConfigureAwait(false);

        var accessor = fixture.Services.GetRequiredService<ICameraAgentConfigurationAccessor>();
        await WaitForConditionAsync(() => accessor.IsConfigured, "capture startup to adopt the staged observer").ConfigureAwait(false);
        var restarted = fixture.Services.GetRequiredService<IDeploymentLocationStore>();
        var successor = restarted.Active;
        Assert.IsNotNull(successor);
        Assert.IsTrue(successor.Validate().IsValid);
        Assert.AreEqual(original.Version + 1, successor.Version);
        Assert.AreEqual("hualapai-cameraagent", successor.LocationId);
        var after = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root,
            subsequent.CaptureSequence, successor.EffectiveFromUtc).ConfigureAwait(false);
        Assert.IsFalse(restarted.Manual.Override!.PendingRestart);
        Assert.AreEqual(original, restarted.Resolve(original.ToProvenance(), successor.EffectiveFromUtc.AddMilliseconds(-1)));
        Assert.ThrowsExactly<InvalidDataException>(() => restarted.Resolve(original.ToProvenance(), successor.EffectiveFromUtc));
        Assert.AreEqual(successor, restarted.Resolve(successor.ToProvenance(), successor.EffectiveFromUtc));
        await AssertRetainedLocationAsync(fixture.Services, earlierRaw.ArtifactId, original).ConfigureAwait(false);
        await AssertRetainedLocationAsync(fixture.Services, subsequentRaw.ArtifactId, original).ConfigureAwait(false);
        await AssertRetainedLocationAsync(fixture.Services, after.Artifacts.Single(artifact => artifact.Role == FrameArtifactRole.Raw).ArtifactId,
            successor).ConfigureAwait(false);
        using var restartedClient = new HttpClient { BaseAddress = fixture.BaseAddress, Timeout = client.Timeout };
        Assert.AreEqual((successor.Version, successor.CanonicalSha256), await ReadVerifiedLocationAsync(restartedClient).ConfigureAwait(false));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task BoundStandaloneSiloCannotVerifyAStagedEditAfterTheLedgerDisappears()
    {
        await using var fixture = await StandaloneCameraAgentKestrelFixture.CreateAsync(
            captureInterval: "00:00:04", verifyInstallation: true).ConfigureAwait(false);
        var capture = await WaitForCompleteCaptureAsync(fixture.Services, fixture.Root).ConfigureAwait(false);
        var owner = await ReadOwnerAsync(fixture.Services).ConfigureAwait(false);
        var control = fixture.Services.GetRequiredService<CaptureAdmissionCoordinator>();
        var paused = await control.PauseAsync("review-ledger-pause", control.Snapshot.Version, owner.Id,
            "preserve the retained evidence during verification", CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Paused, paused.State);
        await WaitForDurableConvergenceAsync(fixture.Root).ConfigureAwait(false);

        var locations = fixture.Services.GetRequiredService<IDeploymentLocationStore>();
        var active = ReadActiveLocation(fixture.Services);
        var loader = fixture.Services.GetRequiredService<ICameraAgentConfigurationLoader>();
        var silo = fixture.Services.GetRequiredService<ICameraAgentSiloVerification>();
        var raw = capture.Artifacts.Single(artifact => artifact.Role == FrameArtifactRole.Raw);
        await AssertRetainedLocationAsync(fixture.Services, raw.ArtifactId, active).ConfigureAwait(false);
        using var client = new HttpClient { BaseAddress = fixture.BaseAddress, Timeout = TimeSpan.FromSeconds(120) };
        var edit = await locations.ApplyManualAsync(new ManualDeploymentLocationRequest(
            -31.2733, 149.07, 1165, "Australia/Sydney", active.Version, locations.Manual.ManualSequence,
            "retained-ledger-review", "standalone-owner", "Synthetic observer change"), CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(ManualDeploymentLocationStatus.Applied, edit.Status);
        await WaitForConditionAsync(async () =>
        {
            var current = await ReadVerifiedLocationAsync(client).ConfigureAwait(false);
            if (current is null) return false;
            Assert.AreEqual((active.Version, active.CanonicalSha256), current);
            return true;
        }, "ordinary Silo verification before the ledger is displaced", TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        await loader.DrainRetainedIntegrityScrubAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(silo.BindingVerified);
        Assert.IsTrue(locations.Manual.Override!.PendingRestart);

        var state = Path.Combine(fixture.Root, ".location");
        var history = Path.Combine(state, "deployment-location.v1.protected");
        var manual = Path.Combine(state, "manual-deployment-location.v1.protected");
        var marker = Path.Combine(fixture.Root, ".deployment-location.v1.identity");
        var historyBytes = await File.ReadAllBytesAsync(history).ConfigureAwait(false);
        var manualBytes = await File.ReadAllBytesAsync(manual).ConfigureAwait(false);
        var markerBytes = await File.ReadAllBytesAsync(marker).ConfigureAwait(false);
        var ledger = Path.Combine(state, "retained-integrity.v1.db");
        var displaced = ledger + ".displaced";
        var ledgerBytes = await File.ReadAllBytesAsync(ledger).ConfigureAwait(false);
        File.Move(ledger, displaced);
        Assert.IsFalse(File.Exists(ledger));

        Assert.IsNull(await ReadVerifiedLocationAsync(client).ConfigureAwait(false));
        // Exercise the real host queue using its existing explicit maintenance path,
        // which may retry during the cooldown from the first, successful proof.
        await loader.RequestRetainedIntegrityScrubAsync(force: true, CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(loader.RetainedIntegrityRecoveryRequired);
        using var recoveryRequest = new HttpRequestMessage(HttpMethod.Get, "/api/internal/owner-bootstrap/installation-verification");
        recoveryRequest.Headers.Add("X-HVO-Installation-Token", CameraAgentKestrelFixture.InstallationVerificationToken);
        using var recoveryResponse = await client.SendAsync(recoveryRequest).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, recoveryResponse.StatusCode);
        Assert.AreEqual("recovery-required", recoveryResponse.Headers.GetValues("X-HVO-Installation-Verification").Single());
        Assert.IsNull(recoveryResponse.Headers.RetryAfter);
        Assert.IsTrue(silo.BindingVerified, "The Silo binding alone must remain valid for this control.");
        Assert.IsFalse(File.Exists(ledger), "Ordinary verification cannot recreate the displaced ledger.");
        CollectionAssert.AreEqual(ledgerBytes, await File.ReadAllBytesAsync(displaced).ConfigureAwait(false));
        CollectionAssert.AreEqual(historyBytes, await File.ReadAllBytesAsync(history).ConfigureAwait(false));
        CollectionAssert.AreEqual(manualBytes, await File.ReadAllBytesAsync(manual).ConfigureAwait(false));
        CollectionAssert.AreEqual(markerBytes, await File.ReadAllBytesAsync(marker).ConfigureAwait(false));
        Assert.AreEqual(active, locations.Active);
        Assert.IsTrue(locations.Manual.Override!.PendingRestart);
        await AssertRetainedLocationAsync(fixture.Services, raw.ArtifactId, active).ConfigureAwait(false);
    }

    private static async Task<(long Version, string Sha256)?> ReadVerifiedLocationAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/internal/owner-bootstrap/installation-verification");
        request.Headers.Add("X-HVO-Installation-Token", CameraAgentKestrelFixture.InstallationVerificationToken);
        if (Activity.Current?.Id is { } traceparent) request.Headers.Add("traceparent", traceparent);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            Assert.AreEqual("scrub-pending", response.Headers.GetValues("X-HVO-Installation-Verification").Single());
            Assert.AreEqual(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
            return null;
        }
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        return (body.RootElement.GetProperty("deploymentLocationVersion").GetInt64(),
            body.RootElement.GetProperty("deploymentLocationSha256").GetString()!);
    }

    private static async Task AssertRetainedLocationAsync(IServiceProvider services, Guid artifactId, DeploymentLocationSnapshot expected)
    {
        var descriptor = (await ReadManifestAsync(services, artifactId).ConfigureAwait(false)).Descriptor;
        Assert.AreEqual(expected.ToProvenance(), descriptor.Location);
        var locations = services.GetRequiredService<IDeploymentLocationStore>();
        Assert.AreEqual(expected, locations.Resolve(descriptor.Location!, descriptor.Timing.ExposureStartedUtc));
        var bytes = await services.GetRequiredService<SiloArtifactStorage>().ReadRawAsync(descriptor, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(bytes);
        Assert.AreEqual(descriptor.Layout.ByteLength, bytes.LongLength);
    }
}
