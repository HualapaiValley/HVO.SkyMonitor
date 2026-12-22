using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>The process owner of the installed writer, local publication State, and catalog.</summary>
internal sealed class SiloInstalledStorage : ICameraAgentSiloVerification, IDisposable
{
    internal static IReadOnlyDictionary<string, long> InitialIdentityFloors { get; } =
        new Dictionary<string, long> { ["capture-sequence"] = 0 };

    private readonly SiloInstalledStore _installed;
    private readonly SiloArchiveStore? _archiveReads;
    private readonly SiloStateRoot _root;
    private readonly PhysicalRoot _rawRoot;
    private readonly SiloJournalWriter _journal;
    private readonly long _writerGeneration;
    private readonly ISiloGenerationWitness _generationWitness;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private bool _localInitialized;
    private bool _captureControlFloorVerified;
    private bool _bindingVerified;
    private int _disposed;

    public SiloInstalledStorage(SiloInstalledSettings settings, IOptions<CameraAgentHostOptions> options, TimeProvider clock,
        ISiloFaults? faults = null, Func<ISiloObjectStore, ISiloObjectStore>? decorateReadStore = null,
        IConfiguration? configuration = null, IStorageCapacityProvider? capacity = null)
        : this(settings, options, clock, faults, decorateReadStore, installedStore: null, payloadSpool: null,
            configuration: configuration, capacity: capacity)
    {
    }

    internal SiloInstalledStorage(SiloInstalledSettings settings, IOptions<CameraAgentHostOptions> options, TimeProvider clock,
        ISiloFaults? faults, Func<ISiloObjectStore, ISiloObjectStore>? decorateReadStore, SiloInstalledStore? installedStore,
        ISiloPayloadSpool? payloadSpool, IConfiguration? configuration = null, IStorageCapacityProvider? capacity = null)
    {
        _clock = clock;
        var rawRoot = Path.GetFullPath(options.Value.RawIngressRoot);
        Directory.CreateDirectory(rawRoot);
        _rawRoot = PhysicalRoot.Open(rawRoot);
        var statePath = _rawRoot.Resolve(".silo");
        _root = SiloStateRoot.Acquire(statePath);
        try
        {
            Binding = settings.Binding;
            _writerGeneration = settings.WriterGeneration;
            _generationWitness = SiloLocalGenerationAuthority.Read(_root.Root, Binding, _writerGeneration, settings.WriterAuthoritySha256);
            Spool = payloadSpool ?? new SiloFilePayloadSpool(_root, settings.MaximumStagedBytes, settings.MaximumStagedFiles);
            _installed = installedStore ?? new(settings);
            State = new(_root.PublicationDatabasePath, Binding, clock);
            Index = new(_root.IndexDatabasePath, Binding, clock);
            _archiveReads = CreateArchiveReader(configuration?.GetSection("CameraAgent:SiloArchive"), Binding, clock);
            var stores = new SiloStoreSet(decorateReadStore?.Invoke(_installed.Store) ?? _installed.Store,
                _archiveReads is null ? [] : [new SiloArchiveCatalogReader(_archiveReads)]);
            Catalog = new(Index, stores, _generationWitness, faults);
            _journal = new(State, _root.Spool, _installed.Store, Binding, clock, faults);
            Publisher = new(State, _root.Spool, _journal, Catalog, Spool, Binding, clock, faults);
            DiskBudget = SiloFilesystemObservation.CreateBudget(_root.Root.Path, settings.DataRoot,
                settings.MaximumStagedBytes, settings.ReclaimCaptureHourBytes, _installed.ReadExactAllocationBytes, capacity);
            Retention = new(State, Index, Publisher, Catalog, _journal, _root.Root, _installed.Store, DiskBudget, clock, faults);
            Publisher.RetentionFence = Retention.ReadUnsettledTarget;
            RestoreCache = new(PhysicalState, settings.RestoreCacheMaximumBytes, settings.RestoreCacheMaximumAge, DiskBudget, Retention, clock);
            Restore = CreateRestore(new DeploymentObservingDayCalendarProvider());
        }
        catch
        {
            Index?.Dispose();
            _installed?.Dispose();
            _archiveReads?.Dispose();
            _root.Dispose();
            throw;
        }
    }

    public SiloStorageBinding Binding { get; }

    public SiloCatalog Catalog { get; }

    public SiloPublicationState State { get; }

    public SiloCatalogIndex Index { get; }

    public SiloPublisher Publisher { get; }

    internal SiloPublicationWakeup PublicationWakeup { get; } = new();

    internal SiloRetention Retention { get; }

    internal ISiloVersionMetadata? SourceVersionMetadata => _installed.Store as ISiloVersionMetadata;

    internal SiloDiskBudget DiskBudget { get; }

    internal SiloRestore Restore { get; }

    internal SiloRestore CreateRestore(IObservingDayCalendarProvider calendar) =>
        new(Index, Catalog.Stores, RestoreCache, calendar, () => BindingVerified, Retention.ReadUnsettledTarget);

    private SiloRestoreCache RestoreCache { get; }

    internal (long? TrashBytes, int Pending, long MeasuredBytes, bool DeleteUnsettled) ReadReclamation()
    {
        var state = SiloRetentionState.Read(PhysicalState);
        var reclaim = state.ReclaimLedger;
        return (reclaim?.Floor.TrashBytes, reclaim?.Entries.Count ?? 0,
            reclaim?.Entries.Sum(static entry => entry.Allocation?.Bytes ?? 0) ?? 0,
            state.Attempt is { DispositionCommitted: false });
    }

    internal long RestoreCacheBytes => RestoreCache.UsedBytes;

    internal long? PublicationSpoolBytes => (Spool as SiloFilePayloadSpool)?.UsedBytes;

    internal SiloJournalWriter ArchiveJournal => _journal;

    public ISiloPayloadSpool Spool { get; }

    internal SemaphoreSlim RawLifecycle => RawIngressLifecycleLock.ForRoot(_rawRoot.Path);

    internal PhysicalRoot PhysicalState => _root.Root;

    public bool BindingVerified => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _bindingVerified);

    /// <summary>
    /// Whether live binding authority remains verified for an already-admitted operation.
    /// Orderly <see cref="Dispose"/> clears <see cref="BindingVerified"/> without clearing this flag,
    /// so drained reads complete while live authority refusals are still enforced immediately.
    /// </summary>
    internal bool AuthorityVerified => Volatile.Read(ref _bindingVerified);

    internal ValueTask CleanExpiredRestoreCacheAsync(Func<IDisposable?> enterMaintenance, CancellationToken cancellationToken)
    {
        using var lease = enterMaintenance();
        if (lease is not null) RestoreCache.Clean(cancellationToken);
        return ValueTask.CompletedTask;
    }

    private static SiloArchiveStore? CreateArchiveReader(IConfigurationSection? settings, SiloStorageBinding binding, TimeProvider clock)
    {
        if (settings?["StoreId"] is not { Length: > 0 }) return null;
        try
        {
            var marker = SiloArchiveStore.ReadMarker(settings);
            return marker.SourceBindingId == binding.BindingId && marker.Bucket != binding.Bucket
                ? SiloArchiveStore.Create(settings, marker, clock) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or SiloArchiveException or System.Security.Cryptography.CryptographicException)
        {
            // The archive worker reports unusable optional configuration. Local storage can still start.
            return null;
        }
    }

    internal FileStream OpenReadScratch()
    {
        var path = _root.Root.Resolve($"read-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        try
        {
            // Silo State requires Linux directory durability. An unlinked scratch file cannot survive process loss.
            File.Delete(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal async ValueTask<long> ReadViewCursorAsync(CancellationToken cancellationToken)
    {
        var path = _root.Root.Resolve("centered-view-cursor");
        if (!File.Exists(path)) return 0;
        if (new FileInfo(path).Length is < 1 or > 19 || !long.TryParse(
            await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), NumberStyles.None, CultureInfo.InvariantCulture,
            out var value) || value < 0)
            throw new InvalidDataException("The Silo centered-view publication cursor is invalid.");
        return value;
    }

    internal async ValueTask WriteViewCursorAsync(long order, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(order.ToString(CultureInfo.InvariantCulture));
        await AtomicPublisher.PublishAsync(_root.Root, "centered-view-cursor", PublishMode.Replace,
            (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Verify the installed binding and at most one committed journal version. Tail recovery is separate.</summary>
    public async ValueTask VerifyReadinessAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = new SiloCatalogIndex.Operation(Index);
        await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var metadata = SiloPublicationState.BindingMetadata(Binding);
            // Refuse existing local drift before a caller deadline can interrupt remote verification.
            if (_localInitialized)
                await VerifyLocalOwnershipReadOnlyAsync(metadata, cancellationToken).ConfigureAwait(false);

            try
            {
                await _installed.VerifyAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SiloStoreUnavailableException) when (_localInitialized)
            {
                // Preserve the cached binding decision only after revalidating current local authority.
                await VerifyLocalOwnershipReadOnlyAsync(metadata, cancellationToken).ConfigureAwait(false);
                throw;
            }
            SiloJournalHead head;
            if (_localInitialized)
            {
                head = await VerifyLocalOwnershipReadOnlyAsync(metadata, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Prove both owners and all pending catalog files before either initializer writes.
                var hasWriter = await SiloSqlite.InspectAsync(State.Path, SiloPublicationState.Format, metadata,
                    _root.Root.Path, cancellationToken).ConfigureAwait(false);
                await SiloCatalogFiles.PreflightAsync(Index.Path, SiloCatalogIndex.Format, metadata, cancellationToken).ConfigureAwait(false);
                // An empty file is no more evidence of a surviving writer than a missing one.
                if (!hasWriter)
                {
                    await foreach (var _ in _installed.Store.ListKeysAsync(SiloObjectNamespace.JournalPrefix, null, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        throw new SiloConflictException("silo.writer-state-missing", "The installed Silo journal already exists. Recover its writer State before starting CameraAgent.");
                    }
                }
                await State.InitializeAsync(cancellationToken).ConfigureAwait(false);
                await Index.InitializeAsync(cancellationToken).ConfigureAwait(false);
                _localInitialized = true;
                head = await InspectWriterHeadAsync(metadata, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                if (head.Position is { } position)
                {
                    var key = SiloObjectNamespace.SegmentKey(position);
                    var locator = new SiloExactLocator(Binding.StoreId, Binding.Bucket, key, head.VersionId!);
                    var bytes = await SiloVerifier.ReadExactMetadataAsync(_installed.Store, locator, cancellationToken).ConfigureAwait(false);
                    if (bytes is null || SiloHash.Sha256(bytes) != head.Sha256)
                        throw new SiloConflictException("silo.writer-head-changed", "The installed Silo store no longer contains the exact committed journal head.");
                    if (_writerGeneration > 1)
                    {
                        await VerifyGenerationOpeningAsync(position, bytes, cancellationToken).ConfigureAwait(false);
                        if (!_captureControlFloorVerified)
                        {
                            await VerifyCaptureControlFloorAsync(cancellationToken).ConfigureAwait(false);
                            _captureControlFloorVerified = true;
                        }
                    }
                }
                else
                {
                    await _journal.OpenFirstGenerationAsync(InitialIdentityFloors, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (SiloStoreUnavailableException) when (_localInitialized)
            {
                await VerifyLocalOwnershipReadOnlyAsync(metadata, cancellationToken).ConfigureAwait(false);
                throw;
            }
            // The journal reads can outlast the ownership proof used to select the head.
            await VerifyLocalOwnershipReadOnlyAsync(metadata, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _bindingVerified, true);
        }
        catch (Exception exception) when (exception is SiloConflictException or SiloDataException or SqliteException or InvalidDataException or
            (IOException and not SiloStoreUnavailableException))
        {
            // An unreachable remote store leaves the verified binding intact so capture can spool locally.
            Volatile.Write(ref _bindingVerified, false);
            throw;
        }
        finally
        {
            _initialization.Release();
        }
    }

    private async ValueTask<SiloJournalHead> VerifyLocalOwnershipReadOnlyAsync(
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        await SiloCatalogFiles.PreflightAsync(Index.Path, SiloCatalogIndex.Format, metadata, cancellationToken,
            requireLive: true).ConfigureAwait(false);
        return await InspectWriterHeadAsync(metadata, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SiloJournalHead> InspectWriterHeadAsync(
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        SiloJournalHead? head = null;
        if (!await SiloSqlite.InspectAsync(State.Path, SiloPublicationState.Format, metadata, _root.Root.Path, cancellationToken,
            inspect: async (connection, transaction, token) =>
                head = await SiloPublicationState.ReadHeadAsync(connection, transaction, token).ConfigureAwait(false),
            inspectMayReopenSource: false).ConfigureAwait(false))
            throw new SiloFormatRefusedException(SiloPublicationState.Format.Subject, "a missing or empty database",
                SiloPublicationState.Format.Format, sqlite: true);
        if (head!.WriterGeneration != _writerGeneration || _writerGeneration > 1 && head.Generation != _writerGeneration)
            throw new SiloConflictException("silo.writer-generation-mismatch", "The Silo writer State belongs to a different generation.");
        return head;
    }

    private async ValueTask VerifyCaptureControlFloorAsync(CancellationToken cancellationToken)
    {
        var path = _rawRoot.Resolve(Path.Combine("journal", "raw-ingress.db"));
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = database.CreateCommand();
        command.CommandText = "SELECT version FROM capture_control_state WHERE state_key = 1;";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long version ||
            version < SiloGenerationWitnessRecord.FirstIdentity(_writerGeneration) ||
            version >= SiloGenerationWitnessRecord.FirstIdentity(_writerGeneration + 1))
            throw new SiloConflictException("silo.capture-control-floor-unproven", "The recovered writer has no durable capture-control floor.");
    }

    private async ValueTask VerifyGenerationOpeningAsync(
        SiloJournalPosition head, byte[] headBytes, CancellationToken cancellationToken)
    {
        var position = new SiloJournalPosition(_writerGeneration, 1);
        var committed = await State.ReadCommittedSegmentAsync(position, cancellationToken).ConfigureAwait(false);
        if (committed is null)
            throw new SiloConflictException("silo.writer-opening-missing", "The recovered writer generation has no committed opening.");
        var key = SiloObjectNamespace.SegmentKey(position);
        var bytes = head == position ? headBytes : await SiloVerifier.ReadExactMetadataAsync(
            _installed.Store, new(Binding.StoreId, Binding.Bucket, key, committed.VersionId), cancellationToken).ConfigureAwait(false);
        if (bytes is null || SiloHash.Sha256(bytes) != committed.Sha256 ||
            SiloJson.ReadSegment(bytes, key) is not { } segment || segment.StorageBindingId != Binding.BindingId ||
            segment.InstanceId != Binding.InstanceId || segment.Position != position ||
            segment.Records[0] is not SiloGenerationOpenRecord open || !_generationWitness.IsWitnessed(open, position, committed.Sha256))
            throw new SiloConflictException("silo.writer-opening-unproven", "The current Silo writer opening does not match its independent witnesses.");
    }

    public async ValueTask<CameraAgentSiloVerificationResult> VerifyAsync(CancellationToken cancellationToken)
    {
        await VerifyReadinessAsync(cancellationToken).ConfigureAwait(false);
        if (Retention.ReadUnsettledTarget() is not null)
            throw new SiloConflictException("silo.retention-delete-unsettled", "Silo must settle its exact-version delete before storage verification.");
        await VerifyAdmissionJournalAsync(cancellationToken).ConfigureAwait(false);
        var (cursor, cursorSha) = await Index.ReadCursorAsync(cancellationToken).ConfigureAwait(false);
        if (cursor is null)
        {
            var writer = await State.ReadWriterEvidenceAsync(cancellationToken).ConfigureAwait(false);
            if (writer.Head == new SiloJournalPosition(1, 1))
            {
                await Catalog.CatchUpAsync(writer, null, cancellationToken).ConfigureAwait(false);
                (cursor, cursorSha) = await Index.ReadCursorAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        if (cursor is not { } cutoff || cursorSha is null ||
            await State.CommittedSha256Async(cutoff, cancellationToken).ConfigureAwait(false) != cursorSha)
            throw new SiloConflictException("silo.catalog-recovering", "The Silo catalog has not reached the committed journal head.");

        var journal = new SiloJournalWalker(_installed.Store, Binding, _generationWitness);
        var bound = new SiloJournalBound(true, cutoff, cursorSha, State);
        var end = await journal.WalkAsync(null, null, static _ => ValueTask.FromResult(true), cancellationToken, bound).ConfigureAwait(false);
        if (end.Reason != SiloPrefixEnd.Tail || !bound.IsReachedBy(end.Last, end.LastSha256))
            throw new SiloConflictException("silo.journal-verification-failed", "The Silo journal could not be verified through the catalog cutoff.");

        return await Index.VerifyHistoryAsync(new(Catalog.Stores.Local), cutoff, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask VerifyAdmissionJournalAsync(CancellationToken cancellationToken)
    {
        var path = _rawRoot.Resolve(Path.Combine("journal", "raw-ingress.db"));
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            _rawRoot.Verify(path + suffix, "silo-verify-admission-journal");
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await SqliteRawCaptureJournal.ValidateSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            throw new InvalidDataException("The Silo admission journal could not be fully verified.", exception);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (Index.Close(DisposeResources)) DisposeResources();
    }

    // The index owns shutdown admission. Its final operation releases the store clients
    // and exclusive State root only after both catalog gates and initialization drain.
    private void DisposeResources()
    {
        Restore.Dispose();
        RestoreCache.Dispose();
        Publisher.Dispose();
        _journal.Dispose();
        _installed.Dispose();
        _archiveReads?.Dispose();
        _initialization.Dispose();
        _root.Dispose();
    }
}
