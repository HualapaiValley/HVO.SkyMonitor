using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Identity;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    private const string SiloOperationsRoute = "/api/v1/operations/silo";
    private static readonly string[] ExpectedRestoreOutcomes = ["failed", "complete"];

    private static async Task AssertInstalledOperationsAsync(CameraAgentIntegrationFixture host, CameraAgentSiloRestoreRequest request,
        (string Access, string Secret) credentials, OperationsCapacity capacity, CancellationToken token)
    {
        var restoreOutcomes = new ConcurrentQueue<string>();
        using var metrics = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "camera_agent.silo.restore.batches") listener.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is string outcome) restoreOutcomes.Enqueue(outcome);
        });
        metrics.Start();
        using var scope = host.CreateCameraAgentScope();
        var keys = scope.ServiceProvider.GetRequiredService<CameraAgentApiKeyStore>();
        var writerKey = (await keys.CreateAsync(host.OwnerId, "ops write", ApiKeyAccessLevel.ReadWrite, token).ConfigureAwait(false)).Token;
        var readerKey = (await keys.CreateAsync(host.OwnerId, "ops read", ApiKeyAccessLevel.Read, token).ConfigureAwait(false)).Token;
        using var writer = host.CreateCameraAgentClient();
        writer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", writerKey);
        using var reader = host.CreateCameraAgentClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", readerKey);
        using var unauthenticated = host.CreateCameraAgentClient();
        using (var refused = await unauthenticated.GetAsync(new Uri(SiloOperationsRoute + "/status", UriKind.Relative), token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);

        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        foreach (var foreignOwner in new[] { false, true })
        {
            var email = foreignOwner ? "owner@wrong-site.test" : "viewer@cameraagent.integration.test";
            var otherUser = new ApplicationUser { UserName = email, Email = email, IsSiteOwner = foreignOwner };
            Assert.IsTrue((await users.CreateAsync(otherUser).ConfigureAwait(false)).Succeeded);
            using var other = host.CreateCameraAgentClient();
            other.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, otherUser.Id);
            using var refused = await other.GetAsync(new Uri(SiloOperationsRoute + "/retention", UriKind.Relative), token).ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        using var ownerSession = host.CreateCameraAgentClient();
        ownerSession.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, host.OwnerId);
        using (var refused = await ownerSession.PutAsJsonAsync(SiloOperationsRoute + "/retention/policy",
            new CameraAgentSiloRetentionPolicy(true, []), token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);

        var runtime = scope.ServiceProvider.GetRequiredService<ICameraAgentSiloOperations>();
        await WaitUntilAsync(() => Task.FromResult(runtime.ReadStatus().LocalPublicationState == "silo-ready"), token).ConfigureAwait(false);
        var status = await reader.GetFromJsonAsync<CameraAgentSiloOperationsStatus>(SiloOperationsRoute + "/status", token).ConfigureAwait(false);
        Assert.IsNotNull(status);
        Assert.AreEqual("local-only", status.Profile);
        Assert.IsTrue(status.LocalDisplayReady);
        Assert.AreEqual("disabled", status.Archive.State);
        Assert.IsTrue(status.Capacity?.InstallerReserveBytes > 0);

        using (var denied = await reader.PostAsJsonAsync(SiloOperationsRoute + "/restore/plan", request, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        using var planResponse = await writer.PostAsJsonAsync(SiloOperationsRoute + "/restore/plan", request, token).ConfigureAwait(false);
        planResponse.EnsureSuccessStatusCode();
        var plan = await planResponse.Content.ReadFromJsonAsync<CameraAgentSiloRestorePlan>(token).ConfigureAwait(false);
        Assert.IsNotNull(plan);
        Assert.IsGreaterThan(0L, plan.OnlineBytes);
        var input = plan.Objects.SelectMany(static item => item.Inputs).Single(static input => input.Role == "raw");
        var batch = new CameraAgentSiloRestoreBatch(request with { Cursor = plan.Page }, plan.SelectionSha256, plan.AvailabilitySha256);
        using (var denied = await reader.PostAsJsonAsync(SiloOperationsRoute + "/restore/batch", batch, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        var foreign = batch with { Request = request with { Cursor = plan.Page with { BindingId = Guid.NewGuid().ToString("N") } } };
        using (var denied = await writer.PostAsJsonAsync(SiloOperationsRoute + "/restore/batch", foreign, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        using (var restored = await writer.PostAsJsonAsync(SiloOperationsRoute + "/restore/batch", batch, token).ConfigureAwait(false))
        {
            restored.EnsureSuccessStatusCode();
            Assert.AreEqual("complete", (await restored.Content.ReadFromJsonAsync<CameraAgentSiloRestoreResult>(token).ConfigureAwait(false))?.State);
        }

        CollectionAssert.AreEqual(ExpectedRestoreOutcomes, restoreOutcomes.ToArray());

        var held = await reader.GetFromJsonAsync<CameraAgentSiloRetentionSettings>(SiloOperationsRoute + "/retention", token).ConfigureAwait(false);
        Assert.IsTrue(held?.Policy.ExpiryHeld);
        var policy = new CameraAgentSiloRetentionPolicy(true, [new("raw", TimeSpan.FromDays(1), true, false)]);
        using (var preview = await reader.PostAsJsonAsync(SiloOperationsRoute + "/retention/preview",
            new CameraAgentSiloRetentionPreview(DateTimeOffset.UtcNow, true, policy), token).ConfigureAwait(false))
        {
            preview.EnsureSuccessStatusCode();
            var decisions = await preview.Content.ReadFromJsonAsync<CameraAgentSiloRetentionCandidate[]>(token).ConfigureAwait(false);
            Assert.IsTrue(decisions?.Any(static candidate => candidate.Roles.Contains("raw")) == true);
        }
        var afterPreview = await reader.GetFromJsonAsync<CameraAgentSiloRetentionSettings>(SiloOperationsRoute + "/retention", token)
            .ConfigureAwait(false);
        Assert.IsEmpty(afterPreview!.Policy.Roles);
        using (var denied = await reader.PutAsJsonAsync(SiloOperationsRoute + "/retention/policy", policy, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var applied = await writer.PutAsJsonAsync(SiloOperationsRoute + "/retention/policy", policy, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.NoContent, applied.StatusCode);
        var pin = new CameraAgentSiloPin("operator-pin", input.Kind, input.Id, input.Revision, true, "private-pin-note");
        using (var invalid = await writer.PutAsJsonAsync(SiloOperationsRoute + "/retention/pin",
            pin with { ArtifactId = Guid.NewGuid().ToString("D") }, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var added = await writer.PutAsJsonAsync(SiloOperationsRoute + "/retention/pin", pin, token).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.NoContent, added.StatusCode);
        var pinned = await reader.GetStringAsync(new Uri(SiloOperationsRoute + "/retention", UriKind.Relative), token).ConfigureAwait(false);
        Assert.Contains(pin.PinId, pinned, StringComparison.Ordinal);
        Assert.DoesNotContain(pin.Reason, pinned, StringComparison.Ordinal);
        using (var released = await writer.PutAsJsonAsync(SiloOperationsRoute + "/retention/pin", pin with { Active = false }, token)
            .ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.NoContent, released.StatusCode);

        capacity.Pressure = true;
        await WaitUntilAsync(() => Task.FromResult(runtime.ReadStatus().Alarms.Contains("disk-pressure")), token).ConfigureAwait(false);
        var pressure = runtime.ReadStatus();
        Assert.IsTrue(pressure.LocalDisplayReady);
        Assert.AreEqual("disk-pressure", pressure.CaptureAdmissionState);
        using var health = await unauthenticated.GetAsync(new Uri("/health", UriKind.Relative), token).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        using var alive = await unauthenticated.GetAsync(new Uri("/alive", UriKind.Relative), token).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, alive.StatusCode);
        var publicHealth = await health.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var detail = JsonDocument.Parse(publicHealth);
        var disk = detail.RootElement.GetProperty("checks").EnumerateArray().Single(static check =>
            check.GetProperty("name").GetString() == "disk-pressure");
        Assert.AreEqual("Unhealthy", disk.GetProperty("status").GetString());
        var operatorStatus = await reader.GetStringAsync(new Uri(SiloOperationsRoute + "/status", UriKind.Relative), token).ConfigureAwait(false);
        var restorePlanJson = await planResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        foreach (var privateValue in new[] { host.StorageRoot, credentials.Access, credentials.Secret, readerKey!, writerKey! })
        {
            Assert.DoesNotContain(privateValue, publicHealth, StringComparison.Ordinal);
            Assert.DoesNotContain(privateValue, operatorStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(privateValue, restorePlanJson, StringComparison.Ordinal);
        }

        capacity.Pressure = false;
        await WaitUntilAsync(() => Task.FromResult(!runtime.ReadStatus().Alarms.Contains("disk-pressure")), token).ConfigureAwait(false);
        Assert.AreEqual("accepting", runtime.ReadStatus().CaptureAdmissionState);
    }

    private sealed class OperationsCapacity : IStorageCapacityProvider
    {
        internal volatile bool Pressure;

        public StorageCapacity GetCapacity(string path) => Pressure
            ? new(100 * SiloDiskBudget.GiB, 2 * SiloDiskBudget.GiB)
            : new FileSystemStorageCapacityProvider().GetCapacity(path);
    }
}
