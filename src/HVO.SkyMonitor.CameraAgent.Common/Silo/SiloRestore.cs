using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed class SiloRestore(SiloCatalogIndex index, SiloStoreSet stores, SiloRestoreCache cache,
    IObservingDayCalendarProvider calendar, Func<bool> ready, Func<SiloExactLocator?> fenced) : ICameraAgentSiloRestore, IDisposable
{
    private const string ReadyToTransfer = "transfer-ready";
    private const string RetrievalRequired = "retrieval-required";
    private const string IntegrityFailed = "integrity-failed";
    private const string AvailabilityChanged = "availability-changed";
    private const int MaximumPageSize = 128;
    private readonly SemaphoreSlim _planning = new(1, 1);
    private int _disposed;

    private sealed record Candidate(SiloExactLocator Locator, ISiloObjectStore Store, string Source)
    {
        public CameraAgentSiloRestoreVersion Version => new(Locator.StoreId, Locator.Bucket, Locator.Key, Locator.VersionId,
            SiloJson.EnumName(Store.Descriptor.StoreClass), Source);
    }

    private sealed record Transfer(CameraAgentSiloRestoreObject Preview, IReadOnlyList<Candidate> Candidates);
    private sealed record VersionObservation(long? Length, bool Unavailable = false, bool Expired = false);

    private sealed class PageObservations
    {
        private readonly Dictionary<SiloExactLocator, VersionObservation> _versions = new();
        private readonly Dictionary<(string Store, string Bucket), int> _faults = new();

        public async ValueTask<VersionObservation> ReadAsync(ISiloVersionMetadata metadata,
            SiloExactLocator locator, CancellationToken cancellationToken)
        {
            if (_versions.TryGetValue(locator, out var existing)) return existing;
            var binding = (locator.StoreId, locator.Bucket);
            var faults = _faults.GetValueOrDefault(binding);
            // Several independent failures suffice to report this route unavailable for the rest of the page.
            if (faults >= 3) return new(null, Unavailable: true);
            var observed = await ReadMetadataAsync(metadata, locator, cancellationToken).ConfigureAwait(false);
            if (observed.Unavailable) _faults[binding] = faults + 1;
            _versions.Add(locator, observed);
            return observed;
        }
    }

    public async ValueTask<CameraAgentSiloRestorePlan> PlanAsync(CameraAgentSiloRestoreRequest request, CancellationToken cancellationToken) =>
        (await PrepareAsync(request, cancellationToken).ConfigureAwait(false)).Plan;

    public ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch,
        CancellationToken cancellationToken) => ExecuteCoreAsync(batch, null, cancellationToken);

    public ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch,
        Func<CameraAgentSiloRestoreProgress, ValueTask> reportProgress, CancellationToken cancellationToken) =>
        ExecuteCoreAsync(batch, reportProgress, cancellationToken);

    private async ValueTask<CameraAgentSiloRestoreResult> ExecuteCoreAsync(CameraAgentSiloRestoreBatch batch,
        Func<CameraAgentSiloRestoreProgress, ValueTask>? reportProgress, CancellationToken cancellationToken)
    {
        var outcome = "failed";
        try
        {
            var result = await ExecuteBatchAsync(batch, reportProgress, cancellationToken).ConfigureAwait(false);
            outcome = result.State;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            SiloOperationsTelemetry.RecordRestore(outcome);
        }
    }

    private async ValueTask<CameraAgentSiloRestoreResult> ExecuteBatchAsync(CameraAgentSiloRestoreBatch batch,
        Func<CameraAgentSiloRestoreProgress, ValueTask>? reportProgress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Request?.Cursor is null || !SiloHash.IsValid(batch.SelectionSha256) || !SiloHash.IsValid(batch.AvailabilitySha256))
            throw new ArgumentException("A restore batch needs the cursor and digests from its preview.", nameof(batch));
        var (plan, transfers) = await PrepareAsync(batch.Request, cancellationToken).ConfigureAwait(false);
        if (plan.SelectionSha256 != batch.SelectionSha256)
            return new("selection-changed", plan.SelectionState, true, null, plan.Objects);
        var changed = plan.AvailabilitySha256 != batch.AvailabilitySha256;
        if (plan.SelectionState == "closure-limit")
            return new("incomplete", plan.SelectionState, changed, null, plan.Objects);
        var outcomes = new List<CameraAgentSiloRestoreObject>(transfers.Count);
        long verifiedBytes = 0;
        foreach (var transfer in transfers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = transfer.Preview;
            if (transfer.Candidates.Count > 0)
            {
                var (result, version) = await FetchAsync(output.Inputs, output.Bytes!.Value,
                    transfer.Candidates, cancellationToken).ConfigureAwait(false);
                using var cached = result.Content;
                changed |= result.State != SiloDisposition.Verified || version != output.Version;
                output = output with { State = result.State, Version = version, Reused = result.Reused };
                if (output.State == SiloDisposition.Verified) verifiedBytes += output.Bytes.GetValueOrDefault();
            }
            outcomes.Add(output);
            if (reportProgress is not null)
                await reportProgress(new(outcomes.Count, transfers.Count, verifiedBytes)).ConfigureAwait(false);
        }

        // The catalog can change after an early transfer released its lease. Recheck every required binding before
        // advancing the checkpoint. A partly available page can be retried without repeating verified transfers.
        for (var i = 0; i < outcomes.Count; i++)
        {
            var output = outcomes[i];
            if (output.State != SiloDisposition.Verified || output.Version is not { } version ||
                !output.Inputs.Any(static input => input.Required)) continue;
            var locator = new SiloExactLocator(version.StoreId, version.Bucket, version.Key, version.VersionId);
            if (!await RemainsEligibleAsync(output.Inputs, locator, cancellationToken).ConfigureAwait(false))
            {
                changed = true;
                outcomes[i] = output with { State = AvailabilityChanged };
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var complete = plan.SelectionState == SiloDisposition.Available &&
            outcomes.All(static output => output.State == SiloDisposition.Verified || !output.Inputs.Any(static input => input.Required));
        return new(complete ? "complete" : "incomplete", plan.SelectionState, changed, complete ? plan.Next : null, outcomes);
    }

    public ValueTask<CameraAgentSiloRestoreContent> OpenAsync(CameraAgentSiloRestoreFile file, CancellationToken cancellationToken) =>
        OpenAsync(file, archiveOnly: false, cancellationToken);

    internal async ValueTask<CameraAgentSiloRestoreContent> OpenAsync(CameraAgentSiloRestoreFile file, bool archiveOnly,
        CancellationToken cancellationToken)
    {
        RequireReady();
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Input);
        var input = file.Input;
        if (input.Kind is not ("member" or "manifest") || input.Id is not { Length: > 0 and <= 256 } ||
            input.Revision is not { Length: > 0 and <= 256 } || !SiloHash.IsValid(input.Sha256) || file.Bytes < 0)
            throw new ArgumentException("An exact Silo identity, digest and size are required.", nameof(file));

        var role = await index.ReadRoleAsync(RoleKey(input), cancellationToken).ConfigureAwait(false);
        if (role?.Journaled is SiloDisposition.PolicyExpired or SiloDisposition.Conflict)
            return new(role.Journaled);
        if (role is null || input.Kind == "member" &&
            !await index.HasVisibleMemberAsync(input.Id, input.Revision, cancellationToken).ConfigureAwait(false))
        {
            var authority = await index.ReadAuthorityAsync(cancellationToken).ConfigureAwait(false);
            return new(authority.UnknownInterval ? SiloDisposition.Unverified : SiloDisposition.Missing);
        }
        if (input.Kind == "manifest" &&
            (await index.ReadPublicationAsync(input.Id, input.Revision, cancellationToken).ConfigureAwait(false))?.State != "visible")
            return new(SiloDisposition.Unverified);
        if (role.Sha256 != input.Sha256 || role.Length != file.Bytes)
            return new(SiloDisposition.Conflict);
        var transfer = await PreviewAsync(new(input, role, null), null, fenced(), cancellationToken, archiveOnly).ConfigureAwait(false);
        if (transfer.Candidates.Count == 0) return new(transfer.Preview.State);
        var (result, _) = await FetchAsync([input], file.Bytes, transfer.Candidates, cancellationToken).ConfigureAwait(false);
        return new(result.State, result.Content);
    }

    private async ValueTask<(CameraAgentSiloRestorePlan Plan, List<Transfer> Transfers)> PrepareAsync(
        CameraAgentSiloRestoreRequest request, CancellationToken cancellationToken)
    {
        RequireReady();
        var cursor = Resolve(request);
        await _planning.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var selection = await index.ReadRestoreSelectionAsync(request, cursor, cancellationToken).ConfigureAwait(false);
            var previews = new List<Transfer>(selection.Inputs.Count);
            var observations = new PageObservations();
            var blocked = fenced();
            foreach (var input in selection.Inputs)
            {
                var preview = await PreviewAsync(input, observations, blocked, cancellationToken).ConfigureAwait(false);
                if (selection.Unknown && preview.Preview.State == SiloDisposition.Missing)
                    preview = preview with { Preview = preview.Preview with { State = SiloDisposition.Unverified } };
                previews.Add(preview);
            }

            var transfers = Deduplicate(previews);
            var objects = transfers.Select(static transfer => transfer.Preview).ToArray();
            var selectionSha = SiloHash.Sha256(SiloJson.Serialize(new
            {
                selection.Page,
                Publications = selection.Publications.Select(static p => new { p.GroupId, p.RevisionId, p.Kind }),
                Inputs = selection.Inputs.Select(static item => new { item.Input.Kind, item.Input.Id, item.Input.Revision, item.Input.Sha256, item.Input.Required })
            }));
            var availabilitySha = SiloHash.Sha256(SiloJson.Serialize(new { selection.State, Objects = objects }));
            var bytes = objects.Where(static item => item.State == ReadyToTransfer).Sum(static item => item.Bytes ?? 0);
            return (new(selection.Page, selection.Next, selection.Publications, objects, bytes, selection.State, selectionSha, availabilitySha), transfers);
        }
        finally
        {
            _planning.Release();
        }
    }

    private static List<Transfer> Deduplicate(List<Transfer> previews)
    {
        var groups = new Dictionary<(string Store, string Bucket, string Key, string Version, long? Bytes, string Sha256, string State), int>();
        var result = new List<Transfer>();
        foreach (var transfer in previews)
        {
            var preview = transfer.Preview;
            if (preview.Version is not { } version)
            {
                result.Add(transfer);
                continue;
            }
            var key = (version.StoreId, version.Bucket, version.Key, version.VersionId, preview.Bytes, preview.Inputs[0].Sha256, preview.State);
            if (groups.TryGetValue(key, out var offset))
            {
                var existing = result[offset];
                var candidates = transfer.Candidates.Select(static item => item.Locator).ToHashSet();
                result[offset] = new(existing.Preview with { Inputs = [.. existing.Preview.Inputs, .. preview.Inputs] },
                    existing.Candidates.Where(candidate => candidates.Contains(candidate.Locator)).ToArray());
            }
            else
            {
                groups.Add(key, result.Count);
                result.Add(transfer);
            }
        }
        return result;
    }

    private async ValueTask<Transfer> PreviewAsync(SiloRestoreInput item,
        PageObservations? observations, SiloExactLocator? blocked, CancellationToken cancellationToken, bool archiveOnly = false)
    {
        var role = item.Role;
        if (item.Refusal is { } refused) return new(new([item.Input], role?.Length, refused, null), []);
        if (role is null) return new(new([item.Input], null, SiloDisposition.Missing, null), []);
        if (role.Journaled is SiloDisposition.PolicyExpired or SiloDisposition.Conflict)
            return new(new([item.Input], role.Length, role.Journaled, null), []);

        var candidates = new List<Candidate>();
        CameraAgentSiloRestoreVersion? delayed = null;
        CameraAgentSiloRestoreVersion? expired = null;
        CameraAgentSiloRestoreVersion? expected = null;
        var unavailable = false;
        var damaged = false;
        var physicallyAbsent = false;
        var local = stores.Local.Descriptor;
        bool IsLocal(SiloLocatorStatus copy) => copy.Locator.StoreId == local.StoreId && copy.Locator.Bucket == local.Bucket;
        var copies = archiveOnly ? role.Locators.Where(copy => !IsLocal(copy)).ToArray() : role.Locators;
        foreach (var copy in copies.OrderBy(copy => IsLocal(copy) ? 0 : 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!copy.Eligible || copy.CopyState != "active") continue;
            var locator = copy.Locator;
            var configured = stores.TryResolve(locator.StoreId, locator.Bucket, out var store);
            expected ??= new(locator.StoreId, locator.Bucket, locator.Key, locator.VersionId,
                configured ? SiloJson.EnumName(store.Descriptor.StoreClass) : "archive", copy.Source);
            if (copy.Retrieval == "restore-required" || configured && store.Descriptor.Retrieval == SiloRetrieval.RestoreRequired)
            {
                delayed ??= new(locator.StoreId, locator.Bucket, locator.Key, locator.VersionId,
                    configured ? SiloJson.EnumName(store.Descriptor.StoreClass) : "cold", copy.Source);
                continue;
            }
            if (!configured || locator == blocked)
            {
                unavailable = true;
                continue;
            }

            var candidate = new Candidate(locator, store, copy.Source);
            // A healthy local version suffices for the preview. The committed fallback is checked only if needed,
            // so an unavailable archive cannot stall a local bulk plan.
            if (observations is not null && candidates.Count == 0 && store is ISiloVersionMetadata metadata)
            {
                var observation = await observations.ReadAsync(metadata, locator, cancellationToken).ConfigureAwait(false);
                unavailable |= observation.Unavailable;
                damaged |= observation.Length is { } length && length != role.Length;
                if (observation.Expired) expired ??= candidate.Version;
                else physicallyAbsent |= observation.Length is null && !observation.Unavailable;
                if (observation.Length != role.Length) continue;
            }
            candidates.Add(candidate);
        }

        var state = candidates.Count > 0 ? ReadyToTransfer : unavailable ? SiloDisposition.TemporarilyUnavailable :
            delayed is not null ? RetrievalRequired : damaged ? IntegrityFailed :
            expired is not null && !physicallyAbsent ? SiloDisposition.PolicyExpired : role.Disposition is SiloDisposition.Available
                ? SiloDisposition.Missing : role.Disposition;
        if (candidates.Count == 0 && !unavailable && delayed is null && !damaged &&
            (physicallyAbsent || expired is null && (archiveOnly || copies.Count > 0) &&
             copies.All(static copy => copy.CopyState is "missing" or "evicted")))
            state = SiloDisposition.Missing;
        return new(new([item.Input], role.Length, state, candidates.FirstOrDefault()?.Version ?? delayed ?? expired ?? expected), candidates);
    }

    [SuppressMessage("Performance", "CA1859", Justification = "PageObservations also uses this method for local Silo and fixture stores.")]
    private static async ValueTask<VersionObservation> ReadMetadataAsync(ISiloVersionMetadata metadata,
        SiloExactLocator locator, CancellationToken cancellationToken)
    {
        try
        {
            if (metadata is SiloArchiveCatalogReader archive && await archive.WasExpiredAsync(locator, cancellationToken).ConfigureAwait(false))
                return new(null, Expired: true);
            return new(await metadata.ReadVersionLengthAsync(locator.Key, locator.VersionId, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is SiloStoreUnavailableException or SiloArchiveException)
        {
            return new(null, Unavailable: true);
        }
    }

    private async ValueTask<(SiloCachedObject Object, CameraAgentSiloRestoreVersion? Version)> FetchAsync(
        IReadOnlyList<CameraAgentSiloRestoreInput> inputs, long length, IReadOnlyList<Candidate> candidates, CancellationToken cancellationToken)
    {
        var failure = SiloDisposition.Missing;
        foreach (var candidate in candidates)
        {
            if (candidate.Store is SiloArchiveCatalogReader archive)
            {
                var current = await ReadMetadataAsync(archive, candidate.Locator, cancellationToken).ConfigureAwait(false);
                if (current.Expired || current.Unavailable || current.Length != length)
                {
                    failure = PreferFailure(failure, current.Expired ? SiloDisposition.PolicyExpired : current.Unavailable
                        ? SiloDisposition.TemporarilyUnavailable : current.Length is null ? SiloDisposition.Missing : IntegrityFailed);
                    continue;
                }
            }
            var fetched = await cache.FetchAsync(candidate.Store, candidate.Locator, length, inputs[0].Sha256,
                token => RemainsEligibleAsync(inputs, candidate.Locator, token), cancellationToken).ConfigureAwait(false);
            if (fetched.State == SiloDisposition.Verified)
                return (fetched, candidate.Version);
            if (fetched.State is "space-unavailable" or "cache-limit" or "cache-unavailable")
                return (fetched, null);
            failure = PreferFailure(failure, fetched.State);
        }
        return (new(failure), null);
    }

    private static string PreferFailure(string current, string observed) =>
        FailurePriority(observed) > FailurePriority(current) ? observed : current;

    private static int FailurePriority(string state) => state switch
    {
        SiloDisposition.TemporarilyUnavailable => 4,
        IntegrityFailed or AvailabilityChanged => 3,
        SiloDisposition.PolicyExpired => 2,
        SiloDisposition.Missing => 0,
        _ => 1
    };

    private async ValueTask<bool> RemainsEligibleAsync(IReadOnlyList<CameraAgentSiloRestoreInput> inputs,
        SiloExactLocator locator, CancellationToken cancellationToken)
    {
        foreach (var input in inputs)
        {
            var role = await index.ReadRoleAsync(RoleKey(input), cancellationToken).ConfigureAwait(false);
            if (role is null || role.Sha256 != input.Sha256 || role.Journaled is SiloDisposition.PolicyExpired or SiloDisposition.Conflict ||
                !role.Locators.Any(copy => copy.Eligible && copy.CopyState == "active" && copy.Locator == locator))
                return false;
            if (input.Kind == "manifest" && (await index.ReadPublicationAsync(input.Id, input.Revision, cancellationToken)
                    .ConfigureAwait(false))?.State != "visible")
                return false;
        }
        if (locator == fenced()) return false;
        if (!stores.TryResolve(locator.StoreId, locator.Bucket, out var store)) return false;
        if (store is not SiloArchiveCatalogReader archive) return true;
        try
        {
            return !await archive.WasExpiredAsync(locator, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SiloStoreUnavailableException or SiloArchiveException)
        {
            return false;
        }
    }

    private void RequireReady()
    {
        if (!ready()) throw new SiloStoreUnavailableException(index.Binding.StoreId, "read restore catalog", writeMayHaveLanded: false);
    }

    private CameraAgentSiloRestoreCursor Resolve(CameraAgentSiloRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Selection);
        var selection = request.Selection;
        ArgumentOutOfRangeException.ThrowIfLessThan(request.PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.PageSize, MaximumPageSize);
        var sources = (selection.CaptureId.HasValue ? 1 : 0) + (selection.ArtifactId.HasValue ? 1 : 0) +
            (selection.BaseId is not null ? 1 : 0) + (selection.ObservingDate.HasValue ? 1 : 0) +
            (selection.FromUtc.HasValue || selection.ToUtc.HasValue ? 1 : 0);
        if (sources != 1 || selection.CaptureId == Guid.Empty || selection.ArtifactId == Guid.Empty ||
            !Enum.IsDefined(selection.Purpose) || selection.Roles is { Count: > 32 } ||
            selection.Roles?.Any(static role => role is not { Length: > 0 and <= 128 }) == true ||
            selection.BaseId is { Length: < 1 or > 128 } || selection.RevisionId is { Length: < 1 or > 256 } ||
            (selection.BaseId is not null && selection.RevisionId is not { Length: > 0 and <= 128 }) ||
            (selection.RevisionId is not null && selection.BaseId is null && selection.ArtifactId is null))
            throw new ArgumentException("Specify one capture, artifact, exact view revision, UTC interval or observing day.", nameof(request));

        var digest = SiloHash.Sha256(SiloJson.Serialize(selection));
        var range = selection.FromUtc.HasValue || selection.ToUtc.HasValue || selection.ObservingDate.HasValue;
        var from = selection.FromUtc;
        var to = selection.ToUtc;
        var cursor = request.Cursor;
        if (cursor is not null)
        {
            if (cursor.BindingId != index.Binding.BindingId || cursor.Selection != digest ||
                cursor.Generation < 0 || cursor.Sequence < 0 || (cursor.Generation == 0) != (cursor.Sequence == 0) ||
                cursor.AfterTicks is < 0 or > 3155378975999999999L ||
                cursor.AfterGroup is not { Length: <= 128 } || cursor.AfterRevision is not { Length: <= 128 } ||
                (cursor.AfterGroup.Length == 0) != (cursor.AfterRevision.Length == 0) ||
                (selection.ObservingDate is null && (cursor.FromUtc != from || cursor.ToUtc != to)))
                throw new ArgumentException("The page cursor belongs to a different restore selection or instance.", nameof(request));
            (from, to) = (cursor.FromUtc, cursor.ToUtc);
        }
        else if (selection.ObservingDate is { } date)
        {
            var day = calendar.Current.Resolve(date);
            (from, to) = (day.StartUtc, day.EndUtc);
        }

        if (range && (from is null || to is null || from.Value.Offset != TimeSpan.Zero || to.Value.Offset != TimeSpan.Zero ||
            from >= to || to - from > TimeSpan.FromDays(7)))
            throw new ArgumentException("A restore interval must be increasing, UTC, and at most seven days.", nameof(request));

        return cursor ?? new(index.Binding.BindingId, digest, 0, 0, 0, string.Empty, string.Empty, from, to);
    }

    private static SiloRoleKey RoleKey(CameraAgentSiloRestoreInput input) => new(SiloCatalogIndex.ParseKind(input.Kind), input.Id, input.Revision);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _planning.Dispose();
    }
}
