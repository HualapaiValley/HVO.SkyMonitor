using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>Independent single-flight refresh task for the CameraAgent automation runner and on-demand callers.</summary>
public sealed class SmallBodyRefreshService : IDisposable
{
    public const string DefinitionId = "small-body-ephemeris-refresh";
    public const string TaskKind = "SmallBodyEphemerisRefresh";
    public const string TaskTarget = "jpl-ssd:watchlist";

    public const string MeterName = "HVO.SkyMonitor.CameraAgent.SmallBodies";

    internal const int MaximumPrecisionWaitSeconds = 120;
    private static readonly TimeSpan MaximumPrecisionWait = TimeSpan.FromSeconds(MaximumPrecisionWaitSeconds);
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _attempts;
    private readonly Histogram<double> _duration;

    private readonly SmallBodySnapshotStore _store;
    private readonly SmallBodyRefreshJournal _journal;
    private readonly ISmallBodyAcquisitionClient _client;
    private readonly IDeploymentLocationStore _locations;
    private readonly SmallBodyOptions _settings;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _singleFlight = new(1, 1);
    private SmallBodyRefreshState _state = new();

    internal SmallBodyRefreshService(SmallBodySnapshotStore store, SmallBodyRefreshJournal journal,
        ISmallBodyAcquisitionClient client, IDeploymentLocationStore locations, IOptions<SmallBodyOptions> options, TimeProvider clock)
    {
        _store = store;
        _journal = journal;
        _client = client;
        _locations = locations;
        _settings = options.Value;
        _clock = clock;
        _attempts = _meter.CreateCounter<long>("hvo.small_bodies.refresh.attempts");
        _duration = _meter.CreateHistogram<double>("hvo.small_bodies.refresh.duration", "s");
    }

    internal IReadOnlyList<SmallBodyWatchTarget> CurrentWatchlist => EffectiveWatchlist(Volatile.Read(ref _state));

    private IReadOnlyList<SmallBodyWatchTarget> EffectiveWatchlist(SmallBodyRefreshState state) =>
        state.WatchlistOverride is { } saved ? saved : _settings.Watchlist;

    public SmallBodyWatchlist GetWatchlist() => DescribeWatchlist([.. CurrentWatchlist]);

    private static SmallBodyWatchlist DescribeWatchlist(ImmutableArray<SmallBodyWatchTarget> targets) =>
        new(CaptureContractJson.ComputeCanonicalJsonSha256(targets), targets);

    internal async ValueTask<SmallBodyCommandResult> ReplaceWatchlistAsync(string expectedRevision,
        ImmutableArray<SmallBodyWatchTarget> targets, CancellationToken cancellationToken)
    {
        if (!_settings.Enabled)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.disabled");
        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new(SmallBodyCommandDisposition.Conflict, "small-body.busy");

        try
        {
            var current = _journal.Read();
            var watchlist = DescribeWatchlist([.. EffectiveWatchlist(current)]);
            var replacement = DescribeWatchlist(targets);
            if (current.WatchlistOverride.HasValue && replacement.RevisionSha256 == watchlist.RevisionSha256)
                return new(SmallBodyCommandDisposition.Applied, "small-body.watchlist-current", Watchlist: watchlist);
            if (expectedRevision != watchlist.RevisionSha256)
                return new(SmallBodyCommandDisposition.Conflict, "small-body.watchlist-changed");

            var next = current with { WatchlistOverride = targets };
            _journal.Save(next);
            Volatile.Write(ref _state, next);
            return new(SmallBodyCommandDisposition.Applied, "small-body.watchlist-saved", Watchlist: replacement);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(SmallBodyCommandDisposition.Unavailable, "small-body.storage-unavailable");
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    public ValueTask<SmallBodyRefreshOutcome> RefreshAsync(CancellationToken cancellationToken) =>
        RunAsync(scheduled: false, _settings.RefreshInterval, null, null, cancellationToken);

    internal ValueTask<SmallBodyRefreshOutcome> ExecuteOccurrenceAsync(LocalAutomationOccurrence occurrence,
        CancellationToken cancellationToken) =>
        // The durable occurrence is already spaced by its definition. Only provider admission and backoff
        // are based on the actual attempt time, so a late start does not silently reset a multi-day cadence.
        RunAsync(!LocalAutomationRunKeys.IsRunNow(occurrence.RunKey), SmallBodyOptions.ProviderFloor,
            occurrence.RunKey, occurrence.RevisionSha256, cancellationToken);

    public ValueTask<SmallBodyRefreshOutcome> ExecuteScheduledAsync(string runKey, string revisionHash, CancellationToken cancellationToken)
    {
        if (!_settings.Enabled || CurrentWatchlist.Count == 0)
            return ValueTask.FromResult(SmallBodyRefreshOutcome.Disabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(runKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(revisionHash);
        if (runKey.Length > 128 || !SmallBodySnapshotStore.IsHash(revisionHash))
            throw new ArgumentException("Invalid small-body automation identity.");
        return RunAsync(scheduled: true, _settings.RefreshInterval, runKey, revisionHash, cancellationToken);
    }

    internal async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (!_settings.Enabled)
            return;

        await _singleFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var state = _journal.Read();
            if (state.InProgress && state.PendingManifestSha256 is { } pending)
            {
                var active = (await _store.ReadCurrentAsync(cancellationToken).ConfigureAwait(false)).Snapshot;
                if (active?.Manifest.ManifestSha256 == pending)
                {
                    state = state with { InProgress = false, PendingManifestSha256 = null, Outcome = SmallBodyRefreshOutcome.Activated };
                    _journal.Save(state);
                }
            }
            Volatile.Write(ref _state, state);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            Volatile.Write(ref _state, new SmallBodyRefreshState { Outcome = SmallBodyRefreshOutcome.StorageUnavailable });
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    public async ValueTask<SmallBodyRefreshStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var read = await _store.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        var current = read.Snapshot;
        var state = Volatile.Read(ref _state);
        var watchlist = EffectiveWatchlist(state);
        var binding = SmallBodyOptions.Bind(_locations.Active);
        var now = _clock.GetUtcNow();
        var reason = !_settings.Enabled ? SmallBodyRefreshOutcome.Disabled :
            state.Outcome == SmallBodyRefreshOutcome.StorageUnavailable ||
                read.Reason is SmallBodySnapshotUnavailableReason.StorageUnavailable or SmallBodySnapshotUnavailableReason.IntegrityFailure
                ? SmallBodyRefreshOutcome.StorageUnavailable :
            watchlist.Count == 0 || binding is null ? SmallBodyRefreshOutcome.Unconfigured :
            state.InProgress && _singleFlight.CurrentCount != 0 && state.Halt is null ? SmallBodyRefreshOutcome.Interrupted :
            !_settings.NetworkEnabled ? SmallBodyRefreshOutcome.Offline :
            state.Halt is not null ? SmallBodyRefreshOutcome.Halted :
            state.InProgress ? SmallBodyRefreshOutcome.Busy :
            state.Outcome == SmallBodyRefreshOutcome.Unconfigured ? SmallBodyRefreshOutcome.Ready : state.Outcome;
        var summaries = watchlist.Select(target =>
        {
            var series = current?.Payload.Series.FirstOrDefault(series => series.Identity.SpkId == target.SpkId);
            return new SmallBodyObjectSummary(target.SpkId, series?.Identity.FullName, series?.Solution.OrbitId, series?.SeriesRetrievedUtc,
                series?.CarriedForward ?? false, series?.ValidUntilUtc,
                series is null ? null : now - series.SeriesRetrievedUtc > _settings.MaximumFreshAge ||
                    now < series.ValidFromUtc || now > series.ValidUntilUtc ||
                    now < series.Solution.NotValidBeforeUtc || now > series.Solution.NotValidAfterUtc
                    ? SmallBodyFreshness.Stale : SmallBodyFreshness.Fresh,
                state.Failures.FirstOrDefault(failure => failure.SpkId == target.SpkId)?.ReasonCode);
        }).ToImmutableArray();
        return new(_settings.Enabled, _settings.NetworkEnabled, watchlist.Count, current?.Manifest.ManifestSha256,
            current?.Manifest.NormalizedPayloadSha256, current is not null && current.Manifest.ObserverBinding == binding,
            state.LastAttemptUtc, state.LastRetrievalSuccessUtc, _store.LastActivationUtc,
            state.GetNextDueUtc(_settings.RefreshInterval), state.NextPermittedUtc,
            new(DefinitionId, TaskKind, TaskTarget, state.RevisionHash, state.LastRunKey), state.Halt, state.Quarantine,
            summaries, reason.ToString(), state.Halt is null ? null : "Resume after verifying the provider and observing the next permitted attempt.")
        {
            SnapshotUnavailableReason = read.Reason,
            ActiveSnapshot = current is null ? null : new(current.Manifest.AttributionText, current.Manifest.TermsReference,
                current.Manifest.RetrievedUtc, current.Manifest.OverallValidFromUtc, current.Manifest.OverallValidUntilUtc,
                current.Manifest.HorizonsApiVersion, current.Manifest.SbdbApiVersion, current.Manifest.LookupApiVersion,
                current.Manifest.ParserVersion, current.Manifest.NormalizerVersion)
        };
    }

    public async ValueTask<bool> ResumeAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _state).Halt is { } halt &&
        (await ResumeAsync(halt.SinceUtc, cancellationToken).ConfigureAwait(false)).Disposition == SmallBodyCommandDisposition.Applied;

    internal async ValueTask<SmallBodyCommandResult> ResumeAsync(DateTimeOffset expectedHaltSinceUtc, CancellationToken cancellationToken)
    {
        if (!_settings.Enabled || !_settings.NetworkEnabled)
            return new(SmallBodyCommandDisposition.Conflict, "small-body.offline");
        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new(SmallBodyCommandDisposition.Conflict, "small-body.busy");

        try
        {
            if (_journal.Resume(expectedHaltSinceUtc) is not { } state)
                return new(SmallBodyCommandDisposition.Conflict, "small-body.halt-changed");
            Volatile.Write(ref _state, state);
            return new(SmallBodyCommandDisposition.Applied, "small-body.resumed", state.NextPermittedUtc);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(SmallBodyCommandDisposition.Unavailable, "small-body.storage-unavailable");
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    private async ValueTask<SmallBodyRefreshOutcome> RunAsync(bool scheduled, TimeSpan interval, string? runKey, string? revisionHash,
        CancellationToken cancellationToken)
    {
        if (!_settings.Enabled || CurrentWatchlist.Count == 0)
            return SmallBodyRefreshOutcome.Disabled;
        if (!_settings.NetworkEnabled)
            return SmallBodyRefreshOutcome.Offline;
        var observer = SmallBodyOptions.Bind(_locations.Active);
        if (observer is null)
            return SmallBodyRefreshOutcome.Unconfigured;
        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return SmallBodyRefreshOutcome.Busy;

        var timestamp = _clock.GetTimestamp();
        var attemptStarted = false;
        try
        {
            if (CurrentWatchlist.Count == 0)
                return SmallBodyRefreshOutcome.Disabled;
            await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            var (state, skipped) = Begin(now);
            if (scheduled && skipped == SmallBodyRefreshOutcome.NotDue &&
                state.GetNextDueUtc(interval) is { } due)
            {
                // Recheck durable admission after a short scheduler jitter without shortening the provider floor.
                var shortfall = due - _clock.GetUtcNow();
                if (shortfall <= MaximumPrecisionWait)
                {
                    if (shortfall > TimeSpan.Zero)
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(shortfall.TotalMilliseconds)), _clock, cancellationToken)
                            .ConfigureAwait(false);
                    now = _clock.GetUtcNow();
                    (state, skipped) = Begin(now);
                }
            }
            Volatile.Write(ref _state, state);
            if (skipped is { } outcome)
                return outcome;

            attemptStarted = true;
            var result = await AcquireAsync(observer, now, state, cancellationToken).ConfigureAwait(false);
            _attempts.Add(1, new KeyValuePair<string, object?>("outcome", result.ToString()));
            return result;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            var state = Volatile.Read(ref _state);
            if (attemptStarted && !state.InProgress && state.Outcome == SmallBodyRefreshOutcome.Activated)
                return state.Outcome;

            Volatile.Write(ref _state, state with { Outcome = SmallBodyRefreshOutcome.StorageUnavailable, InProgress = false });
            _attempts.Add(1, new KeyValuePair<string, object?>("outcome", nameof(SmallBodyRefreshOutcome.StorageUnavailable)));
            return SmallBodyRefreshOutcome.StorageUnavailable;
        }
        finally
        {
            _duration.Record(_clock.GetElapsedTime(timestamp).TotalSeconds);
            _singleFlight.Release();
        }

        (SmallBodyRefreshState State, SmallBodyRefreshOutcome? Skipped) Begin(DateTimeOffset utc) =>
            _journal.Begin(utc, interval, SmallBodyOptions.AddDelay(utc, _settings.FailureBackoff),
                scheduled, runKey, revisionHash);
    }

    private async ValueTask<SmallBodyRefreshOutcome> AcquireAsync(SmallBodyObserverBinding observer, DateTimeOffset started,
        SmallBodyRefreshState state, CancellationToken cancellationToken)
    {
        var prior = (await _store.ReadCurrentAsync(cancellationToken).ConfigureAwait(false)).Snapshot;
        var sameSite = prior?.Manifest.ObserverBinding == observer;
        var series = ImmutableArray.CreateBuilder<SmallBodyEphemerisSeries>();
        var failures = ImmutableArray.CreateBuilder<SmallBodyRefreshFailure>();
        var sources = ImmutableArray.CreateBuilder<SmallBodyRawSource>();
        var attempt = Guid.NewGuid().ToString("N");
        _journal.PruneRaw(_store.RetainedHashes);
        var refreshed = 0;
        var providerBackoff = false;
        var watchlist = EffectiveWatchlist(state);

        foreach (var target in watchlist)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = state.Halt is null && !providerBackoff
                ? await _client.AcquireAsync(target, observer, started, cancellationToken).ConfigureAwait(false)
                : new SmallBodyAcquisitionResult(null, [], SmallBodyAcquisitionFailure.HttpFailure);

            if (result.Series is { } fresh)
            {
                series.Add(fresh);
                _journal.StageRaw(attempt, result.Sources);
                sources.AddRange(result.Sources.Select(static source => source.Descriptor));
                state = state with
                {
                    LastRetrievalSuccessUtc = _clock.GetUtcNow(),
                    ConsecutiveRateLimits = 0,
                    ConsecutiveFormatFailures = 0
                };
                refreshed++;
                continue;
            }

            var carried = sameSite ? prior!.Payload.Series.FirstOrDefault(record => record.Identity.SpkId == target.SpkId) : null;
            var failure = result.Failure ?? SmallBodyAcquisitionFailure.MalformedResponse;
            if (carried is not null)
                series.Add(carried with { CarriedForward = true, OriginManifestSha256 = carried.OriginManifestSha256 ?? prior!.Manifest.ManifestSha256 });
            failures.Add(new(target.SpkId, state.Halt is null ? failure.ToString() : nameof(SmallBodyRefreshOutcome.Halted), carried is not null));
            if (state.Halt is null && !providerBackoff)
            {
                state = RecordFailure(state, result, failure, out var quarantined);
                providerBackoff = result.HttpStatus == 429 || result.RetryAfterUtc > _clock.GetUtcNow();
                state = state with { Failures = failures.ToImmutable() };
                _journal.Save(state, quarantined ? result.Sources : null);
                Volatile.Write(ref _state, state);
            }
        }

        var outcome = state.Halt is not null ? SmallBodyRefreshOutcome.Halted : SmallBodyRefreshOutcome.AllFailed;
        if (SmallBodyOptions.Bind(_locations.Active) != observer)
        {
            outcome = SmallBodyRefreshOutcome.ObserverMismatch;
        }
        else if (refreshed > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var produced = series.First(static value => !value.CarriedForward);
            var manifest = new SmallBodyManifest(SmallBodyManifest.CurrentSchemaVersion, "", "", 0, "nasa-jpl-ssd",
                produced.HorizonsApiVersion, produced.SbdbApiVersion, produced.LookupApiVersion, produced.ParserVersion,
                produced.NormalizerVersion, "https://ssd-api.jpl.nasa.gov/doc/", SmallBodyManifest.JplAttribution, observer,
                _clock.GetUtcNow(), watchlist.Count, refreshed, series.Count - refreshed, failures.ToImmutable(),
                series.Min(static value => value.ValidFromUtc), series.Max(static value => value.ValidUntilUtc), sources.ToImmutable());
            var snapshot = SmallBodySnapshotJson.Create(manifest, new(SmallBodyEphemerisPayload.CurrentSchemaVersion,
                observer, series.ToImmutable()));
            _journal.SealRaw(attempt, snapshot.Manifest.ManifestSha256);
            state = state with
            {
                PendingManifestSha256 = snapshot.Manifest.ManifestSha256,
                NextPermittedUtc = failures.Count == 0 ? SmallBodyOptions.AddDelay(started, SmallBodyOptions.ProviderFloor) : state.NextPermittedUtc,
                Failures = failures.ToImmutable()
            };
            _journal.Save(state);
            await _store.PublishAsync(snapshot, cancellationToken).ConfigureAwait(false);
            outcome = SmallBodyRefreshOutcome.Activated;
        }

        state = state with { Outcome = outcome, InProgress = false, PendingManifestSha256 = null, Failures = failures.ToImmutable() };
        Volatile.Write(ref _state, state);
        _journal.Save(state);
        _journal.PruneRaw(_store.RetainedHashes);
        return outcome;
    }

    private SmallBodyRefreshState RecordFailure(SmallBodyRefreshState state, SmallBodyAcquisitionResult result,
        SmallBodyAcquisitionFailure failure, out bool quarantined)
    {
        var now = _clock.GetUtcNow();
        var drift = failure == SmallBodyAcquisitionFailure.MalformedResponse;
        var rateLimits = result.HttpStatus == 429 ? (result.Sources.IsEmpty ? state.ConsecutiveRateLimits : 0) + 1 :
            result.HttpStatus is not null || !result.Sources.IsEmpty ? 0 : state.ConsecutiveRateLimits;
        var drifts = drift ? state.ConsecutiveFormatFailures + 1 : state.ConsecutiveFormatFailures;
        var halt = result.HttpStatus is 403 || rateLimits >= 3 || failure == SmallBodyAcquisitionFailure.UnsupportedApiVersion ||
            drifts >= 3 ? new SmallBodyProviderHalt(now, result.HttpStatus is >= 400 ? result.HttpStatus : null, failure.ToString()) : null;
        var quarantine = drift || failure is SmallBodyAcquisitionFailure.UnsupportedApiVersion or SmallBodyAcquisitionFailure.ObserverMismatch or
            SmallBodyAcquisitionFailure.SolutionMetadataMismatch or SmallBodyAcquisitionFailure.InterpolationBoundExceeded;
        var raw = quarantine ? result.Sources.LastOrDefault() : null;
        quarantined = raw is not null;
        var retryAfter = result.RetryAfterUtc is { } retry
            ? SmallBodyOptions.ClampRetryAfter(now, retry - now) : null;
        var next = retryAfter > state.NextPermittedUtc ? retryAfter : state.NextPermittedUtc;

        return state with
        {
            ConsecutiveRateLimits = rateLimits,
            ConsecutiveFormatFailures = drifts,
            Halt = halt,
            Quarantine = raw is null ? state.Quarantine : new(now, raw.Descriptor.RawSha256, failure.ToString()),
            NextPermittedUtc = next
        };
    }

    private static bool IsStorageFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or SqliteException;

    public void Dispose()
    {
        _meter.Dispose();
        _singleFlight.Dispose();
    }
}
