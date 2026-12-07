using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.S3.Model;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Configuration;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests.Silo;

public sealed partial class SiloStockStoreTests
{
    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, true, true)]
    public async Task InstalledCenteredCaptureSpoolsThroughSiloOutageAndPublishesEachCaptureOnce(
        bool rawAlreadyPublished, bool color, bool fillPublicationSpool)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        using var directory = new ArchiveTestDirectory();
        var root = directory.Path;
        var access = RandomHex(12);
        var secret = RandomHex(24);
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        var stock = BuildStockContainer(access, secret, "on", hostPort: port);
        await using var stockLease = stock.ConfigureAwait(false);
        await stock.StartAsync(token).ConfigureAwait(false);
        var endpoint = Endpoint(stock);
        Assert.AreEqual(port, endpoint.Port);
        using var admin = SiloS3ObjectStore.CreateClient(endpoint, access, secret);
        var instance = Guid.NewGuid();
        var binding = new SiloStorageBinding(instance.ToString("D"), CameraAgentSiloBinding.StoreIdFor(instance),
            CameraAgentSiloBinding.BucketFor(instance));
        await CreateVersionedBucketAsync(admin, binding.Bucket, token).ConfigureAwait(false);
        var writer = await CreateWriterAsync(stock, binding, token).ConfigureAwait(false);
        await InstallBindingAsync(admin, binding, writer.Access, token).ConfigureAwait(false);
        var pause = Guid.NewGuid();
        var lifecycleToken = RandomHex(24);
        var settings = InstalledSettings(binding, endpoint, writer, pause, lifecycleToken);
        const int maximumStagedFiles = 8;
        const int cadenceSeconds = 5;
        settings["CameraAgent:Silo:MaximumStagedFiles"] = maximumStagedFiles.ToString(CultureInfo.InvariantCulture);
        var previousKeys = Environment.GetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable);
        var previousLocalSettings = Environment.GetEnvironmentVariable(DeploymentLocalSettings.PathVariable);
        var journal = new SqliteRawCaptureJournal(Path.Combine(root, "journal", "raw-ingress.db"), 5, usesSilo: true);
        var barrier = new OutagePublicationBarrier(!rawAlreadyPublished, token);
        try
        {
            var keys = Directory.CreateDirectory(Path.Combine(root, "settings"));
            foreach (var (key, value) in settings)
                await File.WriteAllTextAsync(Path.Combine(keys.FullName, key.Replace(":", "__", StringComparison.Ordinal)), value, token)
                    .ConfigureAwait(false);
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, keys.FullName);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, Path.Combine(root, DeploymentLocalSettings.FileName));

            using var fixture = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
            await fixture.InitializeAsync(services =>
            {
                services.AddSingleton<ICaptureProcessingFaultInjector>(barrier);
                services.AddSingleton<ISiloFaults>(barrier);
            }, settings, root, json =>
            {
                var configuration = JsonNode.Parse(CenteredConfiguration(json, color))!;
                var cadence = TimeSpan.FromSeconds(cadenceSeconds).ToString("c", CultureInfo.InvariantCulture);
                configuration["rig"]!["pipeline"]!["captureInterval"] = cadence;
                configuration["schedule"]!["setpointProfiles"]![0]!["captureInterval"] = cadence;
                return configuration.ToJsonString();
            }).ConfigureAwait(false);
            using var scope = fixture.CreateCameraAgentScope();
            var services = scope.ServiceProvider;
            var storage = services.GetRequiredService<SiloInstalledStorage>();
            var ingress = services.GetRequiredService<RawCaptureIngress>();
            var lanes = services.GetRequiredService<CaptureLaneState>();
            var operations = services.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            using var client = fixture.CreateCameraAgentClient();
            client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", lifecycleToken);
            await WaitUntilAsync(async () =>
            {
                using var response = await client.GetAsync(VerifyInstallationRoute, token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return false;
                response.EnsureSuccessStatusCode();
                return true;
            }, token).ConfigureAwait(false);
            using var resume = await client.PostAsJsonAsync(LifecyclePrefix + "/first-resume",
                new { FirstBootId = pause, ExpectedVersion = 1 }, token).ConfigureAwait(false);
            resume.EnsureSuccessStatusCode();

            IReadOnlyList<RawIngressJournalEntry> whenStopped;
            Guid outstandingExecution;
            var fillerCount = 0;
            try
            {
                await barrier.ProcessingStarted.Task.WaitAsync(token).ConfigureAwait(false);
                var outstanding = (await journal.ReadAllAsync(token).ConfigureAwait(false)).MinBy(static entry => entry.CaptureSequence)!;
                Assert.IsNotNull(CaptureContractJson.ParseManifest(outstanding.ManifestJson).Document?.Manifest.CenteredExposure);
                var executionId = await operations.ReadLiveExecutionIdAsync(outstanding.CaptureId, token).ConfigureAwait(false);
                Assert.IsNotNull(executionId);
                outstandingExecution = executionId.Value;
                Assert.AreEqual("leased", (await journal.ReadLaneOutcomesAsync(outstanding.CaptureId, token).ConfigureAwait(false))
                    .Single(static lane => lane.Lane == "standard").State);
                if (rawAlreadyPublished)
                    await WaitUntilAsync(async () => !await journal.HasPendingSiloAdmissionAsync(outstanding.CaptureId, token)
                        .ConfigureAwait(false), token).ConfigureAwait(false);
                if (fillPublicationSpool)
                    await barrier.RawStaged.Task.WaitAsync(token).ConfigureAwait(false);
                Assert.AreEqual(!rawAlreadyPublished, File.Exists(Path.Combine(root, outstanding.PayloadRelativePath)));
                await stock.StopAsync(token).ConfigureAwait(false);
                whenStopped = await journal.ReadAllAsync(token).ConfigureAwait(false);
                if (fillPublicationSpool)
                    fillerCount = await FillPublicationSpoolAsync(storage, maximumStagedFiles, token).ConfigureAwait(false);
            }
            finally
            {
                barrier.Release();
            }

            var expectedWait = fillPublicationSpool ? "silo-staging-pressure" : "silo-store-unavailable";
            await WaitUntilAsync(async () =>
            {
                var execution = await operations.ReadExecutionAsync(outstandingExecution, token).ConfigureAwait(false);
                Assert.IsNotNull(execution);
                Assert.AreNotEqual(ProcessingGraphExecutionStatus.Failed, execution.Status, execution.FailureReason);
                if (execution.FailureReason != expectedWait) return false;
                Assert.AreEqual(ProcessingGraphExecutionStatus.Pending, execution.Status);
                Assert.AreEqual(0, execution.AttemptCount);
                return true;
            }, token).ConfigureAwait(false);
            var ingressState = services.GetRequiredService<RawIngressState>();
            await WaitUntilAsync(() => Task.FromResult(ingress.SiloPressureRelease is not null &&
                ingressState.Snapshot.Reason == "silo-staging-pressure"), token).ConfigureAwait(false);
            var hold = ingress.SiloPressureRelease;
            Assert.IsNotNull(hold);
            Assert.IsFalse(hold.IsCompleted);
            Assert.AreEqual(CaptureLaneAvailability.Healthy, lanes.Snapshot.Availability);
            Assert.AreEqual(0L, lanes.Snapshot.QuarantineCount);

            var offline = await journal.ReadAllAsync(token).ConfigureAwait(false);
            var admittedOffline = offline.Where(entry => whenStopped.All(prior => prior.CaptureId != entry.CaptureId)).ToArray();
            Assert.IsGreaterThanOrEqualTo(2, admittedOffline.Length);
            var staged = await journal.ReadPendingSiloAdmissionsAsync(maximumStagedFiles, token).ConfigureAwait(false);
            Assert.HasCount(maximumStagedFiles / 2, staged, "The configured file limit sets the admission pressure threshold.");
            foreach (var entry in staged)
            {
                Assert.AreEqual("committed", entry.State);
                Assert.IsNotNull(CaptureContractJson.ParseManifest(entry.ManifestJson).Document?.Manifest.CenteredExposure);
                using var payload = File.OpenRead(Path.Combine(root, entry.PayloadRelativePath));
                Assert.AreEqual(entry.PayloadSha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(payload, token).ConfigureAwait(false)),
                    ignoreCase: true);
            }
            await AssertExposureWaitsAsync(services.GetRequiredService<CaptureAdmissionCoordinator>(), token).ConfigureAwait(false);
            await services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().StopAsync(token).ConfigureAwait(false);
            Assert.HasCount(offline.Count, await journal.ReadAllAsync(token).ConfigureAwait(false));
            TestContext.WriteLine($"Silo stopped at {endpoint}. Admitted {admittedOffline.Length} captures offline; ordinary hold at {staged.Count} staged captures.");

            await stock.StartAsync(token).ConfigureAwait(false);
            Assert.AreEqual(endpoint, Endpoint(stock));
            await hold.WaitAsync(token).ConfigureAwait(false);
            await WaitUntilAsync(async () =>
            {
                foreach (var entry in offline)
                {
                    var work = (await journal.ReadLaneOutcomesAsync(entry.CaptureId, token).ConfigureAwait(false))
                        .Single(static lane => lane.Lane == "standard");
                    Assert.AreNotEqual("quarantined", work.State);
                    if (work.State != "completed" || await journal.HasPendingSiloAdmissionAsync(entry.CaptureId, token).ConfigureAwait(false))
                        return false;
                }
                return true;
            }, token).ConfigureAwait(false);
            Assert.IsNull(ingress.SiloPressureRelease);
            Assert.AreEqual(CaptureLaneAvailability.Healthy, lanes.Snapshot.Availability);

            var publications = await ReadStockPublicationsAsync(storage, token).ConfigureAwait(false);
            Assert.HasCount(publications.Count, publications.Select(static publication => (publication.GroupId, publication.RevisionId)).Distinct());
            Assert.HasCount(offline.Count, publications.Where(static publication => publication.GroupKind == "raw-capture"));
            var checkedVersions = new HashSet<SiloExactLocator>();
            var fillers = publications.Where(static publication => publication.GroupKind == "outage-fixture").ToArray();
            Assert.HasCount(fillerCount, fillers);
            foreach (var filler in fillers)
                await VerifyPublicationAsync(filler).ConfigureAwait(false);
            if (color)
            {
                var execution = await operations.ReadExecutionDetailAsync(outstandingExecution, token).ConfigureAwait(false);
                Assert.IsNotNull(execution);
                var calibrationNode = execution.Nodes.Single(static node => node.NodeId == "Calibration");
                Assert.AreEqual("Completed", calibrationNode.Status, calibrationNode.Reason);
                var bundles = publications.Where(static publication => publication.GroupKind == "calibration-bundle").ToArray();
                Assert.HasCount(1, bundles);
                await VerifyPublicationAsync(bundles[0]).ConfigureAwait(false);
                foreach (var reference in publications.Where(static publication => publication.GroupKind == "calibration-artifact"))
                    await VerifyPublicationAsync(reference).ConfigureAwait(false);
            }
            foreach (var entry in offline)
            {
                var raw = publications.Single(publication => publication.GroupId == entry.CaptureId.ToString("N"));
                Assert.AreEqual(entry.PayloadSha256, raw.Members.Single(member => member.ArtifactRevision == entry.DescriptorSha256).Sha256,
                    ignoreCase: true);
                Assert.AreEqual(SiloHash.Sha256(entry.ManifestJson),
                    raw.Members.Single(static member => member.ArtifactRevision == SiloArtifactStorage.RawEvidenceRevision).Sha256);
                Assert.IsFalse(File.Exists(Path.Combine(root, entry.PayloadRelativePath)));
                Assert.IsFalse(File.Exists(Path.Combine(root, entry.SidecarRelativePath)));
                await VerifyPublicationAsync(raw).ConfigureAwait(false);

                var executionId = await operations.ReadLiveExecutionIdAsync(entry.CaptureId, token).ConfigureAwait(false);
                Assert.IsNotNull(executionId);
                var archiveId = CaptureContractJson.ComputeCanonicalJsonSha256(JsonSerializer.SerializeToElement(new
                {
                    executionId,
                    nodeId = "LocalStorage"
                }));
                var archive = publications.Single(publication => publication.GroupId == SiloCenteredViews.LowerHex(archiveId));
                await VerifyPublicationAsync(archive).ConfigureAwait(false);
            }
            TestContext.WriteLine($"Recovered {offline.Count} raw captures and their centered archives. Verified {checkedVersions.Count} distinct exact Silo versions.");

            async Task VerifyPublicationAsync(SiloPublishRecord publication)
            {
                var reopened = await storage.Catalog.ReopenAsync(publication.GroupId, publication.RevisionId, token).ConfigureAwait(false);
                Assert.IsTrue(reopened.Reopenable, $"{publication.GroupKind} {publication.GroupId}/{publication.RevisionId}");
                await VerifyExactAsync(publication.Manifest.Locator, publication.Manifest.Sha256).ConfigureAwait(false);
                foreach (var item in reopened.Items.Where(static item => item.Required))
                {
                    Assert.IsNotNull(item.ServedFrom);
                    await VerifyExactAsync(item.ServedFrom, item.Sha256).ConfigureAwait(false);
                }
            }

            async Task VerifyExactAsync(SiloExactLocator locator, string sha256)
            {
                if (!checkedVersions.Add(locator)) return;
                using var read = await admin.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = locator.Bucket,
                    Key = locator.Key,
                    VersionId = locator.VersionId
                }, token).ConfigureAwait(false);
                Assert.AreEqual(locator.VersionId, read.VersionId);
                Assert.AreEqual(sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(read.ResponseStream, token).ConfigureAwait(false)),
                    ignoreCase: true);
                CollectionAssert.AreEqual(new[] { locator.VersionId },
                    await ReadArchiveVersionIdsAsync(admin, locator.Bucket, locator.Key, token).ConfigureAwait(false));
            }
        }
        finally
        {
            barrier.Release();
            Environment.SetEnvironmentVariable(DeploymentKeyPerFile.DirectoryVariable, previousKeys);
            Environment.SetEnvironmentVariable(DeploymentLocalSettings.PathVariable, previousLocalSettings);
        }
    }

    private static async Task<int> FillPublicationSpoolAsync(SiloInstalledStorage storage, int maximumStagedFiles, CancellationToken token)
    {
        var claimed = await storage.State.ListClaimedPayloadTokensAsync(token).ConfigureAwait(false);
        Assert.IsNotEmpty(claimed, "The committed raw publication must already occupy spool files.");
        var now = DateTimeOffset.UtcNow;
        for (var index = claimed.Count; index < maximumStagedFiles; index++)
        {
            var id = Guid.NewGuid();
            var bytes = id.ToByteArray();
            var member = SiloArtifactStorage.Member(id, "1", "fixture", SiloRetentionClass.Full,
                "application/octet-stream", bytes.Length, SiloHash.Sha256(bytes));
            var draft = new SiloGroupDraft("outage-fixture", id.ToString("N"), "1", now, now, now, [member], [], new([]));
            Assert.IsTrue(await storage.Publisher.StageAsync(draft,
                (_, ct) => SiloArtifactStorage.OpenMemoryAsync(bytes, ct), token).ConfigureAwait(false));
        }
        Assert.HasCount(maximumStagedFiles, await storage.State.ListClaimedPayloadTokensAsync(token).ConfigureAwait(false));
        return maximumStagedFiles - claimed.Count;
    }

    private sealed class OutagePublicationBarrier(bool holdRawStaging, CancellationToken token)
        : ICaptureProcessingFaultInjector, ISiloFaults
    {
        internal TaskCompletionSource ProcessingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RawStaged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Inject(CaptureProcessingFaultPoint point, string nodeId)
        {
            if (point == CaptureProcessingFaultPoint.BeforeNodeExecution && ProcessingStarted.TrySetResult())
                _released.Task.Wait(token);
        }

        public void Hit(SiloFaultPoint point)
        {
            if (holdRawStaging && point == SiloFaultPoint.AfterPayloadVerified && !_released.Task.IsCompleted)
            {
                RawStaged.TrySetResult();
                throw new IOException("Hold the first raw capture in local staging until stock Silo stops.");
            }
        }

        internal void Release() => _released.TrySetResult();
    }
}
