using System.Security.Cryptography;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.MeteorShowers;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Storage")]
public sealed class MeteorShowerSnapshotStoreTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task VerifiedFileBecomesDurableAndReadersUseTheImmutableResultAsync()
    {
        using var scratch = new Scratch();
        var input = Path.Combine(scratch.Root, "input.json");
        File.Copy(Fixture("identity-only"), input);
        var first = Store(scratch, input, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(input, TestContext.CancellationToken).ConfigureAwait(false))));
        await first.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var active = await first.ReadAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual("identity-only", active.Snapshot?.SnapshotId);
        Assert.AreEqual(Digest(input), active.RawSha256);
        Assert.IsNull(first.Status.ImportFailure);
        var pointer = await File.ReadAllTextAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false);

        var repeated = Store(scratch, input, Digest(input));
        await repeated.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(pointer, await File.ReadAllTextAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false), "Identical settings cause no new activation.");
        File.Delete(input);
        Assert.AreSame(active, await first.ReadAsync(TestContext.CancellationToken).ConfigureAwait(false));

        var restarted = Store(scratch);
        await restarted.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(active.RawSha256, restarted.Status.Active.RawSha256);
        Assert.IsNull(restarted.Status.ImportFailure);

        var replacement = Fixture("annual-2027");
        var replaced = Store(scratch, replacement, Digest(replacement));
        await replaced.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual("annual-2027", replaced.Status.Active.Snapshot?.SnapshotId);
        Assert.AreNotEqual(pointer, await File.ReadAllTextAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual("identity-only", first.Status.Active.Snapshot?.SnapshotId);
        await replaced.StopAsync(TestContext.CancellationToken).ConfigureAwait(false);

        var restoreFirst = Fixture("identity-only");
        var restored = Store(scratch, restoreFirst, Digest(restoreFirst));
        await restored.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(pointer, await File.ReadAllTextAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow("corrupt", MeteorShowerSnapshotUnavailableReason.InvalidJson)]
    [DataRow("reject-mismatched-year", MeteorShowerSnapshotUnavailableReason.MismatchedEditionYear)]
    [DataRow("hash-mismatch", MeteorShowerSnapshotUnavailableReason.HashMismatch)]
    [DataRow("missing", MeteorShowerSnapshotUnavailableReason.ReadFailed)]
    [DataRow("oversized", MeteorShowerSnapshotUnavailableReason.SizeLimitExceeded)]
    [DataRow("url", MeteorShowerSnapshotUnavailableReason.InvalidSchema)]
    [DataRow("hash-only", MeteorShowerSnapshotUnavailableReason.InvalidSchema)]
    [DataRow("path-only", MeteorShowerSnapshotUnavailableReason.InvalidSchema)]
    [DataRow("malformed-hash", MeteorShowerSnapshotUnavailableReason.InvalidSchema)]
    [DataRow("symlink", MeteorShowerSnapshotUnavailableReason.ReadFailed)]
    public async Task RejectedImportKeepsTheDurablePointerAndVerifiedBytesAsync(
        string testCase, MeteorShowerSnapshotUnavailableReason expected)
    {
        using var scratch = new Scratch();
        var identity = Fixture("identity-only");
        var first = Store(scratch, identity, Digest(identity));
        await first.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var pointer = await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false);

        var (path, hash) = FailedInput(scratch, testCase, identity);
        var restarted = Store(scratch, path, hash);
        await restarted.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(expected, restarted.Status.ImportFailure);
        Assert.AreEqual("identity-only", restarted.Status.Active.Snapshot?.SnapshotId);
        Assert.AreEqual(Digest(identity), restarted.Status.Active.RawSha256);
        CollectionAssert.AreEqual(pointer, await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task CancellationAndFailedSlotPublicationLeaveCurrentSnapshotIntactAsync()
    {
        using var scratch = new Scratch();
        var first = Fixture("identity-only");
        await Store(scratch, first, Digest(first)).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var prior = await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false);

        var replacement = Fixture("annual-2027");
        var candidate = Store(scratch, replacement, Digest(replacement));
        var canceled = new CancellationToken(canceled: true);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => candidate.StartAsync(canceled)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => candidate.ReadAsync(canceled).AsTask()).ConfigureAwait(false);
        CollectionAssert.AreEqual(prior, await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));

        Directory.CreateDirectory(scratch.Slot(1));
        await candidate.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.WriteFailed, candidate.Status.ImportFailure);
        Assert.AreEqual("identity-only", candidate.Status.Active.Snapshot?.SnapshotId);
        CollectionAssert.AreEqual(prior, await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task CancellationAfterPointerFileFlushKeepsThePriorPointerAsync()
    {
        using var scratch = new Scratch();
        var first = Fixture("identity-only");
        await Store(scratch, first, Digest(first)).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var prior = await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var replacement = Fixture("annual-2027");
        var candidate = Store(scratch, replacement, Digest(replacement), observePointer: phase =>
        {
            Assert.AreEqual(PublicationPhase.FileFlushed, phase);
            Assert.AreEqual(Digest(replacement), Digest(scratch.Slot(1)));
            cancellation.Cancel();
        });

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => candidate.StartAsync(cancellation.Token)).ConfigureAwait(false);
        CollectionAssert.AreEqual(prior, await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsEmpty(Directory.GetFiles(scratch.DirectoryPath, "*.tmp"));
        var restarted = Store(scratch);
        await restarted.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(Digest(first), restarted.Status.Active.RawSha256);
    }

    [TestMethod]
    [DataRow(FileSystemFaultKind.NoSpace)]
    [DataRow(FileSystemFaultKind.PermissionDenied)]
    public async Task PointerWriteFaultReportsItsKindAndKeepsThePriorSnapshotAsync(FileSystemFaultKind kind)
    {
        using var scratch = new Scratch();
        var first = Fixture("identity-only");
        await Store(scratch, first, Digest(first)).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var prior = await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false);
        var logger = new OrbitalTestLogger<MeteorShowerSnapshotStore>();
        var replacement = Fixture("annual-2027");
        var candidate = Store(scratch, replacement, Digest(replacement), logger, phase =>
        {
            Assert.AreEqual(PublicationPhase.FileFlushed, phase);
            throw new FileSystemFaultException(kind, "publish-write", scratch.Pointer);
        });

        await candidate.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.WriteFailed, candidate.Status.ImportFailure);
        Assert.AreEqual(Digest(first), candidate.Status.Active.RawSha256);
        CollectionAssert.AreEqual(prior, await File.ReadAllBytesAsync(scratch.Pointer, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.Contains(kind.ToString(), logger.Entries.Single(entry => entry.EventId == 16302).Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PointerSyncFaultAfterRenameReportsTheCommittedImportEvenWhenCancelledAsync()
    {
        using var scratch = new Scratch();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var logger = new OrbitalTestLogger<MeteorShowerSnapshotStore>();
        var replacement = Fixture("annual-2027");
        var candidate = Store(scratch, replacement, Digest(replacement), logger, phase =>
        {
            if (phase == PublicationPhase.Renamed)
            {
                cancellation.Cancel();
                throw new FileSystemFaultException(FileSystemFaultKind.Io, "fsync-directory", scratch.DirectoryPath);
            }
        });

        await candidate.StartAsync(cancellation.Token).ConfigureAwait(false);

        Assert.IsTrue(cancellation.IsCancellationRequested);
        Assert.IsNull(candidate.Status.ImportFailure);
        Assert.AreEqual(Digest(replacement), candidate.Status.Active.RawSha256);
        Assert.Contains("could not be synchronized to disk", logger.Entries.Single(entry => entry.EventId == 16301).Message, StringComparison.Ordinal);
        var restarted = Store(scratch);
        await restarted.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(Digest(replacement), restarted.Status.Active.RawSha256);
    }

    [TestMethod]
    public async Task ReplacementCleansOrphanedTemporariesAndPreservesThePointedToUnreadableSlotAsync()
    {
        using var scratch = new Scratch();
        var first = Fixture("identity-only");
        await Store(scratch, first, Digest(first)).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        var original = Path.Combine(scratch.Root, "original-slot.json");
        File.Move(scratch.Slot(0), original);
        File.CreateSymbolicLink(scratch.Slot(0), original);
        await File.WriteAllTextAsync(scratch.Pointer + $".{Guid.NewGuid():N}.tmp", "interrupted pointer write",
            TestContext.CancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(scratch.Slot(1) + $".{Guid.NewGuid():N}.tmp", "interrupted snapshot write",
            TestContext.CancellationToken).ConfigureAwait(false);
        var unreadable = Store(scratch);
        await unreadable.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.ReadFailed, unreadable.Status.Active.UnavailableReason);

        var replacement = Fixture("annual-2027");
        var candidate = Store(scratch, replacement, Digest(replacement));
        await candidate.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(Digest(replacement), candidate.Status.Active.RawSha256);
        Assert.AreEqual(Digest(replacement), Digest(scratch.Slot(1)));
        Assert.AreEqual(original, new FileInfo(scratch.Slot(0)).LinkTarget);
        Assert.AreEqual(Digest(first), Digest(original));
        Assert.IsEmpty(Directory.GetFiles(scratch.DirectoryPath, "*.tmp"));
        var restarted = Store(scratch);
        await restarted.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(Digest(replacement), restarted.Status.Active.RawSha256);
    }

    [TestMethod]
    [DataRow("invalid-json", MeteorShowerSnapshotUnavailableReason.ReadFailed)]
    [DataRow("wrong-schema", MeteorShowerSnapshotUnavailableReason.ReadFailed)]
    [DataRow("corrupt-bytes", MeteorShowerSnapshotUnavailableReason.HashMismatch)]
    public async Task DamagedRetainedStateIsWithheldUntilTheOperatorImportsVerifiedBytesAsync(
        string testCase, MeteorShowerSnapshotUnavailableReason expected)
    {
        using var scratch = new Scratch();
        var identity = Fixture("identity-only");
        await Store(scratch, identity, Digest(identity)).StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        if (testCase == "corrupt-bytes")
        {
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(scratch.Pointer)!, "snapshot-0.json"), "{}",
                TestContext.CancellationToken).ConfigureAwait(false);
        }
        else
        {
            await File.WriteAllTextAsync(scratch.Pointer, testCase == "invalid-json" ? "{" : "{}", TestContext.CancellationToken)
                .ConfigureAwait(false);
        }
        var retained = Store(scratch);
        await retained.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNull(retained.Status.Active.Snapshot);
        Assert.AreEqual(expected, retained.Status.Active.UnavailableReason);

        var recovered = Store(scratch, identity, Digest(identity));
        await recovered.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual("identity-only", recovered.Status.Active.Snapshot?.SnapshotId);
        Assert.IsNull(recovered.Status.ImportFailure);
    }

    internal static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "meteor-showers", name + ".json");

    internal static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    internal static MeteorShowerSnapshotStore Store(Scratch scratch, string? path = null, string? hash = null,
        ILogger<MeteorShowerSnapshotStore>? logger = null, Action<PublicationPhase>? observePointer = null) =>
        new(Options.Create(new MeteorShowerOptions { SnapshotPath = path, SnapshotSha256 = hash }),
            Options.Create(new CameraAgentHostOptions { RawIngressRoot = scratch.Root }),
            logger ?? NullLogger<MeteorShowerSnapshotStore>.Instance)
        {
            PointerPublicationObserver = observePointer
        };

    private static (string? Path, string? Hash) FailedInput(Scratch scratch, string testCase, string identity)
    {
        var hash = Digest(identity);
        var local = Path.Combine(scratch.Root, testCase + ".json");
        switch (testCase)
        {
            case "hash-mismatch":
                return (Fixture("annual-2027"), hash);
            case "missing":
                return (local, hash);
            case "oversized":
                using (var file = File.Create(local))
                {
                    file.SetLength(MeteorShowerSnapshot.MaximumBytes + 1);
                }
                return (local, hash);
            case "url":
                return ("https://example.invalid/snapshot.json", hash);
            case "hash-only":
                return (null, hash);
            case "path-only":
                return (identity, null);
            case "malformed-hash":
                return (identity, "wrong");
            case "symlink":
                File.CreateSymbolicLink(local, identity);
                return (local, hash);
            default:
                var fixture = Fixture(testCase);
                return (fixture, Digest(fixture));
        }
    }

    internal sealed class Scratch : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("meteor-tests-").FullName;
        internal string DirectoryPath => Path.Combine(Root, ".meteor-showers");
        internal string Pointer => Path.Combine(DirectoryPath, "current.json");
        internal string Slot(int slot) => Path.Combine(DirectoryPath, $"snapshot-{slot}.json");

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
