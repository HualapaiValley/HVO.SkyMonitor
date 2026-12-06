using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static partial class CameraAgentSmallBodyOperationsEndpoints
{
    internal const string RoutePrefix = "/api/v1/operations/small-bodies";
    private const int MaximumCommandBytes = 32 * 1024;

    internal static void MapCameraAgentSmallBodyOperationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(RoutePrefix).WithTags("CameraAgent Small-Body Ephemerides");

        group.MapGet("/", (SmallBodyOperations operations, ILoggerFactory logs, CancellationToken token) =>
            SafelyAsync(async () => Results.Ok(await operations.GetStatusAsync(token).ConfigureAwait(false)), logs, token))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentSmallBodyStatus");
        group.MapGet("/watchlist", (SmallBodyOperations operations) => Results.Ok(operations.GetWatchlist()))
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentSmallBodyWatchlist");

        var commands = group.MapGroup(string.Empty)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance, new RequestSizeLimitAttribute(MaximumCommandBytes));

        commands.MapPut("/watchlist", (HttpContext context, WatchlistRequest body, SmallBodyOperations operations,
            ILoggerFactory logs, CancellationToken token) => ExecuteAsync(context, logs,
                actor => operations.ReplaceWatchlistAsync(body.ExpectedRevisionSha256, body.Targets, actor, token), token))
            .WithName("ReplaceCameraAgentSmallBodyWatchlist");
        commands.MapPost("/refresh", (HttpContext context, RefreshRequest body, SmallBodyOperations operations,
            ILoggerFactory logs, CancellationToken token) => ExecuteAsync(context, logs,
                actor => operations.QueueRefreshAsync(ReadKey(context), actor, body.Reason, token), token))
            .WithName("RefreshCameraAgentSmallBodies");
        commands.MapPost("/resume", (HttpContext context, ResumeRequest body, SmallBodyOperations operations,
            ILoggerFactory logs, CancellationToken token) => ExecuteAsync(context, logs,
                actor => operations.ResumeAsync(body.ExpectedHaltSinceUtc, actor, token), token))
            .WithName("ResumeCameraAgentSmallBodies");
    }

    private static string? ReadKey(HttpContext context) =>
        context.Request.Headers[CameraAgentOrbitalOperationsEndpoints.IdempotencyKeyHeader] is { Count: 1 } keys ? keys[0] : null;

    private static Task<IResult> ExecuteAsync(HttpContext context, ILoggerFactory logs,
        Func<string, ValueTask<SmallBodyCommandResult>> command, CancellationToken token)
    {
        if (!CameraAgentCredentialAccess.IsForgeryProtected(context))
            return Task.FromResult(Problem(StatusCodes.Status400BadRequest, "small-body.antiforgery-invalid"));
        if (CameraAgentCredentialAccess.GetOwnerId(context.User) is not { Length: > 0 } actor)
            return Task.FromResult(Problem(StatusCodes.Status403Forbidden, "small-body.owner-required"));

        return SafelyAsync(async () =>
        {
            var result = await command(actor).ConfigureAwait(false);
            return result.Disposition switch
            {
                SmallBodyCommandDisposition.Queued => Results.Accepted(RoutePrefix, result),
                SmallBodyCommandDisposition.Applied or SmallBodyCommandDisposition.Replayed => Results.Ok(result),
                SmallBodyCommandDisposition.Invalid => Problem(StatusCodes.Status400BadRequest, result.Reason),
                SmallBodyCommandDisposition.Conflict => Problem(StatusCodes.Status409Conflict, result.Reason, result.NextPermittedAttemptUtc),
                _ => Problem(StatusCodes.Status503ServiceUnavailable, result.Reason)
            };
        }, logs, token);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The authenticated operator boundary returns only bounded failure details.")]
    private static async Task<IResult> SafelyAsync(Func<Task<IResult>> action, ILoggerFactory logs, CancellationToken token)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            OperationFailed(logs.CreateLogger(typeof(CameraAgentSmallBodyOperationsEndpoints)), exception);
            return Problem(StatusCodes.Status503ServiceUnavailable, "small-body.operations-unavailable");
        }
    }

    private static IResult Problem(int statusCode, string reason, DateTimeOffset? next = null) =>
        Results.Problem(statusCode: statusCode, title: "Small-body operation could not be completed.",
            extensions: new Dictionary<string, object?> { ["reasonCode"] = reason, ["nextPermittedAttemptUtc"] = next });

    [LoggerMessage(EventId = 7793, Level = LogLevel.Warning, Message = "CameraAgent small-body operator request failed.")]
    private static partial void OperationFailed(ILogger logger, Exception exception);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record WatchlistRequest(string? ExpectedRevisionSha256, IReadOnlyList<SmallBodyWatchTarget>? Targets);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RefreshRequest(string? Reason);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ResumeRequest(DateTimeOffset? ExpectedHaltSinceUtc);

    private sealed class RequiredAntiforgeryMetadata : IAntiforgeryMetadata
    {
        internal static readonly RequiredAntiforgeryMetadata Instance = new();
        public bool RequiresValidation => true;
    }
}
