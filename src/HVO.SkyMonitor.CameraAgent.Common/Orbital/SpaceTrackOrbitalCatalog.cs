using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

/// <summary>The separately owned Space-Track ledger and its in-process planning reader.</summary>
internal sealed class SpaceTrackOrbitalCatalog : IDisposable
{
    public SpaceTrackOrbitalCatalog(CameraAgentHostOptions options, TimeProvider timeProvider, ILoggerFactory loggers)
    {
        var orbital = options.OrbitalElements;
        StaleAfter = TimeSpan.FromHours(orbital.StaleAfterHours);
        var configuration = orbital.SpaceTrack;
        if (!configuration.Enabled ||
            configuration.PrivateStoreDirectory is not { Length: > 0 } directory ||
            !Path.IsPathFullyQualified(directory) || string.IsNullOrWhiteSpace(options.RawIngressRoot))
        {
            return;
        }

        PhysicalRoot root;
        try
        {
            var captureRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RawIngressRoot));
            root = SqliteOrbitalElementsStore.OpenPrivateRoot(directory);
            var remainingLinks = 40;
            var physicalCaptureRoot = ResolveCaptureRoot(new DirectoryInfo(captureRoot), ref remainingLinks);
            if (Overlaps(root.Path, captureRoot) || Overlaps(root.Path, physicalCaptureRoot))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        Store = new SqliteOrbitalElementsStore(new OrbitalElementsStoreSettings(root.Path, SpaceTrackGpSource.MinimumAttemptInterval,
            orbital.MaximumRetainedSnapshots, TimeSpan.FromHours(orbital.MinimumRetentionHours), MaximumQuarantinedPayloads: 0)
        {
            SpaceTrack = true
        }, timeProvider, loggers.CreateLogger<SqliteOrbitalElementsStore>());
        Reader = new OrbitalSnapshotReader(Store, configured: true, loggers.CreateLogger<OrbitalSnapshotReader>(), timeProvider);
    }

    internal SqliteOrbitalElementsStore? Store { get; }
    internal OrbitalSnapshotReader? Reader { get; }
    internal TimeSpan StaleAfter { get; }

    public void Dispose() => Store?.Dispose();

    private static string ResolveCaptureRoot(DirectoryInfo directory, ref int remainingLinks)
    {
        if (directory.Parent is { } parent)
        {
            // Resolve ancestors first so a relative link target is interpreted from its physical parent.
            directory = new DirectoryInfo(Path.Combine(ResolveCaptureRoot(parent, ref remainingLinks), directory.Name));
        }
        if (directory.LinkTarget is null)
        {
            return directory.FullName;
        }
        if (remainingLinks-- == 0 || directory.ResolveLinkTarget(returnFinalTarget: false) is not DirectoryInfo target)
        {
            throw new IOException("The raw-ingress directory link could not be resolved.");
        }
        return ResolveCaptureRoot(target, ref remainingLinks);
    }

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
    private static readonly TimeSpan MaximumElementAge = TimeSpan.FromHours(OrbitalSelectionPolicy.DefaultStaleAbsoluteAgeHours);

    public async ValueTask<OrbitalSnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        if (catalog.Reader is not { } reader)
        {
            return await publicReader.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        }

        var privateResult = await reader.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publicResult = await publicReader.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (privateResult.Snapshot?.Manifest is not { MaximumEpochUtc: { } privateEpoch } privateManifest)
        {
            return publicResult;
        }

        // The store verifies that each active manifest has exactly one source for its provider.
        var retrieved = privateManifest.Sources[0].RetrievedUtc;
        var now = timeProvider.GetUtcNow();
        if (retrieved > now || now - retrieved > catalog.StaleAfter || now - privateEpoch > MaximumElementAge)
        {
            return publicResult;
        }

        var publicManifest = publicResult.Snapshot?.Manifest;
        return publicManifest is null ||
            (retrieved >= publicManifest.Sources[0].RetrievedUtc && privateEpoch >= publicManifest.MaximumEpochUtc)
            ? privateResult : publicResult;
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
