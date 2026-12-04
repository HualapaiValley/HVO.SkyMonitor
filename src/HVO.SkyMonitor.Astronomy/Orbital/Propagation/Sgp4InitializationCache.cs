namespace HVO.SkyMonitor.Astronomy.Orbital.Propagation;

/// <summary>Shares successful, immutable SGP4 initializations within one snapshot and model generation.</summary>
internal sealed class Sgp4InitializationCache
{
    private readonly int capacity;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Sgp4ObjectPropagator> templates = new(StringComparer.Ordinal);
    private string? manifest;
    private OrbitalPredictionModelFacts? model;
    private long generation;

    internal Sgp4InitializationCache(int capacity = 20_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        this.capacity = capacity;
    }

    internal long Bind(string snapshotManifest, OrbitalPredictionModelFacts modelFacts)
    {
        lock (gate)
        {
            if (manifest != snapshotManifest || model != modelFacts)
            {
                templates.Clear();
                manifest = snapshotManifest;
                model = modelFacts;
                generation++;
            }
            return generation;
        }
    }

    internal Sgp4ObjectPropagator? Find(long boundGeneration, string recordSha256)
    {
        lock (gate)
            return generation == boundGeneration ? templates.GetValueOrDefault(recordSha256) : null;
    }

    internal void Retain(long boundGeneration, string recordSha256, Sgp4ObjectPropagator initialized)
    {
        // An older in-flight query can finish using its own template after rollover.
        lock (gate)
            if (generation == boundGeneration && templates.Count < capacity)
                templates.TryAdd(recordSha256, initialized);
    }
}
