namespace HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;

/// <summary>Startup import and optional Observatory display settings for operator-supplied meteor-shower data.</summary>
public sealed class MeteorShowerOptions
{
    public const string Section = "CameraAgent:MeteorShowers";

    public bool Enabled { get; init; }
    public bool IncludeWorking { get; init; }
    public string? SnapshotPath { get; init; }
    public string? SnapshotSha256 { get; init; }
}
