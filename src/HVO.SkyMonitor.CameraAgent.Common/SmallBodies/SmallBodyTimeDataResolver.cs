using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public interface ISmallBodyTimeDataResolver
{
    ValueTask<SmallBodyTimeBundle?> ResolveAsync(OrbitalUtcInterval interval, CancellationToken cancellationToken);

    /// <summary>Returns the best previously verified in-memory pair for capture presentation.</summary>
    SmallBodyTimeBundle? GetCached(OrbitalUtcInterval interval) => null;

    ValueTask<SmallBodyTimeBundle?> ResolveExactAsync(SmallBodyPositionProvenance pin, CancellationToken cancellationToken);
}

/// <summary>Resolves local verified time bytes independently of satellite scheduling and feature configuration.</summary>
internal sealed class SmallBodyTimeDataResolver(CameraAgentManagedTimeDataStore managed, IOptions<SmallBodyOptions> options,
    string bundledDirectory) : ISmallBodyTimeDataResolver
{
    private SmallBodyTimeBundle[] _cached = [];

    public async ValueTask<SmallBodyTimeBundle?> ResolveAsync(OrbitalUtcInterval interval, CancellationToken cancellationToken)
    {
        var local = await ReadLocalAsync(cancellationToken).ConfigureAwait(false);
        var ordered = local.OrderByDescending(bundle => CameraAgentPinnedOrbitalTimeSource.PlanningCoverageEnd(bundle.Data)).ToArray();
        Volatile.Write(ref _cached, ordered);
        return Select(interval, ordered);
    }

    public SmallBodyTimeBundle? GetCached(OrbitalUtcInterval interval) => Select(interval, Volatile.Read(ref _cached));

    private static SmallBodyTimeBundle? Select(OrbitalUtcInterval interval, SmallBodyTimeBundle[] ordered)
    {
        foreach (var bundle in ordered)
            if (CameraAgentPinnedOrbitalTimeSource.Covers(bundle.Data, interval))
                return bundle;
        return ordered.Length == 0 ? null : ordered[0];
    }

    public async ValueTask<SmallBodyTimeBundle?> ResolveExactAsync(SmallBodyPositionProvenance pin, CancellationToken cancellationToken)
    {
        if (!SmallBodySnapshotStore.IsHash(pin.EarthOrientationSha256) || !SmallBodySnapshotStore.IsHash(pin.LeapSecondsSha256) ||
            pin.TimeDataBundleId != BundleId(pin.EarthOrientationSha256!, pin.LeapSecondsSha256))
            return null;

        var local = await ReadLocalAsync(cancellationToken).ConfigureAwait(false);
        var exact = local.FirstOrDefault(Matches);
        if (exact is not null || options.Value.TimeDataArchiveDirectory is not { } archive)
            return exact;

        var stored = await ReadBundleAsync(Path.Combine(archive, pin.TimeDataBundleId),
            CameraAgentManagedTimeDataStore.ProvenanceSchema, cancellationToken).ConfigureAwait(false);
        return stored is not null && Matches(stored) ? stored : null;

        bool Matches(SmallBodyTimeBundle bundle) => bundle.Data.EarthOrientationSha256 == pin.EarthOrientationSha256 &&
            bundle.Data.LeapSecondsSha256 == pin.LeapSecondsSha256 && bundle.Id == pin.TimeDataBundleId;
    }

    private async ValueTask<List<SmallBodyTimeBundle>> ReadLocalAsync(CancellationToken cancellationToken)
    {
        var bundles = new List<SmallBodyTimeBundle>(3);
        await AddAsync(bundledDirectory, CameraAgentPinnedOrbitalTimeSource.ProvenanceSchema).ConfigureAwait(false);
        CameraAgentManagedTimePointer? current;
        try
        {
            current = await managed.ReadPointerAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return bundles;
        }
        if (current is not null)
        {
            await AddAsync(managed.PairDirectory(current.Pair), CameraAgentManagedTimeDataStore.ProvenanceSchema).ConfigureAwait(false);
            if (current.Previous is { } previous)
                await AddAsync(managed.PairDirectory(previous), CameraAgentManagedTimeDataStore.ProvenanceSchema).ConfigureAwait(false);
        }
        return bundles;

        async ValueTask AddAsync(string directory, string schema)
        {
            var bundle = await ReadBundleAsync(directory, schema, cancellationToken).ConfigureAwait(false);
            if (bundle is not null)
                bundles.Add(bundle);
        }
    }

    private static async ValueTask<SmallBodyTimeBundle?> ReadBundleAsync(string directory, string schema, CancellationToken cancellationToken)
    {
        var verified = await CameraAgentPinnedOrbitalTimeSource.ReadProvenancedAsync(directory, schema, cancellationToken).ConfigureAwait(false);
        return verified?.Data.EarthOrientationSha256 is { } eop
            ? new(BundleId(eop, verified.Data.LeapSecondsSha256), verified.Data) : null;
    }

    private static string BundleId(string earthOrientation, string leapSeconds) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(earthOrientation + leapSeconds)));
}
