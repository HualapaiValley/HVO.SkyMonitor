using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed partial class SiloArchiveWorker(IConfiguration configuration, IServiceProvider services, TimeProvider clock,
    ILogger<SiloArchiveWorker> logger) : BackgroundService, ICameraAgentSiloArchive, ISiloRetentionArchive
{
    private const int DiscoverLimit = 64;
    private const int PrefixLimit = 16;
    private const int VerifyLimit = 4;
    internal const int RestoreReadLimit = 8;
    private const int IdlePollSeconds = 2;
    // Leave room in the 30-second receipt lookup window for verification and a replica retry.
    private const int MaxFaultPollSeconds = 8;
    // Allow two fault polls between replica checks without letting replication lag park work for minutes.
    private const int MaxReplicaRetrySeconds = 16;
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RestoreContentionDelay = TimeSpan.FromMilliseconds(100);
    private readonly SiloArchiveReplicaRepair _replicaRepair = new(clock);
    private readonly SiloArchiveReadPool _archiveReads = new(clock);
    private readonly SiloArchiveReadPool _archiveVerification = new(clock);
    private int _downloadsInProgress;
    private long _archiveScratchBytes;
    private PrefixRetry? _prefixRetry;
    private SiloArchiveMarker? _unreachableArchive;

    private sealed record PrefixRetry(SiloArchiveMarker Marker, SiloJournalPosition Position, int Attempts, DateTimeOffset Next, SiloArchiveException Fault);
    private SiloArchiveIndex? _index;
    private CameraAgentSiloArchiveStatus _status = new("disabled", null);

    private IConfigurationSection Settings => configuration.GetSection("CameraAgent:SiloArchive");

    public CameraAgentSiloArchiveStatus Status => Volatile.Read(ref _status);

    public override void Dispose()
    {
        base.Dispose();
        _archiveReads.Dispose();
        _archiveVerification.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => RunLoopAsync(stoppingToken);

    internal async Task RunLoopAsync(CancellationToken stoppingToken,
        Func<CancellationToken, Task<bool>>? beforeBatch = null)
    {
        var pollSeconds = IdlePollSeconds;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (beforeBatch is not null && !await beforeBatch(stoppingToken).ConfigureAwait(false))
                    return;
                var (result, continuePromptly) = await RunBatchAsync(stoppingToken).ConfigureAwait(false);
                pollSeconds = result.State is "blocked" or "failed" ? Math.Min(2 * pollSeconds, MaxFaultPollSeconds) : IdlePollSeconds;
                if (continuePromptly)
                {
                    await Task.Yield();
                    continue;
                }
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async ValueTask<CameraAgentSiloArchiveStatus> RunCycleAsync(CancellationToken stoppingToken) =>
        (await RunBatchAsync(stoppingToken).ConfigureAwait(false)).Status;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The optional archive worker reports isolated failures without terminating local capture.")]
    private async ValueTask<(CameraAgentSiloArchiveStatus Status, bool ContinuePromptly)> RunBatchAsync(CancellationToken stoppingToken)
    {
        var enabled = false;
        string? storeId = null;
        string? bucket = null;
        SiloArchiveIndex? index = null;
        string? state = null;
        string? reason = null;
        var continuePromptly = false;
        SiloInstalledStorage? source = null;
        SiloJournalPosition? writerHead = null;
        SiloJournalPosition verifiedPrefix = default;
        try
        {
            var settings = Settings;
            enabled = settings.GetValue("ReplicationEnabled", false);
            if (!enabled) _archiveVerification.Reset();
            if (!enabled && !HasArchiveConfiguration(settings))
            {
                Volatile.Write(ref _index, null);
                _prefixRetry = null;
                _unreachableArchive = null;
                _archiveReads.Reset();
                ResetArchiveGauges();
                return (Publish(new("disabled", null)), false);
            }
            var marker = SiloArchiveStore.ReadMarker(settings);
            (storeId, bucket) = (marker.StoreId, marker.Bucket);
            source = services.GetService<SiloInstalledStorage>();
            var bound = source is not null && source.Binding.BindingId == marker.SourceBindingId &&
                source.Binding.Bucket != marker.Bucket;
            if (!bound) Volatile.Write(ref _index, null);
            if (!enabled)
            {
                _prefixRetry = null;
                _unreachableArchive = null;
                ResetArchiveGauges();
                if (bound)
                    index = await TryOpenIndexAsync(source!, marker, create: false, stoppingToken).ConfigureAwait(false);
                var disabled = index is null ? null : await index.ReadBacklogAsync(stoppingToken).ConfigureAwait(false);
                return (Publish(new("disabled", null, storeId, bucket, VerifiedCutoff: disabled?.Cutoff, LatestVerifiedReceipt: disabled?.Latest)), false);
            }
            if (!bound || source is null)
            {
                _archiveVerification.Reset();
                throw new SiloArchiveException("blocked", "archive-source-binding-mismatch");
            }

            var bindingVerified = source.BindingVerified;
            index = await TryOpenIndexAsync(source, marker, create: bindingVerified, stoppingToken).ConfigureAwait(false);
            if (!bindingVerified)
                throw new SiloArchiveException("pending", "archive-local-publication-index-pending");

            ArgumentNullException.ThrowIfNull(index);
            using var archiveLease = _archiveVerification.Rent(SiloArchiveStore.ReadConnection(settings, marker));
            var archive = archiveLease.Store;
            string? verifiedSha;
            (verifiedPrefix, verifiedSha) = await index.ReadPrefixAsync(stoppingToken).ConfigureAwait(false);
            writerHead = (await source.State.ReadHeadAsync(stoppingToken).ConfigureAwait(false)).Position;
            if (verifiedPrefix != default && (writerHead is null || verifiedPrefix > writerHead ||
                await source.State.CommittedSha256Async(verifiedPrefix, stoppingToken).ConfigureAwait(false) != verifiedSha))
                throw new SiloArchiveException("failed", "archive-prefix-outside-writer-history");
            // The local backlog remains observable even when the archive cannot answer the next request.
            await index.DiscoverAsync(source.Index, DiscoverLimit, stoppingToken).ConfigureAwait(false);
            await VerifyArchiveAsync(archive, index, stoppingToken).ConfigureAwait(false);
            var repairHeadsBeforeBatch = _replicaRepair.SuccessfulHeads;
            archive.RepairMissingVersionAsync = source.SourceVersionMetadata is { } metadata
                ? (replica, token) => _replicaRepair.TriggerAsync(metadata, replica, token) : null;
            var verification = new SiloArchiveVerification(archive, clock);
            var due = await index.ReadDueAsync(clock.GetUtcNow(), VerifyLimit, stoppingToken).ConfigureAwait(false);
            var receiptProgress = false;
            for (var attempt = 0; attempt < due.Count; attempt++)
            {
                if (attempt > 0)
                    await PaceArchiveVerificationAsync(Volatile.Read(ref _downloadsInProgress), clock, stoppingToken).ConfigureAwait(false);
                if (source.Retention.ReadUnsettledTarget() is not null) break;
                receiptProgress |= await VerifyAttemptAsync(source, archive, verification, index, due[attempt], stoppingToken).ConfigureAwait(false);
            }

            var (position, head, prefix) = await AdvancePrefixAsync(source, archive, index, verifiedPrefix, verifiedSha, stoppingToken)
                .ConfigureAwait(false);
            var prefixProgress = position > verifiedPrefix;
            (verifiedPrefix, writerHead) = (position, head);
            var morePrefix = prefix is null && position < head;
            if (prefix is not null)
                (state, reason) = (prefix.State, prefix.Reason);
            else if (morePrefix)
                (state, reason) = ("pending", "archive-journal-verification-pending");

            // Continue with other due work after a repair hint. The missed version still honors its retry deadline.
            continuePromptly = morePrefix ||
                (receiptProgress || prefixProgress || _replicaRepair.SuccessfulHeads != repairHeadsBeforeBatch) &&
                prefix?.Reason is not (SiloArchiveStore.UnreachableReason or "archive-journal-unavailable") &&
                source.Retention.ReadUnsettledTarget() is null &&
                await index.HasDueAsync(clock.GetUtcNow(), stoppingToken).ConfigureAwait(false);
        }
        catch (SiloArchiveException exception)
        {
            stoppingToken.ThrowIfCancellationRequested();
            (state, reason) = (exception.State, exception.Reason);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException &&
            !stoppingToken.IsCancellationRequested)
        {
            _archiveVerification.Reset();
            (state, reason) = ("failed", "archive-configuration-or-evidence-invalid");
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            (state, reason) = ("blocked", "archive-verification-unavailable");
        }

        SiloArchiveBacklog? backlog = null;
        var now = clock.GetUtcNow();
        try
        {
            if (index is not null)
                backlog = await index.ReadBacklogAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            return (Publish(Status with { State = "failed", Reason = "archive-work-index-unavailable" }), false);
        }

        if (enabled)
            await UpdateArchiveGaugesAsync(index, source?.State, verifiedPrefix, writerHead, now, stoppingToken).ConfigureAwait(false);

        state = state is "blocked" or "failed" ? state
            : backlog?.Failed > 0 ? "failed"
            : backlog?.Blocked > 0 ? "blocked"
            : state == "pending" || backlog?.Count > 0 ? "pending"
            : "reachable";
        reason ??= state switch { "failed" => "archive-receipt-verification-failed", "blocked" => "archive-replica-backlog-blocked", _ => null };
        return (Publish(new(state, reason, storeId, bucket, enabled, backlog?.Count ?? 0, backlog?.Bytes ?? 0,
            backlog?.Oldest is { } oldest ? Math.Max(0, (long)(now - oldest).TotalSeconds) : null,
            backlog?.Cutoff, backlog?.Latest)), continuePromptly);
    }

    // A batch starts immediately and adds at most three short waits even if all download slots stay busy.
    internal static Task PaceArchiveVerificationAsync(int downloads, TimeProvider clock, CancellationToken cancellationToken) =>
        downloads >= RestoreReadLimit - 1 ? Task.Delay(RestoreContentionDelay, clock, cancellationToken) : Task.CompletedTask;

    private async ValueTask VerifyArchiveAsync(SiloArchiveStore archive, SiloArchiveIndex index, CancellationToken cancellationToken)
    {
        try
        {
            await archive.VerifyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SiloArchiveException exception) when (exception.Reason == SiloArchiveStore.UnreachableReason)
        {
            _unreachableArchive = archive.Marker;
            throw;
        }

        if (_unreachableArchive == archive.Marker)
        {
            // The profile has recovered. Work parked on availability errors can use the normal retry slots again.
            var now = clock.GetUtcNow();
            await index.ResumeUnavailableRetriesAsync(now, cancellationToken).ConfigureAwait(false);
            if (_prefixRetry is { } retry && retry.Marker == archive.Marker && retry.Fault.State == "blocked" &&
                retry.Fault.Reason is "archive-journal-unavailable" or "archive-checkpoint-not-verified")
                _prefixRetry = retry with { Next = now };
        }
        _unreachableArchive = null;
    }

    private static void ResetArchiveGauges()
    {
        SiloOperationsTelemetry.SetOldestDueReceiptAge(TimeSpan.Zero);
        SiloOperationsTelemetry.SetArchivePrefixLag(0);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Read failures in optional metrics must preserve archive worker status and scheduling.")]
    private async ValueTask UpdateArchiveGaugesAsync(SiloArchiveIndex? index, SiloPublicationState? publicationState,
        SiloJournalPosition prefix, SiloJournalPosition? writer, DateTimeOffset now, CancellationToken stoppingToken)
    {
        try
        {
            if (SiloOperationsTelemetry.MeasureOldestDueReceipt)
                SiloOperationsTelemetry.SetOldestDueReceiptAge(index is null ? TimeSpan.Zero
                    : await index.ReadOldestDueReceiptAgeAsync(now, stoppingToken).ConfigureAwait(false));
            if (SiloOperationsTelemetry.MeasureArchivePrefixLag)
                SiloOperationsTelemetry.SetArchivePrefixLag(publicationState is not null && writer is { } head && head >= prefix
                    ? await publicationState.CountSegmentsBetweenAsync(prefix, head, stoppingToken).ConfigureAwait(false) : 0);
        }
        catch (Exception)
        {
            stoppingToken.ThrowIfCancellationRequested();
            ReportArchiveGaugeReadUnavailable(logger);
        }
        stoppingToken.ThrowIfCancellationRequested();
    }

    private static bool HasArchiveConfiguration(IConfigurationSection settings) =>
        !string.IsNullOrEmpty(settings["Endpoint"]) || !string.IsNullOrEmpty(settings["StoreId"]) ||
        !string.IsNullOrEmpty(settings["Bucket"]) || !string.IsNullOrEmpty(settings["SourceBindingId"]) ||
        !string.IsNullOrEmpty(settings["AccessKey"]) || !string.IsNullOrEmpty(settings["SecretKey"]) ||
        !string.IsNullOrEmpty(settings["AuthorityPem"]);

    public async ValueTask<bool> ProtectAsync(SiloObjectIdentity identity, SiloExactLocator survivor, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = SiloArchiveStore.Create(Settings, clock);
            await archive.VerifyAsync(cancellationToken).ConfigureAwait(false);
            if (!await archive.HasLegalHoldAsync(survivor, cancellationToken).ConfigureAwait(false) &&
                !await archive.TryPlaceLegalHoldAsync(Settings, survivor, cancellationToken).ConfigureAwait(false)) return false;
            return await VerifyProtectedAsync(archive, identity, survivor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SiloArchiveException or SiloStoreUnavailableException or ArgumentException)
        {
            return false;
        }
    }

    public async ValueTask<bool> ConfirmProtectedAsync(SiloObjectIdentity identity, SiloExactLocator survivor, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = SiloArchiveStore.Create(Settings, clock);
            return await VerifyProtectedAsync(archive, identity, survivor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SiloArchiveException or SiloStoreUnavailableException or ArgumentException)
        {
            return false;
        }
    }

    private static async ValueTask<bool> VerifyProtectedAsync(SiloArchiveStore archive, SiloObjectIdentity identity,
        SiloExactLocator survivor, CancellationToken cancellationToken) =>
        await archive.HasLegalHoldAsync(survivor, cancellationToken).ConfigureAwait(false) &&
        !await archive.WasExpiredAsync(survivor, cancellationToken).ConfigureAwait(false) &&
        (await archive.ProbeAsync(identity, survivor, captureBytes: false, cancellationToken).ConfigureAwait(false)).Status == SiloProbeStatus.Verified;

    public async ValueTask<bool> IsAuthorityExpiredAsync(SiloExactLocator locator, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = SiloArchiveStore.Create(Settings, clock);
            if (locator.StoreId != archive.Marker.StoreId || locator.Bucket != archive.Marker.Bucket ||
                !await archive.WasExpiredAsync(locator, cancellationToken).ConfigureAwait(false)) return false;
            using var open = await archive.Objects.OpenVersionAsync(locator.Key, locator.VersionId, cancellationToken).ConfigureAwait(false);
            return open.Status == SiloOpenStatus.NoSuchVersion;
        }
        catch (Exception exception) when (exception is SiloArchiveException or SiloStoreUnavailableException or ArgumentException)
        {
            return false;
        }
    }

    private async ValueTask<SiloArchiveIndex?> TryOpenIndexAsync(SiloInstalledStorage source, SiloArchiveMarker marker,
        bool create, CancellationToken cancellationToken)
    {
        var path = source.PhysicalState.Resolve(marker.StoreId + ".db");
        var current = Volatile.Read(ref _index);
        var exists = File.Exists(path);
        if (current is not null && current.Matches(marker) && exists)
        {
            // A marker describes the configured store. It cannot vouch for a changed file.
            await current.VerifyExistingAsync(cancellationToken).ConfigureAwait(false);
            return current;
        }
        Volatile.Write(ref _index, null);
        if (!create && !exists) return null;
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            source.PhysicalState.Verify(path + suffix, "silo-archive-index");
        var index = new SiloArchiveIndex(path, marker);
        await index.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await index.ClampReplicaRetryDeadlinesAsync(clock.GetUtcNow().AddSeconds(MaxReplicaRetrySeconds), cancellationToken)
            .ConfigureAwait(false);
        Volatile.Write(ref _index, index);
        return index;
    }

    private CameraAgentSiloArchiveStatus Publish(CameraAgentSiloArchiveStatus status)
    {
        var previous = Interlocked.Exchange(ref _status, status);
        if (previous.State != status.State) SiloOperationsTelemetry.RecordArchive(status.State);
        if (previous.State != status.State || previous.Reason != status.Reason)
            ReportState(logger, status.State, status.Reason);
        return status;
    }

    private async ValueTask<bool> VerifyAttemptAsync(SiloInstalledStorage source, SiloArchiveStore archive, SiloArchiveVerification verification,
        SiloArchiveIndex index, SiloArchiveWork work, CancellationToken stoppingToken)
    {
        var state = "reachable";
        string? reason = null;
        SiloCommittedSegment? receipt = null;
        var awaitingRefresh = false;
        var committedReceipt = false;
        SiloJournalPosition? expiryPosition = null;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            deadline.CancelAfter(AttemptLimit);
            try
            {
                var retentionEpoch = SiloRetentionState.Read(source.PhysicalState).LastSettledAttemptId;
                var prefix = (await index.ReadPrefixAsync(deadline.Token).ConfigureAwait(false)).Position;
                var position = work.Publication.Position;
                var committed = await source.State.ReadCommittedSegmentAsync(position, deadline.Token).ConfigureAwait(false)
                    ?? throw new SiloArchiveException("failed", "archive-source-commit-missing");
                var evidence = await verification.VerifyPublicationAsync(work.Publication, committed, source.Index, prefix, deadline.Token)
                    .ConfigureAwait(false);
                if (work.Receipt is { } previous)
                    await RecordArchiveDispositionsAsync(source, archive, verification, work.Publication, previous, evidence, retentionEpoch, deadline.Token)
                        .ConfigureAwait(false);
                if (evidence.Records.Count == 0)
                {
                    state = "policy-expired";
                    expiryPosition = evidence.LocalExpiryPosition;
                }
                else
                {
                    var (candidate, historical, appended) = await GetOrCommitReceiptAsync(source, archive, verification, work,
                        evidence, retentionEpoch, deadline.Token).ConfigureAwait(false);
                    committedReceipt = appended;
                    bool current;
                    (receipt, awaitingRefresh, current) = await VerifyReceiptAsync(verification, work, evidence, candidate, historical, prefix, deadline.Token)
                        .ConfigureAwait(false);
                    if (!current)
                        (state, reason) = ("pending", SiloArchiveIndex.ReceiptRefreshPending);
                }
            }
            // A lost archive connection blocks the cycle. Leave this publication due for the next reachable pass.
            catch (SiloArchiveException exception) when (exception.Reason != SiloArchiveStore.UnreachableReason)
            {
                (state, reason) = (exception.State, exception.Reason);
                if (state == "pending" && work.Attempts >= 5)
                    state = "blocked";
            }
            catch (Exception exception) when (exception is IOException ||
                exception is OperationCanceledException && !stoppingToken.IsCancellationRequested)
            {
                (state, reason) = ("blocked", "archive-attempt-unavailable");
            }
            catch (Exception exception) when (exception is SiloDataException or SiloConflictException or JsonException)
            {
                (state, reason) = ("failed", "archive-attempt-evidence-invalid");
            }
        }
        stoppingToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        var resetAttempts = state == "reachable" && !awaitingRefresh;
        var retry = now + (resetAttempts
            ? TimeSpan.FromDays(1)
            : RetryDelay(work.Attempts, awaitingRefresh || SiloArchiveIndex.IsReplicaVersionPending(reason)));
        var settled = await index.CompleteAttemptAsync(work, state, reason, retry, receipt, now, resetAttempts, stoppingToken, expiryPosition)
            .ConfigureAwait(false);
        // The receipt commit can advance work even while that exact journal version is still replicating.
        return committedReceipt || settled && !awaitingRefresh;
    }

    private async ValueTask RecordArchiveDispositionsAsync(SiloInstalledStorage source, SiloArchiveStore archive,
        SiloArchiveVerification verification, SiloPublicationRef publication, SiloCommittedSegment previous,
        SiloArchivePublicationEvidence current, string? retentionEpoch, CancellationToken cancellationToken)
    {
        var historical = await verification.ReadReceiptAsync(previous, publication, verifyCopies: false, cancellationToken, current)
            .ConfigureAwait(false);
        foreach (var copy in historical.Copies.Where(copy => !current.Copies.TryGetValue(copy.Identity.Role, out var verified) ||
            verified.Locator != copy.Locator).DistinctBy(static copy => copy.Locator))
        {
            var exact = copy.Locator;
            if (!await archive.WasExpiredAsync(exact, cancellationToken).ConfigureAwait(false)) continue;
            using var observed = await archive.Objects.OpenVersionAsync(exact.Key, exact.VersionId, cancellationToken).ConfigureAwait(false);
            if (observed.Status != SiloOpenStatus.NoSuchVersion) continue;

            var intentId = SiloHash.Sha256(SiloJson.Serialize(exact));
            var operation = "archive-disposition:" + intentId;
            await CommitArchiveEvidenceAsync(source, retentionEpoch, async () =>
            {
                await source.ArchiveJournal.ReconcilePendingAsync(cancellationToken).ConfigureAwait(false);
                if (await source.State.ReadOperationAsync(operation, cancellationToken).ConfigureAwait(false) is not null) return false;
                await source.ArchiveJournal.AppendAsync(
                    [
                        new SiloExpiryIntentRecord(intentId, SiloExpiryScope.Copy, copy.Identity, "archive-custody-observed",
                            [new(exact, SiloArchiveStore.Custody)], "archive-owner-expiry", LastCopy: false),
                        new SiloExpiryDispositionRecord(intentId, exact, SiloExpiryOutcome.AlreadyAbsent, clock.GetUtcNow(),
                            "archive-custody-and-exact-absence")
                    ], operation, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<(SiloCommittedSegment Receipt, SiloArchiveReceiptEvidence? Historical, bool Appended)> GetOrCommitReceiptAsync(
        SiloInstalledStorage source, SiloArchiveStore archive, SiloArchiveVerification verification, SiloArchiveWork work,
        SiloArchivePublicationEvidence evidence, string? retentionEpoch, CancellationToken cancellationToken)
    {
        var position = work.Publication.Position;
        var previous = work.Receipt;
        var operation = FormattableString.Invariant($"archive-copy/{archive.Marker.StoreId}/{position.Generation}/{position.Sequence}/{work.Publication.Index}");
        if (previous is not null) operation += "/" + previous.Sha256;
        var reconciled = await source.State.ReadPendingAsync(cancellationToken).ConfigureAwait(false) is { } pending &&
            pending.OperationId == operation;
        if (reconciled)
            await CommitArchiveEvidenceAsync(source, retentionEpoch, () => source.ArchiveJournal.ReconcilePendingAsync(cancellationToken),
                cancellationToken).ConfigureAwait(false);

        var recorded = await source.State.ReadOperationAsync(operation, cancellationToken).ConfigureAwait(false);
        if (recorded is not null)
            return (new(recorded.Position, recorded.Sha256, recorded.VersionId), null, reconciled);

        SiloArchiveReceiptEvidence? historical = null;
        if (previous is not null)
        {
            historical = await verification.ReadReceiptAsync(previous, work.Publication, verifyCopies: false, cancellationToken, evidence)
                .ConfigureAwait(false);
            if (!NeedsReceiptRefresh(evidence, historical)) return (previous, historical, false);
        }
        var receipt = await CommitArchiveEvidenceAsync(source, retentionEpoch,
            () => source.ArchiveJournal.AppendAsync(evidence.Records, operation, cancellationToken), cancellationToken).ConfigureAwait(false);
        return (receipt, historical, true);
    }

    private static async ValueTask<(SiloCommittedSegment? Receipt, bool AwaitingRefresh, bool Current)> VerifyReceiptAsync(
        SiloArchiveVerification verification, SiloArchiveWork work, SiloArchivePublicationEvidence evidence,
        SiloCommittedSegment receipt, SiloArchiveReceiptEvidence? historical, SiloJournalPosition prefix, CancellationToken cancellationToken)
    {
        var previous = work.Receipt;
        if (receipt == previous && historical is not null) return (receipt, false, true);
        if (previous is not null && receipt.Position > prefix)
        {
            historical ??= await verification.ReadReceiptAsync(previous, work.Publication, verifyCopies: false, cancellationToken, evidence)
                .ConfigureAwait(false);
            // The previous receipt can support the cutoff while its replacement replicates if its copies still verify.
            return CopiesAreCurrent(evidence, historical) ? (previous, true, true) : (null, true, false);
        }
        var candidate = await verification.ReadReceiptAsync(receipt, work.Publication, verifyCopies: false, cancellationToken, evidence)
            .ConfigureAwait(false);
        // A recorded replacement can age while waiting for the prefix. Keep its position for the next refresh.
        var needsRefresh = NeedsReceiptRefresh(evidence, candidate);
        return (receipt, needsRefresh, !needsRefresh);
    }

    private static ValueTask<T> CommitArchiveEvidenceAsync<T>(SiloInstalledStorage source, string? retentionEpoch,
        Func<ValueTask<T>> commit, CancellationToken cancellationToken) =>
        source.Publisher.WithPublicationLockAsync(async () =>
        {
            var retention = SiloRetentionState.Read(source.PhysicalState);
            if (retention.Attempt is not null || retention.LastSettledAttemptId != retentionEpoch)
                throw new SiloArchiveException("pending", "archive-retention-evidence-changed");
            return await commit().ConfigureAwait(false);
        }, cancellationToken, measureArchiveWait: true);

    private static bool NeedsReceiptRefresh(SiloArchivePublicationEvidence current, SiloArchiveReceiptEvidence historical)
    {
        var receipt = (SiloArchiveReceiptRecord)current.Records[0];
        var unverified = receipt.UnverifiedMembers ?? [];
        return current.Copies.Count != historical.Copies.Count || !CopiesAreCurrent(current, historical) ||
            unverified.Count != historical.Unverified.Count ||
            unverified.Any(member => historical.Unverified.GetValueOrDefault(member.Role) != member.State);
    }

    private static bool CopiesAreCurrent(SiloArchivePublicationEvidence current, SiloArchiveReceiptEvidence historical) =>
        historical.Copies.All(copy => current.Copies.TryGetValue(copy.Identity.Role, out var verified) &&
            verified.Locator == copy.Locator && verified.Identity == copy.Identity);

    private async ValueTask<(SiloJournalPosition Position, SiloJournalPosition Head, SiloArchiveException? Fault)> AdvancePrefixAsync(
        SiloInstalledStorage source, SiloArchiveStore archive,
        SiloArchiveIndex index, SiloJournalPosition position, string? sha, CancellationToken stoppingToken)
    {
        var head = (await source.State.ReadHeadAsync(stoppingToken).ConfigureAwait(false)).Position ?? default;
        if (_prefixRetry is { } retry && retry.Marker == archive.Marker && retry.Position == position &&
            clock.GetUtcNow() < retry.Next)
            return (position, head, retry.Fault);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(AttemptLimit);
        try
        {
            for (var count = 0; count < PrefixLimit && position < head; count++)
            {
                var committed = await source.State.ReadNextCommittedSegmentAsync(position, deadline.Token).ConfigureAwait(false)
                    ?? throw new SiloArchiveException("failed", "archive-source-commit-missing");
                var journal = await archive.ReadSegmentAsync(committed, deadline.Token).ConfigureAwait(false);
                if (journal.Previous != (position == default ? null : position) || journal.PreviousSha256 != sha)
                    throw new SiloArchiveException("failed", "archive-journal-chain-mismatch");
                foreach (var anchor in journal.Records.OfType<SiloAnchorRecord>())
                {
                    var identity = new SiloObjectIdentity(SiloIdentityKind.Manifest, "checkpoint", "1", anchor.CheckpointSha256, anchor.CheckpointLength);
                    var proof = await archive.ProbeAsync(identity, archive.ReplicaOf(anchor.Checkpoint), captureBytes: false, deadline.Token)
                        .ConfigureAwait(false);
                    if (proof.Status == SiloProbeStatus.Absent)
                        await archive.RequestReplicaRepairAsync(proof.Locator, deadline.Token).ConfigureAwait(false);
                    if (proof.Status != SiloProbeStatus.Verified)
                        throw new SiloArchiveException(proof.Status switch
                        {
                            SiloProbeStatus.Damaged => "failed",
                            SiloProbeStatus.Unavailable => "blocked",
                            _ => "pending"
                        }, "archive-checkpoint-not-verified");
                }
                await index.SavePrefixAsync(committed.Position, committed.Sha256, deadline.Token).ConfigureAwait(false);
                (position, sha) = (committed.Position, committed.Sha256);
            }
            _prefixRetry = null;
            return (position, head, null);
        }
        catch (SiloArchiveException exception) when (exception.Reason == SiloArchiveStore.UnreachableReason)
        {
            // Like receipts, keep connection-interrupted work due. The next batch must pass the profile check first.
            return (position, head, exception);
        }
        catch (SiloArchiveException exception)
        {
            return (position, head, DeferPrefix(archive.Marker, position, exception));
        }
        catch (Exception exception) when (exception is SiloDataException or JsonException)
        {
            return (position, head, DeferPrefix(archive.Marker, position, new("failed", "archive-journal-evidence-invalid")));
        }
        catch (Exception exception) when (exception is IOException ||
            exception is OperationCanceledException && !stoppingToken.IsCancellationRequested)
        {
            stoppingToken.ThrowIfCancellationRequested();
            return (position, head, DeferPrefix(archive.Marker, position, new("blocked", "archive-journal-unavailable")));
        }
    }

    private SiloArchiveException DeferPrefix(SiloArchiveMarker marker, SiloJournalPosition position, SiloArchiveException fault)
    {
        var attempts = _prefixRetry is { } retry && retry.Marker == marker && retry.Position == position
            ? Math.Min(retry.Attempts + 1, 7) : 0;
        var replicaPending = SiloArchiveIndex.IsReplicaVersionPending(fault.Reason) ||
            fault is { State: "pending", Reason: "archive-checkpoint-not-verified" };
        if (fault.State == "pending" && attempts >= 5)
            fault = new("blocked", fault.Reason);
        _prefixRetry = new(marker, position, attempts, clock.GetUtcNow() + RetryDelay(attempts, replicaPending), fault);
        return fault;
    }

    private static TimeSpan RetryDelay(int attempts, bool replicaPending)
    {
        var seconds = 2 << Math.Min(attempts, 7);
        return TimeSpan.FromSeconds(replicaPending ? Math.Min(seconds, MaxReplicaRetrySeconds) : seconds);
    }

    public ValueTask<CameraAgentSiloArchivePublication?> FindAsync(string groupId, string revisionId, CancellationToken cancellationToken) =>
        Volatile.Read(ref _index) is { } index ? index.FindAsync(groupId, revisionId, cancellationToken)
            : ValueTask.FromResult<CameraAgentSiloArchivePublication?>(null);

    [SuppressMessage("Reliability", "CA2000", Justification = "The response owns the verified scratch stream; failures dispose it in finally.")]
    [SuppressMessage("Maintainability", "CA1508", Justification = "The archive lease can be acquired before a read or scratch operation throws.")]
    public async ValueTask<CameraAgentSiloArchiveContent> ReadAsync(CameraAgentSiloArchiveRead request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var receipt = request.Receipt;
        if (receipt is null || !SiloHash.IsValid(receipt.ReceiptSha256) || !SiloText.IsToken(receipt.GroupId, 128) ||
            !SiloText.IsToken(receipt.RevisionId, 128) || !SiloText.IsToken(receipt.StoreId, 128) ||
            !SiloText.IsToken(receipt.Bucket, 63) || !SiloText.IsText(receipt.ReceiptVersionId, 1024) ||
            !SiloText.IsText(request.ArtifactId, 256) || !SiloText.IsText(request.ArtifactRevision, 256) ||
            receipt.PublicationGeneration < 1 || receipt.PublicationSequence < 1 || receipt.PublicationIndex < 0 ||
            receipt.ReceiptGeneration < 1 || receipt.ReceiptSequence < 1 ||
            new SiloJournalPosition(receipt.ReceiptGeneration, receipt.ReceiptSequence) <=
                new SiloJournalPosition(receipt.PublicationGeneration, receipt.PublicationSequence))
            return new("invalid-request");

        var settings = Settings;
        if (Interlocked.Increment(ref _downloadsInProgress) > RestoreReadLimit)
        {
            Interlocked.Decrement(ref _downloadsInProgress);
            return new("blocked");
        }
        FileStream? scratch = null;
        SiloArchiveReadPool.Lease? lease = null;
        // A failed profile check is already retryable. Invalidate only for faults after it succeeds.
        SiloArchiveStore? verifiedArchive = null;
        long scratchBytes = 0;
        var releaseSlot = true;
        try
        {
            if (!HasArchiveConfiguration(settings) && !settings.GetValue("ReplicationEnabled", false))
            {
                _archiveReads.Reset();
                return new("disabled");
            }
            var marker = SiloArchiveStore.ReadMarker(settings);
            if (receipt.StoreId != marker.StoreId || receipt.Bucket != marker.Bucket)
                return new("invalid-request");

            var maximumBytes = settings.GetValue("MaximumReadBytes", 512L * 1024 * 1024);
            if (maximumBytes is < 1 or > SiloS3ObjectStore.MaximumPutBytes)
                return new("failed");
            lease = _archiveReads.Rent(SiloArchiveStore.ReadConnection(settings, marker));
            var archive = lease.Store;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ReadLimit);
            await archive.VerifyReadProfileAsync(deadline.Token).ConfigureAwait(false);
            verifiedArchive = archive;
            var verification = new SiloArchiveVerification(archive, clock);
            var evidence = await verification.ReadReceiptAsync(
                new(new(receipt.ReceiptGeneration, receipt.ReceiptSequence), receipt.ReceiptSha256, receipt.ReceiptVersionId),
                new(receipt.GroupId, receipt.RevisionId, new(receipt.PublicationGeneration, receipt.PublicationSequence), receipt.PublicationIndex),
                verifyCopies: false, deadline.Token).ConfigureAwait(false);
            var selected = evidence.Copies.SingleOrDefault(copy => copy.Identity.Kind == SiloIdentityKind.Member &&
                copy.Identity.Id == request.ArtifactId && copy.Identity.Revision == request.ArtifactRevision);
            if (selected is null)
                return new(evidence.Unverified.GetValueOrDefault(new(SiloIdentityKind.Member, request.ArtifactId, request.ArtifactRevision), "missing"));

            var rawRoot = services.GetService<IOptions<CameraAgentHostOptions>>()?.Value.RawIngressRoot;
            var scratchRoot = settings["ReadScratchRoot"] ?? rawRoot;
            if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(scratchRoot) || !Path.IsPathFullyQualified(scratchRoot))
                return new("blocked");
            if (!TryReserveArchiveScratch(selected.Identity.Length, maximumBytes))
                return new("blocked");
            scratchBytes = selected.Identity.Length;
            var physical = PhysicalRoot.Open(scratchRoot);
            PhysicalRoot.Open(Path.GetPathRoot(physical.Path)!).Verify(physical.Path, "silo-archive-read-scratch");
            scratch = new FileStream(physical.Resolve($"hvo-archive-{Guid.NewGuid():N}.tmp"),
                new FileStreamOptions
                {
                    Access = FileAccess.ReadWrite,
                    Mode = FileMode.CreateNew,
                    Share = FileShare.Delete,
                    BufferSize = 1,
                    Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            File.Delete(scratch.Name);
            await verification.CopyAsync(selected, scratch, deadline.Token).ConfigureAwait(false);
            SiloArchiveScratchAdvice.PrepareForRead(scratch.SafeFileHandle);
            scratch.Position = 0;
            var result = new CameraAgentSiloArchiveContent("reachable", scratch, selected.Identity.Sha256)
            {
                VersionId = selected.Locator.VersionId
            };
            result.HoldDownloadSlot(() => ReleaseArchiveDownload(scratchBytes));
            releaseSlot = false;
            scratch = null;
            return result;
        }
        catch (SiloArchiveException exception)
        {
            if (exception.State is "blocked" or "failed" && exception.Reason != "archive-copy-policy-expired")
                verifiedArchive?.InvalidateReadProfile();
            cancellationToken.ThrowIfCancellationRequested();
            return new(exception.Reason == "archive-copy-policy-expired" ? "policy-expired" :
                exception.State == "pending" ? "missing" : exception.State);
        }
        catch (Exception exception) when (SiloS3ObjectStore.IsRequestFailure(exception) || exception is UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            verifiedArchive?.InvalidateReadProfile();
            return new("blocked");
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            if (lease is null)
                _archiveReads.Reset();
            else
                verifiedArchive?.InvalidateReadProfile();
            return new("failed");
        }
        finally
        {
            try
            {
                if (scratch is not null) await scratch.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    lease?.Dispose();
                }
                finally
                {
                    if (releaseSlot) ReleaseArchiveDownload(scratchBytes);
                }
            }
        }
    }

    private bool TryReserveArchiveScratch(long bytes, long limit)
    {
        while (true)
        {
            var reserved = Interlocked.Read(ref _archiveScratchBytes);
            if (bytes > limit - reserved)
                return false;
            if (Interlocked.CompareExchange(ref _archiveScratchBytes, reserved + bytes, reserved) == reserved)
                return true;
        }
    }

    private void ReleaseArchiveDownload(long scratchBytes)
    {
        Interlocked.Add(ref _archiveScratchBytes, -scratchBytes);
        Interlocked.Decrement(ref _downloadsInProgress);
    }

    [LoggerMessage(7395, LogLevel.Information, "CameraAgent Silo archive {State} ({Reason})")]
    private static partial void ReportState(ILogger logger, string state, string? reason);

    [LoggerMessage(7394, LogLevel.Debug, "CameraAgent Silo archive gauges could not be refreshed")]
    private static partial void ReportArchiveGaugeReadUnavailable(ILogger logger);
}
