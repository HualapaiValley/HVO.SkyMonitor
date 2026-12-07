using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static partial class CameraAgentProcessingGraphOperationsEndpoints
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The operator API returns sanitized failures.")]
    private static async Task<IResult> ReadRevisionAsync(
        string revisionId, IProcessingGraphOperations operations, CancellationToken cancellationToken)
    {
        try
        {
            var revision = await operations.ReadRevisionDefinitionAsync(revisionId, cancellationToken).ConfigureAwait(false);
            return revision is null
                ? Problem(StatusCodes.Status404NotFound, "The processing graph revision was not found.")
                : Results.Ok(revision);
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The processing graph revision identifier is invalid.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "The processing graph revision could not be read.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The operator API returns sanitized failures.")]
    private static async Task<IResult> PreviewRevisionAsync(
        [FromBody] ProcessingGraphPreviewRequest request,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
    {
        if (IsInvalidBuilderLayout(request.BuilderLayout))
            return InvalidBuilderLayout();

        try
        {
            var pipeline = ProcessingGraphAuthoring.Normalize(request.Pipeline);
            var plan = await operations.PreviewRevisionAsync(pipeline, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new ProcessingGraphPreviewResponse(plan, request.BuilderLayout));
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The processing graph candidate is invalid.");
        }
        catch (ProcessingGraphRoutingException exception)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, exception.Message);
        }
        catch (CaptureProcessingDisabledDependencyException exception)
        {
            return CameraAgentPipelineOperationsEndpoints.DisabledDependencyProblem(exception);
        }
        catch (ValidationException exception) when (exception.Message == CaptureStoragePolicy.RejectionMessage)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: CaptureStoragePolicy.RejectionMessage,
                detail: CaptureStoragePolicy.DescribeMismatch(exception));
        }
        catch (InvalidOperationException exception)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity,
                CameraAgentPipelineOperatorProjection.SanitizeValidationFailure(exception));
        }
        catch (Exception exception) when (exception is JsonException or ValidationException or OptionsValidationException or InvalidDataException)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, "The processing graph candidate is not usable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "The processing graph preview could not be completed.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The operator API returns sanitized failures.")]
    private static async Task<IResult> ReadCatalogAsync(
        [FromServices] IEnumerable<CaptureProcessingStepRegistration> registrations,
        IProcessingGraphOperations operations,
        CancellationToken cancellationToken)
    {
        try
        {
            var plan = await operations.ReadConfiguredPlanAsync(cancellationToken).ConfigureAwait(false);
            var modules = registrations.OrderBy(static registration => registration.Alias, StringComparer.Ordinal)
                .Select(static registration => new ProcessingGraphCatalogModule(
                    registration.Alias,
                    registration.DefaultOrder,
                    registration.AutoInclude,
                    ProcessingGraphModuleCapabilities.Describe(registration),
                    GraphOptionJson.GetJsonSchemaAsNode(registration.OptionsType)))
                .ToArray();
            return Results.Ok(new ProcessingGraphCatalogResponse(
                CapturePipelineSchemaVersions.ExplicitV2,
                CapturePipelineDependencyPolicy.RejectEnabledHardDependent,
                modules,
                plan?.NodeCatalog ?? []));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Problem(StatusCodes.Status500InternalServerError, "The processing graph catalog could not be read.");
        }
    }

    private static readonly JsonSerializerOptions GraphOptionJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter() }
    };

    private static bool IsInvalidBuilderLayout(JsonElement? layout)
        => layout is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) };

    private static IResult InvalidBuilderLayout()
        => Problem(StatusCodes.Status400BadRequest, "x-builderLayout must be a JSON object or null.");

    private sealed record ProcessingGraphPreviewRequest(
        CapturePipelineConfig? Pipeline,
        [property: JsonPropertyName("x-builderLayout")] JsonElement? BuilderLayout = null);

    private sealed record ProcessingGraphPreviewResponse(
        CaptureProcessingPlanPreview Plan,
        [property: JsonPropertyName("x-builderLayout"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        JsonElement? BuilderLayout);

    private sealed record ProcessingGraphCatalogResponse(
        string SchemaVersion,
        CapturePipelineDependencyPolicy DependencyPolicy,
        IReadOnlyList<ProcessingGraphCatalogModule> Modules,
        IReadOnlyList<CaptureProcessingCatalogNode> NodeCatalog);

    private sealed record ProcessingGraphCatalogModule(
        string Alias, int DefaultOrder, bool AutoInclude, ProcessingGraphModuleCapabilities Capabilities, JsonNode OptionsSchema);
}
