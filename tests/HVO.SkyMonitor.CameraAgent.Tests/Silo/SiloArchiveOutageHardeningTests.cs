using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestProperty("Area", "Silo")]
[TestCategory("Unit")]
public sealed class SiloArchiveOutageHardeningTests
{
    public TestContext TestContext { get; set; } = null!;

    private static readonly CameraAgentSiloArchiveRead Read = new(new(SiloArchiveFixture.StoreId, SiloArchiveFixture.Bucket,
        "group", "1", 1, 2, 0, 1, 3, "receipt-version", new string('a', 64)), "artifact", "1");

    [TestMethod]
    [DataRow("timeout")]
    [DataRow("sdk-timeout")]
    [DataRow("wrapped-timeout")]
    [DataRow("socket")]
    [DataRow("wrapped-socket")]
    [DataRow("handshake-timeout")]
    public async Task ArchiveRequestsClassifyConnectionFailuresAndPreserveCallerCancellation(string failure)
    {
        var token = TestContext.CancellationToken;
        Exception fault = failure switch
        {
            "timeout" => new TimeoutException(),
            "sdk-timeout" => new AmazonClientException("request failed", new TimeoutException()),
            "wrapped-timeout" => new InvalidOperationException("request failed", new TimeoutException()),
            "socket" => new SocketException((int)SocketError.ConnectionReset),
            "wrapped-socket" => new HttpRequestException("connection failed", new SocketException((int)SocketError.ConnectionReset)),
            "handshake-timeout" => new HttpRequestException(HttpRequestError.SecureConnectionError, "handshake stalled", new TimeoutException()),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var marker = new SiloArchiveMarker(SiloArchiveStore.MarkerFormat, Read.Receipt.StoreId, Read.Receipt.Bucket,
            new string('b', 64), SiloArchiveStore.RetentionPolicy);
        var locator = new SiloExactLocator(marker.StoreId, marker.Bucket, "p/full/member", "version");
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.Dispose());
        client.Setup(s3 => s3.GetBucketVersioningAsync(It.IsAny<GetBucketVersioningRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetBucketVersioningResponse { VersioningConfig = new() { Status = VersionStatus.Enabled } });
        client.Setup(s3 => s3.GetObjectLockConfigurationAsync(It.IsAny<GetObjectLockConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetObjectLockConfigurationResponse { ObjectLockConfiguration = new() { ObjectLockEnabled = ObjectLockEnabled.Enabled } });
        client.Setup(s3 => s3.GetLifecycleConfigurationAsync(It.IsAny<GetLifecycleConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(fault);
        client.Setup(s3 => s3.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(fault);
        client.Setup(s3 => s3.GetObjectLegalHoldAsync(It.IsAny<GetObjectLegalHoldRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(fault);
        var body = new Mock<Stream>();
        body.Setup(stream => stream.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>())).ThrowsAsync(fault);
        client.Setup(s3 => s3.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new GetObjectResponse { VersionId = locator.VersionId, ResponseStream = body.Object });
        using var store = new SiloArchiveStore(client.Object, marker, TimeProvider.System, Mock.Of<IDisposable>());
        await AssertUnreachableAsync(() => store.VerifyAsync(token).AsTask()).ConfigureAwait(false);
        await AssertUnreachableAsync(() => store.ReadRetentionAsync(locator, token).AsTask()).ConfigureAwait(false);
        await AssertUnreachableAsync(() => store.WasExpiredAsync(locator, token).AsTask()).ConfigureAwait(false);
        await AssertUnreachableAsync(() => store.ReadSegmentAsync(new(new(1, 2), Read.Receipt.ReceiptSha256, locator.VersionId), token).AsTask())
            .ConfigureAwait(false);
        var identity = new SiloObjectIdentity(SiloIdentityKind.Member, "artifact", "1", Read.Receipt.ReceiptSha256, 1);
        await AssertUnreachableAsync(() => store.ProbeAsync(identity, locator, captureBytes: false, token).AsTask()).ConfigureAwait(false);
        Assert.IsFalse(await store.HasLegalHoldAsync(locator, token).ConfigureAwait(false));

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        client.Setup(s3 => s3.GetLifecycleConfigurationAsync(It.IsAny<GetLifecycleConfigurationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await caller.CancelAsync().ConfigureAwait(false);
                throw fault;
            });
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => store.VerifyAsync(caller.Token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(caller.Token, cancelled.CancellationToken);
    }

    private static async Task AssertUnreachableAsync(Func<Task> request)
    {
        var refused = await Assert.ThrowsExactlyAsync<SiloArchiveException>(request).ConfigureAwait(false);
        Assert.AreEqual("blocked", refused.State);
        Assert.AreEqual("archive-unreachable", refused.Reason);
    }

    [TestMethod]
    public async Task DownloadWithStalledHandshakeBlocksAndASecondCallerCanCancelInFlight()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var fixture = await SiloArchiveFixture.StartAsync(new string('a', 64), token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        fixture.Settings["Endpoint"] = new UriBuilder("https", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port).Uri.AbsoluteUri;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, TimeProvider.System, NullLogger<SiloArchiveWorker>.Instance);
        var download = worker.ReadAsync(Read, token).AsTask();
        using var stalled = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
        using var blocked = await download.ConfigureAwait(false);
        Assert.AreEqual("blocked", blocked.State);
        Assert.IsNull(blocked.Content);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var retry = worker.ReadAsync(Read, caller.Token).AsTask();
        using var stalledRetry = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
        await caller.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => retry).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OutageDiscoversNewCapturesOnceWithoutMaskingArchiveOrWriterHistoryFailures()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var bucket = new SiloInfrastructureFixture.Bucket();
        var settings = SiloInstalledSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(bucket.Configuration)
            .Build().GetSection("CameraAgent:Silo"));
        using var source = new SiloInstalledStorage(settings,
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = Path.Combine(silo.RootPath, "installed") }),
            silo.Clock, faults: null, decorateReadStore: null, new SiloInstalledStore(settings, bucket.Store, _ => ValueTask.FromResult(true)),
            silo.Payloads, capacity: SiloInfrastructureFixture.InMemoryCapacity);
        await source.VerifyReadinessAsync(token).ConfigureAwait(false);
        var fixture = await SiloArchiveFixture.StartAsync(source.Binding.BindingId, token).ConfigureAwait(false);
        await using var lease = fixture.ConfigureAwait(false);
        fixture.UnavailableKey = SiloArchiveStore.MarkerKey;
        using var services = new ServiceCollection().AddSingleton(source).BuildServiceProvider();
        using var worker = new SiloArchiveWorker(fixture.Configuration, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        var empty = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("archive-unreachable", empty.Reason);
        Assert.AreEqual(0L, empty.BacklogCount);
        Assert.IsNull(empty.OldestBacklogAgeSeconds);
        var expectedBytes = 0L;
        for (var count = 1; count <= 2; count++)
        {
            expectedBytes += await PublishCaptureAsync(count).ConfigureAwait(false);
            silo.Clock.Advance(TimeSpan.FromSeconds(7));
            var status = await worker.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual("blocked", status.State);
            Assert.AreEqual("archive-unreachable", status.Reason);
            Assert.AreEqual((long)count, status.BacklogCount);
            Assert.AreEqual(expectedBytes, status.BacklogBytes);
            Assert.AreEqual(count * 7L, status.OldestBacklogAgeSeconds);
            Assert.IsNull(status.VerifiedCutoff);
            Assert.AreEqual(status, await worker.RunCycleAsync(token).ConfigureAwait(false));
        }

        var index = new SiloArchiveIndex(source.PhysicalState.Resolve(fixture.Marker.StoreId + ".db"), fixture.Marker);
        await index.SavePrefixAsync(new(2, 1), new string('c', 64), token).ConfigureAwait(false);
        await PublishCaptureAsync(3).ConfigureAwait(false);
        var diverged = await worker.RunCycleAsync(token).ConfigureAwait(false);
        Assert.AreEqual("failed", diverged.State);
        Assert.AreEqual("archive-prefix-outside-writer-history", diverged.Reason);
        Assert.AreEqual(2L, diverged.BacklogCount);
        Assert.IsNull(await worker.FindAsync(SiloDrafts.CaptureGroup(3), "r1", token).ConfigureAwait(false));

        async Task<long> PublishCaptureAsync(int number)
        {
            var draft = SiloDrafts.Capture(silo.Payloads, number);
            await source.Publisher.StageAsync(draft, token).ConfigureAwait(false);
            var publication = await source.Publisher.PublishAsync(draft.GroupId, draft.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(SiloStagedState.Visible, publication.State);
            var manifest = await source.Index.ReadRoleAsync(new(SiloIdentityKind.Manifest, draft.GroupId, draft.RevisionId), token)
                .ConfigureAwait(false);
            Assert.IsNotNull(manifest);
            return manifest.Length + draft.Members.Sum(static member => member.Length);
        }
    }

    [TestMethod]
    [DataRow("blocked")]
    [DataRow("timeout")]
    [DataRow("io")]
    [DataRow("database")]
    [DataRow("invalid-operation")]
    [DataRow("request-deadline")]
    [DataRow("caller-cancelled")]
    public async Task ArchiveDownloadReturnsBlockedJsonForUnavailableReadsAndPropagatesCallerCancellation(string outcome)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var token = caller.Token;
        var archive = new Mock<ICameraAgentSiloArchive>(MockBehavior.Strict);
        archive.Setup(service => service.ReadAsync(Read, token)).Returns(() => outcome switch
        {
            "blocked" => ValueTask.FromResult(new CameraAgentSiloArchiveContent("blocked")),
            "timeout" => throw new TimeoutException(),
            "io" => throw new IOException(),
            "database" => throw new SqliteException("unavailable", 5),
            "invalid-operation" => throw new InvalidOperationException(),
            "request-deadline" or "caller-cancelled" => throw new OperationCanceledException(token),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        });
        using var services = new ServiceCollection().AddLogging().AddSingleton(archive.Object).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var config = new ConfigurationManager { ["LifecycleControl:Token"] = "test-installation" };
        context.Request.Headers["X-HVO-Installation-Token"] = config["LifecycleControl:Token"];
        if (outcome == "caller-cancelled")
        {
            await caller.CancelAsync().ConfigureAwait(false);
            var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                CameraAgentLifecycleEndpoints.ReadArchiveAsync(Read, context, config, token)).ConfigureAwait(false);
            Assert.AreEqual(token, cancelled.CancellationToken);
            return;
        }
        using var body = new MemoryStream();
        context.Response.Body = body;
        var result = await CameraAgentLifecycleEndpoints.ReadArchiveAsync(Read, context, config, token).ConfigureAwait(false);
        await result.ExecuteAsync(context).ConfigureAwait(false);
        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        body.Position = 0;
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
        Assert.AreEqual("blocked", json.RootElement.GetProperty("state").GetString());
    }
}
