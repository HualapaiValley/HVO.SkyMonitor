using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestProperty("Area", "Silo")]
[TestCategory("Unit")]
public sealed class SiloS3ObjectStoreTests
{
    private static readonly SiloStoreDescriptor Descriptor = new("local-silo", "fixture-bucket",
        SiloStoreClass.Local, SiloRetrieval.Online, PersistenceQualified: false);
    private static readonly SiloExactLocator Locator = new(Descriptor.StoreId, Descriptor.Bucket, "p/example", "version-1");
    private static readonly byte[] Payload = [0, 1, 2, 3];
    private static readonly byte[] Json = """{"generation":1}"""u8.ToArray();

    [TestMethod]
    public async Task ResponseBodyReusesReadDeadlineAndDetachesPreviousCaller()
    {
        using var source = new ObservedBody();
        using var stream = new SiloS3ResponseStream(new GetObjectResponse { ResponseStream = source }, Descriptor, TimeSpan.FromSeconds(10));
        using var firstCaller = new CancellationTokenSource();
        using var secondCaller = new CancellationTokenSource();
        var buffer = new byte[1];
        Assert.AreEqual(1, await stream.ReadAsync(buffer.AsMemory(), firstCaller.Token).ConfigureAwait(false));
        var deadlineToken = source.Token;
        source.Stall = true;
        var pending = stream.ReadAsync(buffer.AsMemory(), secondCaller.Token).AsTask();
        Assert.AreEqual(deadlineToken, source.Token);
        await firstCaller.CancelAsync().ConfigureAwait(false);
        Assert.IsFalse(source.Token.IsCancellationRequested);

        await secondCaller.CancelAsync().ConfigureAwait(false);
        var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
        Assert.AreEqual(secondCaller.Token, canceled.CancellationToken);
        source.Stall = false;
        Assert.AreEqual(1, await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false));
        Assert.AreNotEqual(deadlineToken, source.Token);
    }

    [TestMethod]
    public async Task StalledResponseBodyMapsDeadlineToArchiveUnreachable()
    {
        using var source = new ObservedBody { Stall = true };
        using var stream = new SiloS3ResponseStream(new GetObjectResponse { ResponseStream = source },
            Descriptor with { StoreClass = SiloStoreClass.Archive }, TimeSpan.FromMilliseconds(50));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(async () =>
            await stream.ReadAsync(new byte[1].AsMemory(), guard.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(SiloArchiveStore.UnreachableReason, error.Reason);
        Assert.IsFalse(guard.IsCancellationRequested);
    }

    private sealed class ObservedBody() : MemoryStream(Payload)
    {
        public CancellationToken Token { get; private set; }
        public bool Stall { get; set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            if (Stall)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow(nameof(SiloRetentionClass.Full), null, "application/octet-stream")]
    [DataRow(nameof(SiloRetentionClass.Full), "unknown", "application/octet-stream")]
    [DataRow(nameof(SiloRetentionClass.Full), "application/fits", "application/octet-stream")]
    [DataRow(nameof(SiloRetentionClass.Display), "image/jpeg", "application/octet-stream")]
    [DataRow(nameof(SiloRetentionClass.Metadata), "application/cbor", "application/octet-stream")]
    [DataRow(nameof(SiloRetentionClass.Metadata), "application/json", "application/json")]
    [DataRow(nameof(SiloRetentionClass.Metadata), "application/vnd.hvo.evidence+JSON; charset=utf-8", "application/json")]
    public async Task PutSetsExplicitContentTypeForPayloads(string retentionClass, string? payloadMediaType, string expectedContentType)
    {
        var bytes = expectedContentType == "application/json" ? Json : Payload;
        var key = SiloObjectNamespace.PayloadKey(Enum.Parse<SiloRetentionClass>(retentionClass), SiloHash.Sha256(bytes));
        await AssertPutContentTypeAsync(key, bytes, payloadMediaType, expectedContentType).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PutSetsJsonContentTypeForSiloRecords()
    {
        string[] keys =
        [
            SiloObjectNamespace.ManifestKey(SiloHarness.Start, "capture-1", "r1", SiloHash.Sha256(Json)),
            SiloObjectNamespace.SegmentKey(new(1, 2)),
            SiloObjectNamespace.CheckpointKey(new(1, 2)),
            $"meta/recovery-witness/{Guid.Empty:N}/{SiloGenerationWitnesses.FileName(1)}"
        ];
        foreach (var key in keys)
        {
            await AssertPutContentTypeAsync(key, Json, null, "application/json").ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CapturePublicationSuppliesMediaTypesForExtensionlessPayloads()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = SiloDrafts.Capture(silo.Payloads, 1);
        var sidecar = SiloDrafts.Member(silo.Payloads, capture.Members[0].ArtifactId, "raw-evidence", SiloRetentionClass.Metadata,
            "application/json", Json, revision: SiloArtifactStorage.RawEvidenceRevision);
        var draft = capture with { Members = [.. capture.Members, sidecar] };
        var mediaTypes = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        silo.Local.BeforePut = request => mediaTypes[request.Key] = request.PayloadMediaType;

        var outcome = await silo.PublishAsync(draft).ConfigureAwait(false);

        Assert.AreEqual(SiloStagedState.Visible, outcome.State);
        foreach (var member in draft.Members)
        {
            var key = SiloObjectNamespace.PayloadKey(member.RetentionClass, member.Sha256);
            Assert.AreEqual(member.MediaType, mediaTypes[key], key);
        }
    }

    [TestMethod]
    public async Task ObjectRequestsAreCountedByVerbInTheirPublicationPhase()
    {
        var operations = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "camera_agent.workload.silo_publish.object.requests")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? phase = null;
            string? operation = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "phase") phase = tag.Value as string;
                if (tag.Key == "operation") operation = tag.Value as string;
            }
            if (phase == "telemetry-test" && operation is not null)
                operations.AddOrUpdate(operation, value, (_, count) => count + value);
        });
        listener.Start();

        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response(new MemoryStream(Payload, writable: false)));
        client.Setup(s3 => s3.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response());
        using (CameraAgentWorkloadTelemetry.BeginSiloPhase("telemetry-test"))
        {
            await AssertPutContentTypeAsync("p/full/sample", Payload, null, "application/octet-stream").ConfigureAwait(false);
            var store = Store(client);
            using var opened = await store.OpenVersionAsync(Locator.Key, Locator.VersionId, TestContext.CancellationToken)
                .ConfigureAwait(false);
            Assert.AreEqual(SiloOpenStatus.Found, opened.Status);
            await foreach (var key in store.ListKeysAsync("j/", null, TestContext.CancellationToken).ConfigureAwait(false))
                Assert.Fail("The empty response returned " + key);
        }

        Assert.AreEqual(1L, operations["PutObject"]);
        Assert.AreEqual(1L, operations["GetObject"]);
        Assert.AreEqual(1L, operations["ListObjectsV2"]);
    }

    [TestMethod]
    public async Task BodyInterruptionIsRetryableAndDistinctFromCorruptionAndAbsence()
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.SetupSequence(s3 => s3.GetObjectAsync(
                It.Is<GetObjectRequest>(request => request.BucketName == Descriptor.Bucket &&
                    request.Key == Locator.Key && request.VersionId == Locator.VersionId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response(new InterruptedBody()))
            .ReturnsAsync(Response(new InterruptedBody()))
            .ReturnsAsync(Response(new MemoryStream([0, 1, 2, 9], writable: false)))
            .ThrowsAsync(new AmazonS3Exception("absent") { ErrorCode = "NoSuchVersion", StatusCode = HttpStatusCode.NotFound })
            .ReturnsAsync(Response(new MemoryStream(Payload, writable: false)));

        var store = Store(client);
        using (var opened = await store.OpenVersionAsync(Locator.Key, Locator.VersionId, TestContext.CancellationToken).ConfigureAwait(false))
        {
            var buffer = new byte[4];
            Assert.AreEqual(2, await opened.Content!.ReadAsync(buffer, TestContext.CancellationToken).ConfigureAwait(false));
            var interrupted = await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(() =>
                opened.Content.ReadAsync(buffer, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
            Assert.IsFalse(interrupted.WriteMayHaveLanded);
        }
        foreach (var expected in new[] { SiloProbeStatus.Unavailable, SiloProbeStatus.Damaged, SiloProbeStatus.Absent, SiloProbeStatus.Verified })
        {
            var result = await SiloVerifier.ProbeAsync(store, Locator, Payload.Length, SiloHash.Sha256(Payload),
                TimeProvider.System, captureBytes: false, TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreEqual(expected, result.Status);
        }
    }

    [TestMethod]
    public async Task ReadTimeoutIsUnavailableAndCallerCancellationPropagates()
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Response(new StalledBody()));
        var store = new SiloS3ObjectStore(client.Object, Descriptor, TimeSpan.FromMilliseconds(100));
        using var opened = await store.OpenVersionAsync(Locator.Key, Locator.VersionId, TestContext.CancellationToken).ConfigureAwait(false);
        var buffer = new byte[1];
        await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(() =>
            opened.Content!.ReadAsync(buffer).AsTask()).ConfigureAwait(false);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            opened.Content!.ReadAsync(buffer, cancelled.Token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PutUsesCreateOnlyAndSuppliedChecksumAndDistinguishesUncertainWrite()
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        var sha = SiloHash.Sha256(Payload);
        client.SetupSequence(s3 => s3.PutObjectAsync(It.Is<PutObjectRequest>(request =>
                request.BucketName == Descriptor.Bucket && request.Key == Locator.Key && request.IfNoneMatch == "*" &&
                request.ContentType == "application/octet-stream" &&
                request.ChecksumSHA256 == Convert.ToBase64String(Convert.FromHexString(sha)) &&
                request.InputStream.Length == Payload.Length && !request.UseChunkEncoding), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutObjectResponse { VersionId = Locator.VersionId })
            .ThrowsAsync(new AmazonS3Exception("occupied") { StatusCode = HttpStatusCode.PreconditionFailed })
            .ThrowsAsync(new AmazonS3Exception("checksum") { ErrorCode = "BadDigest", StatusCode = HttpStatusCode.BadRequest })
            .ThrowsAsync(new HttpRequestException("connection refused"))
            .ThrowsAsync(new TimeoutException("provider request timed out"))
            .ReturnsAsync(new PutObjectResponse { VersionId = "null" });

        var store = Store(client);
        var put = new SiloPutRequest(Locator.Key, Payload.Length, sha,
            _ => ValueTask.FromResult<Stream>(new MemoryStream(Payload, writable: false)), new Dictionary<string, string>());
        var cancellationToken = TestContext.CancellationToken;
        Assert.AreEqual(new SiloPutResult(true, Locator.VersionId), await store.PutCreateOnlyAsync(put, cancellationToken).ConfigureAwait(false));
        Assert.AreEqual(new SiloPutResult(false, null), await store.PutCreateOnlyAsync(put, cancellationToken).ConfigureAwait(false));
        await Assert.ThrowsExactlyAsync<SiloChecksumRejectedException>(async () =>
            await store.PutCreateOnlyAsync(put, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var error = await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(async () =>
                await store.PutCreateOnlyAsync(put, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.IsTrue(error.WriteMayHaveLanded);
        }
        await Assert.ThrowsExactlyAsync<SiloChecksumRejectedException>(async () =>
            await store.PutCreateOnlyAsync(put with { Length = put.Length - 1 }, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await store.PutCreateOnlyAsync(put with { Length = SiloS3ObjectStore.MaximumPutBytes + 1 }, cancellationToken)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    public TestContext TestContext { get; set; } = null!;

    private async Task AssertPutContentTypeAsync(string key, byte[] bytes, string? payloadMediaType, string expectedContentType)
    {
        var put = new SiloPutRequest(key, bytes.Length, SiloHash.Sha256(bytes), SiloCreateOnly.FromBytes(bytes),
            new Dictionary<string, string>(), payloadMediaType);
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PutObjectRequest, CancellationToken>((request, _) => Assert.AreEqual(expectedContentType, request.ContentType, key))
            .ReturnsAsync(new PutObjectResponse { VersionId = Locator.VersionId });

        var result = await Store(client).PutCreateOnlyAsync(put, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new SiloPutResult(true, Locator.VersionId), result);
        client.VerifyAll();
    }

    private static SiloS3ObjectStore Store(Mock<IAmazonS3> client) => new(client.Object, Descriptor, TimeSpan.FromSeconds(5));

    private static GetObjectResponse Response(Stream body) => new() { VersionId = Locator.VersionId, ResponseStream = body };

    private sealed class InterruptedBody() : MemoryStream(new byte[] { 0, 1 }, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length
                ? ValueTask.FromException<int>(new IOException("response body interrupted"))
                : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class StalledBody : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
