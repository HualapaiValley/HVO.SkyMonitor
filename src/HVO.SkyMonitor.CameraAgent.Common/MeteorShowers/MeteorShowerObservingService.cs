using System.Collections.Immutable;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;

public sealed record MeteorShowerDarkWindow(DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed record MeteorShowerObservingRow(
    MeteorShowerActivity Activity,
    ImmutableArray<MeteorShowerForecastEvaluation> Occurrences,
    double RadiantAltitudeDegrees,
    double? MaximumDarkAltitudeDegrees,
    DateTimeOffset? NominalPeakUtc,
    SolarDiskAppearance Moon);

public sealed record MeteorShowerObservingView(
    MeteorShowerSnapshot Snapshot,
    TimeZoneInfo TimeZone,
    DateTimeOffset AtUtc,
    SolarAltitudeRegime SolarRegime,
    ImmutableArray<MeteorShowerDarkWindow> DarkWindows,
    ImmutableArray<MeteorShowerObservingRow> Rows,
    int TotalShowers);

/// <summary>Projects the Observatory card from an immutable snapshot and the selected site and scene time.</summary>
public sealed class MeteorShowerObservingService(
    IOptions<MeteorShowerOptions> options,
    IMeteorShowerSnapshotReader reader,
    IPlanetEphemeris planets,
    ISolarEventCalculator solarEvents)
{
    public const int PageSize = 12;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(5);

    public async ValueTask<MeteorShowerObservingView?> ReadAsync(
        CameraAgentSkyMapObserver observer, DateTimeOffset atUtc, int page, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(page);
        if (!options.Value.Enabled || (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)).Snapshot is not { } snapshot)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(observer);
        var at = atUtc.ToUniversalTime();
        var site = new ObserverLocation(observer.LatitudeDegrees, observer.LongitudeDegrees, observer.ElevationMeters);
        var calendar = ObservingDayCalendar.Create(observer.TimeZoneId);
        var darkness = FindDarkness(calendar.Resolve(at), site);
        var moonContextTime = darkness.IsEmpty ? at : Midpoint(darkness.MaxBy(window => window.EndUtc - window.StartUtc)!);
        var longitude = MeteorShowerSolarLongitudeEvaluator.LongitudeAt(at);
        var activities = MeteorShowerOccurrenceEvaluator.Evaluate(snapshot, at, options.Value.IncludeWorking)
            .OrderByDescending(activity => activity.Mode == MeteorShowerActivityMode.AnnualActivity)
            .ThenBy(activity => activity.Forecasts.FirstOrDefault(forecast => forecast.IsListed)?.Forecast.WindowStartUtc)
            .ThenByDescending(activity => MeteorShowerSolarLongitudeEvaluator.IsActive(activity.Shower.NominalActivity, longitude) == true)
            .ThenBy(activity => activity.Shower.IauNumber)
            .ToArray();

        var rows = ImmutableArray.CreateBuilder<MeteorShowerObservingRow>();
        var offset = (int)Math.Min((long)page * PageSize, activities.Length);
        foreach (var activity in activities.Skip(offset).Take(PageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var occurrences = activity.Forecasts.Where(forecast => forecast.IsListed).ToImmutableArray();
            var moonAt = occurrences.FirstOrDefault()?.Forecast.PeakUtc ?? moonContextTime;
            rows.Add(new(activity, occurrences, Altitude(activity.Shower, at, site),
                MaximumDarkAltitude(activity.Shower, site, darkness),
                activity.FindNominalPeakUtc(at.Year), SolarDiskEphemeris.Get(SolarSystemBody.Moon, moonAt, site)));
        }

        return new(snapshot, calendar.TimeZone, at, SolarAt(at, site), darkness, rows.ToImmutable(), activities.Length);
    }

    private static DateTimeOffset Midpoint(MeteorShowerDarkWindow window) =>
        window.StartUtc + (window.EndUtc - window.StartUtc) / 2;

    private SolarAltitudeRegime SolarAt(DateTimeOffset utc, ObserverLocation site) =>
        SolarAltitudeClassifier.Classify(planets, utc, site.LatitudeDegrees, site.LongitudeDegrees, 0, -18).Regime;

    private ImmutableArray<MeteorShowerDarkWindow> FindDarkness(ObservingDay day, ObserverLocation site)
    {
        var windows = ImmutableArray.CreateBuilder<MeteorShowerDarkWindow>();
        var cursor = day.StartUtc;
        var darkStart = cursor;
        var isDark = SolarAt(cursor, site) == SolarAltitudeRegime.Night;
        while (cursor < day.EndUtc)
        {
            var kind = isDark ? SolarEventKind.AstronomicalDawn : SolarEventKind.AstronomicalDusk;
            var next = solarEvents.Find(kind, cursor, day.EndUtc,
                site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters).Utc;
            if (next is not { } transition)
            {
                if (isDark)
                {
                    windows.Add(new(darkStart, day.EndUtc));
                }
                break;
            }

            if (!isDark)
            {
                darkStart = transition;
            }
            else if (darkStart < transition)
            {
                windows.Add(new(darkStart, transition));
            }
            isDark = !isDark;
            cursor = transition;
        }
        return windows.ToImmutable();
    }

    private static double Altitude(MeteorShowerRecord shower, DateTimeOffset utc, ObserverLocation site) =>
        MeteorShowerRadiantEvaluator.Evaluate(shower, utc, site).Geometric.AltitudeDegrees;

    private static double? MaximumDarkAltitude(
        MeteorShowerRecord shower, ObserverLocation site, ImmutableArray<MeteorShowerDarkWindow> windows)
    {
        double? maximum = null;
        foreach (var window in windows)
        {
            // Include both twilight boundaries and sample the interior at a fixed cadence.
            var windowMaximum = Altitude(shower, window.EndUtc, site);
            for (var instant = window.StartUtc; instant < window.EndUtc; instant += SampleInterval)
            {
                windowMaximum = Math.Max(windowMaximum, Altitude(shower, instant, site));
            }
            maximum = Math.Max(maximum ?? windowMaximum, windowMaximum);
        }
        return maximum;
    }
}
