using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("HVO.SkyMonitor.Processing")]
[assembly: InternalsVisibleTo("HVO.SkyMonitor.CameraAgent.Common")]
[assembly: InternalsVisibleTo("HVO.SkyMonitor.CameraAgent.Tests")]

namespace HVO.SkyMonitor.AgentCore;

// Compiled only in the disposable export. One serial trial per testhost.
internal sealed class RollingProbe(int frameBytes)
{
    internal static RollingProbe Current { get; set; } = new(0);

    public string Stage { get; set; } = "accept";
    public int Queried { get; set; }
    public int Materialized { get; set; }
    public long ManifestBytes { get; set; }
    public int Parsed { get; set; }
    public int Selected { get; set; }
    public int KeyedHits { get; set; }
    public int RetryChecks { get; set; }
    public int Reconciliations { get; set; }
    public Dictionary<string, double> Milliseconds { get; } = [];
    public List<Transfer> Transfers { get; } = [];
    public List<int> PutCapacities { get; } = [];
    public int DestinationArrays { get; private set; }
    public long CallbackBytes { get; private set; }
    public double CallbackMs { get; private set; }
    public int Callbacks { get; private set; }

    internal sealed record Transfer(string Stage, string Operation, string Sha256, long Bytes);

    internal static long Start() => Stopwatch.GetTimestamp();

    internal void End(string name, long start)
    {
        var stop = Start();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Milliseconds[name] = Milliseconds.GetValueOrDefault(name) + Stopwatch.GetElapsedTime(start, stop).TotalMilliseconds;
        Account(stop, before);
    }

    internal string Record(string operation, string digest, long length, int capacity = 0, bool destination = false)
    {
        var start = Start();
        var before = GC.GetAllocatedBytesForCurrentThread();
        if (length == frameBytes && length > 0)
        {
            Transfers.Add(new(Stage, operation, digest.ToUpperInvariant(), length));
            if (capacity > 0) PutCapacities.Add(capacity);
            if (destination) DestinationArrays++;
        }
        Account(start, before);
        return digest;
    }

    // Only synchronous callback bodies. No thread-local counter spans an await.
    private void Account(long start, long before)
    {
        Callbacks++;
        CallbackBytes += GC.GetAllocatedBytesForCurrentThread() - before;
        CallbackMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}
