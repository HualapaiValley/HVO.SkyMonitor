using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal sealed class SiloOperatorUiService(AuthenticationStateProvider authentication, IAuthorizationService authorization,
    ICameraAgentSiloOperations operations, ICameraAgentSiloRetention retention, ICameraAgentSiloRestore restore)
{
    internal async ValueTask<CameraAgentSiloOperationsStatus?> ReadStatusAsync() =>
        await IsAuthorizedAsync(mutate: false).ConfigureAwait(false) ? operations.ReadStatus() : null;

    internal ValueTask<OperatorUiResult<CameraAgentSiloRetentionSettings>> ReadRetentionAsync(string? afterPin, CancellationToken token) =>
        ExecuteAsync(() => retention.ReadSettingsAsync(afterPin, token), requiresRetention: true);

    internal ValueTask<OperatorUiResult<CameraAgentSiloStorageForecast>> ReadStorageForecastAsync(CancellationToken token) =>
        ExecuteAsync(() => retention.ReadStorageForecastAsync(token), requiresRetention: true);

    internal ValueTask<OperatorUiResult<IReadOnlyList<CameraAgentSiloRetentionCandidate>>> PreviewPolicyAsync(
        CameraAgentSiloRetentionPreview request, CancellationToken token) =>
        ExecuteAsync(() => retention.PreviewAsync(request, token), requiresRetention: true);

    internal ValueTask<OperatorUiResult<bool>> SetPolicyAsync(CameraAgentSiloRetentionPolicy policy, CancellationToken token) =>
        ApplyAsync(() => retention.SetPolicyAsync(policy, token));

    internal ValueTask<OperatorUiResult<bool>> SetPinAsync(CameraAgentSiloPin pin, CancellationToken token) =>
        ApplyAsync(() => retention.SetPinAsync(pin, token));

    internal ValueTask<OperatorUiResult<CameraAgentSiloRestorePlan>> PlanRestoreAsync(CameraAgentSiloRestoreRequest request, CancellationToken token) =>
        ExecuteAsync(() => restore.PlanAsync(request, token), mutate: true);

    internal ValueTask<OperatorUiResult<CameraAgentSiloRestoreResult>> RestoreAsync(CameraAgentSiloRestoreBatch batch,
        Func<CameraAgentSiloRestoreProgress, ValueTask> reportProgress, CancellationToken token) =>
        ExecuteAsync(() => restore.ExecuteAsync(batch, reportProgress, token), mutate: true);

    private ValueTask<OperatorUiResult<bool>> ApplyAsync(Func<ValueTask> update) =>
        ExecuteAsync(async () =>
        {
            await update().ConfigureAwait(false);
            return true;
        }, mutate: true, requiresRetention: true);

    private async ValueTask<bool> IsAuthorizedAsync(bool mutate)
    {
        var principal = (await authentication.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        return (await authorization.AuthorizeAsync(principal, mutate ? CameraAgentAuthorizationPolicyNames.OperationsMutateV1 :
            CameraAgentAuthorizationPolicyNames.OperationsReadV1).ConfigureAwait(false)).Succeeded;
    }

    private async ValueTask<OperatorUiResult<T>> ExecuteAsync<T>(Func<ValueTask<T>> run, bool mutate = false, bool requiresRetention = false)
    {
        if (!await IsAuthorizedAsync(mutate).ConfigureAwait(false))
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unauthorized, "This action requires the local site owner.");
        if (requiresRetention && !retention.Ready)
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unavailable, "Silo retention is initializing.");
        try
        {
            return OperatorUiResult<T>.Success(await run().ConfigureAwait(false));
        }
        catch (ArgumentException exception) when (requiresRetention &&
            exception.ParamName == nameof(CameraAgentSiloRetentionPolicy.CaptureProfiles))
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Invalid, exception.Message);
        }
        catch (ArgumentException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Invalid, "Check the policy rules or exact Silo identifiers.");
        }
        catch (ReportingPeriodUnavailableException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unavailable, "The observing day is unavailable.");
        }
        catch (InvalidOperationException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Conflict, "The request conflicts with current Silo state. Refresh before retrying.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or SiloDataException or System.Data.Common.DbException or
            UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return OperatorUiResult<T>.Failure(OperatorUiResultKind.Unavailable, "Silo evidence is temporarily unavailable.");
        }
    }
}
