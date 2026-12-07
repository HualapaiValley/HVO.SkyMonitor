using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

internal static class SpaceTrackGpSource
{
    internal const string ProviderKey = OrbitalContract.SpaceTrackGpProvider;
    internal const string DatasetKey = OrbitalContract.SpaceTrackGpDataset;
    internal const string RequestedPopulation = "space-track:gp:on-orbit-epoch-newer-than-10-days";
    internal const string UnderlyingLineage = "US Space Force / Space-Track";
    internal const string TermsReference = "Space-Track User Agreement and API Use Guidelines; individual operator use only; no redistribution.";
    internal const string HttpClientName = "orbital-elements-space-track";
    internal const string IdentityVariable = "HVO_SPACE_TRACK_IDENTITY";
    internal const string PasswordVariable = "HVO_SPACE_TRACK_PASSWORD";

    internal static readonly TimeSpan MinimumAttemptInterval = TimeSpan.FromHours(1);
    internal static Uri LoginUri { get; } = new("https://www.space-track.org/ajaxauth/login");
    internal static Uri RequestUri { get; } = new(OrbitalContract.SpaceTrackGpCsvSource);
    internal static Uri TermsUri { get; } = new("https://www.space-track.org/documentation");
}
