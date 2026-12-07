using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>Opt-in, site-local JPL acquisition settings. The SPK ID is the durable watchlist identity.</summary>
public sealed class SmallBodyOptions : IValidatableObject
{
    public const string SectionName = "SmallBodies";
    public static TimeSpan ProviderFloor { get; } = TimeSpan.FromHours(6);
    private static TimeSpan MaximumRefreshDelay { get; } = TimeSpan.FromDays(7);

    public bool Enabled { get; set; }
    public bool NetworkEnabled { get; set; }
    public IReadOnlyList<SmallBodyWatchTarget> Watchlist { get; set; } = [];
    /// <summary>Default interval for direct refresh helpers. The host's Local Automation definition sets its periodic cadence.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromDays(1);
    public TimeSpan FailureBackoff { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public string? TimeDataArchiveDirectory { get; set; }
    public TimeSpan MaximumFreshAge { get; set; } = TimeSpan.FromDays(2);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsValidWatchlist(Watchlist))
            yield return new("Supply up to 32 distinct, valid JPL SPK IDs and optional lookup designations.", [nameof(Watchlist)]);
        if (RefreshInterval < ProviderFloor || RefreshInterval > MaximumRefreshDelay)
            yield return new("Refresh interval must be from six hours through seven days.", [nameof(RefreshInterval)]);
        if (FailureBackoff < ProviderFloor || FailureBackoff > MaximumRefreshDelay)
            yield return new("Failure backoff must be from six hours through seven days.", [nameof(FailureBackoff)]);
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromSeconds(30))
            yield return new("Request timeout must be positive and at most 30 seconds.", [nameof(RequestTimeout)]);
        if (TimeDataArchiveDirectory is { } archive && !Path.IsPathFullyQualified(archive))
            yield return new("The time-data archive requires an absolute path.", [nameof(TimeDataArchiveDirectory)]);
        if (MaximumFreshAge < ProviderFloor || MaximumFreshAge > TimeSpan.FromDays(14))
            yield return new("Maximum freshness age must be from six hours through 14 days.", [nameof(MaximumFreshAge)]);
    }

    internal static bool IsValidWatchlist(IReadOnlyList<SmallBodyWatchTarget>? targets) =>
        targets is not null && targets.Count <= SmallBodySnapshotJson.MaximumBodies &&
        targets.All(static target => target is not null && target.IsValid()) &&
        targets.Select(static target => target.SpkId).Distinct(StringComparer.Ordinal).Count() == targets.Count;

    internal static DateTimeOffset AddDelay(DateTimeOffset now, TimeSpan delay) =>
        now.ToUniversalTime().AddTicks(Math.Min(delay.Ticks, DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks));

    internal static DateTimeOffset? ClampRetryAfter(DateTimeOffset now, TimeSpan delay) =>
        delay <= TimeSpan.Zero ? null : AddDelay(now, delay > MaximumRefreshDelay ? MaximumRefreshDelay : delay);

    internal static SmallBodyObserverBinding? Bind(DeploymentLocationSnapshot? site)
        => site is { Version: > 0 and <= int.MaxValue }
            ? SmallBodySnapshotJson.BindObserver(new ObserverLocation(site.LatitudeDegrees, site.LongitudeDegrees, site.ElevationMeters),
                SmallBodyHeightDatum.AssumedEllipsoidal, site.LocationId, (int)site.Version)
            : null;
}

public sealed record SmallBodyWatchTarget
{
    public string SpkId { get; init; } = "";
    public string? Designation { get; init; }

    internal bool IsValid() => IsSpkId(SpkId) &&
        (Designation is null || (Designation.Length is > 0 and <= 128 &&
            Designation.Trim() == Designation && !Designation.Any(char.IsControl)));

    private static bool IsSpkId(string? value) => value is { Length: > 0 and <= 12 } &&
        value[0] != '0' && value.All(char.IsAsciiDigit);
}
