using System.Collections.Immutable;
using HVO.SkyMonitor.Astronomy.SmallBodies;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public interface ISmallBodyAcquisitionClient
{
    ValueTask<SmallBodyAcquisitionResult> AcquireAsync(SmallBodyWatchTarget target, SmallBodyObserverBinding observer,
        DateTimeOffset startUtc, CancellationToken cancellationToken);
}

public enum SmallBodyAcquisitionFailure
{
    Disabled, HttpFailure, Timeout, UntrustedResponse, PayloadTooLarge, MalformedResponse, UnsupportedApiVersion,
    NoMatchingDesignation, AmbiguousDesignation, ObserverMismatch, SolutionMetadataMismatch, CloseApproachUnsupported,
    InterpolationBoundExceeded
}

public sealed record SmallBodyAcquisitionResult(SmallBodyEphemerisSeries? Series,
    ImmutableArray<SmallBodyRawResponse> Sources, SmallBodyAcquisitionFailure? Failure = null, int? HttpStatus = null,
    DateTimeOffset? RetryAfterUtc = null);

/// <summary>Locally retained source bytes. Only the descriptor belongs in the operator-facing manifest.</summary>
public sealed record SmallBodyRawResponse(SmallBodyRawSource Descriptor, ReadOnlyMemory<byte> WireBytes);
