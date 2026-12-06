using System.Collections.Immutable;

namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

public enum MeteorShowerActivityMode
{
    IdentityRadiantOnly,
    AnnualActivity,
    AnnualForecastExpired,
    NoForecastForOccurrence
}

public enum MeteorShowerForecastDecision
{
    UnmatchedEdition,
    AmbiguousEdition,
    MismatchedEditionYear,
    EmptyEffectiveValidity,
    NotYetValid,
    Expired,
    Past,
    Superseded,
    OutsideWindow,
    Active,
    Upcoming
}

public sealed record MeteorShowerForecastEvaluation(MeteorShowerAnnualForecast Forecast, MeteorShowerForecastDecision Decision)
{
    public bool IsListed => Decision is MeteorShowerForecastDecision.Active or MeteorShowerForecastDecision.Upcoming;
}

/// <summary>Observing context for one shower with the selection decision for each stored forecast.</summary>
public sealed record MeteorShowerActivity(
    MeteorShowerRecord Shower,
    MeteorShowerActivityMode Mode,
    ImmutableArray<MeteorShowerForecastEvaluation> Forecasts)
{
    /// <summary>Returns a locally derived reference peak for a fallback mode, when sourced nominal activity supplies one.</summary>
    public DateTimeOffset? FindNominalPeakUtc(int utcYear) =>
        Mode == MeteorShowerActivityMode.AnnualActivity
            ? null : MeteorShowerSolarLongitudeEvaluator.FindNominalPeakUtc(Shower, utcYear);
}

public static class MeteorShowerOccurrenceEvaluator
{
    public static ImmutableArray<MeteorShowerActivity> Evaluate(
        MeteorShowerSnapshot snapshot, DateTimeOffset queryUtc, bool includeWorking = false, TimeSpan? lookahead = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var horizon = lookahead ?? TimeSpan.FromDays(30);
        ArgumentOutOfRangeException.ThrowIfLessThan(horizon, TimeSpan.Zero, nameof(lookahead));

        return [.. snapshot.Showers
            .Where(shower => shower.Status == MeteorShowerStatus.Established ||
                (includeWorking && shower.Status == MeteorShowerStatus.Working))
            .Select(shower => EvaluateShower(shower, snapshot.ActivitySources, queryUtc, horizon))];
    }

    internal static MeteorShowerActivity EvaluateShower(
        MeteorShowerRecord shower, ImmutableArray<MeteorShowerActivitySource>? sources,
        DateTimeOffset queryUtc, TimeSpan lookahead)
    {
        var editions = sources ?? [];
        var forecasts = shower.AnnualForecasts;
        var decisions = new MeteorShowerForecastDecision[forecasts.Length];
        var winners = new Dictionary<int, int>();
        for (var index = 0; index < forecasts.Length; index++)
        {
            var forecast = forecasts[index];
            if (RejectEdition(editions, forecast, queryUtc) is { } rejection)
            {
                decisions[index] = rejection;
                continue;
            }
            if (forecast.WindowEndUtc <= queryUtc)
            {
                decisions[index] = MeteorShowerForecastDecision.Past;
                continue;
            }

            decisions[index] = MeteorShowerForecastDecision.Superseded;
            if (!winners.TryGetValue(forecast.OccurrenceYear, out var winner) || HasPrecedence(forecast, forecasts[winner]))
            {
                winners[forecast.OccurrenceYear] = index;
            }
        }

        // Classify only the winning edition so a superseded forecast cannot reappear inside the lookahead.
        var hasListedForecast = false;
        foreach (var index in winners.Values)
        {
            var start = forecasts[index].WindowStartUtc;
            if (start <= queryUtc)
            {
                decisions[index] = MeteorShowerForecastDecision.Active;
                hasListedForecast = true;
            }
            else if (start - queryUtc < lookahead)
            {
                decisions[index] = MeteorShowerForecastDecision.Upcoming;
                hasListedForecast = true;
            }
            else
            {
                decisions[index] = MeteorShowerForecastDecision.OutsideWindow;
            }
        }

        var mode = InactiveMode(sources, queryUtc);
        if (hasListedForecast)
        {
            mode = MeteorShowerActivityMode.AnnualActivity;
        }

        return new(shower, mode, [.. forecasts.Select((forecast, index) => new MeteorShowerForecastEvaluation(forecast, decisions[index]))]);
    }

    private static MeteorShowerActivityMode InactiveMode(
        ImmutableArray<MeteorShowerActivitySource>? sources, DateTimeOffset queryUtc)
    {
        if (sources is null)
        {
            return MeteorShowerActivityMode.IdentityRadiantOnly;
        }
        return !sources.Value.IsDefaultOrEmpty && sources.Value.All(source => queryUtc >= source.ValidUntilUtc)
            ? MeteorShowerActivityMode.AnnualForecastExpired
            : MeteorShowerActivityMode.NoForecastForOccurrence;
    }

    private static MeteorShowerForecastDecision? RejectEdition(
        ImmutableArray<MeteorShowerActivitySource> sources, MeteorShowerAnnualForecast forecast, DateTimeOffset queryUtc)
    {
        MeteorShowerActivitySource? match = null;
        foreach (var source in sources)
        {
            if (source.EditionId != forecast.EditionId)
            {
                continue;
            }
            if (match is not null)
            {
                return MeteorShowerForecastDecision.AmbiguousEdition;
            }
            match = source;
        }

        if (match is null)
        {
            return MeteorShowerForecastDecision.UnmatchedEdition;
        }
        if (match.EditionYear != forecast.EditionYear)
        {
            return MeteorShowerForecastDecision.MismatchedEditionYear;
        }

        var start = forecast.ValidFromUtc > match.ValidFromUtc ? forecast.ValidFromUtc : match.ValidFromUtc;
        var end = forecast.ValidUntilUtc < match.ValidUntilUtc ? forecast.ValidUntilUtc : match.ValidUntilUtc;
        if (start >= end)
        {
            return MeteorShowerForecastDecision.EmptyEffectiveValidity;
        }
        if (queryUtc < start)
        {
            return MeteorShowerForecastDecision.NotYetValid;
        }
        return queryUtc >= end ? MeteorShowerForecastDecision.Expired : null;
    }

    private static bool HasPrecedence(MeteorShowerAnnualForecast candidate, MeteorShowerAnnualForecast current) =>
        candidate.EditionYear > current.EditionYear ||
        (candidate.EditionYear == current.EditionYear && StringComparer.Ordinal.Compare(candidate.EditionId, current.EditionId) > 0);
}
