using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Services;

/// <summary>
/// The observing-day page's read model (#988, prototype <c>day.html</c>): the night's retained
/// facts, its expected schedule window and the coverage achieved against it, its local candidates,
/// and the automation runs scheduled inside it. Every field is a durable fact or an explicit
/// "not available" state; nothing is estimated.
/// </summary>
internal sealed record CameraAgentObservingDayView(
    CameraAgentGalleryCalendarDay Day,
    IReadOnlyList<DateTimeOffset> ExposureInstantsUtc,
    TimeSpan TotalIntegration,
    CameraAgentObservingDayScheduleView? Schedule,
    IReadOnlyList<CameraAgentTransientOperatorCandidate> Candidates,
    bool CandidatesTruncated,
    IReadOnlyList<LocalAutomationRun> AutomationRuns,
    Guid? RepresentativeCaptureId,
    Guid? PreviousDayCaptureId,
    Guid? NextDayCaptureId)
{
    public int? KnownDurationCount { get; init; }
    public IReadOnlyList<ObservingDayQualitySample> QualitySamples { get; init; } = [];
    public bool QualitySamplesTruncated { get; init; }
    public IReadOnlyDictionary<Guid, CameraAgentEventEvidenceView> EventEvidence { get; init; } =
        new Dictionary<Guid, CameraAgentEventEvidenceView>();
    public IReadOnlyDictionary<long, string> AutomationNames { get; init; } = new Dictionary<long, string>();
}

/// <summary>
/// The active schedule <em>definition's</em> open windows intersected with the observing night, and
/// the fraction of that expected time covered by retained captures. This is the definition only:
/// weekly windows, date exceptions and blackouts. Operator overrides (forced open/closed) and manual
/// pause live in the runtime store and are not reflected, so the windows say what the schedule
/// opens, not what admitted every capture. <c>ActiveRevisionCaveat</c> is true when the active
/// revision was created after the night ended, in which case a different revision governed then.
/// </summary>
internal sealed record CameraAgentObservingDayScheduleView(
    IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> OpenWindows,
    TimeSpan ExpectedDuration,
    TimeSpan CoveredDuration,
    bool ActiveRevisionCaveat);

internal interface ICameraAgentObservingDayUiService
{
    ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly observingDate, CancellationToken cancellationToken);

    async ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly observingDate,
        string calendarVersion, CancellationToken cancellationToken)
    {
        var result = await GetAsync(observingDate, cancellationToken).ConfigureAwait(false);
        return result.Value is { } view && view.Day.Day.CalendarVersion != calendarVersion
            ? OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable,
                "The requested calendar interpretation is unavailable.") : result;
    }
}

internal sealed class CameraAgentObservingDayUiService(
    AuthenticationStateProvider authenticationStateProvider,
    IAuthorizationService authorizationService,
    ICameraAgentArchive archive,
    ICameraAgentTransientOperatorProjection transients,
    ILocalAutomationStore automations,
    CaptureScheduleRuntimeCoordinator schedule,
    ILogger<CameraAgentObservingDayUiService> logger,
    ICameraAgentEventEvidenceUiService eventEvidence) : ICameraAgentObservingDayUiService
{
    private const int MaximumCandidates = 100;
    // A capture's coverage is the interval [exposure start, exposure start + cadence] clipped to
    // the expected window; cadence is unknown per capture here, so a fixed observation bin is
    // used and stated in the page. Overlapping bins do not double count.
    internal static readonly TimeSpan CoverageBin = TimeSpan.FromMinutes(1);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The operator boundary logs internal failures and returns only fixed, sanitized states.")]
    public ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly observingDate, CancellationToken cancellationToken)
        => GetCoreAsync(observingDate, null, cancellationToken);

    public ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetAsync(DateOnly observingDate,
        string calendarVersion, CancellationToken cancellationToken)
        => GetCoreAsync(observingDate, calendarVersion, cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The operator boundary logs internal failures and returns only fixed, sanitized states.")]
    private async ValueTask<OperatorUiResult<CameraAgentObservingDayView>> GetCoreAsync(DateOnly observingDate,
        string? calendarVersion, CancellationToken cancellationToken)
    {
        var state = await authenticationStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false);
        var authorized = await authorizationService.AuthorizeAsync(state.User, resource: null, CameraAgentAuthorizationPolicyNames.OperationsReadV1).ConfigureAwait(false);
        if (!authorized.Succeeded)
        {
            return OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unauthorized, "Local operator access is required.");
        }
        try
        {
            var detail = calendarVersion is null
                ? await archive.GetObservingDayAsync(observingDate, cancellationToken).ConfigureAwait(false)
                : await archive.GetObservingDayAsync(observingDate, calendarVersion, cancellationToken).ConfigureAwait(false);
            if (detail is null)
            {
                return OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.NotFound, "The requested observing day is outside the calendar.");
            }
            var day = detail.Day.Day;
            var candidates = await transients.GetPageAsync(
                new CameraAgentTransientOperatorQuery(MaximumCandidates, null,
                    day.StartUtc, day.EndUtc.AddTicks(-1), UseObservationTime: true), cancellationToken).ConfigureAwait(false);
            var evidence = new Dictionary<Guid, CameraAgentEventEvidenceView>();
            foreach (var candidate in candidates.Items)
            {
                var read = await eventEvidence.GetAsync(candidate.CandidateId, includeContext: false, cancellationToken).ConfigureAwait(false);
                if (read.Kind == OperatorUiResultKind.Unauthorized)
                    return OperatorUiResult<CameraAgentObservingDayView>.Failure(read.Kind, "Local operator access is required.");
                if (read.Value is { } item && item.Detail.Candidate.CandidateId == candidate.CandidateId)
                    evidence.Add(candidate.CandidateId, item);
            }
            var automationState = await automations.GetStateAsync(cancellationToken).ConfigureAwait(false);
            var runs = automationState.Runs
                .Where(run => run.ScheduledForUtc >= day.StartUtc && run.ScheduledForUtc < day.EndUtc)
                .OrderBy(static run => run.ScheduledForUtc)
                .ToArray();
            var scheduleView = BuildSchedule(day, detail.ExposureInstantsUtc);
            var previous = await GetNeighbourAsync(observingDate.AddDays(-1), day.CalendarVersion,
                cancellationToken).ConfigureAwait(false);
            var next = await GetNeighbourAsync(observingDate.AddDays(1), day.CalendarVersion,
                cancellationToken).ConfigureAwait(false);
            return OperatorUiResult<CameraAgentObservingDayView>.Success(new CameraAgentObservingDayView(
                detail.Day with { CandidateCount = candidates.TotalInRange ?? candidates.Items.Count },
                detail.ExposureInstantsUtc,
                detail.TotalIntegration,
                scheduleView,
                candidates.Items,
                candidates.NextCursor is not null,
                runs,
                detail.Day.RepresentativeCaptureId,
                previous?.RepresentativeCaptureId,
                next?.RepresentativeCaptureId)
            {
                KnownDurationCount = detail.KnownDurationCount,
                QualitySamples = detail.QualitySamples,
                QualitySamplesTruncated = detail.QualitySamplesTruncated,
                EventEvidence = evidence,
                AutomationNames = runs.ToDictionary(run => run.Sequence, run => HistoricalName(run, automationState))
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReportingPeriodUnavailableException)
        {
            return OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable,
                "A complete sunrise-to-sunrise period is unavailable for this site and date. No substitute period is used.");
        }
        catch (ArgumentException)
        {
            return OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Invalid,
                "The requested reporting-calendar interpretation is unsupported.");
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "CameraAgent observing day read failed.");
            return OperatorUiResult<CameraAgentObservingDayView>.Failure(OperatorUiResultKind.Unavailable, "The observing day is temporarily unavailable.");
        }
    }

    internal static string HistoricalName(LocalAutomationRun run, LocalAutomationOperatorState state)
    {
        if (run.Occurrence is { } occurrence && occurrence.Definition.DefinitionId == run.DefinitionId &&
            occurrence.RevisionSha256 == run.RevisionSha256 && !string.IsNullOrWhiteSpace(occurrence.Definition.Name))
        {
            return occurrence.Definition.Name;
        }
        var recorded = state.Definitions.FirstOrDefault(item => item.Definition.DefinitionId == run.DefinitionId);
        var name = recorded?.History.FirstOrDefault(item => item.RevisionSha256 == run.RevisionSha256)?.Definition.Name;
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return recorded is not null && recorded.RevisionSha256 == run.RevisionSha256 &&
            !string.IsNullOrWhiteSpace(recorded.Definition.Name) ? recorded.Definition.Name : run.DefinitionId;
    }

    private async ValueTask<CameraAgentGalleryCalendarDay?> GetNeighbourAsync(DateOnly date, string calendarVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await archive.GetCalendarAsync(new CameraAgentGalleryCalendarQuery(date, date,
                CalendarVersion: calendarVersion), cancellationToken).ConfigureAwait(false);
            return result.Days.FirstOrDefault(item => item.Day.Date == date);
        }
        catch (ReportingPeriodUnavailableException)
        {
            // An optional neighbor may lack a sunrise; that does not change the qualified selected period.
            return null;
        }
    }

    private CameraAgentObservingDayScheduleView? BuildSchedule(ObservingDay day, IReadOnlyList<DateTimeOffset> exposures)
    {
        CaptureSchedulePreview? preview;
        try
        {
            // Both supported interpretations span two civil dates; expand the actual schedule on both.
            preview = schedule.ExpandActive(day.Date, 2);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeZoneNotFoundException or ArgumentException)
        {
            logger.LogDebug(exception, "Schedule expansion unavailable for the observing day.");
            return null;
        }
        if (preview is null)
        {
            return null;
        }
        var windows = ClipOpenWindows(preview, day.StartUtc, day.EndUtc);
        var expected = windows.Aggregate(TimeSpan.Zero, static (sum, window) => sum + (window.EndUtc - window.StartUtc));
        var covered = CoveredDuration(windows, exposures);
        var revisionCreated = schedule.Snapshot?.Revision.CreatedUtc;
        return new CameraAgentObservingDayScheduleView(windows, expected, covered, revisionCreated is { } created && created > day.EndUtc);
    }

    /// <summary>
    /// The definition's open time inside the night. The expander emits, per local day, a whole-day
    /// <c>DateExceptionClosed</c> interval alongside that exception's own <c>DateExceptionWindow</c>
    /// intervals, and the evaluator admits inside those windows; so a closed date-exception day
    /// removes only the weekly/legacy windows of that day, while a <c>Blackout</c> removes
    /// everything. Overrides are not in the expansion (see the view's remarks).
    /// </summary>
    internal static IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> ClipOpenWindows(
        CaptureSchedulePreview preview, DateTimeOffset nightStart, DateTimeOffset nightEnd)
    {
        var open = preview.Intervals
            .Where(static interval => interval.Disposition == ExpandedScheduleDisposition.Open)
            .Select(interval => (interval.Source, interval.LocalDate, Start: Max(interval.StartUtc, nightStart), End: Min(interval.EndUtc, nightEnd)))
            .Where(static window => window.End > window.Start)
            .OrderBy(static window => window.Start)
            .ToList();
        var blackouts = preview.Intervals
            .Where(static interval => interval.Disposition == ExpandedScheduleDisposition.Closed && interval.Source == CaptureScheduleIntervalSource.Blackout)
            .Select(static interval => (interval.StartUtc, interval.EndUtc))
            .ToList();
        var exceptionDays = preview.Intervals
            .Where(static interval => interval.Source == CaptureScheduleIntervalSource.DateExceptionClosed)
            .Select(static interval => (interval.LocalDate, interval.StartUtc, interval.EndUtc))
            .ToList();
        var result = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)>();
        foreach (var window in open)
        {
            var pieces = new List<(DateTimeOffset, DateTimeOffset)> { (window.Start, window.End) };
            // An exception window is exempt only from its own day's closure; the evaluator admits it
            // only while that closure is the active one, so a window crossing midnight into another
            // closed exception day is closed there.
            IEnumerable<(DateTimeOffset, DateTimeOffset)> gaps = blackouts.Concat(exceptionDays
                .Where(day => window.Source != CaptureScheduleIntervalSource.DateExceptionWindow || day.LocalDate != window.LocalDate)
                .Select(static day => (day.StartUtc, day.EndUtc)));
            foreach (var (gapStart, gapEnd) in gaps)
            {
                var next = new List<(DateTimeOffset, DateTimeOffset)>();
                foreach (var (start, end) in pieces)
                {
                    if (gapEnd <= start || gapStart >= end)
                    {
                        next.Add((start, end));
                        continue;
                    }
                    if (gapStart > start)
                    {
                        next.Add((start, gapStart));
                    }
                    if (gapEnd < end)
                    {
                        next.Add((gapEnd, end));
                    }
                }
                pieces = next;
            }
            result.AddRange(pieces);
        }
        // Merge touching/overlapping pieces so the expected duration is not double counted.
        var merged = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)>();
        foreach (var piece in result.OrderBy(static piece => piece.Item1))
        {
            if (merged.Count > 0 && piece.Item1 <= merged[^1].EndUtc)
            {
                merged[^1] = (merged[^1].StartUtc, Max(merged[^1].EndUtc, piece.Item2));
            }
            else
            {
                merged.Add(piece);
            }
        }
        return merged;
    }

    /// <summary>Union of one-minute bins around each capture's exposure start, clipped to the windows.</summary>
    internal static TimeSpan CoveredDuration(
        IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> windows,
        IReadOnlyList<DateTimeOffset> exposures)
    {
        if (windows.Count == 0 || exposures.Count == 0)
        {
            return TimeSpan.Zero;
        }
        var covered = TimeSpan.Zero;
        DateTimeOffset? lastEnd = null;
        foreach (var exposure in exposures.Order())
        {
            var binStart = exposure;
            var binEnd = binStart + CoverageBin;
            if (lastEnd is { } previous && binStart < previous)
            {
                binStart = previous;
            }
            foreach (var window in windows)
            {
                var start = Max(binStart, window.StartUtc);
                var end = Min(binEnd, window.EndUtc);
                if (end > start)
                {
                    covered += end - start;
                }
            }
            lastEnd = Max(lastEnd ?? binEnd, binEnd);
        }
        return covered;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
