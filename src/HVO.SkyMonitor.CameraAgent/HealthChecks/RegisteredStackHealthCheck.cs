using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.SkyMonitor.CameraAgent.HealthChecks;

/// <summary>Reports operator actions required by a registered-stack profile.</summary>
internal sealed class RegisteredStackHealthCheck(RegisteredStackStatusReader statusReader) : IHealthCheck
{
    internal const string HistoryRevisionNumberKey = "CatalogHistoryRevisionNumber";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The anonymous health boundary never discloses persistence exceptions.")]
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        RegisteredStackStatus? status;
        try
        {
            status = await statusReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HealthCheckResult.Degraded("Registered stack status is unavailable.");
        }

        var notices = new List<string>();
        var data = new Dictionary<string, object>();
        if (status?.IncompatibleGraphRevisionId is { } revision)
        {
            notices.Add("The active named processing graph is incompatible with centered registered stacking. In Operations → Pipeline, select configured-basic or activate a compatible graph to resume live capture.");
            data["IncompatibleGraphRevisionId"] = revision;
        }

        if (status is { ScheduleCatalogPinMismatch: true })
        {
            notices.Add("The active capture schedule pins a different star catalog. Per-exposure astrometry may fall back to relative registration or a single exposure.");
            var action = status.CatalogRecoveryIsRollback ? "Review rollback" : "Review apply";
            if (status.CatalogDraftRevisionId is { } draft)
            {
                notices.Add($"In Operations → Schedule, choose {action} for the pending draft that pins the installed catalog.");
                data["CatalogDraftRevisionId"] = draft;
            }
            else if (status.HasEquipmentCompatibleScheduleDraft)
            {
                notices.Add("In Operations → Schedule, reconcile the pending draft with the installed catalog before activating it, or restore the catalog pinned by the active schedule.");
            }
            else if (status.CatalogHistoryRevisionNumber is { } historyRevisionNumber)
            {
                notices.Add($"In Operations → Schedule → Revision history, choose {action} for the revision that pins the installed catalog.");
                // The detailed anonymous health response omits this check's data.
                data[HistoryRevisionNumberKey] = historyRevisionNumber;
            }
            else
            {
                notices.Add("In Operations → Schedule, save an edited profile that pins the installed catalog and preserves the active rig equipment. To keep the active schedule, run hvo-sky-install catalog rollback if its catalog is the previous selection, or use catalog select to restore its version.");
            }
        }

        if (status?.CatalogGraphRevisionId is { } graphRevision)
        {
            var timing = status.ScheduleCatalogPinMismatch ? "After the schedule uses the installed catalog, in" : "In";
            notices.Add($"The active named processing graph does not pin the installed star catalog. {timing} Operations → Pipeline, select the refreshed configured-basic revision or activate a matching named graph.");
            data["CatalogGraphRevisionId"] = graphRevision;
        }

        return notices.Count > 0
            ? HealthCheckResult.Degraded(string.Join(" ", notices), data: data)
            : HealthCheckResult.Healthy("The active capture profile requires no registered stack graph or catalog reconciliation.");
    }
}
