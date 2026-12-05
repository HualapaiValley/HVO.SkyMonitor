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
