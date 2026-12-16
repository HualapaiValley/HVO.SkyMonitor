using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Runs offline in the replacement service's mounts, after the installer has fenced the prior primary.</summary>
public static class SiloRecoveryInitializer
{
    public const string Argument = "--hvo-open-recovery-generation";
    public const string WitnessMount = "/run/hvo-silo-witness";

    public static async Task<object> OpenAsync(CameraAgentHostOptions options, IConfiguration configuration,
        Guid operationId, string target, int predecessor, DateTimeOffset activationUtc, CancellationToken cancellationToken) =>
        await OpenAsync(options, configuration, operationId, target, predecessor, activationUtc, WitnessMount,
            SiloArchiveTakeover.Mount, cancellationToken).ConfigureAwait(false);

    internal static async Task<object> OpenAsync(CameraAgentHostOptions options, IConfiguration configuration,
        Guid operationId, string target, int predecessor, DateTimeOffset activationUtc, string witnessMount, string archiveMount,
        CancellationToken cancellationToken, SiloInstalledStore? installedStore = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        var settings = SiloInstalledSettings.ReadHostConfiguration(configuration);
        using var root = SiloStateRoot.Acquire(Path.Combine(options.RawIngressRoot, ".silo"));
        var clock = TimeProvider.System;
        var binding = settings.Binding;
        using var installed = installedStore ?? new SiloInstalledStore(settings);
        var state = new SiloPublicationState(root.PublicationDatabasePath, binding, clock);
        // This path does not run the normal startup initializers. Refuse before binding witnesses,
        // reconciling pending work, adopting archive history or changing the writer generation.
        var metadata = SiloPublicationState.BindingMetadata(binding);
        if (!await SiloSqlite.InspectAsync(state.Path, SiloPublicationState.Format, metadata, root.Root.Path, cancellationToken)
            .ConfigureAwait(false))
            throw new InvalidDataException("The sealed Silo writer State is missing or empty.");
        await SiloCatalogFiles.PreflightAsync(root.IndexDatabasePath, SiloCatalogIndex.Format, metadata, cancellationToken)
            .ConfigureAwait(false);
        using var writer = new SiloJournalWriter(state, root.Spool, installed.Store, binding, clock);
        var witnessRoot = PhysicalRoot.Open(witnessMount);
        var instanceId = Guid.Parse(binding.InstanceId);
        var backupLedger = new SiloBackupGenerationLedger("backup-target", witnessRoot);
        using var archive = await SiloArchiveTakeover.OpenAsync(configuration, settings, clock, archiveMount, cancellationToken).ConfigureAwait(false);
        var set = new SiloGenerationWitnesses(binding, instanceId,
            archive is null ? [backupLedger] : [backupLedger, archive.Ledger(instanceId, clock)]);
        var genesis = await state.ReadCommittedSegmentAsync(new(1, 1), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The sealed writer has no initial journal opening.");
        if (archive?.LostSourceDaemonId is { } source)
            await set.BindLossGenesisAsync(predecessor, source, genesis.Sha256, cancellationToken).ConfigureAwait(false);
        else if (archive is not null)
            await archive.BindGenesisAsync(instanceId, witnessRoot, clock, cancellationToken).ConfigureAwait(false);
        var observed = await set.ReadAsync(cancellationToken).ConfigureAwait(false);
        SiloGenerationWitnesses.RequireActivationWitnesses(observed, predecessor, operationId, target);
        if (!observed.Complete.Any(record => record.Generation == 1 && record.OpeningSha256 == genesis.Sha256))
            throw new InvalidDataException("The recovery witness ledger has no proved initial binding.");
        var head = await state.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        var promotion = archive is null ? null :
            await archive.PromoteAsync(root, binding, installed.Store, state, observed, clock, cancellationToken).ConfigureAwait(false);
        if (promotion is not null)
            head = await state.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        var pending = await state.ReadPendingAsync(cancellationToken).ConfigureAwait(false);
        if (pending is not null)
        {
            if (pending.Position.Generation > predecessor)
            {
                observed = await set.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!observed.Complete.Any(record => record.Generation == pending.Position.Generation &&
                    record.OperationId == operationId && record.Target == target && record.OpeningSha256 == pending.Sha256))
                    throw new InvalidDataException("The pending recovery generation has no matching witness.");
            }
            _ = await writer.ReconcilePendingAsync(cancellationToken).ConfigureAwait(false);
            head = await state.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        }

        var stores = new SiloStoreSet(installed.Store);
        var evidence = await set.ReadAsync(cancellationToken).ConfigureAwait(false);
        SiloRetentionPolicy policy;
        if (head.WriterGeneration == predecessor)
        {
            var oldWriter = await state.ReadWriterEvidenceAsync(cancellationToken).ConfigureAwait(false);
            _ = await SiloCatalog.RebuildAsync(root, binding, stores, evidence, SiloNoAuthorityEvidence.Instance, clock,
                new(installed.Store, Writer: oldWriter, RequireVerifiedPrefix: true), cancellationToken).ConfigureAwait(false);
            using var index = new SiloCatalogIndex(root.IndexDatabasePath, binding, clock);
            policy = await index.ReadRetentionPolicyAsync(cancellationToken).ConfigureAwait(false);
            var floor = SiloGenerationWitnessRecord.FirstIdentity(checked(predecessor + 1));
            var opened = await set.OpenAfterFenceAsync(writer, head, operationId, target,
                new Dictionary<string, long>
                {
                    ["capture-sequence"] = floor,
                    ["capture-control-version"] = floor
                }, cancellationToken, activationUtc).ConfigureAwait(false);
            evidence = opened.Evidence;
            head = await state.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (head.WriterGeneration > predecessor &&
                 evidence.Complete.Any(record => record.Generation == head.WriterGeneration &&
                     record.OperationId == operationId && record.Target == target))
        {
            // An interruption immediately after the opening can leave the retained policy in the old index.
            using var index = new SiloCatalogIndex(root.IndexDatabasePath, binding, clock);
            policy = await index.ReadRetentionPolicyAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidDataException("The recovered State and current witness generation disagree.");
        }
        if (head.WriterGeneration != evidence.Highest)
            throw new InvalidDataException("A later generation was reserved. This replacement may not start.");
        if (promotion is not null)
        {
            var batch = 0;
            foreach (var records in promotion.Remaps.Chunk(128))
                await writer.AppendAsync(records, FormattableString.Invariant($"archive-recovery-remap:{operationId:D}:{batch++}"),
                    cancellationToken).ConfigureAwait(false);
        }
        await ReconcileRetentionAsync().ConfigureAwait(false);
        _ = await writer.AppendAsync([policy.ToRecoveryHoldRecord()], RetentionOperation(operationId), cancellationToken)
            .ConfigureAwait(false);
        var activeWriter = await state.ReadWriterEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var rebuilt = await SiloCatalog.RebuildAsync(root, binding, stores, evidence, SiloNoAuthorityEvidence.Instance, clock,
            new(installed.Store, Writer: activeWriter, RequireVerifiedPrefix: true), cancellationToken).ConfigureAwait(false);
        var proof = await SiloLocalGenerationAuthority.WriteAsync(root.Root, evidence, cancellationToken).ConfigureAwait(false);
        return new
        {
            outcome = "opened",
            generation = head.WriterGeneration,
            authoritySha256 = proof,
            rebuilt.Authority,
            ArchiveAuthority = promotion?.Authority,
            ArchiveRemaps = promotion?.Remaps.Count
        };

        async ValueTask ReconcileRetentionAsync()
        {
            if (SiloRetentionState.Read(root.Root).Attempt is null) return;
            using var index = new SiloCatalogIndex(root.IndexDatabasePath, binding, clock);
            var catalog = new SiloCatalog(index, stores, evidence);
            var payloads = new SiloFilePayloadSpool(root, settings.MaximumStagedBytes, settings.MaximumStagedFiles);
            using var publisher = new SiloPublisher(state, root.Spool, writer, catalog, payloads, binding, clock);
            var budget = SiloFilesystemObservation.CreateBudget(root.Root.Path, settings.DataRoot,
                settings.MaximumStagedBytes, settings.ReclaimCaptureHourBytes, installed.ReadExactAllocationBytes);
            var retention = new SiloRetention(state, index, publisher, catalog, writer, root.Root, installed.Store, budget, clock);
            _ = await retention.SweepAsync(canStartDelete: false, static _ => ValueTask.FromResult<IReadOnlyList<SiloRetentionHold>>([]),
                archive: null, cancellationToken, verifiedStoreExit: _ => true).ConfigureAwait(false);
            if (SiloRetentionState.Read(root.Root).Attempt is not null)
                throw new InvalidDataException("The replacement could not verify the outcome of a retained delete.");
        }
    }

    private static string RetentionOperation(Guid operation) => $"recovery-hold-expiry:{operation:D}";
}
