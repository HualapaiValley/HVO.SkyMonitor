using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SmallBodyCard : IDisposable
{
    [Inject] private SmallBodyObservingService Observing { get; set; } = default!;
    [Inject] private IOptions<SmallBodyOptions> Options { get; set; } = default!;
    [Inject] private IDeploymentLocationStore Locations { get; set; } = default!;
    [Inject] private ICameraAgentConfigurationAccessor Configuration { get; set; } = default!;
    [Inject] private CaptureScheduleRuntimeCoordinator ScheduleRuntime { get; set; } = default!;

    [Parameter, EditorRequired] public CameraAgentSkyMapProjectionResult Scene { get; set; } = default!;

    private SmallBodyObservingResult? _view;
    private IReadOnlyList<Track> _tracks = [];
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "Each load owns and disposes its source after all token consumers complete.")]
    private CancellationTokenSource? _reading;
    private bool _visible;
    private bool _loading;

    protected override Task OnParametersSetAsync() => _visible ? LoadAsync() : Task.CompletedTask;

    private async Task ToggleAsync(ChangeEventArgs args)
    {
        _visible = args.Value is true;
        if (_visible)
            await LoadAsync();
        else if (_reading is { } reading)
            await reading.CancelAsync();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "An optional catalog or projection failure must stay inside its Observatory card.")]
    private async Task LoadAsync()
    {
        var previous = _reading;
        using var reading = new CancellationTokenSource();
        _reading = reading;
        _view = null;
        _tracks = [];
        _loading = true;
        try
        {
            if (previous is not null)
                await previous.CancelAsync();
            reading.Token.ThrowIfCancellationRequested();
            var selected = Scene;
            var site = Locations.Active;
            if (site is null || site.LocationId != selected.Observer.LocationId ||
                site.Version != selected.Observer.Version || site.CanonicalSha256 != selected.Observer.CanonicalSha256)
            {
                _view = new(SmallBodyObservingState.ObserverMismatch, []);
                return;
            }

            var startup = await Configuration.WaitForConfigurationAsync(reading.Token);
            var rig = (ScheduleRuntime.Snapshot?.Configuration ?? startup).Rig;
            var horizon = rig.HorizonObstruction is { } profile
                ? new HorizonObstructionEvaluator(profile, rig,
                    new(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters), site.ToProvenance()) : null;
            var projection = CameraRigProfileIdentity.ComputeSha256(rig) == selected.Geometry.RigProfileHashSha256
                ? SmallBodyImageProjection.Configured(rig) : null;
            var range = new OrbitalUtcInterval(selected.AtUtc, selected.AtUtc.AddHours(1));
            var view = await Observing.ObserveWindowAsync(range, TimeSpan.FromMinutes(10), reading.Token, horizon, projection: projection);
            reading.Token.ThrowIfCancellationRequested();
            if (Locations.Active?.ToProvenance() != site.ToProvenance())
            {
                _view = new(SmallBodyObservingState.ObserverMismatch, []);
                return;
            }

            _view = view;
            if (projection is not null)
                _tracks = Tracks(view.Samples, horizon);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!reading.IsCancellationRequested)
                _view = new(SmallBodyObservingState.Unavailable, []);
        }
        finally
        {
            if (ReferenceEquals(_reading, reading))
            {
                _reading = null;
                _loading = false;
            }
        }
    }

    private static List<Track> Tracks(IReadOnlyList<SmallBodyObservingSample> samples, HorizonObstructionEvaluator? horizon)
    {
        var tracks = new List<Track>();
        if (samples.Count == 0)
            return tracks;

        foreach (var body in samples[0].Bodies)
        {
            var segments = new List<string>();
            var points = new List<string>();
            SmallBodyPositionProduct? previous = null;
            string? name = null;
            foreach (var sample in samples)
            {
                var position = sample.Bodies.FirstOrDefault(item => item.SpkId == body.SpkId)?.Position;
                if (position is not { Pixel: { } point, LabelDisposition: not SmallBodyLabelDisposition.Withheld })
                {
                    EndSegment();
                    previous = null;
                    continue;
                }

                if (previous is not null && horizon is not null && !horizon.IsSegmentClear(previous.GeometricDirection, position.GeometricDirection))
                    EndSegment();
                points.Add(FormattableString.Invariant($"{point.X:F2},{point.Y:F2}"));
                name = position.Identity.FullName;
                previous = position;
            }
            EndSegment();
            if (name is not null && segments.Count > 0)
                tracks.Add(new(name, segments));

            void EndSegment()
            {
                if (points.Count > 1)
                    segments.Add(string.Join(' ', points));
                points.Clear();
            }
        }

        return tracks;
    }

    private string StatusMessage => _loading ? "Reading the local ephemeris…" : _view?.State switch
    {
        SmallBodyObservingState.ObserverMismatch => "The retained ephemeris is for a different site revision.",
        SmallBodyObservingState.Unconfigured => "Set a watchlist for this deployment location in Software & Catalog.",
        _ => "No verified ephemeris is available for this site."
    };

    private string LocalAndUtc(DateTimeOffset utc)
    {
        var local = TimeZoneInfo.TryFindSystemTimeZoneById(Scene.Observer.TimeZoneId, out var zone)
            ? TimeZoneInfo.ConvertTime(utc, zone) : utc;
        var invariant = CultureInfo.InvariantCulture;
        return $"{local.ToString("dd MMM yyyy HH:mm zzz", invariant)} ({utc.UtcDateTime.ToString("dd MMM yyyy HH:mm 'UTC'", invariant)})";
    }

    private static string Degrees(double degrees) => FormattableString.Invariant($"{degrees:F1}°");

    private static string Magnitude(SmallBodyPhotometry photometry) => photometry switch
    {
        { PredictedTotalMagnitude: { } total, PredictedNuclearOrSurface: { } nuclear } =>
            FormattableString.Invariant($"Predicted magnitude {total:F1} total, {nuclear:F1} nuclear or surface"),
        { PredictedTotalMagnitude: { } total } => FormattableString.Invariant($"Predicted magnitude {total:F1}"),
        { PredictedNuclearOrSurface: { } nuclear } => FormattableString.Invariant($"Predicted nuclear or surface magnitude {nuclear:F1}"),
        _ => "Predicted magnitude unavailable"
    };

    private static string Uncertainty(SmallBodyPositionProduct position)
    {
        var uncertainty = position.Uncertainty;
        var angular = uncertainty is { Ra3SigmaArcsec: { } ra, Dec3SigmaArcsec: { } dec }
            ? FormattableString.Invariant($"3σ: {ra:F1}″ RA and {dec:F1}″ Dec") : "Formal sky uncertainty unavailable";
        return position.Provenance.TimingBasisUncertaintyArcsec is { } timing
            ? FormattableString.Invariant($"{angular}. Approximate Earth rotation adds {timing:F0}″ of timing uncertainty.") : angular;
    }

    private static string Visibility(SmallBodyPositionProduct position) => position.LabelReason switch
    {
        SmallBodyLabelReason.BelowHorizon => "Below the geometric horizon",
        SmallBodyLabelReason.HorizonObstructed => "Blocked by terrain",
        SmallBodyLabelReason.UnknownTerrain => "Terrain clearance unknown",
        SmallBodyLabelReason.OutsideSensorBounds => "Outside the camera view",
        SmallBodyLabelReason.StaleSnapshot => "Plot label withheld for stale ephemeris",
        SmallBodyLabelReason.LargeSkyUncertainty => "Plot label withheld for large sky uncertainty",
        SmallBodyLabelReason.UncertaintyUnavailable => "Above the horizon · uncertainty unknown",
        SmallBodyLabelReason.ApproximateEarthOrientation => "Above the horizon · approximate Earth rotation",
        _ => "Above the geometric horizon"
    };

    private static string Unavailable(SmallBodyEvaluationUnavailableReason? reason) => reason switch
    {
        SmallBodyEvaluationUnavailableReason.Expired => "Ephemeris expired for this instant.",
        SmallBodyEvaluationUnavailableReason.OutOfRange or SmallBodyEvaluationUnavailableReason.OutsideSourceValidity =>
            "Selected instant is outside the verified ephemeris range.",
        SmallBodyEvaluationUnavailableReason.InterpolationBoundExceeded => "Position withheld because interpolation could not be verified.",
        _ => "No validated position is available for this instant."
    };

    public void Dispose() => _reading?.Cancel();

    private sealed record Track(string Name, List<string> Segments);
}
