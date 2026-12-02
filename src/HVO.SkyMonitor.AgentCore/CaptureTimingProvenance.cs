using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.AgentCore;

/// <summary>Basis of a module-supplied sensor timestamp or interval.</summary>
public enum CaptureSensorTimingBasis { Unknown, Estimated, Reported, Actual }

public enum CaptureClockSynchronization { NotSupplied, Unknown, Unsynchronized, Synchronized }

public sealed record CaptureExposureTiming(
    [property: JsonRequired] CaptureSensorTimingBasis Basis,
    DateTimeOffset? StartedUtc = null, DateTimeOffset? EndedUtc = null);

public sealed record CaptureReadoutTiming(
    [property: JsonRequired] CaptureSensorTimingBasis Basis, DateTimeOffset? CompletedUtc = null);

/// <summary>Clock evidence applicable to this capture, reported by the module or capture host.</summary>
public sealed record CaptureClockEvidence(
    [property: JsonRequired] string Source,
    [property: JsonRequired] CaptureClockSynchronization Synchronization,
    double? MaximumErrorSeconds = null, double? EstimatedErrorSeconds = null)
{
    // The raw descriptor and the prediction plan must hash the same representation of zero.
    public double? MaximumErrorSeconds
    {
        get;
        init => field = CanonicalizeZero(value);
    } = CanonicalizeZero(MaximumErrorSeconds);

    public double? EstimatedErrorSeconds
    {
        get;
        init => field = CanonicalizeZero(value);
    } = CanonicalizeZero(EstimatedErrorSeconds);

    private static double? CanonicalizeZero(double? seconds) => seconds == 0d ? 0d : seconds;
}

/// <summary>Optional evidence supplied with the frame, independent of command/status observations.</summary>
/// <remarks>An omitted member leaves its observation fallback in place. An explicit unknown sensor basis carries no timestamp.</remarks>
public sealed record CaptureTimingProvenance(
    [property: JsonRequired] string EvidenceReference,
    CaptureExposureTiming? Exposure = null, CaptureReadoutTiming? Readout = null, CaptureClockEvidence? Clock = null)
{
    public bool IsValidFor(CaptureTimingDescriptor timing)
    {
        ArgumentNullException.ThrowIfNull(timing);
        if (!IsText(EvidenceReference, 512) ||
            (Exposure is null && Readout is null && Clock is null))
            return false;

        if (Exposure is { } exposure && (!Enum.IsDefined(exposure.Basis) ||
            (exposure.Basis == CaptureSensorTimingBasis.Unknown
                ? exposure.StartedUtc.HasValue || exposure.EndedUtc.HasValue
                : !IsUtc(exposure.StartedUtc) || !IsUtc(exposure.EndedUtc) || exposure.StartedUtc > exposure.EndedUtc ||
                    !AtOrBeforeIngress(exposure.EndedUtc!.Value, timing))))
            return false;

        if (Readout is { } readout && (!Enum.IsDefined(readout.Basis) ||
            (readout.Basis == CaptureSensorTimingBasis.Unknown
                ? readout.CompletedUtc.HasValue
                : !IsUtc(readout.CompletedUtc) || readout.CompletedUtc < (Exposure?.EndedUtc ?? timing.ExposureEndedUtc) ||
                    !AtOrBeforeIngress(readout.CompletedUtc!.Value, timing))))
            return false;

        return Clock is not { } clock || (IsText(clock.Source, 128) &&
            Enum.IsDefined(clock.Synchronization) && IsError(clock.MaximumErrorSeconds) && IsError(clock.EstimatedErrorSeconds));
    }

    private static bool IsUtc(DateTimeOffset? value) => value is { } utc && utc != default && utc.Offset == TimeSpan.Zero;

    private static bool IsText(string? value, int maximumLength)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Any(char.IsControl);

    // The descriptor's ingress observation is stored at millisecond precision.
    private static bool AtOrBeforeIngress(DateTimeOffset instant, CaptureTimingDescriptor timing)
        => instant.ToUnixTimeMilliseconds() <= timing.DurableIngressUtc.ToUnixTimeMilliseconds();

    private static bool IsError(double? seconds) => seconds is null or >= 0 and <= 86400;
}
