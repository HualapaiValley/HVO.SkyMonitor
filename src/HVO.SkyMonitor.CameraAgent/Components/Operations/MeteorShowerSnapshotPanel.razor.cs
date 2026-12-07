using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class MeteorShowerSnapshotPanel
{
    [Inject] private MeteorShowerSnapshotStore Store { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    private MeteorShowerSnapshotStatus _status = default!;
    private DateTimeOffset _atUtc;

    private string StatusLabel => _status switch
    {
        { Active.Snapshot: not null, ImportFailure: not null } => "Last known good",
        { Active.Snapshot: not null } => "Verified",
        { Active.UnavailableReason: MeteorShowerSnapshotUnavailableReason.Absent, ImportFailure: null } => "Unconfigured",
        _ => "Unavailable"
    };

    protected override void OnInitialized()
    {
        _status = Store.Status;
        _atUtc = Clock.GetUtcNow();
    }
}
