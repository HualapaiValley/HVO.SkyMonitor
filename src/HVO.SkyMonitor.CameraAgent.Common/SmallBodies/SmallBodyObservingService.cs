using System.Collections.Immutable;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public enum SmallBodyObservingState { Unconfigured, Unavailable, ObserverMismatch, Stale, Available }

public sealed record SmallBodyObservation(string SpkId, SmallBodyObservingState State,
    SmallBodyPositionProduct? Position = null, SmallBodyEvaluationUnavailableReason? Reason = null);

public sealed record SmallBodyObservingSample(DateTimeOffset Utc, ImmutableArray<SmallBodyObservation> Bodies);
public sealed record SmallBodyObservingResult(SmallBodyObservingState State, ImmutableArray<SmallBodyObservingSample> Samples,
    SmallBodySnapshotUnavailableReason? SnapshotReason = null);

/// <summary>Site-specific positions and bounded tracks from an immutable active snapshot.</summary>
public sealed class SmallBodyObservingService(ISmallBodySnapshotReader snapshots, ISmallBodyTimeDataResolver timeData,
    IDeploymentLocationStore locations, IOptions<SmallBodyOptions> options, TimeProvider clock)
{
    private const int MaximumSamples = 145;
    private static readonly TimeSpan MaximumWindow = TimeSpan.FromHours(24);

    public ValueTask<SmallBodyObservingResult> ObserveAsync(DateTimeOffset instant, CancellationToken cancellationToken,
        HorizonObstructionEvaluator? horizon = null, RefractionOptions? refraction = null, SmallBodyImageProjection? projection = null)
    {
        var utc = instant.ToUniversalTime();
        return QueryAsync(new(utc, utc), TimeSpan.FromMinutes(10), null, resolveTime: true, horizon, refraction, projection,
            cancellationToken);
    }

    /// <summary>Samples a caller-selected dark window, including both endpoints, with a hard count and duration limit.</summary>
    public ValueTask<SmallBodyObservingResult> ObserveWindowAsync(OrbitalUtcInterval darkWindow, TimeSpan step,
        CancellationToken cancellationToken, HorizonObstructionEvaluator? horizon = null, RefractionOptions? refraction = null)
        => QueryAsync(darkWindow, step, null, resolveTime: true, horizon, refraction, null, cancellationToken);

    /// <summary>Frame-path hook. The caller pins the time bundle off-path. Reads use the in-memory active snapshot.</summary>
    public ValueTask<SmallBodyObservingResult> ObservePinnedAsync(DateTimeOffset instant, SmallBodyTimeBundle? timeBundle,
        CancellationToken cancellationToken, SmallBodyImageProjection? projection = null, HorizonObstructionEvaluator? horizon = null,
        RefractionOptions? refraction = null)
    {
        var utc = instant.ToUniversalTime();
        return QueryAsync(new(utc, utc), TimeSpan.FromMinutes(10), timeBundle, resolveTime: false, horizon, refraction, projection,
            cancellationToken);
    }

    public async ValueTask<SmallBodyEvaluationResult> ReplayExactAsync(SmallBodyPositionRequest historical,
        SmallBodyPositionProvenance pin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(historical);
        ArgumentNullException.ThrowIfNull(pin);
        var snapshot = await snapshots.ReadExactAsync(pin.ManifestSha256, cancellationToken).ConfigureAwait(false);
        if (snapshot.Snapshot is null)
            return new(null, SmallBodyEvaluationUnavailableReason.SnapshotMismatch);

        var bundle = await timeData.ResolveExactAsync(pin, cancellationToken).ConfigureAwait(false);
        return SmallBodyPositionEvaluator.RecomputeExact(snapshot.Snapshot, historical with { TimeBundle = bundle }, pin);
    }

    private async ValueTask<SmallBodyObservingResult> QueryAsync(OrbitalUtcInterval interval, TimeSpan step, SmallBodyTimeBundle? bundle,
        bool resolveTime, HorizonObstructionEvaluator? horizon, RefractionOptions? refraction, SmallBodyImageProjection? projection,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var binding = SmallBodyOptions.Bind(locations.Active);
        if (!settings.Enabled || settings.Watchlist.Count == 0 || binding is null)
            return new(SmallBodyObservingState.Unconfigured, []);

        ArgumentNullException.ThrowIfNull(interval);
        var duration = interval.EndUtc - interval.StartUtc;
        if (interval.StartUtc.Offset != TimeSpan.Zero || interval.EndUtc.Offset != TimeSpan.Zero ||
            duration < TimeSpan.Zero || duration > MaximumWindow || step <= TimeSpan.Zero ||
            Math.Ceiling(duration.Ticks / (double)step.Ticks) >= MaximumSamples)
            throw new ArgumentOutOfRangeException(nameof(interval), "The observing window or sample count exceeds its bound.");

        var read = await snapshots.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (read.Snapshot is not { } snapshot)
            return new(SmallBodyObservingState.Unavailable, [], read.Reason);
        if (snapshot.Manifest.ObserverBinding != binding)
            return new(SmallBodyObservingState.ObserverMismatch, []);

        if (resolveTime)
            bundle = await timeData.ResolveAsync(interval, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var samples = ImmutableArray.CreateBuilder<SmallBodyObservingSample>();
        var best = SmallBodyObservingState.Unavailable;
        for (var utc = interval.StartUtc; ; utc = interval.EndUtc - utc <= step ? interval.EndUtc : utc + step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bodies = ImmutableArray.CreateBuilder<SmallBodyObservation>(settings.Watchlist.Count);
            foreach (var target in settings.Watchlist)
            {
                var result = SmallBodyPositionEvaluator.Evaluate(snapshot, new(target.SpkId, binding, utc, now, settings.MaximumFreshAge,
                    SmallBodyPredictionUse.Planning, bundle, projection, horizon, refraction));
                var state = result.Position is { Freshness: SmallBodyFreshness.Fresh } ? SmallBodyObservingState.Available :
                    result.Position is not null || result.Reason == SmallBodyEvaluationUnavailableReason.Expired
                        ? SmallBodyObservingState.Stale : SmallBodyObservingState.Unavailable;
                bodies.Add(new(target.SpkId, state, result.Position, result.Reason));
                if (state > best)
                    best = state;
            }
            samples.Add(new(utc, bodies.MoveToImmutable()));
            if (utc == interval.EndUtc)
                break;
        }
        return new(best, samples.ToImmutable());
    }
}
