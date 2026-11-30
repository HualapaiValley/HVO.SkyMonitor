using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using Microsoft.AspNetCore.DataProtection;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class CameraAgentCausalSatelliteEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    internal static void MapCausalSatelliteEndpoints(this RouteGroupBuilder operations)
    {
        var group = operations.MapGroup("/transients/{candidateId:guid}/causal-satellite");
        group.MapGet("/assessments", (Guid candidateId, string? cursor, int? pageSize, ICausalSatelliteReviewService service,
            IDataProtectionProvider keys, CancellationToken token) =>
            PageAsync(candidateId, "assessments", cursor, keys, after => service.HistoryAsync(candidateId, after, pageSize, token)))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1);
        var detail = group.MapGroup("/assessments/{assessmentSha256}");
        detail.MapGet("", (Guid candidateId, string assessmentSha256, ICausalSatelliteReviewService service, CancellationToken token) =>
            RespondAsync(() => service.DetailAsync(candidateId, assessmentSha256, token)))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1);
        detail.MapGet("/corrections", (Guid candidateId, string assessmentSha256, string? cursor, int? pageSize,
            ICausalSatelliteReviewService service, IDataProtectionProvider keys, CancellationToken token) =>
            PageAsync(candidateId, assessmentSha256, cursor, keys, after => service.CorrectionsAsync(candidateId, assessmentSha256, after, pageSize, token)))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1);
        detail.MapPost("/corrections", (Guid candidateId, string assessmentSha256, CausalReviewDecision request,
            HttpContext context, ICausalSatelliteReviewService service, CancellationToken token) =>
            MutateAsync(context, actor => service.DecideAsync(candidateId, assessmentSha256, request, actor, token)))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(CameraAgentOperationsEndpoints.RequiredAntiforgeryMetadata.Instance);
        detail.MapPost("/reassessments", (Guid candidateId, string assessmentSha256, CausalReviewReassessment selection,
            HttpContext context, ICausalSatelliteReviewService service, CancellationToken token) =>
            MutateAsync(context, _ => service.ReassessAsync(candidateId, assessmentSha256, selection, token)))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(CameraAgentOperationsEndpoints.RequiredAntiforgeryMetadata.Instance);
    }

    private static async Task<IResult> MutateAsync<T>(HttpContext context, Func<string, ValueTask<T>> command)
    {
        if (!CameraAgentCredentialAccess.IsForgeryProtected(context))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A valid session antiforgery token is required.");
        var actor = CameraAgentCredentialAccess.GetOwnerId(context.User);
        if (string.IsNullOrWhiteSpace(actor)) return Results.Forbid();
        return await RespondAsync(() => command(actor)).ConfigureAwait(false);
    }

    private static async Task<IResult> PageAsync<T>(Guid candidateId, string scope, string? cursor, IDataProtectionProvider keys,
        Func<string?, ValueTask<CausalReviewPage<T>>> read)
    {
        // A scan boundary can belong to a sibling. Expose it only as an opaque, candidate- and collection-bound cursor.
        var protector = keys.CreateProtector("causal-satellite-review-page-v1", candidateId.ToString("N"), scope);
        string? after;
        try
        {
            if (cursor is { Length: > 1024 }) return Results.BadRequest();
            after = cursor is null ? null : protector.Unprotect(cursor);
        }
        catch (CryptographicException) { return Results.BadRequest(); }
        return await RespondAsync<CausalReviewPage<T>>(async () =>
        {
            var page = await read(after).ConfigureAwait(false);
            return page with { NextCursor = page.NextCursor is null ? null : protector.Protect(page.NextCursor) };
        }).ConfigureAwait(false);
    }

    private static async Task<IResult> RespondAsync<T>(Func<ValueTask<T>> read)
    {
        try { return Results.Json(await read().ConfigureAwait(false), Json); }
        catch (CausalReviewException error)
        {
            var status = error.Failure switch
            {
                CausalReviewFailure.Invalid => StatusCodes.Status400BadRequest,
                CausalReviewFailure.NotFound => StatusCodes.Status404NotFound,
                CausalReviewFailure.Conflict or CausalReviewFailure.Disabled => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status503ServiceUnavailable
            };
            return Results.Problem(statusCode: status, title: error.Message);
        }
    }
}
