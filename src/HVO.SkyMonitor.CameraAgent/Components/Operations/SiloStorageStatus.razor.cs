using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SiloStorageStatus : ComponentBase
{
    private CameraAgentSiloOperationsStatus? _status;

    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Parameter] public bool Compact { get; set; }
    [Parameter] public DateTimeOffset RefreshUtc { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        if (Services.GetService<SiloOperatorUiService>() is { } silo)
            _status = await silo.ReadStatusAsync();
    }

    private static string Bytes(long? bytes) => bytes is { } known ? OperationsPage.FormatBytes(known) : "Unavailable";

    private static string ProfileLabel(string profile) => profile switch
    {
        "local-with-archive" => "Local Silo with replication",
        "local-with-archive-reads" => "Local Silo with archive reads",
        _ => "Local-only Silo"
    };

    internal static string StateLabel(string value) => value switch
    {
        "silo-ready" => "Ready",
        "silo-initializing" => "Initializing",
        "policy-expired" => "Expired by policy",
        "transfer-ready" => "Ready to transfer",
        "verified" => "Verified",
        _ => OperationsPage.SplitWords(value.Replace('-', ' '))
    };
}
