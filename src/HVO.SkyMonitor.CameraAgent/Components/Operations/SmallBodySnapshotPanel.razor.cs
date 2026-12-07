using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class SmallBodySnapshotPanel
{
    [Inject] private SmallBodyOperations Operations { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private IAuthorizationService Authorization { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    private SmallBodyRefreshStatus? _status;
    private string? _watchlistRevision;
    private string _targets = "";
    private string? _message;
    private bool _loading = true;
    private bool _busy;

    private bool CanRefresh => _status is { NetworkEnabled: true, ScheduleEnabled: true, WatchlistCount: > 0, ProviderHalt: null } &&
        _status.Reason is not (nameof(SmallBodyRefreshOutcome.Unconfigured) or nameof(SmallBodyRefreshOutcome.StorageUnavailable) or nameof(SmallBodyRefreshOutcome.Busy)) &&
        (_status.NextPermittedAttemptUtc is null || Clock.GetUtcNow() >= _status.NextPermittedAttemptUtc);

    protected override Task OnInitializedAsync() => ReadAsync();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A catalog read failure must stay inside this optional panel.")]
    private async Task ReadAsync()
    {
        try
        {
            _status = await Operations.GetStatusAsync(CancellationToken.None);
            var watchlist = Operations.GetWatchlist();
            _targets = string.Join('\n', watchlist.Targets.Select(static target => target.Designation is null
                ? target.SpkId : $"{target.SpkId} {target.Designation}"));
            _watchlistRevision = watchlist.RevisionSha256;
        }
        catch (Exception)
        {
            _status = null;
        }
        finally
        {
            _loading = false;
        }
    }

    private Task RefreshAsync() => ExecuteAsync(actor => Operations.QueueRefreshAsync(Guid.NewGuid().ToString("N"),
        actor, "Operator requested a small-body refresh from Software & Catalog.", CancellationToken.None));

    private Task ResumeAsync() => ExecuteAsync(actor =>
        Operations.ResumeAsync(_status?.ProviderHalt?.SinceUtc, actor, CancellationToken.None));

    private Task SaveAsync()
    {
        var watchlist = _targets.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line =>
            {
                var fields = line.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                return new SmallBodyWatchTarget { SpkId = fields[0], Designation = fields.Length == 2 ? fields[1] : null };
            }).ToArray();
        return ExecuteAsync(actor => Operations.ReplaceWatchlistAsync(_watchlistRevision, watchlist, actor, CancellationToken.None));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Optional catalog commands surface a fixed operator message on unexpected failure.")]
    private async Task ExecuteAsync(Func<string, ValueTask<SmallBodyCommandResult>> command)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var user = (await Authentication.GetAuthenticationStateAsync()).User;
            if (!(await Authorization.AuthorizeAsync(user, CameraAgentAuthorizationPolicyNames.OperationsMutateV1)).Succeeded ||
                CameraAgentCredentialAccess.GetOwnerId(user) is not { } actor)
            {
                _message = "Owner write access is required.";
                return;
            }

            var result = await command(actor);
            _message = result.Reason switch
            {
                "small-body.refresh-queued" => "Refresh queued in Local Automations.",
                "small-body.resumed" => "Provider refresh resumed. The next permitted attempt still applies.",
                "small-body.watchlist-saved" or "small-body.watchlist-current" => "Watchlist saved.",
                "small-body.invalid-watchlist" => "Use up to 32 distinct JPL SPK IDs and valid optional lookup designations.",
                "small-body.watchlist-changed" => "The watchlist changed. Reload status before saving your edits again.",
                "small-body.halt-changed" => "The halt changed. Reload status before resuming.",
                "small-body.provider-floor" => $"Refresh is permitted at {Utc(result.NextPermittedAttemptUtc)}.",
                _ => $"Small-body operation unavailable ({result.Reason})."
            };
            if (result.Disposition is SmallBodyCommandDisposition.Applied or SmallBodyCommandDisposition.Queued)
                await ReadAsync();
        }
        catch (Exception)
        {
            _message = "Small-body catalog operation is unavailable.";
        }
        finally
        {
            _busy = false;
        }
    }

    private static string StatusLabel(SmallBodyRefreshStatus status) =>
        !status.Enabled ? "Inactive" :
        status.ProviderHalt is not null ? "Halted" :
        !status.NetworkEnabled ? "Offline" :
        status.Reason == nameof(SmallBodyRefreshOutcome.StorageUnavailable) ? "Storage unavailable" :
        status.CandidateQuarantine is not null ? "Candidate quarantined" :
        status.ActiveSnapshot is null ? "No verified snapshot" :
        !status.ObserverBindingMatchesCurrentSite ? "Site mismatch" :
        status.PerObjectSummary.Any(static item => item.Freshness != SmallBodyFreshness.Fresh || item.LastErrorReason is not null)
            ? "Degraded" : "Verified";

    private static string SnapshotMessage(SmallBodySnapshotUnavailableReason? reason) => reason switch
    {
        SmallBodySnapshotUnavailableReason.IntegrityFailure => "The retained snapshot failed integrity verification.",
        SmallBodySnapshotUnavailableReason.StorageUnavailable => "Small-body snapshot storage is unavailable.",
        _ => "No verified local snapshot is available."
    };

    private static string Utc(DateTimeOffset? time) => time?.UtcDateTime.ToString("dd MMM yyyy HH:mm:ss 'UTC'",
        CultureInfo.InvariantCulture) ?? "—";
}
