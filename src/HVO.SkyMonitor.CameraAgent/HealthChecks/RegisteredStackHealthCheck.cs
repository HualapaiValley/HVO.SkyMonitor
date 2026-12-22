using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.SkyMonitor.CameraAgent.HealthChecks;

/// <summary>Reports operator actions required by a registered-stack profile.</summary>
internal sealed class RegisteredStackHealthCheck(RegisteredStackStatusReader statusReader) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = await statusReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var notices = new List<string>();
        var data = new Dictionary<string, object>();
        if (status?.IncompatibleGraphRevisionId is { } revision)
        {
            notices.Add("The active named processing graph is incompatible with centered registered stacking. In Operations → Pipeline, select configured-basic or activate a compatible graph to resume live capture.");
            data["IncompatibleGraphRevisionId"] = revision;
        }

        if (status is { CatalogPinMismatch: true })
        {
            var message = "The active registered stack still pins the previous star catalog. Per-exposure astrometry may fall back to relative registration or a single exposure.";
            if (status.CatalogFileDraftRevisionId is { } draft)
            {
                notices.Add($"{message} In Operations → Schedule, review and apply the pending file draft to use the installed catalog.");
                data["CatalogFileDraftRevisionId"] = draft;
            }
            else
            {
                notices.Add($"{message} In Operations → Schedule, reconcile the pending profile with the installed catalog before activating it, or restore the previously pinned catalog.");
            }
        }

        return notices.Count > 0
            ? HealthCheckResult.Degraded(string.Join(" ", notices), data: data)
            : HealthCheckResult.Healthy("The active capture profile requires no registered stack graph or catalog reconciliation.");
    }
}
