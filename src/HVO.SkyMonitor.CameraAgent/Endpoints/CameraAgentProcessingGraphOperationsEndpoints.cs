using System.Diagnostics.CodeAnalysis;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static partial class CameraAgentProcessingGraphOperationsEndpoints
{
    private const int MaximumGraphRequestBytes = 1024 * 1024;

    internal static IEndpointRouteBuilder MapCameraAgentProcessingGraphOperationsEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var graphs = endpoints.MapGroup("/api/v1/operations/processing-graphs")
            .WithTags("CameraAgent Processing Graphs");
        graphs.MapGet("/", GetRegistryAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingGraphRegistry");
        graphs.MapGet("/revisions/{revisionId}", ReadRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingGraphRevision")
            .Produces<ProcessingGraphRevisionDefinition>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        graphs.MapGet("/catalog", ReadCatalogAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingGraphCatalog")
            .Produces<ProcessingGraphCatalogResponse>();
        graphs.MapPost("/preview", PreviewRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumGraphRequestBytes))
            .WithName("PreviewCameraAgentProcessingGraphRevision")
            .Produces<ProcessingGraphPreviewResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        graphs.MapPost("/revisions", CreateRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance, new RequestSizeLimitAttribute(MaximumGraphRequestBytes))
            .WithName("CreateCameraAgentProcessingGraphRevision")
            .Produces<ProcessingGraphRevisionState>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        graphs.MapPost("/revisions/reference-astrometry", CreateReferenceAstrometryRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("CreateCameraAgentReferenceAstrometryRevision");
        graphs.MapPost("/revisions/{revisionId}/activate", ActivateRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("ActivateCameraAgentProcessingGraphRevision");
        graphs.MapPost("/revisions/{revisionId}/rollback", RollbackRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("RollbackCameraAgentProcessingGraphRevision");
        graphs.MapPost("/revisions/{revisionId}/validate", ValidateRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("ValidateCameraAgentProcessingGraphRevision");
        graphs.MapPost("/revisions/{revisionId}/retire", RetireRevisionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("RetireCameraAgentProcessingGraphRevision");
        graphs.MapGet("/executions", ReadExecutionsAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingExecutions");
        graphs.MapGet("/executions/{executionId:guid}", ReadExecutionAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingExecution");
        graphs.MapGet("/executions/{executionId:guid}/manifest", DownloadRunManifestAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("DownloadCameraAgentProcessingRunManifest")
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        graphs.MapMethods(
                "/executions/{executionId:guid}/outputs/{artifactId:guid}/content",
                [HttpMethods.Get, HttpMethods.Head],
                WriteReplayOutputContentAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentProcessingExecutionOutputContent")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status206PartialContent)
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone)
            .Produces(StatusCodes.Status416RangeNotSatisfiable)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        graphs.MapPost("/replays", SubmitReplayAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("SubmitCameraAgentProcessingReplay");
        graphs.MapPost("/executions/{executionId:guid}/cancel", CancelReplayAsync)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsMutateV1)
            .WithMetadata(RequiredAntiforgeryMetadata.Instance)
            .WithName("CancelCameraAgentProcessingReplay");
        graphs.MapGet("/replay-capacity", GetReplayCapacity)
            .RequireAuthorization(CameraAgentAuthorizationPolicyNames.OperationsReadV1)
            .WithName("GetCameraAgentReplayCapacity")
            .Produces<CameraAgentReplayCapacityResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    // The replay execution profile selects whether an archived replay dispatches to the local replay
    // runner or executes in process, and before this route the only machine-readable source was the
    // container environment variable, which says what the process was started with rather than what it
    // resolved (#804). Reading it from bound options is the resolved value: validation has already run,
    // so a profile that failed validation never reaches here. This is a configuration read and never a
    // runtime probe, so it reports the route replays are configured to take and not that the runner is
    // reachable. The recorded per-node route on the execution detail answers what actually happened.
    private static IResult GetReplayCapacity(IOptions<CameraAgentHostOptions> hostOptions)
    {
        var graphs = hostOptions.Value.ProcessingGraphs;
        return Results.Ok(new CameraAgentReplayCapacityResponse(
            graphs.ReplayProfile.ToString(),
            graphs.ReplayMaximumConcurrency,
            graphs.ReplayMaximumPendingCount,
            graphs.ReplayDeadlineSeconds,
            graphs.ReplayMaximumQueueAgeSeconds));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The authenticated read boundary returns fixed sanitized failures.")]
    private static async Task<IResult> GetRegistryAsync(
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await operations.GetRegistryAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "Processing graph registry data is unavailable.");
        }
    }

    private static Task<IResult> CreateRevisionAsync(
        HttpContext context,
        [FromBody] ProcessingGraphRevisionRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => IsInvalidBuilderLayout(request.BuilderLayout)
            ? Task.FromResult(InvalidBuilderLayout())
            : ExecuteMutationAsync(
                context,
                (key, actor, token) => operations.CreateRevisionAsync(
                    request.Name, request.Revision, ProcessingGraphAuthoring.Normalize(request.Pipeline), key, actor, request.Reason, token),
                cancellationToken);

    private static Task<IResult> CreateReferenceAstrometryRevisionAsync(
        HttpContext context,
        [FromBody] ReferenceAstrometryRevisionRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => !CameraAgentCredentialAccess.IsForgeryProtected(context)
            ? Task.FromResult(Problem(StatusCodes.Status400BadRequest, "A valid antiforgery token is required."))
            : ExecuteMutationAsync(
                context,
                async (key, actor, token) =>
                {
                    var (revision, selection) = await operations.CreateReferenceAstrometryRevisionAsync(
                        request.BasisRevisionId, request.Revision, request.ReferenceMagnitude,
                        key, actor, request.Reason, token)
                        .ConfigureAwait(false);
                    return new { revision.RevisionId, CatalogSelection = selection };
                },
                cancellationToken);

    private static Task<IResult> ActivateRevisionAsync(
        string revisionId,
        HttpContext context,
        [FromBody] ProcessingGraphLifecycleRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => request.ExpectedVersion is not { } expectedVersion
            ? Task.FromResult(Problem(StatusCodes.Status400BadRequest, "The expected registry version is required."))
            : ExecuteMutationAsync(
                context,
                (key, actor, token) => operations.ActivateRevisionAsync(
                    revisionId, expectedVersion, key, actor, request.Reason, token),
                cancellationToken);

    private static Task<IResult> ValidateRevisionAsync(
        string revisionId,
        HttpContext context,
        [FromBody] ProcessingGraphLifecycleRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => ExecuteMutationAsync(
            context,
            (key, actor, token) => operations.ValidateRevisionAsync(
                revisionId, key, actor, request.Reason, token),
            cancellationToken);

    private static Task<IResult> RollbackRevisionAsync(
        string revisionId,
        HttpContext context,
        [FromBody] ProcessingGraphLifecycleRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => request.ExpectedVersion is not { } expectedVersion
            ? Task.FromResult(Problem(StatusCodes.Status400BadRequest, "The expected registry version is required."))
            : ExecuteMutationAsync(
                context,
                (key, actor, token) => operations.RollbackRevisionAsync(
                    revisionId, expectedVersion, key, actor, request.Reason, token),
                cancellationToken);

    private static Task<IResult> RetireRevisionAsync(
        string revisionId,
        HttpContext context,
        [FromBody] ProcessingGraphLifecycleRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => request.ExpectedVersion is not { } expectedVersion
            ? Task.FromResult(Problem(StatusCodes.Status400BadRequest, "The expected registry version is required."))
            : ExecuteMutationAsync(
                context,
                (key, actor, token) => operations.RetireRevisionAsync(
                    revisionId, expectedVersion, key, actor, request.Reason, token),
                cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The authenticated read boundary returns fixed sanitized failures.")]
    private static async Task<IResult> ReadExecutionsAsync(
        [FromQuery] ProcessingGraphExecutionClass? executionClass,
        [FromQuery] int maximumCount,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await operations.ReadExecutionsAsync(
                executionClass, maximumCount == 0 ? 50 : maximumCount, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The processing execution query is invalid.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "Processing execution data is unavailable.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The authenticated read boundary returns fixed sanitized failures.")]
    private static async Task<IResult> ReadExecutionAsync(
        Guid executionId,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operations.ReadExecutionDetailAsync(executionId, cancellationToken).ConfigureAwait(false) is { } execution
                ? Results.Ok(execution)
                : Problem(StatusCodes.Status404NotFound, "The processing execution was not found.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "Processing execution data is unavailable.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The download boundary returns fixed sanitized failures.")]
    private static async Task<IResult> DownloadRunManifestAsync(
        Guid executionId, HttpContext context, IProcessingGraphOperations operations, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        try
        {
            if (executionId == Guid.Empty) return Problem(StatusCodes.Status404NotFound, "The processing execution was not found.");
            var detail = await operations.ReadRunManifestAsync(executionId, cancellationToken).ConfigureAwait(false);
            if (detail is null) return Problem(StatusCodes.Status404NotFound, "The processing execution was not found.");
            var manifest = CameraAgentRunManifest.Create(detail);
            return manifest.Payload is { } payload
                ? Results.File(payload, "application/json", $"pipeline-run-{executionId:D}-manifest-v1.json")
                : Problem(StatusCodes.Status409Conflict, manifest.Reason!);
        }
        catch (ProcessingRunManifestBoundsException)
        {
            return Problem(StatusCodes.Status409Conflict, ProcessingRunManifestBounds.UnavailableReason);
        }
        catch (InvalidDataException)
        {
            return Problem(StatusCodes.Status409Conflict, CameraAgentRunManifest.CorruptReason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "The run manifest is unavailable.");
        }
    }

    private static async Task WriteReplayOutputContentAsync(
        Guid executionId,
        Guid artifactId,
        HttpContext context,
        ICameraAgentArtifactService artifacts,
        CancellationToken cancellationToken)
    {
        var opened = await artifacts.OpenReplayOutputContentAsync(
            executionId, artifactId, cancellationToken).ConfigureAwait(false);
        await CameraAgentArtifactEndpoints.WriteOpenedContentAsync(context, opened, cancellationToken)
            .ConfigureAwait(false);
    }

    private static Task<IResult> SubmitReplayAsync(
        HttpContext context,
        [FromBody] ProcessingReplayRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => ExecuteMutationAsync(
            context,
            async (key, actor, token) =>
            {
                var result = await operations.SubmitReplayAsync(
                    new ProcessingReplaySubmission(
                        request.CaptureId,
                        request.GraphRevisionId,
                        request.PrimaryArtifactId,
                        request.TriggerKind,
                        request.TriggerReference,
                        request.Priority,
                        request.Reason),
                    key,
                    actor,
                    token).ConfigureAwait(false);
                return result;
            },
            cancellationToken,
            accepted: true);

    private static Task<IResult> CancelReplayAsync(
        Guid executionId,
        HttpContext context,
        [FromBody] ProcessingReplayCancellationRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
        => ExecuteMutationAsync(
            context,
            (key, actor, token) => operations.CancelReplayAsync(
                executionId, key, actor, request.Reason, token),
            cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The authenticated operator boundary returns only fixed failure details.")]
    private static async Task<IResult> ExecuteMutationAsync<T>(
        HttpContext context,
        Func<string, string, CancellationToken, ValueTask<T>> command,
        CancellationToken cancellationToken,
        bool accepted = false)
    {
        var actor = CameraAgentCredentialAccess.GetOwnerId(context.User);
        if (string.IsNullOrWhiteSpace(actor))
            return Problem(StatusCodes.Status403Forbidden, "The processing graph command is not authorized.");
        if (!CameraAgentCredentialAccess.IsForgeryProtected(context))
            return Problem(StatusCodes.Status400BadRequest, "The processing graph command is invalid.");
        var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
        try
        {
            var result = await command(idempotencyKey, actor, cancellationToken).ConfigureAwait(false);
            return accepted ? Results.Accepted(value: result) : Results.Ok(result);
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The processing graph command is invalid.");
        }
        catch (ValidationException exception) when (exception.Message == CaptureStoragePolicy.RejectionMessage)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: CaptureStoragePolicy.RejectionMessage,
                detail: CaptureStoragePolicy.DescribeMismatch(exception));
        }
        catch (Exception exception) when (exception is KeyNotFoundException or FileNotFoundException)
        {
            return Problem(StatusCodes.Status404NotFound, "The processing graph revision, execution, or replay input was not found.");
        }
        catch (ProcessingGraphRevisionSupersededException)
        {
            return Problem(StatusCodes.Status409Conflict, ProcessingGraphRevisionSupersededException.SafeMessage);
        }
        catch (ReferenceAstrometryPresetModeConflictException)
        {
            return Problem(StatusCodes.Status409Conflict, ReferenceAstrometryPresetModeConflictException.SafeMessage);
        }
        catch (ReferenceAstrometryCatalogConflictException)
        {
            return Problem(StatusCodes.Status409Conflict, ReferenceAstrometryCatalogConflictException.SafeMessage);
        }
        catch (ProcessingGraphStoreConflictException)
        {
            return Problem(StatusCodes.Status409Conflict, "The processing graph command conflicts with durable state.");
        }
        catch (ProcessingReplayCapacityException)
        {
            return Problem(StatusCodes.Status429TooManyRequests, "The local processing replay queue is at capacity.");
        }
        catch (CaptureProcessingDisabledDependencyException exception)
        {
            return CameraAgentPipelineOperationsEndpoints.DisabledDependencyProblem(exception);
        }
        catch (ProcessingGraphRoutingException exception)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, exception.Message);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException
            or JsonException or ValidationException or OptionsValidationException)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, "The processing graph or replay input is not usable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "The processing graph command could not be completed.");
        }
    }

    private static IResult Problem(int statusCode, string title)
        => Results.Problem(statusCode: statusCode, title: title);

    private sealed record ProcessingGraphRevisionRequest(
        string Name,
        string Revision,
        CapturePipelineConfig Pipeline,
        string? Reason = null,
        [property: JsonPropertyName("x-builderLayout")] JsonElement? BuilderLayout = null);

    private sealed record ProcessingGraphLifecycleRequest(long? ExpectedVersion = null, string? Reason = null);

    private sealed record ReferenceAstrometryRevisionRequest(
        string BasisRevisionId, string Revision, double? ReferenceMagnitude = null, string? Reason = null);

    private sealed record ProcessingReplayRequest(
        Guid CaptureId,
        string GraphRevisionId,
        Guid? PrimaryArtifactId = null,
        string TriggerKind = "operator",
        string? TriggerReference = null,
        int Priority = 0,
        string? Reason = null);

    private sealed record ProcessingReplayCancellationRequest(string? Reason = null);

    private sealed class RequiredAntiforgeryMetadata : IAntiforgeryMetadata
    {
        internal static RequiredAntiforgeryMetadata Instance { get; } = new();

        public bool RequiresValidation => true;
    }
}
