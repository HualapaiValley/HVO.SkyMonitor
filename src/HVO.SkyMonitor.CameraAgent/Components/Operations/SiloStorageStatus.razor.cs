using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SiloStorageStatus : SiteTimeComponent, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private CameraAgentSiloOperationsStatus? _status;
    private OperatorUiResult<CameraAgentSiloStorageForecast>? _forecast;
    private int _loadVersion;

    [Parameter] public bool Compact { get; set; }
    [Parameter] public DateTimeOffset RefreshUtc { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        var loadVersion = ++_loadVersion;
        if (SiteServices.GetService<SiloOperatorUiService>() is { } silo)
        {
            var token = _lifetime.Token;
            var status = await silo.ReadStatusAsync();
            if (token.IsCancellationRequested || loadVersion != _loadVersion) return;
            _status = status;
            if (Compact || status is null) return;
            _forecast = null;
            try
            {
                var loaded = await silo.ReadStorageForecastAsync(token);
                if (!token.IsCancellationRequested && loadVersion == _loadVersion)
                    _forecast = loaded;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private static string Bytes(long? bytes) => bytes is { } known ? OperationsPage.FormatBytes(known) : "Unavailable";

    private static string ThresholdBytes(decimal? bytes) =>
        bytes is { } known ? known.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " B" : "Unavailable";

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
