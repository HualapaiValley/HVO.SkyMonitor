using HVO.SkyMonitor.CameraAgent.Common.Options;

namespace HVO.SkyMonitor.CameraAgent.Services;

public enum ScheduledPipelineProduct { TimeLapse, Keogram, StarTrail }

public sealed record ScheduledProductPin(ScheduledPipelineProduct Product, string? StillSourceNodeId = null)
{
    public string? NodeId => Product == ScheduledPipelineProduct.TimeLapse ? "$raw" : StillSourceNodeId;
}

/// <summary>Provides configured product sources for read-only pins on a processing graph.</summary>
public interface IScheduledProductPinProvider
{
    ValueTask<IReadOnlyList<ScheduledProductPin>> ReadAsync(CancellationToken cancellationToken);
}

internal static class ConfiguredScheduledProductPins
{
    public static IReadOnlyList<ScheduledProductPin> From(CameraAgentHostOptions? options)
    {
        var pins = new List<ScheduledProductPin>();
        if (options?.TimeLapses.Enabled == true)
            pins.Add(new(ScheduledPipelineProduct.TimeLapse));
        if (options?.NightlyProducts is { Enabled: true, SourceNodeId: { Length: > 0 } source })
        {
            pins.Add(new(ScheduledPipelineProduct.Keogram, source));
            pins.Add(new(ScheduledPipelineProduct.StarTrail, source));
        }
        return pins;
    }
}
