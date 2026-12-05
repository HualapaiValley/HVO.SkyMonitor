using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloGenerationWitnessTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task PartialReservationConsumesGenerationWithoutOpeningIt()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var witnessRoot = Directory.CreateDirectory(Path.Combine(silo.RootPath, "witness")).FullName;
        var set = Guid.NewGuid();
        var backup = new SiloBackupGenerationLedger("backup-target", PhysicalRoot.Open(witnessRoot));
        var archive = new SiloArchiveGenerationLedger(silo.Archive, set, silo.Clock);
        var independent = new SwitchableLedger("remote-archive", archive);
        var witnesses = new SiloGenerationWitnesses(silo.Binding, set, [backup, independent]);
        var genesis = await silo.State.ReadHeadAsync(token).ConfigureAwait(false);
        await witnesses.ReserveAsync(0, Guid.NewGuid(), "source-daemon", genesis.Sha256!, token).ConfigureAwait(false);

        independent.RefuseWrites = true;
        var failed = () => witnesses.OpenAfterFenceAsync(silo.Journal, genesis, Guid.NewGuid(), "failed-target",
            Floors(2), token).AsTask();
        await Assert.ThrowsExactlyAsync<IOException>(failed).ConfigureAwait(false);
        Assert.AreEqual(genesis, await silo.State.ReadHeadAsync(token).ConfigureAwait(false));
        Assert.IsNull(await silo.State.ReadPendingAsync(token).ConfigureAwait(false));
        var partial = await witnesses.ReadAsync(token).ConfigureAwait(false);
        Assert.AreEqual(2L, partial.Highest);
        Assert.IsFalse(partial.Complete.Any(static item => item.Generation == 2));

        independent.RefuseWrites = false;
        var (opening, evidence) = await witnesses.OpenAfterFenceAsync(silo.Journal, genesis, Guid.NewGuid(), "replacement-daemon",
            Floors(3), token).ConfigureAwait(false);
        Assert.AreEqual(new SiloJournalPosition(3, 1), opening.Position);
        var segment = SiloJson.ReadSegment(silo.Local.Read(SiloObjectNamespace.SegmentKey(opening.Position), opening.VersionId), "opening");
        var open = (SiloGenerationOpenRecord)segment.Records.Single();
        Assert.IsTrue(evidence.IsWitnessed(open, opening.Position, opening.Sha256));
        Assert.IsFalse(evidence.IsWitnessed(open, opening.Position, new string('a', 64)));
        var proof = await SiloLocalGenerationAuthority.WriteAsync(silo.StateRoot.Root, evidence, token).ConfigureAwait(false);
        Assert.ThrowsExactly<SiloConflictException>(() =>
            SiloLocalGenerationAuthority.Read(silo.StateRoot.Root, silo.Binding, opening.Position.Generation, opening.Sha256));
        var installed = SiloLocalGenerationAuthority.Read(silo.StateRoot.Root, silo.Binding, opening.Position.Generation, proof);
        var rebuilt = await SiloCatalog.RebuildAsync(silo.StateRoot, silo.Binding, silo.Stores, installed,
            SiloNoAuthorityEvidence.Instance, silo.Clock, new(silo.Local), token).ConfigureAwait(false);
        Assert.AreEqual(opening.Position, rebuilt.Authority.PrefixEnd);
        Assert.IsTrue(rebuilt.Authority.UnknownInterval);

        static Dictionary<string, long> Floors(long generation)
        {
            var floor = SiloGenerationWitnessRecord.FirstIdentity(generation);
            return new(StringComparer.Ordinal)
            {
                ["capture-sequence"] = floor,
                ["capture-control-version"] = floor
            };
        }
    }

    [TestMethod]
    public async Task ActivationRetryCompletesOnlyItsOwnInterruptedWitnessReservation()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var witnessRoot = Directory.CreateDirectory(Path.Combine(silo.RootPath, "witness")).FullName;
        var set = Guid.NewGuid();
        var backup = new SiloBackupGenerationLedger("backup-target", PhysicalRoot.Open(witnessRoot));
        var remote = new SwitchableLedger("remote-archive", new SiloArchiveGenerationLedger(silo.Archive, set, silo.Clock));
        var witnesses = new SiloGenerationWitnesses(silo.Binding, set, [backup, remote]);
        var genesis = await silo.State.ReadHeadAsync(token).ConfigureAwait(false);
        await witnesses.BindLossGenesisAsync(1, "source-daemon", genesis.Sha256!, token).ConfigureAwait(false);
        var operation = Guid.NewGuid();
        var started = silo.Clock.GetUtcNow();
        var floor = SiloGenerationWitnessRecord.FirstIdentity(2);
        var floors = new Dictionary<string, long>
        {
            ["capture-sequence"] = floor,
            ["capture-control-version"] = floor
        };

        remote.RefuseWrites = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => OpenAsync(operation, "replacement-daemon")).ConfigureAwait(false);
        Assert.AreEqual(genesis, await silo.State.ReadHeadAsync(token).ConfigureAwait(false));
        var partial = (await witnesses.ReadAsync(token).ConfigureAwait(false)).Observed.Single(record => record.Generation == 2);
        remote.RefuseWrites = false;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => OpenAsync(Guid.NewGuid(), "competing-daemon")).ConfigureAwait(false);
        var opened = await OpenAsync(operation, "replacement-daemon").ConfigureAwait(false);
        Assert.AreEqual(partial.OpeningSha256, opened.Opening.Sha256);
        Assert.AreEqual(new SiloJournalPosition(2, 1), opened.Opening.Position);
        Assert.AreEqual(2, opened.Evidence.Complete.Count);
        return;

        Task<(SiloCommittedSegment Opening, SiloGenerationEvidence Evidence)> OpenAsync(Guid id, string target) =>
            witnesses.OpenAfterFenceAsync(silo.Journal, genesis, id, target, floors, token, started).AsTask();
    }

    private sealed class SwitchableLedger(string id, ISiloGenerationWitnessLedger inner) : ISiloGenerationWitnessLedger
    {
        public bool RefuseWrites { get; set; }

        public string Id => id;

        public IAsyncEnumerable<(long Generation, byte[] Bytes)> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask WriteAsync(SiloGenerationWitnessRecord record, byte[] bytes, CancellationToken cancellationToken) =>
            RefuseWrites ? ValueTask.FromException(new IOException("Fixture archive is disconnected."))
                : inner.WriteAsync(record, bytes, cancellationToken);
    }
}
