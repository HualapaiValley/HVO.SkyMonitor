using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal sealed record CameraAgentArchiveCardLinks(
    Guid? ExecutionId,
    string RunUnavailableReason,
    IReadOnlyList<Guid> CandidateIds,
    bool CandidateLinksAvailable);

internal interface ICameraAgentArchiveCardUiService
{
    ValueTask<OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>> GetLinksAsync(
        IReadOnlyList<Guid> captureIds, CancellationToken cancellationToken);
}

/// <summary>Reads both kinds of card links once per page, with independent availability.</summary>
internal sealed class CameraAgentArchiveCardUiService(
    IProcessingGraphOperations processing,
    ITransientRuntimeManagement transients,
    AuthenticationStateProvider authentication,
    IAuthorizationService authorization,
    ILogger<CameraAgentArchiveCardUiService> logger) : ICameraAgentArchiveCardUiService
{
    public async ValueTask<OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>> GetLinksAsync(
        IReadOnlyList<Guid> captureIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();
        var runs = await ReadAsync(processing.ReadLiveExecutionIdsAsync, captureIds, cancellationToken).ConfigureAwait(false);
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();
        var candidates = await ReadAsync(transients.ReadCaptureCandidateIdsAsync, captureIds, cancellationToken).ConfigureAwait(false);
        // Revocation during the last read must withhold the entire page, including the original capture facts.
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();

        var links = new Dictionary<Guid, CameraAgentArchiveCardLinks>();
        foreach (var captureId in captureIds)
        {
            var run = runs?.GetValueOrDefault(captureId);
            links[captureId] = new(
                run == Guid.Empty ? null : run,
                runs is not null && run == Guid.Empty
                    ? "No live pipeline run was recorded for this capture."
                    : "The pipeline run identity is unavailable.",
                candidates?[captureId].Where(static id => id != Guid.Empty).Distinct().Order().ToArray() ?? [],
                candidates is not null);
        }
        return OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Success(links);
    }

    private async Task<bool> IsAuthorizedAsync()
    {
        var state = await authentication.GetAuthenticationStateAsync().ConfigureAwait(false);
        return (await authorization.AuthorizeAsync(state.User, resource: null,
            CameraAgentAuthorizationPolicyNames.OperationsReadV1).ConfigureAwait(false)).Succeeded;
    }

    private static OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>> Denied()
        => OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Failure(
            OperatorUiResultKind.Unauthorized, "Authorization is required.");

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Optional links degrade independently. The operator sees only fixed unavailable states.")]
    private async ValueTask<T?> ReadAsync<T>(
        Func<IReadOnlyList<Guid>, CancellationToken, ValueTask<T>> read,
        IReadOnlyList<Guid> captureIds, CancellationToken cancellationToken) where T : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await read(captureIds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "CameraAgent archive card {LinkType} read failed.", typeof(T).Name);
            return null;
        }
    }
}
