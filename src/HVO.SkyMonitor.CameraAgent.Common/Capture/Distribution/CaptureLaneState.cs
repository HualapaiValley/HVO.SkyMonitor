using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;

public enum CaptureLaneAvailability
{
    Initializing,
    Healthy,
    Degraded,
    Unhealthy
}

public sealed record CaptureLaneBacklogSnapshot(
    string Lane,
    bool Required,
    long PendingCount,
    long PendingBytes,
    DateTimeOffset? OldestPendingUtc,
    long LeasedCount,
    long RetryCount,
    long QuarantineCount,
    int PressureLevel,
    IReadOnlyList<CaptureLanePendingCaptureSnapshot> PendingCaptures,
    bool? HasActiveWorkPressure = null);

public sealed record CaptureLanePendingCaptureSnapshot(string AgentId, long CaptureSequence);

public sealed record CaptureLaneSnapshot(
    CaptureLaneAvailability Availability,
    string Reason,
    IReadOnlyList<CaptureLaneBacklogSnapshot> Lanes,
    long PendingCount,
    long PendingBytes,
    long LeasedCount,
    long RetryCount,
    long QuarantineCount,
    DateTimeOffset? OldestPendingUtc,
    DateTimeOffset EvaluatedUtc,
    int OperationalFailureCount = 0)
{
    public double LiveOldestQueueAgeSeconds { get; init; }
    public bool LiveAdmissionThrottled { get; init; }
    public bool LiveCadenceWarning { get; init; }
    public double? LiveExecutionCadenceRatio { get; init; }
}

public sealed class CaptureLaneState(
    TimeProvider timeProvider,
    Microsoft.Extensions.Options.IOptions<Options.CameraAgentHostOptions> options,
    ProjectedSceneStageLifecycleCoordinator? projectedSceneLifecycle = null)
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly Options.CaptureDistributionOptions _options = options.Value.CaptureDistribution;
    private readonly Options.ProcessingGraphExecutionOptions _live = options.Value.ProcessingGraphs;
    private const int CadenceSamples = 3;
    private const double RecoveryMultiplier = 0.75;
    private TaskCompletionSource? _livePressure;
    private int _cadenceStreak;
    private bool _cadenceWarning;
    private double? _cadenceRatio;
    private TimeSpan _cadence;
    private bool _liveExecutionActive;
    private long? _lastLiveExecutionEnd;
    private DateTimeOffset? _oldestLiveUtc;
    private readonly object _gate = new();
    private readonly HashSet<(string Reason, string? Lane)> _failures = [];
    private CaptureLaneSnapshot? _backlogSnapshot;
    private CaptureLaneSnapshot _snapshot = new(
        CaptureLaneAvailability.Initializing,
        "initializing",
        [],
        0,
        0,
        0,
        0,
        0,
        null,
        timeProvider.GetUtcNow());

    public CaptureLaneSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public (CaptureLaneSnapshot Snapshot, TimeSpan? GateTotal, TimeSpan? ActiveHold) ReadHealth()
    {
        var snapshot = Snapshot;
        if (projectedSceneLifecycle is null)
            return (snapshot, null, null);

        var (total, active) = projectedSceneLifecycle.ReadGateTiming();
        // Cap the warning at 30 seconds and keep it inside the configured queue-age budget.
        var warningSeconds = Math.Min(30, _live.LiveMaximumQueueAgeSeconds * _live.LiveQueueAgeWarningFraction);
        if (snapshot.Availability is CaptureLaneAvailability.Healthy or CaptureLaneAvailability.Degraded &&
            !snapshot.LiveAdmissionThrottled && active.TotalSeconds >= warningSeconds)
        {
            snapshot = snapshot with
            {
                Availability = CaptureLaneAvailability.Degraded,
                Reason = "projected-scene-gate-pressure"
            };
        }
        return (snapshot, total, active);
    }

    internal Task? LiveAdmissionRelease => Volatile.Read(ref _livePressure)?.Task;

    // The standard lane has one worker. Replay and auxiliary lanes never enter this sampler.
    internal void BeginLiveExecution(TimeSpan interval, CaptureCadenceMode mode)
    {
        var cadence = mode == CaptureCadenceMode.Continuous || interval <= TimeSpan.Zero ? TimeSpan.Zero : interval;
        lock (_gate)
        {
            if (_cadence != cadence || CadenceIdleWindowElapsed())
            {
                _cadenceRatio = null;
                _cadenceWarning = false;
                _cadenceStreak = 0;
            }
            _cadence = cadence;
            _liveExecutionActive = true;
            _backlogSnapshot ??= _snapshot;
            PublishSnapshot(_timeProvider.GetUtcNow());
        }
    }

    internal void EndLiveExecution(TimeSpan? successfulDuration)
    {
        lock (_gate)
        {
            _liveExecutionActive = false;
            _lastLiveExecutionEnd = _timeProvider.GetTimestamp();
            if (_cadence > TimeSpan.Zero && successfulDuration is { } duration)
            {
                var ratio = duration / _cadence;
                _cadenceRatio = ratio;
                var threshold = _live.LiveCadenceWarningFraction;
                var crossesThreshold = _cadenceWarning ? ratio < threshold * RecoveryMultiplier : ratio >= threshold;
                _cadenceStreak = crossesThreshold ? _cadenceStreak + 1 : 0;
                if (_cadenceStreak >= CadenceSamples)
                {
                    _cadenceWarning = !_cadenceWarning;
                    _cadenceStreak = 0;
                }
            }
            else
            {
                // A cancellation or an unsuccessful attempt interrupts either streak.
                _cadenceStreak = 0;
            }
            PublishSnapshot(_timeProvider.GetUtcNow());
        }
    }

    private bool CadenceIdleWindowElapsed() =>
        !_liveExecutionActive && _lastLiveExecutionEnd is { } end &&
        _timeProvider.GetElapsedTime(end).TotalSeconds > Math.Max(60, _cadence.TotalSeconds * 5);

    internal void Update(IReadOnlyList<CaptureLaneBacklog> backlogs)
    {
        var now = _timeProvider.GetUtcNow();
        var availability = CaptureLaneAvailability.Healthy;
        var reason = "accepting";
        var lanes = new List<CaptureLaneBacklogSnapshot>(backlogs.Count);
        foreach (var backlog in backlogs)
        {
            var countMaximum = backlog.Required
                ? _options.RequiredMaximumPendingCount
                : _options.OptionalMaximumPendingCount;
            var bytesMaximum = backlog.Required
                ? _options.RequiredMaximumPendingBytes
                : _options.OptionalMaximumPendingBytes;
            var ageMaximum = TimeSpan.FromMinutes(backlog.Required
                ? _options.RequiredMaximumOldestAgeMinutes
                : _options.OptionalMaximumOldestAgeMinutes);
            var age = backlog.OldestPendingUtc is { } oldest ? now - oldest : TimeSpan.Zero;
            var hard = backlog.PendingCount >= countMaximum ||
                       backlog.PendingBytes >= bytesMaximum ||
                       age >= ageMaximum;
            var warning = hard ||
                          backlog.PendingCount * 100 >= countMaximum * _options.PressureRecoveryPercent ||
                          CaptureLanePressureMath.IsAtOrAbovePercentage(
                              backlog.PendingBytes, bytesMaximum, _options.PressureRecoveryPercent);
            var pressure = Math.Max(backlog.PressureLevel, hard ? 2 : warning ? 1 : 0);
            // pressure_state and the aggregate age include quarantine. The installer exception needs a separate
            // hard-limit decision over active work, without changing the lane's normal admission status.
            bool? activePressure = backlog.ActiveWork is { } active
                ? active.Count >= countMaximum || active.Bytes >= bytesMaximum ||
                  (active.OldestUtc is { } activeOldest && now - activeOldest >= ageMaximum)
                : null;
            hard = pressure == 2;
            warning = pressure >= 1;
            if (backlog.Required && (hard || backlog.QuarantineCount > 0))
            {
                availability = CaptureLaneAvailability.Unhealthy;
                reason = backlog.QuarantineCount > 0 ? "required-quarantine" : "required-pressure";
            }
            else if (availability != CaptureLaneAvailability.Unhealthy &&
                     (warning || backlog.QuarantineCount > 0))
            {
                availability = CaptureLaneAvailability.Degraded;
                reason = backlog.Required ? "required-warning" : "optional-pressure";
            }
            lanes.Add(new CaptureLaneBacklogSnapshot(
                backlog.Lane,
                backlog.Required,
                backlog.PendingCount,
                backlog.PendingBytes,
                backlog.OldestPendingUtc,
                backlog.LeasedCount,
                backlog.RetryCount,
                backlog.QuarantineCount,
                pressure,
                backlog.PendingCaptures?.Select(static capture => new CaptureLanePendingCaptureSnapshot(
                    capture.AgentId,
                    capture.CaptureSequence)).ToArray() ?? [],
                activePressure));
        }
        var snapshot = new CaptureLaneSnapshot(
            availability,
            reason,
            lanes,
            lanes.Sum(static lane => lane.PendingCount),
            lanes.Sum(static lane => lane.PendingBytes),
            lanes.Sum(static lane => lane.LeasedCount),
            lanes.Sum(static lane => lane.RetryCount),
            lanes.Sum(static lane => lane.QuarantineCount),
            lanes.Where(static lane => lane.OldestPendingUtc is not null)
                .Select(static lane => lane.OldestPendingUtc)
                .Min(),
            now);
        lock (_gate)
        {
            _backlogSnapshot = snapshot;
            _oldestLiveUtc = backlogs.FirstOrDefault(static backlog => backlog.Lane == "standard")?.OldestUnstartedLiveUtc;
            PublishSnapshot(now);
        }
    }

    internal void SetUnhealthy(string reason, string? lane = null)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _backlogSnapshot ??= _snapshot;
            _failures.Add((reason, lane));
            PublishSnapshot(now);
        }
    }

    internal void ClearUnhealthy(string reason, string? lane = null)
    {
        // The normal success path needs neither a lock nor a new snapshot when no failure is retained.
        if (Snapshot.OperationalFailureCount == 0) return;
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_failures.Remove((reason, lane))) PublishSnapshot(now);
        }
    }

    private void PublishSnapshot(DateTimeOffset now)
    {
        var snapshot = _backlogSnapshot!;
        var ageSeconds = _oldestLiveUtc is { } oldest ? Math.Max(0, (now - oldest).TotalSeconds) : 0;
        var warningAge = _live.LiveMaximumQueueAgeSeconds * _live.LiveQueueAgeWarningFraction;
        var pressure = _livePressure;
        if (pressure is null && ageSeconds >= warningAge)
        {
            Volatile.Write(ref _livePressure, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        else if (pressure is not null && ageSeconds < warningAge * RecoveryMultiplier)
        {
            Volatile.Write(ref _livePressure, null);
            pressure.TrySetResult();
        }
        if (_cadenceRatio is not null && CadenceIdleWindowElapsed())
        {
            _cadenceRatio = null;
            _cadenceStreak = 0;
            _cadenceWarning = false;
        }
        snapshot = snapshot with
        {
            LiveOldestQueueAgeSeconds = ageSeconds,
            LiveAdmissionThrottled = _livePressure is not null,
            LiveCadenceWarning = _cadenceWarning,
            LiveExecutionCadenceRatio = _cadenceRatio,
            EvaluatedUtc = now
        };
        if ((snapshot.Availability is CaptureLaneAvailability.Healthy or CaptureLaneAvailability.Degraded) &&
            (snapshot.LiveAdmissionThrottled || snapshot.LiveCadenceWarning))
        {
            snapshot = snapshot with
            {
                Availability = CaptureLaneAvailability.Degraded,
                Reason = snapshot.LiveAdmissionThrottled ? "live-queue-age-pressure" : "live-cadence-warning"
            };
        }
        if (_failures.Count > 0)
        {
            snapshot = snapshot with
            {
                Availability = CaptureLaneAvailability.Unhealthy,
                Reason = _failures.First().Reason,
                OperationalFailureCount = _failures.Count,
                EvaluatedUtc = now
            };
        }
        Volatile.Write(ref _snapshot, snapshot);
    }

    internal DateTimeOffset GetUtcNow() => _timeProvider.GetUtcNow();
}
