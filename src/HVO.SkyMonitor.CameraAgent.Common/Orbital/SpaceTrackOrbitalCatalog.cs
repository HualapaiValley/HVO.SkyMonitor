using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

/// <summary>The separately owned Space-Track ledger and its in-process planning reader.</summary>
internal sealed class SpaceTrackOrbitalCatalog : IDisposable
{
    public SpaceTrackOrbitalCatalog(CameraAgentHostOptions options, TimeProvider timeProvider, ILoggerFactory loggers)
    {
        var orbital = options.OrbitalElements;
        var configuration = orbital.SpaceTrack;
        if (!configuration.Enabled ||
            configuration.PrivateStoreDirectory is not { Length: > 0 } directory ||
            !Path.IsPathFullyQualified(directory) || string.IsNullOrWhiteSpace(options.RawIngressRoot))
        {
            return;
        }

        string root, captureRoot;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            captureRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RawIngressRoot));
        }
        catch (ArgumentException)
        {
            return;
        }
        if (Overlaps(root, captureRoot))
        {
            return;
        }

        Store = new SqliteOrbitalElementsStore(new OrbitalElementsStoreSettings(root, SpaceTrackGpSource.MinimumAttemptInterval,
            orbital.MaximumRetainedSnapshots, TimeSpan.FromHours(orbital.MinimumRetentionHours), MaximumQuarantinedPayloads: 0)
        {
            SpaceTrack = true
        }, timeProvider, loggers.CreateLogger<SqliteOrbitalElementsStore>());
        Reader = new OrbitalSnapshotReader(Store, configured: true, loggers.CreateLogger<OrbitalSnapshotReader>(), timeProvider);
    }

    internal SqliteOrbitalElementsStore? Store { get; }
    internal OrbitalSnapshotReader? Reader { get; }

    public void Dispose() => Store?.Dispose();

    private static bool Overlaps(string first, string second) => Within(first, second) || Within(second, first);

    private static bool Within(string directory, string root)
    {
        var relative = Path.GetRelativePath(root, directory);
        return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }
}

/// <summary>Site-only planning may prefer fresh wide coverage; the capture and replay reader stays public GP.</summary>
internal sealed class SpaceTrackPlanningSnapshotReader(
    SpaceTrackOrbitalCatalog catalog,
    IOrbitalSnapshotReader publicReader,
    TimeProvider timeProvider) : IOrbitalSnapshotReader
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(OrbitalSelectionPolicy.DefaultStaleAbsoluteAgeHours);

    public async ValueTask<OrbitalSnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        if (catalog.Reader is { } reader)
        {
            var result = await reader.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (result.Snapshot?.Manifest.MaximumEpochUtc is { } newest &&
                timeProvider.GetUtcNow() - newest <= StaleAfter)
            {
                return result;
            }
        }
        return await publicReader.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<OrbitalSnapshotReadResult> ReadExactAsync(string snapshotSha256, CancellationToken cancellationToken)
    {
        var result = await publicReader.ReadExactAsync(snapshotSha256, cancellationToken).ConfigureAwait(false);
        if (catalog.Reader is not { } reader || result.Snapshot is not null ||
            result.UnavailableReason == OrbitalSnapshotUnavailableReason.InvalidIdentity)
        {
            return result;
        }

        var privateResult = await reader.ReadExactAsync(snapshotSha256, cancellationToken).ConfigureAwait(false);
        return privateResult.Snapshot is not null || result.UnavailableReason is OrbitalSnapshotUnavailableReason.UnknownIdentity
            or OrbitalSnapshotUnavailableReason.NoActiveSnapshot or OrbitalSnapshotUnavailableReason.NotConfigured
            ? privateResult : result;
    }
}
