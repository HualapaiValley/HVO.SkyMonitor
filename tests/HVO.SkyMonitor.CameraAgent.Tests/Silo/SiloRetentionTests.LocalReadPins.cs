using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloRetentionTests
{
    [TestMethod]
    public async Task LateExactVersionPinBlocksFenceAndExistingFenceBlocksNewRead()
    {
        var root = Directory.CreateTempSubdirectory("hvo-retention-read-");
        try
        {
            await VerifyLocalReadPinsAsync(root.FullName).ConfigureAwait(false);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private async Task VerifyLocalReadPinsAsync(string root)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        TestRemoval? removal = null;
        using var services = SiloInfrastructureFixture.OpenStore(root, store => removal = new TestRemoval(store));
        var storage = services.GetRequiredService<SiloInstalledStorage>();
        Assert.IsNotNull(removal);
        var objects = services.GetRequiredService<SiloTestStore>();
        var artifacts = services.GetRequiredService<SiloArtifactStorage>();
        var retention = storage.Retention;
        var payloads = new SiloTestPayloads();
        var draft = SiloDrafts.Capture(payloads, 1);
        var source = draft.Members[0];
        var artifactId = Guid.NewGuid();
        var raw = source with
        {
            ArtifactId = artifactId.ToString("D"),
            SourceToken = SiloFilePayloadSpool.TokenOf(source.Sha256)
        };
        var capture = draft with
        {
            GroupKind = "raw-capture",
            Provenance = draft.Provenance with { CaptureCondition = new("scheduled", "Night") },
            Members = [raw]
        };
        await artifacts.PublishAsync(capture, (_, ct) => payloads.OpenAsync(source.SourceToken, ct), token)
            .ConfigureAwait(false);
        var target = await SiloInfrastructureFixture.ReadLocalLocatorAsync(services, artifactId, raw.ArtifactRevision, token)
            .ConfigureAwait(false);
        var bytes = objects.Read(target.Key, target.VersionId);
        var rule = new SiloCaptureVariantRetention("raw", TimeSpan.FromDays(7), MaximumAgeWithoutDetection: TimeSpan.FromHours(1));
        await retention.SetPolicyAsync(new(false, [], [new("scheduled", [rule], WindowIds: ["scheduled"])]), token)
            .ConfigureAwait(false);

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        objects.ReadContentOverride = locator => locator == target
            ? new PendingTransfer(bytes, transferStarted, releaseTransfer.Task)
            : null;
        Task<byte[]?>? read = null;
        var plans = 0;
        SiloRetentionSweepDiagnostics? diagnostics = null;
        try
        {
            await retention.SweepAsync(true, NoHolds, null, token, select: locator => locator == target,
                readNoDetection: async (_, _, _, ct) =>
                {
                    // This lookup follows the local-pin snapshot in both plans. Start the read only
                    // in the second plan, so the fence's final pin check must catch it.
                    if (++plans == 2)
                    {
                        read = ReadExactAsync(ct);
                        await transferStarted.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                    return new SiloDetectionExpiryEvidence(new HashSet<string> { capture.GroupId }, new HashSet<string>());
                },
                reportEvaluation: report => diagnostics = report).ConfigureAwait(false);
            Assert.AreEqual(2, plans);
            Assert.IsNotNull(read);
            Assert.IsFalse(read.IsCompleted);
            Assert.IsNotNull(diagnostics);
            Assert.AreEqual(1, diagnostics.Skipped.GetValueOrDefault("fence:local-read-pinned"));
            Assert.AreEqual(0, removal.Deletes);
            Assert.IsNull(retention.ReadUnsettledTarget());
            CollectionAssert.AreEqual(bytes, objects.Read(target.Key, target.VersionId));
        }
        finally
        {
            releaseTransfer.TrySetResult();
            if (read is not null) CollectionAssert.AreEqual(bytes, await read.ConfigureAwait(false));
            objects.ReadContentOverride = null;
        }

        removal.BeforeDelete = async ct =>
        {
            Assert.AreEqual(target, retention.ReadUnsettledTarget());
            CollectionAssert.AreEqual(bytes, objects.Read(target.Key, target.VersionId));
            await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(() => ReadExactAsync(ct)).ConfigureAwait(false);
        };
        var result = await retention.SweepAsync(true, NoHolds, null, token, select: locator => locator == target,
            readNoDetection: (_, _, _, _) => ValueTask.FromResult(
                new SiloDetectionExpiryEvidence(new HashSet<string> { capture.GroupId }, new HashSet<string>())))
            .ConfigureAwait(false);
        Assert.AreEqual("deleted", result);
        Assert.AreEqual(1, removal.Deletes);
        Assert.IsNull(retention.ReadUnsettledTarget());
        Assert.DoesNotContain(target.VersionId, objects.VersionsOf(target.Key));

        Task<byte[]?> ReadExactAsync(CancellationToken ct) =>
            artifacts.ReadMetadataAsync(artifactId, raw.ArtifactRevision, bytes.Length, raw.Sha256, ct).AsTask();
    }

    private sealed class PendingTransfer(byte[] bytes, TaskCompletionSource started, Task release)
        : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
}
