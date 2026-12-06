using System.Globalization;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class MeteorShowerSources
{
    [Parameter, EditorRequired] public MeteorShowerSnapshot Snapshot { get; set; } = default!;
    [Parameter, EditorRequired] public DateTimeOffset AtUtc { get; set; }

    internal static string Utc(DateTimeOffset utc) =>
        utc.ToUniversalTime().ToString("dd MMM yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private string Validity(MeteorShowerActivitySource source) =>
        AtUtc >= source.ValidUntilUtc ? "Expired" : AtUtc < source.ValidFromUtc ? "Not yet valid" : "Valid";
}
