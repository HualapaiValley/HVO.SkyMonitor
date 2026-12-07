using System.Globalization;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class MeteorShowerCard
{
    [Inject] private MeteorShowerObservingService Observing { get; set; } = default!;

    [Parameter, EditorRequired] public CameraAgentSkyMapObserver Observer { get; set; } = default!;
    [Parameter, EditorRequired] public DateTimeOffset AtUtc { get; set; }

    private MeteorShowerObservingView? _view;
    private CameraAgentSkyMapObserver? _lastObserver;
    private DateTimeOffset _lastTime;
    private int _page;
    private int PageCount => ((_view?.TotalShowers ?? 0) + MeteorShowerObservingService.PageSize - 1) /
        MeteorShowerObservingService.PageSize;

    protected override async Task OnParametersSetAsync()
    {
        if (Observer == _lastObserver && AtUtc == _lastTime)
        {
            return;
        }

        _lastObserver = Observer;
        _lastTime = AtUtc;
        _page = 0;
        _view = await Observing.ReadAsync(Observer, AtUtc, _page);
    }

    private async Task MoveAsync(int direction)
    {
        var next = Math.Clamp(_page + direction, 0, Math.Max(0, PageCount - 1));
        if (next == _page)
        {
            return;
        }

        _page = next;
        _view = await Observing.ReadAsync(Observer, AtUtc, _page);
    }

    private static string Local(DateTimeOffset utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utc, zone).ToString("dd MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string Both(DateTimeOffset utc, TimeZoneInfo zone) =>
        $"{Local(utc, zone)} ({MeteorShowerSources.Utc(utc)})";

    private static string Degrees(double degrees) => FormattableString.Invariant($"{degrees:F1}°");

    private static string Percent(double fraction) => FormattableString.Invariant($"{fraction * 100:F0}%");

    private static string PeakSource(MeteorShowerPeakTimeSource source) =>
        source == MeteorShowerPeakTimeSource.SourceCalendarUtc ? "Source calendar" : "Derived from solar longitude";

    private static string Confidence(MeteorShowerActivityConfidence confidence) => confidence switch
    {
        MeteorShowerActivityConfidence.NominalAnnual => "Nominal annual",
        MeteorShowerActivityConfidence.VariableOrUncertain => "Variable or uncertain",
        MeteorShowerActivityConfidence.ModelPrediction => "Model prediction",
        _ => "Unknown"
    };

    private static string Uncertainty(MeteorShowerAnnualForecast forecast)
    {
        var values = new List<string>(2);
        if (forecast.PeakUncertaintyHours is { } hours)
        {
            values.Add(FormattableString.Invariant($"±{hours:G} h"));
        }
        if (forecast.PeakUncertaintySolarLongitudeDeg is { } longitude)
        {
            values.Add(FormattableString.Invariant($"±{longitude:G}° solar longitude"));
        }
        return values.Count == 0 ? "Unknown" : string.Join(" · ", values);
    }

    private static string Rate(MeteorShowerAnnualForecast forecast)
    {
        var values = new List<string>(2);
        if (forecast.IdealizedZhrNominal is { } nominal)
        {
            values.Add(FormattableString.Invariant($"{nominal} nominal"));
        }
        var bounds = (forecast.IdealizedZhrMin, forecast.IdealizedZhrMax) switch
        {
            ({ } min, { } max) => FormattableString.Invariant($"{min}–{max} source range"),
            ({ } min, null) => FormattableString.Invariant($"{min} source lower bound"),
            (null, { } max) => FormattableString.Invariant($"{max} source upper bound"),
            _ => null
        };
        if (bounds is not null)
        {
            values.Add(bounds);
        }
        return values.Count > 0
            ? $"{string.Join(" · ", values)} ({forecast.IdealizedZhrQualifier})"
            : forecast.IdealizedZhrQualifier == "Variable" ? "Variable" : "Unknown";
    }

    private static string Fallback(MeteorShowerActivityMode mode) => mode switch
    {
        MeteorShowerActivityMode.IdentityRadiantOnly =>
            "Activity window and ZHR unavailable (identity/radiant snapshot only — no annual activity source loaded).",
        MeteorShowerActivityMode.AnnualForecastExpired =>
            "Annual activity forecast expired — no current-year forecast loaded.",
        _ => "No current-year annual activity forecast available for this shower."
    };
}
