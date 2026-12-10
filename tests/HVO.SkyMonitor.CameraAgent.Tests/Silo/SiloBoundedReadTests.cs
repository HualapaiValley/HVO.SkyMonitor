using FluentAssertions;
using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloBoundedReadTests
{
    private const string Key = "object";
    private const long MetadataReadLimit = 64L * 1024 * 1024;

    [TestMethod]
    [DataRow(5L, false)]
    [DataRow(81925L, false)]
    [DataRow(5L, true)]
    [DataRow(81925L, true)]
    public async Task ExactProbeReadsAtMostOneBytePastTheExpectedLength(long expectedLength, bool captureBytes)
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var version = store.Plant(Key, new byte[1024 * 1024]);

        var probe = await SiloVerifier.ProbeAsync(store, store.Locator(Key, version), expectedLength, SiloHash.Sha256([1]),
            TimeProvider.System, captureBytes, CancellationToken.None).ConfigureAwait(false);

        probe.Status.Should().Be(SiloProbeStatus.Damaged);
        probe.Detail.Should().Be("length-exceeds-identity");
        probe.Bytes.Should().BeNull();
        store.BytesServed(Key).Should().Be(expectedLength + 1);
    }

    [TestMethod]
    public async Task CapturedExactProbeReturnsOnlyCompleteVerifiedBytes()
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var bytes = new byte[128 * 1024 + 7];
        bytes[^1] = 255;
        var version = store.Plant(Key, bytes);
        var locator = store.Locator(Key, version);
        var sha = SiloHash.Sha256(bytes);

        var exact = await SiloVerifier.ProbeAsync(store, locator, bytes.Length, sha,
            TimeProvider.System, captureBytes: true, CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.AreEqual(bytes, exact.Bytes);

        var truncated = await SiloVerifier.ProbeAsync(store, locator, bytes.Length + 1, sha,
            TimeProvider.System, captureBytes: true, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("length-mismatch", truncated.Detail);
        Assert.IsNull(truncated.Bytes);

        var corrupt = await SiloVerifier.ProbeAsync(store, locator, bytes.Length, SiloHash.Sha256([1]),
            TimeProvider.System, captureBytes: true, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("sha256-mismatch", corrupt.Detail);
        Assert.IsNull(corrupt.Bytes);
    }

    [TestMethod]
    public async Task VerifiedCopyPropagatesLocalScratchWriteFailure()
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        byte[] payload = [1, 2, 3];
        var version = store.Plant(Key, payload);
        using var scratch = new UnwritableScratch();
        await Assert.ThrowsExactlyAsync<IOException>(async () =>
            await SiloVerifier.CopyVerifiedAsync(store, store.Locator(Key, version), payload.Length, SiloHash.Sha256(payload),
                TimeProvider.System, scratch, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(payload.Length, store.BytesServed(Key));
    }

    [TestMethod]
    [DataRow(0, false, SiloFormats.ExactGetSha256)]
    [DataRow(1, false, "length-mismatch")]
    [DataRow(-1, false, "length-exceeds-identity")]
    [DataRow(0, true, "sha256-mismatch")]
    public async Task ExactCopyCoalescesShortReadsAndEnforcesIdentity(int lengthChange, bool wrongDigest, string detail)
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var payload = Enumerable.Range(0, SiloVerifier.ScratchWriteSize + 137).Select(i => (byte)i).ToArray();
        var version = store.Plant(Key, payload);
        store.ReadContentOverride = _ => new ShortReads(payload);
        using var scratch = new CountingScratch();
        var sha = wrongDigest ? SiloHash.Sha256([1]) : SiloHash.Sha256(payload);

        var result = await SiloVerifier.CopyVerifiedAsync(store, store.Locator(Key, version), payload.Length + lengthChange,
            sha, TimeProvider.System, scratch, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(detail, result.Detail);
        Assert.AreEqual(detail == SiloFormats.ExactGetSha256 ? SiloProbeStatus.Verified : SiloProbeStatus.Damaged, result.Status);
        Assert.IsNull(result.Bytes);
        if (lengthChange == -1)
        {
            CollectionAssert.AreEqual(new[] { SiloVerifier.ScratchWriteSize }, scratch.Writes);
        }
        else
        {
            CollectionAssert.AreEqual(new[] { SiloVerifier.ScratchWriteSize, 137 }, scratch.Writes);
            CollectionAssert.AreEqual(payload, scratch.ToArray());
        }
    }

    [TestMethod]
    public async Task ExactCopyReadsAheadByOneChunkAndWaitsForThePendingScratchWrite()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        const int chunkSize = SiloVerifier.ScratchWriteSize;
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var payload = Enumerable.Range(0, 3 * chunkSize).Select(i => (byte)(i / chunkSize)).ToArray();
        var readProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readBytes = 0L;
        var version = store.Plant(Key, payload);
        store.ReadContentOverride = _ => new ShortReads(payload, position =>
        {
            Interlocked.Exchange(ref readBytes, position);
            if (position == 2 * chunkSize) readProgress.TrySetResult();
        });
        using var scratch = new CountingScratch();
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scratch.BeforeWrite = cancellation => scratch.Writes.Count == 1
            ? firstWrite.Task.WaitAsync(cancellation) : Task.CompletedTask;

        var copy = SiloVerifier.CopyVerifiedAsync(store, store.Locator(Key, version), payload.Length, SiloHash.Sha256(payload),
            TimeProvider.System, scratch, token).AsTask();
        await readProgress.Task.WaitAsync(token).ConfigureAwait(false);
        Assert.IsFalse(copy.IsCompleted);
        Assert.AreEqual(2L * chunkSize, Interlocked.Read(ref readBytes));
        firstWrite.SetResult();

        Assert.AreEqual(SiloProbeStatus.Verified, (await copy.ConfigureAwait(false)).Status);
        CollectionAssert.AreEqual(new[] { chunkSize, chunkSize, chunkSize }, scratch.Writes);
        CollectionAssert.AreEqual(payload, scratch.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExactCopyDrainsFailedScratchWriteAndPreservesReadFailure(bool damagedRead)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        const int chunkSize = SiloVerifier.ScratchWriteSize;
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var payload = new byte[chunkSize + 1];
        var version = store.Plant(Key, payload);
        var readFailure = damagedRead
            ? (Exception)new IOException("Remote stream ended with a read error.")
            : new InvalidOperationException("Remote stream rejected the read.");
        var readFailed = false;
        store.ReadContentOverride = _ => new ShortReads(payload, position =>
        {
            if (position <= chunkSize) return;
            readFailed = true;
            throw readFailure;
        });
        var pendingWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scratch = new CountingScratch { BeforeWrite = cancellation => pendingWrite.Task.WaitAsync(cancellation) };

        var copy = SiloVerifier.CopyVerifiedAsync(store, store.Locator(Key, version), payload.Length, SiloHash.Sha256(payload),
            TimeProvider.System, scratch, token).AsTask();
        Assert.IsTrue(readFailed);
        CollectionAssert.AreEqual(new[] { chunkSize }, scratch.Writes);
        Assert.IsFalse(copy.IsCompleted);
        pendingWrite.SetException(new IOException("Scratch write failed."));

        if (damagedRead)
        {
            var result = await copy.WaitAsync(token).ConfigureAwait(false);
            Assert.AreEqual(SiloProbeStatus.Damaged, result.Status);
            Assert.AreEqual("read-error", result.Detail);
        }
        else
        {
            var observed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => copy.WaitAsync(token)).ConfigureAwait(false);
            Assert.AreSame(readFailure, observed);
        }
    }

    private sealed class ShortReads(byte[] bytes, Action<long>? observe = null) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 13_017)], cancellationToken).ConfigureAwait(false);
            observe?.Invoke(Position);
            return read;
        }
    }

    private sealed class CountingScratch : MemoryStream
    {
        public List<int> Writes { get; } = [];
        public Func<CancellationToken, Task>? BeforeWrite { get; set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes.Add(buffer.Length);
            if (BeforeWrite is not null) await BeforeWrite(cancellationToken).ConfigureAwait(false);
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class UnwritableScratch : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Scratch device has no available blocks."));
    }

    [TestMethod]
    public async Task InvalidMetadataBoundsAreRefusedBeforeStoreAccess()
    {
        var store = new SiloTestStore("local-silo", "instance-bucket") { Unreachable = true };

        foreach (var bound in new[] { MetadataReadLimit + 1, long.MaxValue, 0L })
        {
            var read = () => SiloVerifier.ReadCurrentAsync(store, Key, bound, CancellationToken.None).AsTask();

            var exception = await read.Should().ThrowAsync<ArgumentOutOfRangeException>(
                "the limit {0} must be rejected before contacting the store", bound).ConfigureAwait(false);
            exception.Which.ParamName.Should().Be("maximumBytes");
        }
    }

    [TestMethod]
    public async Task MetadataBoundsAtAndOneByteBelowTheCeilingAreAccepted()
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var version = store.Plant(Key, [1]);

        foreach (var bound in new[] { MetadataReadLimit, MetadataReadLimit - 1 })
        {
            var result = await SiloVerifier.ReadCurrentAsync(store, Key, bound, CancellationToken.None).ConfigureAwait(false);

            result.Should().NotBeNull("the limit {0} must allow the read", bound);
            result!.Value.VersionId.Should().Be(version);
            result.Value.Bytes.Should().Equal([1]);
        }
    }

    [TestMethod]
    public async Task AOneByteMetadataBoundAcceptsAnExactFitAndReadsOneExtraByteToRefuseAnOversizedObject()
    {
        var store = new SiloTestStore("local-silo", "instance-bucket");
        var version = store.Plant(Key, [1]);

        var exact = await SiloVerifier.ReadCurrentAsync(store, Key, 1, CancellationToken.None).ConfigureAwait(false);

        exact!.Value.VersionId.Should().Be(version);
        exact.Value.Bytes.Should().Equal([1]);
        store.BytesServed(Key).Should().Be(1);

        store.Plant(Key, [1, 2, 3]);
        var read = () => SiloVerifier.ReadCurrentAsync(store, Key, 1, CancellationToken.None).AsTask();

        await read.Should().ThrowAsync<SiloInvalidObjectException>().ConfigureAwait(false);
        store.BytesServed(Key).Should().Be(3, "the second read consumed only two bytes");
    }
}
