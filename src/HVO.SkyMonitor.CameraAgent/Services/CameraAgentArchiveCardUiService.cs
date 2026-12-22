using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal sealed record CameraAgentArchiveCardLinks(
    Guid? ExecutionId,
    string RunUnavailableReason,
    IReadOnlyList<Guid> CandidateIds,
    bool CandidateLinksAvailable,
    CenteredViewArchiveBase? Centered = null,
    bool CenteredUnavailable = false);

internal interface ICameraAgentArchiveCardUiService
{
    ValueTask<OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>> GetLinksAsync(
        IReadOnlyList<Guid> captureIds, IReadOnlySet<Guid> centeredCaptureIds, CancellationToken cancellationToken);
}

/// <summary>Reads both kinds of card links once per page, with independent availability.</summary>
internal sealed class CameraAgentArchiveCardUiService(
    IProcessingGraphOperations processing,
    ITransientRuntimeManagement transients,
    AuthenticationStateProvider authentication,
    IAuthorizationService authorization,
    ILogger<CameraAgentArchiveCardUiService> logger,
    ICenteredViewLookup? centered = null) : ICameraAgentArchiveCardUiService
{
    public async ValueTask<OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>> GetLinksAsync(
        IReadOnlyList<Guid> captureIds, IReadOnlySet<Guid> centeredCaptureIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();
        var runs = await ReadAsync(processing.ReadLiveExecutionIdsAsync, captureIds, cancellationToken).ConfigureAwait(false);
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();
        var candidates = await ReadAsync(transients.ReadCaptureCandidateIdsAsync, captureIds, cancellationToken).ConfigureAwait(false);
        var eligible = centered is null ? [] : captureIds.Where(centeredCaptureIds.Contains).Distinct().ToArray();
        var archives = eligible.Length == 0 ? null :
            await ReadAsync(centered!.ReadArchiveBatchAsync, eligible, cancellationToken).ConfigureAwait(false);
        var links = new Dictionary<Guid, CameraAgentArchiveCardLinks>();
        foreach (var captureId in captureIds)
        {
            var (view, unavailable) = ((CenteredViewArchiveBase?)null, false);
            if (centered is not null && centeredCaptureIds.Contains(captureId))
            {
                // A failed batch may contain one bad row. Preserve other cards via the isolated read path.
                (view, unavailable) = await ReadCenteredAsync(centered, archives, captureId, cancellationToken)
                    .ConfigureAwait(false);
            }
            var run = runs?.GetValueOrDefault(captureId);
            links[captureId] = new(
                run == Guid.Empty ? null : run,
                runs is not null && run == Guid.Empty
                    ? "No live pipeline run was recorded for this capture."
                    : "The pipeline run identity is unavailable.",
                candidates?[captureId].Where(static id => id != Guid.Empty).Distinct().Order().ToArray() ?? [],
                candidates is not null, view, unavailable);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Revocation during the last read must withhold the entire page, including the original capture facts.
        if (!await IsAuthorizedAsync().ConfigureAwait(false)) return Denied();

        return OperatorUiResult<IReadOnlyDictionary<Guid, CameraAgentArchiveCardLinks>>.Success(links);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed archive lookup withholds only this capture's product. The page still checks authorization.")]
    private async ValueTask<(CenteredViewArchiveBase? View, bool Unavailable)> ReadCenteredAsync(
        ICenteredViewLookup lookup, ILookup<Guid, CenteredViewArchiveBase>? archives, Guid captureId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var retained = archives is null
                ? await lookup.ReadArchiveAsync(captureId, cancellationToken).ConfigureAwait(false)
                : archives[captureId];
            return (SelectCentered(retained, captureId), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read the centered archive for capture {CaptureId}. Its Gallery preview is unavailable.", captureId);
            return (null, true);
        }
    }

    private static CenteredViewArchiveBase? SelectCentered(IEnumerable<CenteredViewArchiveBase> retained, Guid captureId) =>
        retained.Where(entry => entry.Base.Definition.Reference.Capture.CaptureId == captureId &&
                entry.Base.Definition.RecomputedFromBaseId is null)
            .OrderByDescending(static entry => entry.Base.Definition.Kind == CenteredViewKind.Stack)
            .FirstOrDefault();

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
