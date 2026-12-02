using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

/// <summary>
/// The owner-only local automation contract. A command may only name a task kind and a trigger kind
/// the local registry publishes; nothing here accepts a command line, script, path, or URL.
/// </summary>
internal static class CameraAgentAutomationOperationsEndpoints
{
    internal static IEndpointRouteBuilder MapCameraAgentAutomationOperationsEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/operations/automations")
            .WithTags("CameraAgent Automations");

        group.MapGet("/", GetAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentAutomations")
            .Produces<LocalAutomationOperatorState>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        group.MapPost("/definitions", SaveAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("SaveCameraAgentAutomation")
            .Produces<LocalAutomationCommandResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        group.MapPost("/definitions/{definitionId}/removal", RemoveAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("RemoveCameraAgentAutomation")
            .Produces<LocalAutomationCommandResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        group.MapPost("/definitions/{definitionId}/backfill", BackfillAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("BackfillCameraAgentAutomation")
            .Produces<LocalAutomationCommandResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/definitions/{definitionId}/retry", RetryAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("RetryCameraAgentAutomation")
            .Produces<LocalAutomationCommandResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/definitions/{definitionId}/script-run-now", RunScriptNowAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("RunCameraAgentScriptNow");
        group.MapPost("/definitions/{definitionId}/script-stop", StopScriptAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("StopCameraAgentScriptRun");
        return endpoints;
    }

    private static Task<IResult> RunScriptNowAsync(HttpContext context, string definitionId,
        [FromBody] ScriptRunNowBody body, [FromServices] LocalAutomationScriptCommands commands,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (body.ExpectedVersion is not { } version)
            return Task.FromResult(Results.Problem(statusCode: 400, title: "The expected definition version is required."));
        return ExecuteAsync(context, loggerFactory, actor => commands.RunNowAsync(
            new(definitionId, version, ReadIdempotencyKey(context), actor, body.Reason ?? LocalAutomationScriptCommands.DefaultRunNowReason), cancellationToken), cancellationToken);
    }

    private static Task<IResult> StopScriptAsync(HttpContext context, string definitionId,
        [FromBody] ScriptStopBody body, [FromServices] LocalAutomationScriptCommands commands,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (body.ExpectedDefinitionVersion is not { } version || string.IsNullOrWhiteSpace(body.RunKey))
            return Task.FromResult(Results.Problem(statusCode: 400, title: "The run identity and its definition version are required."));
        return ExecuteAsync(context, loggerFactory, actor => commands.StopAsync(
            new(definitionId, body.RunKey, version, actor), cancellationToken), cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The authenticated operator boundary returns only fixed failure details.")]
    private static async Task<IResult> GetAsync(
        ILocalAutomationStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await store.GetStateAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            loggerFactory.CreateLogger(typeof(CameraAgentAutomationOperationsEndpoints))
                .LogWarning("CameraAgent local automation read failed ({FailureType}).", exception.GetType().Name);
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Local automation state is unavailable.");
        }
    }

    private static Task<IResult> SaveAsync(
        HttpContext context,
        [FromBody] AutomationSaveRequestBody body,
        ILocalAutomationStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.ExpectedVersion is not { } expectedVersion ||
            body.Enabled is not { } enabled ||
            body.TriggerInterval is not { } triggerInterval ||
            body.TaskKind is not { } taskKind ||
            body.TriggerKind is not { } triggerKind)
        {
            return Task.FromResult(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "The expected version, enablement, task kind, trigger kind, and interval are required."));
        }
        return ExecuteAsync(
            context,
            loggerFactory,
            actor => store.SaveAsync(
                new LocalAutomationSaveRequest(
                    body.DefinitionId ?? string.Empty,
                    body.Name ?? string.Empty,
                    enabled,
                    taskKind,
                    body.TaskTarget ?? string.Empty,
                    triggerKind,
                    triggerInterval,
                    expectedVersion,
                    ReadIdempotencyKey(context),
                    actor,
                    body.Reason,
                    body.SourceWindow),
                cancellationToken),
            cancellationToken);
    }

    private static Task<IResult> BackfillAsync(HttpContext context, string definitionId,
        [FromBody] AutomationBackfillRequestBody body, ILocalAutomationStore store,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.ExpectedVersion is not { } version || body.ReportDate is not { } date)
        {
            return Task.FromResult(Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "The reporting date and expected automation version are required."));
        }
        if (store is not ILocalAutomationOccurrenceStore occurrenceStore)
        {
            return Task.FromResult(Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Source-window preparation is unavailable."));
        }
        return ExecuteAsync(context, loggerFactory, actor => occurrenceStore.BackfillAsync(
            new(definitionId, date, body.HourStartUtc, version, ReadIdempotencyKey(context), actor,
                body.Reason ?? string.Empty), cancellationToken), cancellationToken);
    }

    private static Task<IResult> RetryAsync(HttpContext context, string definitionId,
        [FromBody] AutomationRetryRequestBody body, ILocalAutomationStore store,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.ExpectedVersion is not { } version || string.IsNullOrWhiteSpace(body.PreviousRunKey))
        {
            return Task.FromResult(Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "The previous run key and expected automation version are required."));
        }
        if (store is not ILocalAutomationOccurrenceStore occurrenceStore)
        {
            return Task.FromResult(Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Occurrence retry is unavailable."));
        }
        return ExecuteAsync(context, loggerFactory, actor => occurrenceStore.RetryAsync(
            new(definitionId, body.PreviousRunKey, version, ReadIdempotencyKey(context), actor,
                body.Reason ?? string.Empty), cancellationToken), cancellationToken);
    }

    private static Task<IResult> RemoveAsync(
        HttpContext context,
        string definitionId,
        [FromBody] AutomationRemovalRequestBody body,
        ILocalAutomationStore store,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.ExpectedVersion is not { } expectedVersion)
        {
            return Task.FromResult(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "The expected automation version is required."));
        }
        return ExecuteAsync(
            context,
            loggerFactory,
            actor => store.RemoveAsync(
                new LocalAutomationRemoveRequest(
                    definitionId,
                    expectedVersion,
                    ReadIdempotencyKey(context),
                    actor,
                    body.Reason),
                cancellationToken),
            cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The authenticated operator boundary returns only fixed failure details.")]
    private static async Task<IResult> ExecuteAsync(
        HttpContext context,
        ILoggerFactory loggerFactory,
        Func<string, ValueTask<LocalAutomationCommandResult>> command,
        CancellationToken cancellationToken)
    {
        var actor = CameraAgentCredentialAccess.GetOwnerId(context.User);
        if (string.IsNullOrWhiteSpace(actor))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "The automation command is not authorized.");
        }
        // Antiforgery middleware records validation; JSON handlers must enforce it before mutation.
        // The credential-aware helper preserves the existing owner ReadWrite API-key policy.
        if (!CameraAgentCredentialAccess.IsForgeryProtected(context))
        {
            loggerFactory.CreateLogger(typeof(CameraAgentAutomationOperationsEndpoints))
                .LogWarning(new EventId(7431, "AutomationAntiforgeryRejected"),
                    "CameraAgent automation command rejected: {ReasonCode}.", "automation.antiforgery-invalid");
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "The automation request is invalid.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["reasonCode"] = "automation.antiforgery-invalid"
                });
        }
        try
        {
            var result = await command(actor).ConfigureAwait(false);
            return result.Status switch
            {
                LocalAutomationCommandStatus.Invalid => Rejected(
                    StatusCodes.Status400BadRequest, "The automation command is invalid.", result),
                LocalAutomationCommandStatus.NotFound => Rejected(
                    StatusCodes.Status404NotFound, "The automation definition was not found.", result),
                LocalAutomationCommandStatus.Conflict => Rejected(
                    StatusCodes.Status409Conflict, "The automation command conflicts with durable state.", result),
                _ => Results.Ok(result)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            loggerFactory.CreateLogger(typeof(CameraAgentAutomationOperationsEndpoints))
                .LogWarning("CameraAgent local automation command failed ({FailureType}).", exception.GetType().Name);
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The automation command could not be completed.");
        }
    }

    private static string ReadIdempotencyKey(HttpContext context)
        => context.Request.Headers["Idempotency-Key"].ToString();

    /// <summary>Returns the rejection with its bounded reason code; neither carries operator content.</summary>
    private static IResult Rejected(int statusCode, string title, LocalAutomationCommandResult result)
        => Results.Problem(
            statusCode: statusCode,
            title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["reasonCode"] = result.ReasonCode,
                ["fieldPath"] = result.FieldPath
            });

    private sealed record AutomationSaveRequestBody(
        string? DefinitionId = null,
        string? Name = null,
        bool? Enabled = null,
        LocalAutomationTaskKind? TaskKind = null,
        string? TaskTarget = null,
        LocalAutomationTriggerKind? TriggerKind = null,
        int? TriggerInterval = null,
        long? ExpectedVersion = null,
        string? Reason = null,
        LocalAutomationSourceWindowPolicy? SourceWindow = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record AutomationBackfillRequestBody(
        DateOnly? ReportDate = null, DateTimeOffset? HourStartUtc = null,
        long? ExpectedVersion = null, string? Reason = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record AutomationRetryRequestBody(
        string? PreviousRunKey = null, long? ExpectedVersion = null, string? Reason = null);

    private sealed record AutomationRemovalRequestBody(
        long? ExpectedVersion = null,
        string? Reason = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ScriptRunNowBody(long? ExpectedVersion = null, string? Reason = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ScriptStopBody(string? RunKey = null, long? ExpectedDefinitionVersion = null);

    private sealed class RequiredAntiforgeryMetadata : IAntiforgeryMetadata
    {
        internal static RequiredAntiforgeryMetadata Instance { get; } = new();

        public bool RequiresValidation => true;
    }
}
